using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace ChordOrgan.Core;

/// <summary>
/// Live sound output through Windows (WASAPI shared mode). "System default" follows Windows when the default
/// output changes; a chosen device is remembered by its endpoint ID. If the device is unplugged or fails, it falls
/// back to the Windows default (and back again when the chosen device returns). If there is no device at all it
/// says so and keeps retrying. Only one output ever pulls from the engine: every switch bumps a generation number
/// and an old output that is still winding down only gets silence.
/// All device work runs on worker threads (never the UI thread).
/// </summary>
public sealed class AudioOutput : IAudioSink
{
    public sealed record Device(string Id, string Name);

    readonly ISampleProvider engine;
    readonly int latencyMs;
    readonly object pullGate = new(), switchGate = new();
    volatile int generation;
    WasapiOut? player;
    MMDevice? device;
    readonly MMDeviceEnumerator enumerator;
    readonly AudioDeviceNotifier notifier;
    readonly Timer retryTimer;
    volatile bool disposed;
    string? wanted;                    // null = system default
    int toneLeft, toneTotal; double tonePhase;
    long noticeAt;
    int kickVersion;

    public string? WantedId { get { lock (switchGate) return wanted; } }
    public string ActiveId { get; private set; } = "";
    public string ActiveName { get; private set; } = "";
    public int DeviceRate { get; private set; }
    public int DeviceChannels { get; private set; }
    public int DeviceBits { get; private set; }
    public int EngineRate => engine.WaveFormat.SampleRate;
    public int LatencyMs => latencyMs;
    public bool HasOutput => player != null;
    public bool UsingFallback { get; private set; }
    /// <summary>Friendly line about the last change or problem ("" if none).</summary>
    public string Notice { get; private set; } = "";
    /// <summary>True when the notice describes a problem (unplugged, failed, no device).</summary>
    public bool NoticeIsProblem { get; private set; }
    public double NoticeAgeSeconds => (Environment.TickCount64 - Interlocked.Read(ref noticeAt)) / 1000.0;
    public int SwitchCount { get; private set; }
    /// <summary>Test: everything goes out as silence (the test tone too).</summary>
    public bool Muted { get; set; }
    /// <summary>Test: pretend there are no playback devices.</summary>
    public bool TestHideDevices { get; set; }
    /// <summary>Test: pretend this one device is unplugged.</summary>
    public string? TestHideId { get; set; }
    public event Action? Changed;

    public string Status => player != null
        ? $"{ActiveName} (Windows shared, {latencyMs} ms{(wanted == null ? ", system default" : "")})"
        : "No sound output: " + (Notice.Length > 0 ? Notice : "no playback device");

    public AudioOutput(ISampleProvider engine, int latencyMs = 30)
    {
        this.engine = engine; this.latencyMs = latencyMs;
        enumerator = new MMDeviceEnumerator();
        notifier = new AudioDeviceNotifier(this);
        try { enumerator.RegisterEndpointNotificationCallback(notifier); } catch (Exception ex) { Settings.Log("Audio: no device notifications: " + ex.Message); }
        retryTimer = new Timer(_ => { if (!disposed && player == null) Kick("retry"); }, null, 3000, 3000);
    }

    /// <summary>Open the saved choice (null = Windows default). Never throws.</summary>
    public void Start(string? savedId)
    {
        lock (switchGate)
        {
            wanted = string.IsNullOrWhiteSpace(savedId) ? null : savedId;
            OpenBestLocked("start");
        }
    }

