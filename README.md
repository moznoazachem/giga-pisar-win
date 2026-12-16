# Giga Pisar for Windows

Push-to-talk Russian dictation for Windows 10/11, powered by Sber's open
[GigaAM v3](https://github.com/salute-developers/GigaAM) model. Everything runs
on the CPU, offline; no audio ever leaves the machine.

Hold the dictation key (right Ctrl by default; right Alt, right Shift, Caps
Lock, Scroll Lock, Insert, or left Ctrl + Win can be chosen in Settings), speak, release: the
text lands where the caret is. By default it is inserted through the clipboard
(Ctrl+V, previous clipboard content restored, nothing goes into Clipboard
History or the cloud clipboard); "type like a keyboard" is available as an
alternative in Settings.

The audio source is chosen in **Settings → Dictation → Audio source** or in the
tray menu → **Audio source**: **Microphone** (the default input, your voice) or
**Computer audio** — what the default playback device is playing (WASAPI
loopback), for meetings, lectures and video. No virtual audio cable is needed;
only the selected source is captured, and only while recording.

## Changes from upstream (this fork)

Compared with upstream [`moznoazachem/giga-pisar-win`](https://github.com/moznoazachem/giga-pisar-win)
at `c105074` (v1.0.24), this fork adds one feature: dictating from **computer
audio** (the default playback device, WASAPI loopback) as an alternative to the
microphone. Microphone dictation is unchanged and remains the default; there are
no new dependencies, models or network traffic.

| File | Change |
|---|---|
| `src/App/Recorder.cs` | `CaptureSource { Microphone, SystemAudio }`. For `SystemAudio`, `Recorder` opens the default playback endpoint (`DataFlow.Render`) with `WasapiRecorderBuilder.WithLoopbackCapture()` instead of the default microphone. Added `Source`, `DeviceCountFor`, `DefaultDeviceNameFor`; backend label `wasapi-loopback/...`; the microphone-only "digital silence → device format" fallback is skipped for loopback. |
| `src/App/Settings.cs` | New `AudioSource` setting (`Microphone` by default); existing `settings.json` files load unchanged. |
| `src/App/SettingsWindow.xaml`, `src/App/SettingsWindow.xaml.cs` | "Audio source" picker and hint in Settings → Dictation; the About line shows the active source and device. |
| `src/App.xaml.cs` | Separate microphone and computer-audio recorders; the active one is fixed for the whole take. Tray menu → "Audio source" radio switch. Source-specific error and silence hints. `--mic-test out.txt [system]` diagnostic. |
| `tests/GigaPisar.Tests/CaptureLifecycleTests.cs`, `tests/GigaPisar.Tests/RecorderInternals.cs` | Three tests: loopback silence keeps the converted stream, backend label names the source, loopback take returns audio and peak. |
| `README.md` | Audio-source description, diagnostic command and this summary. |

Not changed: recognition models, the Brain, text insertion, hotkeys, overlay,
installer and updater. Known limitations: loopback records the whole default
playback device (notifications and other sounds included) and only the default
output device is used; as before, a take is recognized after the key is released
(5-minute limit), not streamed word by word while speaking.

## What the app does on your machine

- Installs a global low-level keyboard hook to see the dictation key before
  other apps do. It compares every key event with the configured key and
  swallows only that key; nothing is stored or logged.
- Captures the selected audio source only while recording: the default
  microphone, or with Computer audio selected, what the default playback device
  is playing (WASAPI loopback). The other source is not opened.
- Optional **Brain**, off by default: an AI model edits the dictated text on
  command, as in the macOS app. End a phrase with "Писарь, исправь" (fix it),
  "Писарь, сократи" (shorten), "Писарь, переведи на английский" (translate)
  and so on; without the address the text is inserted at once and no model
  sees it. With text selected when you press the key, what you say becomes a
  command on that selection and the answer replaces it (Ctrl+Z brings the
  original back); "Commands on selected text" turns this off. "Edit on the fly"
  sends every dictation through the Brain.
  - **In the cloud or on your own server**: pick the service (DeepSeek,
    OpenRouter, OpenAI, Groq, Gemini, Anthropic) and paste the key in
    Settings → Brain; the service is recognized from the key, the model list
    loads and a model is chosen. Own servers (LM Studio, Ollama, llama.cpp)
    take an address instead. Only text is sent, never audio: the dictation,
    or the selected text for a command on a selection. The key is stored
    encrypted with Windows DPAPI.
  - **On this computer** (llama.cpp + Qwen3-4B, about 2 GB, fully offline) is
    built in but not offered yet; it comes with a later release.

  While the Brain and selection commands are on, each press of the key asks Windows (UI Automation)
  for the selected text of the focused control; nothing is read otherwise,
  terminals are skipped, and nothing is stored. If the Brain fails, the text
  is inserted as recognized and a selection is left untouched. The tray menu
  always shows where the Brain runs.
- Downloads the model once (about 200 MB) from the
  [giga-pisar-cli](https://github.com/moznoazachem/giga-pisar-cli) releases
  into `%LOCALAPPDATA%\GigaPisar\model` and verifies each file's SHA-256.
- Keeps settings in `%APPDATA%\GigaPisar\settings.json` and a small log
  (take lengths, levels, errors; never text or audio) in
  `%LOCALAPPDATA%\GigaPisar\pisar.log`.
  A Brain API key is stored there encrypted with Windows DPAPI for the current user.
- Optionally keeps the last take as `last.wav` in the same folder for
  troubleshooting (off by default; deleted when the option is turned off).
- Starts with Windows if you left that box checked in the installer; the
  tray menu and Settings can change it. Uninstalling removes the model,
  settings and log.

## Layout

- `src/Core`: recognition engine: log-mel features, ONNX Runtime sessions,
  greedy RNN-T decoding, SentencePiece decoding. A port of `giga_core.py`
  from giga-pisar-cli.
- `src/App`: tray application (WPF + WinForms tray icon): microphone and
  computer-audio (WASAPI loopback) capture, keyboard hook on its own
  message-loop thread, text insertion, overlay, settings, model download.
- `installer/setup.iss`: Inno Setup script (Russian and English wizard).
- `tools/make_icon.py`: builds `app.ico` from the macOS iconset.
- `build.sh`: cross-build from macOS over SSH to a Windows machine
  (settings in an untracked `build.local`, see the script header).

## Build

Release installers are built by GitHub Actions on GitHub's Windows runners,
from this repository only: see [`.github/workflows/build.yml`](.github/workflows/build.yml)
and the build logs under Actions. Every build prints the installer's SHA-256.

To build locally you need the .NET 10 SDK and Inno Setup 6 on Windows.

```
cd src
dotnet publish -c Release -o ..\dist\app
cd ..\installer
ISCC.exe setup.iss
```

Headless check of the engine against a 16 kHz mono WAV file:

```
set PISAR_MODEL_DIR=C:\path\to\model
GigaPisar.exe --transcribe input.wav result.txt
```

`PISAR_MODEL_DIR` is honoured by this headless mode only; the tray app always
uses `%LOCALAPPDATA%\GigaPisar\model`.

Check a capture source without the tray app (the second form records the default
playback device in loopback mode; play something to hear it):

```
GigaPisar.exe --mic-test out.txt           # 2 s from the default microphone
GigaPisar.exe --mic-test out.txt system    # 2 s from the default playback device
```

Unit tests of the audio capture need no microphone and run on Windows, Linux or macOS:

```
dotnet test tests/GigaPisar.Tests
```

## Code signing

Release installers are not signed yet, so Windows shows "Windows protected your PC" on the
first run: choose "More info", then "Run anyway". Installers are built only by the GitHub
Actions workflow above, from a tagged commit of this repository, and update.json carries the
SHA-256 of that exact file.


## Privacy

Giga Pisar collects no telemetry and sends nothing about you or your speech
anywhere on its own. Speech is recognized on your computer; audio never
leaves it. The only network traffic:

- the one-time download of the speech model from this project's GitHub
  releases;
- an update check against `update.json` in this repository every few hours,
  which can be turned off in Settings;
- only if you turn on the Brain in the cloud: the recognized text (or the
  selected text, for a command on a selection) goes to the service you chose,
  under that service's own privacy policy (for example
  [DeepSeek](https://platform.deepseek.com/downloads/DeepSeek%20Open%20Platform%20Privacy%20Policy.html),
  [OpenAI](https://openai.com/policies/privacy-policy/),
  [OpenRouter](https://openrouter.ai/privacy)). The Brain is off by default.

Settings and the log stay in your user profile and are removed by the
uninstaller.

## License

MIT.
