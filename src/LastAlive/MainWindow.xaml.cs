using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using LastAlive.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace LastAlive;

/// <summary>The window is a WebView showing ui/index.html. This class is the bridge between that page and the engine.</summary>
public partial class MainWindow : Window
{
    readonly Settings _s = App.Settings;
    readonly Engine _engine;
    CancellationTokenSource _cts = new();
    readonly List<string> _log = new();
    Task? _run;
    bool _closing, _closed, _pageReady;
    string _headline = "Ready", _detail = "";
    bool _recording;
    DisplayState? _display;
    (WindowState, WindowStyle, ResizeMode)? _before;

    const int HotkeyId = 0xF11C;
    const int WM_HOTKEY = 0x0312;
    const string AppHost = "app.lastalive", ClipsHost = "clips.lastalive";

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    IntPtr Hwnd => new WindowInteropHelper(this).Handle;

    public MainWindow()
    {
        InitializeComponent();
        _engine = new Engine(_s);
        _engine.Status += (h, d, rec) => Dispatcher.BeginInvoke(() =>
        {
            if (_closing) return;
            bool recChanged = rec != _recording;
            _headline = h; _detail = d; _recording = rec;
            Post(new { type = "status", headline = h, detail = d, recording = rec });
            if (recChanged) { TintTitleBar(); RefreshDisplay(); }
        });
        _engine.Log += m => Dispatcher.BeginInvoke(() =>
        {
            _log.Add(m);
            if (_log.Count > 400) _log.RemoveAt(0);
            Post(new { type = "log", line = m });
        });
        _engine.ClipsChanged += () => Dispatcher.BeginInvoke(() => Post(new { type = "clips", clips = ListClips() }));
        _engine.RecutFinished += n => Dispatcher.BeginInvoke(() => { if (n >= 0) Post(new { type = "recut", count = n }); });

        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(Hwnd)?.AddHook(WndProc);
            RegisterHotkey();
            TintTitleBar();
        };
        Loaded += async (_, _) =>
        {
            await StartPage();
            _run = Task.Run(() => _engine.Run(_cts.Token));
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            timer.Tick += (_, _) => { RefreshDisplay(); TryApplyUpdate(); };
            timer.Start();
            var updates = new DispatcherTimer { Interval = TimeSpan.FromMinutes(20) };
            updates.Tick += (_, _) => _ = CheckForUpdate(false);
            updates.Start();
            _ = CheckForUpdate(false);
        };
        Closing += async (_, e) =>
        {
            if (_closed) return;
            e.Cancel = true;
            if (_closing) return;
            if (_engine.Recording && MessageBox.Show("A match is being recorded. Quit anyway? The recording so far is kept, but no clips will be cut.",
                    "Last Alive", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
            Post(new { type = "status", headline = "Closing", detail = "Finishing the recording.", recording = false });
            _closing = true;
            UnregisterHotKey(Hwnd, HotkeyId);
            _cts.Cancel();
            // Let the engine stop ffmpeg cleanly so the file is finalized.
            if (_run != null) await Task.WhenAny(_run, Task.Delay(15000));
            _closed = true;
            Close();
        };
    }

    // ---------- updates ----------

    bool _checking;

    async Task CheckForUpdate(bool asked)
    {
        if (_checking || _closing) return;
        _checking = true;
        try
        {
            var latest = await Updater.Latest();
            if (latest == null)
            {
                App.WriteLog("Update check failed: " + Updater.LastError);
                if (asked) _engine.Note($"Couldn't check GitHub for updates ({Updater.LastError}).");
                return;
            }
            if (latest.Value.version <= Updater.Current) { if (asked) _engine.Note($"Last Alive {Updater.Current} is the newest version."); return; }
            if (!Updater.HasPending)
            {
                _engine.Note($"Downloading Last Alive {latest.Value.version}.");
                await Updater.Download(latest.Value.url);
            }
            _engine.Note($"Last Alive {latest.Value.version} is ready. It installs itself as soon as nothing is being recorded or cut.");
            TryApplyUpdate();
        }
        catch (Exception ex) { if (asked) _engine.Note("Update check failed: " + ex.Message); }
        finally { _checking = false; }
    }

    async void TryApplyUpdate()
    {
        if (_closing || !Updater.HasPending || _engine.Busy) return;
        _closing = true;
        try
        {
            Post(new { type = "status", headline = "Updating", detail = "Restarting with the new version.", recording = false });
            UnregisterHotKey(Hwnd, HotkeyId);
            _cts.Cancel();
            if (_run != null) await Task.WhenAny(_run, Task.Delay(15000));
            Updater.ApplyAndRestart();
            _closed = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            // Couldn't swap the file (read-only folder, antivirus). Carry on with this version, and drop the
            // download so this isn't retried (and the engine restarted) every 10 seconds.
            _engine.Note("Couldn't install the update: " + ex.Message);
            Updater.DiscardPending();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _run = Task.Run(() => _engine.Run(token));
            _closing = false;
            RegisterHotkey();
        }
    }

    // ---------- page ----------

    static string UiDir => Path.Combine(App.DataDir, "ui");

    static void ExtractUi()
    {
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("ui/")))
        {
            string dest = Path.Combine(UiDir, name[3..].Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var src = asm.GetManifestResourceStream(name)!;
            using var dst = File.Create(dest);
            src.CopyTo(dst);
        }
    }

