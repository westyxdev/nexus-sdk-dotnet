using System.Collections.Concurrent;
using System.Net;
using System.Text;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Tests for the v0.2.0 feature set: stream observer hooks, 402 billing,
/// service kind awareness, WIF token exchange, and the split sync/stream
/// HTTP clients.
/// </summary>
public sealed class NexusV2Tests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;
    private const string SyncPath = "/v1/sync";
    private const string StreamPath = "/v1/stream";
    private const string TokenExchangePath = "/v1/auth/token-exchange";

    private static readonly object SkPayload = new
    {
        synced_at = "2026-04-26T14:00:00Z",
        key_type = "sk",
        service_kind = "backend",
        configs = new Dictionary<string, object>
        {
            ["database.url"] = new { value = "postgres://localhost/nexus", source = "service" },
        },
        secrets = new Dictionary<string, object>
        {
            ["stripe.key"] = new { value = "secret-value", version = 1, source = "service" },
        },
        flags = new Dictionary<string, object>
        {
            ["new.checkout"] = new { is_active = true, source = "service" },
        },
    };

    private static readonly object FrontendPayload = new
    {
        synced_at = "2026-04-26T14:00:00Z",
        key_type = "sk",
        service_kind = "frontend",
        configs = new Dictionary<string, object>
        {
            ["public.banner"] = new { value = "Hello", source = "service" },
        },
        flags = new Dictionary<string, object>(),
    };

    private readonly WireMockServer _server;

    public NexusV2Tests() => _server = WireMockServer.Start();
    public void Dispose() => _server.Stop();

    private void StubSync(object payload, int status = 200)
    {
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(status)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(payload));
    }

    // ── Recording observer ───────────────────────────────────────────────────

    private sealed class RecordingObserver : IStreamObserver
    {
        public int Connected;
        public readonly ConcurrentQueue<string> Events = new();
        public readonly ConcurrentQueue<Exception?> Disconnects = new();
        public readonly ConcurrentQueue<int> Reconnects = new();
        public readonly ConcurrentQueue<string> Fallbacks = new();

        public void OnConnected() => Interlocked.Increment(ref Connected);
        public void OnDisconnected(Exception? cause) => Disconnects.Enqueue(cause);
        public void OnEvent(string eventName) => Events.Enqueue(eventName);
        public void OnReconnectAttempt(int attempt) => Reconnects.Enqueue(attempt);
        public void OnFallback(string reason) => Fallbacks.Enqueue(reason);
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
    }

    // ── 1. Default observer is a no-op ───────────────────────────────────────

    [Fact]
    public async Task Observer_Default_IsNoop()
    {
        StubSync(SkPayload);
        // Long enough that the connection is still open when the assertions run, and
        // no longer: the teardown drains whatever is in flight, so the delay is paid
        // in full by the suite whether the test needs it or not.
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(1)));

        // No Observer set - should not crash anywhere.
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        // The default observer is invoked on the connect path, and a throw there
        // would take the stream loop down with no other test noticing.
        Assert.True(client.SyncedAt > DateTimeOffset.MinValue);
        var (value, found) = client.GetConfig("database.url");
        Assert.True(found);
        Assert.Equal("postgres://localhost/nexus", value!.Value.GetString());
    }

    // ── 2. OnConnected fires once per successful connect ─────────────────────

    [Fact]
    public async Task Observer_OnConnected_FiresOnSuccessfulConnect()
    {
        StubSync(SkPayload);
        // A keepalive and then a close, which is one connect cycle.
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody(": ping\n\n"));

        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Wait.UntilAsync(() => Volatile.Read(ref rec.Connected) >= 1,
            "the connect hook to fire", TestContext.Current.CancellationToken);

        Assert.True(Volatile.Read(ref rec.Connected) >= 1,
            $"expected at least 1 OnConnected call, got {rec.Connected}");
    }

    // ── 3. OnEvent fires per whitelisted event ───────────────────────────────

    [Fact]
    public async Task Observer_OnEvent_FiltersUnknownNames()
    {
        StubSync(SkPayload);
        var sse = "event: config.updated\ndata: {}\n\n" +
                  "event: config.updated\ndata: {}\n\n" +
                  "event: bogus\ndata: {}\n\n";
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody(sse));

        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Wait.UntilAsync(() => rec.Events.Count >= 2,
            "both whitelisted events to be delivered", TestContext.Current.CancellationToken);

        var events = rec.Events.ToArray();
        Assert.Equal(2, events.Length);
        Assert.All(events, e => Assert.Equal("config.updated", e));
    }

    // ── 4. OnDisconnected carries the error ──────────────────────────────────

    [Fact]
    public async Task Observer_OnDisconnected_NonNilOnTransportError()
    {
        StubSync(SkPayload);
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode(500));

        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Wait.UntilAsync(() => !rec.Disconnects.IsEmpty,
            "the disconnect hook to fire", TestContext.Current.CancellationToken);

        Assert.NotEmpty(rec.Disconnects);
        Assert.Contains(rec.Disconnects, d => d is not null);
    }

    // ── 5. OnFallback reason is correct ──────────────────────────────────────

    [Fact]
    public async Task Observer_OnFallback_RateLimited()
    {
        StubSync(SkPayload);
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.TooManyRequests));

        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Wait.UntilAsync(() => !rec.Fallbacks.IsEmpty,
            "the rate-limited fallback to be reported", TestContext.Current.CancellationToken);

        Assert.Single(rec.Fallbacks);
        Assert.Equal(FallbackReason.RateLimited, rec.Fallbacks.First());
    }

    // With a Retry-After the SDK sleeps the clamped delay and reconnects rather
    // than falling back to polling. The scenario answers 429 then a live stream.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Stream_RateLimited_WithRetryAfter_Reconnects()
    {
        StubSync(SkPayload);

        const string scenario = "stream-429-retry-after";

        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .InScenario(scenario)
               .WillSetStateTo("reconnected")
               .RespondWith(Response.Create()
                   .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                   .WithHeader("Retry-After", "5"));

        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .InScenario(scenario)
               .WhenStateIs("reconnected")
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody("event: config.updated\ndata: ok\n\n"));

        var rec = new RecordingObserver();
        var start = DateTimeOffset.UtcNow;

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        // Poll for the OnConnected to fire (means the reconnect after the 5s
        // Retry-After delay succeeded). Cap wait at ~10 s.
        for (var i = 0; i < 100 && rec.Connected == 0; i++)
            await Task.Delay(100, TestContext.Current.CancellationToken);

        var elapsed = DateTimeOffset.UtcNow - start;
        Assert.True(rec.Connected >= 1, $"expected the SDK to reconnect after Retry-After (Connected={rec.Connected}, elapsed={elapsed})");
        Assert.True(elapsed >= TimeSpan.FromSeconds(5),
            $"second connect fired too soon after the 429: {elapsed} (want >= 5s)");

        // Exactly one rate-limited fallback (the Retry-After path still emits it).
        Assert.Single(rec.Fallbacks);
        Assert.Equal(FallbackReason.RateLimited, rec.Fallbacks.First());
    }

    // Without a Retry-After the reconnect goes on the cooldown schedule, so
    // nothing fires inside this window.
    [Fact]
    public async Task Stream_RateLimited_WithoutRetryAfter_SchedulesReconnect()
    {
        StubSync(SkPayload);

        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode((int)HttpStatusCode.TooManyRequests));
                   // No Retry-After header - SDK schedules reconnect on cooldown.

        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Task.Delay(500, TestContext.Current.CancellationToken);

        // Nothing reconnects inside the window, and the fallback is emitted once.
        Assert.Equal(0, rec.Connected);
        Assert.Single(rec.Fallbacks);
        Assert.Equal(FallbackReason.RateLimited, rec.Fallbacks.First());
    }

    // ── 402 Payment Required → BillingException + flag ───────────────────────

    [Fact]
    public async Task Sync_402_ThrowsBillingException()
    {
        // Initial sync OK so client construction succeeds; then flip server to 402.
        StubSync(SkPayload);
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
        }, TestContext.Current.CancellationToken);
        Assert.False(client.BillingOverdue);

        _server.Reset();
        StubSync(SkPayload, status: (int)HttpStatusCode.PaymentRequired);

        await Assert.ThrowsAsync<NexusBillingException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.True(client.BillingOverdue);

        // Recovery: server returns OK again on the next sync, flag clears.
        _server.Reset();
        StubSync(SkPayload);
        await client.SyncAsync(TestContext.Current.CancellationToken);
        Assert.False(client.BillingOverdue);
    }

    // ── kind=frontend → ServiceKindMismatchException ────────────────────────

    [Fact]
    public async Task GetSecret_KindFrontend_ThrowsServiceKindMismatch()
    {
        StubSync(FrontendPayload);
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
        }, TestContext.Current.CancellationToken);
        Assert.Equal(ServiceKind.Frontend, client.Kind);

        Assert.Throws<NexusServiceKindMismatchException>(() => client.GetSecret("any.key"));
    }

    // ── WIF: TokenSource → token exchange → Bearer auth ──────────────────────

    [Fact]
    public async Task WIF_TokenSource_ExchangesAndUsesBearer()
    {
        const string sessionToken = "session-jwt-abc123";

        var seenBearer = false;
        // Token-exchange stub
        _server.Given(Request.Create().WithPath(TokenExchangePath).UsingPost())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(new
                   {
                       session_token = sessionToken,
                       token_type = "Bearer",
                       expires_in = 3600,
                       service_kind = "backend",
                       wif_provider = "kubernetes",
                   }));

        // Sync stub that records whether Authorization: Bearer was set
        _server.Given(Request.Create()
                .WithPath(SyncPath)
                .WithHeader("Authorization", $"Bearer {sessionToken}"))
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(SkPayload));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            // No ApiKey - WIF only.
            Wif = new WifConfig
            {
                Enabled          = true,
                CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("fake-oidc-token")),
            },
        }, TestContext.Current.CancellationToken);

        // The sync stub matches Bearer requests only, and Kind arrives on the
        // token-exchange response - so a backend kind proves both happened.
        seenBearer = client.Kind == ServiceKind.Backend; // Kind comes from token exchange response
        Assert.True(seenBearer);
    }

    // ── WIF: token-exchange failure surfaces as NexusWifTokenExchangeFailed ──

    [Fact]
    public async Task WIF_TokenExchange_FailureWraps()
    {
        _server.Given(Request.Create().WithPath(TokenExchangePath).UsingPost())
               .RespondWith(Response.Create().WithStatusCode(500).WithBody("backend down"));

        var ex = await Assert.ThrowsAsync<NexusInitException>(() =>
            NexusClient.CreateAsync(new NexusConfig
            {
                BaseUrl = _server.Url!,
                Wif = new WifConfig
                {
                    Enabled          = true,
                    CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("fake-oidc-token")),
                },
            }, TestContext.Current.CancellationToken));

        Assert.IsType<NexusWifTokenExchangeFailedException>(ex.InnerException);
    }

    // ── Split clients: a Timeout-bearing user client must not kill the stream ─

    [Fact]
    public async Task StreamClient_SplitFromSyncClient_TimeoutDoesNotKillStream()
    {
        StubSync(SkPayload);
        var sse = "event: config.updated\ndata: {}\n\n";
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody(sse)
                   .WithDelay(TimeSpan.FromMilliseconds(700))); // > user Timeout

        var rec = new RecordingObserver();
        // User-supplied HttpClient with a deliberately short Timeout.
        var userClient = new HttpClient { Timeout = TimeSpan.FromMilliseconds(200) };

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            HttpClient = userClient,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        // Longer than the user client's timeout, which a non-split stream would
        // not survive.
        await Wait.UntilAsync(() => rec.Events.Contains("config.updated"),
            "the event that proves the stream is still alive", TestContext.Current.CancellationToken);

        // The event must have arrived (proving the stream is still alive).
        Assert.Contains("config.updated", rec.Events);
    }
}
