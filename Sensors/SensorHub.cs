namespace TaskbarStats.Sensors;

/// <summary>Logical sensors a widget module can ask for. Providers decide how to fill them.</summary>
public enum SensorKey
{
    CpuTotal,
    CpuCores,      // per-logical-processor usage, see Snapshot.Cores
    CpuTemp,
    MemUsedPct,
    MemUsedMb,
    GpuLoad,
    GpuTemp,
    GpuMemUsedMb,
    DiskUsedPct,   // used space of the system drive
    DiskActivePct, // time the system drive was busy
    DiskReadKBs,
    DiskWriteKBs,
    NetDownKBs,    // all physical adapters together
    NetUpKBs,
    FanRpm,        // CPU fan (or the fastest fan) from the motherboard
    GpuFanPct,
    Count
}

/// <summary>Latest values. NaN means "not available".</summary>
public sealed class Snapshot
{
    public readonly double[] V = new double[(int)SensorKey.Count + CustomSensors.Max];

    /// <summary>Usage per logical processor, 0..100.</summary>
    public float[] Cores = Array.Empty<float>();

    /// <summary>Usage per physical core (Hyper-Threading siblings averaged), 0..100.</summary>
    public float[] PhysCores = Array.Empty<float>();

    public Snapshot() => Array.Fill(V, double.NaN);

    public Snapshot Copy()
    {
        var c = new Snapshot { Cores = (float[])Cores.Clone(), PhysCores = (float[])PhysCores.Clone() };
        V.CopyTo(c.V, 0);
        return c;
    }
    public double this[SensorKey k] { get => V[(int)k]; set => V[(int)k] = value; }
}

public abstract class SensorProvider : IDisposable
{
    /// <summary>Stable name used by the "components" switches of the settings.</summary>
    public abstract string Id { get; }

    public abstract IReadOnlyList<SensorKey> Provides { get; }

    /// <summary>Whether the source exists on this PC (null = cannot tell cheaply).</summary>
    public virtual bool? Available => null;

    /// <summary>Read only what is flagged in <paramref name="wanted"/>.</summary>
    public abstract void Update(Snapshot s, bool[] wanted);

    /// <summary>Called when nothing this provider supplies is subscribed; release resources here.</summary>
    public virtual void Idle() { }

    public virtual void Dispose() { }
}

/// <summary>
/// Reference-counted subscriptions: a provider is only polled while at least one visible module needs one of its
/// sensors. The providers run on one worker thread of their own (a driver or a sleeping disk can take its time) and
/// only there; everybody else reads <see cref="Current"/>, a finished snapshot that never changes any more.
/// </summary>
public sealed class SensorHub : IDisposable
{
    readonly int[] _refs = new int[(int)SensorKey.Count + CustomSensors.Max];
    readonly bool[] _wanted = new bool[(int)SensorKey.Count + CustomSensors.Max];
    readonly List<SensorProvider> _providers = new();
    readonly object _lock = new();                              // guards _refs, _disabled, _busy, _again, _stop

    HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);
    HashSet<string> _applied = new(StringComparer.OrdinalIgnoreCase);     // worker only: what the providers already know

    readonly Snapshot _work = new();                            // worker only
    volatile Snapshot _current = new();

    Thread? _thread;
    readonly AutoResetEvent _wake = new(false);
    bool _busy, _again, _stop;

    public Snapshot Current => _current;

    /// <summary>A new <see cref="Current"/> is ready. Raised on the worker thread.</summary>
    public event Action? Updated;

    static readonly SensorKey[] Shared =
        { SensorKey.CpuTemp, SensorKey.FanRpm, SensorKey.GpuLoad, SensorKey.GpuTemp, SensorKey.GpuMemUsedMb, SensorKey.GpuFanPct };

    public void Add(SensorProvider p) => _providers.Add(p);     // before the first update only

    /// <summary>Switch components off: they are not polled any more and their values read as "not available".</summary>
    public void SetDisabled(IEnumerable<string>? ids)
    {
        lock (_lock) _disabled = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
    }

    public void Subscribe(IEnumerable<SensorKey> keys)
    {
        lock (_lock)
            foreach (var k in keys) _refs[(int)k]++;
    }

    public void Unsubscribe(IEnumerable<SensorKey> keys)
    {
        lock (_lock)
            foreach (var k in keys)
                if (_refs[(int)k] > 0) _refs[(int)k]--;
    }

    /// <summary>
    /// Read the sensors on the worker and return at once. While a reading is still running the request is dropped,
    /// unless <paramref name="again"/> asks for one that starts after this call (new subscriptions).
    /// </summary>
    public void RequestUpdate(bool again = false)
    {
        lock (_lock)
        {
            if (_stop) return;
            if (_busy) { _again |= again; return; }
            _busy = true;
            if (_thread == null)
            {
                _thread = new Thread(Loop) { IsBackground = true, Name = "Sensors" };
                _thread.Start();
            }
        }
        _wake.Set();
    }

    void Loop()
    {
        while (true)
        {
            _wake.WaitOne();
            while (true)
            {
                lock (_lock) if (_stop) { DisposeProviders(); return; }
                UpdateNow();
                try { Updated?.Invoke(); } catch { }
                lock (_lock)
                {
                    if (_again) { _again = false; continue; }
                    _busy = false;
                    break;
                }
            }
        }
    }

    /// <summary>One reading on the calling thread; only for a hub that never uses <see cref="RequestUpdate"/>.</summary>
    public void UpdateNow()
    {
        HashSet<string> disabled;
        lock (_lock)
        {
            for (int i = 0; i < _wanted.Length; i++) _wanted[i] = _refs[i] > 0;
            disabled = _disabled;
        }

        foreach (var p in _providers)
            if (disabled.Contains(p.Id) && !_applied.Contains(p.Id))
            {
                try { p.Idle(); } catch { }
                foreach (var k in p.Provides) _work[k] = double.NaN;
            }
        _applied = disabled;

        // Several providers share these keys and the later ones only fill gaps: start empty, or an old value would stay for ever.
        foreach (var k in Shared) _work[k] = double.NaN;

        foreach (var p in _providers)
        {
            if (disabled.Contains(p.Id)) continue;
            bool any = false;
            foreach (var k in p.Provides)
                if (_wanted[(int)k]) { any = true; break; }

            try { if (any) p.Update(_work, _wanted); else p.Idle(); }
            catch { /* one broken source must not stop the others */ }
        }
        _current = _work.Copy();
    }

    void DisposeProviders()
    {
        foreach (var p in _providers) try { p.Dispose(); } catch { }
    }

    public void Dispose()
    {
        Thread? t;
        lock (_lock) { if (_stop) return; _stop = true; t = _thread; }
        if (t == null) { DisposeProviders(); return; }
        _wake.Set();
        t.Join(3000);                                           // the providers are closed by the thread that used them
    }
}
