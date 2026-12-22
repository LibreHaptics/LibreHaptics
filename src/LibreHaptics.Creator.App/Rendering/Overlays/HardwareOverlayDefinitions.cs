// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Generic;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Creator.App.Rendering.Overlays
{
    /// <summary>
    /// App-layer facade for hardware overlays - delegates to the shared <see cref="HardwareTopologyPresets"/> library.
    /// </summary>
    public static class HardwareOverlayDefinitions
    {
        /// <summary>IDs of all supported overlays (ComboBox item order).</summary>
        public static readonly IReadOnlyList<string> AllOverlayIds = HardwareTopologyPresets.AllOverlayIds;

        /// <summary>Resolves an overlay ID to its actuator list (fallback: X40).</summary>
        public static List<ActuatorDefinition> CreateById(string overlayId) =>
            HardwareTopologyPresets.CreateById(overlayId);

        public static List<ActuatorDefinition> CreateBhapticsX40() =>
            HardwareTopologyPresets.CreateBhapticsX40();

        public static List<ActuatorDefinition> CreateBhapticsX16() =>
            HardwareTopologyPresets.CreateBhapticsX16();

        public static List<ActuatorDefinition> CreateOwoSkin() =>
            HardwareTopologyPresets.CreateOwoSkin();

        public static List<ActuatorDefinition> CreateBhapticsTactal() =>
            HardwareTopologyPresets.CreateBhapticsTactal();

        public static List<ActuatorDefinition> CreateBhapticsTactosyArms() =>
            HardwareTopologyPresets.CreateBhapticsTactosyArms();

        public static List<ActuatorDefinition> CreateBhapticsTactosyLeft() =>
            HardwareTopologyPresets.CreateBhapticsTactosyArm(isLeft: true);

        public static List<ActuatorDefinition> CreateBhapticsTactosyRight() =>
            HardwareTopologyPresets.CreateBhapticsTactosyArm(isLeft: false);

        public static List<ActuatorDefinition> CreateBhapticsTactosy2Left() =>
            HardwareTopologyPresets.CreateBhapticsTactosy2Arm(isLeft: true);

        public static List<ActuatorDefinition> CreateBhapticsTactosy2Right() =>
            HardwareTopologyPresets.CreateBhapticsTactosy2Arm(isLeft: false);

        public static List<ActuatorDefinition> CreateBhapticsTactosyHands() =>
            HardwareTopologyPresets.CreateBhapticsTactosyHands();

        public static List<ActuatorDefinition> CreateBhapticsTactosyFeet() =>
            HardwareTopologyPresets.CreateBhapticsTactosyFeet();

        public static List<ActuatorDefinition> CreateForceTubeStock() =>
            HardwareTopologyPresets.CreateForceTubeStock();

        public static List<ActuatorDefinition> CreateTrueGearVest() =>
            HardwareTopologyPresets.CreateTrueGearVest();
    }
}
