namespace LoginServer.Soe;

/// <summary>
/// The one gate between the transport's diagnostics and stdout.
///
/// <para>
/// ⚠️ This exists because <c>Console.WriteLine</c> is a SYNCHRONOUS, flushed write to a Windows
/// console handle, and the SOE layer was making one of them per inbound datagram and one per ack —
/// roughly 5,000 during a single login — from inside the receive path, which holds
/// <c>SoeServer._gate</c> for the whole of a datagram's handling. Every one of those writes was
/// therefore a point at which fifty clients queued behind one console. Nothing else in this server
/// costs as much per packet, and no amount of work on the reliable streams matters while it stands.
/// </para>
/// <para>
/// Three levels, chosen with the <c>H1Z1_LOG</c> environment variable:
/// </para>
/// <list type="bullet">
/// <item><c>debug</c> — everything, byte for byte what this server printed before the gate existed.
/// This is the level to run a click test at when the transport itself is what is being
/// investigated.</item>
/// <item><c>normal</c> (the DEFAULT, and what an unset or unrecognised value gives) — everything
/// except the per-datagram and per-ack lines. Boot, the [DATA]/[WORLD] censuses, ClientIsReady,
/// session lifecycle, retransmissions, gap repairs, the per-flush
/// <c>&lt;- N reliable datagram(s)</c> count, malformed packets and errors all still print, with
/// their message strings unchanged — those are what the team greps a click test for and they are
/// deliberately untouched.</item>
/// <item><c>quiet</c> — normal minus the transport's routine per-flush traffic line. Session
/// lifecycle, anomalies and errors still print. For a long soak where the interesting evidence is
/// what the ZONE says.</item>
/// </list>
/// <para>
/// The message strings themselves are never rewritten by a level — a line either prints exactly as
/// it always did or does not print at all. A log the team has learned to read is worth more than a
/// tidier one, and a changed string silently breaks a grep that has been the verdict on a click
/// test for months.
/// </para>
/// <para>
/// Read the level with <see cref="IsDebug"/>/<see cref="IsNormal"/> AT THE CALL SITE for anything
/// on a hot path. <c>Log.Debug($"...")</c> would build and allocate its interpolated string before
/// the call, which is most of the cost this class is here to remove; a guarded
/// <c>if (Log.IsDebug)</c> pays nothing when the level is off and leaves the message literal where
/// it can be found by search.
/// </para>
/// </summary>
internal static class Log
{
    internal enum Level
    {
        Quiet = 0,
        Normal = 1,
        Debug = 2,
    }

    /// <summary>Read once, at first use. Changing the variable mid-run does nothing — the level a
    /// log was captured at should be a property of the run, not of the moment.</summary>
    public static Level Threshold { get; } = ReadThreshold();

    public static bool IsDebug => Threshold >= Level.Debug;

    public static bool IsNormal => Threshold >= Level.Normal;

    /// <summary>For COLD debug sites only — the argument is built whatever the level is. Anything
    /// that can fire once per datagram wants <see cref="IsDebug"/> around it instead.</summary>
    public static void Debug(string message)
    {
        if (IsDebug)
        {
            Console.WriteLine(message);
        }
    }

    /// <summary>For COLD normal sites only — see <see cref="Debug"/>.</summary>
    public static void Normal(string message)
    {
        if (IsNormal)
        {
            Console.WriteLine(message);
        }
    }

    private static Level ReadThreshold() =>
        (Environment.GetEnvironmentVariable("H1Z1_LOG") ?? string.Empty).Trim().ToLowerInvariant()
            switch
        {
            "quiet" => Level.Quiet,
            "debug" => Level.Debug,

            // Deliberately including the unrecognised case: a typo in the variable must not make a
            // server quieter than the operator expects, and must not print a warning line either —
            // `debug` has to reproduce the old output exactly, and a boot line about logging would
            // be the one thing in it that never used to be there.
            _ => Level.Normal,
        };
}
