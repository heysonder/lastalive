using System.Globalization;

namespace LastAlive.Core;

public record RecordOptions(int AdapterIndex, int OutputIndex, int Fps, EncoderKind Encoder, Codec Codec, int Qp, string OutputPath);

public static class FfmpegArgs
{
    static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static string EncoderName(EncoderKind e, Codec c) => (e, c) switch
    {
        (EncoderKind.Nvenc, Codec.H264) => "h264_nvenc",
        (EncoderKind.Nvenc, Codec.Hevc) => "hevc_nvenc",
        (EncoderKind.Amf, Codec.H264) => "h264_amf",
        (EncoderKind.Amf, Codec.Hevc) => "hevc_amf",
        (EncoderKind.Qsv, Codec.H264) => "h264_qsv",
        (EncoderKind.Qsv, Codec.Hevc) => "hevc_qsv",
        (_, Codec.Hevc) => "libx265",
        _ => "libx264",
    };

    /// <summary>Encoder flags shared by live capture and clip re-encodes.</summary>
    public static List<string> EncoderArgs(EncoderKind e, Codec c, int qp, int fps, bool live)
    {
        var a = new List<string> { "-c:v", EncoderName(e, c) };
        string q = qp.ToString(CultureInfo.InvariantCulture);
        switch (e)
        {
            case EncoderKind.Nvenc:
                // 240 fps leaves ~4 ms per frame; p4 keeps the encoder ahead of the game.
                a.AddRange(new[] { "-preset", live && fps > 240 ? "p1" : live && fps > 120 ? "p4" : "p5", "-tune", live && fps > 240 ? "ll" : "hq", "-rc", "constqp", "-qp", q });
                break;
            case EncoderKind.Amf:
                a.AddRange(new[] { "-usage", "transcoding", "-quality", live && fps > 120 ? "speed" : "balanced",
                    "-rc", "cqp", "-qp_i", q, "-qp_p", q, "-qp_b", q });
                break;
            case EncoderKind.Qsv:
                a.AddRange(new[] { "-preset", live ? "faster" : "medium", "-global_quality", q });
                break;
            default:
                a.AddRange(new[] { "-preset", live ? "ultrafast" : "fast", "-crf", q, "-pix_fmt", "yuv420p" });
                break;
        }
        // Recording: 1 s keyframes, so cuts start cleanly. Clips: 4 a second, so scrubbing through them is quick.
        int gop = live ? fps : Math.Max(1, fps / 4);
        a.AddRange(new[] { "-g", gop.ToString(CultureInfo.InvariantCulture) });
        if (c == Codec.Hevc) a.AddRange(new[] { "-tag:v", "hvc1" });
        return a;
    }

