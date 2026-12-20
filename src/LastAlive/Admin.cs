using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace LastAlive;

/// <summary>
/// "Smoother recording": Windows only lets an admin process put its GPU work ahead of a game's, and an
/// uncapped Valorant otherwise leaves the recorder seconds without a frame. Asking for admin on every launch
/// would mean a prompt every time (and none at all from start-with-Windows), so a scheduled task with
/// "run with highest privileges" is made once, behind one prompt, and the app starts itself through it.
/// </summary>
public static class Admin
{
    const string TaskName = "Last Alive (admin)";
    const string ReadyEvent = "LastAlive.ElevatedReady";

    public static bool IsAdmin
    {
        get
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }

    /// <summary>Makes the task, behind one Windows prompt. False when the prompt was declined or it failed.</summary>
    public static bool Enable()
    {
        string? exe = Environment.ProcessPath;
        if (exe == null) return false;
        string xml = Path.Combine(Path.GetTempPath(), "LastAlive-task.xml");
        string user = WindowsIdentity.GetCurrent().Name;
        // No triggers: it never runs by itself, only when the app asks for it.
        File.WriteAllText(xml, $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts Last Alive as admin, so the recorder gets GPU time ahead of the game.</Description></RegistrationInfo>
              <Principals><Principal id="Author"><UserId>{System.Security.SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>4</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>"{System.Security.SecurityElement.Escape(exe)}"</Command><Arguments>--elevated</Arguments></Exec></Actions>
            </Task>
            """, System.Text.Encoding.Unicode);
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", $"/create /tn \"{TaskName}\" /xml \"{xml}\" /f")
            {
                UseShellExecute = true, Verb = IsAdmin ? "" : "runas", WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (p == null) return false;
            p.WaitForExit(30_000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch { return false; } // the prompt was declined
        finally { try { File.Delete(xml); } catch { } }
    }

    /// <summary>Removes the task when the app is already admin; otherwise it is left (it never runs by itself).</summary>
    public static void Disable()
    {
        if (!IsAdmin) return;
        Run($"/delete /tn \"{TaskName}\" /f", out _);
    }

    /// <summary>
    /// Starts the admin copy through the task and waits for it to come up. True means this copy should exit.
    /// If the task is missing or points at an exe that moved, the admin copy never signals and this one carries on.
    /// </summary>
    public static bool RelaunchElevated()
    {
        try
        {
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEvent);
            if (!Run($"/run /tn \"{TaskName}\"", out _)) return false;
            return ready.WaitOne(15_000);
        }
        catch { return false; }
    }

    /// <summary>Called by the admin copy once it has started, so the copy that launched it can exit.</summary>
    public static void SignalReady()
    {
        try { if (EventWaitHandle.TryOpenExisting(ReadyEvent, out var e)) using (e) e.Set(); } catch { }
    }

    static bool Run(string args, out string output)
    {
        output = "";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            if (p == null) return false;
            output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15_000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch { return false; }
    }
}
