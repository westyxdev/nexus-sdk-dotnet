using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// A configuration value that cannot be meant is rejected at construction,
/// naming the option, rather than quietly replaced with a default.
/// </summary>
public sealed class NexusConfigValidationTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;

    private readonly WireMockServer _server;

    public NexusConfigValidationTests()
    {
        _server = WireMockServer.Start();
        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(new
                   {
                       synced_at = "2026-08-05T10:00:00Z",
                       key_type  = "sk",
                       kind      = "backend",
                   }));
    }

    public void Dispose() => _server.Stop();

    // NexusConfig is a sealed class, not a record, so each case is built whole.
    private NexusConfig Config(
        TimeSpan? ttl = null,
        TimeSpan? idle = null,
        TimeSpan? connect = null,
        TimeSpan? lifetime = null,
        int[]? cooldown = null) => new()
        {
            BaseUrl                  = _server.Url!,
            ApiKey                   = TestSKKey,
            Ttl                      = ttl,
            StreamIdleTimeout        = idle,
            StreamConnectTimeout     = connect,
            PooledConnectionLifetime = lifetime,
            SseReconnectCooldown     = cooldown,
        };

    private async Task<NexusConfigException> RejectsAsync(NexusConfig config) =>
        await Assert.ThrowsAsync<NexusConfigException>(() => NexusClient.CreateAsync(config));

    public static TheoryData<TimeSpan> NonPositiveDurations =>
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(-1),
        TimeSpan.FromHours(-3),
    ];

    [Theory]
    [MemberData(nameof(NonPositiveDurations))]
    public async Task ANonPositiveTtlIsRejected(TimeSpan ttl)
    {
        var ex = await RejectsAsync(Config(ttl: ttl));

        Assert.Equal(nameof(NexusConfig.Ttl), ex.Option);
        Assert.Contains("must be positive", ex.Message);
    }

    [Theory]
    [MemberData(nameof(NonPositiveDurations))]
    public async Task ANonPositiveStreamIdleTimeoutIsRejected(TimeSpan idle)
    {
        var ex = await RejectsAsync(Config(idle: idle));

        Assert.Equal(nameof(NexusConfig.StreamIdleTimeout), ex.Option);
    }

    [Theory]
    [MemberData(nameof(NonPositiveDurations))]
    public async Task ANonPositiveStreamConnectTimeoutIsRejected(TimeSpan connect)
    {
        var ex = await RejectsAsync(Config(connect: connect));

        Assert.Equal(nameof(NexusConfig.StreamConnectTimeout), ex.Option);
    }

    [Theory]
    [MemberData(nameof(NonPositiveDurations))]
    public async Task ANonPositivePooledConnectionLifetimeIsRejected(TimeSpan lifetime)
    {
        var ex = await RejectsAsync(Config(lifetime: lifetime));

        Assert.Equal(nameof(NexusConfig.PooledConnectionLifetime), ex.Option);
    }

    // null keeps meaning "use the default" - that is a real, expressible intent,
    // and only the unmeanable values are rejected.
    [Fact]
    public async Task NullsStillTakeTheDefaults()
    {
        await using var client = await NexusClient.CreateAsync(Config(), TestContext.Current.CancellationToken);

        Assert.Equal(5, client.ResolvePollingSchedule().Length);
    }

    [Fact]
    public async Task PositiveValuesAreAccepted()
    {
        await using var client = await NexusClient.CreateAsync(Config(
            ttl: TimeSpan.FromSeconds(5),
            idle: TimeSpan.FromSeconds(30),
            connect: TimeSpan.FromSeconds(3),
            cooldown: [1, 2, 3]), TestContext.Current.CancellationToken);

        Assert.Equal(3, client.ResolvePollingSchedule().Length);
    }

    [Fact]
    public void ValidationIsIndependentOfTheNetwork()
    {
        // ValidateConfig is pure, so the rejection does not depend on a reachable
        // backend - the mistake is reported before anything is attempted.
        var ex = Assert.Throws<NexusConfigException>(() =>
            NexusClient.ValidateConfig(new NexusConfig
            {
                BaseUrl = "https://unreachable.invalid",
                ApiKey  = TestSKKey,
                Ttl     = TimeSpan.Zero,
            }));

        Assert.Equal(nameof(NexusConfig.Ttl), ex.Option);
    }
}
