using System.Net.Http;
using System.Net.Sockets;

namespace LastAlive.Core;

/// <summary>
/// Riot stamps kills with its servers' clock; recordings are stamped with this PC's clock.
/// A PC clock that is a few seconds out moves every clip by that much, so measure the difference.
/// </summary>
public static class ClockCheck
{
    static readonly string[] Servers = { "time.cloudflare.com", "time.windows.com", "pool.ntp.org" };

    /// <summary>Seconds this PC's clock is ahead of real time (negative when behind), or null when no time server answered.</summary>
    public static async Task<double?> AheadSeconds()
    {
        foreach (var host in Servers)
        {
            try { return await Sntp(host); } catch { }
        }
        try { return await HttpDate(); } catch { return null; }
    }

    static async Task<double> Sntp(string host)
    {
        using var udp = new UdpClient();
        udp.Connect(host, 123);
        var req = new byte[48];
        req[0] = 0x1B; // version 3, client
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var sent = DateTime.UtcNow;
        await udp.SendAsync(req, cts.Token);
        var res = (await udp.ReceiveAsync(cts.Token)).Buffer;
        var got = DateTime.UtcNow;
        if (res.Length < 48) throw new InvalidOperationException("Short reply.");
        var received = Stamp(res, 32);
        var replied = Stamp(res, 40);
        if (replied.Year < 2020) throw new InvalidOperationException("Server has no time.");
        // Standard offset: how far the server is ahead of us. We want the opposite sign.
        double serverAhead = ((received - sent).TotalSeconds + (replied - got).TotalSeconds) / 2;
        return -serverAhead;
    }

    static DateTime Stamp(byte[] b, int at)
    {
        ulong secs = ((ulong)b[at] << 24) | ((ulong)b[at + 1] << 16) | ((ulong)b[at + 2] << 8) | b[at + 3];
        ulong frac = ((ulong)b[at + 4] << 24) | ((ulong)b[at + 5] << 16) | ((ulong)b[at + 6] << 8) | b[at + 7];
        return new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs + frac / 4294967296.0);
    }

    /// <summary>Fallback when UDP is blocked: a web server's Date header, good to about half a second.</summary>
    static async Task<double> HttpDate()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var sent = DateTime.UtcNow;
        using var res = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "https://www.cloudflare.com/"));
        var got = DateTime.UtcNow;
        var date = res.Headers.Date ?? throw new InvalidOperationException("No date.");
        var mid = sent + (got - sent) / 2;
        return (mid - date.UtcDateTime.AddSeconds(0.5)).TotalSeconds;
    }
}
