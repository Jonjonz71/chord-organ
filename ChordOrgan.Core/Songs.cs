using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChordOrgan.Core;

/// <summary>One demo song: a saved play_performance spec (style, tempo, voice, chain, notes, loop) plus a name and optional notes.</summary>
public sealed class Song
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Author { get; init; } = "";
    public string Created { get; init; } = "";
    public string File { get; init; } = "";      // full path
    public string Style { get; init; } = "";      // style id
    public string Voice { get; init; } = "";
    public double? Tempo { get; init; }
    public bool Loop { get; init; }
    public int ChainBeats { get; init; }
    public int NoteCount { get; init; }
    public JsonObject Spec { get; init; } = new();
    public string Short => $"{Name}";
}

/// <summary>
/// The Chord Organ Songs folder: one readable .json file per song. Bad files are skipped and logged (never a crash).
/// Thread-safe. Refresh() is cheap when nothing changed (it compares the folder's file list and times).
/// </summary>
public sealed class SongStore
{
    public string Folder { get; }
    readonly Func<JsonObject, string?> validate;   // returns an error text, or null when the spec is playable
    readonly object gate = new();
    string signature = "\u0001";
    List<Song> songs = new();
    List<(string file, string reason)> skipped = new();
    int version;
    readonly HashSet<string> logged = new(); // bad files are logged once, not on every refresh

    public SongStore(string folder, Func<JsonObject, string?> validate) { Folder = folder; this.validate = validate; }

    public IReadOnlyList<Song> Songs { get { lock (gate) return songs.ToArray(); } }
    public IReadOnlyList<(string file, string reason)> Skipped { get { lock (gate) return skipped.ToArray(); } }
    /// <summary>Increases whenever the list changed.</summary>
    public int Version { get { lock (gate) return version; } }

    public void EnsureFolder() { try { Directory.CreateDirectory(Folder); } catch (Exception ex) { Settings.Log("Songs: cannot create " + Folder + ": " + ex.Message); } }

