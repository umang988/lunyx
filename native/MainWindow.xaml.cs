using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Lunyx.Core;
using Lunyx.Web;

namespace Lunyx;

// The window: the app's page fills it (Web/Host.cs). Closing it hides it to the tray when the user
// keeps that setting on. Hidden for a minute, the page engine is closed to give its memory back;
// transfers keep running in the app meanwhile, and a mirror stops with its page.
public partial class MainWindow : Window
{
    internal Host Host { get; }
    readonly DispatcherTimer release = new() { Interval = TimeSpan.FromSeconds(60) };

    public MainWindow()
    {
        InitializeComponent();
        Host = new Host(Root, Note);
        release.Tick += (_, _) =>
        {
            release.Stop();
            Host.Release();
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(Native.Trim));
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { release.Stop(); _ = Host.Show(); }
            else if (!App.Quitting && App.Options.Shots == null) release.Start();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Native.DarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.Quitting && Settings.CloseToTray && App.Options.Shots == null) { e.Cancel = true; Hide(); return; }
        base.OnClosing(e);
        if (!App.Quitting) App.Quit();
    }
}
