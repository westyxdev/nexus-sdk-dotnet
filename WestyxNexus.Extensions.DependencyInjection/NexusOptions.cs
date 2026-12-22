using Microsoft.Extensions.Logging;

namespace Westyx.Nexus.DependencyInjection;

/// <summary>
/// Mutable options for <c>AddWestyxNexus()</c>. Mirrors <see cref="NexusConfig"/>,
/// which is init-only and therefore cannot be filled in by a configuration
/// delegate.
/// </summary>
/// <remarks>
/// <see cref="NexusConfig.HttpClient"/> and <see cref="NexusConfig.StreamHandler"/>
/// are intentionally absent: on the dependency-injection path the HTTP clients
/// come from <c>IHttpClientFactory</c>, which is the whole point of using it.
/// Configure them with <c>services.AddHttpClient(NexusHttpClientNames.Sync)</c>
/// and <c>NexusHttpClientNames.Stream</c>. Replacing the primary handler with
/// <c>ConfigurePrimaryHttpMessageHandler(...)</c> overrides the SDK's closed-network
/// proxy and custom Root CA wiring.
/// <para>
/// <see cref="NexusConfig.LoggerFactory"/> and <see cref="NexusConfig.Observer"/>
/// are also absent, for the same reason a service-typed property never belongs on
/// a configuration-bindable type: the binder cannot construct an
/// <c>ILoggerFactory</c> or <c>IStreamObserver</c> from configuration, so a
/// consumer using the source-generated binder got warnings for a property that
/// could never be set that way. Register the service in the container instead -
/// <c>services.AddSingleton&lt;ILoggerFactory&gt;(...)</c> or
/// <c>services.AddSingleton&lt;IStreamObserver, MyObserver&gt;()</c> - and
/// <c>AddWestyxNexus</c> resolves it from there, falling back to the
/// application's own <see cref="ILoggerFactory"/> (or none, for the observer).
/// The <see cref="NexusConfig"/> overload of <c>AddWestyxNexus</c> hands its own
/// two to that client alone and registers neither.
/// </para>
/// </remarks>
public sealed class NexusOptions
{
    /// <summary>
    /// The full service endpoint URL, e.g. <c>https://blue-ocean-a5rx7.westyx.dev</c>.
    /// Left empty, it is read from <c>WESTYX_SERVICE_ENDPOINT</c>.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>The service-specific SDK key (<c>wxs_…</c> or <c>wxp_…</c>). Required unless <see cref="Wif"/> is enabled.</summary>
    /// <remarks>
    /// This type is resolvable as <c>IOptions&lt;NexusOptions&gt;</c>, so the key
    /// must not travel through a serializer that walks public properties. The
    /// configuration binder honours neither attribute, so binding is unaffected.
    /// </remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    [System.Runtime.Serialization.IgnoreDataMember]
    public string? ApiKey { get; set; }

    /// <summary>Cache lifetime before a background refresh is triggered. Defaults to 60 seconds.</summary>
    public TimeSpan? Ttl { get; set; }

    /// <summary>
    /// Optional Workload Identity Federation configuration - the
    /// configuration-bindable form of <see cref="WifConfig"/>.
    /// </summary>
    public WifOptions? Wif { get; set; }

    /// <summary>
    /// The clock the client reads. Leave null - the default - for the system clock.
    /// Set it only in a test.
    /// </summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>SSE reconnect cooldown schedule, in minutes.</summary>
    public int[]? SseReconnectCooldown { get; set; }

    /// <summary>
    /// How long the SSE stream may go without receiving anything before the SDK
    /// reconnects. Defaults to 90 seconds when null.
    /// </summary>
    public TimeSpan? StreamIdleTimeout { get; set; }

    /// <summary>
    /// How long the SDK waits for the SSE stream to connect and return response
    /// headers. Defaults to 10 seconds when null.
    /// </summary>
    public TimeSpan? StreamConnectTimeout { get; set; }

