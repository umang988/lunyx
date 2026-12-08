using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Lunyx.Core;

namespace Lunyx.Mirror;

// Records a mirror to MP4 as it streams (Mirror.cs hands it every packet). The phone's H.264 goes into the
// file untouched, so the picture is exactly what the phone sent. The phone's sound arrives as raw 48 kHz
// stereo and is encoded to AAC by Windows' own encoder (AacEncoder below), since raw sound in an MP4 plays in
// few players. Video and sound carry the phone's own timestamps (both microseconds of the same clock), which
// keep them together: sound that arrives early is trimmed, a gap in it is filled with silence.
// A file starts at a key frame. When the phone's screen turns (a new size and a new stream setup), the file is
// closed and the recording carries on in "<name> (2).mp4": players handle that far better than a size
// change inside one file.
sealed class Recorder
{
    const int Rate = 48000, Channels = 2;
    readonly object gate = new();
    readonly string first;
    readonly List<string> files = new();
    public readonly DateTime Started = DateTime.Now;
    public string Note { get; private set; }

    bool sound, stopped;
    Mp4Writer w;
    AacEncoder aac;
    byte[] config;
    List<byte[]> sps, pps;
    int width, height;
    long v0, vLast, audioPos, audioShift, bytesDone;
    bool audioSeen;

    public Recorder(string path, bool sound)
    {
        first = path;
        this.sound = sound;
        if (!sound) Note = "This recording has no sound, because the mirror is not playing the phone's sound on this PC.";
    }

    public string First => first;
    public List<string> Files { get { lock (gate) return files.ToList(); } }
    public long Bytes { get { lock (gate) return bytesDone + (w?.Bytes ?? 0); } }
    public bool Recording { get { lock (gate) return w != null; } }

    public void Size(int width, int height) { lock (gate) { this.width = width; this.height = height; } }

    // One video packet: the stream setup (config: the SPS and PPS), or a frame.
    public void Video(ReadOnlySpan<byte> data, bool isConfig, bool key, long pts)
    {
        lock (gate)
        {
            if (stopped) return;
            try
            {
                if (isConfig)
                {
                    if (config != null && data.SequenceEqual(config)) return;
                    if (w != null) EndPart();
                    config = data.ToArray();
                    (sps, pps) = Mp4Writer.ParameterSets(config);
                    return;
                }
                if (w == null)
                {
                    if (!key || sps == null || pps == null) return;   // a file starts at a key frame
                    StartPart(pts);
                }
                w.Video(data, pts - v0, key);
                vLast = Math.Max(vLast, pts - v0);
            }
            catch (Exception e) { Fail(e); }
        }
    }

    // One sound packet: 16-bit little-endian stereo samples.
    public void Audio(ReadOnlySpan<byte> pcm, long pts)
    {
        lock (gate)
        {
            if (stopped || w == null || aac == null) return;
            try
            {
                long at = (pts - v0) * Rate / 1_000_000 + audioShift;   // where these samples belong, from the file's start
                if (!audioSeen)
                {
                    audioSeen = true;
                    // Not the video's clock after all (more than five seconds apart): line them up as they arrive.
                    if (Math.Abs(at - audioPos) > 5 * Rate) { audioShift = audioPos - (at - audioShift); at = audioPos; Log.Write("recording: sound and video clocks differ, synced by arrival"); }
                    else Log.Write($"recording: sound starts {at * 1000 / Rate} ms after the first frame");
                }
                int n = pcm.Length / (2 * Channels);
                long gap = at - audioPos;
                if (gap > Rate / 20) Silence(gap);                        // more than 50 ms missing: silence
                else if (gap < -Rate / 20)                                // more than 50 ms early: drop what overlaps
                {
                    long skip = Math.Min(n, -gap);
                    pcm = pcm[(int)(skip * 2 * Channels)..];
                    n -= (int)skip;
                    if (n == 0) return;
                }
                aac.Encode(pcm);
                audioPos += n;
            }
            catch (Exception e) { Fail(e); }
        }
    }

