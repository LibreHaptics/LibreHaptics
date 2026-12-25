// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Audio.Analysis;
using LibreHaptics.Creator.Audio.Decoders;
using LibreHaptics.Creator.Audio.Mapping;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Converters.Packaging;
using LibreHaptics.Creator.Core.Project;
using LibreHaptics.Creator.Core.Safety;
using LibreHaptics.Creator.Mcp.Protocol;
using LibreHaptics.Creator.Mcp.Services;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Creator.Mcp.Tools;

/// <summary>
/// Registry of 14 MCP tools, specification resources, and authoring prompts for programmatic .lhfx/.lhfxpack creation.
/// </summary>
public sealed class LibreHapticsMcpTools
{
    private readonly HapticSimulationEngine _simulator;
    private readonly LivePreviewRunner _previewRunner;
    private readonly StudioSafetyInterceptor _safety = new();

    public LibreHapticsMcpTools(
        HapticSimulationEngine? simulator = null,
        LivePreviewRunner? previewRunner = null)
    {
        _simulator = simulator ?? new HapticSimulationEngine();
        _previewRunner = previewRunner ?? new LivePreviewRunner();
    }

    public McpServerRegistry BuildRegistry()
    {
        var registry = new McpServerRegistry();
        RegisterTools(registry);
        RegisterResources(registry);
        RegisterPrompts(registry);
        return registry;
    }

    public void RegisterTools(McpServerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.RegisterTool(
            "lhfx_get_spec_reference",
            "Returns the authoritative LHFX v1.1 and ABI v1.1 Wave 6 specification: TCS coordinate axes, mixer buses, physical modalities, whitelisted layer parameters, software EMS charge cap inspired by IEC 60601-2-10 (Q <= 25 uC reference limit; software limits do not certify or replace hardware electrical safety), FNV-1a hashing rules, default_position=null inheritance, and Mute Override contract.",
            """{"type":"object","properties":{"topic":{"type":"string","enum":["all","tcs","abi","buses","modalities","telemetry","safety","hash"],"default":"all","description":"Optional specification section filter."}}}""",
            HandleGetSpecReference);

        registry.RegisterTool(
            "lhfx_list_hardware_topologies",
            "Lists all 13 LibreHaptics virtual hardware actuator topologies (including single-arm Tactosy L/R 3M and Tactosy2 L/R 6M) with TCS coordinates, vibro vs EMS actuator counts, zones, and actuator names.",
            """{"type":"object","properties":{"overlayId":{"type":"string","description":"Optional topology ID or alias filter (e.g. bhaptics_x40, bhaptics_x16, owo_skin, bhaptics_tactal, bhaptics_tactosy_arms, bhaptics_tactosy_left, bhaptics_tactosy_right, bhaptics_tactosy2_left, bhaptics_tactosy2_right, bhaptics_tactosy_hands, bhaptics_tactosy_feet, forcetube_stock, truegear_vest)."},"includeActuators":{"type":"boolean","default":true,"description":"When false, returns only summary counts per topology."}}}""",
            HandleListHardwareTopologies);

        registry.RegisterTool(
            "lhfx_compute_hash",
            "Computes the canonical case-insensitive lowercase ASCII 32-bit FNV-1a effect_hash (decimal uint + 0xHEX) matching ABI v1.1 ReplaceByHash / StopByHash across Creator, Core Daemon, and Smart Mods.",
            """{"type":"object","properties":{"effectId":{"type":"string","description":"Single metadata.id string to hash."},"effectIds":{"type":"array","items":{"type":"string"},"description":"Optional batch of effect IDs to hash."}}}""",
            HandleComputeHash);

        registry.RegisterTool(
            "lhfx_create_effect",
            "Creates a validated LHFX v1.1 haptic effect (.lhfx JSON) from high-level layer/spatial/telemetry parameters or an inline lhfxJson object, optionally optimizes it and saves it to outputPath.",
            """{"type":"object","properties":{"lhfxJson":{"type":"string","description":"Optional complete LHFX v1.1 JSON string to normalize/validate/write."},"id":{"type":"string","description":"metadata.id (lowercase ASCII, digits, _, -, .)."},"name":{"type":"string","description":"Human-readable effect name."},"author":{"type":"string","default":"LibreHaptics MCP"},"priority":{"type":"integer","minimum":0,"maximum":10,"default":5},"targetBus":{"type":"string","enum":["CRITICAL_IMPACT","WEAPON_RECOIL","ENVIRONMENT","PLAYER_VITALS","UI_FEEDBACK"],"default":"CRITICAL_IMPACT"},"tags":{"type":"array","items":{"type":"string"}},"inheritIncomingPosition":{"type":"boolean","default":false,"description":"When true (and no keyframes), emits default_position=null so Loom inherits runtime hit direction."},"spatialMode":{"type":"string","enum":["tcs_point","tcs_path"],"default":"tcs_point"},"defaultPosition":{"description":"TCS vector [x,y,z] or {x,y,z}. Ignored if inheritIncomingPosition=true and no keyframes."},"spreadRadius":{"type":"number","minimum":0.01,"maximum":2.5,"default":0.08},"attenuationCurve":{"type":"string","enum":["gaussian","linear","inverse_square"],"default":"gaussian"},"keyframes":{"type":"array","items":{"type":"object"},"description":"Optional tcs_path keyframes [{time_ms, position:[x,y,z], spread_radius?}]."},"telemetryBindings":{"type":"object","additionalProperties":{"type":"string"},"description":"Map of telemetry binding expressions (e.g. dynamic_energy, dynamic_freq, dynamic_sharpness)."},"layers":{"type":"array","items":{"type":"object"},"description":"Haptic synthesis layers (vibro, ems, thermal, pressure) with envelope, parameters, and optional motor_frames."},"optimize":{"type":"boolean","default":true,"description":"Run LhfxAssetOptimizer.OptimizeAndValidate before returning."},"allowMuteOverride":{"type":"boolean","default":false},"outputPath":{"type":"string","description":"Optional filesystem path to write the generated .lhfx file."}}}""",
            HandleCreateEffect);

        registry.RegisterTool(
            "lhfx_create_mute_override",
            "Generates a schema-valid disabled-layer intentional Mute Override .lhfx asset (lhfx_version 1.1, single 'muted_override' disabled layer = 0 active voices) using LhfxAssetOptimizer.CreateMuteOverride and optionally writes it to disk.",
            """{"type":"object","required":["effectId"],"properties":{"effectId":{"type":"string","description":"Target metadata.id to mute/silence in an override pack."},"targetBus":{"type":"string","enum":["CRITICAL_IMPACT","WEAPON_RECOIL","ENVIRONMENT","PLAYER_VITALS","UI_FEEDBACK"],"default":"ENVIRONMENT"},"name":{"type":"string","description":"Optional human-readable display name."},"outputPath":{"type":"string","description":"Optional .lhfx output file path."}}}""",
            HandleCreateMuteOverride);

        registry.RegisterTool(
            "lhfx_read_effect",
            "Reads an existing .lhfx effect or .lhfxproj creator project file from disk (or raw json) and inspects metadata, FNV-1a hash, spatial inheritance, duration, and layer summary.",
            """{"type":"object","properties":{"filePath":{"type":"string","description":"Path to a .lhfx or .lhfxproj file."},"json":{"type":"string","description":"Alternative inline .lhfx or .lhfxproj JSON string."}}}""",
            HandleReadEffect);

        registry.RegisterTool(
            "lhfx_validate_effect",
            "Validates an .lhfx asset against LHFX v1.1 schema rules, software EMS charge cap inspired by IEC 60601-2-10 (Q <= 25 uC reference limit; software limits do not certify or replace hardware electrical safety), telemetry AST expression compilation, and optimizer checks.",
            """{"type":"object","properties":{"filePath":{"type":"string","description":"Path to an .lhfx file."},"lhfxJson":{"type":"string","description":"Inline .lhfx JSON string."},"allowMuteOverride":{"type":"boolean","default":false}}}""",
            HandleValidateEffect);

        registry.RegisterTool(
            "lhfx_optimize_effect",
            "Runs LhfxAssetOptimizer.OptimizeAndValidate (whitelists parameters, Ramer-Douglas-Peucker spline simplification, strips disabled/muted layers when enabled) and optionally writes the result.",
            """{"type":"object","properties":{"filePath":{"type":"string"},"lhfxJson":{"type":"string"},"stripDisabledLayers":{"type":"boolean","default":true},"stripMutedLayers":{"type":"boolean","default":true},"splineToleranceEpsilon":{"type":"number","minimum":0.0,"maximum":0.1,"default":0.0015},"allowMuteOverride":{"type":"boolean","default":false},"outputPath":{"type":"string"}}}""",
            HandleOptimizeEffect);

        registry.RegisterTool(
            "lhfx_simulate_hvbap",
            "Simulates an .lhfx effect offline across time (ADSR envelopes, Catmull-Rom splines, motor_frames, dynamic packet/inline formulas, WaveTextureModulator, C.2 ballistic exit voices, and multi-device H-VBAP routing).",
            """{"type":"object","properties":{"filePath":{"type":"string"},"lhfxJson":{"type":"string"},"overlayId":{"type":"string","default":"bhaptics_x40"},"overlayIds":{"type":"array","items":{"type":"string"},"description":"Optional list of overlays for multi-device SmartOffload/SmartCrossover routing simulation."},"routingPolicy":{"type":"object","properties":{"zoneFallback":{"type":"string","enum":["SmartOffload","AlwaysMirror","StrictZones"]},"hybridModality":{"type":"string","enum":["SmartCrossover","ExclusiveSplit","LayeredBoost","MirrorAll"]},"vibroDuckingUnderEms":{"type":"number","minimum":0.0,"maximum":1.0},"antiTetanusVibroFallback":{"type":"boolean"}}},"packetTelemetry":{"type":"object","properties":{"energy":{"type":"number"},"sharpness":{"type":"number"},"spread":{"type":"number"},"decayMs":{"type":"number"},"baseFreqHz":{"type":"number"},"freqGlideHz":{"type":"number"},"posX":{"type":"number"},"posY":{"type":"number"},"posZ":{"type":"number"},"zoneHint":{"type":"string"},"busId":{"type":"string"}},"description":"Optional synthetic LH_EventPacket values populating $energy, $sharpness, $spread, $decay_ms, $base_freq_hz, $freq_glide_hz, $pos_x/y/z."},"stepMs":{"type":"integer","minimum":1,"maximum":250,"default":20},"totalDurationMs":{"type":"integer","minimum":10,"maximum":10000},"incomingPosition":{"description":"Optional incoming TCS vector [x,y,z] used when default_position is null."},"spreadRadiusOverride":{"type":"number","minimum":0.01,"maximum":2.5},"telemetryOverrides":{"type":"object","additionalProperties":{"type":"number"},"description":"Telemetry variable overrides (e.g. player_hp, last_damage, damage_type, vehicle_rpm)."}}}""",
            HandleSimulateHvbap);

        registry.RegisterTool(
            "lhfx_preview_live",
            "Streams a live haptic preview over LibreHaptics 128 KB SHM or UDP PlayerLite with Wave 6 modality flags (PreferEms|SuppressVibro for EMS-only), reserved Creator preview hash (ReplaceByHash/StopByHash), software EMS charge capping (Q <= 25 uC reference inspired by IEC 60601-2-10), and a strict <= 5000 ms duration cap.",
            """{"type":"object","properties":{"filePath":{"type":"string"},"lhfxJson":{"type":"string"},"transport":{"type":"string","enum":["auto","shm","udp"],"default":"auto"},"udpHost":{"type":"string","default":"127.0.0.1"},"udpPort":{"type":"integer","default":19800},"customShmFilePath":{"type":"string"},"maxDurationMs":{"type":"integer","minimum":20,"maximum":5000,"default":2000},"incomingPosition":{"description":"Optional incoming TCS vector [x,y,z]."},"packetTelemetry":{"type":"object","properties":{"energy":{"type":"number"},"sharpness":{"type":"number"},"spread":{"type":"number"},"decayMs":{"type":"number"},"baseFreqHz":{"type":"number"},"freqGlideHz":{"type":"number"},"posX":{"type":"number"},"posY":{"type":"number"},"posZ":{"type":"number"},"zoneHint":{"type":"string"},"busId":{"type":"string"}},"description":"Optional synthetic LH_EventPacket values populating $energy, $sharpness, $spread, $decay_ms, $base_freq_hz, $freq_glide_hz, $pos_x/y/z."},"telemetryOverrides":{"type":"object","additionalProperties":{"type":"number"}}}}""",
            HandlePreviewLive);

        registry.RegisterTool(
            "lhfx_preview_stop",
            "Sends an immediate EmergencyStop kill-switch packet to IPC SHM / UDP, optionally dispatching Wave 6 StopByHash for a specific effectId and/or SetActiveGame control packet.",
            """{"type":"object","properties":{"transport":{"type":"string","enum":["auto","shm","udp"],"default":"auto"},"udpHost":{"type":"string","default":"127.0.0.1"},"udpPort":{"type":"integer","default":19800},"customShmFilePath":{"type":"string"},"stopEffectId":{"type":"string","description":"Optional effect metadata.id to stop via Wave 6 StopByHash (both Parametric and Control packets)."},"activeGameId":{"type":"string","description":"Optional <= 24-byte UTF-8 game ID to switch Core Daemon active game profile via SetActiveGame control packet."}}}""",
            HandlePreviewStop);

        registry.RegisterTool(
            "lhfx_convert_legacy",
            "Converts legacy bHaptics (.tact), OWO (.owo), or TrueGear (.eff_asset) effects into hardware-neutral LHFX v1.1 and optionally optimizes and saves to disk.",
            """{"type":"object","required":["format"],"properties":{"format":{"type":"string","enum":["tact","owo","truegear"]},"inputFilePath":{"type":"string"},"content":{"type":"string","description":"Inline legacy file contents when inputFilePath is omitted."},"effectId":{"type":"string","description":"Target metadata.id for the converted LHFX asset."},"optimize":{"type":"boolean","default":true},"outputPath":{"type":"string"}}}""",
            HandleConvertLegacy);

        registry.RegisterTool(
            "lhfx_generate_from_audio",
            "Decodes a RIFF/WAV file via WavAudioDecoder, detects Spectral Flux transients, maps sub-bass/vibro/EMS layers via AudioToHapticMapper, and outputs a valid LHFX v1.1 asset.",
            """{"type":"object","required":["wavFilePath"],"properties":{"wavFilePath":{"type":"string"},"effectId":{"type":"string"},"effectName":{"type":"string"},"targetBus":{"type":"string","enum":["CRITICAL_IMPACT","WEAPON_RECOIL","ENVIRONMENT","PLAYER_VITALS","UI_FEEDBACK"],"default":"CRITICAL_IMPACT"},"sensitivityThreshold":{"type":"number","minimum":0.05,"maximum":1.0,"default":0.35},"debounceMs":{"type":"number","minimum":10,"maximum":500,"default":40},"generateEmsSnap":{"type":"boolean","default":true},"generateSubBass":{"type":"boolean","default":true},"outputPath":{"type":"string"}}}""",
            HandleGenerateFromAudio);

        registry.RegisterTool(
            "lhfx_bundle_pack",
            "Packages a directory of .lhfx effects into a deterministic .lhfxpack ZIP archive with manifest.json (SHA-256 payload digest) and .sha256 sidecar, then validates the pack structure.",
            """{"type":"object","required":["sourceDirectory","outputPackPath","packId","name"],"properties":{"sourceDirectory":{"type":"string"},"outputPackPath":{"type":"string"},"packId":{"type":"string"},"name":{"type":"string"},"version":{"type":"string","default":"1.0.0"},"author":{"type":"string","default":"LibreHaptics MCP"},"description":{"type":"string","default":""},"targetGameId":{"type":"string","default":"generic"},"minLhVersion":{"type":"string","default":"1.1"},"supportedHardware":{"type":"array","items":{"type":"string"}}}}""",
            HandleBundlePack);
    }

