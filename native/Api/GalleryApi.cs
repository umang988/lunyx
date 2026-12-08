using System.Collections.Concurrent;
using System.IO;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

// The phone's photos and videos, as Android's own media index (MediaStore) knows them, read with
// "content query". Thumbnails come from the phone's own thumbnail cache: MediaProvider keeps a JPEG of
// about 300 px per item in Pictures/.thumbnails and Movies/.thumbnails, named by the item's id. One it has
// not made yet, "content read .../thumbnail" makes (about a second, Android 10 and later) and keeps.
// Web/Media.cs hands thumbnails and files to the page; copying and deleting go through files.*.
static class GalleryApi
{
    static readonly string[] ImageCols = { "_id", "_data", "bucket_display_name", "datetaken", "date_modified", "_size", "width", "height", "mime_type", "orientation" };
    static readonly string[] VideoCols = { "_id", "_data", "bucket_display_name", "datetaken", "date_modified", "_size", "width", "height", "mime_type", "duration" };
    const string ImageThumbs = "/sdcard/Pictures/.thumbnails/", VideoThumbs = "/sdcard/Movies/.thumbnails/";

    // By phone: the ids with a thumbnail in the phone's cache, as last listed.
    static readonly ConcurrentDictionary<string, ConcurrentDictionary<long, byte>> cached = new();

    // Thumbnails read, three at a time; thumbnails made, two at a time (each starts a Java process on the
    // phone); photos and pieces of videos, three at a time. Of those waiting, the newest goes first.
    static readonly Lifo reads = new(3, 400), makes = new(2, 80), files = new(3, 40);

    public static void Register()
    {
        // Everything, newest first: { items: [{ id, video, path, album, mime, taken (ms), mtime (s), size, w, h, dur (ms) }] }
        Api.On("gallery.list", a => Task.Run<object>(async () =>
        {
            var phone = a.Str("phone");
            var link = Devices.Pick(phone);
            var images = Query(link.Serial, false);
            var videos = Query(link.Serial, true);
            var thumbs = Cached(link.Serial);
            await Task.WhenAll(images, videos, thumbs);
            cached[Key(phone, link)] = thumbs.Result;
            var items = images.Result.Concat(videos.Result).OrderByDescending(i => i.taken).ThenByDescending(i => i.id).ToList();
            return new { items };
        }));
    }

    static string Key(string phone, Link link) => Devices.Find(phone)?.Id ?? link.Serial;

    sealed class Item
    {
        public long id;
        public bool video;
        public string path, album, mime;
        public long taken, mtime, size;
        public int w, h, dur;
    }

    static async Task<List<Item>> Query(string serial, bool video)
    {
        var cols = video ? VideoCols : ImageCols;
        var rows = await Content.Query(serial, $"content://media/external/{(video ? "video" : "images")}/media", cols, video ? "its videos" : "its photos");
        var list = new List<Item>();
        foreach (var v in rows)
        {
            long Long(int k) => Content.Long(v[k]);
            if (Long(0) <= 0 || string.IsNullOrEmpty(v[1])) continue;
            var it = new Item
            {
                id = Long(0), video = video, path = v[1], album = v[2] ?? Folder(v[1]), mtime = Long(4), size = Long(5),
                w = (int)Long(6), h = (int)Long(7), mime = v[8] ?? "",
            };
            long taken = Long(3);
            it.taken = taken > 0 ? taken : it.mtime * 1000;
            if (video) it.dur = (int)Long(9);
            else if (Long(9) is 90 or 270) (it.w, it.h) = (it.h, it.w);   // a photo stored on its side: shown upright
            list.Add(it);
        }
        return list;
    }

    static string Folder(string path)
    {
        var dir = path[..Math.Max(0, path.LastIndexOf('/'))];
        return dir[(dir.LastIndexOf('/') + 1)..];
    }

    // The ids that already have a thumbnail on the phone. A folder that is not there lists as empty.
    static async Task<ConcurrentDictionary<long, byte>> Cached(string serial)
    {
        var set = new ConcurrentDictionary<long, byte>();
        try
        {
            using var s = await Sync.Open(serial);
            foreach (var dir in new[] { ImageThumbs, VideoThumbs })
                foreach (var e in await s.List(dir))
                    if (e.IsFile && e.Size > 0 && e.Name.EndsWith(".jpg", StringComparison.Ordinal) && long.TryParse(e.Name[..^4], out var id)) set[id] = 0;
        }
        catch (Exception e) { Log.Write("gallery thumbnails: " + e.Message); }
        return set;
    }

    // A thumbnail's JPEG, or null when the phone has none and cannot make one (for an SVG, say).
    public static async Task<byte[]> Thumb(string phone, long id, bool video)
    {
        var link = Devices.Pick(phone);
        var ph = Devices.Find(phone);
        cached.TryGetValue(Key(phone, link), out var known);
        if (known == null || known.ContainsKey(id))
        {
            var b = await Read(reads, link.Serial, (video ? VideoThumbs : ImageThumbs) + id + ".jpg", statFirst: known == null);
            if (b != null) return b;
            known?.TryRemove(id, out _);
        }
        if (ph != null && ph.Sdk < 29) return null;
        if (!await makes.Enter()) throw new Busy();
        try
        {
            using var t = new CancellationTokenSource(20000);
            var b = await Adb.Exec(link.Serial, $"content read --uri content://media/external/{(video ? "video" : "images")}/media/{id}/thumbnail 2>/dev/null", t.Token);
            if (!IsImage(b)) return null;
            known?.TryAdd(id, 0);
            return b;
        }
        finally { makes.Leave(); }
    }

