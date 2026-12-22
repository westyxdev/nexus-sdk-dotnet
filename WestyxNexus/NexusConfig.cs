using Microsoft.Extensions.Logging;

namespace Westyx.Nexus;

/// <summary>
/// Configuration for a <see cref="NexusClient"/> instance.
/// </summary>
public sealed class NexusConfig
{
    /// <summary>
    /// The full service endpoint URL, e.g.
    /// <c>"https://blue-ocean-a5rx7.westyx.dev"</c>.
    /// The slug embedded in the host is extracted automatically and injected
    /// as the <c>Host</c> header on every request (Double-Gate requirement).
    /// Left null or empty, it is read from <see cref="ServiceEndpointEnvironmentVariable"/>
    /// when the client is created - <c>westyx dev run</c> sets it for the script's service.
    /// </summary>
    public string? BaseUrl { get; init; }

    /// <summary>The environment variable an empty <see cref="BaseUrl"/> falls back to.</summary>
    public const string ServiceEndpointEnvironmentVariable = "WESTYX_SERVICE_ENDPOINT";

    /// <summary>
    /// The service-specific SDK key.
    /// <list type="bullet">
    ///   <item><description><c>wxs_…</c> - full access: configs, secrets, feature flags.</description></item>
    ///   <item><description><c>wxp_…</c> - restricted: public configs and feature flags only; secrets are omitted.</description></item>
    ///   <item><description>No prefix - treated as <c>sk</c> (legacy).</description></item>
    /// </list>
    /// Required unless <see cref="Wif"/> is configured with <see cref="WifConfig.Enabled"/> = true.
    /// </summary>
    /// <remarks>
    /// The two attributes keep the key out of a serialized configuration:
    /// <c>JsonIgnore</c> covers System.Text.Json, <c>IgnoreDataMember</c> covers
    /// Newtonsoft.Json. Serilog's <c>{@Config}</c> destructuring honours neither.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    [System.Runtime.Serialization.IgnoreDataMember]
    public string? ApiKey { get; init; }

    /// <summary>
    /// How long the in-memory cache is considered valid before a background
    /// refresh is triggered. Defaults to 60 seconds when null; must be positive.
    /// </summary>
    public TimeSpan? Ttl { get; init; }

    /// <summary>
    /// Logger factory for SDK diagnostic output. Defaults to
    /// <see cref="Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory"/>
    /// (all output discarded) when null.
    /// <para>
    /// A factory rather than a logger, so each subsystem gets its own category
    /// (<c>Westyx.Nexus.NexusClient</c>, <c>Westyx.Nexus.Stream</c>,
    /// <c>Westyx.Nexus.Wif</c>) and the SSE stream can be turned up to Debug without
    /// every sync coming with it.
    /// </para>
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// How long a pooled connection may be reused before the SDK's own
    /// <see cref="HttpClient"/> instances retire it. Defaults to 2 minutes.
    /// <para>
    /// It has to be finite: the client is an application-lifetime singleton, and
    /// connections that are never recycled never observe a DNS change.
    /// </para>
    /// <para>
    /// Ignored when <see cref="HttpClient"/> is supplied - that client's handler
    /// belongs to the caller, and so does this decision.
    /// </para>
    /// </summary>
    public TimeSpan? PooledConnectionLifetime { get; init; }

    /// <summary>
    /// Used for short-lived requests (<c>/v1/sync</c>, the WIF
    /// <c>/v1/auth/token-exchange</c> call, etc.). MAY carry a request
    /// timeout. Defaults to a client with a 10 s timeout.
    /// <para>
    /// A separate streaming client is derived from this one with an infinite timeout,
    /// so an SSE connection outlives the request timeout set here. It inherits any
    /// <see cref="StreamHandler"/> supplied.
    /// </para>
    /// </summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>
    /// Optional <see cref="HttpMessageHandler"/> shared by both the sync
    /// client and the derived streaming client. Set this when you need
    /// custom proxy / TLS / handler instrumentation that should apply to
    /// SSE connections as well. When null the SDK uses the default handler.
    /// </summary>
    public HttpMessageHandler? StreamHandler { get; init; }

    // The dependency-injection path: a fresh IHttpClientFactory client per request and
    // per stream attempt. Internal, because only that package can promise the factory.
    internal Func<HttpClient>? SyncClientFactory { get; init; }

    internal Func<HttpClient>? StreamClientFactory { get; init; }

    internal Action<HttpClientSource, HttpClientSource>? HttpSourcesCreatedForTests { get; init; }

    /// <summary>
    /// The clock the client reads. Defaults to <see cref="System.TimeProvider.System"/>.
    /// </summary>
    /// <remarks>
    /// Every time-dependent behaviour reads it, so a test can advance time instead of
    /// waiting for it. Set it only in a test.
    /// </remarks>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>
    /// Optional Workload Identity Federation config. When non-null and
    /// <see cref="WifConfig.Enabled"/> is true, the SDK obtains a workload
    /// credential, exchanges it for a Nexus session JWT and uses
    /// <c>Authorization: Bearer</c> instead of <c>X-Nexus-API-Key</c>.
    /// See <see cref="WifConfig"/>.
    /// </summary>
    public WifConfig? Wif { get; init; }

    /// <summary>
    /// Optional structured observer for SSE lifecycle events. When null the
    /// SDK uses <see cref="NoopStreamObserver.Instance"/>. See
    /// <see cref="IStreamObserver"/>.
    /// </summary>
    public IStreamObserver? Observer { get; init; }

