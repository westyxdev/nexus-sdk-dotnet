using System.Net;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The two enum-typed properties on the client. <c>Kind</c> comes off the wire, so
/// the case that matters is a value this SDK version does not know: it must read
/// <see cref="ServiceKind.Unknown"/> and leave the reported string reachable,
/// rather than throw on a read path.
/// </summary>
public sealed class NexusKindsTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubSync(string keyType, string serviceKind)
        => _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    synced_at    = "2026-08-14T10:00:00Z",
                    key_type     = keyType,
                    service_kind = serviceKind,
                    configs      = new Dictionary<string, object>
                    {
                        ["app.debug"] = new { value = true, source = "service" },
                    },
                })));

    private Task<NexusClient> ClientAsync()
        => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestKeys.ServiceKey,
            Ttl     = TimeSpan.FromMinutes(5),
        });

    [Theory]
    [InlineData("frontend", ServiceKind.Frontend)]
    [InlineData("backend",  ServiceKind.Backend)]
    [InlineData("",         ServiceKind.Unknown)]
    // A kind the platform adds later, and one that differs only in case: the wire
    // contract is exact lowercase, so neither may be guessed at.
    [InlineData("edge",     ServiceKind.Unknown)]
    [InlineData("Frontend", ServiceKind.Unknown)]
    public async Task Kind_MapsTheWireValue_AndKeepsItReachable(string reported, ServiceKind expected)
    {
        StubSync("sk", reported);
        await using var client = await ClientAsync();

        Assert.Equal(expected, client.Kind);
        Assert.Equal(reported, client.KindName);
    }

    /// <summary>
    /// An unrecognised kind must not be treated as frontend: the secret guard
    /// refuses on exactly one value, and a new platform kind is not it.
    /// </summary>
    [Fact]
    public async Task Kind_Unrecognised_DoesNotRefuseSecrets()
    {
        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    synced_at    = "2026-08-14T10:00:00Z",
                    key_type     = "sk",
                    service_kind = "edge",
                    secrets      = new Dictionary<string, object>
                    {
                        ["stripe.key"] = new { value = "served", version = 1, source = "service" },
                    },
                })));

        await using var client = await ClientAsync();

        Assert.Equal(ServiceKind.Unknown, client.Kind);
        Assert.Equal("served", client.GetSecret("stripe.key"));
    }

    [Fact]
    public async Task KeyType_WifOnlyClient_IsNone()
    {
        _server.Given(Request.Create().WithPath("/v1/auth/token-exchange").UsingPost())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    session_token = "session-jwt",
                    token_type    = "Bearer",
                    expires_in    = 3600,
                    service_kind  = "backend",
                })));
        StubSync("", "backend");

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            Wif     = new WifConfig
            {
                Enabled          = true,
                CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("an-oidc-token")),
            },
        }, TestContext.Current.CancellationToken);

        Assert.Equal(KeyType.None, client.KeyType);
        Assert.Equal(ServiceKind.Backend, client.Kind);
    }

    /// <summary>
    /// The whole-map readers hand out one projection per snapshot. A new snapshot
    /// must produce a new one - the alternative is a caller reading last sync's
    /// values from a map that looks current.
    /// </summary>
    [Fact]
    public async Task GetAllConfigs_NewSnapshot_ProducesANewMap()
    {
        StubSync("sk", "backend");
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestKeys.ServiceKey,
            Ttl     = TimeSpan.FromMinutes(5),
        }, TestContext.Current.CancellationToken);

        var first = client.GetAllConfigs();
        Assert.Same(first, client.GetAllConfigs());

        await client.SyncAsync(TestContext.Current.CancellationToken);

        var second = client.GetAllConfigs();
        Assert.NotSame(first, second);
        Assert.Equal(first.Count, second.Count);
    }

    private void StubSyncBody(object body) => _server
        .Given(Request.Create().WithPath("/v1/sync").UsingGet())
        .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
            .WithHeader("Content-Type", "application/json")
            .WithBody(JsonSerializer.Serialize(body)));

    private static Dictionary<string, object> FileSecret() => new()
    {
        ["tls.cert"] = new { value = "cert", version = 1, type = "file", source = "service" },
    };

    private void StubExchange(string serviceKind) => _server
        .Given(Request.Create().WithPath("/v1/auth/token-exchange").UsingPost())
        .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
            .WithHeader("Content-Type", "application/json")
            .WithBody(JsonSerializer.Serialize(new
            {
                session_token = "session-jwt",
                token_type    = "Bearer",
                expires_in    = 3600,
                service_kind  = serviceKind,
            })));

    private Task<NexusClient> WifClientAsync()
        => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            Wif     = new WifConfig
            {
                Enabled          = true,
                CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("an-oidc-token")),
            },
        }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheInitialSessionKindIsKnownBeforeTheFirstSyncReportsOne()
    {
        StubExchange("backend");
        StubSyncBody(new { synced_at = "2026-11-25T10:00:00Z", key_type = "wif" });

        await using var client = await WifClientAsync();

        Assert.Equal(ServiceKind.Backend, client.Kind);
    }

    [Fact]
    public async Task ASyncWithoutServiceKindKeepsTheKnownKind()
    {
        StubSync("sk", "frontend");
        await using var client = await ClientAsync();
        _server.ResetMappings();
        StubSyncBody(new { synced_at = "2026-11-25T10:00:00Z", key_type = "sk" });

        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal("frontend", client.KindName);
    }

    [Fact]
    public async Task GetSecretFilePathRefusesAPublicKey()
    {
        StubSyncBody(new { synced_at = "2026-11-25T10:00:00Z", key_type = "pk", service_kind = "backend", secrets = FileSecret() });
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = "wxp_testpublickey0000000000000000000000000000000000000000000",
        }, TestContext.Current.CancellationToken);

        Assert.Throws<NexusPublicKeyException>(() => client.GetSecretFilePath("tls.cert"));
    }

    [Fact]
    public async Task GetSecretFilePathRefusesAFrontendKindFromTheInitialSession()
    {
        StubExchange("frontend");
        StubSyncBody(new { synced_at = "2026-11-25T10:00:00Z", key_type = "wif", secrets = FileSecret() });
        await using var client = await WifClientAsync();

        Assert.Throws<NexusServiceKindMismatchException>(() => client.GetSecretFilePath("tls.cert"));
    }

    [Fact]
    public async Task WriteMethodsRefuseAFrontendKind()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync("sk", "frontend");
        await using var client = await ClientAsync();

        await Assert.ThrowsAsync<NexusServiceKindMismatchException>(() => client.SetSecretAsync("k", "v", ct));
        await Assert.ThrowsAsync<NexusServiceKindMismatchException>(() => client.DeleteSecretAsync("k", ct));
        await Assert.ThrowsAsync<NexusServiceKindMismatchException>(() => client.DeleteSecretVersionAsync("k", 1, ct));
        Assert.DoesNotContain(_server.LogEntries, e => e.RequestMessage?.Path?.StartsWith("/v1/secrets", StringComparison.Ordinal) == true);
    }
}
