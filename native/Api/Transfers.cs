using System.Collections.Concurrent;
using System.IO;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

// One copy between the PC and the phone: any number of files and folders, in one direction.
sealed class Transfer
{
    public readonly string Id = Guid.NewGuid().ToString("n")[..10];
    public string Kind;                 // up: PC to phone · down: phone to PC · open: phone to PC, then opened · backup: the camera to PC
    public string Phone, Serial, Title, Target;
    public long Total, Done;
    public int Files, FilesDone;
    public string Current;
    public string State = "preparing";  // preparing · running · done · failed · cancelled
    public string Error;
    public string Result;               // what to show or open on the PC when done
    public bool Wifi;
    public DateTime Started = DateTime.Now;
    public DateTime? Ended;
    public double Speed;                // bytes per second over the last moments
    public readonly CancellationTokenSource Cts = new();
    public Action<Transfer> OnEnd;      // called once it has ended, however it ended (Send to, backup)
    internal long lastDone;
    internal DateTime lastAt = DateTime.Now;

    public bool Active => State is "preparing" or "running";
}

// A phone file to copy to the PC: where it goes, its size and its time on the phone.
sealed record PullJob(string Remote, string Local, long Size, long MTime);

// Copies files with adb's sync service, which is what adb push and pull use and the fastest way through
// adb on both USB and Wi-Fi. Up to three files move at once, each on its own connection: one big file
// fills the link alone, and many small ones no longer wait for each other's round trips.
// Over Wi-Fi, one adb connection carries about 12 MB/s from the phone however fast the Wi-Fi is, so a big
// file is read in pieces on several connections at once (Pull).
// Progress goes to the page as "transfers" four times a second while anything moves.
static class Transfers
{
    const int Parallel = 3;
    // Over Wi-Fi: files from SplitAt up are read in pieces (PieceSize), on WifiParallel connections. One adb
    // stream over Wi-Fi is held back by adb's flow control: on the g35 (2026-12-08) one exec stream read
    // 9 MB/s, and 2, 4, 6, 8 and 12 at once 12.5, 16, 18.9, 20.2 and 21.4 MB/s, with the link's limit near 20.
    const long SplitAt = 16L << 20;
    const int WifiParallel = 8;

    // Enough pieces to keep every connection busy, from 2 MB (each costs a dd start) to 16 MB.
    static long PieceSize(long size) => Math.Clamp((size / WifiParallel + (1 << 20) - 1) >> 20 << 20, 2L << 20, 16L << 20);
    static readonly ConcurrentDictionary<string, Transfer> all = new();
    static int ticking;

    public static object Snapshot() => all.Values.OrderByDescending(t => t.Started).Take(40).Select(t => new
    {
        id = t.Id, kind = t.Kind, phone = t.Phone, title = t.Title, target = t.Target,
        total = t.Total, done = t.Done, files = t.Files, filesDone = t.FilesDone, current = t.Current,
        state = t.State, error = t.Error, result = t.Result, speed = t.Speed, wifi = t.Wifi,
        seconds = ((t.Ended ?? DateTime.Now) - t.Started).TotalSeconds,
    }).ToList();

    public static void Cancel(string id) { if (all.TryGetValue(id ?? "", out var t) && t.Active) t.Cts.Cancel(); }
    public static void CancelAll() { foreach (var t in all.Values) if (t.Active) t.Cts.Cancel(); }
    public static int ActiveCount => all.Values.Count(t => t.Active);
    public static void Clear() { foreach (var t in all.Values.Where(t => !t.Active).ToList()) all.TryRemove(t.Id, out _); Push(); }

    // ---------------------------------------------------------------- PC to phone

