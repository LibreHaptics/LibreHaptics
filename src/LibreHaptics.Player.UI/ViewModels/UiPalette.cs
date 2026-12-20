// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia.Media;

namespace LibreHaptics.Player.UI.ViewModels;

/// <summary>
/// Centralized UI brush palette (zero allocations during live telemetry updates).
/// </summary>
public static class UiPalette
{
    public static IBrush StatusConnected { get; } = new SolidColorBrush(Color.Parse("#22C55E"));
    public static IBrush StatusDisconnected { get; } = new SolidColorBrush(Color.Parse("#454545"));
    public static IBrush StatusWarning { get; } = new SolidColorBrush(Color.Parse("#F59E0B"));
    public static IBrush StatusDanger { get; } = new SolidColorBrush(Color.Parse("#EF4444"));
    public static IBrush Accent { get; } = new SolidColorBrush(Color.Parse("#FF5500"));

    public static IBrush BadgeSuccessBg { get; } = new SolidColorBrush(Color.Parse("#081C10"));
    public static IBrush BadgeSuccessFg { get; } = new SolidColorBrush(Color.Parse("#4ADE80"));

    public static IBrush BadgeWarningBg { get; } = new SolidColorBrush(Color.Parse("#241900"));
    public static IBrush BadgeWarningFg { get; } = new SolidColorBrush(Color.Parse("#FBBF24"));

    public static IBrush BadgeNeutralBg { get; } = new SolidColorBrush(Color.Parse("#111111"));
    public static IBrush BadgeNeutralFg { get; } = new SolidColorBrush(Color.Parse("#A3A3A3"));

    public static IBrush KillSwitchActiveBg { get; } = new SolidColorBrush(Color.Parse("#DC2626"));
    public static IBrush KillSwitchIdleBg { get; } = new SolidColorBrush(Color.Parse("#240909"));
}
