// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services;

namespace LibreHaptics.Player.UI.ViewModels;

/// <summary>
/// Single expandable game/mod row in the library panel (Schema v1, v2, and declarative v3).
/// </summary>
public sealed partial class GameItemViewModel : ObservableObject
{
    private CatalogTargetPlatform _targetPlatform;
    private readonly Func<GameItemViewModel, Task> _onDownloadOrUpdate;
    private readonly Action<GameItemViewModel> _onActivate;
    private readonly Func<GameItemViewModel, Task> _onUninstall;
    private readonly Func<GameItemViewModel, Task> _onPickTargetFolder;
    private readonly Action<GameItemViewModel> _onLaunchGame;
    private readonly Func<GameItemViewModel, Task>? _onResetTargetFolder;
    private readonly Action<GameItemViewModel>? _onOpenReleases;
    private readonly bool _isLinuxDesktop;
    private readonly Func<GameItemViewModel, Task>? _onApplyProtonOverrides;
    private readonly Func<GameItemViewModel, Task>? _onCopyProtonLaunchOption;

    public GameCatalogEntry Entry { get; }
    public CatalogTargetPlatform TargetPlatform => _targetPlatform;

    [ObservableProperty] private GameDownloadStatus _status;
    [ObservableProperty] private string _installedVersion = string.Empty;
    [ObservableProperty] private string _localPackPath = string.Empty;
    [ObservableProperty] private string _installedApkVersion = string.Empty;
    [ObservableProperty] private string _targetFolderPath = string.Empty;
    [ObservableProperty] private string _detectionSummary = string.Empty;
    [ObservableProperty] private string _missingGameDataWarning = string.Empty;
    [ObservableProperty] private string _runtimeBadgeText = string.Empty;
    [ObservableProperty] private string _protonPrefixPath = string.Empty;
    [ObservableProperty] private string _gameVersionWarning = string.Empty;
    [ObservableProperty] private ProtonOverrideStatus _protonOverrideStatus = ProtonOverrideStatus.NotRequired;
    [ObservableProperty] private string _protonLaunchOptionFallback = string.Empty;
    [ObservableProperty] private string _missingModLoaderWarning = string.Empty;
    [ObservableProperty] private bool _canLaunchDesktopGame;
    [ObservableProperty] private bool _isAutoDetectedFolder;
    [ObservableProperty] private bool _hasCustomTargetFolder;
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
    public string HeaderSubtitle => string.IsNullOrWhiteSpace(Author)
        ? ProtocolsLabel
        : $"by {Author.Trim()}  •  {ProtocolsLabel}";

    public bool IsDesktop => _targetPlatform != CatalogTargetPlatform.Standalone;
    public string EffectiveAndroidPackageName => Entry.GetEffectiveAndroidPackageName(_targetPlatform);
    public bool HasApkPackage => !IsDesktop && !string.IsNullOrWhiteSpace(EffectiveAndroidPackageName);

    public string EffectiveNote => Entry.GetEffectiveNote(_targetPlatform);
    public bool HasEffectiveNote => !string.IsNullOrWhiteSpace(EffectiveNote);

    public bool IsExternalInstall => Entry.IsExternalInstall(_targetPlatform);
    public string InstallInstructions => Entry.GetEffectiveInstallInstructions(_targetPlatform);
    public bool HasInstallInstructions => !string.IsNullOrWhiteSpace(InstallInstructions);

