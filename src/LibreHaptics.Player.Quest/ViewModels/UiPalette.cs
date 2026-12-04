using Avalonia.Media;

namespace LibreHaptics.Player.Quest.ViewModels;

/// <summary>
/// Central UI brush palette (zero allocations during live telemetry updates).
/// Pure black / neutral monochrome + Industrial Signal Orange (#FF5500).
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
