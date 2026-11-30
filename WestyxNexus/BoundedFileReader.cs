using System.Text;

namespace Westyx.Nexus;

/// <summary>
/// Reads a credential file through one handle, up to a cap. The size check and the
/// read use the same open file, so a swap or growth between them is not a window, and
/// a FIFO or device at the path ends at the cap instead of reading forever.
/// </summary>
internal static class BoundedFileReader
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <exception cref="ArgumentException">The path is not fully qualified.</exception>
    /// <exception cref="InvalidOperationException">The file holds more than <paramref name="maxBytes"/>.</exception>
    internal static async Task<string> ReadTextAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        var stream = Open(path, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var _ = stream.ConfigureAwait(false);
        var buffer = new byte[maxBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length
               && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
            total += read;
        return Decode(buffer, total, maxBytes);
    }

    /// <exception cref="ArgumentException">The path is not fully qualified.</exception>
    /// <exception cref="InvalidOperationException">The file holds more than <paramref name="maxBytes"/>.</exception>
    internal static byte[] ReadBytes(string path, int maxBytes)
    {
        using var stream = Open(path, FileOptions.SequentialScan);
        var buffer = new byte[maxBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = stream.Read(buffer.AsSpan(total))) > 0)
            total += read;
        if (total > maxBytes)
            throw new InvalidOperationException($"the file exceeds the {maxBytes}-byte limit");
        return buffer.AsSpan(0, total).ToArray();
    }

    private static FileStream Open(string path, FileOptions options)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("the path must be fully qualified", nameof(path));

        // Rotating writers (kubelet, the AWS agent) may hold or replace the file; never block them.
        return new FileStream(Path.GetFullPath(path), new FileStreamOptions
        {
            Mode    = FileMode.Open,
            Access  = FileAccess.Read,
            Share   = FileShare.ReadWrite | FileShare.Delete,
            Options = options,
        });
    }

    private static string Decode(byte[] buffer, int total, int maxBytes)
    {
        if (total > maxBytes)
            throw new InvalidOperationException($"the file exceeds the {maxBytes}-byte limit");
        var span = buffer.AsSpan(0, total);
        if (span.StartsWith(Utf8Bom)) span = span[Utf8Bom.Length..];
        return Encoding.UTF8.GetString(span);
    }
}