    void Silence(long samples)
    {
        samples = Math.Min(samples, 3600L * Rate);
        var zero = new byte[Rate / 10 * 2 * Channels];
        for (long left = samples; left > 0;)
        {
            int n = (int)Math.Min(left, Rate / 10);
            aac.Encode(zero.AsSpan(0, n * 2 * Channels));
            left -= n;
        }
        audioPos += samples;
    }

    void StartPart(long pts)
    {
        var path = files.Count == 0 ? first : Numbered(first, files.Count + 1);
        w = new Mp4Writer(path);
        files.Add(path);
        w.SetVideo(Mp4Writer.AvcC(sps, pps), width, height);
        v0 = pts; vLast = 0;
        audioPos = 0; audioShift = 0; audioSeen = false;
        if (!sound) return;
        try
        {
            var writer = w;
            aac = new AacEncoder(Rate, Channels, 128000, frame => writer.Audio(frame));
            w.SetAudio(aac.Config, Rate, Channels);
        }
        catch (Exception e)
        {
            Log.Write("recording: no AAC encoder: " + e.Message);
            aac = null;
            sound = false;
            Note = "This recording has no sound: Windows' AAC encoder is not available on this PC (Windows N editions need the Media Feature Pack).";
        }
    }

    void EndPart()
    {
        // Sound as long as the picture, even when the phone sent none (a silent phone may send nothing).
        try { if (aac != null) { long end = vLast * Rate / 1_000_000 + Rate / 30; if (end > audioPos) Silence(end - audioPos); } }
        catch (Exception e) { Log.Write("recording: sound end: " + e.Message); }
        try { aac?.Flush(); } catch (Exception e) { Log.Write("recording: sound flush: " + e.Message); }
        aac?.Dispose();
        aac = null;
        bytesDone += w.Bytes;
        w.Finish();
        w = null;
    }

    void Fail(Exception e)
    {
        Log.Write("recording: " + e);
        Note = "The recording stopped: " + e.Message;
        stopped = true;
        try { if (w != null) EndPart(); } catch { /* the disk is full, say */ }
    }

    public void Stop()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            try { if (w != null) EndPart(); }
            catch (Exception e) { Log.Write("recording: finish: " + e); Note = "The recording could not be finished: " + e.Message; }
        }
    }

    static string Numbered(string path, int n) =>
        Path.Combine(Path.GetDirectoryName(path), $"{Path.GetFileNameWithoutExtension(path)} ({n}){Path.GetExtension(path)}");
}

// An MP4 file written as samples come: ftyp, then one mdat that grows, then moov with the sample tables once
// it is finished. H.264 comes in as the phone sends it (Annex B: start codes) and is stored as MP4 wants it
// (each NAL unit after its length). Video times are kept at 90 kHz, sound at its sample rate.
sealed class Mp4Writer
{
    sealed class Track
    {
        public int Id;
        public bool Video;
        public uint Timescale;
        public readonly List<int> Sizes = new();
        public readonly List<long> Times = new();          // video: microseconds from the start
        public readonly List<int> Keys = new();            // video: the key frames' sample numbers, from 1
        public readonly List<long> ChunkOffsets = new();
        public readonly List<int> ChunkSamples = new();
        public List<uint> Deltas;
        public long Duration;
    }

    readonly FileStream f;
    readonly long mdat;
    readonly Track video = new() { Id = 1, Video = true, Timescale = 90000 };
    readonly Track audio = new() { Id = 2, Timescale = 48000 };
    Track last;
    byte[] avcC, asc;
    int width, height, channels = 2;

    public Mp4Writer(string path)
    {
        f = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
        var b = new Bw();
        b.Box("ftyp", () => { b.Ascii("isom"); b.U32(512); b.Ascii("isom"); b.Ascii("iso2"); b.Ascii("avc1"); b.Ascii("mp41"); });
        f.Write(b.ToArray());
        mdat = f.Position;
        // A 64-bit mdat size (size 1, then the real one), filled in by Finish.
        f.Write(new byte[] { 0, 0, 0, 1, (byte)'m', (byte)'d', (byte)'a', (byte)'t', 0, 0, 0, 0, 0, 0, 0, 0 });
    }

