using System.Net;
using System.Text.Json;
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
/// Unit tests for <see cref="NexusProvider"/>.
/// Uses WireMock.Net so that NexusClient performs a real initial sync, then
/// assertions are exercised entirely against the in-memory cache.
/// </summary>
public sealed class NexusProviderTests : IDisposable
{
    // ── Constants ────────────────────────────────────────────────────────────

    private const string TestKey = "wxs_testsecretkey000000000000000000000000000000000000"; // nosemgrep: generic.secrets.security.detected-picatic-api-key.detected-picatic-api-key,generic.secrets.security.detected-generic-secret.detected-generic-secret -- fake test key, not a real secret
    private const string SyncPath = "/v1/sync";

    // ── Wire payload ─────────────────────────────────────────────────────────

    private static readonly object SyncPayload = new
    {
        synced_at = "2026-06-16T12:00:00Z",
        key_type  = "sk",
        configs   = new Dictionary<string, object>
        {
            ["str.key"]    = new { value = "hello",   source = "service" },
            ["num.key"]    = new { value = 42.5,      source = "service" },
            ["int.key"]    = new { value = 7,         source = "service" },
            ["bool.key"]   = new { value = true,      source = "service" },
            ["obj.key"]    = new { value = new { nested = "val" }, source = "service" },
        },
        secrets   = new Dictionary<string, object>(),
        flags     = new Dictionary<string, object>
        {
            ["enabled.flag"]  = new { is_active = true,  source = "service" },
            ["disabled.flag"] = new { is_active = false, source = "service" },
        },
    };

    // ── Fixtures ─────────────────────────────────────────────────────────────

    private readonly WireMockServer _mock;
    private readonly NexusClient    _client;
    private readonly NexusProvider  _provider;

