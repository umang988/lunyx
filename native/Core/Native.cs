using System.Runtime.InteropServices;

namespace Lunyx.Core;

static class Native
{
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Collects garbage and returns the pages the process is not using to Windows. Called once
    // the window has been hidden to the tray, when nothing is being drawn.
    public static void Trim()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    // Dark title bar in the app's own colours (the caption colours need Windows 11).
    public static void DarkTitleBar(IntPtr hwnd)
    {
        int on = 1, caption = 0x00120c0a, border = 0x00382822, text = 0x00f3ece9;   // COLORREF is 0x00BBGGRR
        DwmSetWindowAttribute(hwnd, 20, ref on, 4);       // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(hwnd, 35, ref caption, 4);  // DWMWA_CAPTION_COLOR
        DwmSetWindowAttribute(hwnd, 34, ref border, 4);   // DWMWA_BORDER_COLOR
        DwmSetWindowAttribute(hwnd, 36, ref text, 4);     // DWMWA_TEXT_COLOR
    }
}
