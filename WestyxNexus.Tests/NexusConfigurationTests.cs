using Microsoft.Extensions.Configuration;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

public sealed class NexusConfigurationTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;
    private const string SyncPath  = "/v1/sync";

    private readonly WireMockServer _server;

    public NexusConfigurationTests()
    {
        _server = WireMockServer.Start();
    }

    public void Dispose() => _server.Stop();

    private NexusConfig MakeConfig() => new()
    {
        BaseUrl = _server.Urls[0],
        ApiKey  = TestSKKey,
    };

    private void RegisterSync(object payload)
    {
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(payload));
    }

    // ── AddWestyx exposes configs ─────────────────────────────────────────────

    [Fact]
    public void AddWestyx_ExposesAllNexusConfigs()
    {
        RegisterSync(new
        {
            synced_at = "2026-06-12T10:00:00Z",
            key_type  = "sk",
            configs   = new Dictionary<string, object>
            {
                ["database.host"] = new { value = "localhost", source = "service" },
                ["api.timeout"]   = new { value = 30,          source = "service" },
                ["feature.on"]    = new { value = true,        source = "service" },
                ["feature.off"]   = new { value = false,       source = "service" },
            },
        });

        var configuration = new ConfigurationBuilder()
            .AddWestyx(MakeConfig(), enableStream: false)
            .Build();

        Assert.Equal("localhost", configuration["database.host"]);
        Assert.Equal("30",        configuration["api.timeout"]);
        Assert.Equal("True",      configuration["feature.on"]);
        Assert.Equal("False",     configuration["feature.off"]);
    }

    // ── JSON object value flattens into child keys ────────────────────────────

    [Fact]
    public void AddWestyx_JsonObjectValue_FlattensIntoChildKeys()
    {
        RegisterSync(new
        {
            synced_at = "2026-06-12T10:00:00Z",
            key_type  = "sk",
            configs   = new Dictionary<string, object>
            {
                ["service.options"] = new
                {
                    value  = new { retries = 3, timeout = 500 },
                    source = "service",
                },
            },
        });

        var configuration = new ConfigurationBuilder()
            .AddWestyx(MakeConfig(), enableStream: false)
            .Build();

        Assert.Equal("3",   configuration["service:options:retries"]);
        Assert.Equal("500", configuration["service:options:timeout"]);
    }

    // ── Dotted keys navigate as sections ──────────────────────────────────────

    // IConfiguration's separator is ':', so a dotted key left flat makes
    // GetSection("database") empty and Configure<T>() bind nothing.
    [Fact]
    public void AddWestyx_DottedKeys_AreSectionNavigable()
    {
        RegisterSync(new
        {
            synced_at = "2026-06-12T10:00:00Z",
            key_type  = "sk",
            configs   = new Dictionary<string, object>
            {
                ["database.host"] = new { value = "localhost", source = "service" },
                ["database.port"] = new { value = 5432,        source = "service" },
            },
        });

        var configuration = new ConfigurationBuilder()
            .AddWestyx(MakeConfig(), enableStream: false)
            .Build();

        var section = configuration.GetSection("database");
        Assert.True(section.Exists());
        Assert.Equal("localhost", section["host"]);
        Assert.Equal("5432",      section["port"]);

        var settings = section.Get<DatabaseSettings>();
        Assert.NotNull(settings);
        Assert.Equal("localhost", settings.Host);
        Assert.Equal(5432,        settings.Port);

        // The flat form must keep resolving for code already reading it.
        Assert.Equal("localhost", configuration["database.host"]);
    }

    // ── Arrays bind to a collection ───────────────────────────────────────────

    [Fact]
    public void AddWestyx_JsonArrayValue_BindsToList()
    {
        RegisterSync(new
        {
            synced_at = "2026-06-12T10:00:00Z",
            key_type  = "sk",
            configs   = new Dictionary<string, object>
            {
                ["cors.origins"] = new
                {
                    value  = new[] { "https://a.example", "https://b.example" },
                    source = "service",
                },
            },
        });

        var configuration = new ConfigurationBuilder()
            .AddWestyx(MakeConfig(), enableStream: false)
            .Build();

        Assert.Equal("https://a.example", configuration["cors:origins:0"]);

        var origins = configuration.GetSection("cors:origins").Get<List<string>>();
        Assert.NotNull(origins);
        Assert.Equal(new[] { "https://a.example", "https://b.example" }, origins);
    }

    private sealed class DatabaseSettings
    {
        public string Host { get; set; } = "";
        public int Port { get; set; }
    }

    // ── Sync callback triggers provider reload ────────────────────────────────

    [Fact]
    public async Task SyncAsync_WhenDataChanges_TriggersProviderReload()
    {
        // First call: initial sync returning "old" value.
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .InScenario("reload")
            .WillSetStateTo("synced")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    synced_at = "2026-06-12T10:00:00Z",
                    key_type  = "sk",
                    configs   = new Dictionary<string, object>
                    {
                        ["api.url"] = new { value = "https://old.example.com", source = "service" },
                    },
                }));

        // Second call: updated value (no ETag so the server always returns 200).
        _server
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
            .InScenario("reload")
            .WhenStateIs("synced")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    synced_at = "2026-06-12T10:01:00Z",
                    key_type  = "sk",
                    configs   = new Dictionary<string, object>
                    {
                        ["api.url"] = new { value = "https://new.example.com", source = "service" },
                    },
                }));

        var client   = await NexusClient.CreateAsync(MakeConfig(), TestContext.Current.CancellationToken);
        var provider = new NexusConfigurationProvider(client, includeSecrets: false);
        client.AddSyncCallback(provider.Refresh);
        provider.Load();

        // Capture the reload token before triggering sync.
        var reloaded = false;
        provider.GetReloadToken().RegisterChangeCallback(_ => reloaded = true, null);

        // Verify initial state.
        provider.TryGet("api.url", out var before);
        Assert.Equal("https://old.example.com", before);

        // Trigger sync - simulates what SSE does after receiving an event.
        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.True(reloaded, "Provider should have fired OnReload after sync with new data.");
        provider.TryGet("api.url", out var after);
        Assert.Equal("https://new.example.com", after);
    }

    // ── Pre-created client overload ───────────────────────────────────────────

    [Fact]
    public async Task AddWestyx_PreCreatedClient_ExposesConfigs()
    {
        RegisterSync(new
        {
            synced_at = "2026-06-12T10:00:00Z",
            key_type  = "sk",
            configs   = new Dictionary<string, object>
            {
                ["app.name"] = new { value = "nexus-test", source = "service" },
            },
        });

        var client = await NexusClient.CreateAsync(MakeConfig(), TestContext.Current.CancellationToken);

        var configuration = new ConfigurationBuilder()
            .AddWestyx(client, enableStream: false)
            .Build();

        Assert.Equal("nexus-test", configuration["app.name"]);
    }

    [Fact]
    public async Task RebuildingConfigurationSourcesKeepsOneProviderSubscription()
    {
        RegisterSync(new { synced_at = "2026-06-12T10:00:00Z", key_type = "sk", configs = new Dictionary<string, object>
        {
            ["app.name"] = new { value = "nexus-test", source = "service" },
        } });
        await using var client = await NexusClient.CreateAsync(MakeConfig(), TestContext.Current.CancellationToken);
        using var manager = new ConfigurationManager();
        manager.AddWestyx(client);

        for (var i = 0; i < 10; i++)
        {
            var extra = new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource();
            manager.Sources.Add(extra);
            manager.Sources.Remove(extra); // forces every provider to be rebuilt
        }

        Assert.Equal(1, client.SyncCallbackCountForTests);
        Assert.Equal("nexus-test", manager["app.name"]);
    }

    private sealed class CheckoutOptions
    {
        public string Currency { get; set; } = "";
        public int MaxItems { get; set; }
    }

    [Fact]
    public async Task AddWestyx_NormalizesSnakeCaseKeysToPascalCase_AndPrefersExplicitLiteral()
    {
        RegisterSync(new
        {
            synced_at = "2026-11-28T08:00:00Z",
            key_type  = "sk",
            configs   = new Dictionary<string, object>
            {
                ["checkout.currency"]  = new { value = "EUR", source = "service" },
                ["checkout.max_items"] = new { value = 5, source = "service" },
                ["override.max_items"] = new { value = 10, source = "service" },
                ["override.MaxItems"]  = new { value = 99, source = "service" },
            },
        });

        await using var client = await NexusClient.CreateAsync(MakeConfig(), TestContext.Current.CancellationToken);
        var configuration = new ConfigurationBuilder()
            .AddWestyx(client, enableStream: false)
            .Build();

        var checkout = configuration.GetSection("checkout").Get<CheckoutOptions>();
        Assert.NotNull(checkout);
        Assert.Equal("EUR", checkout.Currency);
        Assert.Equal(5, checkout.MaxItems);
        // Literal snake_case and dotted keys still resolve
        Assert.Equal("5", configuration["checkout:max_items"]);
        Assert.Equal("5", configuration["checkout.max_items"]);
        // Explicit literal key wins over generated PascalCase alias
        Assert.Equal("99", configuration["override:MaxItems"]);
        Assert.Equal("10", configuration["override:max_items"]);
    }

    [Fact]
    public async Task AddWestyx_IncludeSecretsAndEdgeCases_NormalizedAndPrecedencePreserved()
    {
        RegisterSync(new
        {
            synced_at = "2026-11-28T08:00:00Z",
            key_type  = "sk",
            configs   = new Dictionary<string, object>
            {
                ["Secrets.ApiKey"] = new { value = "from-config", source = "service" },
                ["a.__"]           = new { value = "sep-only", source = "service" },
                ["items"]          = new { value = new[] { new { max_count = 7 } }, source = "service" },
                ["routes.my-svc"]  = new { value = "https://svc.local", source = "service" },
            },
            secrets   = new Dictionary<string, object>
            {
                ["api_key"] = new { value = "from-secret", type = "text", version = 1, source = "service" },
            },
        });

        await using var client = await NexusClient.CreateAsync(MakeConfig(), TestContext.Current.CancellationToken);
        var configuration = new ConfigurationBuilder()
            .AddWestyx(client, enableStream: false, includeSecrets: true)
            .Build();

        // Secret alias takes precedence over colliding config key under Secrets:
        Assert.Equal("from-secret", configuration["Secrets:ApiKey"]);
        Assert.Equal("from-secret", configuration["Secrets:api_key"]);
        // Separator-only segment is preserved untouched rather than collapsing to empty
        Assert.Equal("sep-only", configuration["a:__"]);
        // Nested array object properties normalize to PascalCase
        Assert.Equal("7", configuration["items:0:MaxCount"]);
        Assert.Equal("7", configuration["items:0:max_count"]);
        // Section enumeration includes both literal and PascalCase alias (documented behavior)
        var routes = configuration.GetSection("routes").Get<Dictionary<string, string>>();
        Assert.NotNull(routes);
        Assert.Equal("https://svc.local", routes["my-svc"]);
        Assert.Equal("https://svc.local", routes["MySvc"]);
    }
}
