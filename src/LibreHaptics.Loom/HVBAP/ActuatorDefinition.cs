// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.HVBAP
{
    /// <summary>
    /// Definition of a single physical or virtual actuator in TCS space.
    /// </summary>
    public sealed class ActuatorDefinition
    {
        public int Index { get; set; }
        public string HardwareId { get; set; } = string.Empty; // e.g. "bhaptics_x40", "owo_skin"
        public string Name { get; set; } = string.Empty;
        public Vector3 PositionTcs { get; set; }
        public Vector3 NormalTcs { get; set; } = Vector3.UnitZ;
        public LH_ZoneHint Zone { get; set; } = LH_ZoneHint.Torso;
        public bool IsFront { get; set; } = true;

        /// <summary>
        /// Electrical muscle stimulation (EMS) channel rather than a vibration motor.
        /// The viewport renders it with a distinct marker (square/diamond, different hue).
        /// </summary>
        public bool IsEms { get; set; } = false;

        public ActuatorDefinition() { }

        public ActuatorDefinition(int index, string hwId, string name, Vector3 pos, LH_ZoneHint zone = LH_ZoneHint.Torso, bool isFront = true, bool isEms = false)
        {
            Index = index;
            HardwareId = hwId;
            Name = name;
            PositionTcs = pos;
            Zone = zone;
            IsFront = isFront;
            IsEms = isEms;
            NormalTcs = isFront ? Vector3.UnitZ : -Vector3.UnitZ;
        }
    }

    public readonly struct ActuatorGain
    {
        public readonly int ActuatorIndex;
        public readonly float Gain; // 0.0 .. 1.0+
        public readonly float DistanceM;

        public ActuatorGain(int index, float gain, float dist)
        {
            ActuatorIndex = index;
            Gain = gain;
            DistanceM = dist;
        }
    }
}
