// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Thread-safe registry of pluggable <see cref="IMultiDeviceRoutingStrategy"/> implementations.
/// Register new routing algorithms here to expose them via <see cref="MultiDeviceRoutingPolicy.StrategyId"/>.
/// </summary>
public static class MultiDeviceRoutingStrategyRegistry
{
    public const string SmartCrossoverAliasId = "smart_crossover_v1";

    private static readonly ConcurrentDictionary<string, IMultiDeviceRoutingStrategy> Strategies =
        new(StringComparer.OrdinalIgnoreCase);

    static MultiDeviceRoutingStrategyRegistry()
    {
        Strategies[MultiDeviceRoutingPolicy.DefaultStrategyId] = SmartCrossoverRoutingStrategy.Instance;
        Strategies[SmartCrossoverAliasId] = SmartCrossoverRoutingStrategy.Instance;
    }

    public static IMultiDeviceRoutingStrategy Default => SmartCrossoverRoutingStrategy.Instance;

    public static void Register(IMultiDeviceRoutingStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        if (string.IsNullOrWhiteSpace(strategy.StrategyId))
            throw new ArgumentException("Routing strategy StrategyId must not be null or empty.", nameof(strategy));

        Strategies[strategy.StrategyId.Trim()] = strategy;
    }

    public static IMultiDeviceRoutingStrategy Resolve(string? strategyId)
    {
        if (string.IsNullOrWhiteSpace(strategyId))
            return Default;

        return Strategies.TryGetValue(strategyId.Trim(), out var strategy)
            ? strategy
            : Default;
    }

    public static IReadOnlyList<IMultiDeviceRoutingStrategy> GetRegisteredStrategies()
    {
        var seen = new HashSet<IMultiDeviceRoutingStrategy>();
        var list = new List<IMultiDeviceRoutingStrategy>();

        if (seen.Add(Default))
            list.Add(Default);

        foreach (var kvp in Strategies.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(kvp.Value))
                list.Add(kvp.Value);
        }

        return list;
    }
}

/// <summary>
/// Zero-allocation helper utilities for building multi-device routing contexts and inspecting bridge coverage.
/// </summary>
public static class MultiDeviceRouter
{
    private const HapticZoneMask LeftLimbMask = HapticZoneMask.ArmLeft | HapticZoneMask.HandLeft;
    private const HapticZoneMask RightLimbMask = HapticZoneMask.ArmRight | HapticZoneMask.HandRight;

    public static HapticZoneMask ToZoneMask(LH_ZoneHint zone) => zone switch
    {
        LH_ZoneHint.Torso => HapticZoneMask.Torso,
        LH_ZoneHint.Head => HapticZoneMask.Head,
        LH_ZoneHint.ArmLeft => HapticZoneMask.ArmLeft,
        LH_ZoneHint.ArmRight => HapticZoneMask.ArmRight,
        LH_ZoneHint.HandLeft => HapticZoneMask.HandLeft,
        LH_ZoneHint.HandRight => HapticZoneMask.HandRight,
        LH_ZoneHint.Feet => HapticZoneMask.Feet,
        _ => HapticZoneMask.None
    };

    /// <summary>
    /// Groups arm and hand zones per side so forearm accessories (Tactosy), bicep EMS bands (TrueGear/OWO),
    /// and hand devices (ForceTube/gloves) coordinate cleanly on the same limb.
    /// </summary>
    public static HapticZoneMask ToLimbGroupMask(LH_ZoneHint zone) => zone switch
    {
        LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft => LeftLimbMask,
        LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight => RightLimbMask,
        _ => ToZoneMask(zone)
    };

    public static LH_ZoneHint ResolveEffectiveZone(in LH_EventPacket packet)
    {
        if (Enum.IsDefined(packet.zone_hint))
            return packet.zone_hint;

        return new TcsVector3(packet.entry_pos_x, packet.entry_pos_y, packet.entry_pos_z).DetermineZoneHint();
    }

    public static BridgeZoneCoverage GetBridgeCoverage(
        IHardwareBridge bridge,
        IReadOnlyList<ActuatorDefinition>? topology = null)
    {
        var live = bridge.GetLiveZoneCoverage();
        if (live.HasValue)
            return live.Value;

        var topo = topology ?? bridge.GetActuatorTopology();
        var modalities = bridge.Modalities;
        bool supportsVibro = (modalities & SupportedModalities.Vibration) != 0;
        bool supportsEms = (modalities & SupportedModalities.EMS) != 0;

        HapticZoneMask vibroZones = HapticZoneMask.None;
        HapticZoneMask emsZones = HapticZoneMask.None;

        for (int i = 0; i < topo.Count; i++)
        {
            var act = topo[i];
            HapticZoneMask bit = ToZoneMask(act.Zone);
            if (bit == HapticZoneMask.None)
                continue;

            if (act.IsEms)
            {
                if (supportsEms) emsZones |= bit;
            }
            else if (supportsVibro)
            {
                vibroZones |= bit;
            }
        }

        HapticZoneMask allZones = vibroZones | emsZones;
        bool isDedicatedAccessory = allZones != HapticZoneMask.None && (allZones & HapticZoneMask.Torso) == 0;
        return new BridgeZoneCoverage(vibroZones, emsZones, isDedicatedAccessory);
    }

