// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LibreHaptics.Creator.App.Converters
{
    /// <summary>
    /// Whether the waveform path string exists and is non-empty.
    /// </summary>
    public sealed class HasWaveformConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            return value is string s && !string.IsNullOrWhiteSpace(s);
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Bool -> formula validation text color (green valid / red error).
    /// </summary>
    public sealed class BoolToValidationBrushConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            bool valid = value is bool b && b;
            return valid ? Brushes.LightGreen : Brushes.IndianRed;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Physical modality name -> Accent brush (Vibro = Cyan, EMS = Purple, Thermal = Orange, Pressure = Green).
    /// </summary>
    public sealed class ModalityToAccentBrushConverter : IValueConverter
    {
        private static readonly IBrush VibroBrush = new SolidColorBrush(Color.Parse("#00E5FF"));
        private static readonly IBrush EmsBrush = new SolidColorBrush(Color.Parse("#D470FF"));
        private static readonly IBrush ThermalBrush = new SolidColorBrush(Color.Parse("#FF7A50"));
        private static readonly IBrush PressureBrush = new SolidColorBrush(Color.Parse("#48DF88"));
        private static readonly IBrush DefaultBrush = new SolidColorBrush(Color.Parse("#8B92A2"));

        public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            if (value is string mod)
            {
                return mod.ToLowerInvariant() switch
                {
                    "ems" => EmsBrush,
                    "thermal" => ThermalBrush,
                    "pressure" => PressureBrush,
                    "vibro" => VibroBrush,
                    _ => DefaultBrush
                };
            }
            return DefaultBrush;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Bool (IsIpcConnected) -> status bar LED color (green = connected, gray = standalone).
    /// </summary>
    public sealed class BoolToIpcStatusBrushConverter : IValueConverter
    {
        private static readonly IBrush ConnectedBrush = new SolidColorBrush(Color.Parse("#4CAF50"));
        private static readonly IBrush StandaloneBrush = new SolidColorBrush(Color.Parse("#6B7280"));

        public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
            => value is bool b && b ? ConnectedBrush : StandaloneBrush;

        public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
            => throw new NotSupportedException();
    }
}