    public void RegisterResources(McpServerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.RegisterResource(
            "lhfx://spec/v1.1",
            "LHFX v1.1 & ABI v1.1 Wave 6 Specification",
            "Complete coordinate system (TCS), mixer buses, whitelisted parameters, FNV-1a hashing, default_position=null inheritance, Mute Override, and software EMS charge-cap guide (inspired by IEC 60601-2-10; software limits do not certify or replace hardware electrical safety).",
            "text/markdown",
            _ => Task.FromResult(new McpResourceContents("lhfx://spec/v1.1", "text/markdown", BuildSpecMarkdown())));

        registry.RegisterResource(
            "lhfx://hardware/topologies",
            "Hardware Actuator Topologies (TCS)",
            "All 13 virtual hardware overlays with actuator TCS coordinates, normals, zone hints, and EMS flags.",
            "application/json",
            _ =>
            {
                var all = HardwareTopologyPresets.AllOverlayIds.Select(id =>
                {
                    var acts = HardwareTopologyPresets.CreateById(id);
                    return new
                    {
                        overlayId = id,
                        actuatorCount = acts.Count,
                        vibroCount = acts.Count(a => !a.IsEms),
                        emsCount = acts.Count(a => a.IsEms),
                        actuators = acts.Select(a => new
                        {
                            a.Index,
                            a.Name,
                            pos = new[] { a.PositionTcs.X, a.PositionTcs.Y, a.PositionTcs.Z },
                            zone = a.Zone.ToString(),
                            a.IsFront,
                            a.IsEms
                        })
                    };
                });
                return Task.FromResult(new McpResourceContents(
                    "lhfx://hardware/topologies",
                    "application/json",
                    JsonSerializer.Serialize(all, McpJson.IndentedOptions)));
            });

        registry.RegisterResource(
            "lhfx://telemetry/reference",
            "Telemetry Variables & AST Formula Reference",
            "Built-in TelemetryContext default variables and FastFormulaCompiler AST functions.",
            "application/json",
            _ =>
            {
                var ctx = new TelemetryContext();
                var payload = new
                {
                    defaultVariables = ctx.GetAllSnapshot(),
                    functions = new[]
                    {
                        "Clamp(val, min, max)",
                        "Lerp(a, b, t)",
                        "SmoothStep(edge0, edge1, x)",
                        "If(cond, trueVal, falseVal)",
                        "Abs(x)",
                        "Sqrt(x)",
                        "Sin(rad)",
                        "Cos(rad)",
                        "Pow(base, exp)"
                    },
                    operators = new[] { "+", "-", "*", "/", "%", "^", "==", "!=", "<", "<=", ">", ">=", "&&", "||" },
                    standardBindings = new[] { "dynamic_energy", "dynamic_sharpness", "dynamic_freq" }
                };
                return Task.FromResult(new McpResourceContents(
                    "lhfx://telemetry/reference",
                    "application/json",
                    JsonSerializer.Serialize(payload, McpJson.IndentedOptions)));
            });

        registry.RegisterResource(
            "lhfx://examples/minimal-impact",
            "Starter Example: Kinetic Shotgun Impact (LHFX v1.1)",
            "Valid minimal multi-layer kinetic + sub-bass example demonstrating inheritIncomingPosition and telemetry bindings.",
            "application/json",
            _ =>
            {
                var example = CreateStarterImpactAsset();
                return Task.FromResult(new McpResourceContents(
                    "lhfx://examples/minimal-impact",
                    "application/json",
                    LhfxSerializer.Serialize(example, indented: true)));
            });

        registry.RegisterResource(
            "lhfx://examples/mute-override",
            "Starter Example: Intentional Mute Override (LHFX v1.1)",
            "Schema-valid disabled-layer Mute Override example (0 active voices) with metadata.tags containing 'mute_override'.",
            "application/json",
            _ =>
            {
                var mute = LhfxAssetOptimizer.CreateMuteOverride("ambient_hum", "ENVIRONMENT", "Silence Ambient Hum");
                return Task.FromResult(new McpResourceContents(
                    "lhfx://examples/mute-override",
                    "application/json",
                    LhfxSerializer.Serialize(mute, indented: true)));
            });
    }

