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
/// <b>OFF-SWITCH:</b> <c>H1Z1_LOG_TIMESTAMPS=0</c> restores the bare lines. It is never installed
/// for a <c>--dump-*</c> or <c>--selftest-*</c> run: those transcripts are diffed byte for byte
/// and a clock would break the diff.
/// </para>
/// </summary>
internal sealed class TimestampedConsole : TextWriter
{
    private readonly TextWriter _inner;
    private bool _atLineStart = true;

    private TimestampedConsole(TextWriter inner) => _inner = inner;

    public override Encoding Encoding => _inner.Encoding;

    /// <summary>Install on <c>Console.Out</c> and <c>Console.Error</c> for a live server run.</summary>
    internal static void Install()
    {
        Console.SetOut(new TimestampedConsole(Console.Out));
        Console.SetError(new TimestampedConsole(Console.Error));
    }

    public override void Write(char value)
    {
        if (_atLineStart && value != '\n' && value != '\r')
        {
            _inner.Write(DateTime.Now.ToString("HH:mm:ss.fff "));
            _atLineStart = false;
        }

        _inner.Write(value);

        if (value == '\n')
        {
            _atLineStart = true;
        }
    }

    public override void Write(string? value)
    {
        if (value is null)
        {
            return;
        }

        foreach (char c in value)
        {
            Write(c);
        }
    }

    public override void WriteLine(string? value)
    {
        Write(value);
        Write(CoreNewLine);
    }

    public override void Flush() => _inner.Flush();
}
