using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Tests for v0.4.0 quarantine feature:
///   - 429 with quarantine body throws NexusQuarantinedException on sync path
///   - 429 with quarantine body calls OnQuarantined (not OnFallback) on stream path
///   - 429 without quarantine body preserves existing behavior on both paths
/// </summary>
public sealed class NexusQuarantineTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;
    private const string SyncPath   = "/v1/sync";
    private const string StreamPath = "/v1/stream";

    private static readonly object SkPayload = new
    {
        synced_at    = "2026-04-26T14:00:00Z",
        key_type     = "sk",
        service_kind = "backend",
        configs      = new Dictionary<string, object>(),
        secrets      = new Dictionary<string, object>(),
        flags        = new Dictionary<string, object>(),
    };

    private readonly WireMockServer _server;

    public NexusQuarantineTests() => _server = WireMockServer.Start();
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

    // ── Recording observer (same pattern as NexusV2Tests) ───────────────────

    private sealed class RecordingObserver : IStreamObserver
    {
        public int Connected;
        public readonly ConcurrentQueue<string> Events         = new();
        public readonly ConcurrentQueue<Exception?> Disconnects = new();
        public readonly ConcurrentQueue<int> Reconnects        = new();
        public readonly ConcurrentQueue<string> Fallbacks      = new();
        public readonly ConcurrentQueue<(string Reason, DateTimeOffset ExpiresAt)> Quarantines = new();

        public void OnConnected()                           => Interlocked.Increment(ref Connected);
        public void OnDisconnected(Exception? cause)        => Disconnects.Enqueue(cause);
        public void OnEvent(string eventName)               => Events.Enqueue(eventName);
        public void OnReconnectAttempt(int attempt)        => Reconnects.Enqueue(attempt);
        public void OnFallback(string reason)               => Fallbacks.Enqueue(reason);
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) =>
            Quarantines.Enqueue((reason, expiresAt));
    }

    // ── Sync path: 429 quarantine body → NexusQuarantinedException ──────────

    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Sync_QuarantineBody_ThrowsNexusQuarantinedException()
    {
        // Initial sync OK so construction succeeds; then flip to 429+quarantine.
        StubSync(SkPayload);
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestSKKey,
        }, TestContext.Current.CancellationToken);

        _server.Reset();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var quarantineBody = new
        {
            error      = "quarantined",
            reason     = "abuse",
            expires_at = expiresAt.ToString("O"),
        };
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(quarantineBody));

        var ex = await Assert.ThrowsAsync<NexusQuarantinedException>(
            () => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal("abuse", ex.Reason);
        Assert.True(ex.ExpiresAt >= expiresAt - TimeSpan.FromSeconds(2) &&
                    ex.ExpiresAt <= expiresAt + TimeSpan.FromSeconds(2),
            $"ExpiresAt mismatch: expected ~{expiresAt:O}, got {ex.ExpiresAt:O}");
    }

    // ── Sync path: 429 quarantine body → OnQuarantined is called ────────────

    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Sync_QuarantineBody_CallsOnQuarantined()
    {
        StubSync(SkPayload);
        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl  = _server.Url!,
            ApiKey   = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);

        _server.Reset();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    error      = "quarantined",
                    reason     = "spam",
                    expires_at = expiresAt.ToString("O"),
                }));

        await Assert.ThrowsAsync<NexusQuarantinedException>(() => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Single(rec.Quarantines);
        Assert.Equal("spam", rec.Quarantines.First().Reason);
        Assert.Empty(rec.Fallbacks);  // OnFallback must NOT be called
    }

    // ── Sync path: a regular 429 is not a quarantine ─────────────────────────

    /// <summary>
    /// A 429 whose body is not a quarantine is a plain rate limit. It must be
    /// distinguishable from a quarantine, and catchable by type: it reaches the
    /// caller as part of the SDK's own hierarchy rather than as a bare
    /// <see cref="InvalidOperationException"/> nothing can catch specifically.
    /// </summary>
    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Sync_Regular429_ThrowsRateLimited_NotQuarantined()
    {
        StubSync(SkPayload);
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestSKKey,
        }, TestContext.Current.CancellationToken);

        _server.Reset();
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Content-Type", "application/json")
                .WithBody("{\"error\":\"rate_limit\",\"message\":\"slow down\"}"));

        var ex = await Assert.ThrowsAsync<NexusRateLimitedException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.IsNotType<NexusQuarantinedException>(ex);
        Assert.IsType<NexusException>(ex, exactMatch: false);
        Assert.Null(ex.RetryAfter);
    }

    /// <summary>
    /// With a <c>Retry-After</c> the SDK reports it to the caller, clamped to the
    /// window it will itself act on.
    /// </summary>
    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Sync_429WithRetryAfter_ReportsTheClampedDelay()
    {
        StubSync(SkPayload);
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestSKKey,
        }, TestContext.Current.CancellationToken);

        _server.Reset();
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Retry-After", "42")
                .WithBody("{\"error\":\"rate_limit\"}"));

        var ex = await Assert.ThrowsAsync<NexusRateLimitedException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(42), ex.RetryAfter);
    }

    /// <summary>
    /// A one-second Retry-After is raised to the floor rather than obeyed literally:
    /// the SDK will not schedule a retry it considers a busy loop, and a caller
    /// honouring the reported value would.
    /// </summary>
    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Sync_429WithATinyRetryAfter_IsRaisedToTheFloor()
    {
        StubSync(SkPayload);
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestSKKey,
        }, TestContext.Current.CancellationToken);

        _server.Reset();
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Retry-After", "1")
                .WithBody("{\"error\":\"rate_limit\"}"));

        var ex = await Assert.ThrowsAsync<NexusRateLimitedException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(5), ex.RetryAfter);
    }

    // ── Stream path: 429 quarantine body → OnQuarantined, NOT OnFallback ────

    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Stream_QuarantineBody_CallsOnQuarantined_NotOnFallback()
    {
        StubSync(SkPayload);

        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(6); // 6s → delay will be clamped to 6s
        const string scenario = "stream-quarantine";

        // First request: 429 + quarantine body.
        _server
            .Given(Request.Create().WithPath(StreamPath).UsingGet())
            .InScenario(scenario)
            .WillSetStateTo("reconnected")
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    error      = "quarantined",
                    reason     = "abuse",
                    expires_at = expiresAt.ToString("O"),
                }));

        // Second request: normal SSE stream.
        _server
            .Given(Request.Create().WithPath(StreamPath).UsingGet())
            .InScenario(scenario)
            .WhenStateIs("reconnected")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "text/event-stream")
                .WithBody(": ping\n\n"));

        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl  = _server.Url!,
            ApiKey   = TestSKKey,
            Observer = rec,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        // Wait long enough for quarantine delay (6s) + reconnect.
        for (var i = 0; i < 90 && rec.Quarantines.IsEmpty; i++)
            await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Single(rec.Quarantines);
        Assert.Equal("abuse", rec.Quarantines.First().Reason);

        // OnFallback must NOT have been called for a quarantine 429.
        Assert.Empty(rec.Fallbacks);
    }

    // ── Stream path: regular 429 without quarantine → schedules reconnect ────

    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Stream_Regular429_SchedulesReconnectNotQuarantine()
    {
        StubSync(SkPayload);

        // Plain 429, no quarantine body, no Retry-After.
        _server
            .Given(Request.Create().WithPath(StreamPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests));

        var rec  = new RecordingObserver();
        var time = new FakeTimeProvider();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = TestSKKey,
            Observer     = rec,
            TimeProvider = time,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        await Wait.UntilAsync(
            () => !rec.Fallbacks.IsEmpty, "the rate-limited fallback",
            TestContext.Current.CancellationToken);

        // Four minutes against the five-minute first step of the cooldown schedule,
        // which is the whole claim - a wall-clock window could only ever have covered
        // a fraction of a second of it. The short real wait afterwards is for the
        // reconnect that must not happen: advancing only schedules the continuation,
        // and asserting on the same tick would pass whether or not one was in flight.
        time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Equal(0, rec.Connected);
        Assert.Single(rec.Fallbacks);
        Assert.Equal(FallbackReason.RateLimited, rec.Fallbacks.First());
        Assert.Empty(rec.Quarantines);
    }

    // ── Stream path: quarantine does NOT increment failure counter ──────────

    /// <summary>
    /// Verifies that a stream quarantine 429 does not count as a transport error.
    /// After 1 quarantine + reconnect, the stream must still tolerate
    /// MaxStreamErrors (3) real transport errors before falling back to polling.
    /// If the quarantine incremented the counter, fallback would occur after only
    /// 2 real errors instead of 3.
    /// </summary>
    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Stream_QuarantineDoesNotIncrementFailureCounter()
    {
        StubSync(SkPayload);

        // Six seconds, so the SDK's five-second floor on the quarantine delay does
        // not decide it. On the fake clock below they cost nothing to wait out.
        var time      = new FakeTimeProvider();
        var expiresAt = time.GetUtcNow().AddSeconds(6);
        const string scenario = "stream-counter";

        // Attempt 1: quarantine 429 → failure counter must NOT be incremented.
        _server
            .Given(Request.Create().WithPath(StreamPath).UsingGet())
            .InScenario(scenario)
            .WillSetStateTo("after-quarantine")
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    error      = "quarantined",
                    reason     = "abuse",
                    expires_at = expiresAt.ToString("O"),
                }));

        // Three real transport errors, so the fallback lands on the third and not
        // before - which only holds if the quarantine left the counter at 0.
        _server
            .Given(Request.Create().WithPath(StreamPath).UsingGet())
            .InScenario(scenario)
            .WhenStateIs("after-quarantine")
            .WillSetStateTo("error-1")
            .RespondWith(Response.Create().WithStatusCode(500));

        _server
            .Given(Request.Create().WithPath(StreamPath).UsingGet())
            .InScenario(scenario)
            .WhenStateIs("error-1")
            .WillSetStateTo("error-2")
            .RespondWith(Response.Create().WithStatusCode(500));

        _server
            .Given(Request.Create().WithPath(StreamPath).UsingGet())
            .InScenario(scenario)
            .WhenStateIs("error-2")
            .RespondWith(Response.Create().WithStatusCode(500));

        var rec = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = TestSKKey,
            Observer     = rec,
            TimeProvider = time,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        await Wait.UntilAsync(
            () => !rec.Quarantines.IsEmpty, "the quarantine callback",
            TestContext.Current.CancellationToken);

        Assert.Single(rec.Quarantines);

        // The quarantine window and the backoff ladder that follows it are both on the
        // fake clock, so this advances them rather than waiting them out. One second at
        // a time: a single jump would elapse the whole ladder before the loop had armed
        // the next timer, and the errors would not be counted separately.
        await Wait.UntilAsync(
            () => !rec.Fallbacks.IsEmpty, "the max-errors fallback",
            TestContext.Current.CancellationToken,
            onPoll: () => time.Advance(TimeSpan.FromSeconds(1)));

        Assert.Single(rec.Fallbacks);
        Assert.Equal(FallbackReason.MaxErrors, rec.Fallbacks.First());

        // Two, not one: OnReconnectAttempt fires for failures 1 and 2, and failure 3
        // falls back instead. A counter left at 1 by the quarantine would give one.
        Assert.Equal(2, rec.Reconnects.Count);
    }

    // ── Quarantine guard: background sync is suppressed while quarantined ────

    [Fact]
    [Trait("Category", "Quarantine")]
    public async Task Sync_QuarantinedUntilInFuture_BackgroundSyncSuppressed()
    {
        StubSync(SkPayload);
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestSKKey,
            Ttl     = TimeSpan.FromMilliseconds(50),
        }, TestContext.Current.CancellationToken);

        var requestCountAfterInit = _server.LogEntries.Count();

        _server.Reset();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    error      = "quarantined",
                    reason     = "abuse",
                    expires_at = expiresAt.ToString("O"),
                }));

        // Explicit sync sets _quarantineUntil.
        await Assert.ThrowsAsync<NexusQuarantinedException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        var countAfterQuarantine = _server.LogEntries.Count();

        // Let TTL expire several times - background sync must be suppressed.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        var countAfterWait = _server.LogEntries.Count();

        // Only the one quarantine sync call should have reached the server.
        Assert.Equal(countAfterQuarantine, countAfterWait);
    }
}
