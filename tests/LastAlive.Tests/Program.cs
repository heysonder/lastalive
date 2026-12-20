using System.Diagnostics;
using System.Text.Json;
using LastAlive.Core;

int failed = 0;
void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) failed++; }

// ---- synthetic match: me + 4 mates (Blue) vs 5 (Red) ----
string[] blue = { "me", "b1", "b2", "b3", "b4" };
string[] red = { "r1", "r2", "r3", "r4", "r5" };
object K(long round0, long rt, string killer, string victim) => new { gameTime = round0 + rt, roundTime = rt, killer, victim };
object Rnd(int n, string win, string result, long plant, long defuse, params object[] kills) => new
{
    roundNum = n, roundResult = result, winningTeam = win, plantRoundTime = plant, defuseRoundTime = defuse,
    playerStats = new[] { new { subject = "x", kills } },
};
var matchObj = new
{
    matchInfo = new { matchId = "m1", mapId = "/Game/Maps/Triad/Triad", queueID = "competitive", gameStartMillis = 1_700_000_000_000L },
    players = blue.Select(p => new { subject = p, teamId = "Blue" }).Concat(red.Select(p => new { subject = p, teamId = "Red" })),
    roundResults = new[]
    {
        // R0: two kills 3 s apart, then one 40 s later -> a 2K and a 1K
        Rnd(0, "Blue", "Eliminated", 0, 0,
            K(100_000, 20_000, "me", "r1"), K(100_000, 23_000, "me", "r2"), K(100_000, 63_000, "me", "r3"),
            K(100_000, 70_000, "b1", "r4"), K(100_000, 75_000, "b1", "r5")),
        // R1: 1v3 clutch won by defuse; one early kill of mine sits outside the clutch
        Rnd(1, "Blue", "Bomb defused", 40_000, 95_000,
            K(300_000, 10_000, "me", "r1"), K(300_000, 30_000, "r2", "b1"), K(300_000, 31_000, "r2", "b2"),
            K(300_000, 32_000, "b3", "r5"), K(300_000, 40_000, "r3", "b3"), K(300_000, 50_000, "r3", "b4"),
            K(300_000, 60_000, "me", "r2"), K(300_000, 70_000, "me", "r3")),
        // R2: last alive but the round is lost -> no clutch, kill clip only
        Rnd(2, "Red", "Eliminated", 0, 0,
            K(500_000, 10_000, "r1", "b1"), K(500_000, 11_000, "r1", "b2"), K(500_000, 12_000, "r1", "b3"),
            K(500_000, 13_000, "r1", "b4"), K(500_000, 20_000, "me", "r1"), K(500_000, 25_000, "r2", "me")),
        // R3: ace
        Rnd(3, "Blue", "Eliminated", 0, 0,
            K(700_000, 10_000, "me", "r1"), K(700_000, 12_000, "me", "r2"), K(700_000, 15_000, "me", "r3"),
            K(700_000, 18_000, "me", "r4"), K(700_000, 22_000, "me", "r5")),
    },
};
var match = MatchData.Parse(JsonSerializer.Serialize(matchObj));
Check(match.MapName == "Haven" && match.Rounds.Count == 4 && match.TeamOf.Count == 10, "parse match");

