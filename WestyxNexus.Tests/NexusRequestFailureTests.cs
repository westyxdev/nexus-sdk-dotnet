using System.Net;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// One status mapping for evaluate-ab and the three write methods: a 403 is the add-on
/// only when the server says so, 423 and 429 set the same client state a sync would,
/// bodies are read bounded, and every quarantine deadline is clamped.
/// </summary>
public sealed class NexusRequestFailureTests : IDisposable
{
    private const string SyncPath       = "/v1/sync";
    private const string StreamPath     = "/v1/stream";
    private const string EvaluateAbPath = "/v1/flags/evaluate-ab";

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 25, 8, 0, 0, TimeSpan.Zero));

    public void Dispose() => _server.Stop();

    private void StubSync() => _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
        .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
            .WithBody("""{"synced_at":"2026-11-25T08:00:00Z","key_type":"sk","service_kind":"backend","flags":{"f":{"is_active":true,"source":"service"}}}"""));

    private void Stub(string path, int status, string body, string? retryAfter = null)
    {
        var response = Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body);
        if (retryAfter is not null) response = response.WithHeader("Retry-After", retryAfter);
        _server.Given(Request.Create().WithPath(new WireMock.Matchers.WildcardMatcher(path + "*"))).RespondWith(response);
    }

    private Task<NexusClient> ClientAsync(TimeSpan? ttl = null, IStreamObserver? observer = null) => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl      = _server.Url!,
        ApiKey       = TestKeys.ServiceKey,
        TimeProvider = _clock,
        Ttl          = ttl,
        Observer     = observer,
    }, TestContext.Current.CancellationToken);

    private int Requests(string path) => _server.LogEntries.Count(e => e.RequestMessage?.Path == path);

    private static Task Call(NexusClient client, string method, CancellationToken ct) => method switch
    {
        "set"           => client.SetSecretAsync("k", "v", ct),
        "delete"        => client.DeleteSecretAsync("k", ct),
        "deleteVersion" => client.DeleteSecretVersionAsync("k", 2, ct),
        _               => client.EvaluateABAsync(["f"], "u", null, ct),
    };

    [Theory]
    [InlineData("""{"error":"developer_wif_env_not_allowed"}""")]
    [InlineData("<html>blocked</html>")]
    public async Task AForbiddenWithAnotherCodeIsNotAddonMissing(string body)
    {
        StubSync();
        await using var client = await ClientAsync();
        Stub(EvaluateAbPath, 403, body);

        var ex = await Assert.ThrowsAsync<NexusApiException>(() => Call(client, "ab", TestContext.Current.CancellationToken));

        Assert.Equal(403, ex.StatusCode);
    }

    [Fact]
    public async Task TheAddonCodeIsAddonMissing()
    {
        StubSync();
        await using var client = await ClientAsync();
        Stub(EvaluateAbPath, 403, """{"error":"ab_testing add-on not active"}""");

        await Assert.ThrowsAsync<NexusAbAddonNotAvailableException>(() => Call(client, "ab", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("set")]
    [InlineData("delete")]
    [InlineData("deleteVersion")]
    public async Task A429CarriesRetryAfterAndHoldsTheRefresh(string method)
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        await using var client = await ClientAsync(ttl: TimeSpan.FromSeconds(10));
        Stub(method == "ab" ? EvaluateAbPath : "/v1/secrets", 429, "{}", retryAfter: "30");

        var ex = await Assert.ThrowsAsync<NexusRateLimitedException>(() => Call(client, method, ct));

        Assert.Equal(TimeSpan.FromSeconds(30), ex.RetryAfter);
        var syncs = Requests(SyncPath);
        _clock.Advance(TimeSpan.FromSeconds(20));
        client.GetConfig("any");
        await Task.Delay(100, ct);
        Assert.Equal(syncs, Requests(SyncPath));
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("set")]
    [InlineData("delete")]
    [InlineData("deleteVersion")]
    public async Task A429QuarantineIsTypedAndClamped(string method)
    {
        StubSync();
        await using var client = await ClientAsync();
        var expires = _clock.GetUtcNow().AddDays(400).ToString("O");
        Stub(method == "ab" ? EvaluateAbPath : "/v1/secrets", 429,
            $$"""{"error":"quarantined","reason":"apikey_bruteforce","expires_at":"{{expires}}"}""");

        await Assert.ThrowsAsync<NexusQuarantinedException>(() => Call(client, method, TestContext.Current.CancellationToken));

        Assert.Equal(_clock.GetUtcNow() + NexusClient.MaxQuarantine, client.QuarantineUntilForTests);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("set")]
    public async Task A423SetsServiceLocked(string method)
    {
        StubSync();
        await using var client = await ClientAsync();
        Stub(method == "ab" ? EvaluateAbPath : "/v1/secrets", 423, """{"error":"service_locked"}""");

        await Assert.ThrowsAsync<NexusServiceLockedException>(() => Call(client, method, TestContext.Current.CancellationToken));

        Assert.Equal(NexusHaltReason.ServiceLocked, client.HaltReason);
    }

    [Fact]
    public async Task AWrite403EnvironmentDisabledIsTyped()
    {
        StubSync();
        await using var client = await ClientAsync();
        Stub("/v1/secrets", 403, """{"error":"environment_disabled"}""");

        await Assert.ThrowsAsync<NexusEnvironmentDisabledException>(() => Call(client, "set", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnOversizedEvaluateAbBodyIsRefused()
    {
        StubSync();
        await using var client = await ClientAsync();
        var huge = "{\"results\":{\"f\":true},\"pad\":\"" + new string('x', 2 * 1024 * 1024) + "\"}";
        Stub(EvaluateAbPath, 200, huge);

        var ex = await Assert.ThrowsAsync<NexusApiException>(() => Call(client, "ab", TestContext.Current.CancellationToken));

        Assert.DoesNotContain("xxxx", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMalformedEvaluateAbBodyIsAnApiError()
    {
        StubSync();
        await using var client = await ClientAsync();
        Stub(EvaluateAbPath, 200, "{not json");

        await Assert.ThrowsAsync<NexusApiException>(() => Call(client, "ab", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ADeleteOfAMissingSecretDoesNotHaltTheClient()
    {
        StubSync();
        await using var client = await ClientAsync();
        Stub("/v1/secrets", 404, """{"error":"not_found"}""");

        await Assert.ThrowsAsync<NexusNotFoundException>(() => Call(client, "delete", TestContext.Current.CancellationToken));

        Assert.Null(client.HaltReason);
    }

    [Fact]
    public void ClampQuarantineFloorsAtFiveSeconds()
    {
        var clamped = NexusClient.ClampQuarantine(_clock.GetUtcNow().AddMinutes(-3), _clock);

        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromSeconds(5), clamped);
    }

    [Fact]
    public async Task AStreamQuarantineIsClampedAndHeld()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync();
        await using var client = await ClientAsync(ttl: TimeSpan.FromHours(1));
        var expires = _clock.GetUtcNow().AddDays(400).ToString("O");
        Stub(StreamPath, 429, $$"""{"error":"quarantined","reason":"apikey_bruteforce","expires_at":"{{expires}}"}""");
        var start = _clock.GetUtcNow();
        var syncs = Requests(SyncPath);

        client.ConnectStream();
        await Wait.UntilAsync(() => client.QuarantineUntilForTests > start, "the stream quarantine to be recorded", ct);

        Assert.Equal(start + NexusClient.MaxQuarantine, client.QuarantineUntilForTests);
        for (var h = 0; h < 23; h++)
        {
            _clock.Advance(TimeSpan.FromHours(1));
            client.GetConfig("any");
            await Task.Delay(20, ct);
        }
        Assert.Equal(syncs, Requests(SyncPath));

        // The reconnect waits for the clamped deadline (plus at most 20 % jitter), not 400 days.
        await Wait.UntilAsync(() => Requests(StreamPath) >= 2, "the reconnect after the clamped quarantine", ct,
            onPoll: () => _clock.Advance(TimeSpan.FromMinutes(10)));
        Assert.True(_clock.GetUtcNow() - start <= TimeSpan.FromHours(24 * 1.2 + 1), $"reconnected after {_clock.GetUtcNow() - start}");
    }
}
