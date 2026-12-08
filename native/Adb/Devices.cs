using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lunyx.Core;

namespace Lunyx.Android;

// One way of reaching a phone: a USB cable or a Wi-Fi connection, as adb lists it.
sealed class Link
{
    public string Serial, State, Model;
    static readonly Regex IpPort = new(@"^[0-9a-fA-F.:\[\]]+:\d+$");
    public bool Wifi => Serial.Contains("._adb-tls-connect.", StringComparison.Ordinal) || IpPort.IsMatch(Serial);
    public bool Ready => State == "device";
}

sealed record Props(string SerialNo, string Maker, string Model, string Name, string Android, int Sdk);

// A phone, with every link that reaches it. A phone on USB and Wi-Fi at once has two links; the USB one is
// used while it is there because it is the faster of the two.
sealed class Phone
{
    public string Id, Name, Model, Maker, Android;
    public int Sdk;
    public List<Link> Links = new();
    public Link Best => Links.Where(l => l.Ready).OrderBy(l => l.Wifi ? 1 : 0).FirstOrDefault();
    public string Via => Best is { } b ? (b.Wifi ? "Wi-Fi" : "USB") : Links.FirstOrDefault()?.State switch
    {
        "unauthorized" => "Waiting for permission on the phone",
        "authorizing" => "Waiting for permission on the phone",
        "offline" => "Not responding",
        "connecting" => "Connecting",
        null => "",
        var s => s,
    };
}

// Keeps the list of phones current from adb's own notices ("host:track-devices-l" sends the whole list
// every time it changes), and reconnects phones that were on Wi-Fi before.
static class Devices
{
    static List<Link> links = new();
    static readonly ConcurrentDictionary<string, Props> props = new();     // by link serial
    static readonly ConcurrentDictionary<string, byte> fetching = new();
    static readonly ConcurrentDictionary<string, string> owners = new();     // link serial -> the phone it led to, as last seen
    static readonly object gate = new();

    public static IReadOnlyList<Phone> Phones { get; private set; } = Array.Empty<Phone>();
    // Set while adb itself cannot be started: the page says so instead of "no phone".
    public static string Problem { get; private set; }
    public static bool Started { get; private set; }
    public static event Action Changed;

    public static void Start()
    {
        _ = Task.Run(Track);
        _ = Task.Run(Reconnect);
    }

    static async Task Track()
    {
        int delay = 500;
        while (!App.Quitting)
        {
            try { await AdbServer.Ensure(); Problem = null; }
            catch (Exception e)
            {
                Problem = e.Message;
                Started = true;
                Update(new());
                await Task.Delay(5000);
                continue;
            }
            try
            {
                using var c = await AdbConn.Open();
                await c.Send("host:track-devices-l");
                delay = 500;
                while (true) Update(Parse(await c.ReadHexString()));
            }
            catch (Exception e) { Log.Write("device watch: " + e.Message); }
            Update(new());
            await Task.Delay(delay);
            delay = Math.Min(delay * 2, 5000);
        }
    }

