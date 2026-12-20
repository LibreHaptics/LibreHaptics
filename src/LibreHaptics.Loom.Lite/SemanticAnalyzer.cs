// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;
using System.Numerics;
using System.Text.RegularExpressions;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Heurystyczny Analizator Semantyczny v2 (zgodny z LHFX - NOWE.md §8.4).
/// Tokenizuje nieznane nazwy efektów z modów bHaptics / OWO / TrueGear (akronimy, cyfry, złożenia, lekki stemmer),
/// rozstrzyga priorytet intencji (Czynność &gt; Przedmiot), wyznacza pełną geometrię 3D TCS (w tym oś Y, flanki, _F/_B/_both),
/// generuje wzorce wielowarstwowe (HeartBeat lub-dub, trajektoria Slash, 2-etapowy Reload, Explosion, Electric EMS)
/// oraz cache'uje wyniki w ograniczonym słowniku współbieżnym.
/// </summary>
public static partial class SemanticAnalyzer
{
    public const int MaxCacheEntries = 512;

    private static readonly ConcurrentDictionary<string, LhfxAsset> Cache = new(StringComparer.Ordinal);

    private static readonly HashSet<string> NoiseTokens = new(StringComparer.Ordinal)
    {
        "mrse", "func", "callback", "effect", "bhaptics", "truegear", "owo",
        "default", "player", "tact", "pattern", "haptic", "haptics", "play", "v1", "v2"
    };

    private static readonly HashSet<string> StemProtectedWords = new(StringComparer.Ordinal)
    {
        "gas", "glass", "less", "press", "boss", "cross", "pass", "grass",
        "moss", "dress", "miss", "his", "this", "yes", "bus", "fps", "ems",
        "dps", "lens", "ribs" // "ribs" rozbijane osobno
    };

    private static readonly Dictionary<string, string[]> CompoundExpansions = new(StringComparer.Ordinal)
    {
        ["headshot"] = ["head", "shot"],
        ["headshots"] = ["head", "shot"],
        ["gunshot"] = ["gun", "shot"],
        ["gunshots"] = ["gun", "shot"],
        ["footstep"] = ["foot", "step"],
        ["footsteps"] = ["foot", "step"],
        ["fireball"] = ["fire", "ball", "spell"],
        ["heartbeat"] = ["heart", "beat"],
        ["heartbeats"] = ["heart", "beat"],
        ["lowhealth"] = ["low", "health"],
        ["twohanded"] = ["two", "hand", "both"],
        ["dualwield"] = ["dual", "both"],
        ["handl"] = ["hand", "l"],
        ["handleft"] = ["hand", "left"],
        ["lefthand"] = ["left", "hand"],
        ["handr"] = ["hand", "r"],
        ["handright"] = ["hand", "right"],
        ["righthand"] = ["right", "hand"],
        ["glovel"] = ["hand", "l"],
        ["gloveleft"] = ["hand", "left"],
        ["glover"] = ["hand", "r"],
        ["gloveright"] = ["hand", "right"],
        ["controllerl"] = ["hand", "l"],
        ["controllerr"] = ["hand", "r"],
        ["arml"] = ["arm", "l"],
        ["armleft"] = ["arm", "left"],
        ["leftarm"] = ["left", "arm"],
        ["forearml"] = ["arm", "l"],
        ["armr"] = ["arm", "r"],
        ["armright"] = ["arm", "right"],
        ["rightarm"] = ["right", "arm"],
        ["forearmr"] = ["arm", "r"],
        ["crossbow"] = ["crossbow", "bow"],
        ["shotgun"] = ["shotgun", "gun"],
        ["minigun"] = ["minigun", "smg", "gun"],
        ["backslot"] = ["back", "slot"],
        ["hipslot"] = ["hip", "slot"],
        ["chestslot"] = ["chest", "slot"],
        ["bellyslot"] = ["belly", "slot"],
        ["zipline"] = ["zipline", "climb"],
        ["jetpack"] = ["jetpack", "jump", "rumble"],
        ["shockwave"] = ["shockwave", "explosion"],
        ["healthpen"] = ["health", "heal"]
    };

    /// <summary>
    /// Czyści wewnętrzny cache analizatora (np. na potrzeby testów).
    /// </summary>
    public static void ClearCache() => Cache.Clear();

