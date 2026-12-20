using System.Text.Json;

namespace LastAlive.Core;

public record Kill(long GameTimeMs, long RoundTimeMs, string Killer, string Victim);

public class Round
{
    public int Number;
    public string Result = "";
    public string WinningTeam = "";
    public long PlantRoundTimeMs;
    public long DefuseRoundTimeMs;
    public List<Kill> Kills = new();
}

public class MatchData
{
    public string MatchId = "";
    public string MapId = "";
    public string Queue = "";
    public long GameStartMillis;
    public Dictionary<string, string> TeamOf = new();
    public List<Round> Rounds = new();

    static readonly Dictionary<string, string> MapNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Triad"] = "Haven", ["Duality"] = "Bind", ["Bonsai"] = "Split", ["Port"] = "Icebox",
        ["Foxtrot"] = "Breeze", ["Canyon"] = "Fracture", ["Pitt"] = "Pearl", ["Jam"] = "Lotus",
        ["Juliett"] = "Sunset", ["Infinity"] = "Abyss", ["Rook"] = "Corrode", ["Ascent"] = "Ascent",
        ["Range"] = "Range",
    };

    public string MapName => MapNameOf(MapId);

    /// <summary>"/Game/Maps/Triad/Triad" becomes "Haven".</summary>
    public static string MapNameOf(string mapId)
    {
        var code = (mapId ?? "").TrimEnd('/').Split('/').LastOrDefault() ?? "";
        if (code.Length == 0) return "Valorant";
        return MapNames.TryGetValue(code, out var n) ? n : code;
    }

    /// <summary>Modes where players respawn, so "last alive" means nothing.</summary>
    public bool HasRespawns => Queue is "deathmatch" or "hurm" or "ggteam" or "snowball";

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static long Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;

    static IEnumerable<JsonElement> Arr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    static Kill ParseKill(JsonElement k) => new(Num(k, "gameTime"), Num(k, "roundTime"), Str(k, "killer"), Str(k, "victim"));

    public static MatchData Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var m = new MatchData();
        if (root.TryGetProperty("matchInfo", out var info))
        {
            m.MatchId = Str(info, "matchId");
            m.MapId = Str(info, "mapId");
            m.Queue = Str(info, "queueID");
            m.GameStartMillis = Num(info, "gameStartMillis");
        }
        foreach (var p in Arr(root, "players"))
        {
            var id = Str(p, "subject");
            if (id.Length > 0) m.TeamOf[id] = Str(p, "teamId");
        }
        foreach (var r in Arr(root, "roundResults"))
        {
            var round = new Round
            {
                Number = (int)Num(r, "roundNum"),
                Result = Str(r, "roundResult"),
                WinningTeam = Str(r, "winningTeam"),
                PlantRoundTimeMs = Num(r, "plantRoundTime"),
                DefuseRoundTimeMs = Num(r, "defuseRoundTime"),
            };
            foreach (var ps in Arr(r, "playerStats"))
                foreach (var k in Arr(ps, "kills"))
                    round.Kills.Add(ParseKill(k));
            m.Rounds.Add(round);
        }
        // Some responses only carry the flat kill list; use it when the per-round one is empty.
        if (m.Rounds.All(r => r.Kills.Count == 0))
        {
            foreach (var k in Arr(root, "kills"))
            {
                int n = (int)Num(k, "round");
                var round = m.Rounds.FirstOrDefault(r => r.Number == n);
                if (round == null) { round = new Round { Number = n }; m.Rounds.Add(round); }
                round.Kills.Add(ParseKill(k));
            }
        }
        foreach (var r in m.Rounds)
            r.Kills = r.Kills.Distinct().OrderBy(k => k.GameTimeMs).ToList();
        m.Rounds = m.Rounds.OrderBy(r => r.Number).ToList();
        return m;
    }
}
