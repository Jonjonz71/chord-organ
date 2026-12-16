using System.Collections.Concurrent;
using NAudio.Wave;

namespace ChordOrgan.Core;

/// <summary>
/// The whole sound engine: looping chord grooves (beat-synced chord changes with a short crossfade),
/// chord chains (sample-accurate, counted on the audio thread's beat grid), vintage effect on the rhythm,
/// the melody synth and an optional recorder tap. Pull-based (ISampleProvider), so it can feed
/// WASAPI live or be rendered offline to a file.
/// </summary>
public sealed class OrganEngine : ISampleProvider
{
    public WaveFormat WaveFormat { get; }
    public int SampleRate { get; }
    volatile IReadOnlyList<StyleData> styles;
    /// <summary>Current rhythm list. It can be swapped by ReplaceStyles (rescan), so read it once into a local when indexing.</summary>
    public IReadOnlyList<StyleData> Styles => styles;
    volatile int stylesVersion;
    public int StylesVersion => stylesVersion;
    public Synth Synth { get; }

    readonly VintageFx vfx = new();
    readonly ConcurrentQueue<Action> cmds = new();
    readonly List<(long t, int note, bool on, float vel, int tag)> sched = new(); // tag 0 = play_notes, 1 = performance
    readonly int xfade, stopFade, startFade;

    // audio-thread state
    int style, chord = -1; long pos;
    StyleData? gData; int gChord = -1; long gPos; int gLeft, gTotal;
    int inLeft, inTotal;
    int pendChord = -1, pendStyle = -1;
    long clock;
    float active, rvS, mvS, msS;

    // chord chain (audio thread)
    (int chord, int beats)[] chainSteps = Array.Empty<(int, int)>();
    bool chainLoop, chainActive, chainStartPending, chainSkipBoundary;
    int chainStep = -1, chainBeatsLeft;

    // performance (play_performance): a temporary chain plus melody on one clock (audio thread)
    (int chord, int beats)[] userSteps = Array.Empty<(int, int)>();
    bool userLoop = true;
    bool perfActive, perfArmed;
    PerfNote[] perfNotes = Array.Empty<PerfNote>();
    int perfSerial;
    long perfStartFrame = -1;
    double perfBeatFrames;

    // recorder tap (audio thread)
    volatile Recorder? recorder;
    Recorder? lastRec;
    long recBase;
    int curF;
    float[] recBuf = new float[8192];

    public volatile float RhythmVolume = 0.8f, MelodyVolume = 0.7f, MasterVolume = 0.9f, Vintage = 0.25f;
    public volatile bool ChangeOnBeat = true;

    volatile int pubChord = -1, pubStyle, pubPendChord = -1, pubPendStyle = -1, pubBeats = 8, pubChainStep = -1;
    volatile bool pubChainActive;
    volatile bool pubPerfActive, pubPerfWaiting;
    volatile int pubSched, pubPerfSerial;
    long pubPerfStart = -1, pubPerfBf;
    volatile float pubBar;
    long pubClock;

    public int CurrentChord => pubChord;
    public int CurrentStyle => pubStyle;
    public int PendingChord => pubPendChord;
    public int PendingStyle => pubPendStyle;
    /// <summary>0..1 position inside the loop.</summary>
    public float BarPosition => pubBar;
    public long Clock => Volatile.Read(ref pubClock);
    public bool IsPlaying => pubChord >= 0;
    /// <summary>Beats in one loop of the current rhythm.</summary>
    public int CurrentBeats => pubBeats;
    /// <summary>True while a chord chain is playing (or waiting for the next beat to start).</summary>
    public bool ChainPlaying => pubChainActive;
    /// <summary>Index of the chain step that is sounding, or -1.</summary>
    public int ChainStep => pubChainStep;
    /// <summary>True while a play_performance is playing (or waiting for the next beat to start).</summary>
    public bool PerformancePlaying => pubPerfActive;
    /// <summary>True while a performance waits for the next beat boundary.</summary>
    public bool PerformanceWaiting => pubPerfWaiting;
    /// <summary>Count of note-on/off events still scheduled (melody tunes and performances).</summary>
    public int ScheduledEvents => pubSched;
    /// <summary>Increases each time a performance request has been handled by the audio thread.</summary>
    public int PerformanceSerial => pubPerfSerial;
    /// <summary>Engine clock frame where the current performance started (-1 if none or still waiting).</summary>
    public long PerformanceStartFrame => Volatile.Read(ref pubPerfStart);
    /// <summary>Frames per beat used to place the current performance's notes.</summary>
    public double PerformanceBeatFrames => BitConverter.Int64BitsToDouble(Volatile.Read(ref pubPerfBf));
    /// <summary>Melody notes sounding right now.</summary>
    public int SoundingNotes { get { int n = 0; for (int i = 0; i < 128; i++) if (Synth.Active[i]) n++; return n; } }

