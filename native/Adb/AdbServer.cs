using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Lunyx.Core;

namespace Lunyx.Android;

// The adb server: the background process that owns the USB and Wi-Fi links to phones. Lunyx uses the one
// already running if there is one (from Android Studio, scrcpy or a terminal); otherwise it starts the adb
// it carries, unpacked once to %LOCALAPPDATA%\Lunyx\adb\<hash>. The server keeps running after Lunyx
// quits, as it does for every other adb user.
static class AdbServer
{
    public const int Port = 5037;
    static readonly SemaphoreSlim gate = new(1, 1);
    static readonly Assembly Me = typeof(AdbServer).Assembly;

    public static string Version { get; private set; }

    public static async Task<bool> Running()
    {
        try
        {
            using var t = new CancellationTokenSource(3000);
            Version = await Adb.Query("host:version", t.Token);
            return true;
        }
        catch { return false; }
    }

    public static async Task Ensure()
    {
        if (await Running()) return;
        await gate.WaitAsync();
        try
        {
            if (await Running()) return;
            var exe = Locate() ?? throw new AdbException("adb was not found. Lunyx needs it to reach the phone.");
            Log.Write("starting adb server: " + exe);
            // Not redirected: the server it forks inherits the handles and would keep a pipe open forever.
            using var p = Process.Start(new ProcessStartInfo(exe, "start-server")
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe),
            });
            using var t = new CancellationTokenSource(20000);
            try { await p.WaitForExitAsync(t.Token); } catch (OperationCanceledException) { /* checked below */ }
            for (int i = 0; i < 20 && !await Running(); i++) await Task.Delay(250);
            if (!await Running()) throw new AdbException("adb could not be started.");
        }
        finally { gate.Release(); }
    }

    // The adb this exe carries, unpacked next to its two DLLs; else one on PATH or in the Android SDK.
    static string Locate()
    {
        try
        {
            using var s = Me.GetManifestResourceStream("adb/adb.exe");
            if (s != null)
            {
                var hash = Convert.ToHexString(SHA256.HashData(s))[..12].ToLowerInvariant();
                var dir = Path.Combine(Paths.Local, "adb", hash);
                var exe = Path.Combine(dir, "adb.exe");
                if (!File.Exists(exe))
                {
                    var tmp = dir + ".tmp";
                    if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                    Directory.CreateDirectory(tmp);
                    foreach (var name in new[] { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "NOTICE.txt" })
                    {
                        using var r = Me.GetManifestResourceStream("adb/" + name);
                        if (r == null) continue;
                        using var f = File.Create(Path.Combine(tmp, name));
                        r.CopyTo(f);
                    }
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.Move(tmp, dir);
                }
                return exe;
            }
        }
        catch (Exception e) { Log.Write("could not unpack adb: " + e.Message); }

        var candidates = new List<string>();
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(d.Trim('"'), "adb.exe"));
        foreach (var v in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            if (Environment.GetEnvironmentVariable(v) is string sdk) candidates.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }
}