    /// <summary>
    /// Syntetyzuje pełny zasób <see cref="LhfxAsset"/> (v1.1) na podstawie nazwy efektu.
    /// Wynik jest deterministycznie cache'owany per znormalizowana nazwa.
    /// </summary>
    public static LhfxAsset SynthesizeFromName(string effectName)
    {
        string safeName = string.IsNullOrWhiteSpace(effectName) ? "unknown_effect" : effectName.Trim();
        string cacheKey = safeName.ToLowerInvariant();

        if (Cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var synthesized = SynthesizeUncached(safeName);

        if (Cache.Count >= MaxCacheEntries)
        {
            Cache.Clear();
        }
        Cache.TryAdd(cacheKey, synthesized);
        return synthesized;
    }

    private static LhfxAsset SynthesizeUncached(string safeName)
    {
        var tokens = Tokenize(safeName);

        // 1. Ekstrakcja geometrii 3D TCS (X, Y, Z, strefa, kierunek, dual-wield)
        var spatial = ResolveSpatialContext(tokens);

        // 2. Modyfikator intensywności
        float intensityMod = 1.0f;
        if (HasAny(tokens, "heavy", "strong", "hard", "big", "mega", "super", "critical", "crit", "massive", "large"))
            intensityMod = 1.25f;
        else if (HasAny(tokens, "light", "soft", "weak", "gentle", "small", "tiny", "micro", "minor"))
            intensityMod = 0.55f;

        // 3. Klasyfikacja intencji (priorytet Czynność > Przedmiot) + synteza warstw
        var (bus, spread, layers) = SynthesizeIntentLayers(tokens, spatial, intensityMod);

        string targetBusStr = bus switch
        {
            LH_BusID.CriticalImpact => "CRITICAL_IMPACT",
            LH_BusID.WeaponRecoil => "WEAPON_RECOIL",
            LH_BusID.Environment => "ENVIRONMENT",
            LH_BusID.PlayerVitals => "PLAYER_VITALS",
            LH_BusID.UiFeedback => "UI_FEEDBACK",
            _ => "ENVIRONMENT"
        };

        return new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata
            {
                Id = safeName.ToLowerInvariant().Replace(' ', '_'),
                Name = safeName,
                Author = "SemanticAnalyzer",
                Priority = bus == LH_BusID.CriticalImpact ? 9 : (bus == LH_BusID.WeaponRecoil ? 7 : 6),
                TargetBus = targetBusStr,
                Tags = new List<string> { "semantic_analyzer_v2", spatial.Zone.ToString().ToLowerInvariant() }
            },
            Spatial = new LhfxSpatial
            {
                Mode = "tcs_point",
                DefaultPosition = new LhfxPosition(spatial.X, spatial.Y, spatial.Z),
                SpreadRadius = spread,
                AttenuationCurve = "gaussian"
            },
            Layers = layers
        };
    }

    private readonly record struct SpatialContext(
        float X,
        float Y,
        float Z,
        LH_ZoneHint Zone,
        LH_Flags Flags,
        bool IsLeft,
        bool IsRight,
        bool IsDualWield,
        bool HasExplicitZone);