var s = new Settings();
var plans = ClipPlanner.Plan(match, "me", s);
foreach (var p in plans) Console.WriteLine($"   R{p.Round} {p.Label} {p.StartMs}-{p.EndMs}");
Check(plans.Count(p => p.Round == 0) == 2 && plans.Any(p => p.Round == 0 && p.Label == "2K") && plans.Any(p => p.Round == 0 && p.Label == "1K"), "R0 merges close kills, splits far ones");
var two = plans.First(p => p.Label == "2K");
Check(two.StartMs == 120_000 - 5000 && two.EndMs == 123_000 + 4000, "kill buffers");
var clutch = plans.SingleOrDefault(p => p.Kind == ClipKind.Clutch);
Check(clutch != null && clutch.Round == 1 && clutch.Label == "CLUTCH_1v3", "R1 is a 1v3 clutch");
Check(clutch != null && clutch.StartMs == 350_000 - 3000 && clutch.EndMs == 395_000 + 5000, "clutch runs from last-alive to the defuse");
Check(plans.Count(p => p.Round == 1) == 2 && plans.Any(p => p.Round == 1 && p.Label == "1K"), "kills inside the clutch fold into it; early kill stays separate");
Check(plans.Count(p => p.Round == 2) == 1 && plans.All(p => !(p.Round == 2 && p.Kind == ClipKind.Clutch)), "lost round is not a clutch");
Check(plans.Any(p => p.Round == 3 && p.Label == "ACE"), "ace label");
s.MinClutchEnemies = 4;
Check(ClipPlanner.Plan(match, "me", s).All(p => p.Kind != ClipKind.Clutch), "min clutch size respected");
s = new Settings { ClipKills = false };
Check(ClipPlanner.Plan(match, "me", s).Count == 1, "clutches only");
s = new Settings { MinKillsPerClip = 2 };
Check(ClipPlanner.Plan(match, "me", s).Where(p => p.Kind == ClipKind.Kill).All(p => p.Label != "1K"), "min kills per clip");

// ---- deathmatch is manual-only unless switched on ----
var dm = MatchData.Parse(JsonSerializer.Serialize(new
{
    matchInfo = new { matchId = "d", mapId = "/Game/Maps/Ascent/Ascent", queueID = "deathmatch", gameStartMillis = 1L },
    players = new[] { "me", "a", "b" }.Select(p => new { subject = p, teamId = p }),
    roundResults = new[] { Rnd(0, "", "", 0, 0, K(0, 10_000, "me", "a"), K(0, 12_000, "me", "b"), K(0, 60_000, "a", "me"), K(0, 90_000, "me", "a")) },
}));
Check(ClipPlanner.Plan(dm, "me", new Settings()).Count == 0, "deathmatch: no automatic clips");
Check(ClipPlanner.Manual(dm, "me", 5_000, 35_000).Title == "Manual, 2K", "deathmatch: manual save still finds its kills");
var dmOn = ClipPlanner.Plan(dm, "me", new Settings { AutoClipDeathmatch = true });
Check(dmOn.Count == 2 && dmOn.All(p => p.Kind == ClipKind.Kill), "deathmatch auto-clip on: kills, never clutches");

// ---- aspect decisions ----
var seg = new Segment { CapW = 1440, CapH = 1080, NativeW = 1920, NativeH = 1080, StretchDetected = true, Duration = 60, StartUtc = DateTime.UtcNow };
Check(Aspect.Decide(AspectMode.Native, seg).Kind == TransformKind.None, "native keeps 4:3");
var st = Aspect.Decide(AspectMode.Stretched, seg);
Check(st is { Kind: TransformKind.Stretch, Width: 1920, Height: 1080 }, "stretched -> 1920x1080");
Check(Aspect.Decide(AspectMode.Wide, seg) is { Kind: TransformKind.CropWide, Width: 1920, Height: 1080, CropHeight: 810 }, "wide crops bars: 1440x810 -> 1920x1080");
seg.HasBars = false;
Check(Aspect.Decide(AspectMode.Wide, seg).Kind == TransformKind.None, "wide leaves a frame without bars alone");
seg.HasBars = null;
var wide = new Segment { CapW = 1920, CapH = 1080, NativeW = 2560, NativeH = 1440 };
Check(Aspect.Decide(AspectMode.Stretched, wide).Kind == TransformKind.None && Aspect.Decide(AspectMode.Wide, wide).Kind == TransformKind.None, "16:9 on 16:9 untouched");
var uhd = new Segment { CapW = 1440, CapH = 1080, NativeW = 2560, NativeH = 1440 };
Check(Aspect.Decide(AspectMode.Stretched, uhd) is { Width: 1920, Height: 1080 }, "stretch follows the monitor's shape, not its pixel count");

