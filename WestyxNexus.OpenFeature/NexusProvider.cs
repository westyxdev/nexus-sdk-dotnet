using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Model;
using Westyx.Nexus;

namespace Westyx.Nexus.OpenFeature;

/// <summary>
/// OpenFeature provider backed by a <see cref="NexusClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// Boolean evaluation is per-user when the <see cref="EvaluationContext"/> carries a targeting key:
/// the flag is evaluated through the Nexus AB Testing add-on, which applies its rollout percentage
/// and cohort rules to that identity. Without a targeting key the synced snapshot is read.
/// </para>
/// <para>
/// String, double, integer and structure resolutions come from config values and are never
/// targeted - a config has no per-user dimension in Nexus.
/// </para>
/// </remarks>
public sealed class NexusProvider : FeatureProvider
{
    /// <summary>
    /// The value is real but not authoritative for this evaluation. A literal because
    /// <see cref="Reason"/> does not define it; the specification permits reasons outside its set.
    /// </summary>
    private const string StaleReason = "STALE";

    /// <summary>
    /// The name <see cref="EvaluationContext.AsDictionary"/> carries the targeting key under. A
    /// literal because the SDK's own <c>TargetingKeyIndex</c> is internal.
    /// </summary>
    private const string TargetingKeyAttribute = "targetingKey";

    private readonly NexusClient _client;
    private readonly TargetingMemo _memo;
    private readonly ILogger _log;

