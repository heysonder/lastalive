using System.IO;
using System.Text.Json;
using LastAlive.Core;

namespace LastAlive;

/// <summary>What the clips page needs to know about one clip. Saved next to it as .flick/&lt;name&gt;.json.</summary>
public class ClipInfo
{
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "kill";
    public string Map { get; set; } = "";
    public int Round { get; set; }
    public DateTime WhenUtc { get; set; }
    public double Duration { get; set; }
    public List<double> Kills { get; set; } = new();
    public List<double>? Band { get; set; }
    /// <summary>Set when this clip was made again by Re-cut last match.</summary>
    public DateTime? RecutUtc { get; set; }
}

/// <summary>A hotkey save that was cut while the match was still going.</summary>
public class ManualCut
{
    public DateTime Bookmark { get; set; }
    public string Name { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public double Duration { get; set; }
}

public class SessionInfo
{
    public string Id { get; set; } = "";
    public string Dir { get; set; } = "";
    public string Puuid { get; set; } = "";
    public string? MatchId { get; set; }
    public string? MapId { get; set; }
    public string Queue { get; set; } = "";
    public List<ManualCut> Cuts { get; set; } = new();
    public DateTime StartedUtc { get; set; }
    public DateTime EndedUtc { get; set; }
    public List<Segment> Segments { get; set; } = new();
    public string? AudioPath { get; set; }
    public DateTime? AudioStartUtc { get; set; }
    public List<DateTime> Bookmarks { get; set; } = new();
    public int Fps { get; set; }
    public Codec Codec { get; set; }
    public EncoderKind Encoder { get; set; }
    public int Qp { get; set; }
    public bool IsRange { get; set; }
    /// <summary>Seconds this PC's clock was ahead of real time while recording. Null until measured.</summary>
    public double? ClockAheadSeconds { get; set; }
}

/// <summary>Watches for a match, records it, then cuts the clips once Riot publishes the kill timeline.</summary>
public class Engine
{
    readonly Settings _s;
    readonly RiotClient _riot = new();
    readonly SemaphoreSlim _processing = new(1, 1);
    /// <summary>Session folders recorded but not cut yet. Pruning leaves them alone.</summary>
    readonly HashSet<string> _waiting = new();
    readonly object _bookmarkGate = new();
    string? _ffmpeg;
    bool _gaveUp;

    // live recording state
    SessionInfo? _session;
    string _lastRaw = "";
    int _presenceRows;
    AudioRecorder? _audio;
    VideoRecorder? _video;
    DisplayState? _display;
    List<EncoderKind>? _encoders;
    int _encoderIdx, _failures, _notInGameTicks, _tick;
    int _exporting;
    bool _inRange;
    string _queue = "";
    bool? _lastInMatch;

    public event Action<string, string, bool>? Status; // headline, detail, recording
    public event Action<string>? Log;
    public event Action? ClipsChanged;
    public event Action<int>? RecutFinished; // clips replaced, or -1 for a normal run

    public Engine(Settings s) { _s = s; }

    public bool Recording => _session != null;
    /// <summary>True while recording or cutting clips: not a moment to restart for an update.</summary>
    public bool Busy => _session != null || Volatile.Read(ref _exporting) > 0;
    public void Note(string message) => Say(message);
    string SessionsRoot => Path.Combine(_s.OutputFolder, ".sessions");

    void Say(string msg)
    {
        Log?.Invoke($"{DateTime.Now:HH:mm:ss}  {msg}");
        App.WriteLog(msg);
    }
    void SetStatus(string headline, string detail) => Status?.Invoke(headline, detail, _session != null);

