using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibreHaptics.Player.Quest.Models;

/// <summary>
/// Stan lokalnej instalacji gry/moda względem katalogu GitHub.
/// </summary>
public enum GameDownloadStatus
{
    NotDownloaded = 0,
    Downloaded = 1,
    UpdateAvailable = 2
}

/// <summary>
/// Typ pojedynczego kroku / artefaktu instalacyjnego w katalogu GitHub (Schema v2 / v3).
/// </summary>
public enum GameArtifactKind
{
    LhfxPack = 0,
    Apk = 1,
    ModFile = 2,
    ModZip = 3
}

/// <summary>
/// Filtr listy gier w rozwijanym menu w prawym panelu.
/// </summary>
public enum GameCatalogFilter
{
    All = 0,
    Downloaded = 1,
    NotDownloaded = 2,
    UpdateAvailable = 3
}

/// <summary>
/// Kryterium sortowania listy gier.
/// </summary>
public enum GameCatalogSort
{
    NameAsc = 0,
    NameDesc = 1,
    StatusPriority = 2
}

/// <summary>
/// Tryb dopasowania reguł detekcji w sekcji <c>detection</c>.
/// </summary>
public enum DetectionMatchMode
{
    Any = 0,
    All = 1
}

/// <summary>
/// Preferowane źródło odczytu zainstalowanej wersji gry/moda.
/// </summary>
public enum DetectionVersionSource
{
    Auto = 0,
    Meta = 1,
    Apk = 2,
    FileName = 3,
    VersionFile = 4
}

/// <summary>
/// Typ pojedynczej deklaratywnej reguły detekcji instalacji w pliku JSON (Schema v3).
/// </summary>
public enum DetectionRuleType
{
    Apk = 0,
    Directory = 1,
    File = 2,
    FilePrefix = 3,
    VersionFile = 4,
    LhfxPack = 5
}

/// <summary>
/// Pojedynczy krok / składnik instalacyjny gry (paczka .lhfxpack, APK, plik moda .jar/.so lub archiwum .zip).
/// Obsługuje pola zarówno Schema v2 (<c>targetPathTemplate</c>), jak i Schema v3 (<c>targetPath</c>, <c>assetPattern</c>,
/// <c>requiresUninstallOnSignatureMismatch</c>, <c>writeVersionMarker</c>, <c>autoActivate</c>).
/// </summary>
public sealed class GameInstallArtifact
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "lhfxpack";

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// Opcjonalny wzorzec nazwy assetu w GitHub Releases dla generatora LibreHaptics-Catalog (np. <c>"Lambda1VR-*-arm64.apk"</c>).
    /// </summary>
    [JsonPropertyName("assetPattern")]
    public string AssetPattern { get; set; } = string.Empty;

    /// <summary>Docelowy katalog instalacji (preferowana nazwa w Schema v3).</summary>
    [JsonPropertyName("targetPath")]
    public string TargetPath { get; set; } = string.Empty;

    /// <summary>Alias zgodności wstecznej ze Schema v2 dla <see cref="TargetPath"/>.</summary>
    [JsonPropertyName("targetPathTemplate")]
    public string TargetPathTemplate { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;

    [JsonPropertyName("requiresSaf")]
    public bool RequiresSaf { get; set; }

    [JsonPropertyName("replacePrefix")]
    public string ReplacePrefix { get; set; } = string.Empty;

    /// <summary>
    /// Jeśli <c>true</c>, instalator zapisuje w folderze docelowym lekki plik znacznika wersji <c>.lh_mod_&lt;id&gt;.version</c>.
    /// </summary>
    [JsonPropertyName("writeVersionMarker")]
    public bool WriteVersionMarker { get; set; }

    /// <summary>
    /// Dla <c>lhfxpack</c>: czy automatycznie aktywować profil po instalacji (domyślnie <c>true</c>).
    /// </summary>
    [JsonPropertyName("autoActivate")]
    public bool AutoActivate { get; set; } = true;

    /// <summary>
    /// Dla kroku <c>apk</c>: wskazuje, że konflikt podpisu APK (np. względem wersji z SideQuest) wymaga uprzedniego odinstalowania.
    /// </summary>
    [JsonPropertyName("requiresUninstallOnSignatureMismatch")]
    public bool RequiresUninstallOnSignatureMismatch { get; set; }

    /// <summary>
    /// Zwraca efektywną docelową ścieżkę instalacji (<c>targetPath</c> z fallbackiem do <c>targetPathTemplate</c>).
    /// </summary>
    public string GetEffectiveTargetPath()
        => !string.IsNullOrWhiteSpace(TargetPath) ? TargetPath.Trim() : (TargetPathTemplate?.Trim() ?? string.Empty);

    public GameArtifactKind GetParsedKind()
    {
        return (Kind?.Trim().ToLowerInvariant()) switch
        {
            "apk" => GameArtifactKind.Apk,
            "mod_file" or "modfile" => GameArtifactKind.ModFile,
            "mod_zip" or "modzip" => GameArtifactKind.ModZip,
            _ => GameArtifactKind.LhfxPack
        };
    }
}

