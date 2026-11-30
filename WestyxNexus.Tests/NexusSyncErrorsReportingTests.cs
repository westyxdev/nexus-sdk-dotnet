using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The <c>errors</c> array reaches the application: as <see cref="NexusClient.SyncErrors"/>,
/// and as one warning per omission the first time it appears.
/// </summary>
public sealed class NexusSyncErrorsReportingTests : IDisposable
{
    private const string WithOmission = """
        {"synced_at":"2026-11-11T08:00:00Z","key_type":"sk",
         "errors":[{"code":"secret_not_set","resource_type":"secret","key":"DB_PASSWORD","detail":"no value yet"}]}
        """;

    private const string WithTwoOmissions = """
        {"synced_at":"2026-11-11T08:01:00Z","key_type":"sk",
         "errors":[
          {"code":"secret_not_set","resource_type":"secret","key":"DB_PASSWORD","detail":"no value yet"},
          {"code":"config_unresolved_secret","resource_type":"config","key":"DATABASE_URL","secret":"DB_PASSWORD","detail":"not delivered"}]}
        """;

    private const string Clean = """{"synced_at":"2026-11-11T08:02:00Z","key_type":"sk"}""";

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void Respond(string body) =>
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithBody(body));

    private static int Warnings(CapturingLoggerProvider logs) =>
        logs.Records.Count(r => r.EventId == 14 && r.Level == LogLevel.Warning);

    [Fact]
    public async Task Omissions_AreExposed_AndWarnedOnceEach()
    {
        Respond(WithOmission);
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var ct = TestContext.Current.CancellationToken;
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey, LoggerFactory = factory,
        }, ct);

        var only = Assert.Single(client.SyncErrors);
        Assert.Equal(new NexusSyncError("secret_not_set", "secret", "DB_PASSWORD", null, "no value yet"), only);
        Assert.Equal(1, Warnings(logs));

        _server.Reset();
        Respond(WithTwoOmissions);
        await client.SyncAsync(ct);
        Assert.Equal(2, client.SyncErrors.Count);
        Assert.Equal("DB_PASSWORD", client.SyncErrors[1].Secret);
        Assert.Equal(2, Warnings(logs));

        _server.Reset();
        Respond(Clean);
        await client.SyncAsync(ct);
        Assert.Empty(client.SyncErrors);
        Assert.Equal(2, Warnings(logs));
    }

    [Fact]
    public async Task A304_KeepsTheList()
    {
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .InScenario("s").WillSetStateTo("again")
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("ETag", "\"v1\"")
                .WithHeader("Content-Type", "application/json").WithBody(WithOmission));
        _server.Given(Request.Create().WithPath("/v1/sync"))
            .InScenario("s").WhenStateIs("again")
            .RespondWith(Response.Create().WithStatusCode(304));
        var ct = TestContext.Current.CancellationToken;
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey,
        }, ct);

        await client.SyncAsync(ct);

        Assert.Single(client.SyncErrors);
    }

    [Fact]
    public async Task LogSyncErrorsFalse_KeepsTheListButLogsNothing()
    {
        Respond(WithOmission);
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!, ApiKey = TestKeys.ServiceKey, LoggerFactory = factory, LogSyncErrors = false,
        }, TestContext.Current.CancellationToken);

        Assert.Single(client.SyncErrors);
        Assert.Equal(0, Warnings(logs));
    }
}
