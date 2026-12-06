using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.AutoGen;

namespace CuePlayer;

/// <summary>
/// The picture of a file decoded by FFmpeg, fitted into the output size (bars, aspect kept). libVLC (before 0.1.0.59) was too slow for UHD
/// (measured 2026-12-05: 4K50 ProRes 34-36 of 50 pictures/s, 4K50 VP9 30, 4K59.94 HEVC 25, QuickTime Animation HD on a UHD output 25).
/// ProRes 4:2:2 decodes on the GPU (Vulkan, UYVY by our shader, see <see cref="GpuVideo"/>) or on the CPU; every other progressive
/// file in a known picture format (planar YUV 8-12 bit, packed RGB) on the CPU with our own conversion and scaling.
/// Interlaced files are deinterlaced by FFmpeg's bwdif (CPU). Sound and clock come from the deck (FfmpegAudio, OutputClock).
/// </summary>
internal sealed unsafe class FfmpegVideo : RingVideo
{
    private enum Kind { None, ProRes, Gpu, Cpu }   // Gpu: H.264 / HEVC / VP9 4:2:0 - FFmpeg's Vulkan decoder, the CPU if it cannot
    private static readonly ConcurrentDictionary<string, (int w, int h, Kind kind, string what, bool inter)> Headers = new();

    // test: CUEPLAYER_TEST_FFVIDEO=cpu (no GPU decoding)
    private static readonly string TestMode = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_FFVIDEO") ?? "";

    /// <summary>
    /// A picture format we convert (directly or via swscale); any size (scaled on the GPU or the CPU). Everything else cannot be played
    /// (shown as "not supported"). The header is read once per file version.
    /// </summary>
    public static bool CanPlay(string path) => Header(path).kind != Kind.None;

    /// <summary>For the log / the "not supported" message: what the file is and how it is played (or why not).</summary>
    public static string Why(string path)
    {
        if (!FfmpegAudio.Available) return "FFmpeg missing";
        return Header(path).what;
    }

    /// <summary>The picture reader for a cue: still picture, VMX (libvmx) or FFmpeg.</summary>
    public static RingVideo Open(Cue cue, OutputFormat output)
    {
        if (cue.IsStill) return new StillVideo(cue.Path, output);
        if (cue.Vmx ?? VmxVideo.IsVmx(cue.Path)) return new VmxVideo(cue.Path, output);
        return new FfmpegVideo(cue.Path, output);
    }

    /// <summary>Reads the header ahead (when a file is added / probed, in the background), so a GO never waits for the disk.</summary>
    public static void Prepare(string path) { try { Header(path); } catch { } }