    private static SpatialContext ResolveSpatialContext(HashSet<string> tokens)
    {
        float x = 0f;
        float y = 0.25f;
        float z = 1.0f;
        var zone = LH_ZoneHint.Torso;
        var flags = LH_Flags.None;
        bool hasExplicitZone = false;

        bool isLeft = HasAny(tokens, "l", "left");
        bool isRight = HasAny(tokens, "r", "right");
        bool isDualWield = HasAny(tokens, "both", "dual") || (HasAny(tokens, "two") && HasAny(tokens, "hand"));

        bool hasHeadCue = HasAny(tokens, "head", "face", "helmet", "visor", "skull", "brain");
        bool hasNeckCue = HasAny(tokens, "neck", "throat", "choke");
        bool hasFootCue = HasAny(tokens, "foot", "step", "boot", "ankle", "leg", "knee", "fall", "land");
        bool hasHandCue = HasAny(tokens, "hand", "glove", "controller", "fist", "palm", "finger", "wrist");
        bool hasArmCue = HasAny(tokens, "arm", "forearm", "elbow", "bicep");

        bool hasShoulderCue = HasAny(tokens, "shoulder", "collar", "upper", "up");
        bool hasChestCue = HasAny(tokens, "chest", "pectoral", "breast", "vest", "torso");
        bool hasRibFlankCue = HasAny(tokens, "rib", "flank", "side");
        bool hasBellyCue = HasAny(tokens, "belly", "stomach", "abdomen", "abdominal", "gut");
        bool hasHipWaistCue = HasAny(tokens, "hip", "waist", "belt", "lumbar", "pelvis", "lower", "down");
        bool hasBackCue = HasAny(tokens, "b", "back", "behind", "rear", "spine", "dorsal", "lumbar", "backpack");
        bool hasFrontCue = HasAny(tokens, "f", "front", "forward", "chest", "belly", "stomach", "pectoral", "abdominal");

        bool hasTorsoCue = hasShoulderCue || hasChestCue || hasRibFlankCue || hasBellyCue || hasHipWaistCue || hasBackCue || hasFrontCue;

        // 1. Strefy głowy / szyi / stóp
        if (hasHeadCue)
        {
            y = 1.4f;
            z = hasBackCue && !hasFrontCue ? -1.0f : 1.0f;
            zone = LH_ZoneHint.Head;
            flags |= LH_Flags.Headshot;
            hasExplicitZone = true;
        }
        else if (hasNeckCue && !hasChestCue && !hasBellyCue && !hasHipWaistCue)
        {
            y = 1.4f;
            z = hasBackCue && !hasFrontCue ? -1.0f : 1.0f;
            zone = LH_ZoneHint.Head;
            flags |= LH_Flags.Headshot;
            hasExplicitZone = true;
        }
        else if (hasFootCue && !hasChestCue && !hasBellyCue && !hasHandCue && !hasArmCue)
        {
            y = -1.5f;
            zone = LH_ZoneHint.Feet;
            hasExplicitZone = true;
        }

        // 2. Strefy torsu i oś pionowa Y
        if (!hasExplicitZone && hasTorsoCue)
        {
            zone = LH_ZoneHint.Torso;
            hasExplicitZone = true;

            if (hasShoulderCue) y = 0.65f;
            else if (hasHipWaistCue) y = -0.75f;
            else if (hasBellyCue) y = -0.40f;
            else if (hasRibFlankCue) y = 0.0f;
            else y = 0.25f;

            if (hasRibFlankCue && !hasFrontCue && !hasBackCue)
            {
                z = 0.0f;
                x = isLeft ? -0.90f : (isRight ? 0.90f : 0.90f);
            }
            else if (hasBackCue && !hasFrontCue)
            {
                z = -1.0f;
            }
            else
            {
                z = 1.0f;
            }
        }

        // 3. Wiązanie 2-tokenowe kończyn (Hand / Arm + L / R)
        if (hasHandCue && !hasChestCue && !hasBellyCue && !hasHeadCue)
        {
            if (isLeft && !isRight)
            {
                x = -1.8f; y = 0.4f; z = 0.8f;
                zone = LH_ZoneHint.HandLeft;
                hasExplicitZone = true;
            }
            else if (isRight && !isLeft)
            {
                x = 1.8f; y = 0.4f; z = 0.8f;
                zone = LH_ZoneHint.HandRight;
                hasExplicitZone = true;
            }
            else if (isDualWield)
            {
                x = 0f; y = 0.4f; z = 0.8f;
                zone = LH_ZoneHint.HandRight;
                hasExplicitZone = true;
            }
        }
        else if (hasArmCue && !hasChestCue && !hasBellyCue && !hasHeadCue)
        {
            if (isLeft && !isRight)
            {
                x = -1.5f; y = 0.5f; z = 0.8f;
                zone = LH_ZoneHint.ArmLeft;
                hasExplicitZone = true;
            }
            else if (isRight && !isLeft)
            {
                x = 1.5f; y = 0.5f; z = 0.8f;
                zone = LH_ZoneHint.ArmRight;
                hasExplicitZone = true;
            }
        }
        else if (isLeft && !isRight)
        {
            if (zone == LH_ZoneHint.Head || hasTorsoCue)
            {
                x = hasRibFlankCue && MathF.Abs(z) < 0.2f ? -0.90f : -0.60f;
            }
            else if (!hasExplicitZone)
            {
                x = -1.5f; y = 0.5f; z = 0.8f;
                zone = LH_ZoneHint.ArmLeft;
                hasExplicitZone = true;
            }
        }
        else if (isRight && !isLeft)
        {
            if (zone == LH_ZoneHint.Head || hasTorsoCue)
            {
                x = hasRibFlankCue && MathF.Abs(z) < 0.2f ? 0.90f : 0.60f;
            }
            else if (!hasExplicitZone)
            {
                x = 1.5f; y = 0.5f; z = 0.8f;
                zone = LH_ZoneHint.ArmRight;
                hasExplicitZone = true;
            }
        }

        // 4. Kontekstowa reguła dla "bite": domyślnie głowa/szyja TYLKO gdy brak innej strefy (np. "Zombie_Bite_L"),
        // ale NIE nadpisuje jawnych stref ("ZombieBiteChest", "BiteArm_L")!
        if (HasAny(tokens, "bite") && !hasTorsoCue && !hasArmCue && !hasHandCue && !hasFootCue && !hasHeadCue)
        {
            y = 1.4f;
            z = 1.0f;
            x = isLeft ? -0.60f : (isRight ? 0.60f : 0f);
            zone = LH_ZoneHint.Head;
            flags |= LH_Flags.Headshot;
            hasExplicitZone = true;
        }

        // 5. Kwadranty OWO (_FL, _FR, _BL, _BR)
        if (HasAny(tokens, "fl")) { x = -0.5f; y = 0.2f; z = 1.0f; zone = LH_ZoneHint.Torso; hasExplicitZone = true; }
        else if (HasAny(tokens, "fr")) { x = 0.5f; y = 0.2f; z = 1.0f; zone = LH_ZoneHint.Torso; hasExplicitZone = true; }
        else if (HasAny(tokens, "bl")) { x = -0.5f; y = 0.2f; z = -1.0f; zone = LH_ZoneHint.Torso; hasExplicitZone = true; }
        else if (HasAny(tokens, "br")) { x = 0.5f; y = 0.2f; z = -1.0f; zone = LH_ZoneHint.Torso; hasExplicitZone = true; }

        // 6. Kierunek przód/tył dla głowy / nie-flankowego torsu (np. Headshot_F vs Headshot_B)
        if (zone == LH_ZoneHint.Head)
        {
            if (hasBackCue && !hasFrontCue) z = -1.0f;
            else if (hasFrontCue && !hasBackCue) z = 1.0f;
        }

        return new SpatialContext(x, y, z, zone, flags, isLeft, isRight, isDualWield, hasExplicitZone);
    }

