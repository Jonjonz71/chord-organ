namespace ChordOrgan.Core;

public sealed class VoiceDef
{
    public string Name = "";
    public (double mult, double amp)[] Partials = Array.Empty<(double, double)>();
    public double Attack, Decay, Sustain, Release, VibRate, VibDepth, VibDelay, Breath;
    public double Norm => 1.0 / Partials.Sum(p => p.amp);

    // ---- optional extras (defaults = off, so the first three voices render exactly as before) ----
    /// <summary>Extra decay time constant per partial in seconds (same order as Partials); 0 = off. Gain x exp(-t/tau), reset per note.</summary>
    public double[]? PartialDecay;
    /// <summary>Attack fade: partials with mult >= AttackFadeMinMult start at AttackFadeStart gain and reach full gain after AttackFadeTime s. 0 = off.</summary>
    public double AttackFadeTime, AttackFadeMinMult, AttackFadeStart = 1;
    /// <summary>Filtered pick-noise burst on each attack: peak level and exponential time constant (s). 0 = off.</summary>
    public double PickNoise, PickNoiseTau;
    /// <summary>Pitch scoop on fresh (non-legato) attacks: start offset in cents, glides to 0 over ScoopTime s. 0 = off.</summary>
    public double ScoopCents, ScoopTime;
    /// <summary>The top N partials follow velocity (soft = darker, hard = brighter). 0 = off.</summary>
    public int VelBright;
    /// <summary>Overall level trim to match the Organ's loudness.</summary>
    public double Gain = 1.0;
    internal bool Extended => PartialDecay != null || AttackFadeTime > 0 || PickNoise > 0 || ScoopTime > 0 || VelBright > 0 || Gain != 1.0;
}

/// <summary>Small polyphonic additive synth for the melody keys. Audio thread only (except Active / VoiceIndex reads).</summary>
public sealed class Synth
{
    public static readonly VoiceDef[] Voices =
    {
        new() { Name = "Vintage Organ", Partials = new[] { (0.5, 0.35), (1.0, 1.0), (2.0, 0.55), (3.0, 0.35), (4.0, 0.22), (6.0, 0.1) },
                Attack = 0.008, Decay = 0.25, Sustain = 0.85, Release = 0.08, VibRate = 6.2, VibDepth = 0.0018, VibDelay = 0.0 },
        new() { Name = "Flute", Partials = new[] { (1.0, 1.0), (2.0, 0.12), (3.0, 0.05) },
                Attack = 0.06, Decay = 0.3, Sustain = 0.8, Release = 0.14, VibRate = 5.2, VibDepth = 0.004, VibDelay = 0.25, Breath = 0.06 },
        new() { Name = "Soft Reed", Partials = new[] { (1.0, 1.0), (2.0, 0.15), (3.0, 0.45), (4.0, 0.08), (5.0, 0.28), (7.0, 0.16), (9.0, 0.09) },
                Attack = 0.025, Decay = 0.25, Sustain = 0.75, Release = 0.1, VibRate = 5.5, VibDepth = 0.002, VibDelay = 0.3, Breath = 0.015 },
        // 4-6 added 2026-12-13 (design: ChatGPT + Prototyper). Gains matched to the Organ by rendered loudness.
        new() { Name = "Electric Piano", Partials = new[] { (1.0, 1.0), (2.0, 0.31), (3.0, 0.15), (4.0, 0.055), (7.0, 0.085), (10.0, 0.035) },
                Attack = 0.005, Decay = 0.95, Sustain = 0, Release = 0.38,
                PartialDecay = new[] { 0, 0.68, 0.35, 0.22, 0.14, 0.085 }, VelBright = 2, Gain = 0.86 },
        new() { Name = "Pluck", Partials = new[] { (1.0, 1.0), (2.0, 0.24), (3.0, 0.42), (4.0, 0.11), (5.0, 0.22), (7.0, 0.10), (9.0, 0.055) },
                Attack = 0.002, Decay = 0.135, Sustain = 0, Release = 0.13,
                PartialDecay = new[] { 0, 0.16, 0.10, 0.08, 0.055, 0.035, 0.025 }, PickNoise = 0.025, PickNoiseTau = 0.006, Gain = 2.1 },
        new() { Name = "Trumpet", Partials = new[] { (1.0, 1.0), (2.0, 0.79), (3.0, 0.55), (4.0, 0.38), (5.0, 0.25), (6.0, 0.17), (7.0, 0.11), (8.0, 0.065), (9.0, 0.04) },
                Attack = 0.032, Decay = 0.19, Sustain = 0.81, Release = 0.20, VibRate = 5.35, VibDepth = 0.0032, VibDelay = 0.29, Breath = 0.012,
                AttackFadeTime = 0.065, AttackFadeMinMult = 4, AttackFadeStart = 0.25, ScoopCents = -14, ScoopTime = 0.045, Gain = 1.13 },
    };


