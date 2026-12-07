namespace LibreHaptics.Player.Core.Abstractions;

/// <summary>
/// Host shell integration replacing direct OS UI calls (folder pickers, external links, consent, autostart).
/// </summary>
public interface IPlatformHost
{
    PlatformCapabilities Capabilities { get; }
    string UserAgentProduct { get; }
    string GetAppVersionDisplay();
    void OpenExternalUrl(string url);
    void OpenBatteryOptimizationSettings();
    Task<string?> PickFolderAsync(string gameId, string? packageNameOrHint = null, string? initialPath = null, CancellationToken ct = default);
    void RequestAudioCaptureConsent(Action<bool> callback);
    bool SetAutostartEnabled(bool enabled, bool startMinimized, out string? errorMessage);
    string GlobalHotkeySummary => "Ctrl+Alt+Shift+Escape";
}
