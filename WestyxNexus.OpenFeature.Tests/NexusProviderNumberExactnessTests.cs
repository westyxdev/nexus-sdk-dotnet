using OpenFeature.Constant;
using OpenFeature.Model;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Westyx.Nexus.OpenFeature;
using Xunit;

namespace WestyxNexus.OpenFeature.Tests;

/// <summary>
/// A number inside a structure resolution must not come back altered.
/// <c>Value</c> carries an integer as a 32-bit <c>int</c>, so one that does not
/// fit is carried as its exact decimal text rather than as a lossy double.
/// </summary>
public sealed class NexusProviderNumberExactnessTests : IDisposable
{
    private const string TestKey = "wxs_testsecretkey000000000000000000000000000000000000"; // nosemgrep: generic.secrets.security.detected-generic-secret.detected-generic-secret -- fake test key
    private const long   Snowflake = 9007199254740993; // 2^53 + 1: the smallest integer a double cannot hold

    private static readonly object SyncPayload = new
    {
        synced_at = "2026-08-05T12:00:00Z",
        key_type  = "sk",
        kind      = "backend",
        configs = new Dictionary<string, object>
        {
            ["snowflake.scalar"] = new { value = Snowflake, source = "service" },
            ["obj.flat"]         = new { value = new { tenant = "acme", snowflake = Snowflake }, source = "service" },
            ["obj.nested"]       = new { value = new { outer = new { inner = new { snowflake = Snowflake } } }, source = "service" },
            ["arr.numbers"]      = new { value = new object[] { 1, Snowflake, 3 }, source = "service" },
            ["arr.objects"]      = new { value = new object[] { new { snowflake = Snowflake } }, source = "service" },
            ["obj.ordinary"]     = new { value = new { small = 3, fractional = 3.5, negative = -7 }, source = "service" },
            ["obj.negativebig"]  = new { value = new { snowflake = -Snowflake }, source = "service" },
            ["obj.exponent"]     = new { value = new { thousand = 1e3 }, source = "service" },
        },
        secrets = new Dictionary<string, object>(),
        flags   = new Dictionary<string, object>(),
    };

    private readonly WireMockServer _mock;
    private readonly NexusClient _client;
    private readonly NexusProvider _provider;

    public NexusProviderNumberExactnessTests()
    {
        _mock = WireMockServer.Start();
        _mock.Given(Request.Create().WithPath("/v1/sync").UsingGet())
             .RespondWith(Response.Create()
                 .WithStatusCode(200)
                 .WithHeader("Content-Type", "application/json")
                 .WithBodyAsJson(SyncPayload));

        _client = NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _mock.Url!,
            ApiKey  = TestKey,
        }).GetAwaiter().GetResult();

        _provider = new NexusProvider(_client);
    }

    public void Dispose()
    {
        _client.Dispose();
        _mock.Stop();
    }

    private async Task<Structure> ResolveStructureAsync(string key)
    {
        var result = await _provider.ResolveStructureValueAsync(key, new Value(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Reason.Static, result.Reason);
        Assert.Equal(ErrorType.None, result.ErrorType);
        var structure = result.Value.AsStructure;
        Assert.NotNull(structure);
        return structure!;
    }

    [Fact]
    public async Task AnOutOfRangeIntegerInAFlatObjectKeepsItsExactValue()
    {
        var structure = await ResolveStructureAsync("obj.flat");

        Assert.Equal("9007199254740993", structure.GetValue("snowflake").AsString);
        Assert.Equal("acme", structure.GetValue("tenant").AsString);
    }

    [Fact]
    public async Task AnOutOfRangeIntegerNestedTwoLevelsDeepKeepsItsExactValue()
    {
        var structure = await ResolveStructureAsync("obj.nested");

        var inner = structure.GetValue("outer").AsStructure!.GetValue("inner").AsStructure!;
        Assert.Equal("9007199254740993", inner.GetValue("snowflake").AsString);
    }

    [Fact]
    public async Task AnOutOfRangeIntegerInAnArrayKeepsItsExactValue()
    {
        var result = await _provider.ResolveStructureValueAsync("arr.numbers", new Value(), cancellationToken: TestContext.Current.CancellationToken);
        var list = result.Value.AsList;

        Assert.NotNull(list);
        Assert.Equal(3, list!.Count);
        Assert.Equal(1, list[0].AsInteger);
        Assert.Equal("9007199254740993", list[1].AsString);
        Assert.Equal(3, list[2].AsInteger);
    }

    [Fact]
    public async Task AnOutOfRangeIntegerInAnArrayOfObjectsKeepsItsExactValue()
    {
        var result = await _provider.ResolveStructureValueAsync("arr.objects", new Value(), cancellationToken: TestContext.Current.CancellationToken);
        var list = result.Value.AsList;

        Assert.NotNull(list);
        Assert.Equal("9007199254740993", list![0].AsStructure!.GetValue("snowflake").AsString);
    }

    [Fact]
    public async Task ANegativeOutOfRangeIntegerKeepsItsExactValue()
    {
        var structure = await ResolveStructureAsync("obj.negativebig");

        Assert.Equal("-9007199254740993", structure.GetValue("snowflake").AsString);
    }

    // The fix must not change values that were already correct.
    [Fact]
    public async Task OrdinaryNumbersAreUnchanged()
    {
        var structure = await ResolveStructureAsync("obj.ordinary");

        Assert.Equal(3, structure.GetValue("small").AsInteger);
        Assert.Null(structure.GetValue("small").AsString);

        Assert.Equal(3.5, structure.GetValue("fractional").AsDouble);
        Assert.Equal(-7, structure.GetValue("negative").AsInteger);
    }

    // An exponent form is exactly representable, so there is nothing to preserve
    // and it stays a double rather than becoming text.
    [Fact]
    public async Task AnExponentFormStaysANumber()
    {
        var structure = await ResolveStructureAsync("obj.exponent");

        Assert.Null(structure.GetValue("thousand").AsString);
        Assert.Equal(1000d, structure.GetValue("thousand").AsDouble);
    }

    // The two paths answer differently on purpose: a scalar caller asked for an
    // int and cannot have one, so the resolution fails rather than changing type.
    [Fact]
    public async Task TheScalarIntegerResolutionStillReportsATypeMismatch()
    {
        var result = await _provider.ResolveIntegerValueAsync("snowflake.scalar", 0, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ErrorType.TypeMismatch, result.ErrorType);
        Assert.Equal(0, result.Value);
    }
}
