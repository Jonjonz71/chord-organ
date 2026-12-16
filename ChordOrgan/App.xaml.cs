using Microsoft.UI.Xaml;
using ChordOrgan.Core;

namespace ChordOrgan;

public partial class App : Application
{
    MainWindow? window;
    static Microsoft.UI.Dispatching.DispatcherQueueTimer? snapTimer, killTimer; // kept alive on purpose (GC would stop them)

    public App()
    {
        Settings.AppFolder = "ChordOrganSkin"; // never touch the original app's settings
        SeedSettings();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Settings.Log("Crash: " + e.ExceptionObject);
        InitializeComponent();
        UnhandledException += (_, e) => { Settings.Log("UI error: " + e.Exception); e.Handled = true; };
    }

    /// <summary>First run only: start from a copy of the original app's settings (read-only use of the original).</summary>
    static void SeedSettings()
    {
        try
        {
            var dst = Path.Combine(Settings.Dir, "settings.json");
            var src = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChordOrgan", "settings.json");
            if (!File.Exists(dst) && File.Exists(src)) { Directory.CreateDirectory(Settings.Dir); File.Copy(src, dst); }
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var a = Environment.GetCommandLineArgs().Skip(1).ToArray();
        int rv = Array.IndexOf(a, "--render-voice");
        if (rv >= 0 && rv + 2 < a.Length)
        {
            // Test helper: render a melody sound to a WAV file (no window, no sound card), then quit.
            //   --render-voice <number|name> <out.wav>     or     --render-voice all <folder>
            int code = 0;
            try
            {
                if (a[rv + 1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    for (int i = 0; i < Synth.Voices.Length; i++)
                        VoiceAudition.Render(i, Path.Combine(a[rv + 2], $"{i + 1} {Synth.Voices[i].Name}.wav"));
                else
                {
                    int vi = VoiceAudition.FindVoice(a[rv + 1]);
                    if (vi < 0) { Settings.Log("render-voice: unknown voice " + a[rv + 1]); code = 3; }
                    else VoiceAudition.Render(vi, a[rv + 2]);
                }
                if (code == 0) Settings.Log("render-voice: wrote " + a[rv + 2]);
            }
            catch (Exception ex) { Settings.Log("render-voice: " + ex.Message); code = 2; }
            Environment.Exit(code);
            return;
        }
        int snap = Array.IndexOf(a, "--snapshot");
        if (snap >= 0 && snap + 1 < a.Length)
        {
            // Test helper: render the window off-screen to a PNG, then quit. Never takes focus.
            window = new MainWindow(a.Append("--silent").ToArray());
            var w = window;
            w.AppWindow.Move(new Windows.Graphics.PointInt32(-8000, -8000));
            w.AppWindow.Show(false);
            w.PressForPreview();
            var t = snapTimer = w.DispatcherQueue.CreateTimer();
            t.Interval = TimeSpan.FromSeconds(4);
            t.IsRepeating = false;
            t.Tick += async (_, _) =>
            {
                var kill = killTimer = w.DispatcherQueue.CreateTimer(); kill.Interval = TimeSpan.FromSeconds(10); kill.IsRepeating = false;
                kill.Tick += (_, _) => { Settings.Log("snapshot: timed out"); Environment.Exit(2); }; kill.Start();
                try { await w.SaveSnapshotAsync(a[snap + 1]); Settings.Log("snapshot: saved " + a[snap + 1]); } catch (Exception ex) { Settings.Log("snapshot: " + ex); }
                Environment.Exit(0);
            };
            t.Start();
            return;
        }
        int snapChain = Array.IndexOf(a, "--snapshot-chain");
        if (snapChain >= 0 && snapChain + 1 < a.Length)
        {
            // Test helper: main window + Chord Chain pop-up rendered off-screen (demo chain playing, silent), then quit.
            window = new MainWindow(a.Append("--silent").ToArray());
            var w = window;
            w.AppWindow.Move(new Windows.Graphics.PointInt32(-8000, -8000));
            w.AppWindow.Show(false);
            var cwin = w.PreviewChain();
            cwin.AppWindow.Move(new Windows.Graphics.PointInt32(-8000, -6000));
            cwin.AppWindow.Show(false);
            var t = snapTimer = w.DispatcherQueue.CreateTimer();
            t.Interval = TimeSpan.FromSeconds(4);
            t.IsRepeating = false;
            t.Tick += async (_, _) =>
            {
                var kill = killTimer = w.DispatcherQueue.CreateTimer(); kill.Interval = TimeSpan.FromSeconds(15); kill.IsRepeating = false;
                kill.Tick += (_, _) => { Settings.Log("snapshot-chain: timed out"); Environment.Exit(2); }; kill.Start();
                var path = a[snapChain + 1];
                try { await cwin.SaveSnapshotAsync(path); Settings.Log("snapshot-chain: saved " + path); } catch (Exception ex) { Settings.Log("snapshot-chain popup: " + ex); }
                try { var mp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "_main.png"); await w.SaveSnapshotAsync(mp); } catch (Exception ex) { Settings.Log("snapshot-chain main: " + ex); }
                Environment.Exit(0);
            };
            t.Start();
            return;
        }
        int snapAudio = Array.IndexOf(a, "--snapshot-audio");
        if (snapAudio >= 0 && snapAudio + 1 < a.Length)
        {
            // Test helper: Settings > Audio rendered off-screen, then quit. Pass --audio-test for real devices with silent output.
            window = new MainWindow(a);
            var w = window;
            w.AppWindow.Move(new Windows.Graphics.PointInt32(-8000, -8000));
            w.AppWindow.Show(false);
            var awin = w.PreviewAudio();
            awin.AppWindow.Move(new Windows.Graphics.PointInt32(-8000, -6000));
            awin.AppWindow.Show(false);
            var t = snapTimer = w.DispatcherQueue.CreateTimer();
            t.Interval = TimeSpan.FromSeconds(4);
            t.IsRepeating = false;
            t.Tick += async (_, _) =>
            {
                var kill = killTimer = w.DispatcherQueue.CreateTimer(); kill.Interval = TimeSpan.FromSeconds(15); kill.IsRepeating = false;
                kill.Tick += (_, _) => { Settings.Log("snapshot-audio: timed out"); Environment.Exit(2); }; kill.Start();
                try { await awin.SaveSnapshotAsync(a[snapAudio + 1]); Settings.Log("snapshot-audio: saved " + a[snapAudio + 1]); } catch (Exception ex) { Settings.Log("snapshot-audio: " + ex); }
                Environment.Exit(0);
            };
            t.Start();
            return;
        }
        window = new MainWindow(a);
        if (!a.Contains("--hidden")) window.Activate(); // --hidden: test mode, no window on screen
    }
}
