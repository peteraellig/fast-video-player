using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace CuePlayer;

/// <summary>
/// The picture of a VMX file (vMix recordings, fourcc VMX1; FFmpeg cannot decode it). This reads the video packets with FFmpeg, decodes
/// them with libvmx (intra-only, ~1.3 ms per 1080 picture) into a small ring at the output size, and hands out the picture that belongs
/// to the deck's play position. The sound comes from FfmpegAudio like for any file.
/// </summary>
internal sealed unsafe class VmxVideo : RingVideo
{
    private const uint TagVmx1 = 0x31584D56;   // 'V' 'M' 'X' '1'

    /// <summary>Does the file's first video stream use VMX? (FFmpeg reads the header only.)</summary>
    public static bool IsVmx(string path)
    {
        _ = FfmpegAudio.Status;   // sets ffmpeg.RootPath
        if (!FfmpegAudio.Available) return false;
        AVFormatContext* fmt = null;
        try
        {
            if (ffmpeg.avformat_open_input(&fmt, path, null, null) < 0) return false;
            if (ffmpeg.avformat_find_stream_info(fmt, null) < 0) return false;
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                var p = fmt->streams[i]->codecpar;
                if (p->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO) return p->codec_tag == TagVmx1 || p->codec_id == AVCodecID.AV_CODEC_ID_VMIX;
            }
            return false;
        }
        catch { return false; }
        finally { if (fmt != null) ffmpeg.avformat_close_input(&fmt); }
    }

    /// <summary>Thumbnail of a VMX file: its first picture decoded by libvmx, scaled to the thumbnail size.</summary>
    public static bool Thumb(string path, string name)
    {
        _ = FfmpegAudio.Status;
        AVFormatContext* fmt = null;
        AVPacket* pkt = null;
        IntPtr vmx = IntPtr.Zero, buf = IntPtr.Zero;
        try
        {
            if (ffmpeg.avformat_open_input(&fmt, path, null, null) < 0) return false;
            ffmpeg.avformat_find_stream_info(fmt, null);
            int vs = -1;
            for (int i = 0; i < fmt->nb_streams; i++)
                if (vs < 0 && fmt->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO) vs = i; else fmt->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
            if (vs < 0) return false;
            int w = fmt->streams[vs]->codecpar->width, h = fmt->streams[vs]->codecpar->height;
            vmx = VmxNative.VMX_Create(new VmxNative.VmxSize { Width = w, Height = h }, VmxNative.ProfileDefault, VmxNative.ColorSpaceBt709);
            if (vmx == IntPtr.Zero) return false;
            buf = Marshal.AllocHGlobal(w * h * 2);
            pkt = ffmpeg.av_packet_alloc();
            while (ffmpeg.av_read_frame(fmt, pkt) >= 0)
            {
                if (pkt->stream_index != vs) { ffmpeg.av_packet_unref(pkt); continue; }
                bool ok = VmxNative.VMX_LoadFrom(vmx, pkt->data, pkt->size) == 0 && VmxNative.VMX_DecodeUYVY(vmx, (byte*)buf, w * 2) == 0;
                ffmpeg.av_packet_unref(pkt);
                return ok && Thumbs.SaveUyvyScaled(buf, w, h, name);
            }
            return false;
        }
        catch { return false; }
        finally
        {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (vmx != IntPtr.Zero) VmxNative.VMX_Destroy(vmx);
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            if (fmt != null) ffmpeg.avformat_close_input(&fmt);
        }
    }

    private readonly string _path;

    public VmxVideo(string path, OutputFormat output) : base(output)
    {
        _path = path;
        Start("vmx video", ReadLoop);
    }

    private void ReadLoop()
    {
        AVFormatContext* fmt = null;
        AVPacket* pkt = null;
        IntPtr vmx = IntPtr.Zero, decoded = IntPtr.Zero;
        try
        {
            if (ffmpeg.avformat_open_input(&fmt, _path, null, null) < 0) { Error = "FFmpeg cannot open the file"; return; }
            ffmpeg.avformat_find_stream_info(fmt, null);
            int vs = -1;
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                if (vs < 0 && fmt->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO) vs = i;
                else fmt->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
            }
            if (vs < 0) { Error = "no video stream"; return; }
            var st = fmt->streams[vs];
            int w = st->codecpar->width, h = st->codecpar->height;
            var rate = st->avg_frame_rate.num > 0 ? st->avg_frame_rate : st->r_frame_rate;
            if (rate.num > 0 && rate.den > 0) _fps = rate.num / (double)rate.den;
            double tb = ffmpeg.av_q2d(st->time_base);
            if (st->duration > 0 && st->duration != ffmpeg.AV_NOPTS_VALUE) VideoEndMs = (int)(st->duration * tb * 1000);
            else if (fmt->duration > 0) VideoEndMs = (int)(fmt->duration / 1000);
            vmx =VmxNative.VMX_Create(new VmxNative.VmxSize { Width = w, Height = h }, VmxNative.ProfileDefault, VmxNative.ColorSpaceBt709);
            if (vmx == IntPtr.Zero) { Error = "libvmx could not start"; return; }
            bool same = w == _out.Width && h == _out.Height;
            if (!same) decoded = Marshal.AllocHGlobal(w * h * 2);
            pkt = ffmpeg.av_packet_alloc();
            bool eof = false, firstDone = false;

            while (!_stop)
            {
                long seek, want;
                lock (_sync) { seek = _seekTo; _seekTo = -1; want = _want; }
                if (seek >= 0)
                {
                    // intra-only codec: every packet is a picture of its own, so a jump needs no key frame search
                    ffmpeg.av_seek_frame(fmt, vs, (long)(seek / _fps / tb), ffmpeg.AVSEEK_FLAG_BACKWARD);
                    lock (_sync) { _next = seek; ClearForSeek(); }
                    eof = false;
                }

                long next; lock (_sync) next = _next;
                if (eof || next >= want + Ahead) { Thread.Sleep(2); continue; }

                if (ffmpeg.av_read_frame(fmt, pkt) < 0)
                {
                    eof = true;
                    if (next > 0) VideoEndMs = (int)Math.Round(next * 1000.0 / _fps);   // the exact end: after the last picture
                    continue;
                }
                if (pkt->stream_index != vs) { ffmpeg.av_packet_unref(pkt); continue; }
                long pts = pkt->pts != ffmpeg.AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
                long frame = pts == ffmpeg.AV_NOPTS_VALUE ? next : (long)Math.Round(pts * tb * _fps);
                if (frame < next) { ffmpeg.av_packet_unref(pkt); continue; }   // before the jump target (seek lands a little early)

                // a slot that is free or holds a picture the output has passed (never the pinned one)
                int slot = -1;
                lock (_sync)
                {
                    long oldest = long.MaxValue;
                    for (int i = 0; i < Slots; i++)
                    {
                        if (i == _pinned) continue;
                        if (_slotFrame[i] < 0) { slot = i; break; }
                        if (_slotFrame[i] < oldest && _slotFrame[i] < _want) { oldest = _slotFrame[i]; slot = i; }
                    }
                    if (slot >= 0) _slotFrame[slot] = -1;
                }
                if (slot < 0) { ffmpeg.av_packet_unref(pkt); Thread.Sleep(2); lock (_sync) _seekTo = Math.Max(frame, _want); continue; }

                IntPtr dst = same ? _slot[slot] : decoded;
                int e1 = VmxNative.VMX_LoadFrom(vmx, pkt->data, pkt->size);
                int e2 = e1 == 0 ? VmxNative.VMX_DecodeUYVY(vmx, (byte*)dst, w * 2) : e1;
                ffmpeg.av_packet_unref(pkt);
                if (e2 != 0) { Error ??= $"libvmx error {e2} at picture {frame}"; continue; }
                if (!same) Fit((byte*)decoded, w, h, (byte*)_slot[slot]);
                lock (_sync) { _slotFrame[slot] = frame; _next = frame + 1; }
                if (frame == 0 && !firstDone) { firstDone = true; RaiseFirstPicture(); }
            }
        }
        catch (Exception e) { Error = "VMX picture failed: " + e.Message; }
        finally
        {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (vmx != IntPtr.Zero) VmxNative.VMX_Destroy(vmx);
            if (decoded != IntPtr.Zero) Marshal.FreeHGlobal(decoded);
            if (_planes != null) { NativeMemory.Free(_planes); _planes = null; }
            if (fmt != null) ffmpeg.avformat_close_input(&fmt);
            if (Error != null) Log.Write($"vmx {Path.GetFileName(_path)}: {Error}");
        }
    }

    private static readonly FfmpegVideo.SrcFormat Planar422 = new(1, 0, 1, 4, false);
    private readonly PictureScaler _scaler = new();
    private byte* _planes;   // the decoded UYVY split into Y, U, V (8 bit 4:2:2) for the scaler

    /// <summary>
    /// Another picture size than the output: fitted with bars, tent filter on all cores (PictureScaler, as for FFmpeg pictures).
    /// Before 0.1.0.56 it was nearest pixel pair on one core - HD VMX on a UHD output fell behind (pictures missed, late start).
    /// </summary>
    private void Fit(byte* src, int w, int h, byte* dst)
    {
        int cw = w / 2;
        if (_planes == null) _planes = (byte*)NativeMemory.Alloc((nuint)(w * h * 2));
        byte* py = _planes, pu = _planes + w * h, pv = pu + cw * h;
        Parallel.For(0, h, PictureScaler.Rows, Split);
        _scaler.Scale(py, pu, pv, w, cw, cw, Planar422, dst, PictureFit.For(w, h, 1, 1, _out.Width, _out.Height), _out.Width, _out.Height);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        void Split(int row)
        {
            byte* s = src + (long)row * w * 2, y = py + (long)row * w, u = pu + (long)row * cw, v = pv + (long)row * cw;
            for (int x = 0; x < cw; x++, s += 4) { u[x] = s[0]; y[2 * x] = s[1]; v[x] = s[2]; y[2 * x + 1] = s[3]; }
        }
    }
}
