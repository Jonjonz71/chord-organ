using System.Text;
using ChordOrgan.Core;
using NAudio.Wave;

// Test helper (never plays sound):
//   ChordOrgan.Tool render <stylesDir> <out.wav>
//   ChordOrgan.Tool selftest <stylesDir>      (in-process MCP check on port 8799, silent)
//   ChordOrgan.Tool mcp <url> <json>          (POST one JSON-RPC message)
if (args.Length == 0) { Console.WriteLine("usage: render <stylesDir> <out.wav> | selftest <stylesDir> | mcp <url> <json>"); return 1; }

if (args[0] == "mcp")
{
    using var http = new HttpClient();
    var res = await http.PostAsync(args[1], new StringContent(args[2], Encoding.UTF8, "application/json"));
    Console.WriteLine($"{(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
    return res.IsSuccessStatusCode ? 0 : 2;
}

if (args[0] == "voice" && args.Length >= 3)
{
    int vi = VoiceAudition.FindVoice(args[1]);
    if (vi < 0) { Console.WriteLine("unknown voice " + args[1]); return 2; }
    var (pk, rms) = VoiceAudition.Render(vi, args[2]);
    Console.WriteLine($"{Synth.Voices[vi].Name}: wrote {args[2]}, peak {pk:0.0000}, rms {rms:0.0000}");
    return 0;
}

if (args[0] == "voiceall" && args.Length >= 2)
{
    // every voice, audition + single loudness notes (vel 0.8, held 1.5 s) at C4 and C5
    for (int vi = 0; vi < Synth.Voices.Length; vi++)
    {
        var nm = Synth.Voices[vi].Name.Replace(" ", "");
        var (pk, rms) = VoiceAudition.Render(vi, Path.Combine(args[1], $"{vi + 1}_{nm}.wav"));
        Console.WriteLine($"{vi + 1} {Synth.Voices[vi].Name}: peak {pk:0.0000}, rms {rms:0.0000}");
        foreach (int n in new[] { 60, 72 })
            VoiceAudition.Render(vi, Path.Combine(args[1], "loud", $"{vi + 1}_{nm}_{n}.wav"), new() { (0.0, n, true, 0.8f), (1.5, n, false, 0f) }, 2.5);
        // legato check: second note while the first is held (no scoop on the second)
        VoiceAudition.Render(vi, Path.Combine(args[1], "loud", $"{vi + 1}_{nm}_legato.wav"), new() { (0.0, 60, true, 0.8f), (0.5, 67, true, 0.8f), (0.55, 60, false, 0f), (1.2, 67, false, 0f) }, 2.0);
    }
    return 0;
}

if (args[0] == "boxhash")
{
    // Offline: render every generated rhythm and print length, tempo, a fingerprint of the audio and sanity numbers.
    var hl = StyleLibrary.Scan(Array.Empty<(string, string)>(), 48000, null, null);
    foreach (var s in hl)
    {
        s.EnsureLoaded();
        using var sha = System.Security.Cryptography.SHA256.Create();
        foreach (var c in s.Clips) { var b = new byte[c.Length * 4]; Buffer.BlockCopy(c, 0, b, 0, b.Length); sha.TransformBlock(b, 0, b.Length, null, 0); }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        Console.WriteLine($"{s.Name}|beats={s.BeatsPerLoop}|frames={s.Clips[0].Length / 2}|loopFrames={s.LoopFrames}|bpm={s.Bpm:0.##}|clips={s.Clips.Length}|sha={Convert.ToHexString(sha.Hash!)[..12]}|bad={s.Clips.Sum(c => c.Count(x => float.IsNaN(x) || float.IsInfinity(x)))}|peak={s.Clips.Max(c => c.Max(x => Math.Abs(x))):0.000}");
    }
    return 0;
}
if (args[0] == "boxtest" && args.Length >= 2)
{
    // Generated V rhythm-box checks (offline, no sound card): renders, chain timing at a changed tempo, recorder.
    const int sr = 48000;
    Directory.CreateDirectory(args[1]);
    var list = StyleLibrary.Scan(Array.Empty<(string, string)>(), sr, null, null);
    Console.WriteLine($"generated styles: {list.Count}: {string.Join(", ", list.Select(s => $"{s.Name} {s.Bpm:0}"))}");
    // 1) every V style x all 21 chords: peak and rms of the loops
    double worst = 0; string worstName = "";
    foreach (var s in list)
    {
        s.EnsureLoaded();
        double pk = 0, sum = 0; long n = 0;
        foreach (var c in s.Clips) foreach (var x in c) { pk = Math.Max(pk, Math.Abs(x)); sum += x * x; n++; }
        if (pk > worst) { worst = pk; worstName = s.Name; }
        Console.WriteLine($"  {s.Name,-16} loop peak {pk:0.000}  rms {20 * Math.Log10(Math.Sqrt(sum / n)):0.0} dBFS  bad samples {s.Clips.Sum(c => c.Count(x => float.IsNaN(x) || float.IsInfinity(x)))}");
    }
    Console.WriteLine($"max loop peak {worst:0.000} ({worstName})");
    // 2) engine renders of a few styles through the real mix (rhythm 80%, master 90%, vintage 25%)
    foreach (var (sid, chords) in new[] { ("box-Bossa", new[] { "C", "Am", "F", "G7" }), ("box-Waltz", new[] { "F", "C7", "F", "Bb" }), ("box-Rock", new[] { "E", "A", "D", "E7" }), ("box-House", new[] { "Am", "F", "C", "G" }) })
    {
        var eng = new OrganEngine(list, sr);
        int si = list.FindIndex(s => s.Id == sid);
        eng.SetStyle(si);
        var bf = list[si].BeatFrames;
        long total = (long)(bf * 16) + sr, done = 0; int ci = 0;
        var buf = new float[480 * 2]; double pk = 0, sum = 0; long cnt = 0; int clipped = 0;
        var path = Path.Combine(args[1], sid + ".wav");
        using (var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sr, 2)))
        {
            while (done < total)
            {
                if (ci < chords.Length && done >= ci * 4 * bf) { eng.PlayChord(Chords.Parse(chords[ci])); ci++; }
                if (ci == chords.Length && done >= chords.Length * 4 * bf && done < chords.Length * 4 * bf + 480) eng.Stop();
                eng.Read(buf, 0, buf.Length);
                foreach (var x in buf) { pk = Math.Max(pk, Math.Abs(x)); sum += x * x; cnt++; if (Math.Abs(x) > 0.9f) clipped++; }
                w.WriteSamples(buf, 0, buf.Length); done += 480;
            }
        }
        Console.WriteLine($"render {sid} ({list[si].Bpm:0} BPM): peak {pk:0.000}, rms {20 * Math.Log10(Math.Sqrt(sum / cnt)):0.0} dBFS, samples in soft-clip zone {clipped} -> {path}");
    }
    // 3) chain timing on a V style after a tempo change (Bossa 132 -> 90 BPM): steps C 2 beats, G7 1 beat, Am 3 beats
    {
        var eng = new OrganEngine(list, sr);
        int si = list.FindIndex(s => s.Id == "box-Bossa");
        eng.SetStyle(si);
        var pat = list[si].Pattern!;
        var slow = pat.Make(sr, 90); slow.EnsureLoaded();
        eng.ChangeTempo(slow);
        var buf = new float[64 * 2];
        eng.Read(buf, 0, buf.Length);
        Console.WriteLine($"after set tempo: style bpm {eng.Styles[si].Bpm:0}, beat frames {eng.Styles[si].BeatFrames:0.0}");
        eng.SetChain(new[] { (Chords.Parse("C"), 2), (Chords.Parse("G7"), 1), (Chords.Parse("Am"), 3) }, true);
        eng.PlayChain();
        long t = 0; int last = -2; var changes = new List<(long, int)>();
        while (t < sr * 10)
        {
            eng.Read(buf, 0, buf.Length); t += 64;
            if (eng.CurrentChord != last) { last = eng.CurrentChord; changes.Add((t, last)); }
        }
        double beatS = 60.0 / 90;
        Console.WriteLine("chain chord changes (s, beats @90): " + string.Join("  ", changes.Take(8).Select(c => $"{Chords.Symbol(Math.Max(0, c.Item2))}@{c.Item1 / (double)sr:0.000}s={c.Item1 / (double)sr / beatS:0.00}b")));
        // tempo change while the chain plays (90 -> 150) must keep counting beats at the new tempo
        var fast = pat.Make(sr, 150); fast.EnsureLoaded(); eng.ChangeTempo(fast);
        long t0 = t; changes.Clear();
        while (t < t0 + sr * 6) { eng.Read(buf, 0, buf.Length); t += 64; if (eng.CurrentChord != last) { last = eng.CurrentChord; changes.Add((t - t0, last)); } }
        Console.WriteLine("after 150 BPM change, gaps between chord changes (beats @150): " + string.Join(" ", changes.Zip(changes.Skip(1), (a, b) => $"{(b.Item1 - a.Item1) / (double)sr / (60.0 / 150):0.00}").Take(8)));
    }
    // 4) recorder on a V style (writes to the test folder only)
    {
        var eng = new OrganEngine(list, sr);
        eng.SetStyle(list.FindIndex(s => s.Id == "box-Samba"));
        var rc = new RecorderControl(eng, Path.Combine(args[1], "rec"), Console.WriteLine);
        rc.Start();
        var buf = new float[480 * 2];
        eng.PlayChord(Chords.Parse("D7"));
        for (int i = 0; i < 300; i++) { eng.Read(buf, 0, buf.Length); if (i % 20 == 0) Thread.Sleep(5); }
        var (wav, mid, secs) = rc.Stop();
        Console.WriteLine($"recorder: {secs:0.00}s -> {wav} ({new FileInfo(wav!).Length} bytes), midi {mid}");
    }
    return 0;
}

