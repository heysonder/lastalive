namespace LastAlive.Core;

public enum ClipKind { Kill, Clutch, Manual }

/// <summary>A clip in match time (milliseconds since the match started).</summary>
public record ClipPlan(ClipKind Kind, int Round, long StartMs, long EndMs, long AnchorMs, string Label)
{
    /// <summary>The player's kills inside the clip, in match time.</summary>
    public List<long> KillsMs { get; init; } = new();
    /// <summary>For a clutch: when the player became last alive and when the round was decided.</summary>
    public long? BandStartMs { get; init; }
    public long? BandEndMs { get; init; }

    public string Title => Kind switch
    {
        ClipKind.Clutch => "Clutch " + Label.Replace("CLUTCH_", ""),
        ClipKind.Manual => KillsMs.Count > 0 ? $"Manual, {KillsMs.Count}K" : "Manual",
        _ => Label == "ACE" ? "Ace" : Label,
    };
}

public static class ClipPlanner
{
    const long SpikeFuseMs = 45_000;
    const long MaxClutchMs = 150_000;

    public static List<ClipPlan> Plan(MatchData match, string me, Settings s)
    {
        var plans = new List<ClipPlan>();
        if (match.Queue == "deathmatch" && !s.AutoClipDeathmatch) return plans; // manual saves only
        if (!match.TeamOf.TryGetValue(me, out var myTeam)) myTeam = "";
        int myTeamSize = match.TeamOf.Count(p => p.Value == myTeam);
        bool clutchesPossible = s.ClipClutches && !match.HasRespawns && myTeam.Length > 0 && myTeamSize >= 2;

        long pre = Ms(s.KillPreSeconds), post = Ms(s.KillPostSeconds), gap = Ms(s.KillMergeGapSeconds);

        foreach (var round in match.Rounds)
        {
            ClipPlan? clutch = clutchesPossible ? FindClutch(match, round, me, myTeam, s) : null;

            var groups = new List<ClipPlan>();
            if (s.ClipKills)
            {
                var mine = round.Kills
                    .Where(k => k.Killer == me && k.Victim != me && !IsTeammate(match, k.Victim, myTeam, me))
                    .ToList();
                int i = 0;
                while (i < mine.Count)
                {
                    int j = i;
                    while (j + 1 < mine.Count && mine[j + 1].GameTimeMs - mine[j].GameTimeMs <= gap) j++;
                    int n = j - i + 1;
                    if (n >= Math.Max(1, s.MinKillsPerClip))
                    {
                        string label = n >= 5 ? "ACE" : $"{n}K";
                        groups.Add(new ClipPlan(ClipKind.Kill, round.Number,
                            Math.Max(0, mine[i].GameTimeMs - pre), mine[j].GameTimeMs + post, mine[i].GameTimeMs, label)
                        { KillsMs = mine.Skip(i).Take(n).Select(k => k.GameTimeMs).ToList() });
                    }
                    i = j + 1;
                }
            }

            if (clutch != null)
            {
                // Kills that overlap the clutch are part of it: widen the clutch instead of duplicating.
                foreach (var g in groups.ToList())
                {
                    if (g.StartMs <= clutch.EndMs && g.EndMs >= clutch.StartMs)
                    {
                        clutch = clutch with { StartMs = Math.Min(clutch.StartMs, g.StartMs), EndMs = Math.Max(clutch.EndMs, g.EndMs) };
                        groups.Remove(g);
                    }
                }
                plans.AddRange(groups);
                plans.Add(clutch with { KillsMs = MyKills(match, me, clutch.StartMs, clutch.EndMs).Select(k => k.GameTimeMs).ToList() });
            }
            else plans.AddRange(groups);
        }
        return plans.OrderBy(p => p.StartMs).ToList();
    }

    /// <summary>The player's kills (not on teammates) between two moments of the match, with their rounds.</summary>
    public static List<Kill> MyKills(MatchData match, string me, long fromMs, long toMs)
    {
        match.TeamOf.TryGetValue(me, out var myTeam);
        return match.Rounds.SelectMany(r => r.Kills)
            .Where(k => k.Killer == me && k.Victim != me && k.GameTimeMs >= fromMs && k.GameTimeMs <= toMs
                        && !IsTeammate(match, k.Victim, myTeam ?? "", me))
            .OrderBy(k => k.GameTimeMs).ToList();
    }

    /// <summary>A hotkey save, described by what happened inside it.</summary>
    public static ClipPlan Manual(MatchData? match, string me, long startMs, long endMs)
    {
        var kills = match == null ? new List<Kill>() : MyKills(match, me, startMs, endMs);
        int round = match == null || kills.Count == 0 ? -1
            : match.Rounds.FirstOrDefault(r => r.Kills.Contains(kills[0]))?.Number ?? -1;
        return new ClipPlan(ClipKind.Manual, round, startMs, endMs, endMs - 1000, "MARK") { KillsMs = kills.Select(k => k.GameTimeMs).ToList() };
    }

    static bool IsTeammate(MatchData m, string player, string myTeam, string me) =>
        !m.HasRespawns && myTeam.Length > 0 && player != me && m.TeamOf.TryGetValue(player, out var t) && t == myTeam
        && m.TeamOf.Count(p => p.Value == myTeam) >= 2;

    static ClipPlan? FindClutch(MatchData match, Round round, string me, string myTeam, Settings s)
    {
        if (round.WinningTeam != myTeam || round.Kills.Count == 0) return null;

        var alive = new HashSet<string>(match.TeamOf.Keys);
        long? startMs = null;
        int enemiesAtStart = 0;
        foreach (var k in round.Kills)
        {
            alive.Remove(k.Victim);
            if (startMs != null) continue;
            if (!alive.Contains(me)) break; // died before ever being last alive
            int mates = alive.Count(p => p != me && match.TeamOf[p] == myTeam);
            int enemies = alive.Count(p => match.TeamOf[p] != myTeam);
            if (mates == 0 && enemies >= 1)
            {
                startMs = k.GameTimeMs;
                enemiesAtStart = enemies;
            }
        }
        if (startMs == null || enemiesAtStart < Math.Max(1, s.MinClutchEnemies)) return null;

        long roundStart = round.Kills[0].GameTimeMs - round.Kills[0].RoundTimeMs;
        long end = round.Kills[^1].GameTimeMs;
        if (round.DefuseRoundTimeMs > 0) end = Math.Max(end, roundStart + round.DefuseRoundTimeMs);
        if (round.Result.Contains("detonat", StringComparison.OrdinalIgnoreCase) && round.PlantRoundTimeMs > 0)
            end = Math.Max(end, roundStart + round.PlantRoundTimeMs + SpikeFuseMs);
        end = Math.Max(end, startMs.Value);

        long clipStart = Math.Max(0, startMs.Value - Ms(s.ClutchPreSeconds));
        long clipEnd = Math.Min(end + Ms(s.ClutchPostSeconds), clipStart + MaxClutchMs);
        return new ClipPlan(ClipKind.Clutch, round.Number, clipStart, clipEnd, startMs.Value, $"CLUTCH_1v{enemiesAtStart}")
        { BandStartMs = startMs.Value, BandEndMs = Math.Min(end, clipEnd) };
    }

    static long Ms(double seconds) => (long)(seconds * 1000);
}
