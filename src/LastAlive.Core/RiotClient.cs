using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LastAlive.Core;

public record Presence(string LoopState, string ProvisioningFlow, string Queue = "", string Map = "", string Raw = "")
{
    public bool InRange => ProvisioningFlow.Equals("ShootingRange", StringComparison.OrdinalIgnoreCase)
        || Map.EndsWith("/Range", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Talks to the Riot Client running on this PC (the same local API trackers use) and to Riot's
/// match endpoints with the session the player is already signed in to. Nothing touches the game process.
/// </summary>
public class RiotClient
{
    const string ClientPlatform = "ew0KCSJwbGF0Zm9ybVR5cGUiOiAiUEMiLA0KCSJwbGF0Zm9ybU9TIjogIldpbmRvd3MiLA0KCSJwbGF0Zm9ybU9TVmVyc2lvbiI6ICIxMC4wLjE5MDQyLjEuMjU2LjY0Yml0IiwNCgkicGxhdGZvcm1DaGlwc2V0IjogIlVua25vd24iDQp9";

    readonly HttpClient _local;
    readonly HttpClient _remote = new() { Timeout = TimeSpan.FromSeconds(15) };

    string _region = "", _shard = "", _version = "";
    public string Puuid { get; private set; } = "";

    public RiotClient()
    {
        var handler = new HttpClientHandler
        {
            // The Riot Client serves a self-signed certificate on loopback only.
            ServerCertificateCustomValidationCallback = (req, _, _, _) => req.RequestUri?.Host == "127.0.0.1",
        };
        _local = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string LockfilePath => Path.Combine(LocalAppData, "Riot Games", "Riot Client", "Config", "lockfile");
    public static string GameLogPath => Path.Combine(LocalAppData, "VALORANT", "Saved", "Logs", "ShooterGame.log");

    public static string? ReadShared(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }
        catch { return null; }
    }

    public static bool RiotClientRunning => File.Exists(LockfilePath);

    (string port, string password)? Lock()
    {
        var parts = ReadShared(LockfilePath)?.Trim().Split(':');
        return parts is { Length: >= 5 } ? (parts[2], parts[3]) : null;
    }

    async Task<JsonDocument?> LocalGet(string path)
    {
        var l = Lock();
        if (l == null) return null;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{l.Value.port}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"riot:{l.Value.password}")));
        using var res = await _local.SendAsync(req);
        if (!res.IsSuccessStatusCode) return null;
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    async Task<(string access, string entitlement)?> Tokens()
    {
        using var doc = await LocalGet("/entitlements/v1/token");
        if (doc == null) return null;
        var r = doc.RootElement;
        if (!r.TryGetProperty("accessToken", out var at) || !r.TryGetProperty("token", out var et)) return null;
        if (r.TryGetProperty("subject", out var sub)) Puuid = sub.GetString() ?? Puuid;
        return (at.GetString() ?? "", et.GetString() ?? "");
    }

    /// <summary>Signed-in player's id, or "" when nobody is signed in yet.</summary>
    public async Task<string> EnsurePuuid()
    {
        if (Puuid.Length == 0) await Tokens();
        return Puuid;
    }

    public void Forget() { Puuid = ""; _region = ""; _shard = ""; _version = ""; }