    static bool IsImage(byte[] b) => b.Length > 8 && ((b[0] == 0xFF && b[1] == 0xD8) || (b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') || (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'));

    // A whole phone file (a photo), or null when it is not there. Too big for memory: a Bad.
    public static async Task<byte[]> Whole(string phone, string path, long limit)
    {
        var link = Devices.Pick(phone);
        return await Read(files, link.Serial, path, statFirst: true, limit);
    }

    // count bytes of a phone file from offset from (a piece of a video), with the file's size; data is null
    // when the file is not there, and empty past its end.
    public static async Task<(byte[] data, long size)> Part(string phone, string path, long from, long count)
    {
        var link = Devices.Pick(phone);
        if (!await files.Enter()) throw new Busy();
        try
        {
            var st = await SyncPool.Use(link.Serial, s => s.Stat(path));
            if (st == null || !st.IsFile) return (null, 0);
            if (from >= st.Size) return (Array.Empty<byte>(), st.Size);
            count = Math.Min(count, st.Size - from);
            var b = await Adb.Exec(link.Serial, $"dd if={Adb.Quote(path)} iflag=skip_bytes,count_bytes skip={from} count={count} bs=262144 2>/dev/null");
            return (b, st.Size);
        }
        finally { files.Leave(); }
    }

    static async Task<byte[]> Read(Lifo gate, string serial, string path, bool statFirst, long limit = long.MaxValue)
    {
        if (!await gate.Enter()) throw new Busy();   // before try: a dropped job holds no place to give back
        try
        {
            return await SyncPool.Use(serial, async s =>
            {
                if (statFirst)
                {
                    var st = await s.Stat(path);
                    if (st == null || !st.IsFile) return null;
                    if (st.Size > limit) throw new Bad("That file is too big to show here.");
                }
                var ms = new MemoryStream();
                await s.Recv(path, ms, null);
                return ms.ToArray();
            });
        }
        catch (AdbException) when (!statFirst) { return null; }   // the phone answered FAIL: the file is gone
        finally { gate.Leave(); }
    }
}

// Too many requests are waiting for the phone; this one was dropped (the page asks again when it needs it).
sealed class Busy : Exception { public Busy() : base("busy") { } }

// Lets n jobs run at once. Of those waiting, the newest goes first: the page asks for what is on screen last,
// so that comes before what was scrolled past. Past max waiting, the oldest is dropped (Enter answers false).
sealed class Lifo
{
    readonly object gate = new();
    readonly LinkedList<TaskCompletionSource<bool>> waiting = new();
    readonly int max;
    int free;

    public Lifo(int n, int max) { free = n; this.max = max; }

    public Task<bool> Enter()
    {
        lock (gate)
        {
            if (free > 0) { free--; return Task.FromResult(true); }
            var t = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.AddFirst(t);
            if (waiting.Count > max) { var old = waiting.Last.Value; waiting.RemoveLast(); old.SetResult(false); }
            return t.Task;
        }
    }

    public void Leave()
    {
        lock (gate)
        {
            if (waiting.First is { } n) { waiting.RemoveFirst(); n.Value.SetResult(true); }
            else free++;
        }
    }
}

// Sync connections kept open between requests: a thumbnail is then one round trip, against three or four
// for a new connection. A connection is closed after 20 s unused, and after any error (the phone ends the
// connection after a FAIL).
static class SyncPool
{
    static readonly object gate = new();
    static readonly Dictionary<string, Stack<(Sync s, long at)>> idle = new();
    static int sweeping;

    public static async Task<T> Use<T>(string serial, Func<Sync, Task<T>> fn)
    {
        for (int attempt = 0; ; attempt++)
        {
            Sync s = null;
            lock (gate) if (idle.TryGetValue(serial, out var st) && st.Count > 0) s = st.Pop().s;
            bool pooled = s != null;
            s ??= await Sync.Open(serial);
            T r;
            try { r = await fn(s); }
            catch (Exception e) when (pooled && attempt == 0 && e is IOException or EndOfStreamException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                s.Dispose();   // closed while it waited (the phone went away and came back): once more on a new one
                continue;
            }
            catch { s.Dispose(); throw; }
            lock (gate)
            {
                if (!idle.TryGetValue(serial, out var st)) idle[serial] = st = new();
                if (st.Count < 4) { st.Push((s, Environment.TickCount64)); s = null; }
            }
            s?.Dispose();
            if (Interlocked.Exchange(ref sweeping, 1) == 0) _ = Sweep();
            return r;
        }
    }

    static async Task Sweep()
    {
        while (true)
        {
            await Task.Delay(5000);
            bool any = false;
            lock (gate)
            {
                foreach (var (serial, st) in idle.ToList())
                {
                    var keep = st.Where(x => Environment.TickCount64 - x.at < 20000).Reverse().ToList();
                    foreach (var x in st.Except(keep)) x.s.Dispose();
                    idle[serial] = new Stack<(Sync, long)>(keep);
                    any |= keep.Count > 0;
                }
                if (!any) { sweeping = 0; return; }
            }
        }
    }
}
