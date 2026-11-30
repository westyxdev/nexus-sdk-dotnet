using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// A throwing consumer observer must not reach the SDK's own control flow.
/// </summary>
public sealed class NexusObserverIsolationTests : IDisposable
{
    private const string SyncPath   = "/v1/sync";
    private const string StreamPath = "/v1/stream";
    private const string TestSKKey  = TestKeys.ServiceKey;

    private static readonly object SkPayload = new
    {
        synced_at = "2026-08-05T10:00:00Z",
        key_type  = "sk",
        kind      = "backend",
        configs   = new Dictionary<string, object>(),
        flags     = new Dictionary<string, object>(),
    };

    private readonly WireMockServer _server;

    public NexusObserverIsolationTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubSync() =>
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(SkPayload));

    /// <summary>Throws from the named hooks, records every call.</summary>
    private sealed class ThrowingObserver(params string[] throwFrom) : IStreamObserver
    {
        private readonly HashSet<string> _throwFrom = new(throwFrom, StringComparer.Ordinal);
        public readonly ConcurrentQueue<string> Calls = new();

        private void Record(string hook)
        {
            Calls.Enqueue(hook);
            if (_throwFrom.Contains(hook))
                throw new InvalidOperationException($"consumer bug in {hook}");
        }

        public void OnConnected() => Record("connected");
        public void OnDisconnected(Exception? cause) => Record("disconnected");
        public void OnEvent(string eventName) => Record("event");
        public void OnReconnectAttempt(int attempt) => Record("reconnect");
        public void OnFallback(string reason) => Record("fallback");
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) => Record("quarantined");
    }

    private Task<NexusClient> CreateClientAsync(IStreamObserver observer, TimeProvider? time = null) =>
        NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = TestSKKey,
            Observer     = observer,
            TimeProvider = time,
        });

    // The one that killed the stream for the process's lifetime: the hook is
    // invoked from inside a catch block, so an escaping throw left the loop.
    [Fact]
    public async Task ThrowingDisconnected_DoesNotStopTheReconnectLoop()
    {
        StubSync();
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode(500));

        var observer = new ThrowingObserver("disconnected");
        var time = new FakeTimeProvider();
        await using var client = await CreateClientAsync(observer, time);
        client.ConnectStream();

        // A second cycle proves the loop still runs rather than merely not having
        // crashed. The retry's backoff is on the fake clock, so this is not a sleep.
        await Wait.UntilAsync(
            () => observer.Calls.Count(c => c == "disconnected") >= 2,
            "a second reconnect cycle after a throwing hook",
            TestContext.Current.CancellationToken,
            onPoll: () => time.Advance(TimeSpan.FromSeconds(2)));

        var calls = observer.Calls.ToArray();
        Assert.Contains("reconnect", calls);
        Assert.True(
            calls.Count(c => c == "disconnected") >= 2,
            $"the loop must survive a throwing hook and reconnect; calls: {string.Join(",", calls)}");
    }

    // Three events in one connection is the discriminator: an observer throw counted
    // as a connection failure would hit the three-strike threshold and report a
    // fallback on a stream that never failed.
    [Fact]
    public async Task ThrowingEvent_IsNotCountedAsATransportFailure()
    {
        StubSync();
        const string sse = "event: config.updated\ndata: {}\n\n" +
                           "event: flag.toggled\ndata: {}\n\n" +
                           "event: secret.updated\ndata: {}\n\n";
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody(sse));

        var observer = new ThrowingObserver("event");
        await using var client = await CreateClientAsync(observer);
        client.ConnectStream();
        await Wait.UntilAsync(() => observer.Calls.Count(c => c == "event") >= 3,
            "all three events to be delivered", TestContext.Current.CancellationToken);

        var calls = observer.Calls.ToArray();
        Assert.True(calls.Count(c => c == "event") >= 3, $"calls: {string.Join(",", calls)}");
        Assert.DoesNotContain("fallback", calls);
    }

    [Fact]
    public async Task ThrowingConnected_DoesNotPreventReadingEvents()
    {
        StubSync();
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody("event: flag.toggled\ndata: {}\n\n"));

        var observer = new ThrowingObserver("connected");
        await using var client = await CreateClientAsync(observer);
        client.ConnectStream();
        await Wait.UntilAsync(() => observer.Calls.Contains("event"),
            "an event to arrive despite the connect hook throwing", TestContext.Current.CancellationToken);

        Assert.Contains("connected", observer.Calls);
        Assert.Contains("event", observer.Calls);
    }

    [Fact]
    public async Task EveryHookThrowing_LeavesTheClientUsable()
    {
        StubSync();
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode(500));

        var observer = new ThrowingObserver(
            "connected", "disconnected", "event", "reconnect", "fallback", "quarantined");
        await using var client = await CreateClientAsync(observer);
        client.ConnectStream();
        await Wait.UntilAsync(() => !observer.Calls.IsEmpty,
            "the observer to be called at all", TestContext.Current.CancellationToken);

        Assert.NotEmpty(observer.Calls);
        Assert.False(client.GetFlag("anything"));
    }
}
