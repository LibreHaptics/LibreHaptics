// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace LibreHaptics.Common.ABI
{
    /// <summary>
    /// Unified LH event frame (64 B strict memory layout, L1 cache friendly).
    /// C-ABI contract between a game engine / authoring tool and the LH compositor.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 64, Pack = 8)]
    public struct LH_EventPacket : IEquatable<LH_EventPacket>
    {
        public const int PacketSizeBytes = 64;

        // [0x00] OpenXR frame time / monotonic nanosecond clock (0 = immediate)
        [FieldOffset(0)]
        public ulong target_display_time_ns;

        // [0x08] Monotonic sequence identifier
        [FieldOffset(8)]
        public uint sequence_id;

        // [0x0C] Mixer bus ID (LH_BusID)
        [FieldOffset(12)]
        public LH_BusID bus_id;

        // [0x0D] Payload type (LH_PayloadType)
        [FieldOffset(13)]
        public LH_PayloadType payload_type;

        // [0x0E] Anatomical zone hint (LH_ZoneHint)
        [FieldOffset(14)]
        public LH_ZoneHint zone_hint;

        // [0x0F] Memory alignment padding
        [FieldOffset(15)]
        public byte reserved_byte;

        // [0x10] Bitwise modifier mask (LH_Flags)
        [FieldOffset(16)]
        public LH_Flags flags;

        // [0x12] Memory alignment padding
        [FieldOffset(18)]
        public ushort reserved_flags;

        // [0x14] Impact point (x, y, z) in TCS coordinates
        [FieldOffset(20)]
        public float entry_pos_x;

        [FieldOffset(24)]
        public float entry_pos_y;

        [FieldOffset(28)]
        public float entry_pos_z;

        // [0x20] Wave spread radius on the body in meters [0.01 .. 2.50]
        [FieldOffset(32)]
        public float spread_radius;

        // =========================================================================
        // HAPTIC DATA UNION (Offsets 36..63, 28 bytes)
        // =========================================================================

        // --- C.1. Track A: Parametric waveform synthesis ---
        [FieldOffset(36)]
        public float energy;

        [FieldOffset(40)]
        public float attack_sharpness;

        [FieldOffset(44)]
        public float base_freq_hz;

        [FieldOffset(48)]
        public float freq_glide_hz;

        [FieldOffset(52)]
        public float decay_ms;

        [FieldOffset(56)]
        public LH_WaveShape wave_shape;

        [FieldOffset(57)]
        public byte reserved_internal_0;
        [FieldOffset(58)]
        public byte reserved_internal_1;
        [FieldOffset(59)]
        public byte reserved_internal_2;

        // [0x3C..0x3F] Optional FNV-1a (32-bit, lowercase ASCII) effect ID hash for .lhfx override (0 = none)
        [FieldOffset(60)]
        public uint effect_hash;

        // --- C.2. Ballistic Trajectory / Projectile penetration ---
        [FieldOffset(36)]
        public float exit_dir_x;

        [FieldOffset(40)]
        public float exit_dir_y;

        [FieldOffset(44)]
        public float exit_dir_z;

        [FieldOffset(48)]
        public float penetration_depth;

        [FieldOffset(52)]
        public float exit_energy;

        // --- C.3. Track B: Direct PCM stream (payload_type = PcmStream) ---
        [FieldOffset(36)]
        public uint pcm_offset;

        [FieldOffset(40)]
        public uint sample_count;

        [FieldOffset(44)]
        public ushort sample_rate;

        [FieldOffset(46)]
        public byte bit_depth;

        [FieldOffset(47)]
        public byte channels;

        // =========================================================================
        // HELPER PROPERTIES
        // =========================================================================

        public Vector3 EntryPosition
        {
            get => new(entry_pos_x, entry_pos_y, entry_pos_z);
            set
            {
                entry_pos_x = value.X;
                entry_pos_y = value.Y;
                entry_pos_z = value.Z;
            }
        }

        public Vector3 ExitDirection
        {
            get => new(exit_dir_x, exit_dir_y, exit_dir_z);
            set
            {
                exit_dir_x = value.X;
                exit_dir_y = value.Y;
                exit_dir_z = value.Z;
            }
        }

        /// <summary>
        /// Clears the 28-byte union (offsets 36..63) and zeroes reserved bytes.
        /// Called when switching payload types so leftover bytes from a previous payload cannot leak.
        /// </summary>
        public void ClearHapticUnion()
        {
            energy = 0f;
            attack_sharpness = 0f;
            base_freq_hz = 0f;
            freq_glide_hz = 0f;
            decay_ms = 0f;
            wave_shape = LH_WaveShape.Sine;
            reserved_internal_0 = 0;
            reserved_internal_1 = 0;
            reserved_internal_2 = 0;
            effect_hash = 0;
            reserved_flags = 0;
        }

        /// <summary>
        /// Factory method creating a standard parametric kinetic packet.
        /// </summary>
        public static LH_EventPacket CreateKinetic(
            Vector3 position,
            float energy,
            float sharpness = 0.8f,
            float baseFreqHz = 180f,
            float decayMs = 45f,
            float spreadRadius = 0.08f,
            LH_BusID bus = LH_BusID.CriticalImpact,
            LH_ZoneHint zone = LH_ZoneHint.Torso,
            LH_Flags flags = LH_Flags.ActiveBraking,
            uint effectHash = 0u)
        {
            var packet = new LH_EventPacket
            {
                target_display_time_ns = 0,
                sequence_id = 0,
                bus_id = bus,
                payload_type = LH_PayloadType.Parametric,
                zone_hint = zone,
                flags = flags,
                entry_pos_x = position.X,
                entry_pos_y = position.Y,
                entry_pos_z = position.Z,
                spread_radius = Math.Clamp(spreadRadius, 0.01f, 2.50f)
            };
            packet.ClearHapticUnion();
            packet.energy = energy;
            packet.attack_sharpness = sharpness;
            packet.base_freq_hz = baseFreqHz;
            packet.freq_glide_hz = 0f;
            packet.decay_ms = decayMs;
            packet.wave_shape = LH_WaveShape.Sine;
            packet.effect_hash = effectHash;
            return packet;
        }

        /// <summary>
        /// Creates a C.2 ballistic Penetration trajectory packet with a normalized exit direction vector,
        /// penetration depth [0..1], and exit energy [0..2], leaving union bytes 0x38..0x3F zeroed.
        /// </summary>
        public static LH_EventPacket CreatePenetration(
            Vector3 entryPosition,
            Vector3 exitDirection,
            float penetrationDepth,
            float exitEnergy,
            float spreadRadius = 0.16f,
            LH_BusID bus = LH_BusID.CriticalImpact,
            LH_ZoneHint zone = LH_ZoneHint.Torso,
            LH_Flags flags = LH_Flags.ActiveBraking)
        {
            float safeX = float.IsFinite(entryPosition.X) ? entryPosition.X : 0f;
            float safeY = float.IsFinite(entryPosition.Y) ? entryPosition.Y : 0f;
            float safeZ = float.IsFinite(entryPosition.Z) ? entryPosition.Z : 1.0f;

            Vector3 fallbackDir = new(0f, 0f, safeZ < 0f ? 1.0f : -1.0f);
            bool validDir = float.IsFinite(exitDirection.X) &&
                            float.IsFinite(exitDirection.Y) &&
                            float.IsFinite(exitDirection.Z);
            Vector3 normalizedDir = validDir && exitDirection.LengthSquared() > 1e-6f
                ? Vector3.Normalize(exitDirection)
                : fallbackDir;

            float safeSpread = float.IsFinite(spreadRadius) ? Math.Clamp(spreadRadius, 0.01f, 2.50f) : 0.16f;
            float safeDepth = float.IsFinite(penetrationDepth) ? Math.Clamp(penetrationDepth, 0f, 1f) : 0f;
            float safeExitEnergy = float.IsFinite(exitEnergy) ? Math.Clamp(exitEnergy, 0f, 2f) : 0f;

            var packet = new LH_EventPacket
            {
                target_display_time_ns = 0,
                sequence_id = 0,
                bus_id = bus,
                payload_type = LH_PayloadType.Parametric,
                zone_hint = zone,
                flags = flags | LH_Flags.Penetration,
                entry_pos_x = safeX,
                entry_pos_y = safeY,
                entry_pos_z = safeZ,
                spread_radius = safeSpread
            };
            packet.ClearHapticUnion();
            packet.exit_dir_x = normalizedDir.X;
            packet.exit_dir_y = normalizedDir.Y;
            packet.exit_dir_z = normalizedDir.Z;
            packet.penetration_depth = safeDepth;
            packet.exit_energy = safeExitEnergy;
            return packet;
        }

        /// <summary>
        /// Factory method creating a packet that stops active and queued voices matching the 32-bit <paramref name="effectHash"/> (ABI v1.1+).
        /// </summary>
        public static LH_EventPacket CreateStopByHash(uint effectHash, bool asControlPacket = false)
        {
            var packet = new LH_EventPacket();
            packet.ClearHapticUnion();
            if (asControlPacket)
            {
                packet.payload_type = LH_PayloadType.Control;
                packet.pcm_offset = (uint)LH_ControlOp.StopByHash;
            }
            else
            {
                packet.payload_type = LH_PayloadType.Parametric;
                packet.flags = LH_Flags.StopByHash;
            }
            packet.effect_hash = effectHash;
            return packet;
        }

        /// <summary>
        /// Builds a 64-byte <see cref="LH_ControlOp.SetActiveGame"/> control frame (ABI v1.1+, byte 0x0D = Control, 0x24 = 1, 0x28..0x3F = UTF-8 game ID).
        /// </summary>
        public static byte[] CreateSetActiveGameControlBytes(string gameId)
        {
            var buffer = new byte[PacketSizeBytes];
            buffer[13] = (byte)LH_PayloadType.Control;
            buffer[36] = (byte)LH_ControlOp.SetActiveGame;
            if (!string.IsNullOrWhiteSpace(gameId))
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(gameId.Trim());
                int len = Math.Min(utf8.Length, 24);
                Buffer.BlockCopy(utf8, 0, buffer, 40, len);
            }
            return buffer;
        }

        public bool Equals(LH_EventPacket other)
        {
            return target_display_time_ns == other.target_display_time_ns &&
                   sequence_id == other.sequence_id &&
                   bus_id == other.bus_id &&
                   payload_type == other.payload_type &&
                   zone_hint == other.zone_hint &&
                   reserved_byte == other.reserved_byte &&
                   flags == other.flags &&
                   reserved_flags == other.reserved_flags &&
                   entry_pos_x.Equals(other.entry_pos_x) &&
                   entry_pos_y.Equals(other.entry_pos_y) &&
                   entry_pos_z.Equals(other.entry_pos_z) &&
                   spread_radius.Equals(other.spread_radius) &&
                   energy.Equals(other.energy) &&
                   attack_sharpness.Equals(other.attack_sharpness) &&
                   base_freq_hz.Equals(other.base_freq_hz) &&
                   freq_glide_hz.Equals(other.freq_glide_hz) &&
                   decay_ms.Equals(other.decay_ms) &&
                   wave_shape == other.wave_shape &&
                   reserved_internal_0 == other.reserved_internal_0 &&
                   reserved_internal_1 == other.reserved_internal_1 &&
                   reserved_internal_2 == other.reserved_internal_2 &&
                   effect_hash == other.effect_hash;
        }

        public override bool Equals(object? obj) => obj is LH_EventPacket packet && Equals(packet);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(target_display_time_ns);
            hash.Add(sequence_id);
            hash.Add((byte)bus_id);
            hash.Add((byte)payload_type);
            hash.Add((byte)zone_hint);
            hash.Add((ushort)flags);
            hash.Add(entry_pos_x);
            hash.Add(entry_pos_y);
            hash.Add(entry_pos_z);
            hash.Add(spread_radius);
            hash.Add(energy);
            hash.Add(attack_sharpness);
            hash.Add(base_freq_hz);
            hash.Add(freq_glide_hz);
            hash.Add(decay_ms);
            hash.Add((byte)wave_shape);
            hash.Add(effect_hash);
            return hash.ToHashCode();
        }

        public static bool operator ==(LH_EventPacket left, LH_EventPacket right) => left.Equals(right);
        public static bool operator !=(LH_EventPacket left, LH_EventPacket right) => !left.Equals(right);
    }
}
