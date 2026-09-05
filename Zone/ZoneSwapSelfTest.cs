namespace LoginServer.Zone;

/// <summary>Recipient regression using real draw bursts and three real SOE output queues.</summary>
internal static class ZoneSwapSelfTest
{
    internal static bool Run()
    {
        var legacy = RunCase(false);
        var candidate = RunCase(true);
        var singleLoadout = RunCase(true, true);
        var differentLegacy = RunCase(true, false, true);
        var differentSingle = RunCase(true, true, true);
        bool unchanged = legacy.Owner.Where(p => !IsReset(p)).Select(Normalized)
            .SequenceEqual(candidate.Owner.Select(Normalized));
        bool pass = unchanged && legacy.Owner.Count(IsReset) == 1
            && candidate.Owner.All(p => !IsReset(p))
            && legacy.Viewer.Count == 0 && legacy.Hidden.Count == 0
            && candidate.Viewer.Count == 1 && candidate.Hidden.Count == 0
            && candidate.Owner.Count(p => p[0] == 0x87 && p[1] == 4) == 2
            && candidate.Owner.Count(p => p[0] == 0x11 && p[1] == 2) == 2
            && candidate.Owner.Count(p => p[0] == 0x11 && p[1] == 4) == 2;
        Console.WriteLine($"[SWAP-TEST] {(pass ? "PASS" : "FAIL")} OFF: owner Reset=1, no observer Reset; "
            + $"ON: visible observer Reset=1, hidden=0, owner=0. Other owner bytes/order unchanged={unchanged} "
            + $"(only weapon timestamps normalized). owner packets={legacy.Owner.Count}/{candidate.Owner.Count}, "
            + $"viewer={legacy.Viewer.Count}/{candidate.Viewer.Count}, hidden={candidate.Hidden.Count}");
        var expectedSingle = candidate.Owner.ToList();
        int secondLoadout = expectedSingle.FindLastIndex(p => p[0] == 0x87 && p[1] == 4);
        expectedSingle.RemoveAt(secondLoadout);
        bool singlePass = expectedSingle.Select(Normalized)
            .SequenceEqual(singleLoadout.Owner.Select(Normalized))
            && singleLoadout.Owner.Count(p => p[0] == 0xa1 && p[1] == 5) == 2
            && singleLoadout.Owner.Count(p => p[0] == 0x87 && p[1] == 4) == 1
            && singleLoadout.Viewer.Count == 1 && singleLoadout.Hidden.Count == 0;
        Console.WriteLine($"[SWAP-TEST] {(singlePass ? "PASS" : "FAIL")} single-loadout variant removes exactly one identical 8704; all other bytes/order/recipients retained, including both managers");
        bool differentPass = differentLegacy.Owner.Select(Normalized)
            .SequenceEqual(differentSingle.Owner.Select(Normalized))
            && differentSingle.Owner.Count(p => p[0] == 0x87 && p[1] == 4) == 2;
        Console.WriteLine($"[SWAP-TEST] {(differentPass ? "PASS" : "FAIL")} a later loadout with a different current slot is preserved byte-for-byte");
        return TraceTailCheck() && pass && singlePass && differentPass;
    }

