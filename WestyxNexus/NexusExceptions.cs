namespace Westyx.Nexus;

/// <summary>
/// Base class for all SDK-thrown exceptions. Catch this to handle every
/// Nexus-related error in one place.
/// </summary>
public abstract class NexusException : Exception
{
    /// <inheritdoc/>
    protected NexusException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}

/// <summary>
/// Thrown by <see cref="NexusClient.CreateAsync(NexusConfig, CancellationToken)"/> when a configuration value
/// cannot be meant - a zero TTL, a negative reconnect interval - rather than
/// silently replacing it with a default. The value is reported so the mistake is
/// visible where it was made.
/// </summary>
public sealed class NexusConfigException : NexusException
{
    /// <summary>The <see cref="NexusConfig"/> property at fault.</summary>
    public string Option { get; }

    /// <inheritdoc/>
    public NexusConfigException(string option, string requirement)
        : base($"NexusConfig.{option}: {requirement}")
    {
        Option = option;
    }
}

/// <summary>
/// Thrown by <see cref="NexusClient.CreateAsync(NexusConfig, CancellationToken)"/> when the initial
/// blocking sync fails.
/// The <see cref="Exception.InnerException"/> contains the underlying cause.
/// </summary>
public sealed class NexusInitException : NexusException
{
    /// <inheritdoc/>
    public NexusInitException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}

/// <summary>
/// Thrown when the server returns HTTP 401 - invalid API key or
/// slug/key mismatch (Double-Gate failure).
/// </summary>
public sealed class NexusUnauthorizedException : NexusException
{
    /// <inheritdoc/>
    public NexusUnauthorizedException(string message = "Unauthorized - invalid API key or endpoint mismatch.")
        : base(message) { }
}

/// <summary>
/// Thrown when the server returns HTTP 404 - unknown subdomain or resource.
/// </summary>
public sealed class NexusNotFoundException : NexusException
{
    /// <inheritdoc/>
    public NexusNotFoundException(string message = "Resource not found on the Nexus backend.")
        : base(message) { }
}

/// <summary>
/// Thrown by <see cref="NexusClient.GetSecret"/> when the client was
/// initialised with a <c>wxp_</c> key. Secrets are never included in
/// public-key sync responses.
/// </summary>
public sealed class NexusPublicKeyException : NexusException
{
    /// <inheritdoc/>
    public NexusPublicKeyException(string message = "Secrets are not accessible with a public (wxp_) key.")
        : base(message) { }
}

/// <summary>
/// Thrown by <see cref="NexusClient.GetSecret"/> when the requested key
/// does not exist in the local cache.
/// </summary>
public sealed class NexusSecretNotFoundException : NexusException
{
    /// <summary>The secret key that was not found.</summary>
    public string SecretKey { get; }

    /// <inheritdoc/>
    public NexusSecretNotFoundException(string secretKey)
        : base($"Secret '{Truncate(secretKey)}' not found in cache.")
    {
        SecretKey = secretKey;
    }

    // The key reaches a message, so it is bounded; a null one is the caller's bug
    // and is reported as such rather than dereferenced.
    private static string Truncate(string secretKey)
    {
        ArgumentNullException.ThrowIfNull(secretKey);
        return secretKey.Length > 128 ? secretKey[..128] : secretKey;
    }
}

/// <summary>
/// Thrown when the backend returns HTTP 402 - the tenant has at least one
/// invoice overdue by more than 14 days. The SDK throttles the background
/// refresh to one attempt every five minutes and continues serving the last
/// cached snapshot. The condition clears automatically when a subsequent sync
/// succeeds, including a 304.
/// </summary>
public sealed class NexusBillingException : NexusException
{
    /// <inheritdoc/>
    public NexusBillingException(string message = "Payment required - tenant has overdue invoices.")
        : base(message) { }
}

/// <summary>
/// Thrown by <see cref="NexusClient.GetSecret"/> when the service's
/// <c>kind</c> is <c>"frontend"</c>. Frontend services are public by design
/// and must not hold secrets, regardless of the configured key type.
/// </summary>
public sealed class NexusServiceKindMismatchException : NexusException
{
    /// <inheritdoc/>
    public NexusServiceKindMismatchException(string message = "Operation not allowed: secrets are not available on frontend services.")
        : base(message) { }
}

/// <summary>
/// Thrown when <c>NexusConfig.Wif</c> is configured but no usable
/// workload-identity token source could be resolved. Either no provider
/// matched the running environment (k8s/aws/gcp/azure auto-detect failed)
/// or an explicit token source returned an empty token.
/// </summary>
public sealed class NexusWifNotConfiguredException : NexusException
{
    /// <inheritdoc/>
    public NexusWifNotConfiguredException(string message = "Workload identity federation is not configured for this environment.")
        : base(message) { }
}

/// <summary>
/// Thrown when <c>POST /v1/auth/token-exchange</c> returns a non-2xx
/// response, or when the response cannot be decoded.
/// </summary>
public sealed class NexusWifTokenExchangeFailedException : NexusException
{
    /// <inheritdoc/>
    public NexusWifTokenExchangeFailedException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}

/// <summary>
/// Thrown when the WIF session JWT has expired and the SDK could not refresh
/// it. The cache continues to serve data; refresh will be retried on the
/// next read.
/// </summary>
public sealed class NexusSessionExpiredException : NexusException
{
    /// <inheritdoc/>
    public NexusSessionExpiredException(string message = "WIF session token expired and refresh failed.")
        : base(message) { }

    /// <inheritdoc/>
    public NexusSessionExpiredException(string message, Exception? innerException)
        : base(message, innerException) { }
}

