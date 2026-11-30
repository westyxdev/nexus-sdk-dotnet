using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// An unmapped status keeps the server's status and <c>error</c> code, and a switched-off
/// environment has its own exception and slows the client down instead of retrying.
/// </summary>
public sealed class NexusCodedErrorsTests : IDisposable
{
    private const string SyncPath = "/v1/sync";
    private const string Snapshot = """
        {"synced_at":"2026-11-11T08:00:00Z","key_type":"sk","configs":{"greeting":{"value":"hi","source":"service"}}}
        """;

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 11, 8, 0, 0, TimeSpan.Zero));

    public void Dispose() => _server.Stop();

    private void Stub(string path, int status, string body) =>
        _server.Given(Request.Create().WithPath(path))
            .RespondWith(Response.Create().WithStatusCode(status)
                .WithHeader("Content-Type", "application/json").WithBody(body));

    private Task<NexusClient> CreateAsync(TimeSpan? ttl = null) => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = _server.Url!,
        ApiKey = TestKeys.ServiceKey,
        Ttl = ttl,
        TimeProvider = _clock,
    }, TestContext.Current.CancellationToken);

    private int SyncRequests() => _server.LogEntries.Count(e => e.RequestMessage?.Path == SyncPath);

    [Fact]
    public async Task EnvironmentDisabled_OnSync_IsItsOwnException()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        _server.Reset();
        Stub(SyncPath, 403, """{"error":"environment_disabled"}""");

        var ex = await Assert.ThrowsAsync<NexusEnvironmentDisabledException>(
            () => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("environment_disabled", ex.ErrorCode);
        Assert.IsType<NexusApiException>(ex, exactMatch: false);
        Assert.Equal("hi", client.GetConfig("greeting").value?.GetString());
    }

    [Fact]
    public async Task EnvironmentDisabled_AtStartup_IsTheInnerException()
    {
        Stub(SyncPath, 403, """{"error":"environment_disabled"}""");

        var ex = await Assert.ThrowsAsync<NexusInitException>(() => CreateAsync());

        Assert.IsType<NexusEnvironmentDisabledException>(ex.InnerException);
    }

    [Fact]
    public async Task AnUnmappedStatus_KeepsStatusAndCode()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        _server.Reset();
        Stub(SyncPath, 409, """{"error":"some_future_code"}""");

        var ex = await Assert.ThrowsAsync<NexusApiException>(
            () => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("some_future_code", ex.ErrorCode);
        Assert.DoesNotContain("some_future_code", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<html>bad gateway</html>")]
    [InlineData("")]
    [InlineData("""{"error":42}""")]
    [InlineData("""["error"]""")]
    public async Task ABodyWithoutAStringCode_LeavesTheCodeEmpty(string body)
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        _server.Reset();
        Stub(SyncPath, 502, body);

        var ex = await Assert.ThrowsAsync<NexusApiException>(
            () => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(502, ex.StatusCode);
        Assert.Null(ex.ErrorCode);
    }

    [Fact]
    public async Task A403WithAnotherCode_IsNotEnvironmentDisabled()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        _server.Reset();
        Stub(SyncPath, 403, """{"error":"developer_wif_env_not_allowed"}""");

        var ex = await Assert.ThrowsAsync<NexusApiException>(
            () => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.IsNotType<NexusEnvironmentDisabledException>(ex);
        Assert.Equal("developer_wif_env_not_allowed", ex.ErrorCode);
    }

    [Fact]
    public async Task EnvironmentDisabled_HoldsTheBackgroundRefresh_UntilTheRetryInterval()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync(TimeSpan.FromSeconds(1));
        _server.Reset();
        Stub(SyncPath, 403, """{"error":"environment_disabled"}""");
        await Assert.ThrowsAsync<NexusEnvironmentDisabledException>(
            () => client.SyncAsync(TestContext.Current.CancellationToken));
        var afterRefusal = SyncRequests();

        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            _ = client.GetConfig("greeting");
        }
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(afterRefusal, SyncRequests());

        _server.Reset();
        Stub(SyncPath, 200, Snapshot);
        _clock.Advance(NexusClient.BillingRetryInterval * 2);
        await Wait.UntilAsync(
            () => { _ = client.GetConfig("greeting"); return SyncRequests() > 0; },
            "the refresh to resume after the retry interval",
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EvaluateAb_EnvironmentDisabled_IsNotTheAddOnError()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        Stub("/v1/flags/evaluate-ab", 403, """{"error":"environment_disabled"}""");

        await Assert.ThrowsAsync<NexusEnvironmentDisabledException>(
            () => client.EvaluateABAsync(["f"], "u", null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EvaluateAb_The403AddonCode_IsTheAddOnError()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        Stub("/v1/flags/evaluate-ab", 403, """{"error":"ab_testing add-on not active"}""");

        await Assert.ThrowsAsync<NexusAbAddonNotAvailableException>(
            () => client.EvaluateABAsync(["f"], "u", null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AWriteFailure_CarriesStatusAndCode()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        Stub("/v1/secrets", 403, """{"error":"environment_disabled"}""");

        await Assert.ThrowsAsync<NexusEnvironmentDisabledException>(
            () => client.SetSecretAsync("k", "v", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheStream_FallsBackToPolling_WhenTheEnvironmentIsSwitchedOff()
    {
        Stub(SyncPath, 200, Snapshot);
        Stub("/v1/stream", 403, """{"error":"environment_disabled"}""");
        var observer = new FallbackRecorder();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestKeys.ServiceKey,
            TimeProvider = _clock,
            Observer = observer,
        }, TestContext.Current.CancellationToken);

        client.ConnectStream();

        await Wait.UntilAsync(() => observer.Reasons.Contains(FallbackReason.EnvironmentDisabled),
            "the environment-disabled fallback", TestContext.Current.CancellationToken);
        Assert.Equal(0, observer.ReconnectAttempts);
    }

    [Fact]
    public async Task ServiceLocked_OnSync_IsItsOwnException()
    {
        Stub(SyncPath, 200, Snapshot);
        await using var client = await CreateAsync();
        _server.Reset();
        Stub(SyncPath, 423, """{"error":"service_locked"}""");

        var ex = await Assert.ThrowsAsync<NexusServiceLockedException>(
            () => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Equal(423, ex.StatusCode);
        Assert.Equal("service_locked", ex.ErrorCode);
        Assert.IsType<NexusApiException>(ex, exactMatch: false);
        Assert.Equal("hi", client.GetConfig("greeting").value?.GetString());
    }

    [Fact]
    public async Task TheStream_StopsReconnecting_WhenServiceIsLocked()
    {
        Stub(SyncPath, 200, Snapshot);
        Stub("/v1/stream", 423, """{"error":"service_locked"}""");
        var observer = new FallbackRecorder();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestKeys.ServiceKey,
            TimeProvider = _clock,
            Observer = observer,
        }, TestContext.Current.CancellationToken);

        client.ConnectStream();

        await Wait.UntilAsync(() => observer.Reasons.Contains(FallbackReason.ServiceLocked),
            "the service-locked fallback", TestContext.Current.CancellationToken);
        Assert.Equal(0, observer.ReconnectAttempts);
    }

    private sealed class FallbackRecorder : IStreamObserver
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _reasons = new();
        private int _reconnects;
        public IReadOnlyCollection<string> Reasons => _reasons;
        public int ReconnectAttempts => Volatile.Read(ref _reconnects);
        public void OnFallback(string reason) => _reasons.Enqueue(reason);
        public void OnReconnectAttempt(int attempt) => Interlocked.Increment(ref _reconnects);
    }
}