    public OrganEngine(IReadOnlyList<StyleData> styles, int sampleRate = 48000)
    {
        this.styles = styles;
        SampleRate = sampleRate;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        Synth = new Synth(sampleRate);
        xfade = sampleRate * 15 / 1000;
        stopFade = sampleRate * 25 / 1000;
        startFade = sampleRate * 2 / 1000;
        rvS = RhythmVolume; mvS = MelodyVolume; msS = MasterVolume;
    }

    // ---------- public, thread-safe controls ----------
    /// <summary>Press a chord button. If a chain is playing, the chain stops and this chord takes over.</summary>
    public void PlayChord(int c)
    {
        if (c < 0 || c >= Chords.Count || Styles.Count == 0) return;
        if (!Styles[Math.Clamp(CurrentStyle, 0, Styles.Count - 1)].Loaded && !IsPlaying) return;
        cmds.Enqueue(() =>
        {
            EndChain();
            if (chord < 0)
            {
                if (pendStyle >= 0) { style = pendStyle; pendStyle = -1; }
                StartFromStop(c);
            }
            else if (ChangeOnBeat) pendChord = (c == chord) ? -1 : c;
            else Switch(style, c, pos, xfade);
        });
        Publish();
    }

    public void SetStyle(int s)
    {
        var snap = Styles;
        if (s < 0 || s >= snap.Count || !snap[s].Loaded) return;
        var want = snap[s];
        cmds.Enqueue(() =>
        {
            if (s >= Styles.Count || !ReferenceEquals(Styles[s], want)) return; // list changed meanwhile
            if (chord < 0) { style = s; pendStyle = -1; }
            else if (ChangeOnBeat) pendStyle = s == style ? -1 : s;
            else Switch(s, chord, MapPos(s), xfade);
        });
    }

    /// <summary>Stop the rhythm (and any chain).</summary>
    public void Stop() => cmds.Enqueue(() => { EndChain(); StopSound(); ClearNotes(); });

    public void NoteOn(int note, float vel = 0.8f) => cmds.Enqueue(() => DoNoteOn(note, vel));
    public void NoteOff(int note) => cmds.Enqueue(() => DoNoteOff(note));
    public void AllNotesOff() => cmds.Enqueue(ClearNotes);

    /// <summary>Schedules a tune. null = rest. Durations in seconds. Returns total length in seconds.</summary>
    public double PlayNotes(IReadOnlyList<int?> notes, IReadOnlyList<double> durations, float vel = 0.8f)
    {
        var events = new List<(double t, int note, bool on)>();
        double t = 0;
        for (int i = 0; i < notes.Count; i++)
        {
            double d = Math.Clamp(durations[Math.Min(i, durations.Count - 1)], 0.02, 20);
            if (notes[i] is int n)
            {
                events.Add((t, n, true));
                events.Add((t + Math.Max(0.02, d * 0.92), n, false));
            }
            t += d;
        }
        cmds.Enqueue(() =>
        {
            long t0 = clock + SampleRate * 30 / 1000;
            foreach (var (et, note, on) in events) SchedInsert(t0 + (long)(et * SampleRate), note, on, 0.8f, 0);
        });
        return t;
    }

    /// <summary>Replace the chain steps (chord index 0-20, length in beats). Safe while it plays.</summary>
    public void SetChain(IReadOnlyList<(int chord, int beats)> steps, bool loop)
    {
        var copy = steps.Where(s => s.chord >= 0 && s.chord < Chords.Count).Select(s => (s.chord, Math.Clamp(s.beats, 1, 64))).ToArray();
        cmds.Enqueue(() =>
        {
            if (perfActive) { userSteps = copy; userLoop = loop; return; } // the performance's own chain keeps playing; John's chain is restored when it ends
            chainSteps = copy; chainLoop = loop;
            if (!chainActive) return;
            if (copy.Length == 0) { EndChain(); return; }
            if (chainStep >= copy.Length) chainStep = copy.Length - 1;
            if (chainStep >= 0) chainBeatsLeft = Math.Min(chainBeatsLeft, copy[chainStep].Item2);
        });
    }

