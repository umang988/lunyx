using System.Collections.Concurrent;
using System.IO;
using System.Text.Json.Nodes;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

// Camera backup: the photos and videos in the phone's Camera folder (DCIM/Camera) that are not on the PC yet
// are copied to Pictures\Lunyx Backup\<phone name> (or the folder chosen in Settings). With "on", it runs by
// itself each time the phone connects. What was copied is remembered in backup\<phone id>.txt (one line per
// file: its name and size), so a file deleted on the PC later is not copied again. A file already in the
// folder with the same name and size counts as copied.
//   settings "backup": { on: false, dir: "", videos: true, wifi: true }
static class BackupApi
{
    const string Camera = "/sdcard/DCIM/Camera";
    static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".mov", ".webm", ".3gp", ".avi", ".m4v" };
    static readonly ConcurrentDictionary<string, Transfer> running = new();   // by phone id
    static readonly ConcurrentDictionary<string, DateTime> lastRun = new();
    static HashSet<string> ready = new();
    static readonly object gate = new();

    public static void Register()
    {
        Devices.Changed += OnPhones;

        // What a backup would copy now: { dir, auto, count, bytes, done (files already copied), running, last }
        Api.On("backup.status", async a =>
        {
            var ph = Phone(a.Str("phone"));
            var plan = await Plan(ph, ph.Best);
            return new
            {
                dir = Dir(ph), count = plan.todo.Count, bytes = plan.todo.Sum(j => j.Size), done = plan.done,
                running = running.TryGetValue(ph.Id, out var t) && t.Active,
                last = lastRun.TryGetValue(ph.Id, out var at) ? at.ToString("o") : null,
            };
        });

        Api.On("backup.run", async a => (object)(await Run(Phone(a.Str("phone")), true))?.Id);

        // Counts everything in the Camera folder now as copied, so only photos taken from now on are.
        Api.On("backup.skip", async a =>
        {
            var ph = Phone(a.Str("phone"));
            var plan = await Plan(ph, ph.Best);
            lock (gate) File.AppendAllLines(ListFile(ph), plan.todo.Select(j => Key(Transfers.FileName(j.Remote), j.Size)));
            return plan.todo.Count;
        });
    }

    static Phone Phone(string id)
    {
        Devices.Pick(id);   // the message when it is not there
        return Devices.Find(id);
    }

    public static (bool on, string dir, bool videos, bool wifi) Read()
    {
        var b = Settings.Get("backup") as JsonObject;
        bool flag(string k, bool def) { try { return b?[k]?.GetValue<bool>() ?? def; } catch { return def; } }
        string dir; try { dir = b?["dir"]?.GetValue<string>() ?? ""; } catch { dir = ""; }
        return (flag("on", false), dir, flag("videos", true), flag("wifi", true));
    }

    // Pictures\Lunyx Backup, or the folder chosen, with a folder per phone in it.
    public static string Root
    {
        get
        {
            var d = Read().dir;
            return !string.IsNullOrWhiteSpace(d) && Path.IsPathFullyQualified(d) ? d
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Lunyx Backup");
        }
    }

    static string Dir(Phone ph) => Path.Combine(Root, Transfers.Safe(ph.Name ?? ph.Id));
    static string ListFile(Phone ph)
    {
        var d = Path.Combine(Paths.Data, "backup");
        Directory.CreateDirectory(d);
        return Path.Combine(d, Transfers.Safe(ph.Id) + ".txt");
    }
    static string Key(string name, long size) => name + "\t" + size;

    // A phone that was not ready before is now: back it up in a moment, if that is on.
    static void OnPhones()
    {
        HashSet<string> now;
        List<Phone> fresh;
        lock (gate)
        {
            var phones = Devices.Phones.Where(p => p.Best != null).ToList();
            now = phones.Select(p => p.Id).ToHashSet();
            fresh = phones.Where(p => !ready.Contains(p.Id)).ToList();
            ready = now;
        }
        foreach (var p in fresh)
            _ = Task.Run(async () =>
            {
                await Task.Delay(8000);   // let the phone settle (a Wi-Fi link often follows the cable)
                var s = Read();
                var ph = Devices.Find(p.Id);
                if (!s.on || ph?.Best == null || (ph.Best.Wifi && !s.wifi)) return;
                try { await Run(ph, false); }
                catch (Exception e) { Log.Write($"backup of {ph.Name}: {e.Message}"); }
            });
    }

    // Starts a backup of one phone; null when there is nothing new (or one is running already).
    static async Task<Transfer> Run(Phone ph, bool asked)
    {
        if (running.TryGetValue(ph.Id, out var cur) && cur.Active) return asked ? cur : null;
        var link = ph.Best ?? throw new Bad($"{ph.Name} is not connected.");
        var (todo, _) = await Plan(ph, link);
        lastRun[ph.Id] = DateTime.Now;
        if (todo.Count == 0)
        {
            if (asked) throw new Bad("Nothing new: every photo and video in the Camera folder is on this PC already.");
            return null;
        }
        var dir = Dir(ph);
        var list = ListFile(ph);
        var t = Transfers.Backup(ph.Id, link, $"Camera backup · {todo.Count} new", todo, dir, j =>
        {
            lock (gate) File.AppendAllLines(list, new[] { Key(Transfers.FileName(j.Remote), j.Size) });
        });
        running[ph.Id] = t;
        t.OnEnd = x =>
        {
            int n = x.FilesDone;
            if (x.State == "done") App.Notify($"Backed up {n} new {(n == 1 ? "photo or video" : "photos and videos")}", $"From {ph.Name}, into {dir}");
            else if (x.State == "failed") App.Notify($"The camera backup of {ph.Name} stopped", (n > 0 ? $"{n} copied before it stopped. " : "") + x.Error);
        };
        return t;
    }

    // The Camera folder against what was copied before: what to copy now, and how many are done.
    static async Task<(List<PullJob> todo, int done)> Plan(Phone ph, Link link)
    {
        if (link == null) throw new Bad($"{ph.Name} is not connected.");
        var (_, _, videos, _) = Read();
        List<RemoteEntry> items;
        using (var sync = await Sync.Open(link.Serial))
        {
            if (await sync.Stat(Camera) is not { IsDir: true }) return (new(), 0);
            items = await sync.List(Camera + "/");
        }
        HashSet<string> copied;
        lock (gate) copied = File.Exists(ListFile(ph)) ? File.ReadLines(ListFile(ph)).ToHashSet(StringComparer.Ordinal) : new();
        var dir = Dir(ph);
        var todo = new List<PullJob>();
        var found = new List<string>();
        int done = 0;
        // Names starting with a dot are files the phone is still writing, or has put in its bin.
        foreach (var e in items.Where(e => e.IsFile && e.Error == 0 && !e.Name.StartsWith('.')).OrderBy(e => e.MTime))
        {
            if (!videos && Videos.Contains(Path.GetExtension(e.Name))) continue;
            var key = Key(e.Name, e.Size);
            if (copied.Contains(key)) { done++; continue; }
            var local = Path.Combine(dir, Transfers.Safe(e.Name));
            if (File.Exists(local))
            {
                if (new FileInfo(local).Length == e.Size) { found.Add(key); done++; continue; }
                local = Transfers.UniqueLocal(dir, Transfers.Safe(e.Name));
            }
            todo.Add(new PullJob(Camera + "/" + e.Name, local, e.Size, e.MTime));
        }
        if (found.Count > 0) lock (gate) File.AppendAllLines(ListFile(ph), found);
        return (todo, done);
    }
}