    public NexusProviderTests()
    {
        _mock = WireMockServer.Start();
        _mock
            .Given(Request.Create().WithPath(SyncPath).UsingGet())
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

    // ── Metadata ─────────────────────────────────────────────────────────────

    [Fact]
    public void GetMetadata_ReturnsNexus()
    {
        Assert.Equal("Nexus", _provider.GetMetadata().Name);
    }

    // ── Boolean (flags) ──────────────────────────────────────────────────────

    [Fact]
    public async Task ResolveBooleanValue_EnabledFlag_ReturnsTrue()
    {
        var result = await _provider.ResolveBooleanValueAsync("enabled.flag", false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Value);
        Assert.Equal(ErrorType.None, result.ErrorType);
        Assert.Equal(Reason.Static, result.Reason);
    }

    [Fact]
    public async Task ResolveBooleanValue_DisabledFlag_ReturnsFalse()
    {
        var result = await _provider.ResolveBooleanValueAsync("disabled.flag", true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.Value);
        Assert.Equal(ErrorType.None, result.ErrorType);
    }

    /// <summary>
    /// A flag the snapshot does not hold is FLAG_NOT_FOUND, not a successful resolution of the
    /// caller's default. Reporting success made a mistyped flag key indistinguishable from a flag
    /// deliberately turned off.
    /// </summary>
    [Fact]
    public async Task ResolveBooleanValue_MissingFlag_IsFlagNotFound()
    {
        var result = await _provider.ResolveBooleanValueAsync("nonexistent", true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Value);   // the caller's default
        Assert.Equal(ErrorType.FlagNotFound, result.ErrorType);
        Assert.Equal(Reason.Default, result.Reason);
    }

    // ── String ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ResolveStringValue_StringConfig_ReturnsValue()
    {
        var result = await _provider.ResolveStringValueAsync("str.key", "default", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("hello", result.Value);
        Assert.Equal(ErrorType.None, result.ErrorType);
        Assert.Equal(Reason.Static, result.Reason);
    }

    [Fact]
    public async Task ResolveStringValue_MissingKey_FlagNotFound()
    {
        var result = await _provider.ResolveStringValueAsync("missing", "default", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("default", result.Value);
        Assert.Equal(ErrorType.FlagNotFound, result.ErrorType);
        Assert.Equal(Reason.Default, result.Reason);
    }

    [Fact]
    public async Task ResolveStringValue_NumericConfig_TypeMismatch()
    {
        var result = await _provider.ResolveStringValueAsync("num.key", "default", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("default", result.Value);
        Assert.Equal(ErrorType.TypeMismatch, result.ErrorType);
    }

    // ── Double ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ResolveDoubleValue_NumericConfig_ReturnsValue()
    {
        var result = await _provider.ResolveDoubleValueAsync("num.key", 0.0, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(42.5, result.Value);
        Assert.Equal(ErrorType.None, result.ErrorType);
    }

    [Fact]
    public async Task ResolveDoubleValue_MissingKey_FlagNotFound()
    {
        var result = await _provider.ResolveDoubleValueAsync("missing", 1.5, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1.5, result.Value);
        Assert.Equal(ErrorType.FlagNotFound, result.ErrorType);
    }

    [Fact]
    public async Task ResolveDoubleValue_StringConfig_TypeMismatch()
    {
        var result = await _provider.ResolveDoubleValueAsync("str.key", 0.0, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0.0, result.Value);
        Assert.Equal(ErrorType.TypeMismatch, result.ErrorType);
    }

    // ── Integer ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ResolveIntegerValue_IntConfig_ReturnsValue()
    {
        var result = await _provider.ResolveIntegerValueAsync("int.key", 0, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(7, result.Value);
        Assert.Equal(ErrorType.None, result.ErrorType);
    }

    [Fact]
    public async Task ResolveIntegerValue_MissingKey_FlagNotFound()
    {
        var result = await _provider.ResolveIntegerValueAsync("missing", 99, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(99, result.Value);
        Assert.Equal(ErrorType.FlagNotFound, result.ErrorType);
    }

    [Fact]
    public async Task ResolveIntegerValue_StringConfig_TypeMismatch()
    {
        var result = await _provider.ResolveIntegerValueAsync("str.key", 0, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, result.Value);
        Assert.Equal(ErrorType.TypeMismatch, result.ErrorType);
    }

    // ── Structure ─────────────────────────────────────────────────────────────

    /// <summary>
    /// An object config resolves to a real structure, not to its JSON text.
    /// </summary>
    /// <remarks>
    /// AsStructure() is asserted rather than NotNull on the Value: serialised JSON text passes a
    /// NotNull assertion too, so only this distinguishes a real structure from its text.
    /// </remarks>
    [Fact]
    public async Task ResolveStructureValue_ObjectConfig_ReturnsARealStructure()
    {
        var result = await _provider.ResolveStructureValueAsync("obj.key", new Value(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ErrorType.None, result.ErrorType);
        Assert.Equal(Reason.Static, result.Reason);

        var structure = result.Value.AsStructure;
        Assert.NotNull(structure);
        Assert.Equal("val", structure!.GetValue("nested").AsString);
    }

    [Fact]
    public async Task ResolveStructureValue_MissingKey_FlagNotFound()
    {
        var defaultVal = new Value();
        var result = await _provider.ResolveStructureValueAsync("missing", defaultVal, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ErrorType.FlagNotFound, result.ErrorType);
    }

    // ── Variant ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The variant reported is always the resolved value's string form, using a lowercase spelling
    /// for booleans. <c>bool.ToString()</c> yields "True", which is why the boolean cases assert
    /// lowercase specifically.
    /// </summary>
    [Theory]
    [InlineData("enabled.flag", "true")]
    [InlineData("disabled.flag", "false")]
    public async Task ResolveBooleanValue_ReportsTheValueAsALowercaseVariant(string flag, string expected)
    {
        var result = await _provider.ResolveBooleanValueAsync(flag, false, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Variant);
    }

    [Fact]
    public async Task ScalarResolutions_ReportTheValueAsTheVariant()
    {
        Assert.Equal("hello", (await _provider.ResolveStringValueAsync("str.key", "x", cancellationToken: TestContext.Current.CancellationToken)).Variant);
        Assert.Equal("42.5", (await _provider.ResolveDoubleValueAsync("num.key", 0, cancellationToken: TestContext.Current.CancellationToken)).Variant);
        Assert.Equal("7", (await _provider.ResolveIntegerValueAsync("int.key", 0, cancellationToken: TestContext.Current.CancellationToken)).Variant);
    }

    /// <summary>
    /// A composite value has no short semantic identifier, and serialising one into a variant would
    /// produce an unbounded string nobody can use as a variant name.
    /// </summary>
    [Fact]
    public async Task ResolveStructureValue_ReportsNoVariant()
    {
        var result = await _provider.ResolveStructureValueAsync("obj.key", new Value(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(result.Variant);
    }
}
