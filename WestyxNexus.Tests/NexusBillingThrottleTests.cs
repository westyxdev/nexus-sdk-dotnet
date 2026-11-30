using System.Net;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// A 402 throttles the background refresh; it does not latch it off. Paying the
/// invoice must restore service without restarting the process.
/// </summary>
public sealed class NexusBillingThrottleTests : IDisposable
{
    private const string SyncPath  = "/v1/sync";
    private const string TestSKKey = TestKeys.ServiceKey;

    private static readonly object SkPayload = new
    {
        synced_at = "2026-08-05T10:00:00Z",
        key_type  = "sk",
        kind      = "backend",
        configs   = new Dictionary<string, object>
        {
            ["greeting"] = new { value = "\"hello\"", source = "service" },
        },
        flags = new Dictionary<string, object>(),
    };

    private readonly WireMockServer _server;

    public NexusBillingThrottleTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubSync(int status = 200) =>
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(status)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(SkPayload));

    private void StubNotModified() =>
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NotModified));

    private int SyncRequestCount() =>
        _server.LogEntries.Count(e => e.RequestMessage?.Path == SyncPath);

    // TTL is short so the throttle, not the TTL, is what holds the refresh back.
    private Task<NexusClient> CreateClientAsync() => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = _server.Url!,
        ApiKey       = TestSKKey,
        Ttl          = TimeSpan.FromMilliseconds(1),
        TimeProvider = _clock,
    });

    /// <summary>
    /// Starts at a fixed instant and only moves when a test moves it, so the
    /// five-minute billing interval is crossed by advancing the clock rather than by
    /// a hook that reached into the client's private state.
    /// </summary>
    private readonly FakeTimeProvider _clock =
        new(new DateTimeOffset(2026, 8, 13, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task AfterA402_TheRefreshIsThrottledNotStopped()
    {
        StubSync();
        await using var client = await CreateClientAsync();

        _server.Reset();
        StubSync(status: (int)HttpStatusCode.PaymentRequired);
        await Assert.ThrowsAsync<NexusBillingException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.True(client.BillingOverdue);

        // Reads spread over three and three quarter minutes, short of the five-minute
        // interval. Each 45-second step also elapses the TTL, so the claim is that the
        // throttle suppresses a refresh the cache is actively asking for.
        var afterOverdue = SyncRequestCount();
        for (var i = 0; i < 5; i++)
        {
            client.GetConfig("greeting");
            _clock.Advance(TimeSpan.FromSeconds(45));
        }

        // A real window, because the refresh a read triggers is a background task: the
        // count read on the same tick is unchanged whether or not one is in flight, so
        // without this the assertion below cannot fail.
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.Equal(afterOverdue, SyncRequestCount());

        _clock.Advance(NexusClient.BillingRetryInterval + TimeSpan.FromMinutes(2));
        client.GetConfig("greeting");
        await Wait.UntilAsync(() => SyncRequestCount() > afterOverdue,
            "the throttled retry once the interval has elapsed", TestContext.Current.CancellationToken);

        Assert.True(
            SyncRequestCount() > afterOverdue,
            "once the throttle interval elapses the SDK must try again on its own");
    }

    [Fact]
    public async Task ASuccessfulSyncClearsTheFlag()
    {
        StubSync();
        await using var client = await CreateClientAsync();

        _server.Reset();
        StubSync(status: (int)HttpStatusCode.PaymentRequired);
        await Assert.ThrowsAsync<NexusBillingException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.True(client.BillingOverdue);

        _server.Reset();
        StubSync();
        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.False(client.BillingOverdue);
    }

    // A 304 counts as a successful sync and clears the flag.
    [Fact]
    public async Task A304ClearsTheFlag()
    {
        StubSync();
        await using var client = await CreateClientAsync();

        _server.Reset();
        StubSync(status: (int)HttpStatusCode.PaymentRequired);
        await Assert.ThrowsAsync<NexusBillingException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.True(client.BillingOverdue);

        _server.Reset();
        StubNotModified();
        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.False(client.BillingOverdue);
    }

    [Fact]
    public async Task RecoveryRestoresBackgroundRefreshWithoutARestart()
    {
        StubSync();
        await using var client = await CreateClientAsync();

        _server.Reset();
        StubSync(status: (int)HttpStatusCode.PaymentRequired);
        await Assert.ThrowsAsync<NexusBillingException>(() => client.SyncAsync(TestContext.Current.CancellationToken));

        _server.Reset();
        StubSync();
        _clock.Advance(NexusClient.BillingRetryInterval + TimeSpan.FromMinutes(2));

        client.GetConfig("greeting");
        await Wait.UntilAsync(() => !client.BillingOverdue,
            "the successful retry to clear the overdue flag", TestContext.Current.CancellationToken);

        Assert.False(client.BillingOverdue, "a throttled retry that succeeds must clear the flag with no manual call");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(23)]
    public void AQuarantineWithinTheBoundIsKept(int hours)
    {
        var expires = _clock.GetUtcNow().AddHours(hours);
        Assert.Equal(expires, NexusClient.ClampQuarantine(expires, _clock));
    }

    // One absurd expires_at must not park the refresh for the process's life.
    [Fact]
    public void AnAbsurdQuarantineIsClampedTo24Hours()
    {
        var clamped = NexusClient.ClampQuarantine(_clock.GetUtcNow().AddYears(10), _clock);

        // An exact equality, which a real clock could not give: the clamp is the
        // fixed instant plus the bound, with nothing elapsing in between.
        Assert.Equal(_clock.GetUtcNow() + NexusClient.MaxQuarantine, clamped);
    }

    [Fact]
    public async Task AQuarantinedSyncStoresTheClampedDeadline()
    {
        StubSync();
        await using var client = await CreateClientAsync();

        _server.Reset();
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode((int)HttpStatusCode.TooManyRequests)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(new
                   {
                       error      = "quarantined",
                       reason     = "apikey_bruteforce",
                       expires_at = DateTimeOffset.UtcNow.AddYears(10).ToString("O"),
                   }));

        await Assert.ThrowsAsync<NexusQuarantinedException>(() => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.True(
            client.QuarantineUntilForTests <= DateTimeOffset.UtcNow + NexusClient.MaxQuarantine,
            "the stored deadline must be the clamped one, not the server's");
    }
}
