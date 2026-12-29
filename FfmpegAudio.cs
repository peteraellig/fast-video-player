using FFmpeg.AutoGen;

namespace CuePlayer;

/// <summary>
/// The sound of a cue, read with FFmpeg: all audio tracks of the file together (up to 16 channels in total, counted across the tracks, in
/// file order), decoded into a ring buffer indexed by their timestamps (48 kHz samples from the start of the file). Tracks at other rates
/// are resampled to 48 kHz. The output thread takes the samples at the deck's play position, so the sound follows play, pause, jumps and
/// Last 10 s. Since 0.1.0.59 every cue's sound comes from here (libVLC is gone).
/// </summary>
internal sealed unsafe class FfmpegAudio : IDisposable
{
    public const int Rate = 48000;
    private const int RingSamples = Rate * 8, AheadSamples = Rate * 3, ResyncSamples = Rate / 20;   // 8 s ring, 3 s read ahead, 50 ms

    public static bool Available { get; }
    public static string Status { get; } = "not loaded";

    static FfmpegAudio()
    {
        try
        {
            ffmpeg.RootPath = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
            Status = "FFmpeg " + ffmpeg.av_version_info();
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_FATAL);   // no notes such as "non-interleaved AVI" or MXF "local tag with 0 size" (we check the return codes)
            Available = true;
        }
        catch (Exception e) { Status = "FFmpeg not available: " + e.Message; }
    }

    public int Channels { get; }
    /// <summary>Channels the opened file really has (0 = not open yet): a cue can be loaded before its tracks are known, Channels is then the maximum.</summary>
    public volatile int Found;
    public int Resyncs, Underruns, Seeks;   // diagnostics (test mode prints them)
    public long LastResyncOff;              // ms the sound was off the picture at the last resync (+ = ahead)
    public string? Error { get; private set; }
    /// <summary>Length of the sound in ms: from the file header, exact once the end has been read; -1 = not known.</summary>
    public volatile int EndMs = -1;

    private readonly string _path;
    private readonly float[][] _ring;
    private readonly object _sync = new();
    private long _start, _end;                 // decoded range (absolute samples), guarded by _sync
    private long[] _streamEnd = [];            // per used stream
    private long _cursor = long.MinValue;      // next sample the output takes
    private long _seekTarget = -1;             // asked by the output thread, done by the reader thread
    private bool _eof, _opened;
    private readonly Thread _thread;
    private volatile bool _stop;

    public FfmpegAudio(string path, int channels)
    {
        _path = path;
        Channels = Math.Clamp(channels, 1, Deck.MaxChannels);
        _ring = new float[Channels][];
        for (int c = 0; c < Channels; c++) _ring[c] = new float[RingSamples];
        _thread = new Thread(ReadLoop) { IsBackground = true, Name = "ffmpeg audio", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>
    /// The sound at <paramref name="ms"/> is decoded (or there is none to wait for: error, end of file). The deck starts its clock
    /// only then - else the first part of the sound was skipped while the reader filled the ring.
    /// </summary>
    public bool ReadyAt(long ms)
    {
        if (Error != null) return true;
        long s = ms * Rate / 1000;
        lock (_sync)
        {
            if (!_opened) return false;
            if (_start <= s && _end >= s + Rate / 5) return true;
            // outside what is decoded (a jump while the clock waits - Mix is not called then): the reader goes there now
            if ((s < _start || s > _end + Rate / 2) && _seekTarget < 0) { _seekTarget = s; _cursor = long.MinValue; Seeks++; return false; }
            return _eof && s >= _end;
        }
    }

    private sealed class Track
    {
        public int Stream; public AVCodecContext* Ctx; public int FirstChannel; public int Channels; public AVRational TimeBase; public int Slot;
        public SwrContext* Swr;          // other rate than 48 kHz: resampled (made at the first frame)
        public long NextPos = long.MinValue;
        public float[][] Buf = [];
    }

    private void ReadLoop()
    {
        AVFormatContext* fmt = null;
        var tracks = new List<Track>();
        AVPacket* pkt = null;
        AVFrame* frame = null;
        try
        {
            if (ffmpeg.avformat_open_input(&fmt, _path, null, null) < 0) { Error = "FFmpeg cannot open the file"; return; }
            if (ffmpeg.avformat_find_stream_info(fmt, null) < 0) { Error = "FFmpeg cannot read the streams"; return; }
            if (fmt->duration > 0) EndMs = (int)(fmt->duration / 1000);
            int ch = 0;
            var byStream = new Dictionary<int, Track>();
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                var st = fmt->streams[i];
                if (st->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO || ch >= Channels) { st->discard = AVDiscard.AVDISCARD_ALL; continue; }
                var codec = ffmpeg.avcodec_find_decoder(st->codecpar->codec_id);
                if (codec == null) { st->discard = AVDiscard.AVDISCARD_ALL; continue; }
                var ctx = ffmpeg.avcodec_alloc_context3(codec);
                ffmpeg.avcodec_parameters_to_context(ctx, st->codecpar);
                if (ffmpeg.avcodec_open2(ctx, codec, null) < 0) { ffmpeg.avcodec_free_context(&ctx); st->discard = AVDiscard.AVDISCARD_ALL; continue; }
                int n = Math.Min(Math.Max(1, st->codecpar->ch_layout.nb_channels), Channels - ch);
                var t = new Track { Stream = i, Ctx = ctx, FirstChannel = ch, Channels = n, TimeBase = st->time_base, Slot = tracks.Count };
                tracks.Add(t);
                byStream[i] = t;
                ch += n;
            }
            if (tracks.Count == 0) { Error ??= "no audio track FFmpeg can decode"; return; }
            Found = ch;
            lock (_sync) { _streamEnd = new long[tracks.Count]; _opened = true; }
            double startSec = fmt->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : fmt->start_time / (double)ffmpeg.AV_TIME_BASE;
            pkt = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();

            while (!_stop)
            {
                long target;
                lock (_sync) { target = _seekTarget; _seekTarget = -1; }
                if (target >= 0)
                {
                    long ts = (long)((startSec + target / (double)Rate - 0.1) * ffmpeg.AV_TIME_BASE);
                    ffmpeg.av_seek_frame(fmt, -1, Math.Max(0, ts), ffmpeg.AVSEEK_FLAG_BACKWARD);
                    foreach (var t in tracks)
                    {
                        ffmpeg.avcodec_flush_buffers(t.Ctx);
                        t.NextPos = long.MinValue;
                        if (t.Swr != null) { var s = t.Swr; ffmpeg.swr_free(&s); t.Swr = null; }   // no samples of before the jump
                    }
                    lock (_sync) { _start = _end = target; Array.Fill(_streamEnd, target); _eof = false; }
                }

                bool full, eof;
                lock (_sync) { full = _end - Math.Max(_cursor, _start) > AheadSamples || _end - _start > RingSamples - Rate; eof = _eof; }
                if (full || eof) { Thread.Sleep(10); continue; }

                int r = ffmpeg.av_read_frame(fmt, pkt);
                if (r < 0)
                {
                    // the exact end: the last decoded sample of the longest track
                    lock (_sync)
                    {
                        _eof = true;
                        long last = 0;
                        foreach (var e in _streamEnd) last = Math.Max(last, e);
                        if (last > 0) EndMs = (int)(last * 1000 / Rate);
                        // shorter tracks: silence after their end (the ring still holds old sound there)
                        foreach (var t in tracks)
                            for (long s = Math.Max(_streamEnd[t.Slot], _start); s < last && s < _start + RingSamples; s++)
                                for (int c = 0; c < t.Channels; c++) _ring[t.FirstChannel + c][(int)(s % RingSamples)] = 0;
                        _end = Math.Max(_end, last);
                    }
                    continue;
                }
                if (!byStream.TryGetValue(pkt->stream_index, out var tr)) { ffmpeg.av_packet_unref(pkt); continue; }
                ffmpeg.avcodec_send_packet(tr.Ctx, pkt);
                ffmpeg.av_packet_unref(pkt);
                while (ffmpeg.avcodec_receive_frame(tr.Ctx, frame) == 0)
                {
                    long pts = frame->best_effort_timestamp;
                    if (pts != ffmpeg.AV_NOPTS_VALUE)
                    {
                        long pos = (long)Math.Round((pts * ffmpeg.av_q2d(tr.TimeBase) - startSec) * Rate);
                        if (frame->sample_rate == Rate) Write(tr, frame, pos);
                        else Resample(tr, frame, pos);
                    }
                    ffmpeg.av_frame_unref(frame);
                }
            }
        }
        catch (Exception e) { Error = "FFmpeg audio failed: " + e.Message; Log.Write(Error + " (" + _path + ")"); }
        finally
        {
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            foreach (var t in tracks)
            {
                var c = t.Ctx; ffmpeg.avcodec_free_context(&c);
                if (t.Swr != null) { var s = t.Swr; ffmpeg.swr_free(&s); }
            }
            if (fmt != null) ffmpeg.avformat_close_input(&fmt);
            if (Error != null) Log.Write($"ffmpeg audio {Path.GetFileName(_path)}: {Error}");
        }
    }

    /// <summary>Converts one decoded 48 kHz frame to float and stores it at its position in the ring.</summary>
    private void Write(Track tr, AVFrame* f, long pos)
    {
        int nb = f->nb_samples, fch = Math.Max(1, f->ch_layout.nb_channels);
        var sf = (AVSampleFormat)f->format;
        bool planar = ffmpeg.av_sample_fmt_is_planar(sf) != 0;
        lock (_sync)
        {
            for (int i = 0; i < nb; i++)
            {
                long s = pos + i;
                if (s < _start || s >= _start + RingSamples) continue;   // before a jump target / would overwrite unread sound
                int slot = (int)(s % RingSamples);
                for (int c = 0; c < tr.Channels && c < fch; c++)
                    _ring[tr.FirstChannel + c][slot] = Sample(f, sf, planar, fch, c, i);
            }
            Advance(tr, pos + nb);
        }
    }

    /// <summary>Other rate than 48 kHz: resampled (float planar) and stored; consecutive frames continue exactly (no 1-sample gaps from rounding).</summary>
    private void Resample(Track tr, AVFrame* f, long pos)
    {
        int fch = Math.Max(1, f->ch_layout.nb_channels);
        if (tr.Swr == null)
        {
            SwrContext* swr = null;
            AVChannelLayout outL;
            ffmpeg.av_channel_layout_default(&outL, fch);
            if (ffmpeg.swr_alloc_set_opts2(&swr, &outL, AVSampleFormat.AV_SAMPLE_FMT_FLTP, Rate, &f->ch_layout, (AVSampleFormat)f->format, f->sample_rate, 0, null) < 0
                || ffmpeg.swr_init(swr) < 0)
            {
                if (swr != null) ffmpeg.swr_free(&swr);
                Error ??= $"cannot resample {f->sample_rate} Hz";
                return;
            }
            tr.Swr = swr;
            tr.NextPos = long.MinValue;
        }
        int max = ffmpeg.swr_get_out_samples(tr.Swr, f->nb_samples);
        if (max <= 0) return;
        if (tr.Buf.Length != fch || tr.Buf[0].Length < max) tr.Buf = Enumerable.Range(0, fch).Select(_ => new float[max + 1024]).ToArray();
        int got;
        var handles = tr.Buf.Select(b => System.Runtime.InteropServices.GCHandle.Alloc(b, System.Runtime.InteropServices.GCHandleType.Pinned)).ToArray();
        try
        {
            var outPtrs = stackalloc byte*[fch];
            for (int c = 0; c < fch; c++) outPtrs[c] = (byte*)handles[c].AddrOfPinnedObject();
            got = ffmpeg.swr_convert(tr.Swr, outPtrs, max, f->extended_data, f->nb_samples);
        }
        finally { foreach (var h in handles) h.Free(); }
        if (got <= 0) return;
        if (tr.NextPos != long.MinValue && Math.Abs(pos - tr.NextPos) < Rate / 50) pos = tr.NextPos;   // within 20 ms: continue
        lock (_sync)
        {
            for (int i = 0; i < got; i++)
            {
                long s = pos + i;
                if (s < _start || s >= _start + RingSamples) continue;
                int slot = (int)(s % RingSamples);
                for (int c = 0; c < tr.Channels && c < fch; c++) _ring[tr.FirstChannel + c][slot] = tr.Buf[c][i];
            }
            Advance(tr, pos + got);
        }
        tr.NextPos = pos + got;
    }

    /// <summary>Under _sync: track <paramref name="tr"/> is decoded up to <paramref name="end"/>; the ring's end is the shortest track's.</summary>
    private void Advance(Track tr, long end)
    {
        if (end > _streamEnd[tr.Slot]) _streamEnd[tr.Slot] = end;
        long e = long.MaxValue;
        foreach (var x in _streamEnd) e = Math.Min(e, x);
        _end = Math.Max(_end, e);
    }

    private static float Sample(AVFrame* f, AVSampleFormat sf, bool planar, int fch, int c, int i)
    {
        byte* p = planar ? f->extended_data[c] : f->extended_data[0];
        int idx = planar ? i : i * fch + c;
        return sf switch
        {
            AVSampleFormat.AV_SAMPLE_FMT_S16 or AVSampleFormat.AV_SAMPLE_FMT_S16P => ((short*)p)[idx] / 32768f,
            AVSampleFormat.AV_SAMPLE_FMT_S32 or AVSampleFormat.AV_SAMPLE_FMT_S32P => ((int*)p)[idx] / 2147483648f,   // 24-bit PCM arrives as S32
            AVSampleFormat.AV_SAMPLE_FMT_FLT or AVSampleFormat.AV_SAMPLE_FMT_FLTP => ((float*)p)[idx],
            AVSampleFormat.AV_SAMPLE_FMT_DBL or AVSampleFormat.AV_SAMPLE_FMT_DBLP => (float)((double*)p)[idx],
            AVSampleFormat.AV_SAMPLE_FMT_U8 or AVSampleFormat.AV_SAMPLE_FMT_U8P => (p[idx] - 128) / 128f,
            _ => 0f,
        };
    }

    /// <summary>
    /// Output thread: adds the n samples at the play position (<paramref name="mediaMs"/>) into planar, routed by file channel.
    /// Small differences are bridged by continuing where the last call stopped; more than 50 ms off (jump, start) = resync, and
    /// a position outside the decoded range makes the reader seek there. Not decoded yet / paused = silence. Peaks go into peaks[].
    /// </summary>
    public void Mix(float[] planar, int n, int outCh, (int src, int dst)[] routes, float gain, long mediaMs, bool playing, float[] peaks)
    {
        if (!playing) return;
        long target = mediaMs * Rate / 1000;
        lock (_sync)
        {
            if (_cursor == long.MinValue || Math.Abs(_cursor - target) > ResyncSamples)
            {
                if (_cursor != long.MinValue) { Resyncs++; LastResyncOff = (_cursor - target) * 1000 / Rate; }
                _cursor = target;
                if (target < _start || target > _end + Rate / 2) { _seekTarget = target; Seeks++; }
            }
            long c0 = _cursor;
            _cursor += n;
            if (c0 < _start || c0 + n > _end) { if (!_eof) Underruns++; return; }   // not there yet / after the end
            for (int ch = 0; ch < Channels && ch < peaks.Length; ch++)
            {
                var ring = _ring[ch];
                float pk = peaks[ch];
                for (int i = 0; i < n; i++) { float v = Math.Abs(ring[(int)((c0 + i) % RingSamples)]); if (v > pk) pk = v; }
                peaks[ch] = pk;
            }
            foreach (var (src, dst) in routes)
            {
                if (src >= Channels || dst >= outCh) continue;
                var ring = _ring[src];
                int o = dst * n;
                for (int i = 0; i < n; i++) planar[o + i] += ring[(int)((c0 + i) % RingSamples)] * gain;
            }
            if (c0 - _start > Rate) _start = c0 - Rate / 2;   // keep half a second behind the cursor, free the rest for reading ahead
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(2000);
    }
}