    public void RegisterPrompts(McpServerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.RegisterPrompt(
            "design_weapon_impact",
            "Guides an LLM step-by-step to synthesize, validate, and H-VBAP simulate a multi-layer weapon impact or recoil effect in LHFX v1.1.",
            new[]
            {
                new McpPromptArgument("weaponType", "e.g. shotgun, sword_slash, railgun, arrow", true),
                new McpPromptArgument("hitZone", "e.g. torso, hand_right, inherit_incoming", false),
                new McpPromptArgument("intensityPreset", "e.g. subtle, crisp, heavy", false)
            },
            (args, _) =>
            {
                string weapon = args.TryGetValue("weaponType", out string? w) && !string.IsNullOrWhiteSpace(w) ? w : "shotgun";
                string zone = args.TryGetValue("hitZone", out string? z) && !string.IsNullOrWhiteSpace(z) ? z : "inherit_incoming";
                string preset = args.TryGetValue("intensityPreset", out string? p) && !string.IsNullOrWhiteSpace(p) ? p : "heavy";

                string promptText = $"""
                    Design a production LHFX v1.1 haptic effect for '{weapon}' (zone='{zone}', preset='{preset}'):
                    1. Call `lhfx_get_spec_reference` (if needed) to verify whitelisted parameters and TCS bounds.
                    2. Combine a punchy transient `vibro` layer (`attack_ms` 1-5, `base_freq_hz` 160-240, `active_braking`: true) with an optional sub-bass chest layer (`base_freq_hz` 35-55, `glide_hz` -15).
                    3. Set `inheritIncomingPosition: true` when direction comes dynamically from the game, or specify `defaultPosition` in TCS `X[-2..2], Y[-2..2], Z[-1..1]`.
                    4. Call `lhfx_create_effect` with `optimize: true` and `targetBus`: `WEAPON_RECOIL` or `CRITICAL_IMPACT`.
                    5. Verify spatial spread on both `bhaptics_x40` and `truegear_vest` using `lhfx_simulate_hvbap`.
                    """;

                return Task.FromResult(new McpPromptResult(
                    "Multi-layer weapon impact authoring workflow",
                    new[] { new McpPromptMessage("user", new McpContentBlock("text", promptText)) }));
            });

        registry.RegisterPrompt(
            "design_ems_effect",
            "Guides an LLM to author an EMS muscle-stimulation effect within the software charge cap inspired by IEC 60601-2-10 (OWO Skin / TrueGear biceps; software limits do not certify or replace hardware electrical safety).",
            new[]
            {
                new McpPromptArgument("sensation", "e.g. recoil_kick, electrical_shock, arm_strain", true),
                new McpPromptArgument("muscleGroup", "e.g. pectoral_r, arm_left, abdominal", false),
                new McpPromptArgument("safetyNote", "Additional safety or comfort constraint", false)
            },
            (args, _) =>
            {
                string sensation = args.TryGetValue("sensation", out string? s) && !string.IsNullOrWhiteSpace(s) ? s : "recoil_kick";
                string muscle = args.TryGetValue("muscleGroup", out string? m) && !string.IsNullOrWhiteSpace(m) ? m : "arm_right";
                string note = args.TryGetValue("safetyNote", out string? n) ? n : "Stay within the 25 uC software charge cap (inspired by IEC 60601-2-10)";

                string promptText = $"""
                    Design an EMS haptic effect for '{sensation}' targeting '{muscle}' ({note}):
                    - Stay within the software charge cap inspired by IEC 60601-2-10: Q = (intensity * 100 mA * pulse_width_us) / 1000 <= 25.0 uC (software limits do not certify or replace hardware electrical safety).
                    - At `pulse_width_us`: 200, keep `intensity` <= 1.0 (20 uC safe margin; never design > 25 uC peaks).
                    - Set `modality`: "ems", `allow_ems`: true, `wave_shape`: "biphasic_square" or "sine", and `muscle_group_hint`: "{muscle}".
                    - Simulate with `lhfx_simulate_hvbap` using `overlayId`: "owo_skin" and confirm `emsSafety.anyLayerExceeded25MicroCoulombs == false`.
                    """;

                return Task.FromResult(new McpPromptResult(
                    "EMS design workflow (software charge cap inspired by IEC 60601-2-10)",
                    new[] { new McpPromptMessage("user", new McpContentBlock("text", promptText)) }));
            });

        registry.RegisterPrompt(
            "design_continuous_loop",
            "Guides an LLM to build a telemetry-driven continuous haptic effect (engine RPM, heartbeat vitals, shield hum).",
            new[]
            {
                new McpPromptArgument("sourceName", "e.g. car_engine, low_hp_heartbeat, stamina_breath", true),
                new McpPromptArgument("telemetryVariable", "e.g. vehicle_rpm, player_hp, speed_m_s", false)
            },
            (args, _) =>
            {
                string source = args.TryGetValue("sourceName", out string? s) && !string.IsNullOrWhiteSpace(s) ? s : "car_engine";
                string varName = args.TryGetValue("telemetryVariable", out string? v) && !string.IsNullOrWhiteSpace(v) ? v : "vehicle_rpm";

                string promptText = $"""
                    Design a telemetry-modulated LHFX v1.1 effect '{source}' driven by '{varName}':
                    1. Pick bus `ENVIRONMENT` or `PLAYER_VITALS` (never occupy `CRITICAL_IMPACT` for continuous beds).
                    2. Author `telemetryBindings` (`dynamic_energy`, `dynamic_freq`) using `Clamp`, `Lerp`, or `SmoothStep` over `{varName}`.
                    3. Create via `lhfx_create_effect` and run `lhfx_simulate_hvbap` at low and high `telemetryOverrides` values to verify monotonic scaling without harsh clipping.
                    """;

                return Task.FromResult(new McpPromptResult(
                    "Telemetry-bound continuous loop authoring workflow",
                    new[] { new McpPromptMessage("user", new McpContentBlock("text", promptText)) }));
            });

        registry.RegisterPrompt(
            "convert_and_tune_legacy",
            "Guides conversion of legacy .tact/.owo/.eff_asset files into hardware-neutral LHFX v1.1 and validation against modern hardware topologies.",
            new[]
            {
                new McpPromptArgument("sourceFormat", "tact | owo | truegear", true),
                new McpPromptArgument("targetHardware", "e.g. bhaptics_x40, owo_skin, truegear_vest", false)
            },
            (args, _) =>
            {
                string fmt = args.TryGetValue("sourceFormat", out string? f) && !string.IsNullOrWhiteSpace(f) ? f : "tact";
                string hw = args.TryGetValue("targetHardware", out string? h) && !string.IsNullOrWhiteSpace(h) ? h : "bhaptics_x40";

                string promptText = $"""
                    Convert and modernize a '{fmt}' legacy haptic asset for hardware-neutral LHFX v1.1 playback:
                    1. Call `lhfx_convert_legacy` with `format: "{fmt}"` and `optimize: true`.
                    2. Inspect `lhfx_validate_effect` and ensure `device_filter` stays null unless intentionally hardware-locked.
                    3. Simulate on `{hw}` using `lhfx_simulate_hvbap` and tune `spreadRadius` or add a sub-bass layer via `lhfx_create_effect`.
                    """;

                return Task.FromResult(new McpPromptResult(
                    "Legacy haptic asset conversion and tuning workflow",
                    new[] { new McpPromptMessage("user", new McpContentBlock("text", promptText)) }));
            });
    }