    /// <summary>Voice index for a name: exact name, then old short aliases, then a partial match (spaces ignored). -1 if none.</summary>
    public static int FindVoice(string s)
    {
        var k = s.Replace(" ", "").Replace("-", "").Trim();
        if (k.Length == 0) return -1;
        int i = Array.FindIndex(Voices, v => v.Name.Replace(" ", "").Equals(k, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) return i;
        string[][] alias = { new[] { "organ" }, new[] { "flute" }, new[] { "reed" }, new[] { "ep", "epiano", "rhodes", "piano", "keys" }, new[] { "pluck", "string", "guitar" }, new[] { "trumpet", "brass", "horn" } };
        for (int v = 0; v < alias.Length && v < Voices.Length; v++)
            if (alias[v].Any(a => a.Equals(k, StringComparison.OrdinalIgnoreCase))) return v;
        return Array.FindIndex(Voices, v => v.Name.Replace(" ", "").Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    sealed class V
    {
        public int Note = -1, Stage; // 0 off, 1 held, 2 release
        public double Phase, Freq, T, Norm;
        public float Env, Vel, Nlp;
        public bool Peak;
        public long Age;
        public VoiceDef Def = Voices[0];
        // extras (used only by voices with Extended options)
        public bool Ext, Scoop;
        public float VelRaw;
        public double Pick, PickMul, Plp, Php;
        public readonly double[] Pg = new double[16], Dm = new double[16];
    }

    readonly int sr;
    readonly V[] voices = new V[12];
    long age;
    uint rng = 0x12345u;
    public readonly bool[] Active = new bool[128];
    volatile int voiceIndex;
    public int VoiceIndex { get => voiceIndex; set => voiceIndex = Math.Clamp(value, 0, Voices.Length - 1); }

    public Synth(int sampleRate)
    {
        sr = sampleRate;
        for (int i = 0; i < voices.Length; i++) voices[i] = new V();
    }

    public void NoteOn(int note, float vel)
    {
        note = Math.Clamp(note, 0, 127);
        V? v = null;
        foreach (var x in voices) if (x.Stage != 0 && x.Note == note) { v = x; break; }
        if (v == null) foreach (var x in voices) if (x.Stage == 0) { v = x; break; }
        if (v == null) foreach (var x in voices) if (x.Stage == 2 && (v == null || x.Age < v.Age)) v = x;
        if (v == null) foreach (var x in voices) if (v == null || x.Age < v.Age) v = x;
        if (v!.Note >= 0 && v.Note != note) Active[v.Note] = false;
        if (v.Stage == 0) { v.Phase = 0; v.Env = 0; }
        v.Note = note;
        v.Freq = 440.0 * Math.Pow(2, (note - 69) / 12.0);
        v.T = 0; v.Stage = 1; v.Peak = false;
        v.Vel = 0.45f + 0.55f * Math.Clamp(vel, 0f, 1f);
        v.Age = ++age;
        bool legato = false;
        foreach (var x in voices) if (x != v && x.Stage == 1) { legato = true; break; }
        v.Def = Voices[VoiceIndex];
        v.Norm = v.Def.Norm;
        var d = v.Def;
        v.Ext = d.Extended;
        if (v.Ext)
        {
            v.VelRaw = Math.Clamp(vel, 0f, 1f);
            int np = Math.Min(d.Partials.Length, v.Pg.Length);
            for (int k = 0; k < np; k++)
            {
                double g = 1.0;
                // velocity brightness: 0.8 (the default key velocity) = design level
                if (d.VelBright > 0 && k >= d.Partials.Length - d.VelBright) g = 0.3 + 0.875 * v.VelRaw;
                v.Pg[k] = g;
                double tau = d.PartialDecay != null && k < d.PartialDecay.Length ? d.PartialDecay[k] : 0;
                v.Dm[k] = tau > 0 ? Math.Exp(-1.0 / (tau * sr)) : 1.0;
            }
            v.Scoop = d.ScoopTime > 0 && !legato;
            v.Pick = d.PickNoise; v.PickMul = d.PickNoiseTau > 0 ? Math.Exp(-1.0 / (d.PickNoiseTau * sr)) : 0;
            v.Plp = 0; v.Php = 0;
        }
        Active[note] = true;
    }

    public void NoteOff(int note)
    {
        foreach (var v in voices)
            if (v.Note == note && v.Stage == 1) v.Stage = 2;
        if (note >= 0 && note < 128) Active[note] = false;
    }

    public void AllOff()
    {
        foreach (var v in voices) if (v.Stage == 1) v.Stage = 2;
        Array.Clear(Active);
    }

    float Rand() { rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5; return rng / 4294967296f * 2f - 1f; }

    public float Render()
    {
        double dt = 1.0 / sr;
        float outS = 0;
        foreach (var v in voices)
        {
            if (v.Stage == 0) continue;
            var d = v.Def;
            v.T += dt;
            if (v.Stage == 1)
            {
                if (!v.Peak) { v.Env += (float)(1.0 / (d.Attack * sr)); if (v.Env >= 1f) { v.Env = 1f; v.Peak = true; } }
                else
                {
                    v.Env += (float)((d.Sustain - v.Env) / (d.Decay * sr));
                    // zero-sustain voices (EP, Pluck): free the voice once the held decay has died away
                    if (d.Sustain <= 0 && v.Env < 0.0003f) { v.Stage = 0; v.Note = -1; continue; }
                }
            }
            else
            {
                v.Env *= (float)Math.Exp(-6.9 / (d.Release * sr));
                if (v.Env < 0.0003f) { v.Stage = 0; v.Note = -1; continue; }
            }
            double vibAmt = d.VibDepth * Math.Clamp((v.T - d.VibDelay) / 0.3, 0, 1);
            double f = v.Freq * (1 + vibAmt * Math.Sin(2 * Math.PI * d.VibRate * v.T));
            if (v.Ext && v.Scoop && v.T < d.ScoopTime) f *= Math.Pow(2, d.ScoopCents * (1 - v.T / d.ScoopTime) / 1200.0);
            v.Phase += f * dt;
            if (v.Phase >= 2.0) v.Phase -= 2.0; // period 2 keeps 0.5x partial continuous
            double acc = 0;
            if (!v.Ext)
            {
                foreach (var (m, a) in d.Partials)
                    if (f * m < sr * 0.45) acc += a * Math.Sin(2 * Math.PI * v.Phase * m);
                acc *= v.Norm;
            }
            else
            {
                var ps = d.Partials;
                int np = Math.Min(ps.Length, v.Pg.Length);
                double fade = d.AttackFadeTime > 0 && v.T < d.AttackFadeTime ? d.AttackFadeStart + (1 - d.AttackFadeStart) * (v.T / d.AttackFadeTime) : 1.0;
                for (int k = 0; k < np; k++)
                {
                    var (m, a) = ps[k];
                    double g = v.Pg[k];
                    v.Pg[k] = g * v.Dm[k];
                    if (fade < 1.0 && m >= d.AttackFadeMinMult) g *= fade;
                    if (f * m < sr * 0.45) acc += a * g * Math.Sin(2 * Math.PI * v.Phase * m);
                }
                acc *= v.Norm * d.Gain;
            }
            if (d.Breath > 0) { v.Nlp += (Rand() - v.Nlp) * 0.25f; acc += v.Nlp * d.Breath; }
            outS += (float)acc * v.Env * v.Vel;
            if (v.Ext && v.Pick > 1e-6)
            {
                // short pick click: band-limited noise (one-pole low-pass minus a slower one), decaying fast
                double n = Rand();
                v.Plp += (n - v.Plp) * 0.45; v.Php += (v.Plp - v.Php) * 0.06;
                outS += (float)((v.Plp - v.Php) * v.Pick * d.Gain) * v.Vel;
                v.Pick *= v.PickMul;
            }
        }
        return outS * 0.3f;
    }
}
