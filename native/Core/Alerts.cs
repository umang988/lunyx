using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lunyx.Android;

namespace Lunyx.Core;

// Battery alerts: a Windows notification when a connected phone has charged up to the level chosen in
// Settings ("80%: unplug it") or run down to the low one. The app checks each phone once a minute, window
// open or not. Each alert comes once, and again only after the phone has been unplugged (or plugged in, for
// the low one) or the level has moved 3 points back.
//   settings "alerts": { full: 80, fullOn: true, low: 20, lowOn: true }
static class BatteryAlerts
{
    sealed class Seen { public bool Full, Low; }
    static readonly Dictionary<string, Seen> seen = new();   // by phone id

    public static void Start() => _ = Task.Run(Loop);

    static async Task Loop()
    {
        await Task.Delay(10000);
        while (!App.Quitting)
        {
            try { await Check(); }
            catch (Exception e) { Log.Write("battery alerts: " + e.Message); }
            await Task.Delay(60000);
        }
    }

    public static (int full, bool fullOn, int low, bool lowOn) Read()
    {
        var a = Settings.Get("alerts") as JsonObject;
        int num(string k, int def) { try { return a?[k] is JsonNode n ? (int)Math.Round(n.GetValue<double>()) : def; } catch { return def; } }
        bool flag(string k, bool def) { try { return a?[k]?.GetValue<bool>() ?? def; } catch { return def; } }
        return (Math.Clamp(num("full", 80), 50, 100), flag("fullOn", true), Math.Clamp(num("low", 20), 5, 50), flag("lowOn", true));
    }

    static async Task Check()
    {
        var (full, fullOn, low, lowOn) = Read();
        if (!fullOn && !lowOn) return;
        foreach (var p in Devices.Phones.Where(p => p.Best != null).ToList())
        {
            var r = await Adb.Shell(p.Best.Serial, "dumpsys battery", timeoutMs: 10000);
            int? at(string k) { var m = Regex.Match(r.Out, @"^\s*" + Regex.Escape(k) + @":\s*(\d+)", RegexOptions.Multiline); return m.Success ? int.Parse(m.Groups[1].Value) : null; }
            bool yes(string k) => Regex.IsMatch(r.Out, @"^\s*" + Regex.Escape(k) + @":\s*true", RegexOptions.Multiline);
            if (at("level") is not int level) continue;
            int pct = (int)Math.Round(level * 100.0 / (at("scale") is int s and > 0 ? s : 100));
            bool plugged = yes("AC powered") || yes("USB powered") || yes("Wireless powered") || yes("Dock powered");
            if (!seen.TryGetValue(p.Id, out var st)) seen[p.Id] = st = new Seen();

            if (!plugged || pct < full - 3) st.Full = false;
            if (plugged || pct > low + 3) st.Low = false;
            if (fullOn && plugged && pct >= full && !st.Full)
            {
                st.Full = true;
                App.Notify($"{p.Name} is at {pct}%", pct >= 100 ? "It is fully charged. You can unplug it." : "You can unplug it now: stopping here is kinder to the battery.");
            }
            if (lowOn && !plugged && pct <= low && !st.Low)
            {
                st.Low = true;
                App.Notify($"{p.Name} battery is low: {pct}%", "Plug it in to charge.");
            }
        }
    }
}