    /// <summary>Start the chain from step 1: right away if nothing is playing, otherwise on the next beat.</summary>
    public void PlayChain() => cmds.Enqueue(() =>
    {
        if (perfActive) EndPerformance();
        if (chainSteps.Length == 0 || Styles.Count == 0) return;
        pendChord = -1;
        chainActive = true;
        if (chord < 0)
        {
            if (pendStyle >= 0) { style = pendStyle; pendStyle = -1; }
            if (!Styles[style].Loaded) { chainActive = false; return; }
            chainStep = 0; chainBeatsLeft = chainSteps[0].beats; chainStartPending = false;
            chainSkipBoundary = true; // pos 0 is the start boundary itself
            StartFromStop(chainSteps[0].chord);
        }
        else { chainStartPending = true; chainStep = -1; }
        Publish();
    });

    /// <summary>Stop the chain. stopSound = also stop the rhythm (otherwise the last chord keeps looping).</summary>
    public void StopChain(bool stopSound = true) => cmds.Enqueue(() => { EndChain(); if (stopSound) StopSound(); ClearNotes(); });

    /// <summary>One melody note of a performance, placed in beats from the performance start.</summary>
    public readonly record struct PerfNote(double Beat, double Length, int Note, float Vel);

    /// <summary>
    /// Plays a chord chain and a melody together on one audio clock. The chain runs as a temporary chain (the saved chain is
    /// kept and comes back when the performance ends). From stop it starts on this audio block's first frame; while something
    /// is playing it starts on the next beat boundary. Every note is placed at start + beats x BeatFrames of the rhythm that
    /// actually plays, so the two parts cannot drift. Stop, stop_chain, a chord press or a new performance cancel both parts.
    /// </summary>
    public void PlayPerformance(IReadOnlyList<(int chord, int beats)> steps, IReadOnlyList<PerfNote> notes, bool loop)
    {
        var st = steps.Select(s => (s.chord, Math.Clamp(s.beats, 1, 64))).ToArray();
        var nt = notes.OrderBy(n => n.Beat).ToArray();
        cmds.Enqueue(() =>
        {
            try
            {
                if (st.Length == 0 || Styles.Count == 0) return;
                EndChain(); // a running chain or performance ends here (restores the saved chain)
                int playStyle = chord < 0 && pendStyle >= 0 ? pendStyle : style;
                if (chord < 0 && !Styles[playStyle].Loaded) return;
                userSteps = chainSteps; userLoop = chainLoop;
                chainSteps = st; chainLoop = loop;
                perfNotes = nt; perfActive = true; perfStartFrame = -1;
                pendChord = -1;
                chainActive = true;
                if (chord < 0)
                {
                    if (pendStyle >= 0) { style = pendStyle; pendStyle = -1; }
                    chainStep = 0; chainBeatsLeft = st[0].Item2; chainStartPending = false;
                    chainSkipBoundary = true;
                    StartFromStop(st[0].Item1);   // startFrame = clock (this block's first frame), no extra lead-in
                    SchedulePerformance();
                }
                else { chainStartPending = true; chainStep = -1; perfArmed = true; } // starts on the next beat boundary (OnBeat)
            }
            finally { perfSerial++; Publish(); }
        });
    }

    public void AttachRecorder(Recorder? rec) => recorder = rec;

    // ---------- audio thread ----------
    void EndChain() { chainActive = false; chainStartPending = false; chainSkipBoundary = false; chainStep = -1; if (perfActive) EndPerformance(); }

    /// <summary>Ends a performance: drops its scheduled notes, releases sounding notes, gives back the saved chain.</summary>
    void EndPerformance()
    {
        if (!perfActive) return;
        perfActive = false; perfArmed = false; perfStartFrame = -1; perfNotes = Array.Empty<PerfNote>();
        sched.RemoveAll(x => x.tag == 1);
        for (int n = 0; n < 128; n++) if (Synth.Active[n]) DoNoteOff(n);
        chainSteps = userSteps; chainLoop = userLoop;
        if (chainActive) { chainActive = false; chainStartPending = false; chainSkipBoundary = false; chainStep = -1; }
    }

