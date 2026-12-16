using System.Text.Json;

namespace ChordOrgan.Core;

public sealed class Settings
{
    public float Rhythm { get; set; } = 0.8f;
    public float Melody { get; set; } = 0.7f;
    public float Master { get; set; } = 0.9f;
    public float Vintage { get; set; } = 0.25f;
    public int Style { get; set; }
    /// <summary>Folder name of the last rhythm (the rhythm list can change, so the number alone is not reliable).</summary>
    public string? StyleId { get; set; }
    public int Voice { get; set; }
    public bool ChangeOnBeat { get; set; } = true;
    public int PadChannel { get; set; } = 10;
    public int Octave { get; set; }
    /// <summary>Chosen tempo per generated V rhythm (pattern name -> BPM).</summary>
    public Dictionary<string, int>? Tempos { get; set; }
    /// <summary>Easy Mode (white keys follow the chord's scale, black keys press chords).</summary>
    public bool EasyMode { get; set; }
    /// <summary>Chords on the black keys C#, D#, F#, G#, A# in Easy Mode (null = the starter set C, Dm, F, G7, Am).</summary>
    public string[]? EasyChords { get; set; }
    /// <summary>Sound output: Windows endpoint ID of the chosen playback device, or null for the Windows default. Saved only after it worked.</summary>
    public string? AudioDeviceId { get; set; }

    /// <summary>Folder name under %LOCALAPPDATA% for settings and log. The skin test copy sets "ChordOrganSkin".</summary>
    public static string AppFolder { get; set; } = "ChordOrgan";
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolder);
    static string FilePath => Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { }
        return new();
    }

    public void Save()
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch { }
    }

    public static void Log(string msg)
    {
        try { Directory.CreateDirectory(Dir); File.AppendAllText(Path.Combine(Dir, "log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}"); }
        catch { }
    }
}
