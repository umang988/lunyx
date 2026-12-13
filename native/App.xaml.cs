using System.Windows;
using System.Windows.Controls;
using Lunyx.Core;

namespace Lunyx;

// Start-up: one copy per user session, settings, the tray icon, and the watch on connected phones.
// Command line:
//   --hidden          launched at sign-in: stay in the tray if the user asked for that
//   --send <paths>    from Explorer's Send to menu: the files go to the phone (Core/SendTo.cs), handed to the
//                     copy already running if there is one
//   --profile <dir>   keep settings and data in <dir> instead of %APPDATA%\Lunyx (tests). A copy with a profile
//                     is single for that profile only, so it runs next to the user's own
//   --shots <dir>     render pages to PNG files in <dir> off-screen, then exit (see Shots.cs)
//   --devtools        allow the page's developer tools (F12 is off otherwise)
//   --updated <pid>   started by an update (Core/Updates.cs): wait for the old copy, process <pid>, to quit
//   --update-feed <url>  ask this address for the newest release instead of GitHub (tests; loopback only)
public partial class App : Application
{
    internal static Tray Tray { get; private set; }
    public static bool Quitting { get; private set; }
    internal static Options Options { get; private set; } = new(Array.Empty<string>());
    // <Version> in Lunyx.csproj: the one number that releases are compared by.
    public static string Version => Updates.CurrentText;

    const string MutexName = @"Local\Lunyx";
    const string ShowName = @"Local\Lunyx.Show";
    static Mutex single;
    static EventWaitHandle showSignal;
    static RegisteredWaitHandle showWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = Options = new Options(e.Args);
        // The window's own drawing is next to nothing (the page has its own engine), so WPF draws on the
        // CPU and does not load the graphics drivers into this process.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        // After an update the old copy is still closing: it holds the single-instance lock until it has gone.
        if (args.UpdatedFrom > 0)
            try { using var old = System.Diagnostics.Process.GetProcessById(args.UpdatedFrom); old.WaitForExit(30000); }
            catch { /* already gone */ }
        if (args.Shots == null && !TakeSingleInstance(args)) { Shutdown(); return; }
        Paths.Init(args.Profile);
        Settings.Load();

        var main = new MainWindow();
        MainWindow = main;
        // The page's calls, and what runs without the page: the phone list's notices, camera backups.
        Api.Api.Init();
        // Phones come and go on their own: the list is kept current from adb's own notices.
        Android.Devices.Start();
        if (args.Shots != null) { _ = Shots.Run(main, args); return; }

