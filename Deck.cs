using System.Runtime.InteropServices;

namespace CuePlayer;

internal enum DeckMode { Idle, Preroll, Prerolled, Playing, Paused, Ended }

/// <summary>
/// The output's picture count: the output thread sets it once per output picture (before it takes the pictures of the decks). The decks'
/// play positions run on it, so picture and sound of a cue are paced by the output itself (PC clock or the SDI card's clock) and can
/// never drift against it. Monotonic: a restarted output loop continues the count.
/// </summary>
internal sealed class OutputClock
{
    private long _tick;
    public long Tick => Volatile.Read(ref _tick);
    public void Set(long tick) => Volatile.Write(ref _tick, tick);
    /// <summary>Length of one output picture in ms (set when the outputs are built, before anything plays).</summary>
    public double FrameMs = 20;
}

/// <summary>
/// One player for a cue: a picture reader (FFmpeg, libvmx or a still picture, all at the output size in a small ring) and a sound reader
/// (FFmpeg, all tracks), both taken at the deck's play position. The play position runs on the <see cref="OutputClock"/>.
/// The engine has two decks (A/B): the one on air and the one that prerolls the next cue, so cuts are gapless and fades can mix both.
/// Mode/CueId are changed only on the engine's command thread; the output thread reads pictures and sound through the locked methods
/// and calls <see cref="Tick"/> once per output picture.
/// Since 0.1.0.59: no libVLC any more (Peter 2026-12-05: one way for every file instead of four).
/// </summary>
internal sealed class Deck : IDisposable
{
    public const int SampleRate = 48000, MaxChannels = 16;

    public readonly string Name;
    private readonly OutputClock _clock;

    // ---- audio ----
    public volatile int SrcChannels = 2;          // channels of the file's sound (all tracks together, max 16)
    public volatile string AudioSel = AudioChoice.Default;
    public volatile bool AudioOnly;               // no video track (or one that cannot be decoded): goes on air without waiting for a picture
    public long LoadedAt;                         // when the current cue was loaded (Environment.TickCount64)
    private volatile FfmpegAudio? _sound;
    private readonly object _audioSync = new();
    private readonly float[] _peaks = new float[MaxChannels];   // guarded by _audioSync, file order
    /// <summary>Why the sound of this cue could not be read (null = fine or no sound).</summary>
    public string? AudioError => _sound?.Error;
    /// <summary>Test helper: resyncs / underruns / seeks of the sound so far, and how far off it was at the last resync.</summary>
    public string FfmpegAudioStats => _sound is { } s ? $"resync {s.Resyncs} (last {s.LastResyncOff} ms) underrun {s.Underruns} seek {s.Seeks}" : "-";

    // ---- picture ----
    private volatile RingVideo? _video;
    private RingVideo? _videoPinned;              // output thread: the reader whose picture Acquire handed out
    /// <summary>Why the picture of this cue could not be decoded (null = fine / not known yet).</summary>
    public string? VideoError => _video?.Error;
    /// <summary>The picture reader (null = none) - its Missed count says whether it falls behind.</summary>
    public RingVideo? Ring => _video;

    private readonly object _sync = new();
    // The cue's picture 0, copied aside at preroll: the outputs show it while the cue is cued (stopped, ready for GO).
    private IntPtr _first;
    private int _firstSerial = -1, _bytes;
    // Hold at the end: the last picture copied into the deck's own buffers (two, so the one being sent is never overwritten)
    private readonly IntPtr[] _hold = new IntPtr[2];
    private int _holdLatest = -1, _holdSending = -1;
    private double _outFps = 50;
    private int _decodedThisSecond;

    // ---- state (written on the command thread) ----
    public volatile DeckMode Mode = DeckMode.Idle;
    public volatile string? CueId;
    public int Serial;                       // +1 for every load; events carry it so late events of an old cue are ignored
    public int Jumps;                        // +1 for every load and every seek: the page restarts its countdown clock when it changes
    private long _cueDurationMs;
    private int _prerollRaised = -1, _endRaised = -1, _failRaised = -1;

