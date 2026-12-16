using NAudio.Wave;

namespace ChordOrgan.Core;

/// <summary>
/// Offline audition of a melody voice (test helper, never touches the sound card).
/// Renders: soft + hard C4, C5, C6 (held 1 s, then released), off-beat eighths at 120 BPM,
/// a held C-E-G chord and its release. Output = synth x melody 70% x master 90%, same soft clip as the engine.
/// </summary>
public static class VoiceAudition
{
    public const int Rate = 48000;

    public static int FindVoice(string s)
    {
        if (int.TryParse(s, out var n) && n >= 1 && n <= Synth.Voices.Length) return n - 1;
        return Synth.FindVoice(s);
    }

    public static List<(double t, int note, bool on, float vel)> Script()
    {
        var ev = new List<(double, int, bool, float)>();
        double t = 0;
        foreach (int n in new[] { 60, 72, 84 })
            foreach (float vel in new[] { 0.3f, 1.0f })
            { ev.Add((t, n, true, vel)); ev.Add((t + 1.0, n, false, 0)); t += 2.0; }
        // off-beat eighths at 120 BPM: eighth = 0.25 s, notes on the "and"s, 0.18 s long
        for (int i = 0; i < 8; i++) { double s = t + 0.25 + 0.5 * i; int n = i % 2 == 0 ? 67 : 72; ev.Add((s, n, true, 0.8f)); ev.Add((s + 0.18, n, false, 0)); }
        t += 4.5;
        foreach (int n in new[] { 60, 64, 67 }) { ev.Add((t, n, true, 0.8f)); ev.Add((t + 2.5, n, false, 0)); }
        return ev.OrderBy(e => e.Item1).ThenBy(e => e.Item3 ? 1 : 0).ToList();
    }

    public const double Length = 22.0;

    /// <summary>Renders the audition. Returns (peak, rms) of the output.</summary>
    public static (double peak, double rms) Render(int voice, string outPath, List<(double t, int note, bool on, float vel)>? script = null, double length = Length)
    {
        var synth = new Synth(Rate) { VoiceIndex = voice };
        var ev = script ?? Script();
        long frames = (long)(length * Rate);
        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (dir != null) Directory.CreateDirectory(dir);
        double peak = 0, sum = 0;
        int ei = 0;
        var buf = new float[960];
        using var w = new WaveFileWriter(outPath, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1));
        for (long f = 0; f < frames; f += buf.Length)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                long now = f + i;
                while (ei < ev.Count && (long)Math.Round(ev[ei].t * Rate) <= now)
                {
                    var e = ev[ei++];
                    if (e.on) synth.NoteOn(e.note, e.vel); else synth.NoteOff(e.note);
                }
                float x = synth.Render() * 0.7f * 0.9f;
                float a = MathF.Abs(x);
                if (a > 0.9f) x = MathF.Sign(x) * (0.9f + 0.1f * MathF.Tanh((a - 0.9f) / 0.1f));
                buf[i] = x;
                peak = Math.Max(peak, Math.Abs(x)); sum += (double)x * x;
            }
            w.WriteSamples(buf, 0, buf.Length);
        }
        return (peak, Math.Sqrt(sum / frames));
    }
}
