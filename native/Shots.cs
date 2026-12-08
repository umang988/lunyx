using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace Lunyx;

// Test mode (--shots <dir>): opens the window far off-screen without taking focus, shows each page,
// saves a PNG of it once it has had time to load, writes figures to stats.txt, then exits. Nothing is
// clicked. Pass --profile so settings go to a scratch folder.
//   --pages a,b,c   which pages, by the ids in renderer/app.js (default: all)
//   --wait ms       time each page gets before it is captured (default 3000)
//   --width px      window width (default 1280)
//   --eval js       script run in the page after each page is shown; its result goes to stats.txt
static class Shots
{
    static readonly string[] All = { "home", "mirror", "gallery", "messages", "calls", "files", "apps", "connect", "settings" };

    public static async Task Run(MainWindow w, Options a)
    {
        Directory.CreateDirectory(a.Shots);
        var log = new List<string>();
        try
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -12000; w.Top = 40;
            w.ShowActivated = false;
            w.ShowInTaskbar = false;
            if (a.Width > 0) w.Width = a.Width;
            w.Show();
            var sw = Stopwatch.StartNew();
            bool ok = await w.Host.Ready;
            log.Add($"page loaded: {ok} after {sw.ElapsedMilliseconds} ms");
            if (!ok) throw new InvalidOperationException("the page did not load");
            for (int i = 0; i < 100 && await w.Host.Core.ExecuteScriptAsync("!!document.querySelector('#nav button.on')") != "true"; i++) await Task.Delay(100);

            foreach (var id in a.Pages ?? All)
            {
                sw.Restart();
                await w.Host.Core.ExecuteScriptAsync($"go({System.Text.Json.JsonSerializer.Serialize(id)})");
                if (a.Eval != null) log.Add($"{id}: eval -> {await Eval(w, a.Eval)}");
                await Task.Delay(a.Wait);
                using (var f = File.Create(Path.Combine(a.Shots, id + ".png")))
                    await w.Host.Core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
                var errors = await w.Host.Core.ExecuteScriptAsync("[...document.querySelectorAll('#page .empty, #page .err')].map(e => e.textContent).filter(t => /could not|unknown call|failed|error/i.test(t)).join(' | ')");
                log.Add($"{id}: captured after {sw.ElapsedMilliseconds} ms" + (errors.Length > 2 ? $"  PAGE SAYS: {errors}" : ""));
            }
            var console = await Eval(w, "JSON.stringify(window.__errors || [])");
            log.Add("page errors: " + console);

            using var me = Process.GetCurrentProcess();
            me.Refresh();
            log.Add($"app: working set {me.WorkingSet64 / 1048576.0:F1} MB, private {me.PrivateMemorySize64 / 1048576.0:F1} MB");
        }
        catch (Exception e) { log.Add("FAILED: " + e); }
        File.WriteAllLines(Path.Combine(a.Shots, "stats.txt"), log);
        App.Quit();
    }

    // Runs js in the page and waits for it when it is a promise.
    static async Task<string> Eval(MainWindow w, string js)
    {
        var req = System.Text.Json.JsonSerializer.Serialize(new { expression = js, awaitPromise = true, returnByValue = true });
        var res = System.Text.Json.Nodes.JsonNode.Parse(await w.Host.Core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", req));
        return res?["exceptionDetails"] != null ? "THREW " + res["exceptionDetails"].ToJsonString() : res?["result"]?["value"]?.ToJsonString() ?? "undefined";
    }
}
