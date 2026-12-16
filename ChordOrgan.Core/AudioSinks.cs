using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ChordOrgan.Core;

public interface IAudioSink : IDisposable { string Status { get; } }

/// <summary>Live output: WASAPI shared mode, event driven, short buffer.</summary>
public sealed class WasapiSink : IAudioSink
{
    readonly WasapiOut player;
    readonly MMDevice device;
    public string Status { get; }

    public WasapiSink(ISampleProvider source, int latencyMs = 30)
    {
        using (var en = new MMDeviceEnumerator())
            device = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        player = new WasapiOut(device, AudioClientShareMode.Shared, true, latencyMs);
        player.Init(source);
        player.Play();
        Status = $"{device.FriendlyName} (Windows shared, {latencyMs} ms)";
    }

    public void Dispose()
    {
        try { player.Stop(); } catch { }
        try { player.Dispose(); } catch { }
        try { device.Dispose(); } catch { }
    }
}

/// <summary>Silent output for tests: pulls audio in real time and throws it away.</summary>
public sealed class NullSink : IAudioSink
{
    readonly Thread thread;
    volatile bool stop;
    public string Status => "silent test output (no sound)";

    public NullSink(ISampleProvider source)
    {
        thread = new Thread(() =>
        {
            int sr = source.WaveFormat.SampleRate, block = sr / 100;
            var buf = new float[block * source.WaveFormat.Channels];
            var sw = Stopwatch.StartNew();
            long done = 0;
            while (!stop)
            {
                long due = (long)(sw.Elapsed.TotalSeconds * sr);
                while (done < due) { source.Read(buf, 0, buf.Length); done += block; }
                Thread.Sleep(5);
            }
        }) { IsBackground = true, Name = "NullSink" };
        thread.Start();
    }

    public void Dispose() { stop = true; thread.Join(500); }
}
