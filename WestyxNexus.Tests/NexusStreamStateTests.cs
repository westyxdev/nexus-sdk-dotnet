using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// What the client reports about its stream, and what it does while the stream is down.
/// </summary>
public sealed class NexusStreamStateTests : IDisposable
{
    private const string SyncPath   = "/v1/sync";
    private const string StreamPath = "/v1/stream";
    private const string TestSKKey  = TestKeys.ServiceKey;

    private static readonly object SkPayload = new
    {
        synced_at = "2026-10-21T10:00:00Z",
        key_type  = "sk",
        kind      = "backend",
        configs   = new Dictionary<string, object>(),
        flags     = new Dictionary<string, object>(),
    };

    private readonly WireMockServer _server;

    public NexusStreamStateTests()
    {
        _server = WireMockServer.Start();
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(SkPayload));
    }

    public void Dispose() => _server.Stop();

    private int Requests(string path) => _server.LogEntries.Count(e => e.RequestMessage?.Path == path);

    /// <summary>Reads <see cref="NexusClient.IsStreamConnected"/> from inside each hook.</summary>
    private sealed class ProbingObserver : IStreamObserver
    {
        public Func<bool>? Probe;
        public readonly ConcurrentQueue<(string Hook, bool Connected)> Seen = new();

        private void Record(string hook) => Seen.Enqueue((hook, Probe?.Invoke() ?? false));

        public void OnConnected() => Record("connected");
        public void OnDisconnected(Exception? cause) => Record("disconnected");
        public void OnEvent(string eventName) => Record("event");
        public void OnReconnectAttempt(int attempt) => Record("reconnect");
        public void OnFallback(string reason) => Record("fallback");
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) => Record("quarantined");
    }

    [Fact]
    public async Task IsStreamConnected_IsFalseWhenTheStreamCannotConnect()
    {
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode(500));

        var observer = new ProbingObserver();
        var time = new FakeTimeProvider();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = TestSKKey,
            Observer     = observer,
            TimeProvider = time,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        await Wait.UntilAsync(() => observer.Seen.Any(s => s.Hook == "disconnected"),
            "the failed connect", TestContext.Current.CancellationToken);

        Assert.False(client.IsStreamConnected);
    }

    [Fact]
    public async Task IsStreamConnected_FollowsEachConnectionAndItsEnd()
    {
        const string sse = "event: config.updated\ndata: {}\n\n";
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody(sse));

        var observer = new ProbingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl  = _server.Url!,
            ApiKey   = TestSKKey,
            Observer = observer,
        }, TestContext.Current.CancellationToken);
        observer.Probe = () => client.IsStreamConnected;
        client.ConnectStream();

        await Wait.UntilAsync(() => observer.Seen.Any(s => s.Hook == "disconnected"),
            "the server closing the stream", TestContext.Current.CancellationToken);

        var seen = observer.Seen.ToArray();
        Assert.Contains(("connected", true), seen);
        Assert.Contains(("event", true), seen);
        Assert.Contains(("disconnected", false), seen);
        Assert.False(client.IsStreamConnected);
    }

    // The configuration provider and the secrets binder read the cache without going
    // through a client read, so the TTL refresh has to run on its own while the stream is down.
    [Fact]
    public async Task WhileTheStreamIsDown_TheClientSyncsOnTheTtl()
    {
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode(500));

        var observer = new ProbingObserver();
        var time = new FakeTimeProvider();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = TestSKKey,
            Observer     = observer,
            TimeProvider = time,
            Ttl          = TimeSpan.FromSeconds(30),
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        await Wait.UntilAsync(() => observer.Seen.Any(s => s.Hook == "fallback"),
            "the fallback after three transport errors", TestContext.Current.CancellationToken,
            onPoll: () => time.Advance(TimeSpan.FromSeconds(1)));

        var streamAttempts = Requests(StreamPath);
        var syncs = Requests(SyncPath);

        // Ten seconds a step against a five-minute first reconnect slot.
        await Wait.UntilAsync(() => Requests(SyncPath) >= syncs + 2,
            "two TTL syncs during the reconnect cooldown", TestContext.Current.CancellationToken,
            onPoll: () => time.Advance(TimeSpan.FromSeconds(10)));

        Assert.Equal(streamAttempts, Requests(StreamPath));
    }

    [Fact]
    public async Task WhileTheStreamIsConnected_NoTtlSyncRuns()
    {
        using var pinger = new KeepaliveServer(TimeSpan.FromMilliseconds(100));
        var time = new FakeTimeProvider();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = pinger.BaseUrl,
            ApiKey       = TestSKKey,
            TimeProvider = time,
            Ttl          = TimeSpan.FromSeconds(30),
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Wait.UntilAsync(() => client.IsStreamConnected, "the stream to connect",
            TestContext.Current.CancellationToken);

        var syncs = pinger.SyncRequests;
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.True(client.IsStreamConnected);
        Assert.Equal(syncs, pinger.SyncRequests);
    }

    [Fact]
    public async Task WithTheStreamDisabled_TheConfigurationSourceStillRefreshesOnTheTtl()
    {
        var time = new FakeTimeProvider();
        var configuration = new ConfigurationBuilder()
            .AddWestyx(new NexusConfig
            {
                BaseUrl      = _server.Url!,
                ApiKey       = TestSKKey,
                TimeProvider = time,
                Ttl          = TimeSpan.FromSeconds(30),
            }, enableStream: false)
            .Build();
        var syncs = Requests(SyncPath);

        await Wait.UntilAsync(() => Requests(SyncPath) >= syncs + 2,
            "two TTL syncs with no stream and no client read", TestContext.Current.CancellationToken,
            onPoll: () => time.Advance(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, Requests(StreamPath));
        (configuration as IDisposable)?.Dispose();
    }

    [Fact]
    public void AnObserverImplementsOnlyTheHooksItNeeds()
    {
        IStreamObserver observer = new FallbackOnly();
        observer.OnConnected();
        observer.OnDisconnected(null);
        observer.OnEvent("config.updated");
        observer.OnReconnectAttempt(1);
        observer.OnQuarantined("abuse", DateTimeOffset.UnixEpoch);
        observer.OnFallback(FallbackReason.MaxErrors);

        Assert.Equal([FallbackReason.MaxErrors], ((FallbackOnly)observer).Reasons);
    }

    private sealed class FallbackOnly : IStreamObserver
    {
        public readonly List<string> Reasons = [];
        public void OnFallback(string reason) => Reasons.Add(reason);
    }
}