    public long Bytes => f.Position;

    public void SetVideo(byte[] avcC, int width, int height) { this.avcC = avcC; this.width = width; this.height = height; }
    public void SetAudio(byte[] asc, int rate, int channels) { this.asc = asc; audio.Timescale = (uint)rate; this.channels = channels; }

    void Begin(Track t)
    {
        if (last == t) { t.ChunkSamples[^1]++; return; }
        t.ChunkOffsets.Add(f.Position);
        t.ChunkSamples.Add(1);
        last = t;
    }

    // A frame in Annex B: its NAL units (without the stream setup and access unit delimiters) after their lengths.
    public void Video(ReadOnlySpan<byte> annexB, long us, bool key)
    {
        var nals = Nals(annexB);
        int size = 0;
        foreach (var (s, n) in nals) if (!Skip(annexB[s])) size += 4 + n;
        if (size == 0) return;
        Begin(video);
        Span<byte> len = stackalloc byte[4];
        foreach (var (s, n) in nals)
        {
            if (Skip(annexB[s])) continue;
            len[0] = (byte)(n >> 24); len[1] = (byte)(n >> 16); len[2] = (byte)(n >> 8); len[3] = (byte)n;
            f.Write(len);
            f.Write(annexB.Slice(s, n));
        }
        video.Sizes.Add(size);
        video.Times.Add(us);
        if (key) video.Keys.Add(video.Sizes.Count);
    }

    static bool Skip(byte header) => (header & 0x1F) is 7 or 8 or 9;   // SPS, PPS (they are in avcC), AUD

    // One AAC frame (1024 samples).
    public void Audio(byte[] frame)
    {
        if (frame.Length == 0) return;
        Begin(audio);
        f.Write(frame);
        audio.Sizes.Add(frame.Length);
    }

    public void Finish()
    {
        long end = f.Position;
        f.Position = mdat + 8;
        var size = new byte[8];
        for (int i = 0; i < 8; i++) size[i] = (byte)((end - mdat) >> (56 - 8 * i));
        f.Write(size);
        f.Position = end;
        f.Write(Moov());
        f.Flush(true);
        f.Dispose();
    }

    // ---------------------------------------------------------------- H.264 stream setup

    // The NAL units of an Annex B buffer, as (start, length). Without any start code, the whole buffer is one.
    public static List<(int start, int length)> Nals(ReadOnlySpan<byte> b)
    {
        var list = new List<(int, int)>();
        int start = -1;
        for (int i = 0; i + 2 < b.Length;)
        {
            if (b[i] == 0 && b[i + 1] == 0 && b[i + 2] == 1)
            {
                if (start >= 0) Add(b, list, start, i);
                i += 3;
                start = i;
                continue;
            }
            i++;
        }
        if (start >= 0) Add(b, list, start, b.Length);
        else if (b.Length > 0) list.Add((0, b.Length));
        return list;

        static void Add(ReadOnlySpan<byte> b, List<(int, int)> list, int s, int e)
        {
            while (e > s && b[e - 1] == 0) e--;   // the zeros of the next start code
            if (e > s) list.Add((s, e - s));
        }
    }

    public static (List<byte[]> sps, List<byte[]> pps) ParameterSets(byte[] config)
    {
        var sps = new List<byte[]>();
        var pps = new List<byte[]>();
        foreach (var (s, n) in Nals(config))
        {
            int type = config[s] & 0x1F;
            if (type == 7 && n >= 4) sps.Add(config.AsSpan(s, n).ToArray());
            else if (type == 8) pps.Add(config.AsSpan(s, n).ToArray());
        }
        return (sps.Count > 0 ? sps : null, pps.Count > 0 ? pps : null);
    }

