using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CuePlayer;

/// <summary>
/// A newer version is announced by a small file on fastvideo.ch (player-version.json, written when a setup is built and uploaded by hand
/// after the setup is on GitHub). The player looks shortly after its start and then once a day, in the background; without internet
/// nothing happens. It asks only at the start and can be told not to; the note in the header stays until the update is installed.
/// Nothing is loaded or installed without a click in the window. The choice is in update.json next to show.json.
/// Same rules and file format as FastVideo Tally and the SRT programs (control/update_windows.go), with a file of its own.
/// </summary>
internal sealed class Updater : IDisposable
{
#if UPDATE_TEST
    // test copy (dotnet build -p:UpdateTest=true): local web server, no administrator question
    private const string VersionFile = "http://127.0.0.1:8977/player-version.json", Downloads = "http://127.0.0.1:8977/", Verb = "open";
#else
    private const string VersionFile = "https://fastvideo.ch/player-version.json";
    private const string Downloads = "https://github.com/peteraellig/";   // a setup from anywhere else is not taken
    private const string Verb = "runas";                                  // Windows asks for administrator rights
#endif
    private const string Program = "player";
    private const long MaxSize = 1L << 30;

    /// <summary>One entry of the file: programs -> player -> windows.</summary>
    internal sealed record Release(string Version, string Url, string Sha256, long Size, string Notes);

