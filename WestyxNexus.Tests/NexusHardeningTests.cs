using System.Net;
using System.Runtime.Serialization;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Guarantees measured rather than argued: the public-key guard reads the backend's
/// own <c>key_type</c>, a credential-bearing request never follows a redirect, a
/// configuration object does not serialize its key, and every endpoint is composed
/// from the base URL rather than substituted into it.
/// </summary>
public sealed class NexusHardeningTests : IDisposable
{
    private const string LegacyPublicKey = "pk_live_0000000000000000000000000000";

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private static object SyncPayload(string keyType) => new
    {
        synced_at = "2026-08-13T12:00:00Z",
        key_type  = keyType,
        configs   = new Dictionary<string, object>
        {
            ["app.debug"] = new { value = true, source = "service" },
        },
        // A server reporting a public key never sends secrets. One is included here
        // precisely because the guard must not depend on that.
        secrets = new Dictionary<string, object>
        {
            ["stripe.key"] = new { value = "must-never-be-served", version = 1, source = "service" },
        },
        flags = new Dictionary<string, object>
        {
            ["new.checkout"] = new { is_active = true, source = "service" },
        },
    };

    // ── The guard reads key_type, not only the key's prefix ───────────────────

    /// <summary>
    /// A key whose spelling carries no <c>wxp_</c> prefix, on a service the backend
    /// reports as public. Every secret operation must refuse: the prefix is a
    /// convention, <c>key_type</c> is the server's own answer, and the guard only
    /// ever refuses - so either signal alone is sufficient.
    /// </summary>
    [Fact]
    public async Task PublicKeyReportedByTheBackend_RefusesEverySecretOperation()
    {
        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SyncPayload("pk")));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = LegacyPublicKey,
        }, TestContext.Current.CancellationToken);

        Assert.Equal(KeyType.Public, client.KeyType);
        Assert.Throws<NexusPublicKeyException>(() => client.GetSecret("stripe.key"));
        await Assert.ThrowsAsync<NexusPublicKeyException>(() => client.SetSecretAsync("k", "v", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<NexusPublicKeyException>(() => client.DeleteSecretAsync("k", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<NexusPublicKeyException>(() => client.DeleteSecretVersionAsync("k", 1, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// The same key against a service the backend reports as secret-capable still
    /// works: the fix widens what counts as public, it does not reclassify keys that
    /// were never public.
    /// </summary>
    [Fact]
    public async Task PrefixlessKeyOnASecretService_StillReadsSecrets()
    {
        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SyncPayload("sk")));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = LegacyPublicKey,
        }, TestContext.Current.CancellationToken);

        Assert.Equal(KeyType.Secret, client.KeyType);
        Assert.Equal("must-never-be-served", client.GetSecret("stripe.key"));
    }

    // ── Redirects on a credential-bearing request ──────────────────────────────

    /// <summary>
    /// The runtime strips <c>Authorization</c> across a cross-host redirect and
    /// forwards custom headers, so a followed 302 would deliver
    /// <c>X-Nexus-API-Key</c> to whatever host the response named. The SDK's own
    /// clients therefore refuse redirects outright.
    /// </summary>
    [Fact]
    public async Task ARedirectIsRefused_AndTheApiKeyNeverReachesTheTarget()
    {
        using var elsewhere = WireMockServer.Start();
        elsewhere
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SyncPayload("sk")));

        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(302)
                .WithHeader("Location", $"{elsewhere.Url}/v1/sync"));

        await Assert.ThrowsAsync<NexusInitException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestKeys.ServiceKey,
        }, TestContext.Current.CancellationToken));

        Assert.Empty(elsewhere.LogEntries);
    }

    // ── The configuration object's serialized form ─────────────────────────────

    /// <summary>
    /// A public <see cref="NexusConfig"/> can reach a consumer's diagnostic
    /// endpoint or configuration dump. The base URL is useful there; the key is not.
    /// </summary>
    [Fact]
    public void SerializingTheConfig_KeepsTheBaseUrl_AndDropsTheKey()
    {
        var config = new NexusConfig { BaseUrl = "https://svc.westyx.dev", ApiKey = TestKeys.ServiceKey };

        var systemTextJson = JsonSerializer.Serialize(config);
        Assert.Contains("svc.westyx.dev", systemTextJson, StringComparison.Ordinal);
        Assert.DoesNotContain(TestKeys.ServiceKey, systemTextJson, StringComparison.Ordinal);

        // Newtonsoft honours IgnoreDataMember and ignores System.Text.Json's
        // JsonIgnore, which is why NexusConfig carries both. Test-only reference.
        var newtonsoft = Newtonsoft.Json.JsonConvert.SerializeObject(config);
        Assert.Contains("svc.westyx.dev", newtonsoft, StringComparison.Ordinal);
        Assert.DoesNotContain(TestKeys.ServiceKey, newtonsoft, StringComparison.Ordinal);

        // ToString() is the channel a plain interpolation or a Serilog {Config} uses.
        Assert.DoesNotContain(TestKeys.ServiceKey, config.ToString()!, StringComparison.Ordinal);
    }

    /// <summary>
    /// The attribute pair is on the property, not achieved by a serializer setting a
    /// consumer could change, so it is asserted on the reflected member itself.
    /// </summary>
    [Fact]
    public void BothIgnoreAttributesAreDeclaredOnApiKey()
    {
        var apiKey = typeof(NexusConfig).GetProperty(nameof(NexusConfig.ApiKey))!;

        Assert.NotNull(apiKey.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false)
            .SingleOrDefault());
        Assert.NotNull(apiKey.GetCustomAttributes(typeof(IgnoreDataMemberAttribute), false).SingleOrDefault());
    }

    // ── Endpoints are composed, not substituted ────────────────────────────────

    /// <summary>
    /// A base URL whose own path ends in the sync path. Substituting the sync path
    /// for another endpoint rewrote every occurrence, so the composed URL was wrong
    /// in two places at once; appending to the base cannot do that.
    /// </summary>
    [Fact]
    public async Task ABaseUrlContainingTheSyncPath_StillComposesEveryEndpoint()
    {
        _server
            .Given(Request.Create().WithPath("/v1/sync/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SyncPayload("sk")));
        _server
            .Given(Request.Create().WithPath("/v1/sync/v1/flags/evaluate-ab").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithBodyAsJson(new { results = new Dictionary<string, bool> { ["new.checkout"] = true } }));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = $"{_server.Url}/v1/sync",
            ApiKey  = TestKeys.ServiceKey,
        }, TestContext.Current.CancellationToken);

        var results = await client.EvaluateABAsync(["new.checkout"], "user-1", null, TestContext.Current.CancellationToken);

        Assert.True(results["new.checkout"]);
        Assert.Contains(_server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync/v1/sync");
        Assert.Contains(_server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync/v1/flags/evaluate-ab");
    }

    /// <summary>
    /// A query string in the base URL would otherwise land in the middle of the
    /// composed path.
    /// </summary>
    [Fact]
    public async Task AQueryStringInTheBaseUrl_IsNotCarriedIntoTheEndpointPath()
    {
        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SyncPayload("sk")));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = $"{_server.Url}/?trace=1",
            ApiKey  = TestKeys.ServiceKey,
        }, TestContext.Current.CancellationToken);

        Assert.Equal(KeyType.Secret, client.KeyType);
        Assert.Contains(_server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync");
    }

    // ── The Host header carries the port ─────────────────────────────────────

    /// <summary>
    /// WireMock listens on an ephemeral port, so every request here proves it: the
    /// Host header is the authority. The backend's slug check strips the port, but
    /// its aws_iam check compares the value exactly, and both read the same header.
    /// </summary>
    [Fact]
    public async Task TheHostHeaderIsTheAuthority_PortIncluded()
    {
        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(SyncPayload("sk")));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestKeys.ServiceKey,
        }, TestContext.Current.CancellationToken);

        var authority = new Uri(_server.Url!).Authority;
        Assert.Contains(':', authority);
        var sync = Assert.Single(_server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync");
        Assert.Equal(authority, Assert.Single(sync.RequestMessage!.Headers!["Host"]));
        Assert.Equal(KeyType.Secret, client.KeyType);
    }

    // ── The SDK-owned handlers actually carry the policy ─────────────────────

    /// <summary>
    /// Asserted on the handler rather than only end to end, because the redirect
    /// policy has to hold for the stream client too - and an SSE connection is not
    /// something a request-level test reaches.
    /// </summary>
    [Fact]
    public void EverySdkOwnedHandlerRefusesRedirects()
    {
        var config = new NexusConfig { BaseUrl = "https://svc.westyx.dev", ApiKey = TestKeys.ServiceKey };

        using var withoutConnectTimeout = NexusClient.NewHardenedHandler(config, connectTimeout: null);
        using var withConnectTimeout = NexusClient.NewHardenedHandler(config, TimeSpan.FromSeconds(7));

        Assert.False(withoutConnectTimeout.AllowAutoRedirect);
        Assert.False(withConnectTimeout.AllowAutoRedirect);
        Assert.Equal(TimeSpan.FromSeconds(7), withConnectTimeout.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), withoutConnectTimeout.PooledConnectionLifetime);
    }
}
