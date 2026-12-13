using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using Bad = Lunyx.Api.Bad;

namespace Lunyx.Core;

// New versions from GitHub: the newest release of the Lunyx repository (api.github.com …/releases/latest,
// which leaves out drafts and pre-releases) and the Lunyx.exe attached to it. A release is made by pushing a
// tag vX.Y.Z that matches <Version> in native/Lunyx.csproj: .github/workflows/release.yml builds the exe and
// attaches it.
//
// Install downloads the exe to %LOCALAPPDATA%\Lunyx\update and checks it against the release (its size, its
// SHA-256 when GitHub gives one, and the product name and version written in the file itself) before anything
// is changed. Windows keeps a running exe locked but lets it be renamed (as build.cmd does), so this one is
// moved aside into the update folder and the new one takes its path: Start with Windows and the Send to
// shortcut keep working. The new copy is started with --updated <pid>, waits for this one to quit, and
// deletes what is left in the update folder.
//
// The automatic check (settings "updateCheck", on by default) asks GitHub at most once every 20 hours, and the
// tray says once per version that a new one is out. Nothing is downloaded until the user presses Install.
//   settings "updateChecked": when GitHub was last asked (Unix seconds)
//   settings "updateSeen":    the newest version the tray has told the user about
static class Updates
{
    public const string Repo = "umang988/lunyx";
    const string AssetName = "Lunyx.exe";
    static readonly string ReleasesPage = $"https://github.com/{Repo}/releases";

    // This copy's version: <Version> in Lunyx.csproj, as major.minor.patch.
    public static readonly Version Current = Norm(typeof(Updates).Assembly.GetName().Version);
    public static string CurrentText => Current.ToString(3);

    sealed record Release(Version Version, string Tag, string Name, string Notes, string Url, DateTimeOffset? Date,
        string Download, long Size, string Sha256);

    static readonly object gate = new();
    static Release latest;          // GitHub's newest release, as last read in this run
    static bool none;               // GitHub has no release at all yet
    static DateTime? checkedAt;     // when GitHub was last asked in this run
    static string phase = "idle";   // idle · checking · downloading · installing
    static string error;            // why the last check or install failed
    static long got;                // bytes downloaded so far
    static CancellationTokenSource cancel;
    static int updatedFlag;         // 1 until the page has been told that this copy came from an update

    static readonly HttpClient http = MakeClient();