    private static (LH_BusID Bus, float Spread, List<LhfxLayer> Layers) SynthesizeIntentLayers(
        HashSet<string> tokens,
        SpatialContext sp,
        float intensityMod)
    {
        bool hasEnemyCue = HasAny(tokens, "zombie", "demon", "enemy", "monster", "boss", "spider", "wolf");

        // PRIORYTET 1: Interakcja ekwipunku / UI (Czynność > Przedmiot: StoreSword_R, GrabGun_L, BackSlotInputItem)
        bool isInventoryOrUi = HasAny(tokens,
            "store", "holster", "slot", "pouch", "backpack", "pickup", "drop",
            "equip", "unequip", "inventory", "menu", "click", "ui", "select", "button", "open", "close", "touch")
            || (HasAny(tokens, "input", "output") && HasAny(tokens, "item", "slot", "back", "hip", "chest", "belly"))
            || (HasAny(tokens, "grab") && !hasEnemyCue);

        if (isInventoryOrUi)
        {
            float energy = ClampEnergy(0.35f * intensityMod);
            var layers = BuildSingleOrDualLayers(
                sp,
                "semantic_ui",
                modality: "vibro",
                energy: energy,
                sharpness: 0.85f,
                baseFreqHz: 185f,
                decayMs: 25f,
                waveShape: "sine",
                activeBraking: true,
                allowEms: false);
            return (LH_BusID.UiFeedback, 0.20f, layers);
        }

        // PRIORYTET 2: Przeładowanie / Magazynek (wielokrokowy 2-warstwowy wzorzec mechaniczny)
        if (HasAny(tokens, "reload", "mag", "magazine", "eject", "chamber", "cock", "slide", "rack", "ammo"))
        {
            float e1 = ClampEnergy(0.38f * intensityMod);
            float e2 = ClampEnergy(0.55f * intensityMod);
            var layers = new List<LhfxLayer>(2)
            {
                CreateLayer("semantic_reload_1", "vibro", sp.Zone, sp.Flags, e1, 0.90f, 190f, 25f, "sine", activeBraking: true, allowEms: false, timeOffsetMs: 0f),
                CreateLayer("semantic_reload_2", "vibro", sp.Zone, sp.Flags, e2, 0.85f, 130f, 38f, "sine", activeBraking: true, allowEms: false, timeOffsetMs: 85f)
            };
            return (LH_BusID.WeaponRecoil, 0.25f, layers);
        }

        // PRIORYTET 3: Eksplozja / Podmuch (wyższy priorytet niż "fire" -> FireExplosion, RPGExplosion)
        if (HasAny(tokens, "explode", "explosion", "bomb", "blast", "grenade", "rpg", "rocket", "mine", "c4", "detonate", "shockwave", "boom"))
        {
            float eCore = ClampEnergy(0.95f * intensityMod);
            float eWave = ClampEnergy(1.00f * intensityMod);
            var layers = new List<LhfxLayer>(2)
            {
                CreateLayer("semantic_explosion_core", "vibro", sp.Zone, sp.Flags, eCore, 0.80f, 80f, 75f, "impulse", activeBraking: true, allowEms: true, timeOffsetMs: 0f, spreadOverride: 0.85f),
                CreateLayer("semantic_explosion_wave", "vibro", LH_ZoneHint.Torso, LH_Flags.None, eWave, 0.30f, 30f, 360f, "noise", activeBraking: false, allowEms: false, timeOffsetMs: 35f, spreadOverride: 1.40f)
            };
            return (LH_BusID.CriticalImpact, 1.20f, layers);
        }

        // PRIORYTET 4: Wyładowanie elektryczne / Szok (Vibro + dedykowana warstwa EMS -> PreferEms)
        if (HasAny(tokens, "shock", "electric", "electro", "taser", "lightning", "thunder", "volt", "zap", "stun"))
        {
            float eVibro = ClampEnergy(0.75f * intensityMod);
            float eEms = ClampEnergy(0.85f * intensityMod);
            var layers = new List<LhfxLayer>(2)
            {
                CreateLayer("semantic_electric_vibro", "vibro", sp.Zone, sp.Flags, eVibro, 0.95f, 165f, 140f, "square", activeBraking: true, allowEms: true, timeOffsetMs: 0f),
                CreateLayer("semantic_electric_ems", "ems", sp.Zone, sp.Flags | LH_Flags.PreferEms, eEms, 1.0f, 85f, 160f, "square", activeBraking: false, allowEms: true, timeOffsetMs: 0f, pulseWidthUs: 220f)
            };
            return (LH_BusID.CriticalImpact, 0.55f, layers);
        }

        // PRIORYTET 5: Blok / Parowanie / Tarcza
        if (HasAny(tokens, "block", "parry", "shield", "deflect", "guard"))
        {
            float energy = ClampEnergy(0.78f * intensityMod);
            var layers = BuildSingleOrDualLayers(
                sp,
                "semantic_block",
                modality: "vibro",
                energy: energy,
                sharpness: 0.95f,
                baseFreqHz: 180f,
                decayMs: 55f,
                waveShape: "sine",
                activeBraking: true,
                allowEms: true);
            return (LH_BusID.CriticalImpact, 0.28f, layers);
        }

        // PRIORYTET 6: Cięcie / Ostrze (trajektoria po skosie dla Slash/Slice)
        if (HasAny(tokens, "slash", "slice", "blade", "sword", "cut", "knife", "stab", "axe", "claw", "pierce"))
        {
            bool isSlashTrajectory = HasAny(tokens, "slash", "slice") && sp.Zone == LH_ZoneHint.Torso;
            float energy = ClampEnergy(0.90f * intensityMod);

            if (isSlashTrajectory)
            {
                float dir = sp.IsRight && !sp.IsLeft ? -1f : 1f;
                var layers = new List<LhfxLayer>(3)
                {
                    CreateLayer("semantic_slash_1", "vibro", LH_ZoneHint.Torso, sp.Flags, energy * 0.85f, 1.0f, 240f, 45f, "sine", activeBraking: true, allowEms: true, timeOffsetMs: 0f, posOverride: new Vector3(-0.45f * dir, 0.45f, sp.Z)),
                    CreateLayer("semantic_slash_2", "vibro", LH_ZoneHint.Torso, sp.Flags, energy, 1.0f, 230f, 50f, "sine", activeBraking: true, allowEms: true, timeOffsetMs: 30f, posOverride: new Vector3(0.0f, 0.15f, sp.Z)),
                    CreateLayer("semantic_slash_3", "vibro", LH_ZoneHint.Torso, sp.Flags, energy * 0.80f, 0.95f, 210f, 50f, "sine", activeBraking: true, allowEms: true, timeOffsetMs: 60f, posOverride: new Vector3(0.45f * dir, -0.25f, sp.Z))
                };
                return (LH_BusID.CriticalImpact, 0.16f, layers);
            }

            // Odrzut broni białej w dłoni/ramieniu ("RecoilBlade_L", "SwordRecoil")
            bool isWeaponSwingRecoil = HasAny(tokens, "recoil");
            var bus = isWeaponSwingRecoil ? LH_BusID.WeaponRecoil : LH_BusID.CriticalImpact;
            var layersPoint = BuildSingleOrDualLayers(
                sp,
                "semantic_blade",
                modality: "vibro",
                energy: energy,
                sharpness: 1.0f,
                baseFreqHz: 235f,
                decayMs: 60f,
                waveShape: "sine",
                activeBraking: true,
                allowEms: true);
            return (bus, 0.12f, layersPoint);
        }

        // PRIORYTET 7: Broń palna i dystansowa z rozróżnieniem kalibru (TrueGear / bHaptics)
        bool isFireballSpell = HasAny(tokens, "spell", "magic", "ball");
        if (!isFireballSpell && HasAny(tokens, "shotgun", "rifle", "sniper", "smg", "minigun", "pistol", "gun", "shoot", "recoil", "fire", "kick", "bow", "arrow", "crossbow"))
        {
            if (HasAny(tokens, "shotgun", "sniper"))
            {
                float eMain = ClampEnergy(0.95f * intensityMod);
                float eKick = ClampEnergy(0.72f * intensityMod);
                var layers = BuildSingleOrDualLayers(sp, "semantic_shotgun", "vibro", eMain, 0.92f, 65f, 105f, "impulse", activeBraking: true, allowEms: true);
                float shoulderX = sp.IsLeft && !sp.IsRight ? -0.55f : 0.55f;
                layers.Add(CreateLayer("semantic_shotgun_shoulder", "vibro", LH_ZoneHint.Torso, LH_Flags.None, eKick, 0.65f, 48f, 95f, "sine", activeBraking: false, allowEms: false, timeOffsetMs: 12f, posOverride: new Vector3(shoulderX, 0.55f, 1.0f), spreadOverride: 0.45f));
                return (LH_BusID.WeaponRecoil, 0.30f, layers);
            }

            if (HasAny(tokens, "rifle"))
            {
                float energy = ClampEnergy(0.84f * intensityMod);
                var layers = BuildSingleOrDualLayers(sp, "semantic_rifle", "vibro", energy, 0.90f, 95f, 65f, "sine", activeBraking: true, allowEms: true);
                return (LH_BusID.WeaponRecoil, 0.25f, layers);
            }

            if (HasAny(tokens, "smg", "minigun", "auto"))
            {
                float energy = ClampEnergy(0.68f * intensityMod);
                var layers = BuildSingleOrDualLayers(sp, "semantic_smg", "vibro", energy, 0.92f, 145f, 32f, "sine", activeBraking: true, allowEms: true);
                return (LH_BusID.WeaponRecoil, 0.20f, layers);
            }

            if (HasAny(tokens, "bow", "arrow", "crossbow"))
            {
                float energy = ClampEnergy(0.70f * intensityMod);
                var layers = BuildSingleOrDualLayers(sp, "semantic_bow", "vibro", energy, 0.88f, 155f, 42f, "sine", activeBraking: true, allowEms: true);
                return (LH_BusID.WeaponRecoil, 0.22f, layers);
            }

            float defaultRecoilEnergy = ClampEnergy(0.80f * intensityMod);
            var recoilLayers = BuildSingleOrDualLayers(sp, "semantic_recoil", "vibro", defaultRecoilEnergy, 0.90f, 115f, 45f, "sine", activeBraking: true, allowEms: true);
            return (LH_BusID.WeaponRecoil, 0.22f, recoilLayers);
        }

        // PRIORYTET 8: Trafienia, obrażenia, śmierć, walka wręcz
        if (HasAny(tokens, "death", "die", "dead"))
        {
            float e1 = ClampEnergy(0.95f * intensityMod);
            float e2 = ClampEnergy(0.65f * intensityMod);
            var layers = new List<LhfxLayer>(2)
            {
                CreateLayer("semantic_death_impact", "vibro", LH_ZoneHint.Torso, sp.Flags, e1, 0.70f, 70f, 140f, "sine", activeBraking: false, allowEms: true, timeOffsetMs: 0f, spreadOverride: 0.90f),
                CreateLayer("semantic_death_fade", "vibro", LH_ZoneHint.Torso, LH_Flags.None, e2, 0.20f, 38f, 320f, "sine", activeBraking: false, allowEms: false, timeOffsetMs: 110f, spreadOverride: 1.20f)
            };
            return (LH_BusID.CriticalImpact, 1.0f, layers);
        }

        if (HasAny(tokens, "impact", "hit", "damage", "hurt", "blunt", "punch", "melee", "bite", "shot", "bullet", "strike", "pain", "attack")
            || (hasEnemyCue && HasAny(tokens, "grab")))
        {
            float energy = ClampEnergy(0.85f * intensityMod);
            var layers = BuildSingleOrDualLayers(sp, "semantic_impact", "vibro", energy, 0.75f, 88f, 75f, "sine", activeBraking: true, allowEms: true);
            return (LH_BusID.CriticalImpact, 0.24f, layers);
        }

        // PRIORYTET 9: Witalne (HeartBeat 2-etapowe "lub-dub", konsumpcja, leczenie, statusy)
        if (HasAny(tokens, "heart", "beat", "pulse", "lowhealth") && !HasAny(tokens, "heal"))
        {
            float eLub = ClampEnergy(0.60f * intensityMod);
            float eDub = ClampEnergy(0.42f * intensityMod);
            var heartPos = new Vector3(-0.30f, 0.25f, 1.0f);
            var layers = new List<LhfxLayer>(2)
            {
                CreateLayer("semantic_heartbeat_lub", "vibro", LH_ZoneHint.Torso, LH_Flags.None, eLub, 0.35f, 52f, 75f, "sine", activeBraking: false, allowEms: false, timeOffsetMs: 0f, posOverride: heartPos),
                CreateLayer("semantic_heartbeat_dub", "vibro", LH_ZoneHint.Torso, LH_Flags.None, eDub, 0.40f, 64f, 60f, "sine", activeBraking: false, allowEms: false, timeOffsetMs: 150f, posOverride: heartPos)
            };
            return (LH_BusID.PlayerVitals, 0.25f, layers);
        }

        if (HasAny(tokens, "heal", "health", "eat", "drink", "potion", "tingle", "choke", "poison", "burn", "freeze", "cold", "hunger"))
        {
            float energy = ClampEnergy(0.48f * intensityMod);
            float freq = HasAny(tokens, "freeze", "cold") ? 135f : (HasAny(tokens, "burn", "poison") ? 95f : 65f);
            float decay = HasAny(tokens, "eat", "drink") ? 90f : 210f;
            var layers = BuildSingleOrDualLayers(sp, "semantic_vitals", "vibro", energy, 0.25f, freq, decay, "sine", activeBraking: false, allowEms: false);
            return (LH_BusID.PlayerVitals, 0.40f, layers);
        }

        // PRIORYTET 10: Magia / Zaklęcia (w tym Fireball)
        if (HasAny(tokens, "spell", "magic", "telekinesis", "cast", "laser", "plasma") || isFireballSpell)
        {
            float energy = ClampEnergy(0.62f * intensityMod);
            var layers = BuildSingleOrDualLayers(sp, "semantic_magic", "vibro", energy, 0.65f, 155f, 120f, "triangle", activeBraking: false, allowEms: false);
            return (LH_BusID.Environment, 0.45f, layers);
        }

        // PRIORYTET 11: Lokomocja i środowisko
        if (HasAny(tokens, "fall", "land", "jump", "jetpack", "foot", "step", "climb", "zipline", "swim", "water", "splash", "rain", "teleport", "wind", "rumble", "engine", "env", "ambient", "drum", "alarm"))
        {
            bool isImpactStep = HasAny(tokens, "fall", "land", "jump", "step");
            float energy = ClampEnergy((isImpactStep ? 0.55f : 0.34f) * intensityMod);
            float freq = isImpactStep ? 52f : 62f;
            float decay = isImpactStep ? 95f : 220f;
            var layers = BuildSingleOrDualLayers(sp, "semantic_env", "vibro", energy, isImpactStep ? 0.55f : 0.20f, freq, decay, "sine", activeBraking: false, allowEms: false);
            return (LH_BusID.Environment, 0.65f, layers);
        }

        // Fallback bezpieczny (zawsze SuppressEms, aby nieznana nazwa nie kopała prądem)
        float fallbackEnergy = ClampEnergy(0.50f * intensityMod);
        var fallbackLayers = BuildSingleOrDualLayers(sp, "semantic_vibro", "vibro", fallbackEnergy, 0.50f, 120f, 80f, "sine", activeBraking: false, allowEms: false);
        return (LH_BusID.Environment, 0.25f, fallbackLayers);
    }

