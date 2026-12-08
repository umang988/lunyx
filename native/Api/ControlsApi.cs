using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

// The phone's quick settings from the PC: media volume, brightness, Wi-Fi, Bluetooth, Do Not Disturb, dark
// mode, the music that is playing, a link to open, and ringing it to find it. Each is a shell command that
// any Android allows over adb; where newer versions renamed a command, the older one is tried after it.
static class ControlsApi
{
    public static void Register()
    {
        Api.On("controls.get", async a => await Get(Devices.Pick(a.Str("phone"))));

        // { what, value }: volume (0..max), brightness (0..max), auto, wifi, bluetooth, dnd, dark (true/false).
        Api.On("controls.set", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var what = a.Str("what");
            bool on = a.Truthy("value");
            switch (what)
            {
                case "volume":
                    await Run(link, $"cmd media_session volume --stream 3 --set {a.Int("value", 0, 100, "Not a volume.")} </dev/null");
                    break;
                case "brightness":
                    await Run(link, $"settings put system screen_brightness_mode 0; settings put system screen_brightness {a.Int("value", 0, 4095, "Not a brightness.")}");
                    break;
                case "auto":
                    await Run(link, $"settings put system screen_brightness_mode {(on ? 1 : 0)}");
                    break;
                case "wifi":
                    // Over Wi-Fi alone, turning it off would cut Lunyx off from the phone.
                    if (!on && link.Wifi) throw new Bad("Lunyx reaches the phone over Wi-Fi, so turning Wi-Fi off would disconnect it. Plug in the cable first.");
                    await Either(link, $"cmd wifi set-wifi-enabled {(on ? "enabled" : "disabled")}", $"svc wifi {(on ? "enable" : "disable")}");
                    break;
                case "bluetooth":
                    await Either(link, $"cmd bluetooth_manager {(on ? "enable" : "disable")}", $"svc bluetooth {(on ? "enable" : "disable")}");
                    break;
                case "dnd":
                    // "priority" is what the phone's own Do Not Disturb tile turns on; "on" would be total silence.
                    await Run(link, $"cmd notification set_dnd {(on ? "priority" : "off")}");
                    break;
                case "dark":
                    await Run(link, $"cmd uimode night {(on ? "yes" : "no")}");
                    break;
                default: throw new Bad("Unknown control.");
            }
            // Wi-Fi and Bluetooth take a moment (up to a few seconds) to say they changed.
            if (what is "wifi" or "bluetooth")
            {
                var (ask, want) = what == "wifi"
                    ? ("cmd wifi status 2>/dev/null | head -1", on ? "is enabled" : "is disabled")
                    : ("dumpsys bluetooth_manager 2>/dev/null | grep -m1 'enabled:'", on ? "true" : "false");
                for (int i = 0; i < 10; i++)
                {
                    await Task.Delay(400);
                    if ((await Adb.Shell(link.Serial, ask)).Out.Contains(want, StringComparison.Ordinal)) break;
                }
            }
            return await Get(link);
        });

