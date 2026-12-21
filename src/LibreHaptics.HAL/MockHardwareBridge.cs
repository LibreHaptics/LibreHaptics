// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;
using System.Diagnostics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

/// <summary>
/// Zapisana ramka wyjściowa przechwycona przez <see cref="MockHardwareBridge"/>.
/// </summary>
public sealed record RecordedHardwareFrame(
    long TimestampTicks,
    float[] Gains,
    EmsFrameParameters? Ems,
    bool IsEmergencyStop);

/// <summary>
/// Symulator mostka sprzętowego w pamięci do testów jednostkowych, E2E i diagnostyki UI.
/// </summary>
public sealed class MockHardwareBridge : IHardwareBridge
{
    private readonly IReadOnlyList<ActuatorDefinition> _topology;
    private readonly ConcurrentQueue<RecordedHardwareFrame> _frames = new();
    private readonly SupportedModalities _modalities;
    private readonly ActuatorLatencyProfile _latencyProfile;

    public string BridgeId { get; }
    public string DeviceName { get; }
    public SupportedModalities Modalities => _modalities;
    public bool IsConnected { get; private set; }
    public byte BatteryLevelPct { get; set; } = 95;

    public int EmergencyStopCount { get; private set; }
    public RecordedHardwareFrame? LastFrame { get; private set; }
    public IReadOnlyCollection<RecordedHardwareFrame> RecordedFrames => _frames;

    public MockHardwareBridge(
        IReadOnlyList<ActuatorDefinition>? topology = null,
        SupportedModalities modalities = SupportedModalities.Vibration | SupportedModalities.EMS,
        string bridgeId = "lh.bridge.mock",
        string deviceName = "Mock Haptic Hardware",
        ActuatorLatencyProfile? latencyProfile = null)
    {
        _topology = topology ?? DeviceTopologies.CreateBhapticsX40();
        _modalities = modalities;
        BridgeId = bridgeId;
        DeviceName = deviceName;
        _latencyProfile = latencyProfile ?? ActuatorLatencyProfile.Erm;
    }

    public ActuatorLatencyProfile GetLatencyProfile() => _latencyProfile;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;
    public BridgeZoneCoverage? LiveZoneCoverageOverride { get; set; }
    public BridgeZoneCoverage? GetLiveZoneCoverage() => LiveZoneCoverageOverride;

    public bool Initialize()
    {
        IsConnected = true;
        return true;
    }

    public void Shutdown()
    {
        IsConnected = false;
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
    {
        if (!IsConnected) return;

        var copy = new float[_topology.Count];
        int len = Math.Min(copy.Length, actuatorGains.Length);
        actuatorGains[..len].CopyTo(copy);

        var recorded = new RecordedHardwareFrame(Stopwatch.GetTimestamp(), copy, ems, false);
        LastFrame = recorded;
        _frames.Enqueue(recorded);
    }

    public void EmergencyStop()
    {
        EmergencyStopCount++;
        var zeros = new float[_topology.Count];
        var recorded = new RecordedHardwareFrame(Stopwatch.GetTimestamp(), zeros, EmsFrameParameters.Disabled, true);
        LastFrame = recorded;
        _frames.Enqueue(recorded);
    }

    public void ClearHistory()
    {
        while (_frames.TryDequeue(out _)) { }
        LastFrame = null;
        EmergencyStopCount = 0;
    }

    public void Dispose()
    {
        Shutdown();
    }
}