    public string ExternalInstallActionLabel
    {
        get
        {
            string? customBadge = Entry.GetEffectiveInstallSpec(_targetPlatform)?.Badge?.Trim();
            if (!string.IsNullOrWhiteSpace(customBadge) &&
                !string.Equals(customBadge, "IN-GAME MOD", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(customBadge, "MANUAL", StringComparison.OrdinalIgnoreCase))
            {
                return customBadge.ToUpperInvariant();
            }

            return Entry.GetEffectiveInstallMode(_targetPlatform) switch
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

    public bool HasModArtifacts => Entry.UsesModFoldersOrSaf(_targetPlatform);
    public bool HasDetectionSummary => !string.IsNullOrWhiteSpace(DetectionSummary);
    public bool HasMissingGameData => !string.IsNullOrWhiteSpace(MissingGameDataWarning);
    public bool HasRuntimeBadge => IsDesktop && !string.IsNullOrWhiteSpace(RuntimeBadgeText);
    public string ProtonStatusText => !string.IsNullOrWhiteSpace(ProtonPrefixPath) ? $"Proton prefix: {ProtonPrefixPath}" : string.Empty;
    public bool HasProtonStatus => IsDesktop && !string.IsNullOrWhiteSpace(ProtonPrefixPath);
    public bool HasGameVersionWarning => !string.IsNullOrWhiteSpace(GameVersionWarning);
    public bool HasMissingModLoaderWarning => IsDesktop && !string.IsNullOrWhiteSpace(MissingModLoaderWarning);
    public bool HasProtonOverrideStatus => IsDesktop && ProtonOverrideStatus != ProtonOverrideStatus.NotRequired;
    public bool IsProtonOverrideConfigured => HasProtonOverrideStatus && ProtonOverrideStatus == ProtonOverrideStatus.Configured;
    public bool IsProtonOverrideWarning => HasProtonOverrideStatus && ProtonOverrideStatus != ProtonOverrideStatus.Configured;

    public string ProtonOverrideStatusText => ProtonOverrideStatus switch
    {
        ProtonOverrideStatus.Configured => "Proton DLL overrides: configured (user.reg)",
        ProtonOverrideStatus.NeedsApply => string.IsNullOrWhiteSpace(ProtonLaunchOptionFallback)
            ? "Proton DLL overrides: not configured in user.reg"
            : $"Proton DLL overrides: missing in user.reg - click APPLY PROTON OVERRIDE or use {ProtonLaunchOptionFallback}",
        ProtonOverrideStatus.PrefixMissing => string.IsNullOrWhiteSpace(ProtonLaunchOptionFallback)
            ? "Proton prefix missing - launch the game once via Proton first"
            : $"Proton prefix missing - launch game once via Proton or add Launch Options: {ProtonLaunchOptionFallback}",
        ProtonOverrideStatus.GameRunning => "Game is running - close it before updating Proton user.reg",
        _ => string.Empty
    };

    public bool CanApplyProtonOverride => _isLinuxDesktop &&
                                          IsDesktop &&
                                          ProtonOverrideStatus == ProtonOverrideStatus.NeedsApply &&
                                          _onApplyProtonOverrides != null;

    public bool CanCopyProtonLaunchOption => _isLinuxDesktop &&
                                             IsDesktop &&
                                             !string.IsNullOrWhiteSpace(ProtonLaunchOptionFallback) &&
                                             ProtonOverrideStatus != ProtonOverrideStatus.NotRequired &&
                                             _onCopyProtonLaunchOption != null;

    public bool CanResetTargetFolder => IsDesktop && HasModArtifacts && HasCustomTargetFolder;
    public string ReleasesUrl => Entry.GetEffectiveReleasesUrl(_targetPlatform);
    public bool HasReleasesUrl => IsDesktop && !string.IsNullOrWhiteSpace(ReleasesUrl);

    public bool CanLaunchGame =>
        (!IsDesktop && HasApkPackage && !string.IsNullOrWhiteSpace(InstalledApkVersion)) ||
        (IsDesktop && CanLaunchDesktopGame);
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
                return Entry.GetEffectiveInstallBadge(_targetPlatform);
            }

            var artifacts = Entry.GetEffectiveArtifacts(_targetPlatform);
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

                if (IsDesktop)
                {
                    if (IsAutoDetectedFolder)
                        return $"Auto-detected: {TargetFolderPath}";
                    if (HasCustomTargetFolder)
                        return $"Custom folder: {TargetFolderPath}";
                }

                return $"Target folder: {TargetFolderPath}";
            }

            string? template = Entry.GetEffectiveArtifacts(_targetPlatform)
                .FirstOrDefault(a => a.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip)?
                .GetEffectiveTargetPath();

            return string.IsNullOrWhiteSpace(template)
                ? (IsDesktop ? "Game folder: select folder" : "Mod folder: auto / SAF picker")
                : (IsDesktop ? $"Relative target: {template}" : $"Default target: {template}");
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
            : Entry.GetEffectiveInstallBadge(_targetPlatform))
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
        Action<GameItemViewModel> onLaunchGame,
        CatalogTargetPlatform targetPlatform = CatalogTargetPlatform.Standalone,
        Func<GameItemViewModel, Task>? onResetTargetFolder = null,
        Action<GameItemViewModel>? onOpenReleases = null,
        bool isLinuxDesktop = false,
        Func<GameItemViewModel, Task>? onApplyProtonOverrides = null,
        Func<GameItemViewModel, Task>? onCopyProtonLaunchOption = null)
    {
        Entry = entry;
        _targetPlatform = targetPlatform;
        _onDownloadOrUpdate = onDownloadOrUpdate;
        _onActivate = onActivate;
        _onUninstall = onUninstall;
        _onPickTargetFolder = onPickTargetFolder;
        _onLaunchGame = onLaunchGame;
        _onResetTargetFolder = onResetTargetFolder;
        _onOpenReleases = onOpenReleases;
        _isLinuxDesktop = isLinuxDesktop;
        _onApplyProtonOverrides = onApplyProtonOverrides;
        _onCopyProtonLaunchOption = onCopyProtonLaunchOption;
        ApplyInstallState(installed, evaluation, activePackPath, systemApkVersion, configuredTargetFolder);
    }

    public void SetTargetPlatform(CatalogTargetPlatform platform)
    {
        if (_targetPlatform == platform)
            return;

        _targetPlatform = platform;
        NotifyTargetPlatformDependentProperties();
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
            ? $"Missing game data: {string.Join(", ", missing)} - copy original game files before launching."
            : string.Empty;
        LocalPackPath = installed?.LocalPackPath ?? string.Empty;
        InstalledApkVersion = !string.IsNullOrWhiteSpace(systemApkVersion)
            ? systemApkVersion
            : string.Empty;

        HasCustomTargetFolder = !string.IsNullOrWhiteSpace(configuredTargetFolder);
        if (!string.IsNullOrWhiteSpace(configuredTargetFolder))
        {
            TargetFolderPath = configuredTargetFolder;
        }
        else if (!string.IsNullOrWhiteSpace(evaluation.ResolvedGameRoot))
        {
            TargetFolderPath = evaluation.ResolvedGameRoot;
        }
        else if (!string.IsNullOrWhiteSpace(installed?.InstalledTargetFolder))
        {
            TargetFolderPath = installed.InstalledTargetFolder;
        }
        else
        {
            TargetFolderPath = string.Empty;
        }

        IsAutoDetectedFolder = IsDesktop &&
                               !HasCustomTargetFolder &&
                               evaluation.IsAutoDetected &&
                               !string.IsNullOrWhiteSpace(TargetFolderPath);

        RuntimeBadgeText = evaluation.RuntimeBadge ?? string.Empty;
        ProtonPrefixPath = evaluation.ProtonPrefixPath ?? string.Empty;
        GameVersionWarning = evaluation.GameVersionWarning ?? string.Empty;
        ProtonOverrideStatus = evaluation.ProtonOverrideStatus;
        ProtonLaunchOptionFallback = evaluation.ProtonLaunchOptionFallback ?? string.Empty;
        MissingModLoaderWarning = evaluation.MissingModLoaderWarning ?? string.Empty;
        CanLaunchDesktopGame = evaluation.CanLaunchDesktopGame;

        Status = evaluation.Status;
        IsActivePack = !string.IsNullOrWhiteSpace(LocalPackPath) &&
                       File.Exists(LocalPackPath) &&
                       string.Equals(LocalPackPath, activePackPath, StringComparison.OrdinalIgnoreCase);

        NotifyTargetPlatformDependentProperties();
        OnPropertyChanged(nameof(VersionSummary));
        OnPropertyChanged(nameof(ApkStatusText));
        OnPropertyChanged(nameof(HasDetectionSummary));
        OnPropertyChanged(nameof(HasMissingGameData));
        OnPropertyChanged(nameof(HasGameVersionWarning));
        OnPropertyChanged(nameof(HasMissingModLoaderWarning));
        OnPropertyChanged(nameof(HasProtonOverrideStatus));
        OnPropertyChanged(nameof(IsProtonOverrideConfigured));
        OnPropertyChanged(nameof(IsProtonOverrideWarning));
        OnPropertyChanged(nameof(ProtonOverrideStatusText));
        OnPropertyChanged(nameof(CanApplyProtonOverride));
        OnPropertyChanged(nameof(CanCopyProtonLaunchOption));
    }

    private void NotifyTargetPlatformDependentProperties()
    {
        OnPropertyChanged(nameof(TargetPlatform));
        OnPropertyChanged(nameof(IsDesktop));
        OnPropertyChanged(nameof(HasApkPackage));
        OnPropertyChanged(nameof(EffectiveAndroidPackageName));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeBg));
        OnPropertyChanged(nameof(StatusBadgeFg));
        OnPropertyChanged(nameof(PrimaryActionLabel));
        OnPropertyChanged(nameof(CanPrimaryAction));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(CanUninstall));
        OnPropertyChanged(nameof(CanActivatePack));
        OnPropertyChanged(nameof(CanLaunchGame));
        OnPropertyChanged(nameof(TargetFolderSummary));
        OnPropertyChanged(nameof(ArtifactsBadgeText));
        OnPropertyChanged(nameof(HasModArtifacts));
        OnPropertyChanged(nameof(IsExternalInstall));
        OnPropertyChanged(nameof(InstallInstructions));
        OnPropertyChanged(nameof(HasInstallInstructions));
        OnPropertyChanged(nameof(ExternalInstallActionLabel));
        OnPropertyChanged(nameof(EffectiveNote));
        OnPropertyChanged(nameof(HasEffectiveNote));
        OnPropertyChanged(nameof(HasRuntimeBadge));
        OnPropertyChanged(nameof(ProtonStatusText));
        OnPropertyChanged(nameof(HasProtonStatus));
        OnPropertyChanged(nameof(HasMissingModLoaderWarning));
        OnPropertyChanged(nameof(HasProtonOverrideStatus));
        OnPropertyChanged(nameof(IsProtonOverrideConfigured));
        OnPropertyChanged(nameof(IsProtonOverrideWarning));
        OnPropertyChanged(nameof(ProtonOverrideStatusText));
        OnPropertyChanged(nameof(CanApplyProtonOverride));
        OnPropertyChanged(nameof(CanCopyProtonLaunchOption));
        OnPropertyChanged(nameof(CanResetTargetFolder));
        OnPropertyChanged(nameof(ReleasesUrl));
        OnPropertyChanged(nameof(HasReleasesUrl));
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
    private async Task ResetTargetFolderAsync()
    {
        if (IsBusy || !CanResetTargetFolder || _onResetTargetFolder == null) return;
        await _onResetTargetFolder(this);
    }

    [RelayCommand]
    private void OpenReleases()
    {
        if (!HasReleasesUrl || _onOpenReleases == null) return;
        _onOpenReleases(this);
    }

    [RelayCommand]
    private void LaunchGame()
    {
        if (!CanLaunchGame) return;
        _onLaunchGame(this);
    }

    [RelayCommand]
    private async Task ApplyProtonOverridesAsync()
    {
        if (IsBusy || !CanApplyProtonOverride || _onApplyProtonOverrides == null) return;
        IsBusy = true;
        ProgressStepText = "Applying Proton DLL overrides...";
        try
        {
            await _onApplyProtonOverrides(this);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CopyProtonLaunchOptionAsync()
    {
        if (!CanCopyProtonLaunchOption || _onCopyProtonLaunchOption == null) return;
        await _onCopyProtonLaunchOption(this);
    }
}
