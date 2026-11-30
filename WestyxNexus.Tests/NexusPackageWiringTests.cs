using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement;
using System.Reflection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Covers wiring the packages <b>together</b>, which is the thing every other
/// test file assumes and none of them exercised.
///
/// <para>
/// The natural composition - <c>Configuration.AddWestyx(config)</c> for configs,
/// <c>AddWestyxNexusSecrets&lt;T&gt;()</c> for secrets,
/// <c>AddWestyxNexusFeatureManagement()</c> for flags - shares one client across all
/// three registrations. When a required call is missing, the DI exception names it
/// directly rather than reporting a generic missing <c>NexusClient</c> registration.
/// </para>
/// </summary>
public sealed class NexusPackageWiringTests : IDisposable
{
    private readonly WireMockServer _server;

    public NexusPackageWiringTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private sealed class MyOptions
    {
        public string TestConfig { get; set; } = "";
        public string TestSecret { get; set; } = "";
    }

    private void StubSync() => _server
        .Given(Request.Create().WithPath("/v1/sync").UsingGet())
        .RespondWith(Response.Create()
            .WithStatusCode(200)
            .WithHeader("Content-Type", "application/json")
            .WithBodyAsJson(new
            {
                synced_at = "2026-08-03T10:00:00Z",
                key_type  = "sk",
                kind      = "backend",
                configs   = new Dictionary<string, object>
                {
                    ["MyOptions.TestConfig"] = new { value = "config-value", source = "service" },
                },
                secrets   = new Dictionary<string, object>
                {
                    ["MyOptions.TestSecret"] = new { value = "secret-value", version = 1, source = "service" },
                    ["tls.cert"]             = new { value = "-----BEGIN CERT-----", version = 1, type = "file", source = "service" },
                },
                flags     = new Dictionary<string, object>
                {
                    ["MyFeature"] = new { is_active = true, source = "service" },
                },
            }));

    private NexusConfig Config() => new() { BaseUrl = _server.Urls[0], ApiKey = TestKeys.ServiceKey };

    private int SyncRequestCount() => _server.LogEntries.Count(
        e => e?.RequestMessage?.Path?.Contains("/v1/sync", StringComparison.Ordinal) == true);

    /// <summary>
    /// The developer's program, with the one call that makes it work. Configs and
    /// secrets land in the same POCO and the flag resolves - all from one client.
    /// </summary>
    [Fact]
    public async Task UnifiedEntryPoint_BindsConfigAndSecretIntoOnePocoAndServesFlags()
    {
        StubSync();

        var builder = Host.CreateApplicationBuilder();
        builder.AddWestyxNexus(Config(), enableStream: false);
        builder.Services.Configure<MyOptions>(builder.Configuration.GetSection("MyOptions"));
        builder.Services.AddWestyxNexusSecrets<MyOptions>("MyOptions");
        builder.Services.AddWestyxNexusFeatureManagement();

        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<MyOptions>>().Value;
        Assert.Equal("config-value", options.TestConfig);
        Assert.Equal("secret-value", options.TestSecret);

        Assert.True(await host.Services.GetRequiredService<IFeatureManager>().IsEnabledAsync("MyFeature"));

        // And the client itself is injectable, reading the same cache.
        Assert.True(host.Services.GetRequiredService<NexusClient>().GetFlag("MyFeature", defaultValue: false));
    }

    /// <summary>
    /// The composition above must cost exactly one sync. Two means the configuration
    /// source and the container are each running a client of their own.
    /// </summary>
    [Fact]
    public void UnifiedEntryPoint_SyncsOnce()
    {
        StubSync();

        var builder = Host.CreateApplicationBuilder();
        builder.AddWestyxNexus(Config(), enableStream: false);
        builder.Services.Configure<MyOptions>(builder.Configuration.GetSection("MyOptions"));
        builder.Services.AddWestyxNexusSecrets<MyOptions>("MyOptions");
        builder.Services.AddWestyxNexusFeatureManagement();

        using var host = builder.Build();
        _ = host.Services.GetRequiredService<IOptions<MyOptions>>().Value;

        Assert.Equal(1, SyncRequestCount());
    }

    /// <summary>
    /// Disposal is not decoration: an undisposed client keeps its SSE connection,
    /// its polling timer and its file-secret temp files. The temp file is the
    /// observable part.
    /// </summary>
    [Fact]
    public async Task UnifiedEntryPoint_DisposesTheClientWithTheHost()
    {
        StubSync();

        string filePath;
        var builder = Host.CreateApplicationBuilder();
        builder.AddWestyxNexus(Config(), enableStream: false);
        using (var host = builder.Build())
        {
            // StartAsync is what realises the owner singleton, which is what makes
            // the container responsible for disposing it.
            await host.StartAsync(TestContext.Current.CancellationToken);
            filePath = host.Services.GetRequiredService<NexusClient>().GetSecretFilePath("tls.cert")!;
            Assert.True(File.Exists(filePath));
            await host.StopAsync(TestContext.Current.CancellationToken);
        }

        Assert.False(File.Exists(filePath), "the host was disposed, so the client's secret file should be gone");
    }

