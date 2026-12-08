using System.IO;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

// The phone's storage: browse, make folders, rename, delete, and copy both ways (Transfers.cs).
static class FilesApi
{
    public const string Home = "/sdcard";

    public static void Register()
    {
        Api.On("files.list", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var path = Norm(a.Str("path"));
            using var sync = await Sync.Open(link.Serial);
            var st = await sync.Stat(path);
            if (st == null) throw new Bad("That folder is not on the phone.");
            if (!st.IsDir) throw new Bad("That is a file, not a folder.");
            var list = await sync.List(path == "/" ? "/" : path + "/");
            var items = new List<object>();
            foreach (var e in list)
            {
                bool dir = e.IsDir;
                long size = e.Size, mtime = e.MTime;
                // A link shows as what it points to; one that leads nowhere shows as a file.
                if (e.IsLink)
                {
                    var t = await sync.Stat(Join(path, e.Name));
                    if (t != null) { dir = t.IsDir; size = t.Size; mtime = t.MTime; }
                }
                items.Add(new { name = e.Name, dir, size = dir ? (long?)null : size, mtime, link = e.IsLink, denied = e.Error != 0 });
            }
            return new { path, items };
        });

        Api.On("files.mkdir", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var path = Norm(a.Str("path"));
            CheckName(FileNameOf(path));
            await Run(link, "mkdir -p " + Adb.Quote(path));
            return path;
        });

        Api.On("files.rename", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var from = Norm(a.Str("from"));
            var name = (a.Str("name") ?? "").Trim();
            CheckName(name);
            Guard(from);
            var to = Join(ParentOf(from), name);
            if (to == from) return to;
            using (var sync = await Sync.Open(link.Serial))
                if (await sync.Stat(to) != null && !string.Equals(to, from, StringComparison.OrdinalIgnoreCase))
                    throw new Bad($"There is already something called {name} there.");
            await Run(link, $"mv {Adb.Quote(from)} {Adb.Quote(to)}");
            return to;
        });

        Api.On("files.delete", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var paths = a.Arr("paths").Select(n => Norm(n?.GetValue<string>())).ToList();
            if (paths.Count == 0) throw new Bad("Nothing to delete.");
            foreach (var p in paths) Guard(p);
            foreach (var batch in paths.Chunk(50)) await Run(link, "rm -rf -- " + string.Join(' ', batch.Select(Adb.Quote)));
            return paths.Count;
        });

        // PC files and folders (picked, or dropped on the page) into a phone folder.
        Api.Sync("files.upload", a =>
        {
            var phone = a.Str("phone");
            var link = Devices.Pick(phone);
            var dir = Norm(a.Str("dir"));
            var locals = a.Arr("paths").Select(n => n?.GetValue<string>()).Where(p => !string.IsNullOrEmpty(p) && Path.IsPathFullyQualified(p)).ToList();
            if (locals.Count == 0) throw new Bad("Nothing to send.");
            return Transfers.Upload(phone, link, locals, dir).Id;
        });

        // Phone files and folders into the PC's received folder (Downloads\Lunyx unless changed).
        Api.Sync("files.download", a =>
        {
            var phone = a.Str("phone");
            var link = Devices.Pick(phone);
            var remotes = a.Arr("paths").Select(n => Norm(n?.GetValue<string>())).ToList();
            if (remotes.Count == 0) throw new Bad("Nothing to copy.");
            return Transfers.Download(phone, link, remotes, Paths.Received).Id;
        });

        // A phone file opened on the PC with its usual app (a copy kept in %LOCALAPPDATA%\Lunyx\open).
        Api.Sync("files.open", a =>
        {
            var phone = a.Str("phone");
            var link = Devices.Pick(phone);
            var remote = Norm(a.Str("path"));
            var dir = Path.Combine(Paths.Local, "open", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            CleanOpened();
            return Transfers.Download(phone, link, new[] { remote }, dir, open: true).Id;
        });

        Api.Sync("transfers.list", _ => Transfers.Snapshot());
        Api.Sync("transfers.cancel", a => { Transfers.Cancel(a.Str("id")); return true; });
        Api.Sync("transfers.clear", _ => { Transfers.Clear(); return true; });
    }

    static async Task Run(Link link, string cmd)
    {
        var r = await Adb.Shell(link.Serial, cmd);
        if (r.Exit != 0) throw new Bad(Friendly(r.Text));
    }

    static string Friendly(string s)
    {
        if (s.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) || s.Contains("Read-only", StringComparison.OrdinalIgnoreCase))
            return "The phone does not allow changes there.";
        return s.Length > 0 ? s : "The phone refused.";
    }

    // Phone paths: absolute, with / only, . and .. resolved. Empty means internal storage.
    public static string Norm(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return Home;
        p = p.Replace('\\', '/');
        if (!p.StartsWith('/')) throw new Bad("Not a phone path: " + p);
        var parts = new List<string>();
        foreach (var s in p.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (s == ".") continue;
            if (s == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(s);
        }
        return "/" + string.Join('/', parts);
    }

    static string Join(string dir, string name) => dir == "/" ? "/" + name : dir + "/" + name;
    static string ParentOf(string p) { int i = p.LastIndexOf('/'); return i <= 0 ? "/" : p[..i]; }
    static string FileNameOf(string p) => p[(p.LastIndexOf('/') + 1)..];

    static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            throw new Bad("That name cannot be used.");
        if (name.Length > 255) throw new Bad("That name is too long.");
    }

    // The storage roots themselves are never renamed or deleted, only what is inside them.
    static readonly HashSet<string> Roots = new(StringComparer.Ordinal)
    {
        "/", "/sdcard", "/storage", "/storage/emulated", "/storage/emulated/0", "/storage/self", "/storage/self/primary",
        "/mnt", "/mnt/sdcard", "/data", "/data/local", "/data/local/tmp", "/system", "/vendor", "/product",
    };

    static void Guard(string p)
    {
        if (Roots.Contains(p) || p.Count(c => c == '/') < 2) throw new Bad($"{p} is a main folder of the phone, so Lunyx leaves it alone.");
    }

    // Copies opened earlier are cleared after a day.
    static void CleanOpened()
    {
        try
        {
            var root = new DirectoryInfo(Path.Combine(Paths.Local, "open"));
            if (!root.Exists) return;
            foreach (var d in root.EnumerateDirectories().Where(d => d.CreationTime < DateTime.Now.AddDays(-1)))
                try { d.Delete(true); } catch { /* still open */ }
        }
        catch { /* not important */ }
    }
}
