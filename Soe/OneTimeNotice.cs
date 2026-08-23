namespace LoginServer.Soe;

/// <summary>
/// Announces the first time a code path executes, loudly, then stays silent. For paths that
/// are correct by construction but unproven on the wire and that fail SILENTLY — a wrong
/// answer shows up later as a garbage opcode, far from the cause.
/// </summary>
internal sealed class OneTimeNotice(string name)
{
    private int _fired;

    public bool HasFired => Volatile.Read(ref _fired) != 0;

    public void Fire(string detail)
    {
        if (Interlocked.Exchange(ref _fired, 1) != 0)
        {
            return;
        }

        string rule = new('=', 76);
        Console.WriteLine();
        Console.WriteLine(rule);
        Console.WriteLine($"  FIRST OCCURRENCE: {name}");
        Console.WriteLine($"  {detail}");
        Console.WriteLine(rule);
        Console.WriteLine();
    }
}
