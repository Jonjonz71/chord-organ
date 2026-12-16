using System.Text.Json.Nodes;

namespace ChordOrgan.Core;

/// <summary>The AI-control (MCP) tools. Thread-safe: everything goes through the engine's command queue.</summary>
public sealed class OrganTools
{
    readonly OrganEngine e;
    readonly RhythmManager? rhythms;
    readonly ChainStore? chain;
    readonly RecorderControl? recorder;
    public Func<Dictionary<string, object?>>? Extra { get; set; }
    /// <summary>Tools handled by the window (Easy Mode, test hooks). Return null if the name is not one of them.</summary>
    public Func<string, JsonObject?, object?>? ExtraCall { get; set; }
    public event Action? Changed;

    /// <summary>The Chord Organ Songs folder (demo songs saved from play_performance).</summary>
    public SongStore Songs { get; }

    public OrganTools(OrganEngine engine, RhythmManager? manager = null, ChainStore? chain = null, RecorderControl? recorder = null, string? songsFolder = null)
    {
        e = engine; rhythms = manager; this.chain = chain; this.recorder = recorder;
        Songs = new SongStore(string.IsNullOrWhiteSpace(songsFolder) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Chord Organ Songs") : songsFolder, ValidateSpec);
        try { Songs.Refresh(); } catch (Exception ex) { Settings.Log("Songs: " + ex.Message); }
        // a rhythm rescan can add or remove the rhythms songs use: re-check the songs once the engine has the new list
        if (manager != null) manager.ListChanged += () => Task.Run(async () => { await Task.Delay(400); try { Songs.Refresh(true); } catch (Exception ex) { Settings.Log("Songs: " + ex.Message); } });
    }

    const string ToolsJson = """
    [
      {"name":"list_styles","description":"List all rhythms: number, id, name, BPM and kind. Recorded loops (built-in and the Chord Organ Rhythms folder) have a fixed tempo; generated vintage rhythm-box styles have names starting with \"V · \" (ids like box-Bossa) and an adjustable tempo (set_tempo). 'current' is the number of the selected one.","inputSchema":{"type":"object","properties":{}}},
      {"name":"set_style","description":"Choose the rhythm by name, id (folder name) or number (see list_styles). While playing, it switches on the next beat so it stays in time. A rhythm that has not been used yet is loaded first (takes a moment). Generated rhythm-box styles can be named like \"V Bossa\" or \"box-Samba\".","inputSchema":{"type":"object","properties":{"style":{"type":"string","description":"Name like \"Bouncy Strum\", id like \"Easy92\", or number like \"2\""}},"required":["style"]}},
      {"name":"set_tempo","description":"Set the tempo (50-200 BPM) of a generated V rhythm-box style. Applies to the current rhythm unless 'style' names another V style. Recorded loops keep their own tempo. The tempo is remembered.","inputSchema":{"type":"object","properties":{"bpm":{"type":"number"},"style":{"type":"string","description":"Optional: V style name, id or number"}},"required":["bpm"]}},
      {"name":"rescan_rhythms","description":"Re-read the rhythms folders so rhythms that were just added or removed show up (the Rhythm menu does the same).","inputSchema":{"type":"object","properties":{}}},
      {"name":"list_chords","description":"List the 21 chord buttons (C, G, D, A, E, F, Bb roots; major, minor and seventh).","inputSchema":{"type":"object","properties":{}}},
      {"name":"play_chord","description":"Press a chord button, e.g. \"C\", \"Am\", \"A minor\", \"G7\", \"Bb\". The groove loops in that chord. If already playing, the change happens on the next beat (unless change mode is right_away).","inputSchema":{"type":"object","properties":{"chord":{"type":"string"}},"required":["chord"]}},
      {"name":"stop","description":"Stop the backing groove, any performance and any melody notes (scheduled notes are cancelled).","inputSchema":{"type":"object","properties":{}}},
      {"name":"set_volumes","description":"Set levels from 0 to 100. Any of: rhythm (backing groove), melody (keys), master, vintage (old-tape wobble/hiss amount).","inputSchema":{"type":"object","properties":{"rhythm":{"type":"number"},"melody":{"type":"number"},"master":{"type":"number"},"vintage":{"type":"number"}}}},
      {"name":"set_feel","description":"Set how chord changes happen: change \"on_beat\" (waits for the next beat, stays in time) or \"right_away\" (quick crossfade). Optionally set vintage 0-100.","inputSchema":{"type":"object","properties":{"change":{"type":"string","enum":["on_beat","right_away"]},"vintage":{"type":"number"}}}},
      {"name":"set_voice","description":"Choose the melody sound by number (1-6) or name: 1 Vintage Organ, 2 Flute, 3 Soft Reed, 4 Electric Piano, 5 Pluck, 6 Trumpet. Short names like organ, reed, piano or brass work too.","inputSchema":{"type":"object","properties":{"voice":{"type":"string"}},"required":["voice"]}},
      {"name":"play_notes","description":"Play a tune on the melody voice. notes: list of note names like \"C4\", \"E4\", \"Bb4\" or MIDI numbers (60 = middle C); use \"rest\" or null for silence. durations: one number for all notes or a list, in seconds (or beats if unit is \"beats\", using the current style's tempo).","inputSchema":{"type":"object","properties":{"notes":{"type":"array","items":{}},"durations":{},"unit":{"type":"string","enum":["seconds","beats"]}},"required":["notes"]}},
      {"name":"play_performance","description":"Play a chord chain and a melody together, locked to one audio clock so they start on exactly the same frame and never drift. Use this (not play_chain + play_notes) for songs. Everything is checked first; if anything is invalid nothing changes. Optional style, tempo (V styles only, 50-200) and voice are applied first. From stop it starts at once; if a rhythm is already playing it starts on the next beat. Note times are in beats of the rhythm that actually plays; rests (note null or \"rest\") keep their time, so an opening rest is kept. The saved chord chain is not changed. If John likes how it sounds, offer to keep it as a demo song with save_song (from_last:true), and save only when he agrees. stop, stop_chain, a chord press or another play_performance cancel both parts. Tempo changes during a performance keep the melody on the beat grid. Limits: 256 chain steps, 1-64 whole beats per step, 512 notes, melody no longer than the chain.","inputSchema":{"type":"object","properties":{"style":{"type":"string","description":"Optional rhythm: name, id or number (see list_styles), e.g. \"V Beguine\""},"tempo":{"type":"number","description":"Optional BPM 50-200, only for generated V styles"},"voice":{"type":"string","description":"Optional melody sound: 1-6 or name (Vintage Organ, Flute, Soft Reed, Electric Piano, Pluck, Trumpet)"},"chain":{"type":"array","description":"Chord steps in order","items":{"type":"object","properties":{"chord":{"type":"string","description":"Chord like \"C\", \"Am\", \"G7\", \"Bb\""},"beats":{"type":"integer","minimum":1,"maximum":64}},"required":["chord","beats"]}},"notes":{"type":"array","description":"Melody in order. Each item: note (MIDI number 0-127, name like \"E4\" or \"Bb3\", or null / \"rest\" for silence), beats (length, > 0, fractions like 0.5 allowed) and optional vel (0-1, or 1-127; default 0.8)","items":{"type":"object","properties":{"note":{"type":["integer","string","null"]},"beats":{"type":"number","exclusiveMinimum":0,"maximum":64},"vel":{"type":"number"}},"required":["note","beats"]}},"loop":{"type":"boolean","description":"Repeat chain and melody together (default false)"}},"required":["chain","notes"]}},
      {"name":"save_song","description":"Save a performance as a demo song that John can pick and play himself in Chord Organ (Songs picker on the main window, or play_song). Call this ONLY when John asks for it or agrees (for example after he says he likes a performance). Either give name plus the same arguments as play_performance, or give {name, from_last:true} to save the last performance that was played. Checked like play_performance; nothing is written if anything is invalid. Refuses to replace an existing song unless overwrite:true (the old file is kept in the _deleted folder). Songs are saved as readable .json files in Documents\\Chord Organ Songs.","inputSchema":{"type":"object","properties":{"name":{"type":"string","description":"Song name, e.g. \"After Hours\" (max 80 characters)"},"description":{"type":"string","description":"Optional short description"},"author":{"type":"string","description":"Optional: who made or arranged it, e.g. \"ChatGPT\""},"from_last":{"type":"boolean","description":"Save the last performance that was played instead of giving chain and notes"},"overwrite":{"type":"boolean","description":"Replace an existing song with this name (default false)"},"style":{"type":"string","description":"Optional rhythm: name, id or number (see list_styles), e.g. \"V Beguine\""},"tempo":{"type":"number","description":"Optional BPM 50-200, only for generated V styles"},"voice":{"type":"string","description":"Optional melody sound: 1-6 or name"},"chain":{"type":"array","description":"Chord steps in order","items":{"type":"object","properties":{"chord":{"type":"string"},"beats":{"type":"integer","minimum":1,"maximum":64}},"required":["chord","beats"]}},"notes":{"type":"array","description":"Melody in order. Each item: note (MIDI 0-127, name like \"E4\", or null/\"rest\"), beats (> 0) and optional vel","items":{"type":"object","properties":{"note":{"type":["integer","string","null"]},"beats":{"type":"number","exclusiveMinimum":0,"maximum":64},"vel":{"type":"number"}},"required":["note","beats"]}},"loop":{"type":"boolean"}},"required":["name"]}},
      {"name":"list_songs","description":"List the saved demo songs: number, name, description, author, rhythm, tempo, voice, length. Also lists any song files that were skipped because they are not valid.","inputSchema":{"type":"object","properties":{}}},
      {"name":"play_song","description":"Play a saved demo song by name (or number from list_songs). Uses play_performance, so the chords and melody start together on the same audio frame. It applies the song's rhythm, tempo and voice.","inputSchema":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}},
      {"name":"delete_song","description":"Remove a saved song from the list. The file is moved to the _deleted subfolder of the songs folder, not erased. Only when John asks.","inputSchema":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}},
      {"name":"set_easy_mode","description":"Easy Mode for John's live playing: white keys play the scale of the chord that is sounding (major, natural minor or Mixolydian for 7th chords; C major when stopped) and black keys press chords (C#=C, D#=Dm, F#=F, G#=G7, A#=Am unless changed). Only affects live keys, mouse and MIDI, never play_notes, play_performance or songs. Give on (true/false); optionally keys to reassign black keys, e.g. {\"F#\":\"Bb\"}, or reset_keys:true. Returns the Easy Mode state.","inputSchema":{"type":"object","properties":{"on":{"type":"boolean"},"keys":{"type":"object","description":"Black key (C#, D#, F#, G#, A#) to chord"},"reset_keys":{"type":"boolean"}}}},
      {"name":"get_status","description":"What is playing right now: style, chord, levels, melody voice, tempo.","inputSchema":{"type":"object","properties":{}}},
      {"name":"set_chain","description":"Set the chord chain: a list of steps, each a chord and how many beats it plays (1, 2, 3, 4, 6 or 8). Replaces the current chain. Use play_chain to start it.","inputSchema":{"type":"object","properties":{"steps":{"type":"array","items":{"type":"object","properties":{"chord":{"type":"string","description":"Chord like \"C\", \"Am\", \"G7\", \"Bb\""},"beats":{"type":"integer","enum":[1,2,3,4,6,8]}},"required":["chord"]}},"loop":{"type":"boolean","description":"Repeat the chain when it reaches the end (default true)"}},"required":["steps"]}},
      {"name":"get_chain","description":"Show the chord chain, whether it is playing and which step is sounding.","inputSchema":{"type":"object","properties":{}}},
      {"name":"play_chain","description":"Play the chord chain from the first step. If a rhythm is already playing, the chain starts on the next beat. Chords change exactly on the beat.","inputSchema":{"type":"object","properties":{}}},
      {"name":"stop_chain","description":"Stop the chord chain and the rhythm.","inputSchema":{"type":"object","properties":{}}},
      {"name":"start_recording","description":"Start recording everything you hear (rhythm, melody, vintage effect) to a WAV file in Documents\\Chord Organ Recordings.","inputSchema":{"type":"object","properties":{}}},
      {"name":"stop_recording","description":"Stop recording. Returns the path of the WAV (and a .mid of the notes and chord changes).","inputSchema":{"type":"object","properties":{}}}
    ]
    """;

    public JsonArray ToolList() => (JsonArray)JsonNode.Parse(ToolsJson)!;

    static string? Str(JsonObject? a, string key) => a?[key] is JsonNode n ? (n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n.ToJsonString().Trim('"')) : null;
    static double? Num(JsonObject? a, string key)
    {
        if (a?[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
        return null;
    }
    static float Pct(double v) => (float)Math.Clamp(v / 100.0, 0, 1);

    int StyleIndex(string s)
    {
        var list = e.Styles;
        s = s.Trim();
        static string Norm(string x) => new string(x.Where(char.IsLetterOrDigit).ToArray());
        string ns = Norm(s);
        for (int i = 0; i < list.Count; i++) // exact id or name first (a rhythm may be called "92")
            if (list[i].Id.Equals(s, StringComparison.OrdinalIgnoreCase) || list[i].Name.Equals(s, StringComparison.OrdinalIgnoreCase)) return i;
        if (int.TryParse(s, out var n) && n >= 1 && n <= list.Count) return n - 1;
        for (int i = 0; i < list.Count; i++)
            if (ns.Length > 0 && (Norm(list[i].Name).Equals(ns, StringComparison.OrdinalIgnoreCase) || Norm(list[i].Id).Equals(ns, StringComparison.OrdinalIgnoreCase))) return i;
        for (int i = 0; i < list.Count; i++)
            if (ns.Length > 0 && (Norm(list[i].Name).Contains(ns, StringComparison.OrdinalIgnoreCase) || Norm(list[i].Id).Contains(ns, StringComparison.OrdinalIgnoreCase))) return i;
        throw new ArgumentException($"Unknown rhythm '{s}'. Use a number 1-{list.Count}, an id or a name from list_styles.");
    }

    public object Call(string name, JsonObject? a)
    {
        object result = name switch
        {
            "list_styles" => ListStyles(),
            "rescan_rhythms" => Rescan(),
            "set_style" => SetStyle(a),
            "set_tempo" => SetTempo(a),
            "list_chords" => new { chords = Enumerable.Range(0, Chords.Count).Select(i => new { number = i + 1, chord = Chords.Symbol(i), name = Chords.Plain(i) }) },
            "play_chord" => PlayChord(a),
            "stop" => DoStop(),
            "set_volumes" => SetVolumes(a),
            "set_feel" => SetFeel(a),
            "set_voice" => SetVoice(a),
            "play_notes" => PlayNotes(a),
            "play_performance" => PlayPerformance(a),
            "save_song" => SaveSong(a),
            "list_songs" => ListSongs(),
            "play_song" => PlaySongTool(a),
            "delete_song" => DeleteSong(a),
            "_recording_events" => RecordingEvents(a),
            "get_status" => Status(),
            "set_chain" => SetChain(a),
            "get_chain" => GetChain(),
            "play_chain" => PlayChain(),
            "stop_chain" => StopChain(),
            "start_recording" => StartRec(),
            "stop_recording" => StopRec(),
            _ => ExtraCall?.Invoke(name, a) ?? throw new ArgumentException($"Unknown tool '{name}'"),
        };
        if (name.StartsWith("set_") || name is "play_chord" or "stop" or "play_chain" or "play_performance" or "play_song" or "stop_chain" or "start_recording" or "stop_recording") Changed?.Invoke();
        return result;
    }

    object ListStyles()
    {
        var list = e.Styles;
        return new
        {
            styles = list.Select((s, i) => new { number = i + 1, id = s.Id, name = s.Name, bpm = Math.Round(s.Bpm, 1), beats = s.BeatsPerLoop, source = s.Source, kind = s.Generated ? "generated" : "recorded", tempo_adjustable = s.Generated }),
            current = list.Count > 0 ? Math.Clamp(e.CurrentStyle, 0, list.Count - 1) + 1 : 0,
            user_folder = rhythms?.UserDir,
        };
    }

    object Rescan()
    {
        if (rhythms == null) throw new ArgumentException("rescan is not available here");
        var summary = rhythms.Rescan();
        Songs.Refresh(true);
        return new { rescanned = true, summary, list = ListStyles(), songs = Songs.Songs.Count };
    }

    object SetStyle(JsonObject? a)
    {
        var s = Str(a, "style") ?? throw new ArgumentException("style is required");
        int i = StyleIndex(s);
        var list = e.Styles;
        string state;
        if (rhythms != null)
        {
            var res = rhythms.Select(i);
            if (res != "ok" && res != "loading") throw new ArgumentException($"Could not select '{list[i].Name}': {res}");
            state = res == "loading" ? "loading, then switches" + (e.IsPlaying && e.ChangeOnBeat ? " on the next beat" : "") : e.IsPlaying && e.ChangeOnBeat ? "switches on the next beat" : "selected";
        }
        else { e.SetStyle(i); state = e.IsPlaying && e.ChangeOnBeat ? "switches on the next beat" : "selected"; }
        return new { style = i + 1, id = list[i].Id, name = list[i].Name, bpm = Math.Round(list[i].Bpm, 1), note = state };
    }

    object SetTempo(JsonObject? a)
    {
        var bpm = Num(a, "bpm") ?? throw new ArgumentException("bpm is required (50-200)");
        if (rhythms == null) throw new ArgumentException("tempo is not available here");
        int idx = Str(a, "style") is string s && s.Trim().Length > 0 ? StyleIndex(s) : -1;
        int set = rhythms.SetTempo(bpm, idx);
        var list = e.Styles;
        int shown = idx >= 0 ? idx : Math.Clamp(e.CurrentStyle, 0, list.Count - 1);
        return new { style = list[shown].Name, bpm = set, note = bpm < BoxPattern.MinBpm || bpm > BoxPattern.MaxBpm ? "limited to 50-200 BPM" : "ok" };
    }

    object PlayChord(JsonObject? a)
    {
        var s = Str(a, "chord") ?? throw new ArgumentException("chord is required");
        int c = Chords.Parse(s);
        if (c < 0) throw new ArgumentException($"Unknown chord '{s}'. Available: " + string.Join(", ", Enumerable.Range(0, Chords.Count).Select(Chords.Symbol)));
        bool wasPlaying = e.IsPlaying;
        e.PlayChord(c);
        return new { chord = Chords.Symbol(c), name = Chords.Plain(c), note = !wasPlaying ? "started" : e.ChangeOnBeat ? "changes on the next beat" : "changed" };
    }

    object DoStop() { e.Stop(); e.AllNotesOff(); return new { stopped = true }; }

    object SetVolumes(JsonObject? a)
    {
        if (Num(a, "rhythm") is double r) e.RhythmVolume = Pct(r);
        if (Num(a, "melody") is double m) e.MelodyVolume = Pct(m);
        if (Num(a, "master") is double ms) e.MasterVolume = Pct(ms);
        if (Num(a, "vintage") is double v) e.Vintage = Pct(v);
        return Levels();
    }

    object SetFeel(JsonObject? a)
    {
        var c = Str(a, "change");
        if (c != null)
        {
            if (c.Contains("beat", StringComparison.OrdinalIgnoreCase)) e.ChangeOnBeat = true;
            else if (c.Contains("right", StringComparison.OrdinalIgnoreCase) || c.Contains("now", StringComparison.OrdinalIgnoreCase)) e.ChangeOnBeat = false;
            else throw new ArgumentException("change must be on_beat or right_away");
        }
        if (Num(a, "vintage") is double v) e.Vintage = Pct(v);
        return new { change = e.ChangeOnBeat ? "on_beat" : "right_away", vintage = Math.Round(e.Vintage * 100) };
    }

    object SetVoice(JsonObject? a)
    {
        var s = Str(a, "voice") ?? throw new ArgumentException("voice is required");
        int idx = -1;
        if (int.TryParse(s, out var n) && n >= 1 && n <= Synth.Voices.Length) idx = n - 1;
        else idx = Synth.FindVoice(s);
        if (idx < 0) throw new ArgumentException("Unknown voice. Use: " + string.Join(", ", Synth.Voices.Select(v => v.Name)));
        e.Synth.VoiceIndex = idx;
        return new { voice = Synth.Voices[idx].Name };
    }

    object PlayNotes(JsonObject? a)
    {
        if (a?["notes"] is not JsonArray arr || arr.Count == 0) throw new ArgumentException("notes must be a non-empty list");
        if (arr.Count > 512) throw new ArgumentException("at most 512 notes");
        var notes = new List<int?>();
        foreach (var item in arr)
        {
            if (item is null) { notes.Add(null); continue; }
            if (item is JsonValue v && v.TryGetValue<double>(out var d)) { notes.Add(Math.Clamp((int)Math.Round(d), 0, 127)); continue; }
            notes.Add(Chords.ParseNote(item is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : item.ToJsonString()));
        }
        var durs = new List<double>();
        var dn = a["durations"];
        if (dn is JsonArray da) foreach (var x in da) durs.Add(x is JsonValue xv && xv.TryGetValue<double>(out var dd) ? dd : 0.5);
        else if (dn is JsonValue one && one.TryGetValue<double>(out var od)) durs.Add(od);
        if (durs.Count == 0) durs.Add(0.5);
        bool beats = string.Equals(Str(a, "unit"), "beats", StringComparison.OrdinalIgnoreCase);
        if (beats && e.Styles.Count > 0)
        {
            double secPerBeat = 60.0 / e.Styles[Math.Clamp(e.CurrentStyle, 0, e.Styles.Count - 1)].Bpm;
            for (int i = 0; i < durs.Count; i++) durs[i] *= secPerBeat;
        }
        double total = e.PlayNotes(notes, durs);
        return new { scheduled = notes.Count(n => n != null), total_seconds = Math.Round(total, 2), notes = notes.Select(n => n is int x ? Chords.NoteName(x) : "rest") };
    }

    sealed record Perf(int StyleIdx, int Target, double? Tempo, int Voice, List<(int chord, int beats)> Steps, List<OrganEngine.PerfNote> Notes, bool Loop, int Sounding, int ChainBeats, double MelodyBeats, JsonObject Canon);
    volatile JsonObject? lastPerf;

    /// <summary>Checks a play_performance spec completely (no side effects) and returns the parsed plan plus its canonical, self-contained JSON.</summary>
    Perf ParsePerf(JsonObject? a)
    {
        // ---- validate everything first; nothing changes if anything is wrong ----
        if (a == null) throw new ArgumentException("chain and notes are required");
        var list = e.Styles;
        if (list.Count == 0) throw new InvalidOperationException("No rhythms available.");
        int styleIdx = Str(a, "style") is string ss && ss.Trim().Length > 0 ? StyleIndex(ss) : -1;
        int target = styleIdx >= 0 ? styleIdx : e.PendingStyle >= 0 ? e.PendingStyle : Math.Clamp(e.CurrentStyle, 0, list.Count - 1);
        double? tempo = null;
        if (a["tempo"] is JsonNode)
        {
            tempo = Num(a, "tempo") ?? throw new ArgumentException("tempo must be a number (50-200)");
            if (!list[target].Generated || list[target].Pattern is not BoxPattern) throw new ArgumentException($"'{list[target].Name}' is a recorded loop; its tempo is fixed. tempo works only with the generated V styles.");
            if (tempo < BoxPattern.MinBpm || tempo > BoxPattern.MaxBpm) throw new ArgumentException($"tempo must be {BoxPattern.MinBpm}-{BoxPattern.MaxBpm} BPM");
            if (rhythms == null) throw new ArgumentException("tempo is not available here");
        }
        int voice = -1;
        if (Str(a, "voice") is string vs && vs.Trim().Length > 0)
        {
            if (int.TryParse(vs, out var vn)) voice = vn >= 1 && vn <= Synth.Voices.Length ? vn - 1 : -1;
            else voice = Synth.FindVoice(vs);
            if (voice < 0) throw new ArgumentException("Unknown voice. Use 1-6 or: " + string.Join(", ", Synth.Voices.Select(v => v.Name)));
        }
        if (a["chain"] is not JsonArray carr || carr.Count == 0) throw new ArgumentException("chain must be a non-empty list like [{\"chord\":\"C\",\"beats\":4}]");
        if (carr.Count > 256) throw new ArgumentException("chain: at most 256 steps");
        var steps = new List<(int chord, int beats)>();
        for (int i = 0; i < carr.Count; i++)
        {
            if (carr[i] is not JsonObject so) throw new ArgumentException($"chain[{i}] must be an object like {{\"chord\":\"C\",\"beats\":4}}");
            var cs = Str(so, "chord");
            int c = Chords.Parse(cs);
            if (c < 0) throw new ArgumentException($"chain[{i}]: unknown chord '{cs}'. Available: " + string.Join(", ", Enumerable.Range(0, Chords.Count).Select(Chords.Symbol)));
            var b = Num(so, "beats") ?? throw new ArgumentException($"chain[{i}]: beats is required (1-64)");
            if (b != Math.Floor(b) || b < 1 || b > 64) throw new ArgumentException($"chain[{i}]: beats must be a whole number 1-64");
            steps.Add((c, (int)b));
        }
        if (a["notes"] is not JsonArray narr || narr.Count == 0) throw new ArgumentException("notes must be a non-empty list like [{\"note\":\"E4\",\"beats\":1}]");
        if (narr.Count > 512) throw new ArgumentException("notes: at most 512 items (rests included)");
        var notes = new List<OrganEngine.PerfNote>();
        double beat = 0; int sounding = 0;
        var canonNotes = new JsonArray();
        for (int i = 0; i < narr.Count; i++)
        {
            if (narr[i] is not JsonObject no) throw new ArgumentException($"notes[{i}] must be an object like {{\"note\":\"E4\",\"beats\":1}}");
            var len = Num(no, "beats") ?? throw new ArgumentException($"notes[{i}]: beats is required");
            if (!(len > 0) || len > 64 || double.IsNaN(len)) throw new ArgumentException($"notes[{i}]: beats must be more than 0 and at most 64");
            int? note;
            var nn = no["note"];
            if (nn is null) note = null;
            else if (nn is JsonValue nv && nv.TryGetValue<double>(out var nd))
            {
                if (nd != Math.Floor(nd) || nd < 0 || nd > 127) throw new ArgumentException($"notes[{i}]: note number must be a whole number 0-127");
                note = (int)nd;
            }
            else if (nn is JsonValue sv && sv.TryGetValue<string>(out var s))
            {
                if (int.TryParse(s.Trim(), out var si) && (si < 0 || si > 127)) throw new ArgumentException($"notes[{i}]: note number must be 0-127");
                try { note = Chords.ParseNote(s); } catch (ArgumentException) { throw new ArgumentException($"notes[{i}]: unknown note '{s}'. Use a name like E4, Bb3, F#5, a number 0-127, or null for a rest."); }
            }
            else throw new ArgumentException($"notes[{i}]: note must be a number, a name like \"E4\", or null for a rest");
            float vel = 0.8f; bool hasVel = false;
            if (no["vel"] is JsonNode)
            {
                hasVel = true;
                var vv = Num(no, "vel") ?? throw new ArgumentException($"notes[{i}]: vel must be a number");
                if (vv <= 0 || vv > 127) throw new ArgumentException($"notes[{i}]: vel must be 0-1 or 1-127");
                vel = (float)(vv > 1 ? vv / 127.0 : vv);
            }
            if (note is int n) { notes.Add(new OrganEngine.PerfNote(beat, len, n, vel)); sounding++; }
            var cn = new JsonObject { ["note"] = note is int noteNum ? JsonValue.Create(Chords.NoteName(noteNum)) : null, ["beats"] = len };
            if (hasVel) cn["vel"] = Math.Round(vel, 3);
            canonNotes.Add(cn);
            beat += len;
        }
        int chainBeats = steps.Sum(s => s.beats);
        if (beat > chainBeats + 1e-9) throw new ArgumentException($"The melody is {beat:0.###} beats long but the chain is only {chainBeats} beats. Make the chain at least as long as the melody.");
        if (sounding == 0) throw new ArgumentException("notes has no sounding notes (only rests)");
        bool loop = a["loop"] is JsonValue lv && lv.TryGetValue<bool>(out var l) && l;

        // canonical, self-contained spec (what a saved song holds): style, tempo, voice resolved to what would play now
        var canon = new JsonObject { ["style"] = list[target].Id };
        if (list[target].Generated) canon["tempo"] = tempo ?? Math.Round(list[target].Bpm);
        canon["voice"] = Synth.Voices[voice >= 0 ? voice : e.Synth.VoiceIndex].Name;
        canon["loop"] = loop;
        var canonChain = new JsonArray();
        foreach (var s in steps) canonChain.Add(new JsonObject { ["chord"] = Chords.Symbol(s.chord), ["beats"] = (double)s.beats });
        canon["chain"] = canonChain; canon["notes"] = canonNotes;
        return new Perf(styleIdx, target, tempo, voice, steps, notes, loop, sounding, chainBeats, beat, canon);
    }

    object PlayPerformance(JsonObject? a) => RunPerf(ParsePerf(a), null);

    string? ValidateSpec(JsonObject o) { try { ParsePerf(o); return null; } catch (Exception ex) { return ex.Message; } }

    object RunPerf(Perf p, string? songName)
    {
        var (styleIdx, target, tempo, voice, steps, notes, loop, sounding, chainBeats, beat, canon) = p;
        var list = e.Styles;
        // ---- apply style, tempo, voice (in this order), then the performance ----
        if (styleIdx >= 0)
        {
            if (!list[styleIdx].Loaded && !list[styleIdx].EnsureLoaded()) throw new InvalidOperationException($"Rhythm '{list[styleIdx].Name}' could not be loaded.");
            if (rhythms != null) { var res = rhythms.Select(styleIdx); if (res != "ok") throw new InvalidOperationException($"Could not select '{list[styleIdx].Name}': {res}"); }
            else e.SetStyle(styleIdx);
        }
        else if (!list[target].Loaded && !list[target].EnsureLoaded()) throw new InvalidOperationException($"Rhythm '{list[target].Name}' could not be loaded.");
        int? setBpm = null;
        if (tempo is double t) setBpm = rhythms!.SetTempo(t, target); // renders now; the swap is queued before the performance, so the notes use the new tempo
        if (voice >= 0) e.Synth.VoiceIndex = voice;
        bool wasPlaying = e.IsPlaying;
        lastPerf = (JsonObject)canon.DeepClone();
        int serial = e.PerformanceSerial;
        e.PlayPerformance(steps, notes, loop);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (e.PerformanceSerial == serial && sw.ElapsedMilliseconds < 1500) Thread.Sleep(5);
        var now = e.Styles;
        int playing = Math.Clamp(e.CurrentStyle, 0, now.Count - 1);
        var ps = now[target < now.Count ? target : playing];
        return new
        {
            started = e.PerformancePlaying,
            note = !e.PerformancePlaying ? "did not start" : e.PerformanceWaiting ? "starts on the next beat" : "started",
            style = ps.Name,
            bpm = Math.Round(ps.Bpm, 2),
            tempo_set = setBpm,
            voice = Synth.Voices[e.Synth.VoiceIndex].Name,
            beat_frames = Math.Round(ps.BeatFrames, 4),
            chain_steps = steps.Count,
            chain_beats = chainBeats,
            melody_beats = Math.Round(beat, 4),
            sounding_notes = sounding,
            seconds = Math.Round(chainBeats * ps.BeatFrames / e.SampleRate, 3),
            loop,
            was_playing = wasPlaying,
            song = songName,
        };
    }

    /// <summary>Test helper (not listed): the frame-exact events of the last finished recording.</summary>
    object RecordingEvents(JsonObject? a)
    {
        var ev = recorder?.LastEvents ?? Array.Empty<(long frame, byte kind, int a, int b)>();
        return new { count = ev.Length, events = ev.Select(x => new long[] { x.frame, x.kind, x.a, x.b }) };
    }

    // ---------------- demo songs ----------------
    /// <summary>Plays a saved song through the play_performance path (blocks briefly; call off the UI thread).</summary>
    public object PlaySong(Song s) => RunPerf(ParsePerf(s.Spec), s.Name);

    object PlaySongTool(JsonObject? a)
    {
        var key = Str(a, "name") ?? throw new ArgumentException("name is required");
        Songs.Refresh();
        var s = Songs.Find(key) ?? throw new ArgumentException($"No song called '{key}'. Songs: " + (Songs.Songs.Count == 0 ? "(none saved yet)" : string.Join(", ", Songs.Songs.Select(x => x.Name))));
        return PlaySong(s);
    }

    object SaveSong(JsonObject? a)
    {
        var name = Str(a, "name")?.Trim();
        if (string.IsNullOrEmpty(name)) throw new ArgumentException("name is required");
        if (name.Length > 80) throw new ArgumentException("name: at most 80 characters");
        bool overwrite = a?["overwrite"] is JsonValue ov && ov.TryGetValue<bool>(out var o1) && o1;
        bool fromLast = a?["from_last"] is JsonValue fv && fv.TryGetValue<bool>(out var f1) && f1;
        JsonObject canon;
        if (fromLast)
        {
            var last = lastPerf ?? throw new InvalidOperationException("No performance has been played yet, so there is nothing to save. Play one with play_performance first, or give chain and notes.");
            canon = (JsonObject)last.DeepClone();
            ParsePerf(canon); // still valid with the current rhythm list
        }
        else
        {
            if (a == null) throw new ArgumentException("give chain and notes, or from_last:true");
            canon = ParsePerf(a).Canon;
        }
        canon["name"] = name;
        canon["created"] = DateTime.Now.ToString("yyyy-MM-dd");
        if (Str(a, "description") is string d && d.Trim().Length > 0) canon["description"] = d.Trim();
        if (Str(a, "author") is string au && au.Trim().Length > 0) canon["author"] = au.Trim();
        Songs.Refresh();
        var path = Songs.Save(canon, overwrite, out var replaced);
        var s = Songs.Find(name);
        return new { saved = true, name, file = path, replaced, folder = Songs.Folder, notes = s?.NoteCount, chain_beats = s?.ChainBeats, style = s?.Style, tempo = s?.Tempo, voice = s?.Voice, hint = "Play it with play_song, or pick it in the Songs box on the main window." };
    }

    object ListSongs()
    {
        Songs.Refresh();
        var styles = e.Styles;
        var list = Songs.Songs;
        return new
        {
            folder = Songs.Folder,
            songs = list.Select((s, i) =>
            {
                double? secs = null;
                int si = -1; for (int k = 0; k < styles.Count; k++) if (styles[k].Id.Equals(s.Style, StringComparison.OrdinalIgnoreCase)) { si = k; break; }
                if (si >= 0) { double bpm = s.Tempo ?? styles[si].Bpm; secs = Math.Round(s.ChainBeats * 60.0 / bpm, 1); }
                return new { number = i + 1, name = s.Name, description = s.Description, author = s.Author, style = s.Style, tempo = s.Tempo, voice = s.Voice, loop = s.Loop, chain_beats = s.ChainBeats, notes = s.NoteCount, seconds = secs, file = Path.GetFileName(s.File) };
            }),
            skipped = Songs.Skipped.Select(x => new { file = x.file, reason = x.reason }),
        };
    }

    object DeleteSong(JsonObject? a)
    {
        var key = Str(a, "name") ?? throw new ArgumentException("name is required");
        Songs.Refresh();
        var s = Songs.Find(key) ?? throw new ArgumentException($"No song called '{key}'.");
        var dst = Songs.Delete(s);
        return new { removed = s.Name, moved_to = dst };
    }

    ChainStore Chain => chain ?? throw new InvalidOperationException("Chord chain is not available in this build.");
    RecorderControl Rec => recorder ?? throw new InvalidOperationException("Recorder is not available in this build.");

    object SetChain(JsonObject? a)
    {
        if (a?["steps"] is not JsonArray arr) throw new ArgumentException("steps must be a list like [{\"chord\":\"C\",\"beats\":4}]");
        var steps = new List<ChainStep>();
        foreach (var n in arr)
        {
            string? cs; int beats = 4;
            if (n is JsonObject so)
            {
                cs = Str(so, "chord");
                if (Num(so, "beats") is double b) { if (b != Math.Floor(b)) throw new ArgumentException("beats must be a whole number: 1, 2, 3, 4, 6 or 8"); beats = (int)b; }
            }
            else cs = n?.ToString();
            int c = Chords.Parse(cs);
            if (c < 0) throw new ArgumentException($"Unknown chord '{cs}'. Available: " + string.Join(", ", Enumerable.Range(0, Chords.Count).Select(Chords.Symbol)));
            steps.Add(new ChainStep(c, ChainStore.ValidBeats(beats)));
        }
        if (steps.Count > 256) throw new ArgumentException("At most 256 steps.");
        bool loop = a["loop"] is JsonValue lv && lv.TryGetValue<bool>(out var l) ? l : true;
        Chain.Set(steps, loop);
        return GetChain();
    }

    object GetChain()
    {
        var s = Chain.Steps;
        int bpl = e.CurrentBeats;
        return new
        {
            steps = s.Select((x, i) => new { step = i + 1, chord = Chords.Symbol(x.Chord), beats = x.Beats, length = ChainStore.LoopHint(x.Beats, bpl) }),
            loop = Chain.Loop,
            total_beats = s.Sum(x => x.Beats),
            beats_per_loop = bpl,
            playing = e.ChainPlaying,
            current_step = e.ChainStep >= 0 ? e.ChainStep + 1 : (int?)null,
        };
    }

    object PlayChain()
    {
        if (Chain.Steps.Count == 0) throw new InvalidOperationException("The chain is empty. Use set_chain first.");
        var list = e.Styles;
        if (list.Count == 0) throw new InvalidOperationException("No rhythms available.");
        var st = list[Math.Clamp(e.CurrentStyle, 0, list.Count - 1)];
        if (!st.Loaded) throw new InvalidOperationException($"Rhythm '{st.Name}' is still loading; try again in a moment.");
        bool was = e.IsPlaying;
        e.PlayChain();
        return new { started = true, note = was ? "starts on the next beat" : "started", steps = Chain.Steps.Count, loop = Chain.Loop };
    }

    object StopChain() { e.StopChain(true); return new { stopped = true }; }

    object StartRec()
    {
        bool already = Rec.IsRecording;
        var p = Rec.Start();
        return new { recording = true, path = p, note = already ? "was already recording" : "started" };
    }

    object StopRec()
    {
        if (!Rec.IsRecording) return new { recording = false, note = "was not recording", path = Rec.LastWav, midi = Rec.LastMidi };
        var (wav, mid, secs) = Rec.Stop();
        return new { recording = false, path = wav, midi = mid, seconds = Math.Round(secs, 2) };
    }

    object Levels() => new
    {
        rhythm = Math.Round(e.RhythmVolume * 100),
        melody = Math.Round(e.MelodyVolume * 100),
        master = Math.Round(e.MasterVolume * 100),
        vintage = Math.Round(e.Vintage * 100),
    };

    public object Status()
    {
        var list = e.Styles;
        int cs = list.Count > 0 ? Math.Clamp(e.CurrentStyle, 0, list.Count - 1) : 0;
        var st = list.Count > 0 ? list[cs] : null;
        int ps = e.PendingStyle;
        var d = new Dictionary<string, object?>
        {
            ["playing"] = e.IsPlaying,
            ["chord"] = e.CurrentChord >= 0 ? Chords.Symbol(e.CurrentChord) : null,
            ["chord_name"] = e.CurrentChord >= 0 ? Chords.Plain(e.CurrentChord) : null,
            ["next_chord"] = e.PendingChord >= 0 ? Chords.Symbol(e.PendingChord) : null,
            ["style"] = cs + 1,
            ["style_id"] = st?.Id,
            ["style_name"] = st?.Name,
            ["next_style"] = ps >= 0 && ps < list.Count ? list[ps].Name : null,
            ["rhythm_count"] = list.Count,
            ["bpm"] = st != null ? Math.Round(st.Bpm, 1) : null,
            ["style_kind"] = st == null ? null : st.Generated ? "generated" : "recorded",
            ["tempo_adjustable"] = st?.Generated ?? false,
            ["beat"] = e.IsPlaying ? (int)(e.BarPosition * e.CurrentBeats) + 1 : null,
            ["beats_per_loop"] = e.CurrentBeats,
            ["change"] = e.ChangeOnBeat ? "on_beat" : "right_away",
            ["voice"] = Synth.Voices[e.Synth.VoiceIndex].Name,
            ["voices"] = Synth.Voices.Select(v => v.Name).ToArray(),
            ["levels"] = Levels(),
            ["chain_playing"] = e.ChainPlaying,
            ["chain_step"] = e.ChainStep >= 0 ? e.ChainStep + 1 : null,
            ["song_count"] = Songs.Songs.Count,
            ["performance_playing"] = e.PerformancePlaying,
            ["performance_waiting_for_beat"] = e.PerformanceWaiting,
            ["scheduled_note_events"] = e.ScheduledEvents,
            ["sounding_notes"] = e.SoundingNotes,
            ["recording"] = recorder?.IsRecording ?? false,
        };
        if (Extra != null) foreach (var kv in Extra()) d[kv.Key] = kv.Value;
        return d;
    }
}