/// <summary>
/// Tryb instalacji gry/moda dla danego targetu (<c>install.mode</c> w Schema v3).
/// </summary>
public enum GameInstallMode
{
    Auto = 0,
    InGameModManager = 1,
    Manual = 2
}

/// <summary>
/// Deklaratywna sekcja kroków instalacyjnych w Schema v3 (<c>install.steps</c>)
/// oraz opcjonalnego trybu zewnętrznego (<c>mode</c>, <c>badge</c>, <c>instructions</c>).
/// </summary>
public sealed class GameInstallSpec
{
    /// <summary>
    /// Tryb instalacji: domyślnie <c>"auto"</c>, albo <c>"in_game_mod_manager"</c> / <c>"manual"</c>
    /// (ukrywa przyciski Install/Uninstall/Folder i wyświetla instrukcję z <see cref="Instructions"/>).
    /// </summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = string.Empty;

    /// <summary>
    /// Opcjonalna krótka etykieta odznaki (np. <c>"IN-GAME MOD"</c>) dla trybu zewnętrznego.
    /// </summary>
    [JsonPropertyName("badge")]
    public string Badge { get; set; } = string.Empty;

    /// <summary>
    /// Instrukcja dla użytkownika wyświetlana w rozwiniętej karcie gry (np. jak wyszukać moda w modach w grze).
    /// </summary>
    [JsonPropertyName("instructions")]
    public string Instructions { get; set; } = string.Empty;

    [JsonPropertyName("steps")]
    public List<GameInstallArtifact> Steps { get; set; } = new();

    public GameInstallMode GetParsedMode()
    {
        return (Mode?.Trim().ToLowerInvariant()) switch
        {
            "in_game_mod_manager" or "in_game" or "ingame" or "mod_io" => GameInstallMode.InGameModManager,
            "manual" or "external" => GameInstallMode.Manual,
            _ => GameInstallMode.Auto
        };
    }
}

/// <summary>
/// Pojedyncza reguła detekcji instalacji gry/moda w pliku JSON (Schema v3).
/// </summary>
public sealed class GameDetectionRule
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "file";

    [JsonPropertyName("packageName")]
    public string PackageName { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("prefix")]
    public string Prefix { get; set; } = string.Empty;

    [JsonPropertyName("extension")]
    public string Extension { get; set; } = string.Empty;

    [JsonPropertyName("requiredFiles")]
    public List<string> RequiredFiles { get; set; } = new();

    [JsonPropertyName("versionRegex")]
    public string VersionRegex { get; set; } = string.Empty;

    [JsonPropertyName("jsonProperty")]
    public string JsonProperty { get; set; } = string.Empty;

    public DetectionRuleType GetParsedType()
    {
        return (Type?.Trim().ToLowerInvariant()) switch
        {
            "apk" => DetectionRuleType.Apk,
            "directory" or "dir" or "folder" => DetectionRuleType.Directory,
            "file_prefix" or "fileprefix" => DetectionRuleType.FilePrefix,
            "version_file" or "versionfile" => DetectionRuleType.VersionFile,
            "lhfxpack" or "pack" => DetectionRuleType.LhfxPack,
            _ => DetectionRuleType.File
        };
    }
}

