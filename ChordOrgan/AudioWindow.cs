using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ChordOrgan.Core;
using Path = System.IO.Path;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace ChordOrgan;

/// <summary>
/// Settings > Audio: pick where the sound goes (System default or one Windows playback device), see what is in use,
/// play a short quiet test tone, Apply. Drawn on a 820x600 design canvas in the walnut and brass look.
/// Device work runs on worker threads; this window only shows what AudioOutput reports.
/// </summary>
public sealed class AudioWindow : Window
{
    const double W = 820, H = 600;
    readonly AudioOutput? audio;
    readonly Action<string?> persist;
    readonly string fixedStatus;
    readonly UserControl host = new();
    readonly Grid root = new();
    readonly Canvas stage = new() { Width = W, Height = H };
    readonly StackPanel list = new() { Spacing = 6, Padding = new Thickness(8) };
    readonly TextBlock nowText = new(), modeText = new(), fmtText = new(), msgText = new();
    readonly DispatcherQueueTimer timer;
    Button testBtn = null!, applyBtn = null!;
    string? selected;                 // null = System default
    string listKey = "", shownSel = "~", shownActive = "~";
    List<AudioOutput.Device> devices = new();
    string? defaultId;
    bool busy;
    string localMsg = ""; bool localProblem; long localAt;

    static SolidColorBrush B(byte r, byte g, byte b, byte a = 255) => new(ColorHelper.FromArgb(a, r, g, b));
    static readonly SolidColorBrush Ink = B(0x3B, 0x24, 0x14), Cream = B(0xF1, 0xE6, 0xCC), Gold = B(0xFF, 0xC8, 0x57), Brass = B(0xC9, 0xA2, 0x5A),
        Walnut = B(0x4A, 0x30, 0x1C), Dim = B(0x7A, 0x5C, 0x40), Dark = B(0x2A, 0x1A, 0x0F), Row = B(0x3A, 0x25, 0x15), RowOn = B(0x6A, 0x45, 0x1A),
        LampOff = B(0x4A, 0x36, 0x24), LampOn = B(0xFF, 0xC2, 0x4A), Problem = B(0x9A, 0x2A, 0x14), Good = B(0x2F, 0x5A, 0x1E);

