using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Mirror;

// How the screen is streamed, from settings "mirror" (or the page's own choice).
sealed class MirrorOptions
{
    public int MaxSize, BitRate = 12, MaxFps = 60;
    public bool Audio = true, StayAwake = true, ShowTouches, ScreenOff;
    // An app in its own window (AppWindow.cs): the package started on a virtual screen of its own. No sound:
    // the phone sends its sound once, to the Mirror page.
    public string App;
    static readonly System.Text.RegularExpressions.Regex Pkg = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$");

    public static MirrorOptions From(JsonNode n)
    {
        var o = new MirrorOptions();
        if (n is not JsonObject j) return o;
        int num(string k, int lo, int hi, int def) { try { var v = j[k]?.GetValue<double>(); return v is double d && !double.IsNaN(d) ? (int)Math.Clamp(Math.Round(d), lo, hi) : def; } catch { return def; } }
        bool flag(string k, bool def) { try { return j[k]?.GetValue<bool>() ?? def; } catch { return def; } }
        o.MaxSize = num("maxSize", 0, 4096, 0);
        o.BitRate = num("bitRate", 1, 64, 12);
        o.MaxFps = num("maxFps", 10, 144, 60);
        o.Audio = flag("audio", true);
        o.StayAwake = flag("stayAwake", true);
        o.ShowTouches = flag("showTouches", false);
        o.ScreenOff = flag("screenOff", false);
        try { if (j["app"]?.GetValue<string>() is string app && app.Length < 256 && Pkg.IsMatch(app)) { o.App = app; o.Audio = false; } } catch { /* not a string */ }
        return o;
    }

    // What needs the phone's server restarted when it changes (turning the screen off does not).
    public string Key => $"{MaxSize}/{BitRate}/{MaxFps}/{Audio}/{StayAwake}/{ShowTouches}/{App}";
}

// One mirror of one phone, through scrcpy's server (vendor/scrcpy, v5.0.1, protocol in its doc/develop.md):
//   1. the server is pushed to /data/local/tmp and started with app_process, as the shell user;
//   2. it listens on the abstract socket scrcpy_<scid>; three connections are made to it through adb, in
//      this order: video, sound, control. The first carries a dummy byte, then the device name (64 bytes);
//   3. video and sound start with a codec id (u32); video then sends a 12-byte session packet (top bit
//      set: width, height) per capture session, and every packet after a 12-byte header (config flag
//      bit 62, key-frame flag bit 61, PTS, u32 size);
//   4. control takes scrcpy's control messages (built by the page, renderer/mirror.js) and sends back
//      the phone's clipboard.
// The page (one viewer at a time) gets the streams on a WebSocket (Web/Streams.cs), one message per packet:
//   1 session [w u32][h u32] · 2 video [flags][pts u64][data] · 3 sound [flags][pts u64][data]
//   4 phone clipboard [utf-8] · 5 ended [reason]       (flags: 1 config, 2 key frame; all big-endian)
sealed class MirrorSession
{
    const string Jar = "/data/local/tmp/lunyx-server.jar";
    const string ServerVersion = "5.0.1";
    static readonly Assembly Me = typeof(MirrorSession).Assembly;

    public readonly string Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    public readonly Link Link;
    public readonly MirrorOptions Opt;
    public string DeviceName { get; private set; }
    public uint VideoCodec { get; private set; }
    public uint AudioCodec { get; private set; }
    public string AudioNote { get; private set; }
    public bool Ended { get; private set; }
    public bool Watched => firstViewer.Task.IsCompletedSuccessfully;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public Recorder Recording => rec;
    Recorder rec;
    byte[] lastConfig;

    AdbConn shell, video, audio, control;
    readonly CancellationTokenSource cts = new();
    readonly SemaphoreSlim controlLock = new(1, 1), sendLock = new(1, 1);
    readonly TaskCompletionSource firstViewer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Queue<string> serverLog = new();
    WebSocket viewer;
    int viewerGen;

    MirrorSession(Link link, MirrorOptions opt) { Link = link; Opt = opt; }

    public static async Task<MirrorSession> Start(Link link, MirrorOptions opt)
    {
        var s = new MirrorSession(link, opt);
        try { await s.Open(); }
        catch (Exception e)
        {
            var why = s.ServerError();
            s.End("could not start");
            if (e is OperationCanceledException) throw new AdbException("The phone did not start streaming in time." + why);
            throw new AdbException(e.Message.TrimEnd('.') + "." + why);
        }
        return s;
    }

