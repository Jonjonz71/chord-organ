using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ChordOrgan.Core;

/// <summary>One rhythm: 21 chord loops. Metadata is read at scan time; the audio is loaded the first time the rhythm is used.</summary>
public sealed class StyleData
{
    /// <summary>Set for generated "V" rhythm-box styles (no files; clips are rendered).</summary>
    public BoxPattern? Pattern { get; init; }
    public bool Generated => Pattern != null;
    public string Id { get; init; } = "";          // folder name
    public string Name { get; init; } = "";        // display name
    public string Folder { get; init; } = "";
    public string Source { get; init; } = "";      // "built-in" or "user"
    public int Order { get; init; } = 1000;
    public string Signature { get; init; } = "";   // changes when files change (used by rescan)
    public string[] Files { get; init; } = new string[Chords.Count];
    public int LoopFrames { get; init; }           // at SampleRate
    public int SampleRate { get; init; }
    public int BeatsPerLoop { get; init; } = 8;
    public double? BpmOverride { get; init; }
    public double BeatFrames => LoopFrames / (double)BeatsPerLoop;
    public double Bpm => BpmOverride ?? BeatsPerLoop * 60.0 * SampleRate / LoopFrames;
    public double Seconds => LoopFrames / (double)SampleRate;

    volatile float[][]? clips;
    public float[][] Clips => clips ?? throw new InvalidOperationException("Rhythm not loaded: " + Name);
    public bool Loaded => clips != null;
    public string? LoadError { get; private set; }
    readonly object loadLock = new();

    /// <summary>Reads and converts all 21 clips (any sample rate / bit depth / mono / stereo) to 48 kHz-style engine format.</summary>
    public bool EnsureLoaded(Action<string>? log = null)
    {
        if (Loaded) return true;
        lock (loadLock)
        {
            if (Loaded) return true;
            try
            {
                if (Pattern != null)
                {
                    clips = Pattern.Render(SampleRate, LoopFrames);
                    LoadError = null;
                    log?.Invoke($"Rhythm generated: {Name} at {Bpm:0} BPM");
                    return true;
                }
                var c = new float[Chords.Count][];
                for (int i = 0; i < Chords.Count; i++) c[i] = StyleLibrary.ReadStereo(Files[i], SampleRate, LoopFrames);
                clips = c;
                LoadError = null;
                log?.Invoke($"Rhythm loaded: {Name}");
                return true;
            }
            catch (Exception ex)
            {
                LoadError = ex.Message;
                log?.Invoke($"Rhythm '{Name}' failed to load: {ex.Message}");
                return false;
            }
        }
    }
}

public static class StyleLibrary
{
    /// <summary>Built-in rhythms keep their familiar order; everything else sorts after them (rhythm.json "order" can change that).</summary>
    static readonly string[] BuiltInOrder = { "BouncyStrum", "Easy92" };

    public static readonly string ReadmeText =
@"CHORD ORGAN - DROP-IN RHYTHMS
=============================

Each rhythm is one folder in this folder. Put 21 chord loops (WAV files) in it, then
choose 'Rescan rhythms' in the Rhythm menu of Chord Organ (no restart needed).

FILE NAMES (number, underscore, chord):
  01_C.wav    02_Cm.wav   03_C7.wav
  04_G.wav    05_Gm.wav   06_G7.wav
  07_D.wav    08_Dm.wav   09_D7.wav
  10_A.wav    11_Am.wav   12_A7.wav
  13_E.wav    14_Em.wav   15_E7.wav
  16_F.wav    17_Fm.wav   18_F7.wav
  19_Bb.wav   20_Bbm.wav  21_Bb7.wav
 m = minor, 7 = seven. Only the number at the start really matters, but please keep the names.
 If you have a repaired clip, name it like 09_D7_shifted.wav - it is used instead of 09_D7.wav.

THE CLIPS
 - Each clip should be one seamless loop of 2 bars (8 beats). All 21 clips of a rhythm should be the same length.
 - Any sample rate, bit depth, mono or stereo is fine (they are converted automatically).
 - Clips of different rhythms can have different lengths and speeds.

NAME AND SPEED
 - The rhythm is named after its folder (BouncyStrum becomes 'Bouncy Strum').
 - The speed (BPM) is worked out from the clip length, assuming 8 beats per loop.
 - To change any of that, add a small text file called rhythm.json in the folder:
     { ""name"": ""My Funky Groove"", ""bpm"": 112, ""order"": 20 }
   name   = the name shown in the menu
   bpm    = the speed to show. If the loop is longer than 2 bars, the beat count is worked out from it
            (for example a 4-bar loop at 100 BPM = 16 beats), or set ""beats"" yourself.
   beats  = how many beats are in one loop (default 8)
   order  = sort number in the menu (smaller comes first; default is after the built-in ones, A to Z)

OTHER
 - A folder with missing clips is skipped (the reason is written to the log:
   %LOCALAPPDATA%\ChordOrganSkin\log.txt).
 - Start a folder name with _ or . to switch that rhythm off without deleting it.
 - A rhythm is loaded into memory the first time you pick it (about 40 MB per rhythm).
";

