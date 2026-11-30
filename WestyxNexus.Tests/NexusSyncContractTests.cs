using System.Net;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>Raw backend <c>/v1/sync</c> bodies, served byte for byte.</summary>
internal static class SyncFixtures
{
    internal static string Load(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", name));
}

/// <summary>
/// The backend v0.4.1 <c>/v1/sync</c> wire contract, pinned with bodies the backend's
/// own types produced. They are never parsed before the SDK sees them: a test-side
/// round trip through a parser would hide exactly the integer-precision loss under test.
/// </summary>
public sealed class NexusSyncContractTests : IDisposable
{
    private const string PublicKey = "wxp_testpublickey0000000000000000000000000000000000000000000";

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private Task<NexusClient> ServeAsync(string fixture, string apiKey = TestKeys.ServiceKey)
    {
        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithHeader("ETag", "\"contract-1\"")
                .WithBody(SyncFixtures.Load(fixture)));
        return NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = apiKey,
            Ttl     = TimeSpan.FromMinutes(5),
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SecretKeyFixtureKeepsIntegersAboveTwoToTheFiftyThreeExact()
    {
        await using var client = await ServeAsync("backend-sync-secret-key.json");

        var (snowflake, found) = client.GetConfig("snowflake");
        Assert.True(found);
        Assert.Equal("9007199254740993", snowflake!.Value.GetRawText());
        Assert.Equal(9007199254740993L, snowflake.Value.GetInt64());

        var (orderId, _) = client.GetConfig("order_id");
        Assert.Equal("12345678901234567890", orderId!.Value.GetRawText());
        Assert.Equal(12345678901234567890UL, orderId.Value.GetUInt64());

        var (nested, _) = client.GetConfig("big_in_obj");
        Assert.Equal("9007199254740993", nested!.Value.GetProperty("id").GetRawText());
    }

    [Fact]
    public async Task SecretKeyFixtureReportsBackendKindAndSecrets()
    {
        await using var client = await ServeAsync("backend-sync-secret-key.json");

        Assert.Equal(ServiceKind.Backend, client.Kind);
        Assert.Equal("s3cr3t-db-pass", client.GetSecret("db_password"));
        var certPath = client.GetSecretFilePath("tls_cert");
        Assert.NotNull(certPath);
        Assert.Equal("-----BEGIN CERTIFICATE-----\nMIIBfixture\n-----END CERTIFICATE-----\n",
            await File.ReadAllTextAsync(certPath, TestContext.Current.CancellationToken));
        Assert.True(client.GetFlag("checkout_v2"));
        var error = Assert.Single(client.SyncErrors);
        Assert.Equal("secret_not_set", error.Code);
    }

    [Fact]
    public async Task PublicKeyFixtureParsesTypedValues()
    {
        await using var client = await ServeAsync("backend-sync-public-key.json", PublicKey);

        Assert.Equal("frontend", client.KindName);
        Assert.Equal(JsonValueKind.Object, client.GetConfig("limits").value!.Value.ValueKind);
        Assert.Equal(JsonValueKind.Array,  client.GetConfig("tags").value!.Value.ValueKind);
        Assert.Equal(JsonValueKind.False,  client.GetConfig("require_mfa").value!.Value.ValueKind);
        Assert.Equal(JsonValueKind.Null,   client.GetConfig("nothing").value!.Value.ValueKind);
        Assert.Equal(8080, client.GetConfig("port").value!.Value.GetInt32());
        Assert.Equal("12345678901234567890", client.GetConfig("order_id").value!.Value.GetRawText());
        Assert.False(client.GetFlag("legacy", defaultValue: true));
    }

    [Fact]
    public async Task SparseWifFixtureNormalisesAbsentCollectionsToEmpty()
    {
        await using var client = await ServeAsync("backend-sync-wif-sparse.json");

        Assert.Empty(client.GetAllConfigs());
        Assert.Empty(client.GetAllFlags());
        Assert.Empty(client.SyncErrors);
        Assert.Equal(ServiceKind.Frontend, client.Kind);
    }

    [Fact]
    public async Task ConfigurationKeepsIntegersAboveTwoToTheFiftyThreeExact()
    {
        await using var client = await ServeAsync("backend-sync-secret-key.json");
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddWestyx(client).Build();

        Assert.Equal("9007199254740993", configuration["snowflake"]);
        Assert.Equal("12345678901234567890", configuration["order_id"]);
        Assert.Equal("9007199254740993", configuration["big_in_obj:id"]);
    }
}
