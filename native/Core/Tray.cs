using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace Lunyx.Core;

// The notification-area icon, through Shell_NotifyIcon directly. Windows Forms' NotifyIcon would do
// the same but loads Windows Forms and GDI+ into the process for it. The menu is a WPF ContextMenu
// so it wears the app's own look. Notify() shows a Windows notification from the icon.
sealed class Tray : IDisposable
{
    public Action OnOpen;
    public Func<ContextMenu> MakeMenu;

    const int WM_TRAY = 0x8000 + 1, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, NIN_BALLOONUSERCLICK = 0x0405;
    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10, NIIF_INFO = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID, uFlags, uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(int msg, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadImage(IntPtr inst, IntPtr name, int type, int cx, int cy, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, int count);

    readonly HwndSource src;
    readonly uint taskbarCreated;
    readonly string tip;
    readonly IntPtr icon;

    public Tray(string tip)
    {
        this.tip = tip;
        // A hidden top-level window, not a message-only one: only top-level windows hear
        // "TaskbarCreated", which says Explorer restarted and the icon must be added again.
        src = new HwndSource(new HwndSourceParameters("LunyxTray") { WindowStyle = 0, Width = 0, Height = 0 });
        src.AddHook(Hook);
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        icon = LoadIcon();
        Add();
    }

    // The exe's own icon at the small-icon size for this screen.
    static IntPtr LoadIcon()
    {
        int size = GetSystemMetrics(49);   // SM_CXSMICON
        var h = LoadImage(GetModuleHandle(null), (IntPtr)32512, 1, size, size, 0);
        if (h != IntPtr.Zero) return h;
        var small = new IntPtr[1];
        ExtractIconEx(Paths.Exe, 0, null, small, 1);
        return small[0];
    }

    NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = src.Handle, uID = 1, uFlags = flags,
        uCallbackMessage = WM_TRAY, hIcon = icon, szTip = tip, szInfo = "", szInfoTitle = "",
    };

    void Add()
    {
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        Shell_NotifyIcon(NIM_ADD, ref d);
    }

    public void Notify(string title, string text)
    {
        var d = Data(NIF_INFO);
        d.szInfoTitle = title;
        d.szInfo = text;
        d.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            int ev = (int)((long)l & 0xffff);
            if (ev == WM_LBUTTONUP || ev == NIN_BALLOONUSERCLICK) OnOpen?.Invoke();
            else if (ev == WM_RBUTTONUP) ShowMenu();
            handled = true;
        }
        else if (msg == (int)taskbarCreated) Add();
        return IntPtr.Zero;
    }

    void ShowMenu()
    {
        var menu = MakeMenu?.Invoke();
        if (menu == null) return;
        GetCursorPos(out var p);
        var at = src.CompositionTarget.TransformFromDevice.Transform(new Point(p.X, p.Y));
        menu.Placement = PlacementMode.AbsolutePoint;
        menu.HorizontalOffset = at.X;
        menu.VerticalOffset = at.Y;
        // The menu closes on a click elsewhere only if this app is in front.
        SetForegroundWindow(src.Handle);
        menu.IsOpen = true;
    }

    public void Dispose()
    {
        var d = Data(0);
        Shell_NotifyIcon(NIM_DELETE, ref d);
        if (icon != IntPtr.Zero) DestroyIcon(icon);
        src.Dispose();
    }
}
