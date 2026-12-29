using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace CuePlayer;

/// <summary>
/// Plays the cues with two decks (A/B) and sends the result as NDI, OMT, SDI and HDMI.
/// Each deck reads its file with FFmpeg (picture ring at output size, UYVY; sound ring) and follows the output picture count (OutputClock).
/// A separate output thread runs on its own clock at the output frame rate: it sends the newest picture of the deck on air
/// (repeating it when the media is slower, black when stopped) and exactly one frame's worth of sound per picture.
/// Transitions: the next cue starts on the other deck; the output switches when that deck has its first picture (cut), or mixes
/// both decks over the fade time (fade). For "Cut next"/"Fade next" the next cue is prerolled (loaded and paused at its first picture)
/// a few seconds before the end, so the change is gapless.
/// </summary>
internal sealed class PlayerEngine : IDisposable
{
    private const int SampleRate = Deck.SampleRate, MaxChannels = Deck.MaxChannels;
    public const int PreviewWidth = 640, PreviewHeight = 360;   // every output format is an integer multiple (2x, 3x, 6x)
    private const long PrerollLeadMs = 2500;                    // load the next cue this long before it is needed

    private readonly ShowStore _store;
    private readonly Deck[] _decks;

    // all player commands run one after another on this thread (loading / stopping a deck can block for a moment)
    private readonly BlockingCollection<Action> _commands = new();
    private readonly Thread _commandThread;
    private readonly System.Threading.Timer _autoTimer;
    private int _autoQueued;

    // ---- which deck is on air (guarded by _switchSync; changed by commands and by the output thread when a transition completes) ----
    private readonly object _switchSync = new();
    private Deck _active;
    private Deck? _incoming;
    private bool _incomingFade;
    private bool _fadeReset;
    private bool _showBlack = true;

    // ---- output buffers (black, fade mix, preview copy) ----
    private OutputFormat _fmt = OutputFormat.All[0];
    private IntPtr _black, _mix, _previewSrc;

    // ---- cued picture: stopped + a cue chosen -> its first picture is on the outputs ----
    private volatile bool _cued;            // set by choosing a cue, cleared by Stop / "Black" / playing
    private IntPtr _cuedFrame;              // copy of the settled first picture (output thread only)
    private long _cuedKey = -1;
    private volatile string? _cuedCueId;    // cue whose picture is in _cuedFrame (null = none yet; FrozenId = last picture frozen by Stop)
    private const string FrozenId = "(frozen)";
    private int _snapRequest;               // Stop asks the output thread to freeze the picture on air into _cuedFrame
    private readonly ManualResetEventSlim _snapDone = new(false);
    private float _gain = 1f;
    private static readonly OutputFormat CheckFormat = new("check", Thumbs.Width, Thumbs.Height, 25, 1, false);
    private readonly SemaphoreSlim _checkLock = new(1, 1);

