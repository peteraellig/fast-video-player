namespace CuePlayer;

/// <summary>
/// A picture source of a deck: a reader thread decodes into a small ring at the output size (UYVY), the output thread takes the
/// picture that belongs to the deck's play position (OutputClock). Sound comes from FfmpegAudio on the same clock.
/// Used for FFmpeg pictures (GPU or CPU), VMX (libvmx) and still pictures.
/// </summary>
internal abstract unsafe class RingVideo : IDisposable
{
    protected const int Slots = 8, Ahead = 5;

    protected readonly OutputFormat _out;
    protected readonly int _bytes;
    protected readonly IntPtr[] _slot = new IntPtr[Slots];
    protected readonly long[] _slotFrame = new long[Slots];   // frame number in the slot, -1 = empty (guarded by _sync)
    protected readonly object _sync = new();
    protected int _pinned = -1;          // slot the output thread is sending (never overwritten or freed while pinned)
    protected long _want;                // frame the output asked for last
    protected long _next;                // next frame number the reader will decode (after a seek: the first one it keeps)
    protected long _seekTo = -1;
    private long _lastServed = -1;
    protected double _fps = 25;
    private Thread? _thread;
    protected volatile bool _stop;
    public string? Error { get; protected set; }
    /// <summary>End of the picture in ms (length of the video stream), -1 = not known. The sound can end earlier or later.</summary>
    public volatile int VideoEndMs = -1;
    public int NewPictures;            // pictures handed out for the first time (for the "fps file" display)
    /// <summary>Pictures of the file never handed out (jumped over while playing) - for the log and the tests.</summary>
    public int Missed;
    /// <summary>Output pictures that had to show the previous picture again although the next one was due.</summary>
    public int Repeated;

    // The picture number runs on the OUTPUT's clock (one step of file rate / output rate per output picture). libVLC's play position (before 0.1.0.59),
    // which it follows, jumps by a few pictures at times (measured: the same places of a file each pass skipped 1-3 pictures although
    // they were decoded). It is only corrected when the difference stays (average above 1.5 pictures) or is large (jump, stall).
    private double _run = -1, _drift, _catchUp;
    private int _traceLeft = 60;   // CUEPLAYER_TEST_MISSED: the first output pictures after play are logged
    private int _sinceReset;   // output pictures since the clock was (re)set: right after a jump the reader still catches up

    private long Paced(long ms, bool playing, double outFps)
    {
        double target = ms * _fps / 1000.0 + 0.001;
        if (!playing || _run < 0 || Math.Abs(target - _run) > _fps / 4)
        {
            _run = playing ? Math.Floor(target) + 0.5 : target;
            _drift = 0;
            _catchUp = 0;
            _sinceReset = 0;
            return (long)Math.Floor(playing ? _run : target);
        }
        double advance = _fps / outFps;
        // catching up without leaving a picture out: a file slower than the output (25p on 50p) shows its pictures once instead of
        // twice for a while - at most one picture per output picture
        if (_catchUp > 0)
        {
            double extra = Math.Min(_catchUp, Math.Max(0, 1 - advance));
            advance += extra; _catchUp -= extra;
        }
        _run += advance;
        _sinceReset++;
        _drift += (target - _run - _catchUp - _drift) * 0.04;
        if (Math.Abs(_drift) > 1.5)
        {
            double step = Math.Round(_drift);
            _drift -= step;
            if (step > 0 && advance < 1 - 0.001 && _fps < outFps * 0.999) _catchUp += step;   // spread over the next output pictures
            else _run += step;
            if (TraceMissed) Log.Write($"picture clock corrected by {step} pictures{(_catchUp > 0 ? " (caught up gradually)" : "")}");
        }
        return (long)Math.Floor(_run);
    }

    // pictures the FILE does not have (a gap in its time stamps, e.g. a time-lapse WMV jumps from 0.57 to 1.53 s): jumping over them is
    // not "missed" (else the too-slow warning came for a file property). The last few gaps, guarded by _sync.
    private readonly (long from, long to)[] _gaps = new (long, long)[4];
    private int _gapNext;