/// <summary>
/// Sekcja deklaratywnego wykrywania instalacji i wersji lokalnej (<c>detection</c>).
/// </summary>
public sealed class GameDetectionSpec
{
    [JsonPropertyName("matchMode")]
    public string MatchMode { get; set; } = "any";

    [JsonPropertyName("versionSource")]
    public string VersionSource { get; set; } = "auto";

    [JsonPropertyName("rules")]
    public List<GameDetectionRule> Rules { get; set; } = new();

    public DetectionMatchMode GetParsedMatchMode()
    {
        return string.Equals(MatchMode?.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            ? DetectionMatchMode.All
            : DetectionMatchMode.Any;
    }

    public DetectionVersionSource GetParsedVersionSource()
    {
        return (VersionSource?.Trim().ToLowerInvariant()) switch
        {
            "meta" => DetectionVersionSource.Meta,
            "apk" => DetectionVersionSource.Apk,
            "file_name" or "filename" => DetectionVersionSource.FileName,
            "version_file" or "versionfile" => DetectionVersionSource.VersionFile,
            _ => DetectionVersionSource.Auto
        };
    }
}

/// <summary>
/// Reguła usunięcia konkretnego pliku przy odinstalowaniu moda.
/// </summary>
public sealed class GameUninstallFileRule
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;
}

/// <summary>
/// Reguła usunięcia plików o zadanym prefiksie przy odinstalowaniu moda.
/// </summary>
public sealed class GameUninstallPrefixRule
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("prefix")]
    public string Prefix { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;
}

/// <summary>
/// Sekcja deklaratywnego odinstalowania gry/moda (<c>uninstall</c>) z ochroną <c>preservePaths</c>.
/// </summary>
public sealed class GameUninstallSpec
{
    /// <summary>
    /// Czy wywołać systemowe odinstalowanie pakietu APK. Jeśli <c>null</c>, automatycznie <c>true</c> wyłącznie gdy instalacja zawiera krok <c>apk</c>.
    /// </summary>
    [JsonPropertyName("uninstallApk")]
    public bool? UninstallApk { get; set; }

    [JsonPropertyName("removeLocalPack")]
    public bool RemoveLocalPack { get; set; } = true;

    [JsonPropertyName("deleteTrackedFiles")]
    public bool DeleteTrackedFiles { get; set; } = true;

    [JsonPropertyName("deleteFiles")]
    public List<GameUninstallFileRule> DeleteFiles { get; set; } = new();

    [JsonPropertyName("deletePrefixes")]
    public List<GameUninstallPrefixRule> DeletePrefixes { get; set; } = new();

    [JsonPropertyName("deleteFolders")]
    public List<string> DeleteFolders { get; set; } = new();

    /// <summary>
    /// Twarda lista chronionych katalogów/plików (np. <c>["/sdcard/xash"]</c>), których deinstalator nigdy nie usunie.
    /// </summary>
    [JsonPropertyName("preservePaths")]
    public List<string> PreservePaths { get; set; } = new();
}

/// <summary>
/// Konfiguracja specyficzna dla danej platformy (<c>targets.standalone</c>, <c>targets.pcvr</c>, <c>targets.pc</c>).
/// </summary>
public sealed class GamePlatformTargetSpec
{
    [JsonPropertyName("androidPackageName")]
    public string? AndroidPackageName { get; set; }

    [JsonPropertyName("launchAfterInstall")]
    public bool? LaunchAfterInstall { get; set; }

    [JsonPropertyName("detection")]
    public GameDetectionSpec? Detection { get; set; }

    [JsonPropertyName("install")]
    public GameInstallSpec? Install { get; set; }

    [JsonPropertyName("artifacts")]
    public List<GameInstallArtifact>? Artifacts { get; set; }

    [JsonPropertyName("uninstall")]
    public GameUninstallSpec? Uninstall { get; set; }

    /// <summary>
    /// Opcjonalna lista wymaganych katalogów/plików oryginalnej gry (np. <c>["/sdcard/xash/cstrike"]</c>),
    /// sprawdzanych po instalacji APK, aby wyświetlić ostrzeżenie w bibliotece przed uruchomieniem.
    /// </summary>
    [JsonPropertyName("requiredGameDataPaths")]
    public List<string>? RequiredGameDataPaths { get; set; }
}

