// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Globalization;
using Avalonia.Data.Converters;
using LibreHaptics.Creator.App.Localization;

namespace LibreHaptics.Creator.App.Converters
{
    /// <summary>
    /// Converts a string key into an English Title/Description tooltip record split on the first newline.
    /// Used in App.axaml ToolTip styling with DataTemplate.
    /// </summary>
    public sealed class LocTooltipConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string key = value as string ?? string.Empty;
            string text = LocalizationService.Instance.Get(key);
            if (string.IsNullOrEmpty(text))
                return new TooltipTexts(string.Empty, string.Empty);

            int nl = text.IndexOf('\n');
            if (nl < 0)
                return new TooltipTexts(text.Trim(), string.Empty);

            string title = text[..nl].Trim();
            string description = text[(nl + 1)..].Trim();
            return new TooltipTexts(title, description);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    public sealed record TooltipTexts(string Title, string Description)
    {
        public bool HasDescription => !string.IsNullOrEmpty(Description);
    }

    /// <summary>
    /// Converts an overlay ID into "ID - description" using the overlay.* string key.
    /// </summary>
    public sealed class OverlayIdToLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string id = value as string ?? string.Empty;
            if (string.Equals(id, "none", StringComparison.OrdinalIgnoreCase))
            {
                return LocalizationService.Instance.Get("overlay.none");
            }

            var svc = LocalizationService.Instance;
            string directKey = "overlay." + id;
            string label = svc.Get(directKey);
            if (string.Equals(label, directKey, StringComparison.Ordinal))
            {
                string legacyKey = "overlay." + id.Replace("bhaptics_", "").Replace("tactosy_", "tactosy");
                string legacyLabel = svc.Get(legacyKey);
                if (string.Equals(legacyLabel, legacyKey, StringComparison.Ordinal))
                    return id;
                label = legacyLabel;
            }
            return $"{id} - {label}";
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a device filter ID into its localized display label (device.*).
    /// </summary>
    public sealed class DeviceIdToLabelConverter : IValueConverter
    {
        private static string KeyFor(string id) => id switch
        {
            "All" => "device.all",
            "bhaptics_x40" => "device.bhaptics_x40",
            "bhaptics_x16" => "device.bhaptics_x16",
            "bhaptics_tactal" => "device.bhaptics_tactal",
            "tactosy_arms" => "device.tactosy_arms",
            "tactosy_left" => "device.tactosy_left",
            "tactosy_right" => "device.tactosy_right",
            "tactosy2_left" => "device.tactosy2_left",
            "tactosy2_right" => "device.tactosy2_right",
            "tactosy_hands" => "device.tactosy_hands",
            "tactosy_feet" => "device.tactosy_feet",
            "owo_skin" => "device.owo_skin",
            "truegear" => "device.truegear",
            "forcetube" => "device.forcetube",
            _ => string.Empty,
        };

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string id = value as string ?? string.Empty;
            string key = KeyFor(id);
            if (string.IsNullOrEmpty(key)) return id;
            return LocalizationService.Instance.Get(key);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a zone_hint string into its localized display label (zone.*).
    /// </summary>
    public sealed class ZoneHintToLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string zone = value as string ?? string.Empty;
            string key = zone switch
            {
                "Auto (TCS)" => "zone.auto",
                "Torso" => "zone.torso",
                "Head" => "zone.head",
                "ArmLeft" => "zone.armleft",
                "ArmRight" => "zone.armright",
                "HandLeft" => "zone.handleft",
                "HandRight" => "zone.handright",
                "Feet" => "zone.feet",
                _ => string.Empty,
            };
            if (string.IsNullOrEmpty(key)) return zone;
            return LocalizationService.Instance.Get(key);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a step transition mode (step / linear / smoothstep) into its display label.
    /// </summary>
    public sealed class TransitionModeToLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string mode = (value as string)?.Trim().ToLowerInvariant() ?? "step";
            string key = mode switch
            {
                "linear" => "simple.transition_linear",
                "smoothstep" => "simple.transition_smoothstep",
                _ => "simple.transition_step"
            };
            return LocalizationService.Instance.Get(key);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a Live Preview transport mode (Auto / SHM 128KB / UDP PlayerLite) into its display label.
    /// </summary>
    public sealed class PreviewModeToLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string key = value switch
            {
                LibreHaptics.Creator.Core.IPC.LivePreviewTransportMode.ShmOnly => "preview.mode_shm",
                LibreHaptics.Creator.Core.IPC.LivePreviewTransportMode.UdpOnly => "preview.mode_udp",
                _ => "preview.mode_auto"
            };
            return LocalizationService.Instance.Get(key);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a <see cref="LibreHaptics.Common.ABI.ZoneFallbackMode"/> value into its localized display label.
    /// </summary>
    public sealed class ZoneFallbackModeToLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string key = value switch
            {
                LibreHaptics.Common.ABI.ZoneFallbackMode.AlwaysMirror => "routing.zone_always_mirror",
                LibreHaptics.Common.ABI.ZoneFallbackMode.StrictZones => "routing.zone_strict_zones",
                _ => "routing.zone_smart_offload"
            };
            return LocalizationService.Instance.Get(key);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a <see cref="LibreHaptics.Common.ABI.HybridModalityMode"/> value into its localized display label.
    /// </summary>
    public sealed class HybridModalityModeToLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string key = value switch
            {
                LibreHaptics.Common.ABI.HybridModalityMode.ExclusiveSplit => "routing.hybrid_exclusive_split",
                LibreHaptics.Common.ABI.HybridModalityMode.LayeredBoost => "routing.hybrid_layered_boost",
                LibreHaptics.Common.ABI.HybridModalityMode.MirrorAll => "routing.hybrid_mirror_all",
                _ => "routing.hybrid_smart_crossover"
            };
            return LocalizationService.Instance.Get(key);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Converts a waveform shape name (sine/triangle/square/noise/impulse) into a display label.
    /// </summary>
    public sealed class WaveShapeToLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string shape = (value as string)?.Trim().ToLowerInvariant() ?? "sine";
            return shape switch
            {
                "triangle" => "Triangle",
                "square" => "Square",
                "noise" => "Noise",
                "impulse" => "Impulse",
                _ => "Sine"
            };
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
