using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The WIF session lifecycle against the backend's contract: <c>auth_expiring</c> arrives
/// five minutes before expiry and must renew then, and a lockdown, a switched-off
/// environment or the caller's own cancellation from the token exchange must reach the
/// caller as itself rather than as a generic exchange failure.
/// </summary>
[Collection(WifEnvironmentCollection.Name)]
public sealed class NexusWifRefreshTests : IDisposable
{
    private const string ExchangePath = "/v1/auth/token-exchange";
    private const string StreamPath   = "/v1/stream";

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero));

    public void Dispose() => _server.Stop();

    private sealed class Recorder : IStreamObserver
    {
        internal ConcurrentQueue<string> Fallbacks { get; } = new();
        public void OnConnected() { }
        public void OnDisconnected(Exception? cause) { }
        public void OnEvent(string eventName) { }
        public void OnReconnectAttempt(int attempt) { }
        public void OnFallback(string reason) => Fallbacks.Enqueue(reason);
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
    }

    private static string Session(string token) =>
        $$"""{"session_token":"{{token}}","token_type":"Bearer","expires_in":3600,"service_kind":"backend"}""";

    private void StubSync() => _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
        .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
            .WithBody("""{"synced_at":"2026-11-25T08:00:00Z","key_type":"wif","service_kind":"backend"}"""));

    private int _exchanges;

    /// <summary>The first exchange answers session-1, every later one <paramref name="later"/>.</summary>
    private void StubExchanges(int laterStatus, string later, TimeSpan? laterDelay = null)
        => _server.Given(Request.Create().WithPath(ExchangePath).UsingPost())
            .RespondWith(Response.Create().WithCallback(_ =>
            {
                var first = Interlocked.Increment(ref _exchanges) == 1;
                if (!first && laterDelay is { } d) Thread.Sleep(d);
                return new WireMock.ResponseMessage
                {
                    StatusCode  = first ? 200 : laterStatus,
                    Headers     = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("application/json") },
                    BodyData    = new WireMock.Util.BodyData
                    {
                        DetectedBodyType = WireMock.Types.BodyType.String,
                        BodyAsString     = first ? Session("session-1") : later,
                    },
                };
            }));

    private void StubStream(string body) => _server.Given(Request.Create().WithPath(StreamPath).UsingGet())
        .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "text/event-stream").WithBody(body));

    private Task<NexusClient> ClientAsync(string? apiKey = null, IStreamObserver? observer = null, HttpClient? http = null)
        => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = _server.Url!,
            ApiKey       = apiKey,
            TimeProvider = _time,
            Observer     = observer,
            HttpClient   = http,
            Wif          = new WifConfig
            {
                Enabled          = true,
                CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("an-oidc-token")),
            },
        }, TestContext.Current.CancellationToken);

    private int Requests(string path) => _server.LogEntries.Count(e => e.RequestMessage?.Path == path);

    private IEnumerable<string> StreamBearers() => _server.LogEntries
        .Where(e => e.RequestMessage?.Path == StreamPath)
        .Select(e => e.RequestMessage!.Headers!["Authorization"].ToString()!);

    [Fact]
    public async Task AuthExpiringAtTMinusFiveMinutesRenewsTheSession()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        StubExchanges(200, Session("session-2"));
        StubStream("event: auth_expiring\ndata: {}\n\n");
        await using var client = await ClientAsync();
        _time.Advance(TimeSpan.FromMinutes(55));

        client.ConnectStream();

        // The renewal runs at T-5m, inside the session's life, not at the 60 s refresh window.
        await Wait.UntilAsync(() => Volatile.Read(ref _exchanges) == 2, "the renewal on auth_expiring", ct);
        // WireMock ends the body, so the stream reconnects after its 1 s backoff; stepping
        // the clock per poll survives the timer being registered after a single advance.
        await Wait.UntilAsync(() => StreamBearers().Any(b => b.Contains("session-2", StringComparison.Ordinal)),
            "a stream request with the renewed session", ct,
            onPoll: () => _time.Advance(TimeSpan.FromSeconds(1)));
        Assert.StartsWith("Bearer session-1", StreamBearers().First(), StringComparison.Ordinal);
        Assert.Equal(2, Volatile.Read(ref _exchanges));
    }

    [Fact]
    public async Task RepeatedAuthExpiringWithinSixtySecondsRenewsOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        StubExchanges(200, Session("session-2"));
        StubStream("event: auth_expiring\ndata: {}\n\nevent: auth_expiring\ndata: {}\n\n");
        await using var client = await ClientAsync();
        _time.Advance(TimeSpan.FromMinutes(55));

        client.ConnectStream();
        await Wait.UntilAsync(() => Volatile.Read(ref _exchanges) == 2, "the renewal on the first auth_expiring", ct);
        await Task.Delay(300, ct);

        Assert.Equal(2, Volatile.Read(ref _exchanges));
    }

    [Fact]
    public async Task TokenExchange423HaltsTheStreamAndSetsServiceLocked()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        StubExchanges(423, """{"error":"service_locked"}""");
        StubStream("event: auth_expiring\ndata: {}\n\n");
        var observer = new Recorder();
        // An API key fallback must not mask a lockdown: it applies to the service, not the credential.
        await using var client = await ClientAsync(apiKey: TestKeys.ServiceKey, observer: observer);
        _time.Advance(TimeSpan.FromMinutes(55));

        client.ConnectStream();
        await Wait.UntilAsync(() => client.HaltReason == NexusHaltReason.ServiceLocked, "the lockdown from the refresh", ct);
        for (var i = 0; i < 30; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5, ct);
        }

        Assert.Equal(1, Requests(StreamPath));
        Assert.Contains(FallbackReason.ServiceLocked, observer.Fallbacks);
        _time.Advance(TimeSpan.FromMinutes(5));
        await Assert.ThrowsAsync<NexusServiceLockedException>(() => client.SyncAsync(ct));
    }

    [Fact]
    public async Task TokenExchange403EnvironmentDisabledPropagates()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        StubExchanges(403, """{"error":"environment_disabled"}""");
        await using var client = await ClientAsync(apiKey: TestKeys.ServiceKey);
        _time.Advance(TimeSpan.FromMinutes(59.5));

        await Assert.ThrowsAsync<NexusEnvironmentDisabledException>(() => client.SyncAsync(ct));
    }

    [Fact]
    public async Task CallerCancellationDuringExchangeIsOperationCanceled()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        StubExchanges(200, Session("session-2"), laterDelay: TimeSpan.FromSeconds(3));
        await using var client = await ClientAsync();
        _time.Advance(TimeSpan.FromMinutes(59.5));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SyncAsync(cancel.Token));
    }

    [Fact]
    public async Task AnHttpClientTimeoutIsStillAnExchangeFailure()
    {
        StubSync();
        _server.Given(Request.Create().WithPath(ExchangePath).UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(3)).WithBody(Session("s")));
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(200) };

        var ex = await Assert.ThrowsAsync<NexusInitException>(() => ClientAsync(http: http));

        Assert.IsType<NexusWifTokenExchangeFailedException>(ex.InnerException);
    }

    [Fact]
    public async Task AuthExpiringMovesAnOpenStreamOntoTheRenewedSession()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new AuthExpiringServer();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl      = server.BaseUrl,
            TimeProvider = _time,
            Wif          = new WifConfig
            {
                Enabled          = true,
                CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("an-oidc-token")),
            },
        }, ct);
        _time.Advance(TimeSpan.FromMinutes(55));

        client.ConnectStream();

        // The first connection stays open: only the renewal itself can start a second one.
        await Wait.UntilAsync(() => server.StreamBearers.Count >= 2, "a reconnect onto the renewed session", ct);
        Assert.Contains("session-1", server.StreamBearers.First(), StringComparison.Ordinal);
        Assert.Contains("session-2", server.StreamBearers.ElementAt(1), StringComparison.Ordinal);
        Assert.Equal(2, server.Exchanges);
    }
}
