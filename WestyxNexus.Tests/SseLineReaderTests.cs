using System.Text;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The SSE line reader, whose whole reason for existing is the cap: the framework's
/// own <c>ReadLineAsync</c> buffers a line in full before anything can measure it, so
/// a server that never sends a newline is bounded only by memory.
/// </summary>
public sealed class SseLineReaderTests
{
    private static SseLineReader Reader(string payload, int max = SseLineReader.MaxLineChars)
        => new(new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(payload))), max);

    private static async Task<List<string>> ReadAll(SseLineReader reader)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(CancellationToken.None) is { } line) lines.Add(line);
        return lines;
    }

    [Theory]
    [InlineData("event: resync\n\n", new[] { "event: resync", "" })]
    [InlineData("event: resync\r\n\r\n", new[] { "event: resync", "" })]
    [InlineData(": ping\n", new[] { ": ping" })]
    [InlineData("no-terminator", new[] { "no-terminator" })]
    [InlineData("", new string[0])]
    [InlineData("\n\n\n", new[] { "", "", "" })]
    public async Task LinesAreSplitOnBothTerminators(string payload, string[] expected)
        => Assert.Equal(expected, await ReadAll(Reader(payload)));

    /// <summary>
    /// A CRLF split across two buffer fills must not produce a phantom empty line -
    /// which is why the pending-LF state is a field and not a local.
    /// </summary>
    [Fact]
    public async Task ACrlfSplitAcrossBufferFills_IsOneTerminator()
    {
        // 4095 characters, then CR at 4096 (the last slot of the internal buffer) and
        // LF as the first character of the next fill.
        var payload = new string('a', 4095) + "\r\nsecond\n";

        Assert.Equal([new string('a', 4095), "second"], await ReadAll(Reader(payload)));
    }

    [Fact]
    public async Task ALineAtTheCapIsAccepted()
    {
        var line = new string('x', 16);
        Assert.Equal([line], await ReadAll(Reader(line + "\n", max: 16)));
    }

    /// <summary>
    /// The cap must be enforced while the characters arrive. The payload here is far
    /// larger than the cap and carries no terminator at all, which is exactly the
    /// shape the framework's reader would have buffered in full.
    /// </summary>
    [Fact]
    public async Task ALineOverTheCapIsRefused_BeforeItIsBuffered()
    {
        var reader = Reader(new string('x', 200_000), max: 1024);

        var ex = await Assert.ThrowsAsync<NexusApiException>(
            () => reader.ReadLineAsync(CancellationToken.None));

        Assert.Contains("1024", ex.Message, StringComparison.Ordinal);
        Assert.IsType<NexusException>(ex, exactMatch: false);
    }

    /// <summary>A stream that hands out one byte per read, the worst split TCP can produce.</summary>
    private sealed class OneByteStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }

    [Fact]
    public async Task AMultiByteCharacterSplitAcrossReadsArrivesIntact()
    {
        const string value = "ő-漢字-🔑";
        using var stream = new OneByteStream(Encoding.UTF8.GetBytes($"event: {value}\n"));
        var reader = new SseLineReader(new StreamReader(stream, Encoding.UTF8));

        Assert.Equal($"event: {value}", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
    }
}
