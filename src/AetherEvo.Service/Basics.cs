using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AetherEvo.Core;
using AetherEvo.Core.Store;

namespace AetherEvo.Service;

/// <summary>Credentials, encrypted by Windows for this user account only. Values never reach the log, the pipe or a model.</summary>
public sealed class Secrets(string folder)
{
    static readonly byte[] Salt = "aether-evo.v1"u8.ToArray();
    readonly ConcurrentDictionary<string, bool> _exists = new(StringComparer.OrdinalIgnoreCase);
    string File_(string name) => Path.Combine(folder, string.Concat(name.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-')) + ".bin");
    public void Set(string name, string value) { Directory.CreateDirectory(folder); var p = File_(name); File.WriteAllBytes(p, ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Salt, DataProtectionScope.CurrentUser)); _exists[p] = true; }
    public string? Get(string name)
    {
        var p = File_(name);
        try
        {
            if (!File.Exists(p)) { _exists[p] = false; return null; }
            _exists[p] = true;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(p), Salt, DataProtectionScope.CurrentUser));
        }
        catch (FileNotFoundException) { _exists[p] = false; return null; }
        catch (CryptographicException) { return null; }
    }
    public bool Has(string name) { var p = File_(name); return _exists.GetOrAdd(p, static path => File.Exists(path)); }
    public void Remove(string name) { var p = File_(name); if (File.Exists(p)) File.Delete(p); _exists[p] = false; }
}

