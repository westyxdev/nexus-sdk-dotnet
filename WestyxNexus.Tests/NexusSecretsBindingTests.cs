using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Covers <c>AddWestyxNexusSecrets&lt;T&gt;()</c> - the deliberate departure from
/// the ecosystem norm of serving secrets through <c>IConfiguration</c>.
/// </summary>
public sealed class NexusSecretsBindingTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;

    private readonly WireMockServer _server;

    public NexusSecretsBindingTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private sealed class StripeOptions
    {
        public string ApiKey { get; set; } = "";
        public string WebhookSecret { get; set; } = "";
    }

    private void StubSecrets(string apiKey, string webhookSecret)
    {
        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    synced_at = "2026-07-27T10:00:00Z",
                    key_type  = "sk",
                    kind      = "backend",
                    secrets   = new Dictionary<string, object>
                    {
                        ["stripe.api_key"]        = new { value = apiKey,        version = 1, source = "service" },
                        ["stripe.webhook_secret"] = new { value = webhookSecret, version = 1, source = "service" },
                        // A secret outside the prefix must not be bound.
                        ["postgres.password"]     = new { value = "not-stripe",  version = 1, source = "service" },
                    },
                }));
    }

    private Task<NexusClient> CreateClientAsync() => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = _server.Urls[0],
        ApiKey  = TestSKKey,
    });

    [Fact]
    public async Task AddWestyxNexusSecrets_BindsPrefixedSecretsToOptions()
    {
        StubSecrets("sk_live_abc", "whsec_xyz");
        await using var client = await CreateClientAsync();

        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        await using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<StripeOptions>>().Value;

        Assert.Equal("sk_live_abc", options.ApiKey);
        Assert.Equal("whsec_xyz",   options.WebhookSecret);
    }

    // Reachable through IOptions but never through the configuration tree, so
    // GetDebugView() and AsEnumerable() cannot surface it.
    [Fact]
    public async Task AddWestyxNexusSecrets_DoesNotPutSecretsInConfiguration()
    {
        StubSecrets("sk_live_MUST_NOT_APPEAR", "whsec_MUST_NOT_APPEAR");
        await using var client = await CreateClientAsync();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["unrelated"] = "value" })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        await using var sp = services.BuildServiceProvider();

        // Force the bind to happen.
        Assert.Equal("sk_live_MUST_NOT_APPEAR", sp.GetRequiredService<IOptions<StripeOptions>>().Value.ApiKey);

        var debugView = configuration.GetDebugView();
        Assert.DoesNotContain("MUST_NOT_APPEAR", debugView, StringComparison.Ordinal);
        Assert.DoesNotContain(
            configuration.AsEnumerable(),
            kv => kv.Value is not null && kv.Value.Contains("MUST_NOT_APPEAR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddWestyxNexusSecrets_IgnoresSecretsOutsideThePrefix()
    {
        StubSecrets("sk_live_abc", "whsec_xyz");
        await using var client = await CreateClientAsync();

        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        await using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<StripeOptions>>().Value;
        Assert.DoesNotContain("not-stripe", options.ApiKey, StringComparison.Ordinal);
        Assert.DoesNotContain("not-stripe", options.WebhookSecret, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddWestyxNexusSecrets_ReBindsAfterSync()
    {
        StubSecrets("sk_live_v1", "whsec_v1");
        await using var client = await CreateClientAsync();

        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        await using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<StripeOptions>>();
        Assert.Equal("sk_live_v1", monitor.CurrentValue.ApiKey);

        // Rotate the secret server-side and force a sync.
        _server.Reset();
        StubSecrets("sk_live_v2", "whsec_v2");
        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal("sk_live_v2", monitor.CurrentValue.ApiKey);
        Assert.Equal("whsec_v2",   monitor.CurrentValue.WebhookSecret);
    }

    // The post-sync notification must fan out: an application using both the
    // configuration provider and the secrets binder registers two subscribers, and one
    // replacing the other would lose live reload with no error anywhere.
    [Fact]
    public async Task SyncCallbacks_AreAdditive_NotLastWriterWins()
    {
        StubSecrets("sk_live_v1", "whsec_v1");
        await using var client = await CreateClientAsync();

        var first = 0;
        var second = 0;
        client.AddSyncCallback(() => Interlocked.Increment(ref first));
        client.AddSyncCallback(() => Interlocked.Increment(ref second));

        _server.Reset();
        StubSecrets("sk_live_v2", "whsec_v2");
        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, Volatile.Read(ref first));
        Assert.Equal(1, Volatile.Read(ref second));
    }

    // A throwing subscriber must not take down the others, nor fail the sync -
    // the cache is already updated by the time callbacks run.
    [Fact]
    public async Task SyncCallback_ThatThrows_DoesNotStopOthersOrFailTheSync()
    {
        StubSecrets("sk_live_v1", "whsec_v1");
        await using var client = await CreateClientAsync();

        var survivor = 0;
        client.AddSyncCallback(() => throw new InvalidOperationException("subscriber blew up"));
        client.AddSyncCallback(() => Interlocked.Increment(ref survivor));

        _server.Reset();
        StubSecrets("sk_live_v2", "whsec_v2");

        await client.SyncAsync(TestContext.Current.CancellationToken); // must not throw

        Assert.Equal(1, Volatile.Read(ref survivor));
        Assert.Equal("sk_live_v2", client.GetSecret("stripe.api_key"));
    }

    private sealed class OtherOptions
    {
        public string ApiKey { get; set; } = "";
    }

    [Fact]
    public async Task SnapshotResolutionsAcrossScopesRegisterOneCallback()
    {
        StubSecrets("sk_live_abc", "whsec_xyz");
        await using var client = await CreateClientAsync();
        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        await using var sp = services.BuildServiceProvider();

        for (var i = 0; i < 100; i++)
        {
            await using var scope = sp.CreateAsyncScope();
            Assert.Equal("sk_live_abc", scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<StripeOptions>>().Value.ApiKey);
        }

        Assert.Equal(1, client.SyncCallbackCountForTests);
    }

    [Fact]
    public async Task MonitorReloadsDoNotMultiplyCallbacks()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSecrets("sk_live_abc", "whsec_xyz");
        await using var client = await CreateClientAsync();
        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        await using var sp = services.BuildServiceProvider();
        var monitor = sp.GetRequiredService<IOptionsMonitor<StripeOptions>>();
        _ = monitor.CurrentValue;
        var changes = 0;
        using var registration = monitor.OnChange(_ => Interlocked.Increment(ref changes));

        for (var i = 0; i < 10; i++)
        {
            await client.SyncAsync(ct);
            _ = monitor.CurrentValue;
        }

        Assert.Equal(10, Volatile.Read(ref changes));
        Assert.Equal(1, client.SyncCallbackCountForTests);
    }

    [Fact]
    public async Task TwoBindingsAndTheConfigurationSourceRegisterTwoCallbacksOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSecrets("sk_live_abc", "whsec_xyz");
        await using var client = await CreateClientAsync();
        var configuration = new ConfigurationBuilder().AddWestyx(client).Build();
        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        services.AddWestyxNexusSecrets<OtherOptions>("stripe");
        await using var sp = services.BuildServiceProvider();
        var stripe = sp.GetRequiredService<IOptionsMonitor<StripeOptions>>();
        var other = sp.GetRequiredService<IOptionsMonitor<OtherOptions>>();
        _ = stripe.CurrentValue;
        _ = other.CurrentValue;
        int stripeChanges = 0, otherChanges = 0;
        using var r1 = stripe.OnChange(_ => Interlocked.Increment(ref stripeChanges));
        using var r2 = other.OnChange(_ => Interlocked.Increment(ref otherChanges));

        for (var i = 0; i < 5; i++)
        {
            await client.SyncAsync(ct);
            _ = stripe.CurrentValue;
            _ = other.CurrentValue;
        }

        Assert.Equal(2, client.SyncCallbackCountForTests);
        Assert.Equal(5, Volatile.Read(ref stripeChanges));
        Assert.Equal(5, Volatile.Read(ref otherChanges));
        GC.KeepAlive(configuration);
    }

    [Fact]
    public async Task DisposingTheContainerRemovesTheSignalSubscription()
    {
        StubSecrets("sk_live_abc", "whsec_xyz");
        await using var client = await CreateClientAsync();
        var services = new ServiceCollection();
        services.AddSingleton(client);
        services.AddWestyxNexusSecrets<StripeOptions>("stripe");
        var sp = services.BuildServiceProvider();
        _ = sp.GetRequiredService<IOptions<StripeOptions>>().Value;
        Assert.Equal(1, client.SyncCallbackCountForTests);

        // The container owns the signal, not the externally registered client.
        await sp.DisposeAsync();

        Assert.Equal(0, client.SyncCallbackCountForTests);
    }

    [Fact]
    public async Task ALateAttachAfterContainerDisposalDoesNotResubscribe()
    {
        StubSecrets("sk_live_abc", "whsec_xyz");
        await using var client = await CreateClientAsync();
        var signal = new Westyx.Nexus.DependencyInjection.NexusSecretsChangeSignal();
        signal.Attach(client);
        Assert.Equal(1, client.SyncCallbackCountForTests);

        signal.Dispose();
        signal.Attach(client); // a Configure racing the container's disposal

        Assert.Equal(0, client.SyncCallbackCountForTests);
    }
}