    private Task<McpToolCallResult> HandleGetSpecReference(JsonElement? args, CancellationToken ct)
    {
        string topic = (McpArg.GetString(args, "topic") ?? "all").Trim().ToLowerInvariant();

        var spec = new Dictionary<string, object>();
        if (topic is "all" or "tcs")
        {
            spec["tcs"] = new
            {
                axes = new
                {
                    x = "[-2.0, +2.0] horizontal (-left, +right; +/-1.0 torso sides, +/-1.68 hands)",
                    y = "[-2.0, +2.0] vertical (+1.0 clavicles, 0.0 solar plexus, -1.0 waist, >1.0 head, <-1.0 legs/feet)",
                    z = "[-1.0, +1.0] depth (+1.0 front sternum, -1.0 back shoulder blades)"
                },
                spreadRadius = "[0.01, 2.50] meters (0.03 point rapier, 0.08 standard impact, 0.30 blast wave, 2.50 full-body)",
                inheritIncomingPosition = "Set spatial.default_position = null (and no keyframes) so Loom uses incoming runtime hit vector."
            };
        }

        if (topic is "all" or "buses")
        {
            spec["buses"] = new[]
            {
                new { name = "CRITICAL_IMPACT", priorityRank = 0, note = "Damage, explosions, hits; highest priority" },
                new { name = "WEAPON_RECOIL", priorityRank = 1, note = "Triggers, shots, bow release, melee swing" },
                new { name = "ENVIRONMENT", priorityRank = 2, note = "Rain, wind, engine idle, ambient textures" },
                new { name = "PLAYER_VITALS", priorityRank = 3, note = "Heartbeat, breathing, stamina/mana states" },
                new { name = "UI_FEEDBACK", priorityRank = 4, note = "Menu clicks, notifications, tool preview frames" }
            };
        }

        if (topic is "all" or "modalities")
        {
            spec["modalities"] = new
            {
                vibro = new[] { "base_freq_hz", "freq_glide_hz", "glide_hz", "intensity", "sharpness", "decay_ms", "duration_scale", "wave_shape", "active_braking", "allow_ems", "penetration_depth", "exit_dir_x", "exit_dir_y", "exit_dir_z", "pos_x", "pos_y", "pos_z", "spread_radius", "motor_frames", "transition_mode", "transition_ms" },
                ems = new[] { "pulse_width_us", "intensity", "base_freq_hz", "freq_glide_hz", "sharpness", "decay_ms", "duration_scale", "muscle_group_hint", "wave_shape", "allow_ems", "pos_x", "pos_y", "pos_z", "spread_radius", "motor_frames", "transition_mode", "transition_ms" },
                thermal = new[] { "temp_delta_c", "temp_bias", "ramp_rate_c_per_s", "heating_rate", "intensity", "decay_ms", "duration_scale", "pos_x", "pos_y", "pos_z", "spread_radius" },
                pressure = new[] { "target_pressure_kpa", "pressure_level", "hold_duration_ms", "hold_ms", "intensity", "decay_ms", "duration_scale", "pos_x", "pos_y", "pos_z", "spread_radius" },
                waveShapes = new[] { "sine", "triangle", "square", "noise", "impulse" }
            };
        }

        if (topic is "all" or "abi")
        {
            spec["abiWave6"] = new
            {
                packetBytes = 64,
                shmBytes = 131072,
                payloadTypes = Enum.GetNames<LH_PayloadType>(),
                controlOps = Enum.GetNames<LH_ControlOp>(),
                flags = new
                {
                    preferEms = (ushort)LH_Flags.PreferEms,
                    suppressEms = (ushort)LH_Flags.SuppressEms,
                    replaceByHash = (ushort)LH_Flags.ReplaceByHash,
                    stopByHash = (ushort)LH_Flags.StopByHash,
                    sustained = (ushort)LH_Flags.Sustained,
                    suppressVibro = (ushort)LH_Flags.SuppressVibro
                },
                previewHashRule = "Creator/MCP live preview uses reserved internal hashes (CreatorPreviewEffectHash / ComputePreviewLayerHash) with ReplaceByHash and StopByHash so Player replaces and cancels preview voices without colliding with real game effect IDs.",
                muteOverrideRule = "Intentional mute override files use a single disabled layer ('muted_override', enabled=false, 0 active voices), metadata.tags=['mute_override'], and allowMuteOverride=true during optimization."
            };
        }

        if (topic is "all" or "hash")
        {
            spec["hash"] = new
            {
                algorithm = "FNV-1a 32-bit",
                offsetBasis = "0x811C9DC5",
                prime = "0x01000193",
                canonicalization = "ASCII uppercase A-Z converted to a-z (without trimming whitespace) before hashing UTF-8 bytes; empty/null -> 0.",
                vectors = new
                {
                    Flashlight = LH_EffectHash.ComputeHex("Flashlight"),
                    Shotgun2x = LH_EffectHash.ComputeHex("Shotgun2x")
                }
            };
        }

        if (topic is "all" or "telemetry")
        {
            spec["telemetry"] = new
            {
                variables = new TelemetryContext().GetAllSnapshot(),
                packetVariables = new[] { "energy", "sharpness", "attack_sharpness", "base_freq_hz", "freq_glide_hz", "decay_ms", "spread", "spread_radius", "pos_x", "pos_y", "pos_z", "zone_hint", "bus_id" },
                bindings = new[] { "dynamic_energy", "dynamic_sharpness", "dynamic_freq", "layers.<layerId>.<param>" },
                functions = new[] { "Clamp(v,min,max)", "Lerp(a,b,t)", "SmoothStep(e0,e1,x)", "If(c,t,f)", "Abs(x)", "Sqrt(x)", "Sin(x)", "Cos(x)", "Pow(b,e)" }
            };
        }

        if (topic is "all" or "safety")
        {
            spec["safety"] = new
            {
                emsLimitMicroCoulombs = StudioSafetyInterceptor.MaxChargeMicroCoulombs,
                emsFormula = "Q(uC) = (intensity * maxCurrentMa[100mA] * pulse_width_us) / 1000 <= 25.0",
                maxPreviewDurationMs = LivePreviewRunner.HardMaxDurationMs
            };
        }

        return Task.FromResult(McpToolCallResult.OkJson(spec));
    }

    private Task<McpToolCallResult> HandleListHardwareTopologies(JsonElement? args, CancellationToken ct)
    {
        string? filterId = McpArg.GetString(args, "overlayId");
        bool includeActuators = McpArg.GetBool(args, "includeActuators", true);

        IReadOnlyList<string> ids = string.IsNullOrWhiteSpace(filterId)
            ? HardwareTopologyPresets.AllOverlayIds
            : new[] { filterId.Trim() };

        var result = ids.Select(id =>
        {
            var acts = HardwareTopologyPresets.CreateById(id);
            return new
            {
                overlayId = id,
                resolvedHardwareId = acts.Count > 0 ? acts[0].HardwareId : id,
                actuatorCount = acts.Count,
                vibroCount = acts.Count(a => !a.IsEms),
                emsCount = acts.Count(a => a.IsEms),
                zones = acts.Select(a => a.Zone.ToString()).Distinct().ToList(),
                actuators = includeActuators
                    ? acts.Select(a => (object)new
                    {
                        a.Index,
                        a.Name,
                        pos = new[] { a.PositionTcs.X, a.PositionTcs.Y, a.PositionTcs.Z },
                        zone = a.Zone.ToString(),
                        a.IsFront,
                        a.IsEms
                    }).ToList()
                    : null
            };
        }).ToList();

        return Task.FromResult(McpToolCallResult.OkJson(new { topologies = result }));
    }

    private Task<McpToolCallResult> HandleComputeHash(JsonElement? args, CancellationToken ct)
    {
        string? single = McpArg.GetString(args, "effectId");
        var batch = McpArg.GetStringList(args, "effectIds") ?? new List<string>();

        if (!string.IsNullOrEmpty(single) && batch.Count == 0)
        {
            uint hash = LH_EffectHash.ComputeFnv1a32(single);
            return Task.FromResult(McpToolCallResult.OkJson(new
            {
                effectId = single,
                canonicalId = single.ToLowerInvariant(),
                hashUint = hash,
                hashHex = LH_EffectHash.FormatHex(hash)
            }));
        }

        var items = new List<object>();
        if (!string.IsNullOrEmpty(single)) batch.Insert(0, single);
        foreach (string item in batch)
        {
            uint h = LH_EffectHash.ComputeFnv1a32(item);
            items.Add(new
            {
                effectId = item,
                canonicalId = item.ToLowerInvariant(),
                hashUint = h,
                hashHex = LH_EffectHash.FormatHex(h)
            });
        }

        if (items.Count == 0)
        {
            return Task.FromResult(McpToolCallResult.Error("Provide 'effectId' or 'effectIds'."));
        }

        return Task.FromResult(McpToolCallResult.OkJson(new { hashes = items }));
    }

