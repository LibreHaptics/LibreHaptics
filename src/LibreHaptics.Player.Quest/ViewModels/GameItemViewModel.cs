using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Player.Quest.Models;
using LibreHaptics.Player.Quest.Services;

namespace LibreHaptics.Player.Quest.ViewModels;

/// <summary>
/// Single expandable game/mod row in the library panel (Schema v1, v2 and declarative v3).
/// </summary>
public sealed partial class GameItemViewModel : ObservableObject
{
    private readonly Func<GameItemViewModel, Task> _onDownloadOrUpdate;
    private readonly Action<GameItemViewModel> _onActivate;
    private readonly Func<GameItemViewModel, Task> _onUninstall;
    private readonly Func<GameItemViewModel, Task> _onPickTargetFolder;
    private readonly Action<GameItemViewModel> _onLaunchGame;

    public GameCatalogEntry Entry { get; }

    [ObservableProperty] private GameDownloadStatus _status;
    [ObservableProperty] private string _installedVersion = string.Empty;
    [ObservableProperty] private string _localPackPath = string.Empty;
    [ObservableProperty] private string _installedApkVersion = string.Empty;
    [ObservableProperty] private string _targetFolderPath = string.Empty;
    [ObservableProperty] private string _detectionSummary = string.Empty;
    [ObservableProperty] private string _missingGameDataWarning = string.Empty;
    [ObservableProperty] private bool _isActivePack;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _downloadProgressPct;
    [ObservableProperty] private string _progressStepText = string.Empty;

    public string Id => Entry.Id;
    public string Name => Entry.Name;
    public string RemoteVersion => Entry.Version;
    public string Author => Entry.Author;
    public string Description => string.IsNullOrWhiteSpace(Entry.Description)
        ? "No description provided in catalog."
        : Entry.Description;
    public string ProtocolsLabel => Entry.Protocols.Count > 0
        ? string.Join("  •  ", Entry.Protocols)
        : "LH Native";

    public string EffectiveAndroidPackageName => Entry.GetEffectiveAndroidPackageName();
    public bool HasApkPackage => !string.IsNullOrWhiteSpace(EffectiveAndroidPackageName);

    public bool IsExternalInstall => Entry.IsExternalInstall();
    public string InstallInstructions => Entry.GetEffectiveInstallInstructions();
    public bool HasInstallInstructions => !string.IsNullOrWhiteSpace(InstallInstructions);

    public string ExternalInstallActionLabel
    {
        get
        {
            string? customBadge = Entry.GetEffectiveInstallSpec()?.Badge?.Trim();
            if (!string.IsNullOrWhiteSpace(customBadge) &&
                !string.Equals(customBadge, "IN-GAME MOD", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(customBadge, "MANUAL", StringComparison.OrdinalIgnoreCase))
            {
                return customBadge.ToUpperInvariant();
            }

            return Entry.GetEffectiveInstallMode() switch
            {
                GameInstallMode.InGameModManager => "INSTALL VIA MOD.IO IN-GAME",
                GameInstallMode.Manual => "MANUAL INSTALL ONLY",
                _ => string.Empty
            };
        }
    }

    public bool HasProgressStepText => !string.IsNullOrWhiteSpace(ProgressStepText);
    public bool ShowProgressSection => IsBusy || HasProgressStepText;

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(ShowProgressSection));