    private static List<LhfxLayer> BuildSingleOrDualLayers(
        SpatialContext sp,
        string idBase,
        string modality,
        float energy,
        float sharpness,
        float baseFreqHz,
        float decayMs,
        string waveShape,
        bool activeBraking,
        bool allowEms)
    {
        if (sp.IsDualWield)
        {
            float absX = MathF.Max(0.60f, MathF.Abs(sp.X) > 0.1f ? MathF.Abs(sp.X) : 1.60f);
            var leftZone = absX >= 1.6f ? LH_ZoneHint.HandLeft : (absX >= 1.1f ? LH_ZoneHint.ArmLeft : LH_ZoneHint.Torso);
            var rightZone = absX >= 1.6f ? LH_ZoneHint.HandRight : (absX >= 1.1f ? LH_ZoneHint.ArmRight : LH_ZoneHint.Torso);
            return new List<LhfxLayer>(2)
            {
                CreateLayer($"{idBase}_l", modality, leftZone, sp.Flags, energy, sharpness, baseFreqHz, decayMs, waveShape, activeBraking, allowEms, timeOffsetMs: 0f, posOverride: new Vector3(-absX, sp.Y, sp.Z)),
                CreateLayer($"{idBase}_r", modality, rightZone, sp.Flags, energy, sharpness, baseFreqHz, decayMs, waveShape, activeBraking, allowEms, timeOffsetMs: 0f, posOverride: new Vector3(absX, sp.Y, sp.Z))
            };
        }

        return new List<LhfxLayer>(1)
        {
            CreateLayer(idBase, modality, sp.Zone, sp.Flags, energy, sharpness, baseFreqHz, decayMs, waveShape, activeBraking, allowEms, timeOffsetMs: 0f)
        };
    }

