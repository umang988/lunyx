using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using Lunyx.Android;

namespace Lunyx.Core;

// "Send to › Lunyx" in File Explorer's right-click menu: a shortcut in the user's SendTo folder that starts
// Lunyx.exe --send <the files>. When Lunyx is running already, that second copy hands the files to it on a
// named pipe and exits. The files go to the phone in use: an APK is installed, anything else (folders too)
// is copied to its Download folder. Windows notifications say how it went, so the window can stay closed.
static class SendTo
{
    public const string Folder = "/sdcard/Download";
    static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "Lunyx.lnk");

    public static bool On => File.Exists(Shortcut);

    // Settings "sendTo": the shortcut is made (or pointed at this exe again) at start, or removed.
    public static void Apply(bool on)
    {
        try
        {
            if (!on) { if (File.Exists(Shortcut)) File.Delete(Shortcut); return; }
            if (File.Exists(Shortcut) && Target() == Paths.Exe) return;
            Make();
        }
        catch (Exception e) { Log.Write("send to shortcut: " + e.Message); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr fd, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int cch, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    static void Make()
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(Paths.Exe);
            link.SetArguments("--send");
            link.SetDescription("Send to your phone with Lunyx: apps are installed, other files go to its Download folder");
            link.SetIconLocation(Paths.Exe, 0);
            link.SetWorkingDirectory(Path.GetDirectoryName(Paths.Exe));
            ((IPersistFile)link).Save(Shortcut, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    static string Target()
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(Shortcut, 0);
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            return sb.ToString();
        }
        catch { return null; }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    // ---------------------------------------------------------------- one running copy, several senders

    // One pipe per user and Windows session (and per test profile), reachable only by this user.
    static string Pipe(string profile) =>
        $"Lunyx-{Environment.UserName}-{System.Diagnostics.Process.GetCurrentProcess().SessionId}" +
        (profile == null ? "" : "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(profile).ToLowerInvariant())))[..8]);

    // In the copy Explorer started: hand the files to the running one. False when none answers.
    public static bool Forward(string profile, string[] paths)
    {
        try
        {
            using var c = new NamedPipeClientStream(".", Pipe(profile), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            c.Connect(3000);
            var b = JsonSerializer.SerializeToUtf8Bytes(new { send = paths });
            c.Write(b);
            c.Flush();
            return true;
        }
        catch (Exception e) { Log.Write("send to: no running copy answered: " + e.Message); return false; }
    }

    // In the running copy: wait for other copies' files.
    public static void Listen(string profile) => _ = Task.Run(async () =>
    {
        var name = Pipe(profile);
        while (!App.Quitting)
        {
            try
            {
                using var s = new NamedPipeServerStream(name, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await s.WaitForConnectionAsync();
                using var ms = new MemoryStream();
                using (var t = new CancellationTokenSource(5000)) await s.CopyToAsync(ms, t.Token);
                var doc = JsonDocument.Parse(ms.ToArray());
                var paths = doc.RootElement.GetProperty("send").EnumerateArray().Select(e => e.GetString()).Where(p => p != null).ToArray();
                _ = Handle(paths);
            }
            catch (Exception e) { Log.Write("send to pipe: " + e.Message); await Task.Delay(500); }
        }
    });

    // ---------------------------------------------------------------- the files themselves

    public static async Task Handle(IList<string> paths)
    {
        var list = paths.Where(p => !string.IsNullOrEmpty(p) && Path.IsPathFullyQualified(p) && (File.Exists(p) || Directory.Exists(p))).Distinct().ToList();
        if (list.Count == 0) return;
        // Lunyx may have just started for this: give the phone list a few seconds to fill.
        Phone ph = null;
        for (int i = 0; i < 40 && (ph = Phone()) == null; i++) await Task.Delay(250);
        if (ph == null) { App.Notify("No phone is connected", "Connect your phone, then send the files again."); return; }
        var link = ph.Best;
        var apks = list.Where(p => File.Exists(p) && p.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)).ToList();
        var rest = list.Except(apks).ToList();
        if (rest.Count > 0)
        {
            var t = Api.Transfers.Upload(ph.Id, link, rest, Folder);
            t.OnEnd = x =>
            {
                if (x.State == "done") App.Notify($"Sent to {ph.Name}", $"{x.Title} is in the phone's Download folder.");
                else if (x.State == "failed") App.Notify($"Could not send {x.Title}", x.Error);
            };
            // Something big: say it has started, so the click did not seem to do nothing.
            _ = Task.Delay(2500).ContinueWith(_ => { if (t.Active) App.Notify($"Sending to {ph.Name}…", t.Title); });
        }
        if (apks.Count > 0)
        {
            if (apks.Count == 1) App.Notify($"Installing {Path.GetFileName(apks[0])}…", $"On {ph.Name}");
            try
            {
                var done = await Api.AppsApi.Install(link, apks);
                App.Notify($"Installed on {ph.Name}", string.Join(", ", done));
            }
            catch (Exception e) { App.Notify("Could not install the app", e.Message); }
        }
    }

    // The phone picked in Lunyx, else the first one ready.
    public static Phone Phone()
    {
        var id = Settings.Str("phone");
        var ph = Devices.Phones.FirstOrDefault(p => p.Id == id && p.Best != null) ?? Devices.Phones.FirstOrDefault(p => p.Best != null);
        return ph;
    }
}
