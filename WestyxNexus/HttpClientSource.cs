namespace Westyx.Nexus;

/// <summary>
/// Where one class of request gets its <see cref="HttpClient"/>: a long-lived client
/// (owned by the SDK or by the consumer), or a fresh <c>IHttpClientFactory</c> client per
/// request, which is what keeps the factory's handler rotation and per-name
/// configuration effective for a singleton.
/// </summary>
internal sealed class HttpClientSource : IDisposable
{
    private readonly HttpClient? _shared;
    private readonly Func<HttpClient>? _factory;
    private readonly bool _ownsShared;
    private int _disposed;

    private HttpClientSource(HttpClient? shared, Func<HttpClient>? factory, bool ownsShared)
    {
        _shared = shared;
        _factory = factory;
        _ownsShared = ownsShared;
    }

    internal static HttpClientSource Shared(HttpClient client, bool owns) => new(client, null, owns);

    internal static HttpClientSource PerRequest(Func<HttpClient> factory) => new(null, factory, ownsShared: false);

    /// <summary>
    /// A client for one request or one stream attempt. Disposing a factory client
    /// leaves its pooled handler alone, so the lease may dispose it.
    /// </summary>
    internal Lease Rent() => _factory is { } factory ? new Lease(factory(), dispose: true) : new Lease(_shared!, dispose: false);

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Disposes the long-lived client only when the SDK created it.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_ownsShared) _shared!.Dispose();
    }

    internal readonly struct Lease(HttpClient client, bool dispose) : IDisposable
    {
        internal HttpClient Client => client;

        public void Dispose()
        {
            if (dispose) client.Dispose();
        }
    }
}