    /// <summary>The play position reached the end of the cue (raised on the output thread: only queue work).</summary>
    public event Action<Deck, int>? Ended;
    /// <summary>The first picture (and the start of the sound) of a preroll is ready (output thread, same rule).</summary>
    public event Action<Deck, int>? PrerollPicture;
    /// <summary>Neither picture nor sound can be read (output thread, same rule).</summary>
    public event Action<Deck, int>? Failed;

    public Deck(string name, OutputClock clock)
    {
        Name = name;
        _clock = clock;
    }

    /// <summary>New buffers for an output format. Only while the deck is stopped.</summary>
    public void Allocate(OutputFormat fmt)
    {
        lock (_sync)
        {
            int size = fmt.Width * fmt.Height * 2;
            if (_first != IntPtr.Zero) Marshal.FreeHGlobal(_first);
            _first = Marshal.AllocHGlobal(size);
            for (int i = 0; i < 2; i++) { if (_hold[i] != IntPtr.Zero) Marshal.FreeHGlobal(_hold[i]); _hold[i] = Marshal.AllocHGlobal(size); }
            _holdLatest = -1; _holdSending = -1;
            _bytes = size;
            _outFps = fmt.RateN / (double)fmt.RateD;
            _firstSerial = -1;
        }
    }

    // ================= play position =================
    // Runs on the output clock: anchor (ms) + output pictures since the anchor x picture length. Frozen while paused, prerolled, or
    // waiting for the first picture / sound after a load or a jump (so a cue starts exactly at its first picture, with its sound).
    private readonly object _posSync = new();
    private double _anchorMs;
    private long _anchorTick;
    private bool _running, _waitStart;
    private long _waitSince;

    private double PosLocked() => _running ? _anchorMs + (_clock.Tick - _anchorTick) * _clock.FrameMs : _anchorMs;

    private void SetRunning(bool on)
    {
        lock (_posSync) { _anchorMs = PosLocked(); _anchorTick = _clock.Tick; _running = on; }
    }

    private bool Running { get { lock (_posSync) return _running; } }

    /// <summary>Even, monotonic play position (ms) for picture, sound, countdown, fade timing and display. Safe from any thread.</summary>
    public long SmoothTimeMs { get { lock (_posSync) return (long)Math.Max(0, PosLocked()); } }

    /// <summary>Still picture: its display time in ms (0 = until the operator goes on); -1 = not a still. Updated live by the engine.</summary>
    public volatile int StillMs = -1;

    /// <summary>
    /// Length of the cue: a still picture counts as long as its display time (infinite = 0: no end, no countdown); a video as long as its
    /// longest stream (from the header; exact once a reader has read to the end), else the length found when the cue was added.
    /// </summary>
    public long LengthMs
    {
        get
        {
            if (StillMs >= 0) return StillMs;
            long v = _video?.VideoEndMs ?? -1, a = _sound?.EndMs ?? -1;
            long len = Math.Max(v, a);
            return len > 0 ? len : _cueDurationMs;
        }
    }

    // ================= commands (command thread) =================

    /// <summary>Starts a cue. With <paramref name="preroll"/> it waits at its first picture (see PrerollPicture) until <see cref="Pause"/>(false).</summary>
    public void Load(Cue cue, OutputFormat fmt, bool preroll)
    {
        Mode = DeckMode.Idle;   // nothing of the old cue is reported while the new one opens
        DropReaders();
        lock (_sync) { _holdLatest = -1; }
        Interlocked.Increment(ref Jumps);
        Interlocked.Increment(ref Serial);
        CueId = cue.Id;
        AudioSel = AudioChoice.Normalize(cue.Audio, cue);
        AudioOnly = cue.HasVideo == false;
        StillMs = cue.IsStill ? Still.Normalize(cue.StillSeconds) * 1000 : -1;
        _cueDurationMs = cue.DurationMs;
        LoadedAt = Environment.TickCount64;
        lock (_posSync) { _anchorMs = 0; _anchorTick = _clock.Tick; _running = false; _waitStart = !preroll; _waitSince = LoadedAt; }
        try
        {
            if (!AudioOnly) _video = FfmpegVideo.Open(cue, fmt);
            // sound: every audio track of the file (not known yet = try; a still has none)
            if (!cue.IsStill && cue.AudioTracks is not { Count: 0 })
            {
                var s = new FfmpegAudio(cue.Path, cue.AudioTracks?.Sum() ?? MaxChannels);
                _sound = s;
                SrcChannels = s.Channels;
            }
        }
        catch (Exception e) { Log.Write($"deck {Name}: loading {cue.Name} failed: {e.Message}"); }
        string how = cue.IsStill ? "still picture" : AudioOnly ? "sound only" : _video is VmxVideo ? "VMX (libvmx)" : FfmpegVideo.Why(cue.Path);
        Log.Write($"load {cue.Name} on {Name}{(preroll ? " (preroll)" : "")}: {how}{(_sound != null ? $", sound {SrcChannels} ch" : ", no sound")}");
        Mode = preroll ? DeckMode.Preroll : DeckMode.Playing;
    }

