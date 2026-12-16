namespace ChordOrgan.Core;

public static class Chords
{
    public static readonly string[] Roots = { "C", "G", "D", "A", "E", "F", "Bb" };
    public static readonly string[] RootDisplay = { "C", "G", "D", "A", "E", "F", "B♭" };
    public static readonly string[] KindSymbol = { "", "m", "7" };
    public static readonly string[] KindPlain = { "major", "minor", "seven" };
    public const int Count = 21;

    public static string Symbol(int i) => Roots[i / 3] + KindSymbol[i % 3];
    public static string Plain(int i) => RootDisplay[i / 3] + " " + KindPlain[i % 3];

    static readonly Dictionary<string, string> Enharmonic = new()
    {
        ["a#"] = "bb", ["c"] = "c", ["g"] = "g", ["d"] = "d", ["a"] = "a", ["e"] = "e", ["f"] = "f", ["bb"] = "bb",
    };

    /// <summary>Parses "Am", "A minor", "Bb7", "B♭ seven", "C major", "1".."21". Returns -1 if unknown.</summary>
    public static int Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return -1;
        s = s.Trim().Replace("♭", "b").Replace("♯", "#");
        if (int.TryParse(s, out var num)) return num >= 1 && num <= Count ? num - 1 : -1;
        if (s.Length == 0) return -1;
        char l = char.ToLowerInvariant(s[0]);
        if (l < 'a' || l > 'g') return -1;
        string root = l.ToString();
        int k = 1;
        if (s.Length > 1 && (s[1] == 'b' || s[1] == '#'))
        {
            // "Bb" / "A#" but not "B" followed by nothing
            root += s[1];
            k = 2;
        }
        string restRaw = s.Substring(k).Trim();
        string rest = restRaw.ToLowerInvariant().Replace(" ", "").Replace("-", "-");
        if (!Enharmonic.TryGetValue(root, out var norm)) return -1;
        int rootIdx = Array.FindIndex(Roots, r => r.Equals(norm, StringComparison.OrdinalIgnoreCase));
        if (rootIdx < 0) return -1;
        int kind;
        if (rest == "" || rest == "maj" || rest == "major" || restRaw == "M") kind = 0;
        else if (rest is "m" or "min" or "minor" or "-" or "mi") kind = 1;
        else if (rest is "7" or "7th" or "dom7" or "dominant7" or "dominant7th" or "seven" or "seventh" or "dominant") kind = 2;
        else return -1;
        return rootIdx * 3 + kind;
    }

    static readonly string[] NoteNames = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
    public static string NoteName(int midi) => NoteNames[((midi % 12) + 12) % 12] + (midi / 12 - 1);

    /// <summary>"C4" = 60, "F#3", "Bb5", or a number. Returns null for rests ("rest", "r", "-").</summary>
    public static int? ParseNote(string s)
    {
        s = s.Trim().Replace("♭", "b").Replace("♯", "#");
        if (s.Length == 0 || s.Equals("rest", StringComparison.OrdinalIgnoreCase) || s == "r" || s == "R" || s == "-") return null;
        if (int.TryParse(s, out var n)) return Math.Clamp(n, 0, 127);
        char l = char.ToUpperInvariant(s[0]);
        int pc = l switch { 'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, 'B' => 11, _ => throw new ArgumentException($"Unknown note '{s}'") };
        int i = 1;
        while (i < s.Length && (s[i] == '#' || s[i] == 'b')) { pc += s[i] == '#' ? 1 : -1; i++; }
        int octave = 4;
        if (i < s.Length && !int.TryParse(s.Substring(i), out octave)) throw new ArgumentException($"Unknown note '{s}'");
        return Math.Clamp((octave + 1) * 12 + pc, 0, 127);
    }
}
