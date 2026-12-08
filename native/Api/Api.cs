using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lunyx.Api;

// The calls the page makes through window.lh.call(name, args), by name (renderer/*.js).
// Each handler checks its own input; a Bad or an AdbException is shown to the user as it is worded.
static class Api
{
    static readonly Dictionary<string, Func<Args, Task<object>>> handlers = new();

    public static void On(string name, Func<Args, Task<object>> fn) => handlers[name] = fn;
    // For handlers that block: run off the UI thread.
    public static void Sync(string name, Func<Args, object> fn) => handlers[name] = a => Task.Run(() => fn(a));

    static Api()
    {
        AppApi.Register();
        PhoneApi.Register();
        FilesApi.Register();
        MirrorApi.Register();
        AppsApi.Register();
        GalleryApi.Register();
        MessagesApi.Register();
        ControlsApi.Register();
        BackupApi.Register();
    }

    // Registers everything at start, before the page asks for anything: the camera backup and the phone list
    // notices must work while the window is still closed.
    public static void Init() { }

    // A notice to the app's page that it did not ask for (lh.on there), from any thread.
    public static void Send(string ev, object data) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => (System.Windows.Application.Current.MainWindow as MainWindow)?.Host.Send(ev, data));

    public static Task<object> Call(string name, JsonObject args)
    {
        if (name == null || !handlers.TryGetValue(name, out var fn)) throw new Bad($"Unknown call: {name}");
        return fn(new Args(args));
    }

    public static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };
    public static string Json(object o) => JsonSerializer.Serialize(o, JsonOptions);

    public static Exception Bad(string message) => new Bad(message);
}

sealed class Bad : Exception { public Bad(string m) : base(m) { } }

// The arguments of one call, read the way JavaScript would read them.
sealed class Args
{
    readonly JsonObject o;
    public Args(JsonObject o) { this.o = o ?? new JsonObject(); }

    public JsonNode this[string k] => o[k];
    public JsonObject Raw => o;
    public bool Has(string k) => o.ContainsKey(k) && o[k] != null;

    public string Str(string k) => o[k] is JsonValue v && v.TryGetValue(out string s) ? s : null;

    // Number(x): numbers as they are, numeric strings parsed, true/false as 1/0, anything else NaN.
    public double Num(string k) => o.ContainsKey(k) ? Number(o[k]) : double.NaN;   // a missing argument is undefined: NaN
    public static double Number(JsonNode n)
    {
        if (n is not JsonValue v) return n == null ? 0 : double.NaN;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out long l)) return l;     // values made here rather than parsed from the page
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out bool b)) return b ? 1 : 0;
        if (v.TryGetValue(out string s))
            return s.Trim().Length == 0 ? 0 : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : double.NaN;
        return double.NaN;
    }

    // An integer in [lo, hi] or a Bad with this message: Math.round(Number(x)) then the range check.
    public int Int(string k, int lo, int hi, string message)
    {
        double d = Math.Round(Num(k), MidpointRounding.AwayFromZero);
        if (double.IsNaN(d) || d < lo || d > hi) throw new Bad(message);
        return (int)d;
    }

    // !!x
    public bool Truthy(string k) => Truthy(o[k]);
    public static bool Truthy(JsonNode n) => n switch
    {
        null => false,
        JsonValue v when v.TryGetValue(out bool b) => b,
        JsonValue v when v.TryGetValue(out double d) => d != 0 && !double.IsNaN(d),
        JsonValue v when v.TryGetValue(out string s) => s.Length > 0,
        _ => true,
    };

    public bool Ack => Truthy("ack");

    // String(x) for a value that is there (callers handle null and undefined themselves).
    public static string String(JsonNode n) => n switch
    {
        null => "null",
        JsonValue v when v.TryGetValue(out string s) => s,
        JsonValue v when v.TryGetValue(out bool b) => b ? "true" : "false",
        JsonValue v when v.TryGetValue(out double d) => double.IsNaN(d) ? "NaN" : d.ToString("R", CultureInfo.InvariantCulture),
        JsonArray a => string.Join(",", a.Select(x => x == null ? "" : String(x))),
        _ => "[object Object]",
    };

    public JsonArray Arr(string k) => o[k] switch { JsonArray a => a, null => new JsonArray(), var x => new JsonArray(x.DeepClone()) };
}