    public static Transfer Upload(string phone, Link link, IList<string> locals, string remoteDir)
    {
        var t = New("up", phone, link, remoteDir);
        t.Title = Name(locals);
        _ = Run(t, async ct =>
        {
            var jobs = new List<(string local, string remote, long size, DateTime mtime)>();
            var emptyDirs = new List<string>();
            using (var sync = await Sync.Open(link.Serial, ct))
            {
                foreach (var p in locals)
                {
                    if (File.Exists(p))
                    {
                        var fi = new FileInfo(p);
                        jobs.Add((p, await UniqueRemote(sync, remoteDir, fi.Name, ct), fi.Length, fi.LastWriteTime));
                    }
                    else if (Directory.Exists(p))
                    {
                        var top = await UniqueRemote(sync, remoteDir, new DirectoryInfo(p).Name, ct);
                        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                        int files = 0;
                        foreach (var f in new DirectoryInfo(p).EnumerateFiles("*", opts))
                        {
                            jobs.Add((f.FullName, top + "/" + Path.GetRelativePath(p, f.FullName).Replace('\\', '/'), f.Length, f.LastWriteTime));
                            files++;
                        }
                        // Folders with nothing in them are made by hand: a file copy makes only the folders it needs.
                        foreach (var d in new DirectoryInfo(p).EnumerateDirectories("*", opts))
                            if (!d.EnumerateFileSystemInfos().Any()) emptyDirs.Add(top + "/" + Path.GetRelativePath(p, d.FullName).Replace('\\', '/'));
                        if (files == 0) emptyDirs.Add(top);
                    }
                    else throw new Bad($"{Path.GetFileName(p)} is not there any more.");
                }
            }
            t.Files = jobs.Count;
            t.Total = jobs.Sum(j => j.size);
            if (emptyDirs.Count > 0) await Shell(link, "mkdir -p " + string.Join(' ', emptyDirs.Select(Adb.Quote)), ct);
            t.State = "running";
            await Workers(link, Parallel, jobs.OrderByDescending(j => j.size).ToList(), async (sync, j, ct2) =>
            {
                t.Current = Path.GetFileName(j.local);
                await using (var src = new FileStream(j.local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await (await sync()).Send(src, j.remote, Convert.ToInt32("644", 8), j.mtime, n => Interlocked.Add(ref t.Done, n), ct2);
                Interlocked.Increment(ref t.FilesDone);
            }, ct);
            // Android 10 and older do not notice new photos and videos by themselves: ask the media scanner.
            var phoneSdk = Devices.Find(phone)?.Sdk ?? 0;
            if (phoneSdk is > 0 and < 30)
                foreach (var batch in jobs.Where(j => IsMedia(j.remote)).Select(j => j.remote).Chunk(20))
                    try { await Shell(link, string.Join("; ", batch.Select(r => "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d " + Adb.Quote("file://" + r) + " >/dev/null")), ct); } catch { /* the files are there anyway */ }
            t.Result = remoteDir;
        });
        return t;
    }

    // ---------------------------------------------------------------- phone to PC

    public static Transfer Download(string phone, Link link, IList<string> remotes, string localDir, bool open = false)
    {
        var t = New(open ? "open" : "down", phone, link, localDir);
        t.Title = Name(remotes);
        _ = Run(t, async ct =>
        {
            Directory.CreateDirectory(localDir);
            var jobs = new List<PullJob>();
            var dirs = new List<string>();
            string firstLocal = null;
            using (var sync = await Sync.Open(link.Serial, ct))
            {
                foreach (var r in remotes)
                {
                    var st = await sync.Stat(r, ct) ?? throw new Bad($"{FileName(r)} is not on the phone any more.");
                    var local = UniqueLocal(localDir, Safe(FileName(r)));
                    firstLocal ??= local;
                    if (st.IsDir)
                    {
                        dirs.Add(local);
                        // Walk the folder; links inside are skipped so a link to a parent cannot loop forever.
                        var queue = new Queue<(string remote, string local)>();
                        queue.Enqueue((r.TrimEnd('/'), local));
                        while (queue.Count > 0)
                        {
                            var (rd, ld) = queue.Dequeue();
                            foreach (var e in await sync.List(rd + "/", ct))
                            {
                                if (e.Error != 0) continue;
                                var rp = rd + "/" + e.Name;
                                var lp = Path.Combine(ld, Safe(e.Name));
                                if (e.IsDir) { dirs.Add(lp); queue.Enqueue((rp, lp)); }
                                else if (e.IsFile) jobs.Add(new PullJob(rp, lp, e.Size, e.MTime));
                            }
                        }
                    }
                    else jobs.Add(new PullJob(r, local, st.Size, st.MTime));
                }
            }
            foreach (var d in dirs) Directory.CreateDirectory(d);
            t.Files = jobs.Count;
            t.Total = jobs.Sum(j => j.Size);
            t.State = "running";
            await Pull(t, link, jobs, null, ct);
            t.Result = firstLocal ?? localDir;
            if (open && firstLocal != null && File.Exists(firstLocal))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(firstLocal) { UseShellExecute = true });
        });
        return t;
    }

    // Files already chosen, each to its own place on the PC (BackupApi). fileDone runs after each one is in.
    public static Transfer Backup(string phone, Link link, string title, List<PullJob> jobs, string localDir, Action<PullJob> fileDone)
    {
        var t = New("backup", phone, link, localDir);
        t.Title = title;
        _ = Run(t, async ct =>
        {
            Directory.CreateDirectory(localDir);
            t.Files = jobs.Count;
            t.Total = jobs.Sum(j => j.Size);
            t.State = "running";
            await Pull(t, link, jobs, fileDone, ct);
            t.Result = localDir;
        });
        return t;
    }

    // ---------------------------------------------------------------- phone to PC, the copying itself

    // Over USB, whole files on three connections, biggest first. Over Wi-Fi, a file from 16 MB up is cut into
    // pieces of 2 to 16 MB that are read with dd on their own connections, eight at a time, and written into the
    // file where they belong; smaller files go whole as over USB, eight at a time. Each file is written as <name>.lunyx-part and
    // takes its name once all of it is in.
    static async Task Pull(Transfer t, Link link, List<PullJob> jobs, Action<PullJob> fileDone, CancellationToken ct)
    {
        void Finished(PullJob j)
        {
            Interlocked.Increment(ref t.FilesDone);
            fileDone?.Invoke(j);
        }
        if (!link.Wifi)
        {
            await Workers(link, Parallel, jobs.OrderByDescending(j => j.Size).ToList(), async (sync, j, ct2) =>
            {
                await PullWhole(await sync(), t, j, ct2);
                Finished(j);
            }, ct);
            return;
        }
        var pieces = new List<Piece>();
        var split = new List<SplitFile>();
        foreach (var j in jobs.OrderByDescending(j => j.Size))
        {
            if (j.Size < SplitAt) { pieces.Add(new Piece(j, null, 0, 0)); continue; }
            long size = PieceSize(j.Size);
            int n = (int)((j.Size + size - 1) / size);
            var f = new SplitFile(j, n);
            split.Add(f);
            for (int i = 0; i < n; i++) pieces.Add(new Piece(j, f, i * size, Math.Min(size, j.Size - i * size)));
        }
        try
        {
            await Workers(link, WifiParallel, pieces, async (sync, p, ct2) =>
            {
                if (p.File == null) { await PullWhole(await sync(), t, p.Job, ct2); Finished(p.Job); return; }
                t.Current = FileName(p.Job.Remote);
                await PullPiece(link, t, p, ct2);
                if (Interlocked.Decrement(ref p.File.Left) > 0) return;
                File.Move(p.File.Part, p.Job.Local, true);
                Stamp(p.Job);
                Finished(p.Job);
            }, ct);
        }
        catch
        {
            foreach (var f in split.Where(f => f.Left > 0)) try { File.Delete(f.Part); } catch { /* in use */ }
            throw;
        }
    }

    sealed class SplitFile
    {
        public readonly PullJob Job;
        public readonly string Part;
        public int Left;                 // pieces still to come
        bool made;
        public SplitFile(PullJob j, int pieces) { Job = j; Part = j.Local + ".lunyx-part"; Left = pieces; }

        // The file at its full size, made by the first piece to start.
        public void Make()
        {
            lock (this)
            {
                if (made) return;
                Directory.CreateDirectory(Path.GetDirectoryName(Part));
                using (var f = new FileStream(Part, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) f.SetLength(Job.Size);
                made = true;
            }
        }
    }

    sealed record Piece(PullJob Job, SplitFile File, long Offset, long Length);

    static async Task PullWhole(Sync sync, Transfer t, PullJob j, CancellationToken ct)
    {
        t.Current = FileName(j.Remote);
        Directory.CreateDirectory(Path.GetDirectoryName(j.Local));
        var part = j.Local + ".lunyx-part";
        try
        {
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (j.Size > 0) dst.SetLength(j.Size);   // one allocation on disk, not thousands
                await sync.Recv(j.Remote, dst, n => Interlocked.Add(ref t.Done, n), ct);
                dst.SetLength(dst.Position);
            }
            File.Move(part, j.Local, true);
            Stamp(j);
        }
        catch { try { File.Delete(part); } catch { /* in use */ } throw; }
    }

    // One piece of a big file: dd on the phone sends exactly those bytes, and they are written at their place.
    static async Task PullPiece(Link link, Transfer t, Piece p, CancellationToken ct)
    {
        p.File.Make();
        var cmd = $"exec:dd if={Adb.Quote(p.Job.Remote)} iflag=skip_bytes,count_bytes skip={p.Offset} count={p.Length} bs=1048576 2>/dev/null";
        using var c = await Adb.Open(link.Serial, cmd, ct);
        await using var dst = new FileStream(p.File.Part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1 << 16, FileOptions.Asynchronous);
        dst.Position = p.Offset;
        var buf = new byte[1 << 18];
        long got = 0;
        while (got < p.Length)
        {
            int n = await c.S.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, p.Length - got)), ct);
            if (n == 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            got += n;
            Interlocked.Add(ref t.Done, n);
        }
        if (got != p.Length) throw new AdbException($"The phone stopped sending {FileName(p.Job.Remote)}.");
    }

    static void Stamp(PullJob j)
    {
        if (j.MTime > 0) try { File.SetLastWriteTimeUtc(j.Local, DateTimeOffset.FromUnixTimeSeconds(j.MTime).UtcDateTime); } catch { /* keeps today's date */ }
    }

    // ---------------------------------------------------------------- the engine

    static Transfer New(string kind, string phone, Link link, string target)
    {
        var t = new Transfer { Kind = kind, Phone = phone, Serial = link.Serial, Target = target, Wifi = link.Wifi };
        all[t.Id] = t;
        Tick();
        return t;
    }

    static async Task Run(Transfer t, Func<CancellationToken, Task> body)
    {
        try
        {
            await Task.Run(() => body(t.Cts.Token));
            t.State = "done";
        }
        catch (Exception e) when (t.Cts.IsCancellationRequested) { t.State = "cancelled"; _ = e; }
        catch (Exception e)
        {
            t.State = "failed";
            t.Error = e is AdbException or Bad or IOException or UnauthorizedAccessException ? e.Message : "Something went wrong: " + e.Message;
            Log.Write($"transfer {t.Kind} {t.Title}: {e}");
        }
        t.Ended = DateTime.Now;
        t.Current = null;
        Push();
        try { t.OnEnd?.Invoke(t); } catch (Exception e) { Log.Write("transfer end: " + e.Message); }
    }

    // Runs the jobs in order on up to `parallel` connections.
    // Each worker's sync connection is opened when one of its jobs first asks for it (sync()): pieces read
    // with dd need none.
    static async Task Workers<TJob>(Link link, int parallel, List<TJob> jobs, Func<Func<Task<Sync>>, TJob, CancellationToken, Task> one, CancellationToken ct)
    {
        var queue = new ConcurrentQueue<TJob>(jobs);
        int n = Math.Max(1, Math.Min(parallel, jobs.Count));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = Enumerable.Range(0, n).Select(_ => Task.Run(async () =>
        {
            Sync sync = null;
            try
            {
                while (queue.TryDequeue(out var j))
                {
                    try { await one(async () => sync ??= await Sync.Open(link.Serial, stop.Token), j, stop.Token); }
                    catch { stop.Cancel(); throw; }
                }
            }
            finally { sync?.Dispose(); }
        })).ToList();
        try { await Task.WhenAll(tasks); }
        catch
        {
            // The first real error, not the cancellations it caused in the other workers.
            var real = tasks.Where(x => x.IsFaulted).SelectMany(x => x.Exception.InnerExceptions).FirstOrDefault(e => e is not OperationCanceledException);
            if (real != null) throw real;
            throw;
        }
    }

    // Progress to the page, every 250 ms while anything moves, with a speed smoothed over about a second.
    static void Tick()
    {
        if (Interlocked.Exchange(ref ticking, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(250);
                var now = DateTime.Now;
                foreach (var t in all.Values.Where(t => t.Active))
                {
                    double dt = (now - t.lastAt).TotalSeconds;
                    if (dt <= 0) continue;
                    long d = Interlocked.Read(ref t.Done);
                    double inst = (d - t.lastDone) / dt;
                    t.Speed = t.Speed == 0 ? inst : t.Speed * 0.7 + inst * 0.3;
                    t.lastDone = d; t.lastAt = now;
                }
                Push();
                if (!all.Values.Any(t => t.Active))
                {
                    Interlocked.Exchange(ref ticking, 0);
                    if (!all.Values.Any(t => t.Active) || Interlocked.Exchange(ref ticking, 1) == 1) return;
                }
            }
        });
    }

    static void Push() => Api.Send("transfers", Snapshot());

    static async Task Shell(Link link, string cmd, CancellationToken ct)
    {
        var r = await Adb.Shell(link.Serial, cmd, ct);
        if (r.Exit != 0) throw new Bad(r.Text.Length > 0 ? r.Text : "The phone refused.");
    }

    // "photo.jpg" taken: "photo (2).jpg", as Windows does.
    static async Task<string> UniqueRemote(Sync sync, string dir, string name, CancellationToken ct)
    {
        var baseName = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var path = dir.TrimEnd('/') + "/" + name;
        for (int i = 2; await sync.Stat(path, ct) != null; i++) path = $"{dir.TrimEnd('/')}/{baseName} ({i}){ext}";
        return path;
    }

    internal static string UniqueLocal(string dir, string name)
    {
        var baseName = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var path = Path.Combine(dir, name);
        for (int i = 2; File.Exists(path) || Directory.Exists(path); i++) path = Path.Combine(dir, $"{baseName} ({i}){ext}");
        return path;
    }

    // Android allows names Windows does not (a:b, trailing dots, CON): those letters become _.
    static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    internal static string Safe(string name)
    {
        var s = new string(name.Select(c => Array.IndexOf(Invalid, c) >= 0 ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (s.Length == 0) s = "_";
        var stem = s.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]))) s = "_" + s;
        return s;
    }

    public static string FileName(string remote) => remote.TrimEnd('/').Split('/').Last();

    static string Name(IList<string> paths) =>
        paths.Count == 1 ? FileName(paths[0].Replace('\\', '/')) : $"{FileName(paths[0].Replace('\\', '/'))} and {paths.Count - 1} more";

    static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
    { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".heif", ".bmp", ".mp4", ".mkv", ".mov", ".webm", ".3gp", ".avi", ".mp3", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wav" };
    static bool IsMedia(string p) => Media.Contains(Path.GetExtension(p));
}
