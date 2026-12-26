# Contributing to LibreHaptics

Thank you for your interest in contributing to **LibreHaptics**!

## License Policy (Inbound = Outbound, No CLA)

LibreHaptics is committed to staying free and open source.

- All contributions submitted to this repository (code, documentation, assets, and scripts) are licensed under the **GNU Affero General Public License v3.0 only (`AGPL-3.0-only`)**, subject to the additional Section 7 attribution, origin-marking, and trademark terms in [`NOTICE`](NOTICE).
- **No CLA is required:** You retain copyright to your own contributions, and by opening a Pull Request you agree to license your changes under the repository's `AGPL-3.0-only` license and `NOTICE` terms.

## Developer Certificate of Origin (DCO)

Please sign off your commits using Git's `-s` flag:

```bash
git commit -s -m "fix(hal): improve BLE reconnect backoff"
```

This adds a `Signed-off-by: Your Name <your@email.example>` line to your commit message, certifying under the [Developer Certificate of Origin v1.1](https://developercertificate.org/) that you authored the work or otherwise have the legal right to submit it under `AGPL-3.0-only`.

## License Boundary with Client SDKs and Game Mods

The LibreHaptics ecosystem separates the core application from client integrations:

- **This repository (`LibreHaptics`):** `AGPL-3.0-only` + `NOTICE`.
- **[`LibreHaptics-Docs`](https://github.com/LibreHaptics/LibreHaptics-Docs) (single-file client SDKs), [`LibreHaptics-Catalog`](https://github.com/LibreHaptics/LibreHaptics-Catalog), `.github`, `pc-CS2`, and `pc-HL2VR`:** dual-licensed under `MIT OR Apache-2.0`.
- **Official standalone/multi-platform mods (`mod-BladeAndSorcery`, `mod-Minecraft`, `standalone-BeatSaber`, `standalone-GT2VR`):** `MIT`.
- **Open-source game ports (`standalone-CSVR`, `standalone-JKXR`, `pcvr-JKXRL`, `standalone-Lambda1VR`, `standalone-Doom3Quest`, `standalone-PreyVR`):** retain their upstream licenses (`GPL-2.0`, `GPL-3.0`, or `GPL-3.0` with id Software additional terms).

Important rule for contributors:

- You may reuse permissive (`MIT` / `Apache-2.0`) code inside this repository while preserving original notices.
- **Never copy `AGPL-3.0-only` code from this repository back into `LibreHaptics-Docs` or permissively licensed mod repositories** without explicit consent from all copyright holders of that code.

## Third-Party Dependencies

Any new NuGet package or third-party code added to this repository must use an OSI-approved license compatible with `AGPL-3.0-only` (for example `MIT`, `BSD-2-Clause`, `BSD-3-Clause`, `Apache-2.0`, `LGPL-3.0`, `GPL-3.0`, or `AGPL-3.0`). Do not add proprietary, source-available, unlicensed, or `GPL-2.0-only` dependencies.

## Source File Headers

For new C# source files in `src/`, include the project SPDX header at the top of the file:

```csharp
// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.
```

(If you author a substantial new file, you may also add your own `// Copyright (C) 2026 <Your Name>` line.)

## Pull Request Checklist

1. Keep code, comments, UI text, commit messages, and documentation in English.
2. Run the unit test suite before submitting:
   ```bash
   dotnet test tests/LibreHaptics.Player.Tests/LibreHaptics.Player.Tests.csproj -p:ProduceReferenceAssembly=false
   ```
3. Keep Pull Requests focused and describe how you tested your changes (Desktop Linux/Windows, Quest APK, or unit tests).