    static HttpClient MakeClient()
    {
        var c = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(15) })
        { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Lunyx", Current.ToString(3)));
        return c;
    }

    // GitHub's API; for a test (--update-feed, a loopback address only) a release answer served from this PC.
    static string Feed => App.Options.UpdateFeed ?? $"https://api.github.com/repos/{Repo}/releases/latest";

    // Only this repository's release files are downloaded (GitHub then redirects to its file store).
    static bool Trusted(string url) =>
        url.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase)
        || (App.Options.UpdateFeed != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback);

    static string Folder => Path.Combine(Paths.Local, "update");

    // ---------------------------------------------------------------- start

    // From App's start: tidies up after an update, then checks now and then (if the user leaves that on).
    public static void Start(bool updated)
    {
        updatedFlag = updated ? 1 : 0;
        _ = Task.Run(async () =>
        {
            Clean();
            await Task.Delay(TimeSpan.FromSeconds(30));
            while (!App.Quitting)
            {
                try { await Auto(); }
                catch (Exception e) { Log.Write("update check: " + e.Message); }
                await Task.Delay(TimeSpan.FromHours(1));
            }
        });
    }

    // True once, for the page's first look after an update, so it can say Lunyx was updated.
    public static bool TakeUpdated() => Interlocked.Exchange(ref updatedFlag, 0) == 1;

    // What an update left: the old exe (deleted once it no longer runs) and unfinished downloads.
    static void Clean()
    {
        try
        {
            if (Directory.Exists(Folder))
                foreach (var f in Directory.GetFiles(Folder))
                    try { File.Delete(f); } catch { /* the old copy has not quit yet: next time */ }
        }
        catch { /* nothing to tidy */ }
        try
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(Paths.Exe), ".Lunyx-old-*.exe"))
                try { File.Delete(f); } catch { /* still running */ }
        }
        catch { /* the exe's folder cannot be listed */ }
    }

    static async Task Auto()
    {
        if (!Settings.UpdateCheck) return;
        bool known;
        lock (gate) known = checkedAt != null;
        var seen = ParseTag(Settings.Str("updateSeen"));
        // At most once every 20 hours; and once at start while a version the tray told about is not installed
        // yet, so Settings can offer it again.
        bool due = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Lunyx.Api.Args.Number(Settings.Get("updateChecked")) >= 20 * 3600;
        bool pending = !known && seen != null && seen > Current;
        if (!due && !pending) return;
        await Check();
        Release r;
        lock (gate) r = latest;
        if (r == null || r.Version <= Current || (seen != null && seen >= r.Version)) return;
        Settings.Save(new JsonObject { ["updateSeen"] = r.Version.ToString(3) });
        App.Notify($"Lunyx {r.Version.ToString(3)} is available", "Open Lunyx, then Settings, to install it.");
    }

    // ---------------------------------------------------------------- for the page

    public static object State()
    {
        lock (gate)
        {
            var r = latest;
            return new
            {
                current = CurrentText,
                phase, error, none, got,
                repo = Repo,
                checkedAt = checkedAt is DateTime t ? new DateTimeOffset(t).ToUnixTimeMilliseconds() : (long?)null,
                available = r != null && r.Version > Current,
                latest = r == null ? null : new
                {
                    version = r.Version.ToString(3), tag = r.Tag, name = r.Name, notes = r.Notes,
                    date = r.Date?.ToUnixTimeMilliseconds(), size = r.Size, file = r.Download != null,
                },
                auto = Settings.UpdateCheck,
                // What a restart would stop, for Install's question.
                busy = new { transfers = Api.Transfers.ActiveCount, mirrors = Mirror.Mirrors.Running },
            };
        }
    }

    static void Push() => Api.Api.Send("update", State());

    // Asks GitHub for its newest release. A failure is kept in the state, not thrown.
    public static async Task<object> Check()
    {
        lock (gate)
        {
            if (phase != "idle") return State();
            phase = "checking";
            error = null;
        }
        Push();
        try
        {
            var r = await Fetch();
            lock (gate) { latest = r; none = r == null; checkedAt = DateTime.Now; }
            Settings.Save(new JsonObject { ["updateChecked"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        }
        catch (Exception e)
        {
            Log.Write("update check: " + e.Message);
            lock (gate) error = Say(e);
        }
        finally { lock (gate) phase = "idle"; }
        Push();
        return State();
    }

    static async Task<Release> Fetch()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Feed);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var res = await http.SendAsync(req, timeout.Token);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;   // no release yet
        if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new Bad("GitHub has had too many questions from this network for now. Try again in an hour.");
        if (!res.IsSuccessStatusCode) throw new Bad($"GitHub answered {(int)res.StatusCode} {res.ReasonPhrase}.");
        var o = JsonNode.Parse(await res.Content.ReadAsStringAsync(timeout.Token)) as JsonObject
            ?? throw new Bad("GitHub's answer could not be read.");

        static string str(JsonNode n, string k) => n?[k] is JsonValue v && v.TryGetValue(out string s) ? s : null;
        var tag = str(o, "tag_name");
        var version = ParseTag(tag) ?? throw new Bad($"The newest release on GitHub ({tag ?? "no tag"}) has no version number.");
        var asset = (o["assets"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(a => string.Equals(str(a, "name"), AssetName, StringComparison.OrdinalIgnoreCase));
        long size = asset == null ? 0 : (long)Math.Max(0, Lunyx.Api.Args.Number(asset["size"]));
        var digest = str(asset, "digest");
        var sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : null;
        var download = str(asset, "browser_download_url");
        if (download != null && !Trusted(download)) download = null;
        DateTimeOffset? date = DateTimeOffset.TryParse(str(o, "published_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        var url = str(o, "html_url");
        if (url == null || !url.StartsWith($"https://github.com/{Repo}/", StringComparison.OrdinalIgnoreCase)) url = ReleasesPage;
        return new Release(version, tag, str(o, "name"), str(o, "body"), url, date, download, size, sha);
    }

    // Starts the download and install in the background; the page follows it through "update" notices.
    public static object Install()
    {
        Release r;
        CancellationToken ct;
        lock (gate)
        {
            if (phase is "downloading" or "installing") throw new Bad("Lunyx is already updating.");
            if (phase == "checking") throw new Bad("Lunyx is still asking GitHub. Try again in a moment.");
            r = latest;
            if (r == null || r.Version <= Current) throw new Bad("There is no newer version to install.");
            if (r.Download == null) throw new Bad($"Release {r.Tag} has no {AssetName} to install. Get it from its GitHub page instead.");
            // A development build runs from bin\ beside its Lunyx.dll: replacing only its exe would break it.
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Lunyx.dll")))
                throw new Bad("This is a development build of Lunyx, which can't replace itself. Build it with native\\build.cmd instead.");
            phase = "downloading";
            error = null;
            got = 0;
            cancel?.Dispose();
            cancel = new CancellationTokenSource();
            ct = cancel.Token;
        }
        _ = Task.Run(() => Run(r, ct));
        return State();
    }

    public static void Cancel() { lock (gate) cancel?.Cancel(); }

    // The release's page on GitHub, in the user's browser.
    public static void OpenPage()
    {
        string url;
        lock (gate) url = latest?.Url ?? ReleasesPage;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
    }

    // ---------------------------------------------------------------- install

    static async Task Run(Release r, CancellationToken ct)
    {
        var file = Path.Combine(Folder, $"Lunyx-{r.Version.ToString(3)}.exe");
        var part = file + ".part";
        try
        {
            Directory.CreateDirectory(Folder);
            Push();
            await Download(r, part, ct);
            Verify(r, part);
            File.Move(part, file, true);
            lock (gate) phase = "installing";
            Push();
            Replace(file);
            Log.Write($"update: {CurrentText} -> {r.Version.ToString(3)}, restarting");
            _ = Application.Current.Dispatcher.BeginInvoke(new Action(App.Quit));
            // The new copy waits for this one to quit; should closing hang, it must not wait in vain.
            _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => Environment.Exit(0));
        }
        catch (Exception e)
        {
            bool cancelled = ct.IsCancellationRequested;
            Log.Write(cancelled ? "update: cancelled" : "update: " + e);
            lock (gate) { phase = "idle"; error = cancelled ? null : Say(e); }
            try { File.Delete(part); } catch { /* not there */ }
            try { File.Delete(file); } catch { /* not there */ }
            Push();
        }
    }

    static async Task Download(Release r, string part, CancellationToken ct)
    {
        using var res = await http.GetAsync(r.Download, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode) throw new Bad($"The download failed: GitHub answered {(int)res.StatusCode} {res.ReasonPhrase}.");
        await using var src = await res.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true);
        var buf = new byte[1 << 16];
        var tick = Stopwatch.StartNew();
        while (true)
        {
            int n;
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stall.CancelAfter(TimeSpan.FromSeconds(30));
                try { n = await src.ReadAsync(buf, stall.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new Bad("The download stopped: nothing came from GitHub for 30 seconds."); }
            }
            if (n == 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            long now;
            lock (gate) now = got += n;
            if (r.Size > 0 && now > r.Size) throw new Bad("The download is bigger than the release says. Nothing was changed.");
            if (tick.ElapsedMilliseconds >= 250) { tick.Restart(); Push(); }
        }
        Push();
    }

    // The file must be what the release says it is before it replaces anything.
    static void Verify(Release r, string file)
    {
        long len = new FileInfo(file).Length;
        if (r.Size > 0 && len != r.Size)
            throw new Bad($"The download is incomplete ({len:N0} of {r.Size:N0} bytes). Nothing was changed.");
        if (r.Sha256 != null)
        {
            using var f = File.OpenRead(file);
            if (Convert.ToHexStringLower(SHA256.HashData(f)) != r.Sha256)
                throw new Bad("The download does not match the release's checksum. Nothing was changed.");
        }
        var info = FileVersionInfo.GetVersionInfo(file);
        if (info.ProductName != "Lunyx" || !Version.TryParse(info.FileVersion, out var v))
            throw new Bad($"The {AssetName} in release {r.Tag} is not the Lunyx app. Nothing was changed.");
        // A release whose exe was built with an older <Version> would otherwise be offered again and again.
        if (Norm(v) != r.Version)
            throw new Bad($"The {AssetName} in release {r.Tag} is version {Norm(v).ToString(3)}, not {r.Version.ToString(3)}. Nothing was changed.");
    }

    // Puts the new exe in place of the running one and starts it. On failure the old one is put back.
    static void Replace(string fresh)
    {
        var exe = Paths.Exe;
        var name = $"old-{Guid.NewGuid().ToString("n")[..8]}.exe";
        string aside = Path.Combine(Folder, name);
        // A move within one drive is a rename, which Windows allows for a running exe; across drives it would
        // be a copy and a delete, which it does not. Then the old exe waits, hidden, in its own folder.
        bool sameDrive = string.Equals(Path.GetPathRoot(Path.GetFullPath(Folder)), Path.GetPathRoot(exe), StringComparison.OrdinalIgnoreCase);
        try
        {
            if (!sameDrive) throw new IOException("another drive");
            File.Move(exe, aside);
        }
        catch (IOException)
        {
            aside = Path.Combine(Path.GetDirectoryName(exe), ".Lunyx-" + name);
            File.Move(exe, aside);
            try { File.SetAttributes(aside, FileAttributes.Hidden); } catch { /* only cosmetic */ }
        }

        try { File.Move(fresh, exe); }
        catch { try { File.Move(aside, exe); } catch { /* left where it is */ } throw; }

        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) };
            start.ArgumentList.Add("--updated");
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            if (App.Options.Profile != null) { start.ArgumentList.Add("--profile"); start.ArgumentList.Add(App.Options.Profile); }
            Process.Start(start)?.Dispose();
        }
        catch
        {
            // It did not start: this version goes back, so Lunyx still opens next time.
            try { File.Move(exe, fresh, true); File.Move(aside, exe); } catch { /* left as it is */ }
            throw;
        }
    }

    // ---------------------------------------------------------------- helpers

    // "v1.2.3", "1.2" → 1.2.3 and 1.2.0; null when it has no version number.
    static Version ParseTag(string s)
    {
        var m = Regex.Match(s ?? "", @"^\s*[vV]?(\d{1,5})\.(\d{1,5})(?:\.(\d{1,5}))?");
        if (!m.Success) return null;
        int n(int g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        return new Version(n(1), n(2), n(3));
    }

    static Version Norm(Version v) => v == null ? new Version(0, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));

    static string Say(Exception e) => e switch
    {
        Bad => e.Message,
        UnauthorizedAccessException => $"Lunyx can't replace its own file in {Path.GetDirectoryName(Paths.Exe)}. Get the new version from its GitHub page instead.",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError }
            => "Could not reach GitHub. Check this PC's internet connection.",
        HttpRequestException => "Could not reach GitHub: " + e.Message,
        OperationCanceledException => "GitHub did not answer in time.",
        _ => e.Message,
    };
}
