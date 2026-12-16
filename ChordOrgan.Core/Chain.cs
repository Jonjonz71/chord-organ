using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChordOrgan.Core;

public sealed record ChainStep(int Chord, int Beats);

/// <summary>The chord chain the user is editing. Keeps the engine in sync, remembers the last chain, saves/loads .json files.</summary>
public sealed class ChainStore
{
    public static readonly int[] Lengths = { 1, 2, 3, 4, 6, 8 };
    readonly OrganEngine engine;
    readonly object gate = new();
    readonly string lastPath;
    List<ChainStep> steps = new();
    public string Folder { get; }
    public bool Loop { get; private set; } = true;
    public string Name { get; private set; } = "";
    public int DefaultBeats { get; set; } = 4;
    /// <summary>false in test modes, so tests never overwrite the remembered chain.</summary>
    public bool Persist { get; set; } = true;
    public event Action? Changed;

    public ChainStore(OrganEngine engine, string folder, string lastPath)
    {
        this.engine = engine; Folder = folder; this.lastPath = lastPath;
        try
        {
            if (File.Exists(lastPath))
            {
                FromJson(File.ReadAllText(lastPath), out var s, out var loop, out var name, out var def);
                steps = s; Loop = loop; Name = name; DefaultBeats = def;
            }
        }
        catch { steps = new(); }
        Push();
    }

    public IReadOnlyList<ChainStep> Steps { get { lock (gate) return steps.ToArray(); } }
    public int TotalBeats { get { lock (gate) return steps.Sum(s => s.Beats); } }

    void Push() => engine.SetChain(Steps.Select(s => (s.Chord, s.Beats)).ToArray(), Loop);

    void Commit()
    {
        Push();
        if (Persist) { try { Directory.CreateDirectory(Path.GetDirectoryName(lastPath)!); File.WriteAllText(lastPath, ToJson()); } catch { } }
        Changed?.Invoke();
    }

    public static int ValidBeats(int b) => Lengths.Contains(b) ? b : throw new ArgumentException($"beats must be one of {string.Join(", ", Lengths)}");

    public void Set(IEnumerable<ChainStep> s, bool? loop = null, string? name = null)
    {
        lock (gate) { steps = s.ToList(); if (loop != null) Loop = loop.Value; if (name != null) Name = name; }
        Commit();
    }
    public void Add(int chord) { lock (gate) steps.Add(new ChainStep(chord, DefaultBeats)); Commit(); }
    public void RemoveAt(int i) { lock (gate) { if (i < 0 || i >= steps.Count) return; steps.RemoveAt(i); } Commit(); }
    public void Duplicate(int i) { lock (gate) { if (i < 0 || i >= steps.Count) return; steps.Insert(i + 1, steps[i]); } Commit(); }
    public void Move(int i, int d)
    {
        lock (gate) { int j = i + d; if (i < 0 || i >= steps.Count || j < 0 || j >= steps.Count) return; (steps[i], steps[j]) = (steps[j], steps[i]); }
        Commit();
    }
    public void SetBeats(int i, int beats) { lock (gate) { if (i < 0 || i >= steps.Count) return; steps[i] = steps[i] with { Beats = beats }; } Commit(); }
    public void Clear() { lock (gate) { steps.Clear(); Name = ""; } Commit(); }
    public void SetLoop(bool loop) { lock (gate) Loop = loop; Commit(); }
    public void SetDefaultBeats(int b) { DefaultBeats = b; if (Persist) { try { File.WriteAllText(lastPath, ToJson()); } catch { } } }

    public string ToJson()
    {
        var arr = new JsonArray();
        foreach (var s in Steps) arr.Add(new JsonObject { ["chord"] = Chords.Symbol(s.Chord), ["beats"] = s.Beats });
        var o = new JsonObject { ["name"] = Name, ["loop"] = Loop, ["default_beats"] = DefaultBeats, ["steps"] = arr };
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static void FromJson(string json, out List<ChainStep> steps, out bool loop, out string name, out int defBeats)
    {
        var o = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })!.AsObject();
        steps = new();
        loop = o["loop"]?.GetValue<bool>() ?? true;
        name = o["name"]?.GetValue<string>() ?? "";
        defBeats = o["default_beats"] is JsonValue dv && dv.TryGetValue<int>(out var d) && Lengths.Contains(d) ? d : 4;
        if (o["steps"] is JsonArray arr)
            foreach (var n in arr)
            {
                if (n is not JsonObject so) continue;
                int c = Chords.Parse(so["chord"]?.ToString());
                int b = so["beats"] is JsonValue bv && bv.TryGetValue<int>(out var bb) ? bb : 4;
                if (c >= 0 && Lengths.Contains(b)) steps.Add(new ChainStep(c, b));
            }
    }

    static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Trim().Select(ch => bad.Contains(ch) ? '_' : ch).ToArray());
        return s.Length == 0 ? "My chain" : s;
    }

    public string SaveAs(string name)
    {
        Directory.CreateDirectory(Folder);
        lock (gate) Name = name.Trim();
        var path = Path.Combine(Folder, Safe(name) + ".json");
        File.WriteAllText(path, ToJson());
        Commit();
        return path;
    }

    public void LoadFile(string path)
    {
        FromJson(File.ReadAllText(path), out var s, out var loop, out var name, out var def);
        DefaultBeats = def;
        Set(s, loop, string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name);
    }

    public List<string> ListFiles()
    {
        try { return Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json").OrderByDescending(File.GetLastWriteTime).ToList() : new(); }
        catch { return new(); }
    }

    /// <summary>"½ loop", "full loop" etc. for a step length, using the rhythm's beats per loop.</summary>
    public static string LoopHint(int beats, int beatsPerLoop)
    {
        if (beatsPerLoop <= 0) beatsPerLoop = 8;
        if (beats == beatsPerLoop) return "full loop";
        if (beats % beatsPerLoop == 0) return $"{beats / beatsPerLoop} loops";
        int g = Gcd(beats, beatsPerLoop), n = beats / g, d = beatsPerLoop / g;
        string frac = (n, d) switch { (1, 2) => "½", (1, 4) => "¼", (3, 4) => "¾", (1, 8) => "⅛", (3, 8) => "⅜", (5, 8) => "⅝", (7, 8) => "⅞", (1, 3) => "⅓", (2, 3) => "⅔", _ => $"{n}/{d}" };
        return beats > beatsPerLoop ? $"{beats / (double)beatsPerLoop:0.##} loops" : frac + " loop";
    }
    static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
}