    /// <summary>
    /// Schedule for reconnecting the SSE stream after falling back to TTL polling.
    /// Unit: <b>minutes</b>.
    /// <list type="bullet">
    /// <item><c>null</c> (default): [5, 10, 20, 40, 60] minutes</item>
    /// <item><c>new[] { 10 }</c>: fixed 10-minute interval</item>
    /// <item><c>new[] { 1, 2, 5 }</c>: custom schedule (stays at last value)</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Rejected at construction when the array is empty or any entry is below 1.
    /// Recommended maximum: 60 minutes.
    /// </remarks>
    public int[]? SseReconnectCooldown { get; init; }

    /// <summary>
    /// How long the SSE stream may go without receiving anything before the SDK
    /// treats the connection as dead and reconnects. Defaults to 90 seconds when
    /// null; must be positive.
    /// </summary>
    /// <remarks>
    /// An SSE read has no deadline of its own, so a connection reaped by a load
    /// balancer would block forever while the client still reports a healthy stream.
    /// Every line resets it, keepalives included, so only real silence trips it.
    /// </remarks>
    public TimeSpan? StreamIdleTimeout { get; init; }

    /// <summary>
    /// How long the SDK waits for the SSE stream to connect and return response
    /// headers. Defaults to 10 seconds when null; must be positive.
    /// </summary>
    /// <remarks>
    /// It bounds the whole connect-to-headers phase, so it applies even when
    /// <see cref="StreamHandler"/> is supplied: no handler setting bounds a server
    /// that accepts the connection and then sends nothing.
    /// </remarks>
    public TimeSpan? StreamConnectTimeout { get; init; }

    /// <summary>
    /// Whether each resource the server left out of a sync (see
    /// <see cref="NexusClient.SyncErrors"/>) is logged as a <c>Warning</c> when it first
    /// appears. Defaults to <c>true</c>; logged through <see cref="LoggerFactory"/>, so
    /// nothing is written without one.
    /// </summary>
    public bool LogSyncErrors { get; init; } = true;

    /// <summary>
    /// The environment variable that, set to <c>1</c>, writes the startup summary (the
    /// names of the configs, secrets and flags the first sync delivered, never their
    /// values) to standard error when no <see cref="LoggerFactory"/> is given.
    /// </summary>
    public const string LogStartupEnvironmentVariable = "WESTYX_NEXUS_LOG_STARTUP";

    /// <summary>The environment variable controlling <see cref="ClosedNetwork"/>.</summary>
    public const string ClosedNetworkEnvironmentVariable = "WESTYX_CLOSED_NETWORK";

    /// <summary>The environment variable controlling <see cref="ProxyPort"/>.</summary>
    public const string ProxyPortEnvironmentVariable = "WESTYX_PROXY_PORT";

    /// <summary>The environment variable controlling <see cref="ProxyUrl"/>.</summary>
    public const string ProxyUrlEnvironmentVariable = "WESTYX_PROXY_URL";

    /// <summary>The environment variable controlling <see cref="CaCertFile"/>.</summary>
    public const string CaCertEnvironmentVariable = "WESTYX_CA_CERT";

    /// <summary>The default loopback HTTP <c>CONNECT</c> proxy port for closed-network mode.</summary>
    public const int DefaultProxyPort = 24790;

    /// <summary>
    /// Enables routing Nexus HTTP and SSE requests through the local loopback HTTP/1.1
    /// <c>CONNECT</c> proxy (<c>http://127.0.0.1:&lt;ProxyPort&gt;</c>) when no
    /// <see cref="ProxyUrl"/> resolves.
    /// <para>
    /// Left <c>null</c>, falls back to <see cref="ClosedNetworkEnvironmentVariable"/>
    /// (default <c>false</c>). Explicitly setting <c>false</c> disables proxy mode even
    /// when environment variables are set, and conflicts with an explicit
    /// <see cref="ProxyUrl"/>.
    /// </para>
    /// </summary>
    public bool? ClosedNetwork { get; init; }

    /// <summary>
    /// Overrides the loopback proxy port used when <see cref="ClosedNetwork"/> is active
    /// and no <see cref="ProxyUrl"/> resolves. Must be in <c>1..65535</c>; validated even
    /// when proxy mode is disabled.
    /// Left <c>null</c>, falls back to <see cref="ProxyPortEnvironmentVariable"/>, then
    /// <see cref="DefaultProxyPort"/> (<c>24790</c>).
    /// </summary>
    public int? ProxyPort { get; init; }

    /// <summary>
    /// Explicit absolute <c>http://</c> proxy URL override (e.g.
    /// <c>http://wxnet-sidecar:24790</c>). Must not contain userinfo, query string,
    /// fragment, or a non-root path. Setting it implicitly enables proxy mode for
    /// Nexus requests only; cloud WIF metadata and Entra token clients are unaffected.
    /// Left <c>null</c> or empty, falls back to <see cref="ProxyUrlEnvironmentVariable"/>
    /// unless <see cref="ClosedNetwork"/> is explicitly <c>false</c>.
    /// </summary>
    public string? ProxyUrl { get; init; }

    /// <summary>
    /// Path to a custom Root CA PEM bundle augmenting the system trust store for
    /// verifying internal Self-Hosted Nexus TLS certificates. Usable with or without
    /// proxy mode; applies exclusively to Nexus API and SSE clients.
    /// Left <c>null</c> or empty, falls back to <see cref="CaCertEnvironmentVariable"/>.
    /// </summary>
    public string? CaCertFile { get; init; }
}
