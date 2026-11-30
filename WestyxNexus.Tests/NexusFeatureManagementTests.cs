using Microsoft.FeatureManagement;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Westyx.Nexus.FeatureManagement;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Covers the <c>Microsoft.FeatureManagement</c> bridge. An external developer
/// reported being unable to get Nexus flags working through FeatureManagement -
/// correctly, because no such integration existed.
/// </summary>
public sealed class NexusFeatureManagementTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;

    private readonly WireMockServer _server;

    public NexusFeatureManagementTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubFlags(object flags)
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
                    flags,
                }));
    }

    private Task<NexusClient> CreateClientAsync() => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = _server.Urls[0],
        ApiKey  = TestSKKey,
    });

    private static readonly Dictionary<string, object> TwoFlags = new()
    {
        ["new.checkout"] = new { is_active = true,  source = "service" },
        ["old.banner"]   = new { is_active = false, source = "service" },
    };

    // The same shape Microsoft's own provider gives `"Feature": true`, a single
    // AlwaysOn filter, so Nexus flags behave identically to configuration-defined ones.
    [Fact]
    public async Task ActiveFlag_MapsToAlwaysOnFilter()
    {
        StubFlags(TwoFlags);
        await using var client = await CreateClientAsync();
        var provider = new NexusFeatureDefinitionProvider(client);

        var definition = await provider.GetFeatureDefinitionAsync("new.checkout");

        Assert.NotNull(definition);
        Assert.Equal("new.checkout", definition.Name);
        var filter = Assert.Single(definition.EnabledFor);
        Assert.Equal("AlwaysOn", filter.Name);
    }

    // `"Feature": false` is an empty filter list, not a filter that says no.
    [Fact]
    public async Task InactiveFlag_MapsToNoFilters()
    {
        StubFlags(TwoFlags);
        await using var client = await CreateClientAsync();
        var provider = new NexusFeatureDefinitionProvider(client);

        var definition = await provider.GetFeatureDefinitionAsync("old.banner");

        Assert.NotNull(definition);
        Assert.Empty(definition.EnabledFor);
    }

    // An unknown feature is undefined, not disabled - the caller decides what
    // that means rather than silently getting `false`.
    [Fact]
    public async Task UnknownFlag_ReturnsNull()
    {
        StubFlags(TwoFlags);
        await using var client = await CreateClientAsync();
        var provider = new NexusFeatureDefinitionProvider(client);

        Assert.Null(await provider.GetFeatureDefinitionAsync("never.defined"));
    }

    [Fact]
    public async Task GetAllFeatureDefinitions_EnumeratesEveryCachedFlag()
    {
        StubFlags(TwoFlags);
        await using var client = await CreateClientAsync();
        var provider = new NexusFeatureDefinitionProvider(client);

        var names = new List<string>();
        await foreach (var definition in provider.GetAllFeatureDefinitionsAsync())
            names.Add(definition.Name);

        Assert.Equal(2, names.Count);
        Assert.Contains("new.checkout", names);
        Assert.Contains("old.banner", names);
    }

    // The definitions read the SDK's cache, so a flag flipped in the console reaches
    // IFeatureManager on the next sync with no restart.
    [Fact]
    public async Task DefinitionsFollowTheCache_AfterSync()
    {
        StubFlags(TwoFlags);
        await using var client = await CreateClientAsync();
        var provider = new NexusFeatureDefinitionProvider(client);

        Assert.Empty((await provider.GetFeatureDefinitionAsync("old.banner")).EnabledFor);

        _server.Reset();
        StubFlags(new Dictionary<string, object>
        {
            ["new.checkout"] = new { is_active = true, source = "service" },
            ["old.banner"]   = new { is_active = true, source = "service" },
        });
        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Single((await provider.GetFeatureDefinitionAsync("old.banner")).EnabledFor);
    }
}