    private static LhfxLayer CreateLayer(
        string id,
        string modality,
        LH_ZoneHint zone,
        LH_Flags flags,
        float energy,
        float sharpness,
        float baseFreqHz,
        float decayMs,
        string waveShape,
        bool activeBraking,
        bool allowEms,
        float timeOffsetMs,
        Vector3? posOverride = null,
        float? spreadOverride = null,
        float? pulseWidthUs = null)
    {
        var parameters = new Dictionary<string, object>
        {
            ["intensity"] = energy,
            ["sharpness"] = sharpness,
            ["base_freq_hz"] = baseFreqHz,
            ["wave_shape"] = waveShape,
            ["active_braking"] = activeBraking,
            ["allow_ems"] = allowEms,
            ["headshot"] = (flags & LH_Flags.Headshot) != 0
        };

        if (posOverride.HasValue)
        {
            parameters["pos_x"] = posOverride.Value.X;
            parameters["pos_y"] = posOverride.Value.Y;
            parameters["pos_z"] = posOverride.Value.Z;
        }
        if (spreadOverride.HasValue)
        {
            parameters["spread_radius"] = spreadOverride.Value;
        }
        if (pulseWidthUs.HasValue)
        {
            parameters["pulse_width_us"] = pulseWidthUs.Value;
        }

        return new LhfxLayer
        {
            Id = id,
            Modality = modality,
            Enabled = true,
            TimeOffsetMs = timeOffsetMs,
            ZoneHint = zone == LH_ZoneHint.Torso ? null : zone.ToString(),
            Envelope = new LhfxEnvelope
            {
                AttackMs = sharpness > 0.7f ? 1.5f : 12.0f,
                DecayMs = decayMs,
                SustainLevel = 0.0f,
                ReleaseMs = 0.0f,
                CurveType = "exponential_decay"
            },
            Parameters = parameters
        };
    }

