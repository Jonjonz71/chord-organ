using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ChordOrgan.Core;
using Path = System.IO.Path;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace ChordOrgan;

/// <summary>
/// "Chord Chain" pop-up: pick chords, choose how many beats each plays, then play the chain.
/// Drawn in code on a 1000x640 design canvas (scales with the window). Timing is done by the engine, not this window.
/// </summary>
public sealed class ChainWindow : Window
{
    const double W = 1000, H = 640;
    readonly OrganEngine engine;
    readonly ChainStore store;
    readonly SkinImages art;
    readonly UserControl host = new();
    readonly Grid root = new();
    readonly Canvas stage = new() { Width = W, Height = H };
    readonly StackPanel cards = new() { Orientation = Orientation.Horizontal, Spacing = 12, Padding = new Thickness(6) };
    readonly ScrollViewer scroller = new();
    // always-visible scroll bar for long chains (drawn by hand so it matches the walnut and brass look)
    Border sbTrack = null!, sbThumb = null!; Button sbLeft = null!, sbRight = null!; TextBlock sbHint = null!;
    const double SbX = 90, SbW = 820, CardStep = 144, CardW = 132;
    double dragStartX, dragStartOff; bool dragging; int shownCount = -1;
    readonly TextBlock totals = new(), empty = new();
    Button loopBtn = null!;
    readonly ComboBox defBox = new();
    readonly Image[] chordImgs = new Image[Chords.Count];
    readonly List<Border> cardBorders = new();
    readonly DispatcherQueueTimer timer;
    readonly Action<object, KeyRoutedEventArgs> keyDown, keyUp;
    Button playBtn = null!;
    int shownStep = -2, shownChord = -2, shownBeats = -1; bool shownPlaying;
    bool suppress;

    static SolidColorBrush B(byte r, byte g, byte b, byte a = 255) => new(ColorHelper.FromArgb(a, r, g, b));
    static readonly SolidColorBrush Ink = B(0x3B, 0x24, 0x14), Cream = B(0xF1, 0xE6, 0xCC), CardCream = B(0xFA, 0xF1, 0xDC),
        Gold = B(0xFF, 0xC8, 0x57), Brass = B(0xC9, 0xA2, 0x5A), Walnut = B(0x4A, 0x30, 0x1C), Clear = new(Colors.Transparent),
        Dim = B(0x7A, 0x5C, 0x40), Dark = B(0x2A, 0x1A, 0x0F);