    private void DropReaders()
    {
        var v = _video; _video = null; v?.Dispose();   // waits for a picture the output thread is still sending
        var s = _sound; _sound = null; s?.Dispose();
    }

    /// <summary>Stops the cue. <paramref name="keepPicture"/>: the last picture stays available (hold at the end).</summary>
    public void Stop(bool keepPicture = false)
    {
        // clock frozen and the mode set first: the output thread must not see "playing" at the end with the new serial (it reported
        // the end a second time while the readers were being closed)
        lock (_posSync) { _anchorMs = PosLocked(); _running = false; _waitStart = false; }
        Mode = keepPicture ? DeckMode.Ended : DeckMode.Idle;
        Interlocked.Increment(ref Serial);
        if (keepPicture && _video is { } v)
        {
            lock (_sync)
            {
                int k = _holdSending == 0 ? 1 : 0;
                if (_hold[k] != IntPtr.Zero && v.CopyAt(SmoothTimeMs, _hold[k], _bytes)) _holdLatest = k;
            }
        }
        DropReaders();
        if (!keepPicture)
        {
            lock (_sync) _holdLatest = -1;
            CueId = null;
            lock (_posSync) _anchorMs = 0;
        }
    }

    public void Pause(bool on)
    {
        if (on && Mode == DeckMode.Playing) { SetRunning(false); Mode = DeckMode.Paused; }
        else if (!on && Mode is DeckMode.Paused or DeckMode.Prerolled)
        {
            Mode = DeckMode.Playing;
            lock (_posSync) { if (!_waitStart) { _anchorTick = _clock.Tick + 1; _running = true; } }   // the next output picture shows the anchor
        }
    }

    /// <summary>Jump inside the cue. While playing the clock waits at the target until picture and sound are there (max 1 s).</summary>
    public void SeekTo(long ms)
    {
        Interlocked.Increment(ref Jumps);
        lock (_posSync)
        {
            _anchorMs = Math.Max(0, ms);
            _anchorTick = _clock.Tick;
            if (Mode == DeckMode.Playing) { _running = false; _waitStart = true; _waitSince = Environment.TickCount64; }
        }
        _endRaised = -1;
    }

    // ================= output side (output thread) =================

    /// <summary>
    /// Once per output picture, before Acquire: a preroll reports its first picture; a cue that waits (just loaded, just jumped) starts
    /// its clock as soon as its picture and sound at the position are there; the end and a failure are reported.
    /// </summary>
    public void Tick()
    {
        var mode = Mode;
        int serial = Volatile.Read(ref Serial);
        if (mode == DeckMode.Preroll)
        {
            if (_prerollRaised != serial && Ready(0, out bool failed))
            {
                if (!failed)
                {
                    var v = _video;
                    lock (_sync) if (v != null && _first != IntPtr.Zero && v.CopyFrame0(_first, _bytes)) _firstSerial = serial;
                }
                _prerollRaised = serial;
                PrerollPicture?.Invoke(this, serial);
            }
            return;
        }
        if (mode != DeckMode.Playing) return;
        bool wait; long at, since;
        lock (_posSync) { wait = _waitStart; at = (long)_anchorMs; since = _waitSince; }
        if (wait)
        {
            // waits for picture and sound; after a jump at most 1 s, after a load 3 s (a slow disk: better late than never)
            bool ready = Ready(at, out bool failed);
            if (failed && _video?.Error != null && (_sound == null || _sound.Error != null) && _failRaised != serial) { _failRaised = serial; Failed?.Invoke(this, serial); return; }
            if (ready || Environment.TickCount64 - since > (at > 0 ? 1000 : 3000))
                lock (_posSync) { _waitStart = false; _anchorTick = _clock.Tick; _running = true; }
            return;
        }
        long len = LengthMs;
        if (len > 0 && _endRaised != serial && SmoothTimeMs >= len) { _endRaised = serial; Ended?.Invoke(this, serial); }
    }

