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
    public class RegressionPolishTests
    {
        [Fact]
        public void LH_EventPacket_ClearHapticUnion_ZeroesAndEqualsStable()
        {
            var a = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), energy: 1f, flags: LH_Flags.ActiveBraking);
            var b = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), energy: 1f, flags: LH_Flags.ActiveBraking);
            Assert.Equal(a, b);
            Assert.Equal(a.GetHashCode(), b.GetHashCode());

            b.ClearHapticUnion();
            Assert.Equal(0f, b.energy);
            Assert.Equal(LH_WaveShape.Sine, b.wave_shape);
            Assert.Equal((ushort)0, b.reserved_flags);
            Assert.NotEqual(a, b);

            // Repeated CreateKinetic does not leak ballistic union fields
            var p = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), energy: 1f);
            Assert.Equal(1f, p.energy);
            Assert.Equal(1f, p.exit_dir_x); // Path A alias
        }

        [Fact]
        public void TcsZoneHint_HandThreshold_Is1Point8_Not1Point6()
        {
            Assert.Equal(LH_ZoneHint.ArmRight, new TcsVector3(1.65f, 0f, 0f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.HandRight, new TcsVector3(1.8f, 0f, 0f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.ArmLeft, new TcsVector3(-1.65f, 0f, 0f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.HandLeft, new TcsVector3(-1.8f, 0f, 0f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.Head, new TcsVector3(0f, 1.2f, 0f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.Feet, new TcsVector3(0f, -1.5f, 0f).DetermineZoneHint());
        }
    }
}