    public ChainWindow(OrganEngine engine, ChainStore store, SkinImages art, Action<object, KeyRoutedEventArgs> keyDown, Action<object, KeyRoutedEventArgs> keyUp)
    {
        this.engine = engine; this.store = store; this.art = art; this.keyDown = keyDown; this.keyUp = keyUp;
        Title = "Chord Chain";
        Build();
        store.Changed += OnStoreChanged;
        Rebuild();
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(50);
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        Closed += (_, _) => { timer.Stop(); store.Changed -= OnStoreChanged; };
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

    void OnStoreChanged() => DispatcherQueue.TryEnqueue(Rebuild);

    T Place<T>(T el, double x, double y, double w, double h, int z = 2) where T : FrameworkElement
    {
        el.Width = w; el.Height = h; Canvas.SetLeft(el, x); Canvas.SetTop(el, y); Canvas.SetZIndex(el, z);
        stage.Children.Add(el); return el;
    }

    TextBlock Text(string s, double size, Brush fg, bool bold = false, bool serif = true) => new()
    {
        Text = s, FontSize = size, Foreground = fg, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        FontFamily = new FontFamily(serif ? "Georgia" : "Segoe UI"), IsHitTestVisible = false, TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    Button Btn(string text, Action onClick, double size = 16, string? tip = null)
    {
        var b = new Button
        {
            Content = text, FontSize = size, Padding = new Thickness(10, 2, 10, 2), IsTabStop = false, AllowFocusOnInteraction = false,
            CornerRadius = new CornerRadius(8), Foreground = Cream, Background = Walnut, BorderBrush = Brass, BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            FontFamily = new FontFamily("Georgia"),
        };
        b.Click += (_, _) => { onClick(); host.Focus(FocusState.Programmatic); };
        if (tip != null) ToolTipService.SetToolTip(b, tip);
        return b;
    }

    static string BeatsText(int b) => b == 1 ? "1 beat" : $"{b} beats";

    void Build()
    {
        root.Background = B(0x0E, 0x0C, 0x0B);
        root.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = stage });
        host.Content = root;
        host.RequestedTheme = ElementTheme.Light; // dark text in the drop-down lists on the cream panel
        host.IsTabStop = true;
        host.Loaded += (_, _) => host.Focus(FocusState.Programmatic);
        host.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((s, e) => { if (!IsTyping(e)) keyDown(s, e); }), true);
        host.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((s, e) => { if (!IsTyping(e)) keyUp(s, e); }), true);
        Content = host;

        // walnut cabinet + cream panel
        var wood = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        wood.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0x6B, 0x41, 0x23), Offset = 0 });
        wood.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0x4A, 0x2C, 0x16), Offset = 0.5 });
        wood.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0x33, 0x1E, 0x0F), Offset = 1 });
        Place(new Rectangle { Fill = wood, RadiusX = 18, RadiusY = 18, IsHitTestVisible = false }, 0, 0, W, H, 0);
        var panelBrush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        panelBrush.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0xF4, 0xE9, 0xCF), Offset = 0 });
        panelBrush.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0xE6, 0xD5, 0xB0), Offset = 1 });
        Place(new Border { Background = panelBrush, BorderBrush = Brass, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(14), IsHitTestVisible = false }, 22, 22, W - 44, H - 44, 1);

        var title = Text("Chord Chain", 30, Ink, true); title.TextAlignment = TextAlignment.Center;
        Place(title, 0, 34, W, 44);
        var sub = Text("Click chords to add them in order. Pick how many beats each one plays, then press Play.", 14, Dim);
        sub.TextAlignment = TextAlignment.Center;
        Place(sub, 0, 78, W, 22);

        // 21 chord buttons: columns = C G D A E F B♭, rows = major / minor / seven
        Place(Text("Add a chord", 15, Ink, true), 60, 108, 200, 22);
        string[] rowNames = { "major", "minor", "seven" };
        for (int row = 0; row < 3; row++)
        {
            var rn = Text(rowNames[row], 12, Dim); rn.TextAlignment = TextAlignment.Right;
            Place(rn, 20, 150 + 72 * row - 9, 50, 18);
        }
        for (int i = 0; i < Chords.Count; i++)
        {
            int idx = i, col = i / 3, row = i % 3;
            double cx = 108 + 58 * col, cy = 150 + 72 * row;
            chordImgs[i] = Place(new Image { Source = art["chord"], Stretch = Stretch.Fill, IsHitTestVisible = false }, cx - 23, cy - 23, 46, 46, 2);
            var lbl = Text(Chords.Symbol(i).Replace("Bb", "B♭"), 13, Ink, true); lbl.TextAlignment = TextAlignment.Center;
            Place(lbl, cx - 28, cy + 21, 56, 20, 3);
            var hit = Place(new Ellipse { Fill = Clear }, cx - 24, cy - 24, 48, 48, 5);
            ToolTipService.SetToolTip(hit, $"Add {Chords.Plain(i)} to the end of the chain");
            hit.PointerPressed += (_, e) => { store.Add(idx); e.Handled = true; };
        }

        // controls (right side)
        double x0 = 540;
        Place(new Rectangle { Fill = Brass, Opacity = 0.6, IsHitTestVisible = false }, 510, 112, 2, 230, 1);
        playBtn = Place(Btn("▶  Play", () => Play(), 18, "Play the chain from the first chord"), x0, 112, 130, 46);
        Place(Btn("■  Stop", () => engine.StopChain(true), 18, "Stop the chain and the rhythm"), x0 + 140, 112, 130, 46);
        loopBtn = Place(Btn("Loop: on", () => store.SetLoop(!store.Loop), 18, "On: start again from the first chord at the end. Off: stop at the end."), x0 + 280, 112, 130, 46);

        Place(Text("New chords play for:", 15, Ink), x0, 178, 170, 24);
        foreach (var b in ChainStore.Lengths) defBox.Items.Add(BeatsText(b));
        defBox.SelectedIndex = Math.Max(0, Array.IndexOf(ChainStore.Lengths, store.DefaultBeats));
        defBox.SelectionChanged += (_, _) => { if (!suppress && defBox.SelectedIndex >= 0) store.SetDefaultBeats(ChainStore.Lengths[defBox.SelectedIndex]); };
        defBox.DropDownClosed += (_, _) => host.Focus(FocusState.Programmatic);
        defBox.HorizontalAlignment = HorizontalAlignment.Stretch;
        Place(defBox, x0 + 175, 172, 130, 36);

        Place(Btn("Clear", () => store.Clear(), 16, "Remove all chords from the chain"), x0, 226, 120, 40);
        Place(Btn("Save…", SaveDialog, 16, "Save this chain to a file"), x0 + 130, 226, 120, 40);
        var load = Place(Btn("Load…", () => { }, 16, "Load a saved chain"), x0 + 260, 226, 150, 40);
        load.Click += (_, _) => ShowLoadMenu(load);

        totals.FontSize = 14; totals.Foreground = Ink; totals.FontFamily = new FontFamily("Georgia"); totals.TextWrapping = TextWrapping.Wrap;
        totals.IsHitTestVisible = false;
        Place(totals, x0, 280, 420, 60);

        // the chain (cards)
        Place(Text("The chain", 15, Ink, true), 60, 350, 300, 22);
        Place(new Border { Background = Dark, BorderBrush = Brass, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10), IsHitTestVisible = false }, 48, 376, W - 96, 234, 1);
        scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden; scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        scroller.HorizontalScrollMode = ScrollMode.Enabled; scroller.VerticalScrollMode = ScrollMode.Disabled;
        scroller.IsTabStop = false;
        scroller.Content = cards;
        Place(scroller, 56, 380, W - 112, 198, 3);
        BuildScrollBar();
        empty.Text = "Empty — click the chord buttons above to add chords.";
        empty.FontSize = 17; empty.Foreground = Cream; empty.FontFamily = new FontFamily("Georgia"); empty.TextAlignment = TextAlignment.Center; empty.IsHitTestVisible = false;
        Place(empty, 48, 470, W - 96, 30, 4);
    }

    void BuildScrollBar()
    {
        sbHint = Text("", 13, Dim); sbHint.TextAlignment = TextAlignment.Right;
        Place(sbHint, 300, 352, W - 56 - 300, 20, 3);
        sbLeft = Place(Btn("◀", () => ScrollTo(scroller.HorizontalOffset - CardStep), 12, "Scroll the chain left"), 56, 582, 30, 20, 4);
        sbRight = Place(Btn("▶", () => ScrollTo(scroller.HorizontalOffset + CardStep), 12, "Scroll the chain right"), W - 56 - 30, 582, 30, 20, 4);
        sbLeft.Padding = new Thickness(0); sbRight.Padding = new Thickness(0);
        sbTrack = Place(new Border { Background = B(0x1A, 0x10, 0x08), BorderBrush = Brass, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(10) }, SbX, 582, SbW, 20, 3);
        ToolTipService.SetToolTip(sbTrack, "Click to jump along the chain, or drag the brass handle");
        var knob = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1) };
        knob.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0xFF, 0xD9, 0x7A), Offset = 0 });
        knob.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0xC9, 0xA2, 0x5A), Offset = 0.55 });
        knob.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(255, 0x8A, 0x65, 0x28), Offset = 1 });
        sbThumb = Place(new Border { Background = knob, BorderBrush = Walnut, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(8) }, SbX + 2, 584, SbW - 4, 16, 5);
        ToolTipService.SetToolTip(sbThumb, "Drag to scroll along the chain");

        sbTrack.PointerPressed += (_, e) =>
        {
            double max = scroller.ExtentWidth - scroller.ViewportWidth; if (max <= 1) return;
            double x = e.GetCurrentPoint(sbTrack).Position.X, tx = Canvas.GetLeft(sbThumb) - SbX;
            if (x < tx) ScrollTo(scroller.HorizontalOffset - scroller.ViewportWidth * 0.9);
            else if (x > tx + sbThumb.Width) ScrollTo(scroller.HorizontalOffset + scroller.ViewportWidth * 0.9);
            e.Handled = true;
        };
        sbThumb.PointerPressed += (_, e) =>
        {
            if (scroller.ExtentWidth - scroller.ViewportWidth <= 1) return;
            dragging = true; sbThumb.CapturePointer(e.Pointer);
            dragStartX = e.GetCurrentPoint(sbTrack).Position.X; dragStartOff = scroller.HorizontalOffset;
            e.Handled = true;
        };
        sbThumb.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            double max = scroller.ExtentWidth - scroller.ViewportWidth, room = SbW - 4 - sbThumb.Width;
            if (max <= 1 || room <= 1) return;
            ScrollTo(dragStartOff + (e.GetCurrentPoint(sbTrack).Position.X - dragStartX) * max / room);
            e.Handled = true;
        };
        void EndDrag(PointerRoutedEventArgs e) { if (!dragging) return; dragging = false; try { sbThumb.ReleasePointerCapture(e.Pointer); } catch { } host.Focus(FocusState.Programmatic); }
        sbThumb.PointerReleased += (_, e) => EndDrag(e);
        sbThumb.PointerCanceled += (_, e) => EndDrag(e);
        sbThumb.PointerCaptureLost += (_, _) => dragging = false;

        // mouse wheel (and sideways wheel / touchpad) scrolls the chain one chord per notch
        scroller.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            var pp = e.GetCurrentPoint(scroller).Properties; int d = pp.MouseWheelDelta; if (d == 0) return;
            double notches = d / 120.0;
            ScrollTo(scroller.HorizontalOffset + (pp.IsHorizontalMouseWheel ? notches : -notches) * CardStep);
            e.Handled = true;
        }), true);
        scroller.ViewChanged += (_, _) => UpdateScrollBar();
        scroller.SizeChanged += (_, _) => UpdateScrollBar();
        cards.SizeChanged += (_, _) => UpdateScrollBar();
    }

    void ScrollTo(double off)
    {
        off = Math.Clamp(off, 0, Math.Max(0, scroller.ScrollableWidth));
        scroller.ChangeView(off, null, null, true);
    }

    /// <summary>Scroll just enough to show a chord card (used to follow the playing chord).</summary>
    void EnsureVisible(int step)
    {
        double vw = scroller.ViewportWidth, off = scroller.HorizontalOffset; if (vw <= 0) return;
        double left = step * CardStep, right = left + CardW + 12;
        if (left < off) ScrollTo(left);
        else if (right > off + vw) ScrollTo(right - vw);
    }

    void UpdateScrollBar()
    {
        if (sbThumb == null) return;
        double vw = scroller.ViewportWidth, ew = scroller.ExtentWidth, max = Math.Max(0, ew - vw), off = scroller.HorizontalOffset;
        bool can = vw > 0 && max > 1;
        double room = SbW - 4, tw = can ? Math.Clamp(room * vw / ew, 48, room) : room;
        double tx = can ? (room - tw) * Math.Clamp(off / max, 0, 1) : 0;
        sbThumb.Width = tw; Canvas.SetLeft(sbThumb, SbX + 2 + tx);
        sbThumb.Opacity = can ? 1 : 0.35;
        sbLeft.IsEnabled = can && off > 0.5; sbRight.IsEnabled = can && off < max - 0.5;
        int n = store.Steps.Count;
        if (!can) sbHint.Text = n == 0 ? "" : n == 1 ? "1 chord" : $"All {n} chords are showing";
        else
        {
            int first = Math.Clamp((int)Math.Floor(off / CardStep) + 1, 1, n), last = Math.Clamp((int)Math.Ceiling((off + vw - 12) / CardStep), first, n);
            sbHint.Text = $"Showing chords {first}–{last} of {n}  ·  drag the bar, press ◀ ▶, or turn the mouse wheel";
        }
    }

    static bool IsTyping(KeyRoutedEventArgs e) => e.OriginalSource is TextBox or ComboBox or ComboBoxItem;

    void Play()
    {
        if (store.Steps.Count == 0) return;
        engine.PlayChain();
    }

    void Rebuild()
    {
        suppress = true;
        var steps = store.Steps;
        double keepOff = scroller.HorizontalOffset; bool grew = shownCount >= 0 && steps.Count > shownCount;
        int bpl = Math.Max(1, engine.CurrentBeats);
        shownBeats = bpl;
        cards.Children.Clear(); cardBorders.Clear();
        for (int i = 0; i < steps.Count; i++) cards.Children.Add(Card(i, steps[i], bpl, steps.Count));
        empty.Visibility = steps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        loopBtn.Content = store.Loop ? "↻ Loop: on" : "Loop: off";
        loopBtn.Background = store.Loop ? B(0x8A, 0x5A, 0x1E) : Walnut;
        int di = Array.IndexOf(ChainStore.Lengths, store.DefaultBeats);
        if (di >= 0 && defBox.SelectedIndex != di) defBox.SelectedIndex = di;
        UpdateTotals(steps, bpl);
        scroller.UpdateLayout();
        ScrollTo(grew ? scroller.ScrollableWidth : keepOff); // a newly added chord scrolls into view
        shownCount = steps.Count;
        UpdateScrollBar();
        shownStep = -2;
        suppress = false;
        Refresh();
    }

    void UpdateTotals(IReadOnlyList<ChainStep> steps, int bpl)
    {
        int total = steps.Sum(s => s.Beats);
        var list = engine.Styles;
        var st = list.Count > 0 ? list[Math.Clamp(engine.CurrentStyle, 0, list.Count - 1)] : null;
        string name = store.Name.Length > 0 ? $"“{store.Name}”: " : "";
        totals.Text = steps.Count == 0
            ? "No chords yet."
            : $"{name}{steps.Count} chord{(steps.Count == 1 ? "" : "s")}, {total} beats in all ({total / (double)bpl:0.##} rhythm loop{(total == bpl ? "" : "s")})."
              + (st != null ? $"\nRhythm: {st.Name}, {bpl} beats per loop, {st.Bpm:0} beats a minute." : "");
    }

    Border Card(int i, ChainStep s, int bpl, int count)
    {
        var sp = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch };
        var num = new TextBlock { Text = $"Chord {i + 1}", FontSize = 12, Foreground = Dim, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Georgia") };
        var name = new TextBlock { Text = Chords.Symbol(s.Chord).Replace("Bb", "B♭"), FontSize = 32, FontWeight = FontWeights.SemiBold, Foreground = Ink, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Georgia") };
        ToolTipService.SetToolTip(name, Chords.Plain(s.Chord));
        var beats = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 13, IsTabStop = false };
        foreach (var b in ChainStore.Lengths) beats.Items.Add(BeatsText(b));
        beats.SelectedIndex = Math.Max(0, Array.IndexOf(ChainStore.Lengths, s.Beats));
        int idx = i;
        beats.SelectionChanged += (_, _) => { if (!suppress && beats.SelectedIndex >= 0) store.SetBeats(idx, ChainStore.Lengths[beats.SelectedIndex]); };
        beats.DropDownClosed += (_, _) => host.Focus(FocusState.Programmatic);
        var hint = new TextBlock { Text = ChainStore.LoopHint(s.Beats, bpl), FontSize = 12, Foreground = Dim, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Georgia") };
        var row = new Grid { ColumnSpacing = 3 };
        for (int c = 0; c < 4; c++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Button Small(string t, string tip, Action a, int col, bool enabled = true)
        {
            var b = new Button { Content = t, FontSize = 13, Padding = new Thickness(0), Height = 28, HorizontalAlignment = HorizontalAlignment.Stretch, IsTabStop = false, AllowFocusOnInteraction = false, IsEnabled = enabled, Foreground = Cream, Background = Walnut, CornerRadius = new CornerRadius(5) };
            b.Click += (_, _) => { a(); host.Focus(FocusState.Programmatic); };
            ToolTipService.SetToolTip(b, tip);
            Grid.SetColumn(b, col); row.Children.Add(b);
            return b;
        }
        Small("◀", "Move left", () => store.Move(idx, -1), 0, i > 0);
        Small("▶", "Move right", () => store.Move(idx, 1), 1, i < count - 1);
        Small("⧉", "Copy this chord (adds the same chord after it)", () => store.Duplicate(idx), 2);
        Small("✕", "Remove", () => store.RemoveAt(idx), 3);
        sp.Children.Add(num); sp.Children.Add(name); sp.Children.Add(beats); sp.Children.Add(hint); sp.Children.Add(row);
        var card = new Border
        {
            Width = 132, Height = 186, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(10),
            Background = CardCream, BorderBrush = Brass, BorderThickness = new Thickness(2), Child = sp,
        };
        cardBorders.Add(card);
        return card;
    }

    void Refresh()
    {
        int step = engine.ChainStep;
        bool playing = engine.ChainPlaying;
        if (step != shownStep || playing != shownPlaying)
        {
            for (int i = 0; i < cardBorders.Count; i++)
            {
                bool on = playing && i == step;
                cardBorders[i].Background = on ? Gold : CardCream;
                cardBorders[i].BorderBrush = on ? B(0xB0, 0x40, 0x10) : Brass;
                cardBorders[i].BorderThickness = new Thickness(on ? 4 : 2);
            }
            if (playing && step >= 0 && step < cardBorders.Count)
                EnsureVisible(step);
            playBtn.Background = playing ? B(0x8A, 0x5A, 0x1E) : Walnut;
            shownStep = step; shownPlaying = playing;
        }
        int c = engine.CurrentChord;
        if (c != shownChord)
        {
            for (int i = 0; i < Chords.Count; i++) chordImgs[i].Source = art[i == c ? "chord_on" : "chord"];
            shownChord = c;
        }
        if (engine.CurrentBeats != shownBeats) Rebuild();
    }

    async void SaveDialog()
    {
        var box = new TextBox { Text = store.Name.Length > 0 ? store.Name : "My chain", PlaceholderText = "Name", Width = 320 };
        var sp = new StackPanel { Spacing = 8 };
        sp.Children.Add(new TextBlock { Text = "Name for this chain:", FontSize = 14 });
        sp.Children.Add(box);
        sp.Children.Add(new TextBlock { Text = "Saved in " + store.Folder, FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
        var d = new ContentDialog { Title = "Save chain", Content = sp, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, XamlRoot = root.XamlRoot };
        try
        {
            if (await d.ShowAsync() == ContentDialogResult.Primary && box.Text.Trim().Length > 0)
            {
                var path = store.SaveAs(box.Text);
                Settings.Log("Chain saved: " + path);
            }
        }
        catch (Exception ex) { Settings.Log("Chain save: " + ex.Message); }
        host.Focus(FocusState.Programmatic);
    }

    void ShowLoadMenu(FrameworkElement anchor)
    {
        var f = new MenuFlyout();
        var files = store.ListFiles();
        if (files.Count == 0) f.Items.Add(new MenuFlyoutItem { Text = "(no saved chains yet)", IsEnabled = false });
        foreach (var p in files.Take(40))
        {
            var it = new MenuFlyoutItem { Text = Path.GetFileNameWithoutExtension(p) };
            it.Click += (_, _) => { try { store.LoadFile(p); } catch (Exception ex) { Settings.Log("Chain load: " + ex.Message); } };
            f.Items.Add(it);
        }
        f.Items.Add(new MenuFlyoutSeparator());
        var open = new MenuFlyoutItem { Text = "Open chains folder" };
        open.Click += (_, _) => OpenFolder(store.Folder);
        f.Items.Add(open);
        f.Closed += (_, _) => host.Focus(FocusState.Programmatic);
        f.ShowAt(anchor);
    }

    public static void OpenFolder(string folder)
    {
        try { Directory.CreateDirectory(folder); Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true }); }
        catch (Exception ex) { Settings.Log("Open folder: " + ex.Message); }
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