        SendTo.Listen(args.Profile);
        if (args.Profile == null) SendTo.Apply(Settings.SendTo);
        BatteryAlerts.Start();
        Updates.Start(args.UpdatedFrom > 0);
        Tray = new Tray("Lunyx") { OnOpen = ShowMain, MakeMenu = TrayMenu };
        if (!(Settings.StartMinimized && args.Hidden) && args.Send == null) main.Show();
        if (args.Send != null) _ = SendTo.Handle(args.Send);
    }

    // A Windows notification from the tray icon (battery, backups, Send to). Clicking it opens Lunyx.
    public static void Notify(string title, string text)
    {
        Log.Write($"notice: {title} | {text}");
        static string cut(string s, int n) => s == null ? "" : s.Length <= n ? s : s[..(n - 1)] + "…";
        Current?.Dispatcher.BeginInvoke(() => Tray?.Notify(cut(title, 63), cut(text, 255)));
    }

    static bool TakeSingleInstance(Options args)
    {
        // A test profile has its own lock, pipe and show signal, apart from the user's copy.
        var suffix = args.Profile == null ? "" : "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(args.Profile).ToLowerInvariant())))[..8];
        try
        {
            single = new Mutex(true, MutexName + suffix, out bool created);
            if (!created)
            {
                single.Dispose(); single = null;
                if (args.Send != null) SendTo.Forward(args.Profile, args.Send);
                else try { if (EventWaitHandle.TryOpenExisting(ShowName + suffix, out var ev)) using (ev) ev.Set(); } catch { /* the other copy is elevated */ }
                return false;
            }
        }
        catch (UnauthorizedAccessException) { return false; }
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName + suffix);
        showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => Current.Dispatcher.BeginInvoke(new Action(ShowMain)), null, -1, false);
        return true;
    }

    public static void ShowMain()
    {
        var w = (MainWindow)Current.MainWindow;
        if (w == null) return;
        if (!w.IsVisible) w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    public static void Quit()
    {
        Quitting = true;
        try { AppWindow.CloseAll(); } catch { /* closing */ }
        try { Mirror.Mirrors.StopAll(); } catch { /* closing */ }
        try { Api.Transfers.CancelAll(); } catch { /* closing */ }
        Tray?.Dispose(); Tray = null;
        Current.Shutdown();
    }

    static ContextMenu TrayMenu()
    {
        var m = new ContextMenu();
        m.Items.Add(MenuItem("Open Lunyx", ShowMain));
        m.Items.Add(new Separator());
        var phones = Android.Devices.Phones;
        if (phones.Count == 0) m.Items.Add(new MenuItem { Header = "No phone connected", IsEnabled = false });
        string copied = null;
        try { if (Clipboard.ContainsText() && Api.ControlsApi.IsUrl(Clipboard.GetText())) copied = Api.ControlsApi.Url(Clipboard.GetText()); } catch { /* clipboard busy */ }
        foreach (var p in phones)
        {
            // Each phone that is ready has its own few things to do from here, without opening the window.
            var item = new MenuItem { Header = $"{p.Name}  ·  {p.Via}", IsEnabled = p.Best != null };
            if (p.Best != null)
            {
                var link = p.Best;
                item.Items.Add(MenuItem("Ring it (find my phone)", () => Run(() => Api.ControlsApi.Ring(link), null)));
                item.Items.Add(MenuItem("Stop ringing", () => Run(() => Api.ControlsApi.StopRinging(link), null)));
                if (copied != null)
                    item.Items.Add(MenuItem("Open the copied link on it", () => Run(() => Api.ControlsApi.OpenUrl(link, copied), null)));
            }
            m.Items.Add(item);
        }
        m.Items.Add(new Separator());
        m.Items.Add(MenuItem("Quit", Quit));
        return m;
    }

    // A tray action: its error, if any, as a notification.
    static void Run(Func<Task> fn, string done) => _ = Task.Run(async () =>
    {
        try { await fn(); if (done != null) Notify(done, ""); }
        catch (Exception e) { Notify("That did not work", e.Message); }
    });

    static MenuItem MenuItem(string header, Action click)
    {
        var i = new MenuItem { Header = header };
        i.Click += (_, _) => click();
        return i;
    }
}

sealed class Options
{
    public bool Hidden, DevTools;
    public string Profile, Shots, Eval, UpdateFeed;
    public string[] Pages, Send;
    public int Wait = 3000, Width, UpdatedFrom;

    // Off-screen, the page engine would stop drawing a window it thinks nobody can see.
    public string WebArgs => Shots != null ? "--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --autoplay-policy=no-user-gesture-required" : "--autoplay-policy=no-user-gesture-required";

    public Options(string[] a)
    {
        for (int i = 0; i < a.Length; i++)
        {
            string next() => i + 1 < a.Length ? a[++i] : null;
            switch (a[i])
            {
                case "--hidden": Hidden = true; break;
                case "--devtools": DevTools = true; break;
                case "--eval": Eval = next(); if (Eval?.StartsWith("@") == true) Eval = System.IO.File.ReadAllText(Eval[1..]); break;
                case "--profile": Profile = next(); break;
                case "--shots": Shots = next(); break;
                case "--pages": Pages = next()?.Split(',', StringSplitOptions.RemoveEmptyEntries); break;
                case "--wait": int.TryParse(next(), out Wait); break;
                case "--width": int.TryParse(next(), out Width); break;
                case "--updated": int.TryParse(next(), out UpdatedFrom); break;
                case "--update-feed":
                    var feed = next();
                    UpdateFeed = Uri.TryCreate(feed, UriKind.Absolute, out var u) && u.IsLoopback ? feed : null;
                    break;
                // Explorer puts the files after the shortcut's own --send: everything that follows.
                case "--send": Send = a[(i + 1)..]; i = a.Length; break;
            }
        }
    }
}