// ---- kill times carried on plans; hotkey saves know their kills ----
var allPlans = ClipPlanner.Plan(match, "me", new Settings());
var cl = allPlans.Single(p => p.Kind == ClipKind.Clutch);
Check(cl.KillsMs.SequenceEqual(new long[] { 360_000, 370_000 }) && cl.BandStartMs == 350_000 && cl.BandEndMs == 395_000 && cl.Title == "Clutch 1v3", "clutch carries its kills and span");
Check(allPlans.First(p => p.Label == "ACE") is { Title: "Ace", KillsMs.Count: 5 }, "ace carries five kills");
var man = ClipPlanner.Manual(match, "me", 110_000, 140_000);
Check(man.Title == "Manual, 2K" && man.Round == 0 && man.KillsMs.Count == 2, "hotkey save finds the kills inside it");
Check(ClipPlanner.Manual(null, "me", 0, 30_000).Title == "Manual" && ClipPlanner.Manual(match, "me", 0, 30_000).Title == "Manual", "hotkey save with no kills");
Check(FfmpegArgs.ParseCropHeight("x crop=1440:1080:0:0\n[c] crop=1440:810:0:136") == 810 && FfmpegArgs.ParseCropHeight("nothing") == null, "parse cropdetect");

// ---- timeline ----
var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var segs = new List<Segment> { new() { Path = "a", StartUtc = t0, Duration = 100 }, new() { Path = "b", StartUtc = t0.AddSeconds(105), Duration = 100 } };
var loc = Timeline.Locate(segs, t0.AddSeconds(95), t0.AddSeconds(110), t0.AddSeconds(98));
Check(loc != null && loc.Segment.Path == "a" && Math.Abs(loc.Offset - 95) < 0.01 && Math.Abs(loc.Duration - 5) < 0.01, "clip clamps to its segment");
Check(Timeline.Locate(segs, t0.AddSeconds(300), t0.AddSeconds(310), t0.AddSeconds(305)) == null, "clip outside recording is dropped");

// ---- syncing Riot's kill times with Valorant's round starts ----
{
    // Shaped like a real swiftplay match: buy phase opens (local time 0), then play starts (45 or 30).
    var gsU = new DateTime(2026, 12, 20, 7, 56, 18, 804, DateTimeKind.Utc);
    double[] riotStarts = { 55.068, 139.255, 211.751, 273.508 }, buy = { 45, 30, 30, 30 };
    const double SyncK = 49.1;
    var sb = new System.Text.StringBuilder("[2026.12.20-07.40.00:000][  1]LogShooterGameState: Warning: Gameplay started at local time 4.2 (server time 4.3)\n");
    for (int i = 0; i < riotStarts.Length; i++)
    {
        var play = gsU.AddSeconds(riotStarts[i] + SyncK);
        string L(DateTime t, double local) => $"[{t:yyyy.MM.dd-HH.mm.ss}:{t.Millisecond:000}][{i,3}]LogShooterGameState: Warning: Gameplay started at local time {local:0.000000} (server time 1.0)\n";
        sb.Append(L(play.AddSeconds(-buy[i]), 0)).Append("[x] other line\n").Append(L(play, buy[i] + 0.15));
    }
    var sm = new MatchData { GameStartMillis = new DateTimeOffset(gsU).ToUnixTimeMilliseconds() };
    for (int i = 0; i < riotStarts.Length; i++)
        sm.Rounds.Add(new Round { Number = i, Kills = { new Kill((long)((riotStarts[i] + 20) * 1000), 20_000, "a", "b") } });
    var starts = GameLogSync.RoundStarts(sb.ToString(), gsU, gsU.AddHours(1));
    Check(starts.Count == 4, "round starts: play lines only, inside the session");
    var off = GameLogSync.Offset(sm, starts);
    Check(off is double o && Math.Abs(o - SyncK) < 0.01, $"log sync finds the offset ({off})");
    Check(GameLogSync.Offset(sm, starts.Take(1).ToList()) == null, "log sync needs two rounds");
    var dmMatch = new MatchData { GameStartMillis = sm.GameStartMillis, Rounds = { new Round { Kills = { new Kill(110_000, 5_000, "a", "b"), new Kill(150_000, 45_000, "a", "b") } } } };
    Check(GameLogSync.Offset(dmMatch, starts) == null, "deathmatch falls back");

    // Optional: a real debug export, for checking against an actual match.
    string? real = Environment.GetEnvironmentVariable("LASTALIVE_SYNC_DIR");
    if (real != null)
    {
        var rm = MatchData.Parse(File.ReadAllText(Path.Combine(real, "match.json")));
        var rs = GameLogSync.RoundStarts(File.ReadAllText(Path.Combine(real, "ShooterGame.log")), DateTime.MinValue, DateTime.MaxValue);
        Console.WriteLine($"real: {rs.Count} round starts, offset {GameLogSync.Offset(rm, rs)}");
    }
}