    public static MultiDeviceRoutingContext BuildContext(
        ReadOnlySpan<IHardwareBridge> bridges,
        in MultiDeviceRoutingPolicy policy,
        bool isAntiTetanusResting)
    {
        HapticZoneMask vibroZones = HapticZoneMask.None;
        HapticZoneMask emsZones = HapticZoneMask.None;
        HapticZoneMask dedicatedVibroZones = HapticZoneMask.None;
        HapticZoneMask dedicatedEmsZones = HapticZoneMask.None;
        int connectedCount = 0;

        for (int i = 0; i < bridges.Length; i++)
        {
            var bridge = bridges[i];
            if (!bridge.IsConnected)
                continue;

            connectedCount++;
            var coverage = GetBridgeCoverage(bridge);
            vibroZones |= coverage.VibroZones;
            emsZones |= coverage.EmsZones;

            if (coverage.IsDedicatedAccessory)
            {
                dedicatedVibroZones |= coverage.VibroZones;
                dedicatedEmsZones |= coverage.EmsZones;
            }
        }

        HapticZoneMask hybridOverlap = ComputeHybridOverlapMask(vibroZones, emsZones);
        bool antiTetanusFallback = isAntiTetanusResting &&
                                   policy.AntiTetanusVibroFallback &&
                                   vibroZones != HapticZoneMask.None;

        return new MultiDeviceRoutingContext(
            vibroZones,
            emsZones,
            dedicatedVibroZones,
            dedicatedEmsZones,
            hybridOverlap,
            antiTetanusFallback,
            connectedCount);
    }

    private static HapticZoneMask ComputeHybridOverlapMask(HapticZoneMask vibroZones, HapticZoneMask emsZones)
    {
        HapticZoneMask overlap = vibroZones & emsZones;
        if ((vibroZones & LeftLimbMask) != 0 && (emsZones & LeftLimbMask) != 0)
            overlap |= LeftLimbMask;
        if ((vibroZones & RightLimbMask) != 0 && (emsZones & RightLimbMask) != 0)
            overlap |= RightLimbMask;
        return overlap;
    }

    public static VoiceBridgeRoutingDecision ResolveVoiceRouting(
        in LH_EventPacket packet,
        bool hasExplicitEmsOverride,
        in BridgeZoneCoverage bridgeCoverage,
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy)
    {
        var strategy = MultiDeviceRoutingStrategyRegistry.Resolve(policy.StrategyId);
        return strategy.ResolveVoiceRouting(in packet, hasExplicitEmsOverride, in bridgeCoverage, in context, in policy);
    }

    public static ulong ComputeBridgeRoutingCacheKey(
        in BridgeZoneCoverage bridgeCoverage,
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy)
    {
        var strategy = MultiDeviceRoutingStrategyRegistry.Resolve(policy.StrategyId);
        return strategy.ComputeBridgeRoutingCacheKey(in bridgeCoverage, in context, in policy);
    }

    public static string FormatRoutingSummary(
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy)
    {
        var strategy = MultiDeviceRoutingStrategyRegistry.Resolve(policy.StrategyId);
        return strategy.FormatRoutingSummary(in context, in policy);
    }
}

/// <summary>
/// Default routing strategy implementing zone-aware accessory offloading and Vibro+EMS tactile crossover.
/// </summary>
public sealed class SmartCrossoverRoutingStrategy : IMultiDeviceRoutingStrategy
{
    public static SmartCrossoverRoutingStrategy Instance { get; } = new();

    private static readonly uint StrategyHashBits =
        LH_EffectHash.ComputeFnv1a32(MultiDeviceRoutingPolicy.DefaultStrategyId) & 0x7FFu;

    public string StrategyId => MultiDeviceRoutingPolicy.DefaultStrategyId;
    public string DisplayName => "Smart Crossover";
    public string Description => "Zone-aware accessory offload and Vibro+EMS tactile crossover.";

