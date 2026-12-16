using System.Collections.Concurrent;
using NAudio.Midi;
using NAudio.Wave;

namespace ChordOrgan.Core;

/// <summary>
/// Lock-free single-producer / single-consumer tap. The audio thread pushes samples and events and never waits;
/// a background thread drains to disk. If the writer ever falls 40+ seconds behind, samples are dropped (counted), never blocking.
/// </summary>
public sealed class Recorder
{
    readonly float[] ring = new float[1 << 22]; // 4M floats = ~43 s of 48 kHz stereo
    long written, read, dropped;
    public readonly ConcurrentQueue<(long frame, byte kind, int a, int b)> Events = new();
    public long FramesPushed => Volatile.Read(ref written) / 2;
    public long Dropped => Volatile.Read(ref dropped);

    /// <summary>Audio thread. kind 0 = note on (a note, b velocity), 1 = note off, 2 = chord change (a = chord index or -1 for stop).</summary>
    public void AddEvent(long frame, byte kind, int a, int b) => Events.Enqueue((frame, kind, a, b));

    /// <summary>Audio thread.</summary>
    public void Push(float[] src, int count)
    {
        long w = written, free = ring.Length - (w - Volatile.Read(ref read));
        int n = (int)Math.Min(count, free);
        if (n < count) Volatile.Write(ref dropped, dropped + (count - n));
        n -= n % 2;
        int mask = ring.Length - 1;
        for (int i = 0; i < n; i++) ring[(w + i) & mask] = src[i];
        Volatile.Write(ref written, w + n);
    }

    /// <summary>Writer thread: copies what is available into dst. Returns the count.</summary>
    public int Drain(float[] dst)
    {
        long w = Volatile.Read(ref written), r = read;
        int n = (int)Math.Min(dst.Length, w - r);
        int mask = ring.Length - 1;
        for (int i = 0; i < n; i++) dst[i] = ring[(r + i) & mask];
        Volatile.Write(ref read, r + n);
        return n;
    }
}

/// <summary>Start/stop recordings: 48 kHz 24-bit stereo WAV plus a .mid of melody notes and chord changes.</summary>
public sealed class RecorderControl
{
    readonly OrganEngine engine;
    public string Folder { get; }
    readonly Action<string> log;
    readonly object gate = new();
    Recorder? rec;
    Thread? thread;
    volatile bool stopFlag;
    string? wavPath;
    double bpmAtStart = 120;
    long framesWritten;
    public string? LastWav { get; private set; }
    public string? LastMidi { get; private set; }
    /// <summary>Frame-exact events (frame, kind, a, b) of the last finished recording; frames count from the recording start.</summary>
    public (long frame, byte kind, int a, int b)[] LastEvents { get; private set; } = Array.Empty<(long, byte, int, int)>();

    public RecorderControl(OrganEngine engine, string folder, Action<string> log) { this.engine = engine; Folder = folder; this.log = log; }

    public bool IsRecording => rec != null;
    public double Seconds => rec != null ? rec.FramesPushed / (double)engine.SampleRate : 0;
    public string? CurrentPath => wavPath;

    public string Start()
    {
        lock (gate)
        {
            if (rec != null) return wavPath!;
            Directory.CreateDirectory(Folder);
            var name = $"ChordOrgan_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
            var path = Path.Combine(Folder, name + ".wav");
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(Folder, $"{name}_{i}.wav");
            var styles = engine.Styles;
            bpmAtStart = styles.Count > 0 ? styles[Math.Clamp(engine.CurrentStyle, 0, styles.Count - 1)].Bpm : 120;
            var r = new Recorder();
            var writer = new WaveFileWriter(path, new WaveFormat(engine.SampleRate, 24, 2));
            stopFlag = false; framesWritten = 0;
            var t = new Thread(() =>
            {
                var buf = new float[engine.SampleRate]; // 0.5 s of stereo per drain
                try
                {
                    while (true)
                    {
                        bool last = stopFlag;
                        int n;
                        while ((n = r.Drain(buf)) > 0) { writer.WriteSamples(buf, 0, n); framesWritten += n / 2; }
                        if (last) break;
                        Thread.Sleep(20);
                    }
                }
                catch (Exception ex) { log("Recorder: " + ex.Message); }
                finally { try { writer.Dispose(); } catch { } }
            }) { IsBackground = true, Name = "Recorder" };
            t.Start();
            rec = r; thread = t; wavPath = path;
            engine.AttachRecorder(r);
            log("Recording started: " + path);
            return path;
        }
    }

