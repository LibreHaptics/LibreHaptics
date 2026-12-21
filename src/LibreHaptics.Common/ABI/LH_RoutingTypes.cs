// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;

namespace LibreHaptics.Common.ABI;

/// <summary>
/// Bitmask representing anatomical body zones covered by a haptic bridge or routing context.
/// </summary>
[Flags]
public enum HapticZoneMask : byte
{
    None = 0,
    Torso = 1 << 0,
    Head = 1 << 1,
    ArmLeft = 1 << 2,
    ArmRight = 1 << 3,
    HandLeft = 1 << 4,
    HandRight = 1 << 5,
    Feet = 1 << 6,
    All = Torso | Head | ArmLeft | ArmRight | HandLeft | HandRight | Feet
}

/// <summary>
/// Controls how torso vests handle non-torso events when dedicated accessories are connected.
/// </summary>
public enum ZoneFallbackMode : byte
{
    /// <summary>Dedicated accessories own their zones; torso vest falls back only for uncovered zones.</summary>
    SmartOffload = 0,

    /// <summary>Legacy behavior: torso vest always mirrors fallback for non-torso zones.</summary>
    AlwaysMirror = 1,

    /// <summary>Strict anatomical isolation: no synthetic cross-zone fallback onto torso.</summary>
    StrictZones = 2
}

/// <summary>
/// Controls how Vibration and EMS modalities coordinate on shared or overlapping anatomical zones.
/// </summary>
public enum HybridModalityMode : byte
{
    /// <summary>Tactile crossover: ambient/soft plays Vibro only; sharp/PreferEms plays EMS 100% plus ducked Vibro.</summary>
    SmartCrossover = 0,

    /// <summary>Zero overlap on shared Vibro+EMS zones: each voice plays on either EMS or Vibro.</summary>
    ExclusiveSplit = 1,

    /// <summary>Ambient/SuppressEms stays Vibro-only; sharp/PreferEms plays both Vibro and EMS at 100%.</summary>
    LayeredBoost = 2,

    /// <summary>Legacy independent mode: every bridge renders all voices independently.</summary>
    MirrorAll = 3
}

/// <summary>
/// Live per-modality zone coverage reported by a connected hardware bridge.
/// </summary>
public readonly record struct BridgeZoneCoverage(
    HapticZoneMask VibroZones,
    HapticZoneMask EmsZones,
    bool IsDedicatedAccessory)
{
    public static BridgeZoneCoverage Empty => new(HapticZoneMask.None, HapticZoneMask.None, false);

    public HapticZoneMask AllZones => VibroZones | EmsZones;
    public bool HasVibro => VibroZones != HapticZoneMask.None;
    public bool HasEms => EmsZones != HapticZoneMask.None;
    public bool IsHybrid => HasVibro && HasEms;
    public bool HasTorso => (AllZones & HapticZoneMask.Torso) != 0;
}

/// <summary>
/// Policy governing multi-device zone offloading, Vibro+EMS tactile crossover, Anti-Tetanus fallback,
/// and pluggable routing strategy selection.
/// </summary>
public readonly record struct MultiDeviceRoutingPolicy(
    ZoneFallbackMode ZoneFallback = ZoneFallbackMode.SmartOffload,
    HybridModalityMode HybridModality = HybridModalityMode.SmartCrossover,
    float VibroDuckingUnderEms = 0.40f,
    bool AntiTetanusVibroFallback = true,
    string StrategyId = MultiDeviceRoutingPolicy.DefaultStrategyId)
{
    public const string DefaultStrategyId = "default";

    public MultiDeviceRoutingPolicy()
        : this(
            ZoneFallbackMode.SmartOffload,
            HybridModalityMode.SmartCrossover,
            0.40f,
            true,
            DefaultStrategyId)
    {
    }

    public static MultiDeviceRoutingPolicy Default => new(
        ZoneFallbackMode.SmartOffload,
        HybridModalityMode.SmartCrossover,
        0.40f,
        true,
        DefaultStrategyId);

    public MultiDeviceRoutingPolicy Normalized()
    {
        float safeDucking = float.IsFinite(VibroDuckingUnderEms)
            ? Math.Clamp(VibroDuckingUnderEms, 0f, 1f)
            : 0.40f;
        string safeStrategyId = string.IsNullOrWhiteSpace(StrategyId)
            ? DefaultStrategyId
            : StrategyId.Trim();
        ZoneFallbackMode safeFallback = Enum.IsDefined(ZoneFallback)
            ? ZoneFallback
            : ZoneFallbackMode.SmartOffload;
        HybridModalityMode safeHybrid = Enum.IsDefined(HybridModality)
            ? HybridModality
            : HybridModalityMode.SmartCrossover;

        return new MultiDeviceRoutingPolicy(
            safeFallback,
            safeHybrid,
            safeDucking,
            AntiTetanusVibroFallback,
            safeStrategyId);
    }
}
