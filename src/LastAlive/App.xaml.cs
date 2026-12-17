using System.IO;
using System.Windows;
using Microsoft.Win32;
using LastAlive.Core;

namespace LastAlive;

public partial class App : Application
{
    static string Roaming(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name);
    public static string DataDir { get; private set; } = Roaming("Last Alive");
    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static Settings Settings { get; private set; } = new();

    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        Updater.Cleanup();
        // After an update the old copy needs a moment to exit, so wait for it instead of refusing to start.
        // The name predates the rename to Last Alive. Keeping it stops an old Flick.exe from recording alongside this one.
        _single = new Mutex(false, "Flick.SingleInstance");
        bool first;
        try { first = _single.WaitOne(e.Args.Contains("--updated") ? 20000 : 0); }
        catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            MessageBox.Show("Last Alive is already running.", "Last Alive");
            Shutdown();
            return;
        }
        MoveFromFlick();
        Settings = Settings.Load(SettingsPath);
        if (Settings.OutputFolder.Length == 0)
        {
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), before = Path.Combine(videos, "Flick");
            Settings.OutputFolder = Directory.Exists(before) ? before : Path.Combine(videos, "Last Alive");
        }
        if (Settings.Fps is not (60 or 120 or 240 or 360 or 480)) Settings.Fps = 60;
        DispatcherUnhandledException += (_, args) =>
        {
            try { File.AppendAllText(Path.Combine(DataDir, "crash.log"), $"{DateTime.Now}: {args.Exception}\n\n"); } catch { }
            args.Handled = true;
        };
        base.OnStartup(e);
    }

    /// <summary>The app used to be called Flick. Brings its settings, ffmpeg and start-with-Windows entry along. Clips stay where they are.</summary>
    static void MoveFromFlick()
    {
        string old = Roaming("Flick");
        if (Directory.Exists(old) && !Directory.Exists(DataDir))
        {
            try { Directory.Move(old, DataDir); }
            catch { DataDir = old; } // something still has it open; try again next launch
        }
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (run?.GetValue("Flick") == null) return;
            if (Environment.ProcessPath is string exe) run.SetValue("Last Alive", $"\"{exe}\"");
            run.DeleteValue("Flick", false);
        }
        catch { }
    }
}
