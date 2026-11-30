namespace Westyx.Nexus;

/// <summary>
/// Observes the SSE stream's lifecycle without scraping log output. Opt-in: leave
/// <see cref="NexusConfig.Observer"/> null and the SDK uses
/// <see cref="NoopStreamObserver"/>. It is independent of the logger - text for
/// operators there, structured events for tooling here.
/// <para>
/// Implementations MUST return promptly. The SDK calls them synchronously from its
/// own task and does not protect against a blocking observer, so anything
/// substantial (network I/O, lock contention) belongs on your own task.
/// </para>
/// <para>Every hook has an empty default, so an implementation writes only the ones it needs.</para>
/// </summary>
public interface IStreamObserver
{
    /// <summary>Called once each time <c>GET /v1/stream</c> returns 200 OK and the SDK is ready to read events.</summary>
    void OnConnected() { }

    /// <summary>
    /// Called when an active stream connection ends. <paramref name="cause"/>
    /// is null for clean shutdown (e.g. cancellation) and non-null for
    /// transport errors or unexpected server-side closes.
    /// </summary>
    void OnDisconnected(Exception? cause) { }

    /// <summary>
    /// Called for every recognised SSE event before the SDK runs the
    /// event-triggered sync. <paramref name="eventName"/> is the event-type
    /// token (e.g. <c>"config.updated"</c>). Events whose name is not on
    /// the SDK's whitelist do not trigger this callback.
    /// </summary>
    void OnEvent(string eventName) { }

    /// <summary>
    /// Called before the SDK sleeps on the backoff and retries after a
    /// transport error. <paramref name="attempt"/> is the 1-based consecutive
    /// failure counter (≤ the SDK's max-retries threshold, currently 3).
    /// </summary>
    void OnReconnectAttempt(int attempt) { }

    /// <summary>
    /// Called when the SDK gives up reconnecting and switches to polling-only
    /// mode. <paramref name="reason"/> is <see cref="FallbackReason.MaxErrors"/>
    /// or <see cref="FallbackReason.RateLimited"/> today; treat unrecognised
    /// values as opaque.
    /// </summary>
    void OnFallback(string reason) { }

    /// <summary>
    /// Called when the backend returns 429 with a quarantine body
    /// (<c>{"error":"quarantined"}</c>).
    /// The SDK pauses sync until <paramref name="expiresAt"/>.
    /// </summary>
    void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
}

/// <summary>
/// Default observer used when <see cref="NexusConfig.Observer"/> is null.
/// All methods are no-ops.
/// </summary>
public sealed class NoopStreamObserver : IStreamObserver
{
    /// <summary>Singleton instance.</summary>
    public static readonly NoopStreamObserver Instance = new();

    /// <inheritdoc/>
    public void OnConnected() { }
    /// <inheritdoc/>
    public void OnDisconnected(Exception? cause) { }
    /// <inheritdoc/>
    public void OnEvent(string eventName) { }
    /// <inheritdoc/>
    public void OnReconnectAttempt(int attempt) { }
    /// <inheritdoc/>
    public void OnFallback(string reason) { }
    /// <inheritdoc/>
    public void OnQuarantined(string reason, DateTimeOffset expiresAt) { }
}

/// <summary>Sentinel reason values passed to <see cref="IStreamObserver.OnFallback"/>.</summary>
public static class FallbackReason
{
    /// <summary>Three consecutive transport errors - backoff exhausted.</summary>
    public const string MaxErrors = "max-errors";

    /// <summary>Server returned 429 Too Many Requests (tier connection-limit hit).</summary>
    public const string RateLimited = "rate-limited";

    /// <summary>The service's environment is switched off; the stream retries on the polling schedule.</summary>
    public const string EnvironmentDisabled = "environment-disabled";

    /// <summary>The service is under emergency lockdown; the stream stops reconnecting.</summary>
    public const string ServiceLocked = "service-locked";

    /// <summary>
    /// The server refused permanently (401, 404 or 410 <c>tenant_deleted</c>); the
    /// stream retries once per halt interval. See <see cref="NexusClient.HaltReason"/>.
    /// </summary>
    public const string Halted = "halted";
}
