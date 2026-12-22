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
            var svc = LocalizationService.Instance;
            string label = svc.Get("overlay." + id.Replace("bhaptics_", "").Replace("tactosy_", "tactosy"));
            if (label.StartsWith("overlay.", StringComparison.Ordinal))
                return id;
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
}