/// <summary>
/// Rozdział platformowy w Schema v3: Quest używa <see cref="Standalone"/>, a <see cref="Pcvr"/> / <see cref="Pc"/> są bezpiecznie ignorowane na Quest.
/// </summary>
public sealed class GamePlatformTargets
{
    [JsonPropertyName("standalone")]
    public GamePlatformTargetSpec? Standalone { get; set; }

    [JsonPropertyName("pcvr")]
    public JsonElement? Pcvr { get; set; }

    [JsonPropertyName("pc")]
    public JsonElement? Pc { get; set; }
}

/// <summary>
/// Pojedynczy wpis gry/moda z katalogu GitHub lub pliku <c>librehaptics-mod.json</c> (Schema v1, v2 i v3).
/// </summary>
public sealed class GameCatalogEntry
{
    [JsonPropertyName("schemaVersion")]
    public int? SchemaVersion { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = "Community";

    [JsonPropertyName("protocols")]
    public List<string> Protocols { get; set; } = new();

    /// <summary>
    /// Kategorie platformowe (np. <c>["standalone"]</c>, <c>["standalone", "pcvr"]</c>, <c>["pcvr"]</c>).
    /// </summary>
    [JsonPropertyName("categories")]
    public List<string> Categories { get; set; } = new();

    /// <summary>
    /// Opcjonalny URL zewnętrznego manifestu moda w repo (np. <c>librehaptics-mod.json</c>) dla trybu federowanego.
    /// </summary>
    [JsonPropertyName("manifestUrl")]
    public string ManifestUrl { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("packageFileName")]
    public string PackageFileName { get; set; } = string.Empty;

    [JsonPropertyName("androidPackageName")]
    public string AndroidPackageName { get; set; } = string.Empty;

    [JsonPropertyName("launchAfterInstall")]
    public bool LaunchAfterInstall { get; set; }

    [JsonPropertyName("artifacts")]
    public List<GameInstallArtifact> Artifacts { get; set; } = new();

    /// <summary>Płaska sekcja detekcji na root (fallback gdy brak <c>targets.standalone</c>).</summary>
    [JsonPropertyName("detection")]
    public GameDetectionSpec? Detection { get; set; }

    /// <summary>Płaska sekcja instalacji na root (fallback gdy brak <c>targets.standalone</c>).</summary>
    [JsonPropertyName("install")]
    public GameInstallSpec? Install { get; set; }

    /// <summary>Płaska sekcja deinstalacji na root (fallback gdy brak <c>targets.standalone</c>).</summary>
    [JsonPropertyName("uninstall")]
    public GameUninstallSpec? Uninstall { get; set; }

    /// <summary>Płaska lista wymaganych plików/katalogów danych oryginalnej gry (fallback gdy brak w <c>targets.standalone</c>).</summary>
    [JsonPropertyName("requiredGameDataPaths")]
    public List<string> RequiredGameDataPaths { get; set; } = new();

    /// <summary>
    /// Zwraca listę wymaganych ścieżek danych oryginalnej gry dla bieżącego targetu standalone.
    /// </summary>
    public IReadOnlyList<string> GetEffectiveRequiredGameDataPaths()
    {
        var source = Targets?.Standalone?.RequiredGameDataPaths is { Count: > 0 } targetPaths
            ? targetPaths
            : RequiredGameDataPaths;

        if (source == null || source.Count == 0)
            return Array.Empty<string>();

        return source
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Opcjonalny podział platformowy (<c>targets.standalone</c>, <c>targets.pcvr</c>, <c>targets.pc</c>).</summary>
    [JsonPropertyName("targets")]
    public GamePlatformTargets? Targets { get; set; }

    /// <summary>
    /// Określa, czy wpis dotyczy platformy Meta Quest Standalone.
    /// Wpisy zawierające wyłącznie <c>targets.pcvr</c>/<c>targets.pc</c> (lub kategorie bez <c>standalone</c>/<c>quest</c>) są odfiltrowywane na Quest.
    /// </summary>
    public bool IsApplicableToStandalone()
    {
        if (Targets?.Standalone != null)
            return true;

        bool hasNonStandaloneTargets = (Targets?.Pcvr is { ValueKind: JsonValueKind.Object }) ||
                                       (Targets?.Pc is { ValueKind: JsonValueKind.Object });

        bool hasRootStandaloneConfig =
            (Install?.Steps is { Count: > 0 }) ||
            (Artifacts is { Count: > 0 }) ||
            !string.IsNullOrWhiteSpace(DownloadUrl) ||
            !string.IsNullOrWhiteSpace(PackageFileName) ||
            !string.IsNullOrWhiteSpace(AndroidPackageName) ||
            Detection != null;

        if (Categories is { Count: > 0 })
        {
            bool explicitlyStandalone = Categories.Any(c =>
                string.Equals(c?.Trim(), "standalone", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c?.Trim(), "quest", StringComparison.OrdinalIgnoreCase));
            if (explicitlyStandalone)
                return true;

            bool explicitlyPcOnly = Categories.Any(c =>
                string.Equals(c?.Trim(), "pcvr", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c?.Trim(), "pc", StringComparison.OrdinalIgnoreCase));
            if (explicitlyPcOnly && !hasRootStandaloneConfig)
                return false;
        }

        if (hasNonStandaloneTargets && !hasRootStandaloneConfig)
            return false;

        return true;
    }

    public string GetEffectiveAndroidPackageName()
    {
        if (!string.IsNullOrWhiteSpace(Targets?.Standalone?.AndroidPackageName))
            return Targets.Standalone.AndroidPackageName.Trim();
        return AndroidPackageName?.Trim() ?? string.Empty;
    }

    public bool GetEffectiveLaunchAfterInstall()
        => Targets?.Standalone?.LaunchAfterInstall ?? LaunchAfterInstall;

    /// <summary>
    /// Zwraca efektywną sekcję <c>install</c> (<c>targets.standalone.install</c> z fallbackiem do root <c>install</c>).
    /// </summary>
    public GameInstallSpec? GetEffectiveInstallSpec()
        => Targets?.Standalone?.Install ?? Install;

    /// <summary>
    /// Zwraca tryb instalacji dla bieżącego targetu Quest Standalone.
    /// </summary>
    public GameInstallMode GetEffectiveInstallMode()
        => GetEffectiveInstallSpec()?.GetParsedMode() ?? GameInstallMode.Auto;

    /// <summary>
    /// Czy gra/mod jest instalowany poza Player Lite (np. przez wbudowany Mod Manager w grze lub ręcznie).
    /// </summary>
    public bool IsExternalInstall()
        => GetEffectiveInstallMode() != GameInstallMode.Auto;

    /// <summary>
    /// Zwraca tekst instrukcji instalacji z <c>install.instructions</c>.
    /// </summary>
    public string GetEffectiveInstallInstructions()
        => GetEffectiveInstallSpec()?.Instructions?.Trim() ?? string.Empty;

    /// <summary>
    /// Zwraca etykietę odznaki dla trybu zewnętrznego (np. <c>"IN-GAME MOD"</c> lub <c>"MANUAL"</c>).
    /// </summary>
    public string GetEffectiveInstallBadge()
    {
        string? custom = GetEffectiveInstallSpec()?.Badge?.Trim();
        if (!string.IsNullOrWhiteSpace(custom))
            return custom;

        return GetEffectiveInstallMode() switch
        {
            GameInstallMode.InGameModManager => "IN-GAME MOD",
            GameInstallMode.Manual => "MANUAL",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Zwraca listę kroków/artefaktów instalacyjnych dla platformy Quest Standalone w kolejności priorytetów:
    /// <c>targets.standalone.install.steps</c> → <c>targets.standalone.artifacts</c> → <c>install.steps</c> → <c>artifacts</c> → syntetyczny v1 <c>lhfxpack</c>.
    /// Dla trybu zewnętrznego (<see cref="IsExternalInstall"/>) bez zdefiniowanych kroków zwraca pustą listę.
    /// </summary>
    public IReadOnlyList<GameInstallArtifact> GetEffectiveArtifacts()
    {
        if (Targets?.Standalone?.Install?.Steps is { Count: > 0 } targetSteps)
            return targetSteps;

        if (Targets?.Standalone?.Artifacts is { Count: > 0 } targetArtifacts)
            return targetArtifacts;

        if (Install?.Steps is { Count: > 0 } rootSteps)
            return rootSteps;

        if (Artifacts is { Count: > 0 })
            return Artifacts;

        if (IsExternalInstall())
            return Array.Empty<GameInstallArtifact>();

        string safeId = SanitizeFileName(Id);
        string fileName = string.IsNullOrWhiteSpace(PackageFileName)
            ? $"{safeId}.lhfxpack"
            : PackageFileName;

        return
        [
            new GameInstallArtifact
            {
                Kind = "lhfxpack",
                FileName = fileName,
                DownloadUrl = DownloadUrl ?? string.Empty,
                AutoActivate = true
            }
        ];
    }

    /// <summary>
    /// Zwraca efektywną specyfikację detekcji (<c>targets.standalone.detection</c> → <c>detection</c> → automatyczna synteza z kroków <c>install</c>).
    /// </summary>
    public GameDetectionSpec GetEffectiveDetectionSpec()
    {
        if (Targets?.Standalone?.Detection is { Rules.Count: > 0 } targetDetection)
            return targetDetection;

        if (Detection is { Rules.Count: > 0 })
            return Detection;

        var synthesized = new GameDetectionSpec
        {
            MatchMode = Targets?.Standalone?.Detection?.MatchMode ?? Detection?.MatchMode ?? "any",
            VersionSource = Targets?.Standalone?.Detection?.VersionSource ?? Detection?.VersionSource ?? "auto"
        };

        var artifacts = GetEffectiveArtifacts();
        string pkg = GetEffectiveAndroidPackageName();

        foreach (var artifact in artifacts)
        {
            var kind = artifact.GetParsedKind();
            string targetPath = artifact.GetEffectiveTargetPath();

            if (kind == GameArtifactKind.Apk && !string.IsNullOrWhiteSpace(pkg))
            {
                synthesized.Rules.Add(new GameDetectionRule
                {
                    Type = "apk",
                    PackageName = pkg
                });
            }
            else if (kind is GameArtifactKind.ModFile or GameArtifactKind.ModZip)
            {
                if (!string.IsNullOrWhiteSpace(artifact.ReplacePrefix))
                {
                    synthesized.Rules.Add(new GameDetectionRule
                    {
                        Type = "file_prefix",
                        Path = targetPath,
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        Prefix = artifact.ReplacePrefix,
                        Extension = Path.GetExtension(artifact.FileName)
                    });
                }
                else if (!string.IsNullOrWhiteSpace(artifact.FileName) && kind == GameArtifactKind.ModFile)
                {
                    synthesized.Rules.Add(new GameDetectionRule
                    {
                        Type = "file",
                        Path = targetPath,
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        FileName = artifact.FileName
                    });
                }

                if (artifact.WriteVersionMarker && !string.IsNullOrWhiteSpace(Id))
                {
                    synthesized.Rules.Add(new GameDetectionRule
                    {
                        Type = "version_file",
                        Path = targetPath,
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        FileName = GetVersionMarkerFileName(Id)
                    });
                }
            }
        }

        if (synthesized.Rules.Count == 0)
        {
            var packArtifact = artifacts.FirstOrDefault(a => a.GetParsedKind() == GameArtifactKind.LhfxPack);
            string packFile = !string.IsNullOrWhiteSpace(packArtifact?.FileName)
                ? packArtifact.FileName
                : (!string.IsNullOrWhiteSpace(PackageFileName)
                    ? PackageFileName
                    : $"{SanitizeFileName(Id)}.lhfxpack");

            synthesized.Rules.Add(new GameDetectionRule
            {
                Type = "lhfxpack",
                FileName = packFile
            });
        }

        return synthesized;
    }

    /// <summary>
    /// Zwraca efektywną specyfikację deinstalacji (<c>targets.standalone.uninstall</c> → <c>uninstall</c> → automatyczna synteza z kroków <c>install</c>).
    /// </summary>
    public GameUninstallSpec GetEffectiveUninstallSpec()
    {
        var raw = Targets?.Standalone?.Uninstall ?? Uninstall;
        var artifacts = GetEffectiveArtifacts();
        bool installsApk = artifacts.Any(a => a.GetParsedKind() == GameArtifactKind.Apk);

        var spec = new GameUninstallSpec
        {
            UninstallApk = raw?.UninstallApk ?? installsApk,
            RemoveLocalPack = raw?.RemoveLocalPack ?? true,
            DeleteTrackedFiles = raw?.DeleteTrackedFiles ?? true,
            DeleteFiles = raw?.DeleteFiles != null ? new List<GameUninstallFileRule>(raw.DeleteFiles) : new(),
            DeletePrefixes = raw?.DeletePrefixes != null ? new List<GameUninstallPrefixRule>(raw.DeletePrefixes) : new(),
            DeleteFolders = raw?.DeleteFolders != null ? new List<string>(raw.DeleteFolders) : new(),
            PreservePaths = raw?.PreservePaths != null ? new List<string>(raw.PreservePaths) : new()
        };

        // Jeśli autor nie podał ręcznych reguł deletePrefixes, wygeneruj je z kroków mod_file/mod_zip z replacePrefix
        if (spec.DeletePrefixes.Count == 0)
        {
            foreach (var artifact in artifacts)
            {
                if (artifact.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip &&
                    !string.IsNullOrWhiteSpace(artifact.ReplacePrefix))
                {
                    spec.DeletePrefixes.Add(new GameUninstallPrefixRule
                    {
                        Path = artifact.GetEffectiveTargetPath(),
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        Prefix = artifact.ReplacePrefix
                    });
                }
            }
        }

        return spec;
    }

    public bool RequiresSignatureMismatchUninstallNotice()
    {
        return GetEffectiveArtifacts().Any(a =>
            a.GetParsedKind() == GameArtifactKind.Apk && a.RequiresUninstallOnSignatureMismatch);
    }

    public bool UsesModFoldersOrSaf()
    {
        if (IsExternalInstall())
            return false;

        if (GetEffectiveArtifacts().Any(a => a.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip))
            return true;

        var detection = GetEffectiveDetectionSpec();
        return detection.Rules.Any(r =>
            r.GetParsedType() is DetectionRuleType.File or DetectionRuleType.FilePrefix or DetectionRuleType.VersionFile
            && !string.IsNullOrWhiteSpace(r.SafRelativeSubPath));
    }

    public static string GetVersionMarkerFileName(string gameId)
        => $".lh_mod_{SanitizeFileName(gameId)}.version";

    public static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "game_pack";
        var chars = raw.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
        return new string(chars).ToLowerInvariant();
    }

    /// <summary>
    /// Zwraca bezpieczną pojedynczą nazwę pliku (bez ścieżek, <c>..</c> ani separatorów katalogów).
    /// </summary>
    public static string SanitizeSingleFileName(string? raw, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            string normalized = raw.Trim().Replace('\\', '/');
            string fileName = Path.GetFileName(normalized);
            if (!string.IsNullOrWhiteSpace(fileName) &&
                fileName != "." &&
                fileName != ".." &&
                !fileName.Contains('/') &&
                !fileName.Contains('\\'))
            {
                return fileName;
            }
        }
        return fallback;
    }

    /// <summary>
    /// Rozwiązuje względne adresy URL w krokach instalacyjnych oraz <see cref="ManifestUrl"/> względem adresu <paramref name="baseManifestUrl"/>.
    /// </summary>
    public void ResolveRelativeUrls(string? baseManifestUrl)
    {
        if (string.IsNullOrWhiteSpace(baseManifestUrl) ||
            !Uri.TryCreate(baseManifestUrl.Trim(), UriKind.Absolute, out var baseUri))
        {
            return;
        }

        ManifestUrl = ResolveSingleUrl(baseUri, ManifestUrl);
        DownloadUrl = ResolveSingleUrl(baseUri, DownloadUrl);

        static void ResolveList(Uri b, IEnumerable<GameInstallArtifact>? list)
        {
            if (list == null) return;
            foreach (var a in list)
            {
                a.DownloadUrl = ResolveSingleUrl(b, a.DownloadUrl);
            }
        }

        ResolveList(baseUri, Artifacts);
        ResolveList(baseUri, Install?.Steps);
        ResolveList(baseUri, Targets?.Standalone?.Install?.Steps);
        ResolveList(baseUri, Targets?.Standalone?.Artifacts);
    }

    private static string ResolveSingleUrl(Uri baseUri, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        string trimmed = rawUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out _)) return trimmed;
        return Uri.TryCreate(baseUri, trimmed, out var combined) ? combined.AbsoluteUri : trimmed;
    }
}

