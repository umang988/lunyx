using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Lunyx.Android;

// A file on the phone, as the sync service lists it.
sealed record RemoteEntry(string Name, uint Mode, long Size, long MTime, uint Error)
{
    public bool IsDir => (Mode & 0xF000) == 0x4000;
    public bool IsFile => (Mode & 0xF000) == 0x8000;
    public bool IsLink => (Mode & 0xF000) == 0xA000;
}

// adb's file service ("sync:"), the one adb push and pull use: requests are <id:4><length:4 LE><path>.
// Layouts from file_sync_protocol.h. One Sync is one connection; it can carry many requests in turn.
//   STA2 -> 72 bytes: id, error, dev, ino, mode@24, nlink, uid, gid, size@40 (u64), atime, mtime@56, ctime
//   LIS2 -> per entry DNT2 (76 bytes, namelen@72) + name, then a DONE of the same size
//   RECV -> DATA <len> <bytes> ... DONE, or FAIL <len> <message>
//   SEND "<path>,<mode>" then DATA ... then DONE <mtime>; answered OKAY or FAIL
// Data travels in pieces of at most 64 KB (SYNC_DATA_MAX).
sealed class Sync : IDisposable
{
    public const int Chunk = 64 * 1024;
    readonly AdbConn c;
    readonly bool v2;

    Sync(AdbConn c, bool v2) { this.c = c; this.v2 = v2; }

    public static async Task<Sync> Open(string serial, CancellationToken ct = default)
    {
        var f = await Adb.Features(serial, ct);
        bool v2 = f.Contains("stat_v2") && f.Contains("ls_v2");
        return new Sync(await Adb.Open(serial, "sync:", ct), v2);
    }

