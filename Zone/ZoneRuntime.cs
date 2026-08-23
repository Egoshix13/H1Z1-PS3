namespace LoginServer.Zone;

/// <summary>
/// Process-level runtime choices that must differ between a live server and byte-frozen tooling.
/// Live matches need fresh entropy at each boot; dumps and self-tests need stable output.
/// </summary>
internal static class ZoneRuntime
{
    private const int LiveSeedCeiling = 1_000_000_000;

    /// <summary>
    /// Defaults to deterministic for direct test-host use. <see cref="Configure"/> changes a
    /// normal no-argument server boot to live mode before any match class is initialized.
    /// </summary>
    internal static bool DeterministicOffline { get; private set; } = true;

    internal static void Configure(string[] args)
    {
        DeterministicOffline = args.Length > 0
            && (args[0].StartsWith("--selftest-", StringComparison.Ordinal)
                || args[0].StartsWith("--dump-", StringComparison.Ordinal)
                || args[0] is "--compatibility-report" or "--verify-target" or "--mock-web");
    }

    /// <summary>
    /// Reads an explicit replay seed, otherwise returns the frozen fallback for tooling or fresh
    /// cryptographic entropy for a live server. The upper bound leaves ample room for the match
    /// and gas-phase offsets added by their consumers.
    /// </summary>
    internal static int ReplayableSeed(string environmentName, int deterministicFallback)
    {
        if (int.TryParse(
                Environment.GetEnvironmentVariable(environmentName),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out int configured))
        {
            return configured;
        }

        return DeterministicOffline
            ? deterministicFallback
            : System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, LiveSeedCeiling);
    }
}