    async Task Open()
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        t.CancelAfter(20000);
        var serial = Link.Serial;

        using (var sync = await Sync.Open(serial, t.Token))
        using (var jar = Me.GetManifestResourceStream("scrcpy-server"))
            await sync.Send(jar, Jar, Convert.ToInt32("644", 8), DateTime.Now, null, t.Token);

        int scid = RandomNumberGenerator.GetInt32(0x7FFFFFFF);
        var args = new List<string>
        {
            $"scid={scid:x8}", "log_level=info", "tunnel_forward=true",
            $"video_bit_rate={Opt.BitRate * 1_000_000}", $"max_fps={Opt.MaxFps}",
            // Raw sound: 48 kHz 16-bit stereo, ~1.5 Mbit/s. Nothing to decode, so it plays sooner.
            Opt.Audio ? "audio_codec=raw" : "audio=false",
            "clipboard_autosync=true",
        };
        if (Opt.MaxSize > 0) args.Add($"max_size={Opt.MaxSize}");
        if (Opt.StayAwake) args.Add("stay_awake=true");
        if (Opt.ShowTouches) args.Add("show_touches=true");
        // A virtual screen the size and density of the phone's own. The app is started on it below, by a
        // control message: this server has no start_app option (its log says "Unknown server option").
        if (Opt.App != null) args.Add("new_display=");
        var cmd = $"CLASSPATH={Jar} app_process / com.genymobile.scrcpy.Server {ServerVersion} " + string.Join(' ', args);
        shell = await Adb.Open(serial, "shell,v2,raw:" + cmd, t.Token);
        _ = ReadServerLog(shell);

        var socket = $"localabstract:scrcpy_{scid:x8}";
        video = await Connect(serial, socket, true, t.Token);
        if (Opt.Audio) audio = await Connect(serial, socket, false, t.Token);
        control = await Connect(serial, socket, false, t.Token);

        var name = new byte[64];
        await video.S.ReadExactlyAsync(name, t.Token);
        int end = Array.IndexOf(name, (byte)0);
        DeviceName = Encoding.UTF8.GetString(name, 0, end < 0 ? 64 : end);

        var id = new byte[4];
        await video.S.ReadExactlyAsync(id, t.Token);
        VideoCodec = BinaryPrimitives.ReadUInt32BigEndian(id);
        if (VideoCodec is 0 or 1) throw new AdbException("The phone could not stream its screen");
        if (audio != null)
        {
            await audio.S.ReadExactlyAsync(id, t.Token);
            AudioCodec = BinaryPrimitives.ReadUInt32BigEndian(id);
            if (AudioCodec is 0 or 1)
            {
                // 0: the phone cannot capture sound (Android 10 and older, or locked at start); 1: an error.
                AudioNote = AudioCodec == 0 ? "This phone cannot send its sound (it needs Android 11 or later)." : "The phone's sound could not be captured.";
                audio.Dispose(); audio = null; AudioCodec = 0;
            }
        }