/// <summary>
/// The consecutive-failure count and the backoff ladder belong to one run of failures:
/// a connection, or the cooldown after a fallback, starts both over.
/// </summary>
public sealed class NexusStreamBackoffResetTests : IDisposable
{
    private const string SyncPath   = "/v1/sync";
    private const string StreamPath = "/v1/stream";

    private static readonly object SkPayload = new
    {
        synced_at = "2026-11-11T10:00:00Z",
        key_type  = "sk",
        configs   = new Dictionary<string, object>(),
        flags     = new Dictionary<string, object>(),
    };

    private readonly WireMockServer _server;

    public NexusStreamBackoffResetTests()
    {
        _server = WireMockServer.Start();
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(SkPayload));
    }

    public void Dispose() => _server.Stop();

    private sealed class RecordingObserver : IStreamObserver
    {
        public readonly ConcurrentQueue<int> Attempts = new();
        public readonly ConcurrentQueue<string> Fallbacks = new();
        public int Connections;

        public void OnConnected() => Interlocked.Increment(ref Connections);
        public void OnDisconnected(Exception? cause) { }
        public void OnEvent(string eventName) { }
        public void OnReconnectAttempt(int attempt) => Attempts.Enqueue(attempt);
        public void OnFallback(string reason) => Fallbacks.Enqueue(reason);
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
    }

    [Fact]
    public async Task DropsSeparatedByConnections_NeverAddUpToAFallback()
    {
        // Every connection succeeds, then the server ends it.
        _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "text/event-stream")
                   .WithBody(string.Empty));

        var observer = new RecordingObserver();
        var time = new FakeTimeProvider();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = TestKeys.ServiceKey,
            Observer     = observer,
            TimeProvider = time,
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();

        await Wait.UntilAsync(() => Volatile.Read(ref observer.Connections) >= 5,
            "five connections", TestContext.Current.CancellationToken,
            timeout: TimeSpan.FromSeconds(15),
            onPoll: () => time.Advance(TimeSpan.FromSeconds(1)));

        Assert.Empty(observer.Fallbacks);
        Assert.All(observer.Attempts, attempt => Assert.Equal(1, attempt));
    }

    [Fact]
    public async Task TheAttemptAfterTheCooldown_StartsTheBackoffAtOneSecond()
    {
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestKeys.ServiceKey,
        }, TestContext.Current.CancellationToken);
        var failure = new IOException("dropped");

        Assert.Equal(TimeSpan.FromSeconds(1), client.AfterTransportError(failure));
        Assert.Equal(TimeSpan.FromSeconds(2), client.AfterTransportError(failure));
        Assert.Equal(TimeSpan.FromMinutes(5), client.AfterTransportError(failure)); // the fallback

        Assert.Equal(TimeSpan.FromSeconds(1), client.AfterTransportError(failure));
    }
}
