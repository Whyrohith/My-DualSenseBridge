<div align="center">

<img src="docs/logo.png" alt="DualSense Bridge Logo" width="112" />

# DualSense Bridge

**A sleek Windows desktop studio for your PS5 DualSense — full feature support over both USB-C and Bluetooth.**  
Adaptive triggers, multi-controller profiles, 3D live tester, Rainbow Wave RGB, dynamic button lighting, and **built-in DualSense speaker cues over both USB-C (WASAPI 4ch) and Bluetooth (HID `0x36` Opus)** — with **zero kernel drivers**.

![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-111113?style=flat-square&logo=windows&logoColor=white)
![Framework](https://img.shields.io/badge/.NET-10.0%20WPF-111113?style=flat-square&logo=dotnet&logoColor=white)
![Input](https://img.shields.io/badge/Input-SDL3%20(USB%20%26%20BT)-111113?style=flat-square)
![Controllers](https://img.shields.io/badge/Multi--Controller-P1%20%E2%80%93%20P4%2B-4C8DFF?style=flat-square)
![Drivers](https://img.shields.io/badge/Kernel%20Drivers-None-16A34A?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-F5F5F7?style=flat-square)
[![Sponsor](https://img.shields.io/badge/Sponsor-Whyrohith-ea4aaa?style=flat-square&logo=githubsponsors&logoColor=white)](https://github.com/sponsors/Whyrohith)

</div>

---

## Why DualSense Bridge?

Many PC games expect the PS5 DualSense over **USB-C** to unlock adaptive triggers, speaker cues, and responsive haptics. Over **Bluetooth**, games often fall back to basic rumble or drop trigger feedback altogether.

**DualSense Bridge** gives you full control over one or more DualSense controllers right from a clean black-and-white Windows studio inspired by the DualSense hardware — with both **Dark** and **Light** modes, glossy white window chrome, pill toggles, and instant hot-plug detection.

---

## Features

### Multi-Controller Support (`P1`, `P2`, `P3`, …)
- Connect **multiple DualSense controllers** simultaneously over USB-C and/or Bluetooth.
- Every controller runs **independently in parallel** at 60 Hz with its own game profile, adaptive triggers, rumble gain, lightbar, Rainbow Wave, dynamic button lighting, and USB speaker endpoint.
- Automatically remembers each controller's last assigned profile (by serial number when available) in `%LocalAppData%\DualSenseBridge\controller-assignments.json`.
- Switch which controller you're viewing/testing from the **Sidebar**, **Dashboard pills**, or **Controller Tester** dropdown.

### Full 3D Controller Tester
- **Interactive 3D DualSense Model** (`dualsense.glb`) with live button presses, stick travel, and trigger depression.
- **Gyroscope & Accelerometer Fusion**: real-time Pitch / Yaw / Roll pose, vertical **Zoom** slider, **Free orbit** (mouse drag & two-finger touch), and **Recenter view**.
- **17-Button Check Grid**: clean 3-column stretched layout that flips high-contrast white/black on press with zero layout shifting.
- **Touchpad Swipe Visualizer**: glowing light trail, pressure readout, and tap / directional swipe detection (`Up`, `Down`, `Left`, `Right`).
- **Sticks & Analog Triggers**: live `X/Y` stick visualizers and `0–100%` L2/R2 travel bars.
- **Phone-Style Battery Icon**: live percentage, charging bolt overlay, and color indicator (**90–100%** green, **≤ 20%** red, normal white/black depending on theme).
- **Adaptive Trigger Presets**: test `Off`, `Steady resistance`, and `Weapon stop` on both triggers.
- **Continuous Vibration Toggle**: start/stop sustained motor test with automatic lease refresh.

### Per-Game Profiles & Action Rule Builder
- Built-in presets for **Global Default**, **The Last of Us Part I**, **God of War / Ragnarök**, **Marvel's Spider-Man**, and **FPS Rapid Fire / Racing**.
- **Auto-detect games** safely reads running Windows process names every 2 seconds (**no memory reading, no DLL injection, zero anti-cheat risk**).
- Only auto-switches controllers still on `Global Default`, keeping your manual per-controller assignments intact.
- **Interactive `+ Add` / `Edit` Action Rule Dialog**: choose the action name, controller button/trigger, trigger threshold %, sound cue (or custom `.wav`), rumble Low/High % & duration, optional lightbar flash color, and enable/disable state.
- **Global Action Engine toggle**: instant master switch to pause or resume all button-triggered effects, overrides, and dynamic lighting.

### Triggers, Haptics & Lighting Studio
- **Profile-Scoped Tuning**: pick any game profile at the top and tune its L2/R2 modes (`Off`, `Continuous Resistance`, `Weapon Break`, `Pulse Vibration`), Start/End/Force/Frequency, `0–200%` Low/High motor gain, and speaker volume.
- **Separate Apply / Save Controls**: independent **Apply Triggers / Save Triggers to Profile** and **Apply Light / Save Light to Profile** buttons.
- **Draggable Rainbow Lightbar Selector**: drag across the live spectrum bar (plus quick **White** preset) to update your controller lightbar immediately without typing hex codes.
- **Rainbow Wave (RGB Rotate)**: smooth laptop-keyboard-style color rotation with adjustable **Rotation Speed (5–100%)**, saved per profile.
- **Dynamic Per-Button Lighting**: map any DualSense button (`×`, `○`, `□`, `△`, `L1`, `R1`, `L2`, `R2`, `L3`, `R3`, D-pad) to its own color — pressing a button flashes/lights up its color immediately and then seamlessly resumes your base color or Rainbow Wave on release.

### Built-In Speaker Engine (USB-C & Bluetooth)
- **Over USB-C**: Zero-dependency Windows CoreAudio renderer targeting the DualSense's native **4-channel, 48 kHz IEEE float** USB audio endpoint (cue audio routed to `FL/FR`, haptic channels `RL/RR` left untouched) with automatic HID audio routing (`valid_flag0 = 0xA0`, `valid_flag1 = 0x80`, `audio_control = 0x30`, `preamp = 0x02`).
- **Over Bluetooth**: Opens the DualSense's Bluetooth HID interface directly via `SDL3` (`VID 0x054C`, `PID 0x0CE6/0x0DF2`, `bthenum`) and streams **pure-C# Concentus Opus** (`48 kHz stereo, CBR 160 kbps, 200 bytes/frame`) inside **report `0x36` (398 bytes)** at exact **`10.667 ms`** (`512 → 480`) pacing with config mask `0xFE` and CRC-32 seed `0xA2` — **no cable and no native DLLs needed**.
- **Built-in synthesized cues**: **Gunshot**, **Bow Snap**, **Parry Clang**, **Heavy Impact**, **Reload Click**, plus **Custom `.wav`** support (16/24-bit PCM & 32-bit float, mono downmixed `0.5 * (L + R)` and resampled automatically).
- Automatic stereo WinMM fallback and optional **PC speaker fallback** if a controller speaker endpoint is unavailable.
- Multi-controller mapping routes cues to each controller's own USB or Bluetooth speaker independently.

### Polished Monochrome UI
- Inspired by the PS5 DualSense palette: **Dark Mode** (black majority, white minority) & **Light Mode** (white majority, black minority) toggle.
- Custom glossy white `WindowChrome` title bar, San Francisco font stack (with clean `Segoe UI Variable Display` / `Segoe UI` fallback), rounded pill buttons, pill toggle switches, themed dropdowns, and slim pill scrollbars.

---

## USB-C vs Bluetooth Support

| Feature | USB-C | Bluetooth |
| --- | :---: | :---: |
| Buttons, sticks, touchpad, gyro & accel | ✅ Yes | ✅ Yes |
| Adaptive triggers (L2 / R2) | ✅ Yes | ✅ Yes |
| Rumble & action-mapped haptics | ✅ Yes | ✅ Yes |
| Lightbar, flashes, Dynamic Lighting & Rainbow Wave | ✅ Yes | ✅ Yes |
| Battery percentage & charging status | ✅ Yes | ✅ Yes |
| Multi-controller independent profiles | ✅ Yes | ✅ Yes |
| Built-in DualSense speaker | ✅ Yes (`WASAPI 4ch`) | ✅ Yes (`HID 0x36 Opus`) |
| Audio cues via PC speakers / headset | ✅ Optional | ✅ Optional (fallback) |

> **Full wireless support:** Even though Windows does not create a Bluetooth audio device for the DualSense, DualSense Bridge talks directly to the controller's Bluetooth HID interface (`0x31` setup + `0x36` Opus stream) so speaker cues play straight out of the controller wirelessly! Enable **"Fall back to PC speakers"** on the **Speaker & Audio** tab if you want automatic PC fallback.

---

## How to Run

### Prerequisites
- **Windows 10 or Windows 11** (64-bit)
- **.NET 10 Desktop Runtime** (for prebuilt releases) or **.NET 10 SDK** (to build from source)
- One or more **PS5 DualSense** controllers (USB-C data cable or Bluetooth)

### Option 1: Download Prebuilt Release
1. Grab the latest build from the repository's **Releases** page.
2. Extract the archive.
3. Run **`DualSenseBridge.exe`**.

### Option 2: Build & Run from Source
```powershell
git clone https://github.com/Whyrohith/My-DualSenseBridge.git
cd DualSenseBridge
dotnet run --project DualSenseBridge.App\DualSenseBridge.App.csproj
```

### Publish a Release Build
```powershell
dotnet publish -c Release --self-contained false -o dist DualSenseBridge.App\DualSenseBridge.App.csproj
```
Then launch `dist\DualSenseBridge.exe`.

---

## Where Your Data Is Stored
Everything stays locally on your PC:
- **Game Profiles & Lighting**: `%LocalAppData%\DualSenseBridge\profiles.json`
- **Per-Controller Profile Assignments**: `%LocalAppData%\DualSenseBridge\controller-assignments.json`
- **Crash Logs (if any)**: `%LocalAppData%\DualSenseBridge\crash.log`

---

## Project Structure
```text
DualSenseBridge/
├── DualSenseBridge.App/       # WPF UI, 3D model viewer, action dialog, multi-controller session engine
│   ├── Assets/app.ico         # Multi-size DualSense logo icon (16px – 256px)
│   └── Assets/Models/         # dualsense.glb 3D model & CC BY 4.0 attribution
├── DualSenseBridge.Core/      # HID report builder, WASAPI speaker engine, profiles & game detector
└── docs/                      # GitHub Pages landing site (index.html, logo.png)
```

---

## Credits & License
- **License**: Source code is licensed under the **[MIT License](LICENSE)** (`Copyright (c) 2026 Whyrohith`).
- **3D DualSense Model** (`dualsense.glb`): **Sony PS5 DualSense Controller** by [Jayakrishnan Marath](https://sketchfab.com/jayhystic22) on [Sketchfab](https://sketchfab.com/3d-models/sony-ps5-dualsense-controller-b1d054ee67204ec1984d5fbebd707cde), licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
- Built with [SDL3-CS](https://github.com/edwardgushchin/SDL3-CS) for cross-transport DualSense HID & sensor support and [Concentus](https://github.com/lostromb/concentus) for pure-C# Opus encoding over Bluetooth.

---

<div align="center">
  <sub>If DualSense Bridge makes your PC controller setup better, consider starring the repo or <a href="https://github.com/sponsors/Whyrohith">sponsoring on GitHub</a>!</sub>
</div>
