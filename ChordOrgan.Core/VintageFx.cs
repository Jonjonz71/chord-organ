namespace ChordOrgan.Core;

/// <summary>Old-tape / Optigan character for the rhythm: wow and flutter, gentle low-pass, light hiss and crackle.</summary>
public sealed class VintageFx
{
    const int N = 4096;
    readonly float[] bl = new float[N], br = new float[N];
    int w;
    double wow, flut, drift;
    float l1, l2, r1, r2, hl, hr, crack, lpA = 1f, amt;
    uint rng = 0x9E3779B9u;
    float Rand() { rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5; return rng / 4294967296f * 2f - 1f; }
    float Rand01() => Rand() * 0.5f + 0.5f;
    int sr = 48000;

    public void Prepare(float amount, int sampleRate)
    {
        sr = sampleRate;
        amt = Math.Clamp(amount, 0f, 1f);
        float fc = 19000f * MathF.Pow(3000f / 19000f, amt);
        lpA = 1f - MathF.Exp(-2f * MathF.PI * fc / sr);
    }

    public void Process(ref float l, ref float r, float active)
    {
        bl[w] = l; br[w] = r;
        double scale = sr / 48000.0;
        wow += 2 * Math.PI * (0.55 + 0.1 * drift) / sr; if (wow > 2 * Math.PI) wow -= 2 * Math.PI;
        flut += 2 * Math.PI * 6.3 / sr; if (flut > 2 * Math.PI) flut -= 2 * Math.PI;
        drift += (Rand() - drift) * 0.00005;
        double d = (80 + amt * (55 * Math.Sin(wow) + 2.0 * Math.Sin(flut))) * scale;
        double rp = w - d; if (rp < 0) rp += N;
        int i0 = (int)rp; float fr = (float)(rp - i0); int i1 = (i0 + 1) & (N - 1);
        l = bl[i0] + (bl[i1] - bl[i0]) * fr;
        r = br[i0] + (br[i1] - br[i0]) * fr;
        w = (w + 1) & (N - 1);

        l1 += (l - l1) * lpA; l2 += (l1 - l2) * lpA; l = l2;
        r1 += (r - r1) * lpA; r2 += (r1 - r2) * lpA; r = r2;

        if (amt > 0 && active > 0.001f)
        {
            float hiss = amt * amt * 0.012f * active;
            hl += (Rand() - hl) * 0.35f; hr += (Rand() - hr) * 0.35f;
            l += hl * hiss; r += hr * hiss;
            if (Rand01() < amt * 5f / sr)
                crack = (Rand() > 0 ? 1f : -1f) * (0.03f + 0.1f * Rand01()) * amt;
            l += crack * active; r += crack * active * 0.8f;
            crack *= 0.55f;
        }
    }
}
