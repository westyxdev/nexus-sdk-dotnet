using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Unit tests for the SSE reconnect cooldown schedule helpers
/// (<see cref="NexusClient.ResolvePollingSchedule"/> and
/// <see cref="NexusClient.PollingScheduleAt"/>).
/// </summary>
public sealed class NexusPollingScheduleTests
{
    // ── PollingScheduleAt (static, no client needed) ──────────────────────────

    [Fact]
    public void PollingScheduleAt_AttemptZero_ReturnsFirst()
    {
        var schedule = new[]
        {
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(20),
        };

        var result = NexusClient.PollingScheduleAt(schedule, 0);

        Assert.Equal(TimeSpan.FromMinutes(5), result);
    }

    [Fact]
    public void PollingScheduleAt_AttemptWithinBounds_ReturnsCorrectSlot()
    {
        var schedule = new[]
        {
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(20),
        };

        Assert.Equal(TimeSpan.FromMinutes(5),  NexusClient.PollingScheduleAt(schedule, 0));
        Assert.Equal(TimeSpan.FromMinutes(10), NexusClient.PollingScheduleAt(schedule, 1));
        Assert.Equal(TimeSpan.FromMinutes(20), NexusClient.PollingScheduleAt(schedule, 2));
    }

    [Fact]
    public void PollingScheduleAt_AttemptBeyondEnd_ClampsToLast()
    {
        var schedule = new[]
        {
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(60),
        };

        // attempt 100 is way beyond the array - should stay at last entry (60 min).
        Assert.Equal(TimeSpan.FromMinutes(60), NexusClient.PollingScheduleAt(schedule, 100));
        Assert.Equal(TimeSpan.FromMinutes(60), NexusClient.PollingScheduleAt(schedule, 3));
    }

    [Fact]
    public void PollingScheduleAt_SingleEntry_AlwaysReturnsIt()
    {
        var schedule = new[] { TimeSpan.FromMinutes(30) };

        Assert.Equal(TimeSpan.FromMinutes(30), NexusClient.PollingScheduleAt(schedule, 0));
        Assert.Equal(TimeSpan.FromMinutes(30), NexusClient.PollingScheduleAt(schedule, 99));
    }

    // ── ResolvePollingSchedule (instance, needs a client) ────────────────────

    // We test ResolvePollingSchedule by building a real NexusClient via
    // WireMock (same pattern as NexusClientTests).

    private const string TestSKKey =
        TestKeys.ServiceKey;
    private const string SyncPath = "/v1/sync";

    private static readonly object SkPayload = new
    {
        synced_at = "2026-04-26T14:00:00Z",
        key_type   = "sk",
        configs    = new Dictionary<string, object>(),
        secrets    = new Dictionary<string, object>(),
        flags      = new Dictionary<string, object>(),
    };

    private static WireMock.Server.WireMockServer StartServer()
    {
        var server = WireMock.Server.WireMockServer.Start();
        server
            .Given(WireMock.RequestBuilders.Request.Create()
                .WithPath(SyncPath)
                .WithHeader("X-Nexus-API-Key", TestSKKey))
            .RespondWith(WireMock.ResponseBuilders.Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(SkPayload));
        return server;
    }