    private static bool TraceTailCheck()
    {
        if (!ZoneSwapTrace.Enabled) return true;
        var owner = ZoneCombat.FakeSession(35954, 0x7000000000000054, "swap-trace");
        TextWriter original = Console.Out;
        using var captured = new StringWriter();
        bool pass;
        try
        {
            Console.SetOut(captured);
            ZoneSwapTrace.Inbound(owner, Convert.FromHexString("8706000000000200000000000000"));
            int before = owner.Soe.Output.DiagnosticLastQueued;
            // A fragmented response: receipt of its first fragment must not count as full receipt.
            owner.Soe.Output.Send(new byte[1200]);
            ZoneSwapTrace.Queued(owner.Soe, before);
            int last = owner.Soe.Output.DiagnosticLastQueued;
            ZoneSwapTrace.TransportProgress(owner.Soe);
            bool notSent = !captured.ToString().Contains("socket-sent");
            ZoneCombat.Drain(owner); // Simulates socket drain for this offline check only.
            ZoneSwapTrace.TransportProgress(owner.Soe);
            owner.Soe.Output.OnAck((ushort)(last - 1));
            ZoneSwapTrace.TransportProgress(owner.Soe);
            bool notAcked = !captured.ToString().Contains("transport-acked");
            owner.Soe.Output.OnAck((ushort)last);
            ZoneSwapTrace.TransportProgress(owner.Soe);
            string result = captured.ToString();
            pass = last > before + 1 && notSent && notAcked && result.Contains("socket-sent")
                && result.Contains("transport-acked") && result.Contains("not game acceptance");
        }
        finally { Console.SetOut(original); }
        Console.WriteLine($"[SWAP-TEST] {(pass ? "PASS" : "FAIL")} trace waits for the complete fragmented reply's cumulative ACK");
        return pass;
    }

    private static bool IsReset(byte[] p) => p.Length > 7 && p[0] == 0x83 && p[6] == 0x15 && p[7] == 1;
    private static string Normalized(byte[] p)
    {
        byte[] copy = (byte[])p.Clone();
        if (copy.Length > 6 && copy[0] == 0x83) Array.Clear(copy, 2, 4);
        return Convert.ToHexString(copy);
    }

    private static (List<byte[]> Owner, List<byte[]> Viewer, List<byte[]> Hidden) RunCase(
        bool candidate, bool singleLoadout = false, bool differentLoadout = false)
    {
        var owner = ZoneCombat.FakeSession(35951, 0x7000000000000051, "swap-owner");
        var viewer = ZoneCombat.FakeSession(35952, 0x7000000000000052, "swap-viewer");
        var hidden = ZoneCombat.FakeSession(35953, 0x7000000000000053, "swap-hidden");
        owner.TransientId = 200000051;
        foreach (var session in new[] { owner, viewer, hidden }) PlayerRegistry.Add(session);
        try
        {
            viewer.SpawnedPlayers.Add(owner.Character.CharacterId);
            owner.Loadout[1] = new InventoryItem { Guid = 0x3000000000000051, ItemDefinitionId = 68, ContainerSlotId = 1, Count = 1 };
            owner.Loadout[2] = new InventoryItem { Guid = 0x3000000000000052, ItemDefinitionId = 2229, ContainerSlotId = 2, Count = 1 };
            owner.CurrentLoadoutSlot = 1;
            ZoneAbilities.NoteClientStance(owner, 1);
            ZoneAbilities.FollowLoadout(owner, [ZoneLoadout.SetLoadoutSlots(owner)], candidate);
            if (!ZoneInventoryActions.TrySelectSlot(owner, 2, out var raw))
                throw new InvalidOperationException("Test setup: draw refused");
            if (differentLoadout)
            {
                int at = raw.FindLastIndex(p => p[0] == 0x87 && p[1] == 4);
                byte[] changed = (byte[])raw[at].Clone();
                BitConverter.GetBytes(1u).CopyTo(changed, changed.Length - 4);
                raw[at] = changed;
            }
            // Redress has its own observer traffic; measure only FollowLoadout's added Reset.
            ZoneCombat.Drain(viewer);
            ZoneCombat.Drain(hidden);
            var expanded = ZoneAbilities.FollowLoadout(owner, raw, candidate, singleLoadout);
            var visiblePackets = ZoneCombat.Drain(viewer);
            var hiddenPackets = ZoneCombat.Drain(hidden);
            // SOE Data = 4-byte header, tunnel = 1 byte; this two-gun Reset fits one datagram.
            if (candidate && (visiblePackets.Count != 1 || !IsReset(visiblePackets[0][5..])))
                throw new InvalidOperationException("Observer did not receive a tunnelled Reset");
            return (expanded, visiblePackets, hiddenPackets);
        }
        finally
        {
            foreach (var session in new[] { owner, viewer, hidden }) PlayerRegistry.Remove(session.Remote);
        }
    }
}