    public AudioWindow(AudioOutput? audio, Action<string?> persist, string fixedStatus)
    {
        this.audio = audio; this.persist = persist; this.fixedStatus = fixedStatus;
        selected = audio?.WantedId;
        Title = "Chord Organ - Audio";
        Build();
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += (_, _) => Refresh(false);
        timer.Start();
        Closed += (_, _) => timer.Stop();
        Refresh(true);
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            double scale = GetDpiForWindow(hwnd) / 96.0; if (scale <= 0) scale = 1;
            AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)(W * 0.95 * scale), (int)(H * 0.95 * scale)));
            var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "ChordOrgan.ico"); if (File.Exists(ico)) AppWindow.SetIcon(ico);
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

    T Place<T>(T el, double x, double y, double w, double h, int z = 2) where T : FrameworkElement
    {
        el.Width = w; el.Height = h; Canvas.SetLeft(el, x); Canvas.SetTop(el, y); Canvas.SetZIndex(el, z);
        stage.Children.Add(el); return el;
    }

    static TextBlock Text(string s, double size, Brush fg, bool bold = false, TextWrapping wrap = TextWrapping.NoWrap) => new()
    {
        Text = s, FontSize = size, Foreground = fg, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        FontFamily = new FontFamily("Georgia"), IsHitTestVisible = false, TextWrapping = wrap, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    Button Btn(string text, Action onClick, string tip)
    {
        var b = new Button
        {
            Content = text, FontSize = 17, Padding = new Thickness(10, 2, 10, 2), IsTabStop = false, CornerRadius = new CornerRadius(8),
            Foreground = Cream, Background = Walnut, BorderBrush = Brass, BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, FontFamily = new FontFamily("Georgia"),
        };
        b.Click += (_, _) => onClick();
        ToolTipService.SetToolTip(b, tip);
        return b;
    }

    void Build()
    {
        root.Background = B(0x0E, 0x0C, 0x0B);
        root.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = stage });
        host.Content = root;
        host.RequestedTheme = ElementTheme.Light;
        Content = host;

        var wood = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        wood.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0x6B, 0x41, 0x23), Offset = 0 });
        wood.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0x4A, 0x2C, 0x16), Offset = 0.5 });
        wood.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0x33, 0x1E, 0x0F), Offset = 1 });
        Place(new Rectangle { Fill = wood, RadiusX = 18, RadiusY = 18, IsHitTestVisible = false }, 0, 0, W, H, 0);
        var panelBrush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        panelBrush.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0xF4, 0xE9, 0xCF), Offset = 0 });
        panelBrush.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0xE6, 0xD5, 0xB0), Offset = 1 });
        Place(new Border { Background = panelBrush, BorderBrush = Brass, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(14), IsHitTestVisible = false }, 22, 22, W - 44, H - 44, 1);

        var title = Text("Audio Output", 30, Ink, true); title.TextAlignment = TextAlignment.Center;
        Place(title, 0, 34, W, 44);
        var sub = Text("Choose where Chord Organ's sound goes. It plays through Windows (shared mode).", 14, Dim); sub.TextAlignment = TextAlignment.Center;
        Place(sub, 0, 78, W, 22);

        Place(Text("Sound goes to", 15, Ink, true), 52, 108, 300, 22);
        Place(new Border { Background = Dark, BorderBrush = Brass, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10), IsHitTestVisible = false }, 48, 134, W - 96, 214, 1);
        var sv = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };
        Place(sv, 52, 138, W - 104, 206, 3);

        nowText.FontSize = 17; nowText.FontWeight = FontWeights.SemiBold; nowText.Foreground = Ink; nowText.FontFamily = new FontFamily("Georgia"); nowText.TextTrimming = TextTrimming.CharacterEllipsis;
        Place(nowText, 52, 360, W - 104, 26, 2);
        modeText.FontSize = 13; modeText.Foreground = Dim; modeText.FontFamily = new FontFamily("Georgia"); modeText.TextWrapping = TextWrapping.Wrap;
        Place(modeText, 52, 388, W - 104, 20, 2);
        fmtText.FontSize = 13; fmtText.Foreground = Dim; fmtText.FontFamily = new FontFamily("Georgia"); fmtText.TextWrapping = TextWrapping.Wrap;
        Place(fmtText, 52, 410, W - 104, 20, 2);
        msgText.FontSize = 14; msgText.Foreground = Good; msgText.FontFamily = new FontFamily("Georgia"); msgText.TextWrapping = TextWrapping.Wrap; msgText.FontWeight = FontWeights.SemiBold;
        Place(msgText, 52, 436, W - 104, 44, 2);

        testBtn = Place(Btn("♪  Test", DoTest, "Play a short, quiet tone on the selected output"), 52, 494, 150, 46);
        applyBtn = Place(Btn("Apply", DoApply, "Switch Chord Organ to the selected output (remembered once it works)"), 214, 494, 150, 46);
        Place(Btn("Refresh", () => Refresh(true), "Look for sound devices again"), 376, 494, 150, 46);
        Place(Btn("Close", Close, "Close this window"), W - 52 - 150, 494, 150, 46);
        var note = Text("ASIO drivers are not supported yet. Most audio interfaces also show up here as Windows devices.", 12, Dim);
        Place(note, 52, 548, W - 104, 18, 2);
    }

    Border RowFor(string? id, string name, string tag)
    {
        var lamp = new Ellipse { Width = 14, Height = 14, Fill = LampOff, Stroke = B(0x1A, 0x10, 0x08), StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center };
        var t = new TextBlock { Text = name, FontSize = 16, Foreground = Cream, FontFamily = new FontFamily("Georgia"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var tg = new TextBlock { Text = tag, FontSize = 12, Foreground = Gold, FontFamily = new FontFamily("Georgia"), VerticalAlignment = VerticalAlignment.Center };
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(lamp); Grid.SetColumn(t, 1); g.Children.Add(t); Grid.SetColumn(tg, 2); g.Children.Add(tg);
        var b = new Border { Child = g, Height = 40, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(8), Background = Row, BorderBrush = Walnut, BorderThickness = new Thickness(2), Tag = id ?? "" };
        b.PointerPressed += (_, e) => { selected = id; e.Handled = true; Refresh(false); };
        ToolTipService.SetToolTip(b, id == null ? "Follow whatever Windows uses as its default output" : name);
        return b;
    }

    void Refresh(bool relist)
    {
        if (audio == null)
        {
            nowText.Text = "Now playing through: " + fixedStatus;
            modeText.Text = "Test mode: no sound device is used.";
            fmtText.Text = ""; msgText.Text = ""; testBtn.IsEnabled = applyBtn.IsEnabled = false;
            if (list.Children.Count == 0) list.Children.Add(RowFor(null, "System default", ""));
            return;
        }
        if (relist || listKey == "" || ++tick % 4 == 0) Relist();
        string key = string.Join("|", devices.Select(d => d.Id + "=" + d.Name)) + "#" + defaultId;
        if (key != listKey && listKey != "")
        {
            listKey = key; shownSel = "~";
            list.Children.Clear();
            var defName = devices.FirstOrDefault(d => d.Id == defaultId)?.Name;
            list.Children.Add(RowFor(null, "System default", defName != null ? "now: " + defName : "no device"));
            foreach (var d in devices) list.Children.Add(RowFor(d.Id, d.Name, d.Id == defaultId ? "Windows default" : ""));
            if (devices.Count == 0) list.Children.Add(new TextBlock { Text = "No playback devices found. Plug in speakers or headphones.", FontSize = 15, Foreground = Gold, FontFamily = new FontFamily("Georgia"), Margin = new Thickness(12, 8, 0, 0) });
        }
        string sel = selected ?? "", act = audio.HasOutput ? audio.ActiveId : "";
        if (sel != shownSel || act != shownActive)
        {
            shownSel = sel; shownActive = act;
            foreach (var c in list.Children)
            {
                if (c is not Border b || b.Child is not Grid g) continue;
                string id = (string)b.Tag;
                bool on = id == sel, live = id.Length > 0 ? id == act : audio.WantedId == null && audio.HasOutput;
                b.Background = on ? RowOn : Row;
                b.BorderBrush = on ? Gold : Walnut;
                if (g.Children[0] is Ellipse l) l.Fill = live ? LampOn : LampOff;
            }
        }
        nowText.Text = audio.HasOutput ? "Now playing through: " + audio.ActiveName : "No sound output right now";
        modeText.Text = audio.WantedId == null
            ? "Mode: System default (follows Windows when you change your default output)."
            : audio.UsingFallback ? $"Mode: chosen device ({wantedName}), not connected, so the Windows default is used until it comes back."
            : "Mode: chosen device.";
        fmtText.Text = audio.HasOutput
            ? $"Device: {audio.DeviceRate:N0} Hz, {audio.DeviceChannels} channels  ·  Chord Organ: {audio.EngineRate:N0} Hz stereo  ·  buffer {audio.LatencyMs} ms"
            : $"Chord Organ: {audio.EngineRate:N0} Hz stereo  ·  buffer {audio.LatencyMs} ms";
        bool useLocal = localMsg.Length > 0 && (audio.Notice.Length == 0 || Environment.TickCount64 - localAt <= audio.NoticeAgeSeconds * 1000); // the newer message wins
        string m = useLocal ? localMsg : audio.Notice; bool prob = useLocal ? localProblem : audio.NoticeIsProblem;
        msgText.Text = m; msgText.Foreground = prob ? Problem : Good;
        testBtn.IsEnabled = applyBtn.IsEnabled = !busy;
    }

    int tick; bool relisting; string wantedName = "";
    async void Relist()
    {
        if (audio == null || relisting) return;
        relisting = true;
        try
        {
            var (devs, def, wn) = await Task.Run(() => (audio.ListDevices(), audio.DefaultId(), audio.WantedId != null ? audio.NameOf(audio.WantedId) : ""));
            devices = devs; defaultId = def; wantedName = wn;
        }
        catch (Exception ex) { Settings.Log("Audio list: " + ex.Message); }
        finally { relisting = false; }
        if (listKey == "") listKey = "-";
        Refresh(false);
    }

    void Say(string m, bool problem) { localMsg = m; localProblem = problem; localAt = Environment.TickCount64; }

    void DoTest()
    {
        if (audio == null || busy) return;
        busy = true; var id = selected; Say("Playing a short test tone…", false); Refresh(false);
        Task.Run(() => audio.Test(id)).ContinueWith(t => DispatcherQueue.TryEnqueue(() =>
        {
            busy = false; Say(t.IsFaulted ? "Test failed." : t.Result, t.IsFaulted || t.Result.StartsWith("Test failed") || t.Result.Contains("not connected") || t.Result.StartsWith("There is no")); Refresh(false);
        }));
    }

    void DoApply()
    {
        if (audio == null || busy) return;
        busy = true; var id = selected; Say("Switching…", false); Refresh(false);
        Task.Run(() => audio.Apply(id)).ContinueWith(t => DispatcherQueue.TryEnqueue(() =>
        {
            busy = false;
            if (!t.IsFaulted && t.Result.ok) { try { persist(id); } catch (Exception ex) { Settings.Log("Audio save: " + ex.Message); } Say(t.Result.message + " Saved.", false); }
            else Say(t.IsFaulted ? "Could not switch." : t.Result.message, true);
            Refresh(true);
        }));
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
    }
}