    /// <summary>
    /// Registering a client twice is the exact failure the unified call exists to
    /// prevent, so it is an error rather than a silent winner.
    /// </summary>
    [Fact]
    public void UnifiedEntryPoint_RejectsASecondClientRegistration()
    {
        StubSync();

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddWestyxNexus(o => { o.BaseUrl = _server.Urls[0]; o.ApiKey = TestKeys.ServiceKey; });

        var ex = Assert.Throws<InvalidOperationException>(() => builder.AddWestyxNexus(Config()));

        Assert.Contains("builder.AddWestyxNexus(config)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("services.AddWestyxNexus", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The message a developer gets when the client is missing must name the call
    /// they need. "No service for type" is true and tells them nothing.
    /// </summary>
    [Fact]
    public void SecretsBinding_WithoutAClient_NamesTheCallToMake()
    {
        var services = new ServiceCollection();
        services.AddWestyxNexusSecrets<MyOptions>("MyOptions");
        using var sp = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(
            () => sp.GetRequiredService<IOptions<MyOptions>>().Value);

        Assert.Contains("AddWestyxNexusSecrets<MyOptions>()", ex.Message, StringComparison.Ordinal);
        Assert.Contains("builder.AddWestyxNexus(config)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("does not register the client", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("No service for type", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FeatureManagement_WithoutAClient_NamesTheCallToMake()
    {
        var services = new ServiceCollection();
        services.AddWestyxNexusFeatureManagement();
        using var sp = services.BuildServiceProvider();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sp.GetRequiredService<IFeatureManager>().IsEnabledAsync("MyFeature"));

        Assert.Contains("AddWestyxNexusFeatureManagement()", ex.Message, StringComparison.Ordinal);
        Assert.Contains("builder.AddWestyxNexus(config)", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("No service for type", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddWestyxNexus_FromNexusConfig_RegistersTheClient()
    {
        StubSync();

        var services = new ServiceCollection();
        services.AddWestyxNexus(Config());
        await using var sp = services.BuildServiceProvider();

        Assert.NotNull(sp.GetRequiredService<NexusClient>());
    }

    [Theory]
    [InlineData(nameof(NexusConfig.HttpClient))]
    [InlineData(nameof(NexusConfig.StreamHandler))]
    [InlineData(nameof(NexusConfig.PooledConnectionLifetime))]
    public void AddWestyxNexus_FromNexusConfig_RejectsWhatIHttpClientFactoryOwns(string property)
    {
        var config = property switch
        {
            nameof(NexusConfig.HttpClient)               => new NexusConfig { BaseUrl = _server.Urls[0], ApiKey = TestKeys.ServiceKey, HttpClient = new HttpClient() },
            nameof(NexusConfig.StreamHandler)            => new NexusConfig { BaseUrl = _server.Urls[0], ApiKey = TestKeys.ServiceKey, StreamHandler = new HttpClientHandler() },
            _                                            => new NexusConfig { BaseUrl = _server.Urls[0], ApiKey = TestKeys.ServiceKey, PooledConnectionLifetime = TimeSpan.FromMinutes(1) },
        };

        var ex = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddWestyxNexus(config));

        // Naming the property is what makes the rejection actionable.
        Assert.Contains(property, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Guards the mapping in the <see cref="NexusConfig"/> overload: every property
    /// must be either carried onto <c>NexusOptions</c> or deliberately rejected. A
    /// property added later fails this test rather than being dropped in silence.
    /// </summary>
    [Fact]
    public void AddWestyxNexus_FromNexusConfig_AccountsForEveryConfigProperty()
    {
        // Rejected: IHttpClientFactory owns some, and service-typed ones go into
        // the container directly instead of onto NexusOptions - see its remarks.
        var rejected = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(NexusConfig.HttpClient),
            nameof(NexusConfig.StreamHandler),
            nameof(NexusConfig.PooledConnectionLifetime),
            nameof(NexusConfig.LoggerFactory),
            nameof(NexusConfig.Observer),
            "Logger",
        };

        var carried = typeof(NexusOptions)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var unaccounted = typeof(NexusConfig)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .Where(name => !rejected.Contains(name) && !carried.Contains(name))
            .ToList();

        Assert.Empty(unaccounted);
    }
}