    public VoiceBridgeRoutingDecision ResolveVoiceRouting(
        in LH_EventPacket packet,
        bool hasExplicitEmsOverride,
        in BridgeZoneCoverage bridgeCoverage,
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy)
    {
        LH_ZoneHint resolvedZone = MultiDeviceRouter.ResolveEffectiveZone(in packet);
        HapticZoneMask limbMask = MultiDeviceRouter.ToLimbGroupMask(resolvedZone);

        bool isMirrorAll = policy.HybridModality == HybridModalityMode.MirrorAll;
        bool effectiveHybridContext = bridgeCoverage.IsHybrid || (!isMirrorAll && context.HasGlobalHybrid);

        bool suppressEms = (packet.flags & LH_Flags.SuppressEms) != 0;
        bool suppressVibro = (packet.flags & LH_Flags.SuppressVibro) != 0;
        bool voiceTriggersEms = !suppressEms && (hasExplicitEmsOverride || LoomLiteEngine.ShouldTriggerHybridEms(in packet));

        bool zoneInHybridOverlap = (context.HybridOverlapZones & limbMask) != 0;
        bool zoneHasGlobalEms = (context.EmsZones & limbMask) != 0;
        bool antiTetanusFallback = context.IsAntiTetanusFallbackActive;

        float vibroScale = 1.0f;
        bool allowEms = bridgeCoverage.HasEms;

        if (suppressEms && effectiveHybridContext)
        {
            allowEms = false;
        }

        if (suppressVibro && effectiveHybridContext && zoneHasGlobalEms && !antiTetanusFallback)
        {
            vibroScale = 0.0f;
        }

        if (zoneInHybridOverlap && !isMirrorAll)
        {
            if (antiTetanusFallback)
            {
                allowEms = false;
                vibroScale = 1.0f;
            }
            else if (voiceTriggersEms)
            {
                allowEms = bridgeCoverage.HasEms;
                if (!suppressVibro)
                {
                    vibroScale = policy.HybridModality switch
                    {
                        HybridModalityMode.SmartCrossover => float.IsFinite(policy.VibroDuckingUnderEms)
                            ? Math.Clamp(policy.VibroDuckingUnderEms, 0f, 1f)
                            : 0.40f,
                        HybridModalityMode.ExclusiveSplit => 0.0f,
                        HybridModalityMode.LayeredBoost => 1.0f,
                        _ => 1.0f
                    };
                }
            }
            else
            {
                // Ambient, soft, or SuppressEms event on a shared Vibro+EMS zone routes strictly to Vibro.
                allowEms = false;
                if (!suppressVibro)
                {
                    vibroScale = 1.0f;
                }
            }
        }
        else if (!bridgeCoverage.IsHybrid && bridgeCoverage.HasEms && effectiveHybridContext && !isMirrorAll)
        {
            // Pure-EMS bridge alongside a Vibro vest on a non-overlapping zone (for example, OWO arm EMS next to X40).
            if (!voiceTriggersEms || antiTetanusFallback)
            {
                allowEms = false;
            }
        }

        bool isNonTorsoZone = resolvedZone is LH_ZoneHint.Head
            or LH_ZoneHint.ArmLeft
            or LH_ZoneHint.ArmRight
            or LH_ZoneHint.HandLeft
            or LH_ZoneHint.HandRight
            or LH_ZoneHint.Feet;

        bool suppressSyntheticFallback = false;
        if (bridgeCoverage.HasTorso && isNonTorsoZone)
        {
            suppressSyntheticFallback = policy.ZoneFallback switch
            {
                ZoneFallbackMode.StrictZones => true,
                ZoneFallbackMode.SmartOffload => (context.DedicatedZones & limbMask) != 0,
                ZoneFallbackMode.AlwaysMirror => false,
                _ => (context.DedicatedZones & limbMask) != 0
            };
        }

        bool isArmOrHand = resolvedZone is LH_ZoneHint.ArmLeft
            or LH_ZoneHint.ArmRight
            or LH_ZoneHint.HandLeft
            or LH_ZoneHint.HandRight;
        bool useGentleArmSpill = isArmOrHand && effectiveHybridContext && zoneHasGlobalEms && !antiTetanusFallback;

        return new VoiceBridgeRoutingDecision(
            vibroScale,
            allowEms,
            suppressSyntheticFallback,
            effectiveHybridContext,
            useGentleArmSpill);
    }

    public ulong ComputeBridgeRoutingCacheKey(
        in BridgeZoneCoverage bridgeCoverage,
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy)
    {
        ulong key = 0;
        key |= (ulong)((byte)bridgeCoverage.VibroZones & 0x7Fu);
        key |= (ulong)((byte)bridgeCoverage.EmsZones & 0x7Fu) << 7;
        key |= (bridgeCoverage.IsDedicatedAccessory ? 1UL : 0UL) << 14;
        key |= (ulong)((byte)context.VibroZones & 0x7Fu) << 15;
        key |= (ulong)((byte)context.EmsZones & 0x7Fu) << 22;
        key |= (ulong)((byte)context.DedicatedZones & 0x7Fu) << 29;
        key |= (ulong)((byte)context.HybridOverlapZones & 0x7Fu) << 36;
        key |= (context.IsAntiTetanusFallbackActive ? 1UL : 0UL) << 43;
        key |= (ulong)((byte)policy.ZoneFallback & 0x3u) << 44;
        key |= (ulong)((byte)policy.HybridModality & 0x3u) << 46;
        key |= (policy.AntiTetanusVibroFallback ? 1UL : 0UL) << 48;
        key |= (ulong)StrategyHashBits << 49;
        return key;
    }