// ---- real ffmpeg: cut clips from a synthetic 1440x1080 master ----
string ff = args.Length > 0 ? args[0] : "ffmpeg";
string dir = Path.Combine(Path.GetTempPath(), "lastalive-test-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(dir);
int Run(string exe, IEnumerable<string> a, out string output)
{
    var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true };
    foreach (var x in a) psi.ArgumentList.Add(x);
    using var p = Process.Start(psi)!;
    var err = p.StandardError.ReadToEndAsync();
    output = p.StandardOutput.ReadToEnd() + err.Result;
    p.WaitForExit();
    return p.ExitCode;
}
string master = Path.Combine(dir, "seg.mkv"), wav = Path.Combine(dir, "audio.wav");
var mk = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=1440x810:r=60:d=20,pad=1440:1080:0:135:black" };
mk.AddRange(FfmpegArgs.EncoderArgs(EncoderKind.X264, Codec.H264, 23, 60, live: true));
mk.AddRange(new[] { "-g", "300", "-keyint_min", "300", "-sc_threshold", "0" }); // keyframes 5 s apart
mk.AddRange(new[] { "-f", "matroska", master });
Check(Run(ff, mk, out var o1) == 0, "make master " + o1.Trim());
Check(Run(ff, new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=25", "-ac", "2", "-c:a", "pcm_f32le", wav }, out _) == 0, "make audio");

seg = new Segment { Path = master, CapW = 1440, CapH = 1080, NativeW = 1920, NativeH = 1080, StretchDetected = true, Duration = 20 };
(string w, string h, string dar, double dur, bool audio) Info(string f)
{
    Run("ffprobe", new[] { "-v", "error", "-show_entries", "stream=codec_type,width,height,display_aspect_ratio:format=duration", "-of", "json", f }, out var js);
    using var d = JsonDocument.Parse(js);
    var streams = d.RootElement.GetProperty("streams").EnumerateArray().ToList();
    var v = streams.First(x => x.GetProperty("codec_type").GetString() == "video");
    return (v.GetProperty("width").ToString(), v.GetProperty("height").ToString(),
        v.TryGetProperty("display_aspect_ratio", out var da) ? da.GetString() ?? "" : "",
        double.Parse(d.RootElement.GetProperty("format").GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
        streams.Any(x => x.GetProperty("codec_type").GetString() == "audio"));
}
Run(ff, FfmpegArgs.CropDetect(master, 5), out var cd);
Check(FfmpegArgs.ParseCropHeight(cd) is >= 806 and <= 814, "bars detected on the letterboxed master: " + FfmpegArgs.ParseCropHeight(cd));
foreach (var mode in new[] { AspectMode.Native, AspectMode.Stretched, AspectMode.Wide })
{
    string outp = Path.Combine(dir, $"clip_{mode}.mp4");
    var a = FfmpegArgs.Clip(master, 6.3, wav, 8.3, 9, Aspect.Decide(mode, seg), EncoderKind.X264, Codec.H264, 19, 60, outp);
    int code = Run(ff, a, out var o);
    var i = code == 0 ? Info(outp) : default;
    Console.WriteLine($"   {mode}: {i.w}x{i.h} dar={i.dar} dur={i.dur:0.00} audio={i.audio} {o.Trim()}");
    Run("ffprobe", new[] { "-v", "error", "-show_entries", "stream=start_time", "-of", "csv=p=0", outp }, out var starts);
    var st0 = starts.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => double.Parse(x.Trim().TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).ToList();
    Check(st0.Count == 2 && st0.All(x => Math.Abs(x) < 0.05) && i.dur < 9.15, $"{mode}: video and audio both start at zero ({string.Join(" / ", st0)}), length {i.dur:0.00}");
    string wantW = mode == AspectMode.Native ? "1440" : "1920";
    Check(code == 0 && i.w == wantW && i.h == "1080" && i.audio && i.dur is > 8.5 and < 10.5, $"export {mode}");
}
string noAudio = Path.Combine(dir, "clip_noaudio.mp4");
Check(Run(ff, FfmpegArgs.Clip(master, 2, null, 0, 5, Aspect.Decide(AspectMode.Native, seg), EncoderKind.X264, Codec.H264, 19, 60, noAudio), out _) == 0 && !Info(noAudio).audio, "export without audio");
string full = Path.Combine(dir, "full.mp4");
string wideClip = Path.Combine(dir, "clip_Wide.mp4");
Run(ff, FfmpegArgs.CropDetect(wideClip, 2), out var cd2);
Check(FfmpegArgs.ParseCropHeight(cd2) is >= 1076, "wide clip has no bars left: " + FfmpegArgs.ParseCropHeight(cd2));
string thumb = Path.Combine(dir, "t.jpg");
Check(Run(ff, FfmpegArgs.Thumbnail(wideClip, 3, thumb), out _) == 0 && new FileInfo(thumb).Length > 1000, "thumbnail");
Check(Run(ff, FfmpegArgs.FullMatch(master, wav, 2, Aspect.Decide(AspectMode.Stretched, seg), Codec.H264, full), out var o3) == 0 && Info(full) is { w: "1440", dar: "16:9", audio: true }, "full match keeps pixels, flags 16:9 " + o3.Trim());

// ---- hotkey save mid-match: cut from a recording that is still being written ----
string live = Path.Combine(dir, "live.mkv"), liveWav = Path.Combine(dir, "live.wav"), liveClip = Path.Combine(dir, "live.mp4");
File.Copy(wav, liveWav);
using (var fs = new FileStream(liveWav, FileMode.Open)) // what NAudio leaves mid-recording: no sizes in the header
{
    var bytes = new byte[fs.Length]; fs.ReadExactly(bytes);
    int data = 12; while (data < bytes.Length - 8 && System.Text.Encoding.ASCII.GetString(bytes, data, 4) != "data") data += 8 + BitConverter.ToInt32(bytes, data + 4);
    fs.Position = 4; fs.Write(new byte[4]); fs.Position = data + 4; fs.Write(new byte[4]);
}
var writer = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-re", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=60:d=40" };
writer.AddRange(FfmpegArgs.EncoderArgs(EncoderKind.X264, Codec.H264, 23, 60, live: true));
writer.AddRange(new[] { "-cluster_time_limit", "1000", "-f", "matroska", live });
var wpsi = new ProcessStartInfo(ff) { RedirectStandardInput = true, RedirectStandardError = true };
foreach (var x in writer) wpsi.ArgumentList.Add(x);
using (var wp = Process.Start(wpsi)!)
{
    Thread.Sleep(12_000);
    var liveSeg = new Segment { Path = live, CapW = 640, CapH = 360, NativeW = 640, NativeH = 360, Duration = 12 };
    int lc = Run(ff, FfmpegArgs.Clip(live, 3, liveWav, 3, 6, Aspect.Decide(AspectMode.Native, liveSeg), EncoderKind.X264, Codec.H264, 19, 60, liveClip, growing: true), out var lo);
    bool stillRunning = !wp.HasExited;
    try { wp.Kill(); } catch { }
    var li = lc == 0 ? Info(liveClip) : default;
    Check(lc == 0 && stillRunning && li.audio && li.dur is > 5.8 and < 6.3, $"cut while recording: dur={li.dur:0.00} audio={li.audio} {lo.Trim()}");
}

var rec = string.Join(' ', FfmpegArgs.Record(new RecordOptions(0, 1, 240, EncoderKind.Nvenc, Codec.H264, 19, "out.mkv")));
Console.WriteLine("   " + rec);
Check(rec.Contains("ddagrab=output_idx=1:framerate=240:draw_mouse=0") && rec.Contains("h264_nvenc") && rec.Contains("-g 240") && !rec.Contains("init_hw_device"), "record args");

Directory.Delete(dir, true);
Console.WriteLine(failed == 0 ? "\nALL PASSED" : $"\n{failed} FAILED");
return failed;