    // "serial   state product:x model:y device:z transport_id:n" per line (long form).
    static List<Link> Parse(string text)
    {
        var list = new List<Link>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var l = new Link { Serial = parts[0], State = parts[1] };
            if (l.State == "no") l.State = "no permissions";
            foreach (var p in parts.Skip(2))
                if (p.StartsWith("model:", StringComparison.Ordinal)) l.Model = p[6..].Replace('_', ' ');
            list.Add(l);
        }
        return list;
    }

    static void Update(List<Link> now)
    {
        Started = true;
        lock (gate) links = now;
        foreach (var gone in props.Keys.Where(k => !now.Any(l => l.Serial == k)).ToList()) props.TryRemove(gone, out _);
        foreach (var l in now.Where(l => l.Ready && !props.ContainsKey(l.Serial)))
            if (fetching.TryAdd(l.Serial, 0)) _ = Fetch(l);
        Rebuild();
    }

    static readonly string[] PropNames =
    {
        "ro.serialno", "ro.product.manufacturer", "ro.product.model", "ro.build.version.release", "ro.build.version.sdk",
        // The name on the box, where makers keep it (realme and OPPO, Huawei, others).
        "ro.product.marketname", "ro.vendor.oplus.market.name", "ro.oppo.market.name", "ro.config.marketing_name", "ro.product.vendor.marketname",
    };

    static async Task Fetch(Link l)
    {
        try
        {
            var r = await Adb.Shell(l.Serial, "for p in " + string.Join(' ', PropNames) + "; do getprop $p; done", timeoutMs: 10000);
            var v = r.Out.Replace("\r", "").Split('\n');
            string at(int i) => i < v.Length ? v[i].Trim() : "";
            var maker = at(1);
            var name = Enumerable.Range(5, 5).Select(at).FirstOrDefault(s => s.Length > 0);
            if (string.IsNullOrEmpty(name)) name = at(2);
            // "realme RMX3301" reads better than "RMX3301"; "Pixel 8" already carries its brand.
            if (maker.Length > 0 && !name.StartsWith(maker, StringComparison.OrdinalIgnoreCase) && name == at(2))
                name = char.ToUpperInvariant(maker[0]) + maker[1..] + " " + name;
            int.TryParse(at(4), out int sdk);
            var serialNo = at(0) is { Length: > 0 } sn && sn != "unknown" ? sn : null;
            props[l.Serial] = new Props(serialNo, maker, at(2), name, at(3), sdk);
            if (serialNo != null) owners[l.Serial] = serialNo;
        }
        catch (Exception e) { Log.Write($"props of {l.Serial}: {e.Message}"); }
        finally { fetching.TryRemove(l.Serial, out _); }
        Rebuild();
    }

    static void Rebuild()
    {
        List<Link> now;
        lock (gate) now = links.ToList();
        var phones = new Dictionary<string, Phone>();
        var known = Settings.Get("known") as JsonObject;
        // Links whose phone is known first, so the phone takes its name and details from them.
        foreach (var l in now.OrderBy(l => props.ContainsKey(l.Serial) ? 0 : 1))
        {
            props.TryGetValue(l.Serial, out var p);
            // Until its details arrive (a moment), a new link cannot be told apart from a new phone:
            // the phone's Wi-Fi link would show as a second phone, then merge into the first.
            if (p == null && l.Ready && fetching.ContainsKey(l.Serial)) continue;
            // A link that cannot be asked yet (connecting, offline) belongs to the phone it led to before,
            // or to the remembered phone at that address.
            var id = p?.SerialNo ?? (l.Ready ? null : Owner(l.Serial, known)) ?? l.Serial;
            if (!phones.TryGetValue(id, out var ph))
            {
                ph = phones[id] = new Phone
                {
                    Id = id, Name = p?.Name ?? known?[id]?["name"]?.GetValue<string>() ?? l.Model ?? "Android phone", Model = p?.Model ?? l.Model,
                    Maker = p?.Maker, Android = p?.Android, Sdk = p?.Sdk ?? 0,
                };
            }
            ph.Links.Add(l);
        }
        // A Wi-Fi link that only ever failed (adb keeps retrying it as "offline") is not worth showing
        // next to a phone that is reachable another way.
        foreach (var ph in phones.Values)
            if (ph.Best != null) ph.Links.RemoveAll(l => !l.Ready && l.Wifi);
        var list = phones.Values.Where(p => p.Links.Count > 0).OrderBy(p => p.Best == null ? 1 : 0).ThenBy(p => p.Name).ToList();
        Phones = list;
        Remember(list);
        try { Changed?.Invoke(); } catch { /* the page is gone */ }
    }

    static string Owner(string serial, JsonObject known)
    {
        if (owners.TryGetValue(serial, out var id)) return id;
        if (known != null)
            foreach (var (k, v) in known)
                if (v?["host"]?.GetValue<string>() == serial) return k;
        return null;
    }

    // Phones reached over Wi-Fi by address are kept in settings so they can be reached again later.
    static void Remember(List<Phone> list)
    {
        foreach (var ph in list)
        {
            var w = ph.Links.FirstOrDefault(l => l.Ready && l.Wifi && !l.Serial.Contains("._adb-tls-connect."));
            if (w == null || ph.Id == w.Serial) continue;
            var known = Settings.Get("known") as JsonObject;
            if (known?[ph.Id]?["host"]?.GetValue<string>() == w.Serial) continue;
            Settings.SetIn("known", ph.Id, new JsonObject { ["name"] = ph.Name, ["host"] = w.Serial });
        }
    }

    // Every 20 s, phones that were on Wi-Fi and are not connected now are tried again at their last address.
    // It works while the phone still listens there (until it restarts, or Wireless debugging is turned off).
    static async Task Reconnect()
    {
        await Task.Delay(3000);
        while (!App.Quitting)
        {
            try
            {
                if (Problem == null && Settings.Get("known") is JsonObject known)
                {
                    foreach (var (id, v) in known)
                    {
                        var host = v?["host"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(host)) continue;
                        var ph = Phones.FirstOrDefault(p => p.Id == id);
                        if (ph != null && ph.Links.Any(l => l.Ready && l.Wifi)) continue;
                        if (Phones.Any(p => p.Links.Any(l => l.Serial == host && l.Ready))) continue;
                        using var t = new CancellationTokenSource(8000);
                        try { await Adb.Query("host:connect:" + host, t.Token); } catch { /* not there now */ }
                    }
                }
            }
            catch (Exception e) { Log.Write("reconnect: " + e.Message); }
            await Task.Delay(20000);
        }
    }

    // A phone by its id, or by one of its links (a serial such as 192.168.1.20:5555): then Pick uses that link.
    public static Phone Find(string id) =>
        Phones.FirstOrDefault(p => p.Id == id) ?? Phones.FirstOrDefault(p => p.Links.Any(l => l.Serial == id))
        ?? (string.IsNullOrEmpty(id) ? Phones.FirstOrDefault(p => p.Best != null) : null);

    // The link to use for a phone, or a message the page can show as it is.
    public static Link Pick(string id)
    {
        var ph = Find(id);
        if (ph == null) throw new AdbException(Phones.Count == 0 ? "No phone is connected." : "That phone is not connected any more.");
        return ph.Links.FirstOrDefault(l => l.Serial == id && l.Ready) ?? ph.Best ?? throw new AdbException(ph.Via is { Length: > 0 } v ? $"{ph.Name}: {v}." : $"{ph.Name} is not ready.");
    }
}
