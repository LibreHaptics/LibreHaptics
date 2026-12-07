#if WINDOWS_DESKTOP
using LibreHaptics.HAL.Windows;
#else
using LibreHaptics.HAL.Linux;
#endif

namespace LibreHaptics.Player.Desktop.Services;

/// <summary>
/// Platform dispatcher for OS login autostart registration.
/// </summary>
public static class DesktopAutostartService
{
    public static bool SetAutostartEnabled(bool enabled, bool startMinimized, out string? errorMessage)
    {
#if WINDOWS_DESKTOP
        return WindowsAutostartHelper.SetAutostartEnabled(enabled, startMinimized, out errorMessage);
#else
        return LinuxAutostartHelper.SetAutostartEnabled(enabled, startMinimized, out errorMessage);
#endif
    }
}
