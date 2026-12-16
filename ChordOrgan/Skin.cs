using System.Text.Json;
using Microsoft.UI.Xaml.Media.Imaging;
using ChordOrgan.Core;

namespace ChordOrgan;

/// <summary>Skin options, saved in %LOCALAPPDATA%\ChordOrganSkin\skin.json.</summary>
public sealed class SkinSettings
{
    /// <summary>Custom skin folder. Empty = the artwork bundled with the app (Assets\Skin\Vintage).</summary>
    public string ArtFolder { get; set; } = "";
    /// <summary>Where drop-in rhythms live. Empty = Documents\Chord Organ Rhythms.</summary>
    public string RhythmsFolder { get; set; } = "";
    /// <summary>Draw chord names under the round buttons. Off by default because panel.png already has the labels.</summary>
    public bool ShowChordLabels { get; set; } = false;
    /// <summary>Also draw them automatically when panel.png is missing and the placeholder (no labels) is used.</summary>
    public bool LabelsWhenPanelIsPlaceholder { get; set; } = true;

    static string FilePath => Path.Combine(Settings.Dir, "skin.json");

    public static SkinSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<SkinSettings>(File.ReadAllText(FilePath)) ?? new();
            var s = new SkinSettings();
            Directory.CreateDirectory(Settings.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
            return s;
        }
        catch { return new(); }
    }
}

/// <summary>
/// Loads the ten skin PNGs at runtime (any resolution; they are drawn at design size). Per file: the custom art folder
/// (if one is set), then the artwork bundled with the app in Assets\Skin\Vintage, then the plain placeholders.
/// </summary>
public sealed class SkinImages
{
    public static readonly string[] Names = { "panel", "chord", "chord_on", "white", "white_on", "black", "black_on", "rocker", "rocker_on", "knob" };
    public static string BundledDir => Path.Combine(AppContext.BaseDirectory, "Assets", "Skin", "Vintage");
    readonly Dictionary<string, BitmapImage> images = new();
    public List<string> Found { get; } = new();
    public List<string> Bundled { get; } = new();
    /// <summary>Files that fell back to the plain placeholders.</summary>
    public List<string> Missing { get; } = new();
    public string Folder { get; }
    public bool PanelIsPlaceholder => Missing.Contains("panel");

    public SkinImages(string? folder)
    {
        string custom = string.IsNullOrWhiteSpace(folder) ? "" : folder.Trim();
        Folder = custom.Length > 0 && Directory.Exists(custom) ? custom : BundledDir;
        var fallbackDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Skin", "placeholder");
        foreach (var n in Names)
        {
            string p = custom.Length > 0 ? Path.Combine(custom, n + ".png") : "";
            if (p.Length > 0 && File.Exists(p)) Found.Add(n);
            else if (File.Exists(p = Path.Combine(BundledDir, n + ".png"))) Bundled.Add(n);
            else { Missing.Add(n); p = Path.Combine(fallbackDir, n + ".png"); }
            images[n] = Load(p);
        }
        Settings.Log(custom.Length > 0 && Found.Count == Names.Length
            ? $"Skin: all {Names.Length} images loaded from {custom}"
            : $"Skin: {Found.Count} from {(custom.Length > 0 ? custom : "(no custom folder)")}, {Bundled.Count} bundled, {Missing.Count} placeholders" + (Missing.Count > 0 ? $" ({string.Join(", ", Missing)})" : ""));
    }

    static BitmapImage Load(string path)
    {
        var b = new BitmapImage();
        try
        {
            var ms = new MemoryStream(File.ReadAllBytes(path)); // kept in memory so the art folder file is not locked
            b.SetSource(ms.AsRandomAccessStream());
        }
        catch (Exception ex) { Settings.Log($"Skin: could not load {path}: {ex.Message}"); }
        return b;
    }

    public BitmapImage this[string name] => images[name];
}
