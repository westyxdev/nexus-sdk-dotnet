using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Who owns which HTTP client: the SDK disposes exactly what it created, the
/// dependency-injection path takes a fresh factory client per request so handler
/// rotation and per-name configuration apply, and a configuration root disposes
/// the client its source created.
/// </summary>
[Collection(WifEnvironmentCollection.Name)]
public sealed class NexusHttpOwnershipTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubSync(int status = 200) => _server
        .Given(Request.Create().WithPath("/v1/sync").UsingGet())
        .RespondWith(Response.Create().WithStatusCode(status)
            .WithHeader("Content-Type", "application/json")
            .WithBodyAsJson(new
            {
                synced_at    = "2026-11-25T10:00:00Z",
                key_type     = "sk",
                service_kind = "backend",
                configs      = new Dictionary<string, object> { ["app.name"] = new { value = "x", source = "service" } },
            }));

    [Fact]
    public async Task TheStreamClientTheSdkCreatedIsDisposedWithAConsumerHttpClient()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        using var http = new HttpClient();
        HttpClientSource? stream = null;
        var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl    = _server.Url!,
            ApiKey     = TestKeys.ServiceKey,
            HttpClient = http,
            HttpSourcesCreatedForTests = (_, s) => stream = s,
        }, ct);

        client.Dispose();

        Assert.NotNull(stream);
        Assert.True(stream.IsDisposed, "the SDK-created stream client outlived the client");
        using var response = await http.GetAsync(new Uri(_server.Url + "/v1/sync"), ct);
        Assert.True(response.IsSuccessStatusCode, "the consumer's HttpClient was disposed");
    }

    [Fact]
    public async Task InitFailureDisposesTheSdkOwnedStreamClient()
    {
        StubSync(status: 500);
        using var http = new HttpClient();
        HttpClientSource? stream = null;

        await Assert.ThrowsAsync<NexusInitException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl    = _server.Url!,
            ApiKey     = TestKeys.ServiceKey,
            HttpClient = http,
            HttpSourcesCreatedForTests = (_, s) => stream = s,
        }, TestContext.Current.CancellationToken));

        Assert.NotNull(stream);
        Assert.True(stream.IsDisposed);
    }

    [Fact]
    public async Task DiPathCreatesAFactoryClientPerRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        var created = 0;
        var services = new ServiceCollection();
        services.AddWestyxNexus(o => { o.BaseUrl = _server.Url!; o.ApiKey = TestKeys.ServiceKey; o.EnableStream = false; });
        // Configure actions run once per CreateClient; IHttpMessageHandlerFactory is not consulted by it.
        services.AddHttpClient(NexusHttpClientNames.Sync).ConfigureHttpClient(_ => Interlocked.Increment(ref created));
        await using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<NexusClient>();
        var afterInit = Volatile.Read(ref created);

        for (var i = 0; i < 3; i++) await client.SyncAsync(ct);

        Assert.Equal(afterInit + 3, Volatile.Read(ref created));
    }

    [Fact]
    public async Task StreamConfigureHttpClientApplies()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        _server.Given(Request.Create().WithPath("/v1/stream").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "text/event-stream").WithBody(": keepalive\n\n"));
        var services = new ServiceCollection();
        services.AddWestyxNexus(o => { o.BaseUrl = _server.Url!; o.ApiKey = TestKeys.ServiceKey; o.EnableStream = false; });
        services.AddHttpClient(NexusHttpClientNames.Stream).ConfigureHttpClient(c => c.DefaultRequestHeaders.Add("X-Test", "1"));
        await using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<NexusClient>();

        client.ConnectStream();

        await Wait.UntilAsync(() => _server.LogEntries.Any(e =>
            e.RequestMessage is { Path: "/v1/stream", Headers: { } h } && h.TryGetValue("X-Test", out var v) && v is not null && v.Contains("1")),
            "a stream request carrying the per-name header", ct);
    }

    [Fact]
    public async Task AddWestyxNexusWithLoggerFactoryDoesNotReplaceTheHostFactory()
    {
        StubSync();
        var mine = new CapturingLoggerProvider();
        using var sdkFactory = LoggerFactory.Create(b => b.AddProvider(mine).SetMinimumLevel(LogLevel.Trace));
        var hostLogs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(hostLogs).SetMinimumLevel(LogLevel.Trace));
        services.AddWestyxNexus(new NexusConfig
        {
            BaseUrl       = _server.Url!,
            ApiKey        = TestKeys.ServiceKey,
            LoggerFactory = sdkFactory,
            Observer      = new NoopObserver(),
        });
        await using var sp = services.BuildServiceProvider();
        _ = sp.GetRequiredService<NexusClient>();

        Assert.NotSame(sdkFactory, sp.GetRequiredService<ILoggerFactory>());
        Assert.Null(sp.GetService<IStreamObserver>());
        Assert.Contains(mine.Records, r => r.Category.StartsWith("Westyx.Nexus", StringComparison.Ordinal));
        Assert.DoesNotContain(hostLogs.Records, r => r.Category.StartsWith("Westyx.Nexus", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisposingTheConfigurationRootDisposesTheClientItCreated()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        var root = new ConfigurationBuilder()
            .AddWestyx(new NexusConfig { BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey }, enableStream: false)
            .Build();
        var created = root.Providers.OfType<NexusConfigurationProvider>().Single().ClientForTests;

        ((IDisposable)root).Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => created.SyncAsync(ct));
    }

    [Fact]
    public async Task DisposingTheConfigurationRootLeavesAnExistingClientAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        await using var client = await NexusClient.CreateAsync(
            new NexusConfig { BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey }, ct);
        var root = new ConfigurationBuilder().AddWestyx(client).Build();

        ((IDisposable)root).Dispose();

        await client.SyncAsync(ct);
        Assert.Equal(0, client.SyncCallbackCountForTests);
    }

    private sealed class NoopObserver : IStreamObserver
    {
        public void OnConnected() { }
        public void OnDisconnected(Exception? cause) { }
        public void OnEvent(string eventName) { }
        public void OnReconnectAttempt(int attempt) { }
        public void OnFallback(string reason) { }
        public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
    }

    [Fact]
    public async Task AWifConfigurationFailureDisposesTheSdkOwnedClients()
    {
        HttpClientSource? sync = null, stream = null;

        await Assert.ThrowsAnyAsync<NexusException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            Wif     = new WifConfig { Enabled = true, Provider = WifProvider.Developer },
            HttpSourcesCreatedForTests = (s1, s2) => { sync = s1; stream = s2; },
        }, "/nonexistent-dev-dir", TestContext.Current.CancellationToken));

        if (sync is not null)
        {
            Assert.True(sync.IsDisposed);
            Assert.True(stream!.IsDisposed);
        }
    }

    [Fact]
    public async Task StartTtlRefreshRacingDisposeNeverThrows()
    {
        StubSync();
        for (var i = 0; i < 100; i++)
        {
            var client = await NexusClient.CreateAsync(
                new NexusConfig { BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey }, TestContext.Current.CancellationToken);
            var dispose = Task.Run(client.Dispose, TestContext.Current.CancellationToken);
            client.StartTtlRefresh();
            await dispose;
            client.StartTtlRefresh();

            // Nothing started after disposal, and whatever raced it has drained.
            await Wait.UntilAsync(() => client.ActiveOperationsForTests == 0, "the race to drain", TestContext.Current.CancellationToken);
            Assert.Equal(0, client.ActiveOperationsForTests);
        }
    }
}
