# LibreHaptics Creator MCP Server (`lh-mcp` / `lh-tool mcp`)

Zero-dependency **.NET 8** Model Context Protocol (**MCP**) server over `stdio` (JSON-RPC 2.0, supporting protocol versions `2024-11-05` and `2025-03-26`).  
Designed so AI assistants and automation pipelines can **synthetically design, validate, H-VBAP simulate, live-preview, convert, and bundle `.lhfx` / `.lhfxpack` haptic effects**.

---

## Launch Commands

1. **Dedicated MCP binary (`lh-mcp`):**
   ```bash
   dotnet run --project src/LibreHaptics.Creator.Mcp/LibreHaptics.Creator.Mcp.csproj -c Release --no-launch-profile
   ```
   Or using the compiled binary (`bin/Release/net8.0/lh-mcp`).

2. **Via unified CLI tool (`lh-tool mcp`):**
   ```bash
   dotnet run --project src/LibreHaptics.Creator.Tool/LibreHaptics.Creator.Tool.csproj -c Release -- mcp
   ```

> **Stdio Safety Guarantee:** `stdout` strictly emits single-line UTF-8 (no BOM) JSON-RPC 2.0 responses. All diagnostics go exclusively to `stderr`.

---

## Client Configuration (`mcp-server.example.json`)

Copy or adapt [mcp-server.example.json](./mcp-server.example.json) into Claude Desktop, Cursor, Antigravity, or VS Code MCP config (`"lh-mcp"` binary or `"dotnet run --project ..."`).

---

## Exposed Capabilities

### 14 MCP Tools
| Tool | Purpose |
|------|---------|
| `lhfx_get_spec_reference` | Authoritative LHFX v1.1 + ABI v1.1 Wave 6 spec (`tcs`, `buses`, `modalities`, `abi`, `hash`, `telemetry`, `safety`). |
| `lhfx_list_hardware_topologies` | Inspect all 13 hardware topologies (`bhaptics_x40`, `owo_skin`, `truegear_vest`, Tactosy L/R 3M & 6M, Tactal, ForceTube) with TCS positions. |
| `lhfx_compute_hash` | Canonical lowercase ASCII 32-bit FNV-1a hash (`Flashlight` -> `0xE7060113`, `Shotgun2x` -> `0x850757E7`). |
| `lhfx_create_effect` | Machine-create `.lhfx` v1.1 assets (parametric layers, `motor_frames`, `default_position: null`, `telemetry_bindings`, inline dynamic formulas, C.2 ballistics) + optional save. |
| `lhfx_create_mute_override` | Create a schema-valid disabled-layer Mute Override `.lhfx` (0 active voices, `metadata.tags: ["mute_override"]`). |
| `lhfx_read_effect` | Load and summarize `.lhfx` or `.lhfxproj` files from disk or inline JSON. |
| `lhfx_validate_effect` | Run schema validation, global and inline-parameter telemetry AST compilation, and software EMS charge-cap check (`<= 25 uC` reference limit inspired by IEC 60601-2-10). |
| `lhfx_optimize_effect` | Whitelist parameters (preserving `decay_ms`, `duration_scale`, `sharpness`, `freq_glide_hz`), Ramer-Douglas-Peucker spline simplification, strip disabled/muted layers. |
| `lhfx_simulate_hvbap` | Offline time-stepped simulation with packet telemetry (`$energy`, `$sharpness`, `$spread`, `$decay_ms`, `$base_freq_hz`), `WaveTextureModulator`, C.2 ballistic exit voices, and multi-device `SmartOffload`/`SmartCrossover` routing (`overlayIds`, `routingPolicy`). |
| `lhfx_preview_live` | Live 60 Hz playback over 128 KB SHM or UDP PlayerLite using reserved Creator preview hashes (`ReplaceByHash`/`StopByHash`, per-layer dispatch, `wave_shape`, `freq_glide_hz`, Wave 6 flags, `<= 5000 ms` duration cap). |
| `lhfx_preview_stop` | Immediate kill-switch stop + optional `StopByHash` (`Parametric` & `Control`) and `SetActiveGame` control packet. |
| `lhfx_convert_legacy` | Convert `.tact` (bHaptics), `.owo` (OWO Skin), or `.eff_asset` (TrueGear) to hardware-neutral `.lhfx` v1.1. |
| `lhfx_generate_from_audio` | Decode `.wav`, detect Spectral Flux transients, map Sub-Bass/Vibro/EMS layers. |
| `lhfx_bundle_pack` | Bundle `.lhfx` directory into `.lhfxpack` ZIP (`manifest.json` + `.sha256` sidecar) and validate pack structure. |

> **EMS Safety Note:** EMS checks apply a software charge cap inspired by IEC 60601-2-10 (`Q <= 25 uC` reference limit). Software limits do not certify or replace hardware electrical safety.

### MCP Resources
- `lhfx://spec/v1.1` (`text/markdown`)
- `lhfx://hardware/topologies` (`application/json`)
- `lhfx://telemetry/reference` (`application/json`)
- `lhfx://examples/minimal-impact` (`application/json`)
- `lhfx://examples/mute-override` (`application/json`)

### MCP Prompts
- `design_weapon_impact`
- `design_ems_effect`
- `design_continuous_loop`
- `convert_and_tune_legacy`
