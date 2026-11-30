using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The endpoint from <c>WESTYX_SERVICE_ENDPOINT</c> when <see cref="NexusConfig.BaseUrl"/> is empty,
/// through <see cref="NexusClient.CreateAsync(NexusConfig, CancellationToken)"/> and the DI registration.
/// </summary>
[Collection(WifEnvironmentCollection.Name)]
public sealed class ServiceEndpointTests : IDisposable
{
    private const string Variable = NexusConfig.ServiceEndpointEnvironmentVariable;

    private readonly string? _previous = Environment.GetEnvironmentVariable(Variable);
    private readonly WireMockServer _server = WireMockServer.Start();

    public ServiceEndpointTests()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    synced_at = "2026-09-30T10:00:00Z",
                    key_type  = "sk",
                    kind      = "backend",
                    configs   = new Dictionary<string, object> { ["greeting"] = new { value = "hello", source = "service" } },
                    secrets   = new Dictionary<string, object>(),
                    flags     = new Dictionary<string, object>(),
                }));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Variable, _previous);
        _server.Stop();
    }

    private static NexusConfig Keyed(string? baseUrl) => new() { BaseUrl = baseUrl, ApiKey = TestKeys.ServiceKey };

    private static Task<NexusClient> CreateAsync(NexusConfig config) =>
        NexusClient.CreateAsync(config, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TheVariableSuppliesAnEmptyBaseUrl_Trimmed(string? empty)
    {
        Environment.SetEnvironmentVariable(Variable, $"  {_server.Url}/  ");

        await using var client = await CreateAsync(Keyed(empty));

        Assert.Single(_server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync");
    }

    [Fact]
    public async Task TheFieldWins()
    {
        Environment.SetEnvironmentVariable(Variable, "https://elsewhere.invalid");

        await using var client = await CreateAsync(Keyed(_server.Url));

        Assert.Single(_server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync");
    }

    [Theory]
    [InlineData(null, "BaseUrl is required - set it or set WESTYX_SERVICE_ENDPOINT.")]
    [InlineData("   ", "BaseUrl is required - set it or set WESTYX_SERVICE_ENDPOINT.")]
    [InlineData("svc.westyx.dev", "Invalid WESTYX_SERVICE_ENDPOINT: 'svc.westyx.dev'.")]
    [InlineData("http://svc.westyx.dev", "WESTYX_SERVICE_ENDPOINT must use https")]
    public async Task VariableErrorsNameTheVariable(string? variable, string message)
    {
        Environment.SetEnvironmentVariable(Variable, variable);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => CreateAsync(Keyed(null)));

        Assert.StartsWith(message, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FieldErrorsNameTheField()
    {
        Environment.SetEnvironmentVariable(Variable, _server.Url);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => CreateAsync(Keyed("http://svc.westyx.dev")));

        Assert.StartsWith("BaseUrl must use https", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDiRegistrationAcceptsTheVariable()
    {
        Environment.SetEnvironmentVariable(Variable, _server.Url);
        var services = new ServiceCollection();
        services.AddWestyxNexus(o => o.ApiKey = TestKeys.ServiceKey);
        await using var provider = services.BuildServiceProvider();

        var (value, found) = provider.GetRequiredService<NexusClient>().GetConfig("greeting");

        Assert.True(found);
        Assert.Equal("hello", value!.Value.GetString());
    }

    [Fact]
    public void TheDiRegistrationNamesBothSourcesWhenNeitherIsSet()
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<ArgumentException>(() => services.AddWestyxNexus(o => o.ApiKey = TestKeys.ServiceKey));

        Assert.StartsWith(
            "NexusOptions.BaseUrl is required - set it or set WESTYX_SERVICE_ENDPOINT.", ex.Message, StringComparison.Ordinal);
    }
}
