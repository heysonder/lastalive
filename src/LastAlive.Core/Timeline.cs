namespace LastAlive.Core;

/// <summary>One continuous video file. A match usually has one; a display-mode change (alt-tab) starts another.</summary>
public class Segment
{
    public string Path { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public double Duration { get; set; }
    public int CapW { get; set; }
    public int CapH { get; set; }
    public int NativeW { get; set; }
    public int NativeH { get; set; }
    public bool StretchDetected { get; set; }
    /// <summary>Whether the frame has Valorant's black bars above and below the picture. Null = not checked yet.</summary>
    public bool? HasBars { get; set; }
    public DateTime EndUtc => StartUtc.AddSeconds(Duration);
}

public record Located(Segment Segment, double Offset, double Duration, DateTime StartUtc);

public static class Timeline
{
    /// <summary>Finds the segment holding the anchor moment and clamps the wanted window to it.</summary>
    public static Located? Locate(IReadOnlyList<Segment> segments, DateTime startUtc, DateTime endUtc, DateTime anchorUtc)
    {
        var seg = segments.FirstOrDefault(s => anchorUtc >= s.StartUtc && anchorUtc <= s.EndUtc)
               ?? segments.FirstOrDefault(s => startUtc < s.EndUtc && endUtc > s.StartUtc);
        if (seg == null) return null;
        var a = startUtc < seg.StartUtc ? seg.StartUtc : startUtc;
        var b = endUtc > seg.EndUtc ? seg.EndUtc : endUtc;
        double dur = (b - a).TotalSeconds;
        if (dur < 1) return null;
        return new Located(seg, (a - seg.StartUtc).TotalSeconds, dur, a);
    }
}

public enum TransformKind { None, Stretch, CropWide }
public record VideoTransform(TransformKind Kind, int Width, int Height, int CropHeight = 0);

public static class Aspect
{
    const double Wide = 16.0 / 9.0;

    public static bool Differs(int capW, int capH, int natW, int natH)
    {
        if (capW <= 0 || capH <= 0 || natW <= 0 || natH <= 0) return false;
        double c = (double)capW / capH, n = (double)natW / natH;
        return Math.Abs(c - n) / n > 0.03;
    }

    static int Even(double v) => (int)Math.Round(v / 2) * 2;

    /// <summary>Decides how a captured frame becomes the exported frame.</summary>
    public static VideoTransform Decide(AspectMode mode, Segment s)
    {
        var none = new VideoTransform(TransformKind.None, s.CapW, s.CapH);
        if (s.CapW <= 0 || s.CapH <= 0) return none;
        switch (mode)
        {
            case AspectMode.Stretched:
                // The whole frame pulled out to the monitor's shape: what the player sees.
                return Differs(s.CapW, s.CapH, s.NativeW, s.NativeH)
                    ? new VideoTransform(TransformKind.Stretch, Even(s.CapH * ((double)s.NativeW / s.NativeH)), s.CapH)
                    : none;
            case AspectMode.Native:
                return none;
            default:
                // On a 4:3 res Valorant draws a 16:9 picture with black bars above and below.
                // Cutting the bars off leaves a clean, unstretched 16:9 picture.
                bool narrow = (double)s.CapW / s.CapH < Wide * 0.97;
                if (!narrow || s.HasBars == false) return none;
                return new VideoTransform(TransformKind.CropWide, Even(s.CapH * Wide), s.CapH, Even(s.CapW / Wide));
        }
    }
}
