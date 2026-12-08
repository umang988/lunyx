using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Lunyx.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Lunyx.Web;

// Shows the app's page (renderer/index.html, built into the exe) in the window, and carries its
// window.lh calls to Api; the mirror's streams go by Web/Streams.cs instead. The page engine is WebView2,
// which Windows already has. It runs only while the window is in use: once the window has been hidden to
// the tray for a while it is closed (MainWindow), which gives its memory back; opening it starts it again.
sealed class Host
{
    public const string Origin = "https://lunyx.local/";
    static CoreWebView2Environment env;
    static readonly Assembly Me = typeof(Host).Assembly;

    readonly Grid root;
    readonly TextBlock note;
    readonly string page;
    WebView2 view;
    Task starting;
    TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // page: the file the window shows (index.html, or window.html for an app's own window).
    public Host(Grid root, TextBlock note, string page = "index.html") { this.root = root; this.note = note; this.page = page; }

    // Set for an app's own window (AppWindow.cs): its calls carry it as args._window, so the app knows which.
    public string WindowId;

    public CoreWebView2 Core => view?.CoreWebView2;
    public bool Running => view != null;
    // Completes when the page has loaded (or could not be shown).
    public Task<bool> Ready => ready.Task;

    public Task Show() => starting ??= Start();

    async Task Start()
    {
        try
        {
            Streams.Start();
            env ??= await CoreWebView2Environment.CreateAsync(null, Paths.Web, new CoreWebView2EnvironmentOptions(App.Options.WebArgs));
            var v = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 10, 12, 18) };
            view = v;
            root.Children.Insert(0, v);
            await v.EnsureCoreWebView2Async(env);
            if (view != v) return;   // released while starting
            var core = v.CoreWebView2;

            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.AreDevToolsEnabled = App.Options.DevTools;
            s.IsStatusBarEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;   // no reload, find, print or zoom keys: it is an app, not a browser
            s.IsZoomControlEnabled = false;
            s.IsPinchZoomEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.AreHostObjectsAllowed = false;

            core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += Serve;
            core.WebMessageReceived += OnMessage;
            // The UI is local only: never navigate away or open new windows inside the app.
            core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith(Origin, StringComparison.Ordinal)) e.Cancel = true; };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.NavigationCompleted += (_, e) => ready.TrySetResult(e.IsSuccess);
            core.ProcessFailed += OnFailed;

            using (var r = new StreamReader(Me.GetManifestResourceStream("bridge.js")))
                await core.AddScriptToExecuteOnDocumentCreatedAsync(await r.ReadToEndAsync());
            if (view != v) return;
            core.Navigate(Origin + page);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Fail("Lunyx shows its pages with Microsoft Edge WebView2, which is missing on this PC.\nInstall the WebView2 Runtime from Microsoft, then open Lunyx again.");
        }
        catch (Exception e)
        {
            Fail("The page could not be shown: " + e.Message);
        }
    }

    void Fail(string text)
    {
        Release();
        note.Text = text;
        note.Visibility = Visibility.Visible;
        ready.TrySetResult(false);
    }

    // Closes the page engine; the next Show starts it fresh.
    public void Release()
    {
        var v = view;
        view = null;
        starting = null;
        if (ready.Task.IsCompleted) ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (v == null) return;
        root.Children.Remove(v);
        try { v.Dispose(); } catch { /* already closed */ }
    }

    // A notice the page did not ask for (lh.on in the page).
    public void Send(string ev, object data)
    {
        try { Core?.PostWebMessageAsJson(Api.Api.Json(new { ev, data })); }
        catch { /* page not there */ }
    }

    // The page's files come out of the exe, never from disk or the network; photos and videos from the
    // phone under media/ (Media.cs).
    void Serve(object sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var path = Uri.UnescapeDataString(new Uri(e.Request.Uri).AbsolutePath).TrimStart('/');
        if (path.StartsWith("media/", StringComparison.Ordinal)) { Media.Serve(env, e, path); return; }
        if (path.Length == 0) path = "index.html";
        var stream = path.Contains("..") ? null : Me.GetManifestResourceStream("web/" + path);
        e.Response = stream == null
            ? env.CreateWebResourceResponse(null, 404, "Not Found", "")
            : env.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: " + Mime(path) + "\r\nCache-Control: no-store");
    }

    static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json",
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    // { id, name, args } from the page; answered with { id, ok, data } or { id, ok: false, error }.
    async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith(Origin, StringComparison.Ordinal)) return;
        var core = (CoreWebView2)sender;
        JsonNode id;
        string name;
        JsonObject args;
        try
        {
            var m = JsonNode.Parse(e.WebMessageAsJson);
            id = m?["id"]?.DeepClone();
            name = m?["name"]?.GetValue<string>();
            args = m?["args"] as JsonObject;
            // Files dropped on the page and passed with lh.call(name, args, files): their paths on the PC.
            if (e.AdditionalObjects is { Count: > 0 } extra)
            {
                args ??= new JsonObject();
                var paths = new JsonArray();
                foreach (var o in extra) if (o is CoreWebView2File f && !string.IsNullOrEmpty(f.Path)) paths.Add(f.Path);
                args["paths"] = paths;
            }
            if (args != null) args.Remove("_window");
            if (WindowId != null) (args ??= new JsonObject())["_window"] = WindowId;
        }
        catch { return; }
        string reply;
        try
        {
            var data = await Api.Api.Call(name, args);
            reply = Api.Api.Json(new { id, ok = true, data });
        }
        catch (Exception ex) { reply = Api.Api.Json(new { id, ok = false, error = Message(ex) }); }
        try { core.PostWebMessageAsJson(reply); }
        catch { /* the page was closed meanwhile */ }
    }

    static string Message(Exception e)
    {
        while ((e is AggregateException || e is TargetInvocationException) && e.InnerException != null) e = e.InnerException;
        var m = (e.Message ?? "").Trim();
        return m.Length > 0 ? m : e.GetType().Name;
    }

    // The page's process crashed or hung: load it again. The engine itself gone: start it again.
    void OnFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            try { Core?.Reload(); } catch { /* engine gone too */ }
            return;
        }
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            Release();
            env = null;
            if (Application.Current.MainWindow?.IsVisible == true) _ = Show();
        }
    }

    public List<int> Pids() => env == null ? new() : env.GetProcessInfos().Select(p => p.ProcessId).ToList();

    // Memory (MB) and processor time (s) of the page engine's processes, for the test mode.
    public (double ws, double priv, double cpu, int count) Usage()
    {
        double ws = 0, priv = 0, cpu = 0;
        int n = 0;
        if (env == null) return (0, 0, 0, 0);
        foreach (var p in env.GetProcessInfos())
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(p.ProcessId);
                ws += proc.WorkingSet64; priv += proc.PrivateMemorySize64; cpu += proc.TotalProcessorTime.TotalSeconds; n++;
            }
            catch { /* exited */ }
        }
        return (ws / 1048576, priv / 1048576, cpu, n);
    }
}