    /// <summary>Initialises the provider with an existing, already-started client.</summary>
    public NexusProvider(NexusClient client, NexusProviderOptions? options = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));

        var opts = options ?? new NexusProviderOptions();
        opts.Validate();

        _memo = new TargetingMemo(opts.TargetingTtl, opts.MaxTargetingKeys, opts.AddonSuppression);
        _log = opts.LoggerFactory.CreateLogger("Westyx.Nexus.OpenFeature");
    }

    /// <inheritdoc/>
    public override Metadata GetMetadata() => new("Nexus");

    /// <summary>
    /// Resolves a feature flag, per-user when the evaluation context carries a targeting key.
    /// </summary>
    /// <remarks>
    /// The snapshot check comes first so an unknown key never reaches the AB endpoint, which answers
    /// <c>false</c> for a flag the project does not have - indistinguishable from "exists and off",
    /// and it would override the caller's default while claiming a successful targeted evaluation.
    /// <para>
    /// <c>SPLIT</c> is never reported: the endpoint returns booleans only, so a rollout bucket and a
    /// cohort match are indistinguishable here, and <c>TARGETING_MATCH</c> covers both.
    /// </para>
    /// </remarks>
    public override async Task<ResolutionDetails<bool>> ResolveBooleanValueAsync(
        string flagKey, bool defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default)
    {
        var snapshotValue = _client.FindFlag(flagKey);
        if (snapshotValue is null)
            return FlagNotFound(flagKey, defaultValue);

        var (targetingKey, attributes) = Targeting(context);
        if (string.IsNullOrEmpty(targetingKey))
            return SuccessBool(flagKey, snapshotValue.Value, Reason.Static);

        // Attributes are part of the key: cohort rules match on them, so another set is another answer.
        var cacheKey = TargetingMemo.CacheKey(targetingKey, attributes);
        if (_memo.TryLookup(cacheKey, flagKey, out var memoised))
            return SuccessBool(flagKey, memoised, Reason.Cached);

        // Without the add-on the snapshot is authoritative, not stale.
        if (_memo.AddonSuppressed)
            return SuccessBool(flagKey, snapshotValue.Value, Reason.Static);

        // Retrying cannot succeed until the environment is switched back on, lockdown is lifted
        // or the credential is accepted again.
        if (_memo.EnvironmentHeld || _memo.ServiceLockedHeld || _memo.RefusedHeld)
            return SuccessBool(flagKey, snapshotValue.Value, StaleReason);

        var keys = _client.GetAllFlags().Keys.ToArray();
        try
        {
            // The fetch is shared by every caller for this user, so one caller's token only ends its own wait.
            var values = await _memo.FetchOnceAsync(
                cacheKey, targetingKey, keys, attributes,
                (chunk, user, attrs) => _client.EvaluateABAsync(chunk, user, attrs, CancellationToken.None))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            _memo.ClearAddonSuppression();
            _memo.Store(cacheKey, values);

            if (values.TryGetValue(flagKey, out var targeted))
                return SuccessBool(flagKey, targeted, Reason.TargetingMatch);

            // In the snapshot but not in the response: the snapshot value is honest and not
            // authoritative for this user, which is what STALE means.
            return SuccessBool(flagKey, snapshotValue.Value, StaleReason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AfterFailedEvaluation(flagKey, snapshotValue.Value, ex);
        }
    }

    /// <summary>
    /// The resolution after a failed targeted evaluation: always the snapshot value, never an
    /// error - the specification returns the caller's default on an error, which would hand back
    /// false for a flag that is on because one request failed. Holds stop further requests where
    /// retrying cannot succeed yet.
    /// </summary>
    private ResolutionDetails<bool> AfterFailedEvaluation(string flagKey, bool snapshotValue, Exception ex)
    {
        switch (ex)
        {
            case NexusAbAddonNotAvailableException:
                // Without the add-on the snapshot is authoritative, not stale.
                _memo.SuppressAddon();
                Log.AddonNotActive(_log, flagKey, ex);
                return SuccessBool(flagKey, snapshotValue, Reason.Static);
            case NexusEnvironmentDisabledException:
                if (_memo.HoldEnvironment()) Log.EnvironmentDisabled(_log, flagKey);
                break;
            case NexusServiceLockedException:
                if (_memo.HoldServiceLocked()) Log.ServiceLocked(_log, flagKey);
                break;
            case NexusUnauthorizedException or NexusNotFoundException or NexusTenantDeletedException:
                // One request per evaluation against a revoked key would trip the brute-force guard.
                if (_memo.HoldRefused()) Log.TargetedEvaluationRefused(_log, flagKey, ex);
                break;
            default:
                Log.TargetedEvaluationFailed(_log, flagKey, ex);
                break;
        }
        return SuccessBool(flagKey, snapshotValue, StaleReason);
    }

    /// <inheritdoc/>
    public override Task<ResolutionDetails<string>> ResolveStringValueAsync(
        string flagKey, string defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default)
    {
        var (raw, found) = _client.GetConfig(flagKey);
        if (!found)
            return Task.FromResult(FlagNotFound(flagKey, defaultValue));

        var el = raw!.Value;
        if (el.ValueKind != JsonValueKind.String)
            return Task.FromResult(TypeMismatch(flagKey, defaultValue));

        var str = el.GetString() ?? string.Empty;
        return Task.FromResult(Success(flagKey, str, Reason.Static, str));
    }

    /// <inheritdoc/>
    public override Task<ResolutionDetails<double>> ResolveDoubleValueAsync(
        string flagKey, double defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default)
    {
        var (raw, found) = _client.GetConfig(flagKey);
        if (!found)
            return Task.FromResult(FlagNotFound(flagKey, defaultValue));

        var el = raw!.Value;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var d))
            return Task.FromResult(TypeMismatch(flagKey, defaultValue));

        // An integer past 2^53 has no unique double: 9007199254740993 would read as ...992.
        var text = el.GetRawText();
        if (IsIntegerLiteral(text) && !TryGetSafeInteger(text, out _))
            return Task.FromResult(TypeMismatch(flagKey, defaultValue));

        return Task.FromResult(Success(flagKey, d, Reason.Static, d.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <inheritdoc/>
    public override Task<ResolutionDetails<int>> ResolveIntegerValueAsync(
        string flagKey, int defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default)
    {
        var (raw, found) = _client.GetConfig(flagKey);
        if (!found)
            return Task.FromResult(FlagNotFound(flagKey, defaultValue));

        var el = raw!.Value;
        if (el.ValueKind != JsonValueKind.Number)
            return Task.FromResult(TypeMismatch(flagKey, defaultValue));

        if (el.TryGetInt32(out var i))
            return Task.FromResult(Success(flagKey, i, Reason.Static, i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        // A mismatch rather than a saturated value: int.MaxValue for 9007199254740993 would be a
        // wrong answer presented as a success.
        return Task.FromResult(TypeMismatch(flagKey, defaultValue));
    }

    /// <inheritdoc/>
    public override Task<ResolutionDetails<Value>> ResolveStructureValueAsync(
        string flagKey, Value defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default)
    {
        var (raw, found) = _client.GetConfig(flagKey);
        if (!found)
            return Task.FromResult(FlagNotFound(flagKey, defaultValue));

        return Task.FromResult(Success(flagKey, ConvertToValue(raw!.Value), Reason.Static));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static ResolutionDetails<T> Success<T>(string key, T value, string reason, string? variant = null) =>
        new(key, value, ErrorType.None, reason, variant);

    /// <summary>
    /// The variant is lowercase rather than <c>bool.ToString()</c>: every Westyx Nexus SDK reports
    /// the string form of the resolved value, and <c>"True"</c> would be a second spelling of one
    /// value for a consumer grouping evaluations across languages.
    /// </summary>
    private static ResolutionDetails<bool> SuccessBool(string key, bool value, string reason) =>
        Success(key, value, reason, value ? "true" : "false");

    private static ResolutionDetails<T> FlagNotFound<T>(string key, T defaultValue) =>
        new(key, defaultValue, ErrorType.FlagNotFound, Reason.Default,
            errorMessage: $"Flag or config '{key}' not found in Nexus cache.");

    private static ResolutionDetails<T> TypeMismatch<T>(string key, T defaultValue) =>
        new(key, defaultValue, ErrorType.TypeMismatch, Reason.Error,
            errorMessage: $"Config '{key}' cannot be converted to {typeof(T).Name}.");

    /// <summary>
    /// Splits an evaluation context into the targeting key and the string attributes cohort rules
    /// are matched against.
    /// </summary>
    /// <remarks>
    /// A non-string attribute is left out and logged, not converted: Nexus compares cohort values as
    /// strings and no conversion is both obvious and lossless, so a silent drop would be a cohort
    /// rule that fails to match with nothing pointing at the cause.
    /// </remarks>
    private (string? TargetingKey, IDictionary<string, string> Attributes) Targeting(EvaluationContext? context)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context is null)
            return (null, attributes);

        foreach (var (name, value) in context.AsDictionary())
        {
            // The targeting key travels in its own request field, but AsDictionary() carries it as
            // an entry too - without this it would also be sent as a cohort attribute, leaking the
            // identity into a field it does not belong in.
            if (name == TargetingKeyAttribute)
                continue;

            if (value.IsString)
            {
                attributes[name] = value.AsString!;
                continue;
            }
            Log.NonStringAttributeDropped(_log, name);
        }

        return (context.TargetingKey, attributes);
    }

    /// <summary>
    /// Converts a JSON config value into the OpenFeature value model.
    /// </summary>
    /// <remarks>
    /// Objects become structures and arrays become lists, recursively. An integer that fits stays an
    /// integer, so a caller does not read <c>3.0</c> for <c>3</c>, and a JSON null becomes a null
    /// <see cref="Value"/> rather than being dropped - dropping it would shift every array position
    /// after it.
    /// </remarks>
    private static Value ConvertToValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True   => new Value(true),
        JsonValueKind.False  => new Value(false),
        JsonValueKind.String => new Value(el.GetString() ?? string.Empty),
        JsonValueKind.Null   => new Value(),
        JsonValueKind.Number => NumberToValue(el),
        JsonValueKind.Array  => new Value(el.EnumerateArray().Select(ConvertToValue).ToList()),
        JsonValueKind.Object => new Value(new Structure(
            el.EnumerateObject().ToDictionary(p => p.Name, p => ConvertToValue(p.Value), StringComparer.Ordinal))),
        _ => new Value(),
    };

    /// <summary>
    /// Carries a JSON number as an integer when it fits an int, as a double when it is an integer
    /// within +-2^53 (exact there), as its exact decimal text beyond that, and as a double otherwise.
    /// </summary>
    /// <remarks>
    /// <see cref="Value"/> holds a number as a 32-bit <c>int</c> or a <c>double</c>, so an integer
    /// too large for the int slot has no numeric home: a double would answer 9007199254740992 for
    /// 9007199254740993 and report it as a success. Fractional numbers stay doubles.
    /// <para>
    /// <c>ResolveIntegerValue</c> answers <c>TYPE_MISMATCH</c> for the same value because there the
    /// caller asked for an <c>int</c> and cannot have one; here failing over one field would lose
    /// the rest of a valid object.
    /// </para>
    /// </remarks>
    private static Value NumberToValue(JsonElement el)
    {
        if (el.TryGetInt32(out var i))
            return new Value(i);

        var raw = el.GetRawText();
        if (IsIntegerLiteral(raw))
            return TryGetSafeInteger(raw, out var exact) ? new Value((double)exact) : new Value(raw);

        if (el.TryGetDouble(out var d))
            return new Value(d);
        return new Value(raw);
    }

    private const long MaxSafeInteger = 1L << 53;

    /// <summary>An integer literal within +-2^53, which a double holds exactly.</summary>
    /// <remarks>A range check, never <c>Math.Abs</c>, which throws on <c>long.MinValue</c>.</remarks>
    private static bool TryGetSafeInteger(string raw, out long value)
        => long.TryParse(raw, System.Globalization.NumberStyles.AllowLeadingSign,
               System.Globalization.CultureInfo.InvariantCulture, out value)
           && value is >= -MaxSafeInteger and <= MaxSafeInteger;

    /// <summary>An optional sign followed by digits only - no fraction, no exponent.</summary>
    private static bool IsIntegerLiteral(string raw)
    {
        var start = raw.Length > 0 && raw[0] == '-' ? 1 : 0;
        if (start >= raw.Length) return false;

        for (var i = start; i < raw.Length; i++)
        {
            if (!char.IsAsciiDigit(raw[i])) return false;
        }
        return true;
    }
}