    /// <summary>Picture size and kind of a usable file. Only definite answers are kept: a header that could not be read (busy or
    /// sleeping drive, NAS) is tried again next time.</summary>
    private static (int w, int h, Kind kind, string what, bool inter) Header(string path)
    {
        _ = FfmpegAudio.Status;   // sets ffmpeg.RootPath
        if (!FfmpegAudio.Available) return (0, 0, Kind.None, "FFmpeg missing", false);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (0, 0, Kind.None, "file not found", false);
            string key = $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            if (Headers.TryGetValue(key, out var known)) return known;
            var (w, h, kind, what, definite, inter) = Probe(path);
            if (definite) Headers[key] = (w, h, kind, what, inter);
            else Log.Write($"FFmpeg picture check: {what}, tried again next time: {path}");
            return (w, h, kind, what, inter);
        }
        catch (Exception e) { Log.Write("FFmpeg picture check failed: " + path + ": " + e.Message); return (0, 0, Kind.None, "check failed", false); }
    }

    private static (int w, int h, Kind kind, string what, bool definite, bool inter) Probe(string path)
    {
        AVFormatContext* fmt = null;
        int r = ffmpeg.avformat_open_input(&fmt, path, null, null);
        if (r < 0) return (0, 0, Kind.None, $"cannot open ({r})", false, false);
        try
        {
            r = ffmpeg.avformat_find_stream_info(fmt, null);
            if (r < 0) return (0, 0, Kind.None, $"cannot read the streams ({r})", false, false);
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                var stream = fmt->streams[i];
                var p = stream->codecpar;
                if (p->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO || (stream->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) != 0) continue;
                string name = ffmpeg.avcodec_get_name(p->codec_id);
                // picture format not known yet (decoder could not start in find_stream_info): not definite
                if (p->format < 0 || p->width <= 0) return (0, 0, Kind.None, $"{name}: picture format not found in the header", false, false);
                var pf = (AVPixelFormat)p->format;
                string what = $"{name} {p->width}x{p->height} {pf.ToString().Replace("AV_PIX_FMT_", "").ToLowerInvariant()} {p->field_order.ToString().Replace("AV_FIELD_", "").ToLowerInvariant()}";
                if (p->width < 16 || p->height < 16) return (0, 0, Kind.None, what + ": too small", true, false);
                if (p->codec_id == AVCodecID.AV_CODEC_ID_VMIX) return (0, 0, Kind.None, what + ": VMX (libvmx)", true, false);
                // other picture formats (DV 4:1:1, grey, palette, 16 bit ...): converted by swscale first
                if (Describe(pf) == null && ffmpeg.sws_isSupportedInput(pf) == 0) return (0, 0, Kind.None, what + ": picture format not supported", true, false);
                if (ffmpeg.avcodec_find_decoder(p->codec_id) == null) return (0, 0, Kind.None, what + ": no FFmpeg decoder", true, false);
                // interlaced: the header says so, or (H.264 / MPEG-2 often leave the field order open, CG1080i50.mp4: "unknown") the first
                // picture. Interlaced files decode on the CPU and are deinterlaced there (bwdif).
                bool inter = p->field_order is not (AVFieldOrder.AV_FIELD_PROGRESSIVE or AVFieldOrder.AV_FIELD_UNKNOWN);
                if (p->field_order == AVFieldOrder.AV_FIELD_UNKNOWN)
                {
                    bool? first = FirstPictureInterlaced(fmt, i);
                    if (first == null) return (0, 0, Kind.None, what + ": first picture not decoded", false, false);
                    inter = first == true;
                    if (inter) what += " (first picture interlaced)";
                }
                if (inter) return (p->width, p->height, Kind.Cpu, what + ": FFmpeg, CPU, deinterlaced", true, true);
                if (p->codec_id == AVCodecID.AV_CODEC_ID_PRORES && pf == AVPixelFormat.AV_PIX_FMT_YUV422P10LE)
                    return (p->width, p->height, Kind.ProRes, what + ": FFmpeg, GPU or CPU", true, false);
                // AV1: FFmpeg's Vulkan decoder did not take it on the RTX 4080 (2026-12-05), so straight to the CPU
                if (p->codec_id is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_VP9
                    && pf is AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUV420P10LE)
                    return (p->width, p->height, Kind.Gpu, what + ": FFmpeg, GPU or CPU", true, false);
                return (p->width, p->height, Kind.Cpu, what + ": FFmpeg, CPU", true, false);
            }
            return (0, 0, Kind.None, "no video stream", true, false);
        }
        finally { ffmpeg.avformat_close_input(&fmt); }
    }

    /// <summary>Decodes the first picture of stream <paramref name="si"/> (CPU, one thread). Null = none came.</summary>
    private static bool? FirstPictureInterlaced(AVFormatContext* fmt, int si)
    {
        var par = fmt->streams[si]->codecpar;
        var codec = ffmpeg.avcodec_find_decoder(par->codec_id);
        var dec = ffmpeg.avcodec_alloc_context3(codec);
        var pkt = ffmpeg.av_packet_alloc();
        var frame = ffmpeg.av_frame_alloc();
        try
        {
            if (ffmpeg.avcodec_parameters_to_context(dec, par) < 0) return null;
            dec->thread_count = 1;
            if (ffmpeg.avcodec_open2(dec, codec, null) < 0) return null;
            for (int n = 0; n < 300; )
            {
                int r = ffmpeg.avcodec_receive_frame(dec, frame);
                if (r == 0) return (frame->flags & ffmpeg.AV_FRAME_FLAG_INTERLACED) != 0;
                if (r != ffmpeg.AVERROR(ffmpeg.EAGAIN)) return null;
                if (ffmpeg.av_read_frame(fmt, pkt) < 0) { ffmpeg.avcodec_send_packet(dec, null); n = 300; continue; }
                if (pkt->stream_index == si) { ffmpeg.avcodec_send_packet(dec, pkt); n++; }
                ffmpeg.av_packet_unref(pkt);
            }
            return ffmpeg.avcodec_receive_frame(dec, frame) == 0 ? (frame->flags & ffmpeg.AV_FRAME_FLAG_INTERLACED) != 0 : null;
        }
        finally { ffmpeg.av_frame_free(&frame); ffmpeg.av_packet_free(&pkt); ffmpeg.avcodec_free_context(&dec); }
    }

    /// <summary>
    /// How to read a decoded picture. Planar YUV: chroma subsampling (shift), bytes per sample, factor to 10 bit. Packed RGB: bytes per
    /// pixel and the byte positions of R, G, B (alpha is not used).
    /// </summary>
    internal sealed record SrcFormat(int CwShift, int ChShift, int Bytes, float Mul, bool Full, int RgbBpp = 0, int R = 0, int G = 0, int B = 0, bool Nv = false);

    private static SrcFormat? Describe(AVPixelFormat f) => f switch
    {
        AVPixelFormat.AV_PIX_FMT_YUV420P => new(1, 1, 1, 4, false),
        AVPixelFormat.AV_PIX_FMT_YUVJ420P => new(1, 1, 1, 4, true),
        AVPixelFormat.AV_PIX_FMT_YUV422P => new(1, 0, 1, 4, false),
        AVPixelFormat.AV_PIX_FMT_YUVJ422P => new(1, 0, 1, 4, true),
        AVPixelFormat.AV_PIX_FMT_YUV444P => new(0, 0, 1, 4, false),
        AVPixelFormat.AV_PIX_FMT_YUVJ444P => new(0, 0, 1, 4, true),
        AVPixelFormat.AV_PIX_FMT_YUV420P10LE => new(1, 1, 2, 1, false),
        AVPixelFormat.AV_PIX_FMT_YUV422P10LE => new(1, 0, 2, 1, false),
        AVPixelFormat.AV_PIX_FMT_YUV444P10LE => new(0, 0, 2, 1, false),
        AVPixelFormat.AV_PIX_FMT_YUV420P12LE => new(1, 1, 2, 0.25f, false),
        AVPixelFormat.AV_PIX_FMT_YUV422P12LE => new(1, 0, 2, 0.25f, false),
        AVPixelFormat.AV_PIX_FMT_YUV444P12LE => new(0, 0, 2, 0.25f, false),
        AVPixelFormat.AV_PIX_FMT_ARGB => new(0, 0, 2, 1, false, 4, 1, 2, 3),
        AVPixelFormat.AV_PIX_FMT_RGBA => new(0, 0, 2, 1, false, 4, 0, 1, 2),
        AVPixelFormat.AV_PIX_FMT_BGRA => new(0, 0, 2, 1, false, 4, 2, 1, 0),
        AVPixelFormat.AV_PIX_FMT_ABGR => new(0, 0, 2, 1, false, 4, 3, 2, 1),
        AVPixelFormat.AV_PIX_FMT_RGB24 => new(0, 0, 2, 1, false, 3, 0, 1, 2),
        AVPixelFormat.AV_PIX_FMT_BGR24 => new(0, 0, 2, 1, false, 3, 2, 1, 0),
        // D3D11VA pictures: luma plane + one plane of U/V pairs; P010 keeps its 10 bits in the high bits of each 16-bit sample
        AVPixelFormat.AV_PIX_FMT_NV12 => new(1, 1, 1, 4, false, Nv: true),
        AVPixelFormat.AV_PIX_FMT_P010LE => new(1, 1, 2, 1f / 64, false, Nv: true),
        _ => null,
    };

    private static readonly AVCodecContext_get_format PickVulkan = (_, list) =>
    {
        for (var p = list; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++) if (*p == AVPixelFormat.AV_PIX_FMT_VULKAN) return *p;
        return list[0];   // the GPU cannot: FFmpeg decodes on the CPU, the pictures then take the CPU conversion
    };

    private readonly string _path;
    private string _used = "";
    private PictureFit? _fit;
    private readonly PictureScaler _scaler = new();
    private ushort* _rgbPlanes;   // packed RGB converted to planar 4:4:4 10 bit (Y, U, V one after the other)
    private int _rgbN;
    private int _decoded;
    // end of the file: read / decoder drained / reader closed, in the log (always on: 3 lines per file, the NUC hang is near the end)
    private const bool TraceEnd = true;
    private static readonly bool TraceFrames = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_MISSED") == "1";
    private long _convTicks;

    public FfmpegVideo(string path, OutputFormat output) : base(output)
    {
        _path = path;
        Start("ffmpeg video", ReadLoop);
    }

    private void ReadLoop()
    {
        var kind = Header(_path).kind;
        // ProRes: FFmpeg's Vulkan ProRes decoder (compute shaders, not the driver's video decoder). H.264 / HEVC / VP9: D3D11VA, the
        // video decoding of Windows (as OBS, browsers, VLC) - FFmpeg's Vulkan video decoding crashed Peter's NUC (Intel UHD, 0.1.0.65:
        // inside avcodec_send_packet at the second IDR picture of AMB.mp4). The pictures are copied to memory and scaled on the GPU.
        var gpu = TestMode == "cpu" || kind != Kind.ProRes ? null : GpuVideo.Get();
        bool d3d = TestMode != "cpu" && kind == Kind.Gpu && D3d11Device() != null;
        if (gpu != null || d3d)
        {
            try { Read(gpu, d3d); return; }
            catch (Exception e)
            {
                Log.Write($"GPU decoding failed on {Path.GetFileName(_path)}, going on with the CPU: {e.Message}");
                lock (_sync) _seekTo = Math.Max(_want, 0);
            }
        }
        try { Read(null, false); }
        catch (Exception e) { Error = "FFmpeg picture failed: " + e.Message; Log.Write(Error + " (" + _path + ")"); }
    }

    private static void Check(int r, string what)
    {
        if (r < 0) throw new InvalidOperationException($"FFmpeg {what} failed ({r})");
    }

    private static readonly object D3dLock = new();
    private static AVBufferRef* _d3d;
    private static bool _d3dFailed;

    /// <summary>One D3D11VA device for all decks (FFmpeg locks its device context itself); null = not available (CPU decoding).</summary>
    private static AVBufferRef* D3d11Device()
    {
        lock (D3dLock)
        {
            if (_d3d != null || _d3dFailed) return _d3d;
            _ = FfmpegAudio.Status;   // sets ffmpeg.RootPath
            AVBufferRef* dev = null;
            int r = ffmpeg.av_hwdevice_ctx_create(&dev, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0);
            if (r < 0) { _d3dFailed = true; Log.Write($"no D3D11VA video decoding ({r}), decoding on the CPU"); return null; }
            _d3d = dev;
            Log.Write("D3D11VA ready: H.264 / HEVC / VP9 decoded by the GPU (Windows video decoding)");
            return _d3d;
        }
    }

    private static readonly AVCodecContext_get_format PickD3d11 = (_, list) =>
    {
        for (var p = list; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++) if (*p == AVPixelFormat.AV_PIX_FMT_D3D11) return *p;
        return list[0];   // the GPU cannot (profile, size): FFmpeg decodes on the CPU
    };

    private void Read(GpuVideo? gpu, bool d3d)
    {
        AVFormatContext* fmt = null;
        AVCodecContext* dec = null;
        AVPacket* pkt = null;
        AVFrame* frame = null, field = null, soft = null;
        GpuVideo.Converter? converter = null;
        Deinterlacer? deint = null;
        try
        {
            Check(ffmpeg.avformat_open_input(&fmt, _path, null, null), "open");
            Check(ffmpeg.avformat_find_stream_info(fmt, null), "stream info");
            int vs = -1;
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                var s = fmt->streams[i];
                if (vs < 0 && s->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && (s->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) == 0) vs = i;
                else s->discard = AVDiscard.AVDISCARD_ALL;
            }
            if (vs < 0) throw new InvalidOperationException("no video stream");
            var st = fmt->streams[vs];
            var rate = st->avg_frame_rate.num > 0 ? st->avg_frame_rate : st->r_frame_rate;
            double srcFps = rate.num > 0 && rate.den > 0 ? rate.num / (double)rate.den : 25;
            // interlaced file on a progressive output: deinterlaced (bwdif); at the field rate (50 pictures/s from 25i) when the output
            // runs at 50/60 - as libVLC did with yadif2x before 0.1.0.59
            bool interlaced = Header(_path).inter && !_out.Interlaced && gpu == null;
            int mul = interlaced && _out.RateN / (double)_out.RateD >= 49 && srcFps < 31 ? 2 : 1;
            _fps = srcFps * mul;
            double tb = ffmpeg.av_q2d(st->time_base);
            long start = st->start_time != ffmpeg.AV_NOPTS_VALUE ? st->start_time : 0;
            bool prores = st->codecpar->codec_id == AVCodecID.AV_CODEC_ID_PRORES;
            if (st->duration > 0 && st->duration != ffmpeg.AV_NOPTS_VALUE) VideoEndMs = (int)(st->duration * tb * 1000);
            else if (fmt->duration > 0) VideoEndMs = (int)(fmt->duration / 1000);

            var codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
            dec = ffmpeg.avcodec_alloc_context3(codec);
            Check(ffmpeg.avcodec_parameters_to_context(dec, st->codecpar), "parameters");
            if (d3d)
            {
                // one picture at a time (FFmpeg's frame threads would only need more GPU surfaces); copied to memory after each picture
                dec->thread_count = 1;
                dec->hw_device_ctx = ffmpeg.av_buffer_ref(D3d11Device());
                dec->get_format = PickD3d11;
                dec->extra_hw_frames = 4;
            }
            else if (gpu != null)
            {
                dec->thread_count = 1;   // see GpuVideo: submits only inside our calls
                dec->hw_device_ctx = ffmpeg.av_buffer_ref(gpu.Device);
                dec->get_format = PickVulkan;
                dec->extra_hw_frames = 4;
                converter = new GpuVideo.Converter(gpu, _out.Width, _out.Height);
            }
            else
            {
                dec->thread_count = Math.Min(16, Environment.ProcessorCount);
                // ProRes: slices (every picture decoded by all threads at once = one picture of delay). Long-GOP codecs (H.264, HEVC,
                // VP9, AV1) only get their speed from frame threads; their delay is covered by the pictures decoded ahead.
                dec->thread_type = prores ? ffmpeg.FF_THREAD_SLICE : ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;
            }
            lock (GpuVideo.Lock) Check(ffmpeg.avcodec_open2(dec, codec, null), "decoder open");
            pkt = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            soft = ffmpeg.av_frame_alloc();
            field = ffmpeg.av_frame_alloc();
            bool eof = false, firstDone = false, flushed = false, drained = false;
            long counted = -1;   // number of the last decoded picture, -1 = after a jump (see below)

            while (!_stop)
            {
                long seek, next, want;
                lock (_sync) { seek = _seekTo; _seekTo = -1; want = _want; }
                if (seek >= 0)
                {
                    // lands on the key frame before the target (intra-only codecs: the picture itself); the pictures up to the target
                    // are decoded and dropped below (number < next)
                    ffmpeg.av_seek_frame(fmt, vs, start + (long)(seek / _fps / tb), ffmpeg.AVSEEK_FLAG_BACKWARD);
                    if (gpu != null) lock (GpuVideo.Lock) ffmpeg.avcodec_flush_buffers(dec);
                    else ffmpeg.avcodec_flush_buffers(dec);
                    deint?.Dispose(); deint = null;   // no fields of before the jump
                    lock (_sync) { _next = seek; ClearForSeek(); }
                    eof = false; flushed = false; drained = false;
                    counted = -1;
                }
                lock (_sync) { next = _next; want = _want; }
                if (next >= want + Ahead) { Thread.Sleep(2); continue; }

                // the next decoded picture; feed packets until one comes out
                int r;
                if (gpu != null) lock (GpuVideo.Lock) r = ffmpeg.avcodec_receive_frame(dec, frame);
                else r = ffmpeg.avcodec_receive_frame(dec, frame);
                if (r == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    if (eof) { Thread.Sleep(2); continue; }
                    if (ffmpeg.av_read_frame(fmt, pkt) < 0)
                    {
                        eof = true;
                        if (TraceEnd) Log.Write($"Video {Path.GetFileName(_path)}: end of the file read after picture {counted}, draining the decoder");
                        if (gpu != null) lock (GpuVideo.Lock) ffmpeg.avcodec_send_packet(dec, null);
                        else ffmpeg.avcodec_send_packet(dec, null);   // the pictures still inside the decoder
                        continue;
                    }
                    if (pkt->stream_index == vs)
                    {
                        int s;
                        bool key = TraceKeys && (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
                        if (key) Log.Write($"Video {Path.GetFileName(_path)}: key packet (pts {pkt->pts}, {pkt->size} bytes) into the decoder, last picture out {counted}");
                        if (gpu != null) lock (GpuVideo.Lock) s = ffmpeg.avcodec_send_packet(dec, pkt);
                        else s = ffmpeg.avcodec_send_packet(dec, pkt);
                        if (key) Log.Write($"Video {Path.GetFileName(_path)}: key packet decoded ({s})");
                        // a damaged packet is skipped (the decoder conceals it), only a broken decoder ends the picture
                        if (s < 0 && s != ffmpeg.AVERROR_INVALIDDATA) Check(s, "decode");
                    }
                    ffmpeg.av_packet_unref(pkt);
                    continue;
                }
                if (r == ffmpeg.AVERROR_EOF)
                {
                    // the last fields still inside the deinterlacer
                    if (deint != null && !flushed)
                    {
                        flushed = true;
                        deint.Flush();
                        while (deint.Pull(field)) { Store(field, field->pts, st, converter, gpu, ref firstDone); ffmpeg.av_frame_unref(field); }
                    }
                    // the exact end: after the last picture
                    if (counted >= 0) VideoEndMs = (int)Math.Round((counted + 1) * 1000.0 / srcFps);
                    if (TraceEnd && !drained) Log.Write($"Video {Path.GetFileName(_path)}: decoder drained, last picture {counted}");
                    drained = true;
                    Thread.Sleep(2); continue;   // waits here for a jump back
                }
                Check(r, "decode");
                if (frame->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
                {
                    // GPU picture -> memory (NV12 / P010), then on as a CPU picture (GPU scaling in Store)
                    Check(ffmpeg.av_hwframe_transfer_data(soft, frame, 0), "copy from the GPU");
                    ffmpeg.av_frame_copy_props(soft, frame);
                    ffmpeg.av_frame_unref(frame);
                    ffmpeg.av_frame_move_ref(frame, soft);
                    _hwDecoded = true;
                }

                // Pictures come in display order: counted on from the first one after a jump (its time stamp gives the number). The time
                // stamps alone are not reliable: a B-frame MKV (Mumford & Sons) labels every 4th picture with the next one's time (0, 80,
                // 80, 120 ms) - numbered by time stamp, a picture was left out and the next shown twice. Only a larger difference (gap in
                // the file, variable rate) moves the count to the time stamp. Numbers here are FILE pictures (srcFps).
                long pts = frame->best_effort_timestamp;
                long byPts = pts == ffmpeg.AV_NOPTS_VALUE ? -1 : (long)Math.Round((pts - start) * tb * srcFps);
                long srcNext = next / mul;
                bool fresh = counted < 0;
                long number = fresh ? (byPts >= 0 ? byPts : srcNext) : counted + 1;
                if (!fresh && byPts >= 0 && Math.Abs(byPts - number) > 2) number = byPts;
                // the first picture of the file is picture 0 even if its time stamp is a little late (edit lists, B-frames)
                if (fresh && !firstDone && next == 0 && number > 0 && number <= 3) number = 0;
                if (!fresh && number > counted + 1) NoteGap((counted + 1) * mul, number * mul);   // the file has no pictures there
                counted = number;
                if (TraceFrames && _decoded < 40) Log.Write($"frame pts {pts} -> number {number} (next {next})");
                if (interlaced)
                {
                    // fields: bwdif gives picture 2n and 2n+1 (field rate) or n (frame rate) as the time stamp
                    if (number * mul + mul - 1 >= next)
                    {
                        deint ??= new Deinterlacer(frame, mul == 2);
                        frame->pts = number;
                        deint.Push(frame);
                        while (deint.Pull(field))
                        {
                            if (field->pts >= next) Store(field, field->pts, st, converter, gpu, ref firstDone);
                            ffmpeg.av_frame_unref(field);
                        }
                    }
                }
                else if (number >= next) Store(frame, number, st, converter, gpu, ref firstDone);   // before a jump target: not kept
                if (gpu != null) lock (GpuVideo.Lock) ffmpeg.av_frame_unref(frame);
                else ffmpeg.av_frame_unref(frame);
            }
        }
        finally
        {
            long tEnd = System.Diagnostics.Stopwatch.GetTimestamp();
            deint?.Dispose();
            FreeSws();
            lock (GpuVideo.Lock)
            {
                if (frame != null) ffmpeg.av_frame_free(&frame);
                if (field != null) ffmpeg.av_frame_free(&field);
                if (soft != null) ffmpeg.av_frame_free(&soft);
                if (dec != null) ffmpeg.avcodec_free_context(&dec);
            }
            converter?.Dispose();
            _scaleConv?.Dispose(); _scaleConv = null;
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (fmt != null) ffmpeg.avformat_close_input(&fmt);
            double closeMs = (System.Diagnostics.Stopwatch.GetTimestamp() - tEnd) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (TraceEnd || closeMs > 200) Log.Write($"Video {Path.GetFileName(_path)}: reader closed in {closeMs:F0} ms");
        }
    }

    /// <summary>Converts a decoded (or deinterlaced) picture into a free slot of the ring as picture <paramref name="number"/>.</summary>
    private void Store(AVFrame* frame, long number, AVStream* st, GpuVideo.Converter? converter, GpuVideo? gpu, ref bool firstDone)
    {
        int slot = WaitForSlot();
        if (slot < 0) return;
        if (_fit is not { } fit || fit.SrcW != frame->width || fit.SrcH != frame->height)
        {
            var sar = frame->sample_aspect_ratio.num > 0 ? frame->sample_aspect_ratio : st->codecpar->sample_aspect_ratio;
            _fit = fit = PictureFit.For(frame->width, frame->height, sar.num, sar.den, _out.Width, _out.Height);
            Log.Write($"Video {Path.GetFileName(_path)}: {ffmpeg.avcodec_get_name(st->codecpar->codec_id)} {(AVPixelFormat)frame->format} " +
                $"{fit.SrcW}x{fit.SrcH} -> {fit.FW}x{fit.FH} at {fit.X0},{fit.Y0} in {_out.Width}x{_out.Height}, {_fps:0.###} fps");
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (frame->format == (int)AVPixelFormat.AV_PIX_FMT_VULKAN && NoGpuConvert) _used = "GPU decode only (test, no picture)";
        else if (frame->format == (int)AVPixelFormat.AV_PIX_FMT_VULKAN) { converter!.ToUyvy(frame, _slot[slot], fit); _used = "GPU"; }
        else if (gpu != null) throw new InvalidOperationException("the GPU does not decode this file (" + (AVPixelFormat)frame->format + ")");
        else
        {
            if (Describe((AVPixelFormat)frame->format) == null) frame = Convert444(frame);
            var sf = Describe((AVPixelFormat)frame->format) ?? throw new InvalidOperationException("picture format " + (AVPixelFormat)frame->format + " not converted");
            if (frame->color_range == AVColorRange.AVCOL_RANGE_JPEG && sf.RgbBpp == 0) sf = sf with { Full = true };
            string dec = _hwDecoded ? "GPU decode (D3D11VA)" : "CPU decode";
            if (fit.Same && CanCopy(sf)) { CpuCopy(frame, (byte*)_slot[slot], sf); _used = dec + ", CPU copy"; }
            else if (sf.RgbBpp == 0 && ScaleOnGpu() is { } sc)
            {
                try
                {
                    sc.PlanarToUyvy(frame->data[0], frame->data[1], frame->data[2], frame->linesize[0], frame->linesize[1], frame->linesize[2],
                        frame->width, frame->height, sf.CwShift, sf.ChShift, sf.Bytes, sf.Mul, sf.Full, sf.Nv, _slot[slot], fit);
                    _used = dec + ", GPU scaling";
                }
                catch (Exception e)
                {
                    Log.Write($"GPU scaling failed on {Path.GetFileName(_path)}, scaling on the CPU: {e.Message}");
                    _scaleConv?.Dispose(); _scaleConv = null; _scaleFailed = true;
                    CpuScale(frame, slot, fit, sf); _used = dec + ", CPU scaling";
                }
            }
            else { CpuScale(frame, slot, fit, sf); _used = dec + ", CPU scaling"; }
        }
        _convTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        lock (_sync) { _slotFrame[slot] = number; _next = number + 1; }
        _decoded++;
        if (number == 0 && !firstDone) { firstDone = true; RaiseFirstPicture(); }
    }

    private bool _hwDecoded;   // pictures came from D3D11VA (for the log)

    /// <summary>CPU scaling; NV12 / P010 (interleaved chroma, from D3D11VA) first to planar 4:4:4 by swscale.</summary>
    private void CpuScale(AVFrame* frame, int slot, PictureFit fit, SrcFormat sf)
    {
        if (sf.Nv) { frame = Convert444(frame); sf = Describe((AVPixelFormat)frame->format)!; }
        CpuConvert(frame, (byte*)_slot[slot], fit, sf);
    }

    private GpuVideo.Converter? _scaleConv;   // GPU scaling of CPU-decoded pictures (made at the first scaled picture, per Read)
    private bool _scaleFailed;
    // CUEPLAYER_TEST_NOCONVERT=1: GPU-decoded pictures are not converted (the slot keeps old content) - tells a crash inside FFmpeg /
    // the driver's decoder from one in our GPU conversion (NUC 0.1.0.64: crash at the second IDR picture of AMB.mp4)
    private static readonly bool NoGpuConvert = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_NOCONVERT") == "1";
    // CUEPLAYER_TEST_KEYS=1: every key-frame packet is logged before and after it goes into the decoder
    private static readonly bool TraceKeys = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_KEYS") == "1";
    private static readonly bool NoGpuScale = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_GPUSCALE") == "off";

    /// <summary>The converter for scaling CPU pictures on the GPU; null = no GPU / switched off / failed before (CPU scaling).</summary>
    private GpuVideo.Converter? ScaleOnGpu()
    {
        if (_scaleConv != null) return _scaleConv;
        if (_scaleFailed || NoGpuScale || TestMode == "cpu") return null;
        var g = GpuVideo.Get();
        if (g == null) { _scaleFailed = true; return null; }
        try { _scaleConv = new GpuVideo.Converter(g, _out.Width, _out.Height); }
        catch (Exception e) { _scaleFailed = true; Log.Write("GPU scaling not available: " + e.Message); }
        return _scaleConv;
    }

    private SwsContext* _sws;
    private AVFrame* _swsOut;
    private (int w, int h, int fmt) _swsKey;

    /// <summary>
    /// A picture format the conversion does not know (DV 4:1:1, grey, palette, 16 bit RGB ...) -> planar 4:4:4 10 bit by swscale
    /// (RGB with BT.709, limited range; YUV keeps its values). Before 0.1.0.59 libVLC showed such files.
    /// </summary>
    private AVFrame* Convert444(AVFrame* f)
    {
        var key = (f->width, f->height, f->format);
        if (_sws == null || _swsKey != key)
        {
            FreeSws();
            _sws = ffmpeg.sws_getContext(f->width, f->height, (AVPixelFormat)f->format, f->width, f->height, AVPixelFormat.AV_PIX_FMT_YUV444P10LE, (int)SwsFlags.SWS_BICUBIC, null, null, null);
            if (_sws == null) throw new InvalidOperationException("swscale cannot convert " + (AVPixelFormat)f->format);
            int* coef = ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
            var bt709 = new int_array4();
            for (uint i = 0; i < 4; i++) bt709[i] = coef[i];
            int srcFull = f->color_range == AVColorRange.AVCOL_RANGE_JPEG || (AVPixelFormat)f->format is AVPixelFormat.AV_PIX_FMT_PAL8 or AVPixelFormat.AV_PIX_FMT_GRAY8 ? 1 : 0;
            ffmpeg.sws_setColorspaceDetails(_sws, bt709, srcFull, bt709, 0, 0, 1 << 16, 1 << 16);
            _swsOut = ffmpeg.av_frame_alloc();
            _swsOut->width = f->width; _swsOut->height = f->height; _swsOut->format = (int)AVPixelFormat.AV_PIX_FMT_YUV444P10LE;
            Check(ffmpeg.av_frame_get_buffer(_swsOut, 32), "picture buffer");
            _swsKey = key;
            Log.Write($"Video {Path.GetFileName(_path)}: {(AVPixelFormat)f->format} converted by swscale");
        }
        ffmpeg.sws_scale(_sws, f->data, f->linesize, 0, f->height, _swsOut->data, _swsOut->linesize);
        _swsOut->sample_aspect_ratio = f->sample_aspect_ratio;
        _swsOut->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        return _swsOut;
    }

    private void FreeSws()
    {
        if (_sws != null) { ffmpeg.sws_freeContext(_sws); _sws = null; }
        if (_swsOut != null) { var o = _swsOut; ffmpeg.av_frame_free(&o); _swsOut = null; }
    }

    /// <summary>
    /// FFmpeg's bwdif deinterlacer (libavfilter, LGPL; slice threads). Input time stamps are the file picture numbers (time base 1/1);
    /// out come pictures numbered 2n / 2n+1 (one per field) or n (one per frame). Made per jump (no fields of before it).
    /// </summary>
    private sealed class Deinterlacer : IDisposable
    {
        private AVFilterGraph* _graph;
        private AVFilterContext* _src, _sink;

        private readonly bool _perField;

        public Deinterlacer(AVFrame* first, bool perField)
        {
            _perField = perField;
            _graph = ffmpeg.avfilter_graph_alloc();
            var sar = first->sample_aspect_ratio.num > 0 ? first->sample_aspect_ratio : new AVRational { num = 1, den = 1 };
            string args = $"video_size={first->width}x{first->height}:pix_fmt={first->format}:time_base=1/1:pixel_aspect={sar.num}/{sar.den}";
            AVFilterContext* src = null, bw = null, sink = null;
            Chk(ffmpeg.avfilter_graph_create_filter(&src, ffmpeg.avfilter_get_by_name("buffer"), "in", args, null, _graph), "buffer");
            Chk(ffmpeg.avfilter_graph_create_filter(&bw, ffmpeg.avfilter_get_by_name("bwdif"), "deint", perField ? "mode=send_field:parity=auto:deint=all" : "mode=send_frame:parity=auto:deint=all", null, _graph), "bwdif");
            Chk(ffmpeg.avfilter_graph_create_filter(&sink, ffmpeg.avfilter_get_by_name("buffersink"), "out", null, null, _graph), "buffersink");
            Chk(ffmpeg.avfilter_link(src, 0, bw, 0), "link");
            Chk(ffmpeg.avfilter_link(bw, 0, sink, 0), "link");
            Chk(ffmpeg.avfilter_graph_config(_graph, null), "graph");
            _src = src; _sink = sink;
        }

        private static void Chk(int r, string what) { if (r < 0) throw new InvalidOperationException($"deinterlacer {what} failed ({r})"); }

        public void Push(AVFrame* f) => Chk(ffmpeg.av_buffersrc_add_frame_flags(_src, f, 8 /* AV_BUFFERSRC_FLAG_KEEP_REF */), "push");
        public void Flush() => ffmpeg.av_buffersrc_add_frame_flags(_src, null, 0);
        /// <summary>
        /// A deinterlaced picture; its pts is turned into the OUTPUT picture number (2n / 2n+1 per field, n per frame). bwdif halves the
        /// time base in BOTH modes, so in frame mode its pts is 2n - taken as is, a 25p output counted twice as fast as the pictures came
        /// and stood still (Peter's NUC, 2160p25, 2026-12-05: 19 pictures decoded in a minute).
        /// </summary>
        public bool Pull(AVFrame* f)
        {
            if (ffmpeg.av_buffersink_get_frame(_sink, f) < 0) return false;
            var tb = ffmpeg.av_buffersink_get_time_base(_sink);   // input time base 1/1 = source picture numbers
            if (f->pts != ffmpeg.AV_NOPTS_VALUE && tb.den > 0)
                f->pts = (long)Math.Round(f->pts * (double)tb.num / tb.den * (_perField ? 2 : 1));
            return true;
        }

        public void Dispose()
        {
            if (_graph == null) return;
            var g = _graph;
            ffmpeg.avfilter_graph_free(&g);
            _graph = null;
        }
    }

    /// <summary>A free slot, or one whose picture the output has passed. -1 = a jump or the end was asked meanwhile.</summary>
    private int WaitForSlot()
    {
        while (!_stop)
        {
            lock (_sync)
            {
                if (_seekTo >= 0) return -1;
                int slot = -1;
                long oldest = long.MaxValue;
                for (int i = 0; i < Slots; i++)
                {
                    if (i == _pinned) continue;
                    if (_slotFrame[i] < 0) { slot = i; break; }
                    if (_slotFrame[i] < oldest && _slotFrame[i] < _want) { oldest = _slotFrame[i]; slot = i; }
                }
                if (slot >= 0) { _slotFrame[slot] = -1; return slot; }
            }
            Thread.Sleep(2);
        }
        return -1;
    }

    private static ParallelOptions Rows => PictureScaler.Rows;

    /// <summary>Planar YUV with half-width chroma, limited range, at the output size: plain copy without filtering.</summary>
    private static bool CanCopy(SrcFormat sf) => sf.RgbBpp == 0 && sf.CwShift == 1 && !sf.Full && !sf.Nv;

    /// <summary>
    /// Planar YUV 4:2:0 / 4:2:2, 8-12 bit, at the output size -> UYVY 8 bit, rows in parallel (SSE2 / AVX2). 4:2:0 takes the chroma row
    /// of the row pair (no vertical filter).
    /// </summary>
    private void CpuCopy(AVFrame* s, byte* dst, SrcFormat sf)
    {
        int w = _out.Width, h = _out.Height, chs = sf.ChShift;
        byte shift = (byte)(sf.Bytes == 1 ? 0 : sf.Mul == 1 ? 2 : 4);
        byte* y0 = s->data[0], u0 = s->data[1], v0 = s->data[2];
        int ly = s->linesize[0], lu = s->linesize[1], lv = s->linesize[2];
        // at most 8 threads: all cores waited for thread pool threads at the start
        if (sf.Bytes == 1) Parallel.For(0, h, Rows, Row8); else Parallel.For(0, h, Rows, Row16);

        // fully optimised from the first call: tier-0 code made the first ~0.5 s too slow (pictures missed at the start)
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void Row8(int row)
        {
            byte* y = y0 + (long)row * ly, u = u0 + (long)(row >> chs) * lu, v = v0 + (long)(row >> chs) * lv;
            byte* d = dst + (long)row * w * 2;
            int x = 0;
            if (Sse2.IsSupported)
                for (; x + 16 <= w; x += 16)   // 16 luma, 8 u, 8 v -> 32 bytes UYVY
                {
                    var yy = Sse2.LoadVector128(y + x);
                    var uu = Sse2.LoadScalarVector128((ulong*)(u + x / 2)).AsByte();
                    var vv = Sse2.LoadScalarVector128((ulong*)(v + x / 2)).AsByte();
                    var uv = Sse2.UnpackLow(uu, vv);                 // u0 v0 u1 v1 ...
                    Sse2.Store(d + x * 2, Sse2.UnpackLow(uv, yy));   // u0 y0 v0 y1 ...
                    Sse2.Store(d + x * 2 + 16, Sse2.UnpackHigh(uv, yy));
                }
            for (; x + 2 <= w; x += 2)
            {
                d[x * 2] = u[x / 2];
                d[x * 2 + 1] = y[x];
                d[x * 2 + 2] = v[x / 2];
                d[x * 2 + 3] = y[x + 1];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void Row16(int row)
        {
            ushort* y = (ushort*)(y0 + (long)row * ly), u = (ushort*)(u0 + (long)(row >> chs) * lu), v = (ushort*)(v0 + (long)(row >> chs) * lv);
            byte* d = dst + (long)row * w * 2;
            int x = 0;
            if (Avx2.IsSupported)
            {
                var max = Vector256.Create((ushort)255);
                var sh = Vector128.CreateScalar((ulong)shift).AsUInt16();   // shift count in a register (10 or 12 bit)
                for (; x + 16 <= w; x += 16)   // one Vector256 = 16 luma values
                {
                    var yy = Avx2.Min(Avx2.ShiftRightLogical(Avx.LoadVector256(y + x), sh), max);
                    var uu = Sse2.LoadVector128(u + x / 2);
                    var vv = Sse2.LoadVector128(v + x / 2);
                    var uv = Avx2.Min(Avx2.ShiftRightLogical(Vector256.Create(Sse2.UnpackLow(uu, vv), Sse2.UnpackHigh(uu, vv)), sh), max);
                    Avx.Store((ushort*)(d + x * 2), Avx2.Or(uv, Avx2.ShiftLeftLogical(yy, 8)));
                }
            }
            for (; x + 2 <= w; x += 2)
            {
                d[x * 2] = (byte)Math.Min(u[x / 2] >> shift, 255);
                d[x * 2 + 1] = (byte)Math.Min(y[x] >> shift, 255);
                d[x * 2 + 2] = (byte)Math.Min(v[x / 2] >> shift, 255);
                d[x * 2 + 3] = (byte)Math.Min(y[x + 1] >> shift, 255);
            }
        }
    }

    /// <summary>Any described picture format -> UYVY 8 bit at the output size (fitted, tent filter as in the shader).</summary>
    private void CpuConvert(AVFrame* s, byte* dst, PictureFit fit, SrcFormat sf)
    {
        var pf = (AVPixelFormat)s->format;
        byte* p0 = s->data[0], p1 = s->data[1], p2 = s->data[2];
        int l0 = s->linesize[0], l1 = s->linesize[1], l2 = s->linesize[2];
        if (sf.RgbBpp > 0)
        {
            RgbToPlanes(s, sf);
            int n = fit.SrcW * fit.SrcH;
            p0 = (byte*)_rgbPlanes; p1 = (byte*)(_rgbPlanes + n); p2 = (byte*)(_rgbPlanes + 2 * n);
            l0 = l1 = l2 = fit.SrcW * 2;
        }
        _scaler.Scale(p0, p1, p2, l0, l1, l2, sf, dst, fit, _out.Width, _out.Height);
    }

    /// <summary>Packed RGB (8 bit) -> planar 4:4:4 10 bit limited range BT.709 in <see cref="_rgbPlanes"/>.</summary>
    private void RgbToPlanes(AVFrame* s, SrcFormat sf)
    {
        int w = s->width, h = s->height, n = w * h;
        if (_rgbN != n) { NativeMemory.Free(_rgbPlanes); _rgbPlanes = (ushort*)NativeMemory.Alloc((nuint)n * 3, sizeof(ushort)); _rgbN = n; }
        byte* src = s->data[0];
        int ls = s->linesize[0];
        ushort* py = _rgbPlanes, pu = _rgbPlanes + n, pv = _rgbPlanes + 2 * n;
        Parallel.For(0, h, Rows, Row);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void Row(int row)
        {
            byte* p = src + (long)row * ls;
            ushort* y = py + row * w, u = pu + row * w, v = pv + row * w;
            for (int x = 0; x < w; x++, p += sf.RgbBpp)
            {
                float r = p[sf.R], g = p[sf.G], b = p[sf.B];
                // BT.709, limited range, 10 bit (= 8 bit values x 4)
                y[x] = (ushort)(64f + 0.7304f * r + 2.4568f * g + 0.2480f * b + 0.5f);
                u[x] = (ushort)(512f - 0.4026f * r - 1.3542f * g + 1.7568f * b + 0.5f);
                v[x] = (ushort)(512f + 1.7568f * r - 1.5958f * g - 0.1610f * b + 0.5f);
            }
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_rgbPlanes != null) { NativeMemory.Free(_rgbPlanes); _rgbPlanes = null; }
        Log.Write($"Video {Path.GetFileName(_path)}: {_used} decoded {_decoded}, shown {NewPictures}, missed {Missed}, repeated {Repeated}, convert {(_decoded > 0 ? _convTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _decoded : 0):F1} ms/picture");
    }
}

/// <summary>Where a picture of SrcW x SrcH lands in the output: fitted with its pixel aspect, centred, black bars (X0 and FW even).</summary>
internal readonly record struct PictureFit(int SrcW, int SrcH, int X0, int Y0, int FW, int FH)
{
    public bool Same => FW == SrcW && FH == SrcH && X0 == 0 && Y0 == 0;

    public static PictureFit For(int w, int h, int sarNum, int sarDen, int outW, int outH)
    {
        double dispW = sarNum > 0 && sarDen > 0 ? w * (double)sarNum / sarDen : w;
        double scale = Math.Min(outW / dispW, outH / (double)h);
        int fw = Math.Min(outW, (int)Math.Round(dispW * scale)) & ~1, fh = Math.Min(outH, (int)Math.Round(h * scale));
        // within 2 pixels of the full size (rounding, 1:1 square pixels): fill exactly
        if (outW - fw <= 2) fw = outW;
        if (outH - fh <= 2) fh = outH;
        return new PictureFit(w, h, ((outW - fw) / 2) & ~1, (outH - fh) / 2, fw, fh);
    }
}