        // A link typed or pasted on the PC, opened by the phone's browser (or the app for it).
        Api.On("phone.open", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var url = Url(a.Str("url"));
            await OpenUrl(link, url);
            return url;
        });

        Api.On("phone.ring", async a => { await Ring(Devices.Pick(a.Str("phone"))); return true; });
        Api.On("phone.ringStop", async a => { await StopRinging(Devices.Pick(a.Str("phone"))); return true; });
    }

    // ---------------------------------------------------------------- reading them

    const string Read =
        "echo @vol; cmd media_session volume --stream 3 --get </dev/null 2>&1; " +
        "echo @bri; settings get system screen_brightness; settings get system screen_brightness_mode; " +
        // The settings alone mislead: wifi_on 3 is off (airplane mode), and bluetooth_on 2 can stay after
        // Bluetooth is turned off (a moto g35 showed 2 with only BLE scanning on). The services say for sure.
        "echo @wifi; cmd wifi status 2>/dev/null | head -1; settings get global wifi_on; " +
        "echo @bt; dumpsys bluetooth_manager 2>/dev/null | grep -m1 'enabled:'; settings get global bluetooth_on; " +
        "echo @zen; settings get global zen_mode; " +
        "echo @night; cmd uimode night 2>&1; " +
        "echo @media; dumpsys media_session 2>/dev/null | grep -E 'package=|state=PlaybackState|metadata:' ; " +
        "echo @end";

    static async Task<object> Get(Link link)
    {
        var r = await Adb.Shell(link.Serial, Read, timeoutMs: 15000);
        var sec = Sections(r.Out);
        string First(string k) => sec.TryGetValue(k, out var v) ? v.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() : null;
        int? Int(string s) => int.TryParse(s, out var n) ? n : null;

        var vol = Regex.Match(string.Join("\n", sec.GetValueOrDefault("vol") ?? new()), @"volume is (\d+) in range \[(\d+)\.\.(\d+)\]");
        var bri = sec.GetValueOrDefault("bri") ?? new();
        int? brightness = bri.Count > 0 ? Int(bri[0].Trim()) : null;
        int? mode = bri.Count > 1 ? Int(bri[1].Trim()) : null;
        var night = First("night") ?? "";
        int? zen = Int(First("zen"));

        return new
        {
            volume = vol.Success ? int.Parse(vol.Groups[1].Value) : (int?)null,
            volumeMax = vol.Success ? int.Parse(vol.Groups[3].Value) : (int?)null,
            brightness,
            // Most phones count brightness to 255; some (Xiaomi, for one) to 2047 or 4095.
            brightnessMax = brightness is > 2047 ? 4095 : brightness is > 255 ? 2047 : 255,
            auto = mode == 1,
            wifi = State(sec.GetValueOrDefault("wifi"), @"Wifi is (enabled|disabled)", "enabled", s => s is 1 or 2),
            bluetooth = State(sec.GetValueOrDefault("bt"), @"enabled:\s*(true|false)", "true", s => s == 1),
            dnd = zen is int z ? z != 0 : (bool?)null,
            dark = night.Contains("yes", StringComparison.OrdinalIgnoreCase) ? true : night.Contains("no", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null,
            media = Playing(sec.GetValueOrDefault("media") ?? new()),
            via = link.Wifi ? "wifi" : "usb",
            ringing = ringing.ContainsKey(link.Serial),
        };
    }

    // On or off from a service's own words ("Wifi is enabled"), else from the setting's number.
    static bool? State(List<string> lines, string pattern, string yes, Func<int, bool> setting)
    {
        if (lines == null) return null;
        foreach (var l in lines)
        {
            var m = Regex.Match(l, pattern);
            if (m.Success) return m.Groups[1].Value == yes;
        }
        foreach (var l in lines)
            if (int.TryParse(l.Trim(), out var n)) return setting(n);
        return null;
    }

    static Dictionary<string, List<string>> Sections(string text)
    {
        var sec = new Dictionary<string, List<string>>();
        List<string> cur = null;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.StartsWith('@')) { sec[raw[1..].Trim()] = cur = new(); continue; }
            cur?.Add(raw);
        }
        return sec;
    }

    // What the phone is playing, from its media sessions: each lists "package=", then its playback state and
    // "metadata: size=N, description=Title, Artist, Album". The one playing wins, else the first with a title.
    static object Playing(List<string> lines)
    {
        string pkg = null, best = null, bestPkg = null;
        bool playing = false, bestPlaying = false;
        foreach (var l in lines.Select(x => x.Trim()))
        {
            if (l.StartsWith("package=", StringComparison.Ordinal)) { pkg = l[8..]; playing = false; continue; }
            if (l.StartsWith("state=PlaybackState", StringComparison.Ordinal))
            {
                playing = Regex.IsMatch(l, @"\{state=(PLAYING|3\b)");
                continue;
            }
            if (!l.StartsWith("metadata:", StringComparison.Ordinal)) continue;
            var d = Regex.Match(l, @"description=(.*)$");
            if (!d.Success) continue;
            var text = d.Groups[1].Value.Trim();
            if (text.Length == 0 || text == "null" || Regex.IsMatch(text, @"^(null,?\s*)+$")) continue;
            text = Regex.Replace(text, @"(,\s*null)+$", "");
            if (best == null || (playing && !bestPlaying)) { best = text; bestPkg = pkg; bestPlaying = playing; }
        }
        return best == null ? null : new { title = best, package = bestPkg, playing = bestPlaying };
    }

    // ---------------------------------------------------------------- a link

    static readonly Regex Scheme = new(@"^(https?|mailto|geo|market):", RegexOptions.IgnoreCase);

    // A web address as people type it ("example.com/page"), or one of a few safe kinds of link.
    public static string Url(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) throw new Bad("Type or paste a link.");
        if (s.Length > 4000 || s.Any(c => c < ' ')) throw new Bad("That is not a link.");
        if (!Scheme.IsMatch(s))
        {
            if (Regex.IsMatch(s, @"^[a-z][a-z0-9+.\-]*:", RegexOptions.IgnoreCase) && !Regex.IsMatch(s, @"^[^/:]+\.[^/:]+:\d")) throw new Bad("Lunyx opens web links (and mailto:, geo: and market: links).");
            if (!Regex.IsMatch(s, @"^[^\s/]+\.[^\s/]+")) throw new Bad("That is not a link.");
            s = "https://" + s;
        }
        if (s.Any(char.IsWhiteSpace)) throw new Bad("A link has no spaces in it.");
        return s;
    }

    // The text is a link Lunyx would open (for the tray's "Open copied link").
    public static bool IsUrl(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length is < 4 or > 4000 || s.Any(char.IsWhiteSpace)) return false;
        return Regex.IsMatch(s, @"^https?://[^/]+\.[^/]+", RegexOptions.IgnoreCase);
    }

    public static async Task OpenUrl(Link link, string url)
    {
        var r = await Adb.Shell(link.Serial, "am start -a android.intent.action.VIEW -d " + Adb.Quote(url));
        if (r.Text.Contains("Error", StringComparison.Ordinal) || r.Exit != 0)
            throw new Bad("The phone has no app for that link." + (r.Text.Length > 0 ? " (" + r.Text.Split('\n').Last().Trim() + ")" : ""));
    }

    // ---------------------------------------------------------------- finding the phone

    // By serial: the alarm volume the phone had before it was rung, put back when it is stopped.
    static readonly ConcurrentDictionary<string, int> ringing = new();

    // The phone's clock app rings a one-second timer. Timers ring on the alarm stream, which silent mode does
    // not mute and Do Not Disturb lets through, and its volume is turned up first. The phone shows the timer
    // full screen with a Stop button; the timer deletes itself once stopped (SKIP_UI).
    public static async Task Ring(Link link)
    {
        var vol = Regex.Match((await Adb.Shell(link.Serial, "cmd media_session volume --stream 4 --get </dev/null 2>&1")).Text, @"volume is (\d+) in range \[(\d+)\.\.(\d+)\]");
        if (vol.Success)
        {
            int now = int.Parse(vol.Groups[1].Value), max = int.Parse(vol.Groups[3].Value);
            ringing.TryAdd(link.Serial, now);
            if (now < max) await Adb.Shell(link.Serial, $"cmd media_session volume --stream 4 --set {max} </dev/null");
        }
        var r = await Adb.Shell(link.Serial,
            "input keyevent 224; am start -a android.intent.action.SET_TIMER --ei android.intent.extra.alarm.LENGTH 1 " +
            "--ez android.intent.extra.alarm.SKIP_UI true --es android.intent.extra.alarm.MESSAGE " + Adb.Quote("Lunyx: find my phone"));
        if (r.Text.Contains("Error", StringComparison.Ordinal) || r.Text.Contains("Exception", StringComparison.Ordinal))
        {
            await PutBack(link);
            throw new Bad("The phone's clock app did not take the timer, so it cannot ring. (" + r.Text.Split('\n').Last().Trim() + ")");
        }
        // Put the volume back by itself after five minutes, if no one pressed Stop here.
        _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ => PutBack(link));
    }

    public static async Task StopRinging(Link link)
    {
        try { await Adb.Shell(link.Serial, "am start -a android.intent.action.DISMISS_TIMER >/dev/null 2>&1"); }
        finally { await PutBack(link); }
    }

    static async Task PutBack(Link link)
    {
        if (!ringing.TryRemove(link.Serial, out var was)) return;
        try { await Adb.Shell(link.Serial, $"cmd media_session volume --stream 4 --set {was} </dev/null"); } catch { /* gone */ }
    }

    // ---------------------------------------------------------------- shell

    static async Task Run(Link link, string cmd)
    {
        var r = await Adb.Shell(link.Serial, cmd);
        if (r.Exit != 0 || Failed(r.Text)) throw new Bad(Why(r.Text));
    }

    // The newer command, or the older one when this Android does not know it.
    static async Task Either(Link link, string cmd, string older)
    {
        var r = await Adb.Shell(link.Serial, cmd);
        if (r.Exit == 0 && !Failed(r.Text)) return;
        await Run(link, older);
    }

    static bool Failed(string t) =>
        t.Contains("Unknown command", StringComparison.OrdinalIgnoreCase) || t.Contains("Exception", StringComparison.Ordinal)
        || t.Contains("not found", StringComparison.OrdinalIgnoreCase) || t.Contains("Error", StringComparison.Ordinal);

    static string Why(string t)
    {
        if (t.Contains("SecurityException", StringComparison.Ordinal) || t.Contains("permission", StringComparison.OrdinalIgnoreCase))
            return "The phone does not let Lunyx change that.";
        var line = t.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line ?? "The phone refused.";
    }
}