    /// <summary>
    /// Decodes the first picture of a file with the same picture reader that plays it (up to 4 s). No picture = the format is not
    /// supported: returns the reason, else null. The picture (160x90, letterboxed like on air) is also the thumbnail of the cue list.
    /// A few at a time (each reader has its own thread).
    /// </summary>
    public async Task<string?> CheckDecodableAsync(string path, string? thumbName = null)
    {
        await _checkLock.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                var cue = new Cue { Path = path, Name = Path.GetFileName(path), HasVideo = true };
                if (!cue.IsStill && !(cue.Vmx ?? VmxVideo.IsVmx(path)) && !FfmpegVideo.CanPlay(path)) return "not supported: " + FfmpegVideo.Why(path);
                using var v = FfmpegVideo.Open(cue, CheckFormat);
                var buf = Marshal.AllocHGlobal(Thumbs.Width * Thumbs.Height * 2);
                try
                {
                    var until = Environment.TickCount64 + 4000;
                    while (Environment.TickCount64 < until && v.Error == null)
                    {
                        if (v.CopyFrame0(buf, Thumbs.Width * Thumbs.Height * 2))
                        {
                            if (thumbName != null) Thumbs.SaveUyvy(buf, thumbName);
                            return null;
                        }
                        Thread.Sleep(10);
                    }
                    return v.Error ?? "no picture could be decoded";
                }
                finally { Marshal.FreeHGlobal(buf); }
            });
        }
        finally { _checkLock.Release(); }
    }
    private float _transitionFade = 0.3f;   // seconds of the running fade (guarded by _switchSync), taken from the playlist when it starts

    // ---- outputs ----
    private Thread? _sendThread;
    private CancellationTokenSource? _sendStop;
    private NdiSender? _ndi;
    private OmtSender? _omt;
    private string _ndiStatus = "", _omtStatus = "";
    private SdiOutput? _sdi;
    private volatile string _sdiStatus = "off";
    private List<string> _sdiPorts = new();
    private HdmiOutput? _hdmi;
    private volatile string _hdmiStatus = "off";
    private List<HdmiOutput.ScreenInfo> _hdmiScreens = new();
    /// <summary>The monitor the control window is on (set by the window): never offered as HDMI output.</summary>
    public volatile string? ControlScreen = Screen.PrimaryScreen?.DeviceName;
    private volatile int _outCh = 2;   // sound channels of OMT, NDI and SDI; changes only with the outputs
    private volatile AudioMonitor? _monitor;
    private string _monitorId = "", _monitorStatus = "off";
    private List<(string id, string name)> _monitorDevices = new();

    // ---- state ----
    private volatile string? _selectedId;
    private volatile string _message = "";

    // ---- measurements ----
    private int _sentThisSecond, _skipped;
    private static readonly bool SlowTrace = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_SLOW") == "1";
    private volatile int _sentFps, _decodedFps;

    // ---- "this PC is too slow" (Peter 2026-12-05: 4K output + OMT player on the same small PC dropped pictures without a word) ----
    // Measured, not guessed: once a second while a clip plays, a second is "bad" when the output skipped pictures, sent clearly fewer
    // than its rate, or the picture reader left file pictures out, or OMT/NDI could not keep up (pictures dropped there). 3 bad seconds within 10 -> warning; 30 good seconds -> gone.
    private volatile string _slow = "";
    /// <summary>The too-slow warning text (empty = none) - the window shows it once as a box.</summary>
    public string SlowWarning => _slow;
    private int _slowBits, _slowGood, _lastSkipped;
    private RingVideo? _slowRing;
    private int _slowRingMissed;

    private void CheckTooSlow(Deck a, bool black, OutputFormat fmt, int netDropped)
    {
        int skipped = Volatile.Read(ref _skipped), skDelta = skipped - _lastSkipped;
        _lastSkipped = skipped;
        var ring = a.Ring;
        int missed = ring?.Missed ?? 0, missedDelta = ring != null && ring == _slowRing ? missed - _slowRingMissed : 0;
        _slowRing = ring; _slowRingMissed = missed;
        if (black || a.Mode != DeckMode.Playing) return;   // nothing on air: neither bad nor good
        double rate = 1.0 / fmt.FrameSeconds;
        bool bad = skDelta > 0 || _sentFps < rate * 0.95 || missedDelta > 0 || netDropped > 0;
        _slowBits = ((_slowBits << 1) | (bad ? 1 : 0)) & 0x3FF;
        _slowGood = bad ? 0 : _slowGood + 1;
        if (_slow.Length == 0 && System.Numerics.BitOperations.PopCount((uint)_slowBits) >= 3)
        {
            _slow = $"⚠ This PC is too slow for {fmt.Id}: pictures are being dropped. Choose a smaller output format, or run the OMT/NDI receiver (player) on another PC.";
            Log.Write($"too slow for {fmt.Id}: out {_sentFps} fps, output skipped +{skDelta}, file pictures missed +{missedDelta}, OMT/NDI pictures dropped {netDropped} in the last second");
        }
        else if (_slow.Length > 0 && _slowGood >= 30) { _slow = ""; _slowBits = 0; Log.Write("too slow warning cleared (30 s without drops)"); }
    }

    // ---- preview: every new output picture (at the media's rate, every picture during a fade) as RGBA 640x360 for the window ----
    private readonly object _previewSync = new();
    private readonly byte[][] _previewRgba = [new byte[PreviewWidth * PreviewHeight * 4], new byte[PreviewWidth * PreviewHeight * 4]];
    private int _previewHalf, _previewSerial;
    private volatile bool _previewBusy;
    private readonly AutoResetEvent _previewWake = new(false);
    private readonly Thread _previewThread;
    private volatile bool _disposed;

    /// <summary>Raised on the preview thread with the new picture (RGBA, PreviewWidth x PreviewHeight), its double-buffer half and serial.
    /// The array is reused two pictures later, so copy it at once.</summary>
    public event Action<byte[], int, int>? PreviewReady;

    // the output's picture count: the decks' play positions run on it
    private readonly OutputClock _clock = new();

    public PlayerEngine(ShowStore store)
    {
        _store = store;
        _decks = [new Deck("A", _clock), new Deck("B", _clock)];
        foreach (var d in _decks)
        {
            d.Ended += (deck, serial) => Post(() => OnEnd(deck, serial));
            d.Failed += (deck, serial) => Post(() => { _message = "Playback error"; OnEnd(deck, serial); });
            d.PrerollPicture += (deck, serial) => Post(() => OnPrerollPicture(deck, serial));
        }
        _active = _decks[0];

        _commandThread = new Thread(CommandLoop) { IsBackground = true, Name = "player commands" };
        _commandThread.Start();
        _previewThread = new Thread(PreviewLoop) { IsBackground = true, Name = "preview", Priority = ThreadPriority.BelowNormal };
        _previewThread.Start();
        _commands.Add(RebuildOutputs);
        // watches the deck on air for the preroll / fade moments of "Cut next" and "Fade next"
        _autoTimer = new System.Threading.Timer(_ =>
        {
            // Post, not Add: at exit the queue is closed while this timer may still fire (Add then threw on a pool thread = crash)
            if (Interlocked.Exchange(ref _autoQueued, 1) == 0) Post(() => { Interlocked.Exchange(ref _autoQueued, 0); CheckAuto(); });
        }, null, 500, 40);
    }

    private void CommandLoop()
    {
        foreach (var a in _commands.GetConsumingEnumerable())
        {
            try { a(); }
            catch (Exception e) { Log.Write("command failed: " + e); _message = e.Message; }
        }
    }

    private Deck Other(Deck d) => d == _decks[0] ? _decks[1] : _decks[0];
    private Cue? FindCue(string? id) => id == null ? null : _store.Read(s => s.Cues.FirstOrDefault(c => c.Id == id));

    // ================= commands (public, queued) =================

    /// <summary>From other threads (deck events, timers): queue for the command thread; while shutting down the queue is closed and the
    /// event is dropped (an Add there threw at exit).</summary>
    private void Post(Action a)
    {
        try { if (!_commands.IsAddingCompleted) _commands.Add(a); } catch (InvalidOperationException) { }
    }

    public void Play(string id) => _commands.Add(() => PlayNow(id, false));
    public void Go() => _commands.Add(GoNow);
    /// <summary>
    /// The Stop button (Peter): the cue on air stops, the NEXT cue is chosen and its first picture goes on the outputs (cued, ready for GO).
    /// The end action "Black" uses StopNow instead and stays black.
    /// </summary>
    public void Stop() => _commands.Add(() =>
    {
        var current = CurrentId();
        StopToCue(current != null ? Neighbour(current, +1) ?? _selectedId : _selectedId, "stop");
    });

    /// <summary>
    /// Stops what is on air and cues <paramref name="next"/> (its first picture goes on the outputs, ready for GO).
    /// The picture on air stays frozen until that first picture is ready, so there is no black in between. No next cue = black.
    /// Used by Stop and by choosing another cue while the last picture is held.
    /// </summary>
    private void StopToCue(string? next, string why)
    {
        var o = Other(Active());
        bool keep = next != null && o.CueId == next && o.Mode is DeckMode.Preroll or DeckMode.Prerolled;   // already loaded: keep it
        bool onAir; lock (_switchSync) onAir = !_showBlack;
        if (next != null && onAir)
        {
            // freeze the picture on air until the next cue's first picture is ready (loading takes ~0.5 s - no black in between)
            _snapDone.Reset();
            Interlocked.Exchange(ref _snapRequest, 1);
            _snapDone.Wait(150);
        }
        else _cuedCueId = null;
        _cued = next != null;
        lock (_switchSync) { _incoming = null; _showBlack = true; }
        foreach (var d in _decks) if (!(keep && d == o)) d.Stop();
        if (next != null) _selectedId = next;
        Log.Write($"{why} -> cued {FindCue(next)?.Name}");
    }
    public void TogglePause() => _commands.Add(TogglePauseNow);
    /// <summary>Remote API: pause / resume without toggling (a repeated "pause" from a button box must not resume).</summary>
    public void SetPaused(bool pause) => _commands.Add(() =>
    {
        Deck a; Deck? inc;
        lock (_switchSync) { a = _active; inc = _incoming; }
        bool playing = a.Mode == DeckMode.Playing || inc?.Mode == DeckMode.Playing;
        bool paused = !playing && (a.Mode == DeckMode.Paused || inc?.Mode == DeckMode.Paused);
        if (pause ? playing : paused) TogglePauseNow();
    });
    public void Next() => _commands.Add(() => StepNow(+1));
    public void Prev() => _commands.Add(() => StepNow(-1));

    /// <summary>
    /// Prev / Next buttons (Peter 2026-12-06). Playing: the neighbour of the cue on air plays at once (cut).
    /// Paused: like stopped - the paused cue stops and its neighbour is cued (first picture on air), not played.
    /// Stopped or holding the last picture: the neighbour of NEXT is cued (first picture on air), never played.
    /// </summary>
    private void StepNow(int step)
    {
        Deck a; Deck? inc; bool black;
        lock (_switchSync) { a = _active; inc = _incoming; black = _showBlack; }
        bool paused = (!black && a.Mode == DeckMode.Paused) || inc?.Mode == DeckMode.Paused;
        bool playing = !paused && (inc != null || (!black && a.Mode == DeckMode.Playing));
        if (playing || paused)
        {
            var id = Neighbour(CurrentId() ?? _selectedId, step);
            if (id == null) return;
            if (playing) PlayNow(id, false);
            else StopToCue(id, step > 0 ? "next in pause" : "prev in pause");
            return;
        }
        var cues = _store.Read(s => s.Cues.Select(c => c.Id).ToList());
        if (cues.Count == 0) return;
        string? from = _selectedId != null && cues.Contains(_selectedId) ? _selectedId : CurrentId();
        var next = from == null ? cues[step > 0 ? 0 : cues.Count - 1] : Neighbour(from, step);
        if (next == null) return;   // at the end of the list: stays
        Select(next);
        Log.Write($"{(step > 0 ? "next" : "prev")}: cued {FindCue(next)?.Name}");
    }
    public void Seek(long ms) => _commands.Add(() => { var a = Active(); if (a.Mode is DeckMode.Playing or DeckMode.Paused) a.SeekTo(ms); });
    /// <summary>Jumps to 10 s before the end of the cue on air and plays on (also out of a pause). Clips of 10 s or less: nothing.</summary>
    public void LastTen() => _commands.Add(() =>
    {
        var a = Active();
        if (a.Mode is not (DeckMode.Playing or DeckMode.Paused)) return;
        long len = a.LengthMs, target = len - 10_000;
        if (len <= 10_000 || a.SmoothTimeMs >= target) return;
        a.SeekTo(target);
        if (a.Mode == DeckMode.Paused) a.Pause(false);
        Log.Write($"last 10 s: {FindCue(a.CueId)?.Name} -> {target} ms");
    });
    /// <summary>Choosing a cue (click, arrow keys). While stopped this puts its first picture on the outputs.</summary>
    public void Select(string id)
    {
        _selectedId = id;
        _chosenWhilePlaying = id;   // only used while a cue plays (CheckAuto); stopped, PrerollChosen loads it anyway
        _cued = true;
        // the last picture is held (end action Hold): choosing another cue ends the hold and cues it (Peter)
        _commands.Add(() =>
        {
            Deck a; Deck? inc; bool black;
            lock (_switchSync) { a = _active; inc = _incoming; black = _showBlack; }
            if (!black && inc == null && a.Mode == DeckMode.Ended && _selectedId == id) StopToCue(id, "hold released");
        });
    }

    /// <summary>Opens the listening device from the settings (or closes it); the outputs keep running.</summary>
    public void ApplyMonitor() => ApplyMonitorInBackground(force: true);

    private readonly object _monitorSync = new();

    /// <summary>
    /// Lists the Windows playback devices and opens / closes the listening device on a pool thread. Listing takes 0.6-1.3 s
    /// (MMDevice enumeration, measured); on the command thread GO and Stop waited that long (review 2026-11-27). One at a time.
    /// </summary>
    private void ApplyMonitorInBackground(bool force) => Task.Run(() =>
    {
        if (_disposed) return;
        lock (_monitorSync)
        {
            try { ApplyMonitorNow(force); }
            catch (Exception e) { _monitorStatus = "failed: " + e.Message; Log.Write("monitor failed: " + e); }
        }
    });

    private void ApplyMonitorNow(bool force)
    {
        _monitorDevices = AudioMonitor.Devices();
        string id = _store.Read(s => s.Settings.MonitorDevice) ?? "";
        if (!force && id == _monitorId && (_monitor != null || id == "")) return;
        var old = _monitor; _monitor = null; old?.Dispose();
        _monitorId = id;
        _monitorStatus = "off";
        if (id == "" || _disposed) return;
        if (!_monitorDevices.Any(d => d.id == id)) { _monitorStatus = "device not found"; return; }
        try { _monitor = new AudioMonitor(id); _monitorStatus = "on"; Log.Write("monitor on " + _monitor.DeviceName); }
        catch (Exception e) { _monitorStatus = "failed: " + e.Message; Log.Write("monitor failed: " + e); }
    }
    public void SetGain(double db) => _gain = (float)Math.Pow(10, db / 20.0);

    private Deck Active() { lock (_switchSync) return _active; }
    private string? CurrentId() { lock (_switchSync) return _showBlack && _incoming == null ? null : _active.CueId; }

    private void GoNow()
    {
        // paused: Play continues from the pause (Peter 2026-12-06: it started the next clip)
        Deck a; Deck? inc; bool black;
        lock (_switchSync) { a = _active; inc = _incoming; black = _showBlack; }
        if ((!black && a.Mode == DeckMode.Paused) || inc?.Mode == DeckMode.Paused) { TogglePauseNow(); Log.Write("go: continue from pause"); return; }
        // while a cue plays (or is starting) Play does nothing (Peter 2026-12-06: it restarted the clip); same for Space and /api/go
        if (inc != null || (!black && a.Mode == DeckMode.Playing)) { Log.Write("go ignored: playing"); return; }
        var cues = _store.Read(s => s.Cues.Select(c => c.Id).ToList());
        if (cues.Count == 0) return;
        var id = _selectedId != null && cues.Contains(_selectedId) ? _selectedId : cues[0];
        PlayNow(id, false);
        _selectedId = Neighbour(id, +1) ?? id;
    }

    private string? Neighbour(string? id, int step)
    {
        var cues = _store.Read(s => s.Cues.Select(c => c.Id).ToList());
        int i = id == null ? -1 : cues.IndexOf(id);
        int j = i + step;
        if (i < 0) j = step > 0 ? 0 : cues.Count - 1;
        return j >= 0 && j < cues.Count ? cues[j] : null;
    }

    /// <summary>Starts a cue on the deck that is not on air; the output changes over when its first picture is there.</summary>
    private void PlayNow(string id, bool fade)
    {
        var cue = FindCue(id);
        if (cue == null) return;
        if (!File.Exists(cue.Path))
        {
            _message = "File not found: " + cue.Path;
            _store.Change(s => { var c = s.Cues.FirstOrDefault(x => x.Id == id); if (c != null) c.Missing = true; });   // tag in the list
            return;
        }
        if (cue.Missing) _store.Change(s => { var c = s.Cues.FirstOrDefault(x => x.Id == id); if (c != null) c.Missing = false; });   // back again

        // a transition still running is finished at once, so "the other deck" is free
        Deck? finishedOld = null;
        lock (_switchSync)
        {
            if (_incoming != null && _incoming.HasPicture) { finishedOld = _active; _active = _incoming; _incoming = null; _showBlack = false; }
            else _incoming = null;
        }
        if (finishedOld != null) finishedOld.Stop();

        var target = Other(Active());
        if (!(target.CueId == id && target.Mode == DeckMode.Prerolled))
            target.Load(cue, _fmt, preroll: false);
        StartIncoming(target, fade);
        _message = "";
        Log.Write($"play {cue.Name} on {target.Name} ({(fade ? "fade" : "cut")}, end: {cue.EndAction})");
    }

    private void StartIncoming(Deck deck, bool fade)
    {
        if (deck.Mode == DeckMode.Prerolled) deck.Pause(false);
        float seconds = Fade.Normalize(_store.Read(s => s.FadeMs)) / 1000f;
        lock (_switchSync) { _incoming = deck; _incomingFade = fade; _transitionFade = seconds; _fadeReset = true; }
    }

    private void StopNow()
    {
        _cued = false; _cuedCueId = null;   // Stop / "Black" = black, until a cue is chosen again
        lock (_switchSync) { _incoming = null; _showBlack = true; }
        foreach (var d in _decks) d.Stop();
    }

    private void TogglePauseNow()
    {
        Deck a; Deck? inc;
        lock (_switchSync) { a = _active; inc = _incoming; }
        if (a.Mode == DeckMode.Playing || inc?.Mode == DeckMode.Playing)
        {
            a.Pause(true);
            inc?.Pause(true);
        }
        else if (a.Mode == DeckMode.Paused || inc?.Mode == DeckMode.Paused)
        {
            a.Pause(false);
            if (inc?.Mode == DeckMode.Paused) inc.Pause(false);
        }
    }

    private void OnPrerollPicture(Deck deck, int serial)
    {
        if (serial != deck.Serial || deck.Mode != DeckMode.Preroll) return;
        deck.Mode = DeckMode.Prerolled;   // waits at picture 0 (its clock stands) until GO
        Log.Write($"prerolled {FindCue(deck.CueId)?.Name} on {deck.Name}");
    }

    /// <summary>
    /// What follows the end of a cue: Cut next / Fade next go to the next cue, Loop / Loop fade to the cue itself (Peter: a fade is
    /// nicer than a jump for clips without a clean end). Loop is done here (prerolled on the other deck), so a change of the end action
    /// while playing applies at once. Null = nothing follows (Hold, Black, or no next cue).
    /// </summary>
    private (string? target, bool fade, bool loop) Follow(Cue cue) => cue.EndAction switch
    {
        // Cut / Fade next play the cue marked NEXT (Peter 2026-12-06: a row clicked while playing must follow, not the list neighbour);
        // NEXT is the neighbour unless someone chose another one. NEXT = the cue itself (last in the list) = nothing follows.
        EndAction.Next => (NextAfter(cue), false, false),
        EndAction.Fade => (NextAfter(cue), true, false),
        EndAction.Loop => (cue.Id, false, true),
        EndAction.LoopFade => (cue.Id, true, true),
        // jump: the chosen cue; gone (removed) or none chosen = nothing follows (Hold). Jumping to itself is a loop.
        EndAction.Jump or EndAction.JumpFade when JumpTarget(cue) is { } t => (t, cue.EndAction == EndAction.JumpFade, t == cue.Id),
        _ => (null, false, false),
    };

    private string? NextAfter(Cue cue)
    {
        var sel = _selectedId;
        if (sel != null && sel != cue.Id && _store.Read(s => s.Cues.Any(c => c.Id == sel))) return sel;
        return Neighbour(cue.Id, +1);
    }

    /// <summary>The jump target of a cue if it is still in the list, else null.</summary>
    private string? JumpTarget(Cue cue) => cue.JumpTo is { } t && _store.Read(s => s.Cues.Any(c => c.Id == t)) ? t : null;

    /// <summary>
    /// Every 40 ms: near the end of the cue on air, preroll what follows it and start the fade in time; while stopped, keep the chosen
    /// cue prerolled. The end action is read here every time, so changing it while the cue plays always applies: a deck prerolled
    /// for another follow-up is dropped and the right one loaded.
    /// </summary>
    private void CheckAuto()
    {
        Deck a; Deck? inc; bool black;
        lock (_switchSync) { a = _active; inc = _incoming; black = _showBlack; }
        // the audio choice can change while a cue plays: follow it on the decks that are heard
        if (!black) SyncAudio(a);
        if (inc != null) SyncAudio(inc);
        // still pictures: the display time can change while the picture is on air
        foreach (var d in _decks)
            if (d.StillMs >= 0 && FindCue(d.CueId) is { } sc) d.StillMs = Still.Normalize(sc.StillSeconds) * 1000;
        // a cue that has a video track that cannot be decoded never delivers a picture: after 2 s it goes on air
        // with a black picture and its sound instead of waiting forever
        if (inc != null && !inc.HasPicture && !inc.AudioOnly && inc.Mode == DeckMode.Playing && Environment.TickCount64 - inc.LoadedAt > 2000)
        {
            inc.AudioOnly = true;
            var name = FindCue(inc.CueId)?.Name;
            _message = $"No picture from {name}: {inc.VideoError ?? "video could not be decoded"} - sound only";
            Log.Write(_message);
        }
        // the FFmpeg sound of the cue on air could not be read: say so once per load (it plays silent - before only in the log)
        if (!black && a.AudioError is { } audioErr && _audioErrorShown != a.Serial)
        {
            _audioErrorShown = a.Serial;
            _message = $"No sound from {FindCue(a.CueId)?.Name}: {audioErr}";
            Log.Write(_message);
        }
        if (black && inc == null) { PrerollChosen(a); return; }
        if (inc != null || a.Mode != DeckMode.Playing) return;
        var cue = FindCue(a.CueId);
        if (cue == null) return;
        var o = Other(a);
        var (target, fade, loop) = Follow(cue);
        bool oLoading = o.Mode is DeckMode.Preroll or DeckMode.Prerolled;
        if (target == null)
        {
            if (oLoading) { o.Stop(); Log.Write($"{cue.Name}: end action now {cue.EndAction}, prerolled deck {o.Name} dropped"); }
            return;
        }
        if (oLoading && o.CueId != target)
        {
            o.Stop();   // the end action changed: loaded for another follow-up
            Log.Write($"{cue.Name}: end action now {cue.EndAction}, prerolled deck {o.Name} dropped");
            return;
        }
        long len = a.LengthMs;
        if (len <= 0) return;
        long rem = len - a.SmoothTimeMs;
        long fadeMs = fade ? Fade.Normalize(_store.Read(s => s.FadeMs)) : 0;

        // a cue chosen by hand while playing is loaded on the second deck at once (Peter), the list neighbour only shortly before the end
        bool chosen = !loop && _chosenWhilePlaying == target;
        if ((chosen || rem < fadeMs + PrerollLeadMs) && o.Mode == DeckMode.Idle)
        {
            var next = FindCue(target);
            // audio-only files are not prerolled (the preroll waits for a picture); they start at the end instead
            if (next != null && File.Exists(next.Path) && next.HasVideo != false && next.Unsupported == null)
            {
                o.Load(next, _fmt, preroll: true);
                Log.Write($"preroll {next.Name} on {o.Name} ({rem} ms before the end of {cue.Name}, {cue.EndAction})");
            }
        }
        if (fade && rem <= fadeMs && o.CueId == target && o.Mode == DeckMode.Prerolled)
        {
            StartIncoming(o, fade: true);
            if (!loop) _selectedId = Neighbour(target, +1) ?? target;
            Log.Write($"fade {cue.Name} -> {FindCue(target)?.Name} ({fadeMs} ms, {cue.EndAction}; length {len}, estimated {len - rem})");
        }
    }

    private volatile string? _chosenWhilePlaying;   // NEXT chosen by hand while a cue is on air: preroll it now
    private string? _prerollFailedPath;
    private int _audioErrorShown = -1;

    /// <summary>
    /// Stopped (output black): the chosen cue is loaded on the deck that is not on air and paused at its first picture.
    /// The preview shows that picture (Peter: choosing a clip in stop mode must show its first frame); the outputs stay black.
    /// GO then starts it at once, because PlayNow takes a prerolled deck as it is.
    /// </summary>
    private void PrerollChosen(Deck active)
    {
        var ids = _store.Read(s => s.Cues.Select(c => c.Id).ToList());
        string? want = _selectedId != null && ids.Contains(_selectedId) ? _selectedId : ids.FirstOrDefault();
        var o = Other(active);
        if (want == null) { if (o.Mode != DeckMode.Idle) o.Stop(); return; }
        var cue = FindCue(want);
        // a chosen cue whose picture cannot be decoded: black instead of the previous cue's picture (Peter: the old frame stayed)
        if (cue?.Unsupported != null || (o.CueId == want && o.Mode == DeckMode.Preroll && Environment.TickCount64 - o.LoadedAt > 3000))
        {
            if (_cuedCueId != null) _cuedCueId = null;
            if (cue?.Unsupported != null && o.Mode != DeckMode.Idle) o.Stop();
            return;
        }
        if (o.CueId == want && o.Mode is DeckMode.Preroll or DeckMode.Prerolled) return;
        if (cue == null || !File.Exists(cue.Path) || cue.HasVideo == false)
        {
            if (o.Mode != DeckMode.Idle) o.Stop();
            if (cue != null && cue.HasVideo != false && _prerollFailedPath != cue.Path) { _prerollFailedPath = cue.Path; Log.Write("preview: file not found " + cue.Path); }
            return;
        }
        o.Load(cue, _fmt, preroll: true);
    }

    /// <summary>Command thread: the deck follows the current audio choice of its cue (channels, live).</summary>
    private void SyncAudio(Deck d)
    {
        var c = FindCue(d.CueId);
        if (c == null) return;
        var sel = AudioChoice.Normalize(c.Audio, c);
        if (d.AudioSel != sel)
        {
            d.AudioSel = sel;
            Log.Write($"audio {c.Name} on {d.Name}: {sel}");
        }
    }

    private void OnEnd(Deck deck, int serial)
    {
        if (serial != deck.Serial) return;   // a newer command already changed this deck
        Deck a; Deck? inc;
        lock (_switchSync) { a = _active; inc = _incoming; }
        if (deck != a)
        {
            // the incoming deck ended before it went on air (very short file) - nothing to do, it keeps its last picture
            deck.Stop(keepPicture: true);
            return;
        }
        var cue = FindCue(deck.CueId);
        var action = cue?.EndAction ?? EndAction.Stop;
        Log.Write($"end of {cue?.Name} on {deck.Name} -> {action} (length {deck.LengthMs}, last estimate {deck.SmoothTimeMs})");
        if (action is EndAction.Next or EndAction.Fade or EndAction.Loop or EndAction.LoopFade or EndAction.Jump or EndAction.JumpFade)
        {
            if (inc != null) { deck.Stop(keepPicture: true); return; }   // fade already running: hold the last picture under it
            var (target, fade, loop) = Follow(cue!);
            if (target != null)
            {
                var o = Other(deck);
                if (o.CueId == target && o.Mode == DeckMode.Prerolled) StartIncoming(o, fade);
                else PlayNow(target, fade);
                if (!loop) _selectedId = Neighbour(target, +1) ?? target;
                deck.Stop(keepPicture: true);
                return;
            }
            action = EndAction.Hold;
        }
        if (action == EndAction.Stop) { StopNow(); return; }
        // hold: the last picture stays on the output
        deck.Stop(keepPicture: true);
    }

    // ================= outputs =================

    private void RebuildOutputs()
    {
        // stop the old output thread and senders
        _sendStop?.Cancel();
        // an output thread that does not stop (stuck in a driver call) may still use the senders and buffers: then they are left
        // alone (a leak, logged) instead of freed under it - freeing them crashed the program (review 2026-11-27)
        bool stopped = _sendThread == null || _sendThread.Join(5000);
        if (stopped)
        {
            _ndi?.Dispose(); _omt?.Dispose(); _sdi?.Dispose(); _hdmi?.Dispose();
        }
        else Log.Write("output thread did not stop within 5 s - its senders and buffers are not freed");
        _ndi = null; _omt = null; _sdi = null; _hdmi = null;
        // a cue chosen before the outputs were (re)built stays chosen: at program start (first cue) and after a restart (--cue)
        // its first picture must come on the new outputs (StopNow alone made them black - found 2026-12-05)
        bool wasCued = _cued;
        StopNow();
        _cued = wasCued && _selectedId != null;

        var settings = _store.Read(s => s.Settings);
        var fmt = OutputFormat.Find(settings.Format);
        SetGain(settings.GainDb);
        _outCh = ShowSettings.AudioOutOk(settings.AudioOut);

        // the preview thread may still read the preview copy: wait for it before freeing
        for (int w = 0; w < 100 && _previewBusy; w++) Thread.Sleep(5);
        _previewBusy = true;
        int size = fmt.Width * fmt.Height * 2;
        if (stopped) foreach (var p in new[] { _black, _mix, _previewSrc, _cuedFrame }) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
        _black = Marshal.AllocHGlobal(size); FillBlack(_black, size);
        _mix = Marshal.AllocHGlobal(size);
        _previewSrc = Marshal.AllocHGlobal(size);
        _cuedFrame = Marshal.AllocHGlobal(size); FillBlack(_cuedFrame, size);
        _cuedKey = -1; _cuedCueId = null;
        foreach (var d in _decks) d.Allocate(fmt);
        _clock.FrameMs = fmt.FrameSeconds * 1000;
        _fmt = fmt;
        _previewBusy = false;

        string name = string.IsNullOrWhiteSpace(settings.SourceName) ? ShowSettings.DefaultSourceName : settings.SourceName.Trim();
        Log.Step("outputs: buffers");
        _ndiStatus = "off";
        if (settings.Ndi)
        {
            if (!NdiNative.Load()) _ndiStatus = NdiNative.Status;
            else
            {
                try { _ndi = new NdiSender(name); _ndiStatus = "on"; }
                catch
                {
                    // NDIlib_send_create gives no reason; the usual one is a second sender with the same name on this PC
                    _ndiStatus = $"name '{name}' already in use on this PC";
                }
            }
        }
        Log.Step($"outputs: NDI {_ndiStatus}");
        _omtStatus = "off";
        if (settings.Omt)
        {
            try { _omt = new OmtSender(name); _omtStatus = "on"; }
            catch (Exception e) { _omtStatus = "failed: " + e.Message; }
        }
        Log.Step($"outputs: OMT {_omtStatus}");
        // SDI: the ports are looked up again on every rebuild (an UltraStudio can be plugged in later)
        _sdiPorts = SdiOutput.Ports();
        Log.Step($"outputs: SDI ports listed ({_sdiPorts.Count})");
        _sdiStatus = "off";
        if (settings.Sdi)
        {
            if (_sdiPorts.Count == 0) _sdiStatus = "no device (Blackmagic Desktop Video)";
            else
            {
                try { _sdi = new SdiOutput(settings.SdiPort, fmt, _outCh); _sdiStatus = "on"; }
                catch (Exception e) { _sdiStatus = e.Message; Log.Write("SDI failed: " + e); }
            }
        }
        Log.Step($"outputs: SDI {_sdiStatus}");
        // HDMI: full screen on a monitor other than the control window's
        _hdmiScreens = HdmiOutput.Screens(ControlScreen);
        _hdmiStatus = "off";
        if (settings.Hdmi)
        {
            var scr = _hdmiScreens.FirstOrDefault(s => s.Id == settings.HdmiScreen) ?? (settings.HdmiScreen == "" ? _hdmiScreens.FirstOrDefault() : null);
            if (scr == null) _hdmiStatus = _hdmiScreens.Count == 0 ? "no second monitor" : "monitor not found";
            else
            {
                try { _hdmi = new HdmiOutput(scr.Id, fmt); _hdmiStatus = "on"; }
                catch (Exception e) { _hdmiStatus = "failed: " + e.Message; Log.Write("HDMI failed: " + e); }
            }
        }
        Log.Step($"outputs: HDMI {_hdmiStatus}");
        Log.Write($"outputs {fmt.Id} name '{name}' sound {_outCh} ch: NDI {_ndiStatus}, OMT {_omtStatus} {_omt?.Address}, SDI {_sdiStatus} {_sdi?.PortName}, HDMI {_hdmiStatus} {_hdmi?.Name}");
        _sendStop = new CancellationTokenSource();
        var token = _sendStop.Token;
        var ndi = _ndi; var omt = _omt; var sdi = _sdi; var hdmi = _hdmi;
        _sendThread = new Thread(() => SendLoop(fmt, ndi, omt, sdi, hdmi, token)) { IsBackground = true, Name = "output", Priority = ThreadPriority.AboveNormal };
        _sendThread.Start();
        Log.Step("outputs: running");

        // listing the Windows audio devices takes 0.6-1.3 s (measured): in the background, the commands need not wait for it
        ApplyMonitorInBackground(force: false);   // stays open across output changes; opened here at start
    }

    private static unsafe void FillBlack(IntPtr p, int size)
    {
        uint* d = (uint*)p;
        for (int i = 0; i < size / 4; i++) d[i] = 0x10801080;   // U=0x80 Y=0x10 V=0x80 Y=0x10 (little endian)
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private void SendLoop(OutputFormat fmt, NdiSender? ndi, OmtSender? omt, SdiOutput? sdi, HdmiOutput? hdmi, CancellationToken ct)
    {
        timeBeginPeriod(1);
        var net = new NetSend(fmt.Width * fmt.Height * 2);
        if (omt != null) net.Add("OMT", (p, ts) => { FailTest("OMT"); omt.SendVideo(p, fmt, ts); }, (a, c, n, ts) => omt.SendAudio(a, c, n, SampleRate, ts), s => _omtStatus = s);
        if (ndi != null) net.Add("NDI", (p, ts) => { FailTest("NDI"); ndi.SendVideo(p, fmt); }, (a, c, n, ts) => ndi.SendAudio(a, c, n, SampleRate), s => _ndiStatus = s);
        try
        {
            var sw = Stopwatch.StartNew();
            double frame = fmt.FrameSeconds;
            long frameUs = (long)(frame * 1_000_000);
            int bytes = fmt.Width * fmt.Height * 2;
            long tick = 0, tickBase = 0, lastPreviewKey = long.MinValue;
            long clockBase = _clock.Tick;   // a restarted loop continues the decks' clock
            double fadeElapsed = 0, secondStart = 0;
            var planar = new float[MaxChannels * 4096];
            int outCh = _outCh;
            long lastErrorLog = -1;
            while (!ct.IsCancellationRequested)
            {
              try
              {
                double due = tick * frame;   // stream time of this frame (time stamps, sound sample positions)
                if (sdi != null)
                {
                    // SDI on: the card's clock sets the pace - wait until it has shown a frame and has room for the next one
                    if (!sdi.WaitFree(500))
                    {
                        if (ct.IsCancellationRequested) break;
                        Log.Write("SDI output stopped taking frames, continuing on the PC clock");
                        _sdiStatus = "stopped (device gone?)";
                        sdi = null;
                        tickBase = tick; sw.Restart(); secondStart = 0; Interlocked.Exchange(ref _sentThisSecond, 0);   // the fps count runs on the restarted clock
                        continue;
                    }
                }
                else
                {
                    double localDue = (tick - tickBase) * frame;
                    double wait = localDue - sw.Elapsed.TotalSeconds;
                    if (wait > 0.002) { Thread.Sleep((int)((wait - 0.0015) * 1000)); continue; }
                    while (sw.Elapsed.TotalSeconds < localDue) Thread.SpinWait(20);

                    double late = sw.Elapsed.TotalSeconds - localDue;
                    if (late > 3 * frame)
                    {
                        long skip = (long)(late / frame);
                        tick += skip;
                        Interlocked.Add(ref _skipped, (int)skip);
                        continue;
                    }
                }

                // ---- the decks' clock: this output picture; then each deck starts / reports preroll and end ----
                _clock.Set(clockBase + tick);
                foreach (var d in _decks) d.Tick();

                // ---- which deck(s) and how much of each ----
                Deck a; Deck? inc; bool fade, black; float fadeSeconds;
                lock (_switchSync)
                {
                    if (_fadeReset) { fadeElapsed = 0; _fadeReset = false; }
                    a = _active; inc = _incoming; fade = _incomingFade; black = _showBlack; fadeSeconds = _transitionFade;
                }
                float alpha = -1;   // >= 0: share of the incoming deck in the mix
                if (inc != null && (inc.HasPicture || inc.AudioOnly) && inc.Mode is DeckMode.Playing or DeckMode.Paused)
                {
                    if (!fade) CompleteSwitch(a, inc, ref a, ref inc, ref black);
                    else
                    {
                        if (inc.Mode == DeckMode.Playing) fadeElapsed += frame;   // a pause freezes the fade
                        alpha = (float)Math.Min(1.0, fadeElapsed / Math.Max(0.02, fadeSeconds));
                        if (alpha >= 1f) { CompleteSwitch(a, inc, ref a, ref inc, ref black); alpha = -1; }
                    }
                }

                // ---- picture ----
                long serialA = 0;
                IntPtr pa = black ? IntPtr.Zero : a.Acquire(out serialA);
                IntPtr pic;
                long key;
                if (alpha >= 0 && inc != null)
                {
                    IntPtr pb = inc.Acquire(out _);
                    Blend(pa == IntPtr.Zero ? _black : pa, pb == IntPtr.Zero ? _black : pb, _mix, bytes, alpha);
                    pic = _mix;
                    key = tick | (1L << 62);   // every picture of a fade is new
                }
                else
                {
                    pic = pa == IntPtr.Zero ? _black : pa;
                    key = pa == IntPtr.Zero ? -1 : serialA * 2 + (a == _decks[1] ? 1 : 0);
                }
                // stopped and a cue was chosen: the outputs show the first picture of that cue (Peter: the director sees the clip is ready,
                // nobody starts on black). Copied from the prerolled deck only once its picture has settled (the preroll shows a few
                // pictures before the pause and the jump back to the start take effect - those must not go on air). Until a new one has
                // settled, the last cued picture stays, so choosing another cue never flashes black.
                if (Volatile.Read(ref _snapRequest) == 1)
                {
                    unsafe { Buffer.MemoryCopy((void*)pic, (void*)_cuedFrame, bytes, bytes); }
                    _cuedKey = -2;
                    _cuedCueId = FrozenId;
                    Interlocked.Exchange(ref _snapRequest, 0);
                    _snapDone.Set();
                }
                if (black && (_cued || inc != null))
                {
                    // a new picture is taken only while waiting (cued); once GO started a cue, the cued picture just stays until it runs
                    var o = Other(a);
                    // the deck's copy of the cue's very first picture (frame 0 from its reader) - once per loaded cue
                    long cueKey = (long)o.Serial * 2 + (o == _decks[1] ? 1 : 0);
                    var cueId = o.CueId;
                    if (inc == null && o.Mode is DeckMode.Preroll or DeckMode.Prerolled && o.HasFirstPicture
                        && (cueKey != _cuedKey || cueId != _cuedCueId) && o.CopyFirstPicture(_cuedFrame, bytes))
                    {
                        _cuedKey = cueKey;
                        _cuedCueId = cueId;
                        Log.Write($"cued picture of {FindCue(cueId)?.Name} from deck {o.Name}");
                    }
                    if (_cuedCueId != null) { pic = _cuedFrame; key = _cuedKey | (1L << 61); }
                }
                IntPtr previewPic = pic;
                long ts = (long)(due * 10_000_000);
                int n = 0;
                try
                {
                    // each output on its own: one that fails is dropped, the others go on (before 0.1.0.42 any exception ended the
                    // whole loop - e.g. a DeckLink call failing when the SDI device is unplugged stopped NDI/OMT/HDMI too)
                    if (sdi != null && !Guard(() => sdi.SendVideo(pic), "SDI", s => _sdiStatus = s)) { sdi = null; tickBase = tick; sw.Restart(); secondStart = 0; Interlocked.Exchange(ref _sentThisSecond, 0); }
                    if (hdmi != null && !Guard(() => hdmi.Send(pic), "HDMI", s => _hdmiStatus = s)) hdmi = null;
                    // a new picture also goes to the preview, unless it is still busy with the last one
                    if (key != lastPreviewKey && !_previewBusy)
                    {
                        lastPreviewKey = key;
                        unsafe { Buffer.MemoryCopy((void*)previewPic, (void*)_previewSrc, bytes, bytes); }
                        _previewBusy = true;
                        _previewWake.Set();
                    }

                    // ---- sound for exactly this picture's interval ----
                    long s0 = (long)Math.Round(tick * frame * SampleRate);
                    long s1 = (long)Math.Round((tick + 1) * frame * SampleRate);
                    n = (int)Math.Min(s1 - s0, 4096);
                    Array.Clear(planar, 0, outCh * n);
                    float gain = _gain;
                    if (!black) a.MixAudio(planar, n, outCh, alpha >= 0 ? gain * (1 - alpha) : gain);
                    if (alpha >= 0 && inc != null) inc.MixAudio(planar, n, outCh, gain * alpha);

                    // OMT / NDI: picture (copied once, shared) and sound handed to their own send threads (0.1.0.60)
                    if (net.Count > 0)
                    {
                        long tp = Stopwatch.GetTimestamp();
                        net.Post(pic, key, planar, outCh, n, ts);
                        if (SlowTrace && Stopwatch.GetElapsedTime(tp).TotalMilliseconds > 5) Log.Write($"slow post: {Stopwatch.GetElapsedTime(tp).TotalMilliseconds:0.0} ms");
                    }
                }
                finally
                {
                    a.Release();
                    inc?.Release();
                }

                if (sdi != null && !Guard(() => sdi.SendAudio(planar, outCh, n), "SDI", s => _sdiStatus = s)) { sdi = null; tickBase = tick; sw.Restart(); secondStart = 0; Interlocked.Exchange(ref _sentThisSecond, 0); }
                if (_monitor is { } mon && !Guard(() => mon.Write(planar, outCh, n), "Monitor", s => _monitorStatus = s)) { if (_monitor == mon) _monitor = null; }

                tick++;
                Interlocked.Increment(ref _sentThisSecond);
                double t = sw.Elapsed.TotalSeconds;
                if (t - secondStart >= 1.0)
                {
                    _sentFps = Interlocked.Exchange(ref _sentThisSecond, 0);
                    var act = Active();
                    _decodedFps = act.TakeDecodedCount();
                    Other(act).TakeDecodedCount();
                    secondStart = t;
                    var ns = net.TakeStats(out int netDropped);
                    if (ns != null) Log.Write("network send behind: " + ns);
                    CheckTooSlow(a, black, fmt, netDropped);
                }
              }
              catch (Exception e)
              {
                // a fault in one frame (mixing, a deck) must not end the output: log it at most once a second, skip the frame, go on
                long nowMs = sw.ElapsedMilliseconds;
                if (lastErrorLog < 0 || nowMs - lastErrorLog > 1000) { Log.Write("output frame failed: " + e); lastErrorLog = nowMs; }
                _message = "Output error: " + e.Message;
                tick++;
              }
            }
        }
        catch (Exception e)
        {
            Log.Write("output loop failed: " + e);
            _message = "Output failed: " + e.Message;
        }
        finally { net.Dispose(); timeEndPeriod(1); }
    }

    private static readonly string? FailOutTest = Environment.GetEnvironmentVariable("CUEPLAYER_TEST_FAILOUT");
    private static readonly long FailOutStart = Environment.TickCount64;
    private static void FailTest(string name) { if (FailOutTest == name && Environment.TickCount64 - FailOutStart > 3000) throw new InvalidOperationException("test failure"); }

    /// <summary>
    /// Output thread: runs one output's call. An exception drops that output (status shows why, logged once) - the other outputs
    /// and the clock keep running. False = this output failed and must not be used again until the outputs are rebuilt.
    /// </summary>
    private static bool Guard(Action send, string name, Action<string> setStatus)
    {
        try
        {
            // test: CUEPLAYER_TEST_FAILOUT=NDI|OMT|SDI|HDMI|Monitor makes that output throw 3 s after the start
            FailTest(name);
            send();
            return true;
        }
        catch (Exception e)
        {
            Log.Write($"{name} output failed, dropped until restart: {e}");
            setStatus("failed: " + e.Message);
            return false;
        }
    }

    /// <summary>Output thread: the incoming deck goes on air; the old one is stopped on the command thread.</summary>
    private void CompleteSwitch(Deck oldDeck, Deck newDeck, ref Deck a, ref Deck? inc, ref bool black)
    {
        lock (_switchSync)
        {
            if (_incoming != newDeck) return;   // a command changed it meanwhile
            _active = newDeck; _incoming = null; _showBlack = false;
        }
        a = newDeck; inc = null; black = false;
        if (oldDeck != newDeck)
            _commands.Add(() => { lock (_switchSync) if (oldDeck == _active || oldDeck == _incoming) return; oldDeck.Stop(); });
    }

    /// <summary>dst = a * (1 - alpha) + b * alpha, byte by byte (fine for UYVY: Y, U and V are all linear around their offsets).</summary>
    private static unsafe void Blend(IntPtr a, IntPtr b, IntPtr dst, int bytes, float alpha)
    {
        ushort w = (ushort)Math.Clamp((int)(alpha * 256), 0, 256), iw = (ushort)(256 - w);
        byte* pa = (byte*)a, pb = (byte*)b, pd = (byte*)dst;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var vw = new Vector<ushort>(w);
            var viw = new Vector<ushort>(iw);
            int vs = Vector<byte>.Count;
            for (; i <= bytes - vs; i += vs)
            {
                Vector.Widen(*(Vector<byte>*)(pa + i), out var al, out var ah);
                Vector.Widen(*(Vector<byte>*)(pb + i), out var bl, out var bh);
                var rl = Vector.ShiftRightLogical(al * viw + bl * vw, 8);
                var rh = Vector.ShiftRightLogical(ah * viw + bh * vw, 8);
                *(Vector<byte>*)(pd + i) = Vector.Narrow(rl, rh);
            }
        }
        for (; i < bytes; i++) pd[i] = (byte)((pa[i] * iw + pb[i] * w) >> 8);
    }

    // ================= preview =================

    private void PreviewLoop()
    {
        while (!_disposed)
        {
            _previewWake.WaitOne();
            if (_disposed) return;
            int half = 1 - _previewHalf;
            var dst = _previewRgba[half];
            try { ConvertPreview(_previewSrc, _fmt, dst); }
            finally { _previewBusy = false; }
            int serial;
            lock (_previewSync) { _previewHalf = half; serial = ++_previewSerial; }
            try { PreviewReady?.Invoke(dst, half, serial); } catch (Exception e) { Log.Write("preview handler failed: " + e.Message); }
        }
    }

    /// <summary>UYVY at output size -> RGBA 640x360 with an area filter (average over each f x f block, f = 2/3/6), BT.709 limited range.</summary>
    private static unsafe void ConvertPreview(IntPtr pic, OutputFormat fmt, byte[] dst)
    {
        int f = Math.Max(1, fmt.Width / PreviewWidth);
        int step = f >= 4 ? 2 : 1;                      // 2160p: every other pixel of the 6x6 block is enough
        int stride = fmt.Width * 2;
        byte* src = (byte*)pic;
        fixed (byte* d = dst)
        {
            for (int py = 0; py < PreviewHeight; py++)
            {
                byte* o = d + py * PreviewWidth * 4;
                for (int px = 0; px < PreviewWidth; px++, o += 4)
                {
                    int sy = 0, n = 0, su = 0, sv = 0, nc = 0;
                    int x0 = px * f, xc = x0 + f / 2;
                    for (int yy = 0; yy < f; yy += step)
                    {
                        byte* row = src + (long)(py * f + yy) * stride;
                        for (int xx = 0; xx < f; xx += step)
                        {
                            int x = x0 + xx;
                            sy += row[(x >> 1) * 4 + ((x & 1) == 0 ? 1 : 3)];
                            n++;
                        }
                        byte* qc = row + (xc >> 1) * 4;
                        su += qc[0]; sv += qc[2]; nc++;
                    }
                    float c = 1.164f * (sy / (float)n - 16), u = su / (float)nc - 128, v = sv / (float)nc - 128;
                    o[0] = Clamp(c + 1.793f * v);
                    o[1] = Clamp(c - 0.213f * u - 0.533f * v);
                    o[2] = Clamp(c + 2.112f * u);
                    o[3] = 255;
                }
            }
        }
    }

    private static byte Clamp(float v) => v < 0 ? (byte)0 : v > 255 ? (byte)255 : (byte)v;

    /// <summary>The newest preview picture (RGBA, PreviewWidth x PreviewHeight) and its serial number.</summary>
    public (byte[] rgba, int serial, int width, int height) Preview() { lock (_previewSync) return (_previewRgba[_previewHalf], _previewSerial, PreviewWidth, PreviewHeight); }

    // ================= state for the page =================

    /// <summary>What is on air, chosen and cued, and where (no side effects: the level meter peaks are NOT taken). Page and remote API.</summary>
    public sealed record PlayState(string State, string? CurrentId, string? SelectedId, string? IncomingId, bool Fading, string? PrerolledId,
                                   string? CuedId, long PositionMs, long LengthMs, string Jump);

    public PlayState ReadPlayState(List<Cue> cues)
    {
        Deck a; Deck? inc; bool black, fade;
        lock (_switchSync) { a = _active; inc = _incoming; black = _showBlack; fade = _incomingFade; }

        string state;
        if (black && inc == null) state = "stopped";
        else if (black) state = "starting";
        else state = a.Mode switch
        {
            DeckMode.Playing => "playing",
            DeckMode.Paused => "paused",
            DeckMode.Ended => "ended",
            _ => inc != null ? "starting" : "stopped",
        };
        string? currentId = black ? null : a.CueId;
        long pos = 0, len = 0;
        // position on the output clock: the countdown of the last 10 s ticks evenly
        if (a.Mode is DeckMode.Playing or DeckMode.Paused && !black) { len = a.LengthMs; pos = Math.Min(a.SmoothTimeMs, len > 0 ? len : long.MaxValue); }
        var cur = cues.FirstOrDefault(c => c.Id == currentId);
        if (len == 0 && cur != null) len = cur.DurationMs;
        var other = Other(a);
        return new PlayState(state, currentId, _selectedId, inc?.CueId,
            Fading: inc != null && fade && inc.HasPicture,
            PrerolledId: inc == null && other.Mode == DeckMode.Prerolled ? other.CueId : null,
            CuedId: black && (_cued || inc != null) && _cuedCueId != FrozenId ? _cuedCueId : null,   // stopped: this cue's first picture is on the outputs
            PositionMs: pos, LengthMs: len,
            Jump: $"{a.Name}:{a.Jumps}");   // changes on every new cue and every seek
    }

    /// <param name="withList">false = without the cue list and its audio choices (the page keeps the last ones): the window sends
    /// them only when the show changed - with a long list they were most of the 10 messages a second (review 2026-11-27)</param>
    public object Snapshot(bool withList = true)
    {
        var (cues, settings, listPath, modified, fadeMs) = _store.Read(s => (s.Cues.ToList(), s.Settings, s.PlaylistPath, s.Modified, Fade.Normalize(s.FadeMs)));
        var p = ReadPlayState(cues);
        bool black; Deck a;
        lock (_switchSync) { a = _active; black = _showBlack; }
        return new
        {
            type = "state",
            state = p.State,
            currentId = p.CurrentId,
            selectedId = p.SelectedId,
            incomingId = p.IncomingId,
            fading = p.Fading,
            prerolledId = p.PrerolledId,
            positionMs = p.PositionMs,
            jump = p.Jump,
            cuedId = p.CuedId,
            lengthMs = p.LengthMs,
            message = _message,
            fps = _sentFps,
            decodedFps = _decodedFps,
            skipped = _skipped,
            slow = _slow,
            format = _fmt.Id,
            audioChannels = _outCh,
            // sample peaks of the file on air, per channel in file order (0..1), since the last state message: the level meters
            meter = black ? Array.Empty<float>() : a.TakePeaks(),
            ndi = new { status = _ndiStatus, connections = SafeConnections(() => _ndi?.Connections ?? 0) },
            omt = new { status = _omtStatus, address = _omt?.Address ?? "", connections = SafeConnections(() => _omt?.Connections ?? 0) },
            hdmi = new
            {
                status = _hdmi != null && !_hdmiStatus.StartsWith("failed") ? _hdmi.Status : _hdmiStatus,
                name = _hdmi?.Name ?? "",
                screens = _hdmiScreens.Select(s => new { id = s.Id, name = s.Name }),
                repeated = _hdmi?.Repeated ?? 0,
                dropped = _hdmi?.Dropped ?? 0,
            },
            monitor = new { status = _monitorStatus, devices = _monitorDevices.Select(d => new { d.id, d.name }) },
            sdi = new { status = _sdiStatus, port = _sdi?.PortName ?? "", ports = _sdiPorts, late = _sdi?.Late ?? 0, dropped = _sdi?.Dropped ?? 0 },
            settings,
            remote = RemoteStatus,
            cues = withList ? cues : null,
            // what each file offers for the audio dropdown (the rules live in AudioChoice only)
            audioOptions = !withList ? null : cues.ToDictionary(c => c.Id, c => AudioChoice.Options(c).Where(o => o.value != AudioChoice.All || _outCh > 2 || c.Audio == AudioChoice.All).Select(o => new { value = o.value, label = o.label })),
            playlist = new { name = MainForm.PlaylistName(listPath), path = listPath ?? "", modified, fadeMs },
            formats = OutputFormat.All.Select(f => f.Id),
            version = typeof(PlayerEngine).Assembly.GetName().Version?.ToString() ?? "",
        };
    }

    private static int SafeConnections(Func<int> f) { try { return f(); } catch { return 0; } }

    /// <summary>Status of the remote HTTP control (set by RemoteHttp), shown with the output status in the settings.</summary>
    public volatile string RemoteStatus = RemoteHttp.Off;

    /// <summary>Remote API: output format, status of each output and the last message (no side effects).</summary>
    public object OutputStatus() => new
    {
        format = _fmt.Id,
        ndi = _ndiStatus,
        omt = _omtStatus,
        sdi = _sdiStatus,
        hdmi = _hdmi != null && !_hdmiStatus.StartsWith("failed") ? _hdmi.Status : _hdmiStatus,
        receivers = new
        {
            // one receiver opens two connections (picture, sound) - same rule as the header
            ndi = (SafeConnections(() => _ndi?.Connections ?? 0) + 1) / 2,
            omt = (SafeConnections(() => _omt?.Connections ?? 0) + 1) / 2,
        },
        message = _message,
    };

    /// <summary>Test helper: a signature of the picture the outputs show while stopped (luma samples of the cued picture).</summary>
    public unsafe long CuedSignature()
    {
        if (_cuedFrame == IntPtr.Zero || _cuedCueId == null) return 0;
        byte* p = (byte*)_cuedFrame;
        int w = _fmt.Width, h = _fmt.Height;
        long sig = 17;
        for (int y = h / 32; y < h; y += h / 16) for (int x = w / 32; x < w; x += w / 16) sig = sig * 31 + p[(y * w + x) * 2 + 1] / 8;
        return sig & 0xFFFFFF;
    }

    /// <summary>Test helper: the HDMI render thread reads back the centre pixel of what it drew.</summary>
    public string HdmiCheck()
    {
        var h = _hdmi;
        if (h == null) return "no hdmi";
        h.GrabCenter = true;
        for (int i = 0; i < 50 && h.GrabCenter; i++) Thread.Sleep(10);
        return $"{h.CenterPixel}, presented {h.Presented}, repeated {h.Repeated}, dropped {h.Dropped}";
    }

    /// <summary>Test helper: FFmpeg sound diagnostics of the deck on air.</summary>
    public string AudioStats() => Active().FfmpegAudioStats;

    /// <summary>Reads the length of a file (for the cue list), without playing it.</summary>
    public async Task<long> ProbeDurationAsync(string path) => (await ProbeInfoAsync(path)).durationMs;

    /// <summary>Length, channels of each audio track and whether there is video (for the cue list and the audio choices), read by FFmpeg.</summary>
    public Task<(long durationMs, List<int> audioTracks, bool hasVideo, bool rates48)> ProbeInfoAsync(string path)
    {
        // still pictures: picture yes, sound no, length = display time (set by the caller)
        if (Still.Is(path)) return Task.FromResult((0L, new List<int>(), true, true));
        // failure: no tracks are known - must NOT be taken as "no video, no audio" (the cue then counted as audio-only for ever: no
        // preroll, no thumbnail, cut via black; review 2026-11-27). The caller leaves the cue unprobed and tries again.
        return Task.Run(() => MediaInfo.Read(path) is { } i ? (i.DurationMs, i.AudioChannels, i.HasVideo, true) : throw new IOException("FFmpeg could not read the file"));
    }

    /// <summary>Track list of a file (test helper for --duration).</summary>
    public Task<string> ProbeTracksAsync(string path) => Task.Run(() => MediaInfo.Read(path)?.Tracks ?? "not readable");
    public void Dispose()
    {
        _disposed = true;
        _autoTimer.Dispose();
        _previewWake.Set();
        _previewThread.Join(1000);
        _sendStop?.Cancel();
        _sendThread?.Join(2000);
        // the DeckLink device was opened on the command thread (MTA); COM refuses it from the window thread (STA): free it there
        try { _commands.Add(() => { _sdi?.Dispose(); _sdi = null; _hdmi?.Dispose(); _hdmi = null; }); } catch (InvalidOperationException) { }
        // the listening device: after a background open that may still run (it checks _disposed)
        lock (_monitorSync) { var m = _monitor; _monitor = null; m?.Dispose(); }
        _commands.CompleteAdding();
        _commandThread.Join(2000);
        foreach (var d in _decks) d.Dispose();
        _ndi?.Dispose();
        _omt?.Dispose();
    }
}
