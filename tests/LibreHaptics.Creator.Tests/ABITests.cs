// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;
using System.Runtime.InteropServices;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using Xunit;

namespace LibreHaptics.Tests
{
    public class ABITests
    {
        [Fact]
        public void LH_EventPacket_MustBeExactly64Bytes()
        {
            int size = Marshal.SizeOf<LH_EventPacket>();
            Assert.Equal(64, size);
        }

        [Fact]
        public void LH_EventPacket_FieldOffsets_MustMatchCAbiSpecification()
        {
            Assert.Equal(0, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.target_display_time_ns)).ToInt32());
            Assert.Equal(8, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.sequence_id)).ToInt32());
            Assert.Equal(12, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.bus_id)).ToInt32());
            Assert.Equal(13, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.payload_type)).ToInt32());
            Assert.Equal(14, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.zone_hint)).ToInt32());
            Assert.Equal(15, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.reserved_byte)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.flags)).ToInt32());
            Assert.Equal(18, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.reserved_flags)).ToInt32());
            Assert.Equal(20, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.entry_pos_x)).ToInt32());
            Assert.Equal(24, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.entry_pos_y)).ToInt32());
            Assert.Equal(28, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.entry_pos_z)).ToInt32());
            Assert.Equal(32, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.spread_radius)).ToInt32());

            // Path A union (Synth):
            Assert.Equal(36, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.energy)).ToInt32());
            Assert.Equal(40, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.attack_sharpness)).ToInt32());
            Assert.Equal(44, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.base_freq_hz)).ToInt32());
            Assert.Equal(48, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.freq_glide_hz)).ToInt32());
            Assert.Equal(52, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.decay_ms)).ToInt32());
            Assert.Equal(56, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.wave_shape)).ToInt32());
            Assert.Equal(60, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.effect_hash)).ToInt32());

            // Ballistic path union:
            Assert.Equal(36, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.exit_dir_x)).ToInt32());
            Assert.Equal(40, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.exit_dir_y)).ToInt32());
            Assert.Equal(44, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.exit_dir_z)).ToInt32());
            Assert.Equal(48, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.penetration_depth)).ToInt32());
            Assert.Equal(52, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.exit_energy)).ToInt32());

            // C.3 union (Path B: pcm_stream):
            Assert.Equal(36, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.pcm_offset)).ToInt32());
            Assert.Equal(40, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.sample_count)).ToInt32());
            Assert.Equal(44, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.sample_rate)).ToInt32());
            Assert.Equal(46, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.bit_depth)).ToInt32());
            Assert.Equal(47, Marshal.OffsetOf<LH_EventPacket>(nameof(LH_EventPacket.channels)).ToInt32());
        }

        [Fact]
        public void LH_IpcStructs_SizeAndOffsets_MatchAbiV11()
        {
            Assert.Equal(256, Marshal.SizeOf<LH_IPCHeader>());
            Assert.Equal(256, Marshal.SizeOf<LH_DeviceTelemetry>());

            Assert.Equal(0, Marshal.OffsetOf<LH_IPCHeader>(nameof(LH_IPCHeader.protocol_version)).ToInt32());
            Assert.Equal(4, Marshal.OffsetOf<LH_IPCHeader>(nameof(LH_IPCHeader.magic_signature)).ToInt32());
            Assert.Equal(8, Marshal.OffsetOf<LH_IPCHeader>(nameof(LH_IPCHeader.ring_head)).ToInt32());
            Assert.Equal(12, Marshal.OffsetOf<LH_IPCHeader>(nameof(LH_IPCHeader.ring_tail)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<LH_IPCHeader>(nameof(LH_IPCHeader.ring_capacity)).ToInt32());
            Assert.Equal(20, Marshal.OffsetOf<LH_IPCHeader>(nameof(LH_IPCHeader.dropped_packets)).ToInt32());
            Assert.Equal(24, Marshal.OffsetOf<LH_IPCHeader>(nameof(LH_IPCHeader.pcm_write_head)).ToInt32());

            Assert.Equal(0, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.compositor_version)).ToInt32());
            Assert.Equal(4, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.active_hardware_mask)).ToInt32());
            Assert.Equal(8, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.mixer_saturation_pct)).ToInt32());
            Assert.Equal(9, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.thermal_throttle_pct)).ToInt32());
            Assert.Equal(10, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.battery_charge_pct)).ToInt32());
            Assert.Equal(11, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.active_actuator_count)).ToInt32());
            Assert.Equal(12, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.measured_ipc_latency_us)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<LH_DeviceTelemetry>(nameof(LH_DeviceTelemetry.estimated_output_latency_ms)).ToInt32());
        }

        [Fact]
        public void LH_Flags_EmsControlBits_AndClearHapticUnion_MatchAbiV11()
        {
            Assert.Equal((ushort)0x0010, (ushort)LH_Flags.PreferEms);
            Assert.Equal((ushort)0x0020, (ushort)LH_Flags.SuppressEms);
            Assert.Equal((ushort)0x0040, (ushort)LH_Flags.ReplaceByHash);
            Assert.Equal((ushort)0x0080, (ushort)LH_Flags.StopByHash);
            Assert.Equal((ushort)0x0100, (ushort)LH_Flags.Sustained);
            Assert.Equal((ushort)0x0200, (ushort)LH_Flags.SuppressVibro);
            Assert.Equal((byte)3, (byte)LH_PayloadType.Control);
            Assert.Equal(1u, (uint)LH_ControlOp.SetActiveGame);
            Assert.Equal(2u, (uint)LH_ControlOp.StopByHash);

            var packet = new LH_EventPacket
            {
                payload_type = LH_PayloadType.PcmStream,
                pcm_offset = 1024,
                sample_count = 512,
                sample_rate = 4000,
                bit_depth = 16,
                channels = 2,
                effect_hash = 0xDEADBEEFu,
                reserved_flags = 0xFFFF
            };

            packet.ClearHapticUnion();

            Assert.Equal(0u, packet.pcm_offset);
            Assert.Equal(0u, packet.sample_count);
            Assert.Equal((ushort)0, packet.sample_rate);
            Assert.Equal((byte)0, packet.bit_depth);
            Assert.Equal((byte)0, packet.channels);
            Assert.Equal(0u, packet.effect_hash);
            Assert.Equal((ushort)0, packet.reserved_flags);

            // CreateKinetic does not clamp radii in [0.01 .. 2.50]
            var wide = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), 0.7f, spreadRadius: 2.15f);
            Assert.Equal(2.15f, wide.spread_radius, 3);
        }

        [Fact]
        public void CreateKineticFactory_ProducesValidPacket()
        {
            var packet = LH_EventPacket.CreateKinetic(
                new Vector3(-0.3f, 0.4f, 0.9f),
                energy: 0.85f,
                sharpness: 0.95f,
                baseFreqHz: 180f,
                decayMs: 45f,
                spreadRadius: 0.08f,
                bus: LH_BusID.CriticalImpact,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.ActiveBraking);

            Assert.Equal(LH_BusID.CriticalImpact, packet.bus_id);
            Assert.Equal(LH_PayloadType.Parametric, packet.payload_type);
            Assert.Equal(LH_ZoneHint.Torso, packet.zone_hint);
            Assert.Equal(LH_Flags.ActiveBraking, packet.flags);
            Assert.Equal(-0.3f, packet.entry_pos_x);
            Assert.Equal(0.4f, packet.entry_pos_y);
            Assert.Equal(0.9f, packet.entry_pos_z);
            Assert.Equal(0.85f, packet.energy);
            Assert.Equal(0.95f, packet.attack_sharpness);
            Assert.Equal(180f, packet.base_freq_hz);
            Assert.Equal(45f, packet.decay_ms);
        }

        [Fact]
        public void TcsCoordinates_CalculateTCS_WorldToPlayerMapping()
        {
            // Player at (0, 0, 0) facing +Z
            var playerPos = new Vector3(0f, 1.0f, 0f);
            var playerRot = Quaternion.Identity; // no rotation
            var hitWorld = new Vector3(0.125f, 1.15f, 0.15f);

            TcsCoordinateSystem.CalculateTCS(
                hitWorld, playerPos, playerRot, 0.60f,
                out float x, out float y, out float z, out LH_ZoneHint zone);

            // 0.125 / 0.25 = 0.5
            Assert.Equal(0.5f, x, 2);
            // (1.15 - 1.0) / 0.3 = 0.5
            Assert.Equal(0.5f, y, 2);
            // 0.15 / 0.15 = 1.0
            Assert.Equal(1.0f, z, 2);
            Assert.Equal(LH_ZoneHint.Torso, zone);
        }

        [Fact]
        public void LH_EffectHash_CanonicalFnv1a32_MatchesCrossRepoVectorsAndCaseInsensitivity()
        {
            Assert.Equal(0xE7060113u, LH_EffectHash.ComputeFnv1a32("Flashlight"));
            Assert.Equal("0xE7060113", LH_EffectHash.ComputeHex("Flashlight"));
            Assert.Equal(0x850757E7u, LH_EffectHash.ComputeFnv1a32("Shotgun2x"));
            Assert.Equal("0x850757E7", LH_EffectHash.ComputeHex("Shotgun2x"));

            Assert.Equal(
                LH_EffectHash.ComputeFnv1a32("Flashlight"),
                LH_EffectHash.ComputeFnv1a32("FLASHLIGHT"));
            Assert.Equal(
                LH_EffectHash.ComputeFnv1a32("Flashlight"),
                LH_EffectHash.ComputeFnv1a32("flashlight"));
            Assert.NotEqual(
                LH_EffectHash.ComputeFnv1a32("Flashlight"),
                LH_EffectHash.ComputeFnv1a32(" Flashlight "));

            Assert.Equal(0u, LH_EffectHash.ComputeFnv1a32(string.Empty));
            Assert.Equal(0u, LH_EffectHash.ComputeFnv1a32(null));
            Assert.Equal("0x00000000", LH_EffectHash.ComputeHex(null));
        }

        [Fact]
        public void LH_EventPacket_CreateStopByHash_SupportsParametricAndControlVariants()
        {
            uint hash = LH_EffectHash.ComputeFnv1a32("Shotgun2x");

            var paramStop = LH_EventPacket.CreateStopByHash(hash, asControlPacket: false);
            Assert.Equal(LH_PayloadType.Parametric, paramStop.payload_type);
            Assert.True(paramStop.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(hash, paramStop.effect_hash);

            var ctrlStop = LH_EventPacket.CreateStopByHash(hash, asControlPacket: true);
            Assert.Equal(LH_PayloadType.Control, ctrlStop.payload_type);
            Assert.Equal((uint)LH_ControlOp.StopByHash, ctrlStop.pcm_offset);
            Assert.Equal(hash, ctrlStop.effect_hash);
        }

        [Fact]
        public void LH_EventPacket_CreateSetActiveGameControlBytes_Encodes64ByteControlFrameAndTruncates()
        {
            byte[] bytes = LH_EventPacket.CreateSetActiveGameControlBytes("beatsaber");
            Assert.Equal(LH_EventPacket.PacketSizeBytes, bytes.Length);
            Assert.Equal((byte)LH_PayloadType.Control, bytes[13]);
            Assert.Equal((byte)LH_ControlOp.SetActiveGame, bytes[36]);

            byte[] expectedName = System.Text.Encoding.UTF8.GetBytes("beatsaber");
            Assert.Equal(expectedName, bytes[40..(40 + expectedName.Length)]);
            for (int i = 40 + expectedName.Length; i < 64; i++)
            {
                Assert.Equal(0, bytes[i]);
            }

            string longName = "very_long_game_identifier_exceeding_24_bytes";
            byte[] truncated = LH_EventPacket.CreateSetActiveGameControlBytes(longName);
            Assert.Equal(LH_EventPacket.PacketSizeBytes, truncated.Length);
            Assert.Equal((byte)LH_PayloadType.Control, truncated[13]);
            Assert.Equal((byte)LH_ControlOp.SetActiveGame, truncated[36]);
            Assert.Equal(longName[..24], System.Text.Encoding.UTF8.GetString(truncated, 40, 24));
        }

        [Fact]
        public void LH_EventPacket_CreatePenetration_And_TelemetryPopulateFromPacket_Work()
        {
            var pkt = LH_EventPacket.CreatePenetration(
                entryPosition: new Vector3(0.1f, 0.2f, 1.0f),
                exitDirection: new Vector3(0f, 0f, -2.0f),
                penetrationDepth: 0.85f,
                exitEnergy: 0.65f,
                spreadRadius: 0.22f);

            Assert.True(pkt.flags.HasFlag(LH_Flags.Penetration));
            Assert.Equal(LH_PayloadType.Parametric, pkt.payload_type);
            Assert.Equal(-1.0f, pkt.exit_dir_z, 3);
            Assert.Equal(0.85f, pkt.penetration_depth, 3);
            Assert.Equal(0.65f, pkt.exit_energy, 3);

            var kinetic = LH_EventPacket.CreateKinetic(
                new Vector3(0.25f, -0.15f, 1.0f),
                energy: 1.2f,
                sharpness: 0.9f,
                baseFreqHz: 210f,
                decayMs: 75f,
                spreadRadius: 0.30f);

            var ctx = new LibreHaptics.Core.LHFX.Compiler.TelemetryContext();
            ctx.PopulateFromPacket(in kinetic);

            Assert.Equal(1.2f, ctx.GetVariable("energy"), 3);
            Assert.Equal(0.9f, ctx.GetVariable("sharpness"), 3);
            Assert.Equal(210f, ctx.GetVariable("base_freq_hz"), 3);
            Assert.Equal(75f, ctx.GetVariable("decay_ms"), 3);
            Assert.Equal(0.30f, ctx.GetVariable("spread"), 3);
            Assert.Equal(0.25f, ctx.GetVariable("pos_x"), 3);
            Assert.Equal(-0.15f, ctx.GetVariable("pos_y"), 3);
            Assert.Equal(1.0f, ctx.GetVariable("pos_z"), 3);
        }
    }
}
