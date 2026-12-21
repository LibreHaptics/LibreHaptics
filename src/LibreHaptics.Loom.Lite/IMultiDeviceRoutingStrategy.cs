// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Snapshot of connected multi-device zone coverage and safety state computed once per DSP tick.
/// </summary>
public readonly record struct MultiDeviceRoutingContext(
    HapticZoneMask VibroZones,
    HapticZoneMask EmsZones,
    HapticZoneMask DedicatedVibroZones,
    HapticZoneMask DedicatedEmsZones,
    HapticZoneMask HybridOverlapZones,
    bool IsAntiTetanusFallbackActive,
    int ConnectedBridgeCount)
{
    public HapticZoneMask DedicatedZones => DedicatedVibroZones | DedicatedEmsZones;
    public bool HasGlobalVibro => VibroZones != HapticZoneMask.None;
    public bool HasGlobalEms => EmsZones != HapticZoneMask.None;
    public bool HasGlobalHybrid => HasGlobalVibro && HasGlobalEms;

    public bool HasEmsForZone(LH_ZoneHint zone)
        => (EmsZones & MultiDeviceRouter.ToLimbGroupMask(zone)) != 0;

    public bool HasVibroForZone(LH_ZoneHint zone)
        => (VibroZones & MultiDeviceRouter.ToLimbGroupMask(zone)) != 0;

    public bool IsZoneCoveredByDedicatedAccessory(LH_ZoneHint zone)
        => (DedicatedZones & MultiDeviceRouter.ToLimbGroupMask(zone)) != 0;

    public bool IsZoneInHybridOverlap(LH_ZoneHint zone)
        => (HybridOverlapZones & MultiDeviceRouter.ToLimbGroupMask(zone)) != 0;
}

/// <summary>
/// Per-(voice, bridge) routing decision produced by an <see cref="IMultiDeviceRoutingStrategy"/>.
/// </summary>
public readonly record struct VoiceBridgeRoutingDecision(
    float VibroScale,
    bool AllowEmsOnBridge,
    bool SuppressSyntheticFallback,
    bool EffectiveHybridContext,
    bool UseGentleArmSpill);

/// <summary>
/// Extensible strategy contract for multi-device zone offloading and Vibro+EMS modality coordination.
/// Custom strategies can be registered in <see cref="MultiDeviceRoutingStrategyRegistry"/> and selected
/// via <see cref="MultiDeviceRoutingPolicy.StrategyId"/> without modifying <see cref="LoomLiteEngine"/>.
/// </summary>
public interface IMultiDeviceRoutingStrategy
{
    /// <summary>Stable identifier used for configuration persistence and registry lookup.</summary>
    string StrategyId { get; }

    /// <summary>Short human-readable name shown in diagnostics and future UI selectors.</summary>
    string DisplayName { get; }

    /// <summary>Brief description of how this strategy distributes events across connected hardware.</summary>
    string Description { get; }

    /// <summary>Resolves how a single active voice renders on the given bridge for the current tick.</summary>
    VoiceBridgeRoutingDecision ResolveVoiceRouting(
        in LH_EventPacket packet,
        bool hasExplicitEmsOverride,
        in BridgeZoneCoverage bridgeCoverage,
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy);

    /// <summary>
    /// Computes a deterministic cache invalidation key for the current bridge, routing context, and policy.
    /// Must avoid heap allocations because it runs on every DSP tick.
    /// </summary>
    ulong ComputeBridgeRoutingCacheKey(
        in BridgeZoneCoverage bridgeCoverage,
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy);

    /// <summary>Formats a concise single-line summary of the active routing state for UI display.</summary>
    string FormatRoutingSummary(
        in MultiDeviceRoutingContext context,
        in MultiDeviceRoutingPolicy policy);
}
