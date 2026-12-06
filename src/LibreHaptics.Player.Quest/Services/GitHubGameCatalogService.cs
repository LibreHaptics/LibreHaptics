using System.Net.Http;
using System.Text.Json;
using Android.Content;
using Android.Util;
using LibreHaptics.Player.Quest.Models;

namespace LibreHaptics.Player.Quest.Services;

/// <summary>
/// Result of loading the game catalog from GitHub (or URL-matched offline cache).
/// </summary>
public sealed record GameCatalogLoadResult(
    IReadOnlyList<GameCatalogEntry> Entries,
    bool FromGitHub,
    bool FromCache,
    string SourceInfo,
    string? ErrorDetail = null);

/// <summary>
/// Modular service syncing the game catalog from GitHub (<c>LibreHaptics-Catalog</c> — Schema v1, v2 and v3).
/// Primary mode: inline catalog entries pointing to GitHub Releases (1 HTTP request);
/// secondary mode: federated <c>manifestUrl</c> with max 4 concurrent requests and URL-bound local cache.
/// Never falls back to hardcoded sample games when the repository is unavailable.
/// </summary>
public sealed class GitHubGameCatalogService
{
    private const string LogTag = "LH.Catalog";
    private const int MaxConcurrentManifestFetches = 4;

    private sealed record CatalogCacheEnvelope(string SourceUrl, string RawJson);

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromMinutes(3)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    static GitHubGameCatalogService()
    {
        SharedHttp.DefaultRequestHeaders.UserAgent.ParseAdd("LibreHapticsPlayerLite-Quest/0.5.1");
    }

