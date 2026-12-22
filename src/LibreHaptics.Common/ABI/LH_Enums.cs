// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;

namespace LibreHaptics.Common.ABI
{
    /// <summary>
    /// Haptic mixer bus identifier (Loom Mixer Bus).
    /// </summary>
    public enum LH_BusID : byte
    {
        /// <summary>
        /// Direct damage, hits, and gunshot wounds. Highest priority; ducks other buses.
        /// </summary>
        CriticalImpact = 0,

        /// <summary>
        /// Weapon recoil, reloads, and bow draw. Additively mixed with a saturation limiter.
        /// </summary>
        WeaponRecoil = 1,

        /// <summary>
        /// Shockwaves, ground tremors, wind, rain, and water. Subject to ducking.
        /// </summary>
        Environment = 2,

        /// <summary>
        /// Heartbeat, panting, choking, and hypothermia. Low-priority background loop.
        /// </summary>
        PlayerVitals = 3,

        /// <summary>
        /// UI confirmations, inventory, hand haptics, and Creator preview playback.
        /// </summary>
        UiFeedback = 4
    }

    /// <summary>
    /// Payload type carried in an LH event packet.
    /// </summary>
    public enum LH_PayloadType : byte
    {
        /// <summary>
        /// Track A: Parametric wave synthesis (ADSR, Glide, Sharpness, WaveShape).
        /// </summary>
        Parametric = 0,

        /// <summary>
        /// Track B: Direct PCM stream (Direct VCM).
        /// </summary>
        PcmStream = 1,

        /// <summary>
        /// Discrete legacy pattern trigger.
        /// </summary>
        Legacy = 2,

        /// <summary>
        /// Control frame (64 B): switches active game (SetActiveGame) or stops by hash (StopByHash).
        /// </summary>
        Control = 3
    }

    /// <summary>
    /// Operation code inside a control frame (<see cref="LH_PayloadType.Control"/>, byte 0x24).
    /// </summary>
    public enum LH_ControlOp : byte
    {
        None = 0,
        SetActiveGame = 1,
        StopByHash = 2
    }

    /// <summary>
    /// Anatomical body zone hint in TCS coordinates.
    /// </summary>
    public enum LH_ZoneHint : byte
    {
        /// <summary>
        /// Standard chest and back torso zone (X, Y, Z in [-1.0 .. 1.0]).
        /// </summary>
        Torso = 0,

        /// <summary>
        /// Head strap / VR headset (Y &gt; 1.0, e.g. Y = 1.4).
        /// </summary>
        Head = 1,

        /// <summary>
        /// Left arm / forearm (X &lt; -1.0).
        /// </summary>
        ArmLeft = 2,

        /// <summary>
        /// Right arm / forearm (X &gt; 1.0).
        /// </summary>
        ArmRight = 3,

        /// <summary>
        /// Left hand / controller (|X| &gt;= 1.8).
        /// </summary>
        HandLeft = 4,

        /// <summary>
        /// Right hand / controller / gunstock (|X| &gt;= 1.8).
        /// </summary>
        HandRight = 5,

        /// <summary>
        /// Feet / haptic floor (Y &lt; -1.0).
        /// </summary>
        Feet = 6
    }

    /// <summary>
    /// Bitmask modifier flags for an LH event packet.
    /// </summary>
    [Flags]
    public enum LH_Flags : ushort
    {
        None = 0,

        /// <summary>
        /// Forces anti-phase braking (180 degrees) at the end of a pulse for VCM/LRA coils.
        /// </summary>
        ActiveBraking = 1 << 0,

        /// <summary>
        /// Bypasses ducking and compression (critical event / UI preview).
        /// </summary>
        BypassLimiter = 1 << 1,

        /// <summary>
        /// Projectile penetration flag (enables reading exit_dir vector and penetration depth).
        /// </summary>
        Penetration = 1 << 2,

        /// <summary>
        /// Forces impact redirection to the head module (Headshot).
        /// </summary>
        Headshot = 1 << 3,

        /// <summary>
        /// Explicit opt-in/preference for EMS on hybrid/EMS hardware (ABI v1.1, 0x0010).
        /// </summary>
        PreferEms = 1 << 4,

        /// <summary>
        /// Explicit EMS suppression - vibration/kinetics only (ABI v1.1, 0x0020).
        /// </summary>
        SuppressEms = 1 << 5,

        /// <summary>
        /// Replaces an active voice with the same effect_hash instead of layering another copy additively (0x0040).
        /// </summary>
        ReplaceByHash = 1 << 6,

        /// <summary>
        /// Immediately stops active and pending voices matching the given effect_hash (0x0080).
        /// </summary>
        StopByHash = 1 << 7,

        /// <summary>
        /// Marks a sustained effect frame (enables the 100 ms watchdog for Parametric packets, 0x0100).
        /// </summary>
        Sustained = 1 << 8,

        /// <summary>
        /// Explicit torso vibration suppression on hybrid Vibro+EMS hardware - EMS only (0x0200).
        /// </summary>
        SuppressVibro = 1 << 9
    }

    /// <summary>
    /// Base waveform shape for haptic synthesis.
    /// </summary>
    public enum LH_WaveShape : byte
    {
        /// <summary>
        /// Pure sine wave (0).
        /// </summary>
        Sine = 0,

        /// <summary>
        /// Rough triangle wave (1).
        /// </summary>
        Triangle = 1,

        /// <summary>
        /// Hard square pulse (2).
        /// </summary>
        Square = 2,

        /// <summary>
        /// Broadband explosion noise (3).
        /// </summary>
        Noise = 3,

        /// <summary>
        /// Single spike impulse (4).
        /// </summary>
        Impulse = 4
    }
}