    public async Task Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_ffmpeg == null && !await EnsureFfmpeg()) { await Task.Delay(30_000, ct); continue; }
                await Tick();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Say("Error: " + ex.Message); }
            try
            {
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(250, ct);
                    if (_session != null && _video != null && _video.Exited) break; // capture dropped: restart it now
                }
            }
            catch { break; }
        }
        if (_session != null) await StopSession(process: false);
    }

    async Task<bool> EnsureFfmpeg()
    {
        _ffmpeg = Ffmpeg.Find(_s);
        if (_ffmpeg != null) return true;
        try
        {
            SetStatus("Setting up", "Downloading ffmpeg (one time)…");
            _ffmpeg = await Ffmpeg.Download(m => SetStatus("Setting up", m));
            Say("ffmpeg installed.");
            return true;
        }
        catch (Exception ex)
        {
            Say(ex.Message + " — put ffmpeg.exe next to LastAlive.exe and it will be picked up.");
            SetStatus("ffmpeg missing", "Retrying in 30 s");
            return false;
        }
    }

    async Task Tick()
    {
        _tick++;
        bool? inGame; // null = couldn't tell this tick
        string idle;
        bool valorantUp = true;

        if (!RiotClient.RiotClientRunning)
        {
            _riot.Forget();
            inGame = false;
            valorantUp = false;
            idle = "Waiting for Valorant to open.";
        }
        else
        {
            Presence? p = null;
            bool failed = false;
            try { p = await _riot.GetPresence(); } catch { failed = true; }
            if (failed) { inGame = null; idle = "Waiting for Valorant to open."; valorantUp = false; }
            else if (p == null)
            {
                valorantUp = false;
                inGame = false;
                idle = "Waiting for Valorant to open.";
                if (_session != null && DisplayInfo.GameRunning)
                {
                    // Presence can stop answering mid-session. Ask Riot's match service instead, so the end of
                    // the match is still noticed and clips don't wait until Valorant is closed.
                    if (_tick % 3 == 0) { try { _lastInMatch = await _riot.InMatch(); } catch { _lastInMatch = null; } }
                    inGame = _lastInMatch == false ? false : null;
                    valorantUp = true;
                }
            }
            else
            {
                if (p.LoopState is "INGAME" or "PREGAME") _lastInMatch = null;
                else if (_session != null || _tick % 3 == 0)
                {
                    // Presence has claimed "menus" for minutes in the middle of a deathmatch. Riot's match
                    // service is the second opinion, so recording neither stops nor fails to start.
                    if (_tick % 3 == 0 || _lastInMatch == null) { try { _lastInMatch = await _riot.InMatch(); } catch { _lastInMatch = null; } }
                }
                if (_session != null && p.Raw != _lastRaw && _presenceRows < 3000)
                {
                    // What Riot says each moment of the match (state, score), on this PC's clock: a second
                    // record of when rounds end, for checking where clips land.
                    _lastRaw = p.Raw; _presenceRows++;
                    try { File.AppendAllText(Path.Combine(_session.Dir, "presence.log"), $"{DateTime.UtcNow:O}\t{p.Raw}\n"); } catch { }
                }
                if (p.Queue.Length > 0) { _queue = p.Queue; if (_session != null && _session.Queue.Length == 0) _session.Queue = p.Queue; }
                // The Range is always recorded so hotkey saves work there. Nothing is kept unless the key is pressed.
                _inRange = p.InRange;
                inGame = p.LoopState == "INGAME" || _lastInMatch == true;
                if (!inGame.Value && _session != null && _lastInMatch == null) inGame = null; // couldn't ask: don't end on presence alone
                idle = p.LoopState switch
                {
                    "PREGAME" => "Agent select. Recording starts when the match loads.",
                    _ => "In menus. Recording starts when a match loads.",
                };
            }
        }

        if (inGame == true)
        {
            _notInGameTicks = 0;
            if (_session == null) await StartSession();
            else await Supervise();
        }
        else if (_session != null)
        {
            _notInGameTicks += inGame == false ? 1 : 0;
            int unknownLimit = 30;
            if (inGame == null && _tick % unknownLimit == 0 && !DisplayInfo.GameRunning) _notInGameTicks = 99;
            if (_notInGameTicks >= 3) await StopSession(process: true);
            else await Supervise();
        }

        if (_session != null)
        {
            var d = _display;
            string shape = d == null ? "" : $", {d.Width} × {d.Height}";
            if (_gaveUp) SetStatus("Not recording", "Capture failed. See Activity for the error.");
            else SetStatus("REC", $"{_s.Fps} fps{shape}, {TimeSpan.FromSeconds(_video?.Seconds ?? 0):mm\\:ss} so far");
        }
        else if (Volatile.Read(ref _exporting) > 0) { /* processing owns the status line */ }
        else SetStatus(valorantUp ? "Ready" : "Waiting", idle);
    }

    async Task StartSession()
    {
        string id = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string dir = Path.Combine(SessionsRoot, id);
        Directory.CreateDirectory(dir);
        try { File.SetAttributes(SessionsRoot, File.GetAttributes(SessionsRoot) | FileAttributes.Hidden); } catch { }

        _lastRaw = ""; _presenceRows = 0;
        _session = new SessionInfo
        {
            Id = id, Dir = dir, Puuid = _riot.Puuid, StartedUtc = DateTime.UtcNow,
            Fps = _s.Fps, Codec = _s.Codec, Qp = _s.Qp, IsRange = _inRange, Queue = _queue,
        };
        var started = _session;
        _ = Task.Run(async () => started.ClockAheadSeconds = await ClockCheck.AheadSeconds());
        _lastInMatch = null;
        _encoders = null; _encoderIdx = 0; _failures = 0; _notInGameTicks = 0; _gaveUp = false;
        Say(_inRange ? $"In the Range. Recording; press {_s.ManualClipHotkey} to save a moment." : "Match detected. Recording.");

        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!);
            if (drive.AvailableFreeSpace < 30L << 30)
                Say($"Heads up: only {drive.AvailableFreeSpace >> 30} GB free on {drive.Name} A long match at high fps can need 20 GB+.");
        }
        catch { }

        if (_s.RecordAudio)
        {
            try
            {
                _audio = new AudioRecorder(Path.Combine(dir, "audio.wav"));
                _audio.Start();
            }
            catch (Exception ex)
            {
                Say("Audio capture failed, recording video only: " + ex.Message);
                _audio?.Dispose(); _audio = null;
            }
        }
        await StartSegment();
    }

    async Task StartSegment()
    {
        if (_session == null || _ffmpeg == null) return;
        var d = DisplayInfo.Current();
        _display = d;
        _encoders ??= await Ffmpeg.Candidates(_ffmpeg, _s, d.VendorId);
        var enc = _encoders[Math.Min(_encoderIdx, _encoders.Count - 1)];
        _session.Encoder = enc;
        string path = Path.Combine(_session.Dir, $"seg{_session.Segments.Count + 1:00}_{DateTime.Now:HHmmss}.mkv");
        _video = new VideoRecorder(_ffmpeg, FfmpegArgs.Record(new RecordOptions(d.AdapterIndex, d.OutputIndex, _s.Fps, enc, _s.Codec, _s.Qp, path)), path);
        Say($"Capturing {d.Describe()} at {_s.Fps} fps with {FfmpegArgs.EncoderName(enc, _s.Codec)}, GPU priority {_video.GpuPriority}.");
        if (d.RefreshHz > 0 && d.RefreshHz < _s.Fps)
            Say($"Your display runs at {d.RefreshHz} Hz, so {_s.Fps} fps will contain repeated frames.");
        if (enc == EncoderKind.X264)
            Say("No GPU encoder available — using CPU encoding, which costs in-game fps.");
    }

    void CloseSegment()
    {
        if (_session == null || _video == null || _display == null) return;
        if (_video.HasFrames && File.Exists(_video.OutputPath))
        {
            _session.Segments.Add(new Segment
            {
                Path = _video.OutputPath, StartUtc = _video.StartUtc, Duration = _video.Seconds,
                CapW = _display.Width, CapH = _display.Height, NativeW = _display.NativeWidth, NativeH = _display.NativeHeight,
                StretchDetected = _display.Stretched,
            });
        }
        else { try { File.Delete(_video.OutputPath); } catch { } }
        _video = null;
    }

    /// <summary>Keeps capture alive: a resolution change or alt-tab ends ffmpeg's capture, so start a new file.</summary>
    async Task Supervise()
    {
        if (_session == null) return;
        if (_session.MatchId == null && _tick % 3 == 0)
        {
            try
            {
                var cur = await _riot.GetCurrentMatch();
                if (cur != null) { _session.MatchId = cur.Value.id; if (cur.Value.mapId.Length > 0) _session.MapId = cur.Value.mapId; }
            }
            catch { }
            if (_session.Puuid.Length == 0) _session.Puuid = _riot.Puuid;
        }
        if (_video != null && !_video.Exited) { if (_video.Seconds > 5) _failures = 0; return; }

        string err0 = _video?.LastError ?? "";
        if (_video != null)
        {
            bool neverWorked = !_video.HasFrames;
            string err = _video.LastError;
            CloseSegment();
            if (neverWorked)
            {
                _failures++;
                if (_encoders != null && _encoderIdx < _encoders.Count - 1 && _failures >= 2)
                {
                    _encoderIdx++; _failures = 0;
                    Say($"Encoder failed ({err}). Trying {_encoders[_encoderIdx]}.");
                }
                else if (_failures == 1 || _failures % 10 == 0) Say("Capture didn't start: " + err);
            }
            else Say("Capture was interrupted (display changed) — continuing in a new file.");
        }
        if (_failures < 40) await StartSegment();
        else if (!_gaveUp)
        {
            _gaveUp = true;
            Say("Capture keeps failing, so this match isn't being recorded. Last error: " + err0);
        }
    }

    /// <summary>Marks "now" for a manual clip. False when nothing is being recorded.</summary>
    public bool Bookmark()
    {
        var s = _session; var v = _video; var a = _audio; var d = _display;
        if (s == null) return false;
        var now = DateTime.UtcNow;
        lock (_bookmarkGate) s.Bookmarks.Add(now);
        if (v != null && d != null && _ffmpeg != null)
        {
            Say($"Saved. Cutting the last {_s.ManualClipSeconds:0} s now.");
            _ = Task.Run(() => CutNow(s, v, a, d, now));
        }
        else Say($"Saved. The last {_s.ManualClipSeconds:0} s will be cut when this match ends.");
        return true;
    }

    /// <summary>Cuts a hotkey save straight away from the recording in progress, so it can be watched mid-match.</summary>
    async Task CutNow(SessionInfo s, VideoRecorder v, AudioRecorder? a, DisplayState d, DateTime mark)
    {
        Interlocked.Increment(ref _exporting);
        try
        {
            await Task.Delay(4000); // let the encoder put those seconds on disk
            if (_ffmpeg == null || !v.HasFrames || !File.Exists(v.OutputPath)) return; // cut when the match ends instead
            var seg = new Segment
            {
                Path = v.OutputPath, StartUtc = v.StartUtc, Duration = v.Seconds,
                CapW = d.Width, CapH = d.Height, NativeW = d.NativeWidth, NativeH = d.NativeHeight, StretchDetected = d.Stretched,
            };
            var loc = Timeline.Locate(new[] { seg }, mark.AddSeconds(-_s.ManualClipSeconds), mark, mark.AddSeconds(-1));
            if (loc == null) return;
            if (Aspect.Decide(_s.Aspect, seg).Kind == TransformKind.CropWide)
            {
                var (_, cd) = await Ffmpeg.Run(_ffmpeg, FfmpegArgs.CropDetect(seg.Path, loc.Offset), 30);
                int? picture = FfmpegArgs.ParseCropHeight(cd);
                if (picture != null) seg.HasBars = picture < seg.CapH * 0.9;
            }
            string map = s.IsRange ? "Range" : MatchData.MapNameOf(s.MapId ?? "");
            string name = $"{s.StartedUtc.ToLocalTime():yyyy-MM-dd_HH-mm}_{map}_MARK_{mark.ToLocalTime():HH-mm-ss}";
            string output = Path.Combine(_s.OutputFolder, name + ".mp4");
            Directory.CreateDirectory(_s.OutputFolder);
            string? audio = a?.StartUtc != null && File.Exists(a.Path) ? a.Path : null;
            double audioOffset = audio != null ? (loc.StartUtc - a!.StartUtc!.Value).TotalSeconds : 0;
            var transform = Aspect.Decide(_s.Aspect, seg);
            var (code, outp) = await Ffmpeg.Run(_ffmpeg, FfmpegArgs.Clip(seg.Path, loc.Offset, audio, audioOffset, loc.Duration, transform, s.Encoder, s.Codec, s.Qp, s.Fps, output, growing: true), 120);
            if (code != 0 && s.Encoder != EncoderKind.X264)
                (code, outp) = await Ffmpeg.Run(_ffmpeg, FfmpegArgs.Clip(seg.Path, loc.Offset, audio, audioOffset, loc.Duration, transform, EncoderKind.X264, s.Codec, s.Qp, s.Fps, output, growing: true), 120);
            if (code != 0) { Say($"Couldn't cut that save yet, it will be cut when the match ends: {Tail(outp)}"); return; }

            string metaDir = MetaDir();
            var info = new ClipInfo { Title = "Manual", Kind = "manual", Map = map, WhenUtc = loc.StartUtc, Duration = Math.Round(loc.Duration, 2) };
            try { File.WriteAllText(Path.Combine(metaDir, name + ".json"), JsonSerializer.Serialize(info, Json)); } catch { }
            await Ffmpeg.Run(_ffmpeg, FfmpegArgs.Thumbnail(output, loc.Duration / 2, Path.Combine(metaDir, name + ".jpg")), 60);
            lock (_bookmarkGate) s.Cuts.Add(new ManualCut { Bookmark = mark, Name = name, StartUtc = loc.StartUtc, Duration = loc.Duration });
            Say("Clip saved. It's on the Clips page now.");
            ClipsChanged?.Invoke();
        }
        catch (Exception ex) { Say("Couldn't cut that save yet, it will be cut when the match ends: " + ex.Message); }
        finally { Interlocked.Decrement(ref _exporting); }
    }

    string MetaDir()
    {
        string metaDir = Path.Combine(_s.OutputFolder, ".flick");
        Directory.CreateDirectory(metaDir);
        try { File.SetAttributes(metaDir, File.GetAttributes(metaDir) | FileAttributes.Hidden); } catch { }
        return metaDir;
    }

    async Task StopSession(bool process)
    {
        var s = _session;
        if (s == null) return;
        if (_video != null) await _video.Stop();
        if (_video != null && _video.Seconds > 10 && _video.Frames / _video.Seconds < _s.Fps * 0.5)
            Say(Admin.IsAdmin
                ? "The game left too little GPU for recording, so clips will stutter. Cap Valorant's frame rate (Video > General > Limit FPS), for example to your monitor's refresh rate."
                : "The game left too little GPU for recording, so clips will stutter. Turn on Smoother recording in Settings, or cap Valorant's frame rate (Video > General > Limit FPS). Lowering graphics doesn't help: Valorant just runs faster.");
        if (_video != null)
            Say($"Video: {_video.Seconds:0.0} s in the file over {(DateTime.UtcNow - _video.StartUtc).TotalSeconds:0.0} s of real time, {(_video.Seconds > 0 ? _video.Frames / _video.Seconds : 0):0} fps actually captured (asked for {_s.Fps}).");
        CloseSegment();
        if (_audio != null)
        {
            _audio.Dispose();
            // A line of evidence for sync problems: how much repair the audio needed.
            Say($"Audio: {_audio.Format}. Filled {_audio.FilledSeconds:0.0} s of gaps, trimmed {_audio.TrimmedSeconds:0.0} s"
                + (_audio.KeepAliveFailed ? ", keep-alive stream failed." : ".")
                + (_audio.Failed != null ? $" Audio stopped part way: {_audio.Failed}" : ""));
            if (_audio.StartUtc != null && File.Exists(_audio.Path)) { s.AudioPath = _audio.Path; s.AudioStartUtc = _audio.StartUtc; }
            _audio = null;
        }
        s.EndedUtc = DateTime.UtcNow;
        _session = null;
        // Valorant overwrites its log on every launch. Keep this match's copy for the debug file.
        try
        {
            using var src = new FileStream(RiotClient.GameLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = File.Create(Path.Combine(s.Dir, "ShooterGame.log"));
            src.CopyTo(dst);
        }
        catch { }
        Save(s);
        Say($"{(s.IsRange ? "Left the Range" : "Match over")}. {s.Segments.Sum(x => x.Duration) / 60:0.0} min recorded.");
        if (process)
        {
            lock (_waiting) _waiting.Add(s.Dir);
            _ = Task.Run(() => Process(s));
        }
    }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    void Save(SessionInfo s)
    {
        string json;
        lock (_bookmarkGate) json = JsonSerializer.Serialize(s, Json);
        try { File.WriteAllText(Path.Combine(s.Dir, "session.json"), json); } catch { }
    }

    public Task ReprocessLast() => Task.Run(async () =>
    {
        try
        {
            var dir = Directory.Exists(SessionsRoot)
                ? Directory.GetDirectories(SessionsRoot).OrderByDescending(d => d).FirstOrDefault(d => File.Exists(Path.Combine(d, "session.json")) && d != _session?.Dir)
                : null;
            if (dir == null) { Say("No saved match to re-cut yet."); return; }
            var s = JsonSerializer.Deserialize<SessionInfo>(File.ReadAllText(Path.Combine(dir, "session.json")))!;
            Say($"Re-cutting your last session ({s.StartedUtc.ToLocalTime():MMM d, h:mm tt}) with the current settings. Only that session's recording is still on disk.");
            await Process(s, recut: true);
        }
        catch (Exception ex) { Say("Re-cut failed: " + ex.Message); }
    });

    async Task<MatchData?> LoadMatch(SessionInfo s)
    {
        string cache = Path.Combine(s.Dir, "match.json");
        if (File.Exists(cache))
        {
            try { return MatchData.Parse(File.ReadAllText(cache)); } catch { }
        }
        // Riot publishes the match record shortly after the match ends.
        for (int attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                string? id = s.MatchId ?? await _riot.GetLatestMatchId();
                if (id != null)
                {
                    var json = await _riot.GetMatchDetailsJson(id);
                    if (json != null)
                    {
                        var m = MatchData.Parse(json);
                        var start = DateTimeOffset.FromUnixTimeMilliseconds(m.GameStartMillis).UtcDateTime;
                        bool ours = s.MatchId != null || (start > s.StartedUtc.AddMinutes(-10) && start < s.EndedUtc);
                        if (ours) // deathmatch records can come without rounds; a 200 is already the finished record
                        {
                            File.WriteAllText(cache, json);
                            return m;
                        }
                    }
                }
            }
            catch { }
            SetStatusIfIdle("Loading", "Waiting for Riot's match record…");
            await Task.Delay(8000);
        }
        return null;
    }

    void SetStatusIfIdle(string headline, string detail)
    {
        if (_session == null) Status?.Invoke(headline, detail, false);
    }

    async Task Process(SessionInfo s, bool recut = false)
    {
        await _processing.WaitAsync();
        Interlocked.Increment(ref _exporting);
        try
        {
            if (s.Segments.Count == 0) { Say("Nothing was captured for that match."); return; }
            if (_ffmpeg == null) return;
            Directory.CreateDirectory(_s.OutputFolder);
            SetStatusIfIdle("Processing", "Finding your kills…");

            bool allCut;
            lock (_bookmarkGate) allCut = s.Bookmarks.All(b => s.Cuts.Any(c => c.Bookmark == b));
            // Deathmatch without auto-clips only keeps hotkey saves. Once those are cut, Riot's record isn't needed.
            bool skipMatch = !recut && s.Queue == "deathmatch" && !_s.AutoClipDeathmatch && allCut;
            var match = s.IsRange || skipMatch ? null : await LoadMatch(s); // the Range has no match record
            if (s.IsRange && s.Bookmarks.Count == 0) { Say("Nothing was saved in the Range, so nothing is kept."); Prune(s); return; }
            string me = s.Puuid.Length > 0 ? s.Puuid : _riot.Puuid;
            string stamp = s.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd_HH-mm");
            string map = s.IsRange ? "Range" : match?.MapName ?? "Valorant";
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int made = 0;

            // Check once per recording whether Valorant drew black bars above and below the picture.
            foreach (var seg in s.Segments.Where(x => x.HasBars == null))
            {
                var (_, cd) = await Ffmpeg.Run(_ffmpeg, FfmpegArgs.CropDetect(seg.Path, seg.Duration / 2), 60);
                int? picture = FfmpegArgs.ParseCropHeight(cd);
                if (picture != null) seg.HasBars = picture < seg.CapH * 0.9;
            }
            Save(s);

            // Riot's kill times are on Riot's clock; the recording is on this PC's. Line them up.
            if (match != null && s.ClockAheadSeconds == null)
            {
                s.ClockAheadSeconds = await ClockCheck.AheadSeconds();
                Save(s);
            }
            if (match != null)
            {
                Say(s.ClockAheadSeconds is double ahead
                    ? Math.Abs(ahead) < 0.25 ? "This PC's clock matches real time."
                      : $"This PC's clock is {Math.Abs(ahead):0.0} s {(ahead > 0 ? "ahead of" : "behind")} real time. Kill times are corrected for it."
                    : "Couldn't reach a time server, so kill times assume this PC's clock is right.");
            }
            // Best: Valorant's own log says when each round started on this PC's clock. Otherwise fall back
            // to gameStartMillis, corrected for this PC's clock and the Shift setting.
            double? logSync = null;
            if (match != null)
            {
                try
                {
                    string copy = Path.Combine(s.Dir, "ShooterGame.log");
                    string? text = RiotClient.ReadShared(File.Exists(copy) ? copy : RiotClient.GameLogPath);
                    if (text != null)
                        logSync = GameLogSync.Offset(match, GameLogSync.RoundStarts(text, s.StartedUtc.AddMinutes(-5), s.EndedUtc.AddMinutes(2)));
                }
                catch { }
                Say(logSync is double k
                    ? $"Clips lined up with Valorant's round starts (Riot's times are {k:0.0} s behind this match)."
                    : _s.SyncOffsetSeconds != 0 ? $"No round starts in Valorant's log, so clips use your Shift of {_s.SyncOffsetSeconds:+0.0;-0.0} s."
                    : "No round starts in Valorant's log, so clips use Riot's match start.");
            }
            DateTime? gameStart = match == null ? null
                : DateTimeOffset.FromUnixTimeMilliseconds(match.GameStartMillis).UtcDateTime
                    .AddSeconds(logSync ?? (_s.SyncOffsetSeconds + (s.ClockAheadSeconds ?? 0)));
            DateTime Wall(long ms) => gameStart!.Value.AddMilliseconds(ms);

            bool hasRounds = match != null && !match.HasRespawns; // deathmatch and other respawn modes have no rounds worth showing
            var jobs = new List<(DateTime start, DateTime end, DateTime anchor, string name, ClipPlan plan)>();
            if (match != null)
            {
                var plans = ClipPlanner.Plan(match, me, _s);
                if (match.Queue == "deathmatch" && !_s.AutoClipDeathmatch)
                    Say($"Deathmatch: only your manual saves are kept ({s.Bookmarks.Count}).");
                else
                    Say($"{map}: {plans.Count(p => p.Kind == ClipKind.Kill)} kill clip(s), {plans.Count(p => p.Kind == ClipKind.Clutch)} clutch(es).");
                foreach (var p in plans)
                    jobs.Add((Wall(p.StartMs), Wall(p.EndMs), Wall(p.AnchorMs),
                        hasRounds ? $"{stamp}_{map}_R{p.Round + 1:00}_{p.Label}" : $"{stamp}_{map}_{p.Label}", p));
            }
            else if (skipMatch) Say("Deathmatch: your saves were cut during the match.");
            else if (!s.IsRange) Say("Couldn't get the match record from Riot, so there's no kill timeline. Keeping the full recording instead.");

            string metaDir = MetaDir();
            foreach (var b in s.Bookmarks)
            {
                ManualCut? done;
                lock (_bookmarkGate) done = s.Cuts.FirstOrDefault(c => c.Bookmark == b);
                if (done != null && !recut)
                {
                    // Cut mid-match already. Now that the kills are known, mark them on it.
                    if (gameStart != null) AddKills(done, match!, me, gameStart.Value, metaDir);
                    continue;
                }
                DateTime from = b.AddSeconds(-_s.ManualClipSeconds), to = b; // ends at the key press, so the confirmation sound isn't in the clip
                // A hotkey save still knows which kills happened inside it.
                var plan = gameStart == null
                    ? ClipPlanner.Manual(null, me, 0, 0)
                    : ClipPlanner.Manual(match, me, (long)(from - gameStart.Value).TotalMilliseconds, (long)(to - gameStart.Value).TotalMilliseconds);
                jobs.Add((from, to, b.AddSeconds(-1), done?.Name ?? $"{stamp}_{map}_MARK_{b.ToLocalTime():HH-mm-ss}", plan));
            }

            int n = 0;
            foreach (var j in jobs)
            {
                n++;
                SetStatusIfIdle("Processing", $"Cutting clip {n} of {jobs.Count}…");
                var loc = Timeline.Locate(s.Segments, j.start, j.end, j.anchor);
                if (loc == null) { Say($"Skipped {j.name}: that moment wasn't captured."); continue; }
                string name = j.name;
                for (int k = 2; !used.Add(name); k++) name = $"{j.name}_{k}";
                string output = Path.Combine(_s.OutputFolder, name + ".mp4");
                var transform = Aspect.Decide(_s.Aspect, loc.Segment);
                string? audio = s.AudioPath != null && File.Exists(s.AudioPath) ? s.AudioPath : null;
                double audioOffset = audio != null ? (loc.StartUtc - s.AudioStartUtc!.Value).TotalSeconds : 0;

                var (code, outp) = await Ffmpeg.Run(_ffmpeg, FfmpegArgs.Clip(loc.Segment.Path, loc.Offset, audio, audioOffset, loc.Duration,
                    transform, s.Encoder, s.Codec, s.Qp, s.Fps, output));
                if (code != 0 && s.Encoder != EncoderKind.X264)
                    (code, outp) = await Ffmpeg.Run(_ffmpeg, FfmpegArgs.Clip(loc.Segment.Path, loc.Offset, audio, audioOffset, loc.Duration,
                        transform, EncoderKind.X264, s.Codec, s.Qp, s.Fps, output));
                if (code != 0) { Say($"Couldn't cut {name}: {Tail(outp)}"); continue; }
                made++;

                const double lead = 0; // cuts are frame-accurate, so clip time zero is exactly the requested moment
                double length = loc.Duration + lead;
                double At(long ms) => Math.Round(Math.Clamp((Wall(ms) - loc.StartUtc).TotalSeconds + lead, 0, length), 2);
                var info = new ClipInfo
                {
                    Title = j.plan.Title, Kind = j.plan.Kind.ToString().ToLowerInvariant(), Map = map,
                    Round = hasRounds && j.plan.Round >= 0 ? j.plan.Round + 1 : 0,
                    WhenUtc = loc.StartUtc, Duration = Math.Round(length, 2),
                    Kills = gameStart == null ? new() : j.plan.KillsMs.Select(At).ToList(),
                    RecutUtc = recut ? DateTime.UtcNow : null,
                };
                if (gameStart != null && j.plan.BandStartMs != null && j.plan.BandEndMs != null)
                    info.Band = new() { At(j.plan.BandStartMs.Value), At(j.plan.BandEndMs.Value) };
                try { File.WriteAllText(Path.Combine(metaDir, name + ".json"), JsonSerializer.Serialize(info, Json)); } catch { }
                double thumbAt = info.Kills.Count > 0 ? Math.Max(0, info.Kills[0] - 0.4) : length / 2;
                await Ffmpeg.Run(_ffmpeg, FfmpegArgs.Thumbnail(output, thumbAt, Path.Combine(metaDir, name + ".jpg")), 60);
                ClipsChanged?.Invoke();
            }

            if (_s.KeepFullMatch || (match == null && !s.IsRange && !skipMatch))
            {
                for (int i = 0; i < s.Segments.Count; i++)
                {
                    var seg = s.Segments[i];
                    SetStatusIfIdle("Processing", "Saving the full match…");
                    string name = $"{stamp}_{map}_FULL" + (s.Segments.Count > 1 ? $"_part{i + 1}" : "");
                    string? audio = s.AudioPath != null && File.Exists(s.AudioPath) ? s.AudioPath : null;
                    double audioOffset = audio != null ? (seg.StartUtc - s.AudioStartUtc!.Value).TotalSeconds : 0;
                    var (code, outp) = await Ffmpeg.Run(_ffmpeg, FfmpegArgs.FullMatch(seg.Path, audio, audioOffset,
                        Aspect.Decide(_s.Aspect, seg), s.Codec, Path.Combine(_s.OutputFolder, name + ".mp4")), 1800);
                    if (code != 0) Say($"Couldn't save {name}: {Tail(outp)}");
                }
                ClipsChanged?.Invoke();
            }

            Say(recut ? $"Re-cut done. {made} clip(s) from your last session were replaced; they are tagged Re-cut on the Clips page."
                : made > 0 ? $"Saved {made} clip(s) to {_s.OutputFolder}" : "No clips from that match.");
            RecutFinished?.Invoke(recut ? made : -1);
            Prune(s);
        }
        catch (Exception ex) { Say("Processing failed: " + ex.Message); }
        finally
        {
            lock (_waiting) _waiting.Remove(s.Dir);
            Interlocked.Decrement(ref _exporting);
            _processing.Release();
        }
    }

    void AddKills(ManualCut cut, MatchData match, string me, DateTime gameStart, string metaDir)
    {
        try
        {
            string side = Path.Combine(metaDir, cut.Name + ".json");
            var info = File.Exists(side) ? JsonSerializer.Deserialize<ClipInfo>(File.ReadAllText(side)) ?? new ClipInfo() : new ClipInfo();
            long fromMs = (long)(cut.StartUtc - gameStart).TotalMilliseconds, toMs = fromMs + (long)(cut.Duration * 1000);
            var plan = ClipPlanner.Manual(match, me, fromMs, toMs);
            info.Title = plan.Title;
            info.Kills = plan.KillsMs.Select(ms => Math.Round(Math.Clamp((ms - fromMs) / 1000.0, 0, cut.Duration), 2)).ToList();
            if (!match.HasRespawns && plan.Round >= 0) info.Round = plan.Round + 1;
            File.WriteAllText(side, JsonSerializer.Serialize(info, Json));
            ClipsChanged?.Invoke();
        }
        catch { }
    }

    static string Tail(string s)
    {
        s = s.Trim();
        return s.Length > 300 ? s[^300..] : s;
    }

    /// <summary>Raw recordings are big. Keep only the newest few so "Re-cut last match" still works.</summary>
    void Prune(SessionInfo justProcessed)
    {
        try
        {
            if (!Directory.Exists(SessionsRoot)) return;
            int keep = Math.Max(0, _s.KeepSessions);
            var dirs = Directory.GetDirectories(SessionsRoot).OrderByDescending(d => d).ToList();
            foreach (var d in dirs.Skip(keep))
            {
                if (d == _session?.Dir) continue;
                lock (_waiting) if (_waiting.Contains(d)) continue;
                try { Directory.Delete(d, true); } catch { }
            }
        }
        catch { }
    }
}
