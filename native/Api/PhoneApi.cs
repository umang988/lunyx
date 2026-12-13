using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

static class PhoneApi
{
    public static void Register()
    {
        // The list is also pushed to the page as "phones" whenever it changes (Devices.Changed).
        Devices.Changed += () => Api.Send("phones", List());
        Api.Sync("phones.list", _ => List());

        Api.On("phone.info", async a => await Info(Devices.Pick(a.Str("phone"))));

        // From USB to Wi-Fi: adbd is told to listen on port 5555 too, then the PC connects to the phone's
        // address. Works on any Android version; it lasts until the phone restarts.
        Api.On("phone.wifi", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            if (Devices.Find(a.Str("phone"))?.Links.FirstOrDefault(l => l.Ready && l.Wifi) is Link on) return new { host = on.Serial };
            var ip = await WifiAddress(link.Serial) ?? throw new Bad("The phone is not on Wi-Fi. Connect it to the same Wi-Fi as this PC first.");
            using (var c = await Adb.Open(link.Serial, "tcpip:5555"))
                await c.ReadAll();
            var host = ip + ":5555";
            string last = null;
            for (int i = 0; i < 8; i++)
            {
                await Task.Delay(i == 0 ? 1200 : 800);
                try
                {
                    last = await Adb.Query("host:connect:" + host);
                    if (last.Contains("connected to", StringComparison.OrdinalIgnoreCase)) return new { host };
                }
                catch (Exception e) { last = e.Message; }
            }
            throw new Bad($"The phone did not answer at {host}. Check that this PC and the phone are on the same Wi-Fi. ({last})");
        });

        // To an address typed in: ip, ip:port or a name. Port 5555 when none is given.
        Api.On("phone.connect", async a =>
        {
            var host = Host(a.Str("host"));
            var r = await Adb.Query("host:connect:" + host);
            if (!r.Contains("connected to", StringComparison.OrdinalIgnoreCase)) throw new Bad(Clean(r));
            return new { host, text = r };
        });

        // Android 11+ Wireless debugging pairs two ways. "Pair device with pairing code" shows an address and six
        // digits to type. "Pair device with QR code" scans the code the Connect page draws (a name and a
        // password); the phone then announces itself on the network under that name, and the page, which
        // watches phone.mdns for it, sends its address here with the password and qr set.
        Api.On("phone.pair", async a =>
        {
            var host = Host(a.Str("host"), 0);
            var code = (a.Str("code") ?? "").Trim();
            if (!Regex.IsMatch(code, a.Truthy("qr") ? @"^[A-Za-z0-9]{6,32}$" : @"^\d{6}$")) throw new Bad("The pairing code has six digits.");
            string r;
            try { r = await Adb.Query($"host:pair:{code}:{host}"); }
            catch (AdbException e) { r = e.Message; }
            if (!r.StartsWith("Successfully", StringComparison.OrdinalIgnoreCase))
                throw new Bad("The phone did not pair: " + Clean(Regex.Replace(r.Trim(), @"^Failed:\s*", "")) + (a.Truthy("qr") ? "" : " Check the code, and that the phone still shows it."));
            return new { text = r, serial = await Joined(host, r) };
        });

        Api.On("phone.mdns", async _ => await Mdns());

        Api.On("phone.disconnect", async a =>
        {
            var serial = a.Str("serial") ?? throw new Bad("Which connection?");
            if (a.Truthy("forget") && a.Str("phone") is string id) Settings.SetIn("known", id, null);
            return await Adb.Query("host:disconnect:" + serial);
        });