    async Task StartPage()
    {
        try
        {
            ExtractUi();
            Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(24, 24, 37);
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(App.DataDir, "webview"));
            await Web.EnsureCoreWebView2Async(env);
            var core = Web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.SetVirtualHostNameToFolderMapping(AppHost, UiDir, CoreWebView2HostResourceAccessKind.Allow);
            MapClipsFolder();
            core.WebMessageReceived += (_, e) =>
            {
                try { OnPageMessage(e.WebMessageAsJson); } catch { }
            };
            // The page is ours alone; anything else opens in the normal browser.
            core.NewWindowRequested += (_, e) => e.Handled = true;
            // When the player asks for full screen, give it the whole monitor, not just the window.
            core.ContainsFullScreenElementChanged += (_, _) =>
            {
                if (core.ContainsFullScreenElement)
                {
                    _before = (WindowState, WindowStyle, ResizeMode);
                    WindowState = WindowState.Normal;
                    WindowStyle = WindowStyle.None;
                    ResizeMode = ResizeMode.NoResize;
                    WindowState = WindowState.Maximized;
                }
                else if (_before is var (state, style, resize))
                {
                    WindowStyle = style;
                    ResizeMode = resize;
                    WindowState = state;
                    _before = null;
                    TintTitleBar();
                }
            };
            core.Navigate($"https://{AppHost}/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show("Last Alive couldn't open its window. It needs Microsoft Edge WebView2, which ships with Windows 11 and is a free download from Microsoft for Windows 10.\n\n" + ex.Message, "Last Alive");
        }
    }

    void MapClipsFolder()
    {
        try
        {
            Directory.CreateDirectory(_s.OutputFolder);
            Web.CoreWebView2?.SetVirtualHostNameToFolderMapping(ClipsHost, _s.OutputFolder, CoreWebView2HostResourceAccessKind.Allow);
        }
        catch { }
    }

