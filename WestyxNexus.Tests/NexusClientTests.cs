using Microsoft.Extensions.Time.Testing;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Full test suite for <see cref="NexusClient"/>, mirroring the Go SDK test suite.
/// Uses WireMock.Net as the mock HTTP server.
/// </summary>
public sealed class NexusClientTests : IDisposable
{
    // ── Constants ────────────────────────────────────────────────────────────

    private const string TestSKKey = TestKeys.ServiceKey;
    private const string TestPKKey = "wxp_testpublickey0000000000000000000000000000000000000000000";
    private const string MockETag = "\"nexus-etag-v1\"";
    private const string SyncPath = "/v1/sync";

    // ── Payloads ─────────────────────────────────────────────────────────────

    /// <summary>Full response returned for a secret-key (sk_) request.</summary>
    private static readonly object SkPayload = new
    {
        synced_at = "2026-04-26T14:00:00Z",
        key_type = "sk",
        configs = new Dictionary<string, object>
        {
            ["database.url"] = new { value = "postgres://localhost/nexus", source = "service" },
            ["app.debug"]    = new { value = true,                         source = "service" },
        },
        secrets = new Dictionary<string, object>
        {
            ["stripe.key"]       = new { value = "wxs_stripe_secret",  version = 3, source = "service" },
            ["inherited.secret"] = new { value = "umbrella_secret_value",  version = 1, source = "umbrella:some-uuid" },
        },
        flags = new Dictionary<string, object>
        {
            ["new.checkout"] = new { is_active = true,  source = "service" },
            ["dark.mode"]    = new { is_active = false, source = "umbrella:some-uuid" },
        },
    };

    /// <summary>Restricted response returned for a public-key (pk_) request - secrets omitted.</summary>
    private static readonly object PkPayload = new
    {
        synced_at = "2026-04-26T14:00:00Z",
        key_type = "pk",
        configs = new Dictionary<string, object>
        {
            ["app.debug"] = new { value = true, source = "service" },
        },
        // secrets intentionally omitted - wxp_ keys must not receive secrets.
        flags = new Dictionary<string, object>
        {
            ["new.checkout"] = new { is_active = true, source = "service" },
        },
    };

    // ── Mock server setup ─────────────────────────────────────────────────────

    private readonly WireMockServer _server;

    public NexusClientTests()
    {
        _server = WireMockServer.Start();
        RegisterMockRoutes();
    }

    public void Dispose() => _server.Stop();

    /// <summary>
    /// Registers all WireMock stubs that simulate the Nexus /v1/sync endpoint.
    /// </summary>
    private void RegisterMockRoutes()
    {
        // wxs_ key + no ETag (or non-matching ETag) → full 200 response.
        _server
            .Given(Request.Create()
                .WithPath(SyncPath)
                .WithHeader("X-Nexus-API-Key", TestSKKey)
                .WithHeader("If-None-Match", MockETag, MatchBehaviour.RejectOnMatch))
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithHeader("ETag", MockETag)
                .WithBodyAsJson(SkPayload));

        // wxs_ key + matching ETag → 304.
        _server
            .Given(Request.Create()
                .WithPath(SyncPath)
                .WithHeader("X-Nexus-API-Key", TestSKKey)
                .WithHeader("If-None-Match", MockETag))
            .RespondWith(Response.Create()
                .WithStatusCode(304));

