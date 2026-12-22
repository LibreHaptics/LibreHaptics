// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Generic;
using System.Globalization;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Creator.Core.IPC
{
    /// <summary>
    /// Decodes and formats back-channel compositor telemetry (<see cref="LH_DeviceTelemetry"/>)
    /// written by LibreHaptics Player into the 128 KB Shared Memory segment at offset 0x1FF00.
    /// Bitmask flags match <c>LoomRuntimeHost.WriteShmTelemetry</c> 1:1.
    /// </summary>
    public static class ShmTelemetryFormatter
    {
        public const uint MaskBhaptics = 0x01u;
        public const uint MaskOwo = 0x02u;
        public const uint MaskTrueGear = 0x04u;

        public static bool IsPopulated(in LH_DeviceTelemetry telemetry) =>
            telemetry.compositor_version != 0 ||
            telemetry.active_hardware_mask != 0 ||
            telemetry.active_actuator_count != 0;

        public static string FormatHardwareMask(uint mask)
        {
            if (mask == 0u) return "None";

            var parts = new List<string>(3);
            if ((mask & MaskBhaptics) != 0u) parts.Add("bHaptics");
            if ((mask & MaskOwo) != 0u) parts.Add("OWO");
            if ((mask & MaskTrueGear) != 0u) parts.Add("TrueGear");

            return parts.Count > 0 ? string.Join("+", parts) : $"0x{mask:X}";
        }

        public static string FormatCompactSummary(in LH_DeviceTelemetry telemetry)
        {
            string hw = FormatHardwareMask(telemetry.active_hardware_mask);
            var segments = new List<string>(5)
            {
                $"HW: {hw} ({telemetry.active_actuator_count})",
                $"Sat {telemetry.mixer_saturation_pct}%"
            };

            if (telemetry.battery_charge_pct > 0)
            {
                segments.Add($"Bat {telemetry.battery_charge_pct}%");
            }

            if (telemetry.estimated_output_latency_ms > 0.05f)
            {
                segments.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Out {telemetry.estimated_output_latency_ms:F0} ms"));
            }

            if (telemetry.measured_ipc_latency_us > 0.5f)
            {
                segments.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"IPC {telemetry.measured_ipc_latency_us:F0} us"));
            }

            return string.Join(" | ", segments);
        }
    }
}
