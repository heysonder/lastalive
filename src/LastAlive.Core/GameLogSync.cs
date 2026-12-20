using System.Globalization;
using System.Text.RegularExpressions;

namespace LastAlive.Core;

/// <summary>
/// Lines Riot's kill times up with the recording using Valorant's own log. Riot's gameTime does not count
/// from gameStartMillis: the gap is however long loading took, so it changes every match (49 s in one,
/// 7 s in another). Valorant writes "Gameplay started" on this PC's clock the moment each round's barriers
/// drop, and Riot's record says the same moment in game time (a kill's gameTime minus its roundTime).
/// </summary>
public static class GameLogSync
{
    static readonly Regex Line = new(
        @"^\[(\d{4})\.(\d\d)\.(\d\d)-(\d\d)\.(\d\d)\.(\d\d):(\d{3})\]\[[ \d]*\]LogShooterGameState: Warning: Gameplay started at local time ([\d.]+)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>When each round's play began, on this PC's clock (UTC), between from and to.</summary>
    public static List<DateTime> RoundStarts(string log, DateTime fromUtc, DateTime toUtc)
    {
        var list = new List<DateTime>();
        foreach (Match m in Line.Matches(log))
        {
            // A round logs twice: when the buy phase opens (local time 0) and when play starts (local time 30 or 45).
            if (!double.TryParse(m.Groups[8].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double local) || local < 1) continue;
            int G(int i) => int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture);
            var t = new DateTime(G(1), G(2), G(3), G(4), G(5), G(6), G(7), DateTimeKind.Utc);
            if (t >= fromUtc && t <= toUtc) list.Add(t);
        }
        return list;
    }

    /// <summary>
    /// Seconds to add to gameStartMillis + gameTime to get this PC's clock, or null when the log and the
    /// record don't agree on at least two rounds (deathmatch, for one, logs no round starts).
    /// </summary>
    public static double? Offset(MatchData match, List<DateTime> logStarts)
    {
        var riot = match.Rounds
            .Select(r => r.Kills.FirstOrDefault())
            .Where(k => k != null)
            .Select(k => (k!.GameTimeMs - k.RoundTimeMs) / 1000.0)
            .Distinct().OrderBy(x => x).ToList();
        if (riot.Count < 2 || logStarts.Count < 2) return null;

        double gs = match.GameStartMillis / 1000.0;
        var log = logStarts.Select(t => (t - DateTime.UnixEpoch).TotalSeconds).ToList();

        double? best = null; int bestCount = 0; double bestSpread = double.MaxValue;
        foreach (double r in riot)
            foreach (double l in log)
            {
                double k = l - (gs + r);
                if (k < -60 || k > 600) continue;
                var hits = riot.Select(x => log.Select(y => y - (gs + x) - k).OrderBy(Math.Abs).First())
                               .Where(d => Math.Abs(d) < 0.3).ToList();
                double spread = hits.Sum(Math.Abs);
                if (hits.Count > bestCount || (hits.Count == bestCount && spread < bestSpread))
                {
                    bestCount = hits.Count; bestSpread = spread;
                    var sorted = hits.Select(d => k + d).OrderBy(x => x).ToList();
                    best = sorted[sorted.Count / 2];
                }
            }
        return bestCount >= 2 && bestCount * 2 >= riot.Count ? best : null;
    }
}
