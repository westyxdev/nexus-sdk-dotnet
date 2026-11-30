using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// A permanent refusal - a revoked key (401), a service that no longer matches (404),
/// a deleted tenant (410 <c>tenant_deleted</c>) - must not be retried at transport
/// pace: the backend's brute-force guard quarantines the whole egress IP for it.
/// </summary>
public sealed class NexusHaltTests : IDisposable
{
    private const string SyncPath   = "/v1/sync";
    private const string StreamPath = "/v1/stream";

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private sealed class FallbackRecorder : IStreamObserver
    {
        internal ConcurrentQueue<string> Fallbacks { get; } = new();
        public void OnConnected() { }
        public void OnDisconnected(Exception? cause) { }
        public void OnEvent(string eventName) { }
        public void OnReconnectAttempt(int attempt) { }
        public void OnFallback(string reason) => Fallbacks.Enqueue(reason);
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
    }

    private void StubSync(int status = 200, string? errorCode = null)
    {
        var response = Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json");
        response = status == 200
            ? response.WithBodyAsJson(new
            {
                synced_at    = "2026-11-25T10:00:00Z",
                key_type     = "sk",
                service_kind = "backend",
                configs      = new Dictionary<string, object> { ["app.name"] = new { value = "x", source = "service" } },
            })
            : response.WithBody(errorCode is null ? "{}" : $"{{\"error\":\"{errorCode}\"}}");
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet()).RespondWith(response);
    }

    private void StubStream(int status, string? errorCode = null)
        => _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json")
                .WithBody(errorCode is null ? "{}" : $"{{\"error\":\"{errorCode}\"}}"));

    private int Requests(string path) => _server.LogEntries.Count(e => e.RequestMessage?.Path == path);

    private Task<NexusClient> ClientAsync(FakeTimeProvider time, IStreamObserver? observer = null)
        => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = TestKeys.ServiceKey,
            Ttl          = TimeSpan.FromMinutes(1),
            TimeProvider = time,
            Observer     = observer,
        }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AStream401StopsReconnectingAndHolds()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var observer = new FallbackRecorder();
        StubSync();
        StubStream(401);
        await using var client = await ClientAsync(time, observer);

        client.ConnectStream();
        await Wait.UntilAsync(() => client.HaltReason == NexusHaltReason.Unauthorized, "the stream 401 to halt the client", ct);

        // 9 min 59 s: the jittered halt retry lands between 5 and 6 min, the next one after 10.
        for (var i = 0; i < 599; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, ct);
        }
        await Wait.UntilAsync(() => Requests(StreamPath) >= 2, "the one halt retry", ct);
        await Task.Delay(200, ct);

        Assert.Equal(2, Requests(StreamPath));
        Assert.Equal(NexusHaltReason.Unauthorized, client.HaltReason);
        Assert.True(client.Degraded);
        Assert.Contains(FallbackReason.Halted, observer.Fallbacks);
        Assert.DoesNotContain(FallbackReason.MaxErrors, observer.Fallbacks);
    }

    [Fact]
    public async Task ABackgroundSync404IsRetriedOncePerHaltInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        StubSync();
        await using var client = await ClientAsync(time);
        _server.ResetMappings();
        StubSync(status: 404);

        // Reads every 10 s for 20 min 30 s: failures at 1, 6, 11 and 16 min; the next is due at 21.
        for (var elapsed = 10; elapsed <= 1230; elapsed += 10)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            client.GetConfig("app.name");
            await Wait.UntilAsync(() => !client.IsSyncingForTests, "the background sync to settle", ct);
        }

        Assert.Equal(1 + 4, Requests(SyncPath));
        Assert.Equal(NexusHaltReason.NotFound, client.HaltReason);
    }

    [Fact]
    public async Task A410TenantDeletedThrowsTheTypedExceptionAndHalts()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        StubSync();
        await using var client = await ClientAsync(time);
        _server.ResetMappings();
        StubSync(status: 410, errorCode: "tenant_deleted");

        var ex = await Assert.ThrowsAsync<NexusTenantDeletedException>(() => client.SyncAsync(ct));

        Assert.Equal(410, ex.StatusCode);
        Assert.Equal(NexusHaltReason.TenantDeleted, client.HaltReason);
        Assert.True(client.Degraded);
        Assert.Equal("x", client.GetConfig("app.name").value!.Value.GetString());
    }

    [Fact]
    public async Task ASuccessfulSyncClearsTheHalt()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        StubSync();
        await using var client = await ClientAsync(time);
        _server.ResetMappings();
        StubSync(status: 401);
        await Assert.ThrowsAsync<NexusUnauthorizedException>(() => client.SyncAsync(ct));
        Assert.Equal(NexusHaltReason.Unauthorized, client.HaltReason);

        _server.ResetMappings();
        StubSync();
        await client.SyncAsync(ct);

        Assert.Null(client.HaltReason);
        Assert.False(client.Degraded);
    }

    [Fact]
    public async Task AStream5xxStillUsesTheBackoffLadder()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var observer = new FallbackRecorder();
        StubSync();
        StubStream(503);
        await using var client = await ClientAsync(time, observer);

        client.ConnectStream();
        await Wait.UntilAsync(() => observer.Fallbacks.Contains(FallbackReason.MaxErrors),
            "the fallback after three transport errors", ct,
            onPoll: () => time.Advance(TimeSpan.FromSeconds(1)));

        Assert.Equal(3, Requests(StreamPath));
        Assert.Null(client.HaltReason);
    }

    [Fact]
    public async Task AHaltFromABackgroundSyncHoldsTheStreamToo()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var observer = new FallbackRecorder();
        StubSync();
        StubStream(200);
        await using var client = await ClientAsync(time, observer);
        _server.ResetMappings();
        StubSync(status: 401);
        await Assert.ThrowsAsync<NexusUnauthorizedException>(() => client.SyncAsync(ct));

        client.ConnectStream();
        await Wait.UntilAsync(() => observer.Fallbacks.Contains(FallbackReason.Halted), "the stream to honour the halt", ct);
        await Task.Delay(200, ct);

        Assert.Equal(0, Requests(StreamPath));
    }
}
