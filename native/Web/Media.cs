using System.Collections.Specialized;
using System.IO;
using System.Web;
using Lunyx.Api;
using Lunyx.Core;
using Microsoft.Web.WebView2.Core;

namespace Lunyx.Web;

// Photos and videos from the phone for the page's <img> and <video>, at https://lunyx.local/media/...
// (Host.Serve hands these requests here):
//   media/thumb?phone=&id=&video=0|1   the phone's thumbnail of a gallery item (GalleryApi.Thumb)
//   media/file?phone=&path=            the file itself. A Range request gets that part of it, so a video
//                                      plays and seeks at once, without being copied first.
//   media/part?phone=&id=              a picture in an MMS (MessagesApi.Part)
// Each answer is read into memory before it is handed to WebView2, so nothing it reads waits on the phone.
// A video goes in pieces of a few MB, which the page's player asks for one after another.
static class Media
{
    const long FirstPiece = 1 << 20, Piece = 6 << 20, MaxWhole = 300L << 20;
    const string Safe = "X-Content-Type-Options: nosniff\r\nContent-Security-Policy: sandbox; default-src 'none'";

    sealed record Answer(int Code, string Reason, byte[] Body, string Headers)
    {
        public static Answer Status(int code, string reason, string headers = "") => new(code, reason, null, headers);
        public static Answer Ok(byte[] b, string type, string cache) =>
            new(200, "OK", b, $"Content-Type: {type}\r\nContent-Length: {b.Length}\r\nCache-Control: {cache}");
    }

    public static async void Serve(CoreWebView2Environment env, CoreWebView2WebResourceRequestedEventArgs e, string path)
    {
        CoreWebView2Deferral deferral = null;
        try
        {
            deferral = e.GetDeferral();
            Answer a;
            // Only as an image or a video: never as a page of the app's own origin.
            if (e.ResourceContext is not (CoreWebView2WebResourceContext.Image or CoreWebView2WebResourceContext.Media))
                a = Answer.Status(403, "Forbidden");
            else
            {
                var q = HttpUtility.ParseQueryString(new Uri(e.Request.Uri).Query);
                var range = e.Request.Headers.Contains("Range") ? e.Request.Headers.GetHeader("Range") : null;
                try { a = await Task.Run(() => Fetch(path, q, range)); }
                catch (Busy) { a = Answer.Status(503, "Busy"); }
                catch (Exception ex) { Log.Write($"media {path}: {ex.Message}"); a = Answer.Status(502, "Phone Error"); }
            }
            var headers = a.Headers.Length > 0 ? a.Headers + "\r\n" + Safe : Safe;
            e.Response = env.CreateWebResourceResponse(a.Body == null ? null : new MemoryStream(a.Body, false), a.Code, a.Reason, headers);
        }
        catch (Exception ex) { Log.Write("media: " + ex.Message); }
        finally { deferral?.Complete(); }
    }

    static async Task<Answer> Fetch(string path, NameValueCollection q, string range)
    {
        var phone = q["phone"];
        if (path == "media/thumb")
        {
            if (!long.TryParse(q["id"], out var id)) return Answer.Status(400, "Bad Request");
            var b = await GalleryApi.Thumb(phone, id, q["video"] == "1");
            // The address carries the item's change time, so an answer never goes stale.
            return b == null ? Answer.Status(404, "Not Found") : Answer.Ok(b, b[0] == 0x89 ? "image/png" : "image/jpeg", "private, max-age=604800, immutable");
        }
        if (path == "media/part")
        {
            if (!long.TryParse(q["id"], out var id)) return Answer.Status(400, "Bad Request");
            var b = await MessagesApi.Part(phone, id);
            var t = b == null ? null : ImageType(b);
            // An MMS part never changes under its id.
            return t == null ? Answer.Status(404, "Not Found") : Answer.Ok(b, t, "private, max-age=604800, immutable");
        }
        if (path != "media/file") return Answer.Status(404, "Not Found");

        var file = FilesApi.Norm(q["path"]);
        var type = Mime(file);
        if (range == null)
        {
            var b = await GalleryApi.Whole(phone, file, MaxWhole);
            return b == null ? Answer.Status(404, "Not Found") : Answer.Ok(b, type, "private, max-age=3600");
        }
        // "bytes=<from>-" or "bytes=<from>-<to>", which is what a <video> asks for.
        var m = System.Text.RegularExpressions.Regex.Match(range, @"^bytes=(\d+)-(\d*)$");
        if (!m.Success) return Answer.Status(416, "Range Not Satisfiable");
        long from = long.Parse(m.Groups[1].Value);
        long want = from == 0 ? FirstPiece : Piece;   // a small first piece: the picture starts sooner
        if (m.Groups[2].Value.Length > 0 && long.TryParse(m.Groups[2].Value, out var to) && to >= from) want = Math.Min(want, to - from + 1);
        var (data, size) = await GalleryApi.Part(phone, file, from, want);
        if (data == null) return Answer.Status(404, "Not Found");
        if (data.Length == 0) return Answer.Status(416, "Range Not Satisfiable", $"Content-Range: bytes */{size}");
        return new Answer(206, "Partial Content", data,
            $"Content-Type: {type}\r\nContent-Length: {data.Length}\r\nContent-Range: bytes {from}-{from + data.Length - 1}/{size}\r\nAccept-Ranges: bytes\r\nCache-Control: no-store");
    }

    // What a picture is, by its first bytes, or null when it is not one the page shows.
    static string ImageType(byte[] b) =>
        b.Length < 12 ? null
        : b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg"
        : b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' ? "image/png"
        : b[0] == 'G' && b[1] == 'I' && b[2] == 'F' ? "image/gif"
        : b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P' ? "image/webp"
        : null;

    static string Mime(string p) => Path.GetExtension(p).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".avif" => "image/avif",
        ".bmp" => "image/bmp",
        ".heic" or ".heif" => "image/heif",
        ".svg" => "image/svg+xml",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".3gp" => "video/3gpp",
        ".mov" => "video/quicktime",
        _ => "application/octet-stream",
    };
}
