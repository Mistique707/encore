# <img src="assets/encore.png" width="36" align="top"> Encore

Game clipping for Windows that listens for you. Say **"Hey Encore, clip that"** and the last 30 seconds are saved as an MP4.

**[Download the latest version](../../releases/latest)** (`Encore-portable.zip`), extract the zip, run `Encore.exe`. Nothing to install. Any folder of yours will do, such as Documents. In Program Files, Encore cannot update itself.

> Windows may show "Windows protected your PC", because the app is not signed. Click **More info**, then **Run anyway**.

## What it does

- **Voice and hotkey clipping.** Speech is recognized on your PC, with no account and no uploads. You can change the name and the commands.
- **Off and on by voice.** "Hey Encore, stop clipping" stops all recording, "start clipping" brings it back. `Ctrl+F8`, the window and the tray do the same.
- **Light on games.** The graphics card's video chip (NVIDIA NVENC, AMD AMF or Intel Quick Sync) does the encoding. The last moments stay in memory, not on your SSD, and memory use has a fixed limit.
- **15 seconds to 10 minutes**, up to 4K and 144 fps, H.264 or HEVC, with PC sound and microphone, mixed or on separate tracks.
- **Clip library** with trimming, favorites, and one-click copies small enough for Discord. Every game gets its own section and folder, or everything stays in one list and one folder.
- **Discord presence.** Your profile shows the game you are clipping, such as "Clipping VALORANT". Only real games are named, never other apps.
- **Follows your game** between monitors, or records only while a game is running.
- **No game hooks.** Encore records the display the way Windows offers it, and injects nothing into games.
- **Portable, and updates itself.** Settings live next to the app and survive updates.

Needs 64-bit Windows 10 (2004 or newer) or Windows 11.

## Updates

Encore checks this repository's latest release a few times a day and shows an **Update** button when there is a new one. Nothing installs without a click. It compares its files with the list in `update.json`, downloads only the ones that changed, and checks each one against its SHA-256 before using it. If the new version does not start, the old one comes back by itself.

Version 1.0.0 cannot do this yet. Quit it from the tray, extract the new zip, and copy the `data` folder from the old Encore folder into the new one to keep your settings.

## Build it

Needs the .NET 8 SDK. Put these in `vendor` (not in the repo because of their size):

- `vendor/ffmpeg`: `ffmpeg.exe` and its DLLs from a shared GPL build of [FFmpeg 8.0](https://github.com/BtbN/FFmpeg-Builds)
- `vendor/voice`: the contents of [vosk-model-small-en-us-0.15](https://alphacephei.com/vosk/models)

Then run `publish.ps1`. The folder, the zip and `update.json` appear in `dist`.

### Release a new version

1. Raise `<Version>` in `src/Encore.csproj`.
2. Write what changed in `src/whatsnew.txt`, one line each. Encore and the release page both show these lines.
3. Commit, then run `release.ps1`. It builds, pushes and publishes. Everyone with 1.1.0 or newer gets the update offered.

## How it works

| Part | File |
| --- | --- |
| Capture process, encoder choice, restart after display changes | `src/Core/Recorder.cs` |
| When each frame is captured, and what happens when a PC cannot keep up | `src/Core/Beat.cs` |
| Why a recording fell behind, for the log | `src/Core/Hiccup.cs` |
| Rolling video buffer and its memory limit | `src/Core/VideoBuffer.cs` |
| Handing memory that is no longer needed back to Windows | `src/Core/Ram.cs` |
| Keeping its windows behind the game when the resolution changes | `src/UI/StayBack.cs` |
| PC sound and microphone, kept in sync with the video | `src/Core/Audio.cs` |
| Voice commands | `src/Core/Voice.cs` |
| Saving clips, pausing, turning off and on | `src/Core/Engine.cs` |
| Which game is running, and its name | `src/Core/Games.cs` |
| Discord presence | `src/Core/Discord.cs` |
| Updates | `src/Core/Updater.cs` |

`tests` has a console program that checks these parts. Its `capture` mode records a flashing, beeping window, and `analyze.py` measures sync, frame pacing and colors of the result. `pace` measures how fresh every captured picture is, and `lost` what a display mode change costs. `hiccup` holds up parts of a recording on purpose and checks what that costs and what the log says. `ram` checks that handing memory back never costs a picture.

Third-party licenses are in [LICENSES.txt](LICENSES.txt).