    // AVCDecoderConfigurationRecord (ISO/IEC 14496-15 5.3.3.1).
    public static byte[] AvcC(List<byte[]> sps, List<byte[]> pps)
    {
        var b = new Bw();
        var s = sps[0];
        b.U8(1); b.U8(s[1]); b.U8(s[2]); b.U8(s[3]);
        b.U8(0xFF);                     // 4-byte NAL lengths
        b.U8(0xE0 | sps.Count);
        foreach (var x in sps) { b.U16(x.Length); b.Bytes(x); }
        b.U8(pps.Count);
        foreach (var x in pps) { b.U16(x.Length); b.Bytes(x); }
        if (s[1] is 100 or 110 or 122 or 144) { b.U8(0xFC | 1); b.U8(0xF8); b.U8(0xF8); b.U8(0); }   // 4:2:0, 8 bits
        return b.ToArray();
    }

    // ---------------------------------------------------------------- the sample tables

    byte[] Moov()
    {
        // Each frame lasts until the next one; the last one as long as the one before it.
        var vd = new List<uint>();
        for (int i = 0; i < video.Times.Count; i++)
        {
            long d = i + 1 < video.Times.Count ? (video.Times[i + 1] - video.Times[i]) * 9 / 100 : vd.Count > 0 ? vd[^1] : 3000;
            vd.Add((uint)Math.Clamp(d, 1, uint.MaxValue));
        }
        video.Deltas = vd;
        video.Duration = vd.Sum(x => (long)x);
        audio.Deltas = Enumerable.Repeat(1024u, audio.Sizes.Count).ToList();
        audio.Duration = 1024L * audio.Sizes.Count;
        var tracks = new[] { video, audio }.Where(t => t.Sizes.Count > 0 && (t.Video ? avcC != null : asc != null)).ToList();
        long ms = tracks.Count == 0 ? 0 : tracks.Max(t => t.Duration * 1000 / t.Timescale);

        var b = new Bw();
        b.Box("moov", () =>
        {
            b.Full("mvhd", 0, 0, () =>
            {
                b.U32(0); b.U32(0); b.U32(1000); b.U32(ms);
                b.U32(0x00010000); b.U16(0x0100); b.Zeros(10); Matrix(b); b.Zeros(24); b.U32(3);
            });
            foreach (var t in tracks) Trak(b, t);
        });
        return b.ToArray();
    }

    static void Matrix(Bw b)
    {
        b.U32(0x00010000); b.U32(0); b.U32(0);
        b.U32(0); b.U32(0x00010000); b.U32(0);
        b.U32(0); b.U32(0); b.U32(0x40000000);
    }