    /// <summary>Picture and sound at <paramref name="ms"/> are ready (or cannot come: <paramref name="failed"/>).</summary>
    private bool Ready(long ms, out bool failed)
    {
        failed = false;
        var v = _video;
        bool picture = AudioOnly || v == null || v.Error != null || v.HasPictureAt(ms);
        if (v != null && v.Error != null) failed = true;
        var s = _sound;
        bool sound = s == null || s.ReadyAt(ms);
        return picture && sound;
    }

    /// <summary>The first picture of the cue loaded with preroll is there (see <see cref="CopyFirstPicture"/>).</summary>
    public bool HasFirstPicture => Volatile.Read(ref _firstSerial) == Serial;

    /// <summary>Copies the cue's first picture into <paramref name="dst"/>. False = not there (yet).</summary>
    public unsafe bool CopyFirstPicture(IntPtr dst, int bytes)
    {
        lock (_sync)
        {
            if (_firstSerial != Serial || _first == IntPtr.Zero || bytes != _bytes) return false;
            Buffer.MemoryCopy((void*)_first, (void*)dst, bytes, bytes);
            return true;
        }
    }

    public bool HasPicture { get { var v = _video; if (v != null) return v.HasPicture; lock (_sync) return _holdLatest >= 0; } }

    /// <summary>The picture for the play position, protected until <see cref="Release"/>. Zero when there is none.</summary>
    public IntPtr Acquire(out long serial)
    {
        var v = _video;
        if (v != null)
        {
            _videoPinned = v;
            int before = v.NewPictures;
            IntPtr p = v.Acquire(SmoothTimeMs, Mode == DeckMode.Playing && Running, _outFps, out serial);
            if (v.NewPictures != before) Interlocked.Increment(ref _decodedThisSecond);
            return p;
        }
        lock (_sync)
        {
            serial = -1000 - Serial;   // the held picture: one key per stop
            if (_holdLatest < 0) { _holdSending = -1; return IntPtr.Zero; }
            _holdSending = _holdLatest;
            return _hold[_holdLatest];
        }
    }

    public void Release()
    {
        var v = _videoPinned;
        if (v != null) { _videoPinned = null; v.Release(); return; }
        lock (_sync) _holdSending = -1;
    }

    public int TakeDecodedCount() => Interlocked.Exchange(ref _decodedThisSecond, 0);

    /// <summary>Highest sample of each file channel since the last call (file order, for the level meters), then reset.</summary>
    public float[] TakePeaks()
    {
        lock (_audioSync)
        {
            int n = Math.Min(_sound is { Found: > 0 } s ? s.Found : SrcChannels, MaxChannels);
            var r = new float[n];
            Array.Copy(_peaks, r, n);
            Array.Clear(_peaks);
            return r;
        }
    }

    /// <summary>
    /// Adds the <paramref name="n"/> samples per channel at the play position into <paramref name="planar"/> (outCh planes of n floats),
    /// routed by the cue's audio choice. Muted sound is still taken, so it stays in time.
    /// </summary>
    public void MixAudio(float[] planar, int n, int outCh, float gain)
    {
        var side = _sound;
        if (side == null) return;
        var routes = AudioChoice.Routes(AudioSel, side.Found > 0 ? side.Found : SrcChannels);
        bool playing = Mode == DeckMode.Playing && Running;
        lock (_audioSync) side.Mix(planar, n, outCh, routes, gain, SmoothTimeMs, playing, _peaks);
    }

    public void Dispose()
    {
        DropReaders();
        lock (_sync)
        {
            if (_first != IntPtr.Zero) { Marshal.FreeHGlobal(_first); _first = IntPtr.Zero; }
            for (int i = 0; i < 2; i++) if (_hold[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_hold[i]); _hold[i] = IntPtr.Zero; }
        }
    }
}
