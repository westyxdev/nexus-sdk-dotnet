using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WestyxNexus.Tests;

/// <summary>
/// A raw socket server, because these shapes cannot be expressed through
/// WireMock: headers followed by silence, and a connection accepted with no
/// response at all.
/// </summary>
internal abstract class RawStreamServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private int _syncRequests;
    protected int Port { get; }

    internal int SyncRequests => Volatile.Read(ref _syncRequests);

    protected RawStreamServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    // The SDK derives every URL from the sync URL, so this server answers
    // /v1/sync inline as well as /v1/stream.
    internal string BaseUrl => $"http://127.0.0.1:{Port}";

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "The harness listener stops on any failure, including the disposal that ends the test.")]
    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buffer = new byte[4096];
            var read = await stream.ReadAsync(buffer, _cts.Token);
            var request = Encoding.ASCII.GetString(buffer, 0, read);

            if (await TryServeOtherAsync(request, stream, _cts.Token)) return;
            if (request.Contains("/v1/sync", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _syncRequests);
                await WriteSyncAsync(stream);
                return;
            }
            await ServeStreamAsync(request, stream, _cts.Token);
        }
    }

    private static async Task WriteSyncAsync(NetworkStream stream)
    {
        const string body = """{"synced_at":"2026-08-05T10:00:00Z","key_type":"sk","kind":"backend"}""";
        var response =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n" + body;
        var bytes = Encoding.ASCII.GetBytes(response);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    /// <summary>A path the base does not know (a token exchange); true when it answered.</summary>
    protected virtual Task<bool> TryServeOtherAsync(string request, NetworkStream stream, CancellationToken token)
        => Task.FromResult(false);

    protected static async Task WriteJsonAsync(NetworkStream stream, string body, CancellationToken token)
    {
        var response =
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n" + body;
        await stream.WriteAsync(Encoding.UTF8.GetBytes(response), token);
        await stream.FlushAsync(token);
    }

    protected static Task WriteStreamHeadersAsync(NetworkStream stream, CancellationToken token)
        => stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: keep-alive\r\n\r\n"), token).AsTask();

    protected abstract Task ServeStreamAsync(string request, NetworkStream stream, CancellationToken token);

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }
}

internal sealed class KeepaliveServer(TimeSpan interval) : RawStreamServer
{
    protected override async Task ServeStreamAsync(string request, NetworkStream stream, CancellationToken token)
    {
        var headers = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: keep-alive\r\n\r\n");
        await stream.WriteAsync(headers, token);
        await stream.FlushAsync(token);

        var ping = Encoding.ASCII.GetBytes(": ping\n\n");
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(interval, token);
            await stream.WriteAsync(ping, token);
            await stream.FlushAsync(token);
        }
    }
}

internal sealed class BlackholeServer : RawStreamServer
{
    protected override Task ServeStreamAsync(string request, NetworkStream stream, CancellationToken token) =>
        Task.Delay(Timeout.InfiniteTimeSpan, token);
}

internal sealed class SilentStreamServer : RawStreamServer
{
    protected override async Task ServeStreamAsync(string request, NetworkStream stream, CancellationToken token)
    {
        var headers = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: keep-alive\r\n\r\n");
        await stream.WriteAsync(headers, token);
        await stream.FlushAsync(token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
}

/// <summary>
/// A WIF backend whose stream stays open: the first connection announces
/// <c>auth_expiring</c> and then idles, so only a renewal can move the client
/// onto a new connection. Records each stream request's bearer.
/// </summary>
internal sealed class AuthExpiringServer : RawStreamServer
{
    private int _exchanges;

    internal int Exchanges => Volatile.Read(ref _exchanges);

    internal System.Collections.Concurrent.ConcurrentQueue<string> StreamBearers { get; } = new();

    protected override async Task<bool> TryServeOtherAsync(string request, NetworkStream stream, CancellationToken token)
    {
        if (!request.Contains("/v1/auth/token-exchange", StringComparison.Ordinal)) return false;
        var n = Interlocked.Increment(ref _exchanges);
        await WriteJsonAsync(stream,
            $$"""{"session_token":"session-{{n}}","token_type":"Bearer","expires_in":3600,"service_kind":"backend"}""", token);
        return true;
    }

    protected override async Task ServeStreamAsync(string request, NetworkStream stream, CancellationToken token)
    {
        var bearer = request.Split("\r\n").FirstOrDefault(l => l.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) ?? "";
        StreamBearers.Enqueue(bearer);
        await WriteStreamHeadersAsync(stream, token);
        if (StreamBearers.Count == 1)
            await stream.WriteAsync(Encoding.ASCII.GetBytes("event: auth_expiring\ndata: {}\n\n"), token);
        await stream.FlushAsync(token);
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(": ping\n\n"), token);
            await stream.FlushAsync(token);
        }
    }
}

/// <summary>
/// Sends one burst of change events and then idles, with a slow <c>/v1/sync</c>, so a
/// client that syncs once per event is visibly different from one that coalesces.
/// </summary>
internal sealed class EventBurstServer(
    int events, TimeSpan syncDelay, Func<int, (int Status, string Body)?>? failSync = null) : RawStreamServer
{
    private int _syncs;
    private int _streams;

    internal int Syncs => Volatile.Read(ref _syncs);

    internal int Streams => Volatile.Read(ref _streams);

    protected override async Task<bool> TryServeOtherAsync(string request, NetworkStream stream, CancellationToken token)
    {
        if (!request.Contains("/v1/sync", StringComparison.Ordinal)) return false;
        var n = Interlocked.Increment(ref _syncs);
        await Task.Delay(syncDelay, token);
        if (failSync?.Invoke(n) is { } failure)
        {
            var response =
                $"HTTP/1.1 {failure.Status} Refused\r\nContent-Type: application/json\r\n" +
                $"Content-Length: {Encoding.UTF8.GetByteCount(failure.Body)}\r\nConnection: close\r\n\r\n" + failure.Body;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response), token);
            await stream.FlushAsync(token);
            return true;
        }
        await WriteJsonAsync(stream, """{"synced_at":"2026-11-25T08:00:00Z","key_type":"sk","service_kind":"backend"}""", token);
        return true;
    }

    protected override async Task ServeStreamAsync(string request, NetworkStream stream, CancellationToken token)
    {
        Interlocked.Increment(ref _streams);
        await WriteStreamHeadersAsync(stream, token);
        var burst = new StringBuilder();
        for (var i = 0; i < events; i++) burst.Append("event: config.updated\ndata: {}\n\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(burst.ToString()), token);
        await stream.FlushAsync(token);
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(": ping\n\n"), token);
            await stream.FlushAsync(token);
        }
    }
}
