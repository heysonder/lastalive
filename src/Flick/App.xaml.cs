using System.IO;
using System.Windows;
using Flick.Core;

namespace Flick;

public partial class App : Application
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Flick");
    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static Settings Settings { get; private set; } = new();

    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        Updater.Cleanup();
        // After an update the old copy needs a moment to exit, so wait for it instead of refusing to start.
        _single = new Mutex(false, "Flick.SingleInstance");
        bool first;
        try { first = _single.WaitOne(e.Args.Contains("--updated") ? 20000 : 0); }
        catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            MessageBox.Show("Flick is already running.", "Flick");
            Shutdown();
            return;
        }
        Settings = Settings.Load(SettingsPath);
        if (Settings.OutputFolder.Length == 0)
            Settings.OutputFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Flick");
        if (Settings.Fps is not (60 or 120 or 240 or 360 or 480)) Settings.Fps = 60;
        DispatcherUnhandledException += (_, args) =>
        {
            try { File.AppendAllText(Path.Combine(DataDir, "crash.log"), $"{DateTime.Now}: {args.Exception}\n\n"); } catch { }
            args.Handled = true;
        };
        base.OnStartup(e);
    }
}