    /// <summary>Clears all scheduled melody notes and releases everything sounding.</summary>
    void ClearNotes()
    {
        sched.Clear();
        for (int n = 0; n < 128; n++) if (Synth.Active[n]) LogEvent(1, n, 0);
        Synth.AllOff();
    }

    void SchedInsert(long at, int note, bool on, float vel, int tag)
    {
        int idx = sched.Count;
        while (idx > 0 && sched[idx - 1].t > at) idx--;
        sched.Insert(idx, (at, note, on, vel, tag));
    }

    void DrainSched()
    {
        while (sched.Count > 0 && sched[0].t <= clock)
        {
            var ev = sched[0]; sched.RemoveAt(0);
            if (ev.on) DoNoteOn(ev.note, ev.vel); else DoNoteOff(ev.note);
        }
    }

    /// <summary>Called on the frame where the performance (or one loop of it) starts: pos is a beat boundary of the playing rhythm.</summary>
    void SchedulePerformance()
    {
        var bf = Styles[style].BeatFrames;
        double k0 = Math.Round(pos / bf);
        long origin = clock - pos;               // frame of loop position 0 on the global beat grid
        long minGate = SampleRate * 20 / 1000;
        long F(double beat) => origin + (long)Math.Round((k0 + beat) * bf);
        foreach (var n in perfNotes)
        {
            long on = F(n.Beat);
            long off = Math.Max(on + minGate, F(n.Beat + n.Length * 0.92));
            SchedInsert(on, n.Note, true, n.Vel, 1);
            SchedInsert(off, n.Note, false, 0f, 1);
        }
        perfStartFrame = clock; perfBeatFrames = bf; perfArmed = false;
    }

    /// <summary>Keeps scheduled performance notes on the beat grid when the playing rhythm's tempo or position changes.</summary>
    void RescalePerformance(double oldBf, long oldPos, double newBf, long newPos)
    {
        if (!perfActive || perfArmed || oldBf <= 0) return;
        bool any = false;
        for (int i = 0; i < sched.Count; i++)
        {
            var x = sched[i];
            if (x.tag != 1) continue;
            double beats = (x.t - clock + oldPos) / oldBf;
            sched[i] = x with { t = clock - newPos + (long)Math.Round(beats * newBf) };
            any = true;
        }
        if (any) { var sorted = sched.OrderBy(x => x.t).ToList(); sched.Clear(); sched.AddRange(sorted); } // stable: keeps off-before-on order
        perfBeatFrames = newBf;
    }

    void StartFromStop(int c)
    {
        chord = c; pos = 0; inLeft = inTotal = startFade; pendChord = -1;
        LogEvent(2, c, 0);
    }

    void StopSound()
    {
        if (chord >= 0) { gData = Styles[style]; gChord = chord; gPos = pos; gLeft = gTotal = stopFade; LogEvent(2, -1, 0); }
        chord = -1; pendChord = -1;
        if (pendStyle >= 0) { style = pendStyle; pendStyle = -1; }
    }

    void DoNoteOn(int note, float vel) { Synth.NoteOn(note, vel); LogEvent(0, note, (int)Math.Clamp(vel * 127, 1, 127)); }
    void DoNoteOff(int note) { Synth.NoteOff(note); LogEvent(1, note, 0); }

    void LogEvent(byte kind, int a, int b)
    {
        var rec = lastRec;
        rec?.AddEvent(recBase + curF, kind, a, b);
    }

    void Switch(int newStyle, int newChord, long newPos, int fade)
    {
        if (chord >= 0) { gData = Styles[style]; gChord = chord; gPos = pos; gLeft = gTotal = fade; }
        if (newChord != chord) LogEvent(2, newChord, 0);
        style = newStyle; chord = newChord; pos = newPos; inLeft = inTotal = fade;
    }

    long MapPos(int s)
    {
        var bf = Styles[style].BeatFrames;
        double beats = pos / bf;
        var t = Styles[s];
        return Math.Clamp((long)Math.Round((beats % t.BeatsPerLoop) * t.BeatFrames), 0, t.LoopFrames - 1) % t.LoopFrames; // loops can differ in length (1-bar V styles vs 2-bar loops)
    }