    private Task<McpToolCallResult> HandleCreateEffect(JsonElement? args, CancellationToken ct)
    {
        LhfxAsset asset = BuildAssetFromArgs(args);

        bool optimize = McpArg.GetBool(args, "optimize", true);
        bool allowMuteOverride = McpArg.GetBool(args, "allowMuteOverride", false)
            || (asset.Metadata.Tags?.Any(t => string.Equals(t, "mute_override", StringComparison.OrdinalIgnoreCase)) ?? false);

        if (optimize)
        {
            asset = LhfxAssetOptimizer.OptimizeAndValidate(
                asset,
                stripDisabledLayers: true,
                stripMutedLayers: true,
                allowMuteOverride: allowMuteOverride);
        }

        var validationErrors = LhfxSerializer.Validate(asset);
        string? outputPath = McpArg.GetString(args, "outputPath");
        string? savedPath = null;
        if (!string.IsNullOrWhiteSpace(outputPath) && validationErrors.Count == 0)
        {
            savedPath = WriteAssetFile(asset, outputPath);
        }

        string json = LhfxSerializer.Serialize(asset, indented: true);
        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            valid = validationErrors.Count == 0,
            validationErrors,
            effectId = asset.Metadata.Id,
            effectHashHex = LH_EffectHash.ComputeHex(asset.Metadata.Id),
            effectHashUint = LH_EffectHash.ComputeFnv1a32(asset.Metadata.Id),
            inheritIncomingPosition = asset.Spatial?.DefaultPosition is null,
            estimatedDurationMs = HapticSimulationEngine.ComputeTotalDurationMs(asset),
            layerCount = asset.Layers.Count,
            savedPath,
            lhfxJson = json
        }));
    }

    private Task<McpToolCallResult> HandleCreateMuteOverride(JsonElement? args, CancellationToken ct)
    {
        string? effectId = McpArg.GetString(args, "effectId");
        if (string.IsNullOrWhiteSpace(effectId))
        {
            return Task.FromResult(McpToolCallResult.Error("Required parameter 'effectId' is missing."));
        }

        string bus = McpArg.GetString(args, "targetBus", "ENVIRONMENT") ?? "ENVIRONMENT";
        string? name = McpArg.GetString(args, "name");

        var asset = LhfxAssetOptimizer.CreateMuteOverride(effectId, bus, name);
        var validationErrors = LhfxSerializer.Validate(asset);

        string? outputPath = McpArg.GetString(args, "outputPath");
        string? savedPath = null;
        if (!string.IsNullOrWhiteSpace(outputPath) && validationErrors.Count == 0)
        {
            savedPath = WriteAssetFile(asset, outputPath);
        }

        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            valid = validationErrors.Count == 0,
            validationErrors,
            effectId = asset.Metadata.Id,
            effectHashHex = LH_EffectHash.ComputeHex(asset.Metadata.Id),
            isMuteOverride = true,
            savedPath,
            lhfxJson = LhfxSerializer.Serialize(asset, indented: true)
        }));
    }

    private Task<McpToolCallResult> HandleReadEffect(JsonElement? args, CancellationToken ct)
    {
        string? filePath = McpArg.GetString(args, "filePath");
        string? inlineJson = McpArg.GetString(args, "json");

        LhfxAsset asset;
        string sourceType;

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            if (!File.Exists(filePath))
            {
                return Task.FromResult(McpToolCallResult.Error($"File not found: {filePath}"));
            }

            if (filePath.EndsWith(".lhfxproj", StringComparison.OrdinalIgnoreCase))
            {
                var proj = LhfxProjectDocument.LoadFromFile(filePath);
                asset = proj.Asset;
                sourceType = "lhfxproj";
            }
            else
            {
                asset = LhfxSerializer.DeserializeFromFile(filePath);
                sourceType = "lhfx";
            }
        }
        else if (!string.IsNullOrWhiteSpace(inlineJson))
        {
            using var probe = JsonDocument.Parse(inlineJson);
            if (probe.RootElement.TryGetProperty("asset", out _))
            {
                var proj = JsonSerializer.Deserialize<LhfxProjectDocument>(inlineJson)
                    ?? throw new InvalidOperationException("Failed to deserialize .lhfxproj JSON.");
                asset = proj.Asset;
                sourceType = "lhfxproj";
            }
            else
            {
                asset = LhfxSerializer.Deserialize(inlineJson);
                sourceType = "lhfx";
            }
        }
        else
        {
            return Task.FromResult(McpToolCallResult.Error("Provide either 'filePath' or 'json'."));
        }

        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            sourceType,
            effectId = asset.Metadata.Id,
            effectHashHex = LH_EffectHash.ComputeHex(asset.Metadata.Id),
            effectHashUint = LH_EffectHash.ComputeFnv1a32(asset.Metadata.Id),
            targetBus = asset.Metadata.TargetBus,
            priority = asset.Metadata.Priority,
            inheritIncomingPosition = asset.Spatial?.DefaultPosition is null,
            estimatedDurationMs = HapticSimulationEngine.ComputeTotalDurationMs(asset),
            layers = asset.Layers.Select(l => new
            {
                l.Id,
                l.Modality,
                l.Enabled,
                l.IsMuted,
                l.TimeOffsetMs,
                l.ZoneHint,
                hasMotorFrames = SimpleMotorFrameCodec.TryGetExplicitFrames(l, out _),
                durationMs = l.Envelope != null ? l.Envelope.AttackMs + l.Envelope.DecayMs + l.Envelope.ReleaseMs : 0f
            }).ToList(),
            lhfxJson = LhfxSerializer.Serialize(asset, indented: true)
        }));
    }

    private Task<McpToolCallResult> HandleValidateEffect(JsonElement? args, CancellationToken ct)
    {
        var asset = LoadAssetFromArgs(args);
        var errors = LhfxSerializer.Validate(asset);
        var warnings = new List<string>();

        bool isMuteOverride = asset.Metadata.Tags?.Any(t => string.Equals(t, "mute_override", StringComparison.OrdinalIgnoreCase)) ?? false;
        if (asset.Layers.Count == 0 && !isMuteOverride)
        {
            warnings.Add("Asset has 0 layers without a 'mute_override' tag; optimizer strips 0-layer assets unless allowMuteOverride=true.");
        }

        // Telemetry AST check (asset bindings + inline string formulas inside layer parameters)
        var compiler = new FastFormulaCompiler();
        if (asset.TelemetryBindings != null)
        {
            foreach (var kvp in asset.TelemetryBindings)
            {
                try
                {
                    _ = compiler.Compile(kvp.Value);
                }
                catch (Exception ex)
                {
                    errors.Add($"Telemetry binding '{kvp.Key}' syntax error: {ex.Message}");
                }
            }
        }

        foreach (var layer in asset.Layers)
        {
            if (layer.Parameters == null) continue;
            foreach (var key in HapticSimulationEngine.InlineFormulaKeys)
            {
                if (!layer.Parameters.TryGetValue(key, out var raw) || raw == null) continue;
                string? rawStr = raw is JsonElement je && je.ValueKind == JsonValueKind.String
                    ? je.GetString()
                    : raw as string;
                if (string.IsNullOrWhiteSpace(rawStr)) continue;
                string trimmed = rawStr.Trim();
                if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;
                try
                {
                    _ = compiler.Compile(trimmed);
                }
                catch (Exception ex)
                {
                    errors.Add($"Layer '{layer.Id}' parameter '{key}' formula syntax error: {ex.Message}");
                }
            }
        }

        // Software EMS charge-cap check (inspired by IEC 60601-2-10)
        bool emsOverLimit = false;
        float maxUc = 0f;
        foreach (var layer in asset.Layers)
        {
            if (!HapticSimulationEngine.IsEmsLayer(layer)) continue;
            float intensity = HapticSimulationEngine.GetParamFloat(layer.Parameters, "intensity", 0.5f);
            int pwUs = Math.Clamp((int)MathF.Round(HapticSimulationEngine.GetParamFloat(layer.Parameters, "pulse_width_us", 180f)), 20, 500);
            float uc = (intensity * 100.0f * pwUs) / 1000.0f;
            maxUc = Math.Max(maxUc, uc);
            var (_, _, trimmed) = _safety.ValidateEmsPulse(intensity, pwUs);
            if (trimmed)
            {
                emsOverLimit = true;
                warnings.Add($"Layer '{layer.Id}' EMS charge {uc:F1} uC exceeds the 25.0 uC software charge cap (inspired by IEC 60601-2-10; software limits do not certify or replace hardware electrical safety) and will be clamped during playback.");
            }
        }

        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            valid = errors.Count == 0,
            errors,
            warnings,
            effectId = asset.Metadata.Id,
            effectHashHex = LH_EffectHash.ComputeHex(asset.Metadata.Id),
            inheritIncomingPosition = asset.Spatial?.DefaultPosition is null,
            emsSafety = new
            {
                exceeds25uC = emsOverLimit,
                maxChargeMicroCoulombs = MathF.Round(maxUc, 2)
            }
        }));
    }

    private Task<McpToolCallResult> HandleOptimizeEffect(JsonElement? args, CancellationToken ct)
    {
        var rawAsset = LoadAssetFromArgs(args);
        int layersBefore = rawAsset.Layers.Count;
        int kfsBefore = rawAsset.Spatial?.Keyframes?.Count ?? 0;

        bool stripDisabled = McpArg.GetBool(args, "stripDisabledLayers", true);
        bool stripMuted = McpArg.GetBool(args, "stripMutedLayers", true);
        float epsilon = McpArg.GetFloat(args, "splineToleranceEpsilon", 0.0015f);
        bool allowMute = McpArg.GetBool(args, "allowMuteOverride", false)
            || (rawAsset.Metadata.Tags?.Any(t => string.Equals(t, "mute_override", StringComparison.OrdinalIgnoreCase)) ?? false);

        var optimized = LhfxAssetOptimizer.OptimizeAndValidate(
            rawAsset,
            stripDisabledLayers: stripDisabled,
            stripMutedLayers: stripMuted,
            splineToleranceEpsilon: epsilon,
            allowMuteOverride: allowMute);

        string? outputPath = McpArg.GetString(args, "outputPath");
        string? savedPath = null;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            savedPath = WriteAssetFile(optimized, outputPath);
        }

        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            effectId = optimized.Metadata.Id,
            effectHashHex = LH_EffectHash.ComputeHex(optimized.Metadata.Id),
            layersBefore,
            layersAfter = optimized.Layers.Count,
            keyframesBefore = kfsBefore,
            keyframesAfter = optimized.Spatial?.Keyframes?.Count ?? 0,
            savedPath,
            lhfxJson = LhfxSerializer.Serialize(optimized, indented: true)
        }));
    }

    private Task<McpToolCallResult> HandleSimulateHvbap(JsonElement? args, CancellationToken ct)
    {
        var asset = LoadAssetFromArgs(args);
        string overlayId = McpArg.GetString(args, "overlayId", "bhaptics_x40") ?? "bhaptics_x40";
        var overlayIds = McpArg.GetStringList(args, "overlayIds");
        int stepMs = McpArg.GetInt(args, "stepMs", 20);
        int? totalDurationMs = McpArg.TryGetProperty(args, "totalDurationMs", out _)
            ? McpArg.GetInt(args, "totalDurationMs", 0)
            : null;
        Vector3? incomingPos = ParseVector3Property(args, "incomingPosition");
        float? spreadOverride = McpArg.GetNullableFloat(args, "spreadRadiusOverride");
        var telemetryOverrides = McpArg.GetFloatDictionary(args, "telemetryOverrides");
        MultiDeviceRoutingPolicy? routingPolicy = ParseRoutingPolicy(args);
        LH_EventPacket? incomingPacket = ParsePacketTelemetry(args, incomingPos);

        var report = _simulator.Simulate(asset, new HapticSimulationRequest(
            OverlayId: overlayId,
            StepMs: stepMs,
            TotalDurationMs: totalDurationMs,
            IncomingPosition: incomingPos,
            SpreadRadiusOverride: spreadOverride,
            TelemetryOverrides: telemetryOverrides,
            OverlayIds: overlayIds,
            RoutingPolicy: routingPolicy,
            IncomingPacket: incomingPacket));

        return Task.FromResult(McpToolCallResult.OkJson(report));
    }

    private static MultiDeviceRoutingPolicy? ParseRoutingPolicy(JsonElement? args)
    {
        if (!McpArg.TryGetProperty(args, "routingPolicy", out var polEl) || polEl.ValueKind != JsonValueKind.Object)
            return null;

        ZoneFallbackMode zoneFallback = ZoneFallbackMode.SmartOffload;
        string? zfRaw = McpArg.GetString(polEl, "zoneFallback");
        if (!string.IsNullOrWhiteSpace(zfRaw) && Enum.TryParse(zfRaw.Trim(), ignoreCase: true, out ZoneFallbackMode parsedZf) && Enum.IsDefined(parsedZf))
            zoneFallback = parsedZf;

        HybridModalityMode hybridMode = HybridModalityMode.SmartCrossover;
        string? hmRaw = McpArg.GetString(polEl, "hybridModality");
        if (!string.IsNullOrWhiteSpace(hmRaw) && Enum.TryParse(hmRaw.Trim(), ignoreCase: true, out HybridModalityMode parsedHm) && Enum.IsDefined(parsedHm))
            hybridMode = parsedHm;

        float ducking = McpArg.GetNullableFloat(polEl, "vibroDuckingUnderEms") ?? 0.40f;
        bool antiTetanus = McpArg.GetBool(polEl, "antiTetanusVibroFallback", true);

        return new MultiDeviceRoutingPolicy(zoneFallback, hybridMode, ducking, antiTetanus).Normalized();
    }

    private static LH_EventPacket? ParsePacketTelemetry(JsonElement? args, Vector3? fallbackPos)
    {
        if (!McpArg.TryGetProperty(args, "packetTelemetry", out var pktEl) || pktEl.ValueKind != JsonValueKind.Object)
            return null;

        Vector3 pos = new(
            McpArg.GetNullableFloat(pktEl, "posX") ?? fallbackPos?.X ?? 0f,
            McpArg.GetNullableFloat(pktEl, "posY") ?? fallbackPos?.Y ?? 0.2f,
            McpArg.GetNullableFloat(pktEl, "posZ") ?? fallbackPos?.Z ?? 1.0f);
        float energy = McpArg.GetNullableFloat(pktEl, "energy") ?? 1.0f;
        float sharpness = McpArg.GetNullableFloat(pktEl, "sharpness") ?? 0.7f;
        float spread = McpArg.GetNullableFloat(pktEl, "spread") ?? 0.25f;
        float decayMs = McpArg.GetNullableFloat(pktEl, "decayMs") ?? 80f;
        float baseFreq = McpArg.GetNullableFloat(pktEl, "baseFreqHz") ?? 140f;
        float freqGlide = McpArg.GetNullableFloat(pktEl, "freqGlideHz") ?? 0f;

        LH_BusID bus = LivePreviewRunner.MapBus(McpArg.GetString(pktEl, "busId"));
        LH_ZoneHint zone = LH_ZoneHint.Torso;
        string? zRaw = McpArg.GetString(pktEl, "zoneHint");
        if (!string.IsNullOrWhiteSpace(zRaw) && Enum.TryParse(zRaw.Trim(), ignoreCase: true, out LH_ZoneHint parsedZ) && Enum.IsDefined(parsedZ))
            zone = parsedZ;

        var pkt = LH_EventPacket.CreateKinetic(pos, energy, sharpness, baseFreq, decayMs, spread, bus, zone);
        pkt.freq_glide_hz = Math.Clamp(freqGlide, -1000f, 1000f);
        return pkt;
    }

    private async Task<McpToolCallResult> HandlePreviewLive(JsonElement? args, CancellationToken ct)
    {
        var asset = LoadAssetFromArgs(args);
        string transport = McpArg.GetString(args, "transport", "auto") ?? "auto";
        string host = McpArg.GetString(args, "udpHost", "127.0.0.1") ?? "127.0.0.1";
        int port = McpArg.GetInt(args, "udpPort", 19800);
        string? customShm = McpArg.GetString(args, "customShmFilePath");
        int maxDurationMs = McpArg.GetInt(args, "maxDurationMs", 2000);
        Vector3? incomingPos = ParseVector3Property(args, "incomingPosition");
        LH_EventPacket? incomingPacket = ParsePacketTelemetry(args, incomingPos);
        var telemetry = McpArg.GetFloatDictionary(args, "telemetryOverrides");

        var res = await _previewRunner.PlayAsync(
            asset,
            transport,
            host,
            port,
            customShm,
            maxDurationMs,
            incomingPos,
            telemetry,
            ct,
            incomingPacket);

        return McpToolCallResult.OkJson(res);
    }

    private Task<McpToolCallResult> HandlePreviewStop(JsonElement? args, CancellationToken ct)
    {
        string transport = McpArg.GetString(args, "transport", "auto") ?? "auto";
        string host = McpArg.GetString(args, "udpHost", "127.0.0.1") ?? "127.0.0.1";
        int port = McpArg.GetInt(args, "udpPort", 19800);
        string? customShm = McpArg.GetString(args, "customShmFilePath");
        string? stopEffectId = McpArg.GetString(args, "stopEffectId");
        string? activeGameId = McpArg.GetString(args, "activeGameId");

        var res = _previewRunner.Stop(transport, host, port, customShm, stopEffectId, activeGameId);
        return Task.FromResult(McpToolCallResult.OkJson(res));
    }

    private Task<McpToolCallResult> HandleConvertLegacy(JsonElement? args, CancellationToken ct)
    {
        string? format = McpArg.GetString(args, "format")?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(format))
        {
            return Task.FromResult(McpToolCallResult.Error("Required parameter 'format' ('tact', 'owo', or 'truegear') is missing."));
        }

        string? inputPath = McpArg.GetString(args, "inputFilePath");
        string? content = McpArg.GetString(args, "content");
        if (!string.IsNullOrWhiteSpace(inputPath))
        {
            if (!File.Exists(inputPath))
            {
                return Task.FromResult(McpToolCallResult.Error($"Legacy input file not found: {inputPath}"));
            }
            content = File.ReadAllText(inputPath);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return Task.FromResult(McpToolCallResult.Error("Provide either 'inputFilePath' or 'content'."));
        }

        string effectId = McpArg.GetString(args, "effectId")
            ?? (!string.IsNullOrWhiteSpace(inputPath) ? Path.GetFileNameWithoutExtension(inputPath) : $"converted_{format}");

        LhfxAsset converted = format switch
        {
            "tact" => TactToLhfxConverter.Convert(content, effectId),
            "owo" => OwoToLhfxConverter.Convert(content, effectId),
            "truegear" or "eff_asset" => TrueGearEffAssetConverter.Convert(content, effectId),
            _ => throw new ArgumentException($"Unsupported legacy format '{format}'. Expected 'tact', 'owo', or 'truegear'.")
        };

        bool optimize = McpArg.GetBool(args, "optimize", true);
        if (optimize)
        {
            converted = LhfxAssetOptimizer.OptimizeAndValidate(converted);
        }

        var errors = LhfxSerializer.Validate(converted);
        string? outputPath = McpArg.GetString(args, "outputPath");
        string? savedPath = null;
        if (!string.IsNullOrWhiteSpace(outputPath) && errors.Count == 0)
        {
            savedPath = WriteAssetFile(converted, outputPath);
        }

        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            valid = errors.Count == 0,
            validationErrors = errors,
            sourceFormat = format,
            effectId = converted.Metadata.Id,
            effectHashHex = LH_EffectHash.ComputeHex(converted.Metadata.Id),
            layerCount = converted.Layers.Count,
            savedPath,
            lhfxJson = LhfxSerializer.Serialize(converted, indented: true)
        }));
    }

    private Task<McpToolCallResult> HandleGenerateFromAudio(JsonElement? args, CancellationToken ct)
    {
        string? wavPath = McpArg.GetString(args, "wavFilePath");
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            return Task.FromResult(McpToolCallResult.Error($"WAV file not found: '{wavPath}'."));
        }

        using var fs = File.OpenRead(wavPath);
        var decoded = WavAudioDecoder.Decode(fs);

        float sensitivity = McpArg.GetFloat(args, "sensitivityThreshold", 0.35f);
        float debounceMs = McpArg.GetFloat(args, "debounceMs", 40.0f);
        bool genEms = McpArg.GetBool(args, "generateEmsSnap", true);
        bool genSub = McpArg.GetBool(args, "generateSubBass", true);

        var analyzer = new AudioSpectralAnalyzer();
        var transients = analyzer.DetectTransients(decoded.Samples, decoded.SampleRate, sensitivity, debounceMs);
        var layers = AudioToHapticMapper.MapTransientsToLayers(transients, genEms, genSub);

        string baseName = Path.GetFileNameWithoutExtension(wavPath).ToLowerInvariant().Replace(' ', '_');
        string effectId = McpArg.GetString(args, "effectId", baseName) ?? baseName;
        string effectName = McpArg.GetString(args, "effectName", $"Audio Haptics: {Path.GetFileNameWithoutExtension(wavPath)}")
            ?? "Audio Generated Haptics";
        string bus = McpArg.GetString(args, "targetBus", "CRITICAL_IMPACT") ?? "CRITICAL_IMPACT";

        var asset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata
            {
                Id = effectId,
                Name = effectName,
                Author = "LibreHaptics Audio Mapper (MCP)",
                TargetBus = bus,
                Priority = 6,
                Tags = new List<string> { "audio_generated", "spectral_flux" }
            },
            Spatial = new LhfxSpatial
            {
                Mode = "tcs_point",
                DefaultPosition = new LhfxPosition(0f, 0.2f, 1f),
                SpreadRadius = 0.20f,
                AttenuationCurve = "gaussian"
            },
            Layers = layers
        };

        asset = LhfxAssetOptimizer.OptimizeAndValidate(asset, allowMuteOverride: layers.Count == 0);
        var errors = LhfxSerializer.Validate(asset);

        string? outputPath = McpArg.GetString(args, "outputPath");
        string? savedPath = null;
        if (!string.IsNullOrWhiteSpace(outputPath) && errors.Count == 0)
        {
            savedPath = WriteAssetFile(asset, outputPath);
        }

        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            valid = errors.Count == 0,
            validationErrors = errors,
            audioDurationMs = MathF.Round(decoded.DurationMs, 2),
            sampleRate = decoded.SampleRate,
            channels = decoded.Channels,
            detectedTransientsCount = transients.Count,
            generatedLayerCount = asset.Layers.Count,
            effectId = asset.Metadata.Id,
            effectHashHex = LH_EffectHash.ComputeHex(asset.Metadata.Id),
            savedPath,
            lhfxJson = LhfxSerializer.Serialize(asset, indented: true)
        }));
    }

    private Task<McpToolCallResult> HandleBundlePack(JsonElement? args, CancellationToken ct)
    {
        string? srcDir = McpArg.GetString(args, "sourceDirectory");
        string? outPack = McpArg.GetString(args, "outputPackPath");
        string? packId = McpArg.GetString(args, "packId");
        string? packName = McpArg.GetString(args, "name");

        if (string.IsNullOrWhiteSpace(srcDir) || string.IsNullOrWhiteSpace(outPack) ||
            string.IsNullOrWhiteSpace(packId) || string.IsNullOrWhiteSpace(packName))
        {
            return Task.FromResult(McpToolCallResult.Error("Required parameters: 'sourceDirectory', 'outputPackPath', 'packId', 'name'."));
        }

        if (!Directory.Exists(srcDir))
        {
            return Task.FromResult(McpToolCallResult.Error($"Source directory does not exist: '{srcDir}'."));
        }

        var manifest = new LhfxManifest
        {
            PackId = packId.Trim(),
            Name = packName.Trim(),
            Version = McpArg.GetString(args, "version", "1.0.0") ?? "1.0.0",
            Author = McpArg.GetString(args, "author", "LibreHaptics MCP") ?? "LibreHaptics MCP",
            Description = McpArg.GetString(args, "description", string.Empty) ?? string.Empty,
            TargetGameId = McpArg.GetString(args, "targetGameId", "generic") ?? "generic",
            MinLhVersion = McpArg.GetString(args, "minLhVersion", "1.1") ?? "1.1",
            SupportedHardware = McpArg.GetStringList(args, "supportedHardware") ?? new List<string> { "bhaptics_x40", "owo_skin", "truegear_vest" }
        };

        string payloadSha256 = LhfxPackBundler.CreatePack(srcDir, outPack, manifest);
        var missingItems = LhfxPackBundler.ValidatePackStructure(outPack);

        return Task.FromResult(McpToolCallResult.OkJson(new
        {
            packPath = Path.GetFullPath(outPack),
            sidecarSha256Path = Path.GetFullPath(outPack) + ".sha256",
            payloadChecksumSha256 = payloadSha256,
            validPackStructure = missingItems.Count == 0,
            missingItems,
            effectCount = manifest.EffectCount,
            packId = manifest.PackId
        }));
    }

    private static LhfxAsset LoadAssetFromArgs(JsonElement? args)
    {
        string? filePath = McpArg.GetString(args, "filePath");
        string? lhfxJson = McpArg.GetString(args, "lhfxJson");

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException($"LHFX file not found: {filePath}", filePath);
            }
            return LhfxSerializer.DeserializeFromFile(filePath);
        }

        if (!string.IsNullOrWhiteSpace(lhfxJson))
        {
            return LhfxSerializer.Deserialize(lhfxJson);
        }

        throw new ArgumentException("Provide either 'filePath' or 'lhfxJson'.");
    }

    private static LhfxAsset BuildAssetFromArgs(JsonElement? args)
    {
        string? lhfxJson = McpArg.GetString(args, "lhfxJson");
        if (!string.IsNullOrWhiteSpace(lhfxJson))
        {
            return LhfxSerializer.Deserialize(lhfxJson);
        }

        string id = McpArg.GetString(args, "id")
            ?? throw new ArgumentException("Provide either 'lhfxJson' or required metadata 'id'.");
        string cleanId = id.Trim().ToLowerInvariant().Replace(' ', '_');

        bool inheritPos = McpArg.GetBool(args, "inheritIncomingPosition", false);
        var keyframes = ParseKeyframes(args);
        Vector3? defPosVec = ParseVector3Property(args, "defaultPosition");

        LhfxPosition? resolvedDefaultPos;
        if (inheritPos && keyframes == null)
        {
            resolvedDefaultPos = null;
        }
        else if (defPosVec.HasValue)
        {
            resolvedDefaultPos = new LhfxPosition(defPosVec.Value.X, defPosVec.Value.Y, defPosVec.Value.Z);
        }
        else
        {
            resolvedDefaultPos = new LhfxPosition(0f, 0f, 1f);
        }

        var asset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata
            {
                Id = cleanId,
                Name = McpArg.GetString(args, "name") ?? cleanId,
                Author = McpArg.GetString(args, "author", "LibreHaptics MCP") ?? "LibreHaptics MCP",
                Priority = Math.Clamp(McpArg.GetInt(args, "priority", 5), 0, 10),
                TargetBus = McpArg.GetString(args, "targetBus", "CRITICAL_IMPACT") ?? "CRITICAL_IMPACT",
                Tags = McpArg.GetStringList(args, "tags") ?? new List<string> { "mcp_generated" }
            },
            Spatial = new LhfxSpatial
            {
                Mode = keyframes is { Count: >= 2 }
                    ? "tcs_path"
                    : (McpArg.GetString(args, "spatialMode", "tcs_point") ?? "tcs_point"),
                DefaultPosition = resolvedDefaultPos,
                SpreadRadius = Math.Clamp(McpArg.GetFloat(args, "spreadRadius", 0.08f), 0.01f, 2.50f),
                AttenuationCurve = McpArg.GetString(args, "attenuationCurve", "gaussian") ?? "gaussian",
                Keyframes = keyframes
            },
            TelemetryBindings = McpArg.GetStringDictionary(args, "telemetryBindings")
                ?? new Dictionary<string, string>(),
            Layers = ParseLayers(args)
        };

        return asset;
    }

    private static List<LhfxKeyframe>? ParseKeyframes(JsonElement? args)
    {
        if (!McpArg.TryGetProperty(args, "keyframes", out var kfsEl) || kfsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<LhfxKeyframe>();
        foreach (var item in kfsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            float timeMs = McpArg.GetNullableFloat(item, "time_ms")
                ?? McpArg.GetNullableFloat(item, "timeMs")
                ?? 0f;
            Vector3 pos = ParseVector3Property(item, "position") ?? new Vector3(0f, 0f, 1f);
            float? spread = McpArg.GetNullableFloat(item, "spread_radius")
                ?? McpArg.GetNullableFloat(item, "spreadRadius");

            list.Add(new LhfxKeyframe
            {
                TimeMs = Math.Max(0f, timeMs),
                Position = new LhfxPosition(pos.X, pos.Y, pos.Z),
                SpreadRadius = spread
            });
        }

        return list.Count > 0 ? list : null;
    }

    private static List<LhfxLayer> ParseLayers(JsonElement? args)
    {
        var layers = new List<LhfxLayer>();
        if (!McpArg.TryGetProperty(args, "layers", out var layersEl) || layersEl.ValueKind != JsonValueKind.Array)
        {
            return layers;
        }

        int autoIdx = 1;
        foreach (var layerEl in layersEl.EnumerateArray())
        {
            if (layerEl.ValueKind != JsonValueKind.Object) continue;

            string layerId = McpArg.GetString(layerEl, "id") ?? $"layer_{autoIdx}";
            autoIdx++;

            string modality = (McpArg.GetString(layerEl, "modality", "vibro") ?? "vibro").Trim().ToLowerInvariant();
            bool enabled = McpArg.GetBool(layerEl, "enabled", true);
            bool isMuted = McpArg.TryGetProperty(layerEl, "is_muted", out _)
                ? McpArg.GetBool(layerEl, "is_muted", false)
                : McpArg.GetBool(layerEl, "isMuted", false);
            float timeOffsetMs = McpArg.GetNullableFloat(layerEl, "time_offset_ms")
                ?? McpArg.GetNullableFloat(layerEl, "timeOffsetMs")
                ?? 0f;

            var envelope = ParseEnvelope(layerEl);
            var parameters = ParseLayerParameters(layerEl);

            var layer = new LhfxLayer
            {
                Id = layerId,
                Modality = modality,
                Enabled = enabled,
                IsMuted = isMuted,
                TimeOffsetMs = Math.Max(0f, timeOffsetMs),
                ZoneHint = McpArg.GetString(layerEl, "zone_hint") ?? McpArg.GetString(layerEl, "zoneHint"),
                DeviceFilter = McpArg.GetStringList(layerEl, "device_filter") ?? McpArg.GetStringList(layerEl, "deviceFilter"),
                Envelope = envelope,
                Parameters = parameters
            };

            if (McpArg.TryGetProperty(layerEl, "motor_frames", out var framesEl) && framesEl.ValueKind == JsonValueKind.Array)
            {
                var parsedFrames = JsonSerializer.Deserialize<List<SimpleMotorFrame>>(framesEl.GetRawText());
                if (parsedFrames != null && parsedFrames.Count > 0)
                {
                    SimpleMotorFrameCodec.ApplyFramesToLayer(layer, parsedFrames);
                }
            }

            string? transMode = McpArg.GetString(layerEl, "transition_mode") ?? McpArg.GetString(layerEl, "transitionMode");
            float? transMs = McpArg.GetNullableFloat(layerEl, "transition_ms") ?? McpArg.GetNullableFloat(layerEl, "transitionMs");
            if (!string.IsNullOrWhiteSpace(transMode) || transMs.HasValue)
            {
                SimpleMotorFrameCodec.SetTransitionSettings(layer, transMode ?? "step", transMs ?? 40f);
            }

            layers.Add(layer);
        }

        return layers;
    }

    private static LhfxEnvelope ParseEnvelope(JsonElement layerEl)
    {
        if (!McpArg.TryGetProperty(layerEl, "envelope", out var envEl) || envEl.ValueKind != JsonValueKind.Object)
        {
            return new LhfxEnvelope();
        }

        return new LhfxEnvelope
        {
            AttackMs = McpArg.GetNullableFloat(envEl, "attack_ms") ?? McpArg.GetNullableFloat(envEl, "attackMs") ?? 5f,
            DecayMs = McpArg.GetNullableFloat(envEl, "decay_ms") ?? McpArg.GetNullableFloat(envEl, "decayMs") ?? 80f,
            SustainLevel = McpArg.GetNullableFloat(envEl, "sustain_level") ?? McpArg.GetNullableFloat(envEl, "sustainLevel") ?? 0f,
            ReleaseMs = McpArg.GetNullableFloat(envEl, "release_ms") ?? McpArg.GetNullableFloat(envEl, "releaseMs") ?? 40f,
            CurveType = McpArg.GetString(envEl, "curve_type") ?? McpArg.GetString(envEl, "curveType") ?? "exponential_decay"
        };
    }

    private static Dictionary<string, object> ParseLayerParameters(JsonElement layerEl)
    {
        var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (!McpArg.TryGetProperty(layerEl, "parameters", out var paramsEl) || paramsEl.ValueKind != JsonValueKind.Object)
        {
            return dict;
        }

        foreach (var prop in paramsEl.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.Clone();
        }
        return dict;
    }

    private static Vector3? ParseVector3Property(JsonElement? obj, string propertyName)
    {
        if (!McpArg.TryGetProperty(obj, propertyName, out var el)) return null;

        if (el.ValueKind == JsonValueKind.Array)
        {
            var vals = new List<float>(3);
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double d))
                {
                    vals.Add((float)d);
                }
            }
            if (vals.Count >= 3)
            {
                return new Vector3(
                    Math.Clamp(vals[0], -2f, 2f),
                    Math.Clamp(vals[1], -2f, 2f),
                    Math.Clamp(vals[2], -1f, 1f));
            }
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            float x = McpArg.GetFloat(el, "x", 0f);
            float y = McpArg.GetFloat(el, "y", 0f);
            float z = McpArg.GetFloat(el, "z", 1f);
            return new Vector3(
                Math.Clamp(x, -2f, 2f),
                Math.Clamp(y, -2f, 2f),
                Math.Clamp(z, -1f, 1f));
        }

        return null;
    }

    private static string WriteAssetFile(LhfxAsset asset, string outputPath)
    {
        string full = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        LhfxSerializer.SerializeToFile(asset, full);
        return full;
    }

    private static LhfxAsset CreateStarterImpactAsset() => new()
    {
        LhfxVersion = "1.1",
        Metadata = new LhfxMetadata
        {
            Id = "starter_shotgun_impact",
            Name = "Starter Shotgun Impact",
            Author = "LibreHaptics MCP",
            Priority = 8,
            TargetBus = "CRITICAL_IMPACT",
            Tags = new List<string> { "combat", "impact", "starter" }
        },
        Spatial = new LhfxSpatial
        {
            Mode = "tcs_point",
            DefaultPosition = null,
            SpreadRadius = 0.22f,
            AttenuationCurve = "gaussian"
        },
        TelemetryBindings = new Dictionary<string, string>
        {
            ["dynamic_energy"] = "Clamp(0.4 + last_damage / 100.0, 0.3, 1.4)"
        },
        Layers = new List<LhfxLayer>
        {
            new()
            {
                Id = "pellet_crack",
                Modality = "vibro",
                Enabled = true,
                TimeOffsetMs = 0f,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 2f,
                    DecayMs = 75f,
                    SustainLevel = 0f,
                    ReleaseMs = 10f,
                    CurveType = "exponential_decay"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 0.9f,
                    ["sharpness"] = 0.9f,
                    ["base_freq_hz"] = 195f,
                    ["glide_hz"] = -45f,
                    ["wave_shape"] = "sine",
                    ["active_braking"] = true
                }
            },
            new()
            {
                Id = "chest_thump",
                Modality = "vibro",
                Enabled = true,
                TimeOffsetMs = 5f,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 5f,
                    DecayMs = 130f,
                    SustainLevel = 0.1f,
                    ReleaseMs = 40f,
                    CurveType = "exponential_decay"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 0.75f,
                    ["sharpness"] = 0.35f,
                    ["base_freq_hz"] = 52f,
                    ["glide_hz"] = -14f,
                    ["wave_shape"] = "sine",
                    ["active_braking"] = false
                }
            }
        }
    };

    private static string BuildSpecMarkdown() =>
        """
        # LibreHaptics LHFX v1.1 & ABI v1.1 Wave 6 Reference

        ## 1. Torso-Centric Spatial System (TCS)
        - `X`: `-2.0 .. +2.0` (`-left`, `+right`; `+-1.0` torso side, `+-1.68` hands)
        - `Y`: `-2.0 .. +2.0` (`+1.0` clavicles, `0.0` solar plexus, `-1.0` belt, `>1.0` head, `<-1.0` feet)
        - `Z`: `-1.0 .. +1.0` (`+1.0` front sternum, `-1.0` back shoulder blades)
        - `default_position = null` (with no `keyframes`): inherits incoming impact position from the game / Smart Mod.

        ## 2. Canonical Effect Hash (FNV-1a 32-bit)
        - Canonicalized by converting ASCII `A-Z` to `a-z` (without trimming whitespace) before hashing UTF-8 bytes.
        - Offset basis `0x811C9DC5`, Prime `0x01000193`.
        - Vectors: `Flashlight` -> `0xE7060113`, `Shotgun2x` -> `0x850757E7`.

        ## 3. Buses & Priority
        1. `CRITICAL_IMPACT` (hits, explosions)
        2. `WEAPON_RECOIL` (gunfire, bow, blade swing)
        3. `ENVIRONMENT` (wind, rain, idle)
        4. `PLAYER_VITALS` (heartbeat, breathing)
        5. `UI_FEEDBACK` (menu clicks, live tool preview)

        ## 4. EMS Software Charge Cap (Inspired by IEC 60601-2-10)
        - Charge per phase `Q = (intensity * 100 mA * pulse_width_us) / 1000 <= 25.0 uC` (reference limit).
        - Safe maximum at `200 us` is `intensity <= 1.25` (practically `<= 1.0` = `20.0 uC`).
        - Software limits do not certify or replace hardware electrical safety.

        ## 5. Wave 6 Live Preview, Dynamic Templates & Routing
        - Creator/MCP live preview uses reserved internal FNV-1a hashes (`CreatorPreviewEffectHash` and `ComputePreviewLayerHash(layerId)`) with `ReplaceByHash` and `StopByHash`, avoiding collisions with real game effect IDs.
        - EMS-only frames emit `PreferEms | SuppressVibro`; vibro-only frames emit `SuppressEms`.
        - Dynamic `.lhfx` templates support packet variables (`$energy`, `$sharpness`, `$spread`, `$decay_ms`, `$base_freq_hz`, `$freq_glide_hz`, `$pos_x/y/z`), per-layer bindings (`layers.<id>.<param>`), and inline string formulas on `intensity`, `sharpness`, `base_freq_hz`, `freq_glide_hz`, `pulse_width_us`, `spread_radius`, `decay_ms`, `duration_scale`, and `pos_x/y/z`.
        - Supported `wave_shape` values: `sine`, `triangle`, `square`, `noise`, `impulse`.
        - C.2 ballistic layers use `penetration_depth` `[0..1]` and `exit_dir_x/y/z`.
        - Multi-device simulation supports `SmartOffload`/`AlwaysMirror`/`StrictZones` and `SmartCrossover`/`ExclusiveSplit`/`LayeredBoost`/`MirrorAll` across all 13 topologies (including `bhaptics_tactosy_left/right` 3M and `bhaptics_tactosy2_left/right` 6M).
        - Intentional Mute Overrides use a single disabled layer (`id: "muted_override", enabled: false`, 0 active voices) tagged `"mute_override"`.
        """;
}
