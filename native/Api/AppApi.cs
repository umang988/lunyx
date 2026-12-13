using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using Lunyx.Core;

namespace Lunyx.Api;

static class AppApi
{
    public static void Register()
    {
        // Everything the page needs on start: the version, settings, the stream server's port and key.
        Api.Sync("app.info", _ => new
        {
            version = App.Version,
            settings = Settings.All,
            autostart = Autostart.On,
            port = Web.Streams.Port,
            key = Web.Streams.Key,
            received = Paths.Received,
            shots = Shots,
            recordings = Recordings,
            backup = BackupApi.Root,
            adb = Android.AdbServer.Version,
            update = Updates.State(),
            updated = Updates.TakeUpdated(),
        });

        // New versions from GitHub (Core/Updates.cs). Progress comes to the page as "update" notices.
        Api.Sync("update.state", _ => Updates.State());
        Api.On("update.check", _ => Updates.Check());
        Api.Sync("update.install", _ => Updates.Install());
        Api.Sync("update.cancel", _ => { Updates.Cancel(); return true; });
        Api.Sync("update.page", _ => { Updates.OpenPage(); return true; });

        Api.Sync("app.settings", a =>
        {
            var patch = a["patch"] as JsonObject;
            var s = Settings.Save(patch);
            // The Send to shortcut follows its switch; a test copy leaves the user's alone.
            if (patch?.ContainsKey("sendTo") == true && App.Options.Profile == null) SendTo.Apply(Settings.SendTo);
            return s;
        });

        // Sizes an app's own window to its screen (AppWindow.cs); the page asks once it knows the size.
        Api.Sync("window.fit", a =>
        {
            var id = a.Str("_window");
            int w = a.Int("w", 1, 10000, "No size."), h = a.Int("h", 1, 10000, "No size.");
            Application.Current.Dispatcher.Invoke(() => AppWindow.Find(id)?.Fit(w, h));
            return true;
        });

        // Opens one of the phone's apps in its own window on this PC (AppWindow.cs).
        Api.Sync("apps.window", a =>
        {
            var phone = a.Str("phone");
            var ph = Android.Devices.Find(phone);
            Android.Devices.Pick(phone);
            var pkg = AppsApi.Package(a.Str("package"));
            var name = (a.Str("name") ?? pkg).Trim();
            Application.Current.Dispatcher.Invoke(() => AppWindow.Open(ph, pkg, name.Length > 0 ? name : pkg));
            return true;
        });

        Api.Sync("app.autostart", a => { Autostart.Set(a.Truthy("on")); return Autostart.On; });

        // Files and folders from the PC, picked in Windows' own dialog (the page cannot see paths itself).
        Api.On("app.pick", a => OnUi(() =>
        {
            var owner = Application.Current.MainWindow;
            if (a.Str("kind") == "folder" || a.Str("kind") == "folders")
            {
                var d = new Microsoft.Win32.OpenFolderDialog { Multiselect = a.Str("kind") == "folders", Title = a.Str("title") ?? "Choose a folder" };
                return d.ShowDialog(owner) == true ? d.FolderNames : Array.Empty<string>();
            }
            var f = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = a.Str("title") ?? "Choose files", Filter = a.Str("filter") ?? "All files|*.*" };
            return f.ShowDialog(owner) == true ? f.FileNames : Array.Empty<string>();
        }));

        // Opens a file Lunyx received (or a folder it saved into) with its usual app.
        Api.Sync("app.open", a =>
        {
            var p = Allowed(a.Str("path"));
            Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
            return true;
        });

        // Shows a received file selected in File Explorer.
        Api.Sync("app.reveal", a =>
        {
            var p = Allowed(a.Str("path"));
            Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(p) ? $"/select,\"{p}\"" : $"\"{p}\"") { UseShellExecute = false });
            return true;
        });
    }

    // Only what Lunyx itself wrote can be opened from the page: received files, screenshots, opened copies.
    static string Allowed(string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) throw new Bad("No file to open.");
        var full = Path.GetFullPath(path);
        var roots = new[] { Paths.Received, Shots, Recordings, BackupApi.Root, Path.Combine(Paths.Local, "open") };
        if (!roots.Any(r => full.Equals(r, StringComparison.OrdinalIgnoreCase) || full.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new Bad("Lunyx only opens files it received.");
        if (!File.Exists(full) && !Directory.Exists(full)) throw new Bad("That file is no longer there.");
        return full;
    }

    // Screenshots of the phone: Pictures\Lunyx.
    public static string Shots
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Lunyx");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    // Recordings of the mirror: Videos\Lunyx.
    public static string Recordings
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Lunyx");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    static Task<object> OnUi(Func<object> fn) => Application.Current.Dispatcher.InvokeAsync(fn).Task;
}