    /// <summary>Live capture: Desktop Duplication frames stay on the GPU all the way into the encoder.</summary>
    public static List<string> Record(RecordOptions o)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-stats_period", "0.25", "-progress", "pipe:1", "-y" };
        if (o.AdapterIndex > 0)
            a.AddRange(new[] { "-init_hw_device", $"d3d11va=dx:{o.AdapterIndex}", "-filter_hw_device", "dx" });
        string graph = $"ddagrab=output_idx={o.OutputIndex}:framerate={o.Fps}:draw_mouse=0";
        graph += o.Encoder switch
        {
            EncoderKind.Nvenc or EncoderKind.Amf => "",
            EncoderKind.Qsv => ",hwmap=derive_device=qsv,format=qsv",
            _ => ",hwdownload,format=bgra",
        };
        a.AddRange(new[] { "-filter_complex", graph });
        a.AddRange(EncoderArgs(o.Encoder, o.Codec, o.Qp, o.Fps, live: true));
        // Short clusters keep the file readable while it grows, so a hotkey save can be cut mid-match.
        a.AddRange(new[] { "-cluster_time_limit", "1000", "-f", "matroska", o.OutputPath });
        return a;
    }

    /// <summary>Cuts one clip, frame-accurate, with video and audio starting on the same instant.</summary>
    public static List<string> Clip(string video, double videoOffset, string? audio, double audioOffset, double duration,
        VideoTransform transform, EncoderKind encoder, Codec codec, int qp, int fps, string output, bool growing = false)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-ss", F(Math.Max(0, videoOffset)), "-i", video };
        bool hasAudio = audio != null;
        double lead = 0;
        if (hasAudio)
        {
            if (audioOffset < 0) { lead = -audioOffset; audioOffset = 0; }
            // A WAV still being written has no length in its header yet: read it to the end of the file.
            if (growing) a.AddRange(new[] { "-ignore_length", "1" });
            a.AddRange(new[] { "-ss", F(audioOffset), "-i", audio! });
        }
        a.AddRange(new[] { "-t", F(duration), "-map", "0:v:0" });
        if (hasAudio) a.AddRange(new[] { "-map", "1:a:0" });

        // Clips are always re-encoded. Copying the video untouched would start it on the previous
        // keyframe, which can be seconds before the audio and the kill markers.
        {
            string fmt = encoder == EncoderKind.Qsv ? "nv12" : "yuv420p";
            string vf = transform.Kind switch
            {
                TransformKind.Stretch => $"scale={transform.Width}:{transform.Height}:flags=lanczos,setsar=1,format={fmt}",
                TransformKind.CropWide => $"crop=iw:{transform.CropHeight},scale={transform.Width}:{transform.Height}:flags=lanczos,setsar=1,format={fmt}",
                _ => $"format={fmt}",
            };
            a.AddRange(new[] { "-vf", vf });
            // One step finer than the master so the second encode doesn't show.
            a.AddRange(EncoderArgs(encoder, codec, Math.Max(1, qp - 2), fps, live: false));
        }
        if (hasAudio)
        {
            if (lead > 0) a.AddRange(new[] { "-af", $"adelay={(int)(lead * 1000)}:all=1" });
            a.AddRange(new[] { "-c:a", "aac", "-b:a", "192k" });
        }
        a.AddRange(new[] { "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", output });
        return a;
    }

    /// <summary>Whole segment + audio into one MP4 without re-encoding video. Stretch is a display-aspect flag.</summary>
    public static List<string> FullMatch(string video, string? audio, double audioOffset, VideoTransform transform, Codec codec, string output)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", video };
        if (audio != null) a.AddRange(new[] { "-ss", F(Math.Max(0, audioOffset)), "-i", audio, "-map", "0:v:0", "-map", "1:a:0", "-c:a", "aac", "-b:a", "192k", "-shortest" });
        else a.AddRange(new[] { "-map", "0:v:0" });
        a.AddRange(new[] { "-c:v", "copy" });
        if (codec == Codec.Hevc) a.AddRange(new[] { "-tag:v", "hvc1" });
        if (transform.Kind == TransformKind.Stretch) a.AddRange(new[] { "-aspect", $"{transform.Width}:{transform.Height}" });
        a.AddRange(new[] { "-movflags", "+faststart", output });
        return a;
    }

    public static List<string> Thumbnail(string clip, double at, string output) => new()
    {
        "-hide_banner", "-loglevel", "error", "-y", "-ss", F(Math.Max(0, at)), "-i", clip,
        "-frames:v", "1", "-vf", "scale=640:-2", "-q:v", "4", output,
    };

    /// <summary>Measures the picture area of a few frames so black bars can be recognised.</summary>
    public static List<string> CropDetect(string video, double at) => new()
    {
        "-hide_banner", "-loglevel", "info", "-ss", F(Math.Max(0, at)), "-i", video,
        "-frames:v", "40", "-vf", "cropdetect=limit=24:round=2:reset=0", "-an", "-f", "null", "-",
    };

    /// <summary>Picture height from cropdetect output, or null when it printed nothing usable.</summary>
    public static int? ParseCropHeight(string ffmpegOutput)
    {
        var all = System.Text.RegularExpressions.Regex.Matches(ffmpegOutput, @"crop=(\d+):(\d+):(\d+):(\d+)");
        return all.Count == 0 ? null : int.Parse(all[^1].Groups[2].Value, CultureInfo.InvariantCulture);
    }

    public static List<string> Probe(EncoderKind e, Codec c) => new()
    {
        "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=30",
        "-frames:v", "5", "-c:v", EncoderName(e, c), "-f", "null", "-",
    };
}
