using System.IO;
using System.Text.Json.Nodes;
using Lunyx.Android;
using Lunyx.Core;
using Lunyx.Mirror;

namespace Lunyx.Api;

static class MirrorApi
{
    public static void Register()
    {
        // Starts (or joins) the mirror of a phone. The page then opens ws://127.0.0.1:<port>/mirror?id=...
        Api.On("mirror.start", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            // Settings, with what the page changed for this one mirror on top.
            var opt = Settings.Get("mirror") as JsonObject ?? new JsonObject();
            if (a["options"] is JsonObject over) foreach (var (k, v) in over) opt[k] = v?.DeepClone();
            var s = await Mirrors.Start(link, MirrorOptions.From(opt));
            return new
            {
                id = s.Id, name = s.DeviceName, codec = s.VideoCodec, audio = s.AudioCodec != 0, audioNote = s.AudioNote,
                via = link.Wifi ? "Wi-Fi" : "USB", screenOff = s.Opt.ScreenOff,
            };
        });

        Api.Sync("mirror.stop", a => { Mirrors.Stop(a.Str("id")); return true; });

        // Ctrl+V in the mirror: the PC's clipboard goes to the phone and is pasted there.
        Api.On("mirror.paste", async a =>
        {
            var s = Mirrors.Get(a.Str("id"));
            var text = await Clip.Get();
            if (string.IsNullOrEmpty(text)) return false;
            await s.Paste(text, true);
            return true;
        });

        Api.On("mirror.power", async a =>
        {
            await Mirrors.Get(a.Str("id")).SetPower(a.Truthy("on"));
            return true;
        });

        // Records the mirror, picture and sound, to an MP4 in Videos\Lunyx (Mirror/Recorder.cs). on: true starts,
        // false stops and answers the files made.
        Api.On("mirror.record", async a =>
        {
            var s = Mirrors.Get(a.Str("id"));
            if (a.Truthy("on"))
            {
                var path = Unique(Path.Combine(AppApi.Recordings, $"Recording_{DateTime.Now:yyyyMMdd_HHmmss}.mp4"));
                var r = await s.Record(path);
                return new { recording = true, path = r.First, note = r.Note };
            }
            var done = s.StopRecording();
            return Result(done);
        });

        // How a recording is going: { recording, bytes, seconds, note }.
        Api.Sync("mirror.recstat", a =>
        {
            var r = Mirrors.Get(a.Str("id")).Recording;
            if (r == null) return new { recording = false, bytes = 0L, seconds = 0.0, note = (string)null };
            return new { recording = true, bytes = r.Bytes, seconds = (DateTime.Now - r.Started).TotalSeconds, note = r.Note };
        });
    }

    static object Result(Recorder r)
    {
        if (r == null) return new { recording = false, files = new List<string>() };
        var files = r.Files.Where(File.Exists).ToList();
        return new { recording = false, files, bytes = files.Sum(f => new FileInfo(f).Length), seconds = (DateTime.Now - r.Started).TotalSeconds, note = r.Note };
    }

    static string Unique(string path)
    {
        var dir = Path.GetDirectoryName(path);
        var stem = Path.GetFileNameWithoutExtension(path);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{stem}-{i}.mp4");
        return path;
    }
}
