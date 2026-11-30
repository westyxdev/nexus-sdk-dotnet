using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The server leaves out a secret that has no value and a config whose secret reference does not
/// resolve, and reports both in a top-level <c>errors</c> array.
/// </summary>
public sealed class NexusSyncOmissionsTests : IDisposable
{
    private const string Everything = """
        {"synced_at":"2026-10-03T08:00:00Z","key_type":"sk",
         "configs":{"DATABASE_URL":{"value":"postgres://db/app","source":"service"}},
         "secrets":{"DB_PASSWORD":{"value":"s3cret","version":1,"type":"text","source":"service"}}}
        """;

    private const string Omissions = """
        {"synced_at":"2026-10-03T08:01:00Z","key_type":"sk",
         "errors":[
          {"code":"config_unresolved_secret","resource_type":"config","key":"DATABASE_URL","secret":"DB_PASSWORD","detail":"not delivered"},
          {"code":"secret_not_set","resource_type":"secret","key":"DB_PASSWORD","detail":"no value yet"}]}
        """;

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    [Fact]
    public async Task OmittedValuesAreDropped_AndTheErrorsArrayIsAccepted()
    {
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .InScenario("omissions").WillSetStateTo("second")
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithHeader("ETag", "\"v1\"").WithBody(Everything));
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .InScenario("omissions").WhenStateIs("second")
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithHeader("ETag", "\"v2\"").WithBody(Omissions));

        var ct = TestContext.Current.CancellationToken;
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestKeys.ServiceKey,
        }, ct);

        Assert.Equal("s3cret", client.GetSecret("DB_PASSWORD"));
        Assert.True(client.GetConfig("DATABASE_URL").found);

        await client.SyncAsync(ct);

        Assert.Throws<NexusSecretNotFoundException>(() => client.GetSecret("DB_PASSWORD"));
        Assert.False(client.GetConfig("DATABASE_URL").found);
    }
}
