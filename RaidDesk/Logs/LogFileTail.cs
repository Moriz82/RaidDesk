using System.Text;

namespace RaidDesk.Logs;

/// <summary>
/// Follows one log file as the game appends to it. Opens it read-only with full sharing,
/// so the game is never blocked, and never writes to it.
/// Splits on raw '\n' bytes, so a multi-byte character can't be cut in half,
/// and keeps a JSON block together until its braces balance.
/// </summary>
public sealed class LogFileTail
{
    private const int MaxReadPerTick = 16 * 1024 * 1024;
    private static readonly TimeSpan IdleFlush = TimeSpan.FromSeconds(2);

    private byte[] _pending = [];
    private OpenEntry? _open;
    private DateTime _lastDataUtc = DateTime.UtcNow;

    public LogFileTail(string path, long startOffset)
    {
        Path = path;
        Offset = startOffset;
    }

    public string Path { get; }

    /// <summary>Bytes read from the file so far.</summary>
    public long Offset { get; private set; }

    /// <summary>Everything before this offset has been fully handled; safe to resume from after a restart.</summary>
    public long CommittedOffset => _open?.StartOffset ?? Offset - _pending.Length;

    public List<LogEntry> ReadNew()
    {
        var result = new List<LogEntry>();
        var info = new FileInfo(Path);
        if (!info.Exists) return result;

        if (info.Length < Offset)
        {
            // File was replaced or truncated: start over.
            Offset = 0;
            _pending = [];
            _open = null;
        }

        if (info.Length > Offset)
        {
            var toRead = (int)Math.Min(info.Length - Offset, MaxReadPerTick);
            var buffer = new byte[_pending.Length + toRead];
            Buffer.BlockCopy(_pending, 0, buffer, 0, _pending.Length);

            int read;
            using (var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(Offset, SeekOrigin.Begin);
                read = fs.ReadAtLeast(buffer.AsSpan(_pending.Length, toRead), toRead, throwOnEndOfStream: false);
            }

            var dataLength = _pending.Length + read;
            var dataStart = Offset - _pending.Length; // file offset of buffer[0]
            Offset += read;
            if (read > 0) _lastDataUtc = DateTime.UtcNow;

            var lineStart = 0;
            for (var i = 0; i < dataLength; i++)
            {
                if (buffer[i] != (byte)'\n') continue;
                ProcessLine(buffer, lineStart, i - lineStart, dataStart + lineStart, result);
                lineStart = i + 1;
            }
            _pending = buffer.AsSpan(lineStart, dataLength - lineStart).ToArray();
        }

        // A header with no JSON body is only known to be finished when the next one arrives;
        // if the file goes quiet, finish it anyway.
        if (_open != null && DateTime.UtcNow - _lastDataUtc > IdleFlush && _pending.Length == 0)
        {
            Complete(result);
        }

        return result;
    }

    private void ProcessLine(byte[] data, int start, int length, long lineOffset, List<LogEntry> result)
    {
        var line = Encoding.UTF8.GetString(data, start, length).TrimEnd('\r');
        if (lineOffset == 0 && line.Length > 0 && line[0] == '\uFEFF') line = line[1..];

        if (LogParser.TryParseHeader(line, out var at, out var message))
        {
            if (_open != null) Complete(result);
            _open = new OpenEntry(lineOffset, at, message);
            return;
        }

        if (_open == null) return; // stray line before the first header

        if (_open.Body == null)
        {
            if (!line.StartsWith('{')) return; // non-JSON continuation (e.g. a stack trace)
            _open.Body = new StringBuilder();
        }

        _open.Body.AppendLine(line);
        _open.ScanBraces(line);
        if (_open.Depth <= 0) Complete(result);
    }

    private void Complete(List<LogEntry> result)
    {
        if (_open == null) return;
        result.Add(new LogEntry(_open.At, _open.Message, _open.Body?.ToString()));
        _open = null;
    }

    private sealed class OpenEntry(long startOffset, DateTimeOffset at, string message)
    {
        public long StartOffset { get; } = startOffset;
        public DateTimeOffset At { get; } = at;
        public string Message { get; } = message;
        public StringBuilder? Body { get; set; }
        public int Depth { get; private set; }
        private bool _inString;
        private bool _escape;

        public void ScanBraces(string line)
        {
            foreach (var c in line)
            {
                if (_inString)
                {
                    if (_escape) _escape = false;
                    else if (c == '\\') _escape = true;
                    else if (c == '"') _inString = false;
                }
                else if (c == '"') _inString = true;
                else if (c == '{') Depth++;
                else if (c == '}') Depth--;
            }
        }
    }
}
