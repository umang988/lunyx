using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Lunyx.Android;
using Lunyx.Core;
using Lunyx.Web;

namespace Lunyx;

// One of the phone's apps in its own window on this PC. scrcpy's server makes a second, virtual screen on the
// phone (new_display) and starts the app on it (start_app), so the app runs beside whatever the phone itself
// shows, even with the phone's screen off. The window shows window.html (renderer/window.js), which streams
// that screen as the Mirror page does. Closing the window ends the virtual screen and the app on it.
// At most one window per app and phone: opening it again brings that one forward.
sealed class AppWindow : Window
{
    static readonly Dictionary<string, AppWindow> open = new();   // by phone id + package, on the UI thread
    static int seq;

    public readonly string Id = "w" + Interlocked.Increment(ref seq);
    readonly string key, phoneId, pkg;
    readonly Host host;
    bool fitted, wide;

    public static AppWindow Find(string id) => id == null ? null : open.Values.FirstOrDefault(w => w.Id == id);

    public static void Open(Phone ph, string pkg, string name)
    {
        var key = ph.Id + "|" + pkg;
        if (open.TryGetValue(key, out var w))
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
            return;
        }
        w = new AppWindow(ph, pkg, name, key);
        open[key] = w;
        w.Show();
    }

    public static void CloseAll() { foreach (var w in open.Values.ToList()) w.Close(); }

    AppWindow(Phone ph, string pkg, string name, string key)
    {
        this.key = key;
        phoneId = ph.Id;
        this.pkg = pkg;
        Title = $"{name} · {ph.Name}";
        Width = 430; Height = 860; MinWidth = 240; MinHeight = 260;
        var bg = new SolidColorBrush(Color.FromRgb(10, 12, 18));
        Background = bg;
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new Grid { Background = bg };
        var note = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8a, 0x93, 0xa8)),
        };
        root.Children.Add(note);
        Content = root;
        var page = $"window.html?phone={Uri.EscapeDataString(ph.Id)}&app={Uri.EscapeDataString(pkg)}&name={Uri.EscapeDataString(name)}";
        host = new Host(root, note, page) { WindowId = Id };
        Loaded += (_, _) => _ = host.Show();
        Closed += (_, _) =>
        {
            open.Remove(this.key);
            host.Release();
            Mirror.Mirrors.StopApp(phoneId, this.pkg);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Native.DarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    // The app's screen is w × h: the window takes its shape, the first time and whenever it turns.
    public void Fit(int w, int h)
    {
        bool nowWide = w > h;
        if (fitted && nowWide == wide) return;
        fitted = true;
        wide = nowWide;
        const double bar = 44;   // the page's row of buttons under the screen
        if (Content is not FrameworkElement content || content.ActualWidth <= 0) return;
        double chromeW = ActualWidth - content.ActualWidth, chromeH = ActualHeight - content.ActualHeight;
        var area = SystemParameters.WorkArea;
        double vw, vh;
        if (!wide)
        {
            vh = Math.Min(Math.Max(content.ActualHeight, content.ActualWidth) - bar, area.Height * 0.9 - chromeH - bar);
            vw = vh * w / h;
        }
        else
        {
            vw = Math.Min(Math.Max(content.ActualWidth, content.ActualHeight), area.Width * 0.75 - chromeW);
            vh = vw * h / w;
            if (vh + bar + chromeH > area.Height * 0.9) { vh = area.Height * 0.9 - bar - chromeH; vw = vh * w / h; }
        }
        Width = Math.Round(vw + chromeW);
        Height = Math.Round(vh + bar + chromeH);
        // Kept on the screen it is on.
        if (Left + Width > area.Right) Left = Math.Max(area.Left, area.Right - Width);
        if (Top + Height > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
    }
}