/// <summary>
/// Thrown by <see cref="NexusClient.EvaluateABAsync"/> when the backend
/// returns HTTP 403 - the AB Testing add-on is not active for the tenant.
/// </summary>
public sealed class NexusAbAddonNotAvailableException : NexusException
{
    /// <summary>The <c>error</c> the server sends with this <c>403</c>; any other 403 is a <see cref="NexusApiException"/>.</summary>
    public const string Code = "ab_testing add-on not active";

    /// <inheritdoc/>
    public NexusAbAddonNotAvailableException(
        string message = "AB Testing add-on is not active for this tenant.")
        : base(message) { }
}

/// <summary>
/// Thrown when the server returns HTTP 429 - rate limit exceeded.
/// </summary>
public sealed class NexusRateLimitedException : NexusException
{
    /// <inheritdoc/>
    public NexusRateLimitedException(string message = "Rate limit exceeded.")
        : base(message) { }

    /// <summary>
    /// Reports the server's <c>Retry-After</c>, clamped to a range the SDK will act
    /// on, or <c>null</c> when the header was absent or unusable.
    /// </summary>
    public NexusRateLimitedException(TimeSpan? retryAfter)
        : base(retryAfter is { } d
            ? $"Rate limit exceeded - retry after {d}."
            : "Rate limit exceeded.")
    {
        RetryAfter = retryAfter;
    }

    /// <summary>
    /// How long the server asked the caller to wait, or <c>null</c> when it did not
    /// say. Clamped to [5 s, 5 min]: a header the SDK cannot act on is worse than
    /// none, because a caller would honour it literally.
    /// </summary>
    public TimeSpan? RetryAfter { get; }
}

/// <summary>
/// Thrown when an endpoint answers with a status the SDK has no dedicated exception
/// for, or with a body it cannot use. <see cref="StatusCode"/> and
/// <see cref="ErrorCode"/> carry what the server said; the message never carries the
/// response body.
/// </summary>
public class NexusApiException : NexusException
{
    /// <summary>The HTTP status, or <c>null</c> when the failure was not a status (an empty or undecodable body).</summary>
    public int? StatusCode { get; }

    /// <summary>
    /// The server's machine-readable code from the <c>error</c> field of the response
    /// (for example <c>tenant_deleted</c>), or <c>null</c> when the body carried none.
    /// </summary>
    public string? ErrorCode { get; }

    /// <inheritdoc/>
    public NexusApiException(string message) : base(message) { }

    /// <summary>A failure the server reported with a status and, optionally, a code.</summary>
    public NexusApiException(string message, int statusCode, string? errorCode)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}

/// <summary>
/// Thrown when the service's project has switched its environment off: the server
/// answers <c>403</c> with <c>{"error":"environment_disabled"}</c> on every read, the
/// stream and the WIF token exchange until it is switched on again.
/// </summary>
/// <remarks>
/// The client keeps serving its last snapshot. The background refresh and the stream
/// slow down to the polling schedule instead of retrying at their usual pace, and the
/// first successful sync after the environment is switched on restores both.
/// </remarks>
public sealed class NexusEnvironmentDisabledException : NexusApiException
{
    /// <summary>The <see cref="NexusApiException.ErrorCode"/> the server sends for this condition.</summary>
    public const string Code = "environment_disabled";

    /// <inheritdoc/>
    public NexusEnvironmentDisabledException(
        string message = "The service's environment is switched off for this project.")
        : base(message, 403, Code) { }
}

/// <summary>
/// Thrown when the service's tenant has been deleted: the server answers <c>410</c>
/// with <c>{"error":"tenant_deleted"}</c>.
/// </summary>
/// <remarks>
/// The client keeps serving its last snapshot and halts its background refresh and
/// stream (see <see cref="NexusClient.HaltReason"/>), retrying once every five
/// minutes; the first successful sync lifts the halt.
/// </remarks>
public sealed class NexusTenantDeletedException : NexusApiException
{
    /// <summary>The <see cref="NexusApiException.ErrorCode"/> the server sends for this condition.</summary>
    public const string Code = "tenant_deleted";

    /// <inheritdoc/>
    public NexusTenantDeletedException(string message = "The service's tenant has been deleted.")
        : base(message, 410, Code) { }
}

/// <summary>
/// Thrown when the service is under emergency lockdown: the server answers
/// <c>423</c> with <c>{"error":"service_locked"}</c> on every read, the stream
/// and the WIF token exchange until the lockdown is lifted.
/// </summary>
public sealed class NexusServiceLockedException : NexusApiException
{
    /// <summary>The <see cref="NexusApiException.ErrorCode"/> the server sends for this condition.</summary>
    public const string Code = "service_locked";

    /// <inheritdoc/>
    public NexusServiceLockedException(
        string message = "The service is locked down.")
        : base(message, 423, Code) { }
}

/// <summary>
/// Thrown when the backend returns 429 with <c>{"error":"quarantined"}</c> body.
/// The SDK pauses sync retries until <see cref="ExpiresAt"/> and serves cached values.
/// </summary>
public sealed class NexusQuarantinedException : NexusException
{
    /// <summary>The quarantine reason string returned by the server.</summary>
    public string Reason { get; }

    /// <summary>The timestamp after which the quarantine expires.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <inheritdoc/>
    public NexusQuarantinedException(string reason, DateTimeOffset expiresAt)
        : base($"nexus: service quarantined until {expiresAt:O} (reason: {reason})")
    {
        Reason    = reason;
        ExpiresAt = expiresAt;
    }
}
