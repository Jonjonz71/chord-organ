using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI.Core;
using System.Text.Json.Nodes;
using ChordOrgan.Core;
using Path = System.IO.Path;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace ChordOrgan;

/// <summary>
/// Vintage-organ skin: a fixed 1600x1000 design canvas inside a Viewbox (uniform scaling, dark letterbox).
/// panel.png is the background; controls are image overlays with transparent hit areas on top.
/// Sound, MIDI, MCP and keyboard shortcuts are the same as the original app (ChordOrgan.Core is unchanged).
/// </summary>
public sealed partial class MainWindow : Window
{
    const int DefaultMcpPort = 8793;
    readonly int McpPort = DefaultMcpPort;
    const int PianoFirst = 60, PianoLast = 84;
    const double DesignW = 1600, DesignH = 1000;
    const double KbX = 530, KbY = 450, WhiteW = 62, WhiteH = 280, BlackW = 34, BlackH = 166;

    readonly OrganEngine engine;
    readonly IAudioSink? sink;
    readonly AudioOutput? audio;          // live output (null in silent test mode)
    readonly LiveInput input;             // the one path for live keys, mouse and MIDI (Easy Mode lives here)
    AudioWindow? audioWin;
    readonly bool testTools;              // hidden test copies only: extra MCP test hooks
    int midiCount, midiPoll;
    readonly McpServer mcp;
    readonly MidiInput midi = new();
    readonly Settings settings = Settings.Load();
    readonly SkinSettings skin = SkinSettings.Load();
    readonly SkinImages art;
    readonly string fixedAudioStatus = "";
    string AudioStatus => audio?.Status ?? fixedAudioStatus;
    bool silent;
    readonly ChainStore chain;
    readonly RecorderControl recorder;
    ChainWindow? chainWin;
    Image chainRocker = null!, recRocker = null!;
    Ellipse recLamp = null!;
    Rectangle chainRing = null!;
    TextBlock recTime = null!;
    bool shownChainOn, shownRec; int shownRecSec = -1;
    static readonly SolidColorBrush RecOn = new(ColorHelper.FromArgb(255, 0xFF, 0x2A, 0x1A)), RecOff = new(ColorHelper.FromArgb(255, 0x4A, 0x1E, 0x18));

    readonly UserControl host = new();
    readonly Grid root = new();
    readonly Canvas stage = new() { Width = DesignW, Height = DesignH };
    readonly Image[] chordImgs = new Image[Chords.Count];
    readonly Ellipse[] chordRings = new Ellipse[Chords.Count];
    readonly RhythmManager rhythms;
    readonly OrganTools tools;
    // songs picker (demo songs saved with save_song)
    TextBlock songName = null!, songSub = null!;
    Border songPlayBtn = null!, songStopBtn = null!;
    MenuFlyout songFlyout = null!;
    FrameworkElement songFrame = null!;
    string selectedSong = "", lastSongName = "", lastSongSub = ""; bool shownSongPlaying; int songTick; volatile bool songBusy;
    TextBlock pickName = null!, pickSub = null!;
    Rectangle pickRing = null!;
    MenuFlyout pickFlyout = null!;
    FrameworkElement pickFrame = null!;
    int lastStylesVersion = -1;
    string lastPickName = "", lastPickSub = "";
    TextBlock voiceName = null!, voiceSub = null!;
    MenuFlyout voiceFlyout = null!;
    FrameworkElement voiceFrame = null!;
    readonly Dictionary<int, Image> keyImgs = new();
    readonly Dictionary<int, TextBlock> keyLabels = new();
    readonly HashSet<int> whiteNotes = new();
    readonly Ellipse[] lamps = new Ellipse[4];
    readonly List<Knob> knobs = new();
    readonly ComboBox changeBox = new(), padBox = new();
    readonly TextBlock statusText = new(), footer = new(), midiText = new(), octaveText = new();
    readonly DispatcherQueueTimer timer;
    readonly Dictionary<int, TextBlock> easyChordLabels = new(), easyNoteLabels = new();
    readonly Dictionary<int, Rectangle> easyRings = new();
    Border easyPlate = null!; Ellipse easyLamp = null!; TextBlock easyText = null!, easyInfo = null!;
    bool shownEasy = true; int shownScale = -2, shownEasyChord = -2; volatile bool easyDirty = true;
    readonly bool[] shownActive = new bool[128];
    bool suppress;
    int lastChord = -2, lastPend = -2, lastLamp = -2, lastVoice = -2;

    static SolidColorBrush B(byte r, byte g, byte b, byte a = 255) => new(ColorHelper.FromArgb(a, r, g, b));
    static readonly SolidColorBrush Letterbox = B(0x0E, 0x0C, 0x0B), Ink = B(0x3B, 0x24, 0x14), Cream = B(0xF1, 0xE6, 0xCC),
        DimCream = B(0xC9, 0xB9, 0x9A), Amber = B(0xFF, 0xB8, 0x3D), LampOff = B(0x4A, 0x36, 0x24), LampOn = B(0xFF, 0xC2, 0x4A),
        Clear = new(Colors.Transparent), Strip = B(0x14, 0x0C, 0x07, 0xB0), Brass = B(0xC9, 0xA2, 0x5A);

    sealed class Knob
    {
        public string Name = "";
        public Func<float> Get = () => 0;
        public Action<float> Set = _ => { };
        public RotateTransform Rot = new() { CenterX = 52, CenterY = 52 };
        public TextBlock Label = new();
        public float Shown = -1;
        public bool Dragging;
        public double StartY;
        public float StartV;
    }