    private readonly object _sync = new();
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _end = new();
    private readonly string _configFile = Path.Combine(ShowStore.Folder, "update.json");
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "fastvideo-update", Program);
    public static string Current { get; } = typeof(Updater).Assembly.GetName().Version?.ToString() ?? "0";

    private Release? _release;                 // newer than this program
    private bool _checked, _show, _ask = true;
    private string _phase = "", _error = "";   // phase: "", download, confirm (Windows asks), leaving
    private long _loaded;
    private CancellationTokenSource? _download;

    /// <summary>Just before Windows asks: the window saves the show; false = it could not be saved, no update.</summary>
    public Func<bool>? BeforeSetup;
    /// <summary>The setup is running (pool thread): the window closes now, without questions.</summary>
    public Action? Leave;

    public Updater()
    {
        _http = new HttpClient(new SocketsHttpHandler { MaxAutomaticRedirections = 5, ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("fastvideo-update");
        _http.DefaultRequestHeaders.CacheControl = new() { NoCache = true };
        try
        {
            if (File.Exists(_configFile))
                using (var d = JsonDocument.Parse(File.ReadAllText(_configFile))) _ask = d.RootElement.GetProperty("ask").GetBoolean();
        }
        catch (Exception e) { Log.Write("update.json cannot be read: " + e.Message); }
    }

    public void Start() => _ = Task.Run(async () =>
    {
        DeleteFolder();   // the setup of the last update
        try
        {
            await Task.Delay(5000, _end.Token);
            for (bool first = true; ; first = false)
            {
                var wait = TimeSpan.FromHours(24);
                try { await Check(first); }
                catch (Exception e) when (!_end.IsCancellationRequested)
                {
                    if (first) Log.Write("no answer about new versions: " + e.Message);
                    wait = TimeSpan.FromHours(1);
                }
                await Task.Delay(wait, _end.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    });

    /// <summary>Is version a higher than b? Numbers are compared, not letters: 0.1.0.100 is newer than 0.1.0.99.</summary>
    internal static bool Newer(string a, string b)
    {
        if (!VersionOk(a) || !VersionOk(b)) return false;
        var x = a.Split('.').Select(int.Parse).ToArray();
        var y = b.Split('.').Select(int.Parse).ToArray();
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int n = i < x.Length ? x[i] : 0, m = i < y.Length ? y[i] : 0;
            if (n != m) return n > m;
        }
        return false;
    }

    private static bool VersionOk(string v) => Regex.IsMatch(v, @"\A[0-9]{1,5}(\.[0-9]{1,5}){1,4}\z");

    /// <summary>Takes the entry of this program out of the file (null = none). An entry that is not complete counts as an error.</summary>
    internal static Release? Parse(string json)
    {
        using var d = JsonDocument.Parse(json);
        if (!d.RootElement.TryGetProperty("programs", out var ps) || !ps.TryGetProperty(Program, out var p) || !p.TryGetProperty("windows", out var w)) return null;
        string S(string n) => w.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        long size = w.TryGetProperty("size", out var z) && z.TryGetInt64(out var l) ? l : 0;
        var r = new Release(S("version"), S("url"), S("sha256").ToLowerInvariant(), size, S("notes"));
        if (!VersionOk(r.Version) || !Regex.IsMatch(r.Sha256, @"\A[0-9a-f]{64}\z") || size < 1 || size > MaxSize
            || !r.Url.StartsWith(Downloads, StringComparison.Ordinal) || (r.Notes != "" && !r.Notes.StartsWith(Downloads, StringComparison.Ordinal)))
            throw new FormatException("the entry of this program is not valid");
        return r;
    }

    private async Task Check(bool atStart)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        string json;
        using (var res = await _http.GetAsync(VersionFile, HttpCompletionOption.ResponseHeadersRead, stop.Token))
        {
            res.EnsureSuccessStatusCode();
            using var s = await res.Content.ReadAsStreamAsync(stop.Token);
            var buf = new byte[1 << 16];
            int n = await s.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, stop.Token);
            json = System.Text.Encoding.UTF8.GetString(buf, 0, n).TrimStart('\uFEFF');
        }
        var r = Parse(json);
        if (r != null && !Newer(r.Version, Current)) r = null;
        if (r != null)   // the file may be online before the setup is: then it is no update yet
        {
            using var head = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, r.Url), stop.Token);
            head.EnsureSuccessStatusCode();
        }
        lock (_sync)
        {
            _checked = true;
            if (_phase != "") return;   // an update is running with the entry read before
            if (r != null && _release?.Version != r.Version) Log.Write($"version {r.Version} is available");
            _release = r;
            _show = atStart && r != null && _ask;
        }
    }

    /// <summary>For the page (part of the state message).</summary>
    public object Status()
    {
        lock (_sync)
            return new
            {
                @checked = _checked, version = _release?.Version ?? "", size = _release?.Size ?? 0, notes = _release?.Notes ?? "", ask = _ask, show = _show,
                phase = _phase, percent = _release == null ? 0 : (int)(_loaded * 100 / _release.Size), error = _error,
            };
    }

    /// <summary>The question is on the screen: it does not come again by itself.</summary>
    public void Asked() { lock (_sync) _show = false; }

    public void SetAsk(bool ask)
    {
        lock (_sync)
        {
            var tmp = _configFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { ask }));
            File.Move(tmp, _configFile, true);
            _ask = ask;
        }
    }

    public void Cancel() { lock (_sync) if (_phase == "download") _download?.Cancel(); }

    /// <summary>Address of the page with the changes (null = none).</summary>
    public string? Notes { get { lock (_sync) return _release?.Notes is { Length: > 0 } n ? n : null; } }

    /// <summary>Loads the setup, starts it and ends the player. Until Windows has been told yes, everything goes on running.</summary>
    public void Install()
    {
        Release r; CancellationTokenSource cancel;
        lock (_sync)
        {
            if (_phase != "" || _release == null) return;
            r = _release;
            _phase = "download"; _loaded = 0; _error = ""; _show = false;
            _download = cancel = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
        }
        _ = Task.Run(async () =>
        {
            try { await Run(r, cancel.Token); }
            catch (Exception e)
            {
                bool byHand = cancel.IsCancellationRequested;
                lock (_sync) { _phase = ""; _loaded = 0; _error = byHand ? "" : e.Message; }
                Log.Write("update not installed: " + (byHand ? "cancelled" : e.Message));
                DeleteFolder();
            }
        });
    }

    private async Task Run(Release r, CancellationToken ct)
    {
        Log.Write($"update to {r.Version}: loading {r.Url}");
        var path = await Load(r, ct);
        // the file is checked while nobody can change it, and stays so until the setup is started
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (f.Length != r.Size || Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct)) != r.Sha256)
            throw new InvalidDataException("the downloaded setup is not the published one, it was deleted");
        lock (_sync) { ct.ThrowIfCancellationRequested(); _phase = "confirm"; }
        if (BeforeSetup?.Invoke() == false) throw new IOException("the cue list could not be saved, nothing was installed");
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = Verb })?.Dispose(); }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { throw new InvalidOperationException("the Windows confirmation was refused, nothing was installed"); }
        Log.Write($"setup of version {r.Version} is running, the player ends for it");
        lock (_sync) _phase = "leaving";
        Leave?.Invoke();
    }

    private async Task<string> Load(Release r, CancellationToken ct)
    {
        DeleteFolder();
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"FastVideoMediaPlayer-Setup-{r.Version}.exe");
        // a download that stands still for 30 s is given up
        using var still = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            still.CancelAfter(30_000);
            using var res = await _http.GetAsync(r.Url, HttpCompletionOption.ResponseHeadersRead, still.Token);
            res.EnsureSuccessStatusCode();
            using var s = await res.Content.ReadAsStreamAsync(still.Token);
            using var f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[1 << 17];
            for (long total = 0; ;)
            {
                int n = await s.ReadAsync(buf, still.Token);
                if (n == 0) break;
                still.CancelAfter(30_000);
                total += n;
                if (total > r.Size) break;   // longer than announced: found by the check
                await f.WriteAsync(buf.AsMemory(0, n), still.Token);
                lock (_sync) _loaded = total;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("the setup could not be loaded: no answer"); }
        catch (Exception e) when (e is HttpRequestException or IOException) { throw new IOException("the setup could not be loaded: " + e.Message); }
        return path;
    }

    private static void DeleteFolder() { try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); } catch { } }

    public void Dispose() { _end.Cancel(); }
}
