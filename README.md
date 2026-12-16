# Chord Organ (Vintage)

A free Windows app that works like an old-fashioned chord organ. Press one round button and a whole chord plays, with a backing rhythm that follows it. Then play a tune on the keys over the top. You don't need to know any music theory.

**Download the ready-to-run app:** https://jonjonz71.github.io/audio-plugins/#chord-organ

![Chord Organ](docs/screenshot.png)

## What it does

- **21 chord buttons.** Seven chords (C, G, D, A, E, F and B-flat), each in three flavours: major (happy), minor (sad) and seventh (bluesy). Press one and the rhythm plays in that chord.
- **Rhythms.** About 20 built-in rhythms such as Rock, Bossa, Samba, Waltz, Polka, Swing, Jazz, House, Boom Bap and Break Beat, plus six recorded loops made with Suno (Bouncy Strum, Easy 92, Bossa Nova, Circuit, Disco and Funk Rock). You can change the tempo of each one.
- **Melody keys.** Play a tune with the mouse, your computer keyboard or a MIDI keyboard. Six sounds, including organ, trumpet, flute and electric piano.
- **Easy Mode.** The white keys only play notes that fit the chord, so you can't hit a wrong note. The black keys change chords (right-click one to pick a different chord).
- **Chord Chain.** Line up chords in a row and the organ plays through them by itself.
- **Record.** Record what you play to a WAV file, plus a MIDI file of the notes and chord changes.
- **Demo songs.** Pick a song at the top of the window and press Play.
- **Your own rhythms.** Make new rhythms from your own music with the companion app [Sample Studio](https://github.com/Jonjonz71/sample-studio). They go in `Documents\Chord Organ Rhythms` and show up in the rhythm list.
- **Vintage controls.** Rhythm, Vintage and Melody knobs, octave buttons and a sound-output picker in Settings.
- **Optional AI control.** While the app is open it runs a small control server on this computer only (`http://127.0.0.1:8793/mcp`), so an AI assistant on the same PC can press chords and play songs. It never accepts connections from other computers.

## System requirements

- Windows 10 (version 1809 or newer) or Windows 11, 64-bit
- Speakers or headphones. A MIDI keyboard is optional.
- About 320 MB of disk space

## Install (ready-made build)

1. Download `ChordOrgan-Vintage-0.1.0-win-x64.zip` from https://jonjonz71.github.io/audio-plugins/
2. Unzip it anywhere, for example `Documents\Chord Organ`.
3. Run `ChordOrganSkin.exe`. Nothing else needs installing.
4. Optional: copy the files from the `DemoSongs` folder into `Documents\Chord Organ Songs` to get the demo songs.

Settings are saved in `%LOCALAPPDATA%\ChordOrganSkin`.

## Build from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows (x64). Visual Studio is optional.

```
git clone https://github.com/Jonjonz71/chord-organ.git
cd chord-organ
dotnet publish ChordOrgan\ChordOrgan.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o out
```

Then run `out\ChordOrganSkin.exe`.

## Project layout

- `ChordOrgan` – the Windows app (WinUI 3): window, keys, Chain window, Settings, skin loader.
- `ChordOrgan.Core` – sound engine, rhythms, chords, recording, MIDI input and the local AI control server.
- `ChordOrgan.Tool` – a small command-line helper used for testing.
- `Content\Styles` – the recorded rhythm loops (one WAV per chord, plus an optional rhythm.json with name and tempo).
- `ChordOrgan\Assets\Skin` – the Vintage artwork and plain placeholder art.
- `DemoSongs` – demo songs you can copy into `Documents\Chord Organ Songs`.

## License

Chord Organ is free software, released under the **GNU General Public License v3.0** (see [LICENSE](LICENSE)). You may use, share and change it, but copies and changed versions must stay free and open source under the same license.

The artwork, recorded rhythm loops and demo songs were made by or for John Jones (the loops with Suno on a Pro plan) and are released with the app under the same license.

Third-party libraries are listed in [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).

**Chord Organ is free.** If you paid for it, you were scammed. The official download is https://jonjonz71.github.io/audio-plugins/