    bool IsBoundary()
    {
        var bf = Styles[style].BeatFrames;
        long k = (long)Math.Round(pos / bf);
        return (long)Math.Round(k * bf) == pos;
    }

    /// <summary>Runs on every beat boundary while something is waiting (pending chord/style) or a chain plays.</summary>
    void OnBeat()
    {
        int nc = chord;
        int ns = pendStyle >= 0 ? pendStyle : style;
        bool perfNow = false; // a performance (or a new pass of a looping one) starts on this boundary
        if (chainActive)
        {
            if (chainStartPending)
            {
                chainStartPending = false; chainStep = 0; chainBeatsLeft = chainSteps[0].beats; nc = chainSteps[0].chord;
                if (perfActive && perfArmed) perfNow = true;
            }
            else if (chainSkipBoundary) chainSkipBoundary = false;
            else if (--chainBeatsLeft <= 0)
            {
                int next = chainStep + 1;
                if (next >= chainSteps.Length)
                {
                    if (chainLoop) { next = 0; if (perfActive) perfNow = true; }
                    else { EndChain(); StopSound(); return; }
                }
                chainStep = next; chainBeatsLeft = chainSteps[next].beats; nc = chainSteps[next].chord;
            }
            pendChord = -1;
        }
        else if (pendChord >= 0) nc = pendChord;
        if (!(pendStyle < 0 && pendChord < 0 && nc == chord))
        {
            long np = ns != style ? MapPos(ns) : pos;
            if (ns != style && perfActive && !perfNow) RescalePerformance(Styles[style].BeatFrames, pos, Styles[ns].BeatFrames, np);
            pendStyle = -1; pendChord = -1;
            if (ns != style || nc != chord) Switch(ns, nc, np, xfade);
        }
        if (perfNow) { SchedulePerformance(); DrainSched(); } // the beat-0 note sounds on this very frame
    }

    /// <summary>
    /// Swap in a re-rendered generated (V) style at a new tempo. Matched by pattern, so back-to-back changes all apply.
    /// If it is the one playing, the groove keeps its place in the bar (short crossfade); chains and beat lamps follow the new tempo.
    /// </summary>
    public void ChangeTempo(StyleData after)
    {
        if (after.Pattern == null || !after.Loaded) return;
        cmds.Enqueue(() =>
        {
            var cur = styles;
            int idx = -1;
            for (int i = 0; i < cur.Count; i++) if (cur[i].Pattern == after.Pattern) { idx = i; break; }
            if (idx < 0 || ReferenceEquals(cur[idx], after)) return;
            var before = cur[idx];
            if (style == idx && chord >= 0)
            {
                long next = (long)Math.Round(pos * (double)after.LoopFrames / before.LoopFrames);
                RescalePerformance(before.BeatFrames, pos, after.BeatFrames, Math.Min(next, after.LoopFrames - 1));
                var updatedEarly = cur.ToArray(); // Switch fades the old audio out, so it must still see the old list
                Switch(style, chord, Math.Min(next, after.LoopFrames - 1), xfade);
                updatedEarly[idx] = after;
                styles = updatedEarly;
            }
            else
            {
                if (gLeft > 0 && ReferenceEquals(gData, before)) { /* old audio still fading out: keep its reference, fine */ }
                var updated = cur.ToArray(); updated[idx] = after;
                styles = updated;
            }
            stylesVersion++;
            Publish();
        });
    }

    /// <summary>
    /// Swaps in a new rhythm list (after a rescan). newCurrent is the index to use afterwards.
    /// keepPlaying = the rhythm that is playing is still in the new list (same audio), so playback just continues.
    /// </summary>
    public void ReplaceStyles(IReadOnlyList<StyleData> list, int newCurrent, bool keepPlaying)
    {
        cmds.Enqueue(() =>
        {
            var oldCur = chord >= 0 && style < styles.Count ? styles[style] : null;
            styles = list;
            stylesVersion++;
            pendStyle = -1;
            newCurrent = list.Count == 0 ? 0 : Math.Clamp(newCurrent, 0, list.Count - 1);
            if (chord >= 0 && !keepPlaying)
            {
                // the playing rhythm is gone or changed: fade it out and stop
                if (oldCur != null && oldCur.Loaded) { gData = oldCur; gChord = chord; gPos = pos; gLeft = gTotal = stopFade; }
                chord = -1; pendChord = -1; EndChain();
                LogEvent(2, -1, 0);
                ClearNotes();
            }
            style = newCurrent;
            Publish();
        });
    }

