using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Lunyx.Core;

static class Paths
{
    // %APPDATA%\Lunyx: settings.json. --profile points tests at a scratch folder instead.
    public static string Data { get; private set; }
    // %LOCALAPPDATA%\Lunyx: the page engine's cache and the unpacked adb, kept out of the roaming profile.
    public static string Local { get; private set; }
    public static string Web => Path.Combine(Local, "WebView2");
    public static string Exe => Environment.ProcessPath;

    public static void Init(string profile)
    {
        if (profile != null) Data = Local = profile;
        else
        {
            Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lunyx");
            Local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lunyx");
        }
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Local);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    // The user's Downloads folder, wherever they moved it.
    public static string Downloads
    {
        get
        {
            var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) == 0)
            {
                try { return Marshal.PtrToStringUni(p); } finally { Marshal.FreeCoTaskMem(p); }
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    // Where files from the phone go: the folder chosen in Settings, or Downloads\Lunyx.
    public static string Received
    {
        get
        {
            var d = Settings.Str("downloadDir");
            if (string.IsNullOrWhiteSpace(d) || !Path.IsPathFullyQualified(d)) d = Path.Combine(Downloads, "Lunyx");
            Directory.CreateDirectory(d);
            return d;
        }
    }
}

// settings.json. Only known keys are kept, each with the type of its default.
//   mirror: how the screen is streamed (see Mirror/Mirror.cs for the meaning of each field).
//   known:  phones that were on Wi-Fi, by their serial number: { name, host } to reconnect to.
//   gallery: the gallery's tile size, s, m or l.
//   sendTo:  Lunyx in File Explorer's Send to menu (Core/SendTo.cs).
//   alerts:  battery notifications (Core/Alerts.cs). backup: the camera backup (Api/BackupApi.cs).
//   updateCheck: look for new versions on GitHub; updateChecked and updateSeen are kept by Core/Updates.cs.
static class Settings
{
    static readonly string DefaultsJson = """
        { "closeToTray": true, "startMinimized": false, "clipboardSync": true, "downloadDir": "", "sendTo": true,
          "updateCheck": true, "updateChecked": 0, "updateSeen": "",
          "mirror": { "maxSize": 0, "bitRate": 12, "maxFps": 60, "audio": true, "screenOff": false, "stayAwake": true, "showTouches": false },
          "gallery": { "size": "m" },
          "alerts": { "full": 80, "fullOn": true, "low": 20, "lowOn": true },
          "backup": { "on": false, "dir": "", "videos": true, "wifi": true },
          "known": {}, "phone": "" }
        """;
    static readonly JsonObject Defaults = (JsonObject)JsonNode.Parse(DefaultsJson);
    static readonly object gate = new();
    static JsonObject o = (JsonObject)Defaults.DeepClone();
    static string File => Path.Combine(Paths.Data, "settings.json");

    public static void Load()
    {
        lock (gate)
        {
            o = (JsonObject)Defaults.DeepClone();
            try
            {
                if (JsonNode.Parse(System.IO.File.ReadAllText(File)) is JsonObject f)
                    foreach (var (k, v) in f) if (Defaults.ContainsKey(k)) o[k] = v?.DeepClone();
            }
            catch { /* first run */ }
        }
    }

    public static JsonObject All { get { lock (gate) return (JsonObject)o.DeepClone(); } }

    public static JsonObject Save(JsonObject patch)
    {
        lock (gate)
        {
            foreach (var (k, d) in Defaults)
                if (patch != null && patch.ContainsKey(k) && Kind(patch[k]) == Kind(d)) o[k] = patch[k]?.DeepClone();
            var tmp = File + ".tmp";
            System.IO.File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            System.IO.File.Move(tmp, File, true);
            return (JsonObject)o.DeepClone();
        }
    }

    // Changes one entry of an object setting (known phones), then saves.
    public static void SetIn(string key, string name, JsonNode value)
    {
        JsonObject obj;
        lock (gate) obj = (o[key] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
        if (value == null) obj.Remove(name); else obj[name] = value;
        Save(new JsonObject { [key] = obj });
    }

    static string Kind(JsonNode n) => n?.GetValueKind() switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Number => "number",
        JsonValueKind.String => "string",
        _ => "object",
    };

    public static JsonNode Get(string k) { lock (gate) return o[k]?.DeepClone(); }
    static bool B(string k) { try { return Get(k)?.GetValue<bool>() ?? Defaults[k].GetValue<bool>(); } catch { return Defaults[k].GetValue<bool>(); } }
    public static string Str(string k) { try { return Get(k)?.GetValue<string>() ?? ""; } catch { return ""; } }

    public static bool CloseToTray => B("closeToTray");
    public static bool StartMinimized => B("startMinimized");
    public static bool ClipboardSync => B("clipboardSync");
    public static bool SendTo => B("sendTo");
    public static bool UpdateCheck => B("updateCheck");
}

// Start with Windows: a value under HKCU\...\Run, named after the app.
static class Autostart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "Lunyx";

    public static bool On
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            return k?.GetValue(Name) is string s && s.Contains(Paths.Exe, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue(Name, $"\"{Paths.Exe}\" --hidden");
        else k.DeleteValue(Name, false);
    }
}

// A short log of what went wrong with phones and streams, in %LOCALAPPDATA%\Lunyx\lunyx.log, kept under 1 MB.
static class Log
{
    static readonly object gate = new();

    public static void Write(string line)
    {
        try
        {
            lock (gate)
            {
                var f = Path.Combine(Paths.Local ?? Path.GetTempPath(), "lunyx.log");
                if (System.IO.File.Exists(f) && new FileInfo(f).Length > 1 << 20) System.IO.File.Move(f, f + ".old", true);
                System.IO.File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break anything */ }
    }
}
