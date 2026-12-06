# LibreHaptics Player Lite

> **Beta Release (`v0.5.1`):** Pre-1.0 release for Meta Quest standalone headsets. Expect iterative fixes and polish before `v1.0.0`.

Open-source haptic app and mod manager for **Meta Quest Standalone VR** that works across different haptic vests and accessories.

[![BuyMeACoffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-ffdd00?style=for-the-badge&logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/weavr) [![Discord](https://img.shields.io/badge/Discord-%237289DA.svg?style=for-the-badge&logo=discord&logoColor=white)](https://discord.gg/rcnSCGr6tx) [![License: MIT OR Apache-2.0](https://img.shields.io/badge/License-MIT%20OR%20Apache--2.0-orange?style=for-the-badge)](LICENSE-MIT)

---

## Supported Hardware

- **TrueGear Vest (Bluetooth):** 40 torso vibration motors, Left/Right Arm EMS bands, intensity sliders, and live battery status.
- **bHaptics TactSuit X40 / X16 (Air) & Tactosy Arms L/R (Bluetooth):** Automatic X40/X16 detection with manual model selector, live intensity sliders, auto-reconnect, and battery status.
- **Future hardware:** Built to support additional devices (OWO Skin Wi-Fi support is prepared in code and waiting for real-hardware testing before being enabled in the UI).

## Key Features

- **Lightweight Background Service:** Keeps haptics running in the background during gameplay with minimal overhead.
- **Native & Legacy Mod Support:** Works with native LibreHaptics mods as well as bHaptics, TrueGear, and OWO mods.
- **Audio-to-Haptics:** Turns game audio into haptic feedback for games without a mod, with 6 modes, front/back balance, 4-band EQ, and auto-pause when a mod takes over.
- **In-App Game & Mod Library:** Browse, install, verify, and update mods and haptic profiles directly on your headset via [LibreHaptics-Catalog](https://github.com/LibreHaptics/LibreHaptics-Catalog).
- **EMS Safety Guard:** Built-in output limits, automatic timeout shutoff, and an instant **STOP / START** button.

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
