# Bassment

System-wide EQ for macOS and Windows. No driver: on macOS it uses Core Audio process taps (macOS 14.2+);
on Windows it listens to a silent pass-through output (see [Windows](#windows)).

- 10-band graphic EQ with one-click presets (Super Bass, Soul, Dance, Club, Hip-Hop, Rock, Jazz, …).
- Dance uses broad filters for a shorter bass decay. Super Bass adds more punch around 88 Hz.
  On macOS, Super Bass also adapts to the bass level in the track. "Avoid clipping" disables this extra boost.
- Bass / Mid / Treble controls (±24 dB; double-click resets) on top of any preset except Flat, which plays with no
  EQ at all (no tone controls, no auto mode, no headphone correction). On macOS, Flat is the same as off: app volumes
  do not apply either.
- On macOS, choosing a preset other than Flat turns the equalizer on, even if you pick the same preset again.
- Auto preset (macOS): a small neural network recognizes the style of the music and picks one of the presets. It listens
  to the last 10 s on this Mac, nothing leaves it. Speech and pauses change nothing; picking a preset yourself turns it off.
- Preset and sliders are global; each output device (soundbar, headphones, …) is detected and gets its own correction automatically.
- AutoEQ headphone correction, on automatically when a profile exists (Powerbeats Pro 2 built in; import any `ParametricEQ.txt`).
- Vocal Only isolates the singer and No Vocals isolates the backing track (macOS only). A neural network (Mel-Band RoFormer) splits
  them on the GPU. Some bleed is possible. Late predictions cause brief silence instead of playing the full mix.
  The original mix plays while the model is unavailable. Separation delays the sound by 1 s: fine for music, out of sync in videos. The first use
  downloads the voice model (200 MB, from this repository's releases) to `~/Library/Application Support/Bassment/`.
- Advanced: editable parametric presets, simulated rooms (reverb), Audio Unit plugins, per-app volume.
- A peak limiter at the end of the chain. "Avoid clipping" (off by default) lowers the volume by the largest boost.

```
apps ─► taps (global + one per app with custom volume) ─► aggregate device ─► IOProc
IOProc ─► optional voice split ─► optional adaptive bass ─► AVAudioEngine (manual render): EQ → plugins → room → limiter ─► default output
```

## Use

```bash
./scripts/bundle.sh                 # builds build/Bassment.app (ad hoc signature)
./scripts/install.sh                # builds, installs to /Applications and restarts it
swift scripts/icon.swift            # redraws Resources/ (app and menu bar icons)
./scripts/benchmark-presets.py      # compares the presets with other players' and with real music
.build/release/Bassment --selftest
.build/release/Bassment --snapshot /path/prefix   # PNGs of the windows in every state, without touching audio
```

Debug: `open --env BASSMENT_DEBUG=1 --stderr /path/log build/Bassment.app` logs taps and signal peak.

Settings: `~/Library/Application Support/Bassment/settings.json`.

## Shared core

What is plain arithmetic, and so the same on every platform, exists once in `core/` and both apps use it:

- `core/presets.json`: the graphic EQ's bands, the one-click presets and the known headphone corrections.
  Add or change a preset here and both apps have it.
- `core/src`, `core/include/bassment_core.h`: a small C library (C99, only `<math.h>`) with the filter
  formulas and the EQ curve, the AutoEQ file parser, auto mode and the sleep-sound generators.

The macOS app builds the library as a Swift package target and imports it (`import BassmentCore`). The Windows
app builds it into `bassment_core.dll` and calls it from C#. Capture, playback, devices and the UI stay in each
app, as do the things only Windows needs to compute itself (its filters run in C#, with the core's coefficients;
on the Mac, Apple's EQ unit does the filtering).

## Windows

A separate app in `windows/` (C#, WPF, WASAPI through NAudio) with the same presets, sliders, AutoEQ correction,
custom parametric presets, rooms, limiter, auto mode, per-app volume, sleep sounds and `settings.json` format.
It lives in the tray; closing the window keeps it running. The theme follows Windows' light/dark setting, or
can be fixed to dark or light under "Windows setup" (colors: Catppuccin Mocha and Latte).

```
apps ─► pass-through device (Windows default while Bassment is on) ─► WASAPI loopback capture
capture ─► resampler (follows the two device clocks) ─► EQ → room → limiter ─► your real output
```

Windows has no process taps: an app cannot mute and replace what other apps play. So while the EQ is on,
Bassment makes an output that nobody listens to the Windows default, captures it, and plays the result on the
real output. That output must make no sound of its own: a virtual one (Steam Streaming Speakers and VB-CABLE
are picked automatically) or any output with nothing plugged in, chosen under "Windows setup".

```powershell
windows\install
```

That one command builds Bassment, installs it to `%LOCALAPPDATA%\Programs\Bassment` and starts it; run it again
to update. Building needs the [.NET SDK](https://dotnet.microsoft.com/download) 6 or later and a C compiler for the
shared core: Visual Studio or its Build Tools with "Desktop development with C++", or clang or gcc on `PATH`
(`windows\build-core.cmd` finds it). The result is a single
file, `windows\build\Bassment.exe` (about 65 MB, 64-bit), with the .NET runtime inside: copy it to any Windows 10
or 11 PC and it runs with nothing else installed.

| Command | What it does |
| --- | --- |
| `Bassment.exe --tray` | Starts hidden in the tray ("Start with Windows" uses this). |
| `Bassment.exe --quit` | Asks the running Bassment to quit cleanly. |
| `Bassment.exe --selftest \| Out-Host` | Checks the DSP and settings logic. |
| `Bassment.exe --looptest \| Out-Host` | Plays a quiet 1 kHz tone through the real devices and checks that a +6 dB band arrives 6 dB louder. `--soak 60` watches for dropouts instead, `--delay` measures the added delay, `--exclusive` tries the "Low delay" path; `--sounds` checks the "Apply the equalizer to these sounds" setting; `--sink <name>` tries another pass-through device. |
| `Bassment.exe --snapshot out.png` | Renders the window to a PNG without touching audio. |

Settings and log: `%APPDATA%\Bassment\`. `BASSMENT_DEBUG=1` logs signal peak and buffer state every 2 s.

What differs from the Mac app:

- Sound arrives 30 to 45 ms later (measured with `--looptest --delay`). Windows hands audio over in 10 ms pieces
  when capturing and again when playing, and a 12 ms buffer sits between the two device clocks; the buffer grows
  by 6 ms whenever a dropout shows it was too short, and the new length is remembered. Fine for music and video;
  noticeable in rhythm games.
- The built-in sounds normally skip the equalizer. "Apply the equalizer to these sounds" (under "Sounds", off
  by default) mixes them in before it instead, so preset, sliders, device correction and room shape them
  like any other sound. It needs the EQ to be on. Auto mode still listens to the music alone.
- "Low delay" (under "Windows setup", off by default) takes the output in WASAPI exclusive mode: Bassment feeds
  the device directly, without the Windows mixer and its buffer, which should save 10 to 15 ms (not measurable
  here: Windows has no loopback of a device in exclusive use). Other apps are still heard, because they play to
  the pass-through device; only an app set to play to the real output by name goes silent while the EQ is on.
  The sleep sounds are mixed into the same stream, and Bassment applies the volume itself when the device has no
  volume control of its own. If the device refuses, Bassment plays the normal way and says so.
- Volume keys act on the pass-through device; Bassment mirrors its volume and mute onto the real output and
  undoes the pass-through device's own attenuation, so the level is set once.
- Picking another output in Windows while the EQ is on makes Bassment follow it and take the default back.
- An app set to a specific output device (not "Default") bypasses the EQ.
- If Bassment is killed, a small watchdog process puts the real output back as the Windows default.
- App volume uses Windows' own per-app volume on the pass-through device, keyed by process name.
- No Vocal Only or No Vocals: the voice model runs only in the Mac app.
- No Audio Unit plugins. Rooms use a built-in Freeverb, not Apple's reverb, so they sound different.
- The EQ uses the RBJ filters the graph draws, so the curve shown is the curve applied.

## Known limits

- Ad hoc signature: each new build asks for the audio-capture permission again.
- Do not run another system-wide EQ at the same time: Bassment refuses to start while a known one is open.
- The drawn curve uses RBJ formulas; AVAudioUnitEQ may differ slightly.
- A plugin that does not accept stereo Float32 can crash the app when the chain is built.

See NOTICE for third-party data.

## License

Apache License 2.0. See LICENSE and NOTICE.
