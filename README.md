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

## What the app does on your machine

- Installs a global low-level keyboard hook to see the dictation key before
  other apps do. It compares every key event with the configured key and
  swallows only that key; nothing is stored or logged.
- Captures the default microphone only while the key is held.
- **Dictionary** (Settings → Dictionary): replacements for words and terms the
  model hears wrongly. Left column — what it hears (several variants separated by
  commas), right column — how to write it. Matching is whole-word and
  case-insensitive; a space or hyphen inside a variant matches a space, a hyphen
  or nothing. Replacements run on the recognized text before the Brain and never
  change the word «Писарь».
- **Clipboard stays untouched in consoles** when "Keep dictation on the clipboard"
  is off: Windows Terminal, cmd, PowerShell, WSL, Git Bash and PuTTY get the text
  typed directly (the buffer no longer "blinks" between the dictation and the
  previous contents).
- **Models folder** (Settings → Dictation): choose another disk or folder for the
  speech model and the local Brain; already downloaded models move there and the
  app restarts. The folder is not removed by uninstalling.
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

## Portable build (ZIP, no installation)

A portable copy keeps everything next to `GigaPisar.exe` and needs no installer
or admin rights: put an empty file `portable.flag` into the app folder. Then
`settings.json`, `model\`, `brain\`, `pisar.log` and `last.wav` live in that
folder instead of `%APPDATA%` / `%LOCALAPPDATA%`. Extract it to a writable
folder or a USB stick (not `Program Files`); self-update and "Start when I sign
in" are disabled in portable mode. Update by replacing the program files while
keeping `settings.json` and `model\`. Brain API keys stay encrypted with Windows
DPAPI for the current Windows user, so on another account they are asked for
again.

Build the archive with `.\portable.ps1` (small; downloads the model on first
run) or `.\portable.ps1 -IncludeModel` (about 250 MB, the v4 speech model is
already inside `model\`). The archive is `dist\GigaPisar-Portable-win-x64.zip`.

## Layout

- `src/Core`: recognition engine: log-mel features, ONNX Runtime sessions,
  greedy RNN-T decoding, SentencePiece decoding. A port of `giga_core.py`
  from giga-pisar-cli.
- `src/App`: tray application (WPF + WinForms tray icon): microphone capture,
  keyboard hook on its own message-loop thread, text insertion, overlay,
  settings, model download. `WordDictionary.cs` — replacement dictionary;
  `AppPaths.cs` / `ModelStorage.cs` — portable storage and models folder.
- `portable.ps1`: builds the portable ZIP (with or without the model).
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

Unit tests of the microphone capture need no microphone and run on Windows, Linux or macOS:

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

Settings, models and the log stay in your user profile and are removed by the
uninstaller. A portable copy keeps them in its own folder; a models folder on
another disk is left in place on uninstall.

## License

MIT.
