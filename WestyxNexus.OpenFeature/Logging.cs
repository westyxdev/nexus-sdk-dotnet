using Microsoft.Extensions.Logging;

namespace Westyx.Nexus.OpenFeature;

/// <summary>
/// Internal - source-generated log messages for the provider.
/// </summary>
/// <remarks>
/// Generated rather than interpolated so a disabled level costs no allocation and
/// no string work: an evaluation happens on the request path, and the two debug
/// messages here fire once per targeted evaluation. Mirrors the core SDK's
/// <c>Westyx.Nexus.Log</c>. Event ids start at 200 to stay clear of it.
/// </remarks>
internal static partial class Log
{
    [LoggerMessage(EventId = 200, Level = LogLevel.Debug,
        Message = "AB Testing add-on is not active; serving the synced snapshot for {FlagKey}")]
    internal static partial void AddonNotActive(ILogger logger, string flagKey, Exception ex);

    [LoggerMessage(EventId = 201, Level = LogLevel.Debug,
        Message = "Targeted evaluation failed; serving the synced snapshot for {FlagKey}")]
    internal static partial void TargetedEvaluationFailed(ILogger logger, string flagKey, Exception ex);

    [LoggerMessage(EventId = 202, Level = LogLevel.Debug,
        Message = "Dropping non-string evaluation-context attribute {Attribute}: Nexus cohort rules " +
                  "compare strings, so format the value at the call site")]
    internal static partial void NonStringAttributeDropped(ILogger logger, string attribute);

    [LoggerMessage(EventId = 203, Level = LogLevel.Warning,
        Message = "The environment is switched off; targeted evaluations serve the synced snapshot (first seen for {FlagKey})")]
    internal static partial void EnvironmentDisabled(ILogger logger, string flagKey);

    [LoggerMessage(EventId = 204, Level = LogLevel.Warning,
        Message = "The service is locked down; targeted evaluations serve the synced snapshot (first seen for {FlagKey})")]
    internal static partial void ServiceLocked(ILogger logger, string flagKey);

    [LoggerMessage(EventId = 205, Level = LogLevel.Warning,
        Message = "Targeted evaluation of {FlagKey} was refused permanently; serving the snapshot without requests for the hold window")]
    internal static partial void TargetedEvaluationRefused(ILogger logger, string flagKey, Exception ex);
}
