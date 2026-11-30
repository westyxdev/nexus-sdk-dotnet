using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The startup summary names what the first sync delivered, never a value; without a
/// logger factory it appears only when the environment variable asks for it.
/// </summary>
public sealed class NexusStartupSummaryTests : IDisposable
{
    private const string SecretValue = "s3cret-value-never-logged";

    private static readonly string Body = """
        {"synced_at":"2026-11-11T08:00:00Z","key_type":"sk",
         "configs":{"b.config":{"value":"x","source":"service"},"a.config":{"value":"y","source":"service"}},
         "secrets":{"DB_PASSWORD":{"value":"s3cret-value-never-logged","version":1,"type":"text","source":"service"}},
         "flags":{"new.checkout":{"is_active":true,"source":"service"}}}
        """;

    private readonly WireMockServer _server = WireMockServer.Start();

    public NexusStartupSummaryTests() =>
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithBody(Body));

    public void Dispose() => _server.Stop();

    [Fact]
    public async Task WithALoggerFactory_TheSummaryNamesEveryKindAndNoValue()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Information));
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey, LoggerFactory = factory,
        }, TestContext.Current.CancellationToken);

        var summary = Assert.Single(logs.Records, r => r.EventId == 3);
        Assert.Equal(LogLevel.Information, summary.Level);
        Assert.Contains("configs=[a.config, b.config]", summary.Message, StringComparison.Ordinal);
        Assert.Contains("secrets=[DB_PASSWORD]", summary.Message, StringComparison.Ordinal);
        Assert.Contains("flags=[new.checkout]", summary.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretValue, logs.Dump(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData(null, false)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    public void WithoutALoggerFactory_TheVariableDecides(string? value, bool written)
    {
        using var stderr = new StringWriter();
        StartupSummary.Report(Snapshot(), NullLogger.Instance, withoutLoggerFactory: true,
            name => name == NexusConfig.LogStartupEnvironmentVariable ? value : null, stderr);

        Assert.Equal(written, stderr.ToString().Contains("secrets=[DB_PASSWORD]", StringComparison.Ordinal));
        Assert.DoesNotContain(SecretValue, stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WithALoggerFactory_TheVariableWritesNothingExtra()
    {
        using var stderr = new StringWriter();
        StartupSummary.Report(Snapshot(), NullLogger.Instance, withoutLoggerFactory: false, _ => "1", stderr);

        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public void ALongList_IsCappedWithACount()
    {
        var keys = Enumerable.Range(0, StartupSummary.MaxNamesPerKind + 7).Select(i => $"k{i:D3}");

        var names = StartupSummary.Names(keys);

        Assert.EndsWith(", +7 more", names, StringComparison.Ordinal);
        Assert.Equal(StartupSummary.MaxNamesPerKind, names.Split(", ").Length - 1);
    }

    private static SyncSnapshot Snapshot() => new(
        "sk", "backend",
        new Dictionary<string, ConfigEntry> { ["a.config"] = new() },
        new Dictionary<string, SecretEntry> { ["DB_PASSWORD"] = new() { Value = SecretValue } },
        new Dictionary<string, FlagEntry> { ["new.checkout"] = new() },
        DateTimeOffset.UnixEpoch, null, []);
}
