using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Westyx.Nexus;

/// <summary>
/// The Westyx Nexus SDK client.
///
/// Maintains a thread-safe, TTL-based local cache of the service's configs,
/// secrets, and feature flags. All data is populated via a single bulk call to
/// <c>GET /v1/sync</c> - individual per-key endpoints are not used.
///
/// Create a client with <see cref="CreateAsync(NexusConfig, CancellationToken)"/>.
/// Do not share a single instance
/// across threads without understanding its concurrency guarantees (it is safe).
/// </summary>
public sealed class NexusClient : IDisposable, IAsyncDisposable
{
    // ── Constants ────────────────────────────────────────────────────────────

    private const string SyncPath          = "/v1/sync";
    private const string StreamPath        = "/v1/stream";
    private const string TokenExchangePath = "/v1/auth/token-exchange";
    private const string EvaluateAbPath    = "/v1/flags/evaluate-ab";
    private const string SecretsPath       = "/v1/secrets";
    private const string SecretTypeFile    = "file";
    private const string HeaderApiKey      = "X-Nexus-API-Key";
    private const string HeaderIfNoneMatch = "If-None-Match";
    internal const string HeaderSdk        = "X-Nexus-SDK";
    internal static readonly string SdkHeaderValue = BuildSdkHeaderValue();
    private static readonly TimeSpan DefaultTtl           = TimeSpan.FromSeconds(60);
    // Matches the IHttpClientFactory default, so both paths recycle on one cadence.
    private static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(2);
    /// <summary>
    /// How far ahead of expiry a session is refreshed. Internal rather than
    /// private because credential selection has to use the same window: an entry
    /// that outlives <c>now</c> but not this window is installed and then
    /// immediately re-read by the next request.
    /// </summary>
    internal static readonly TimeSpan SessionRefreshWindow = TimeSpan.FromSeconds(60);

    private static readonly int[] BackoffSeconds = { 1, 2, 4, 8, 16, 30 };
    private const int MaxStreamErrors = 3;

    /// <summary>Upper bound on the proportion <see cref="Jittered"/> may add to a wait.</summary>
    private const double MaxJitterFraction = 0.2;

    /// <summary>
    /// How long the background refresh waits between attempts while the backend
    /// reports 402. It throttles rather than halts so a client recovers on its
    /// own once the invoice is settled, with nothing to restart.
    /// </summary>
    internal static readonly TimeSpan BillingRetryInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Upper bound on a server-supplied quarantine expiry, so one absurd
    /// <c>expires_at</c> cannot park the refresh for the process's lifetime.
    /// </summary>
    internal static readonly TimeSpan MaxQuarantine = TimeSpan.FromHours(24);
    private static readonly TimeSpan MinQuarantine = TimeSpan.FromSeconds(5);

    // How often a halted client retries a permanent refusal; matches the browser core.
    internal static readonly TimeSpan HaltRetryInterval = TimeSpan.FromMinutes(5);