    [Fact]
    public async Task ResolvePollingSchedule_NullCooldown_ReturnsDefault()
    {
        using var server = StartServer();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl         = server.Url!,
            ApiKey          = TestSKKey,
            SseReconnectCooldown = null,
        }, TestContext.Current.CancellationToken);

        var schedule = client.ResolvePollingSchedule();

        Assert.Equal(5,  (int)schedule[0].TotalMinutes);
        Assert.Equal(10, (int)schedule[1].TotalMinutes);
        Assert.Equal(20, (int)schedule[2].TotalMinutes);
        Assert.Equal(40, (int)schedule[3].TotalMinutes);
        Assert.Equal(60, (int)schedule[4].TotalMinutes);
        Assert.Equal(5,  schedule.Length);
    }

    // An empty array is rejected rather than silently read as "the default":
    // null already expresses that, so an empty one is a mistake worth naming.
    [Fact]
    public async Task ResolvePollingSchedule_EmptyCooldown_IsRejected()
    {
        using var server = StartServer();

        var ex = await Assert.ThrowsAsync<NexusConfigException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl              = server.Url!,
            ApiKey               = TestSKKey,
            SseReconnectCooldown = Array.Empty<int>(),
        }, TestContext.Current.CancellationToken));

        Assert.Equal(nameof(NexusConfig.SseReconnectCooldown), ex.Option);
    }

    [Fact]
    public async Task ResolvePollingSchedule_CustomCooldown_ReturnsConvertedSchedule()
    {
        using var server = StartServer();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl              = server.Url!,
            ApiKey               = TestSKKey,
            SseReconnectCooldown = new[] { 1, 2, 5 },
        }, TestContext.Current.CancellationToken);

        var schedule = client.ResolvePollingSchedule();

        Assert.Equal(3, schedule.Length);
        Assert.Equal(TimeSpan.FromMinutes(1), schedule[0]);
        Assert.Equal(TimeSpan.FromMinutes(2), schedule[1]);
        Assert.Equal(TimeSpan.FromMinutes(5), schedule[2]);
    }

    [Fact]
    public async Task ResolvePollingSchedule_FixedSingleEntry_ReturnsSingleEntry()
    {
        using var server = StartServer();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl              = server.Url!,
            ApiKey               = TestSKKey,
            SseReconnectCooldown = new[] { 10 },
        }, TestContext.Current.CancellationToken);

        var schedule = client.ResolvePollingSchedule();

        Assert.Single(schedule);
        Assert.Equal(TimeSpan.FromMinutes(10), schedule[0]);
    }

    // Clamping hid the mistake: -5 became one minute, and the operator next saw
    // it as unexplained SDK behaviour. The rejection names the offending index.
    [Theory]
    [InlineData(new[] { 0, 5 }, 0)]
    [InlineData(new[] { 5, -5, 3 }, 1)]
    [InlineData(new[] { 5, 10, 0 }, 2)]
    public async Task ResolvePollingSchedule_NonPositiveEntry_IsRejectedNamingTheIndex(int[] cooldown, int index)
    {
        using var server = StartServer();

        var ex = await Assert.ThrowsAsync<NexusConfigException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl              = server.Url!,
            ApiKey               = TestSKKey,
            SseReconnectCooldown = cooldown,
        }, TestContext.Current.CancellationToken));

        Assert.Equal(nameof(NexusConfig.SseReconnectCooldown), ex.Option);
        Assert.Contains($"entry {index}", ex.Message);
    }

    // ── Combined: resolve then index ─────────────────────────────────────────

    [Fact]
    public async Task PollingScheduleAt_WithCustomSchedule_ProgressesThenClamps()
    {
        using var server = StartServer();
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl              = server.Url!,
            ApiKey               = TestSKKey,
            SseReconnectCooldown = new[] { 2, 10, 30 },
        }, TestContext.Current.CancellationToken);

        var schedule = client.ResolvePollingSchedule();

        Assert.Equal(TimeSpan.FromMinutes(2),  NexusClient.PollingScheduleAt(schedule, 0));
        Assert.Equal(TimeSpan.FromMinutes(10), NexusClient.PollingScheduleAt(schedule, 1));
        Assert.Equal(TimeSpan.FromMinutes(30), NexusClient.PollingScheduleAt(schedule, 2));
        // Attempt 3+ stays at last entry
        Assert.Equal(TimeSpan.FromMinutes(30), NexusClient.PollingScheduleAt(schedule, 3));
        Assert.Equal(TimeSpan.FromMinutes(30), NexusClient.PollingScheduleAt(schedule, 100));
    }

    // ── Jitter ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The schedule stays the exact contract a consumer configures; the spread is
    /// applied where the wait actually happens. So the assertions above are still
    /// equalities, and these are the ones about the delay a reconnect really takes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(3600)]
    public void Jittered_OnlyEverLengthens_AndByAtMostAFifth(int seconds)
    {
        var configured = TimeSpan.FromSeconds(seconds);

        for (var i = 0; i < 200; i++)
        {
            var actual = NexusClient.Jittered(configured);
            Assert.True(actual >= configured, $"{actual} shortened {configured}");
            Assert.True(actual <= configured * 1.2, $"{actual} exceeded {configured} by over a fifth");
        }
    }

    /// <summary>
    /// The point of the spread is that two instances do not wake together, so
    /// repeated draws must actually differ.
    /// </summary>
    [Fact]
    public void Jittered_ProducesDifferentDelays()
    {
        var configured = TimeSpan.FromMinutes(5);

        var draws = Enumerable.Range(0, 50).Select(_ => NexusClient.Jittered(configured)).ToHashSet();

        Assert.True(draws.Count > 40, $"only {draws.Count} distinct delays out of 50");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Jittered_LeavesANonPositiveDelayAlone(int seconds)
    {
        var given = TimeSpan.FromSeconds(seconds);
        Assert.Equal(given, NexusClient.Jittered(given));
    }
}