    /// <summary>Reader: pictures <paramref name="from"/> up to (not including) <paramref name="to"/> do not exist in the file.</summary>
    protected void NoteGap(long from, long to)
    {
        lock (_sync) { _gaps[_gapNext] = (from, to); _gapNext = (_gapNext + 1) % _gaps.Length; }
    }

    /// <summary>Under _sync: how many of the pictures from..to (inclusive) lie in a known gap of the file.</summary>
    private long InGaps(long from, long to)
    {
        long n = 0;
        foreach (var (a, b) in _gaps) if (b > a) n += Math.Max(0, Math.Min(to + 1, b) - Math.Max(from, a));
        return n;
    }

    /// <summary>
    /// Reader, at a jump: empties the ring except the picture being sent and the one shown last - that one stays on the outputs until
    /// the first picture at the target is decoded (no black flash at a jump). Under _sync.
    /// </summary>
    protected void ClearForSeek()
    {
        for (int i = 0; i < Slots; i++) if (i != _pinned && _slotFrame[i] != _lastServed) _slotFrame[i] = -1;
    }

    /// <summary>Frame 0 has been decoded and is in the ring.</summary>
    public event Action? FirstPicture;
    protected void RaiseFirstPicture() => FirstPicture?.Invoke();

    private static readonly bool TraceMissed = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_MISSED") == "1";

    protected RingVideo(OutputFormat output)
    {
        _out = output;
        _bytes = output.Width * output.Height * 2;
        for (int i = 0; i < Slots; i++) { _slot[i] = System.Runtime.InteropServices.Marshal.AllocHGlobal(_bytes); _slotFrame[i] = -1; }
    }