    // Sized against the backend's 30 s ": ping" keepalive.
    internal static readonly TimeSpan DefaultStreamIdleTimeout    = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan DefaultStreamConnectTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan[] DefaultPollingSchedule =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(20),
        TimeSpan.FromMinutes(40),
        TimeSpan.FromMinutes(60),
    ];

    private const string AuthExpiringEvent = "auth_expiring";
    private const int SseMaxLineLengthBytes = 65_536;

    private static readonly HashSet<string> SseEventTypes = new(StringComparer.Ordinal)
    {
        "resync",
        "config.created", "config.updated", "config.deleted",
        "flag.created",   "flag.updated",   "flag.toggled",   "flag.deleted",
        "secret.created", "secret.updated", "secret.deleted",
    };


    // ── Internal state ───────────────────────────────────────────────────────

    private readonly string _syncUrl;
    private readonly string _host;
    private readonly string? _apiKey;
    private readonly TimeSpan _ttl;
    private readonly HttpClientSource _syncClients;
    private readonly HttpClientSource _streamClients;
    // Three categories so the SSE stream can be raised to Debug on its own.
    private readonly ILogger _log;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Minor Code Smell", "S6669:Logger fields should be named correctly",
        Justification = "One field per log category is the point - see LogCategories.")]
    private readonly ILogger _streamLog;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Minor Code Smell", "S6669:Logger fields should be named correctly",
        Justification = "One field per log category is the point - see LogCategories.")]
    private readonly ILogger _wifLog;
    private readonly ObserverDispatcher _observers;
    private readonly int[]? _sseReconnectCooldown;
    private readonly TimeSpan _streamIdleTimeout;
    private readonly TimeSpan _streamConnectTimeout;
    private readonly TimeProvider _time;

    private readonly string _streamUrl;
    private readonly string _evaluateAbUrl;
    private readonly string _secretsUrl;
    private readonly KeyType _keyType;
    // 1 while the stream loop / TTL refresh runs; both stop on the client's lifetime token.
    private int _streamStarted;
    private volatile bool _streamConnected;
    private int _refreshStarted;

    // Written under _lifetimeGate, read with Volatile.Read elsewhere.
    private int _disposed;

    // Every background task and public request holds one count. Whoever brings it to
    // zero after disposal releases the shared primitives, which must outlive their users.
    private readonly Lock _lifetimeGate = new();
    private int _activeOperations;
    private int _sharedDisposed;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Path of each materialised file secret; the path embeds the value hash, which
    // is how a rewrite is detected.
    private readonly Dictionary<string, string> _secretFilePaths = new(StringComparer.Ordinal);
    private readonly Lock _secretFileLock = new();

    /// <summary>
    /// The client's private <c>0700</c> secret directory, <c>null</c> until the
    /// first file-type secret is materialised. Guarded by <see cref="_secretFileLock"/>.
    /// </summary>
    /// <remarks>
    /// One unguessably-named directory per client instance gives three
    /// guarantees at once: two clients holding the same secret never share a
    /// file, nothing else on the machine can plant a file or symlink at a target
    /// path (which is how .NET gets symlink safety without an
    /// <c>O_NOFOLLOW</c> equivalent), and lazy creation means a client with no
    /// file secrets - or one whose construction fails - leaves nothing behind.
    /// </remarks>
    private string? _secretDir;

    // Replaced atomically; immutable after construction, so reads need no lock.
    private volatile SyncSnapshot _snapshot;

    // The service kind from whichever source last reported one (a sync or a session),
    // kept apart from the snapshot so neither can erase the other's answer.
    private volatile string _kind;

    // Not volatile: every access goes through Interlocked. The volatile fields are
    // the ones also read plainly, where the annotation is what orders that read.
    private int _isSyncing; // 0 = idle, 1 = running (Interlocked)

    private int _pollingAttempts;

    // Consecutive transport failures and the backoff step; a connection resets both.
    // Touched only by the stream loop.
    private int _streamFailures;
    private int _streamBackoffIndex;

    // Sync subscribers (configuration provider, secrets signal). Copy-on-write, swapped
    // under _syncCallbackLock, so NotifySynced reads it without a lock.
    private SyncSubscription[] _onSynced = [];
    private readonly Lock _syncCallbackLock = new();

    private volatile int _billingOverdue;

    private long _billingRetryAtTicks;

    // The three deadlines below are UTC ticks, 0 = none, read through Interlocked.
    // They are separate fields because they are different conditions with different
    // lifetimes, and a single one could not express two at once.
    private long _quarantineUntilTicks;

    private long _rateLimitUntilTicks;

    private long _environmentDisabledUntilTicks;

    private volatile int _serviceLocked;

    // (int)NexusHaltReason + 1, 0 = not halted; the retry deadline is unjittered UTC ticks.
    private int _haltReason;
    private long _haltRetryAtTicks;

    // Every sync - manual, background, stream-triggered - applies its response under
    // this lock, so an older response can never replace a newer one.
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly bool _logSyncErrors;

    // Refreshes are serialised behind _sessionLock so concurrent callers share one
    // in-flight exchange.
    private readonly Func<CancellationToken, Task<Session>>? _sessionSource;
    private readonly string _wifProvider;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private volatile Session? _session;

    // auth_expiring renews at most once per this window, however often the server sends it.
    private static readonly TimeSpan ForcedRefreshMinInterval = TimeSpan.FromSeconds(60);
    private long _lastForcedRefreshTicks;

    // Cancels the current stream read so the next connection carries a renewed session.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage", "CA2213:Disposable fields should be disposed",
        Justification = "A reference to the current connection's token source, which that connection owns and disposes.")]
    private volatile CancellationTokenSource? _streamRenew;

    // ── Construction (private - use CreateAsync) ─────────────────────────────

    /// <summary>
    /// Everything CreateAsync resolved, in one value. A record rather than sixteen
    /// positional parameters, where a mis-ordered pair of same-typed arguments compiles.
    /// </summary>
    private sealed record Bootstrap(
        string EndpointBase,
        Uri BaseUri,
        string? ApiKey,
        TimeSpan Ttl,
        HttpClientSource SyncClients,
        HttpClientSource StreamClients,
        ILoggerFactory LoggerFactory,
        IStreamObserver Observer,
        Func<CancellationToken, Task<Session>>? SessionSource,
        string WifProvider,
        SyncSnapshot InitialSnapshot,
        string InitialKind,
        int[]? SseReconnectCooldown,
        TimeSpan StreamIdleTimeout,
        TimeSpan StreamConnectTimeout,
        TimeProvider Time,
        bool LogSyncErrors);

    private NexusClient(Bootstrap bootstrap)
    {
        var (endpointBase, baseUri, apiKey, ttl, syncClients, streamClients,
             loggerFactory, observer, sessionSource, wifProvider, initialSnapshot, initialKind,
             sseReconnectCooldown, streamIdleTimeout, streamConnectTimeout, time, logSyncErrors) = bootstrap;

        _syncUrl             = endpointBase + SyncPath;
        _streamUrl           = endpointBase + StreamPath;
        _evaluateAbUrl       = endpointBase + EvaluateAbPath;
        _secretsUrl          = endpointBase + SecretsPath;
        _host                = WifTokenSources.ServerIdOf(baseUri);
        _apiKey              = apiKey;
        _ttl                 = ttl;
        _syncClients         = syncClients;
        _streamClients       = streamClients;
        _log                 = loggerFactory.CreateLogger(LogCategories.Client);
        _streamLog           = loggerFactory.CreateLogger(LogCategories.Stream);
        _wifLog              = loggerFactory.CreateLogger(LogCategories.Wif);
        _observers           = new ObserverDispatcher(observer, _streamLog);
        _sessionSource       = sessionSource;
        _wifProvider         = wifProvider;
        _snapshot            = initialSnapshot;
        _kind                = initialKind;
        _keyType             = DetectKeyType(apiKey);
        _sseReconnectCooldown = sseReconnectCooldown;
        _streamIdleTimeout    = streamIdleTimeout;
        _streamConnectTimeout = streamConnectTimeout;
        _time                 = time;
        _logSyncErrors        = logSyncErrors;
        MaterialiseFileSecrets(initialSnapshot.Secrets);
    }

    /// <summary>
    /// Creates and initialises a new <see cref="NexusClient"/>.
    ///
    /// Performs a **blocking** initial sync to populate the local cache.
    /// Throws <see cref="NexusInitException"/> if the initial sync fails -
    /// do not catch and ignore; the returned client would have no data.
    /// </summary>
    /// <param name="config">Client configuration.</param>
    /// <param name="cancellationToken">Optional cancellation token for the initial sync.</param>
    /// <exception cref="NexusInitException">Initial sync failed.</exception>
    /// <exception cref="ArgumentException">Required config values are missing or invalid.</exception>
    /// <exception cref="NexusConfigException">
    /// A config value cannot be meant - a non-positive TTL or timeout, an empty
    /// reconnect schedule, or a schedule entry below one minute.
    /// </exception>
    public static Task<NexusClient> CreateAsync(
        NexusConfig config,
        CancellationToken cancellationToken = default)
    {
        // Also checked in ValidateEndpoint, which is where the rest of the endpoint
        // rules live; repeated here because a null-check the analyser cannot see
        // through is a null-check it reports as missing on the public entry point.
        ArgumentNullException.ThrowIfNull(config);
        return CreateAsync(config, developerCredentialsDirectory: null, cancellationToken);
    }

    /// <summary>
    /// Everything about the endpoint that must hold before a request is ever built,
    /// answered once: the config exists, a credential exists, the URL parses, and it
    /// is https.
    /// </summary>
    /// <remarks>
    /// Credentials - the API key, an OIDC token, a session JWT - travel on every
    /// request, so a plaintext base URL is never acceptable outside local
    /// development. <see cref="Uri.IsLoopback"/> covers localhost, 127.0.0.0/8 and [::1].
    /// </remarks>
    private static Uri ValidateEndpoint(NexusConfig config, out string endpointSource)
    {
        ArgumentNullException.ThrowIfNull(config);

        var (endpoint, source) = ServiceEndpoint.Resolve(config.BaseUrl, nameof(NexusConfig.BaseUrl), nameof(config));
        endpointSource = source;

        if (string.IsNullOrWhiteSpace(config.ApiKey) && config.Wif is not { Enabled: true })
            throw new ArgumentException("ApiKey or Wif must be set.", nameof(config));

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var baseUri) || string.IsNullOrEmpty(baseUri.Host))
            throw new ArgumentException($"Invalid {source}: '{endpoint}'.", nameof(config));

        // Loopback relaxes https to http only; any other scheme is refused everywhere.
        var plainLoopback = baseUri.Scheme == Uri.UriSchemeHttp && baseUri.IsLoopback;
        if (baseUri.Scheme != Uri.UriSchemeHttps && !plainLoopback)
            throw new ArgumentException(
                $"{source} must use https (got scheme '{baseUri.Scheme}') - plain http is allowed only for localhost/loopback.",
                nameof(config));

        // GetLeftPart keeps user:password@, which would then ride on every request URL.
        // The userinfo itself is never echoed.
        if (!string.IsNullOrEmpty(baseUri.UserInfo))
            throw new ArgumentException(
                $"{source} must not carry user information (user:password@); pass the credential as ApiKey or WIF.",
                nameof(config));

        return baseUri;
    }

    /// <summary>
    /// Test seam - <paramref name="developerCredentialsDirectory"/> points the
    /// developer provider at a directory of the caller's choosing instead of the
    /// platform default, so the end-to-end developer-WIF path can be exercised
    /// without a credential on the machine running the test. Null is production
    /// behaviour.
    /// </summary>
    internal static async Task<NexusClient> CreateAsync(
        NexusConfig config,
        string? developerCredentialsDirectory,
        CancellationToken cancellationToken = default)
    {
        var baseUri = ValidateEndpoint(config, out var endpointSource);
        ValidateConfig(config);
        var closedNetwork = ClosedNetworkSettings.Resolve(config, baseUri, endpointSource);
        ValidateClosedNetworkClientOwnership(config, closedNetwork);

        var ttl = config.Ttl ?? DefaultTtl;
        var time = config.TimeProvider ?? TimeProvider.System;
        var loggerFactory = config.LoggerFactory ?? NullLoggerFactory.Instance;
        var logger = loggerFactory.CreateLogger(LogCategories.Client);
        var observer = config.Observer ?? NoopStreamObserver.Instance;


        // GetLeftPart(Path) drops a query or fragment the consumer may have written
        // into the base URL, which would otherwise land mid-path.
        var endpointBase = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var syncUrl = endpointBase + SyncPath;
        // One expression for the Host header and the aws_iam server-id: the backend
        // validates the signature against the Host the request arrived on.
        var host = WifTokenSources.ServerIdOf(baseUri);

        var tokenExchangeUrl = endpointBase + TokenExchangePath;
        // Before any client exists, so a WIF misconfiguration has nothing to leak.
        var resolution    = await WifTokenSources.ResolveAsync(
            config.Wif, baseUri, loggerFactory.CreateLogger(LogCategories.Wif), developerCredentialsDirectory,
            timeProvider: time)
            .ConfigureAwait(false);
        var (syncClients, streamClients) = ResolveHttpClients(config, closedNetwork);
        config.HttpSourcesCreatedForTests?.Invoke(syncClients, streamClients);
        var sessionSource = BuildSessionSource(syncClients, tokenExchangeUrl, host, resolution, time);

        // Nothing owns the clients until the client object exists.
        NexusInitException InitFailed(Exception cause, string message)
        {
            syncClients.Dispose();
            streamClients.Dispose();
            return new NexusInitException(message, cause);
        }

        Session? initialSession = null;
        if (sessionSource is not null)
        {
            try
            {
                initialSession = await sessionSource(cancellationToken).ConfigureAwait(false);
            }
            catch (NexusException ex) { throw InitFailed(ex, "Initial sync failed: WIF token exchange."); }
            catch (Exception ex)      { throw InitFailed(ex, "Initial sync failed."); }
        }

        var keyType = DetectKeyType(config.ApiKey);

        SyncSnapshot initialSnapshot;
        try
        {
            using var lease = syncClients.Rent();
            initialSnapshot = await FetchSnapshotAsync(
                new SyncRequest(lease.Client, syncUrl, host, config.ApiKey, initialSession,
                    WifActive: sessionSource is not null, ETag: null, time), cancellationToken)
                .ConfigureAwait(false)
                ?? throw new NexusApiException("Initial sync returned 304 without a prior ETag - this is unexpected.");
        }
        catch (NexusException ex) { throw InitFailed(ex, $"Initial sync failed: {ex.Message}"); }
        catch (Exception ex)      { throw InitFailed(ex, "Initial sync failed."); }

        var client = new NexusClient(new Bootstrap(
            endpointBase, baseUri, config.ApiKey, ttl,
            syncClients, streamClients,
            loggerFactory, observer,
            sessionSource, resolution.Provider,
            initialSnapshot,
            KnownKind(initialSnapshot.Kind, initialSession?.ServiceKind),
            config.SseReconnectCooldown,
            config.StreamIdleTimeout ?? DefaultStreamIdleTimeout,
            config.StreamConnectTimeout ?? DefaultStreamConnectTimeout,
            time,
            config.LogSyncErrors));
        client._session = initialSession;
        if (config.HttpClient is { } consumer && consumer.Timeout != Timeout.InfiniteTimeSpan && consumer.Timeout > TimeSpan.Zero)
        {
            Log.DerivedStreamingClient(logger, consumer.Timeout);
        }
        Log.ClientReady(logger, keyType, client._kind, ttl, string.IsNullOrEmpty(resolution.Provider) ? "off" : resolution.Provider);
        StartupSummary.Report(initialSnapshot, logger, config.LoggerFactory is null);
        if (config.LogSyncErrors) LogNewSyncErrors(logger, [], initialSnapshot.Errors);
        return client;
    }

    // ── Public API ───────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the resolved value for the given config key.
    ///
    /// The value is any valid JSON type (string, number, bool, object, or array),
    /// represented as a <see cref="JsonElement"/>. The <c>found</c> component is
    /// <c>false</c> when the key does not exist in the cache.
    ///
    /// All <c>__NEXUS_REF__</c> placeholders are resolved server-side;
    /// the SDK always receives final values.
    /// </summary>
    public (JsonElement? value, bool found) GetConfig(string key)
    {
        EnsureFresh();
        var snap = _snapshot;
        if (snap.Configs.TryGetValue(key, out var entry))
            return (entry.Value, true);
        return (null, false);
    }

    /// <summary>
    /// Returns the plaintext value of a secret by key. Reads the in-memory cache;
    /// like every other reader it makes no network call of its own.
    /// </summary>
    /// <param name="key">The secret's key.</param>
    /// <exception cref="NexusPublicKeyException">
    /// Thrown when the client was initialised with a <c>wxp_</c> key.
    /// </exception>
    /// <exception cref="NexusServiceKindMismatchException">
    /// Thrown when the service's kind is <see cref="ServiceKind.Frontend"/>.
    /// </exception>
    /// <exception cref="NexusSecretNotFoundException">
    /// Thrown when the key does not exist in the local cache.
    /// </exception>
    public string GetSecret(string key)
    {
        EnsureSecretKindAllowed();
        EnsureFresh();
        var snap = _snapshot;

        return snap.Secrets.TryGetValue(key, out var entry)
            ? entry.Value
            : throw new NexusSecretNotFoundException(key);
    }

    /// <summary>
    /// Returns the <c>is_active</c> state of the named feature flag, or <c>null</c> when the
    /// flag is not in the cache at all.
    /// </summary>
    /// <remarks>
    /// <see cref="GetFlag"/> collapses "absent" and "present and off" into one boolean, so a
    /// caller that has to tell them apart cannot use it - an OpenFeature provider reporting
    /// <c>FLAG_NOT_FOUND</c>, or code deciding whether a targeted evaluation is worth a network
    /// request. Never makes a network call; reads from the in-memory cache only.
    /// </remarks>
    public bool? FindFlag(string key)
    {
        EnsureFresh();
        var snap = _snapshot;
        return snap.Flags.TryGetValue(key, out var entry) ? entry.IsActive : null;
    }

    /// <summary>
    /// Returns the <c>is_active</c> state of the named feature flag.
    /// Returns <paramref name="defaultValue"/> when the key is absent from the cache.
    /// Never makes a network call - reads from in-memory cache only.
    /// </summary>
    public bool GetFlag(string key, bool defaultValue = false)
        => FindFlag(key) ?? defaultValue;

    /// <summary>Read-only snapshot of all config key→value pairs from the cache.</summary>
    /// <remarks>
    /// The returned map is genuinely read-only and is the same instance until the
    /// next sync replaces the snapshot - see <see cref="ViewsOf"/>. It does not
    /// update when the cache does; read it again after the next sync.
    /// </remarks>
    public IReadOnlyDictionary<string, JsonElement> GetAllConfigs()
    {
        EnsureFresh();
        return ViewsOf(_snapshot).Configs;
    }

    /// <summary>
    /// Snapshot of all secret key→plaintext-value pairs from the cache.
    /// </summary>
    /// <remarks>
    /// Deliberately <b>internal</b>, not public. The sibling SDK packages need it
    /// to bind secrets into strongly-typed options; widening it to public API
    /// would hand every consumer a one-call way to enumerate and dump every
    /// secret the service holds, which is exactly the exposure this SDK's secret
    /// handling is designed to avoid. Consumers read individual secrets through
    /// <see cref="GetSecret"/>.
    /// Returns an empty dictionary for a <c>wxp_</c> (public) key or a frontend
    /// service - the same conditions under which <see cref="GetSecret"/>
    /// refuses - so callers cannot use it to sidestep those guards.
    /// </remarks>
    internal IReadOnlyDictionary<string, string> GetAllSecrets()
    {
        if (IsPublicKey || _kind == NexusWire.FrontendKind) return EmptySecrets;

        EnsureFresh();
        return ViewsOf(_snapshot).Secrets;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptySecrets =
        ReadOnlyDictionary<string, string>.Empty;

    /// <summary>Read-only snapshot of all feature flag key→is_active pairs from the cache.</summary>
    /// <remarks>Same lifetime as <see cref="GetAllConfigs"/>: one instance per snapshot.</remarks>
    public IReadOnlyDictionary<string, bool> GetAllFlags()
    {
        EnsureFresh();
        return ViewsOf(_snapshot).Flags;
    }

    /// <summary>
    /// The whole-map readers project the snapshot's entry maps into value maps, once
    /// per snapshot rather than per call: it is the same answer until the next sync,
    /// and a per-call copy measured 16.6 us and 31 KB at a thousand keys.
    /// </summary>
    /// <remarks>
    /// Keyed by reference, so any new snapshot rebuilds - including one produced by
    /// a <c>with</c> expression, which would otherwise carry a stale projection.
    /// Two threads may build the same views concurrently; both are equal and the
    /// reference write is atomic.
    /// </remarks>
    private SnapshotViews ViewsOf(SyncSnapshot snapshot)
    {
        var views = _views;
        if (views is not null && ReferenceEquals(views.Snapshot, snapshot)) return views;

        views = new SnapshotViews(snapshot);
        _views = views;
        return views;
    }

    private volatile SnapshotViews? _views;

    private sealed class SnapshotViews(SyncSnapshot snapshot)
    {
        internal SyncSnapshot Snapshot { get; } = snapshot;

        private IReadOnlyDictionary<string, JsonElement>? _configs;
        private IReadOnlyDictionary<string, bool>? _flags;
        private IReadOnlyDictionary<string, string>? _secrets;

        internal IReadOnlyDictionary<string, JsonElement> Configs =>
            _configs ??= Project(Snapshot.Configs, static e => e.Value);

        internal IReadOnlyDictionary<string, bool> Flags =>
            _flags ??= Project(Snapshot.Flags, static e => e.IsActive);

        internal IReadOnlyDictionary<string, string> Secrets =>
            _secrets ??= Project(Snapshot.Secrets, static e => e.Value);

        // ReadOnlyDictionary, not a bare Dictionary behind the interface: this map is
        // shared with every later reader and a cast would let a caller edit it.
        private static ReadOnlyDictionary<string, TValue> Project<TEntry, TValue>(
            IReadOnlyDictionary<string, TEntry> source, Func<TEntry, TValue> select)
        {
            var projected = new Dictionary<string, TValue>(source.Count, StringComparer.Ordinal);
            foreach (var (key, entry) in source)
                projected[key] = select(entry);
            return new ReadOnlyDictionary<string, TValue>(projected);
        }
    }

    /// <summary>The effective key type.</summary>
    /// <remarks>
    /// Reports <see cref="Nexus.KeyType.Public"/> whenever the key is public by
    /// either signal - see <see cref="IsPublicKey"/> - so a caller branching on this
    /// reaches the same conclusion the secret guards do.
    /// </remarks>
    public KeyType KeyType => IsPublicKey ? Nexus.KeyType.Public : _keyType;

    /// <summary>
    /// Whether this client holds a public key, and so must refuse every secret
    /// operation.
    /// </summary>
    /// <remarks>
    /// Two independent signals, either of which is sufficient: the key's own
    /// <c>wxp_</c> prefix, and the <c>key_type</c> the backend reports in
    /// <c>/v1/sync</c>. Either alone is enough because the guard only ever refuses -
    /// a false positive costs an error the caller can see, while trusting the prefix
    /// alone lets a public key with no prefix (a legacy <c>pk_live_</c> key) past a
    /// check whose whole purpose is not to depend on the key's spelling.
    /// </remarks>
    private bool IsPublicKey =>
        _keyType == Nexus.KeyType.Public ||
        string.Equals(_snapshot.KeyType, NexusWire.PublicKey, StringComparison.Ordinal);

    /// <summary>
    /// The service kind reported by the backend. Available after the first
    /// successful sync, or after the token exchange when WIF is enabled;
    /// <see cref="ServiceKind.Unknown"/> until then.
    /// </summary>
    public ServiceKind Kind => NexusWire.ToServiceKind(_kind);

    /// <summary>
    /// The service kind exactly as the backend reported it, empty until known.
    /// <see cref="Kind"/> is this value mapped onto <see cref="ServiceKind"/>, and
    /// reads <see cref="ServiceKind.Unknown"/> for a kind this SDK version does not
    /// recognise - which is what this property is for.
    /// </summary>
    public string KindName => _kind;

    /// <summary>
    /// The guard every secret operation shares: a public key or a frontend service
    /// never reaches a secret, whether read from the cache, from disk, or written.
    /// </summary>
    private void EnsureSecretKindAllowed()
    {
        if (IsPublicKey) throw new NexusPublicKeyException();
        if (_kind == NexusWire.FrontendKind) throw new NexusServiceKindMismatchException();
    }

    private static string KnownKind(string? synced, string? session)
        => !string.IsNullOrEmpty(synced) ? synced : session ?? string.Empty;

    /// <summary>The timestamp of the last successful sync.</summary>
    public DateTimeOffset SyncedAt => _snapshot.SyncedAt;

    /// <summary>
    /// True after the backend has returned 402 Payment Required on the most
    /// recent sync. While true the SDK throttles the background refresh to one
    /// attempt every five minutes and serves the last cached snapshot; it does
    /// not stop, so settling the invoice restores service on its own. The flag
    /// clears as soon as a subsequent sync succeeds, including a 304.
    /// </summary>
    public bool BillingOverdue => _billingOverdue == 1;

    /// <summary>
    /// Why the client stopped retrying at its usual pace, or <c>null</c> while it is not
    /// halted. A 401, 404 or 410 <c>tenant_deleted</c> from a sync or the stream halts
    /// the background refresh and the stream, which then retry once every five minutes
    /// instead of storming the server; <see cref="NexusHaltReason.ServiceLocked"/> stops
    /// them until a manual sync succeeds. The cache keeps serving the last snapshot,
    /// and the first successful sync clears the halt.
    /// </summary>
    public NexusHaltReason? HaltReason
    {
        get
        {
            if (_serviceLocked == 1) return NexusHaltReason.ServiceLocked;
            var halt = Volatile.Read(ref _haltReason);
            return halt == 0 ? null : (NexusHaltReason)(halt - 1);
        }
    }

    /// <summary>
    /// True while the client is serving cached data it cannot currently refresh at its
    /// usual pace: halted (<see cref="HaltReason"/>) or billing overdue (<see cref="BillingOverdue"/>).
    /// </summary>
    public bool Degraded => HaltReason is not null || BillingOverdue;

    internal bool IsSyncingForTests => Volatile.Read(ref _isSyncing) != 0;

    internal int StreamSyncStateForTests => Volatile.Read(ref _streamSyncState);

    /// <summary>
    /// The resources the server left out of the last sync that carried data - a secret
    /// with no value, a config whose secret reference did not resolve. Empty when the
    /// server delivered everything. A 304 keeps the previous list.
    /// </summary>
    public IReadOnlyList<NexusSyncError> SyncErrors => _snapshot.Errors;

    /// <summary>
    /// True from the moment <c>GET /v1/stream</c> returns 200 OK until that connection ends.
    /// False before <see cref="ConnectStream"/>, during every backoff, fallback, rate-limit
    /// or quarantine wait, and after disposal.
    /// </summary>
    public bool IsStreamConnected => _streamConnected;

    /// <summary>
    /// Returns the absolute filesystem path of a materialised <c>file</c>-type
    /// secret, or <c>null</c> when the key is unknown or refers to a
    /// <c>text</c>-type secret.
    ///
    /// The file lives in a per-client directory under
    /// <see cref="Path.GetTempPath"/> - created <c>0700</c> with an unguessable
    /// <c>nexus-secrets-&lt;random&gt;</c> name - and is named
    /// <c>nexus-&lt;keyhash&gt;-&lt;valuehash&gt;</c>, where both components are
    /// the first 16 hex characters of the respective SHA-256 digest. Neither the
    /// key name nor the value ever appears in the path. Files are created
    /// <c>0600</c>, with the mode applied at creation rather than by a chmod
    /// afterwards. The path changes whenever the value changes - letting
    /// consumers detect updates by polling the path - and is stable across syncs
    /// while the value is unchanged, but is unique per client instance: do not
    /// persist it beyond the client's lifetime. The directory and everything in
    /// it are removed on <see cref="Dispose"/>, and a process-exit hook removes
    /// them when the process ends without disposing. On Windows there is no
    /// <c>0600</c> equivalent; directory and files inherit the user-scoped temp
    /// ACL.
    /// </summary>
    /// <param name="key">The secret key.</param>
    /// <returns>The absolute temp-file path, or <c>null</c>.</returns>
    /// <exception cref="NexusPublicKeyException">The client holds a public key.</exception>
    /// <exception cref="NexusServiceKindMismatchException">The service is a frontend service.</exception>
    public string? GetSecretFilePath(string key)
    {
        EnsureSecretKindAllowed();
        EnsureFresh();
        var snap = _snapshot;
        if (!snap.Secrets.TryGetValue(key, out var entry)) return null;
        if (!IsFileSecret(entry)) return null;

        lock (_secretFileLock)
        {
            return _secretFilePaths.TryGetValue(key, out var path) ? path : null;
        }
    }

    /// <summary>
    /// Evaluates one or more feature flags using the AB Testing add-on by
    /// posting to <c>/v1/flags/evaluate-ab</c>.
    ///
    /// The request body is
    /// <c>{"keys": [...], "user_id": "...", "attributes": {...}}</c>. The
    /// response shape is <c>{"results": {"flag-key": true}}</c>; the inner
    /// dictionary is returned as-is to the caller.
    /// </summary>
    /// <param name="keys">Flag keys to evaluate (must be non-null).</param>
    /// <param name="userId">Stable user identifier used for bucketing.</param>
    /// <param name="attributes">Optional user attributes used by targeting
    /// rules. <c>null</c> is serialised as an empty object.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>A flag key to evaluation-result dictionary.</returns>
    /// <exception cref="NexusAbAddonNotAvailableException">
    /// The backend returned <c>403</c> - the AB Testing add-on is not active.
    /// </exception>
    /// <exception cref="NexusUnauthorizedException">
    /// The backend returned <c>401</c>.
    /// </exception>
    /// <exception cref="NexusNotFoundException">
    /// The backend returned <c>404</c>.
    /// </exception>
    /// <exception cref="NexusBillingException">
    /// The backend returned <c>402</c> - tenant has overdue invoices.
    /// </exception>
    /// <remarks>
    /// Attribute values are strings because that is the only thing the service can evaluate:
    /// cohort conditions compare them with <c>eq</c> / <c>neq</c> / <c>in</c> over strings, and
    /// the endpoint accepts a string-to-string map. Format the value at the call site and you
    /// control exactly which textual form the cohort rule is matched against - no conversion the
    /// SDK could apply would be lossless, since a large integer does not survive a double and a
    /// null or array has no textual form the service would match.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, bool>> EvaluateABAsync(
        IEnumerable<string> keys,
        string userId,
        IDictionary<string, string>? attributes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        using var operation = EnterOperation();

        await EnsureSessionFreshAsync(cancellationToken).ConfigureAwait(false);

        using var activity = NexusDiagnostics.ActivitySource.StartActivity("nexus.evaluate_ab");

        var body = new EvaluateAbRequest
        {
            Keys       = keys as IReadOnlyList<string> ?? keys.ToArray(),
            UserId     = userId ?? string.Empty,
            Attributes = attributes ?? new Dictionary<string, string>(),
        };

        using var request = CreateNexusRequest(
            HttpMethod.Post,
            _evaluateAbUrl,
            JsonContent.Create(body, NexusJsonContext.Default.EvaluateAbRequest));
        ApplyAuth(request, _apiKey, _session, _sessionSource is not null, _time);
        request.Headers.Host = _host;

        using var lease = _syncClients.Rent();
        using var response = await lease.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.OK)
            throw await RequestFailureAsync(response, "Unexpected evaluate-ab status", evaluateAb: true, cancellationToken).ConfigureAwait(false);

        EvaluateAbResponse? payload;
        try
        {
            var raw = await BoundedContentReader.ReadBoundedAsync(
                response.Content, BoundedContentReader.MaxApiBytes, cancellationToken).ConfigureAwait(false);
            payload = JsonSerializer.Deserialize(raw, NexusJsonContext.Default.EvaluateAbResponse);
        }
        catch (InvalidOperationException)
        {
            throw new NexusApiException($"evaluate-ab response exceeded the {BoundedContentReader.MaxApiBytes}-byte limit.");
        }
        catch (JsonException)
        {
            // Never embed the body in the message.
            throw new NexusApiException("evaluate-ab response could not be decoded.");
        }
        if (payload is null)
            throw new NexusApiException("evaluate-ab response body was null or empty.");

        return payload.Results ?? [];
    }

    // ── Write API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates or updates a secret by posting to <c>POST /v1/secrets</c>.
    /// </summary>
    /// <param name="key">The secret key.</param>
    /// <param name="value">The secret value (plaintext).</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <exception cref="NexusPublicKeyException">
    /// Thrown when the client was initialised with a <c>wxp_</c> key.
    /// </exception>
    /// <exception cref="NexusServiceKindMismatchException">The service is a frontend service.</exception>
    /// <exception cref="NexusUnauthorizedException">The backend returned 401.</exception>
    /// <exception cref="NexusBillingException">The backend returned 402.</exception>
    /// <exception cref="NexusRateLimitedException">The backend returned 429.</exception>
    /// <exception cref="NexusApiException">Any other non-success status.</exception>
    public async Task SetSecretAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        using var operation = EnterOperation();
        EnsureSecretKindAllowed();

        await EnsureSessionFreshAsync(cancellationToken).ConfigureAwait(false);

        var body = new SetSecretRequest { Key = key, Value = value };

        using var request = CreateNexusRequest(
            HttpMethod.Post,
            _secretsUrl,
            JsonContent.Create(body, NexusJsonContext.Default.SetSecretRequest));
        ApplyAuth(request, _apiKey, _session, _sessionSource is not null, _time);
        request.Headers.Host = _host;

        using var lease = _syncClients.Rent();
        using var response = await lease.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Created) return;
        throw await RequestFailureAsync(response, "SetSecret failed with status", evaluateAb: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a secret by key by calling <c>DELETE /v1/secrets/:key</c>.
    /// </summary>
    /// <param name="key">The secret key (will be URL-encoded).</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <exception cref="NexusPublicKeyException">
    /// Thrown when the client was initialised with a <c>wxp_</c> key.
    /// </exception>
    /// <exception cref="NexusServiceKindMismatchException">The service is a frontend service.</exception>
    /// <exception cref="NexusUnauthorizedException">The backend returned 401.</exception>
    /// <exception cref="NexusBillingException">The backend returned 402.</exception>
    /// <exception cref="NexusNotFoundException">The backend returned 404.</exception>
    /// <exception cref="NexusRateLimitedException">The backend returned 429.</exception>
    /// <exception cref="NexusApiException">Any other non-success status.</exception>
    public async Task DeleteSecretAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        using var operation = EnterOperation();
        EnsureSecretKindAllowed();

        await EnsureSessionFreshAsync(cancellationToken).ConfigureAwait(false);

        var url = $"{_secretsUrl}/{Uri.EscapeDataString(key)}";

        using var request = CreateNexusRequest(HttpMethod.Delete, url);
        ApplyAuth(request, _apiKey, _session, _sessionSource is not null, _time);
        request.Headers.Host = _host;

        using var lease = _syncClients.Rent();
        using var response = await lease.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.OK) return;
        throw await RequestFailureAsync(response, "DeleteSecret failed with status", evaluateAb: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a specific version of a secret by calling
    /// <c>DELETE /v1/secrets/:key?version=N</c>.
    /// </summary>
    /// <param name="key">The secret key (will be URL-encoded).</param>
    /// <param name="version">The version number to delete.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <exception cref="NexusPublicKeyException">
    /// Thrown when the client was initialised with a <c>wxp_</c> key.
    /// </exception>
    /// <exception cref="NexusServiceKindMismatchException">The service is a frontend service.</exception>
    /// <exception cref="NexusUnauthorizedException">The backend returned 401.</exception>
    /// <exception cref="NexusBillingException">The backend returned 402.</exception>
    /// <exception cref="NexusNotFoundException">The backend returned 404.</exception>
    /// <exception cref="NexusRateLimitedException">The backend returned 429.</exception>
    /// <exception cref="NexusApiException">Any other non-success status.</exception>
    public async Task DeleteSecretVersionAsync(
        string key,
        int version,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        using var operation = EnterOperation();
        EnsureSecretKindAllowed();

        await EnsureSessionFreshAsync(cancellationToken).ConfigureAwait(false);

        var url = $"{_secretsUrl}/{Uri.EscapeDataString(key)}?version={version}";

        using var request = CreateNexusRequest(HttpMethod.Delete, url);
        ApplyAuth(request, _apiKey, _session, _sessionSource is not null, _time);
        request.Headers.Host = _host;

        using var lease = _syncClients.Rent();
        using var response = await lease.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.OK) return;
        throw await RequestFailureAsync(response, "DeleteSecretVersion failed with status", evaluateAb: false, cancellationToken).ConfigureAwait(false);
    }

    // ── Sync ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fetches the latest state from <c>GET /v1/sync</c> and atomically
    /// replaces the local cache.
    ///
    /// ETag / If-None-Match is used automatically. A 304 Not Modified response
    /// resets the TTL without downloading data. A 402 Payment Required throws
    /// <see cref="NexusBillingException"/> and sets <see cref="BillingOverdue"/>.
    /// </summary>
    public async Task SyncAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        await EnsureSessionFreshAsync(cancellationToken).ConfigureAwait(false);

        using var activity = NexusDiagnostics.ActivitySource.StartActivity("nexus.sync");
        var started = Stopwatch.GetTimestamp();
        var outcome = "failed";
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SyncCoreAsync(o => outcome = o, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
            var tag = new KeyValuePair<string, object?>("outcome", outcome);
            NexusDiagnostics.Syncs.Add(1, tag);
            NexusDiagnostics.SyncDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tag);
            activity?.SetTag("nexus.sync.outcome", outcome);
            if (outcome == "failed") activity?.SetStatus(ActivityStatusCode.Error);
        }
    }

    private async Task SyncCoreAsync(Action<string> report, CancellationToken cancellationToken)
    {
        var currentSnapshot = _snapshot;
        SyncSnapshot? newSnapshot;
        try
        {
            using var lease = _syncClients.Rent();
            newSnapshot = await FetchSnapshotAsync(
                new SyncRequest(lease.Client, _syncUrl, _host, _apiKey, _session,
                    _sessionSource is not null, currentSnapshot.ETag, _time), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (NexusBillingException)
        {
            Interlocked.Exchange(ref _billingOverdue, 1);
            Interlocked.Exchange(
                ref _billingRetryAtTicks, (_time.GetUtcNow() + Jittered(BillingRetryInterval)).UtcTicks);
            throw;
        }
        catch (SyncQuarantinedException sqe)
        {
            Interlocked.Exchange(ref _quarantineUntilTicks, ClampQuarantine(sqe.ExpiresAt, _time).UtcTicks);
            _observers.Quarantined(sqe.Reason, sqe.ExpiresAt);
            throw new NexusQuarantinedException(sqe.Reason, sqe.ExpiresAt);
        }
        catch (NexusEnvironmentDisabledException)
        {
            Interlocked.Exchange(
                ref _environmentDisabledUntilTicks,
                (_time.GetUtcNow() + Jittered(BillingRetryInterval)).UtcTicks);
            throw;
        }
        catch (NexusServiceLockedException)
        {
            Interlocked.Exchange(ref _serviceLocked, 1);
            throw;
        }
        catch (NexusException ex) when (HaltReasonOf(ex) is { } reason)
        {
            Halt(reason);
            throw;
        }
        catch (NexusRateLimitedException rle) when (rle.RetryAfter is not null)
        {
            // The background refresh honours the throttle too, or the next read past
            // the TTL retries immediately.
            Interlocked.Exchange(
                ref _rateLimitUntilTicks,
                (_time.GetUtcNow() + Jittered(rle.RetryAfter.Value)).UtcTicks);
            throw;
        }

        if (BeforeMaterialiseForTests is { } seam) await seam(cancellationToken).ConfigureAwait(false);

        if (newSnapshot is null)
        {
            // A 304 is a successful sync, so it clears every transient state.
            _snapshot = currentSnapshot with { SyncedAt = _time.GetUtcNow() };
            ClearTransientState();
            Log.SyncNotModified(_log);
            report("not_modified");
            return;
        }

        _snapshot = newSnapshot;
        if (!string.IsNullOrEmpty(newSnapshot.Kind)) _kind = newSnapshot.Kind;
        ClearTransientState();
        if (_logSyncErrors) LogNewSyncErrors(_log, currentSnapshot.Errors, newSnapshot.Errors);
        MaterialiseFileSecrets(newSnapshot.Secrets);
        Log.SyncOk(_log, newSnapshot.Configs.Count, newSnapshot.Secrets.Count, newSnapshot.Flags.Count, newSnapshot.KeyType, _kind);
        report("ok");
        NotifySynced();
    }

    // ── Internal helpers ─────────────────────────────────────────────────────

    /// <summary>
    /// Registers a callback that fires after every successful sync that produces
    /// new data. Used by the IConfiguration provider to trigger a reload and by
    /// the secrets binder to re-bind its options.
    /// </summary>
    /// <remarks>
    /// Additive, and the handle removes exactly this registration. A subscriber that
    /// can be built more than once (a configuration provider the manager rebuilds,
    /// options configured per scope) must dispose its handle, or every rebuild adds
    /// one more callback per sync.
    /// </remarks>
    internal IDisposable AddSyncCallback(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var subscription = new SyncSubscription(this, callback);
        lock (_syncCallbackLock)
        {
            Volatile.Write(ref _onSynced, [.. _onSynced, subscription]);
        }
        return subscription;
    }

    private void RemoveSyncCallback(SyncSubscription subscription)
    {
        lock (_syncCallbackLock)
        {
            var current = _onSynced;
            var index = Array.IndexOf(current, subscription);
            if (index < 0) return;
            Volatile.Write(ref _onSynced, [.. current.AsSpan(0, index), .. current.AsSpan(index + 1)]);
        }
    }

    private sealed class SyncSubscription(NexusClient owner, Action callback) : IDisposable
    {
        internal Action Callback { get; } = callback;

        public void Dispose() => owner.RemoveSyncCallback(this);
    }

    /// <summary>
    /// Invokes every sync subscriber, isolating failures. One subscriber throwing
    /// must not stop the others from running, and must not fail the sync that
    /// triggered it - the data is already committed to the cache by this point.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "A consumer-supplied callback. A throw from it must not reach the sync path that invoked it.")]
    private void NotifySynced()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        foreach (var subscription in Volatile.Read(ref _onSynced))
        {
            try
            {
                subscription.Callback();
            }
            catch (Exception ex)
            {
                Log.SyncCallbackFailed(_log, ex);
            }
        }
    }

    /// <summary>
    /// Rejects a configuration value that cannot be meant, naming the option, so
    /// the mistake surfaces at construction rather than as unexplained SDK
    /// behaviour later. A <c>null</c> keeps meaning "use the default".
    /// </summary>
    internal static void ValidateConfig(NexusConfig config)
    {
        if (config.Ttl is { } ttl && ttl <= TimeSpan.Zero)
            throw new NexusConfigException(nameof(config.Ttl), $"must be positive, got {ttl}.");

        if (config.PooledConnectionLifetime is { } lifetime && lifetime <= TimeSpan.Zero)
            throw new NexusConfigException(
                nameof(config.PooledConnectionLifetime), $"must be positive, got {lifetime}.");

        if (config.StreamIdleTimeout is { } idle && idle <= TimeSpan.Zero)
            throw new NexusConfigException(
                nameof(config.StreamIdleTimeout), $"must be positive, got {idle}.");

        if (config.StreamConnectTimeout is { } connect && connect <= TimeSpan.Zero)
            throw new NexusConfigException(
                nameof(config.StreamConnectTimeout), $"must be positive, got {connect}.");

        if (config.SseReconnectCooldown is not { } cooldown) return;

        if (cooldown.Length == 0)
            throw new NexusConfigException(
                nameof(config.SseReconnectCooldown),
                "must not be empty - an empty schedule has no meaning; pass null for the default.");

        for (var i = 0; i < cooldown.Length; i++)
        {
            if (cooldown[i] < 1)
                throw new NexusConfigException(
                    nameof(config.SseReconnectCooldown),
                    $"entry {i} must be at least 1 minute, got {cooldown[i]}.");
        }
    }

    private static void ValidateClosedNetworkClientOwnership(NexusConfig config, ClosedNetworkSettings closedNetwork)
    {
        if (!closedNetwork.IsActive)
            return;

        if (config.HttpClient is not null)
            throw new NexusConfigException(
                nameof(NexusConfig.HttpClient),
                "cannot be used when closed-network proxy or custom CA is active.");

        if (config.StreamHandler is not null)
            throw new NexusConfigException(
                nameof(NexusConfig.StreamHandler),
                "cannot be used when closed-network proxy or custom CA is active.");
    }

    internal TimeSpan[] ResolvePollingSchedule()
    {
        var raw = _sseReconnectCooldown;
        if (raw is null) return DefaultPollingSchedule;
        return Array.ConvertAll(raw, m => TimeSpan.FromMinutes(m));
    }

    internal static TimeSpan PollingScheduleAt(TimeSpan[] schedule, int attempt)
    {
        var idx = Math.Min(attempt, schedule.Length - 1);
        return schedule[idx];
    }

    private static (HttpClientSource sync, HttpClientSource stream) ResolveHttpClients(
        NexusConfig config, ClosedNetworkSettings closedNetwork)
    {
        if (config.SyncClientFactory is { } syncFactory && config.StreamClientFactory is { } streamFactory)
            return (HttpClientSource.PerRequest(syncFactory), HttpClientSource.PerRequest(streamFactory));

        // Only a handler we create gets our lifetime, timeout and redirect policy; a
        // consumer's handler is wrapped without being adopted. The stream client is
        // the SDK's even beside a consumer HttpClient, which does not expose its
        // handler - StreamHandler is the way to carry a proxy or TLS setting onto SSE.
        var stream = config.StreamHandler is not null
            ? new HttpClient(config.StreamHandler, disposeHandler: false)
            : new HttpClient(
                NewHardenedHandler(config, config.StreamConnectTimeout ?? DefaultStreamConnectTimeout, closedNetwork),
                disposeHandler: true);
        stream.Timeout = Timeout.InfiniteTimeSpan;

        if (config.HttpClient is not null)
            return (HttpClientSource.Shared(config.HttpClient, owns: false), HttpClientSource.Shared(stream, owns: true));

        // A finite lifetime, because the handler default is infinite and this client
        // lives as long as the application: pooled connections would never be
        // recycled, and the process would keep talking to a stale IP.
        var sync = new HttpClient(NewHardenedHandler(config, connectTimeout: null, closedNetwork), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        return (HttpClientSource.Shared(sync, owns: true), HttpClientSource.Shared(stream, owns: true));
    }

    /// <summary>
    /// The handler configuration for every client the SDK owns. A null
    /// <paramref name="connectTimeout"/> leaves the runtime default, which is what
    /// the sync client wants - its own request timeout already bounds the connect.
    /// </summary>
    /// <remarks>
    /// Redirects are refused because every request carries a credential and the
    /// runtime's own protection does not cover this SDK's: measured on .NET 10, a
    /// 302 to another host strips <c>Authorization</c> and forwards
    /// <c>X-Nexus-API-Key</c>, which is a custom header the runtime knows nothing
    /// about. A Nexus endpoint never redirects, so refusing costs nothing and turns
    /// a redirect into an error the caller sees rather than a credential sent
    /// somewhere else.
    /// </remarks>
    internal static SocketsHttpHandler NewHardenedHandler(
        NexusConfig config, TimeSpan? connectTimeout, ClosedNetworkSettings? closedNetwork = null)
    {
        // No cookie jar: the API sets none, and a jar would replay whatever a proxy set.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect        = false,
            UseCookies               = false,
            PooledConnectionLifetime = config.PooledConnectionLifetime is { } l && l > TimeSpan.Zero
                ? l
                : DefaultPooledConnectionLifetime,
        };
        if (connectTimeout is { } ct) handler.ConnectTimeout = ct;
        closedNetwork?.ApplyTo(handler);
        return handler;
    }

    /// <summary>
    /// Tries to parse a 429 response body as a quarantine object.
    /// Returns the reason + expiry on success, <c>null</c> if not a quarantine body.
    /// </summary>
    private static (string Reason, DateTimeOffset ExpiresAt)? TryParseQuarantine(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(
                body.Length > 4096 ? body[..4096] : body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("error", out var errorProp) ||
                errorProp.GetString() != "quarantined")
                return null;
            if (!root.TryGetProperty("reason", out var reasonProp)) return null;
            if (!root.TryGetProperty("expires_at", out var expiresAtProp)) return null;
            var reason       = reasonProp.GetString() ?? "";
            var expiresAtStr = expiresAtProp.GetString() ?? "";
            if (!DateTimeOffset.TryParse(expiresAtStr,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out var expiresAt))
                return null;
            return (reason, expiresAt);
        }
        // Only what the body itself can cause: a catch-all would report a defect in
        // the parsing as "not a quarantine body", which is acted on as a plain 429.
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The permanent refusal an exception reports, if it is one.</summary>
    internal static NexusHaltReason? HaltReasonOf(Exception ex) => ex switch
    {
        NexusUnauthorizedException   => NexusHaltReason.Unauthorized,
        NexusNotFoundException       => NexusHaltReason.NotFound,
        NexusTenantDeletedException  => NexusHaltReason.TenantDeleted,
        _                            => null,
    };

    /// <summary>Time left on a permanent-refusal halt, or <c>null</c> when none holds.</summary>
    private TimeSpan? HaltRemaining()
    {
        if (Volatile.Read(ref _haltReason) == 0) return null;
        var remaining = Interlocked.Read(ref _haltRetryAtTicks) - _time.GetUtcNow().UtcTicks;
        return remaining > 0 ? TimeSpan.FromTicks(remaining) : null;
    }

    private void Halt(NexusHaltReason reason)
    {
        Interlocked.Exchange(ref _haltRetryAtTicks, (_time.GetUtcNow() + HaltRetryInterval).UtcTicks);
        Interlocked.Exchange(ref _haltReason, (int)reason + 1);
    }

    private void ClearTransientState()
    {
        Interlocked.Exchange(ref _haltReason, 0);
        Interlocked.Exchange(ref _haltRetryAtTicks, 0L);
        Interlocked.Exchange(ref _billingOverdue, 0);
        Interlocked.Exchange(ref _billingRetryAtTicks, 0L);
        Interlocked.Exchange(ref _quarantineUntilTicks, 0L);
        Interlocked.Exchange(ref _rateLimitUntilTicks, 0L);
        Interlocked.Exchange(ref _environmentDisabledUntilTicks, 0L);
        Interlocked.Exchange(ref _serviceLocked, 0);
    }

    /// <summary>Logs each omission in <paramref name="next"/> that <paramref name="previous"/> did not already report.</summary>
    private static void LogNewSyncErrors(
        ILogger logger, IReadOnlyList<NexusSyncError> previous, IReadOnlyList<NexusSyncError> next)
    {
        foreach (var error in next)
        {
            if (previous.Contains(error)) continue;
            Log.SyncOmitted(logger, error.ResourceType, error.Key, error.Code, error.Detail);
        }
    }

    /// <summary>Bounds a server quarantine to [now + 5 s, now + <see cref="MaxQuarantine"/>].</summary>
    internal static DateTimeOffset ClampQuarantine(DateTimeOffset expiresAt, TimeProvider time)
    {
        var now = time.GetUtcNow();
        var max = now + MaxQuarantine;
        var min = now + MinQuarantine;
        if (expiresAt > max) return max;
        return expiresAt < min ? min : expiresAt;
    }

    internal DateTimeOffset QuarantineUntilForTests =>
        new(Interlocked.Read(ref _quarantineUntilTicks), TimeSpan.Zero);

    /// <summary>Test seam: awaited after a sync response is fetched and before it is applied.</summary>
    internal Func<CancellationToken, Task>? BeforeMaterialiseForTests { get; set; }

    /// <summary>How long <see cref="DisposeAsync"/> waits for cancelled background work.</summary>
    internal TimeSpan DisposeDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal int SyncCallbackCountForTests => Volatile.Read(ref _onSynced).Length;

    internal int ActiveOperationsForTests
    {
        get { lock (_lifetimeGate) return _activeOperations; }
    }

    /// <summary>
    /// Triggers a single background sync task when the TTL has elapsed.
    /// Never blocks - stale data continues to be served during refresh.
    ///
    /// While <see cref="BillingOverdue"/> is set the refresh is throttled to
    /// <see cref="BillingRetryInterval"/> rather than stopped, so paying the
    /// invoice restores service without a restart.
    /// </summary>
    private void EnsureFresh()
    {
        if (RefreshHeldOff()) return;

        var snap = _snapshot;
        if (_time.GetUtcNow() - snap.SyncedAt < _ttl)
            return;

        if (Interlocked.CompareExchange(ref _isSyncing, 1, 0) != 0)
            return;

        if (!RunBackground(BackgroundSyncAsync))
            Interlocked.Exchange(ref _isSyncing, 0);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "The background refresh runs on a discarded Task, where an escaping exception becomes an unobserved Task exception the runtime ignores.")]
    private async Task BackgroundSyncAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SyncAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { /* disposal */ }
        catch (NexusBillingException) { /* expected halt - flag already set, no log */ }
        catch (NexusQuarantinedException) { /* expected halt - deadline already set, no log */ }
        catch (NexusEnvironmentDisabledException)
        {
            Log.EnvironmentDisabled(_log, BillingRetryInterval);
        }
        catch (NexusServiceLockedException)
        {
            Log.ServiceLocked(_log);
        }
        catch (NexusException ex) when (HaltReasonOf(ex) is { } reason)
        {
            Log.SyncHalted(_log, reason, HaltRetryInterval);
        }
        catch (Exception ex)
        {
            Log.BackgroundSyncFailed(_log, ex);
        }
        finally
        {
            Interlocked.Exchange(ref _isSyncing, 0);
        }
    }

    /// <summary>
    /// Whether a server-directed hold is still in force: an overdue invoice, a
    /// quarantine, or a rate limit. An expired deadline is cleared as it is read, so
    /// the hold lifts on its own without anything else having to notice.
    /// </summary>
    private bool RefreshHeldOff()
    {
        if (_serviceLocked == 1)
            return true;

        // Not cleared on expiry: the halt lasts until a sync succeeds, and each
        // failed retry pushes the deadline out again.
        if (Volatile.Read(ref _haltReason) != 0 &&
            _time.GetUtcNow().UtcTicks < Interlocked.Read(ref _haltRetryAtTicks))
            return true;

        if (_billingOverdue == 1 &&
            _time.GetUtcNow().UtcTicks < Interlocked.Read(ref _billingRetryAtTicks))
            return true;

        return Held(ref _quarantineUntilTicks) || Held(ref _rateLimitUntilTicks)
            || Held(ref _environmentDisabledUntilTicks);

        bool Held(ref long untilTicks)
        {
            var ticks = Interlocked.Read(ref untilTicks);
            if (ticks == 0) return false;
            if (_time.GetUtcNow().UtcTicks < ticks) return true;
            Interlocked.CompareExchange(ref untilTicks, 0L, ticks);
            return false;
        }
    }

    /// <summary>What one <c>/v1/sync</c> request needs, in one value.</summary>
    private sealed record SyncRequest(
        HttpClient Client,
        string Url,
        string Host,
        string? ApiKey,
        Session? Session,
        bool WifActive,
        string? ETag,
        TimeProvider Time);

    private static async Task<SyncSnapshot?> FetchSnapshotAsync(
        SyncRequest sync, CancellationToken cancellationToken)
    {
        var time = sync.Time;
        using var request = CreateNexusRequest(HttpMethod.Get, sync.Url);

        // Double-Gate: both the auth header and the Host must be present and correct.
        ApplyAuth(request, sync.ApiKey, sync.Session, sync.WifActive, time);
        request.Headers.Host = sync.Host;

        if (!string.IsNullOrEmpty(sync.ETag))
            request.Headers.TryAddWithoutValidation(HeaderIfNoneMatch, sync.ETag);

        using var response = await sync.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);

        switch (response.StatusCode)
        {
            case HttpStatusCode.NotModified:
                return null;
            case HttpStatusCode.OK:
                break;
            case HttpStatusCode.Unauthorized:
                throw new NexusUnauthorizedException();
            case HttpStatusCode.PaymentRequired:
                throw new NexusBillingException();
            case HttpStatusCode.NotFound:
                throw new NexusNotFoundException();
            case HttpStatusCode.TooManyRequests:
            {
                var body429 = await BoundedContentReader.ReadBoundedStringAsync(
                    response.Content, BoundedContentReader.MaxMetadataBytes, cancellationToken)
                    .ConfigureAwait(false);
                var q = TryParseQuarantine(body429);
                if (q.HasValue)
                    throw new SyncQuarantinedException(q.Value.Reason, q.Value.ExpiresAt);
                throw new NexusRateLimitedException(ParseRetryAfter(response.Headers.RetryAfter, time));
            }
            default:
                throw await ApiFailureAsync(response, "Unexpected sync status", cancellationToken).ConfigureAwait(false);
        }

        var rawBody = await BoundedContentReader.ReadBoundedAsync(
            response.Content, BoundedContentReader.MaxApiBytes, cancellationToken).ConfigureAwait(false);
        var sr = JsonSerializer.Deserialize(rawBody, NexusJsonContext.Default.SyncResponse)
            ?? throw new NexusApiException("Sync response body was null or empty.");

        var newETag = response.Headers.ETag?.Tag;

        return new SyncSnapshot(
            KeyType: sr.KeyType,
            Kind: sr.ServiceKind ?? string.Empty,
            Configs: (IReadOnlyDictionary<string, ConfigEntry>?)sr.Configs ?? new Dictionary<string, ConfigEntry>(),
            Secrets: (IReadOnlyDictionary<string, SecretEntry>?)sr.Secrets ?? new Dictionary<string, SecretEntry>(),
            Flags: (IReadOnlyDictionary<string, FlagEntry>?)sr.Flags ?? new Dictionary<string, FlagEntry>(),
            SyncedAt: time.GetUtcNow(),
            ETag: newETag,
            Errors: sr.Errors is { Count: > 0 } errors
                ? errors.ConvertAll(e => new NexusSyncError(e.Code, e.ResourceType, e.Key, e.Secret, e.Detail))
                : []);
    }

    /// <summary>
    /// The one status mapping for evaluate-ab and the write methods. It records the
    /// same client state a sync would - service locked, environment disabled,
    /// quarantine, rate limit - so the background refresh honours an answer any
    /// request received.
    /// </summary>
    /// <remarks>
    /// A 404 here is about the named resource (a missing secret or version), so it
    /// never halts the client the way a 404 from <c>/v1/sync</c> does.
    /// </remarks>
    private async Task<Exception> RequestFailureAsync(
        HttpResponseMessage response, string messagePrefix, bool evaluateAb, CancellationToken cancellationToken)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                return new NexusUnauthorizedException();
            case HttpStatusCode.PaymentRequired:
                return new NexusBillingException();
            case HttpStatusCode.NotFound:
                return new NexusNotFoundException();
            case HttpStatusCode.TooManyRequests:
                return await RateLimitFailureAsync(response, cancellationToken).ConfigureAwait(false);
        }

        var failure = await ApiFailureAsync(response, messagePrefix, cancellationToken).ConfigureAwait(false);
        switch (failure)
        {
            case NexusEnvironmentDisabledException:
                Interlocked.Exchange(
                    ref _environmentDisabledUntilTicks,
                    (_time.GetUtcNow() + Jittered(BillingRetryInterval)).UtcTicks);
                break;
            case NexusServiceLockedException:
                Interlocked.Exchange(ref _serviceLocked, 1);
                break;
            case { StatusCode: (int)HttpStatusCode.Forbidden, ErrorCode: NexusAbAddonNotAvailableException.Code } when evaluateAb:
                return new NexusAbAddonNotAvailableException();
        }
        return failure;
    }

    private async Task<Exception> RateLimitFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body;
        try
        {
            body = await BoundedContentReader.ReadBoundedStringAsync(
                response.Content, BoundedContentReader.MaxMetadataBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            body = string.Empty; // an oversized 429 body is a plain rate limit
        }

        if (TryParseQuarantine(body) is { } q)
        {
            Interlocked.Exchange(ref _quarantineUntilTicks, ClampQuarantine(q.ExpiresAt, _time).UtcTicks);
            _observers.Quarantined(q.Reason, q.ExpiresAt);
            return new NexusQuarantinedException(q.Reason, q.ExpiresAt);
        }

        var retryAfter = ParseRetryAfter(response.Headers.RetryAfter, _time);
        if (retryAfter is { } wait)
            Interlocked.Exchange(ref _rateLimitUntilTicks, (_time.GetUtcNow() + Jittered(wait)).UtcTicks);
        return new NexusRateLimitedException(retryAfter);
    }

    /// <summary>
    /// The exception for a status the caller has no dedicated mapping for, with the
    /// server's <c>error</c> code read from a bounded body.
    /// </summary>
    private static async Task<NexusApiException> ApiFailureAsync(
        HttpResponseMessage response, string messagePrefix, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var code = await BoundedContentReader.ReadErrorCodeAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (status == (int)HttpStatusCode.Forbidden && code == NexusEnvironmentDisabledException.Code)
            return new NexusEnvironmentDisabledException();
        if (status == (int)HttpStatusCode.Locked && code == NexusServiceLockedException.Code)
            return new NexusServiceLockedException();
        if (status == (int)HttpStatusCode.Gone && code == NexusTenantDeletedException.Code)
            return new NexusTenantDeletedException();
        return new NexusApiException($"{messagePrefix} {status}", status, code);
    }

    private static string BuildSdkHeaderValue()
    {
        var info = typeof(NexusClient).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return FormatSdkHeader(info);
    }

    internal static string FormatSdkHeader(string? informationalVersion)
    {
        var version = informationalVersion?.Trim() ?? string.Empty;
        var plusIndex = version.IndexOf('+', StringComparison.Ordinal);
        if (plusIndex >= 0)
            version = version[..plusIndex];
        if (version.StartsWith('v') || version.StartsWith('V'))
            version = version[1..];
        if (string.IsNullOrWhiteSpace(version))
            version = "0.0.0-local";
        return "dotnet/" + version;
    }

    private static HttpRequestMessage CreateNexusRequest(HttpMethod method, string url, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.TryAddWithoutValidation(HeaderSdk, SdkHeaderValue);
        return request;
    }

    private static void ApplyAuth(
        HttpRequestMessage request, string? apiKey, Session? session, bool wifActive, TimeProvider time)
    {
        // An expired session token is never sent. With a static key configured
        // alongside WIF the request falls back to it; a WIF-only client fails closed
        // rather than sending an unauthenticated request.
        if (session is not null && !string.IsNullOrEmpty(session.Token) && !session.IsExpiredAt(time.GetUtcNow()))
        {
            request.Headers.Authorization = session.ToBearerHeader();
            return;
        }
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.TryAddWithoutValidation(HeaderApiKey, apiKey);
            return;
        }
        if (wifActive)
            throw new NexusSessionExpiredException();
    }

    /// <summary>
    /// Turns a resolution into "give me a fresh session". Most providers exchange
    /// a payload; the developer provider already holds a session.
    /// </summary>
    private static Func<CancellationToken, Task<Session>>? BuildSessionSource(
        HttpClientSource syncClients, string tokenExchangeUrl, string host, WifResolution resolution, TimeProvider time)
    {
        if (resolution.DirectSession is { } direct) return direct;
        if (resolution.ExchangePayload is { } payload)
            return ct => ExchangeTokenAsync(syncClients, tokenExchangeUrl, host, payload, time, ct);
        return null;
    }

    private static async Task<Session> ExchangeTokenAsync(
        HttpClientSource clients,
        string url,
        string host,
        Func<CancellationToken, Task<byte[]>> exchangeSource,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        using var activity = NexusDiagnostics.ActivitySource.StartActivity("nexus.token_exchange");

        // A signed-request provider signs afresh on every call - never cache this.
        var payload = await exchangeSource(cancellationToken).ConfigureAwait(false);

        using var req = CreateNexusRequest(HttpMethod.Post, url, new ByteArrayContent(payload));
        req.Content!.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.Host = host;

        using var lease = clients.Rent();
        HttpResponseMessage resp;
        try
        {
            resp = await lease.Client.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // HttpClient.Timeout surfaces as TaskCanceledException too, and is an exchange failure.
        catch (Exception ex) when (ex is not NexusException)
        {
            throw new NexusWifTokenExchangeFailedException("Token-exchange request failed.", ex);
        }

        try
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new NexusUnauthorizedException();
            if (!resp.IsSuccessStatusCode)
            {
                var failure = await ApiFailureAsync(resp, "Token-exchange returned HTTP", cancellationToken).ConfigureAwait(false);
                if (failure is NexusEnvironmentDisabledException or NexusServiceLockedException or NexusTenantDeletedException)
                    throw failure;
                throw new NexusWifTokenExchangeFailedException(
                    $"Token-exchange returned HTTP {(int)resp.StatusCode}");
            }

            var rawBody = await BoundedContentReader.ReadBoundedAsync(
                resp.Content, BoundedContentReader.MaxApiBytes, cancellationToken).ConfigureAwait(false);
            TokenExchangeResponse? body;
            try
            {
                body = JsonSerializer.Deserialize(rawBody, NexusJsonContext.Default.TokenExchangeResponse);
            }
            catch (JsonException)
            {
                // Never embed the (potentially token-bearing) body in the message.
                throw new NexusWifTokenExchangeFailedException("Token-exchange response could not be decoded.");
            }
            if (body is null || string.IsNullOrEmpty(body.SessionToken))
                throw new NexusWifTokenExchangeFailedException("Token-exchange returned an empty session_token.");

            var expiresIn = NormalizeExpiresIn(body.ExpiresIn);
            return new Session
            {
                Token       = body.SessionToken,
                Expires     = time.GetUtcNow() + TimeSpan.FromSeconds(expiresIn),
                ServiceKind = body.ServiceKind,
                WifProvider = body.WifProvider,
            };
        }
        finally
        {
            resp.Dispose();
        }
    }

    /// <summary>
    /// Refreshes the WIF session JWT if it is missing or expiring soon, or always when
    /// <paramref name="force"/> is set (the server's <c>auth_expiring</c>, five minutes
    /// ahead of expiry, which the 60 s window alone would ignore). Safe to call
    /// concurrently - refreshes are serialised behind a semaphore so only one exchange
    /// runs at a time.
    /// </summary>
    /// <remarks>
    /// A lockdown, a switched-off environment and a deleted tenant propagate as
    /// themselves even with an API key fallback: they apply to the service, not to the
    /// credential. The caller's own cancellation propagates as cancellation.
    /// </remarks>
    private async Task EnsureSessionFreshAsync(CancellationToken cancellationToken, bool force = false)
    {
        if (_sessionSource is null) return;

        var current = _session;
        if (!force && current is not null && !current.ExpiringSoon(_time.GetUtcNow(), SessionRefreshWindow))
            return;

        await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = _session;
            if (!force && current is not null && !current.ExpiringSoon(_time.GetUtcNow(), SessionRefreshWindow))
                return;

            try
            {
                _session = await _sessionSource(cancellationToken).ConfigureAwait(false);
                // Never a snapshot rewrite: that would race a sync applying under _syncLock.
                if (!string.IsNullOrEmpty(_session.ServiceKind)) _kind = _session.ServiceKind;
                Log.WifSessionRefreshed(_wifLog, _session.WifProvider, _session.ServiceKind);
                CountSessionRefresh("ok");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (NexusServiceLockedException ex)
            {
                RefreshFailed(ex);
                Interlocked.Exchange(ref _serviceLocked, 1);
                throw;
            }
            catch (NexusEnvironmentDisabledException ex)
            {
                RefreshFailed(ex);
                Interlocked.Exchange(
                    ref _environmentDisabledUntilTicks,
                    (_time.GetUtcNow() + Jittered(BillingRetryInterval)).UtcTicks);
                throw;
            }
            catch (NexusTenantDeletedException ex)
            {
                RefreshFailed(ex);
                Halt(NexusHaltReason.TenantDeleted);
                throw;
            }
            catch (Exception ex)
            {
                RefreshFailed(ex);
                // Safe to carry: every message it can interpolate is SDK-authored.
                if (string.IsNullOrEmpty(_apiKey))
                    throw new NexusSessionExpiredException(
                        $"WIF session token expired and refresh failed: {ex.Message}", ex);
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private void RefreshFailed(Exception ex)
    {
        Log.WifSessionRefreshFailed(_wifLog, ex);
        CountSessionRefresh("failed");
    }

    private void CountSessionRefresh(string outcome)
        => NexusDiagnostics.SessionRefreshes.Add(1,
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("wif.provider", _wifProvider));

    /// <summary>
    /// The server's <c>auth_expiring</c>: renew now, at most once per minute, then move
    /// the stream onto the new session. A lockdown or deleted tenant closes the stream.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "A refresh on a discarded Task, for the same reason as EnsureFresh.")]
    private void TriggerSessionRefresh()
    {
        if (_sessionSource is null) return;

        var now = _time.GetUtcNow().UtcTicks;
        var last = Interlocked.Read(ref _lastForcedRefreshTicks);
        if (last != 0 && now - last < ForcedRefreshMinInterval.Ticks) return;
        if (Interlocked.CompareExchange(ref _lastForcedRefreshTicks, now, last) != last) return;

        RunBackground(async cancellationToken =>
        {
            try
            {
                await EnsureSessionFreshAsync(cancellationToken, force: true).ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is NexusServiceLockedException or NexusTenantDeletedException)
            {
                // The stream loop sees the state on its next turn; close the open connection now.
                Log.WifPreemptiveRefreshFailed(_wifLog, ex);
            }
            catch (Exception ex)
            {
                Log.WifPreemptiveRefreshFailed(_wifLog, ex);
                return;
            }
            RenewStream();
        });
    }

    // 0 = idle, 1 = a stream-triggered sync is running, 2 = running with one more queued.
    private int _streamSyncState;

    /// <summary>
    /// Coalesces stream events into syncs: at most one in flight and one queued, so a
    /// burst of N events costs two requests rather than N, and the last event is still
    /// followed by a full sync. The stream keeps reading while it runs.
    /// </summary>
    private void RequestStreamSync()
    {
        while (true)
        {
            var state = Volatile.Read(ref _streamSyncState);
            if (state == 2) return;
            if (Interlocked.CompareExchange(ref _streamSyncState, state + 1, state) != state) continue;
            if (state == 0 && !RunBackground(StreamSyncLoopAsync))
                Interlocked.Exchange(ref _streamSyncState, 0);
            return;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "A sync triggered by a stream event may fail for the same reasons any sync does, and must not stop the stream.")]
    private async Task StreamSyncLoopAsync(CancellationToken cancellationToken)
    {
        var drained = false;
        try
        {
            while (true)
            {
                // A hold learned by the previous sync (quarantine, rate limit, lockdown, halt,
                // billing) applies to the queued follow-up too; the hold's own retry resyncs.
                if (RefreshHeldOff()) return;
                try
                {
                    await SyncAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Close the open stream so its loop applies the lockdown or halt now.
                    if (ex is NexusServiceLockedException || HaltReasonOf(ex) is not null) RenewStream();
                    Log.SseTriggeredSyncFailed(_streamLog, ex);
                }
                // 1 -> 0 ends the loop; 2 -> 1 runs the one queued follow-up.
                if (Interlocked.Decrement(ref _streamSyncState) == 0)
                {
                    drained = true;
                    return;
                }
            }
        }
        finally
        {
            // Any other exit (a hold, cancellation, a throwing log sink) must not wedge the state.
            if (!drained) Interlocked.Exchange(ref _streamSyncState, 0);
        }
    }

    private void RenewStream()
    {
        try
        {
            _streamRenew?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // That connection already ended; the next one uses the current session.
        }
    }

    /// <summary>
    /// Guards the token-exchange <c>expires_in</c>. A missing/zero/negative
    /// value would set the session expiry to "now", turning every subsequent
    /// request into a token exchange (refresh storm); it is replaced with the
    /// backend's documented default. Absurdly large values are clamped so a
    /// bad response cannot pin a stale session for days.
    /// </summary>
    internal static int NormalizeExpiresIn(int expiresIn)
    {
        const int defaultSeconds = 3600;
        const int maxSeconds = 24 * 60 * 60;
        if (expiresIn <= 0) return defaultSeconds;
        return expiresIn > maxSeconds ? maxSeconds : expiresIn;
    }

    /// <summary>
    /// Test hook - forces the WIF session into a chosen state so that
    /// expiry/refresh paths can be exercised without waiting for wall-clock
    /// expiry. Never called by production code.
    /// </summary>
    internal void OverrideSessionForTests(string token, DateTimeOffset expires)
    {
        _session = new Session
        {
            Token       = token,
            Expires     = expires,
            ServiceKind = string.Empty,
            WifProvider = _wifProvider,
        };
    }

    /// <summary>The key type the prefix implies. No key at all is <see cref="KeyType.None"/>.</summary>
    private static KeyType DetectKeyType(string? apiKey) => apiKey switch
    {
        null or "" => KeyType.None,
        _ when apiKey.StartsWith("wxp_", StringComparison.Ordinal) => KeyType.Public,
        _ => KeyType.Secret,
    };

    private static bool IsFileSecret(SecretEntry entry) =>
        string.Equals(entry.Type, SecretTypeFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Writes every <c>file</c>-type secret in <paramref name="secrets"/> to a
    /// temp file under <see cref="Path.GetTempPath"/>, named
    /// <c>nexus-&lt;keyhash&gt;-&lt;valuehash&gt;</c> where both components are
    /// the first 16 hex characters of SHA-256(<paramref name="secrets"/> key name)
    /// and SHA-256(value) respectively. The key name is never embedded in the path.
    ///
    /// Re-writes are skipped when the hash already matches the tracked path
    /// (i.e. the secret value has not changed). When the value changes the
    /// previously written file is deleted. <c>file</c>-type secrets that have
    /// disappeared from the latest snapshot are also removed from disk.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "One secret's file failing to write must not fail the sync that carried the other secrets.")]
    private void MaterialiseFileSecrets(IReadOnlyDictionary<string, SecretEntry> secrets)
    {
        lock (_secretFileLock)
        {
            // CleanupAllSecretFiles runs under this lock after the flag is set.
            if (Volatile.Read(ref _disposed) != 0) return;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, entry) in secrets)
            {
                if (!IsFileSecret(entry)) continue;
                seen.Add(key);

                var hash = ComputeFileHash(entry.Value);
                var keyHash = ComputeFileHash(key);
                var newPath = Path.Combine(EnsureSecretDirectory(), $"nexus-{keyHash}-{hash}");

                _secretFilePaths.TryGetValue(key, out var existingPath);
                var samePath = string.Equals(existingPath, newPath, StringComparison.Ordinal);
                if (samePath && File.Exists(existingPath))
                    continue; // value unchanged - leave existing file in place.

                // New file first: a failed write must leave the previous value readable.
                try
                {
                    WriteSecretFile(newPath, entry.Value);
                    _secretFilePaths[key] = newPath;
                    if (existingPath is not null && !samePath) TryDeleteFile(existingPath);
                }
                catch (Exception ex)
                {
                    Log.FileSecretWriteFailed(_log, keyHash, newPath, ex);
                }
            }

            var stale = _secretFilePaths.Keys.Where(k => !seen.Contains(k)).ToList();
            foreach (var key in stale)
            {
                if (_secretFilePaths.TryGetValue(key, out var path))
                    TryDeleteFile(path);
                _secretFilePaths.Remove(key);
            }
        }
    }

    // Caller holds _secretFileLock. The mode is set by the creating call, not by a
    // chmod after it, which would leave a window.
    private string EnsureSecretDirectory()
    {
        if (_secretDir is not null)
        {
            if (Directory.Exists(_secretDir)) return _secretDir;
            // Pruned under us (a temp cleaner): start a fresh private directory.
            SecretDirectoryCleanup.Deregister(_secretDir);
            _secretDir = null;
        }

        var name = "nexus-secrets-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var dir = Path.Combine(Path.GetTempPath(), name);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(dir);
        else
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        _secretDir = dir;
        _secretDirectoriesCreated++;
        SecretDirectoryCleanup.Register(dir);
        return dir;
    }

    // Guarded by _secretFileLock; lets a test assert on this client alone, not on a shared temp folder.
    private int _secretDirectoriesCreated;

    internal int SecretDirectoriesCreatedForTests
    {
        get { lock (_secretFileLock) return _secretDirectoriesCreated; }
    }

    internal string? SecretDirectoryForTests
    {
        get { lock (_secretFileLock) return _secretDir; }
    }

    /// <summary>
    /// Writes a file-type secret to disk, readable by the owning user only.
    /// </summary>
    /// <remarks>
    /// Exclusive creation with the mode as a creation attribute, because .NET
    /// applies <c>UnixCreateMode</c> only when the call creates the file: a
    /// create-or-truncate would write through a pre-existing file at that file's
    /// own mode, or through a planted symlink, and .NET has no
    /// <c>O_NOFOLLOW</c> equivalent. The unconditional <c>Delete</c> removes a
    /// symlink itself rather than following it and is quiet when nothing is
    /// there, so a regular file, a live link and a dangling link all end up as a
    /// fresh <c>0600</c> file. Windows has no equivalent mode and inherits the
    /// directory ACL.
    /// </remarks>
    internal static void WriteSecretFile(string path, string content)
    {
        File.Delete(path);

        var options = new FileStreamOptions
        {
            Mode   = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share  = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    /// <summary>
    /// Returns the first 16 hex chars of the SHA-256 digest of
    /// <paramref name="value"/>. Used as the suffix in the temp-file name so
    /// the path changes whenever the secret value changes.
    /// </summary>
    private static string ComputeFileHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        // Invariant: the digest appears in a file name and is compared byte for byte.
        var sb = new StringBuilder(16);
        for (int i = 0; i < 8; i++)
            sb.Append(bytes[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "Best-effort cleanup of a temporary file; there is nothing a caller could do with the failure.")]
    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.TempSecretDeleteFailed(_log, path, ex);
        }
    }

    private void CleanupAllSecretFiles()
    {
        lock (_secretFileLock)
        {
            foreach (var path in _secretFilePaths.Values)
                TryDeleteFile(path);
            _secretFilePaths.Clear();

            if (_secretDir is null) return;
            if (!SecretDirectoryCleanup.DeleteRegistered(_secretDir))
                Log.TempSecretDirDeleteFailed(_log, _secretDir);
            _secretDir = null;
        }
    }

    /// <summary>
    /// Starts the SSE live-update stream in the background.
    ///
    /// The stream triggers a full sync on every received event and reconnects
    /// automatically with exponential backoff after transport errors.
    /// After 3 consecutive transport errors it falls back to TTL-based polling: while
    /// the stream is down the client syncs once per TTL on its own, so values read
    /// through <c>IConfiguration</c> or bound options keep refreshing.
    ///
    /// Call once after <see cref="CreateAsync(NexusConfig, CancellationToken)"/> - typically from an
    /// <c>IHostedService.StartAsync</c> implementation. Calling more than once is a no-op.
    /// The stream is cancelled automatically when the client is disposed.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The client has been disposed.</exception>
    public void ConnectStream()
    {
        ThrowIfDisposed();
        if (Interlocked.CompareExchange(ref _streamStarted, 1, 0) != 0) return; // already connected
        if (RunBackground(RunStreamGuardedAsync)) return;

        Interlocked.Exchange(ref _streamStarted, 0);
        ThrowIfDisposed();
    }

    /// <summary>
    /// Syncs once per TTL without a stream, for a host that reads only through
    /// <c>IConfiguration</c> or bound options. Idempotent; stopped by disposal.
    /// </summary>
    internal void StartTtlRefresh()
    {
        if (Interlocked.CompareExchange(ref _refreshStarted, 1, 0) != 0) return;
        if (!RunBackground(RunTtlRefreshAsync)) Interlocked.Exchange(ref _refreshStarted, 0);
    }

    private async Task RunTtlRefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_ttl, _time, cancellationToken).ConfigureAwait(false);
                EnsureFresh();
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal.
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "This method exists only to catch what would otherwise be an unobserved Task exception from the stream loop, and log it.")]
    private async Task RunStreamGuardedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Disposal or an explicit stop. Not a fault, and nothing to report.
        }
        catch (Exception ex)
        {
            Log.StreamLoopFaulted(_streamLog, ex);
        }
        finally
        {
            // A loop that ended on its own (lockdown) may be started again.
            if (!cancellationToken.IsCancellationRequested)
                Interlocked.Exchange(ref _streamStarted, 0);
        }
    }

    /// <summary>
    /// The reconnect loop. Every arm ends the same way - decide how long to wait,
    /// then wait - so the wait itself is one statement at the bottom rather than a
    /// try/catch repeated in each arm.
    /// </summary>
    private async Task RunStreamAsync(CancellationToken cancellationToken)
    {
        _streamFailures = 0;
        _streamBackoffIndex = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            // A lockdown learned elsewhere (a refresh, a write) stops the stream as one on it would.
            if (_serviceLocked == 1)
            {
                _observers.Fallback(FallbackReason.ServiceLocked);
                Log.SseServiceLocked(_streamLog);
                return;
            }
            // A halt from a sync or a token exchange holds the stream as one on it would.
            if (HaltRemaining() is { } held)
            {
                _observers.Fallback(FallbackReason.Halted);
                Log.SseHalted(_streamLog, HaltReason ?? NexusHaltReason.Unauthorized, held);
                if (!await DelayOrStopAsync(held, cancellationToken).ConfigureAwait(false)) return;
                continue;
            }
            var wait = await RunStreamIterationAsync(cancellationToken).ConfigureAwait(false);
            if (wait is null) return;
            if (!await DelayOrStopAsync(wait.Value, cancellationToken).ConfigureAwait(false)) return;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "Any transport failure has to become a reconnect rather than an escape; that is what the loop is for.")]
    private async Task<TimeSpan?> RunStreamIterationAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await ConnectAndReadStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                _observers.Disconnected(null);
                return null; // cancelled, or a normal shutdown
            }

            _observers.Disconnected(null);
            _observers.Fallback(FallbackReason.RateLimited);
            var wait = NextPollingDelay();
            Log.SseThrottledNoRetryAfter(_streamLog, wait);
            return wait;
        }
        catch (OperationCanceledException)
        {
            _observers.Disconnected(null);
            return null;
        }
        catch (StreamQuarantinedException sq)
        {
            // Not a transport failure, so the counter stays where it is.
            _observers.Disconnected(null);
            return sq.Delay;
        }
        catch (StreamRenewedException)
        {
            // Not a failure: reconnect at once with the renewed session.
            _observers.Disconnected(null);
            return TimeSpan.Zero;
        }
        catch (StreamRateLimitedException rl)
        {
            // A cooperative throttle, not a transport error - same for the counter.
            _observers.Disconnected(null);
            return rl.RetryAfter;
        }
        catch (NexusEnvironmentDisabledException ex)
        {
            // Retrying cannot succeed until someone switches the environment on.
            _observers.Disconnected(ex);
            _observers.Fallback(FallbackReason.EnvironmentDisabled);
            var wait = NextPollingDelay();
            Log.SseEnvironmentDisabled(_streamLog, wait);
            return wait;
        }
        catch (NexusException ex) when (HaltReasonOf(ex) is { } reason)
        {
            // Retrying at transport pace would trip the server's brute-force guard.
            Halt(reason);
            _observers.Disconnected(ex);
            _observers.Fallback(FallbackReason.Halted);
            Log.SseHalted(_streamLog, reason, HaltRetryInterval);
            return HaltRetryInterval;
        }
        catch (NexusServiceLockedException ex)
        {
            // Emergency lockdown: stop reconnecting completely.
            _observers.Disconnected(ex);
            _observers.Fallback(FallbackReason.ServiceLocked);
            Log.SseServiceLocked(_streamLog);
            return null;
        }
        catch (Exception ex)
        {
            _observers.Disconnected(ex);
            return AfterTransportError(ex);
        }
    }

    /// <summary>
    /// Counts a transport failure and answers how long to wait: the backoff ladder
    /// until the error budget runs out, then the polling schedule, which is what
    /// "fell back to polling" means.
    /// </summary>
    internal TimeSpan AfterTransportError(Exception ex)
    {
        _streamFailures++;
        Log.SseTransportError(_streamLog, _streamFailures, MaxStreamErrors, ex);

        if (_streamFailures >= MaxStreamErrors)
        {
            Log.SseFallbackToPolling(_streamLog, MaxStreamErrors);
            _observers.Fallback(FallbackReason.MaxErrors);
            _streamFailures = 0;
            _streamBackoffIndex = 0; // the attempt after the cooldown starts the ladder over
            var delay = NextPollingDelay();
            Log.SseReconnectScheduled(_streamLog, delay);
            return delay;
        }

        _observers.ReconnectAttempt(_streamFailures);
        return TimeSpan.FromSeconds(BackoffSeconds[Math.Min(_streamBackoffIndex++, BackoffSeconds.Length - 1)]);
    }

    /// <summary>The next slot on the polling schedule, advancing the attempt counter.</summary>
    private TimeSpan NextPollingDelay()
    {
        var delay = PollingScheduleAt(ResolvePollingSchedule(), _pollingAttempts);
        _pollingAttempts++;
        return delay;
    }

    /// <summary>
    /// Waits before the next connect attempt, syncing once per TTL while it waits.
    /// False means the wait was cancelled, which is the loop's only exit from a delay.
    /// </summary>
    /// <remarks>
    /// The wait runs on the configured <see cref="TimeProvider"/> rather than on the
    /// system timer. On the default provider that is the same wait; with a test
    /// double it is what makes the reconnect schedule assertable without the suite
    /// sleeping through it.
    /// </remarks>
    private async Task<bool> DelayOrStopAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var until = _time.GetUtcNow() + Jittered(delay);
        try
        {
            while (true)
            {
                var remaining = until - _time.GetUtcNow();
                if (remaining <= _ttl)
                {
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, _time, cancellationToken).ConfigureAwait(false);
                    return true;
                }
                await Task.Delay(_ttl, _time, cancellationToken).ConfigureAwait(false);
                EnsureFresh();
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3871:Exception types should be public",
        Justification = "A control-flow signal between two methods of this class. Making it public " +
                        "would put an internal handoff into the SDK's API surface, where a consumer " +
                        "could catch a type that is not part of any contract.")]
    private sealed class SyncQuarantinedException : Exception
    {
        public string Reason    { get; }
        public DateTimeOffset ExpiresAt { get; }
        public SyncQuarantinedException(string reason, DateTimeOffset expiresAt)
            : base($"quarantined until {expiresAt:O}")
        {
            Reason    = reason;
            ExpiresAt = expiresAt;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3871:Exception types should be public",
        Justification = "A control-flow signal between two methods of this class.")]
    private sealed class StreamRenewedException() : Exception("stream closed to move onto a renewed session");

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3871:Exception types should be public",
        Justification = "A control-flow signal between two methods of this class.")]
    private sealed class StreamRateLimitedException : Exception
    {
        public TimeSpan RetryAfter { get; }
        public StreamRateLimitedException(TimeSpan retryAfter) : base($"stream rate-limited; retry after {retryAfter}")
        {
            RetryAfter = retryAfter;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3871:Exception types should be public",
        Justification = "A control-flow signal between two methods of this class.")]
    private sealed class StreamQuarantinedException : Exception
    {
        public string Reason       { get; }
        public DateTimeOffset ExpiresAt { get; }
        public TimeSpan Delay      { get; }
        public StreamQuarantinedException(string reason, DateTimeOffset expiresAt, TimeSpan delay)
            : base($"stream quarantined until {expiresAt:O}")
        {
            Reason    = reason;
            ExpiresAt = expiresAt;
            Delay     = delay;
        }
    }

    /// <summary>
    /// Spreads a scheduled wait by up to <see cref="MaxJitterFraction"/>.
    /// </summary>
    /// <remarks>
    /// Every delay in the SDK was a fixed number, so a fleet restarted together - or
    /// reconnecting after one shared outage - retried in lockstep and arrived as a
    /// synchronised burst against the service that had just come back. Jitter only
    /// ever lengthens the wait, so a server-directed Retry-After is still honoured,
    /// and it is applied here rather than inside the schedule so the schedule stays
    /// the exact, assertable contract a consumer configures.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA5394:Do not use insecure randomness",
        Justification = "Spreading a retry delay is not a security decision - the value is not a " +
                        "secret, is not used to derive one, and predicting it gains an attacker " +
                        "nothing. A cryptographic generator here would cost entropy for no benefit.")]
    internal static TimeSpan Jittered(TimeSpan delay)
        => delay <= TimeSpan.Zero
            ? delay
            : delay + delay * (MaxJitterFraction * Random.Shared.NextDouble());

    private static TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? header, TimeProvider time)
    {
        if (header is null) return null;
        TimeSpan? raw = header.Delta;
        if (!raw.HasValue && header.Date.HasValue)
        {
            raw = header.Date.Value - time.GetUtcNow();
        }
        if (!raw.HasValue || raw.Value <= TimeSpan.Zero) return null;
        var d = raw.Value;
        if (d < TimeSpan.FromSeconds(5)) d = TimeSpan.FromSeconds(5);
        if (d > TimeSpan.FromMinutes(5)) d = TimeSpan.FromMinutes(5);
        return d;
    }

    /// <summary>
    /// Connects the SSE stream and reads it until it ends, under two deadlines:
    /// one on the connect-to-headers phase, then an idle deadline re-armed by
    /// every line read.
    /// </summary>
    /// <remarks>
    /// A deadline firing must surface as a transport error, not as cancellation:
    /// the reconnect loop treats <see cref="OperationCanceledException"/> as a
    /// clean shutdown and returns, which would reproduce the very defect these
    /// deadlines exist to fix - a stream silently gone with no reconnect.
    /// </remarks>
    /// <returns>
    /// True when the caller should reconnect on the polling schedule - a 429 that
    /// named no Retry-After. False is a clean end. Returned rather than left in a
    /// field: the answer belongs to one call, and a field would outlive it.
    /// </returns>
    private async Task<bool> ConnectAndReadStreamAsync(CancellationToken cancellationToken)
    {
        using var renew = new CancellationTokenSource();
        _streamRenew = renew;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, renew.Token);
        deadline.CancelAfter(_streamConnectTimeout);
        try
        {
            return await ConnectAndReadStreamCoreAsync(deadline, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && renew.IsCancellationRequested)
        {
            throw new StreamRenewedException();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Log.SseDeadlineElapsed(_streamLog);
            throw new TimeoutException("nexus: the SSE stream produced nothing within its deadline");
        }
        finally
        {
            Interlocked.CompareExchange(ref _streamRenew, null, renew);
            _streamConnected = false;
        }
    }

    private async Task<bool> ConnectAndReadStreamCoreAsync(
        CancellationTokenSource deadline,
        CancellationToken cancellationToken)
    {
        await EnsureSessionFreshAsync(cancellationToken).ConfigureAwait(false);

        using var request = CreateNexusRequest(HttpMethod.Get, _streamUrl);
        ApplyAuth(request, _apiKey, _session, _sessionSource is not null, _time);
        request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        request.Headers.Host = _host;

        // ConnectTimeout on the handler covers DNS, TCP and TLS only; a server
        // that accepts the connection and sends nothing is bounded here.
        using var lease = _streamClients.Rent();
        using var response = await lease.Client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            deadline.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            // Bounded like every other body: a 429 from a misbehaving proxy is the
            // response most likely to carry an HTML page.
            var body429 = await BoundedContentReader.ReadBoundedStringAsync(
                response.Content, BoundedContentReader.MaxMetadataBytes, deadline.Token).ConfigureAwait(false);
            var q = TryParseQuarantine(body429);
            if (q.HasValue)
            {
                _observers.Quarantined(q.Value.Reason, q.Value.ExpiresAt);
                // Clamped like a sync quarantine, and recorded so the TTL refresh holds too.
                var until = ClampQuarantine(q.Value.ExpiresAt, _time);
                Interlocked.Exchange(ref _quarantineUntilTicks, until.UtcTicks);
                var delay = until - _time.GetUtcNow();
                Log.SseQuarantined(_streamLog, q.Value.ExpiresAt, q.Value.Reason, delay);
                throw new StreamQuarantinedException(q.Value.Reason, q.Value.ExpiresAt, delay);
            }

            var retryAfter = ParseRetryAfter(response.Headers.RetryAfter, _time);
            if (retryAfter is null)
            {
                Log.SseThrottledNoHeader(_streamLog);
                return true;
            }
            _observers.Fallback(FallbackReason.RateLimited);
            Log.SseHonouringRetryAfter(_streamLog, retryAfter.Value);
            throw new StreamRateLimitedException(retryAfter.Value);
        }

        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                break;
            case HttpStatusCode.Unauthorized:
                throw new NexusUnauthorizedException();
            case HttpStatusCode.NotFound:
                throw new NexusNotFoundException();
            default:
                throw await ApiFailureAsync(response, "Unexpected stream status", deadline.Token).ConfigureAwait(false);
        }

        Log.SseConnected(_streamLog);
        _pollingAttempts = 0;
        _streamFailures = 0;
        _streamBackoffIndex = 0;
        _streamConnected = true;
        _observers.Connected();

        deadline.CancelAfter(_streamIdleTimeout);

        using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        // The cap is enforced while the characters arrive; StreamReader.ReadLineAsync
        // would have buffered the whole line before any check could see its length.
        var lines = new SseLineReader(reader, SseMaxLineLengthBytes);

        string currentEvent = string.Empty;

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await lines.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (NexusApiException)
            {
                Log.SseLineTooLong(_streamLog, SseMaxLineLengthBytes);
                throw;
            }
            if (line is null) break; // stream closed by server - reconnect cleanly

            // Every line counts as liveness, keepalives included. Processing may
            // trigger a sync, so re-arm after it rather than before.
            currentEvent = ProcessSseLine(line, currentEvent);
            deadline.CancelAfter(_streamIdleTimeout);
        }

        throw new IOException("SSE stream closed by server");
    }

    private string ProcessSseLine(string line, string currentEvent)
    {
        if (line.Length == 0)
        {
            if (currentEvent == AuthExpiringEvent)
            {
                Log.SseAuthExpiring(_streamLog);
                TriggerSessionRefresh();
            }
            else if (SseEventTypes.Contains(currentEvent))
            {
                _observers.Event(currentEvent);
                Log.SseTriggeringSync(_streamLog, currentEvent);
                RequestStreamSync();
            }
            return string.Empty;
        }

        if (line.StartsWith(':')) return currentEvent; // keepalive

        if (line.StartsWith("event:", StringComparison.Ordinal))
            return line[6..].Trim();

        // id:, data:, retry: intentionally ignored - every event triggers a full sync
        return currentEvent;
    }

    // ── Lifetime ─────────────────────────────────────────────────────────────

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Counts a public request for the drain; throws once the client is disposed.</summary>
    private OperationScope EnterOperation()
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _activeOperations++;
        }
        return new OperationScope(this);
    }

    private void ExitOperation()
    {
        bool drained;
        lock (_lifetimeGate)
        {
            drained = --_activeOperations == 0 && _disposed != 0;
        }
        if (drained) DisposeShared();
    }

    private readonly struct OperationScope(NexusClient owner) : IDisposable
    {
        public void Dispose() => owner.ExitOperation();
    }

    /// <summary>
    /// Starts tracked background work on the client's lifetime token. False, and
    /// nothing started, once the client is disposed.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "The work runs on a discarded Task: a failure is logged once and never escapes as an unobserved task exception.")]
    private bool RunBackground(Func<CancellationToken, Task> work)
    {
        CancellationToken token;
        lock (_lifetimeGate)
        {
            if (_disposed != 0) return false;
            _activeOperations++;
            token = _lifetime.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await work(token).ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested) { /* disposal */ }
            catch (Exception ex)
            {
                // Never an unobserved task exception; the log sink may itself be what threw.
                try { Log.BackgroundWorkFailed(_log, ex); }
                catch (Exception) { /* nothing left to report to */ }
            }
            finally
            {
                ExitOperation();
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>Releases what tracked work may still touch; runs once, after the drain.</summary>
    private void DisposeShared()
    {
        if (Interlocked.Exchange(ref _sharedDisposed, 1) != 0) return;

        _sessionLock.Dispose();
        _syncLock.Dispose();
        _lifetime.Dispose();
        _drained.TrySetResult();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Idempotent and thread-safe. Cancels every background sync, session refresh and
    /// the stream, and removes the secret directory; work already past its last
    /// cancellation point finishes without writing anything. Locks and token sources
    /// those tasks hold are released when the last one ends (see <see cref="DisposeAsync"/>).
    /// </remarks>
    public void Dispose()
    {
        lock (_lifetimeGate)
        {
            if (_disposed != 0) return;
            Volatile.Write(ref _disposed, 1);
            // Held while cancelling, so a task completing inline cannot reach zero
            // and dispose the token source that is still being cancelled.
            _activeOperations++;
        }

        try
        {
            _lifetime.Cancel();
            CleanupAllSecretFiles();
            // HttpClient.Dispose aborts its pending requests and is safe under them.
            _syncClients.Dispose();
            _streamClients.Dispose();
        }
        finally
        {
            ExitOperation();
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <see cref="Dispose"/>, then waits up to five seconds for the background work it
    /// cancelled to end. Work that outlives the wait is logged, and releases the
    /// shared primitives itself when it ends.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        try
        {
            // Not the lifetime token: Dispose has already cancelled it.
            await _drained.Task.WaitAsync(DisposeDrainTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log.BackgroundWorkOutlivedDispose(_log, DisposeDrainTimeout);
        }
    }
}