    public static string NiceName(string folder)
    {
        var s = folder.Replace('_', ' ').Replace('-', ' ');
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (i > 0 && s[i - 1] != ' ' && ((char.IsUpper(ch) && char.IsLower(s[i - 1])) || (char.IsDigit(ch) && char.IsLetter(s[i - 1])) || (char.IsLetter(ch) && char.IsDigit(s[i - 1]))))
                sb.Append(' ');
            sb.Append(ch);
        }
        var t = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        return t.Length == 0 ? folder : t;
    }

    /// <summary>Finds the 21 clip files of a rhythm folder. Missing numbers are returned as null.</summary>
    static string?[] FindClips(string dir, List<string> notes)
    {
        var all = Directory.GetFiles(dir, "*.wav");
        var res = new string?[Chords.Count];
        for (int i = 0; i < Chords.Count; i++)
        {
            string prefix = $"{i + 1:00}_";
            var cand = all.Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (cand.Count == 0) continue;
            // *_shifted overrides the plain one; otherwise the shortest name
            res[i] = cand.OrderBy(f => Path.GetFileNameWithoutExtension(f).Contains("_shifted", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                         .ThenBy(f => f.Length).First();
            var stem = Path.GetFileNameWithoutExtension(res[i]!)[prefix.Length..].Replace("_shifted", "", StringComparison.OrdinalIgnoreCase);
            if (!stem.Equals(Chords.Symbol(i), StringComparison.OrdinalIgnoreCase))
                notes.Add($"clip {Path.GetFileName(res[i]!)} is slot {i + 1:00} (expected {i + 1:00}_{Chords.Symbol(i)})");
        }
        return res;
    }

    static string MakeSignature(string dir, string?[] files)
    {
        var sb = new System.Text.StringBuilder(dir);
        foreach (var f in files) { var fi = new FileInfo(f!); sb.Append('|').Append(fi.Name).Append(fi.Length).Append(fi.LastWriteTimeUtc.Ticks); }
        var j = Path.Combine(dir, "rhythm.json");
        if (File.Exists(j)) { var fi = new FileInfo(j); sb.Append("|j").Append(fi.Length).Append(fi.LastWriteTimeUtc.Ticks); }
        return sb.ToString();
    }

    /// <summary>
    /// Scans rhythm folders in the given roots (built-in first, then user). Folders with missing clips are skipped and logged.
    /// Rhythms whose files did not change are taken from "previous" (so loaded audio is kept).
    /// </summary>
    public static List<StyleData> Scan(IEnumerable<(string root, string source)> roots, int sampleRate, IReadOnlyList<StyleData>? previous = null, Action<string>? log = null)
    {
        var list = new List<StyleData>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, source) in roots)
        {
            if (!Directory.Exists(root)) { if (source == "built-in") log?.Invoke("Rhythms: built-in folder missing: " + root); continue; }
            foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string id = Path.GetFileName(dir);
                if (id.StartsWith('_') || id.StartsWith('.')) continue;
                try
                {
                    var notes = new List<string>();
                    var files = FindClips(dir, notes);
                    var missing = Enumerable.Range(0, Chords.Count).Where(i => files[i] == null).Select(i => $"{i + 1:00}_{Chords.Symbol(i)}").ToList();
                    if (missing.Count == files.Length && Directory.GetFiles(dir, "*.wav").Length == 0) continue; // not a rhythm folder (no wavs at all)
                    if (missing.Count > 0) { log?.Invoke($"Rhythm '{id}' skipped, missing clips: {string.Join(", ", missing)}"); continue; }
                    foreach (var n in notes) log?.Invoke($"Rhythm '{id}': {n}");

                    string sig = MakeSignature(dir, files);
                    var prev = previous?.FirstOrDefault(p => p.Signature == sig && p.SampleRate == sampleRate);
                    if (prev != null && !usedIds.Contains(prev.Id)) { list.Add(prev); usedIds.Add(prev.Id); continue; }

                    // rhythm.json (optional)
                    string? jname = null; double? jbpm = null; int? jbeats = null; int? jorder = null;
                    var jp = Path.Combine(dir, "rhythm.json");
                    if (File.Exists(jp))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(jp), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                            foreach (var p in doc.RootElement.EnumerateObject())
                            {
                                switch (p.Name.ToLowerInvariant())
                                {
                                    case "name": jname = p.Value.GetString(); break;
                                    case "bpm": jbpm = p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetDouble() : double.Parse(p.Value.GetString()!, System.Globalization.CultureInfo.InvariantCulture); break;
                                    case "beats": jbeats = p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetInt32() : int.Parse(p.Value.GetString()!); break;
                                    case "order": jorder = p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetInt32() : int.Parse(p.Value.GetString()!); break;
                                }
                            }
                        }
                        catch (Exception ex) { log?.Invoke($"Rhythm '{id}': rhythm.json ignored ({ex.Message})"); }
                    }

                    // clip lengths from the file headers (nothing is decoded yet)
                    int minFrames = int.MaxValue, maxFrames = 0;
                    foreach (var f in files)
                    {
                        using var r = new AudioFileReader(f!);
                        if (r.WaveFormat.Channels > 2) throw new InvalidDataException($"{Path.GetFileName(f)} has {r.WaveFormat.Channels} channels (only mono/stereo supported)");
                        long src = r.Length / r.WaveFormat.BlockAlign;
                        int fr = (int)Math.Round(src * (double)sampleRate / r.WaveFormat.SampleRate);
                        minFrames = Math.Min(minFrames, fr); maxFrames = Math.Max(maxFrames, fr);
                    }
                    if (minFrames < sampleRate / 4) throw new InvalidDataException("a clip is shorter than 0.25 s");
                    if (maxFrames - minFrames > minFrames / 50) log?.Invoke($"Rhythm '{id}': clip lengths differ ({minFrames}..{maxFrames} frames); longer clips are trimmed to the shortest");

                    double secs = minFrames / (double)sampleRate;
                    int beats = jbeats is > 0 ? jbeats.Value : jbpm is > 0 ? Math.Max(1, (int)Math.Round(jbpm.Value * secs / 60.0)) : 8;
                    bool builtIn = source == "built-in";
                    int bi = Array.FindIndex(BuiltInOrder, b => b.Equals(id, StringComparison.OrdinalIgnoreCase));
                    string uid = id;
                    if (usedIds.Contains(uid)) { uid = id + " (user)"; }
                    usedIds.Add(uid);
                    list.Add(new StyleData
                    {
                        Id = uid, Name = string.IsNullOrWhiteSpace(jname) ? NiceName(id) : jname.Trim(), Folder = dir, Source = source,
                        Order = jorder ?? (builtIn && bi >= 0 ? bi : 1000), Signature = sig, Files = files!, LoopFrames = minFrames,
                        SampleRate = sampleRate, BeatsPerLoop = beats, BpmOverride = jbpm is > 0 ? jbpm : null,
                    });
                }
                catch (Exception ex) { log?.Invoke($"Rhythm '{id}' skipped: {ex.Message}"); }
            }
        }
        // generated V rhythm-box styles always follow the recorded loops (unchanged ones keep their rendered audio)
        foreach (var p in BoxPattern.Bank)
            list.Add(previous?.FirstOrDefault(v => v.Pattern == p && v.SampleRate == sampleRate) ?? p.Make(sampleRate, p.TempoNow));
        return list.OrderBy(s => s.Order).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Test-tool helper: scan one folder and load everything.</summary>
    public static List<StyleData> Load(string stylesDir, int sampleRate, Action<string>? log = null)
    {
        var l = Scan(new[] { (stylesDir, "built-in") }, sampleRate, null, log);
        foreach (var s in l) s.EnsureLoaded(log);
        return l.Where(s => s.Loaded).ToList();
    }

    /// <summary>Reads any WAV to interleaved stereo at sampleRate; if frames > 0 the result is trimmed / zero-padded to exactly that length.</summary>
    public static float[] ReadStereo(string file, int sampleRate, int frames = 0)
    {
        using var reader = new AudioFileReader(file);
        ISampleProvider sp = reader;
        if (sp.WaveFormat.Channels == 1) sp = new MonoToStereoSampleProvider(sp);
        else if (sp.WaveFormat.Channels > 2) throw new InvalidDataException("Only mono/stereo clips are supported");
        if (sp.WaveFormat.SampleRate != sampleRate) sp = new WdlResamplingSampleProvider(sp, sampleRate);
        if (frames > 0)
        {
            var arr = new float[frames * 2];
            int got = 0, n;
            while (got < arr.Length && (n = sp.Read(arr, got, arr.Length - got)) > 0) got += n;
            return arr;
        }
        var all = new List<float>((int)(reader.Length / 2));
        var buf = new float[sampleRate * 2];
        int m;
        while ((m = sp.Read(buf, 0, buf.Length)) > 0)
            for (int i = 0; i < m; i++) all.Add(buf[i]);
        if (all.Count % 2 == 1) all.RemoveAt(all.Count - 1);
        return all.ToArray();
    }
}