    public List<Device> ListDevices()
    {
        var list = new List<Device>();
        if (TestHideDevices) return list;
        try
        {
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try { if (d.ID != TestHideId) list.Add(new Device(d.ID, d.FriendlyName)); } catch { }
                finally { try { d.Dispose(); } catch { } }
            }
        }
        catch (Exception ex) { Settings.Log("Audio: list failed: " + ex.Message); }
        return list;
    }

    public string? DefaultId()
    {
        if (TestHideDevices) return null;
        try { using var d = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); return d.ID; }
        catch { return null; }
    }

    public string NameOf(string? id)
    {
        if (id == null) return "System default";
        try { using var d = enumerator.GetDevice(id); return d.FriendlyName; } catch { return "(unknown device)"; }
    }

    bool IsActive(string id)
    {
        if (TestHideDevices || (TestHideId != null && id == TestHideId)) return false;
        try { using var d = enumerator.GetDevice(id); return d.State == DeviceState.Active; } catch { return false; }
    }

    /// <summary>Switch to a device (null = Windows default). On failure the previous output is restored. Returns (ok, message).</summary>
    public (bool ok, string message) Apply(string? id)
    {
        lock (switchGate)
        {
            var before = wanted;
            var (ok, err) = OpenLocked(id);
            if (ok)
            {
                wanted = id; UsingFallback = false;
                SetNotice(id == null ? $"Using the Windows default output: {ActiveName}." : $"Now playing through {ActiveName}.", false);
                return (true, Notice);
            }
            wanted = before;
            OpenBestLocked("restore");
            string msg = $"Could not use {NameOf(id)}: {err}" + (player != null ? $" Still playing through {ActiveName}." : "");
            SetNotice(msg, true);
            return (false, msg);
        }
    }

    /// <summary>Plays a short quiet tone (about half a second, very soft) on a device: through the live output if it is the one
    /// in use, otherwise on a separate tone-only output that never touches the engine. Returns a message.</summary>
    public string Test(string? id)
    {
        string? target = id ?? DefaultId();
        if (target == null) return "There is no playback device to test.";
        if (player != null && target == ActiveId)
        {
            lock (pullGate) { toneTotal = toneLeft = engine.WaveFormat.SampleRate / 2; tonePhase = 0; }
            return $"Test tone sent to {ActiveName}.";
        }
        try
        {
            using var d = enumerator.GetDevice(target);
            if (d.State != DeviceState.Active) return $"{d.FriendlyName} is not connected.";
            var tone = new ToneOnly(engine.WaveFormat.SampleRate, this);
            using var p = new WasapiOut(d, AudioClientShareMode.Shared, true, 60);
            p.Init(tone);
            p.Play();
            Thread.Sleep(700);
            p.Stop();
            return $"Test tone played on {d.FriendlyName}.";
        }
        catch (Exception ex) { return "Test failed: " + Friendly(ex); }
    }

    /// <summary>Test hook: act as if the device in use just failed (same path as an unplug).</summary>
    public void SimulateDeviceError()
    {
        var p = player;
        if (p != null) OnStopped(p, new COMException("simulated: the device was removed", unchecked((int)0x88890004)));
    }

    /// <summary>Check the devices again now (as a Windows device notification would).</summary>
    public void Reconcile(string why = "check") { lock (switchGate) ReconcileLocked(why); }

    // ---------- internals (switchGate held) ----------

    void ReconcileLocked(string why)
    {
        if (disposed) return;
        if (player == null) { OpenBestLocked(why); return; }
        bool activeOk = ActiveId.Length > 0 && IsActive(ActiveId);
        if (wanted == null)
        {
            var def = DefaultId();
            if (def == null) { StopLocked(); SetNotice("No sound device found. Plug in speakers or headphones; Chord Organ will connect by itself.", true); return; }
            if (def != ActiveId || !activeOk)
            {
                var old = ActiveName;
                var (ok, err) = OpenLocked(null);
                if (ok) SetNotice(activeOk ? $"Windows output changed: now playing through {ActiveName}." : $"{old} stopped; now playing through {ActiveName}.", !activeOk);
                else { SetNotice("Could not open the Windows default output: " + err, true); }
            }
            return;
        }
        if (ActiveId != wanted && IsActive(wanted))
        {
            var (ok, _) = OpenLocked(wanted);
            if (ok) { UsingFallback = false; SetNotice($"{ActiveName} is back. Playing through it again.", false); }
            else OpenBestLocked(why);
            return;
        }
        if (!activeOk) OpenBestLocked(why);
    }

    void OpenBestLocked(string why)
    {
        if (disposed) return;
        if (wanted != null)
        {
            if (IsActive(wanted))
            {
                var (ok, err) = OpenLocked(wanted);
                if (ok) { UsingFallback = false; if (why != "start") SetNotice($"Playing through {ActiveName}.", false); return; }
                Settings.Log("Audio: chosen device failed: " + err);
            }
            var (dok, derr) = OpenLocked(null);
            if (dok)
            {
                UsingFallback = true;
                SetNotice($"Your chosen output ({NameOf(wanted)}) is not available, so Chord Organ is using the Windows default: {ActiveName}.", true);
                return;
            }
            SetNotice("No sound device found. Plug in speakers or headphones; Chord Organ will connect by itself.", true);
            return;
        }
        var (ok2, err2) = OpenLocked(null);
        if (ok2) { UsingFallback = false; if (why != "start") SetNotice($"Playing through {ActiveName}.", false); return; }
        SetNotice(DefaultId() == null ? "No sound device found. Plug in speakers or headphones; Chord Organ will connect by itself." : "Could not open the sound device: " + err2, true);
    }

    (bool ok, string err) OpenLocked(string? id)
    {
        StopLocked();
        MMDevice? d = null; WasapiOut? p = null;
        try
        {
            if (TestHideDevices) throw new InvalidOperationException("no playback device found");
            d = id == null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : enumerator.GetDevice(id);
            if (d.State != DeviceState.Active || d.ID == TestHideId) throw new InvalidOperationException($"{d.FriendlyName} is not connected");
            WaveFormat mf; using (var ac = d.AudioClient) mf = ac.MixFormat;
            int gen;
            lock (pullGate) gen = ++generation;
            p = new WasapiOut(d, AudioClientShareMode.Shared, true, latencyMs);
            p.Init(new Tap(this, gen));
            var me = p;
            p.PlaybackStopped += (_, e) => OnStopped(me, e.Exception);
            p.Play();
            player = p; device = d;
            ActiveId = d.ID; ActiveName = d.FriendlyName;
            DeviceRate = mf.SampleRate; DeviceChannels = mf.Channels; DeviceBits = mf.BitsPerSample;
            SwitchCount++;
            Settings.Log($"Audio: output {ActiveName} ({DeviceRate} Hz, {DeviceChannels} ch){(id == null ? " [system default]" : "")}");
            Changed?.Invoke();
            return (true, "");
        }
        catch (Exception ex)
        {
            lock (pullGate) generation++;
            try { p?.Dispose(); } catch { }
            try { d?.Dispose(); } catch { }
            player = null; device = null; ActiveId = ""; ActiveName = "";
            Settings.Log("Audio: open failed: " + ex.Message);
            Changed?.Invoke();
            return (false, Friendly(ex));
        }
    }

    void StopLocked()
    {
        lock (pullGate) generation++;   // from here on the old output only gets silence
        var p = player; var d = device;
        player = null; device = null;
        if (p != null) { try { p.Stop(); } catch { } try { p.Dispose(); } catch { } }
        if (d != null) { try { d.Dispose(); } catch { } }
    }

    void OnStopped(WasapiOut p, Exception? ex)
    {
        if (disposed || !ReferenceEquals(p, player)) return; // we stopped it ourselves
        Settings.Log("Audio: output stopped: " + (ex?.Message ?? "no reason given"));
        Task.Run(async () =>
        {
            await Task.Delay(250);
            lock (switchGate)
            {
                if (!ReferenceEquals(p, player)) return;
                var lost = ActiveName;
                StopLocked();
                OpenBestLocked("error");
                if (player != null && ActiveName == lost)
                    SetNotice($"{lost} had a problem and was restarted.", true);
                else if (player != null && !(wanted != null && UsingFallback))
                    SetNotice($"{lost} stopped (unplugged or busy). Now playing through {ActiveName}.", true);
                else if (player == null)
                    SetNotice($"{lost} stopped and no other sound device was found. Plug one in; Chord Organ will connect by itself.", true);
            }
        });
    }

    void Kick(string why)
    {
        int v = Interlocked.Increment(ref kickVersion);
        Task.Run(async () =>
        {
            await Task.Delay(300); // Windows sends several notifications in a row
            if (v != kickVersion || disposed) return;
            try { Reconcile(why); } catch (Exception ex) { Settings.Log("Audio: " + ex.Message); }
        });
    }

    void SetNotice(string text, bool problem)
    {
        Notice = text; NoticeIsProblem = problem; Interlocked.Exchange(ref noticeAt, Environment.TickCount64);
        Settings.Log("Audio: " + text);
        Changed?.Invoke();
    }

    static string Friendly(Exception ex)
    {
        if (ex is COMException ce)
        {
            uint hr = unchecked((uint)ce.HResult);
            if (hr == 0x88890004) return "the device was removed or unplugged.";
            if (hr == 0x8889000A) return "another program is using it in exclusive mode.";
            if (hr == 0x80070490) return "the device was not found.";
            return $"Windows audio error 0x{hr:X8}.";
        }
        return ex.Message.TrimEnd('.') + ".";
    }

    void AddTone(float[] b, int off, int n)
    {
        if (toneLeft <= 0) return;
        int sr = engine.WaveFormat.SampleRate;
        for (int i = 0; i + 1 < n && toneLeft > 0; i += 2)
        {
            int k = toneTotal - toneLeft;
            float env = Math.Min(1f, Math.Min(k, toneLeft) / (sr * 0.03f));
            float s = (float)(0.06 * env * Math.Sin(tonePhase));
            tonePhase += 2 * Math.PI * 660 / sr;
            b[off + i] += s; b[off + i + 1] += s;
            toneLeft--;
        }
    }

    sealed class Tap : ISampleProvider
    {
        readonly AudioOutput o; readonly int gen;
        public Tap(AudioOutput o, int gen) { this.o = o; this.gen = gen; }
        public WaveFormat WaveFormat => o.engine.WaveFormat;
        public int Read(float[] buffer, int offset, int count)
        {
            lock (o.pullGate)
            {
                if (gen != o.generation) { Array.Clear(buffer, offset, count); return count; }
                int n = o.engine.Read(buffer, offset, count);
                o.AddTone(buffer, offset, n);
                if (o.Muted) Array.Clear(buffer, offset, n);
                return n;
            }
        }
    }

    sealed class ToneOnly : ISampleProvider
    {
        readonly int sr; readonly AudioOutput o; int k; double ph;
        public ToneOnly(int sr, AudioOutput o) { this.sr = sr; this.o = o; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sr, 2); }
        public WaveFormat WaveFormat { get; }
        public int Read(float[] b, int off, int count)
        {
            int total = sr / 2;
            for (int i = 0; i + 1 < count; i += 2)
            {
                float s = 0;
                if (k < total)
                {
                    float env = Math.Min(1f, Math.Min(k, total - k) / (sr * 0.03f));
                    s = o.Muted ? 0 : (float)(0.06 * env * Math.Sin(ph));
                    ph += 2 * Math.PI * 660 / sr; k++;
                }
                b[off + i] = s; b[off + i + 1] = s;
            }
            return count;
        }
    }

    internal void DeviceNotification(string why) => Kick(why);

    public void Dispose()
    {
        disposed = true;
        try { retryTimer.Dispose(); } catch { }
        try { enumerator.UnregisterEndpointNotificationCallback(notifier); } catch { }
        lock (switchGate) StopLocked();
        try { enumerator.Dispose(); } catch { }
    }
}

/// <summary>Windows device notifications (default output changed, device added, removed or unplugged).</summary>
[ComVisible(true)]
public sealed class AudioDeviceNotifier : IMMNotificationClient
{
    readonly AudioOutput o;
    internal AudioDeviceNotifier(AudioOutput o) { this.o = o; }
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => o.DeviceNotification("state");
    public void OnDeviceAdded(string pwstrDeviceId) => o.DeviceNotification("added");
    public void OnDeviceRemoved(string deviceId) => o.DeviceNotification("removed");
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { if (flow == DataFlow.Render && role == Role.Multimedia) o.DeviceNotification("default"); }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
}