    /// <summary>Stops and finishes the files. Returns (wav, midi or null, seconds).</summary>
    public (string? wav, string? midi, double seconds) Stop()
    {
        lock (gate)
        {
            if (rec == null) return (LastWav, LastMidi, 0);
            var r = rec; var path = wavPath!;
            engine.AttachRecorder(null);
            Thread.Sleep(80);              // let the audio thread finish the block it may be in
            long endFrame = r.FramesPushed;
            stopFlag = true;
            thread!.Join(5000);
            rec = null; thread = null; wavPath = null;
            double secs = endFrame / (double)engine.SampleRate;
            string? mid = null;
            try { mid = Path.ChangeExtension(path, ".mid"); WriteMidi(r, endFrame, mid); }
            catch (Exception ex) { log("Recorder MIDI: " + ex.Message); mid = null; }
            LastWav = path; LastMidi = mid;
            LastEvents = r.Events.ToArray().OrderBy(x => x.frame).ToArray();
            log($"Recording saved: {path} ({secs:0.0} s, dropped {r.Dropped} samples)");
            return (path, mid, secs);
        }
    }

    static readonly int[] RootPc = { 0, 7, 2, 9, 4, 5, 10 }; // C G D A E F Bb
    static int[] ChordNotes(int c)
    {
        int root = 48 + RootPc[c / 3];
        return (c % 3) switch { 0 => new[] { root, root + 4, root + 7 }, 1 => new[] { root, root + 3, root + 7 }, _ => new[] { root, root + 4, root + 7, root + 10 } };
    }

    void WriteMidi(Recorder r, long endFrame, string path)
    {
        const int ppq = 480;
        double bpm = bpmAtStart > 0 ? bpmAtStart : 120;
        long Tick(long frame) => (long)Math.Round(frame / (double)engine.SampleRate * bpm / 60.0 * ppq);
        var evs = r.Events.ToArray().OrderBy(e => e.frame).ToList();
        var coll = new MidiEventCollection(1, ppq);
        coll.AddTrack(); coll.AddTrack(); coll.AddTrack();
        coll.AddEvent(new TextEvent("Chord Organ recording", MetaEventType.SequenceTrackName, 0), 0);
        coll.AddEvent(new TempoEvent((int)Math.Round(60_000_000 / bpm), 0), 0);
        coll.AddEvent(new TimeSignatureEvent(0, 4, 2, 24, 8), 0);
        coll.AddEvent(new TextEvent("Melody", MetaEventType.SequenceTrackName, 0), 1);
        coll.AddEvent(new TextEvent("Chords", MetaEventType.SequenceTrackName, 0), 2);
        long endTick = Tick(endFrame);

        var open = new Dictionary<int, (long tick, int vel)>();
        void Note(int track, int ch, int note, long on, long off, int vel)
        {
            if (off <= on) off = on + 1;
            var e = new NoteOnEvent(on, ch, note, vel, (int)(off - on));
            coll.AddEvent(e, track); coll.AddEvent(e.OffEvent, track);
        }
        int curChord = -1; long chordStart = 0;
        foreach (var (frame, kind, a, b) in evs)
        {
            long t = Math.Min(Tick(Math.Max(0, frame)), endTick);
            if (kind == 0) { if (open.Remove(a, out var o)) Note(1, 1, a, o.tick, t, o.vel); open[a] = (t, Math.Max(1, b)); }
            else if (kind == 1) { if (open.Remove(a, out var o)) Note(1, 1, a, o.tick, t, o.vel); }
            else if (kind == 2)
            {
                if (a == curChord) continue;
                if (curChord >= 0) foreach (var n in ChordNotes(curChord)) Note(2, 2, n, chordStart, t, 80);
                curChord = a; chordStart = t;
            }
        }
        foreach (var (n, o) in open) Note(1, 1, n, o.tick, endTick, o.vel);
        if (curChord >= 0) foreach (var n in ChordNotes(curChord)) Note(2, 2, n, chordStart, endTick, 80);
        coll.PrepareForExport();
        MidiFile.Export(path, coll);
    }
}