    /// <summary>The player's own game state from local chat presence. Null when Valorant isn't up.</summary>
    public async Task<Presence?> GetPresence()
    {
        if ((await EnsurePuuid()).Length == 0) return null;
        using var doc = await LocalGet("/chat/v4/presences");
        if (doc == null || !doc.RootElement.TryGetProperty("presences", out var list)) return null;
        foreach (var p in list.EnumerateArray())
        {
            if (!p.TryGetProperty("puuid", out var id) || id.GetString() != Puuid) continue;
            if (!p.TryGetProperty("product", out var prod) || prod.GetString() != "valorant") continue;
            if (!p.TryGetProperty("private", out var priv) || priv.ValueKind != JsonValueKind.String) continue;
            try
            {
                using var inner = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(priv.GetString()!)));
                var root = inner.RootElement;
                // Newer clients nest these under matchPresenceData; older ones had them at the top.
                var src = root.TryGetProperty("matchPresenceData", out var mpd) && mpd.ValueKind == JsonValueKind.Object ? mpd : root;
                string state = src.TryGetProperty("sessionLoopState", out var st) ? st.GetString() ?? "" : "";
                string flow = src.TryGetProperty("provisioningFlow", out var fl) ? fl.GetString() ?? "" : "";
                string queue = src.TryGetProperty("queueId", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() ?? ""
                    : root.TryGetProperty("queueId", out var q2) && q2.ValueKind == JsonValueKind.String ? q2.GetString() ?? "" : "";
                string map = src.TryGetProperty("matchMap", out var mm) && mm.ValueKind == JsonValueKind.String ? mm.GetString() ?? ""
                    : root.TryGetProperty("matchMap", out var mm2) && mm2.ValueKind == JsonValueKind.String ? mm2.GetString() ?? "" : "";
                if (state.Length > 0) return new Presence(state, flow, queue, map, root.GetRawText());
            }
            catch { }
        }
        return null;
    }

    bool LoadGameInfo()
    {
        if (_region.Length > 0 && _version.Length > 0) return true;
        var log = ReadShared(GameLogPath);
        if (log == null) return false;
        var m = Regex.Match(log, @"https://glz-(.+?)-1\.(.+?)\.a\.pvp\.net");
        if (m.Success) { _region = m.Groups[1].Value; _shard = m.Groups[2].Value; }
        var v = Regex.Match(log, @"CI server version: (\S+)");
        if (v.Success)
        {
            var parts = v.Groups[1].Value.Split('-').ToList();
            if (!parts.Contains("shipping") && parts.Count >= 2) parts.Insert(2, "shipping");
            _version = string.Join('-', parts);
        }
        return _region.Length > 0 && _version.Length > 0;
    }

    async Task<(int status, string body)> RemoteGet(string url)
    {
        if (!LoadGameInfo()) return (0, "");
        var t = await Tokens();
        if (t == null) return (0, "");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t.Value.access);
        req.Headers.TryAddWithoutValidation("X-Riot-Entitlements-JWT", t.Value.entitlement);
        req.Headers.TryAddWithoutValidation("X-Riot-ClientPlatform", ClientPlatform);
        req.Headers.TryAddWithoutValidation("X-Riot-ClientVersion", _version);
        using var res = await _remote.SendAsync(req);
        return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    /// <summary>Id of the match the player is in right now, or null.</summary>
    public async Task<string?> GetCurrentMatchId() => (await GetCurrentMatch())?.id;

    /// <summary>The match the player is in right now, with its map. Null when not in one or when it can't be told.</summary>
    public async Task<(string id, string mapId)?> GetCurrentMatch()
    {
        var (state, id, map) = await CoreGame();
        return state == true && id != null ? (id, map) : null;
    }

    /// <summary>True when Riot says the player is in a match, false when it says not, null when it couldn't be asked.</summary>
    public async Task<bool?> InMatch() => (await CoreGame()).inMatch;

    async Task<(bool? inMatch, string? id, string map)> CoreGame()
    {
        if ((await EnsurePuuid()).Length == 0 || !LoadGameInfo()) return (null, null, "");
        var (status, body) = await RemoteGet($"https://glz-{_region}-1.{_shard}.a.pvp.net/core-game/v1/players/{Puuid}");
        if (status == 404) return (false, null, "");
        if (status != 200) return (null, null, "");
        using var doc = JsonDocument.Parse(body);
        string? id = doc.RootElement.TryGetProperty("MatchID", out var i) ? i.GetString() : null;
        if (id == null) return (true, null, "");
        // The map is on the match itself.
        var (ms, mb) = await RemoteGet($"https://glz-{_region}-1.{_shard}.a.pvp.net/core-game/v1/matches/{id}");
        string map = "";
        if (ms == 200)
        {
            try { using var md = JsonDocument.Parse(mb); map = md.RootElement.TryGetProperty("MapID", out var m) ? m.GetString() ?? "" : ""; } catch { }
        }
        return (true, id, map);
    }

    /// <summary>Most recent finished match, for when the live id was never caught.</summary>
    public async Task<string?> GetLatestMatchId()
    {
        if ((await EnsurePuuid()).Length == 0 || !LoadGameInfo()) return null;
        var (status, body) = await RemoteGet($"https://pd.{_shard}.a.pvp.net/match-history/v1/history/{Puuid}?startIndex=0&endIndex=1");
        if (status != 200) return null;
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("History", out var h) || h.GetArrayLength() == 0) return null;
        return h[0].TryGetProperty("MatchID", out var id) ? id.GetString() : null;
    }

    /// <summary>Full match record (kills with timestamps). Null until Riot has published it.</summary>
    public async Task<string?> GetMatchDetailsJson(string matchId)
    {
        if (!LoadGameInfo()) return null;
        var (status, body) = await RemoteGet($"https://pd.{_shard}.a.pvp.net/match-details/v1/matches/{matchId}");
        return status == 200 ? body : null;
    }
}