    public MainWindow(string[] args)
    {
        silent = args.Contains("--silent");
        bool audioTest = args.Contains("--audio-test"); // test: real Windows devices but always silent output; nothing saved, no MIDI
        if (audioTest) silent = true;
        testTools = silent;
        int portArg = Array.IndexOf(args, "--port"); // test only: lets a hidden test copy run next to the real one
        if (portArg >= 0 && portArg + 1 < args.Length && int.TryParse(args[portArg + 1], out var pp) && pp > 1024 && pp < 65536) McpPort = pp;
        bool muted = args.Contains("--muted"); // test: real sound device, but volume 0
        Title = "Chord Organ (Vintage skin test)";
        int artArg = Array.IndexOf(args, "--art");
        // --art <folder> (test): use that art folder; --art bundled: ignore the custom folder and use the artwork shipped with the app
        art = new SkinImages(artArg >= 0 && artArg + 1 < args.Length ? (args[artArg + 1] == "bundled" ? "" : args[artArg + 1]) : skin.ArtFolder);

        // Rhythms: built-in ones next to the exe, plus John's drop-in folder (Documents\Chord Organ Rhythms by default).
        string userDir = string.IsNullOrWhiteSpace(skin.RhythmsFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Chord Organ Rhythms")
            : skin.RhythmsFolder;
        BoxPattern.LoadTempos(settings.Tempos); // generated V rhythms come back at their saved tempo
        int styleArg = Array.IndexOf(args, "--style"); // test only: start on this rhythm id (not saved in test mode)
        string? wantStyle = styleArg >= 0 && styleArg + 1 < args.Length ? args[styleArg + 1] : settings.StyleId;
        (engine, rhythms) = RhythmManager.Create(Path.Combine(AppContext.BaseDirectory, "Styles"), userDir, wantStyle, settings.Style, 48000, Settings.Log);
        engine.RhythmVolume = settings.Rhythm; engine.MelodyVolume = settings.Melody; engine.MasterVolume = settings.Master;
        engine.Vintage = settings.Vintage; engine.ChangeOnBeat = settings.ChangeOnBeat;
        engine.Synth.VoiceIndex = settings.Voice;
        if (silent || muted) engine.MasterVolume = 0f;
        if (muted) silent = false;

        input = new LiveInput(engine);
        input.LoadBank(settings.EasyChords);
        if (settings.EasyMode || args.Contains("--easy")) input.SetEasy(true); // --easy: test copies only (nothing saved there)
        input.Changed += () => easyDirty = true;

        try
        {
            if (silent && !audioTest) sink = new NullSink(engine);
            else
            {
                string? saved = audioTest ? null : settings.AudioDeviceId;
                audio = Task.Run(() => { var a = new AudioOutput(engine, 30) { Muted = audioTest }; a.Start(saved); return a; }).GetAwaiter().GetResult();
                sink = audio;
            }
            fixedAudioStatus = sink.Status;
        }
        catch (Exception ex) { fixedAudioStatus = "No sound output: " + ex.Message; Settings.Log(fixedAudioStatus); }

        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        chain = new ChainStore(engine, Path.Combine(docs, "Chord Organ Chains"), Path.Combine(Settings.Dir, "last-chain.json")) { Persist = !args.Contains("--silent") };
        recorder = new RecorderControl(engine, Path.Combine(docs, "Chord Organ Recordings"), Settings.Log);

        int songsArg = Array.IndexOf(args, "--songs"); // test only: use another songs folder
        tools = new OrganTools(engine, rhythms, chain, recorder, songsArg >= 0 && songsArg + 1 < args.Length ? args[songsArg + 1] : null);
        tools.Songs.EnsureFolder();
        tools.Extra = () => new Dictionary<string, object?>
        {
            ["midi_inputs"] = midi.Names.ToArray(), ["audio_output"] = AudioStatus, ["audio"] = AudioInfo(),
            ["easy_mode"] = input.Easy, ["easy"] = EasyInfo(), ["live_keys_held"] = input.HeldCount,
        };
        tools.ExtraCall = HandleTool;
        BuildUi(engine.Styles.Count == 0);

        mcp = new McpServer(tools);
        footer.Text = mcp.Start(McpPort) ? $"AI control: on (port {McpPort})" : $"AI control: off (port {McpPort} busy)";

        if (!silent && !args.Contains("--nomidi")) OpenMidi(); else midiText.Text = "MIDI: off in test mode";

        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(33);
        timer.Tick += (_, _) => Tick();
        timer.Start();

        Closed += OnClosed;
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                // release only the keys being held; a playing song or tune keeps going when another window is clicked
                input.ReleaseSource(LiveInput.Source.Key);
            }
        };
        SizeWindow(args);
        try { var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "ChordOrgan.ico"); if (File.Exists(ico)) AppWindow.SetIcon(ico); } catch { }
    }

    void SizeWindow(string[] args)
    {
        try
        {
            int si = Array.IndexOf(args, "--size"); // test helper: --size 1000x625 (client pixels)
            if (si >= 0 && si + 1 < args.Length)
            {
                var p = args[si + 1].Split('x');
                AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(int.Parse(p[0]), int.Parse(p[1])));
                return;
            }
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            double scale = GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = 1;
            int w = (int)(DesignW * scale), h = (int)(DesignH * scale);
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
            double fit = Math.Min(1.0, Math.Min((area.Width - 40) / (double)w, (area.Height - 60) / (double)h));
            AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)(w * fit), (int)(h * fit)));
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>Snapshot helper: show a playing chord and two held keys.</summary>
    public void PressForPreview()
    {
        if (input.Easy)
        {
            engine.PlayChord(Chords.Parse("G7"));
            input.Press(LiveInput.Source.Test, 1, 68, 0.8f); // G# key = G7 chord
            input.Press(LiveInput.Source.Test, 2, 64, 0.8f);
            input.Press(LiveInput.Source.Test, 3, 67, 0.8f);
            return;
        }
        engine.PlayChord(Chords.Parse("Am"));
        engine.NoteOn(64, 0.8f);
        engine.NoteOn(70, 0.8f);
    }

    public async Task SaveSnapshotAsync(string path)
    {
        var rtb = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await rtb.RenderAsync(root);
        var px = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await rtb.GetPixelsAsync());
        using var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var enc = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
        enc.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, 96, 96, px);
        await enc.FlushAsync();
        ras.Seek(0);
        using var rs = ras.AsStreamForRead();
        using var fs = File.Create(path);
        await rs.CopyToAsync(fs);
        Settings.Log($"snapshot: {rtb.PixelWidth}x{rtb.PixelHeight}");
    }

    // ---------------- layout helpers (design units, centred) ----------------
    T Place<T>(T el, double cx, double cy, double w, double h, int z) where T : FrameworkElement
    {
        el.Width = w; el.Height = h;
        Canvas.SetLeft(el, cx - w / 2); Canvas.SetTop(el, cy - h / 2); Canvas.SetZIndex(el, z);
        stage.Children.Add(el);
        return el;
    }

    Image Img(string name) => new() { Source = art[name], Stretch = Stretch.Fill, IsHitTestVisible = false };

    TextBlock Label(string text, double cx, double cy, double w, double size, Brush fg, bool bold = true, int z = 8)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, Foreground = fg, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextAlignment = TextAlignment.Center, IsHitTestVisible = false, FontFamily = new FontFamily("Georgia"),
        };
        return Place(t, cx, cy, w, size * 1.5, z);
    }

    static TextBlock StripText(string s, double size = 15, Brush? fg = null) => new()
    {
        Text = s, FontSize = size, Foreground = fg ?? Cream, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
    };

    Button StripButton(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text, FontSize = 14, Height = 34, Padding = new Thickness(12, 2, 12, 2), IsTabStop = false,
            AllowFocusOnInteraction = false, CornerRadius = new CornerRadius(6), Foreground = Cream, Background = B(0x4A, 0x30, 0x1C),
            VerticalAlignment = VerticalAlignment.Center,
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    // ---------------- build ----------------
    void BuildUi(bool noStyles)
    {
        root.Background = Letterbox;
        var vb = new Viewbox { Stretch = Stretch.Uniform, Child = stage };
        root.Children.Add(vb);
        host.Content = root;
        host.IsTabStop = true;
        host.Loaded += (_, _) => host.Focus(FocusState.Programmatic);
        host.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        host.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(OnKeyUp), true);
        Content = host;

        var panel = Img("panel");
        panel.Width = DesignW; panel.Height = DesignH;
        Canvas.SetZIndex(panel, 0);
        stage.Children.Add(panel);

        BuildChords();
        BuildRockers();
        BuildKnobs();
        BuildLamps();
        BuildKeyboard();
        BuildEasy();
        BuildStrip(noStyles);
        UpdateOctaveUi();
    }

    void BuildChords()
    {
        bool labels = skin.ShowChordLabels || (skin.LabelsWhenPanelIsPlaceholder && art.PanelIsPlaceholder);
        for (int i = 0; i < Chords.Count; i++)
        {
            int idx = i, col = i / 3, row = i % 3;
            double cx = 200 + 47 * col, cy = 525 + 65 * row;
            chordImgs[i] = Place(Img("chord"), cx, cy, 52, 52, 2);
            chordRings[i] = Place(new Ellipse { Stroke = Amber, StrokeThickness = 3, Opacity = 0, IsHitTestVisible = false }, cx, cy, 48, 48, 3);
            // Visible button is ~42 wide inside the 52 image: round 44 hit area, no overlap with neighbours (47 apart).
            var hit = Place(new Ellipse { Fill = Clear }, cx, cy, 44, 44, 5);
            ToolTipService.SetToolTip(hit, $"{Chords.Plain(i)}  -  keyboard: {(row == 1 ? "Shift+" : row == 2 ? "Ctrl+" : "")}{col + 1}");
            hit.PointerPressed += (_, e) => { engine.PlayChord(idx); e.Handled = true; };
            if (labels) Label(Chords.Symbol(i).Replace("Bb", "B♭"), cx, cy + 31, 46, 11, Ink);
        }
    }

    Image Rocker(double cx, double cy, double w, double h, string label, Action onPress, bool momentary)
    {
        var img = Place(Img("rocker"), cx, cy, w, h, 2);
        var hit = Place(new Rectangle { Fill = Clear }, cx, cy, w, h, 5);
        hit.PointerPressed += (_, e) =>
        {
            if (momentary) { img.Source = art["rocker_on"]; hit.CapturePointer(e.Pointer); }
            onPress();
            e.Handled = true;
        };
        if (momentary)
        {
            void Up() => img.Source = art["rocker"];
            hit.PointerReleased += (_, _) => Up();
            hit.PointerCaptureLost += (_, _) => Up();
            hit.PointerCanceled += (_, _) => Up();
        }
        Label(label, cx, cy + h / 2 + 12, 110, 14, Ink);
        return img;
    }

    void BuildRockers()
    {
        BuildRhythmPicker();
        BuildSongsPicker();
        Rocker(400, 315, 88, 84, "Stop", () => engine.Stop(), true);
        BuildVoicePicker();
        Rocker(1365, 315, 70, 54, "Oct −", () => ShiftOctave(-1), true);
        Rocker(1440, 315, 70, 54, "Oct +", () => ShiftOctave(1), true);
        // Chord Chain + Recorder, under the chord buttons
        chainRocker = Rocker(228, 722, 92, 40, "Chain", OpenChain, false);
        ToolTipService.SetToolTip(stage.Children[^2], "Chord Chain: line up chords and how long each plays");
        chainRing = Place(new Rectangle { Stroke = Amber, StrokeThickness = 3, RadiusX = 8, RadiusY = 8, Opacity = 0, IsHitTestVisible = false }, 228, 722, 100, 48, 4);
        recRocker = Rocker(330, 722, 92, 40, "Record", ToggleRecording, false);
        ToolTipService.SetToolTip(stage.Children[^2], "Record what you play to a WAV file (Ctrl+R)");
        recLamp = Place(new Ellipse { Fill = RecOff, Stroke = B(0x2A, 0x1E, 0x14), StrokeThickness = 2, IsHitTestVisible = false }, 396, 722, 18, 18, 3);
        recTime = new TextBlock { FontSize = 15, Foreground = Ink, FontFamily = new FontFamily("Georgia"), FontWeight = FontWeights.SemiBold, IsHitTestVisible = false, Text = "" };
        Place(recTime, 452, 722, 80, 22, 8);
        octaveText.FontSize = 12; octaveText.Foreground = Ink; octaveText.TextAlignment = TextAlignment.Center; octaveText.IsHitTestVisible = false;
        Place(octaveText, 1402, 376, 170, 18, 8);
    }

    // ---------------- rhythm picker (drawn here, replaces the Style I / Style II rockers) ----------------
    // ---------------- tempo plate (generated V rhythms only; takes the place of the "Rhythm" caption under the picker) ----------------
    TextBlock rhythmCaption = null!, tempoText = null!;
    Border tempoPlate = null!;
    int shownTempo = -1;
    void BuildTempo(double cx, double cy)
    {
        tempoText = new TextBlock { Text = "Tempo", Foreground = Brass, FontSize = 13, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Georgia"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        tempoPlate = Place(new Border { Background = B(0x31, 0x1A, 0x0C), BorderBrush = Brass, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = tempoText, Visibility = Visibility.Collapsed }, cx, cy, 120, 24, 10);
        ToolTipService.SetToolTip(tempoPlate, "Tempo of the vintage rhythm box (50-200 BPM)");
        tempoPlate.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            var items = engine.Styles; int id = engine.CurrentStyle;
            if (id < 0 || id >= items.Count || items[id].Pattern is not BoxPattern pat) return;
            var current = items[id];
            var title = new TextBlock { Text = $"{pat.Name}  ·  {current.Bpm:0} BPM" };
            var bar = new Slider { Minimum = BoxPattern.MinBpm, Maximum = BoxPattern.MaxBpm, StepFrequency = 1, Value = Math.Round(current.Bpm), Width = 265 };
            var reset = new HyperlinkButton { Content = $"Back to {pat.Speed} BPM" };
            reset.Click += (_, _) => bar.Value = pat.Speed;
            var stack = new StackPanel(); stack.Children.Add(title); stack.Children.Add(bar); stack.Children.Add(reset);
            var fly = new Flyout { Content = stack };
            int version = 0;
            bar.ValueChanged += async (_, args) =>
            {
                int bpm = (int)Math.Round(args.NewValue); int token = ++version;
                title.Text = $"{pat.Name}  ·  {bpm} BPM";
                await Task.Delay(125);
                if (token != version) return;
                int idx = engine.Styles.ToList().FindIndex(v => v.Pattern == pat);
                if (idx < 0) return;
                try { await Task.Run(() => rhythms.SetTempo(bpm, idx)); } catch (Exception ex) { Settings.Log("Tempo: " + ex.Message); }
            };
            fly.Closed += (_, _) => host.Focus(FocusState.Programmatic);
            fly.ShowAt(tempoPlate);
        };
    }

    void BuildRhythmPicker()
    {
        const double cx = 257, cy = 315, w = 170, h = 84;
        pickFrame = Place(new Border { Background = B(0x2A, 0x1A, 0x0F), BorderBrush = Brass, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10), IsHitTestVisible = false }, cx, cy, w, h, 2);
        Place(new Border { Background = B(0x1B, 0x10, 0x09), BorderBrush = B(0x0A, 0x06, 0x03), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), IsHitTestVisible = false }, cx, cy, w - 12, h - 14, 3);
        pickRing = Place(new Rectangle { Stroke = Amber, StrokeThickness = 3, RadiusX = 12, RadiusY = 12, Opacity = 0, IsHitTestVisible = false }, cx, cy, w + 8, h + 8, 4);
        pickName = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Cream, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, FontFamily = new FontFamily("Georgia"), VerticalAlignment = VerticalAlignment.Center };
        Place(pickName, cx, cy - 9, 108, 42, 6);
        pickSub = new TextBlock { FontSize = 12, Foreground = Amber, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, FontFamily = new FontFamily("Georgia") };
        Place(pickSub, cx, cy + 26, 120, 18, 6);
        var left = new TextBlock { Text = "◀", FontSize = 18, Foreground = Brass, TextAlignment = TextAlignment.Center, IsHitTestVisible = false };
        var right = new TextBlock { Text = "▶", FontSize = 18, Foreground = Brass, TextAlignment = TextAlignment.Center, IsHitTestVisible = false };
        Place(left, cx - w / 2 + 17, cy, 24, 26, 6);
        Place(right, cx + w / 2 - 17, cy, 24, 26, 6);
        rhythmCaption = Label("Rhythm", cx, cy + h / 2 + 12, 110, 14, Ink);
        BuildTempo(cx, cy + h / 2 + 15);

        var hitL = Place(new Rectangle { Fill = Clear }, cx - w / 2 + 17, cy, 32, h, 8);
        var hitR = Place(new Rectangle { Fill = Clear }, cx + w / 2 - 17, cy, 32, h, 8);
        var hitC = Place(new Rectangle { Fill = Clear }, cx, cy, w - 66, h, 8);
        ToolTipService.SetToolTip(hitL, "Previous rhythm  ( [ key )");
        ToolTipService.SetToolTip(hitR, "Next rhythm  ( ] key )");
        ToolTipService.SetToolTip(hitC, "Click for the rhythm list.  [ and ] = previous / next rhythm");
        hitL.PointerPressed += (_, e) => { rhythms.Step(-1); e.Handled = true; };
        hitR.PointerPressed += (_, e) => { rhythms.Step(1); e.Handled = true; };

        pickFlyout = new MenuFlyout();
        pickFlyout.Opening += (_, _) => FillPickerMenu();
        pickFlyout.Closed += (_, _) => host.Focus(FocusState.Programmatic);
        hitC.PointerPressed += (_, e) => { pickFlyout.ShowAt(pickFrame); e.Handled = true; };
    }

    // ---------------- voice picker (replaces the Organ / Flute / Reed rockers; same walnut-and-brass look as Rhythm) ----------------
    void BuildVoicePicker()
    {
        const double cx = 1175, cy = 315, w = 238, h = 84;
        voiceFrame = Place(new Border { Background = B(0x2A, 0x1A, 0x0F), BorderBrush = Brass, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10), IsHitTestVisible = false }, cx, cy, w, h, 2);
        Place(new Border { Background = B(0x1B, 0x10, 0x09), BorderBrush = B(0x0A, 0x06, 0x03), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), IsHitTestVisible = false }, cx, cy, w - 12, h - 14, 3);
        voiceName = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Cream, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, FontFamily = new FontFamily("Georgia"), VerticalAlignment = VerticalAlignment.Center };
        Place(voiceName, cx, cy - 7, w - 76, 28, 6);
        voiceSub = new TextBlock { FontSize = 12, Foreground = Amber, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, FontFamily = new FontFamily("Georgia") };
        Place(voiceSub, cx, cy + 22, w - 76, 18, 6);
        var left = new TextBlock { Text = "◀", FontSize = 18, Foreground = Brass, TextAlignment = TextAlignment.Center, IsHitTestVisible = false };
        var right = new TextBlock { Text = "▶", FontSize = 18, Foreground = Brass, TextAlignment = TextAlignment.Center, IsHitTestVisible = false };
        Place(left, cx - w / 2 + 17, cy, 24, 26, 6);
        Place(right, cx + w / 2 - 17, cy, 24, 26, 6);
        Label("Voice", cx, cy + h / 2 + 12, 110, 14, Ink);

        var hitL = Place(new Rectangle { Fill = Clear }, cx - w / 2 + 17, cy, 32, h, 8);
        var hitR = Place(new Rectangle { Fill = Clear }, cx + w / 2 - 17, cy, 32, h, 8);
        var hitC = Place(new Rectangle { Fill = Clear }, cx, cy, w - 66, h, 8);
        ToolTipService.SetToolTip(hitL, "Previous melody sound");
        ToolTipService.SetToolTip(hitR, "Next melody sound");
        ToolTipService.SetToolTip(hitC, "Click for the list of melody sounds");
        int n = Synth.Voices.Length;
        hitL.PointerPressed += (_, e) => { engine.Synth.VoiceIndex = (engine.Synth.VoiceIndex + n - 1) % n; e.Handled = true; };
        hitR.PointerPressed += (_, e) => { engine.Synth.VoiceIndex = (engine.Synth.VoiceIndex + 1) % n; e.Handled = true; };

        voiceFlyout = new MenuFlyout();
        voiceFlyout.Opening += (_, _) =>
        {
            voiceFlyout.Items.Clear();
            int cur = engine.Synth.VoiceIndex;
            for (int i = 0; i < Synth.Voices.Length; i++)
            {
                int idx = i;
                var it = new ToggleMenuFlyoutItem { Text = $"{i + 1}.  {Synth.Voices[i].Name}", IsChecked = i == cur };
                it.Click += (_, _) => engine.Synth.VoiceIndex = idx;
                voiceFlyout.Items.Add(it);
            }
        };
        voiceFlyout.Closed += (_, _) => host.Focus(FocusState.Programmatic);
        hitC.PointerPressed += (_, e) => { voiceFlyout.ShowAt(voiceFrame); e.Handled = true; };
    }


    // ---------------- songs picker (in the empty left part of the title banner; same walnut-and-brass look as Rhythm and Voice) ----------------
    void BuildSongsPicker()
    {
        const double cx = 270, cy = 125, w = 200, h = 66;
        Label("Demo songs", cx, 76, 200, 15, Brass);
        songFrame = Place(new Border { Background = B(0x2A, 0x1A, 0x0F), BorderBrush = Brass, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10), IsHitTestVisible = false }, cx, cy, w, h, 2);
        Place(new Border { Background = B(0x1B, 0x10, 0x09), BorderBrush = B(0x0A, 0x06, 0x03), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), IsHitTestVisible = false }, cx, cy, w - 12, h - 14, 3);
        songName = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Cream, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, FontFamily = new FontFamily("Georgia"), VerticalAlignment = VerticalAlignment.Center };
        Place(songName, cx, cy - 8, w - 76, 28, 6);
        songSub = new TextBlock { FontSize = 12, Foreground = Amber, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, FontFamily = new FontFamily("Georgia") };
        Place(songSub, cx, cy + 15, w - 70, 18, 6);
        Place(new TextBlock { Text = "◀", FontSize = 18, Foreground = Brass, TextAlignment = TextAlignment.Center, IsHitTestVisible = false }, cx - w / 2 + 17, cy, 24, 26, 6);
        Place(new TextBlock { Text = "▶", FontSize = 18, Foreground = Brass, TextAlignment = TextAlignment.Center, IsHitTestVisible = false }, cx + w / 2 - 17, cy, 24, 26, 6);
        var hitL = Place(new Rectangle { Fill = Clear }, cx - w / 2 + 17, cy, 32, h, 8);
        var hitR = Place(new Rectangle { Fill = Clear }, cx + w / 2 - 17, cy, 32, h, 8);
        var hitC = Place(new Rectangle { Fill = Clear }, cx, cy, w - 66, h, 8);
        ToolTipService.SetToolTip(hitL, "Previous song");
        ToolTipService.SetToolTip(hitR, "Next song");
        ToolTipService.SetToolTip(hitC, "Click for the list of demo songs");
        hitL.PointerPressed += (_, e) => { StepSong(-1); e.Handled = true; };
        hitR.PointerPressed += (_, e) => { StepSong(1); e.Handled = true; };

        songPlayBtn = SongButton("▶  Play", 422, cy, 82, h, "Play the chosen song (chords and melody together)", PlaySelectedSong);
        songStopBtn = SongButton("■  Stop", 512, cy, 82, h, "Stop the song", () => engine.Stop());

        songFlyout = new MenuFlyout();
        songFlyout.Opening += (_, _) => FillSongMenu();
        songFlyout.Closed += (_, _) => host.Focus(FocusState.Programmatic);
        hitC.PointerPressed += (_, e) => { songFlyout.ShowAt(songFrame); e.Handled = true; };
    }

    Border SongButton(string text, double cx, double cy, double w, double h, string tip, Action onClick)
    {
        var t = new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Cream, FontFamily = new FontFamily("Georgia"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var b = Place(new Border { Background = B(0x2A, 0x1A, 0x0F), BorderBrush = Brass, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10), Child = t }, cx, cy, w, h, 8);
        ToolTipService.SetToolTip(b, tip);
        b.PointerPressed += (_, e) => { e.Handled = true; onClick(); host.Focus(FocusState.Programmatic); };
        return b;
    }

    IReadOnlyList<Song> SongList => tools.Songs.Songs;

    int SelectedSongIndex(IReadOnlyList<Song> list)
    {
        if (list.Count == 0) return -1;
        for (int i = 0; i < list.Count; i++) if (list[i].Name.Equals(selectedSong, StringComparison.OrdinalIgnoreCase)) return i;
        return 0;
    }

    void StepSong(int d)
    {
        var list = SongList; if (list.Count == 0) return;
        int i = SelectedSongIndex(list);
        selectedSong = list[((i + d) % list.Count + list.Count) % list.Count].Name;
    }

    void PlaySelectedSong()
    {
        var list = SongList; int i = SelectedSongIndex(list);
        if (i < 0 || songBusy) return;
        var s = list[i];
        selectedSong = s.Name;
        songBusy = true;
        Task.Run(() => { try { tools.PlaySong(s); } catch (Exception ex) { Settings.Log("Song: " + ex.Message); } finally { songBusy = false; } });
    }

    void FillSongMenu()
    {
        songFlyout.Items.Clear();
        tools.Songs.Refresh();
        var list = SongList; int cur = SelectedSongIndex(list);
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            var it = new ToggleMenuFlyoutItem { Text = $"{i + 1}.  {s.Name}" + (s.Author.Length > 0 ? $"   ({s.Author})" : ""), IsChecked = i == cur };
            it.Click += (_, _) => selectedSong = s.Name;
            songFlyout.Items.Add(it);
        }
        if (list.Count == 0) songFlyout.Items.Add(new MenuFlyoutItem { Text = "No songs yet - ask the AI to save one", IsEnabled = false });
        songFlyout.Items.Add(new MenuFlyoutSeparator());
        var rescan = new MenuFlyoutItem { Text = "↻  Rescan songs" };
        rescan.Click += (_, _) => Task.Run(() => { try { tools.Songs.Refresh(true); } catch (Exception ex) { Settings.Log("Songs rescan: " + ex.Message); } });
        songFlyout.Items.Add(rescan);
        var open = new MenuFlyoutItem { Text = "Open songs folder" };
        open.Click += (_, _) => { tools.Songs.EnsureFolder(); ChainWindow.OpenFolder(tools.Songs.Folder); };
        songFlyout.Items.Add(open);
    }

    void UpdateSongs()
    {
        if (++songTick % 60 == 0) Task.Run(() => { try { tools.Songs.Refresh(); } catch { } }); // picks up files added to the folder
        var list = SongList; int i = SelectedSongIndex(list);
        bool playing = engine.PerformancePlaying;
        string name, sub;
        if (i < 0) { name = "No songs yet"; sub = "ask the AI to save one"; }
        else
        {
            name = list[i].Name;
            sub = playing ? "playing…" : $"{i + 1} of {list.Count}" + (list[i].Author.Length > 0 ? " · " + list[i].Author : "");
        }
        if (name != lastSongName) { songName.Text = name; lastSongName = name; }
        if (sub != lastSongSub) { songSub.Text = sub; lastSongSub = sub; }
        if (playing != shownSongPlaying)
        {
            shownSongPlaying = playing;
            songPlayBtn.BorderBrush = playing ? Amber : Brass;
            songPlayBtn.Background = playing ? B(0x5A, 0x38, 0x14) : B(0x2A, 0x1A, 0x0F);
        }
    }

    void FillPickerMenu()
    {
        pickFlyout.Items.Clear();
        var list = engine.Styles;
        int cur = list.Count > 0 ? Math.Clamp(engine.CurrentStyle, 0, list.Count - 1) : -1;
        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            if (i > 0 && list[i].Generated && !list[i - 1].Generated) pickFlyout.Items.Add(new MenuFlyoutSeparator()); // recorded loops above, V rhythm box below
            var it = new ToggleMenuFlyoutItem { Text = $"{i + 1}.  {list[i].Name}   ({list[i].Bpm:0} BPM)", IsChecked = i == cur };
            it.Click += (_, _) => rhythms.Select(idx);
            pickFlyout.Items.Add(it);
        }
        if (list.Count == 0) pickFlyout.Items.Add(new MenuFlyoutItem { Text = "No rhythms found", IsEnabled = false });
        pickFlyout.Items.Add(new MenuFlyoutSeparator());
        var rescan = new MenuFlyoutItem { Text = "↻  Rescan rhythms" };
        rescan.Click += (_, _) => Task.Run(() => { try { rhythms.Rescan(); } catch (Exception ex) { Settings.Log("Rescan: " + ex.Message); } });
        pickFlyout.Items.Add(rescan);
        var open = new MenuFlyoutItem { Text = "Open rhythms folder" };
        open.Click += (_, _) => { try { Directory.CreateDirectory(rhythms.UserDir); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + rhythms.UserDir + "\"") { UseShellExecute = true }); } catch (Exception ex) { Settings.Log("Open folder: " + ex.Message); } };
        pickFlyout.Items.Add(open);
    }

    void UpdatePicker()
    {
        var list = engine.Styles;
        string name, sub;
        double ring = 0;
        if (list.Count == 0) { name = "No rhythms"; sub = "see About"; }
        else
        {
            int st = Math.Clamp(engine.CurrentStyle, 0, list.Count - 1), ps = engine.PendingStyle, ld = rhythms.LoadingIndex;
            bool gen = list[st].Generated;
            rhythmCaption.Visibility = gen ? Visibility.Collapsed : Visibility.Visible;
            tempoPlate.Visibility = gen ? Visibility.Visible : Visibility.Collapsed;
            int tb = gen ? (int)Math.Round(list[st].Bpm) : -1;
            if (tb != shownTempo) { shownTempo = tb; tempoText.Text = gen ? $"Tempo  {tb}  ▾" : ""; }
            name = list[st].Name;
            if (ld >= 0 && ld < list.Count) { sub = "loading " + list[ld].Name + "…"; ring = 1; }
            else if (ps >= 0 && ps < list.Count) { sub = "→ " + list[ps].Name; ring = 1; }
            else sub = $"{list[st].Bpm:0} BPM";
        }
        if (name != lastPickName) { pickName.Text = name; lastPickName = name; }
        if (sub != lastPickSub) { pickSub.Text = sub; lastPickSub = sub; }
        pickRing.Opacity = ring > 0 ? 0.55 + 0.45 * Math.Sin(Environment.TickCount64 / 1000.0 * 2 * Math.PI * 2.5) : 0;
    }

    void BuildKnobs()
    {
        (string name, double x, Func<float> get, Action<float> set)[] defs =
        {
            ("Rhythm", 715, () => engine.RhythmVolume, v => engine.RhythmVolume = v),
            ("Vintage", 840, () => engine.Vintage, v => engine.Vintage = v),
            ("Melody", 965, () => engine.MelodyVolume, v => engine.MelodyVolume = v),
        };
        foreach (var (name, x, get, set) in defs)
        {
            var k = new Knob { Name = name, Get = get, Set = set };
            Place(Img("knob"), x, 310, 104, 104, 2);
            var ptrLayer = new Grid { RenderTransform = k.Rot, IsHitTestVisible = false };
            ptrLayer.Children.Add(new Rectangle
            {
                Width = 6, Height = 30, RadiusX = 3, RadiusY = 3, Fill = Cream, Stroke = Ink, StrokeThickness = 1,
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0),
            });
            Place(ptrLayer, x, 310, 104, 104, 3);
            var hit = Place(new Ellipse { Fill = Clear }, x, 310, 104, 104, 5);
            ToolTipService.SetToolTip(hit, $"{name}: drag up/down or use the mouse wheel");
            hit.PointerPressed += (_, e) =>
            {
                hit.CapturePointer(e.Pointer);
                k.Dragging = true; k.StartY = e.GetCurrentPoint(stage).Position.Y; k.StartV = k.Get();
                e.Handled = true;
            };
            hit.PointerMoved += (_, e) =>
            {
                if (!k.Dragging) return;
                double dy = k.StartY - e.GetCurrentPoint(stage).Position.Y;
                k.Set((float)Math.Clamp(k.StartV + dy / 200.0, 0, 1));
            };
            void End() => k.Dragging = false;
            hit.PointerReleased += (_, _) => End();
            hit.PointerCaptureLost += (_, _) => End();
            hit.PointerCanceled += (_, _) => End();
            hit.PointerWheelChanged += (_, e) =>
            {
                int d = e.GetCurrentPoint(stage).Properties.MouseWheelDelta;
                k.Set((float)Math.Clamp(k.Get() + d / 120.0 * 0.04, 0, 1));
                e.Handled = true;
            };
            k.Label = Label(name, x, 310 + 52 + 13, 130, 14, Ink);
            knobs.Add(k);
        }
    }

    void BuildLamps()
    {
        double[] lx = { 490, 527, 564, 601 };
        for (int i = 0; i < 4; i++)
            lamps[i] = Place(new Ellipse { Fill = LampOff, Stroke = B(0x2A, 0x1E, 0x14), StrokeThickness = 2, IsHitTestVisible = false }, lx[i], 310, 20, 20, 3);
        Label("Beat", 545.5, 336, 80, 12, Ink);
    }

    static readonly string?[] OffsetLetters = { "A", "W", "S", "E", "D", "F", "T", "G", "Y", "H", "U", "J", "K", "O", "L", "P", ";", "'" };

    void BuildKeyboard()
    {
        // Keyboard area: top-left (530,450), 930x280. 15 white keys 62x280; black keys 34x166 centred on white-key boundaries.
        int wi = 0;
        var blacks = new List<(int note, double cx)>();
        for (int n = PianoFirst; n <= PianoLast; n++)
        {
            if (IsBlack(n)) { blacks.Add((n, KbX + WhiteW * wi)); continue; }
            double cx = KbX + WhiteW * wi + WhiteW / 2, cy = KbY + WhiteH / 2;
            keyImgs[n] = Place(Img("white"), cx, cy, WhiteW, WhiteH, 2);
            whiteNotes.Add(n);
            HookKey(Place(new Rectangle { Fill = Clear }, cx, cy, WhiteW, WhiteH, 3), n);
            keyLabels[n] = Label("", cx, KbY + WhiteH - 30, WhiteW, 13, B(0x7A, 0x66, 0x52), true, 4);
            easyNoteLabels[n] = Label("", cx, KbY + WhiteH - 62, WhiteW, 17, B(0x8A, 0x55, 0x1E), true, 4);
            wi++;
        }
        foreach (var (n, cx) in blacks)
        {
            double cy = KbY + BlackH / 2;
            keyImgs[n] = Place(Img("black"), cx, cy, BlackW, BlackH, 6);
            HookKey(Place(new Rectangle { Fill = Clear }, cx, cy, BlackW, BlackH, 7), n);
            keyLabels[n] = Label("", cx, KbY + BlackH - 22, BlackW, 11, DimCream, true, 8);
            easyChordLabels[n] = Label("", cx, KbY + 34, BlackW + 6, 12, Cream, true, 8);
            easyRings[n] = Place(new Rectangle { Stroke = Amber, StrokeThickness = 3, RadiusX = 4, RadiusY = 4, Opacity = 0, IsHitTestVisible = false }, cx, cy, BlackW + 6, BlackH + 6, 8);
        }
    }

    static bool IsBlack(int n) => (n % 12) is 1 or 3 or 6 or 8 or 10;

    void HookKey(Rectangle r, int n)
    {
        r.PointerPressed += (_, e) =>
        {
            // Easy Mode: right-click a black key to choose its chord
            if (input.Easy && LiveInput.IsBlack(n) && e.GetCurrentPoint(r).Properties.IsRightButtonPressed) { ShowChordKeyMenu(r, n); e.Handled = true; return; }
            r.CapturePointer(e.Pointer);
            input.Press(LiveInput.Source.Pointer, e.Pointer.PointerId, n, 0.8f);
            e.Handled = true;
        };
        void Up(PointerRoutedEventArgs e) => input.Release(LiveInput.Source.Pointer, e.Pointer.PointerId);
        r.PointerReleased += (_, e) => Up(e);
        r.PointerCaptureLost += (_, e) => Up(e);
        r.PointerCanceled += (_, e) => Up(e);
    }

    // ---------------- Easy Mode (brass toggle above the keyboard) ----------------
    void BuildEasy()
    {
        var lamp = easyLamp = new Ellipse { Width = 14, Height = 14, Fill = LampOff, Stroke = B(0x2A, 0x1E, 0x14), StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center };
        easyText = new TextBlock { Text = "Easy: off", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Cream, FontFamily = new FontFamily("Georgia"), VerticalAlignment = VerticalAlignment.Center };
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        sp.Children.Add(lamp); sp.Children.Add(easyText);
        easyPlate = Place(new Border { Background = B(0x2A, 0x1A, 0x0F), BorderBrush = Brass, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(8), Child = sp }, 600, 418, 140, 34, 8);
        ToolTipService.SetToolTip(easyPlate, "Easy Mode: white keys play the notes of the chord's scale, black keys press chords");
        easyPlate.PointerPressed += (_, e) => { input.SetEasy(!input.Easy); e.Handled = true; host.Focus(FocusState.Programmatic); };
        easyInfo = new TextBlock { FontSize = 14, Foreground = Ink, FontFamily = new FontFamily("Georgia"), TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        Place(easyInfo, 1070, 418, 770, 22, 8);
    }

    void UpdateEasy(int current, int pending, double pulse)
    {
        bool on = input.Easy;
        int sc = input.ScaleChord;
        if (on != shownEasy || sc != shownScale || current != shownEasyChord || easyDirty)
        {
            easyDirty = false; shownEasy = on; shownScale = sc; shownEasyChord = current;
            easyLamp.Fill = on ? LampOn : LampOff;
            easyText.Text = on ? "Easy: ON" : "Easy: off";
            easyPlate.BorderBrush = on ? Amber : Brass;
            easyPlate.Background = on ? B(0x5A, 0x38, 0x14) : B(0x2A, 0x1A, 0x0F);
            easyInfo.Text = on
                ? $"White keys: {LiveInput.ScaleName(sc).Replace("Bb", "B♭")} scale ({string.Join(" ", LiveInput.ScaleNotes(sc))})  ·  black keys pick chords (right-click one to change it)"
                : "Easy Mode is off: the keys play every note as usual.";
            easyInfo.Foreground = on ? Ink : B(0x7A, 0x66, 0x52);
            foreach (var (n, lbl) in easyChordLabels)
            {
                int c = input.ChordForKey(n);
                lbl.Text = on && c >= 0 ? Chords.Symbol(c).Replace("Bb", "B♭") : "";
                lbl.Foreground = on && c == current ? Amber : Cream;
            }
            foreach (var (n, lbl) in easyNoteLabels)
            {
                int pitch = LiveInput.EasyPitch(n, sc);
                lbl.Text = on && pitch >= 0 ? LiveInput.PitchName(pitch, sc) : "";
            }
        }
        foreach (var (n, ring) in easyRings)
        {
            bool queued = on && pending >= 0 && input.ChordForKey(n) == pending;
            ring.Opacity = queued ? pulse : 0;
        }
    }

    void ShowChordKeyMenu(FrameworkElement anchor, int n)
    {
        int slot = LiveInput.SlotOf(n); if (slot < 0) return;
        int cur = input.ChordForKey(n);
        var f = new MenuFlyout();
        f.Items.Add(new MenuFlyoutItem { Text = $"Chord for the {LiveInput.SlotNames[slot].Replace("#", "♯")} keys", IsEnabled = false });
        for (int root = 0; root < 7; root++)
        {
            var sub = new MenuFlyoutSubItem { Text = Chords.RootDisplay[root] + " chords" };
            for (int kind = 0; kind < 3; kind++)
            {
                int c = root * 3 + kind;
                var it = new ToggleMenuFlyoutItem { Text = Chords.Plain(c), IsChecked = c == cur };
                it.Click += (_, _) => input.SetSlot(slot, c);
                sub.Items.Add(it);
            }
            f.Items.Add(sub);
        }
        f.Items.Add(new MenuFlyoutSeparator());
        var reset = new MenuFlyoutItem { Text = "Reset all black keys (C, Dm, F, G7, Am)" };
        reset.Click += (_, _) => input.ResetBank();
        f.Items.Add(reset);
        f.Closed += (_, _) => host.Focus(FocusState.Programmatic);
        f.ShowAt(anchor);
    }

    object EasyInfo()
    {
        int sc = input.ScaleChord; var bank = input.Bank;
        return new
        {
            on = input.Easy,
            scale_chord = Chords.Symbol(sc),
            scale = LiveInput.ScaleName(sc),
            scale_notes = LiveInput.ScaleNotes(sc),
            black_keys = LiveInput.SlotNames.Select((nm, i) => new { key = nm, chord = Chords.Symbol(bank[i]) }).ToArray(),
        };
    }

    object? AudioInfo()
    {
        if (audio == null) return new { mode = "silent test output" };
        return new
        {
            mode = audio.WantedId == null ? "system_default" : "chosen_device",
            device = audio.HasOutput ? audio.ActiveName : null,
            using_fallback = audio.UsingFallback,
            device_rate = audio.HasOutput ? audio.DeviceRate : (int?)null,
            device_channels = audio.HasOutput ? audio.DeviceChannels : (int?)null,
            engine_rate = audio.EngineRate,
            buffer_ms = audio.LatencyMs,
            notice = audio.Notice,
            muted_test = audio.Muted,
        };
    }

    // ---------------- extra MCP tools (Easy Mode; test hooks only in hidden test copies) ----------------
    object? HandleTool(string name, JsonObject? a)
    {
        static bool? Bool(JsonObject? o, string k) => o?[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        static string? S(JsonObject? o, string k) => o?[k] is JsonNode n ? (n is JsonValue v && v.TryGetValue<string>(out var x) ? x : n.ToJsonString().Trim('"')) : null;
        if (name == "set_easy_mode")
        {
            var changes = new List<(int slot, int chord)>();
            if (a?["keys"] is JsonObject ko)
                foreach (var kv in ko)
                {
                    int slot = Array.FindIndex(LiveInput.SlotNames, x => x.Equals(kv.Key.Trim().Replace("♯", "#"), StringComparison.OrdinalIgnoreCase));
                    if (slot < 0) throw new ArgumentException($"Unknown black key '{kv.Key}'. Use C#, D#, F#, G# or A#.");
                    int c = Chords.Parse(kv.Value is JsonValue jv && jv.TryGetValue<string>(out var cs) ? cs : kv.Value?.ToJsonString());
                    if (c < 0) throw new ArgumentException($"Unknown chord for {kv.Key}.");
                    changes.Add((slot, c));
                }
            if (Bool(a, "reset_keys") == true) input.ResetBank();
            foreach (var (slot, c) in changes) input.SetSlot(slot, c);
            if (Bool(a, "on") is bool on) input.SetEasy(on);
            return EasyInfo();
        }
        if (!testTools || !name.StartsWith("_")) return null;
        LiveInput.Source Src(string? x) => (x ?? "test").ToLowerInvariant() switch
        {
            "key" or "keyboard" => LiveInput.Source.Key, "pointer" or "mouse" => LiveInput.Source.Pointer, "midi" => LiveInput.Source.Midi, _ => LiveInput.Source.Test,
        };
        switch (name)
        {
            case "_test_input":
            {
                var src = Src(S(a, "source"));
                string? ns = S(a, "note");
                int note = ns != null && int.TryParse(ns, out var ni) ? ni : (ns != null ? Chords.ParseNote(ns) ?? -1 : -1);
                if (note < 0 || note > 127) throw new ArgumentException("note?");
                long id = S(a, "id") is string ids && long.TryParse(ids, out var li) ? li : note;
                float vel = S(a, "vel") is string vs && float.TryParse(vs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vf) ? vf : 0.8f;
                if (Bool(a, "down") != false)
                {
                    var res = input.Press(src, id, note, vel);
                    return new { result = res, pitch = input.HeldPitch(src, id), pitch_name = input.HeldPitch(src, id) >= 0 ? Chords.NoteName(input.HeldPitch(src, id)) : null };
                }
                return new { released = input.Release(src, id) };
            }
            case "_test_release":
                return new { released = S(a, "source") == "all" ? input.ReleaseAll() : input.ReleaseSource(Src(S(a, "source"))) };
            case "_test_focus_lost":
                return new { released = input.ReleaseSource(LiveInput.Source.Key) };
            case "_test_midi_unplug":
            {
                int n = input.ReleaseSource(LiveInput.Source.Midi);
                DispatcherQueue.TryEnqueue(() => MidiUnplugged(midiCount));
                return new { released = n };
            }
            case "_test_live":
                return input.Snapshot();
            case "_easy_map":
                return Enumerable.Range(0, Chords.Count).ToDictionary(c => Chords.Symbol(c), c => new
                {
                    scale = LiveInput.ScaleName(c),
                    keys_c4_to_c6 = Enumerable.Range(60, 25).Where(k => !LiveInput.IsBlack(k)).Select(k => LiveInput.EasyPitch(k, c)).ToArray(),
                    c3_c7 = new[] { 48, 96, 0, 127 }.Select(k => LiveInput.EasyPitch(k, c)).ToArray(),
                });
            case "_skin":
                return new { folder = art.Folder, custom = art.Found.Count, bundled = art.Bundled.Count, placeholders = art.Missing.ToArray(), bundled_dir = SkinImages.BundledDir };
            case "_audio":
            {
                if (audio == null) throw new ArgumentException("no live audio output in this copy (start it with --audio-test)");
                string act = S(a, "action") ?? "status";
                string? id = S(a, "id"); if (id is "default" or "") id = null;
                switch (act)
                {
                    case "list": return new { devices = audio.ListDevices(), default_id = audio.DefaultId() };
                    case "apply": { var (ok, msg) = audio.Apply(id); return new { ok, message = msg, info = AudioInfo() }; }
                    case "test": return new { message = audio.Test(id) };
                    case "error": audio.SimulateDeviceError(); return new { simulated = true };
                    case "hide": audio.TestHideDevices = true; audio.SimulateDeviceError(); return new { hidden = true };
                    case "unhide": audio.TestHideDevices = false; return new { hidden = false };
                    case "unplug": { audio.TestHideId = id ?? audio.ActiveId; if (audio.ActiveId == audio.TestHideId) audio.SimulateDeviceError(); else audio.Reconcile("test"); return new { unplugged = true }; }
                    case "replug": audio.TestHideId = null; audio.Reconcile("test"); return AudioInfo();
                    case "reconcile": audio.Reconcile("test"); return AudioInfo();
                    default: return new { info = AudioInfo(), active_id = audio.ActiveId, wanted_id = audio.WantedId, switches = audio.SwitchCount, has_output = audio.HasOutput, problem = audio.NoticeIsProblem };
                }
            }
        }
        return null;
    }

    void BuildStrip(bool noStyles)
    {
        // Grille area y=810..940: translucent strip so the grille still shows through.
        var strip = new Border { Background = Strip, CornerRadius = new CornerRadius(12), Padding = new Thickness(18, 8, 18, 8) };
        var g = new Grid { RowSpacing = 6 };
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var r0 = new Grid { ColumnSpacing = 12 };
        r0.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        r0.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        r0.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        r0.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        r0.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        r0.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusText.FontSize = 17; statusText.Foreground = Cream; statusText.VerticalAlignment = VerticalAlignment.Center;
        statusText.TextTrimming = TextTrimming.CharacterEllipsis;
        if (noStyles) statusText.Text = "Groove sounds are missing - reinstall Chord Organ.";
        r0.Children.Add(statusText);
        var chl = StripText("Chord changes:", 14, DimCream); Grid.SetColumn(chl, 1); r0.Children.Add(chl);
        changeBox.Items.Add("On the beat (stays in time)");
        changeBox.Items.Add("Right away");
        changeBox.SelectedIndex = engine.ChangeOnBeat ? 0 : 1;
        changeBox.Width = 240; changeBox.VerticalAlignment = VerticalAlignment.Center;
        changeBox.SelectionChanged += (_, _) => { if (!suppress) engine.ChangeOnBeat = changeBox.SelectedIndex == 0; };
        changeBox.DropDownClosed += (_, _) => host.Focus(FocusState.Programmatic);
        Grid.SetColumn(changeBox, 2); r0.Children.Add(changeBox);
        var recs = StripButton("Recordings", () => ChainWindow.OpenFolder(recorder.Folder)); Grid.SetColumn(recs, 3); r0.Children.Add(recs);
        ToolTipService.SetToolTip(recs, "Open the recordings folder");
        Button settingsBtn = null!;
        settingsBtn = StripButton("Settings ▾", () => ShowSettingsMenu(settingsBtn)); Grid.SetColumn(settingsBtn, 4); r0.Children.Add(settingsBtn);
        ToolTipService.SetToolTip(settingsBtn, "Audio output and Easy Mode");
        var about = StripButton("About", ShowAbout); Grid.SetColumn(about, 5); r0.Children.Add(about);
        g.Children.Add(r0);

        var r1 = new Grid { ColumnSpacing = 12 };
        r1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++) r1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        midiText.FontSize = 14; midiText.Foreground = DimCream; midiText.VerticalAlignment = VerticalAlignment.Center;
        midiText.TextTrimming = TextTrimming.CharacterEllipsis;
        r1.Children.Add(midiText);
        var find = StripButton("Find MIDI devices", () => { if (!silent) OpenMidi(); }); Grid.SetColumn(find, 1); r1.Children.Add(find);
        var pl = StripText("Pads press chords on:", 14, DimCream); Grid.SetColumn(pl, 2); r1.Children.Add(pl);
        padBox.Items.Add("Off");
        for (int ch = 1; ch <= 16; ch++) padBox.Items.Add($"Channel {ch}");
        padBox.SelectedIndex = Math.Clamp(settings.PadChannel, 0, 16);
        padBox.Width = 140; padBox.VerticalAlignment = VerticalAlignment.Center;
        padBox.SelectionChanged += (_, _) => settings.PadChannel = Math.Max(0, padBox.SelectedIndex);
        padBox.DropDownClosed += (_, _) => host.Focus(FocusState.Programmatic);
        ToolTipService.SetToolTip(padBox, "Pad notes 36 to 56 (C1 to G#2) are the 21 chord buttons, in order: C, Cm, C7, G, Gm, G7 ...");
        Grid.SetColumn(padBox, 3); r1.Children.Add(padBox);
        footer.FontSize = 14; footer.Foreground = B(0x9F, 0xD8, 0xFF); footer.VerticalAlignment = VerticalAlignment.Center;
        footer.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(footer, 4); r1.Children.Add(footer);
        Grid.SetRow(r1, 1);
        g.Children.Add(r1);

        strip.Child = g;
        Place(strip, 800, 875, 1300, 126, 9);
    }

    void ShowSettingsMenu(FrameworkElement anchor)
    {
        var f = new MenuFlyout();
        var au = new MenuFlyoutItem { Text = "Audio output…" };
        au.Click += (_, _) => OpenAudio();
        f.Items.Add(au);
        f.Items.Add(new MenuFlyoutSeparator());
        var ez = new ToggleMenuFlyoutItem { Text = "Easy Mode", IsChecked = input.Easy };
        ez.Click += (_, _) => input.SetEasy(!input.Easy);
        f.Items.Add(ez);
        var rs = new MenuFlyoutItem { Text = "Reset Easy chord keys (C, Dm, F, G7, Am)" };
        rs.Click += (_, _) => input.ResetBank();
        f.Items.Add(rs);
        f.Closed += (_, _) => host.Focus(FocusState.Programmatic);
        f.ShowAt(anchor);
    }

    void OpenAudio()
    {
        if (audioWin != null) { try { audioWin.Activate(); } catch { } return; }
        audioWin = new AudioWindow(audio, PersistAudio, AudioStatus);
        audioWin.Closed += (_, _) => { audioWin = null; host.Focus(FocusState.Programmatic); };
        audioWin.Activate();
    }

    /// <summary>Called only after a device choice worked. Test copies never save.</summary>
    void PersistAudio(string? id)
    {
        if (silent) return;
        settings.AudioDeviceId = id;
        SaveSettingsNow();
    }

    /// <summary>Snapshot helper: the Audio window off-screen.</summary>
    public AudioWindow PreviewAudio() => audioWin = new AudioWindow(audio, _ => { }, AudioStatus);

    void MidiUnplugged(int now)
    {
        input.ReleaseSource(LiveInput.Source.Midi);
        midiText.Text = "MIDI: a device was unplugged (its notes were let go). Press Find MIDI devices to reconnect.";
        midiCount = now;
    }

    // ---------------- input (same as original, through the one live-input path) ----------------
    void ShiftOctave(int d)
    {
        settings.Octave = Math.Clamp(settings.Octave + d, -3, 2);
        UpdateOctaveUi();
    }

    void UpdateOctaveUi()
    {
        int baseNote = 60 + 12 * settings.Octave;
        octaveText.Text = $"Computer keys from {Chords.NoteName(baseNote)}";
        foreach (var (n, lbl) in keyLabels)
        {
            int off = n - baseNote;
            lbl.Text = off >= 0 && off < OffsetLetters.Length ? OffsetLetters[off] : "";
        }
    }

    static int? KeyOffset(VirtualKey k) => k switch
    {
        VirtualKey.A => 0, VirtualKey.W => 1, VirtualKey.S => 2, VirtualKey.E => 3, VirtualKey.D => 4, VirtualKey.F => 5,
        VirtualKey.T => 6, VirtualKey.G => 7, VirtualKey.Y => 8, VirtualKey.H => 9, VirtualKey.U => 10, VirtualKey.J => 11,
        VirtualKey.K => 12, VirtualKey.O => 13, VirtualKey.L => 14, VirtualKey.P => 15, (VirtualKey)186 => 16, (VirtualKey)222 => 17,
        _ => null,
    };

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var k = e.Key;
        if (e.KeyStatus.WasKeyDown) { if (KeyOffset(k) != null) e.Handled = true; return; }
        if (k == VirtualKey.R && Down(VirtualKey.Control)) { ToggleRecording(); e.Handled = true; return; } // Ctrl+R: R alone sits between melody keys E and T
        if (k >= VirtualKey.Number1 && k <= VirtualKey.Number7)
        {
            int rootIdx = k - VirtualKey.Number1;
            int kind = Down(VirtualKey.Control) ? 2 : Down(VirtualKey.Shift) ? 1 : 0;
            engine.PlayChord(rootIdx * 3 + kind);
            e.Handled = true; return;
        }
        if (k == VirtualKey.Space || k == VirtualKey.Escape) { engine.Stop(); e.Handled = true; return; }
        if (k == (VirtualKey)219) { rhythms.Step(-1); e.Handled = true; return; } // [ previous rhythm
        if (k == (VirtualKey)221) { rhythms.Step(1); e.Handled = true; return; }  // ] next rhythm
        if (k == VirtualKey.Z) { ShiftOctave(-1); e.Handled = true; return; }
        if (k == VirtualKey.X) { ShiftOctave(1); e.Handled = true; return; }
        if (KeyOffset(k) is int off)
        {
            int n = 60 + 12 * settings.Octave + off;
            input.Press(LiveInput.Source.Key, (long)k, n, 0.8f);
            e.Handled = true;
        }
    }

    void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (input.Release(LiveInput.Source.Key, (long)e.Key)) e.Handled = true;
    }

    void OpenMidi()
    {
        midi.NoteOn -= OnMidiOn; midi.NoteOff -= OnMidiOff;
        input.ReleaseSource(LiveInput.Source.Midi); // reopening drops the old inputs: let go of anything they held
        try { midi.Open(); } catch (Exception ex) { Settings.Log("MIDI: " + ex.Message); }
        midi.NoteOn += OnMidiOn; midi.NoteOff += OnMidiOff;
        midiText.Text = midi.Names.Count == 0 ? "MIDI: no keyboard found" : "MIDI: " + string.Join(", ", midi.Names);
        midiCount = midi.DeviceCountAtOpen;
    }

    void OnMidiOn(int ch, int note, int vel)
    {
        if (settings.PadChannel > 0 && ch == settings.PadChannel)
        {
            if (note >= 36 && note < 36 + Chords.Count) engine.PlayChord(note - 36);
            return;
        }
        input.Press(LiveInput.Source.Midi, ch * 128 + note, note, vel / 127f);
    }

    void OnMidiOff(int ch, int note)
    {
        if (settings.PadChannel > 0 && ch == settings.PadChannel) return;
        input.Release(LiveInput.Source.Midi, ch * 128 + note);
    }

    // ---------------- refresh: engine state -> visuals (so AI/MIDI/keyboard changes show) ----------------
    void Tick()
    {
        int c = engine.CurrentChord, p = engine.PendingChord;
        double pulse = 0.55 + 0.45 * Math.Sin(Environment.TickCount64 / 1000.0 * 2 * Math.PI * 2.5);
        if (c != lastChord)
        {
            for (int i = 0; i < Chords.Count; i++) chordImgs[i].Source = art[i == c ? "chord_on" : "chord"];
            lastChord = c;
        }
        if (p != lastPend) { for (int i = 0; i < Chords.Count; i++) chordRings[i].Opacity = 0; lastPend = p; }
        if (p >= 0) chordRings[p].Opacity = pulse;

        UpdatePicker();
        UpdateSongs();

        bool chainOn = engine.ChainPlaying;
        if (chainOn != shownChainOn) { chainRocker.Source = art[chainOn ? "rocker_on" : "rocker"]; shownChainOn = chainOn; if (!chainOn) chainRing.Opacity = 0; }
        if (chainOn) chainRing.Opacity = pulse;
        bool rec = recorder.IsRecording;
        if (rec != shownRec) { recRocker.Source = art[rec ? "rocker_on" : "rocker"]; shownRec = rec; if (!rec) { recLamp.Fill = RecOff; recTime.Text = ""; shownRecSec = -1; } }
        if (rec)
        {
            recLamp.Fill = (Environment.TickCount64 / 500) % 2 == 0 ? RecOn : RecOff;
            int sec = (int)recorder.Seconds;
            if (sec != shownRecSec) { recTime.Text = $"{sec / 60}:{sec % 60:00}"; shownRecSec = sec; }
        }

        int v = engine.Synth.VoiceIndex;
        if (v != lastVoice)
        {
            voiceName.Text = Synth.Voices[v].Name;
            voiceSub.Text = $"Sound {v + 1} of {Synth.Voices.Length}";
            lastVoice = v;
        }

        // beats per loop depend on the rhythm (8 for 2 bars) -> 4 lamps (beat mod 4)
        int beats = Math.Max(1, engine.CurrentBeats);
        int beat = c >= 0 ? Math.Clamp((int)(engine.BarPosition * beats), 0, beats - 1) : -1;
        int lamp = beat >= 0 ? beat % (beats == 3 ? 3 : 4) : -1; // waltz (3 beats) cycles 3 lamps
        if (lamp != lastLamp)
        {
            for (int i = 0; i < 4; i++) lamps[i].Fill = i == lamp ? LampOn : LampOff;
            lastLamp = lamp;
        }

        if (engine.Styles.Count > 0)
        {
            var sl = engine.Styles;
            var sname = sl[Math.Clamp(engine.CurrentStyle, 0, sl.Count - 1)].Name;
            statusText.Text = c >= 0
                ? (engine.ChainPlaying ? $"Chain: chord {engine.ChainStep + 1} of {chain.Steps.Count}, " : "") + $"Playing {Chords.Plain(c)}" + (p >= 0 ? $"  →  {Chords.Plain(p)} on the next beat" : "") + $"   ·   {sname}"
                : $"Press a chord to start   ·   {sname}";
        }
        if (audio != null && audio.Notice.Length > 0 && (!audio.HasOutput || audio.NoticeAgeSeconds < (audio.NoticeIsProblem ? 12 : 5)))
            statusText.Text = "Sound: " + audio.Notice + "   (Settings ▸ Audio output)";

        UpdateEasy(c, p, pulse);
        if (!silent && ++midiPoll % 45 == 0) // about every 1.5 s: notice a MIDI keyboard being unplugged or plugged in
        {
            int now = MidiInput.DeviceCount();
            if (now < midiCount) MidiUnplugged(now);
            else if (now > midiCount) { midiText.Text = "MIDI: a new device was plugged in. Press Find MIDI devices to use it."; midiCount = now; }
        }

        foreach (var k in knobs)
        {
            float val = k.Get();
            if (Math.Abs(val - k.Shown) < 0.002f) continue;
            k.Shown = val;
            k.Rot.Angle = -135 + 270 * val;
            k.Label.Text = $"{k.Name} {Math.Round(val * 100)}";
        }

        suppress = true;
        int ci = engine.ChangeOnBeat ? 0 : 1;
        if (changeBox.SelectedIndex != ci) changeBox.SelectedIndex = ci;
        suppress = false;

        bool easyOn = input.Easy, anyLive = input.HeldCount > 0;
        foreach (var (n, img) in keyImgs)
        {
            // Easy Mode lights the keys being pressed (they sound other pitches); otherwise the sounding notes, as before
            bool a = easyOn ? input.PhysicalHeld(n) || (!anyLive && !LiveInput.IsBlack(n) && engine.Synth.Active[n]) : engine.Synth.Active[n];
            if (a == shownActive[n]) continue;
            shownActive[n] = a;
            bool w = whiteNotes.Contains(n);
            img.Source = art[w ? (a ? "white_on" : "white") : (a ? "black_on" : "black")];
        }
    }

    void OpenChain()
    {
        if (chainWin != null) { try { chainWin.Activate(); } catch { } return; }
        chainWin = new ChainWindow(engine, chain, art, OnKeyDown, OnKeyUp);
        chainWin.Closed += (_, _) => { chainWin = null; host.Focus(FocusState.Programmatic); };
        chainWin.Activate();
    }

    void ToggleRecording()
    {
        try
        {
            if (recorder.IsRecording) recorder.Stop();
            else recorder.Start();
        }
        catch (Exception ex) { Settings.Log("Record: " + ex.Message); statusText.Text = "Could not record: " + ex.Message; }
    }

    /// <summary>Snapshot helper: open the chain pop-up off-screen with a demo chain playing.</summary>
    public ChainWindow PreviewChain()
    {
        if (Environment.GetCommandLineArgs().Contains("--long-chain"))
            chain.Set(new[] { "C", "Am", "F", "G7", "C", "Em", "Am", "D", "G", "C", "F", "Dm", "G7", "C", "Am", "F" }.Select(n => new ChainStep(Chords.Parse(n), 1)).ToArray(), true);
        else if (chain.Steps.Count == 0)
            chain.Set(new[] { new ChainStep(Chords.Parse("C"), 4), new ChainStep(Chords.Parse("Am"), 2), new ChainStep(Chords.Parse("F"), 2), new ChainStep(Chords.Parse("G7"), 8) }, true);
        engine.PlayChain();
        chainWin = new ChainWindow(engine, chain, art, OnKeyDown, OnKeyUp);
        return chainWin;
    }

    async void ShowAbout()
    {
        var sp = new StackPanel { Spacing = 10, MaxWidth = 480 };
        sp.Children.Add(new TextBlock { Text = "Chord Organ 0.1 - vintage skin test", FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = "Press a chord button and the rhythm plays in that chord. Rhythms starting with V · are a generated vintage rhythm box (drums, bass and organ); click Tempo under the rhythm picker to change their speed. The others are recorded loops. Play a tune on the keys. Keys [ and ] step through the rhythms. The Voice picker chooses the melody sound: Vintage Organ, Flute, Soft Reed, Electric Piano, Pluck or Trumpet. Chain opens the Chord Chain (chords in a row, each for the beats you pick). Record (or Ctrl+R) saves what you play as a WAV in Documents\\Chord Organ Recordings.", FontSize = 14, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = "FREE — if you paid for this, you were scammed. Official download: https://jonjonz71.github.io/audio-plugins/", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Amber, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new HyperlinkButton { Content = "Open the official download page", NavigateUri = new Uri("https://jonjonz71.github.io/audio-plugins/") });
        sp.Children.Add(new TextBlock { Text = "Sound: " + AudioStatus, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = $"AI control (MCP): http://127.0.0.1:{McpPort}/mcp  (this computer only)", FontSize = 12, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = $"Rhythms: {engine.Styles.Count} found. Add your own in: {rhythms.UserDir}  (see README.txt there, then pick Rescan rhythms in the Rhythm menu).", FontSize = 12, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = $"Skin art: {art.Folder}" + (art.Missing.Count > 0 ? $"  (placeholders for: {string.Join(", ", art.Missing)})" : ""), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = "Uses NAudio (MIT license) and Windows App SDK.", FontSize = 12 });
        var d = new ContentDialog { Title = "About Chord Organ", Content = sp, CloseButtonText = "Close", XamlRoot = root.XamlRoot };
        try { await d.ShowAsync(); } catch { }
        host.Focus(FocusState.Programmatic);
    }

    void OnClosed(object sender, WindowEventArgs args)
    {
        timer.Stop();
        try { if (recorder.IsRecording) recorder.Stop(); } catch { }
        try { chainWin?.Close(); } catch { }
        if (!silent) SaveSettingsNow();
        try { mcp.Dispose(); } catch { }
        try { midi.Dispose(); } catch { }
        try { input.ReleaseAll(); } catch { }
        try { audioWin?.Close(); } catch { }
        try { sink?.Dispose(); } catch { }
    }

    void SaveSettingsNow()
    {
        {
            settings.Rhythm = engine.RhythmVolume; settings.Melody = engine.MelodyVolume; settings.Master = engine.MasterVolume;
            settings.Vintage = engine.Vintage; settings.Style = engine.CurrentStyle; if (engine.Styles.Count > 0) settings.StyleId = engine.Styles[Math.Clamp(engine.CurrentStyle, 0, engine.Styles.Count - 1)].Id; settings.Voice = engine.Synth.VoiceIndex;
            settings.Tempos = BoxPattern.SaveTempos();
            settings.ChangeOnBeat = engine.ChangeOnBeat;
            settings.EasyMode = input.Easy;
            settings.EasyChords = input.SaveBank();
            settings.Save();
        }
    }
}
