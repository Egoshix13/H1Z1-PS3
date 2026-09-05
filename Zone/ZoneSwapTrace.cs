using System.Runtime.CompilerServices;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>Opt-in, byte-neutral swap timing. SOE ACK means transport receipt, NOT game acceptance.</summary>
internal static class ZoneSwapTrace
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("H1Z1_SWAP_TRACE") == "1";
    private static readonly ConditionalWeakTable<SoeSession, State> States = new();
    private sealed class State
    {
        public int Id;
        public long Started;
        public bool AwaitingQueue;
        public readonly List<(int Id, long Started, int Last, bool Sent)> Batches = [];
    }

    internal static void Inbound(ZoneSession session, ReadOnlySpan<byte> p)
    {
        if (!Enabled || p.Length < 2) return;
        if (p[0] == 0x87 && p[1] == 0x06)
        {
            State state = States.GetOrCreateValue(session.Soe);
            state.Id++;
            state.Started = Environment.TickCount64;
            state.AwaitingQueue = true;
            Write(session.Soe, state.Id, $"request bytes={p.Length} previous={session.CurrentLoadoutSlot} "
                + $"reload={ZoneCombat.IsReloading(session)} pending={session.Soe.Output.Pending} "
                + $"resetObserversOnly={ZoneAbilities.RemoteResetToObserversOnly} "
                + $"dedupLoadout={ZoneAbilities.DeduplicateIdenticalLoadoutOnDraw} hex={Convert.ToHexString(p)}");
        }
        else if (States.TryGetValue(session.Soe, out State? state)
            && Environment.TickCount64 - state.Started <= 5000 && Relevant(p))
        {
            Write(session.Soe, state.Id, $"c2s +{Environment.TickCount64 - state.Started}ms hex={Convert.ToHexString(p)}");
        }
    }

    internal static void Outbound(ZoneSession session, ReadOnlySpan<byte> p)
    {
        if (!Enabled || !States.TryGetValue(session.Soe, out State? state)
            || Environment.TickCount64 - state.Started > 5000 || !Relevant(p)) return;
        // Complete small packets, prefix only for large managers/loadouts. No per-character IO.
        Write(session.Soe, state.Id, $"s2c-prepared +{Environment.TickCount64 - state.Started}ms "
            + $"bytes={p.Length} hex={Convert.ToHexString(p[..Math.Min(p.Length, 256)])}");
    }

    private static bool Relevant(ReadOnlySpan<byte> p) => p.Length >= 2 &&
        (p[0] is 0x83 or 0x87 or 0x95 or 0xa1 || (p[0] == 0x0f && p[1] == 0x20)
         || (p.Length >= 3 && p[0] == 0x11 && p[2] == 0 && p[1] is 0x02 or 0x04));

    internal static void Queued(SoeSession session, int before)
    {
        if (!Enabled || !States.TryGetValue(session, out State? state) || !state.AwaitingQueue) return;
        state.AwaitingQueue = false;
        int last = session.Output.DiagnosticLastQueued;
        Write(session, state.Id, $"queued +{Environment.TickCount64 - state.Started}ms seq={before + 1}..{last}");
        if (last > before) state.Batches.Add((state.Id, state.Started, last, false));
    }

    internal static void TransportProgress(SoeSession session)
    {
        if (!Enabled || !States.TryGetValue(session, out State? state)) return;
        for (int i = state.Batches.Count - 1; i >= 0; i--)
        {
            var batch = state.Batches[i];
            long elapsed = Environment.TickCount64 - batch.Started;
            if (!batch.Sent && session.Output.DiagnosticLastReleased >= batch.Last)
            {
                Write(session, batch.Id, $"socket-sent +{elapsed}ms through={batch.Last}");
                batch.Sent = true;
                state.Batches[i] = batch;
            }
            if (session.Output.DiagnosticLastAck >= batch.Last)
            {
                Write(session, batch.Id, $"transport-acked +{elapsed}ms through={batch.Last} (not game acceptance)");
                state.Batches.RemoveAt(i);
            }
            else if (elapsed > 10000)
            {
                Write(session, batch.Id, $"ack-not-observed +{elapsed}ms through={batch.Last}");
                state.Batches.RemoveAt(i);
            }
        }
    }

    private static void Write(SoeSession session, int id, string detail) => Console.WriteLine(
        $"[SWAP] utc={DateTime.UtcNow:O} tick={Environment.TickCount64} peer={session.Remote} id={id} {detail}");
}
