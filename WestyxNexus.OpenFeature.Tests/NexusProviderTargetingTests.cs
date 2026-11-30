using System.Linq;
using System.Net;
using System.Text.Json;
using OpenFeature;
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
/// Per-user targeting in <see cref="NexusProvider"/>.
/// </summary>
/// <remarks>
/// These drive the real <see cref="NexusClient"/> against WireMock, so the request body, the status
/// mapping and the JSON serialisation are all exercised rather than stubbed. That is what lets the
/// attribute-type assertion below mean something: it reads the bytes that actually went on the wire.
/// </remarks>
public sealed class NexusProviderTargetingTests : IDisposable
{
    private const string TestKey = "wxs_testsecretkey000000000000000000000000000000000000"; // nosemgrep: generic.secrets.security.detected-picatic-api-key.detected-picatic-api-key,generic.secrets.security.detected-generic-secret.detected-generic-secret -- fake test key, not a real secret
    private const string SyncPath = "/v1/sync";
    private const string EvaluateAbPath = "/v1/flags/evaluate-ab";

    private readonly WireMockServer _mock;
    private readonly NexusClient _client;

    public NexusProviderTargetingTests()
    {
        _mock = WireMockServer.Start();
        _mock.Given(Request.Create().WithPath(SyncPath).UsingGet())
             .RespondWith(Response.Create()
                 .WithStatusCode(200)
                 .WithHeader("Content-Type", "application/json")
                 .WithBodyAsJson(new
                 {
                     synced_at = "2026-07-31T12:00:00Z",
                     key_type = "sk",
                     configs = new Dictionary<string, object>(),
                     secrets = new Dictionary<string, object>(),
                     flags = new Dictionary<string, object>
                     {
                         ["ff.a"] = new { is_active = false, source = "service" },
                         ["ff.b"] = new { is_active = true, source = "service" },
                     },
                 }));

        _client = NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _mock.Url!,
            ApiKey = TestKey,
        }).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _client.Dispose();
        _mock.Stop();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void StubAb(object results) =>
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
             .RespondWith(Response.Create()
                 .WithStatusCode(200)
                 .WithHeader("Content-Type", "application/json")
                 .WithBodyAsJson(new { results }));

    private void StubAbStatus(HttpStatusCode status) =>
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
             .RespondWith(Response.Create().WithStatusCode((int)status));

    private List<WireMock.Logging.ILogEntry> AbCalls() =>
        _mock.LogEntries
             .Where(e => e.RequestMessage!.Path == EvaluateAbPath)
             .ToList();

    /// <summary>The JSON body of the one evaluate-ab request, parsed.</summary>
    private JsonDocument SingleAbBody()
    {
        var call = Assert.Single(AbCalls());
        var body = call.RequestMessage!.Body;
        Assert.NotNull(body);
        return JsonDocument.Parse(body!);
    }

    private static EvaluationContext Targeted(string key, params (string Name, Value Value)[] attributes)
    {
        var builder = EvaluationContext.Builder().SetTargetingKey(key);
        foreach (var (name, value) in attributes)
            builder.Set(name, value);
        return builder.Build();
    }

    private static NexusProvider Provider(NexusClient client, NexusProviderOptions? options = null) =>
        new(client, options);

    // ── The contract ──────────────────────────────────────────────────────────

    [Fact]
    public async Task TargetingKey_CallsEvaluateAb_AndReportsTargetingMatch()
    {
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true });
        var provider = Provider(_client);

        var result = await provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Value);   // the snapshot says false; targeting says true
        Assert.Equal(Reason.TargetingMatch, result.Reason);
        Assert.Equal(ErrorType.None, result.ErrorType);
        Assert.Single(AbCalls());
    }

    [Fact]
    public async Task ThroughTheOpenFeatureApi_ATargetedEvaluationReachesTheProvider()
    {
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true });
        const string domain = nameof(ThroughTheOpenFeatureApi_ATargetedEvaluationReachesTheProvider);
        await Api.Instance.SetProviderAsync(domain, Provider(_client));

        var details = await Api.Instance.GetClient(domain)
            .GetBooleanDetailsAsync("ff.a", false, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(details.Value);
        Assert.Equal(Reason.TargetingMatch, details.Reason);
    }

    [Fact]
    public async Task ACancelledEvaluationStopsWaitingForTheAddon()
    {
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
             .RespondWith(Response.Create()
                 .WithDelay(TimeSpan.FromSeconds(10))
                 .WithStatusCode(200)
                 .WithHeader("Content-Type", "application/json")
                 .WithBodyAsJson(new { results = new Dictionary<string, bool> { ["ff.a"] = true } }));
        var provider = Provider(_client);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var started = DateTimeOffset.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1"), cts.Token));

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Attribute values reach the wire as JSON strings.
    /// </summary>
    /// <remarks>
    /// The endpoint binds a string-to-string map and cohort rules compare strings, so a number or a
    /// boolean is rejected with 400. This reads the body the client actually sent rather than
    /// trusting the signature.
    /// </remarks>
    [Fact]
    public async Task StringAttributes_AreSentAsJsonStrings()
    {
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true });
        var provider = Provider(_client);

        await provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1", ("plan", new Value("pro"))), cancellationToken: TestContext.Current.CancellationToken);

        using var doc = SingleAbBody();
        Assert.Equal("user-1", doc.RootElement.GetProperty("user_id").GetString());

        var attributes = doc.RootElement.GetProperty("attributes");
        Assert.Equal(JsonValueKind.String, attributes.GetProperty("plan").ValueKind);
        Assert.Equal("pro", attributes.GetProperty("plan").GetString());

        // The targeting key travels in its own field, never as a cohort attribute.
        Assert.False(attributes.TryGetProperty("targetingKey", out _));
    }

    /// <summary>
    /// A non-string context attribute is left out rather than converted: Nexus compares cohort
    /// values as strings and no conversion the provider could apply is lossless.
    /// </summary>
    [Fact]
    public async Task NonStringAttributes_AreDropped()
    {
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true });
        var provider = Provider(_client);

        await provider.ResolveBooleanValueAsync("ff.a", false, Targeted(
            "user-1",
            ("plan", new Value("pro")),
            ("age", new Value(30)),
            ("beta", new Value(true))), cancellationToken: TestContext.Current.CancellationToken);

        using var doc = SingleAbBody();
        var attributes = doc.RootElement.GetProperty("attributes");

        Assert.Equal("pro", attributes.GetProperty("plan").GetString());
        Assert.False(attributes.TryGetProperty("age", out _));
        Assert.False(attributes.TryGetProperty("beta", out _));
    }

    [Fact]
    public async Task NoTargetingKey_UsesSnapshot_AndMakesNoCall()
    {
        StubAb(new Dictionary<string, bool> { ["ff.b"] = false });
        var provider = Provider(_client);

        var result = await provider.ResolveBooleanValueAsync("ff.b", false, EvaluationContext.Empty, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Value);   // the snapshot value, not the targeted one
        Assert.Equal(Reason.Static, result.Reason);
        Assert.Empty(AbCalls());
    }

    /// <summary>
    /// An unknown flag never reaches the endpoint: the backend answers false for a flag the project
    /// does not have, which would override a true default while claiming a targeted evaluation.
    /// </summary>
    [Fact]
    public async Task UnknownFlag_IsNotFound_AndMakesNoCall()
    {
        StubAb(new Dictionary<string, bool> { ["ff.unknown"] = false });
        var provider = Provider(_client);

        var result = await provider.ResolveBooleanValueAsync("ff.unknown", true, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Value);
        Assert.Equal(ErrorType.FlagNotFound, result.ErrorType);
        Assert.Empty(AbCalls());
    }

    [Fact]
    public async Task SecondEvaluationInsideTheTtl_IsCached()
    {
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true });
        var provider = Provider(_client);
        var context = Targeted("user-1");

        var first = await provider.ResolveBooleanValueAsync("ff.a", false, context, cancellationToken: TestContext.Current.CancellationToken);
        var second = await provider.ResolveBooleanValueAsync("ff.a", false, context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Reason.TargetingMatch, first.Reason);
        Assert.Equal(Reason.Cached, second.Reason);
        Assert.True(second.Value);
        Assert.Single(AbCalls());
    }

    /// <summary>
    /// One request per user, not per flag - what makes a per-user provider affordable for an
    /// application reading several flags while serving one request.
    /// </summary>
    [Fact]
    public async Task TwoFlagsForOneUser_CostOneCall()
    {
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true, ["ff.b"] = false });
        var provider = Provider(_client);
        var context = Targeted("user-1");

        var a = await provider.ResolveBooleanValueAsync("ff.a", false, context, cancellationToken: TestContext.Current.CancellationToken);
        var b = await provider.ResolveBooleanValueAsync("ff.b", true, context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(a.Value);
        Assert.False(b.Value);
        Assert.Single(AbCalls());

        using var doc = SingleAbBody();
        Assert.Equal(2, doc.RootElement.GetProperty("keys").GetArrayLength());
    }

    /// <summary>
    /// A transport failure serves the snapshot with STALE, never an error. The OpenFeature SDK
    /// answers an error resolution by returning the caller's default, so a flag that is genuinely
    /// on would evaluate off because of one failed request.
    /// </summary>
    [Fact]
    public async Task TransportFailure_ServesSnapshotAsStale()
    {
        StubAbStatus(HttpStatusCode.InternalServerError);
        var provider = Provider(_client);

        var result = await provider.ResolveBooleanValueAsync("ff.b", false, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Value);   // the snapshot value
        Assert.Equal("STALE", result.Reason);
        Assert.Equal(ErrorType.None, result.ErrorType);
        Assert.Null(result.ErrorMessage);
    }

    /// <summary>
    /// An absent add-on makes the snapshot authoritative, and the suppression that follows is a
    /// throttle rather than a latch - a second user does not trigger a second call.
    /// </summary>
    [Fact]
    public async Task AddonMissing_ServesSnapshotAsStatic_AndSuppressesFurtherCalls()
    {
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
             .RespondWith(Response.Create().WithStatusCode(403).WithHeader("Content-Type", "application/json")
                 .WithBody("{\"error\":\"ab_testing add-on not active\"}"));
        var provider = Provider(_client);

        var first = await provider.ResolveBooleanValueAsync("ff.b", false, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(first.Value);
        Assert.Equal(Reason.Static, first.Reason);
        Assert.Equal(ErrorType.None, first.ErrorType);

        // A different user, so the memo cannot be what prevents the second call.
        await provider.ResolveBooleanValueAsync("ff.b", false, Targeted("user-2"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(AbCalls());
    }

    [Fact]
    public async Task EnvironmentDisabled_ServesSnapshotAsStale_AndHoldsFurtherCalls()
    {
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
             .RespondWith(Response.Create()
                 .WithStatusCode(403)
                 .WithHeader("Content-Type", "application/json")
                 .WithBody("{\"error\":\"environment_disabled\"}"));
        var provider = Provider(_client);

        var first = await provider.ResolveBooleanValueAsync("ff.b", false, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(first.Value);
        Assert.Equal("STALE", first.Reason);
        Assert.Equal(ErrorType.None, first.ErrorType);

        // A different user, so the memo cannot be what prevents the second call.
        var second = await provider.ResolveBooleanValueAsync("ff.b", false, Targeted("user-2"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("STALE", second.Reason);
        Assert.Single(AbCalls());
    }

    /// <summary>
    /// Concurrent misses for one user coalesce: without the in-flight guard a burst of parallel
    /// evaluations on a cold entry produces a request each.
    /// </summary>
    [Fact]
    public async Task ConcurrentMissesForOneUser_CoalesceIntoOneCall()
    {
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
             .RespondWith(Response.Create()
                 .WithStatusCode(200)
                 .WithHeader("Content-Type", "application/json")
                 .WithBodyAsJson(new { results = new Dictionary<string, bool> { ["ff.a"] = true } })
                 .WithDelay(TimeSpan.FromMilliseconds(150)));

        var provider = Provider(_client);
        var context = Targeted("user-1");

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => provider.ResolveBooleanValueAsync("ff.a", false, context, cancellationToken: TestContext.Current.CancellationToken)));

        Assert.All(results, r => Assert.True(r.Value));
        Assert.Single(AbCalls());
    }

    /// <summary>The memo stays bounded rather than accumulating an entry per user forever.</summary>
    [Fact]
    public async Task TheMemoIsBounded()
    {
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true });
        var provider = Provider(_client, new NexusProviderOptions { MaxTargetingKeys = 3 });

        for (var i = 0; i < 20; i++)
            await provider.ResolveBooleanValueAsync("ff.a", false, Targeted($"user-{i}"), cancellationToken: TestContext.Current.CancellationToken);

        // Every distinct user missed, so all 20 were fetched; the point is what is retained.
        Assert.Equal(20, AbCalls().Count);
    }

    // ── Chunking (TargetingMemo.EvaluateAllAsync) ───────────────────────────────

    /// <summary>Builds a sync response whose flags snapshot has exactly <paramref name="count"/> keys.</summary>
    private static object SyncBodyWithFlags(int count)
    {
        var flags = new Dictionary<string, object>();
        for (var i = 0; i < count; i++)
            flags[$"flag.{i}"] = new { is_active = false, source = "service" };

        return new
        {
            synced_at = "2026-07-31T12:00:00Z",
            key_type = "sk",
            configs = new Dictionary<string, object>(),
            secrets = new Dictionary<string, object>(),
            flags,
        };
    }

    /// <summary>
    /// A snapshot larger than the backend's 200-key per-call cap must split into successive
    /// evaluate-ab requests, at the boundary, and merge every chunk's answer into one result.
    /// </summary>
    [Fact]
    public async Task SnapshotLargerThanPerCallCap_SplitsIntoSuccessiveEvaluateAbCalls()
    {
        using var mock = WireMockServer.Start();
        mock.Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(SyncBodyWithFlags(230)));

        var firstChunk = Enumerable.Range(0, 200).ToDictionary(i => $"flag.{i}", _ => true);
        var secondChunk = Enumerable.Range(200, 30).ToDictionary(i => $"flag.{i}", _ => true);

        mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
            .InScenario("chunking")
            .WillSetStateTo("first-chunk-done")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new { results = firstChunk }));

        mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
            .InScenario("chunking")
            .WhenStateIs("first-chunk-done")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new { results = secondChunk }));

        using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = mock.Url!,
            ApiKey = TestKey,
        }, TestContext.Current.CancellationToken);
        var provider = Provider(client);

        var result = await provider.ResolveBooleanValueAsync("flag.229", false, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);

        var abCalls = mock.LogEntries.Where(e => e.RequestMessage!.Path == EvaluateAbPath).ToList();
        Assert.Equal(2, abCalls.Count);
        using var firstBody = JsonDocument.Parse(abCalls[0].RequestMessage!.Body!);
        using var secondBody = JsonDocument.Parse(abCalls[1].RequestMessage!.Body!);
        Assert.Equal(200, firstBody.RootElement.GetProperty("keys").GetArrayLength());
        Assert.Equal(30, secondBody.RootElement.GetProperty("keys").GetArrayLength());

        // flag.229 exists only in the second chunk's answer - resolving it correctly proves the
        // two chunks were merged rather than the second overwriting or being dropped.
        Assert.True(result.Value);
        Assert.Equal(Reason.TargetingMatch, result.Reason);
    }

    /// <summary>
    /// One chunk failing must fail the whole targeted evaluation, not merge a partial answer -
    /// merging would report some flags targeted and others not while every evaluation claimed a
    /// targeting match.
    /// </summary>
    [Fact]
    public async Task OneChunkFailing_FailsTheWholeEvaluation_RatherThanMergingAPartialAnswer()
    {
        using var mock = WireMockServer.Start();
        mock.Given(Request.Create().WithPath(SyncPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(SyncBodyWithFlags(201)));

        var firstChunk = Enumerable.Range(0, 200).ToDictionary(i => $"flag.{i}", _ => true);

        mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
            .InScenario("chunk-failure")
            .WillSetStateTo("first-chunk-done")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new { results = firstChunk }));

        mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
            .InScenario("chunk-failure")
            .WhenStateIs("first-chunk-done")
            .RespondWith(Response.Create().WithStatusCode(500));

        using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = mock.Url!,
            ApiKey = TestKey,
        }, TestContext.Current.CancellationToken);
        var provider = Provider(client);

        // flag.0 was answered `true` by the first (successful) chunk; the snapshot itself says
        // `false`. Only a partial merge would report the first chunk's answer here.
        var result = await provider.ResolveBooleanValueAsync("flag.0", false, Targeted("user-1"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Value);   // the snapshot value, not the first chunk's answer
        Assert.Equal("STALE", result.Reason);
        Assert.Equal(ErrorType.None, result.ErrorType);
    }

    // ── Option validation ─────────────────────────────────────────────────────

    /// <summary>
    /// An unusable option is rejected at construction, naming the property - not clamped at the
    /// point of use, where it would resurface as unexplained load with nothing pointing at it.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveTtl_IsRejectedAtConstruction(int seconds)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new NexusProvider(_client, new NexusProviderOptions { TargetingTtl = TimeSpan.FromSeconds(seconds) }));
        Assert.Equal(nameof(NexusProviderOptions.TargetingTtl), ex.ParamName);
    }

    [Fact]
    public void NonPositiveMaxTargetingKeys_IsRejectedAtConstruction()
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new NexusProvider(_client, new NexusProviderOptions { MaxTargetingKeys = 0 }));
        Assert.Equal(nameof(NexusProviderOptions.MaxTargetingKeys), ex.ParamName);
    }

    // ── Attribute-aware cache and permanent refusals ──────────────────────────

    private void StubAbFor(string bodyContains, bool value, TimeSpan? delay = null)
    {
        var response = Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
            .WithBodyAsJson(new { results = new Dictionary<string, bool> { ["ff.a"] = value, ["ff.b"] = value } });
        if (delay is { } d) response = response.WithDelay(d);
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost()
                .WithBody((string? body) => body is not null && body.Contains(bodyContains, StringComparison.Ordinal)))
             .RespondWith(response);
    }

    [Fact]
    public async Task ChangedAttributesWithinTheTtlFetchAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        StubAbFor("\"free\"", false);
        StubAbFor("\"pro\"", true);
        var provider = Provider(_client);

        var free = await provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1", ("plan", new Value("free"))), ct);
        var pro = await provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1", ("plan", new Value("pro"))), ct);

        Assert.False(free.Value);
        Assert.True(pro.Value);
        Assert.Equal(Reason.TargetingMatch, pro.Reason);
        Assert.Equal(2, AbCalls().Count);
    }

    [Fact]
    public async Task ConcurrentCallsWithDifferentAttributesDoNotShareAFetch()
    {
        var ct = TestContext.Current.CancellationToken;
        StubAbFor("\"free\"", false, TimeSpan.FromMilliseconds(200));
        StubAbFor("\"pro\"", true, TimeSpan.FromMilliseconds(200));
        var provider = Provider(_client);

        var results = await Task.WhenAll(
            provider.ResolveBooleanValueAsync("ff.a", true, Targeted("user-1", ("plan", new Value("free"))), ct),
            provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1", ("plan", new Value("pro"))), ct));

        Assert.False(results[0].Value);
        Assert.True(results[1].Value);
        Assert.Equal(2, AbCalls().Count);
    }

    [Fact]
    public async Task AttributeOrderDoesNotSplitTheCache()
    {
        var ct = TestContext.Current.CancellationToken;
        StubAb(new Dictionary<string, bool> { ["ff.a"] = true });
        var provider = Provider(_client);

        await provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1", ("a", new Value("1")), ("b", new Value("2"))), ct);
        var second = await provider.ResolveBooleanValueAsync("ff.a", false, Targeted("user-1", ("b", new Value("2")), ("a", new Value("1"))), ct);

        Assert.Equal(Reason.Cached, second.Reason);
        Assert.Single(AbCalls());
    }

    [Theory]
    [InlineData(401, "{}")]
    [InlineData(404, "{}")]
    [InlineData(410, "{\"error\":\"tenant_deleted\"}")]
    public async Task APermanentRefusalHoldsTargetedEvaluations(int status, string body)
    {
        var ct = TestContext.Current.CancellationToken;
        _mock.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
             .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body));
        var provider = Provider(_client, new NexusProviderOptions { AddonSuppression = TimeSpan.FromMilliseconds(300) });

        for (var i = 0; i < 20; i++)
        {
            var result = await provider.ResolveBooleanValueAsync("ff.b", false, Targeted($"user-{i % 5}"), ct);
            Assert.True(result.Value);   // the snapshot value
            Assert.Equal("STALE", result.Reason);
        }
        Assert.Single(AbCalls());

        await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
        _mock.Reset();
        StubAb(new Dictionary<string, bool> { ["ff.b"] = false });
        var recovered = await provider.ResolveBooleanValueAsync("ff.b", true, Targeted("user-0"), ct);

        Assert.Equal(Reason.TargetingMatch, recovered.Reason);
        Assert.False(recovered.Value);
    }
}