    void Trak(Bw b, Track t)
    {
        b.Box("trak", () =>
        {
            b.Full("tkhd", 0, 3, () =>
            {
                b.U32(0); b.U32(0); b.U32(t.Id); b.U32(0); b.U32(t.Duration * 1000 / t.Timescale);
                b.Zeros(8); b.U16(0); b.U16(0); b.U16(t.Video ? 0 : 0x0100); b.U16(0);
                Matrix(b);
                b.U32(t.Video ? (long)width << 16 : 0); b.U32(t.Video ? (long)height << 16 : 0);
            });
            b.Box("mdia", () =>
            {
                b.Full("mdhd", 0, 0, () => { b.U32(0); b.U32(0); b.U32(t.Timescale); b.U32(t.Duration); b.U16(0x55C4); b.U16(0); });
                b.Full("hdlr", 0, 0, () => { b.U32(0); b.Ascii(t.Video ? "vide" : "soun"); b.Zeros(12); b.Ascii(t.Video ? "Lunyx video\0" : "Lunyx sound\0"); });
                b.Box("minf", () =>
                {
                    if (t.Video) b.Full("vmhd", 0, 1, () => b.Zeros(8));
                    else b.Full("smhd", 0, 0, () => b.Zeros(4));
                    b.Box("dinf", () => b.Full("dref", 0, 0, () => { b.U32(1); b.Full("url ", 0, 1, () => { }); }));
                    b.Box("stbl", () =>
                    {
                        b.Full("stsd", 0, 0, () => { b.U32(1); if (t.Video) Avc1(b); else Mp4a(b); });
                        var runs = new List<(int n, uint d)>();
                        foreach (var d in t.Deltas)
                            if (runs.Count > 0 && runs[^1].d == d) runs[^1] = (runs[^1].n + 1, d); else runs.Add((1, d));
                        b.Full("stts", 0, 0, () => { b.U32(runs.Count); foreach (var (n, d) in runs) { b.U32(n); b.U32(d); } });
                        if (t.Video) b.Full("stss", 0, 0, () => { b.U32(t.Keys.Count); foreach (var k in t.Keys) b.U32(k); });
                        var sc = new List<(int first, int n)>();
                        for (int i = 0; i < t.ChunkSamples.Count; i++)
                            if (sc.Count == 0 || sc[^1].n != t.ChunkSamples[i]) sc.Add((i + 1, t.ChunkSamples[i]));
                        b.Full("stsc", 0, 0, () => { b.U32(sc.Count); foreach (var (first, n) in sc) { b.U32(first); b.U32(n); b.U32(1); } });
                        b.Full("stsz", 0, 0, () => { b.U32(0); b.U32(t.Sizes.Count); foreach (var s in t.Sizes) b.U32(s); });
                        bool big = t.ChunkOffsets.Count > 0 && t.ChunkOffsets[^1] > uint.MaxValue;
                        b.Full(big ? "co64" : "stco", 0, 0, () =>
                        {
                            b.U32(t.ChunkOffsets.Count);
                            foreach (var o in t.ChunkOffsets) if (big) b.U64(o); else b.U32(o);
                        });
                    });
                });
            });
        });
    }

    void Avc1(Bw b) => b.Box("avc1", () =>
    {
        b.Zeros(6); b.U16(1);
        b.Zeros(16);
        b.U16(width); b.U16(height);
        b.U32(0x00480000); b.U32(0x00480000); b.U32(0); b.U16(1);
        b.Zeros(32);
        b.U16(0x0018); b.U16(0xFFFF);
        b.Box("avcC", () => b.Bytes(avcC));
    });

    void Mp4a(Bw b) => b.Box("mp4a", () =>
    {
        b.Zeros(6); b.U16(1);
        b.Zeros(8);
        b.U16(channels); b.U16(16); b.U16(0); b.U16(0);
        b.U32((long)audio.Timescale << 16);
        // esds: ES_Descriptor > DecoderConfigDescriptor (AAC, audio) > DecoderSpecificInfo (the AudioSpecificConfig), SLConfig.
        b.Full("esds", 0, 0, () =>
        {
            b.U8(3); b.U8(23 + asc.Length); b.U16(2); b.U8(0);
            b.U8(4); b.U8(15 + asc.Length); b.U8(0x40); b.U8(0x15); b.U24(0); b.U32(128000); b.U32(128000);
            b.U8(5); b.U8(asc.Length); b.Bytes(asc);
            b.U8(6); b.U8(1); b.U8(2);
        });
    });

    // Big-endian box writing.
    sealed class Bw
    {
        readonly MemoryStream m = new();
        public void U8(int v) => m.WriteByte((byte)v);
        public void U16(int v) { U8(v >> 8); U8(v); }
        public void U24(int v) { U8(v >> 16); U16(v); }
        public void U32(long v) { U8((int)(v >> 24)); U8((int)(v >> 16)); U8((int)(v >> 8)); U8((int)v); }
        public void U64(long v) { U32(v >> 32); U32(v); }
        public void Bytes(ReadOnlySpan<byte> b) => m.Write(b);
        public void Ascii(string s) => m.Write(Encoding.ASCII.GetBytes(s));
        public void Zeros(int n) { for (int i = 0; i < n; i++) m.WriteByte(0); }
        public void Box(string type, Action body)
        {
            long at = m.Position;
            U32(0); Ascii(type);
            body();
            long end = m.Position;
            m.Position = at;
            U32(end - at);
            m.Position = end;
        }
        public void Full(string type, int version, int flags, Action body) => Box(type, () => { U8(version); U24(flags); body(); });
        public byte[] ToArray() => m.ToArray();
    }
}

