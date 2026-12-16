using NAudio.Midi;

namespace ChordOrgan.Core;

/// <summary>Opens every connected MIDI input and reports notes (channel 1-16).</summary>
public sealed class MidiInput : IDisposable
{
    readonly List<MidiIn> ins = new();
    public List<string> Names { get; } = new();
    public event Action<int, int, int>? NoteOn;   // channel, note, velocity
    public event Action<int, int>? NoteOff;       // channel, note

    /// <summary>How many MIDI inputs Windows reported when Open ran.</summary>
    public int DeviceCountAtOpen { get; private set; }
    public static int DeviceCount() { try { return MidiIn.NumberOfDevices; } catch { return 0; } }

    public void Open()
    {
        Close();
        int count;
        try { count = MidiIn.NumberOfDevices; } catch { count = 0; }
        DeviceCountAtOpen = count;
        for (int i = 0; i < count; i++)
        {
            string name;
            try { name = MidiIn.DeviceInfo(i).ProductName; } catch { name = $"MIDI input {i + 1}"; }
            try
            {
                var m = new MidiIn(i);
                m.MessageReceived += OnMessage;
                m.Start();
                ins.Add(m);
                Names.Add(name);
            }
            catch { Names.Add(name + " (busy in another app)"); }
        }
    }

    void OnMessage(object? sender, MidiInMessageEventArgs e)
    {
        if (e.MidiEvent is NoteEvent ne)
        {
            if (ne.CommandCode == MidiCommandCode.NoteOn && ne.Velocity > 0) NoteOn?.Invoke(ne.Channel, ne.NoteNumber, ne.Velocity);
            else if (ne.CommandCode == MidiCommandCode.NoteOff || ne.CommandCode == MidiCommandCode.NoteOn) NoteOff?.Invoke(ne.Channel, ne.NoteNumber);
        }
    }

    public void Close()
    {
        foreach (var m in ins) { try { m.Stop(); m.Dispose(); } catch { } }
        ins.Clear();
        Names.Clear();
    }

    public void Dispose() => Close();
}
