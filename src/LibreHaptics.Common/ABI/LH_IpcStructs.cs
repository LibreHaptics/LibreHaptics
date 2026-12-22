// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Runtime.InteropServices;

namespace LibreHaptics.Common.ABI
{
    /// <summary>
    /// Canonical IPC transport constants (128 KB Shared Memory + UDP 127.0.0.1:19800) compliant with ABI v1.1.
    /// </summary>
    public static class LH_IpcConstants
    {
        public const string WindowsChannelName = @"Local\LH_SharedHapticInterface_v1";
        public const string PosixChannelName = "/librehaptics_loom_v1";
        public const string PosixShmFileName = "librehaptics_loom_v1";

        public const int TotalMemorySize = 131072; // 128 KB
        public const int HeaderSize = 256;
        public const int RingOffset = 256;
        public const int DefaultRingCapacity = 1020;

        public const int PcmBufferOffset = 0x10000;
        public const int PcmBufferSize = 65280;

        public const int TelemetryOffset = 0x1FF00;
        public const int TelemetrySize = 256;

        public const string DefaultUdpHost = "127.0.0.1";
        public const int DefaultUdpPort = 19800;

        public const uint MagicSignature = 0x4D4F4F4Cu; // 'LOOM'
        public const uint ProtocolVersion = 0x00010000u; // v1.0 / v1.1
    }

    /// <summary>
    /// Control header for the 128 KB Shared Memory segment (offset 0x00000 .. 0x000FF, 256 B).
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 256, Pack = 8)]
    public struct LH_IPCHeader
    {
        [FieldOffset(0)]
        public uint protocol_version;

        [FieldOffset(4)]
        public uint magic_signature;

        [FieldOffset(8)]
        public uint ring_head;

        [FieldOffset(12)]
        public uint ring_tail;

        [FieldOffset(16)]
        public uint ring_capacity;

        [FieldOffset(20)]
        public uint dropped_packets;

        [FieldOffset(24)]
        public uint pcm_write_head;
    }

    /// <summary>
    /// Compositor feedback telemetry section in the 128 KB SHM segment (offset 0x1FF00 .. 0x1FFFF, 256 B).
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 256, Pack = 8)]
    public struct LH_DeviceTelemetry
    {
        [FieldOffset(0)]
        public uint compositor_version;

        [FieldOffset(4)]
        public uint active_hardware_mask;

        [FieldOffset(8)]
        public byte mixer_saturation_pct;

        [FieldOffset(9)]
        public byte thermal_throttle_pct;

        [FieldOffset(10)]
        public byte battery_charge_pct;

        [FieldOffset(11)]
        public byte active_actuator_count;

        [FieldOffset(12)]
        public float measured_ipc_latency_us;

        [FieldOffset(16)]
        public float estimated_output_latency_ms;
    }
}