/// <summary>Keeps the rhythm list, loads rhythms on demand and tells the engine. Safe to call from any thread.</summary>
public sealed class RhythmManager
{
    readonly OrganEngine engine;
    readonly string builtInDir;
    public string UserDir { get; }
    readonly Action<string> log;
    readonly object scanLock = new();
    int selectToken;
    volatile int loadingIndexPlusOne;

    public event Action? ListChanged;
    /// <summary>Index (in engine.Styles) of the rhythm being loaded for the next switch, or -1.</summary>
    public int LoadingIndex => loadingIndexPlusOne - 1;

    RhythmManager(OrganEngine e, string builtIn, string user, Action<string> log) { engine = e; builtInDir = builtIn; UserDir = user; this.log = log; }

    IEnumerable<(string, string)> Roots => new[] { (builtInDir, "built-in"), (UserDir, "user") };

    public static void EnsureUserFolder(string userDir, Action<string>? log = null)
    {
        try
        {
            Directory.CreateDirectory(userDir);
            var readme = Path.Combine(userDir, "README.txt");
            if (!File.Exists(readme)) File.WriteAllText(readme, StyleLibrary.ReadmeText.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        }
        catch (Exception ex) { log?.Invoke("Rhythms: cannot create " + userDir + ": " + ex.Message); }
    }

    /// <summary>Scans, loads the wanted rhythm (by id, else the first), and creates the engine with it.</summary>
    public static (OrganEngine engine, RhythmManager manager) Create(string builtInDir, string userDir, string? wantedId, int wantedIndex, int sampleRate, Action<string> log)
    {
        EnsureUserFolder(userDir, log);
        var list = StyleLibrary.Scan(new[] { (builtInDir, "built-in"), (userDir, "user") }, sampleRate, null, log);
        int pick = wantedId != null ? list.FindIndex(s => s.Id.Equals(wantedId, StringComparison.OrdinalIgnoreCase)) : -1;
        if (pick < 0 && wantedIndex >= 0 && wantedIndex < list.Count) pick = wantedIndex;
        if (pick < 0) pick = 0;
        if (list.Count > 0 && !list[pick].EnsureLoaded(log))
        {
            int alt = list.FindIndex(s => s.EnsureLoaded(log));
            if (alt >= 0) pick = alt;
        }
        // drop rhythms that cannot be used at all only when nothing loads; otherwise keep (they load lazily)
        var eng = new OrganEngine(list, sampleRate);
        var mgr = new RhythmManager(eng, builtInDir, userDir, log);
        if (list.Count > 0 && list[pick].Loaded) eng.SetStyle(pick);
        log($"Rhythms: {list.Count} found ({string.Join(", ", list.Select(s => s.Name))}); user folder {userDir}");
        return (eng, mgr);
    }

    /// <summary>Rescans the folders. Unchanged rhythms keep their loaded audio. Returns a short summary.</summary>
    public string Rescan()
    {
        lock (scanLock)
        {
            var old = engine.Styles;
            var cur = engine.CurrentStyle >= 0 && engine.CurrentStyle < old.Count ? old[engine.CurrentStyle] : null;
            var list = StyleLibrary.Scan(Roots, engine.SampleRate, old, log);
            int idx = cur != null ? list.FindIndex(s => ReferenceEquals(s, cur)) : -1;
            if (idx < 0)
            {
                // the playing rhythm vanished or changed: fall back to the same folder id, else the first that loads
                if (cur != null) idx = list.FindIndex(s => s.Id.Equals(cur.Id, StringComparison.OrdinalIgnoreCase));
                if (idx < 0 || !list[idx].EnsureLoaded(log)) idx = list.FindIndex(s => s.EnsureLoaded(log));
            }
            bool sameInstance = idx >= 0 && cur != null && ReferenceEquals(list[idx], cur);
            engine.ReplaceStyles(list, Math.Max(idx, 0), keepPlaying: sameInstance);
            selectToken++;
            loadingIndexPlusOne = 0;
            log($"Rhythms rescanned: {list.Count} found");
            ListChanged?.Invoke();
            return $"{list.Count} rhythms";
        }
    }

    /// <summary>Switch rhythm (on the next beat while playing). Loads it first if needed. Returns "ok", "loading" or an error text.</summary>
    public string Select(int index)
    {
        var styles = engine.Styles;
        if (index < 0 || index >= styles.Count) return "no such rhythm";
        var target = styles[index];
        if (target.Loaded) { loadingIndexPlusOne = 0; selectToken++; engine.SetStyle(index); return "ok"; }
        int token = ++selectToken;
        loadingIndexPlusOne = index + 1;
        Task.Run(() =>
        {
            bool ok = target.EnsureLoaded(log);
            if (token != selectToken) return;
            loadingIndexPlusOne = 0;
            if (!ok) return;
            int i = engine.Styles.ToList().FindIndex(s => ReferenceEquals(s, target));
            if (i >= 0) engine.SetStyle(i);
        });
        return "loading";
    }

    /// <summary>
    /// Change the tempo of a generated V rhythm (index -1 = the current one). 50-200 BPM. Renders the new loops first,
    /// then swaps them in; a playing groove keeps its place in the bar. Returns the BPM set, or throws with a reason.
    /// </summary>
    public int SetTempo(double bpmIn, int index = -1)
    {
        var list = engine.Styles;
        if (list.Count == 0) throw new InvalidOperationException("No rhythms available.");
        if (index < 0) index = engine.PendingStyle >= 0 ? engine.PendingStyle : Math.Clamp(engine.CurrentStyle, 0, list.Count - 1);
        if (index >= list.Count) throw new ArgumentException("no such rhythm");
        var cur = list[index];
        if (cur.Pattern is not BoxPattern pat) throw new ArgumentException($"'{cur.Name}' is a recorded loop; its tempo is fixed. Tempo can be changed only for the generated V rhythms.");
        int bpm = (int)Math.Clamp(Math.Round(bpmIn), BoxPattern.MinBpm, BoxPattern.MaxBpm);
        BoxPattern.Tempos[pat.Name] = bpm;
        if ((int)Math.Round(cur.Bpm) == bpm && cur.Loaded) return bpm;
        var next = pat.Make(engine.SampleRate, bpm);
        if (!next.EnsureLoaded(log)) throw new InvalidOperationException("Could not build the rhythm at that tempo.");
        engine.ChangeTempo(next);
        return bpm;
    }

    /// <summary>Used by the keyboard: step to the next / previous rhythm (counting from the one waiting to start, if any).</summary>
    public string Step(int delta)
    {
        int n = engine.Styles.Count;
        if (n == 0) return "no rhythms";
        int from = LoadingIndex >= 0 ? LoadingIndex : engine.PendingStyle >= 0 ? engine.PendingStyle : engine.CurrentStyle;
        return Select(((from + delta) % n + n) % n);
    }
}
