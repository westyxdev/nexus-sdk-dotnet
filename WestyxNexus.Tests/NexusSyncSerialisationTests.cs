using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Concurrent syncs apply their responses one at a time, so a slow, older response
/// can never land after a newer one.
/// </summary>
public sealed class NexusSyncSerialisationTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private static string Body(string greeting) =>
        "{\"synced_at\":\"2026-11-11T08:00:00Z\",\"key_type\":\"sk\",\"configs\":{\"greeting\":{\"value\":\"" + greeting + "\",\"source\":\"service\"}}}";

    [Fact]
    public async Task ASlowOlderResponse_DoesNotOverwriteANewerOne()
    {
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .InScenario("order").WillSetStateTo("slow")
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithBody(Body("initial")));
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .InScenario("order").WhenStateIs("slow").WillSetStateTo("fast")
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromMilliseconds(600))
                .WithHeader("Content-Type", "application/json").WithBody(Body("old")));
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .InScenario("order").WhenStateIs("fast")
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithBody(Body("new")));

        var ct = TestContext.Current.CancellationToken;
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey,
        }, ct);

        var first = client.SyncAsync(ct);
        await Task.Delay(100, ct);
        var second = client.SyncAsync(ct);
        await Task.WhenAll(first, second);

        Assert.Equal("new", client.GetConfig("greeting").value?.GetString());
    }
}
