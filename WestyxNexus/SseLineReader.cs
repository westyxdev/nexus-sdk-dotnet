using System.Text;

namespace Westyx.Nexus;

/// <summary>
/// Internal - reads SSE lines with a hard cap on how long one line may be.
/// </summary>
/// <remarks>
/// <see cref="StreamReader.ReadLineAsync(CancellationToken)"/> cannot be used for
/// this: it buffers the whole line before returning, so a cap checked on the string
/// it hands back has already been paid for. A server that never sends a newline
/// would grow that buffer without limit. Here the cap is enforced while the
/// characters arrive, so the failure costs <see cref="MaxLineChars"/> and no more.
/// </remarks>
internal sealed class SseLineReader
{
    /// <summary>
    /// Sized generously against the backend's own frames, which are an event name
    /// and a small JSON object.
    /// </summary>
    internal const int MaxLineChars = 65_536;

    private readonly StreamReader _reader;
    private readonly int _maxLineChars;
    private readonly char[] _buffer = new char[4096];
    private readonly StringBuilder _line = new();
    private int _length;
    private int _position;
    private bool _skipLeadingNewline;

    internal SseLineReader(StreamReader reader, int maxLineChars = MaxLineChars)
    {
        _reader       = reader;
        _maxLineChars = maxLineChars;
    }

    /// <summary>
    /// The next line without its terminator, or null once the stream ends. A final
    /// line with no terminator is returned before the null.
    /// </summary>
    /// <exception cref="NexusApiException">
    /// The line exceeded the cap. Raised as soon as the cap is passed, not after the
    /// line completes.
    /// </exception>
    internal async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        _line.Clear();

        while (true)
        {
            if (_position >= _length)
            {
                _length = await _reader.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                _position = 0;
                if (_length == 0)
                    return _line.Length > 0 ? _line.ToString() : null;
            }

            if (TryTakeLine(out var line)) return line;
        }
    }

    /// <summary>
    /// Consumes what is already buffered, up to the next terminator. False means the
    /// buffer ran out mid-line and more has to be read; the partial line is kept.
    /// </summary>
    /// <exception cref="NexusApiException">The line passed the cap - raised at the character that passed it.</exception>
    private bool TryTakeLine(out string line)
    {
        while (_position < _length)
        {
            var c = _buffer[_position++];

            // CRLF arrives as two characters, possibly split across two reads,
            // so the pending-LF state lives in a field rather than a local.
            if (_skipLeadingNewline)
            {
                _skipLeadingNewline = false;
                if (c == '\n') continue;
            }

            switch (c)
            {
                case '\r':
                    _skipLeadingNewline = true;
                    line = _line.ToString();
                    return true;
                case '\n':
                    line = _line.ToString();
                    return true;
                default:
                    if (_line.Length >= _maxLineChars)
                        throw new NexusApiException(
                            $"The SSE stream sent a line longer than the {_maxLineChars}-character limit.");
                    _line.Append(c);
                    break;
            }
        }

        line = string.Empty;
        return false;
    }
}