        // wxp_ key + no ETag (or non-matching ETag) → restricted 200 response.
        _server
            .Given(Request.Create()
                .WithPath(SyncPath)
                .WithHeader("X-Nexus-API-Key", TestPKKey)
                .WithHeader("If-None-Match", MockETag, MatchBehaviour.RejectOnMatch))
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithHeader("ETag", MockETag)
                .WithBodyAsJson(PkPayload));

        // wxp_ key + matching ETag → 304.
        _server
            .Given(Request.Create()
                .WithPath(SyncPath)
                .WithHeader("X-Nexus-API-Key", TestPKKey)
                .WithHeader("If-None-Match", MockETag))
            .RespondWith(Response.Create()
                .WithStatusCode(304));

        // Invalid key → 401.
        _server
            .Given(Request.Create()
                .WithPath(SyncPath)
                .WithHeader("X-Nexus-API-Key", "invalid_key"))
            .RespondWith(Response.Create()
                .WithStatusCode(401)
                .WithBody("{\"error\":\"invalid credentials or endpoint\"}"));

        // Not-found key → 404.
        _server
            .Given(Request.Create()
                .WithPath(SyncPath)
                .WithHeader("X-Nexus-API-Key", "not_found_key"))
            .RespondWith(Response.Create()
                .WithStatusCode(404)
                .WithBody("{\"error\":\"not found\"}"));
    }

    /// <summary>Helper: create a client pointed at the mock server with a given API key and TTL.</summary>
    private Task<NexusClient> CreateClientAsync(string apiKey, TimeSpan ttl, TimeProvider? time = null) =>
        NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = apiKey,
            Ttl = ttl,
            TimeProvider = time,
        });

    /// <summary>
    /// A minute-long TTL driven by a fake clock. The alternative - a 50 ms TTL and a
    /// sleep long enough to outlast it - is both slower and undecided: on a loaded
    /// machine the sleep can end before the refresh it was waiting for.
    /// </summary>
    private const int TtlSeconds = 60;

    private async Task<(NexusClient Client, FakeTimeProvider Time)> ExpirableClientAsync(string apiKey)
    {
        var time = new FakeTimeProvider();
        var client = await CreateClientAsync(apiKey, TimeSpan.FromSeconds(TtlSeconds), time);
        return (client, time);
    }

    private static void ExpireTtl(FakeTimeProvider time) => time.Advance(TimeSpan.FromSeconds(TtlSeconds + 1));

    // ── CreateAsync ───────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateAsync_SkKey_Success()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        Assert.Equal(KeyType.Secret, client.KeyType);
        Assert.True(client.SyncedAt > DateTimeOffset.MinValue);
    }

    [Fact]
    public async Task CreateAsync_PkKey_Success()
    {
        await using var client = await CreateClientAsync(TestPKKey, TimeSpan.FromSeconds(60));

        Assert.Equal(KeyType.Public, client.KeyType);
    }

    [Fact]
    public async Task CreateAsync_InvalidKey_Throws()
    {
        var ex = await Assert.ThrowsAsync<NexusInitException>(() =>
            CreateClientAsync("invalid_key", TimeSpan.FromSeconds(60)));

        Assert.IsType<NexusUnauthorizedException>(ex.InnerException);
    }

    [Fact]
    public async Task CreateAsync_NotFound_Throws()
    {
        var ex = await Assert.ThrowsAsync<NexusInitException>(() =>
            CreateClientAsync("not_found_key", TimeSpan.FromSeconds(60)));

        Assert.IsType<NexusNotFoundException>(ex.InnerException);
    }

    [Fact]
    public async Task CreateAsync_EmptyApiKey_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            NexusClient.CreateAsync(new NexusConfig { BaseUrl = "http://localhost", ApiKey = "" }, TestContext.Current.CancellationToken));
    }

    // ── GetConfig ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetConfig_ExistingKey()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var (value, found) = client.GetConfig("database.url");

        Assert.True(found);
        Assert.NotNull(value);
        Assert.Equal("postgres://localhost/nexus", value!.Value.GetString());
    }

    [Fact]
    public async Task GetConfig_MissingKey()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var (value, found) = client.GetConfig("does.not.exist");

        Assert.False(found);
        Assert.Null(value);
    }

    [Fact]
    public async Task GetConfig_PkKey_OnlyPublicConfigs()
    {
        await using var client = await CreateClientAsync(TestPKKey, TimeSpan.FromSeconds(60));

        // Public config must be present.
        var (_, publicFound) = client.GetConfig("app.debug");
        Assert.True(publicFound, "Public config must be available with wxp_ key.");

        // Private config must NOT be present (excluded from pk_ payload server-side).
        var (_, privateFound) = client.GetConfig("database.url");
        Assert.False(privateFound, "Private config must be absent with wxp_ key.");
    }

    // ── GetSecret ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetSecret_SkKey_Success()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var secret = client.GetSecret("stripe.key");

        Assert.Equal("wxs_stripe_secret", secret);
    }

    [Fact]
    public async Task GetSecret_SkKey_InheritedFromUmbrella()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var secret = client.GetSecret("inherited.secret");

        Assert.Equal("umbrella_secret_value", secret);
    }

    [Fact]
    public async Task GetSecret_PkKey_Throws()
    {
        await using var client = await CreateClientAsync(TestPKKey, TimeSpan.FromSeconds(60));

        Assert.Throws<NexusPublicKeyException>(() => client.GetSecret("stripe.key"));
    }

    [Fact]
    public async Task GetSecret_MissingKey_Throws()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var ex = Assert.Throws<NexusSecretNotFoundException>(() => client.GetSecret("does.not.exist"));

        Assert.Equal("does.not.exist", ex.SecretKey);
    }

    // ── GetFlag ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetFlag_Active()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        Assert.True(client.GetFlag("new.checkout", false));
    }

    [Fact]
    public async Task GetFlag_Inactive()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        Assert.False(client.GetFlag("dark.mode", true));
    }

    [Fact]
    public async Task GetFlag_Missing_ReturnsDefault()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        Assert.True(client.GetFlag("non.existent", true),  "defaultValue=true must be returned.");
        Assert.False(client.GetFlag("non.existent", false), "defaultValue=false must be returned.");
    }

    // ── FindFlag ──────────────────────────────────────────────────────────────

    /// <summary>
    /// FindFlag separates the three states GetFlag collapses into two.
    /// </summary>
    /// <remarks>
    /// Asserting only that GetFlag returns the default for a missing key cannot distinguish
    /// "absent" from "present and off", which is the whole reason FindFlag exists.
    /// </remarks>
    [Theory]
    [InlineData("new.checkout", true, true)]    // present and active
    [InlineData("dark.mode", false, true)]      // present and inactive
    [InlineData("non.existent", false, false)]  // absent
    public async Task FindFlag_SeparatesAbsentFromPresentAndOff(string key, bool expectedValue, bool expectedFound)
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var found = client.FindFlag(key);

        Assert.Equal(expectedFound, found.HasValue);
        if (expectedFound)
            Assert.Equal(expectedValue, found!.Value);
    }

    /// <summary>
    /// GetFlag is expressed in terms of FindFlag; this pins that the default is applied only for an
    /// absent key, never for a present one.
    /// </summary>
    [Fact]
    public async Task GetFlag_AgreesWithFindFlag()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        foreach (var key in new[] { "new.checkout", "dark.mode", "non.existent" })
        {
            var found = client.FindFlag(key);
            foreach (var fallback in new[] { true, false })
            {
                var expected = found ?? fallback;
                Assert.Equal(expected, client.GetFlag(key, fallback));
            }
        }
    }

    [Fact]
    public async Task GetFlag_PkKey_FlagsPresent()
    {
        await using var client = await CreateClientAsync(TestPKKey, TimeSpan.FromSeconds(60));

        Assert.True(client.GetFlag("new.checkout", false));
    }

    // ── GetAllConfigs ─────────────────────────────────────────────────────────

    [Fact]
    public async Task GetAllConfigs_SkKey_ReturnsAllConfigs()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var all = client.GetAllConfigs();

        Assert.Equal(2, all.Count);
        Assert.True(all.ContainsKey("database.url"));
        Assert.True(all.ContainsKey("app.debug"));
        Assert.Equal("postgres://localhost/nexus", all["database.url"].GetString());
        Assert.True(all["app.debug"].GetBoolean());
    }

    [Fact]
    public async Task GetAllConfigs_PkKey_ReturnsOnlyPublicConfigs()
    {
        await using var client = await CreateClientAsync(TestPKKey, TimeSpan.FromSeconds(60));

        var all = client.GetAllConfigs();

        Assert.Single(all);
        Assert.True(all.ContainsKey("app.debug"));
        Assert.False(all.ContainsKey("database.url"));
    }

    [Fact]
    public async Task GetAllConfigs_IsReadOnly_AndOneInstancePerSnapshot()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var all = client.GetAllConfigs();

        // Not castable back to a mutable Dictionary: a caller that did so would be
        // editing what every later reader receives.
        Assert.IsNotType<Dictionary<string, System.Text.Json.JsonElement>>(all);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, System.Text.Json.JsonElement>)all)["injected.key"] = default);
        Assert.False(client.GetAllConfigs().ContainsKey("injected.key"));

        // One instance per snapshot: repeated calls within a TTL do not re-project.
        Assert.Same(all, client.GetAllConfigs());
    }

    // ── GetAllFlags ───────────────────────────────────────────────────────────

    [Fact]
    public async Task GetAllFlags_SkKey_ReturnsAllFlags()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var all = client.GetAllFlags();

        Assert.Equal(2, all.Count);
        Assert.True(all["new.checkout"]);
        Assert.False(all["dark.mode"]);
    }

    [Fact]
    public async Task GetAllFlags_PkKey_ReturnsOnlyAvailableFlags()
    {
        await using var client = await CreateClientAsync(TestPKKey, TimeSpan.FromSeconds(60));

        var all = client.GetAllFlags();

        Assert.Single(all);
        Assert.True(all["new.checkout"]);
    }

    [Fact]
    public async Task GetAllFlags_IsReadOnly_AndOneInstancePerSnapshot()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var all = client.GetAllFlags();

        Assert.IsNotType<Dictionary<string, bool>>(all);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, bool>)all)["injected.flag"] = true);
        Assert.False(client.GetAllFlags().ContainsKey("injected.flag"));

        Assert.Same(all, client.GetAllFlags());
    }

    // ── Cache behaviour ───────────────────────────────────────────────────────

    [Fact]
    public async Task Cache_HitWithinTtl_NoExtraRequest()
    {
        await using var client = await CreateClientAsync(TestSKKey, TimeSpan.FromSeconds(60));

        var beforeCount = _server.LogEntries.Count();

        // Multiple reads within TTL must not trigger additional syncs.
        for (var i = 0; i < 10; i++)
        {
            client.GetConfig("database.url");
            client.GetSecret("stripe.key");
            client.GetFlag("new.checkout", false);
        }

        Assert.Equal(beforeCount, _server.LogEntries.Count());
    }

    [Fact]
    public async Task Cache_Expiry_TriggersBackgroundSync()
    {
        var (client, time) = await ExpirableClientAsync(TestSKKey);
        await using var _ = client;

        Assert.Single(_server.LogEntries);

        ExpireTtl(time);

        // Reading past the TTL is what fires the refresh; the read itself returns the
        // stale value without waiting for it.
        client.GetConfig("database.url");

        await Wait.UntilAsync(() => _server.LogEntries.Count() >= 2,
            "the background sync a stale read fires", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Cache_Expiry_StaleDataServed()
    {
        var (client, time) = await ExpirableClientAsync(TestSKKey);
        await using var _ = client;

        ExpireTtl(time);

        // GetConfig must return stale data immediately even if a sync is in flight.
        var (value, found) = client.GetConfig("database.url");

        Assert.True(found, "Stale cache must be served during background refresh.");
        Assert.NotNull(value);
    }

    // ── ETag / 304 ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sync_ETag_304_CacheRetained()
    {
        var (client, time) = await ExpirableClientAsync(TestSKKey);
        await using var _ = client;

        ExpireTtl(time); // so the second sync sends If-None-Match

        // Explicit sync - mock returns 304 because our ETag matches.
        await client.SyncAsync(TestContext.Current.CancellationToken);

        // Cache must still serve data after a 304.
        var (_, found) = client.GetConfig("database.url");
        Assert.True(found, "Cache must remain valid after 304 Not Modified.");
    }

    // ── Background sync failure - serves stale data ───────────────────────────

    [Fact]
    public async Task BackgroundSync_Failure_ServesStale()
    {
        var (client, time) = await ExpirableClientAsync(TestSKKey);
        await using var _ = client;

        // Stop the mock server to force background sync failure.
        _server.Stop();

        ExpireTtl(time);

        // Trigger the expiry check - the background refresh fails silently.
        var (value, found) = client.GetConfig("database.url");

        Assert.True(found, "Stale data must be served after background sync failure.");
        Assert.NotNull(value);
    }
}
