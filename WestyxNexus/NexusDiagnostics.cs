using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace Westyx.Nexus;

/// <summary>
/// The SDK's OpenTelemetry instrumentation: one <see cref="System.Diagnostics.ActivitySource"/>
/// and one <see cref="System.Diagnostics.Metrics.Meter"/>, both named
/// <c>Westyx.Nexus</c>.
/// </summary>
/// <remarks>
/// <para>
/// Turn them on by name, and nothing else is needed:
/// </para>
/// <code>
/// builder.Services.AddOpenTelemetry()
///     .WithTracing(t =&gt; t.AddSource(NexusDiagnostics.Name))
///     .WithMetrics(m =&gt; m.AddMeter(NexusDiagnostics.Name));
/// </code>
/// <para>
/// Both are inert until something subscribes - an <c>ActivitySource</c> with no
/// listener returns null from <c>StartActivity</c>, and an instrument nobody observes
/// does no work - so a consumer who wants neither pays for neither. They exist
/// because the SDK makes network calls on a background loop, which is the shape an
/// operator cannot diagnose from outside: a sync that has been failing for an hour is
/// invisible while the cache keeps serving.
/// </para>
/// <para>
/// There is no cache-age gauge. An observable gauge belongs to the meter rather than
/// to a client, so one per instance would register a duplicate instrument per client;
/// the age is <c>DateTimeOffset.UtcNow - client.SyncedAt</c>, which a consumer can
/// publish under their own name with the lifetime they actually have.
/// </para>
/// </remarks>
public static class NexusDiagnostics
{
    /// <summary>The name to pass to <c>AddSource</c> and <c>AddMeter</c>.</summary>
    public const string Name = "Westyx.Nexus";

    // The informational version, so a trace names the SDK that produced it. Read once:
    // an assembly's version does not change while the process runs. Declared before
    // the source and the meter rather than after: static field initializers run in
    // declaration order, so a later declaration hands both of them null.
    private static readonly string SdkVersion =
        typeof(NexusDiagnostics).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    /// <summary>
    /// Spans for the SDK's own HTTP work: <c>nexus.sync</c>,
    /// <c>nexus.token_exchange</c> and <c>nexus.evaluate_ab</c>.
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(Name, SdkVersion);

    internal static readonly Meter Meter = new(Name, SdkVersion);

    /// <summary>Sync attempts, tagged <c>outcome</c> = <c>ok</c> | <c>not_modified</c> | <c>failed</c>.</summary>
    internal static readonly Counter<long> Syncs =
        Meter.CreateCounter<long>("westyx.nexus.syncs", unit: "{sync}",
            description: "Sync attempts, tagged outcome=ok|not_modified|failed.");

    /// <summary>Session refreshes, tagged <c>outcome</c> and <c>wif.provider</c>.</summary>
    internal static readonly Counter<long> SessionRefreshes =
        Meter.CreateCounter<long>("westyx.nexus.session.refreshes", unit: "{refresh}",
            description: "WIF session refreshes, tagged wif.provider and outcome=ok|failed.");

    /// <summary>How long a sync took, whatever its outcome.</summary>
    internal static readonly Histogram<double> SyncDuration =
        Meter.CreateHistogram<double>("westyx.nexus.sync.duration", unit: "s",
            description: "Duration of a sync attempt, tagged outcome=ok|not_modified|failed.");
}