/// <summary>
/// Koperta pliku JSON katalogu gier w repozytorium GitHub (<c>standalone-games.json</c> / <c>quest-games.json</c>)
/// lub pojedynczy manifest moda (<c>librehaptics-mod.json</c>). Obsługuje Schema v1, v2 i v3.
/// </summary>
public sealed class GameCatalogEnvelope
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 3;

    [JsonPropertyName("games")]
    public List<GameCatalogEntry> Games { get; set; } = new();

    public static List<GameCatalogEntry> ParseCatalogJson(string json, string? sourceUrl = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<GameCatalogEntry>();
        string trimmed = json.TrimStart();

        if (trimmed.StartsWith('['))
        {
            var list = JsonSerializer.Deserialize<List<GameCatalogEntry>>(trimmed, JsonOptions) ?? new List<GameCatalogEntry>();
            foreach (var e in list) e.ResolveRelativeUrls(sourceUrl);
            return list;
        }

        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new List<GameCatalogEntry>();

        if (doc.RootElement.TryGetProperty("games", out var gamesEl) && gamesEl.ValueKind == JsonValueKind.Array)
        {
            var envelope = JsonSerializer.Deserialize<GameCatalogEnvelope>(trimmed, JsonOptions);
            var entries = envelope?.Games ?? new List<GameCatalogEntry>();
            foreach (var e in entries) e.ResolveRelativeUrls(sourceUrl);
            return entries;
        }

        // Pojedynczy plik manifestu moda (librehaptics-mod.json) podany bezpośrednio jako URL katalogu
        if (doc.RootElement.TryGetProperty("id", out _))
        {
            var single = JsonSerializer.Deserialize<GameCatalogEntry>(trimmed, JsonOptions);
            if (single != null && !string.IsNullOrWhiteSpace(single.Id))
            {
                single.ResolveRelativeUrls(sourceUrl);
                return [single];
            }
        }

        return new List<GameCatalogEntry>();
    }

    public static GameCatalogEntry? ParseSingleManifestJson(string json, string? manifestUrl = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var entry = JsonSerializer.Deserialize<GameCatalogEntry>(json, JsonOptions);
        if (entry == null) return null;
        entry.ResolveRelativeUrls(manifestUrl);
        return entry;
    }
}