    string Sign()
    {
        try
        {
            if (!Directory.Exists(Folder)) return "";
            var sb = new StringBuilder();
            foreach (var f in Directory.GetFiles(Folder, "*.json").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            { var i = new FileInfo(f); sb.Append(i.Name).Append('|').Append(i.Length).Append('|').Append(i.LastWriteTimeUtc.Ticks).Append(';'); }
            return sb.ToString();
        }
        catch { return "?"; }
    }

    /// <summary>Re-reads the folder if it changed (or force). Returns true when the list was rebuilt.</summary>
    public bool Refresh(bool force = false)
    {
        lock (gate)
        {
            var sig = Sign();
            if (!force && sig == signature) return false;
            signature = sig;
            var list = new List<Song>(); var bad = new List<(string, string)>();
            if (Directory.Exists(Folder))
                foreach (var f in Directory.GetFiles(Folder, "*.json").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var node = JsonNode.Parse(System.IO.File.ReadAllText(f), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject
                            ?? throw new ArgumentException("not a JSON object");
                        string name = (node["name"] as JsonValue)?.TryGetValue<string>(out var n) == true && !string.IsNullOrWhiteSpace(n) ? n.Trim() : Path.GetFileNameWithoutExtension(f);
                        var err = validate(node);
                        if (err != null) throw new ArgumentException(err);
                        if (list.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"a song named '{name}' already exists in another file");
                        list.Add(Describe(node, name, f));
                    }
                    catch (Exception ex)
                    {
                        bad.Add((Path.GetFileName(f), ex.Message));
                        if (logged.Add(Path.GetFileName(f) + "|" + new FileInfo(f).LastWriteTimeUtc.Ticks + "|" + ex.Message)) Settings.Log($"Songs: skipped {Path.GetFileName(f)}: {ex.Message}");
                    }
                }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            songs = list; skipped = bad; version++;
            return true;
        }
    }

    static string S(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    static Song Describe(JsonObject o, string name, string file)
    {
        int cb = 0, nc = 0;
        if (o["chain"] is JsonArray c) foreach (var x in c) if (x is JsonObject so && so["beats"] is not null) cb += (int)Dbl(so["beats"]);
        if (o["notes"] is JsonArray ns) foreach (var x in ns) if (x is JsonObject no && no["note"] is not null) nc++;
        double? tempo = o["tempo"] is not null ? Dbl(o["tempo"]) : null;
        return new Song
        {
            Name = name, Description = S(o, "description"), Author = S(o, "author"), Created = S(o, "created"), File = file,
            Style = S(o, "style"), Voice = S(o, "voice"), Tempo = tempo, Loop = o["loop"] is JsonValue lv && lv.TryGetValue<bool>(out var l) && l,
            ChainBeats = cb, NoteCount = nc, Spec = o,
        };
    }

    /// <summary>Finds a song by name (exact, then ignoring case/punctuation, then "starts with"), file name, or 1-based number from list_songs.</summary>
    public Song? Find(string key)
    {
        var all = Songs;
        key = key.Trim();
        static string Norm(string x) => new string(x.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        var hit = all.FirstOrDefault(s => s.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(s.File).Equals(key, StringComparison.OrdinalIgnoreCase));
        if (hit != null) return hit;
        string nk = Norm(key);
        if (nk.Length > 0)
        {
            hit = all.FirstOrDefault(s => Norm(s.Name) == nk);
            if (hit != null) return hit;
            var starts = all.Where(s => Norm(s.Name).StartsWith(nk)).ToList();
            if (starts.Count == 1) return starts[0];
        }
        if (int.TryParse(key, out var num) && num >= 1 && num <= all.Count) return all[num - 1];
        return null;
    }

    public static string SafeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Trim().Select(ch => bad.Contains(ch) || ch == '\u00b7' ? ' ' : ch).ToArray());
        s = string.Join(" ", s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '.');
        if (s.Length > 80) s = s[..80].Trim();
        return s.Length == 0 ? "Song" : s;
    }

    public string PathFor(string name) => Path.Combine(Folder, SafeFileName(name) + ".json");

    /// <summary>Writes the song file. Returns the path. Throws if it exists and overwrite is false. An overwritten file is moved to _deleted first.</summary>
    public string Save(JsonObject canonical, bool overwrite, out bool replaced)
    {
        var name = S(canonical, "name");
        var path = PathFor(name);
        Refresh();
        var same = Find(name);
        replaced = false;
        if (System.IO.File.Exists(path) || same != null)
        {
            if (!overwrite) throw new InvalidOperationException($"A song called '{name}' already exists. Use overwrite:true to replace it, or choose another name.");
            if (same != null && !same.File.Equals(path, StringComparison.OrdinalIgnoreCase)) path = same.File;
            MoveToDeleted(path, "replaced");
            replaced = true;
        }
        EnsureFolder();
        var tmp = path + ".tmp";
        System.IO.File.WriteAllText(tmp, ToText(canonical), new UTF8Encoding(false));
        System.IO.File.Move(tmp, path, true);
        Refresh(true);
        return path;
    }

    /// <summary>Moves the file into the _deleted subfolder (never erases). Returns the new path.</summary>
    public string MoveToDeleted(string path, string why)
    {
        var dir = Path.Combine(Folder, "_deleted"); Directory.CreateDirectory(dir);
        var dst = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(path)} ({why} {DateTime.Now:yyyyMMdd-HHmmss}).json");
        for (int i = 2; System.IO.File.Exists(dst); i++) dst = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(path)} ({why} {DateTime.Now:yyyyMMdd-HHmmss}-{i}).json");
        System.IO.File.Move(path, dst);
        return dst;
    }

    public string Delete(Song s)
    {
        var dst = MoveToDeleted(s.File, "deleted");
        Refresh(true);
        return dst;
    }

    static double Dbl(JsonNode? n) => n == null ? 0 : double.Parse(n.ToJsonString(), CultureInfo.InvariantCulture);
    static string J(string s) => JsonSerializer.Serialize(s, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    static string D(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Readable layout: header fields, then one chain step / one note per line.</summary>
    public static string ToText(JsonObject o)
    {
        var sb = new StringBuilder("{\n");
        void Field(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) sb.Append("  ").Append(J(k)).Append(": ").Append(J(v)).Append(",\n"); }
        Field("name", S(o, "name")); Field("description", S(o, "description")); Field("author", S(o, "author")); Field("created", S(o, "created"));
        Field("style", S(o, "style"));
        if (o["tempo"] is not null) sb.Append("  \"tempo\": ").Append(D(Dbl(o["tempo"]))).Append(",\n");
        Field("voice", S(o, "voice"));
        sb.Append("  \"loop\": ").Append(o["loop"] is JsonValue lv && lv.TryGetValue<bool>(out var l) && l ? "true" : "false").Append(",\n");
        sb.Append("  \"chain\": [\n");
        var chain = o["chain"] as JsonArray ?? new JsonArray();
        for (int i = 0; i < chain.Count; i++)
        {
            var c = (JsonObject)chain[i]!;
            sb.Append("    {\"chord\": ").Append(J(S(c, "chord"))).Append(", \"beats\": ").Append(D(Dbl(c["beats"]))).Append('}').Append(i < chain.Count - 1 ? ",\n" : "\n");
        }
        sb.Append("  ],\n  \"notes\": [\n");
        var notes = o["notes"] as JsonArray ?? new JsonArray();
        for (int i = 0; i < notes.Count; i++)
        {
            var n = (JsonObject)notes[i]!;
            sb.Append("    {\"note\": ").Append(n["note"] is null ? "null" : n["note"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? J(ns) : n["note"]!.ToJsonString())
              .Append(", \"beats\": ").Append(D(Dbl(n["beats"])));
            if (n["vel"] is not null) sb.Append(", \"vel\": ").Append(D(Dbl(n["vel"])));
            sb.Append('}').Append(i < notes.Count - 1 ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        return sb.ToString();
    }
}
