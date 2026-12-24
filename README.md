# <img src="assets/encore.png" width="36" align="top"> Encore

Game clipping for Windows that listens for you. Say **"Hey Encore, clip that"** and the last 30 seconds are saved as an MP4.

**[Download the latest version](../../releases/latest)**, extract the zip, run `Encore.exe`. Nothing to install.

> Windows may show "Windows protected your PC", because the app is not signed. Click **More info**, then **Run anyway**.

## What it does

- **Voice and hotkey clipping.** Speech is recognized on your PC, with no account and no uploads. You can change the name and the command.
- **Light on games.** The graphics card's video chip (NVIDIA NVENC, AMD AMF or Intel Quick Sync) does the encoding. The buffer stays in memory, not on your SSD.
- **15 seconds to 10 minutes**, up to 4K and 144 fps, H.264 or HEVC, with PC sound and microphone, mixed or on separate tracks.
- **Clip library** with trimming, favorites, a folder per game, and one-click copies small enough for Discord.
- **Follows your game** between monitors, or records only while a game is running.
- **No game hooks.** Encore records the display the way Windows offers it, and injects nothing into games.
- **Portable.** Settings live next to the app.

Needs 64-bit Windows 10 (2004 or newer) or Windows 11.

## Build it

Needs the .NET 8 SDK. Put these in `vendor` (not in the repo because of their size):

- `vendor/ffmpeg`: `ffmpeg.exe` and its DLLs from a shared GPL build of [FFmpeg 8.0](https://github.com/BtbN/FFmpeg-Builds)
- `vendor/voice`: the contents of [vosk-model-small-en-us-0.15](https://alphacephei.com/vosk/models)

Then run `publish.ps1`. The folder and zip appear in `dist`.

`native/encore_timer.dll` is built from the C file beside it. The command is in its header.

## How it works

| Part | File |
| --- | --- |
| Capture process, encoder choice, restart after display changes | `src/Core/Recorder.cs` |
| Rolling video buffer | `src/Core/VideoBuffer.cs` |
| PC sound and microphone, kept in sync with the video | `src/Core/Audio.cs` |
| Wake phrase | `src/Core/Voice.cs` |
| Saving clips | `src/Core/Engine.cs` |

`tests` has a console program that captures a flashing, beeping window, and `analyze.py`, which measures sync, frame pacing and colors of the result.

Third-party licenses are in [LICENSES.txt](LICENSES.txt).
