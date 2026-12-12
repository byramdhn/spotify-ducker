# Spotify Ducker (for Video Editors)

A lightweight native Windows desktop & system-tray app that automatically ducks or pauses **Spotify** whenever your video editor plays audio — and smoothly brings your music back when you pause playback.

## Features

- **3 Response Modes** (switchable live from the UI or tray menu):
  - **Smooth Duck**: Smoothly lowers Spotify's per-app Windows volume to your target % (default `15%`) while playing video, then smoothly fades back to your exact pre-duck volume after the hold delay.
  - **Auto Pause**: Pauses only Spotify via Windows Global System Media Transport Controls (GSMTC) when your editor plays, and auto-resumes when you stop (never starts Spotify if you manually paused it beforehand).
  - **Fade & Pause**: Smoothly fades Spotify down, pauses it, and smoothly fades back in when resuming.
- **Pre-configured for Video Editors + Custom Apps**:
  - Defaults to Premiere Pro, After Effects, Audition, Media Encoder, DaVinci Resolve, CapCut, VEGAS Pro, Filmora, Shotcut, Kdenlive, Clipchamp, Blender, Avid Media Composer, HitFilm, Camtasia, OBS Studio, and VLC.
  - **1-Click Live Picker**: See every app currently producing audio and click `+ Watch` to add it.
  - **Custom Apps**: Add any process name (e.g., `chrome`, `mpc-hc64`) or browse for any `.exe`, or toggle **Watch ALL other apps**.
- **Editor-Friendly Controls**:
  - Live **Watched Editor Audio** meter with a visual red **Sensitivity Threshold** marker.
  - Configurable **Duck Volume**, **Hold Delay** (prevents pumping during brief dialogue gaps), **Fade Out / Fade In** speeds, and **Trigger Sensitivity**.
  - Global toggle hotkey: **`Ctrl + Alt + D`** (works while focused inside Premiere / DaVinci / CapCut).
  - Runs quietly in the **System Tray**, optional **Start with Windows**, and automatically restores Spotify volume on exit or disable.

## How to Run

Double-click **`Launch-SpotifyDucker.bat`**, or run the compiled executable directly:

```
src\SpotifyDucker\bin\Release\net9.0-windows\SpotifyDucker.exe
```

Settings are automatically saved to `%AppData%\SpotifyDucker\settings.json`.
