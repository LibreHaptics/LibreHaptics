# LibreHaptics Player Lite

> **Beta Release (`v0.5.1`)** — Functional pre-1.0 release for Meta Quest (Horizon OS / Android 10–14 ARM64). Expect iterative fixes and polish before `v1.0.0`.

Open-source, hardware-agnostic haptic runtime and mod/profile manager for **Meta Quest Standalone VR**, powered by the **Loom.Lite** DSP engine, unified 64-byte ABI (`LH_EventPacket`), and `.lhfx` / `.lhfxpack` effect bundles.

[![BuyMeACoffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-ffdd00?style=for-the-badge&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/weavr) [![Discord](https://img.shields.io/badge/Discord-%237289DA.svg?style=for-the-badge&logo=discord&logoColor=white)](https://discord.gg/rcnSCGr6tx) [![License: MIT OR Apache-2.0](https://img.shields.io/badge/License-MIT%20OR%20Apache--2.0-orange?style=for-the-badge)](LICENSE-MIT)

---

## Supported Hardware

- **TrueGear Vest (BLE Native)** — 40 torso ERM motors + Left/Right Arm EMS bands with live battery telemetry.
- **bHaptics TactSuit X40 / X16 (Air) & Tactosy Arms L/R (BLE Native)** — zero-allocation 4-bit nibble GATT protocol (`~83 Hz` latest-frame TX, `X40`/`X16` auto-detection & UI selector, live per-device intensity sliders, `75 ms` ERM spin-up hold, `800 ms` active keepalive, `EmergencyStop` retry, backoff auto-reconnect, and battery telemetry; `Tactal` 6-motor head topology supported in HAL).
- **Future hardware** — architecture is hardware-agnostic (OWO Skin Wi-Fi UDP bridge is implemented in HAL and awaits real-device verification before being enabled in the UI).

## Key Features

- **Isolated Background DSP Service (`:loom_service`)** — runs Loom.Lite, Ingress servers, and native Android BLE bridges in a dedicated Foreground Service process without Avalonia/Skia overhead during gameplay.
- **Multi-Protocol Local Ingress (`127.0.0.1`)** — native 64-byte LibreHaptics UDP (`19800`), plus virtual bHaptics WebSocket (`15881` / `15882` / `14801`), TrueGear WebSocket (`18233`), and OWO UDP (`54020`).
- **Audio-to-Haptics (Android 14 `AudioPlaybackCapture`)** — zero-allocation system audio fallback with 6 live-switchable DSP modes, 360° rear balance, Auto-AGC / Manual Gain & Gate, 4-band EQ, and auto-pause when a native VR mod sends telemetry.
- **In-App Game & Mod Library** — syncs with [LibreHaptics-Catalog](https://github.com/LibreHaptics/LibreHaptics-Catalog), verifies downloads with `SHA-256`, installs APKs / `.lhfxpack` profiles / SAF mods, and tracks updates automatically.
- **Zero-Trust EMS Safety Guard** — enforces IEC 60601-2-10 charge ceiling (`25 µC` per pulse, `80 mA` hardware cap), Anti-Tetanus forced relaxation, 100 ms watchdog timeout, and an instant master **STOP / START** kill-switch.

## Installation (Meta Quest)

1. Download the latest `LibreHapticsPlayerLite-*-arm64.apk` from **[GitHub Releases](../../releases)**.
2. Verify the checksum against the accompanying `.sha256` file (optional).
3. Install on Meta Quest via SideQuest or ADB:
   ```bash
   adb install -r LibreHapticsPlayerLite-0.5.1-arm64.apk
   ```
4. Launch **LibreHaptics Player Lite** from *Unknown Sources* on Quest and grant Bluetooth / Notification permissions when prompted.

## Building from Source

### Prerequisites
- **.NET 8 SDK** with the Android workload (`dotnet workload install android`)
- **JDK 17** (`JAVA_HOME`)
- **Android SDK** (`ANDROID_HOME`, platform `android-34` + `build-tools;34.0.0`)

### Run Unit Tests
```bash
dotnet test tests/LibreHaptics.Player.Tests/LibreHaptics.Player.Tests.csproj -p:ProduceReferenceAssembly=false
```

### Build Release APK (ARM64)
```bash
./build-quest-apk.sh Release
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
├── LibreHaptics.Common/               # 64-byte ABI (LH_EventPacket), TCS coordinates
├── LibreHaptics.Core.LHFX/            # .lhfx / .lhfxpack models & binary/JSON serialization
├── LibreHaptics.Loom/                 # H-VBAP spatial solver & actuator topology definitions
├── LibreHaptics.Creator.Converters/   # Legacy .tact -> .lhfx effect converters
├── LibreHaptics.HAL/                  # Hardware bridges, Peak-Hold latch, BLE writer schedule
├── LibreHaptics.HAL.Android/          # Native Android BLE drivers (TrueGear & bHaptics)
├── LibreHaptics.Loom.Lite/            # Adaptive DSP clock, mixer, SafetyGuard, Audio-to-Haptics
├── LibreHaptics.Ingress.Lite/         # Local UDP/WebSocket ingress servers
└── LibreHaptics.Player.Quest/         # Avalonia 2D UI + :loom_service ForegroundService + SAF/APK installer
tests/
└── LibreHaptics.Player.Tests/         # xUnit test suite (136 tests)
docs/
└── MOD_MANIFEST_SPEC.md               # Schema v3 mod manifest specification
```

## License

Dual-licensed under **[MIT](LICENSE-MIT)** or **[Apache-2.0](LICENSE-APACHE)** at your option.

## Disclaimer

LibreHaptics is an independent, community-driven open-source project. It is not affiliated with, endorsed by, certified by, or in any way officially connected with bHaptics, TrueGear, OWO, Meta, or any other hardware or game manufacturer.

**Hardware & EMS Safety:** Use this software and any connected haptic or electrical muscle stimulation (EMS) hardware at your own risk. Always follow your device manufacturer's safety guidelines (do not use EMS if you have a pacemaker, implanted medical device, heart condition, epilepsy, or other medical contraindications).