    void Publish()
    {
        pubChord = chord; pubStyle = style; pubPendChord = pendChord; pubPendStyle = pendStyle;
        pubChainActive = chainActive; pubChainStep = chainActive ? chainStep : -1;
        pubPerfActive = perfActive; pubPerfWaiting = perfActive && perfArmed; pubSched = sched.Count; pubPerfSerial = perfSerial;
        Volatile.Write(ref pubPerfStart, perfActive ? perfStartFrame : -1);
        Volatile.Write(ref pubPerfBf, BitConverter.DoubleToInt64Bits(perfBeatFrames));
        pubBeats = Styles.Count > 0 && style < Styles.Count ? Styles[style].BeatsPerLoop : 8;
        pubBar = chord >= 0 && Styles.Count > 0 && style < Styles.Count ? (float)pos / Styles[style].LoopFrames : 0f;
        Volatile.Write(ref pubClock, clock);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        // recorder: pick up attach/detach at block start
        var rec = recorder;
        curF = 0;
        if (!ReferenceEquals(rec, lastRec))
        {
            lastRec = rec;
            if (rec != null)
            {
                recBase = rec.FramesPushed;
                if (chord >= 0) LogEvent(2, chord, 0);
                for (int n = 0; n < 128; n++) if (Synth.Active[n]) LogEvent(0, n, 100);
            }
        }
        if (rec != null) recBase = rec.FramesPushed;

        while (cmds.TryDequeue(out var a)) { try { a(); } catch { } }
        int frames = count / 2;
        if (rec != null && recBuf.Length < frames * 2) recBuf = new float[frames * 2];
        float rv = RhythmVolume, mv = MelodyVolume, ms = MasterVolume;
        vfx.Prepare(Vintage, SampleRate);
        for (int f = 0; f < frames; f++)
        {
            curF = f;
            DrainSched();
            float l = 0, r = 0;
            if (Styles.Count > 0)
            {
                if (chord >= 0 && (pendChord >= 0 || pendStyle >= 0 || chainActive) && IsBoundary()) OnBeat();
                if (chord >= 0)
                {
                    var S = Styles[style]; var c = S.Clips[chord]; int i = (int)(pos * 2);
                    float g = 1f;
                    if (inLeft > 0) { g = 1f - (float)inLeft / inTotal; inLeft--; }
                    l += c[i] * g; r += c[i + 1] * g;
                    if (++pos >= S.LoopFrames) pos = 0;
                }
                if (gLeft > 0)
                {
                    var S = gData!; var c = S.Clips[gChord]; int i = (int)(gPos * 2);
                    float g = (float)gLeft / gTotal;
                    l += c[i] * g; r += c[i + 1] * g;
                    if (++gPos >= S.LoopFrames) gPos = 0;
                    gLeft--;
                }
            }
            active += ((chord >= 0 ? 1f : 0f) - active) * 0.0004f;
            vfx.Process(ref l, ref r, active);
            rvS += (rv - rvS) * 0.002f; mvS += (mv - mvS) * 0.002f; msS += (ms - msS) * 0.002f;
            float s = Synth.Render() * mvS;
            float pl = l * rvS + s, pr = r * rvS + s;
            if (rec != null) { recBuf[2 * f] = SoftClip(pl); recBuf[2 * f + 1] = SoftClip(pr); } // recorded before master volume
            buffer[offset + 2 * f] = SoftClip(pl * msS);
            buffer[offset + 2 * f + 1] = SoftClip(pr * msS);
            clock++;
        }
        rec?.Push(recBuf, frames * 2);
        curF = 0;
        Publish();
        return frames * 2;
    }

    static float SoftClip(float x)
    {
        float a = MathF.Abs(x);
        if (a <= 0.9f) return x;
        return MathF.Sign(x) * (0.9f + 0.1f * MathF.Tanh((a - 0.9f) / 0.1f));
    }
}
