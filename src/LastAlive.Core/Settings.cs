using System.Text.Json;
using System.Text.Json.Serialization;

namespace LastAlive.Core;

/// <summary>Wide = Valorant's own black bars cropped off (16:9, not stretched). Pillarbox and Auto are retired names kept so old settings files still load.</summary>
public enum AspectMode { Native, Pillarbox, Stretched, Auto, Wide }
public enum EncoderKind { Auto, Nvenc, Amf, Qsv, X264 }
public enum Codec { H264, Hevc }
public enum QualityPreset { Standard, High, Insane }

public class Settings
{
    public string OutputFolder { get; set; } = "";
    /// <summary>Look of the window: Clean or Pixel.</summary>
    public string Style { get; set; } = "Clean";
    /// <summary>Catppuccin accent name.</summary>
    public string Accent { get; set; } = "Lavender";
    public int Fps { get; set; } = 60;
    public QualityPreset Quality { get; set; } = QualityPreset.High;
    public Codec Codec { get; set; } = Codec.H264;
    public EncoderKind Encoder { get; set; } = EncoderKind.Auto;
    public AspectMode Aspect { get; set; } = AspectMode.Wide;
    public bool RecordAudio { get; set; } = true;

    public bool ClipKills { get; set; } = true;
    public bool ClipClutches { get; set; } = true;
    public int MinKillsPerClip { get; set; } = 1;
    public double KillPreSeconds { get; set; } = 5;
    public double KillPostSeconds { get; set; } = 4;
    public double KillMergeGapSeconds { get; set; } = 8;
    public double ClutchPreSeconds { get; set; } = 3;
    public double ClutchPostSeconds { get; set; } = 5;
    public int MinClutchEnemies { get; set; } = 1;
    /// <summary>Off = deathmatch is recorded but only hotkey saves become clips.</summary>
    public bool AutoClipDeathmatch { get; set; } = false;

    public bool KeepFullMatch { get; set; } = false;
    /// <summary>The Range has no match record, so sessions there only produce manual clips.</summary>
    public bool RecordRange { get; set; } = true;
    public bool HotkeySound { get; set; } = true;
    public double SyncOffsetSeconds { get; set; } = 0;
    public string ManualClipHotkey { get; set; } = "F9";
    public double ManualClipSeconds { get; set; } = 30;
    public int KeepSessions { get; set; } = 1;
    public bool StartWithWindows { get; set; } = false;
    /// <summary>Start as admin (through a scheduled task) so the recorder gets GPU time ahead of the game.</summary>
    public bool RunAsAdmin { get; set; } = false;
    public string FfmpegPath { get; set; } = "";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static Settings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new Settings();
                if (s.Aspect is AspectMode.Pillarbox or AspectMode.Auto) s.Aspect = AspectMode.Wide;
                return s;
            }
        }
        catch { }
        return new Settings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>Constant-QP value for the chosen quality. Lower is better.</summary>
    public int Qp => Quality switch
    {
        QualityPreset.Standard => 23,
        QualityPreset.High => 19,
        _ => 15,
    };
}