var styles = StyleLibrary.Load(args[1], 48000, Console.WriteLine);
Console.WriteLine($"styles: {string.Join(", ", styles.Select(s => $"{s.Name} {s.Bpm:0.0} BPM, {s.LoopFrames} frames"))}");
var engine = new OrganEngine(styles, 48000);

if (args[0] == "render")
{
    const int sr = 48000;
    var timeline = new List<(double t, Action a, string what)>
    {
        (0.0, () => { engine.SetStyle(0); engine.PlayChord(Chords.Parse("C")); }, "Style 1, C major"),
        (0.4, () => engine.PlayNotes(new int?[] { 64, 67, 72, 67, 64, 67, 69, 67 }, new[] { 0.4 }), "organ melody"),
        (3.0, () => engine.PlayChord(Chords.Parse("Am")), "A minor"),
        (4.6, () => engine.PlayChord(Chords.Parse("F")), "F major"),
        (6.2, () => engine.PlayChord(Chords.Parse("G7")), "G seven"),
        (7.9, () => engine.PlayChord(Chords.Parse("C")), "C major"),
        (9.4, () => { engine.SetStyle(1); engine.PlayChord(Chords.Parse("F")); }, "Style 2, F major"),
        (9.6, () => { engine.Synth.VoiceIndex = 1; engine.PlayNotes(new int?[] { 72, 69, 65, 69, 72, null, 74, 72 }, new[] { 0.55 }); }, "flute melody"),
        (12.2, () => engine.PlayChord(Chords.Parse("C7")), "C seven"),
        (14.0, () => { engine.Vintage = 0.7f; }, "vintage up to 70"),
        (14.6, () => engine.PlayChord(Chords.Parse("Fm")), "F minor"),
        (17.2, () => engine.Stop(), "stop"),
    };
    double total = 18.2;
    long frames = (long)(total * sr), done = 0;
    int block = 480;
    var buf = new float[block * 2];
    double peak = 0, sum = 0;
    int ti = 0;
    var dir = Path.GetDirectoryName(Path.GetFullPath(args[2]));
    if (dir != null) Directory.CreateDirectory(dir);
    using (var w = new WaveFileWriter(args[2], new WaveFormat(sr, 16, 2)))
    {
        while (done < frames)
        {
            while (ti < timeline.Count && timeline[ti].t * sr <= done) { timeline[ti].a(); Console.WriteLine($"{timeline[ti].t,5:0.0}s {timeline[ti].what}"); ti++; }
            engine.Read(buf, 0, buf.Length);
            foreach (var x in buf) { peak = Math.Max(peak, Math.Abs(x)); sum += x * x; }
            w.WriteSamples(buf, 0, buf.Length);
            done += block;
            if (done % (sr / 10) < block)
            {
                // print chord changes as they actually land
            }
        }
    }
    Console.WriteLine($"wrote {args[2]}: {total:0.0}s, peak {20 * Math.Log10(peak):0.0} dBFS, rms {10 * Math.Log10(sum / (frames * 2)):0.0} dBFS");
    return 0;
}

if (args[0] == "selftest")
{
    using var sink = new NullSink(engine);
    var tools = new OrganTools(engine);
    using var server = new McpServer(tools);
    if (!server.Start(8799)) { Console.WriteLine("start failed: " + server.Error); return 3; }
    using var http = new HttpClient();
    async Task<string> Post(string json)
    {
        var r = await http.PostAsync("http://127.0.0.1:8799/mcp", new StringContent(json, Encoding.UTF8, "application/json"));
        return $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}";
    }
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}"));
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"));
    var list = await Post("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}");
    Console.WriteLine(list.Length > 300 ? list[..300] + "..." : list);
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"play_chord\",\"arguments\":{\"chord\":\"A minor\"}}}"));
    await Task.Delay(300);
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"play_chord\",\"arguments\":{\"chord\":\"G7\"}}}"));
    await Task.Delay(700);
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"play_notes\",\"arguments\":{\"notes\":[\"C5\",\"E5\",null,67],\"durations\":0.25}}}"));
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"get_status\",\"arguments\":{}}}"));
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"play_chord\",\"arguments\":{\"chord\":\"H9\"}}}"));
    Console.WriteLine(await Post("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"stop\",\"arguments\":{}}}"));
    return 0;
}
return 1;