    private static float ClampEnergy(float value) => Math.Clamp(value, 0.05f, 1.25f);

    /// <summary>
    /// Tworzy bezpośrednio pojedynczy <see cref="LH_EventPacket"/> z analizy semantycznej nazwy
    /// (z zachowaniem spójnych flag ABI v1.1: <c>PreferEms</c> / <c>SuppressEms</c> / <c>Headshot</c>).
    /// </summary>
    public static LH_EventPacket SynthesizePacket(string effectName, float intensityMultiplier = 1.0f)
    {
        var asset = SynthesizeFromName(effectName);
        var defaultPos = asset.Spatial.DefaultPosition ?? new LhfxPosition(0f, 0.25f, 1.0f);
        var layer = asset.Layers[0];

        float x = GetFloat(layer.Parameters, "pos_x", defaultPos.X);
        float y = GetFloat(layer.Parameters, "pos_y", defaultPos.Y);
        float z = GetFloat(layer.Parameters, "pos_z", defaultPos.Z);
        float spread = GetFloat(layer.Parameters, "spread_radius", asset.Spatial.SpreadRadius);

        float energy = GetFloat(layer.Parameters, "intensity", 0.5f) * intensityMultiplier;
        float sharpness = GetFloat(layer.Parameters, "sharpness", 0.5f);
        float freq = GetFloat(layer.Parameters, "base_freq_hz", 120f);
        var bus = ParseBusId(asset.Metadata.TargetBus);

        LH_ZoneHint zone = !string.IsNullOrWhiteSpace(layer.ZoneHint) &&
                           Enum.TryParse<LH_ZoneHint>(layer.ZoneHint, ignoreCase: true, out var parsedZone)
            ? parsedZone
            : new Common.Coordinates.TcsVector3(x, y, z).DetermineZoneHint();

        LH_Flags flags = LH_Flags.None;
        if (GetBool(layer.Parameters, "active_braking")) flags |= LH_Flags.ActiveBraking;
        if (GetBool(layer.Parameters, "headshot") || zone == LH_ZoneHint.Head) flags |= LH_Flags.Headshot;

        bool hasEmsLayer = false;
        for (int i = 0; i < asset.Layers.Count; i++)
        {
            if (string.Equals(asset.Layers[i].Modality, "ems", StringComparison.OrdinalIgnoreCase))
            {
                hasEmsLayer = true;
                break;
            }
        }

        bool allowEms = GetBool(layer.Parameters, "allow_ems");
        if (hasEmsLayer)
        {
            flags |= LH_Flags.PreferEms;
        }
        else if (string.Equals(layer.Modality, "vibro", StringComparison.OrdinalIgnoreCase) && !allowEms)
        {
            flags |= LH_Flags.SuppressEms;
        }

        return LH_EventPacket.CreateKinetic(
            new Vector3(x, y, z),
            energy,
            sharpness,
            freq,
            layer.Envelope.DecayMs,
            spread,
            bus,
            zone,
            flags);
    }

