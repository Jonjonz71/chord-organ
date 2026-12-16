namespace ChordOrgan.Core;

/// <summary>
/// The one path for live playing (on-screen keys, typing keys, MIDI). Keeps a list of held keys per input and key,
/// so every note-off matches the note that really sounded, and counts shared pitches so one release cannot cut
/// another key that holds the same pitch. Sequenced tunes, demo songs and play_performance never come through here.
/// Easy Mode: white keys play the scale of the sounding chord, black keys press chords.
/// Thread-safe (MIDI calls come from another thread).
/// </summary>
public sealed class LiveInput
{
    public enum Source { Key = 0, Pointer = 1, Midi = 2, Test = 3 }

    /// <summary>Black keys inside one octave, in order: C#, D#, F#, G#, A#.</summary>
    public static readonly string[] SlotNames = { "C#", "D#", "F#", "G#", "A#" };
    public static readonly string[] StarterChords = { "C", "Dm", "F", "G7", "Am" };
    static readonly int[] RootPc = { 0, 7, 2, 9, 4, 5, 10 };                  // C G D A E F Bb
    static readonly int[][] Scales = { new[] { 0, 2, 4, 5, 7, 9, 11 },        // major
                                       new[] { 0, 2, 3, 5, 7, 8, 10 },        // natural minor
                                       new[] { 0, 2, 4, 5, 7, 9, 10 } };      // Mixolydian (7th chords)
    static readonly string[] ScaleKinds = { "major", "natural minor", "Mixolydian" };
    static readonly int[] WhiteDegree = { 0, -1, 1, -1, 2, 3, -1, 4, -1, 5, -1, 6 };
    static readonly int[] BlackSlot = { -1, 0, -1, 1, -1, -1, 2, -1, 3, -1, 4, -1 };
    static readonly string[] Sharps = { "C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B" };
    static readonly string[] Flats = { "C", "D♭", "D", "E♭", "E", "F", "G♭", "G", "A♭", "A", "B♭", "B" };

    readonly record struct Held(int Physical, int Pitch, int Chord);

    readonly OrganEngine engine;
    readonly object gate = new();
    readonly Dictionary<(Source, long), Held> held = new();
    readonly int[] refs = new int[128];      // live keys holding each sounding pitch
    readonly int[] phys = new int[128];      // live keys holding each physical key (for the key lights)
    readonly int[] bank = new int[5];
    volatile bool easy;
    volatile int heldCount;

    /// <summary>Raised when Easy Mode or the chord keys change.</summary>
    public event Action? Changed;

    public LiveInput(OrganEngine engine) { this.engine = engine; for (int i = 0; i < 5; i++) bank[i] = Chords.Parse(StarterChords[i]); }

    public bool Easy => easy;
    public int HeldCount => heldCount;
    static int Pc(int n) => ((n % 12) + 12) % 12;
    public static bool IsBlack(int n) => BlackSlot[Pc(n)] >= 0;
    public static int SlotOf(int n) => BlackSlot[Pc(n)];
    public bool PhysicalHeld(int n) => n >= 0 && n < 128 && Volatile.Read(ref phys[n]) > 0;

    public int[] Bank { get { lock (gate) return (int[])bank.Clone(); } }
    public int ChordForKey(int physical) { int s = SlotOf(physical); if (s < 0) return -1; lock (gate) return bank[s]; }
    public void SetSlot(int slot, int chord)
    {
        if (slot < 0 || slot > 4) throw new ArgumentException("slot must be 0-4 (C#, D#, F#, G#, A#)");
        if (chord < 0 || chord >= Chords.Count) throw new ArgumentException("unknown chord");
        lock (gate) bank[slot] = chord;
        Changed?.Invoke();
    }
    public void ResetBank() { lock (gate) for (int i = 0; i < 5; i++) bank[i] = Chords.Parse(StarterChords[i]); Changed?.Invoke(); }
    public void LoadBank(IReadOnlyList<string>? names)
    {
        if (names == null) return;
        lock (gate) for (int i = 0; i < 5 && i < names.Count; i++) { int c = Chords.Parse(names[i]); if (c >= 0) bank[i] = c; }
    }
    public string[] SaveBank() { lock (gate) return bank.Select(Chords.Symbol).ToArray(); }

    /// <summary>The chord whose scale the white keys play: the one sounding now, or C major when stopped.</summary>
    public int ScaleChord { get { int c = engine.CurrentChord; return c >= 0 && c < Chords.Count ? c : 0; } }