    partial void OnProgressStepTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasProgressStepText));
        OnPropertyChanged(nameof(ShowProgressSection));
    }

    public bool HasModArtifacts => Entry.UsesModFoldersOrSaf();

    public bool HasDetectionSummary => !string.IsNullOrWhiteSpace(DetectionSummary);
    public bool HasMissingGameData => !string.IsNullOrWhiteSpace(MissingGameDataWarning);

    public bool CanLaunchGame => HasApkPackage && !string.IsNullOrWhiteSpace(InstalledApkVersion);

    public bool CanPrimaryAction => !IsExternalInstall;

    public bool CanActivatePack => !string.IsNullOrWhiteSpace(LocalPackPath) &&
                                   File.Exists(LocalPackPath) &&
                                   !IsActivePack;

    public bool IsUpdateAvailable => !IsExternalInstall && Status == GameDownloadStatus.UpdateAvailable;

    public bool CanUninstall => !IsExternalInstall && Status != GameDownloadStatus.NotDownloaded;

    public string ArtifactsBadgeText
    {
        get
        {
            if (IsExternalInstall)
            {
                return Entry.GetEffectiveInstallBadge();
            }

            var artifacts = Entry.GetEffectiveArtifacts();
            var kinds = artifacts.Select(a => a.GetParsedKind()).Distinct().ToList();
            var labels = new List<string>(kinds.Count);
            if (kinds.Contains(GameArtifactKind.Apk)) labels.Add("APK");
            if (kinds.Contains(GameArtifactKind.ModFile))
            {
                bool hasJar = artifacts.Any(a => a.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));
                labels.Add(hasJar ? "MOD .JAR" : "MOD");
            }
            if (kinds.Contains(GameArtifactKind.ModZip)) labels.Add("MOD .ZIP");
            if (kinds.Contains(GameArtifactKind.LhfxPack)) labels.Add("LHFX");
            return labels.Count > 0 ? string.Join(" + ", labels) : "LHFX";
        }
    }

    public string ApkStatusText => !HasApkPackage
        ? string.Empty
        : (!string.IsNullOrWhiteSpace(InstalledApkVersion)
            ? $"Installed APK: {GameVersionComparer.FormatDisplayVersion(InstalledApkVersion)} ({EffectiveAndroidPackageName})"
            : $"App not installed ({EffectiveAndroidPackageName})");

    public string TargetFolderSummary
    {
        get
        {
            if (!HasModArtifacts) return string.Empty;

            if (!string.IsNullOrWhiteSpace(TargetFolderPath))
            {
                if (TargetFolderPath.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
                {
                    string decoded = global::System.Uri.UnescapeDataString(TargetFolderPath);
                    string tail = decoded.Length > 48 ? "..." + decoded[^45..] : decoded;
                    return $"SAF folder: {tail}";
                }
                return $"Target folder: {TargetFolderPath}";
            }

            string? template = Entry.GetEffectiveArtifacts()
                .FirstOrDefault(a => a.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip)?
                .GetEffectiveTargetPath();

            return string.IsNullOrWhiteSpace(template)
                ? "Mod folder: auto / SAF picker"
                : $"Default target: {template}";
        }
    }

    public string VersionSummary => Status switch
    {
        GameDownloadStatus.UpdateAvailable when !string.IsNullOrWhiteSpace(InstalledVersion) =>
            $"{GameVersionComparer.FormatDisplayVersion(InstalledVersion)} -> {GameVersionComparer.FormatDisplayVersion(RemoteVersion)}",
        GameDownloadStatus.Downloaded when !string.IsNullOrWhiteSpace(InstalledVersion) =>
            GameVersionComparer.FormatDisplayVersion(InstalledVersion),
        _ => GameVersionComparer.FormatDisplayVersion(RemoteVersion)
    };

    public string StatusBadgeText => IsExternalInstall
        ? (HasApkPackage
            ? (CanLaunchGame ? "GAME READY" : "GAME NOT FOUND")
            : Entry.GetEffectiveInstallBadge())
        : Status switch
        {
            GameDownloadStatus.Downloaded => IsActivePack ? "ACTIVE" : "INSTALLED",
            GameDownloadStatus.UpdateAvailable => $"UPDATE {GameVersionComparer.FormatDisplayVersion(RemoteVersion)}",
            _ => "NOT INSTALLED"
        };

    public IBrush StatusBadgeBg => IsExternalInstall
        ? (CanLaunchGame ? UiPalette.BadgeSuccessBg : UiPalette.BadgeNeutralBg)
        : Status switch
        {
            GameDownloadStatus.Downloaded => UiPalette.BadgeSuccessBg,
            GameDownloadStatus.UpdateAvailable => UiPalette.BadgeWarningBg,
            _ => UiPalette.BadgeNeutralBg
        };

    public IBrush StatusBadgeFg => IsExternalInstall
        ? (CanLaunchGame ? UiPalette.BadgeSuccessFg : UiPalette.BadgeNeutralFg)
        : Status switch
        {
            GameDownloadStatus.Downloaded => UiPalette.BadgeSuccessFg,
            GameDownloadStatus.UpdateAvailable => UiPalette.BadgeWarningFg,
            _ => UiPalette.BadgeNeutralFg
        };

    public string PrimaryActionLabel => GameInstallEvaluator.FormatPrimaryActionLabel(Status, RemoteVersion);

    public GameItemViewModel(
        GameCatalogEntry entry,
        InstalledGameMeta? installed,
        GameInstallEvaluation evaluation,
        string activePackPath,
        string? systemApkVersion,
        string? configuredTargetFolder,
        Func<GameItemViewModel, Task> onDownloadOrUpdate,
        Action<GameItemViewModel> onActivate,
        Func<GameItemViewModel, Task> onUninstall,
        Func<GameItemViewModel, Task> onPickTargetFolder,
        Action<GameItemViewModel> onLaunchGame)
    {
        Entry = entry;
        _onDownloadOrUpdate = onDownloadOrUpdate;
        _onActivate = onActivate;
        _onUninstall = onUninstall;
        _onPickTargetFolder = onPickTargetFolder;
        _onLaunchGame = onLaunchGame;
        ApplyInstallState(installed, evaluation, activePackPath, systemApkVersion, configuredTargetFolder);
    }

    public void ApplyInstallState(
        InstalledGameMeta? installed,
        GameInstallEvaluation evaluation,
        string activePackPath,
        string? systemApkVersion = null,
        string? configuredTargetFolder = null)
    {
        InstalledVersion = evaluation.EffectiveInstalledVersion;
        DetectionSummary = evaluation.DetectionSummary;
        MissingGameDataWarning = evaluation.IsInstalled && evaluation.MissingGameDataPaths is { Count: > 0 } missing
            ? $"Missing game data: {string.Join(", ", missing)} — copy original game files before launching."
            : string.Empty;
        LocalPackPath = installed?.LocalPackPath ?? string.Empty;
        InstalledApkVersion = !string.IsNullOrWhiteSpace(systemApkVersion)
            ? systemApkVersion
            : string.Empty;

        if (!string.IsNullOrWhiteSpace(configuredTargetFolder))
        {
            TargetFolderPath = configuredTargetFolder;
        }
        else if (!string.IsNullOrWhiteSpace(installed?.InstalledTargetFolder))
        {
            TargetFolderPath = installed.InstalledTargetFolder;
        }
        else
        {
            TargetFolderPath = string.Empty;
        }

        Status = evaluation.Status;
        IsActivePack = !string.IsNullOrWhiteSpace(LocalPackPath) &&
                       File.Exists(LocalPackPath) &&
                       string.Equals(LocalPackPath, activePackPath, StringComparison.OrdinalIgnoreCase);

        OnPropertyChanged(nameof(VersionSummary));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeBg));
        OnPropertyChanged(nameof(StatusBadgeFg));
        OnPropertyChanged(nameof(PrimaryActionLabel));
        OnPropertyChanged(nameof(CanPrimaryAction));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(CanUninstall));
        OnPropertyChanged(nameof(CanActivatePack));
        OnPropertyChanged(nameof(CanLaunchGame));
        OnPropertyChanged(nameof(ApkStatusText));
        OnPropertyChanged(nameof(TargetFolderSummary));
        OnPropertyChanged(nameof(ArtifactsBadgeText));
        OnPropertyChanged(nameof(HasDetectionSummary));
        OnPropertyChanged(nameof(HasMissingGameData));
        OnPropertyChanged(nameof(HasInstallInstructions));
        OnPropertyChanged(nameof(ExternalInstallActionLabel));
    }

    [RelayCommand]
    private async Task PrimaryActionAsync()
    {
        if (IsBusy || !CanPrimaryAction) return;

        IsBusy = true;
        DownloadProgressPct = 0;
        ProgressStepText = Status switch
        {
            GameDownloadStatus.UpdateAvailable => $"Updating to {GameVersionComparer.FormatDisplayVersion(RemoteVersion)}...",
            GameDownloadStatus.Downloaded => "Preparing reinstall...",
            _ => "Preparing install..."
        };

        try
        {
            await _onDownloadOrUpdate(this);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ActivatePack()
    {
        if (!CanActivatePack || IsBusy) return;
        _onActivate(this);
    }

    [RelayCommand]
    private async Task UninstallAsync()
    {
        if (!CanUninstall || IsBusy) return;

        IsBusy = true;
        DownloadProgressPct = 0;
        ProgressStepText = "Uninstalling...";
        try
        {
            await _onUninstall(this);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task PickTargetFolderAsync()
    {
        if (IsBusy || !HasModArtifacts) return;
        await _onPickTargetFolder(this);
    }

    [RelayCommand]
    private void LaunchGame()
    {
        if (!CanLaunchGame) return;
        _onLaunchGame(this);
    }
}
