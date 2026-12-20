using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using LastAlive.Core;

namespace LastAlive;

public static class Ffmpeg
{
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);

    /// <summary>
    /// An uncapped game takes the whole GPU and the capture only gets frames in between (seconds of nothing).
    /// Ask Windows to schedule the recorder's GPU work ahead of the game, as OBS does. Realtime needs admin; high doesn't.
    /// </summary>
    public static string RaiseGpuPriority(Process p)
    {
        try
        {
            int rt = D3DKMTSetProcessSchedulingPriorityClass(p.Handle, 5);
            if (rt == 0) return "realtime";
            int hi = D3DKMTSetProcessSchedulingPriorityClass(p.Handle, 4);
            if (hi == 0) return "high";
            int above = D3DKMTSetProcessSchedulingPriorityClass(p.Handle, 3);
            if (above == 0) return "above normal";
            return $"normal (Windows refused: 0x{rt:X8}, 0x{hi:X8}, 0x{above:X8})";
        }
        catch (Exception ex) { return "normal (" + ex.Message + ")"; }
    }

    static readonly string[] DownloadUrls =
    {
        "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip",
    };

    public static string LocalCopy => Path.Combine(App.DataDir, "ffmpeg", "ffmpeg.exe");

    public static string? Find(Settings s)
    {
        if (s.FfmpegPath.Length > 0 && File.Exists(s.FfmpegPath)) return s.FfmpegPath;
        string beside = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(beside)) return beside;
        if (File.Exists(LocalCopy)) return LocalCopy;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    /// <summary>First run only: fetches a standard ffmpeg build and keeps just ffmpeg.exe.</summary>
    public static async Task<string> Download(Action<string> status)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalCopy)!);
        string zip = LocalCopy + ".zip";
        Exception? last = null;
        foreach (var url in DownloadUrls)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
                using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                res.EnsureSuccessStatusCode();
                long total = res.Content.Headers.ContentLength ?? 0, got = 0;
                await using (var src = await res.Content.ReadAsStreamAsync())
                await using (var dst = File.Create(zip))
                {
                    var buf = new byte[1 << 16];
                    int n, lastPct = -1;
                    while ((n = await src.ReadAsync(buf)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n));
                        got += n;
                        int pct = total > 0 ? (int)(got * 100 / total) : 0;
                        if (pct != lastPct) { lastPct = pct; status($"Downloading ffmpeg… {pct}%"); }
                    }
                }
                using (var archive = ZipFile.OpenRead(zip))
                {
                    var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException("ffmpeg.exe missing from archive");
                    entry.ExtractToFile(LocalCopy, true);
                }
                File.Delete(zip);
                return LocalCopy;
            }
            catch (Exception ex) { last = ex; }
        }
        throw new InvalidOperationException("Couldn't download ffmpeg: " + last?.Message);
    }

    public static async Task<(int code, string output)> Run(string exe, IEnumerable<string> args, int timeoutSeconds = 600)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        ChildJob.Adopt(p);
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        var err = p.StandardError.ReadToEndAsync();
        var std = p.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, (await std) + (await err));
    }

    static readonly Dictionary<(EncoderKind, Codec), bool> ProbeCache = new();

    public static async Task<bool> Works(string exe, EncoderKind e, Codec c)
    {
        lock (ProbeCache) if (ProbeCache.TryGetValue((e, c), out var known)) return known;
        var (code, _) = await Run(exe, FfmpegArgs.Probe(e, c), 30);
        lock (ProbeCache) ProbeCache[(e, c)] = code == 0;
        return code == 0;
    }

    /// <summary>Encoders to try, best first. Software x264 is always the last resort.</summary>
    public static async Task<List<EncoderKind>> Candidates(string exe, Settings s, uint vendorId)
    {
        var order = new List<EncoderKind>();
        if (s.Encoder != EncoderKind.Auto) order.Add(s.Encoder);
        order.Add(vendorId switch { 0x10DE => EncoderKind.Nvenc, 0x1002 => EncoderKind.Amf, 0x8086 => EncoderKind.Qsv, _ => EncoderKind.Nvenc });
        order.AddRange(new[] { EncoderKind.Nvenc, EncoderKind.Amf, EncoderKind.Qsv });
        var ok = new List<EncoderKind>();
        foreach (var e in order.Distinct())
            if (e == EncoderKind.X264 || await Works(exe, e, s.Codec)) ok.Add(e);
        if (!ok.Contains(EncoderKind.X264)) ok.Add(EncoderKind.X264);
        return ok;
    }
}

/// <summary>One running ffmpeg capture. Tracks when its first frame happened in wall-clock time.</summary>
public sealed class VideoRecorder
{
    readonly Process _proc;
    readonly List<string> _errors = new();
    DateTime? _startEstimate;
    readonly DateTime _spawned = DateTime.UtcNow;
    DateTime _lastRow;

    public string OutputPath { get; }
    public string GpuPriority { get; } = "normal";
    int _errLines;
    public double Seconds { get; private set; }
    public long Frames { get; private set; }
    public DateTime StartUtc => _startEstimate ?? _spawned;
    public bool HasFrames => Seconds > 0;
    public bool Exited => _proc.HasExited;
    public string LastError { get { lock (_errors) return string.Join(" | ", _errors.TakeLast(3)); } }

    public VideoRecorder(string ffmpeg, List<string> args, string outputPath)
    {
        OutputPath = outputPath;
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        _proc = Process.Start(psi)!;
        ChildJob.Adopt(_proc);
        // The recorder's own warnings (dropped frames, capture errors) next to the segment, for the debug file.
        try { File.AppendAllText(outputPath + ".ffmpeg.log", $"{DateTime.UtcNow:O} ffmpeg {string.Join(' ', args)}\n"); } catch { }
        try { _proc.PriorityClass = ProcessPriorityClass.High; } catch { }
        GpuPriority = Ffmpeg.RaiseGpuPriority(_proc);

        _proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null && e.Data.StartsWith("frame=") && long.TryParse(e.Data.AsSpan(6), out long frames)) { Frames = frames; return; }
            if (e.Data == null || !e.Data.StartsWith("out_time_us=")) return;
            if (!long.TryParse(e.Data.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) || us <= 0) return;
            Seconds = us / 1_000_000.0;
            // Each report says "N seconds exist as of now". Reports can only arrive late, so the
            // earliest implied start is the closest to the truth.
            var nowUtc = DateTime.UtcNow;
            if ((nowUtc - _lastRow).TotalSeconds >= 1)
            {
                _lastRow = nowUtc;
                try { File.AppendAllText(OutputPath + ".timing.csv", $"{nowUtc:O},{Seconds.ToString("0.000", CultureInfo.InvariantCulture)},{Frames}\n"); } catch { }
            }
            var est = nowUtc - TimeSpan.FromSeconds(Seconds);
            if (_startEstimate == null || est < _startEstimate) _startEstimate = est;
        };
        _proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_errors) { _errors.Add(e.Data.Trim()); if (_errors.Count > 20) _errors.RemoveAt(0); }
            if (_errLines++ < 2000) try { File.AppendAllText(OutputPath + ".ffmpeg.log", $"{DateTime.UtcNow:O} {e.Data.Trim()}\n"); } catch { }
        };
        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();
    }

    public async Task Stop()
    {
        try
        {
            if (!_proc.HasExited)
            {
                await _proc.StandardInput.WriteAsync("q");
                await _proc.StandardInput.FlushAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await _proc.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException) { _proc.Kill(true); }
            }
            _proc.WaitForExit(2000);
        }
        catch { }
    }
}