    /// <summary>Easy Mode pitch for a white key (-1 for black keys). The chord root sits within a few semitones of that octave's C.</summary>
    public static int EasyPitch(int physical, int chord)
    {
        int pc = Pc(physical), deg = WhiteDegree[pc];
        if (deg < 0 || chord < 0 || chord >= Chords.Count) return -1;
        int r = RootPc[chord / 3]; if (r > 6) r -= 12;
        return Math.Clamp(physical - pc + r + Scales[chord % 3][deg], 0, 127);
    }

    static bool UseSharps(int chord) => (chord / 3 is 1 or 2 or 3 or 4 && chord % 3 != 1) || chord == Chords.Parse("Em");
    public static string PitchName(int pitch, int chord) => (UseSharps(chord) ? Sharps : Flats)[Pc(pitch)];
    public static string ScaleName(int chord) => $"{Chords.RootDisplay[chord / 3]} {ScaleKinds[chord % 3]}";
    public static string[] ScaleNotes(int chord) => Scales[chord % 3].Select(s => PitchName(RootPc[chord / 3] + s, chord)).ToArray();

    /// <summary>Turns Easy Mode on or off. Releases only the live keys being held (a playing demo melody keeps going).</summary>
    public bool SetEasy(bool on)
    {
        lock (gate) { if (easy == on) return false; ReleaseAllLocked(); easy = on; }
        Changed?.Invoke();
        return true;
    }

    /// <summary>A key went down. Returns "note", "chord" or "repeat" (already held: ignored).</summary>
    public string Press(Source src, long id, int physical, float vel)
    {
        physical = Math.Clamp(physical, 0, 127);
        lock (gate)
        {
            var key = (src, id);
            if (held.ContainsKey(key)) return "repeat";
            if (easy && IsBlack(physical))
            {
                int c = bank[SlotOf(physical)];
                Add(key, new Held(physical, -1, c));
                engine.PlayChord(c); // same as the chord button: same timing rules, and it stops a playing chain
                return "chord";
            }
            int p = easy ? EasyPitch(physical, ScaleChord) : physical;
            Add(key, new Held(physical, p, -1));
            refs[p]++;
            engine.NoteOn(p, vel);
            return "note";
        }
    }

    /// <summary>Pitch that a held key is sounding (or -1).</summary>
    public int HeldPitch(Source src, long id) { lock (gate) return held.TryGetValue((src, id), out var h) ? h.Pitch : -1; }

    /// <summary>A key went up. Returns false if that key was not held.</summary>
    public bool Release(Source src, long id)
    {
        lock (gate)
        {
            if (!held.Remove((src, id), out var h)) return false;
            Off(h); heldCount = held.Count;
            return true;
        }
    }

    /// <summary>Releases every key held by one input (focus loss, MIDI unplugged). Returns how many.</summary>
    public int ReleaseSource(Source src)
    {
        lock (gate)
        {
            var keys = held.Keys.Where(k => k.Item1 == src).ToList();
            foreach (var k in keys) { Off(held[k]); held.Remove(k); }
            heldCount = held.Count;
            return keys.Count;
        }
    }

    public int ReleaseAll() { lock (gate) return ReleaseAllLocked(); }

    int ReleaseAllLocked()
    {
        int n = held.Count;
        foreach (var h in held.Values) Off(h);
        held.Clear(); heldCount = 0;
        return n;
    }

    void Add((Source, long) key, Held h) { held[key] = h; phys[h.Physical]++; heldCount = held.Count; }

    void Off(Held h)
    {
        if (phys[h.Physical] > 0) phys[h.Physical]--;
        if (h.Pitch < 0) return;               // chord key: releasing leaves the chord playing
        if (refs[h.Pitch] > 0 && --refs[h.Pitch] == 0) engine.NoteOff(h.Pitch);
    }

    /// <summary>For status / tests: what is held right now.</summary>
    public object Snapshot()
    {
        lock (gate)
        {
            return new
            {
                easy,
                held = held.Select(kv => new { source = kv.Key.Item1.ToString().ToLowerInvariant(), id = kv.Key.Item2, key = Chords.NoteName(kv.Value.Physical), physical = kv.Value.Physical, pitch = kv.Value.Pitch, chord = kv.Value.Chord >= 0 ? Chords.Symbol(kv.Value.Chord) : null }).ToArray(),
                pitch_holds = Enumerable.Range(0, 128).Where(i => refs[i] > 0).Select(i => new { pitch = i, count = refs[i] }).ToArray(),
            };
        }
    }
}