    /// <summary>
    /// Whether each resource the server left out of a sync is logged as a warning when
    /// it first appears. Defaults to <c>true</c>.
    /// </summary>
    public bool LogSyncErrors { get; set; } = true;

    /// <summary>
    /// Start the SSE live-update stream once the client is initialised.
    /// Defaults to <c>true</c>; without it the client syncs once per TTL.
    /// </summary>
    public bool EnableStream { get; set; } = true;

    /// <summary>
    /// Enables routing Nexus HTTP and SSE requests through the local loopback HTTP/1.1
    /// <c>CONNECT</c> proxy (<c>http://127.0.0.1:&lt;ProxyPort&gt;</c>) when no
    /// <see cref="ProxyUrl"/> resolves. Mirrors <see cref="NexusConfig.ClosedNetwork"/>;
    /// falls back to <c>WESTYX_CLOSED_NETWORK</c> when <c>null</c>.
    /// </summary>
    public bool? ClosedNetwork { get; set; }

    /// <summary>
    /// Overrides the loopback proxy port (<c>1..65535</c>). Mirrors
    /// <see cref="NexusConfig.ProxyPort"/>; falls back to <c>WESTYX_PROXY_PORT</c>, then
    /// <see cref="NexusConfig.DefaultProxyPort"/> (<c>24790</c>).
    /// </summary>
    public int? ProxyPort { get; set; }

    /// <summary>
    /// Explicit absolute <c>http://</c> proxy URL override without userinfo, query,
    /// fragment, or non-root path. Mirrors <see cref="NexusConfig.ProxyUrl"/>; falls
    /// back to <c>WESTYX_PROXY_URL</c> unless <see cref="ClosedNetwork"/> is explicitly <c>false</c>.
    /// </summary>
    public string? ProxyUrl { get; set; }

    /// <summary>
    /// Path to a custom Root CA PEM bundle augmenting system roots for Nexus TLS
    /// connections only. Mirrors <see cref="NexusConfig.CaCertFile"/>; falls back to
    /// <c>WESTYX_CA_CERT</c>.
    /// </summary>
    public string? CaCertFile { get; set; }

    internal NexusConfig ToConfig(
        Func<HttpClient> syncClients,
        Func<HttpClient> streamClients,
        ILoggerFactory loggerFactory,
        IWifCredentialSource? credentialSource,
        IStreamObserver? observer) => new()
    {
        BaseUrl              = BaseUrl,
        ApiKey               = ApiKey,
        Ttl                  = Ttl,
        Wif                  = Wif?.ToConfig(credentialSource),
        Observer             = observer,
        SseReconnectCooldown = SseReconnectCooldown,
        StreamIdleTimeout    = StreamIdleTimeout,
        StreamConnectTimeout = StreamConnectTimeout,
        LogSyncErrors        = LogSyncErrors,
        ClosedNetwork        = ClosedNetwork,
        ProxyPort            = ProxyPort,
        ProxyUrl             = ProxyUrl,
        CaCertFile           = CaCertFile,
        TimeProvider         = TimeProvider,
        LoggerFactory        = loggerFactory,
        SyncClientFactory    = syncClients,
        StreamClientFactory  = streamClients,
    };
}

/// <summary>
/// Names of the <c>IHttpClientFactory</c> clients the SDK registers, so an
/// application can add its own handlers, retry policies or timeouts to them.
/// </summary>
/// <remarks>
/// Replacing either client's primary handler via
/// <c>ConfigurePrimaryHttpMessageHandler(...)</c> overrides the SDK's built-in
/// closed-network proxy and custom Root CA wiring.
/// </remarks>
public static class NexusHttpClientNames
{
    /// <summary>Short-lived requests: <c>/v1/sync</c>, WIF token exchange, AB evaluation.</summary>
    public const string Sync = "westyx-nexus";

    /// <summary>The long-lived SSE connection. Has an infinite timeout.</summary>
    public const string Stream = "westyx-nexus-stream";
}
