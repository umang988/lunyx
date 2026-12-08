using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

// The phone's apps: the ones with an icon in the launcher, with their names. adb itself only knows
// package names; scrcpy's server asks Android for the names (list_apps=true), so it is used for that.
static class AppsApi
{
    static readonly ConcurrentDictionary<string, (DateTime at, List<object> apps)> cache = new();
    static readonly Regex Pkg = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$");

    public static void Register()
    {
        Api.On("apps.list", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            if (!a.Truthy("fresh") && cache.TryGetValue(link.Serial, out var c) && DateTime.Now - c.at < TimeSpan.FromMinutes(10)) return c.apps;
            var apps = await List(link);
            cache[link.Serial] = (DateTime.Now, apps);
            return apps;
        });

        Api.On("apps.launch", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var pkg = Package(a.Str("package"));
            var r = await Adb.Shell(link.Serial, $"monkey -p {pkg} -c android.intent.category.LAUNCHER 1");
            if (r.Text.Contains("No activities found", StringComparison.Ordinal)) throw new Bad("That app cannot be opened from here.");
            return true;
        });

        Api.On("apps.stop", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            await Adb.Shell(link.Serial, "am force-stop " + Package(a.Str("package")));
            return true;
        });

        // Android's own page for the app (storage, permissions, notifications), on the phone.
        Api.On("apps.details", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            await Adb.Shell(link.Serial, "am start -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:" + Package(a.Str("package")));
            return true;
        });

        // Only apps the user installed: removing a phone's own apps can break it.
        Api.On("apps.uninstall", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var pkg = Package(a.Str("package"));
            var r = await Adb.Shell(link.Serial, "pm list packages -3 " + pkg);
            if (!r.Out.Split('\n').Any(l => l.Trim() == "package:" + pkg)) throw new Bad("Lunyx only removes apps you installed yourself.");
            r = await Adb.Shell(link.Serial, "pm uninstall " + pkg, timeoutMs: 60000);
            if (!r.Out.Contains("Success", StringComparison.Ordinal)) throw new Bad(r.Text.Length > 0 ? r.Text : "The phone did not remove it.");
            cache.TryRemove(link.Serial, out _);
            return true;
        });

        // Installs APK files from the PC, streamed straight into the installer (no copy left on the phone).
        Api.On("apps.install", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var files = a.Arr("paths").Select(n => n?.GetValue<string>()).Where(p => p != null && p.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && File.Exists(p)).ToList();
            if (files.Count == 0) throw new Bad("Choose an .apk file.");
            return await Install(link, files);
        });

        // Copies an app's APK to the PC.
        Api.On("apps.save", async a =>
        {
            var phone = a.Str("phone");
            var link = Devices.Pick(phone);
            var pkg = Package(a.Str("package"));
            var r = await Adb.Shell(link.Serial, "pm path " + pkg);
            var path = r.Out.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("package:") && l.EndsWith("/base.apk"))?[8..]
                ?? r.Out.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("package:"))?[8..]
                ?? throw new Bad("The phone did not say where that app is.");
            var dir = Path.Combine(Paths.Received, "Apps");
            return Transfers.Download(phone, link, new[] { path }, dir).Id;
        });
    }

    // Installs APK files, one after another; answers their names.
    public static async Task<List<string>> Install(Link link, IList<string> files)
    {
        var done = new List<string>();
        try
        {
            foreach (var f in files)
            {
                long size = new FileInfo(f).Length;
                using var c = await Adb.Open(link.Serial, $"exec:cmd package install -r -S {size}");
                await using (var src = File.OpenRead(f)) await src.CopyToAsync(c.S, 1 << 16);
                var text = System.Text.Encoding.UTF8.GetString(await c.ReadAll()).Trim();
                if (!text.Contains("Success", StringComparison.Ordinal)) throw new Bad($"{Path.GetFileName(f)}: {Why(text)}");
                done.Add(Path.GetFileName(f));
            }
        }
        finally { cache.TryRemove(link.Serial, out _); }
        return done;
    }

    public static string Package(string p) => p != null && Pkg.IsMatch(p) && p.Length < 256 ? p : throw new Bad("Not an app name.");

    static string Why(string text)
    {
        var m = Regex.Match(text, @"\[(INSTALL_[A-Z_]+)[:\]]");
        return m.Groups[1].Value switch
        {
            "INSTALL_FAILED_UPDATE_INCOMPATIBLE" => "a different version of this app is installed, signed by someone else. Remove it first.",
            "INSTALL_FAILED_VERSION_DOWNGRADE" => "a newer version is already installed.",
            "INSTALL_FAILED_INSUFFICIENT_STORAGE" => "the phone is out of space.",
            "INSTALL_FAILED_USER_RESTRICTED" => "the phone refused. Allow \"Install via USB\" in Developer options, then try again.",
            "INSTALL_PARSE_FAILED_NO_CERTIFICATES" => "the file is not signed.",
            "INSTALL_FAILED_OLDER_SDK" => "this app needs a newer Android version.",
            _ => text.Length > 0 ? text : "the phone did not install it.",
        };
    }

    // Runs scrcpy's server once with list_apps=true and reads the list from its output:
    //   " * Name<spaces> package" (system app) or " - Name<spaces> package", long names on two lines.
    static async Task<List<object>> List(Link link)
    {
        const string jar = "/data/local/tmp/lunyx-apps.jar";
        using (var sync = await Sync.Open(link.Serial))
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("scrcpy-server"))
            await sync.Send(s, jar, Convert.ToInt32("644", 8), DateTime.Now, null);
        var r = await Adb.Shell(link.Serial, $"CLASSPATH={jar} app_process / com.genymobile.scrcpy.Server 5.0.1 list_apps=true log_level=info cleanup=false; rm -f {jar}", timeoutMs: 90000);
        var third = (await Adb.Shell(link.Serial, "pm list packages -3")).Out.Split('\n')
            .Select(l => l.Trim()).Where(l => l.StartsWith("package:")).Select(l => l[8..]).ToHashSet();
        var apps = new List<object>();
        var lines = r.Out.Replace("\r", "").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var m = Regex.Match(lines[i], @"^ ([*-]) (.+?)\s+(\S+)$");
            string name, pkg;
            if (m.Success && Pkg.IsMatch(m.Groups[3].Value)) { name = m.Groups[2].Value.Trim(); pkg = m.Groups[3].Value; }
            else if (Regex.Match(lines[i], @"^ ([*-]) (.+)$") is { Success: true } m2 && i + 1 < lines.Length && Pkg.IsMatch(lines[i + 1].Trim()))
            { m = m2; name = m2.Groups[2].Value.Trim(); pkg = lines[++i].Trim(); }
            else continue;
            apps.Add(new { name, package = pkg, system = m.Groups[1].Value == "*", user = third.Contains(pkg) });
        }
        if (apps.Count == 0) throw new Bad("The phone did not list its apps." + (r.Err.Length > 0 ? " " + r.Err.Trim().Split('\n').Last() : ""));
        return apps;
    }
}