/// <summary>
/// Lokalny plik metadanych zainstalowanego zestawu gry/moda.
/// </summary>
public sealed class InstalledGameMeta
{
    public string Id { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string LocalPackPath { get; set; } = string.Empty;
    public string InstalledTargetFolder { get; set; } = string.Empty;
    public List<string> InstalledArtifactFiles { get; set; } = new();
    public string InstalledApkVersion { get; set; } = string.Empty;
    public DateTime InstalledUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Wynik pojedynczej reguły detekcji zwrócony ze skanu urządzenia (PackageManager / FS / SAF).
/// </summary>
public sealed record RuleMatchResult(
    DetectionRuleType RuleType,
    bool Matched,
    string? ExtractedVersion = null,
    string? MatchedLocation = null);

/// <summary>
/// Migawka stanu instalacji jednej gry z dysku / SAF / PackageManager przekazywana do czystego ewaluatora.
/// </summary>
public sealed record GameInstallDetectionSnapshot(
    InstalledGameMeta? Meta,
    bool MetaPackExists,
    bool AnyTrackedArtifactExists,
    string? SystemApkVersion,
    IReadOnlyList<RuleMatchResult> RuleResults,
    bool StorageAccessRestricted = false);

/// <summary>
/// Końcowa ocena stanu gry/moda po połączeniu reguł JSON, wersji SemVer i stanu plików.
/// </summary>
public sealed record GameInstallEvaluation(
    GameDownloadStatus Status,
    bool IsInstalled,
    string EffectiveInstalledVersion,
    string DetectionSummary,
    bool StorageAccessRestricted,
    IReadOnlyList<string>? MissingGameDataPaths = null);
