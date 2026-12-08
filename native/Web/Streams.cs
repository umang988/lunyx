using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Lunyx.Core;

namespace Lunyx.Web;

// The fast lane between the app and its page: a WebSocket server on 127.0.0.1 for the mirror's video,
// sound and input, which are too many and too big for WebView2's message channel (that one goes through
// the window's thread and JSON). Only the app's own page can use it: the page learns the random port and
// key from app.info, and both, plus the page's origin, are checked on every connection.
static class Streams
{
    static TcpListener listener;
    public static int Port { get; private set; }
    public static readonly string Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static void Start()
    {
        if (listener != null) return;
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Accept();
    }

    static async Task Accept()
    {
        while (true)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(); }
            catch (ObjectDisposedException) { return; }
            catch (Exception e) { Log.Write("streams accept: " + e.Message); continue; }
            _ = Handle(c);
        }
    }

    // The HTTP upgrade by hand (RFC 6455 section 4.2), then .NET's own WebSocket framing on the stream.
    static async Task Handle(TcpClient c)
    {
        try
        {
            c.NoDelay = true;
            c.SendBufferSize = 1 << 20;
            var s = c.GetStream();
            var head = await ReadHead(s);
            var lines = head?.Split("\r\n");
            var first = lines?[0].Split(' ');
            if (first == null || first.Length < 2 || first[0] != "GET") { c.Dispose(); return; }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines.Skip(1))
            {
                int i = l.IndexOf(':');
                if (i > 0) headers[l[..i].Trim()] = l[(i + 1)..].Trim();
            }
            var uri = new Uri("http://127.0.0.1" + first[1]);
            var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
            bool ok = headers.TryGetValue("Origin", out var origin) && origin + "/" == Host.Origin
                && q["k"] == Key && headers.TryGetValue("Sec-WebSocket-Key", out var wsKey);
            if (!ok)
            {
                await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                c.Dispose();
                return;
            }
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            var ws = WebSocket.CreateFromStream(s, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
            switch (uri.AbsolutePath)
            {
                case "/mirror": await Mirror.Mirrors.Attach(q["id"], ws); break;
                default: await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unknown stream", CancellationToken.None); break;
            }
        }
        catch (Exception e) { Log.Write("stream: " + e.Message); }
        finally { c.Dispose(); }
    }

    // Up to the blank line that ends the request; the page sends nothing more until it is answered.
    static async Task<string> ReadHead(NetworkStream s)
    {
        var buf = new byte[8192];
        int n = 0;
        using var t = new CancellationTokenSource(5000);
        while (n < buf.Length)
        {
            int r = await s.ReadAsync(buf.AsMemory(n), t.Token);
            if (r == 0) return null;
            n += r;
            var text = Encoding.ASCII.GetString(buf, 0, n);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0) return text[..end];
        }
        return null;
    }
}
