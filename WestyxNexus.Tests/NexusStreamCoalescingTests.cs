using Microsoft.Extensions.Logging;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// A burst of change events costs at most one sync in flight plus one queued, not one
/// /v1/sync per event, and the last event is still followed by a sync.
/// </summary>
public sealed class NexusStreamCoalescingTests
{
    [Fact]
    public async Task ABurstOfTwentyEventsCostsAtMostTwoSyncs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new EventBurstServer(events: 20, syncDelay: TimeSpan.FromMilliseconds(300));
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = server.BaseUrl,
            ApiKey  = TestKeys.ServiceKey,
        }, ct);
        var initial = server.Syncs;

        client.ConnectStream();
        await Wait.UntilAsync(() => server.Syncs > initial, "the first stream-triggered sync", ct);
        // Twenty sequential 300 ms syncs would take six seconds; a coalesced pair takes under one.
        await Task.Delay(TimeSpan.FromSeconds(2.5), ct);

        Assert.Equal(2, server.Syncs - initial);
    }

    [Fact]
    public async Task TheStreamKeepsReadingWhileASyncRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new EventBurstServer(events: 3, syncDelay: TimeSpan.FromSeconds(2));
        var observer = new EventCounter();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl  = server.BaseUrl,
            ApiKey   = TestKeys.ServiceKey,
            Observer = observer,
        }, ct);

        client.ConnectStream();

        // All three events are read while the first, two-second sync is still running.
        await Wait.UntilAsync(() => Volatile.Read(ref observer.Events) == 3, "every event of the burst", ct,
            timeout: TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task AQueuedFollowUpIsNotSentIntoAQuarantine()
    {
        var ct = TestContext.Current.CancellationToken;
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToString("O");
        using var server = new EventBurstServer(20, TimeSpan.FromMilliseconds(300),
            n => n == 1 ? null : (429, $$"""{"error":"quarantined","reason":"apikey_bruteforce","expires_at":"{{expires}}"}"""));
        await using var client = await NexusClient.CreateAsync(new NexusConfig { BaseUrl = server.BaseUrl, ApiKey = TestKeys.ServiceKey }, ct);

        client.ConnectStream();
        await Wait.UntilAsync(() => server.Syncs >= 2, "the first stream-triggered sync", ct);
        await Task.Delay(TimeSpan.FromSeconds(1.5), ct);

        Assert.Equal(2, server.Syncs); // init + the one that learned of the quarantine
        Assert.Equal(0, client.StreamSyncStateForTests);
    }

    [Fact]
    public async Task APermanentRefusalFromAStreamSyncClosesTheStreamIntoTheHalt()
    {
        var ct = TestContext.Current.CancellationToken;
        var observer = new EventCounter();
        using var server = new EventBurstServer(3, TimeSpan.FromMilliseconds(50), n => n == 1 ? null : (401, "{}"));
        await using var client = await NexusClient.CreateAsync(
            new NexusConfig { BaseUrl = server.BaseUrl, ApiKey = TestKeys.ServiceKey, Observer = observer }, ct);

        client.ConnectStream();
        await Wait.UntilAsync(() => observer.Fallbacks.Contains(FallbackReason.Halted), "the stream to enter the halt", ct);
        await Task.Delay(300, ct);

        Assert.Equal(NexusHaltReason.Unauthorized, client.HaltReason);
        Assert.Equal(1, server.Streams);
    }

    [Fact]
    public async Task AThrowingLoggerDoesNotWedgeStreamSyncs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var logs = Microsoft.Extensions.Logging.LoggerFactory.Create(b => b.AddProvider(new ThrowingProvider()));
        using var server = new EventBurstServer(3, TimeSpan.FromMilliseconds(50), n => n == 1 ? null : (500, "{}"));
        await using var client = await NexusClient.CreateAsync(
            new NexusConfig { BaseUrl = server.BaseUrl, ApiKey = TestKeys.ServiceKey, LoggerFactory = logs }, ct);

        client.ConnectStream();
        await Wait.UntilAsync(() => server.Syncs >= 2, "a failing stream-triggered sync", ct);
        await Wait.UntilAsync(() => client.StreamSyncStateForTests == 0, "the coalescing state to reset", ct);
    }

    /// <summary>Throws from the stream category's error logs, as a broken consumer sink would.</summary>
    private sealed class ThrowingProvider : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Sink(categoryName);
        public void Dispose() { }

        private sealed class Sink(string category) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category.EndsWith("Stream", StringComparison.Ordinal) && logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning)
                    throw new InvalidOperationException("broken log sink");
            }
        }
    }

    private sealed class EventCounter : IStreamObserver
    {
        internal int Events;
        internal System.Collections.Concurrent.ConcurrentQueue<string> Fallbacks { get; } = new();
        public void OnConnected() { }
        public void OnDisconnected(Exception? cause) { }
        public void OnEvent(string eventName) => Interlocked.Increment(ref Events);
        public void OnReconnectAttempt(int attempt) { }
        public void OnFallback(string reason) => Fallbacks.Enqueue(reason);
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
    }
}