    internal static LH_BusID ParseBusId(string? targetBus) => (targetBus?.ToUpperInvariant()) switch
    {
        "CRITICAL_IMPACT" => LH_BusID.CriticalImpact,
        "WEAPON_RECOIL" => LH_BusID.WeaponRecoil,
        "ENVIRONMENT" => LH_BusID.Environment,
        "PLAYER_VITALS" => LH_BusID.PlayerVitals,
        "UI_FEEDBACK" or "UI_AND_BODY" => LH_BusID.UiFeedback,
        _ => LH_BusID.Environment
    };

    private static float GetFloat(Dictionary<string, object> dict, string key, float fallback)
    {
        if (!dict.TryGetValue(key, out var val)) return fallback;
        return val is float f ? f : Convert.ToSingle(val);
    }

    private static bool GetBool(Dictionary<string, object> dict, string key)
    {
        return dict.TryGetValue(key, out var val) && val is bool b && b;
    }

    private static bool HasAny(HashSet<string> tokens, params string[] candidates)
    {
        foreach (var c in candidates)
        {
            if (tokens.Contains(c)) return true;
        }
        return false;
    }

    private static HashSet<string> Tokenize(string name)
    {
        // 1. Rozbijamy akronimy (RPGExplosion -> RPG_Explosion, SMGShoot -> SMG_Shoot)
        string step1 = AcronymSplitRegex().Replace(name, "$1_$2");
        // 2. Rozbijamy granice camelCase (RecoilGun -> Recoil_Gun)
        string step2 = CamelCaseSplitRegex().Replace(step1, "$1_$2");
        string[] parts = step2.Split(['_', '-', ' ', '.', '/', ':'], StringSplitOptions.RemoveEmptyEntries);

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawPart in parts)
        {
            string lower = rawPart.ToLowerInvariant();
            if (NoiseTokens.Contains(lower)) continue;

            // 3. Oddzielenie sufiksów cyfrowych (Block_L1 -> "l", HeartBeat1 -> "heartbeat")
            var digitMatch = TrailingDigitsRegex().Match(lower);
            if (digitMatch.Success)
            {
                string alphaPart = digitMatch.Groups[1].Value;
                if (!NoiseTokens.Contains(alphaPart))
                {
                    AddNormalizedToken(set, alphaPart);
                }
                continue;
            }

            AddNormalizedToken(set, lower);
        }

        return set;
    }

    private static void AddNormalizedToken(HashSet<string> set, string token)
    {
        if (string.IsNullOrEmpty(token) || NoiseTokens.Contains(token)) return;

        if (CompoundExpansions.TryGetValue(token, out var expanded))
        {
            for (int i = 0; i < expanded.Length; i++)
                set.Add(expanded[i]);
            return;
        }

        set.Add(token);

        string stemmed = StemEnglishToken(token);
        if (!string.Equals(stemmed, token, StringComparison.Ordinal))
        {
            if (CompoundExpansions.TryGetValue(stemmed, out var expandedStem))
            {
                for (int i = 0; i < expandedStem.Length; i++)
                    set.Add(expandedStem[i]);
            }
            else
            {
                set.Add(stemmed);
            }
        }
    }

    private static string StemEnglishToken(string token)
    {
        if (token.Length <= 3 || StemProtectedWords.Contains(token))
            return token;

        if (token == "feet") return "foot";
        if (token == "ribs") return "rib";
        if (token == "knives") return "knife";
        if (token == "exploded" || token == "exploding") return "explode";
        if (token == "stabbed" || token == "stabbing") return "stab";
        if (token == "grabbed" || token == "grabbing") return "grab";
        if (token == "choking" || token == "choked") return "choke";
        if (token == "frozen" || token == "freezing") return "freeze";
        if (token == "biting" || token == "bitten") return "bite";
        if (token == "slicing" || token == "sliced") return "slice";
        if (token == "damaged" || token == "damaging") return "damage";
        if (token == "firing" || token == "fired") return "fire";
        if (token == "struck") return "strike";
        if (token == "dying") return "die";

        if (token.Length > 5 && token.EndsWith("ing", StringComparison.Ordinal))
        {
            string stem = token[..^3];
            // np. "shooting" -> "shoot", "healing" -> "heal", "reloading" -> "reload", "biting" -> "bite"
            if (stem.Length >= 3 && stem[^1] == stem[^2] && stem[^1] is not ('s' or 'l' or 'f'))
                stem = stem[..^1];
            return stem;
        }

        if (token.Length > 4 && token.EndsWith("ed", StringComparison.Ordinal))
        {
            string stem = token[..^2];
            if (stem.Length >= 3 && stem[^1] == stem[^2] && stem[^1] is not ('s' or 'l' or 'f'))
                stem = stem[..^1];
            return stem;
        }

        if (token.Length > 4 && token.EndsWith("es", StringComparison.Ordinal) &&
            (token.EndsWith("shes", StringComparison.Ordinal) || token.EndsWith("ches", StringComparison.Ordinal) || token.EndsWith("xes", StringComparison.Ordinal)))
        {
            return token[..^2];
        }

        if (token.Length > 3 && token.EndsWith('s') && !token.EndsWith("ss", StringComparison.Ordinal))
        {
            return token[..^1];
        }

        return token;
    }

    [GeneratedRegex("([A-Z]+)([A-Z][a-z])")]
    private static partial Regex AcronymSplitRegex();

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex CamelCaseSplitRegex();

    [GeneratedRegex("^([a-z]+)[0-9]+$")]
    private static partial Regex TrailingDigitsRegex();
}
