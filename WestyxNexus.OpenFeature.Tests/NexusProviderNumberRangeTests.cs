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
/// Raw JSON numbers through the scalar double and the structure resolutions: a value
/// a double cannot hold exactly is never reported as a successful double, and an
/// integer a double does hold exactly stays a number even when it does not fit an int.
/// </summary>
public sealed class NexusProviderNumberRangeTests : IDisposable
{
    private const string TestKey = "wxs_testsecretkey000000000000000000000000000000000000"; // nosemgrep: generic.secrets.security.detected-generic-secret.detected-generic-secret -- fake test key

    // Raw text, never built through a serializer: the point is the exact literal on the wire.
    private const string Sync = """
        {"synced_at":"2026-11-25T08:00:00Z","key_type":"sk","service_kind":"backend","configs":{
          "above53":{"value":9007199254740993,"source":"service"},
          "exact53":{"value":9007199254740992,"source":"service"},
          "aboveLong":{"value":12345678901234567890,"source":"service"},
          "longMin":{"value":-9223372036854775808,"source":"service"},
          "fraction":{"value":2.5,"source":"service"},
          "exponent":{"value":1e300,"source":"service"},
          "outsideInt":{"value":{"n":3000000000,"neg":-3000000000},"source":"service"},
          "big_in_obj":{"value":{"id":9007199254740993,"n":[1,2.5]},"source":"service"}
        }}
        """;

    private readonly WireMockServer _mock;
    private readonly NexusClient _client;
    private readonly NexusProvider _provider;

    public NexusProviderNumberRangeTests()
    {
        _mock = WireMockServer.Start();
        _mock.Given(Request.Create().WithPath("/v1/sync").UsingGet())
             .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(Sync));
        _client = NexusClient.CreateAsync(new NexusConfig { BaseUrl = _mock.Url!, ApiKey = TestKey }).GetAwaiter().GetResult();
        _provider = new NexusProvider(_client);
    }

    public void Dispose()
    {
        _client.Dispose();
        _mock.Stop();
    }

    [Theory]
    [InlineData("above53")]
    [InlineData("aboveLong")]
    [InlineData("longMin")]
    public async Task TheScalarDoubleResolutionRefusesAnInexactInteger(string key)
    {
        var result = await _provider.ResolveDoubleValueAsync(key, -1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ErrorType.TypeMismatch, result.ErrorType);
        Assert.Equal(-1, result.Value);
    }

    [Theory]
    [InlineData("exact53", 9007199254740992d)]
    [InlineData("fraction", 2.5d)]
    [InlineData("exponent", 1e300d)]
    public async Task AnExactDoubleIsResolved(string key, double expected)
    {
        var result = await _provider.ResolveDoubleValueAsync(key, -1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ErrorType.None, result.ErrorType);
        Assert.Equal(expected, result.Value);
    }

    [Fact]
    public async Task AnIntegerOutsideIntButExactAsADoubleStaysANumber()
    {
        var result = await _provider.ResolveStructureValueAsync("outsideInt", new Value(), cancellationToken: TestContext.Current.CancellationToken);
        var structure = result.Value.AsStructure!;

        Assert.True(structure.GetValue("n").IsNumber);
        Assert.Equal(3e9, structure.GetValue("n").AsDouble);
        Assert.Equal(-3e9, structure.GetValue("neg").AsDouble);
    }

    [Fact]
    public async Task TheContractFixtureStructureKeepsItsExactInteger()
    {
        var result = await _provider.ResolveStructureValueAsync("big_in_obj", new Value(), cancellationToken: TestContext.Current.CancellationToken);
        var structure = result.Value.AsStructure!;

        Assert.Equal("9007199254740993", structure.GetValue("id").AsString);
        var list = structure.GetValue("n").AsList!;
        Assert.Equal(1, list[0].AsInteger);
        Assert.Equal(2.5, list[1].AsDouble);
    }
}