    protected void Start(string name, ThreadStart loop)
    {
        _thread = new Thread(loop) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    protected long FrameAt(long ms) => (long)Math.Floor(ms * _fps / 1000.0 + 0.001);

    /// <summary>Frame 0 into dst (the deck's first picture). False = not decoded (yet).</summary>
    public bool CopyFrame0(IntPtr dst, int bytes)
    {
        lock (_sync)
        {
            if (bytes != _bytes) return false;
            for (int i = 0; i < Slots; i++)
                if (_slotFrame[i] == 0) { Buffer.MemoryCopy((void*)_slot[i], (void*)dst, bytes, bytes); return true; }
            return false;
        }
    }

    /// <summary>The picture for play position ms into dst (Hold: the deck keeps it after the reader is gone). False = none.</summary>
    public bool CopyAt(long ms, IntPtr dst, int bytes)
    {
        long want = FrameAt(ms);
        lock (_sync)
        {
            if (bytes != _bytes) return false;
            int best = -1;
            for (int i = 0; i < Slots; i++)
                if (_slotFrame[i] >= 0 && _slotFrame[i] <= want && (best < 0 || _slotFrame[i] > _slotFrame[best])) best = i;
            if (best < 0 || _slot[best] == IntPtr.Zero) return false;
            Buffer.MemoryCopy((void*)_slot[best], (void*)dst, bytes, bytes);
            return true;
        }
    }

    public bool HasPicture { get { lock (_sync) { foreach (var f in _slotFrame) if (f >= 0) return true; return false; } } }

    /// <summary>The picture for play position <paramref name="ms"/> (or the one before it) is decoded - the deck starts its clock then.</summary>
    public virtual bool HasPictureAt(long ms)
    {
        long w = FrameAt(ms);
        lock (_sync) { foreach (var f in _slotFrame) if (f >= 0 && f <= w && f >= w - 1) return true; return false; }
    }

    /// <summary>
    /// Output thread: the picture for play position <paramref name="ms"/> (the newest decoded one not after it), pinned until
    /// <see cref="Release"/>. Asks the reader to jump when the position is outside what it has.
    /// </summary>
    public IntPtr Acquire(long ms, bool playing, double outFps, out long serial)
    {
        lock (_sync)
        {
            long want = Paced(ms, playing, outFps);
            _want = want;
            int best = -1;
            long lo = long.MaxValue, hi = long.MinValue;
            for (int i = 0; i < Slots; i++)
            {
                long f = _slotFrame[i];
                if (f < 0) continue;
                lo = Math.Min(lo, f); hi = Math.Max(hi, f);
                if (f <= want && (best < 0 || f > _slotFrame[best])) best = i;
            }
            // jumped back, or far ahead of what is decoded (seek, Last 10 s): the reader starts again at the wanted picture
            if (_seekTo < 0 && (lo == long.MaxValue ? want != _next && want > 0 : want < lo || want > Math.Max(hi, _next) + _fps))
                _seekTo = want;
            bool waited = false;
            if (playing && _sinceReset > 0 && _sinceReset < _fps / 2 && (best < 0 || _slotFrame[best] < want) && want <= _next)
            {
                // the reader is still on its way to this picture (just after a jump): the picture clock waits one output picture
                _run -= _fps / outFps;
                want--;
                waited = true;
                best = -1;
                for (int i = 0; i < Slots; i++)
                    if (_slotFrame[i] >= 0 && _slotFrame[i] <= want && (best < 0 || _slotFrame[i] > _slotFrame[best])) best = i;
            }
            if (TraceMissed && playing && _traceLeft > 0)
            {
                _traceLeft--;
                Log.Write($"acquire ms {ms} want {want} best {(best < 0 ? -1 : _slotFrame[best])} lo {lo} hi {hi} next {_next} seek {_seekTo} waited {waited} since {_sinceReset}");
            }
            if (!playing) _traceLeft = 40;
            if (best < 0)
            {
                // nothing at or before the position yet (just after a jump): the picture shown last stays
                for (int i = 0; i < Slots; i++)
                    if (_lastServed >= 0 && _slotFrame[i] == _lastServed) { _pinned = i; serial = _lastServed; return _slot[i]; }
                serial = _lastServed; _pinned = -1; return IntPtr.Zero;
            }
            long frame = _slotFrame[best];
            if (frame != _lastServed)
            {
                // a file faster than the output (50p on 25p) steps by more than one picture on purpose
                long step = Math.Max(1, (long)Math.Ceiling(_fps / outFps - 0.001));
                if (_lastServed >= 0 && _sinceReset > 0 && frame > _lastServed + step && frame - _lastServed < _fps)
                {
                    long m = frame - _lastServed - step - InGaps(_lastServed + 1, frame - 1);
                    if (m > 0)
                    {
                        Missed += (int)m;
                        if (TraceMissed) Log.Write($"missed: shown {_lastServed} -> {frame} (asked {want}, decoder at {_next})");
                    }
                }
                _lastServed = frame; NewPictures++;
            }
            else if (playing && !waited && _fps >= outFps * 0.999) Repeated++;
            _pinned = best;
            serial = frame;
            return _slot[best];
        }
    }

    public void Release() { lock (_sync) _pinned = -1; }

    public virtual void Dispose()
    {
        _stop = true;
        if (_thread != null && !_thread.Join(2000))
        {
            // the reader hangs in native code (Peter's NUC, 0.1.0.63: the Intel Vulkan H.264 decoder near the end of AMB.mp4): its
            // slots stay allocated - freeing them while it may still write into them crashed the program (access violation)
            Log.Write($"reader '{_thread.Name}' did not stop within 2 s (hangs in the decoder?) - its picture buffers are left allocated");
            return;
        }
        lock (_sync)
        {
            // the output thread may still send the pinned picture: wait a moment for it
            for (int k = 0; k < 50 && _pinned >= 0; k++) { Monitor.Wait(_sync, 2); }
            for (int i = 0; i < Slots; i++) { if (_slot[i] != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(_slot[i]); _slot[i] = IntPtr.Zero; _slotFrame[i] = -1; }
        }
    }
}
