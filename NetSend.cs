using System.Runtime.InteropServices;

namespace CuePlayer;

/// <summary>
/// OMT and NDI sending off the output thread (0.1.0.60, Peter 2026-12-05). Measured before: both 4K sends one after another took
/// ~15 of the 20 ms per picture on the output thread (VMX / SpeedHQ encoding on the CPU), the first send of a very detailed new
/// picture up to 72 ms - output pictures were skipped. Now the output thread copies the picture ONCE into a small shared pool
/// (no copy when it is the same picture as last time: stills, black, 25p on 50p) and each network output sends it on its own thread,
/// in order, with the sound of the same output picture. A worker that falls behind drops pictures (never sound); one that fails is
/// dropped like before (status "failed: ...").
/// </summary>
internal sealed unsafe class NetSend : IDisposable
{
    private const int Pool = 4;          // pictures in flight (each worker holds at most a few)
    private const int MaxQueue = 6;      // items waiting per worker; beyond that the picture of the oldest is let go

    private sealed class Item
    {
        public int Buf = -1;             // pool slot, -1 = no picture this time (sound only)
        public float[] Audio = [];
        public int Channels, Samples;
        public long Ts;
    }

    /// <summary>One network output: its own thread and queue.</summary>
    private sealed class Worker
    {
        public required string Name;
        public required Action<IntPtr, long> Video;
        public required Action<float[], int, int, long> Audio;
        public required Action<string> SetStatus;
        public readonly Queue<Item> Queue = new();
        public readonly SemaphoreSlim Signal = new(0);
        public Thread? Thread;
        public volatile bool Dead;
        public int Dropped;
        public double MaxMs;
    }

    private readonly IntPtr[] _buf = new IntPtr[Pool];
    private readonly int[] _refs = new int[Pool];
    private readonly long[] _key = new long[Pool];
    private readonly object _lock = new();
    private readonly int _bytes;
    private readonly List<Worker> _workers = new();
    private int _lastBuf = -1;
    private volatile bool _stop;
    public int Count => _workers.Count;

    public NetSend(int bytes) { _bytes = bytes; for (int i = 0; i < Pool; i++) _key[i] = long.MinValue; }

    public void Add(string name, Action<IntPtr, long> video, Action<float[], int, int, long> audio, Action<string> setStatus)
    {
        var w = new Worker { Name = name, Video = video, Audio = audio, SetStatus = setStatus };
        w.Thread = new Thread(() => Run(w)) { IsBackground = true, Name = "send " + name, Priority = ThreadPriority.AboveNormal };
        _workers.Add(w);
        w.Thread.Start();
    }

    /// <summary>
    /// Output thread: this output picture (<paramref name="key"/> = same value as last time means the same picture) and its sound.
    /// Copies the picture at most once; returns at once.
    /// </summary>
    public void Post(IntPtr pic, long key, float[] planar, int channels, int samples, long ts)
    {
        int live = 0;
        foreach (var w in _workers) if (!w.Dead) live++;
        if (live == 0) return;
        int b = -1;
        bool copy = false;
        lock (_lock)
        {
            if (_lastBuf >= 0 && _key[_lastBuf] == key && key != long.MinValue) b = _lastBuf;   // same picture: shared
            else
            {
                for (int i = 0; i < Pool; i++) if (_refs[i] == 0) { b = i; break; }
                if (b >= 0) { copy = true; _key[b] = long.MinValue; }
            }
            if (b >= 0) { _refs[b] += live; _lastBuf = b; }
            // all pool pictures still wait for a slow output: this one is not sent (its sound is). It was not counted before 0.1.0.73, so
            // an output needing 25 of 20 ms lost every fifth picture without the too-slow warning (62 of 300 lost, 0 reported)
            else foreach (var w in _workers) if (!w.Dead) Interlocked.Increment(ref w.Dropped);
        }
        if (copy)
        {
            if (_buf[b] == IntPtr.Zero) _buf[b] = (IntPtr)NativeMemory.Alloc((nuint)_bytes);
            Buffer.MemoryCopy((void*)pic, (void*)_buf[b], _bytes, _bytes);
            lock (_lock) _key[b] = key;
        }
        var audio = new float[channels * samples];
        Array.Copy(planar, audio, audio.Length);
        foreach (var w in _workers)
        {
            if (w.Dead) continue;
            var it = new Item { Buf = b, Audio = audio, Channels = channels, Samples = samples, Ts = ts };
            lock (w.Queue)
            {
                if (w.Queue.Count >= MaxQueue)
                {
                    // this output is behind: the oldest waiting picture is let go (its sound is still sent)
                    foreach (var old in w.Queue) if (old.Buf >= 0) { Unref(old.Buf); old.Buf = -1; Interlocked.Increment(ref w.Dropped); break; }
                }
                w.Queue.Enqueue(it);
            }
            w.Signal.Release();
        }
    }

    private void Unref(int b) { lock (_lock) _refs[b]--; }

    private void Run(Worker w)
    {
        while (true)
        {
            w.Signal.Wait();
            Item? it;
            lock (w.Queue) it = w.Queue.Count > 0 ? w.Queue.Dequeue() : null;
            if (it == null) { if (_stop) return; continue; }
            if (w.Dead) { if (it.Buf >= 0) Unref(it.Buf); continue; }
            try
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                if (it.Buf >= 0) w.Video(_buf[it.Buf], it.Ts);
                w.Audio(it.Audio, it.Channels, it.Samples, it.Ts);
                double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (ms > w.MaxMs) w.MaxMs = ms;
            }
            catch (Exception e)
            {
                w.Dead = true;
                Log.Write($"{w.Name} output failed, dropped until restart: {e}");
                w.SetStatus("failed: " + e.Message);
            }
            finally { if (it.Buf >= 0) Unref(it.Buf); }
        }
    }

    /// <summary>Once a second (output thread): pictures dropped and the longest send per output since the last call, for the log.</summary>
    public string? TakeStats(out int dropped)
    {
        string? s = null;
        dropped = 0;
        foreach (var w in _workers)
        {
            dropped += w.Dropped;
            if (w.Dropped > 0) s += $"{w.Name} dropped {w.Dropped} (longest send {w.MaxMs:0} ms) ";
            w.Dropped = 0; w.MaxMs = 0;
        }
        return s;
    }

    public void Dispose()
    {
        _stop = true;
        foreach (var w in _workers) { w.Signal.Release(MaxQueue + 2); }
        foreach (var w in _workers)
        {
            // the senders are destroyed after this: a worker still inside a send must be finished first
            if (w.Thread != null && !w.Thread.Join(3000)) Log.Write($"{w.Name} send thread did not stop");
        }
        bool allStopped = _workers.All(w => w.Thread == null || !w.Thread.IsAlive);
        if (allStopped) for (int i = 0; i < Pool; i++) if (_buf[i] != IntPtr.Zero) { NativeMemory.Free((void*)_buf[i]); _buf[i] = IntPtr.Zero; }
    }
}
