using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Lunyx.Android;

// Lunyx speaks adb's own protocol to the adb server on 127.0.0.1:5037 instead of starting adb.exe for
// every command: requests are "<4 hex digits length><service>", answered "OKAY" or "FAIL<len><message>".
// After "host:transport:<serial>" the same connection reaches a service on the phone (shell, sync,
// a local socket...). See SERVICES.TXT in adb's source.

sealed class AdbException : Exception { public AdbException(string m) : base(m) { } }

// One connection to the adb server.
sealed class AdbConn : IDisposable
{
    readonly TcpClient tcp;
    public NetworkStream S { get; }

    AdbConn(TcpClient t) { tcp = t; S = t.GetStream(); }

    public static async Task<AdbConn> Open(CancellationToken ct = default)
    {
        // Big socket buffers: file transfers stream through here at USB speed.
        var t = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, ReceiveBufferSize = 1 << 20, SendBufferSize = 1 << 20 };
        try { await t.ConnectAsync(IPAddress.Loopback, AdbServer.Port, ct); }
        catch { t.Dispose(); throw; }
        return new AdbConn(t);
    }

    // Sends one request and reads its OKAY (or throws the FAIL message).
    public async Task Send(string service, CancellationToken ct = default)
    {
        var body = Encoding.UTF8.GetBytes(service);
        var msg = new byte[4 + body.Length];
        Encoding.ASCII.GetBytes(body.Length.ToString("x4"), msg);
        body.CopyTo(msg, 4);
        await S.WriteAsync(msg, ct);
        await Status(ct);
    }

    public async Task Status(CancellationToken ct = default)
    {
        var b = new byte[4];
        await S.ReadExactlyAsync(b, ct);
        var s = Encoding.ASCII.GetString(b);
        if (s == "OKAY") return;
        if (s == "FAIL") throw new AdbException(await ReadHexString(ct));
        throw new AdbException("adb answered \"" + s + "\"");
    }

    // Some host services answer OKAY and then a second status of their own: "host:pair:" sends
    // OKAY FAIL<len><why> when pairing does not work. A length is hex digits, so "FAIL" can only be that.
    public async Task<string> ReadHexString(CancellationToken ct = default)
    {
        var b = new byte[4];
        await S.ReadExactlyAsync(b, ct);
        if (Encoding.ASCII.GetString(b) == "FAIL") throw new AdbException(await ReadHexString(ct));
        int n = Convert.ToInt32(Encoding.ASCII.GetString(b), 16);
        var d = new byte[n];
        await S.ReadExactlyAsync(d, ct);
        return Encoding.UTF8.GetString(d);
    }

    public async Task<byte[]> ReadAll(CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await S.CopyToAsync(ms, 1 << 16, ct);
        return ms.ToArray();
    }

    public void Dispose()
    {
        try { S.Dispose(); } catch { /* closed */ }
        tcp.Dispose();
    }
}

sealed record ShellResult(string Out, string Err, int Exit)
{
    public string Text => (Out + Err).Trim();
}

static class Adb
{
    // A host service that answers with one string (host:version, host:devices-l, host:connect:...).
    public static async Task<string> Query(string service, CancellationToken ct = default)
    {
        using var c = await AdbConn.Open(ct);
        await c.Send(service, ct);
        return await c.ReadHexString(ct);
    }

    // A connection to a service on one phone: the caller reads and writes it, then disposes it.
    public static async Task<AdbConn> Open(string serial, string service, CancellationToken ct = default)
    {
        var c = await AdbConn.Open(ct);
        try
        {
            await c.Send("host:transport:" + serial, ct);
            await c.Send(service, ct);
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    // Runs a shell command and waits for it. Shell protocol v2 keeps output and errors apart and gives
    // the exit code: packets of <id:1><length:4 LE><data>, id 1 stdout, 2 stderr, 3 exit code.
    public static async Task<ShellResult> Shell(string serial, string cmd, CancellationToken ct = default, int timeoutMs = 30000)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            using var c = await Open(serial, "shell,v2,raw:" + cmd, cts.Token);
            await c.S.WriteAsync(new byte[] { 4, 0, 0, 0, 0 }, cts.Token);   // close stdin: nothing will be typed
            var o = new MemoryStream();
            var e = new MemoryStream();
            int exit = -1;
            var hdr = new byte[5];
            var buf = new byte[1 << 16];
            while (true)
            {
                try { await c.S.ReadExactlyAsync(hdr, cts.Token); }
                catch (EndOfStreamException) { break; }
                int id = hdr[0], len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(1));
                while (len > 0)
                {
                    int n = await c.S.ReadAsync(buf.AsMemory(0, Math.Min(len, buf.Length)), cts.Token);
                    if (n == 0) throw new EndOfStreamException();
                    if (id == 1) o.Write(buf, 0, n);
                    else if (id == 2) e.Write(buf, 0, n);
                    else if (id == 3) exit = buf[0];
                    len -= n;
                }
                if (id == 3) break;
            }
            return new ShellResult(Encoding.UTF8.GetString(o.ToArray()), Encoding.UTF8.GetString(e.ToArray()), exit);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbException("The phone did not answer in time");
        }
    }

    // Raw output of a command, byte for byte (screencap -p, for example).
    public static async Task<byte[]> Exec(string serial, string cmd, CancellationToken ct = default)
    {
        using var c = await Open(serial, "exec:" + cmd, ct);
        return await c.ReadAll(ct);
    }

    // The phone's adb features (shell_v2, stat_v2, ls_v2, ...).
    public static async Task<HashSet<string>> Features(string serial, CancellationToken ct = default)
    {
        var s = await Query("host-serial:" + serial + ":features", ct);
        return new HashSet<string>(s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    // A path made safe to pass inside a shell command: 'it'\''s' for it's.
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
