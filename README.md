# Bangla Voice Type

Hold a hotkey, speak Bengali, and the text appears in whatever app you are typing in. A free, lightweight voice typing tool for Windows, built for Bengali speakers.

- **Win + Alt** (hold, speak, release): types what you said in Bengali script
- **Win + Ctrl** (hold, speak, release): types it translated into natural English

It works in any app: browsers, WhatsApp Desktop, Word, email, chat boxes.

## Why

Bengali has around 230 million native speakers, but free voice typing for Bengali on the Windows desktop is close to non-existent. Most people fall back to slow phonetic keyboards. Bangla Voice Type fills that gap with a single small program and no installer.

## Features

- Handles mixed Bengali and English speech the way people actually talk (English loanwords are written in Bengali script, full English sentences stay in English)
- Optional instant translation to English
- Custom word list so names and brands are always spelled your way
- Skips silence and noise, so it never invents text
- History menu in the system tray: click any past result to copy it
- Retry the last recording if the network failed
- Starts with Windows (optional), sits quietly in the tray, uses very little memory

## Requirements

- Windows 10 or 11
- A microphone
- A free Gemini API key from [Google AI Studio](https://aistudio.google.com/apikey)

Speech is transcribed by the Gemini API, so audio is sent to Google when you use the hotkey.

## Build

No Visual Studio or .NET SDK needed. It compiles with the C# compiler that ships with Windows:

```
build.cmd
```

This creates `BanglaVoice.exe` in the same folder.

## Use

1. Run `BanglaVoice.exe`.
2. Paste your Gemini API key when asked. It is stored encrypted for your Windows user only (`%APPDATA%\BanglaVoice\key.dat`).
3. Click into any text box, hold **Win + Alt**, speak, and release.

### Optional settings

Files in `%APPDATA%\BanglaVoice\`:

- `words.txt`: one name or brand per line, spelled exactly how you want it
- `settings.txt`: `model=...` to choose the Gemini model, `fallback=a,b` for backup models when the main one hits its limit

### Troubleshooting

- `BanglaVoice.exe --rectest` records 3 seconds and writes `rectest.wav` and `rectest.txt` so you can check the microphone.
- `BanglaVoice.exe --test file.wav [en]` transcribes a WAV file and writes the result to `test.txt`.
- Errors are logged to `%APPDATA%\BanglaVoice\log.txt`.

## Contributing

Issues and pull requests are welcome, especially for accuracy with regional accents, punctuation, numbers, and support for more Indic languages.

## License

MIT
