using System.Text;

namespace Westyx.Nexus;

/// <summary>
/// Internal - reads an <see cref="HttpContent"/> body with a hard byte cap.
/// A rogue or spoofed endpoint (metadata responder, misbehaving exchange)
/// must not be able to stream an unbounded body into SDK memory.
/// </summary>
internal static class BoundedContentReader
{
    /// <summary>Cap for metadata / IMDS responses - identity tokens are small.</summary>
    public const int MaxMetadataBytes = 64 * 1024;

    /// <summary>Cap for token-exchange and sync responses.</summary>
    public const int MaxApiBytes = 1024 * 1024;

    /// <summary>
    /// Reads the full body, throwing <see cref="InvalidOperationException"/>
    /// as soon as it exceeds <paramref name="maxBytes"/>.
    /// </summary>
    public static async Task<byte[]> ReadBoundedAsync(
        HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        // Two locals: ConfigureAwait on an IAsyncDisposable returns a wrapper that is
        // not the stream, so the stream has to stay reachable to read from.
        await using var streamDisposal = stream.ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidOperationException($"Response body exceeded the {maxBytes}-byte limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// The <c>error</c> code of a failed response, or <c>null</c> when the body is absent,
    /// not JSON, carries no string <c>error</c>, or exceeds <see cref="MaxMetadataBytes"/>.
    /// </summary>
    public static async Task<string?> ReadErrorCodeAsync(HttpContent content, CancellationToken cancellationToken)
    {
        byte[] body;
        try
        {
            body = await ReadBoundedAsync(content, MaxMetadataBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        if (body.Length == 0) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == System.Text.Json.JsonValueKind.String
                ? error.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>UTF-8 string variant of <see cref="ReadBoundedAsync"/>.</summary>
    public static async Task<string> ReadBoundedStringAsync(
        HttpContent content, int maxBytes, CancellationToken cancellationToken)
        => Encoding.UTF8.GetString(
            await ReadBoundedAsync(content, maxBytes, cancellationToken).ConfigureAwait(false));
}