/// <summary>
/// Written by a thread of its own. The drive this lives on has stalled for half a minute at a time, and no request, voice
/// turn or permission check may wait for that.
/// </summary>
public static class Log
{
    static readonly BlockingCollection<string> Lines = new(6000); static readonly Thread Writer = new(Write) { IsBackground = true, Name = "log" };
    static Log() { AppDomain.CurrentDomain.ProcessExit += (_, _) => Finish(); Writer.Start(); }
    static void Write()
    {
        string? madeDir = null;
        var sb = new StringBuilder(1024);
        foreach (var l in Lines.GetConsumingEnumerable())
        {
            sb.Clear(); sb.Append(l);
            while (Lines.TryTake(out var more)) sb.Append(more);
            try
            {
                var p = Paths.In("logs", "core.log");
                var dir = Path.GetDirectoryName(p)!;
                if (!string.Equals(madeDir, dir, StringComparison.OrdinalIgnoreCase)) { Directory.CreateDirectory(dir); madeDir = dir; }
                var info = new FileInfo(p);
                if (info.Exists && info.Length > 4_000_000) File.Move(p, p + ".1", true);
                File.AppendAllText(p, sb.ToString());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { madeDir = null; }
        }
    }
    /// <summary>Never waits. If the drive has been gone so long that the queue is full, the line is dropped.</summary>
    public static void Info(string s) { try { Lines.TryAdd($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {s}{Environment.NewLine}"); } catch (InvalidOperationException) { } }
    public static void Error(string where, Exception e) => Info($"ERROR {where}: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
    /// <summary>On the way out: gives the last lines a moment to reach the drive.</summary>
    public static void Finish() { if (Lines.IsAddingCompleted) return; Lines.CompleteAdding(); Writer.Join(1500); }
}

/// <summary>Counts what each outside service was used for, so limits and cost are facts rather than hopes.</summary>
public sealed class Usage(Db db, Settings settings, IClock clock)
{
    string Today => clock.Now.LocalDateTime.ToString("yyyy-MM-dd");
    public void Add(string provider, long unitsIn = 0, long unitsOut = 0, double cost = 0) => db.Exec("INSERT INTO usage VALUES($day,$provider,1,$unitsIn,$unitsOut,$cost) ON CONFLICT(day,provider) DO UPDATE SET requests=requests+1, units_in=units_in+$unitsIn, units_out=units_out+$unitsOut, cost=cost+$cost", new { day = Today, provider, unitsIn, unitsOut, cost });
    public long Requests(string provider) => db.Scalar("SELECT requests FROM usage WHERE day=$day AND provider=$provider", new { day = Today, provider }) as long? ?? 0;
    public long RequestsTotal(IReadOnlyCollection<string>? providers = null)
    {
        if (providers == null) return Convert.ToInt64(db.Scalar("SELECT COALESCE(SUM(requests),0) FROM usage WHERE day=$day", new { day = Today }));
        if (providers.Count == 0) return 0;
        var set = providers as ISet<string> ?? new HashSet<string>(providers, StringComparer.Ordinal);
        var rows = db.Query("SELECT provider, requests FROM usage WHERE day=$day", new { day = Today }, r => (P: r.Str("provider"), N: r.Int("requests")));
        long total = 0;
        foreach (var (p, n) in rows) if (set.Contains(p)) total += n;
        return total;
    }
    public List<object> Month() => db.Query<object>("SELECT provider, SUM(requests) r, SUM(units_in) i, SUM(units_out) o, SUM(cost) c FROM usage WHERE day>=$from GROUP BY provider ORDER BY provider", new { from = clock.Now.LocalDateTime.ToString("yyyy-MM-01") }, x => new { provider = x.Str("provider"), requests = x.Int("r"), unitsIn = x.Int("i"), unitsOut = x.Int("o"), cost = x.Num("c") });
    /// <summary>The paid budget is zero until the owner changes it, and anything with a price checks here first.</summary>
    public bool MaySpend(double cost) => cost <= 0 || cost + Convert.ToDouble(db.Scalar("SELECT COALESCE(SUM(cost),0) FROM usage WHERE day>=$from", new { from = clock.Now.LocalDateTime.ToString("yyyy-MM-01") })) <= settings.Number("budget.month", 0);
}

/// <summary>One HTTP client for public pages: size-limited, time-limited, and unable to reach this PC or the home network.</summary>
public static class Web
{
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxAutomaticRedirections = 5,
        ConnectCallback = async (ctx, c) =>
        {
            var all = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, c); var ok = all.Where(Public).ToArray();
            if (ok.Length == 0) throw new HttpRequestException("That address points inside a private network, so I won't open it.");
            var s = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try { await s.ConnectAsync(ok, ctx.DnsEndPoint.Port, c); return new System.Net.Sockets.NetworkStream(s, true); } catch { s.Dispose(); throw; }
        },
    }) { Timeout = TimeSpan.FromSeconds(15), DefaultRequestHeaders = { { "User-Agent", Identity.UserAgent } } };

    public static bool Public(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4(); if (IPAddress.IsLoopback(a)) return false; var b = a.GetAddressBytes();
        return b.Length == 4 ? !(b[0] is 0 or 10 or 127 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and < 128 || b[0] >= 224) : !(a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6UniqueLocal || a.IsIPv6Multicast || a.Equals(IPAddress.IPv6Any));
    }

    public static async Task<byte[]> Bytes(string url, int max = 4_000_000, CancellationToken c = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new ArgumentException("Not a web address.");
        var r = await Http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, c); // a busy server says how long to wait, and is left alone for that long
        for (int i = 0; i < 2 && r.StatusCode == HttpStatusCode.TooManyRequests && (r.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1 + i)) is var rest && rest < TimeSpan.FromSeconds(7); i++) { r.Dispose(); await Task.Delay(rest + TimeSpan.FromMilliseconds(200), c); r = await Http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, c); }
        using var _ = r; r.EnsureSuccessStatusCode();
        if (r.Content.Headers.ContentLength is { } len && len > max) throw new InvalidDataException("That page is too large.");
        var cap = r.Content.Headers.ContentLength is { } cl && cl > 0 && cl <= max ? (int)cl : 0;
        using var s = await r.Content.ReadAsStreamAsync(c); using var m = cap > 0 ? new MemoryStream(cap) : new MemoryStream(); var b = new byte[16384]; int n;
        while ((n = await s.ReadAsync(b, c)) > 0) { if (m.Length + n > max) throw new InvalidDataException("That page is too large."); m.Write(b, 0, n); }
        return m.ToArray();
    }
    public static async Task<string> Text(string url, int max = 2_000_000, CancellationToken c = default) => Encoding.UTF8.GetString(await Bytes(url, max, c));

    /// <summary>Readable text of a page. Scripts, styles and markup are discarded, and the result is treated as untrusted.</summary>
    public static string Plain(string html, int limit = 6000)
    {
        if (html.Length > 250_000) html = html[..250_000];
        const System.Text.RegularExpressions.RegexOptions O = System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline;
        var t = TimeSpan.FromSeconds(2); string R(string s, string p, string w) => System.Text.RegularExpressions.Regex.Replace(s, p, w, O, t);
        var m = System.Text.RegularExpressions.Regex.Match(html, "<(article|main)[ >].*</\\1>", O, t); if (m.Success && m.Length > 600) html = m.Value;
        html = R(html, "<(script|style|noscript|svg|nav|footer|header|form|aside)[ >].*?</\\1>", " "); html = R(html, "</(p|div|h[1-6]|li|tr)>|<br[^>]*>", "\n"); html = WebUtility.HtmlDecode(R(html, "<[^>]+>", " "));
        html = string.Join('\n', html.Split('\n').Select(l => R(l, @"\s+", " ").Trim()).Where(l => l.Length > 25)); return html.Length > limit ? html[..limit] : html;
    }
}