    public static void ClearCache(Context? context)
    {
        string? filesRoot = context?.FilesDir?.AbsolutePath;
        if (string.IsNullOrEmpty(filesRoot)) return;

        string cachePath = Path.Combine(filesRoot, "game_catalog_cache.json");
        try
        {
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
        catch
        {
        }

        string manifestCacheDir = Path.Combine(filesRoot, "manifest_cache");
        try
        {
            if (Directory.Exists(manifestCacheDir))
                Directory.Delete(manifestCacheDir, recursive: true);
        }
        catch
        {
        }
    }

    public async Task<GameCatalogLoadResult> LoadCatalogAsync(Context? context, string catalogUrl, CancellationToken ct = default)
    {
        string trimmedUrl = catalogUrl?.Trim() ?? string.Empty;
        string? filesRoot = context?.FilesDir?.AbsolutePath;
        string? cachePath = filesRoot != null
            ? Path.Combine(filesRoot, "game_catalog_cache.json")
            : null;
        string? manifestCacheDir = filesRoot != null
            ? Path.Combine(filesRoot, "manifest_cache")
            : null;

        if (string.IsNullOrWhiteSpace(trimmedUrl))
        {
            return new GameCatalogLoadResult(
                Array.Empty<GameCatalogEntry>(),
                FromGitHub: false,
                FromCache: false,
                SourceInfo: "Repository URL not configured",
                ErrorDetail: "Configure a GitHub catalog URL (LibreHaptics-Catalog) or mod manifest URL in Settings.");
        }

        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new GameCatalogLoadResult(
                Array.Empty<GameCatalogEntry>(),
                FromGitHub: false,
                FromCache: false,
                SourceInfo: "Invalid repository URL",
                ErrorDetail: $"Invalid URL: '{trimmedUrl}'. Expected an HTTP/HTTPS link to standalone-games.json or librehaptics-mod.json.");
        }

        string? fetchError = null;

        // 1. Fetch fresh catalog from GitHub (primary mode: 1 HTTP request for standalone-games.json / quest-games.json)
        try
        {
            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchCts.CancelAfter(TimeSpan.FromSeconds(8));

            using var response = await SharedHttp.GetAsync(uri, fetchCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                fetchError = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                Log.Debug(LogTag, $"GitHub catalog unavailable ({uri}): {fetchError}");
            }
            else
            {
                string json = await response.Content.ReadAsStringAsync(fetchCts.Token).ConfigureAwait(false);
                var parsed = ParseCatalogJson(json, uri.AbsoluteUri);
                if (parsed.Count > 0)
                {
                    if (!string.IsNullOrEmpty(cachePath))
                    {
                        try
                        {
                            string wrapped = JsonSerializer.Serialize(new CatalogCacheEnvelope(uri.AbsoluteUri, json), JsonOptions);
                            await File.WriteAllTextAsync(cachePath, wrapped, ct).ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }

                    var resolved = await ResolveRemoteManifestsAsync(parsed, manifestCacheDir, ct).ConfigureAwait(false);
                    var standaloneOnly = FilterForStandalone(resolved);
                    return new GameCatalogLoadResult(
                        standaloneOnly,
                        FromGitHub: true,
                        FromCache: false,
                        SourceInfo: $"GitHub ({standaloneOnly.Count} games)");
                }

                fetchError = "Catalog JSON is empty or contains no valid game entries.";
            }
        }
        catch (TaskCanceledException)
        {
            fetchError = "Connection timed out while reaching GitHub.";
            Log.Debug(LogTag, $"GitHub catalog timeout ({uri})");
        }
        catch (HttpRequestException ex)
        {
            fetchError = $"Network error: {ex.Message}";
            Log.Debug(LogTag, $"GitHub catalog network error ({uri}): {ex.Message}");
        }
        catch (JsonException ex)
        {
            fetchError = $"Invalid catalog JSON: {ex.Message}";
            Log.Debug(LogTag, $"GitHub catalog JSON error ({uri}): {ex.Message}");
        }
        catch (Exception ex)
        {
            fetchError = ex.Message;
            Log.Debug(LogTag, $"GitHub catalog error ({uri}): {ex.Message}");
        }

        // 2. Fallback to local cache ONLY if it belongs to the exact same configured catalog URL
        if (!string.IsNullOrEmpty(cachePath) && File.Exists(cachePath))
        {
            try
            {
                string cachedRaw = await File.ReadAllTextAsync(cachePath, ct).ConfigureAwait(false);
                var cacheEnvelope = JsonSerializer.Deserialize<CatalogCacheEnvelope>(cachedRaw, JsonOptions);
                if (cacheEnvelope != null &&
                    !string.IsNullOrWhiteSpace(cacheEnvelope.RawJson) &&
                    string.Equals(cacheEnvelope.SourceUrl, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
                {
                    var cached = ParseCatalogJson(cacheEnvelope.RawJson, uri.AbsoluteUri);
                    if (cached.Count > 0)
                    {
                        var resolved = await ResolveRemoteManifestsAsync(cached, manifestCacheDir, ct, offlineOnly: true).ConfigureAwait(false);
                        var standaloneOnly = FilterForStandalone(resolved);
                        return new GameCatalogLoadResult(
                            standaloneOnly,
                            FromGitHub: false,
                            FromCache: true,
                            SourceInfo: $"Offline cache ({standaloneOnly.Count} games) — GitHub unreachable",
                            ErrorDetail: fetchError);
                    }
                }
            }
            catch
            {
            }
        }

        // 3. No hardcoded sample fallback — report clean empty state
        return new GameCatalogLoadResult(
            Array.Empty<GameCatalogEntry>(),
            FromGitHub: false,
            FromCache: false,
            SourceInfo: $"Repository unavailable ({fetchError ?? "unreachable"})",
            ErrorDetail: $"Could not load catalog from {uri.AbsoluteUri} ({fetchError ?? "unreachable"}). Check your connection or update the URL in Settings.");
    }

    public static List<GameCatalogEntry> ParseCatalogJson(string json, string? sourceUrl = null)
        => GameCatalogEnvelope.ParseCatalogJson(json, sourceUrl);

    /// <summary>
    /// Secondary federated mode: resolves remote <c>manifestUrl</c> entries in parallel (max 4 concurrent HTTP requests)
    /// with per-mod offline cache fallback.
    /// </summary>
    private static async Task<List<GameCatalogEntry>> ResolveRemoteManifestsAsync(
        List<GameCatalogEntry> rawEntries,
        string? manifestCacheDir,
        CancellationToken ct,
        bool offlineOnly = false)
    {
        bool anyManifestUrls = rawEntries.Any(e => !string.IsNullOrWhiteSpace(e.ManifestUrl));
        if (!anyManifestUrls)
            return rawEntries;

        if (!string.IsNullOrEmpty(manifestCacheDir))
        {
            try { Directory.CreateDirectory(manifestCacheDir); } catch { }
        }

        using var throttle = new SemaphoreSlim(MaxConcurrentManifestFetches, MaxConcurrentManifestFetches);
        var tasks = rawEntries.Select(async entry =>
        {
            if (string.IsNullOrWhiteSpace(entry.ManifestUrl))
                return entry;

            string trimmedManifestUrl = entry.ManifestUrl.Trim();
            string cacheKey = !string.IsNullOrWhiteSpace(entry.Id)
                ? GameCatalogEntry.SanitizeFileName(entry.Id)
                : $"manifest_{unchecked((uint)trimmedManifestUrl.GetHashCode()):x8}";
            string? perModCache = !string.IsNullOrEmpty(manifestCacheDir)
                ? Path.Combine(manifestCacheDir, $"{cacheKey}.json")
                : null;

            await throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!offlineOnly &&
                    Uri.TryCreate(trimmedManifestUrl, UriKind.Absolute, out var manifestUri) &&
                    (manifestUri.Scheme == Uri.UriSchemeHttp || manifestUri.Scheme == Uri.UriSchemeHttps))
                {
                    try
                    {
                        using var perCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        perCts.CancelAfter(TimeSpan.FromSeconds(6));

                        string manifestJson = await SharedHttp.GetStringAsync(manifestUri, perCts.Token).ConfigureAwait(false);
                        var parsedManifest = GameCatalogEnvelope.ParseSingleManifestJson(manifestJson, manifestUri.AbsoluteUri);
                        if (parsedManifest != null)
                        {
                            if (!string.IsNullOrEmpty(perModCache))
                            {
                                try
                                {
                                    string wrapped = JsonSerializer.Serialize(new CatalogCacheEnvelope(manifestUri.AbsoluteUri, manifestJson), JsonOptions);
                                    await File.WriteAllTextAsync(perModCache, wrapped, ct).ConfigureAwait(false);
                                }
                                catch
                                {
                                }
                            }
                            return MergeCatalogFallback(entry, parsedManifest);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Debug(LogTag, $"Failed to fetch manifestUrl for '{entry.Id}': {ex.Message}");
                    }
                }

                if (!string.IsNullOrEmpty(perModCache) && File.Exists(perModCache))
                {
                    try
                    {
                        string cachedRaw = await File.ReadAllTextAsync(perModCache, ct).ConfigureAwait(false);
                        var env = JsonSerializer.Deserialize<CatalogCacheEnvelope>(cachedRaw, JsonOptions);
                        if (env != null &&
                            !string.IsNullOrWhiteSpace(env.RawJson) &&
                            string.Equals(env.SourceUrl, trimmedManifestUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            var cachedManifest = GameCatalogEnvelope.ParseSingleManifestJson(env.RawJson, trimmedManifestUrl);
                            if (cachedManifest != null)
                                return MergeCatalogFallback(entry, cachedManifest);
                        }
                    }
                    catch
                    {
                    }
                }

                return entry;
            }
            finally
            {
                throttle.Release();
            }
        });

        var resolved = await Task.WhenAll(tasks).ConfigureAwait(false);
        return resolved.ToList();
    }

    private static GameCatalogEntry MergeCatalogFallback(GameCatalogEntry indexEntry, GameCatalogEntry remoteManifest)
    {
        if (string.IsNullOrWhiteSpace(remoteManifest.Id))
            remoteManifest.Id = indexEntry.Id;
        if (string.IsNullOrWhiteSpace(remoteManifest.Name))
            remoteManifest.Name = indexEntry.Name;
        if (string.IsNullOrWhiteSpace(remoteManifest.ManifestUrl))
            remoteManifest.ManifestUrl = indexEntry.ManifestUrl;
        if (remoteManifest.Categories.Count == 0 && indexEntry.Categories.Count > 0)
            remoteManifest.Categories = new List<string>(indexEntry.Categories);
        return remoteManifest;
    }

    private static List<GameCatalogEntry> FilterForStandalone(IEnumerable<GameCatalogEntry> entries)
        => entries.Where(e => e.IsApplicableToStandalone()).ToList();

    public static string GetPacksStorageDir(Context? context, string configuredDir)
    {
        string baseFallback = context?.FilesDir?.AbsolutePath
                           ?? context?.CacheDir?.AbsolutePath
                           ?? Path.GetTempPath();
        string internalPacks = Path.Combine(baseFallback, "packs");
        try
        {
            Directory.CreateDirectory(internalPacks);
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(configuredDir))
        {
            try
            {
                Directory.CreateDirectory(configuredDir);
                return configuredDir;
            }
            catch
            {
                if (Directory.Exists(configuredDir))
                    return configuredDir;
            }
        }

        return internalPacks;
    }

    public static string GetMetaFilePath(Context? context, string packsDir, string gameId)
    {
        string storageDir = GetPacksStorageDir(context, packsDir);
        string safeId = GameCatalogEntry.SanitizeFileName(gameId);
        return Path.Combine(storageDir, $"{safeId}.meta.json");
    }

    public static string GetTempDownloadDir(Context? context)
    {
        string cacheRoot = context?.CacheDir?.AbsolutePath ?? Path.GetTempPath();
        string dir = Path.Combine(cacheRoot, "lh_installer_tmp");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static InstalledGameMeta? ReadInstalledMeta(Context? context, string packsDir, GameCatalogEntry entry)
    {
        string storageDir = GetPacksStorageDir(context, packsDir);
        string metaPath = Path.Combine(storageDir, $"{GameCatalogEntry.SanitizeFileName(entry.Id)}.meta.json");
        if (File.Exists(metaPath))
        {
            try
            {
                string json = File.ReadAllText(metaPath);
                var meta = JsonSerializer.Deserialize<InstalledGameMeta>(json, JsonOptions);
                if (meta != null) return meta;
            }
            catch
            {
            }
        }

        string defaultFileName = $"{GameCatalogEntry.SanitizeFileName(entry.Id)}.lhfxpack";
        string fileName = GameCatalogEntry.SanitizeSingleFileName(entry.PackageFileName, defaultFileName);
        string directPack = Path.Combine(storageDir, fileName);
        if (File.Exists(directPack))
        {
            return new InstalledGameMeta
            {
                Id = entry.Id,
                Version = "1.0.0",
                LocalPackPath = directPack
            };
        }

        foreach (var packStep in entry.GetEffectiveArtifacts().Where(a => a.GetParsedKind() == GameArtifactKind.LhfxPack))
        {
            string stepFile = GameCatalogEntry.SanitizeSingleFileName(packStep.FileName, string.Empty);
            if (string.IsNullOrEmpty(stepFile)) continue;
            string stepPath = Path.Combine(storageDir, stepFile);
            if (File.Exists(stepPath))
            {
                return new InstalledGameMeta
                {
                    Id = entry.Id,
                    Version = "1.0.0",
                    LocalPackPath = stepPath
                };
            }
        }

        return null;
    }

    public static (InstalledGameMeta? Meta, string? SystemApkVersion, GameInstallEvaluation Evaluation) InspectAndEvaluateGame(
        Context? context,
        string packsDir,
        GameCatalogEntry entry,
        string? configuredFolder)
    {
        string storageDir = GetPacksStorageDir(context, packsDir);
        var meta = ReadInstalledMeta(context, packsDir, entry);
        string? systemApkVer = AndroidApkInstallerService.TryGetInstalledVersion(context, entry.GetEffectiveAndroidPackageName());
        var snapshot = AndroidModStorageService.InspectGameDetection(
            context,
            storageDir,
            entry,
            meta,
            configuredFolder,
            systemApkVer);
        var evaluation = GameInstallEvaluator.Evaluate(entry, snapshot);

        if (evaluation.IsInstalled)
        {
            var missingData = GameInstallEvaluator.FindMissingGameDataPaths(entry);
            if (missingData.Count > 0)
            {
                evaluation = evaluation with { MissingGameDataPaths = missingData };
            }

            Log.Info(
                LogTag,
                $"Detected '{entry.Id}': status={evaluation.Status}, installedVer='{evaluation.EffectiveInstalledVersion}', remoteVer='{entry.Version}', summary='{evaluation.DetectionSummary}'");
        }

        return (meta, systemApkVer, evaluation);
    }

    public static GameDownloadStatus ComputeStatus(GameCatalogEntry entry, InstalledGameMeta? installed)
    {
        if (installed == null)
            return GameDownloadStatus.NotDownloaded;

        bool hasPack = !string.IsNullOrWhiteSpace(installed.LocalPackPath) && File.Exists(installed.LocalPackPath);
        bool hasModArtifacts = installed.InstalledArtifactFiles is { Count: > 0 };
        var snapshot = new GameInstallDetectionSnapshot(
            installed,
            MetaPackExists: hasPack,
            AnyTrackedArtifactExists: hasModArtifacts,
            SystemApkVersion: installed.InstalledApkVersion,
            RuleResults: Array.Empty<RuleMatchResult>());

        return GameInstallEvaluator.Evaluate(entry, snapshot).Status;
    }

    public async Task DownloadFileStreamingAsync(
        string url,
        string destinationPath,
        string? expectedSha256,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new ArgumentException($"Invalid download URL: {url}", nameof(url));

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string tempPart = destinationPath + ".part";
        if (File.Exists(tempPart))
        {
            try { File.Delete(tempPart); } catch { }
        }

        try
        {
            using var response = await SharedHttp
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var fileStream = new FileStream(
                tempPart,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true))
            {
                byte[] buffer = new byte[65536];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalRead += bytesRead;

                    if (totalBytes is > 0)
                    {
                        double pct = Math.Clamp(totalRead * 100.0 / totalBytes.Value, 0.0, 100.0);
                        progress?.Report(pct);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                bool valid = await ModArchiveExtractor.VerifySha256Async(tempPart, expectedSha256, ct).ConfigureAwait(false);
                if (!valid)
                {
                    throw new InvalidDataException($"SHA-256 checksum mismatch for '{Path.GetFileName(destinationPath)}'.");
                }
            }

            progress?.Report(100.0);
            File.Move(tempPart, destinationPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPart)) File.Delete(tempPart); } catch { }
            throw;
        }
    }

    public async Task SaveInstalledMetaAsync(
        Context? context,
        string packsDir,
        InstalledGameMeta meta,
        CancellationToken ct = default)
    {
        meta.InstalledUtc = DateTime.UtcNow;
        string metaPath = GetMetaFilePath(context, packsDir, meta.Id);
        string? parent = Path.GetDirectoryName(metaPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
        string tmpPath = $"{metaPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, JsonSerializer.Serialize(meta, JsonOptions), ct).ConfigureAwait(false);
            File.Move(tmpPath, metaPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static void RemoveLocalPackAndMeta(Context? context, string packsDir, GameCatalogEntry entry, bool removeLocalPack)
    {
        string storageDir = GetPacksStorageDir(context, packsDir);
        string metaPath = Path.Combine(storageDir, $"{GameCatalogEntry.SanitizeFileName(entry.Id)}.meta.json");

        var installed = ReadInstalledMeta(context, packsDir, entry);
        if (removeLocalPack)
        {
            if (installed != null && !string.IsNullOrWhiteSpace(installed.LocalPackPath) && File.Exists(installed.LocalPackPath))
            {
                try { File.Delete(installed.LocalPackPath); } catch { }
            }

            foreach (var packStep in entry.GetEffectiveArtifacts().Where(a => a.GetParsedKind() == GameArtifactKind.LhfxPack))
            {
                string safeFile = GameCatalogEntry.SanitizeSingleFileName(packStep.FileName, string.Empty);
                if (!string.IsNullOrEmpty(safeFile))
                {
                    string candidate = Path.Combine(storageDir, safeFile);
                    if (File.Exists(candidate))
                    {
                        try { File.Delete(candidate); } catch { }
                    }
                }
            }
        }

        if (File.Exists(metaPath))
        {
            try { File.Delete(metaPath); } catch { }
        }
    }
}
