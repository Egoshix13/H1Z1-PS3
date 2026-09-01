using System.Text;

namespace LoginServer;

/// <summary>
/// Prefixes every console line with a wall-clock timestamp, <c>HH:mm:ss.fff</c>.
///
/// <para>
/// <b>Why (2026-09-01).</b> The click-test that chased "the weapon swap key is sometimes
/// ignored" could align the CLIENT's logs (which are timestamped to the second) with this
/// server's log (which was not) only by counting lines. Two full attachment-group teardowns were
/// found in <c>AttachmentProcessor.log</c> at 21:53:26 and 21:53:43, and the server lines that
/// caused them could only be matched by order, never by time. A hotbar press swallowed inside
/// such a window is unprovable without this prefix.
/// </para>
/// <para>
/// <b>⚠️ ONE WRITE PER LINE, NEVER PER CHARACTER — measured the same evening.</b> The first
/// version of this class forwarded <c>Write(char)</c> one character at a time. A redirected
/// <c>Console.Out</c> is an auto-flushing <c>StreamWriter</c> behind a lock, so every character
/// became a locked write AND a flush: a world-stream sweep that logs ~150 packet lines cost
/// ~15,000 syscalls on the server's own thread. The transport reporter that runs once a second
/// arrived 1.25-3.25 s late in the two runs with that writer (server-run2/3) and never later
/// than 1.25 s in the run without it; the client saw it as "8000 ping" on landing and a
/// parachute that fell at 1 m/s over the densest loot on the map. This version buffers a line
/// and hands it to the inner writer in ONE call, prefix included, which is what
/// <c>Console.WriteLine(string)</c> did before the prefix existed.
/// </para>
/// <para>
/// <b>OFF-SWITCH:</b> <c>H1Z1_LOG_TIMESTAMPS=0</c> restores the bare lines. It is never installed
/// for a <c>--dump-*</c> or <c>--selftest-*</c> run: those transcripts are diffed byte for byte
/// and a clock would break the diff.
/// </para>
/// </summary>
internal sealed class TimestampedConsole : TextWriter
{
    private readonly TextWriter _inner;
    private readonly StringBuilder _line = new(256);
    private bool _atLineStart = true;

    private TimestampedConsole(TextWriter inner) => _inner = inner;

    public override Encoding Encoding => _inner.Encoding;

    /// <summary>Install on <c>Console.Out</c> and <c>Console.Error</c> for a live server run.</summary>
    internal static void Install()
    {
        Console.SetOut(new TimestampedConsole(Console.Out));
        Console.SetError(new TimestampedConsole(Console.Error));
    }

    /// <summary>The fast path: one prefixed line, one call to the inner writer.</summary>
    public override void WriteLine(string? value)
    {
        lock (_line)
        {
            AppendPrefixIfNeeded();
            _line.Append(value);
            _line.Append(CoreNewLine);
            _atLineStart = true;
            FlushLine();
        }
    }

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        lock (_line)
        {
            foreach (char c in value)
            {
                AppendChar(c);
            }

            // A fragment that ended mid-line stays buffered until its newline arrives; a
            // fragment that ended a line is handed over now, in one call.
            if (_atLineStart)
            {
                FlushLine();
            }
        }
    }

    public override void Write(char value)
    {
        lock (_line)
        {
            AppendChar(value);

            if (_atLineStart)
            {
                FlushLine();
            }
        }
    }

    public override void Flush()
    {
        lock (_line)
        {
            FlushLine();
            _inner.Flush();
        }
    }

    private void AppendChar(char c)
    {
        if (c != '\n' && c != '\r')
        {
            AppendPrefixIfNeeded();
        }

        _line.Append(c);

        if (c == '\n')
        {
            _atLineStart = true;
        }
    }

    private void AppendPrefixIfNeeded()
    {
        if (_atLineStart)
        {
            _line.Append(DateTime.Now.ToString("HH:mm:ss.fff "));
            _atLineStart = false;
        }
    }

    private void FlushLine()
    {
        if (_line.Length == 0)
        {
            return;
        }

        _inner.Write(_line.ToString());
        _line.Clear();
    }
}
