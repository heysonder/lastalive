using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace LastAlive;

/// <summary>Keeps Last Alive current from GitHub Releases: every push to main builds a release, and the app swaps itself.</summary>
public static class Updater
{
    public const string Repo = "heysonder/lastalive";

    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    static string Exe => Environment.ProcessPath ?? "";
    static string Pending => Exe + ".new";
    static string Previous => Exe + ".old";

    /// <summary>Why the last check found nothing, for the activity log.</summary>
    public static string LastError { get; private set; } = "";

    /// <summary>Newest released version and where to download it, or null when there is none or GitHub can't be reached.</summary>
    public static async Task<(Version version, string url)?> Latest()
    {
        // github.com's own "latest release" link, not api.github.com: the API allows only 60 checks an
        // hour per internet address, shared with everything else on the same network, and then refuses.
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LastAlive-Updater");
            using var res = await http.GetAsync($"https://github.com/{Repo}/releases/latest");
            string where = res.Headers.Location?.ToString() ?? "";
            int at = where.LastIndexOf("/tag/", StringComparison.Ordinal);
            if (at >= 0)
            {
                string tag = Uri.UnescapeDataString(where[(at + 5)..]);
                if (Version.TryParse(tag.TrimStart('v'), out var version))
                {
                    LastError = "";
                    return (version, $"https://github.com/{Repo}/releases/download/{tag}/LastAlive.exe");
                }
            }
            LastError = $"GitHub answered {(int)res.StatusCode} without a release";
        }
        catch (Exception ex) { LastError = ex.Message; }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LastAlive-Updater");
            using var res = await http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest");
            if (!res.IsSuccessStatusCode) { LastError += $"; API answered {(int)res.StatusCode}"; return null; }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v'), out var version)) return null;
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() == "LastAlive.exe")
                {
                    LastError = "";
                    return (version, asset.GetProperty("browser_download_url").GetString() ?? "");
                }
            }
        }
        catch (Exception ex) { LastError += "; " + ex.Message; }
        return null;
    }

    public static async Task Download(string url)
    {
        // Only ever fetch the release asset from this repository on GitHub.
        if (!url.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected download address.");
        string part = Pending + ".part";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LastAlive-Updater");
        using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            res.EnsureSuccessStatusCode();
            await using var src = await res.Content.ReadAsStreamAsync();
            await using var dst = File.Create(part);
            await src.CopyToAsync(dst);
        }
        if (new FileInfo(part).Length < 5_000_000) { File.Delete(part); throw new InvalidOperationException("Download was incomplete."); }
        File.Move(part, Pending, true);
    }

    public static bool HasPending => Exe.Length > 0 && File.Exists(Pending);

    public static void DiscardPending()
    {
        try { File.Delete(Pending); } catch { }
    }

    /// <summary>Swaps the downloaded build in and starts it. A running exe can be renamed, so this works in place.</summary>
    public static void ApplyAndRestart()
    {
        if (File.Exists(Previous)) File.Delete(Previous);
        File.Move(Exe, Previous);
        try { File.Move(Pending, Exe); }
        catch { File.Move(Previous, Exe); throw; }
        Process.Start(new ProcessStartInfo(Exe, "--updated") { UseShellExecute = false });
    }

    /// <summary>Removes the build that was replaced. Called at startup.</summary>
    public static void Cleanup()
    {
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                try { if (File.Exists(Previous)) File.Delete(Previous); return; }
                catch { await Task.Delay(1000); }
            }
        });
    }
}
