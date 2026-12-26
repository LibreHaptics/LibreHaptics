# LibreHaptics

> **Beta Release:** Pre-1.0 release for Meta Quest, Linux, and Windows. Expect iterative fixes and polish before `v1.0.0`.

Open-source haptic app, mod manager, and effect editor suite for **Meta Quest Standalone VR**, **Linux**, and **Windows** that works across different haptic vests and accessories.

- **LibreHaptics Player:** Background haptic app and mod manager for Quest, Linux, and Windows.
- **LibreHaptics Relay (Android Phone):** Lightweight background Bluetooth bridge for Android phones that receives LAN Wi-Fi Relay haptics from PC or Quest and drives paired TrueGear and bHaptics hardware.
- **LibreHaptics Creator:** Desktop 3D haptic effect editor, `lh-tool` CLI, and `lh-mcp` server for creating, simulating, converting, and bundling `.lhfx` / `.lhfxpack` effect packs (Work in Progress - not yet included in prebuilt releases).

[![Latest Release](https://img.shields.io/github/v/release/LibreHaptics/LibreHaptics?style=for-the-badge&label=Release)](https://github.com/LibreHaptics/LibreHaptics/releases/latest) [![BuyMeACoffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-ffdd00?style=for-the-badge&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/weavr) [![Discord](https://img.shields.io/badge/Discord-%237289DA.svg?style=for-the-badge&logo=discord&logoColor=white)](https://discord.gg/kvVzu2A9MP) [![License: AGPL-3.0-only](https://img.shields.io/badge/License-AGPL--3.0--only-blue?style=for-the-badge)](LICENSE)

---

## Supported Hardware

- **TrueGear Vest (Bluetooth):** 40 torso vibration motors, Left/Right Arm EMS bands, intensity sliders, and live battery status.
- **bHaptics TactSuit X40 / X16 (Air) & Tactosy Arms L/R (Bluetooth):** Automatic X40/X16 detection with manual model selector, live intensity sliders, auto-reconnect, and battery status.
- **Future hardware:** Built to support additional devices (OWO Skin Wi-Fi support is prepared in code and waiting for real-hardware testing before being enabled in the UI).

## Key Features

- **Lightweight Background Runtime:** Keeps haptics running in the background during gameplay with minimal overhead on Quest and Desktop (`--minimized` tray mode and `--headless` daemon mode on PC).
- **Native & PC Game Support:** Works with native LibreHaptics mods across Quest and PC, plus built-in CS2 Game State Integration on Desktop.
- **Audio-to-Haptics:** Turns game or system audio into haptic feedback for games without a mod, with 6 modes, front/back balance, 4-band EQ, output delay sync, and auto-pause when a mod takes over.
- **Multi-Device Routing:** Coordinates vests, arm sleeves, and Vibration + EMS hardware automatically so effects land on the right device without overlapping clutter, with automatic timing alignment across mixed hardware.
- **LAN Wi-Fi Relay (PC to Quest / Android Phone):** Forwards PCVR mods, CS2 GSI, and PC Audio-to-Haptics over local Wi-Fi with pairing PIN authentication so vests paired to Meta Quest or an Android phone running **LibreHaptics Relay** work even when the PC is out of Bluetooth range.
- **In-App Game & Mod Library:** Browse, install, verify, and update mods and haptic profiles directly on your headset or PC via [LibreHaptics-Catalog](https://github.com/LibreHaptics/LibreHaptics-Catalog).
- **EMS Safety Limits (Software):** Built-in software output ceilings, automatic timeout shutoff, anti-tetanus rest timer, and an instant **STOP / START** button (with global `Ctrl+Alt+Shift+Escape` hotkey on PC).

## Installation

### Meta Quest (Standalone APK)
1. Download `LibreHapticsPlayerLite-*-arm64.apk` from **[GitHub Releases](https://github.com/LibreHaptics/LibreHaptics/releases/latest)**.
2. Verify the checksum against the accompanying `.sha256` file (optional).
3. Install on Meta Quest via SideQuest or ADB:
   ```bash
   adb install -r LibreHapticsPlayerLite-*-arm64.apk
   ```
4. Launch **LibreHaptics Player Lite** from *Unknown Sources* on Quest and grant Bluetooth / Notification permissions when prompted.

### Linux (Desktop)
1. Download `LibreHaptics-*-x86_64.AppImage` or `LibreHaptics-*-linux-x64.tar.gz` from **[GitHub Releases](https://github.com/LibreHaptics/LibreHaptics/releases/latest)**.
2. Make the AppImage executable and run it:
   ```bash
   chmod +x LibreHaptics-*-x86_64.AppImage
   ./LibreHaptics-*-x86_64.AppImage
   ```
   If using the `.tar.gz` archive, extract it and optionally run `./install-desktop-entry.sh` to add a launcher icon.

### Windows (Desktop)
1. Download `LibreHaptics-*-win-x64.zip` from **[GitHub Releases](https://github.com/LibreHaptics/LibreHaptics/releases/latest)**.
2. Extract the archive and run `LibreHaptics.exe`.

### Android Phone (LAN Wi-Fi Relay Bridge APK)
1. Download `LibreHapticsRelay-*-arm64.apk` from **[GitHub Releases](https://github.com/LibreHaptics/LibreHaptics/releases/latest)**.
2. Verify the checksum against the accompanying `.sha256` file (optional).
3. Install on your Android phone (via ADB or by opening the APK directly):
   ```bash
   adb install -r LibreHapticsRelay-*-arm64.apk
   ```
4. Launch **LibreHaptics Relay**, grant Bluetooth / Notification permissions, and disable battery optimization if prompted.
5. Note the phone's IP:port and pairing PIN shown on screen, then enter them in the **RELAY** tab of LibreHaptics Player on PC (Sender mode) to drive your TrueGear or bHaptics hardware over local Wi-Fi.

### LibreHaptics Creator (Work in Progress)
LibreHaptics Creator is currently in development and temporarily excluded from prebuilt GitHub Releases. You can still build it from source using `./build-creator-linux.sh` or `./build-creator-windows.ps1`. See [`README_MCP.md`](README_MCP.md) for agent setup.

## Building from Source

### Prerequisites
- **.NET 8 SDK** (required for all Desktop builds and unit tests)
- For Meta Quest APK builds only: Android workload (`dotnet workload install android`), **JDK 17** (`JAVA_HOME`), and **Android SDK** (`ANDROID_HOME`, platform `android-34` + `build-tools;34.0.0`)

### Run Unit Tests
```bash
# Player tests
dotnet test tests/LibreHaptics.Player.Tests/LibreHaptics.Player.Tests.csproj -p:ProduceReferenceAssembly=false

# Creator, CLI, and MCP tests
dotnet test LibreHapticsCreator.sln
```

### Build Desktop Packages (Linux & Windows)
```bash
# Player Linux (.tar.gz and .AppImage) with optional headless smoke test
./build-linux.sh --smoke-test

# Player Windows portable .zip (PowerShell on Windows, or ./build-windows.sh cross-build on Linux)
./build-windows.ps1 -Configuration Release

# Creator Linux (.tar.gz with bundled lh-tool and lh-mcp)
./build-creator-linux.sh --smoke-test

# Creator Windows portable .zip (PowerShell on Windows, or ./build-creator-windows.sh cross-build on Linux)
./build-creator-windows.ps1 -Configuration Release

# Build all Player & Android Relay targets locally (Creator is currently commented out)
./build-all.sh
```

### Build Release APKs (Meta Quest & Android Relay ARM64)
```bash
./build-quest-apk.sh Release
./build-android-relay-apk.sh Release
```

To sign with your own release keystore, pass `LH_KEYSTORE_*` environment variables:
```bash
LH_KEYSTORE_PATH=/path/to/release.keystore \
LH_KEY_ALIAS=librehaptics \
LH_KEYSTORE_PASS='<store-pass>' \
LH_KEY_PASS='<key-pass>' \
./build-quest-apk.sh Release
```

## Architecture Overview

```text
src/
├── LibreHaptics.Common/               # 64-byte ABI (LH_EventPacket), SHM structs, TCS coordinates
├── LibreHaptics.Core.LHFX/            # .lhfx / .lhfxpack models & binary/JSON serialization
├── LibreHaptics.Loom/                 # H-VBAP spatial solver & actuator topology definitions
├── LibreHaptics.Creator.Converters/   # Legacy .tact / .owo / TrueGear -> .lhfx converters & pack bundler
├── LibreHaptics.Creator.Core/         # Creator timeline, undo/redo, routing preview, safety filter, IPC
├── LibreHaptics.Creator.Audio/        # WAV decoder, spectral transient detector, audio-to-haptics mapper
├── LibreHaptics.Creator.App/          # Avalonia 12 + Silk.NET 3D effect editor
├── LibreHaptics.Creator.Mcp/          # MCP stdio server (lh-mcp) and simulation engine
├── LibreHaptics.Creator.Tool/         # Batch CLI (lh-tool: convert, validate, optimize, simulate, pack, audio, hash, mcp)
├── LibreHaptics.HAL/                  # Hardware bridges, Peak-Hold latch, BLE writer schedule
├── LibreHaptics.HAL.Android/          # Native Android BLE drivers (TrueGear & bHaptics)
├── LibreHaptics.HAL.Linux/            # BlueZ D-Bus BLE, PulseAudio loopback, hotkeys, autostart
├── LibreHaptics.HAL.Windows/          # WinRT BLE, WASAPI loopback, Steam discovery, hotkeys
├── LibreHaptics.Loom.Lite/            # Adaptive DSP clock, mixer, SafetyGuard, Audio-to-Haptics
├── LibreHaptics.Ingress.Lite/         # Shared Memory (128 KB ABI) and UDP native ingress receivers
├── LibreHaptics.Player.Core/          # Shared runtime host, config store, catalog, mod installers
├── LibreHaptics.Player.UI/            # Shared Avalonia UI views, viewmodels, and live vest matrix
├── LibreHaptics.Player.Desktop/       # Linux & Windows Desktop app (--minimized, --headless, --estop)
├── LibreHaptics.Player.Quest/         # Meta Quest Avalonia app + :loom_service ForegroundService
└── LibreHaptics.Relay.Android/        # Native Android phone LAN Wi-Fi Relay BLE bridge app
tests/
├── LibreHaptics.Player.Tests/         # Player xUnit test suite
└── LibreHaptics.Creator.Tests/        # Creator, CLI, and MCP xUnit test suite
```

## License

The **LibreHaptics** suite (including Player Lite for Quest, Player Desktop, LibreHaptics Creator, `lh-tool`, `lh-mcp`, the Loom engine, HAL hardware bridges, and converters) is licensed under the **GNU Affero General Public License v3.0 only (`AGPL-3.0-only`)**, subject to the additional attribution, origin-marking, and trademark terms under Section 7 specified in [`NOTICE`](NOTICE).

- See [`LICENSE`](LICENSE) for the full GNU AGPLv3 text.
- See [`NOTICE`](NOTICE) for required author attribution, modified-version marking, and trademark terms.
- See [`CONTRIBUTING.md`](CONTRIBUTING.md) if you want to submit code or hardware support.

### What this means for players, game mods, and game developers

This `AGPL-3.0-only` license applies **only to the LibreHaptics application itself**.

- **Players, streamers, and game studios:** Running LibreHaptics locally on your PC or Meta Quest to play, stream, or test games is completely free and does not require sharing any game or mod code.
- **Game mods and commercial games:** Games, mods, and plugins that talk to LibreHaptics over its local IPC boundary (UDP on `127.0.0.1:19800` or Shared Memory) using the single-file client SDKs from [`LibreHaptics-Docs`](https://github.com/LibreHaptics/LibreHaptics-Docs) (dual-licensed under `MIT OR Apache-2.0`) are separate programs and are **not** subject to AGPLv3. Commercial, closed-source, and open-source games and mods of any license may freely integrate LibreHaptics support.

## Disclaimer

LibreHaptics is an independent, community-driven open-source project. It is not affiliated with, endorsed by, certified by, or in any way officially connected with bHaptics, TrueGear, OWO, Meta, or any other hardware or game manufacturer.

**Hardware & EMS Safety:** Use this software and any connected haptic or electrical muscle stimulation (EMS) hardware at your own risk. Always follow your device manufacturer's safety guidelines (do not use EMS if you have a pacemaker, implanted medical device, heart condition, epilepsy, or other medical contraindications).
