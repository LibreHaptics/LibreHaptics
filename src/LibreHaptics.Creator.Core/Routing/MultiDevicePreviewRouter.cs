// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Creator.Core.Routing
{
    public readonly record struct PreviewRoutingContext(
        HapticZoneMask VibroZones,
        HapticZoneMask EmsZones,
        HapticZoneMask DedicatedVibroZones,
        HapticZoneMask DedicatedEmsZones,
        HapticZoneMask HybridOverlapZones,
        bool IsAntiTetanusFallbackActive,
        int DeviceCount)
    {
        public HapticZoneMask DedicatedZones => DedicatedVibroZones | DedicatedEmsZones;
        public bool HasGlobalHybrid => VibroZones != HapticZoneMask.None && EmsZones != HapticZoneMask.None;
    }

    public readonly record struct PreviewRoutingDecision(
        float VibroScale,
        bool AllowEmsOnDevice,
        bool SuppressSyntheticFallback,
        bool EffectiveHybridContext,
        bool UseGentleArmSpill);

    /// <summary>
    /// Creator-side multi-device routing evaluator matching LibreHaptics Player's
    /// <c>MultiDeviceRouter</c> and <c>SmartCrossoverRoutingStrategy</c> semantics 1:1.
    /// </summary>
    public static class MultiDevicePreviewRouter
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

        public static BridgeZoneCoverage ComputeTopologyCoverage(IReadOnlyList<ActuatorDefinition> actuators)
        {
            ArgumentNullException.ThrowIfNull(actuators);
            HapticZoneMask vibroZones = HapticZoneMask.None;
            HapticZoneMask emsZones = HapticZoneMask.None;

            for (int i = 0; i < actuators.Count; i++)
            {
                var act = actuators[i];
                HapticZoneMask bit = ToZoneMask(act.Zone);
                if (bit == HapticZoneMask.None)
                    continue;

                if (act.IsEms) emsZones |= bit;
                else vibroZones |= bit;
            }

            HapticZoneMask allZones = vibroZones | emsZones;
            bool isDedicatedAccessory = allZones != HapticZoneMask.None && (allZones & HapticZoneMask.Torso) == 0;
            return new BridgeZoneCoverage(vibroZones, emsZones, isDedicatedAccessory);
        }

        public static PreviewRoutingContext BuildContext(
            IReadOnlyList<BridgeZoneCoverage> coverages,
            in MultiDeviceRoutingPolicy policy,
            bool isAntiTetanusResting = false)
        {
            ArgumentNullException.ThrowIfNull(coverages);
            HapticZoneMask vibroZones = HapticZoneMask.None;
            HapticZoneMask emsZones = HapticZoneMask.None;
            HapticZoneMask dedicatedVibroZones = HapticZoneMask.None;
            HapticZoneMask dedicatedEmsZones = HapticZoneMask.None;
            int count = 0;

            for (int i = 0; i < coverages.Count; i++)
            {
                var coverage = coverages[i];
                if (coverage.AllZones == HapticZoneMask.None)
                    continue;

                count++;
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

            return new PreviewRoutingContext(
                vibroZones,
                emsZones,
                dedicatedVibroZones,
                dedicatedEmsZones,
                hybridOverlap,
                antiTetanusFallback,
                count);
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

        public static bool ShouldTriggerHybridEms(in LH_EventPacket pkt)
        {
            if ((pkt.flags & LH_Flags.SuppressEms) != 0)
                return false;
            if ((pkt.flags & LH_Flags.PreferEms) != 0)
                return true;

            if (pkt.zone_hint is LH_ZoneHint.ArmLeft or LH_ZoneHint.ArmRight or LH_ZoneHint.HandLeft or LH_ZoneHint.HandRight)
                return true;
            if (pkt.bus_id == LH_BusID.WeaponRecoil && pkt.energy >= 0.20f)
                return true;
            return pkt.attack_sharpness >= 0.65f && pkt.energy >= 0.25f;
        }

        public static PreviewRoutingDecision ResolveVoiceRouting(
            in LH_EventPacket packet,
            bool hasExplicitEmsOverride,
            in BridgeZoneCoverage deviceCoverage,
            in PreviewRoutingContext context,
            in MultiDeviceRoutingPolicy policy)
        {
            LH_ZoneHint resolvedZone = ResolveEffectiveZone(in packet);
            HapticZoneMask limbMask = ToLimbGroupMask(resolvedZone);

            bool isMirrorAll = policy.HybridModality == HybridModalityMode.MirrorAll;
            bool effectiveHybridContext = deviceCoverage.IsHybrid || (!isMirrorAll && context.HasGlobalHybrid);

            bool suppressEms = (packet.flags & LH_Flags.SuppressEms) != 0;
            bool suppressVibro = (packet.flags & LH_Flags.SuppressVibro) != 0;
            bool voiceTriggersEms = !suppressEms && (hasExplicitEmsOverride || ShouldTriggerHybridEms(in packet));

            bool zoneInHybridOverlap = (context.HybridOverlapZones & limbMask) != 0;
            bool zoneHasGlobalEms = (context.EmsZones & limbMask) != 0;
            bool antiTetanusFallback = context.IsAntiTetanusFallbackActive;

            float vibroScale = 1.0f;
            bool allowEms = deviceCoverage.HasEms;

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
                    allowEms = deviceCoverage.HasEms;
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
            else if (!deviceCoverage.IsHybrid && deviceCoverage.HasEms && effectiveHybridContext && !isMirrorAll)
            {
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
            if (deviceCoverage.HasTorso && isNonTorsoZone)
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

            return new PreviewRoutingDecision(
                vibroScale,
                allowEms,
                suppressSyntheticFallback,
                effectiveHybridContext,
                useGentleArmSpill);
        }

        public static void CalculateRoutedGains(
            in LH_EventPacket packet,
            bool hasExplicitEmsOverride,
            IReadOnlyList<ActuatorDefinition> topology,
            in BridgeZoneCoverage deviceCoverage,
            in PreviewRoutingContext context,
            in MultiDeviceRoutingPolicy policy,
            float[] destinationGains)
        {
            int count = topology.Count;
            if (destinationGains.Length < count)
                throw new ArgumentException("Destination gain array is smaller than the topology.", nameof(destinationGains));

            Array.Clear(destinationGains, 0, count);
            if (count == 0)
                return;

            var decision = ResolveVoiceRouting(in packet, hasExplicitEmsOverride, in deviceCoverage, in context, in policy);
            var pos = new Vector3(packet.entry_pos_x, packet.entry_pos_y, packet.entry_pos_z);
            float spread = Math.Clamp(packet.spread_radius, 0.01f, 2.50f);
            LH_ZoneHint resolvedZone = ResolveEffectiveZone(in packet);
            HapticZoneMask limbMask = ToLimbGroupMask(resolvedZone);

            HVBAPCalculator.CalculateGains(pos, spread, topology, destinationGains);

            bool deviceCoversResolvedZone = (deviceCoverage.AllZones & limbMask) != 0;
            bool isNonTorso = resolvedZone != LH_ZoneHint.Torso;

            if (isNonTorso)
            {
                if (decision.SuppressSyntheticFallback)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (topology[i].Zone == LH_ZoneHint.Torso)
                            destinationGains[i] = 0f;
                    }
                }
                else if (!deviceCoversResolvedZone && deviceCoverage.HasTorso)
                {
                    Vector3 fallbackPos = ResolveSyntheticTorsoFallbackPosition(resolvedZone, pos);
                    float fallbackSpread = MathF.Max(spread, 0.45f);
                    float fallbackScale = decision.UseGentleArmSpill ? 0.35f : 0.60f;

                    float[] fallbackGains = new float[count];
                    HVBAPCalculator.CalculateGains(fallbackPos, fallbackSpread, topology, fallbackGains);
                    for (int i = 0; i < count; i++)
                    {
                        if (topology[i].Zone == LH_ZoneHint.Torso)
                        {
                            destinationGains[i] = MathF.Max(destinationGains[i], fallbackGains[i] * fallbackScale);
                        }
                    }
                }
            }

            bool isLeftArmOrHand = resolvedZone is LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft ||
                                   (packet.bus_id == LH_BusID.WeaponRecoil && packet.entry_pos_x < -0.15f);
            bool isRightArmOrHand = resolvedZone is LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight ||
                                    (packet.bus_id == LH_BusID.WeaponRecoil && packet.entry_pos_x >= -0.15f);
            bool suppressEms = (packet.flags & LH_Flags.SuppressEms) != 0;
            bool triggersEms = !suppressEms && (hasExplicitEmsOverride || ShouldTriggerHybridEms(in packet));

            for (int i = 0; i < count; i++)
            {
                var act = topology[i];
                if (act.IsEms)
                {
                    if (!decision.AllowEmsOnDevice)
                    {
                        destinationGains[i] = 0f;
                    }
                    else if (triggersEms)
                    {
                        if (act.Zone == LH_ZoneHint.ArmLeft && (isLeftArmOrHand || (resolvedZone == LH_ZoneHint.Torso && packet.entry_pos_x <= 0.15f)))
                        {
                            destinationGains[i] = MathF.Max(destinationGains[i], 0.90f);
                        }
                        else if (act.Zone == LH_ZoneHint.ArmRight && (isRightArmOrHand || (resolvedZone == LH_ZoneHint.Torso && packet.entry_pos_x >= -0.15f)))
                        {
                            destinationGains[i] = MathF.Max(destinationGains[i], 0.90f);
                        }
                    }
                }
                else
                {
                    destinationGains[i] *= decision.VibroScale;
                }
            }
        }

        private static Vector3 ResolveSyntheticTorsoFallbackPosition(LH_ZoneHint zone, Vector3 sourcePos) => zone switch
        {
            LH_ZoneHint.Head => new Vector3(
                Math.Clamp(sourcePos.X * 0.5f, -0.75f, 0.75f),
                0.80f,
                sourcePos.Z >= 0f ? 1.0f : -1.0f),
            LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft => new Vector3(-0.75f, 0.55f, 1.0f),
            LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight => new Vector3(0.75f, 0.55f, 1.0f),
            LH_ZoneHint.Feet => new Vector3(
                Math.Clamp(sourcePos.X, -0.75f, 0.75f),
                -0.80f,
                sourcePos.Z >= 0f ? 1.0f : -1.0f),
            _ => sourcePos
        };

        public static string FormatRoutingSummary(
            in PreviewRoutingContext context,
            in MultiDeviceRoutingPolicy policy)
        {
            if (context.DeviceCount == 0)
                return "No devices selected";

            var sb = new StringBuilder(128);

            bool torsoVibro = (context.VibroZones & HapticZoneMask.Torso) != 0;
            bool torsoEms = (context.EmsZones & HapticZoneMask.Torso) != 0;
            if (torsoVibro && torsoEms)
            {
                sb.Append("Torso: Vibro+EMS (");
                sb.Append(FormatHybridModeLabel(in policy));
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
                    sb.Append($" + {FormatHybridModeLabel(in policy)}");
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

            return sb.Length > 0 ? sb.ToString() : $"{context.DeviceCount} device(s) selected";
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
}