        _ = Pump("video", PumpVideo);
        if (audio != null) _ = Pump("sound", PumpAudio);
        _ = Pump("control", PumpDevice);
        if (Opt.ScreenOff) await SetPower(false);
        if (Opt.App != null) await StartApp(Opt.App);
    }

    // START_APP: the app's package, after one byte of length. The server waits for the new virtual screen,
    // then starts the app's launcher activity on it.
    Task StartApp(string pkg)
    {
        var name = Encoding.ASCII.GetBytes(pkg);   // under 256 letters, digits, dots and _ (checked in MirrorOptions)
        var m = new byte[2 + name.Length];
        m[0] = 16;
        m[1] = (byte)name.Length;
        name.CopyTo(m, 2);
        return Control(m);
    }

    // The server listens a moment after it starts; until then adb refuses the connection, so try again.
    async Task<AdbConn> Connect(string serial, string socket, bool first, CancellationToken ct)
    {
        Exception last = null;
        for (int i = 0; i < 100; i++)
        {
            ct.ThrowIfCancellationRequested();
            AdbConn c = null;
            try
            {
                c = await Adb.Open(serial, socket, ct);
                if (first)
                {
                    var b = new byte[1];
                    await c.S.ReadExactlyAsync(b, ct);   // the dummy byte: the server really is there
                }
                return c;
            }
            catch (Exception e) when (e is AdbException or IOException or EndOfStreamException)
            {
                c?.Dispose();
                last = e;
                if (Ended) break;
                await Task.Delay(100, ct);
            }
        }
        throw last ?? new AdbException("The phone did not start streaming");
    }

    // The server's own output, kept for error messages and the log. It ends when the server exits.
    async Task ReadServerLog(AdbConn c)
    {
        var hdr = new byte[5];
        var text = new StringBuilder();
        try
        {
            await c.S.WriteAsync(new byte[] { 4, 0, 0, 0, 0 }, cts.Token);   // close stdin
            while (true)
            {
                await c.S.ReadExactlyAsync(hdr, cts.Token);
                int kind = hdr[0], len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(1));
                var data = new byte[len];
                await c.S.ReadExactlyAsync(data, cts.Token);
                if (kind == 3) break;
                text.Append(Encoding.UTF8.GetString(data));
                int nl;
                while ((nl = text.ToString().IndexOf('\n')) >= 0)
                {
                    var line = text.ToString(0, nl).TrimEnd('\r');
                    text.Remove(0, nl + 1);
                    if (line.Length == 0) continue;
                    Log.Write($"server {Link.Serial}: {line}");
                    lock (serverLog) { serverLog.Enqueue(line); while (serverLog.Count > 30) serverLog.Dequeue(); }
                }
            }
        }
        catch { /* closed */ }
        End("The phone stopped streaming.");
    }

    // The server's last error lines, for the message the page shows when it fails.
    string ServerError()
    {
        lock (serverLog)
        {
            var e = serverLog.Where(l => l.Contains("ERROR", StringComparison.Ordinal) || l.Contains("Exception", StringComparison.Ordinal)).TakeLast(2).ToList();
            return e.Count == 0 ? "" : " The phone said: " + string.Join(" ", e.Select(l => l.Replace("[server] ", "")));
        }
    }

    async Task Pump(string what, Func<CancellationToken, Task> fn)
    {
        try { await fn(cts.Token); }
        catch (Exception e) when (!Ended)
        {
            if (e is not (EndOfStreamException or IOException or OperationCanceledException)) Log.Write($"mirror {what}: {e}");
            End("The phone stopped streaming." + ServerError());
        }
        catch { /* ended */ }
    }

    async Task PumpVideo(CancellationToken ct)
    {
        await firstViewer.Task.WaitAsync(ct);
        var hdr = new byte[12];
        while (true)
        {
            await video.S.ReadExactlyAsync(hdr, ct);
            if ((hdr[0] & 0x80) != 0)
            {
                var m = new byte[9];
                m[0] = 1;
                Array.Copy(hdr, 4, m, 1, 8);
                Width = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(4));
                Height = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(8));
                rec?.Size(Width, Height);
                await Deliver(m, 9, ct);
                continue;
            }
            await Packet(video, hdr, 2, ct);
        }
    }

    async Task PumpAudio(CancellationToken ct)
    {
        await firstViewer.Task.WaitAsync(ct);
        var hdr = new byte[12];
        while (true)
        {
            await audio.S.ReadExactlyAsync(hdr, ct);
            await Packet(audio, hdr, 3, ct);
        }
    }

    // One media packet, read straight into the message that carries it to the page.
    async Task Packet(AdbConn from, byte[] hdr, byte type, CancellationToken ct)
    {
        ulong pf = BinaryPrimitives.ReadUInt64BigEndian(hdr);
        int size = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(8));
        if (size < 0 || size > 64 << 20) throw new AdbException("Unexpected stream data");
        var buf = ArrayPool<byte>.Shared.Rent(10 + size);
        try
        {
            buf[0] = type;
            buf[1] = (byte)(((pf >> 62) & 1) | (((pf >> 61) & 1) << 1));
            long pts = (long)(pf & ((1UL << 61) - 1));
            BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(2), (ulong)pts);
            await from.S.ReadExactlyAsync(buf.AsMemory(10, size), ct);
            bool config = ((pf >> 62) & 1) != 0;
            if (type == 2 && config) lastConfig = buf.AsSpan(10, size).ToArray();
            if (rec is Recorder r)
            {
                if (type == 2) r.Video(buf.AsSpan(10, size), config, ((pf >> 61) & 1) != 0, pts);
                else r.Audio(buf.AsSpan(10, size), pts);
            }
            await Deliver(buf, 10 + size, ct);
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    // Messages from the phone on the control connection: its clipboard (0), clipboard acks (1), HID output (2).
    async Task PumpDevice(CancellationToken ct)
    {
        var b = new byte[8];
        while (true)
        {
            await control.S.ReadExactlyAsync(b.AsMemory(0, 1), ct);
            switch (b[0])
            {
                case 0:
                    await control.S.ReadExactlyAsync(b.AsMemory(0, 4), ct);
                    int len = BinaryPrimitives.ReadInt32BigEndian(b);
                    if (len < 0 || len > 1 << 20) throw new AdbException("Unexpected control data");
                    var text = new byte[len];
                    await control.S.ReadExactlyAsync(text, ct);
                    var s = Encoding.UTF8.GetString(text);
                    if (Settings.ClipboardSync) Clip.Set(s);
                    var m = new byte[1 + len];
                    m[0] = 4;
                    text.CopyTo(m, 1);
                    await Deliver(m, m.Length, ct);
                    break;
                case 1:
                    await control.S.ReadExactlyAsync(b.AsMemory(0, 8), ct);
                    break;
                case 2:
                    await control.S.ReadExactlyAsync(b.AsMemory(0, 4), ct);
                    var skip = new byte[BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2))];
                    await control.S.ReadExactlyAsync(skip, ct);
                    break;
                default:
                    throw new AdbException("Unexpected control data");
            }
        }
    }

    // Sends to the page, if one is watching. Without a viewer packets are dropped; the next viewer asks
    // for a fresh key frame (Run), so nothing it needs is lost.
    async Task Deliver(byte[] buf, int len, CancellationToken ct)
    {
        var ws = viewer;
        if (ws == null || ws.State != WebSocketState.Open) return;
        await sendLock.WaitAsync(ct);
        try { await ws.SendAsync(buf.AsMemory(0, len), WebSocketMessageType.Binary, true, ct); }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException)
        {
            if (viewer == ws) viewer = null;
        }
        finally { sendLock.Release(); }
    }

    // A page watching this mirror: it gets the streams and sends input, until it closes.
    public async Task Run(WebSocket ws)
    {
        var old = viewer;
        viewer = ws;
        int gen = Interlocked.Increment(ref viewerGen);
        if (old != null) try { old.Abort(); } catch { /* gone */ }
        if (!firstViewer.TrySetResult()) await Control(new byte[] { 17 });   // RESET_VIDEO: a new session and key frame for this viewer
        var buf = new byte[1 << 18];
        try
        {
            while (ws.State == WebSocketState.Open && !Ended)
            {
                int n = 0;
                ValueWebSocketReceiveResult r;
                do
                {
                    if (n == buf.Length) throw new AdbException("Input message too long");
                    r = await ws.ReceiveAsync(buf.AsMemory(n), cts.Token);
                    n += r.Count;
                } while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (n > 0) await Control(buf.AsMemory(0, n));
            }
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { /* closed */ }
        if (viewer == ws) viewer = null;
        if (ws.State == WebSocketState.Open)
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { /* gone */ }
        // Nobody watching for 10 s: stop, so the phone stops encoding.
        _ = Task.Delay(10000).ContinueWith(_ => { if (viewer == null && viewerGen == gen) End("No one is watching."); });
    }

    // Writes one or more control messages, already in scrcpy's format.
    public async Task Control(ReadOnlyMemory<byte> msg)
    {
        if (Ended || control == null) return;
        await controlLock.WaitAsync(cts.Token);
        try { await control.S.WriteAsync(msg, cts.Token); }
        finally { controlLock.Release(); }
    }

    // SET_DISPLAY_POWER: the phone's screen off (or on) while it keeps streaming.
    public Task SetPower(bool on) => Control(new byte[] { 10, (byte)(on ? 1 : 0) });

    // Starts recording to path (Recorder.cs). It begins at a fresh key frame, which RESET_VIDEO asks for.
    public async Task<Recorder> Record(string path)
    {
        if (rec != null) return rec;
        var r = new Recorder(path, AudioCodec != 0);
        r.Size(Width, Height);
        if (lastConfig != null) r.Video(lastConfig, true, false, 0);
        rec = r;
        await Control(new byte[] { 17 });
        return r;
    }

    public Recorder StopRecording()
    {
        var r = rec;
        rec = null;
        r?.Stop();
        return r;
    }

    // SET_CLIPBOARD with paste: the PC's clipboard text goes to the phone and is pasted where its cursor is.
    public Task Paste(string text, bool paste)
    {
        var t = Encoding.UTF8.GetBytes(text ?? "");
        if (t.Length > (1 << 18) - 14) throw new AdbException("That is too much text to paste at once.");
        var m = new byte[14 + t.Length];
        m[0] = 9;
        BinaryPrimitives.WriteUInt64BigEndian(m.AsSpan(1), 0);
        m[9] = (byte)(paste ? 1 : 0);
        BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(10), t.Length);
        t.CopyTo(m, 14);
        return Control(m);
    }

    public void End(string reason)
    {
        lock (cts)
        {
            if (Ended) return;
            Ended = true;
        }
        Mirrors.Remove(this);
        try { StopRecording(); } catch (Exception e) { Log.Write("recording at end: " + e.Message); }
        var ws = viewer;
        viewer = null;
        if (ws != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var r = Encoding.UTF8.GetBytes(reason ?? "");
                    var m = new byte[1 + r.Length];
                    m[0] = 5;
                    r.CopyTo(m, 1);
                    using var t = new CancellationTokenSource(1000);
                    await sendLock.WaitAsync(t.Token);
                    await ws.SendAsync(m, WebSocketMessageType.Binary, true, t.Token);
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", t.Token);
                }
                catch { try { ws.Abort(); } catch { /* gone */ } }
            });
        }
        try { cts.Cancel(); } catch { /* disposed */ }
        foreach (var c in new[] { video, audio, control, shell }) c?.Dispose();
        firstViewer.TrySetCanceled();
    }
}