    async Task Request(string id, string path, CancellationToken ct)
    {
        var p = Encoding.UTF8.GetBytes(path);
        if (p.Length > 1024) throw new AdbException("The path is too long for the phone: " + path);
        var b = new byte[8 + p.Length];
        Encoding.ASCII.GetBytes(id, b);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), p.Length);
        p.CopyTo(b, 8);
        await c.S.WriteAsync(b, ct);
    }

    static string Id(byte[] b) => Encoding.ASCII.GetString(b, 0, 4);

    async Task<string> ReadFail(int len, CancellationToken ct)
    {
        var m = new byte[len];
        await c.S.ReadExactlyAsync(m, ct);
        return Encoding.UTF8.GetString(m);
    }

    // stat(): follows links. Null when the path does not exist.
    public async Task<RemoteEntry> Stat(string path, CancellationToken ct = default)
    {
        if (v2)
        {
            await Request("STA2", path, ct);
            var b = new byte[72];
            await c.S.ReadExactlyAsync(b, ct);
            if (Id(b) != "STA2") throw new AdbException("Unexpected answer from the phone");
            uint err = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4));
            if (err != 0) return null;
            return new RemoteEntry(Path.GetFileName(path.TrimEnd('/')), BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(24)),
                BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(40)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(56)), 0);
        }
        await Request("STAT", path, ct);
        var s = new byte[16];
        await c.S.ReadExactlyAsync(s, ct);
        uint mode = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(4));
        if (mode == 0) return null;
        return new RemoteEntry(Path.GetFileName(path.TrimEnd('/')), mode, BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(8)), BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(12)), 0);
    }

    // The entries of a folder, without . and .. (links are listed as links: see FilesApi).
    public async Task<List<RemoteEntry>> List(string path, CancellationToken ct = default)
    {
        await Request(v2 ? "LIS2" : "LIST", path, ct);
        int size = v2 ? 76 : 20;
        var b = new byte[size];
        var list = new List<RemoteEntry>();
        while (true)
        {
            await c.S.ReadExactlyAsync(b, ct);
            var id = Id(b);
            if (id == "DONE") break;
            if (id == "FAIL") throw new AdbException(await ReadFail(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4)), ct));
            uint mode, err = 0, nameLen;
            long fsize, mtime;
            if (v2)
            {
                err = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4));
                mode = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(24));
                fsize = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(40));
                mtime = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(56));
                nameLen = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(72));
            }
            else
            {
                mode = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4));
                fsize = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(8));
                mtime = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(12));
                nameLen = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(16));
            }
            if (nameLen > 4096) throw new AdbException("Unexpected answer from the phone");
            var nb = new byte[nameLen];
            await c.S.ReadExactlyAsync(nb, ct);
            var name = Encoding.UTF8.GetString(nb);
            if (name is "." or "..") continue;
            list.Add(new RemoteEntry(name, mode, fsize, mtime, err));
        }
        return list;
    }

    // Copies a phone file into dst. Two buffers: the next piece arrives while the last is written to disk.
    public async Task Recv(string path, Stream dst, Action<int> progress, CancellationToken ct = default)
    {
        await Request("RECV", path, ct);
        var hdr = new byte[8];
        byte[] a = new byte[Chunk], b = new byte[Chunk];
        bool useA = true;
        Task pending = Task.CompletedTask;
        while (true)
        {
            await c.S.ReadExactlyAsync(hdr, ct);
            var id = Id(hdr);
            int n = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(4));
            if (id == "DONE") break;
            if (id == "FAIL") { await pending; throw new AdbException(await ReadFail(n, ct)); }
            if (id != "DATA" || n < 0 || n > Chunk) throw new AdbException("Unexpected answer from the phone");
            var buf = useA ? a : b;
            useA = !useA;
            await c.S.ReadExactlyAsync(buf.AsMemory(0, n), ct);
            await pending;
            pending = dst.WriteAsync(buf, 0, n, ct);
            progress?.Invoke(n);
        }
        await pending;
    }

    // Copies src to a phone file. The next piece is read from disk while the last one is sent.
    public async Task Send(Stream src, string path, int mode, DateTime mtime, Action<int> progress, CancellationToken ct = default)
    {
        await Request("SEND", path + "," + mode, ct);
        byte[] a = new byte[8 + Chunk], b = new byte[8 + Chunk];
        bool useA = true;
        var read = src.ReadAsync(a, 8, Chunk, ct);
        try
        {
            while (true)
            {
                int n = await read;
                if (n == 0) break;
                var cur = useA ? a : b;
                useA = !useA;
                read = src.ReadAsync(useA ? a : b, 8, Chunk, ct);
                Encoding.ASCII.GetBytes("DATA", cur);
                BinaryPrimitives.WriteInt32LittleEndian(cur.AsSpan(4), n);
                await c.S.WriteAsync(cur.AsMemory(0, 8 + n), ct);
                progress?.Invoke(n);
            }
            var done = new byte[8];
            Encoding.ASCII.GetBytes("DONE", done);
            BinaryPrimitives.WriteUInt32LittleEndian(done.AsSpan(4), (uint)Math.Max(0, new DateTimeOffset(mtime.ToUniversalTime()).ToUnixTimeSeconds()));
            await c.S.WriteAsync(done, ct);
        }
        catch (IOException)
        {
            // The phone gave up mid-way (a full disk, a folder it may not write): it says why before closing.
            string why = null;
            try { using var t = new CancellationTokenSource(3000); why = await StatusMessage(t.Token); } catch { /* closed without a word */ }
            throw new AdbException(why ?? "The phone stopped the transfer");
        }
        var msg = await StatusMessage(ct);
        if (msg != null) throw new AdbException(msg);
    }

    // OKAY -> null, FAIL -> its message.
    async Task<string> StatusMessage(CancellationToken ct)
    {
        var s = new byte[8];
        await c.S.ReadExactlyAsync(s, ct);
        var id = Id(s);
        int n = BinaryPrimitives.ReadInt32LittleEndian(s.AsSpan(4));
        if (id == "OKAY") return null;
        if (id == "FAIL") return await ReadFail(n, ct);
        throw new AdbException("Unexpected answer from the phone");
    }

    public void Dispose() => c.Dispose();
}
