using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace LastAlive;

/// <summary>What the monitor showing Valorant is doing right now, and where ffmpeg can find it.</summary>
public record DisplayState(string Device, int Width, int Height, int NativeWidth, int NativeHeight, int RefreshHz,
    bool Stretched, int AdapterIndex, int OutputIndex, uint VendorId)
{
    public string Describe() => Stretched
        ? $"Stretched res detected: {Width} × {Height} on a {NativeWidth} × {NativeHeight} display, {RefreshHz} Hz"
        : $"{Width} × {Height}, {RefreshHz} Hz";
}

public static class DisplayInfo
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    const int ENUM_CURRENT_SETTINGS = -1;
    const int DM_DISPLAYFIXEDOUTPUT = 0x20000000;
    const int DMDFO_CENTER = 2;
    const uint MONITOR_DEFAULTTOPRIMARY = 1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODE devMode);
    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);

    // --- Display configuration API: the monitor's own (preferred) mode and how Windows scales to it ---
    [StructLayout(LayoutKind.Sequential)] struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] struct RATIONAL { public uint Numerator, Denominator; }
    [StructLayout(LayoutKind.Sequential)]
    struct PATH_SOURCE { public LUID adapterId; public uint id, modeInfoIdx, statusFlags; }
    [StructLayout(LayoutKind.Sequential)]
    struct PATH_TARGET
    {
        public LUID adapterId; public uint id, modeInfoIdx, outputTechnology, rotation, scaling;
        public RATIONAL refreshRate; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PATH_INFO { public PATH_SOURCE source; public PATH_TARGET target; public uint flags; }
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    struct MODE_INFO { public uint infoType, id; public LUID adapterId; }
    [StructLayout(LayoutKind.Sequential)]
    struct DEVICE_HEADER { public uint type, size; public LUID adapterId; public uint id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SOURCE_NAME { public DEVICE_HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string gdiName; }
    [StructLayout(LayoutKind.Sequential)]
    struct SIGNAL_INFO
    {
        public ulong pixelRate; public RATIONAL hSync, vSync;
        public uint activeW, activeH, totalW, totalH, videoStandard, scanLineOrdering;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PREFERRED_MODE { public DEVICE_HEADER header; public uint width, height; public SIGNAL_INFO targetMode; }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH_INFO[] paths, ref uint numModes, [Out] MODE_INFO[] modes, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SOURCE_NAME info);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref PREFERRED_MODE info);

    /// <summary>The panel's real resolution and whether Windows is centering (not stretching) the image on it.</summary>
    static (int w, int h, bool centered)? Preferred(string device)
    {
        try
        {
            const uint OnlyActive = 2;
            if (GetDisplayConfigBufferSizes(OnlyActive, out uint np, out uint nm) != 0 || np == 0) return null;
            var paths = new PATH_INFO[np];
            var modes = new MODE_INFO[nm];
            if (QueryDisplayConfig(OnlyActive, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return null;
            for (int i = 0; i < np; i++)
            {
                var name = new SOURCE_NAME();
                name.header.type = 1; // source name
                name.header.size = (uint)Marshal.SizeOf<SOURCE_NAME>();
                name.header.adapterId = paths[i].source.adapterId;
                name.header.id = paths[i].source.id;
                if (DisplayConfigGetDeviceInfo(ref name) != 0) continue;
                if (device.Length > 0 && !string.Equals(name.gdiName, device, StringComparison.OrdinalIgnoreCase)) continue;

                var pref = new PREFERRED_MODE();
                pref.header.type = 3; // target preferred mode
                pref.header.size = (uint)Marshal.SizeOf<PREFERRED_MODE>();
                pref.header.adapterId = paths[i].target.adapterId;
                pref.header.id = paths[i].target.id;
                if (DisplayConfigGetDeviceInfo(ref pref) != 0 || pref.width == 0 || pref.height == 0) return null;
                uint scaling = paths[i].target.scaling; // 2 = centered, 4 = aspect ratio kept
                return ((int)pref.width, (int)pref.height, scaling is 2 or 4);
            }
        }
        catch { }
        return null;
    }

    public const string GameProcess = "VALORANT-Win64-Shipping";

    public static bool GameRunning
    {
        get
        {
            try
            {
                var ps = Process.GetProcessesByName(GameProcess);
                foreach (var p in ps) p.Dispose();
                return ps.Length > 0;
            }
            catch { return false; }
        }
    }

    static IntPtr GameWindow()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName(GameProcess))
                using (p)
                    if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
        }
        catch { }
        return IntPtr.Zero;
    }

    static DEVMODE NewMode() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    public static DisplayState Current()
    {
        string device = "";
        try
        {
            var mon = MonitorFromWindow(GameWindow(), MONITOR_DEFAULTTOPRIMARY);
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(mon, ref mi)) device = mi.szDevice;
        }
        catch { }

        int w = 0, h = 0, hz = 0, nw = 0, nh = 0;
        bool centered = false;
        try
        {
            string? dev = device.Length > 0 ? device : null;
            var cur = NewMode();
            if (EnumDisplaySettingsW(dev, ENUM_CURRENT_SETTINGS, ref cur))
            {
                w = cur.dmPelsWidth; h = cur.dmPelsHeight; hz = cur.dmDisplayFrequency;
                centered = (cur.dmFields & DM_DISPLAYFIXEDOUTPUT) != 0 && cur.dmDisplayFixedOutput == DMDFO_CENTER;
            }
            // The panel's own shape: the largest mode the display offers.
            long best = 0;
            for (int i = 0; i < 2000; i++)
            {
                var m = NewMode();
                if (!EnumDisplaySettingsW(dev, i, ref m)) break;
                long area = (long)m.dmPelsWidth * m.dmPelsHeight;
                if (area > best) { best = area; nw = m.dmPelsWidth; nh = m.dmPelsHeight; }
            }
        }
        catch { }
        if (nw == 0) { nw = w; nh = h; }
        // The largest mode a monitor accepts can be bigger than the panel (4K input on a 1440p screen),
        // so prefer what the monitor itself reports as native.
        var pref = Preferred(device);
        if (pref != null) { nw = pref.Value.w; nh = pref.Value.h; centered |= pref.Value.centered; }

        bool stretched = !centered && LastAlive.Core.Aspect.Differs(w, h, nw, nh);

        int adapterIdx = 0, outputIdx = 0;
        uint vendor = 0;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            bool found = false;
            for (uint a = 0; !found && factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success && adapter != null; a++)
            {
                using (adapter)
                {
                    if (a == 0) vendor = (uint)adapter.Description1.VendorId;
                    for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success && output != null; o++)
                    {
                        using (output)
                        {
                            if (device.Length > 0 && string.Equals(output.Description.DeviceName, device, StringComparison.OrdinalIgnoreCase))
                            {
                                adapterIdx = (int)a; outputIdx = (int)o; vendor = (uint)adapter.Description1.VendorId;
                                found = true;
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch { }

        return new DisplayState(device, w, h, nw, nh, hz, stretched, adapterIdx, outputIdx, vendor);
    }
}