// The running mirrors: at most one of the phone's own screen per phone link, and one per app in a window.
static class Mirrors
{
    static readonly ConcurrentDictionary<string, MirrorSession> sessions = new();

    public static async Task<MirrorSession> Start(Link link, MirrorOptions o)
    {
        foreach (var s in sessions.Values.Where(s => s.Link.Serial == link.Serial && s.Opt.App == o.App).ToList())
        {
            if (!s.Ended && s.Opt.Key == o.Key) { await s.SetPower(!o.ScreenOff); return s; }
            s.End("Restarted with new settings.");
        }
        var n = await MirrorSession.Start(link, o);
        sessions[n.Id] = n;
        _ = Task.Delay(15000).ContinueWith(_ => { if (!n.Watched) n.End("No one is watching."); });
        return n;
    }

    public static MirrorSession Get(string id) =>
        id != null && sessions.TryGetValue(id, out var s) && !s.Ended ? s : throw new AdbException("The mirror has stopped.");

    public static async Task Attach(string id, WebSocket ws)
    {
        if (id != null && sessions.TryGetValue(id, out var s) && !s.Ended) await s.Run(ws);
        else await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "The mirror has stopped.", CancellationToken.None);
    }

    public static void Stop(string id) { if (id != null && sessions.TryGetValue(id, out var s)) s.End("Stopped."); }

    public static void StopAll() { foreach (var s in sessions.Values.ToList()) s.End("Lunyx closed."); }

    // Mirrors still running, app windows included.
    public static int Running => sessions.Values.Count(s => !s.Ended);

    // An app's window was closed: its virtual screen goes, with the app on it.
    public static void StopApp(string phoneId, string pkg)
    {
        var ph = Devices.Phones.FirstOrDefault(p => p.Id == phoneId);
        foreach (var s in sessions.Values.Where(s => s.Opt.App == pkg && (ph == null || ph.Links.Any(l => l.Serial == s.Link.Serial))).ToList())
            s.End("The window was closed.");
    }

    internal static void Remove(MirrorSession s) => sessions.TryRemove(s.Id, out _);
}

// The Windows clipboard, set on the window's thread (it is an OLE call). Retried briefly: another app may hold it.
static class Clip
{
    public static void Set(string text) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(async () =>
    {
        for (int i = 0; i < 5; i++)
        {
            try { System.Windows.Clipboard.SetText(text); return; }
            catch { await Task.Delay(60); }
        }
    });

    public static Task<string> Get()
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d == null) return Task.FromResult("");
        return d.InvokeAsync(() =>
        {
            try { return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : ""; }
            catch { return ""; }
        }).Task;
    }
}