        // A key press on the phone, for the buttons outside the mirror (Android key codes).
        Api.On("phone.key", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            int code = a.Int("code", 0, 400, "Unknown key.");
            await Adb.Shell(link.Serial, "input keyevent " + code);
            return true;
        });

        // The phone's screen as a PNG in Pictures\Lunyx, also put on the clipboard.
        Api.On("phone.screenshot", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var png = await Adb.Exec(link.Serial, "screencap -p");
            if (png.Length < 8 || png[0] != 0x89 || png[1] != (byte)'P') throw new Bad("The phone did not take the screenshot (its screen may be off or protected).");
            var file = Path.Combine(AppApi.Shots, $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            await File.WriteAllBytesAsync(file, png);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var img = new BitmapImage();
                    img.BeginInit(); img.CacheOption = BitmapCacheOption.OnLoad; img.StreamSource = new MemoryStream(png); img.EndInit();
                    System.Windows.Clipboard.SetImage(img);
                }
                catch { /* the clipboard is busy: the file is saved anyway */ }
            });
            return new { path = file };
        });
    }

    public static object List() => new
    {
        ready = Devices.Started,
        problem = Devices.Problem,
        phones = Devices.Phones.Select(p => new
        {
            id = p.Id, name = p.Name, model = p.Model, maker = p.Maker, android = p.Android, sdk = p.Sdk,
            via = p.Via, ready = p.Best != null,
            links = p.Links.Select(l => new { serial = l.Serial, state = l.State, wifi = l.Wifi }),
        }),
    };

    static string Host(string s, int defPort = 5555)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0 || s.Length > 255 || !Regex.IsMatch(s, @"^[A-Za-z0-9.\-:\[\]_]+$")) throw new Bad("Type the phone's address, for example 192.168.1.20:5555.");
        if (Regex.IsMatch(s, @":\d+$")) return s;
        if (defPort == 0) throw new Bad("Type the address with its port, as the phone shows it (for example 192.168.1.20:37099).");
        return s + ":" + defPort;
    }

    static string Clean(string s) => (s ?? "").Trim().TrimEnd('.') + ".";

    // Once paired, the phone announces where to connect ("_adb-tls-connect") and adb usually connects to it by
    // itself. Waits up to 20 s for that link: from the address that paired, or named after the guid adb gave
    // ("Successfully paired to 192.168.1.20:37099 [guid=adb-ZA222TM7WL-AbCdEf]"). Connects to the announced
    // address itself when adb does not. The announcement does not always reach this PC, so from 1.5 s on the
    // port is also looked for at the phone's address (WirelessPort), and whichever turns up first is used.
    // Answers the link's serial, or null if it has not come.
    static async Task<string> Joined(string pairHost, string pairText)
    {
        int colon = pairHost.LastIndexOf(':');
        var ip = pairHost[..colon];
        int.TryParse(pairHost[(colon + 1)..], out int pairPort);
        var guid = Regex.Match(pairText, @"guid=([^\]\s]+)").Groups[1].Value;
        bool Mine(string serial) => serial.StartsWith(ip + ":", StringComparison.Ordinal)
            || (guid.Length > 0 && serial.StartsWith(guid + ".", StringComparison.Ordinal));
        var stop = new CancellationTokenSource();
        Task<int?> probe = null;
        bool sent = false;   // one connect is enough: a second would give the phone a second Wi-Fi link
        async Task Connect(string host)
        {
            sent = true;
            try { await Adb.Query("host:connect:" + host); } catch { /* adb may have beaten us to it */ }
        }
        try
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(500);
                if (Devices.Phones.SelectMany(p => p.Links).FirstOrDefault(l => l.Ready && l.Wifi && Mine(l.Serial)) is Link l) return l.Serial;
                if (sent) continue;
                if (i == 2) probe = WirelessPort.Find(ip, pairPort, stop.Token);
                if (probe is { IsCompletedSuccessfully: true, Result: int port }) { await Connect($"{ip}:{port}"); continue; }
                if (i % 3 != 2) continue;   // give adb a moment, then every 1.5 s
                var svc = (await Mdns()).FirstOrDefault(s => s.type.StartsWith("_adb-tls-connect", StringComparison.Ordinal)
                    && (s.name == guid || s.host.StartsWith(ip + ":", StringComparison.Ordinal)));
                if (svc != null) await Connect(svc.host);
            }
            return null;
        }
        finally { stop.Cancel(); }
    }

    sealed record Svc(string name, string type, string host);

    // What phones announce on the local network: "_adb-tls-pairing" while a pairing code is shown,
    // "_adb-tls-connect" while Wireless debugging is on.
    static async Task<List<Svc>> Mdns()
    {
        string text;
        try { text = await Adb.Query("host:mdns:services"); }
        catch { return new(); }
        var list = new List<Svc>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split('\t', StringSplitOptions.TrimEntries);
            if (p.Length >= 3) list.Add(new Svc(p[0], p[1].TrimEnd('.'), p[2]));
        }
        return list;
    }

    static async Task<string> WifiAddress(string serial)
    {
        var r = await Adb.Shell(serial, "ip -f inet addr show wlan0 2>/dev/null; ip -f inet addr show 2>/dev/null");
        var m = Regex.Match(r.Out, @"inet (\d+\.\d+\.\d+\.\d+)/\d+[^\n]*wlan");
        if (!m.Success) m = Regex.Match(r.Out, @"wlan0[\s\S]*?inet (\d+\.\d+\.\d+\.\d+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    // Battery, storage, memory, screen, network and system details in one shell call.
    static async Task<object> Info(Link link)
    {
        const string cmd =
            "echo @battery; dumpsys battery; " +
            "echo @df; df -k /data 2>/dev/null; " +
            "echo @mem; head -3 /proc/meminfo; " +
            "echo @wm; wm size; wm density; " +
            "echo @ip; ip -f inet addr show wlan0 2>/dev/null; " +
            "echo @up; cat /proc/uptime; " +
            "echo @props; for p in ro.soc.model ro.soc.manufacturer ro.board.platform ro.product.cpu.abi ro.build.display.id ro.build.version.security_patch ro.product.brand; do echo \"$p=$(getprop $p)\"; done; " +
            "echo @power; dumpsys power | grep -m1 -E 'mWakefulness=|Display Power: state='; " +
            "echo @end";
        var r = await Adb.Shell(link.Serial, cmd, timeoutMs: 15000);
        var sec = new Dictionary<string, List<string>>();
        List<string> cur = null;
        foreach (var raw in r.Out.Replace("\r", "").Split('\n'))
        {
            if (raw.StartsWith('@')) { sec[raw[1..].Trim()] = cur = new(); continue; }
            cur?.Add(raw);
        }
        List<string> S(string k) => sec.TryGetValue(k, out var v) ? v : new();

        var bat = new Dictionary<string, string>();
        foreach (var l in S("battery"))
        {
            int i = l.IndexOf(':');
            if (i > 0) bat[l[..i].Trim()] = l[(i + 1)..].Trim();
        }
        int? bi(string k) => bat.TryGetValue(k, out var v) && int.TryParse(v, out var n) ? n : null;
        bool bb(string k) => bat.TryGetValue(k, out var v) && v == "true";

        long? total = null, used = null, free = null;
        var df = S("df").Skip(1).FirstOrDefault(l => l.Trim().Length > 0)?.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (df?.Length >= 4 && long.TryParse(df[1], out var t1) && long.TryParse(df[2], out var u1) && long.TryParse(df[3], out var f1))
        { total = t1 * 1024; used = u1 * 1024; free = f1 * 1024; }

        long? kb(string name)
        {
            var l = S("mem").FirstOrDefault(x => x.StartsWith(name + ":", StringComparison.Ordinal));
            var m = l == null ? null : Regex.Match(l, @"(\d+)");
            return m?.Success == true ? long.Parse(m.Groups[1].Value) * 1024 : null;
        }

        var wm = string.Join("\n", S("wm"));
        var size = Regex.Matches(wm, @"(\w+) size: (\d+)x(\d+)").LastOrDefault();   // "Override size" wins over "Physical size"
        var dens = Regex.Matches(wm, @"density: (\d+)").LastOrDefault();
        var ip = Regex.Match(string.Join("\n", S("ip")), @"inet (\d+\.\d+\.\d+\.\d+)");
        double.TryParse(S("up").FirstOrDefault()?.Split(' ')[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var up);
        var props = S("props").Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1].Trim());
        string prop(string k) => props.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
        var power = string.Join(" ", S("power"));

        int status = bi("status") ?? 0;
        return new
        {
            battery = new
            {
                level = bi("level"), scale = bi("scale") ?? 100,
                charging = status == 2, full = status == 5,
                plugged = bb("AC powered") ? "charger" : bb("USB powered") ? "USB" : bb("Wireless powered") ? "wireless" : null,
                temp = bi("temperature") is int tt ? tt / 10.0 : (double?)null,
                voltage = bi("voltage") is int vv ? (vv > 1000 ? vv / 1000.0 : vv) : (double?)null,
                health = (bi("health") ?? 0) switch { 2 => "Good", 3 => "Overheating", 4 => "Dead", 5 => "Over voltage", 7 => "Cold", 6 => "Failure", _ => null },
                tech = bat.TryGetValue("technology", out var tech) ? tech : null,
                cycles = bi("Charging cycle count") ?? bi("cycle count"),
            },
            storage = new { total, used, free },
            memory = new { total = kb("MemTotal"), available = kb("MemAvailable") ?? kb("MemFree") },
            screen = size == null ? null : new { width = int.Parse(size.Groups[2].Value), height = int.Parse(size.Groups[3].Value), dpi = dens == null ? (int?)null : int.Parse(dens.Groups[1].Value) },
            awake = power.Length == 0 ? (bool?)null : power.Contains("Awake") || power.Contains("state=ON"),
            ip = ip.Success ? ip.Groups[1].Value : null,
            uptime = up,
            chip = prop("ro.soc.model") ?? prop("ro.board.platform"),
            chipMaker = prop("ro.soc.manufacturer"),
            abi = prop("ro.product.cpu.abi"),
            build = prop("ro.build.display.id"),
            patch = prop("ro.build.version.security_patch"),
            brand = prop("ro.product.brand"),
            via = link.Wifi ? "Wi-Fi" : "USB",
            serial = link.Serial,
        };
    }
}
