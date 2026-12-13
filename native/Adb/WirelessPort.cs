using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Lunyx.Android;

// The port a paired phone's Wireless debugging listens on, found without the phone's help. The phone announces
// it on the network ("_adb-tls-connect", mDNS), but that does not always reach this PC: on 2026-12-13 the moto g35
// paired five times and never appeared in adb's list, while it listened all along.
// Android takes the port from its ephemeral range, 32768–60999, so every port there is tried, 3,000 at a time.
// The moto drops tries at closed ports without an answer, so each one waits up to 600 ms: about 5 s for the
// whole range. An open port is adbd's when it answers adb's first message (CNXN) with STLS, its request to
// start TLS; nothing else on the phone does.
static class WirelessPort
{
    const int First = 32768, Last = 60999, Workers = 3000, ConnectMs = 600, ReplyMs = 2000;
    const uint A_CNXN = 0x4E584E43, A_STLS = 0x534C5453;

    // Answers the port, or null. skip: a port known not to be it (the pairing port).
    public static async Task<int?> Find(string host, int skip = 0, CancellationToken ct = default)
    {
        var addr = await Resolve(host, ct);
        if (addr == null) return null;
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int next = First, found = 0;
        async Task Worker()
        {
            while (!stop.IsCancellationRequested)
            {
                int port = Interlocked.Increment(ref next) - 1;
                if (port > Last) return;
                if (port == skip) continue;
                if (await IsAdb(addr, port, stop.Token) && Interlocked.CompareExchange(ref found, port, 0) == 0) stop.Cancel();
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Worker()));
        stop.Dispose();
        return found == 0 ? null : found;
    }

    static async Task<bool> IsAdb(IPAddress addr, int port, CancellationToken ct)
    {
        using var s = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            t.CancelAfter(ConnectMs);
            await s.ConnectAsync(addr, port, t.Token);
            t.CancelAfter(ReplyMs);
            await s.SendAsync(Hello, SocketFlags.None, t.Token);
            var head = new byte[24];
            int n = 0;
            while (n < 4)
            {
                int r = await s.ReceiveAsync(head.AsMemory(n), SocketFlags.None, t.Token);
                if (r == 0) return false;
                n += r;
            }
            return BinaryPrimitives.ReadUInt32LittleEndian(head) == A_STLS;
        }
        catch { return false; }   // closed, silent, or not adb
    }

    // CNXN as adb sends it: version 0x01000001 (no checksums), 256 KB packets, "host::".
    static readonly byte[] Hello = MakeHello();
    static byte[] MakeHello()
    {
        var body = "host::\0"u8;
        var m = new byte[24 + body.Length];
        var w = m.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(w[0..], A_CNXN);
        BinaryPrimitives.WriteUInt32LittleEndian(w[4..], 0x01000001);
        BinaryPrimitives.WriteUInt32LittleEndian(w[8..], 256 * 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(w[12..], (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(w[20..], A_CNXN ^ 0xFFFFFFFF);
        body.CopyTo(w[24..]);
        return m;
    }

    static async Task<IPAddress> Resolve(string host, CancellationToken ct)
    {
        host = host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var a)) return a;
        try { return (await Dns.GetHostAddressesAsync(host, ct)).OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault(); }
        catch { return null; }
    }
}