    public string FormatRoutingSummary(
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy)
    {
        if (context.ConnectedBridgeCount == 0)
            return "No devices connected";

        var sb = new StringBuilder(128);

        bool torsoVibro = (context.VibroZones & HapticZoneMask.Torso) != 0;
        bool torsoEms = (context.EmsZones & HapticZoneMask.Torso) != 0;
        if (torsoVibro && torsoEms)
        {
            sb.Append("Torso: Vibro+EMS (");
            sb.Append(FormatHybridModeLabel(policy));
            sb.Append(')');
        }
        else if (torsoVibro)
        {
            sb.Append("Torso: Vibro");
        }
        else if (torsoEms)
        {
            sb.Append("Torso: EMS");
        }

        if (context.IsAntiTetanusFallbackActive)
        {
            AppendSeparator(sb);
            sb.Append("Anti-Tetanus Vibro Fallback");
        }

        bool dedArmL = (context.DedicatedZones & HapticZoneMask.ArmLeft) != 0;
        bool dedArmR = (context.DedicatedZones & HapticZoneMask.ArmRight) != 0;
        if (dedArmL || dedArmR)
        {
            AppendSeparator(sb);
            string sides = dedArmL && dedArmR ? "L/R" : (dedArmL ? "L" : "R");
            bool armOverlap = (context.HybridOverlapZones & (HapticZoneMask.ArmLeft | HapticZoneMask.ArmRight)) != 0;
            sb.Append($"Arms: {sides} ");
            sb.Append(FormatZoneActionLabel(policy.ZoneFallback));
            if (armOverlap && policy.HybridModality != HybridModalityMode.MirrorAll)
            {
                sb.Append($" + {FormatHybridModeLabel(policy)}");
            }
        }
        else
        {
            bool emsArmL = (context.EmsZones & HapticZoneMask.ArmLeft) != 0;
            bool emsArmR = (context.EmsZones & HapticZoneMask.ArmRight) != 0;
            if (emsArmL || emsArmR)
            {
                AppendSeparator(sb);
                string sides = emsArmL && emsArmR ? "L/R" : (emsArmL ? "L" : "R");
                sb.Append($"Arms: EMS ({sides})");
            }
        }

        bool dedHandL = (context.DedicatedZones & HapticZoneMask.HandLeft) != 0;
        bool dedHandR = (context.DedicatedZones & HapticZoneMask.HandRight) != 0;
        if (dedHandL || dedHandR)
        {
            AppendSeparator(sb);
            string sides = dedHandL && dedHandR ? "L/R" : (dedHandL ? "L" : "R");
            sb.Append($"Hands: {sides} {FormatZoneActionLabel(policy.ZoneFallback)}");
        }

        if ((context.DedicatedZones & HapticZoneMask.Head) != 0)
        {
            AppendSeparator(sb);
            sb.Append($"Head: {FormatZoneActionLabel(policy.ZoneFallback)}");
        }

        if ((context.DedicatedZones & HapticZoneMask.Feet) != 0)
        {
            AppendSeparator(sb);
            sb.Append($"Feet: {FormatZoneActionLabel(policy.ZoneFallback)}");
        }

        return sb.Length > 0 ? sb.ToString() : $"{context.ConnectedBridgeCount} device(s) connected";
    }

    private static string FormatHybridModeLabel(in MultiDeviceRoutingPolicy policy) => policy.HybridModality switch
    {
        HybridModalityMode.SmartCrossover =>
            $"Smart Crossover {Math.Clamp((int)MathF.Round(policy.VibroDuckingUnderEms * 100f), 0, 100)}%",
        HybridModalityMode.ExclusiveSplit => "Exclusive Split",
        HybridModalityMode.LayeredBoost => "Layered Boost",
        HybridModalityMode.MirrorAll => "Mirror All",
        _ => "Smart Crossover"
    };

    private static string FormatZoneActionLabel(ZoneFallbackMode mode) => mode switch
    {
        ZoneFallbackMode.SmartOffload => "Offloaded",
        ZoneFallbackMode.AlwaysMirror => "Mirrored",
        ZoneFallbackMode.StrictZones => "Isolated",
        _ => "Offloaded"
    };

    private static void AppendSeparator(StringBuilder sb)
    {
        if (sb.Length > 0)
            sb.Append(" · ");
    }
}
