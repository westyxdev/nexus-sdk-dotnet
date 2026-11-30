using System.Collections.Concurrent;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// An SSE read has no deadline of its own, so a wedged connection would block
/// forever while the client still reported a healthy stream.
/// </summary>
public sealed class NexusStreamDeadlineTests
{
    private const string TestSKKey = TestKeys.ServiceKey;

    private sealed class RecordingObserver : IStreamObserver
    {
        public readonly ConcurrentQueue<Exception?> Disconnects = new();
        public readonly ConcurrentQueue<int> Reconnects = new();
        public int Connected;

        public void OnConnected() => Interlocked.Increment(ref Connected);
        public void OnDisconnected(Exception? cause) => Disconnects.Enqueue(cause);
        public void OnEvent(string eventName) { }
        public void OnReconnectAttempt(int attempt) => Reconnects.Enqueue(attempt);
        public void OnFallback(string reason) { }
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
    }

    [Fact]
    public void DefaultsAreSizedAgainstTheBackendKeepalive()
    {
        Assert.Equal(TimeSpan.FromSeconds(90), NexusClient.DefaultStreamIdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), NexusClient.DefaultStreamConnectTimeout);
    }

    // Headers arrive, then nothing: before the idle deadline this blocked forever
    // with no disconnect and no reconnect, while IsStreamConnected read true.
    [Fact]
    public async Task ASilentStreamTripsTheIdleDeadlineAndReconnects()
    {
        using var silent = new SilentStreamServer();

        var observer = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl           = silent.BaseUrl,
            ApiKey            = TestSKKey,
            Observer          = observer,
            StreamIdleTimeout = TimeSpan.FromMilliseconds(300),
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Task.Delay(2000, TestContext.Current.CancellationToken);

        Assert.True(Volatile.Read(ref observer.Connected) >= 1, "the stream must have connected first");
        Assert.Contains(observer.Disconnects, d => d is TimeoutException);
        Assert.NotEmpty(observer.Reconnects);
    }

    // Keepalives are the signal the deadline is sized against: a stream sending
    // nothing but ": ping" must stay up. The run outlasts the deadline, and the gap
    // between pings leaves room for a loaded runner's scheduling delay.
    [Fact]
    public async Task KeepalivesResetTheIdleDeadline()
    {
        using var pinger = new KeepaliveServer(TimeSpan.FromMilliseconds(200));

        var observer = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl           = pinger.BaseUrl,
            ApiKey            = TestSKKey,
            Observer          = observer,
            StreamIdleTimeout = TimeSpan.FromMilliseconds(1500),
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Task.Delay(4000, TestContext.Current.CancellationToken);

        Assert.True(Volatile.Read(ref observer.Connected) >= 1);
        Assert.DoesNotContain(observer.Disconnects, d => d is TimeoutException);
        Assert.True(client.IsStreamConnected);
    }

    [Fact]
    public async Task AnUnresponsiveServerTripsTheConnectDeadline()
    {
        // The connection is accepted and no response written, so ConnectTimeout is
        // already satisfied and only a time-to-headers bound can stop this.
        using var blackhole = new BlackholeServer();

        var observer = new RecordingObserver();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl              = blackhole.BaseUrl,
            ApiKey               = TestSKKey,
            Observer             = observer,
            StreamConnectTimeout = TimeSpan.FromMilliseconds(400),
        }, TestContext.Current.CancellationToken);
        client.ConnectStream();
        await Task.Delay(2000, TestContext.Current.CancellationToken);

        Assert.Contains(observer.Disconnects, d => d is TimeoutException);
    }
}