// Windows' AAC encoder (a Media Foundation transform, in every Windows but the N editions), called through
// its COM interfaces directly: raw 16-bit PCM in, raw AAC-LC frames of 1024 samples out. Methods are called
// by their place in the interface (vtable slot, counting IUnknown's three).
unsafe sealed class AacEncoder : IDisposable
{
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out IntPtr sample);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(uint max, out IntPtr buffer);

    static readonly Guid ClsidAac = new("93AF0C51-2275-45d2-A35B-F2BA21CAED00");
    static readonly Guid IidTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid Audio = new("73647561-0000-0010-8000-00AA00389B71");
    static readonly Guid Pcm = new("00000001-0000-0010-8000-00AA00389B71"), Aac = new("00001610-0000-0010-8000-00AA00389B71");
    static readonly Guid Bits = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"), SampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    static readonly Guid NumChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), AvgBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    static readonly Guid BlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    static readonly Guid PayloadType = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188"), ProfileLevel = new("7632f0e6-9538-4d61-acda-ea29c8c14456");
    const int NotAccepting = unchecked((int)0xC00D36B5), NeedMoreInput = unchecked((int)0xC00D6D72);

    [StructLayout(LayoutKind.Sequential)] struct StreamInfo { public uint Flags, Size, Alignment; }
    [StructLayout(LayoutKind.Sequential)] struct OutputBuffer { public uint StreamId; public IntPtr Sample; public uint Status; public IntPtr Events; }

    static readonly object startup = new();
    static bool started;

    IntPtr mft;
    readonly int rate, channels;
    readonly uint outSize;
    readonly Action<byte[]> output;
    long samplesIn;

    // The AudioSpecificConfig for the MP4 (esds): AAC-LC, this rate and channel count.
    public readonly byte[] Config;

    public AacEncoder(int rate, int channels, int bitrate, Action<byte[]> output)
    {
        this.rate = rate; this.channels = channels; this.output = output;
        lock (startup)
        {
            if (!started) { Check(MFStartup(0x00020070, 1)); started = true; }   // MF_VERSION, MFSTARTUP_LITE
        }
        var obj = Activator.CreateInstance(System.Type.GetTypeFromCLSID(ClsidAac, true));
        var unk = Marshal.GetIUnknownForObject(obj);
        try { var iid = IidTransform; Check(Marshal.QueryInterface(unk, in iid, out mft)); }
        finally { Marshal.Release(unk); Marshal.FinalReleaseComObject(obj); }

        var input = Type(Pcm, rate, channels, t => { SetU32(t, BlockAlign, (uint)(2 * channels)); SetU32(t, AvgBytes, (uint)(rate * 2 * channels)); });
        var outType = Type(Aac, rate, channels, t => { SetU32(t, AvgBytes, (uint)(bitrate / 8)); SetU32(t, PayloadType, 0); SetU32(t, ProfileLevel, 0x29); });
        try
        {
            // The input type first; some versions want the output type first instead.
            int hr = SetType(15, input);
            if (hr >= 0) Check(SetType(16, outType));
            else { Check(SetType(16, outType)); Check(SetType(15, input)); }
        }
        finally { Marshal.Release(input); Marshal.Release(outType); }

        StreamInfo info;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, StreamInfo*, int>)Vt(mft)[7])(mft, 0, &info));
        outSize = Math.Max(info.Size, 8192u);
        Message(0x10000000, 0);   // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
        Message(0x10000003, 0);   // MFT_MESSAGE_NOTIFY_START_OF_STREAM

        int freq = Array.IndexOf(new[] { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000 }, rate);
        Config = new[] { (byte)((2 << 3) | (freq >> 1)), (byte)(((freq & 1) << 7) | (channels << 3)) };
    }

    static void** Vt(IntPtr p) => *(void***)p;
    static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    static IntPtr Type(Guid sub, int rate, int channels, Action<IntPtr> more)
    {
        Check(MFCreateMediaType(out var t));
        SetGuid(t, MajorType, Audio);
        SetGuid(t, SubType, sub);
        SetU32(t, Bits, 16);
        SetU32(t, SampleRate, (uint)rate);
        SetU32(t, NumChannels, (uint)channels);
        more(t);
        return t;
    }

    // IMFAttributes::SetUINT32 (slot 21) and SetGUID (slot 24).
    static void SetU32(IntPtr p, Guid key, uint v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Vt(p)[21])(p, &key, v));
    static void SetGuid(IntPtr p, Guid key, Guid v) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Vt(p)[24])(p, &key, &v));

    // IMFTransform::SetInputType (15) / SetOutputType (16).
    int SetType(int slot, IntPtr type) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Vt(mft)[slot])(mft, 0, type, 0);
    // IMFTransform::ProcessMessage (23).
    void Message(int msg, nuint param) => Check(((delegate* unmanaged[Stdcall]<IntPtr, int, nuint, int>)Vt(mft)[23])(mft, msg, param));

    // A buffer holding these bytes (IMFMediaBuffer::Lock 3, Unlock 4, SetCurrentLength 6).
    static IntPtr Buffer(ReadOnlySpan<byte> data)
    {
        Check(MFCreateMemoryBuffer((uint)Math.Max(1, data.Length), out var buf));
        byte* p;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Vt(buf)[3])(buf, &p, null, null));
        data.CopyTo(new Span<byte>(p, data.Length));
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vt(buf)[4])(buf);
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Vt(buf)[6])(buf, (uint)data.Length));
        return buf;
    }

    // IMFSample::AddBuffer (42), SetSampleTime (36), SetSampleDuration (38).
    static IntPtr Sample(IntPtr buf, long time, long duration)
    {
        Check(MFCreateSample(out var s));
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vt(s)[42])(s, buf));
        if (duration > 0)
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Vt(s)[36])(s, time));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Vt(s)[38])(s, duration));
        }
        return s;
    }

    public void Encode(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length == 0) return;
        long n = pcm.Length / (2 * channels);
        long t0 = samplesIn * 10_000_000 / rate;
        samplesIn += n;
        long t1 = samplesIn * 10_000_000 / rate;
        var buf = Buffer(pcm);
        var s = Sample(buf, t0, t1 - t0);
        try
        {
            int hr = Input(s);
            if (hr == NotAccepting) { Pull(); hr = Input(s); }
            Check(hr);
        }
        finally { Marshal.Release(s); Marshal.Release(buf); }
        Pull();
    }

    // IMFTransform::ProcessInput (24).
    int Input(IntPtr s) => ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Vt(mft)[24])(mft, 0, s, 0);

    // Every frame the encoder has ready (IMFTransform::ProcessOutput, 25).
    void Pull()
    {
        while (true)
        {
            Check(MFCreateMemoryBuffer(outSize, out var buf));
            var s = Sample(buf, 0, 0);
            try
            {
                var ob = new OutputBuffer { Sample = s };
                uint status;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, OutputBuffer*, uint*, int>)Vt(mft)[25])(mft, 0, 1, &ob, &status);
                if (ob.Events != IntPtr.Zero) Marshal.Release(ob.Events);
                if (hr == NeedMoreInput) return;
                Check(hr);
                byte* p;
                uint len;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Vt(buf)[3])(buf, &p, null, &len));
                var frame = new ReadOnlySpan<byte>(p, (int)len).ToArray();
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)Vt(buf)[4])(buf);
                output(frame);
            }
            finally { Marshal.Release(s); Marshal.Release(buf); }
        }
    }

    // What the encoder still holds, out.
    public void Flush()
    {
        Message(1, 0);   // MFT_MESSAGE_COMMAND_DRAIN
        Pull();
    }

    public void Dispose()
    {
        if (mft == IntPtr.Zero) return;
        Marshal.Release(mft);
        mft = IntPtr.Zero;
    }
}