    void Post(object message)
    {
        if (!_pageReady || Web.CoreWebView2 == null) return;
        try { Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Settings.Json)); } catch { }
    }

    object DisplayPayload()
    {
        var d = _display;
        return d == null || d.Width == 0
            ? new { text = "", stretched = false, capW = 0, capH = 0, natW = 0, natH = 0 }
            : new { text = d.Describe(), stretched = d.Stretched, capW = d.Width, capH = d.Height, natW = d.NativeWidth, natH = d.NativeHeight };
    }

    void RefreshDisplay()
    {
        if (_closing) return;
        try
        {
            var d = DisplayInfo.Current();
            if (_display != null && d.Width == _display.Width && d.Height == _display.Height && d.Stretched == _display.Stretched && d.RefreshHz == _display.RefreshHz) return;
            _display = d;
            Post(new { type = "display", display = DisplayPayload() });
        }
        catch { }
    }

    List<object> ListClips()
    {
        var list = new List<object>();
        try
        {
            if (!Directory.Exists(_s.OutputFolder)) return list;
            string metaDir = Path.Combine(_s.OutputFolder, ".flick");
            foreach (var f in new DirectoryInfo(_s.OutputFolder).GetFiles("*.mp4").OrderByDescending(f => f.LastWriteTimeUtc).Take(300))
            {
                string name = Path.GetFileNameWithoutExtension(f.Name);
                ClipInfo? info = null;
                try
                {
                    string side = Path.Combine(metaDir, name + ".json");
                    if (File.Exists(side)) info = JsonSerializer.Deserialize<ClipInfo>(File.ReadAllText(side));
                }
                catch { }
                bool thumb = File.Exists(Path.Combine(metaDir, name + ".jpg"));
                list.Add(new
                {
                    name,
                    file = f.FullName,
                    url = $"https://{ClipsHost}/{Uri.EscapeDataString(f.Name)}",
                    thumb = thumb ? $"https://{ClipsHost}/.flick/{Uri.EscapeDataString(name)}.jpg" : "",
                    title = info?.Title ?? "",
                    kind = info?.Kind ?? "",
                    map = info?.Map ?? "",
                    round = info?.Round ?? 0,
                    when = (info?.WhenUtc ?? f.LastWriteTimeUtc).ToUniversalTime().ToString("o"),
                    duration = info?.Duration ?? 0,
                    kills = info?.Kills ?? new List<double>(),
                    band = info?.Band,
                    recut = info?.RecutUtc?.ToUniversalTime().ToString("o") ?? "",
                });
            }
        }
        catch { }
        return list;
    }

    /// <summary>A clip path from the page is only trusted if it is an .mp4 directly inside the clips folder.</summary>
    string? OwnClip(JsonElement m)
    {
        string file = m.TryGetProperty("file", out var f) ? f.GetString() ?? "" : "";
        if (!file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) return null;
        string dir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? "";
        return string.Equals(dir.TrimEnd('\\'), Path.GetFullPath(_s.OutputFolder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? file : null;
    }

    async Task DeleteClip(string file)
    {
        // The player may still be letting go of the file.
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                string side = Path.Combine(_s.OutputFolder, ".flick", Path.GetFileNameWithoutExtension(file));
                try { File.Delete(side + ".json"); File.Delete(side + ".jpg"); } catch { }
                break;
            }
            catch (IOException) { await Task.Delay(300); }
            catch { break; }
        }
        Post(new { type = "clips", clips = ListClips() });
    }

    void OnPageMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var m = doc.RootElement;
        switch (m.GetProperty("type").GetString())
        {
            case "ready":
                _pageReady = true;
                try { _display = DisplayInfo.Current(); } catch { }
                Post(new
                {
                    type = "state", settings = _s, version = Updater.Current.ToString(),
                    status = new { headline = _headline, detail = _detail, recording = _recording },
                    display = DisplayPayload(), clips = ListClips(), log = _log,
                });
                break;
            case "set":
                ApplySetting(m.GetProperty("key").GetString() ?? "", m.GetProperty("value"));
                break;
            case "reveal":
                if (OwnClip(m) is string shown) Process.Start("explorer.exe", $"/select,\"{shown}\"");
                else
                {
                    Directory.CreateDirectory(_s.OutputFolder);
                    Process.Start(new ProcessStartInfo(_s.OutputFolder) { UseShellExecute = true });
                }
                break;
            case "copy":
                if (OwnClip(m) is string copied)
                    Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { copied });
                break;
            case "delete":
                if (OwnClip(m) is string gone) _ = DeleteClip(gone);
                break;
            case "update":
                _ = CheckForUpdate(true);
                break;
            case "debug":
                _ = ExportDebug();
                break;
            case "recut":
                _ = _engine.ReprocessLast();
                break;
            case "browse":
                var dlg = new OpenFolderDialog { Title = "Where should clips go?" };
                if (dlg.ShowDialog(this) == true)
                {
                    _s.OutputFolder = dlg.FolderName;
                    Save();
                    MapClipsFolder();
                    Post(new { type = "settings", settings = _s });
                    Post(new { type = "clips", clips = ListClips() });
                }
                break;
        }
    }

    /// <summary>
    /// Packs everything needed to work out a problem into one zip in the clips folder: the last sessions'
    /// timing, match, presence and recorder records, app and Valorant logs, Valorant's settings, this PC's
    /// graphics details, and up to three clips.
    /// </summary>
    async Task ExportDebug()
    {
        if (_exportingDebug) return;
        _exportingDebug = true;
        Post(new { type = "debug", busy = true });
        string zipPath = Path.Combine(_s.OutputFolder, "LastAlive-debug.zip");
        var log = _log.ToList();
        try
        {
            await Task.Run(() =>
            {
                if (File.Exists(zipPath)) File.Delete(zipPath);
                using var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create);
                void Add(string file, string name) { try { zip.CreateEntryFromFile(file, name); } catch { } }

                var entry = zip.CreateEntry("activity.txt");
                using (var w = new StreamWriter(entry.Open())) foreach (var line in log) w.WriteLine(line);
                if (File.Exists(App.SettingsPath)) Add(App.SettingsPath, "settings.json");
                foreach (var name in new[] { "activity.log", "activity.log.1", "crash.log" })
                    if (File.Exists(Path.Combine(App.DataDir, name))) Add(Path.Combine(App.DataDir, name), "app/" + name);
                // Valorant's own log: round starts on this PC's clock, for lining up Riot's kill times.
                try
                {
                    var game = zip.CreateEntry("ShooterGame-now.log");
                    using var src = new FileStream(RiotClient.GameLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var dst = game.Open();
                    src.CopyTo(dst);
                }
                catch { }

                void AddShared(string file, string name)
                {
                    try
                    {
                        using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var dst = zip.CreateEntry(name).Open();
                        src.CopyTo(dst);
                    }
                    catch { }
                }
                // Valorant's earlier logs (it keeps a few backups) and its settings: frame rate cap, fullscreen mode.
                try
                {
                    string logs = Path.GetDirectoryName(RiotClient.GameLogPath)!;
                    foreach (var f in new DirectoryInfo(logs).GetFiles("ShooterGame-backup-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(3))
                        AddShared(f.FullName, "game/" + f.Name);
                    string config = Path.Combine(Path.GetDirectoryName(logs)!, "Config");
                    int n = 0;
                    foreach (var f in new DirectoryInfo(config).GetFiles("GameUserSettings.ini", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).Take(3))
                        AddShared(f.FullName, $"game/settings{++n}-GameUserSettings.ini");
                    n = 0; // the in-game FPS limit lives here, not in GameUserSettings
                    foreach (var f in new DirectoryInfo(config).GetFiles("RiotUserSettings*.ini", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).Take(3))
                        AddShared(f.FullName, $"game/riot{++n}-{f.Name}");
                }
                catch { }

                // This PC: Windows, graphics card and driver, displays and refresh rates.
                try
                {
                    var sys = zip.CreateEntry("system.txt");
                    using (var w = new StreamWriter(sys.Open()))
                    {
                        w.WriteLine($"Last Alive {typeof(App).Assembly.GetName().Version}");
                        w.WriteLine($"Windows {Environment.OSVersion.Version}, {Environment.ProcessorCount} CPU threads, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20} MB memory");
                        w.WriteLine($"Admin: {new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}");
                    }
                    string dx = Path.Combine(Path.GetTempPath(), "LastAlive-dxdiag.txt");
                    try { File.Delete(dx); } catch { }
                    using var p = Process.Start(new ProcessStartInfo("dxdiag", $"/t \"{dx}\"") { UseShellExecute = false, CreateNoWindow = true });
                    if (p != null && p.WaitForExit(60_000) && File.Exists(dx)) Add(dx, "dxdiag.txt");
                }
                catch { }

                // The last three sessions' records, newest first; the newest also gives its clips.
                string root = Path.Combine(_s.OutputFolder, ".sessions");
                var sessions = Directory.Exists(root)
                    ? Directory.GetDirectories(root).OrderByDescending(d => d).Where(d => File.Exists(Path.Combine(d, "session.json"))).Take(3).ToList()
                    : new List<string>();
                for (int i = 0; i < sessions.Count; i++)
                    foreach (var f in Directory.GetFiles(sessions[i]))
                        if (f.EndsWith(".json") || f.EndsWith(".csv") || f.EndsWith(".log"))
                            AddShared(f, (i == 0 ? "session/" : $"older/{Path.GetFileName(sessions[i])}/") + Path.GetFileName(f));
                string? session = sessions.FirstOrDefault();
                if (session == null) return;

                // Clip names begin with the session's start time, to the minute.
                string id = Path.GetFileName(session);
                string stamp = id.Length >= 16 ? id[..16] : id;
                string meta = Path.Combine(_s.OutputFolder, ".flick");
                var clips = new DirectoryInfo(_s.OutputFolder).GetFiles(stamp + "*.mp4").OrderBy(f => f.Length).ToList();
                foreach (var c in clips)
                {
                    string side = Path.Combine(meta, Path.GetFileNameWithoutExtension(c.Name) + ".json");
                    if (File.Exists(side)) Add(side, "clips/" + Path.GetFileName(side));
                }
                long budget = 300L << 20;
                foreach (var c in clips.Take(3))
                {
                    if (c.Length > budget) break;
                    budget -= c.Length;
                    Add(c.FullName, "clips/" + c.Name);
                }
            });
            Process.Start("explorer.exe", $"/select,\"{zipPath}\"");
        }
        catch (Exception ex)
        {
            MessageBox.Show("Couldn't make the debug file: " + ex.Message, "Last Alive");
        }
        finally
        {
            _exportingDebug = false;
            Post(new { type = "debug", busy = false });
        }
    }
    bool _exportingDebug;

    static readonly HashSet<string> PageSettable = new()
    {
        "Style", "Accent", "Fps", "Quality", "Codec", "Aspect", "RecordAudio", "ClipKills", "ClipClutches", "MinKillsPerClip",
        "KillPreSeconds", "KillPostSeconds", "KillMergeGapSeconds", "ClutchPreSeconds", "ClutchPostSeconds", "MinClutchEnemies", "AutoClipDeathmatch",
        "KeepFullMatch", "RecordRange", "HotkeySound", "SyncOffsetSeconds", "ManualClipHotkey", "ManualClipSeconds", "StartWithWindows", "RunAsAdmin",
    };

    void ApplySetting(string key, JsonElement value)
    {
        if (!PageSettable.Contains(key)) return;
        try
        {
            var node = JsonSerializer.SerializeToNode(_s, Settings.Json)!.AsObject();
            node[key] = JsonNode.Parse(value.GetRawText());
            var updated = node.Deserialize<Settings>(Settings.Json)!;
            var prop = typeof(Settings).GetProperty(key)!;
            prop.SetValue(_s, prop.GetValue(updated));
            if (_s.Fps is not (60 or 120 or 240 or 360 or 480)) _s.Fps = 60;
            Save();
            if (key == "ManualClipHotkey") RegisterHotkey();
            if (key == "StartWithWindows") SetAutostart(_s.StartWithWindows);
            if (key == "RunAsAdmin") _ = SetRunAsAdmin(_s.RunAsAdmin);
        }
        catch
        {
            Post(new { type = "settings", settings = _s }); // put the page back in step
        }
    }

    void Save() { try { _s.Save(App.SettingsPath); } catch { } }

    async Task SetRunAsAdmin(bool on)
    {
        if (!on) { Admin.Disable(); _engine.Note("Smoother recording is off. It takes effect next time Last Alive starts."); return; }
        bool made = await Task.Run(Admin.Enable);
        if (!made)
        {
            _s.RunAsAdmin = false; Save();
            Post(new { type = "settings", settings = _s });
            _engine.Note("Smoother recording needs you to press Yes on the Windows prompt.");
            return;
        }
        if (Admin.IsAdmin) { _engine.Note("Smoother recording is on."); return; }
        if (_engine.Busy) { _engine.Note("Smoother recording is on. It starts after this match, next time Last Alive opens."); return; }
        // Restart now as admin, the same way an update restarts.
        _closing = true;
        Post(new { type = "status", headline = "Updating", detail = "Restarting as admin.", recording = false });
        UnregisterHotKey(Hwnd, HotkeyId);
        _cts.Cancel();
        if (_run != null) await Task.WhenAny(_run, Task.Delay(15000));
        if (await Task.Run(Admin.RelaunchElevated)) { _closed = true; Application.Current.Shutdown(); return; }
        _engine.Note("Couldn't restart as admin. Close and reopen Last Alive.");
        _closed = true; Application.Current.Shutdown();
    }

    // ---------- window ----------

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            // In a full-screen game a sound is the only way to tell the key press landed.
            bool marked = _engine.Bookmark();
            if (marked && _s.HotkeySound) { try { System.Media.SystemSounds.Asterisk.Play(); } catch { } }
            handled = true;
        }
        return IntPtr.Zero;
    }

    void RegisterHotkey()
    {
        if (Hwnd == IntPtr.Zero) return;
        UnregisterHotKey(Hwnd, HotkeyId);
        if (Enum.TryParse<Key>(_s.ManualClipHotkey.Trim(), true, out var key) && key != Key.None)
            RegisterHotKey(Hwnd, HotkeyId, 0x4000 /* no auto-repeat */, (uint)KeyInterop.VirtualKeyFromKey(key));
    }

    /// <summary>Colors the title bar to match the top of the page (Windows 11; ignored on older versions).</summary>
    void TintTitleBar()
    {
        try
        {
            if (Hwnd == IntPtr.Zero) return;
            int on = 1;
            DwmSetWindowAttribute(Hwnd, 20 /* dark mode */, ref on, sizeof(int));
            int caption = 0x00251818; // COLORREF is 0x00BBGGRR
            DwmSetWindowAttribute(Hwnd, 35 /* caption color */, ref caption, sizeof(int));
            int text = 0x00F4D6CD;
            DwmSetWindowAttribute(Hwnd, 36 /* text color */, ref text, sizeof(int));
        }
        catch { }
    }

    static void SetAutostart(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return;
            if (on && Environment.ProcessPath is string exe) key.SetValue("Last Alive", $"\"{exe}\"");
            else key.DeleteValue("Last Alive", false);
        }
        catch { }
    }
}
