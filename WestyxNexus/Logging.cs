using Microsoft.Extensions.Logging;

namespace Westyx.Nexus;

/// <summary>
/// Logger category names used by the SDK. The client takes an
/// <see cref="ILoggerFactory"/> rather than a pre-resolved
/// <c>ILogger&lt;NexusClient&gt;</c> precisely so these can exist: an operator
/// can raise the SSE stream to Debug without drowning in sync chatter.
/// </summary>
internal static class LogCategories
{
    internal const string Client = "Westyx.Nexus.NexusClient";
    internal const string Stream = "Westyx.Nexus.Stream";
    internal const string Wif    = "Westyx.Nexus.Wif";
}

/// <summary>
/// Compile-time log message definitions.
///
/// <para>
/// These replace interpolated message strings. An interpolated message produces
/// one unique message template per invocation, which makes the events
/// ungroupable in any log aggregator - you cannot ask "how often did the SSE
/// stream drop" if every drop has a different message string. The
/// <c>LoggerMessage</c> source generator emits a cached, allocation-free
/// delegate per event and keeps the parameters as structured fields.
/// </para>
///
/// <para>
/// <b>No message here may carry a secret value, an API key, a session JWT or a
/// workload OIDC token</b> - not even truncated. Key names are not values and may appear.
/// <c>NexusSecretLoggingTests</c> enforces this and will fail the build if a
/// future message breaks it.
/// </para>
/// </summary>
internal static partial class Log
{
    // ── Client lifecycle ────────────────────────────────────────────────────

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
        Message = "Derived a separate streaming HttpClient (Timeout=Infinite) from the supplied client (Timeout={SyncTimeout}) - required for long-lived SSE")]
    internal static partial void DerivedStreamingClient(ILogger logger, TimeSpan syncTimeout);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information,
        Message = "Nexus client ready (key_type={KeyType}, kind={Kind}, ttl={Ttl}, wif={WifProvider})")]
    internal static partial void ClientReady(ILogger logger, KeyType keyType, string kind, TimeSpan ttl, string wifProvider);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information,
        Message = "Nexus client loaded configs=[{ConfigKeys}] secrets=[{SecretKeys}] flags=[{FlagKeys}]")]
    internal static partial void StartupSummary(ILogger logger, string configKeys, string secretKeys, string flagKeys);

    // ── Sync ────────────────────────────────────────────────────────────────

    [LoggerMessage(EventId = 10, Level = LogLevel.Debug,
        Message = "Sync 304 Not Modified - cache retained")]
    internal static partial void SyncNotModified(ILogger logger);

    [LoggerMessage(EventId = 11, Level = LogLevel.Debug,
        Message = "Sync OK - configs={ConfigCount} secrets={SecretCount} flags={FlagCount} key_type={KeyType} kind={Kind}")]
    internal static partial void SyncOk(ILogger logger, int configCount, int secretCount, int flagCount, string keyType, string kind);

    [LoggerMessage(EventId = 12, Level = LogLevel.Error,
        Message = "Background sync failed, serving stale cache")]
    internal static partial void BackgroundSyncFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 13, Level = LogLevel.Error,
        Message = "A post-sync callback threw; the sync itself succeeded and the cache is updated")]
    internal static partial void SyncCallbackFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 14, Level = LogLevel.Warning,
        Message = "Sync left out {ResourceType} '{Key}' ({Code}): {Detail}")]
    internal static partial void SyncOmitted(ILogger logger, string resourceType, string key, string code, string detail);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning,
        Message = "The service's environment is switched off for this project; serving the cached snapshot and retrying every {Interval}")]
    internal static partial void EnvironmentDisabled(ILogger logger, TimeSpan interval);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning,
        Message = "The service is locked down; serving the cached snapshot and halting background sync")]
    internal static partial void ServiceLocked(ILogger logger);

    // ── File-type secrets (paths and key hashes only, never values) ─────────

    [LoggerMessage(EventId = 20, Level = LogLevel.Error,
        Message = "Failed to write file-type secret (key hash {KeyHash}) to '{Path}'")]
    internal static partial void FileSecretWriteFailed(ILogger logger, string keyHash, string path, Exception ex);

    [LoggerMessage(EventId = 21, Level = LogLevel.Error,
        Message = "Failed to delete temp secret file '{Path}'")]
    internal static partial void TempSecretDeleteFailed(ILogger logger, string path, Exception ex);

    [LoggerMessage(EventId = 22, Level = LogLevel.Error,
        Message = "Failed to delete the secret directory '{Path}'")]
    internal static partial void TempSecretDirDeleteFailed(ILogger logger, string path);

    [LoggerMessage(EventId = 23, Level = LogLevel.Error,
        Message = "Stream observer callback '{Hook}' threw; the SDK absorbed it and carried on")]
    internal static partial void ObserverCallbackFailed(ILogger logger, string hook, Exception ex);

    [LoggerMessage(EventId = 24, Level = LogLevel.Error,
        Message = "The SSE stream loop faulted unexpectedly and has stopped")]
    internal static partial void StreamLoopFaulted(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 25, Level = LogLevel.Warning,
        Message = "SSE stream deadline elapsed with no data; reconnecting")]
    internal static partial void SseDeadlineElapsed(ILogger logger);

    // ── Workload Identity Federation ────────────────────────────────────────

    [LoggerMessage(EventId = 30, Level = LogLevel.Information,
        Message = "WIF session refreshed (provider={WifProvider}, kind={ServiceKind})")]
    internal static partial void WifSessionRefreshed(ILogger logger, string wifProvider, string serviceKind);

    [LoggerMessage(EventId = 31, Level = LogLevel.Error,
        Message = "WIF session refresh failed")]
    internal static partial void WifSessionRefreshFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 32, Level = LogLevel.Error,
        Message = "Pre-emptive WIF refresh failed")]
    internal static partial void WifPreemptiveRefreshFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning,
        Message = "Developer WIF credentials for {Authority} are not usable - they expire at {ExpiresAt:O}, inside the {RefreshWindow} the SDK refreshes ahead of; run 'westyx dev setup --service={ServiceName}' to renew")]
    internal static partial void WifDeveloperCredentialsExpired(
        ILogger logger, string authority, DateTimeOffset expiresAt, TimeSpan refreshWindow, string serviceName);

    // ── SSE stream ──────────────────────────────────────────────────────────

    [LoggerMessage(EventId = 40, Level = LogLevel.Information,
        Message = "SSE stream connected")]
    internal static partial void SseConnected(ILogger logger);

    [LoggerMessage(EventId = 41, Level = LogLevel.Error,
        Message = "SSE transport error (attempt {Attempt}/{MaxAttempts})")]
    internal static partial void SseTransportError(ILogger logger, int attempt, int maxAttempts, Exception ex);

    [LoggerMessage(EventId = 42, Level = LogLevel.Information,
        Message = "SSE hit {MaxAttempts} consecutive transport errors - falling back to TTL polling")]
    internal static partial void SseFallbackToPolling(ILogger logger, int maxAttempts);

    [LoggerMessage(EventId = 43, Level = LogLevel.Information,
        Message = "SSE reconnect scheduled in {Delay}")]
    internal static partial void SseReconnectScheduled(ILogger logger, TimeSpan delay);

    [LoggerMessage(EventId = 44, Level = LogLevel.Information,
        Message = "SSE 429 with no Retry-After - reconnecting in {Delay}")]
    internal static partial void SseThrottledNoRetryAfter(ILogger logger, TimeSpan delay);

    [LoggerMessage(EventId = 45, Level = LogLevel.Information,
        Message = "SSE 429 quarantined until {ExpiresAt:O} (reason={Reason}) - sleeping {Delay} before reconnect")]
    internal static partial void SseQuarantined(ILogger logger, DateTimeOffset expiresAt, string reason, TimeSpan delay);

    [LoggerMessage(EventId = 46, Level = LogLevel.Information,
        Message = "SSE 429 Too Many Requests with no Retry-After header - scheduling reconnect")]
    internal static partial void SseThrottledNoHeader(ILogger logger);

    [LoggerMessage(EventId = 47, Level = LogLevel.Information,
        Message = "SSE 429 Too Many Requests - honouring Retry-After={RetryAfter} before reconnect")]
    internal static partial void SseHonouringRetryAfter(ILogger logger, TimeSpan retryAfter);

    [LoggerMessage(EventId = 48, Level = LogLevel.Error,
        Message = "SSE line exceeded {MaxBytes} bytes - reconnecting")]
    internal static partial void SseLineTooLong(ILogger logger, int maxBytes);

    [LoggerMessage(EventId = 49, Level = LogLevel.Debug,
        Message = "SSE event=auth_expiring - triggering session refresh")]
    internal static partial void SseAuthExpiring(ILogger logger);

    [LoggerMessage(EventId = 50, Level = LogLevel.Debug,
        Message = "SSE event={EventName} - triggering sync")]
    internal static partial void SseTriggeringSync(ILogger logger, string eventName);

    [LoggerMessage(EventId = 51, Level = LogLevel.Error,
        Message = "SSE-triggered sync failed")]
    internal static partial void SseTriggeredSyncFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 52, Level = LogLevel.Warning,
        Message = "SSE refused: the service's environment is switched off - reconnecting in {Delay}")]
    internal static partial void SseEnvironmentDisabled(ILogger logger, TimeSpan delay);

    [LoggerMessage(EventId = 53, Level = LogLevel.Warning,
        Message = "SSE refused: the service is locked down - stopping stream reconnects")]
    internal static partial void SseServiceLocked(ILogger logger);

    [LoggerMessage(EventId = 54, Level = LogLevel.Warning,
        Message = "Background work was still running {Timeout} after disposal; shared resources are released when it ends")]
    internal static partial void BackgroundWorkOutlivedDispose(ILogger logger, TimeSpan timeout);

    [LoggerMessage(EventId = 55, Level = LogLevel.Warning,
        Message = "SSE refused permanently ({Reason}); the stream retries once every {RetryInterval}")]
    internal static partial void SseHalted(ILogger logger, NexusHaltReason reason, TimeSpan retryInterval);

    [LoggerMessage(EventId = 56, Level = LogLevel.Warning,
        Message = "Background sync refused permanently ({Reason}); serving the cache and retrying once every {RetryInterval}")]
    internal static partial void SyncHalted(ILogger logger, NexusHaltReason reason, TimeSpan retryInterval);

    [LoggerMessage(EventId = 57, Level = LogLevel.Error,
        Message = "Background work failed unexpectedly; the client keeps serving its cache")]
    internal static partial void BackgroundWorkFailed(ILogger logger, Exception ex);
}
