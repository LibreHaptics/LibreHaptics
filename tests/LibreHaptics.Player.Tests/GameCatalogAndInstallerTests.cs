using System.IO.Compression;
using System.Text;
using LibreHaptics.Player.Quest.Models;
using LibreHaptics.Player.Quest.Services;

namespace LibreHaptics.Player.Tests;

public sealed class GameCatalogAndInstallerTests
{
    [Fact]
    public void SchemaV1Json_ParsesAndSynthesizesEffectiveLhfxPackArtifact()
    {
        const string legacyJson = """
        {
          "schemaVersion": 1,
          "games": [
            {
              "id": "beat_saber_quest",
              "name": "Beat Saber (Quest)",
              "version": "1.0.4",
              "author": "Community",
              "protocols": ["bHaptics", "TrueGear"],
              "downloadUrl": "https://example.com/packs/beatsaber.lhfxpack",
              "packageFileName": "beatsaber.lhfxpack"
            }
          ]
        }
        """;

        var entries = GameCatalogEnvelope.ParseCatalogJson(legacyJson);
        Assert.Single(entries);

        var artifacts = entries[0].GetEffectiveArtifacts();
        Assert.Single(artifacts);
        Assert.Equal(GameArtifactKind.LhfxPack, artifacts[0].GetParsedKind());
        Assert.Equal("beatsaber.lhfxpack", artifacts[0].FileName);
        Assert.Equal("https://example.com/packs/beatsaber.lhfxpack", artifacts[0].DownloadUrl);
    }

    [Fact]
    public void SchemaV2Json_ParsesMultiArtifactEntry_WithApkModFileModZipAndLhfxPack()
    {
        const string v2Json = """
        {
          "schemaVersion": 2,
          "games": [
            {
              "id": "mod-questcraft",
              "name": "QuestCraft (Minecraft VR)",
              "version": "1.2.0",
              "androidPackageName": "com.qcxr.qcxr",
              "launchAfterInstall": true,
              "protocols": ["LH Native"],
              "artifacts": [
                {
                  "kind": "mod_file",
                  "fileName": "librehaptics-questcraft-1.2.0+1.21.4.jar",
                  "downloadUrl": "https://github.com/LibreHaptics/mod-questcraft/releases/download/v1.2.0/librehaptics-questcraft-1.2.0+1.21.4.jar",
                  "sha256": "abcd1234",
                  "targetPathTemplate": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
                  "safRelativeSubPath": "mods",
                  "requiresSaf": true,
                  "replacePrefix": "librehaptics-questcraft-"
                },
                {
                  "kind": "mod_zip",
                  "fileName": "questcraft-config.zip",
                  "downloadUrl": "https://github.com/LibreHaptics/mod-questcraft/releases/download/v1.2.0/questcraft-config.zip",
                  "safRelativeSubPath": "config"
                },
                {
                  "kind": "apk",
                  "fileName": "questcraft-patched.apk",
                  "downloadUrl": "https://github.com/LibreHaptics/mod-questcraft/releases/download/v1.2.0/questcraft-patched.apk"
                },
                {
                  "kind": "lhfxpack",
                  "fileName": "mod-questcraft.lhfxpack",
                  "downloadUrl": "https://github.com/LibreHaptics/mod-questcraft/releases/download/v1.2.0/mod-questcraft.lhfxpack"
                }
              ]
            }
          ]
        }
        """;

        var entries = GameCatalogEnvelope.ParseCatalogJson(v2Json);
        Assert.Single(entries);
        var qcxr = entries[0];

        Assert.Equal("com.qcxr.qcxr", qcxr.GetEffectiveAndroidPackageName());
        Assert.True(qcxr.GetEffectiveLaunchAfterInstall());

        var artifacts = qcxr.GetEffectiveArtifacts();
        Assert.Equal(4, artifacts.Count);

        Assert.Equal(GameArtifactKind.ModFile, artifacts[0].GetParsedKind());
        Assert.Equal("/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods", artifacts[0].GetEffectiveTargetPath());
        Assert.Equal("librehaptics-questcraft-", artifacts[0].ReplacePrefix);
        Assert.Equal("mods", artifacts[0].SafRelativeSubPath);
        Assert.True(artifacts[0].RequiresSaf);
        Assert.Equal("abcd1234", artifacts[0].Sha256);

        Assert.Equal(GameArtifactKind.ModZip, artifacts[1].GetParsedKind());
        Assert.Equal(GameArtifactKind.Apk, artifacts[2].GetParsedKind());
        Assert.Equal(GameArtifactKind.LhfxPack, artifacts[3].GetParsedKind());
    }

    [Fact]
    public void SchemaV3Json_TargetsStandaloneAndPcvr_FiltersPcvrOnlyAndPreservesStandaloneSpec()
    {
        const string v3Json = """
        {
          "schemaVersion": 3,
          "games": [
            {
              "id": "standalone-Lambda1VR",
              "name": "Lambda1VR (Half-Life VR)",
              "version": "1.8.0",
              "categories": ["standalone"],
              "targets": {
                "standalone": {
                  "androidPackageName": "com.drbeef.lambda1vr",
                  "launchAfterInstall": true,
                  "detection": {
                    "matchMode": "any",
                    "versionSource": "auto",
                    "rules": [
                      { "type": "apk", "packageName": "com.drbeef.lambda1vr" },
                      { "type": "directory", "path": "/sdcard/xash/valve", "requiredFiles": ["gameinfo.txt"] }
                    ]
                  },
                  "install": {
                    "steps": [
                      {
                        "kind": "apk",
                        "fileName": "Lambda1VR-1.8.0-arm64.apk",
                        "assetPattern": "Lambda1VR-*-arm64.apk",
                        "downloadUrl": "https://github.com/LibreHaptics/standalone-Lambda1VR/releases/download/v1.8.0/Lambda1VR-1.8.0-arm64.apk",
                        "requiresUninstallOnSignatureMismatch": true
                      }
                    ]
                  },
                  "uninstall": {
                    "uninstallApk": true,
                    "removeLocalPack": true,
                    "preservePaths": ["/sdcard/xash"]
                  }
                }
              }
            },
            {
              "id": "pcvr-half-life-alyx",
              "name": "Half-Life: Alyx (PCVR)",
              "version": "2.0.0",
              "categories": ["pcvr"],
              "targets": {
                "pcvr": {
                  "steamAppId": 546560
                }
              }
            },
            {
              "id": "mod-questcraft",
              "name": "QuestCraft",
              "version": "1.1.0",
              "categories": ["standalone", "pcvr"],
              "targets": {
                "standalone": {
                  "androidPackageName": "com.qcxr.qcxr",
                  "install": {
                    "steps": [
                      {
                        "kind": "mod_file",
                        "fileName": "librehaptics-questcraft-1.1.0+1.21.4.jar",
                        "assetPattern": "librehaptics-questcraft-*+1.21.4.jar",
                        "targetPath": "/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods",
                        "safRelativeSubPath": "mods",
                        "requiresSaf": true,
                        "replacePrefix": "librehaptics-questcraft-"
                      }
                    ]
                  }
                },
                "pcvr": {
                  "loader": "fabric"
                }
              }
            }
          ]
        }
        """;

        var allEntries = GameCatalogEnvelope.ParseCatalogJson(v3Json);
        Assert.Equal(3, allEntries.Count);

        var standaloneEntries = allEntries.Where(e => e.IsApplicableToStandalone()).ToList();
        Assert.Equal(2, standaloneEntries.Count);
        Assert.DoesNotContain(standaloneEntries, e => e.Id == "pcvr-half-life-alyx");

        var l1vr = standaloneEntries.Single(e => e.Id == "standalone-Lambda1VR");
        Assert.Equal("com.drbeef.lambda1vr", l1vr.GetEffectiveAndroidPackageName());
        Assert.True(l1vr.GetEffectiveLaunchAfterInstall());
        Assert.True(l1vr.RequiresSignatureMismatchUninstallNotice());
        Assert.Equal("Lambda1VR-*-arm64.apk", l1vr.GetEffectiveArtifacts()[0].AssetPattern);
        Assert.Contains("/sdcard/xash", l1vr.GetEffectiveUninstallSpec().PreservePaths);

        // mod-questcraft bez jawnej sekcji uninstall nie może odinstalować APK bazowej gry!
        var qcxr = standaloneEntries.Single(e => e.Id == "mod-questcraft");
        var qcxrUninstall = qcxr.GetEffectiveUninstallSpec();
        Assert.False(qcxrUninstall.UninstallApk);
        Assert.Single(qcxrUninstall.DeletePrefixes);
        Assert.Equal("librehaptics-questcraft-", qcxrUninstall.DeletePrefixes[0].Prefix);

        // Automatyczna synteza reguł detekcji dla mod-questcraft
        var qcxrDetect = qcxr.GetEffectiveDetectionSpec();
        Assert.Single(qcxrDetect.Rules);
        Assert.Equal(DetectionRuleType.FilePrefix, qcxrDetect.Rules[0].GetParsedType());
    }

    [Fact]
    public void SingleModManifestJson_ParsesAsOneEntryCatalogAndResolvesRelativeUrls()
    {
        const string singleManifest = """
        {
          "schemaVersion": 3,
          "id": "standalone-Lambda1VR",
          "name": "Lambda1VR",
          "version": "1.7.4",
          "install": {
            "steps": [
              {
                "kind": "lhfxpack",
                "fileName": "lambda1vr.lhfxpack",
                "downloadUrl": "packs/lambda1vr.lhfxpack"
              }
            ]
          }
        }
        """;

        var entries = GameCatalogEnvelope.ParseCatalogJson(
            singleManifest,
            "https://raw.githubusercontent.com/LibreHaptics/standalone-Lambda1VR/main/librehaptics-mod.json");

        Assert.Single(entries);
        Assert.Equal(
            "https://raw.githubusercontent.com/LibreHaptics/standalone-Lambda1VR/main/packs/lambda1vr.lhfxpack",
            entries[0].GetEffectiveArtifacts()[0].DownloadUrl);
    }

    [Fact]
    public void GameVersionComparer_SemVerOrderingAndFormatting()
    {
        Assert.Equal(0, GameVersionComparer.Compare("v1.7.4", "1.7.4"));
        Assert.Equal(0, GameVersionComparer.Compare("1.7", "1.7.0"));
        Assert.True(GameVersionComparer.IsRemoteNewer("1.10.0", "1.9.0"));
        Assert.True(GameVersionComparer.IsRemoteNewer("1.8.0", "1.7.4"));
        Assert.True(GameVersionComparer.IsRemoteNewer("1.1.0+1.21.4", "1.0.0+1.21.4"));
        Assert.True(GameVersionComparer.IsRemoteNewer("1.2.0", "1.2.0-beta.1"));
        Assert.True(GameVersionComparer.IsRemoteNewer("1.2.0-beta.2", "1.2.0-beta.1"));

        // Lokalna wersja równa lub nowsza od GitHuba NIE zgłasza aktualizacji
        Assert.False(GameVersionComparer.IsRemoteNewer("1.7.4", "1.7.4"));
        Assert.False(GameVersionComparer.IsRemoteNewer("1.7.4", "1.8.0"));
        Assert.False(GameVersionComparer.IsRemoteNewer("1.7.4", ""));

        Assert.Equal("v1.8.0", GameVersionComparer.FormatDisplayVersion("1.8.0"));
        Assert.Equal("v1.8.0", GameVersionComparer.FormatDisplayVersion("v1.8.0"));

        Assert.Equal(
            "1.0.0",
            GameVersionComparer.TryExtractVersionFromFileName(
                "librehaptics-questcraft-1.0.0+1.21.4.jar",
                "librehaptics-questcraft-",
                @"librehaptics-questcraft-([0-9]+\.[0-9]+(?:\.[0-9]+)?)"));

        Assert.Equal("1.3.2", GameVersionComparer.TryExtractVersionFromContent("v1.3.2\n"));
        Assert.Equal("2.4.1", GameVersionComparer.TryExtractVersionFromContent("""{"meta":{"version":"2.4.1"}}""", "meta.version"));
    }

    [Fact]
    public void GameInstallEvaluator_DetectsInstalledReinstallUpdateAndLabels()
    {
        var lambda = new GameCatalogEntry
        {
            Id = "standalone-Lambda1VR",
            Name = "Lambda1VR",
            Version = "1.7.4",
            Targets = new GamePlatformTargets
            {
                Standalone = new GamePlatformTargetSpec
                {
                    AndroidPackageName = "com.drbeef.lambda1vr",
                    Detection = new GameDetectionSpec
                    {
                        MatchMode = "any",
                        Rules =
                        [
                            new GameDetectionRule { Type = "apk", PackageName = "com.drbeef.lambda1vr" },
                            new GameDetectionRule { Type = "directory", Path = "/sdcard/xash/valve" }
                        ]
                    },
                    Install = new GameInstallSpec
                    {
                        Steps =
                        [
                            new GameInstallArtifact
                            {
                                Kind = "apk",
                                FileName = "Lambda1VR-1.7.4-arm64.apk",
                                RequiresUninstallOnSignatureMismatch = true
                            }
                        ]
                    },
                    Uninstall = new GameUninstallSpec
                    {
                        UninstallApk = true,
                        PreservePaths = ["/sdcard/xash"]
                    }
                }
            }
        };

        // 1. Not installed -> "Install"
        var notInstalledSnap = new GameInstallDetectionSnapshot(
            Meta: null,
            MetaPackExists: false,
            AnyTrackedArtifactExists: false,
            SystemApkVersion: null,
            RuleResults:
            [
                new RuleMatchResult(DetectionRuleType.Apk, false),
                new RuleMatchResult(DetectionRuleType.Directory, false)
            ]);
        var evalNone = GameInstallEvaluator.Evaluate(lambda, notInstalledSnap);
        Assert.Equal(GameDownloadStatus.NotDownloaded, evalNone.Status);
        Assert.Equal("Install", GameInstallEvaluator.FormatPrimaryActionLabel(evalNone.Status, lambda.Version));

        // 2. Installed externally (no .meta.json) at same version 1.7.4 -> "Reinstall"
        var externalSameVerSnap = new GameInstallDetectionSnapshot(
            Meta: null,
            MetaPackExists: false,
            AnyTrackedArtifactExists: false,
            SystemApkVersion: "1.7.4",
            RuleResults:
            [
                new RuleMatchResult(DetectionRuleType.Apk, true, "1.7.4", "APK com.drbeef.lambda1vr"),
                new RuleMatchResult(DetectionRuleType.Directory, true, null, "/sdcard/xash/valve")
            ]);
        var evalSame = GameInstallEvaluator.Evaluate(lambda, externalSameVerSnap);
        Assert.Equal(GameDownloadStatus.Downloaded, evalSame.Status);
        Assert.Equal("1.7.4", evalSame.EffectiveInstalledVersion);
        Assert.Equal("Reinstall", GameInstallEvaluator.FormatPrimaryActionLabel(evalSame.Status, lambda.Version));

        // 3. GitHub has newer version 1.8.0 -> "Update to v1.8.0"
        lambda.Version = "1.8.0";
        var evalUpdate = GameInstallEvaluator.Evaluate(lambda, externalSameVerSnap);
        Assert.Equal(GameDownloadStatus.UpdateAvailable, evalUpdate.Status);
        Assert.Equal("Update to v1.8.0", GameInstallEvaluator.FormatPrimaryActionLabel(evalUpdate.Status, lambda.Version));

        // 4. Stale .meta.json when APK and folder were removed -> back to "Install"
        var staleMetaSnap = new GameInstallDetectionSnapshot(
            Meta: new InstalledGameMeta { Id = lambda.Id, Version = "1.7.4", InstalledApkVersion = "1.7.4" },
            MetaPackExists: false,
            AnyTrackedArtifactExists: false,
            SystemApkVersion: null,
            RuleResults:
            [
                new RuleMatchResult(DetectionRuleType.Apk, false),
                new RuleMatchResult(DetectionRuleType.Directory, false)
            ]);
        var evalStale = GameInstallEvaluator.Evaluate(lambda, staleMetaSnap);
        Assert.Equal(GameDownloadStatus.NotDownloaded, evalStale.Status);

        // 5. APK signature mismatch notice lists preservePaths (/sdcard/xash)
        Assert.True(GameInstallEvaluator.IsApkSignatureMismatchError(5, null));
        Assert.True(GameInstallEvaluator.IsApkSignatureMismatchError(1, "INSTALL_FAILED_UPDATE_INCOMPATIBLE: signatures do not match"));
        string sigMsg = GameInstallEvaluator.BuildSignatureMismatchMessage(lambda);
        Assert.Contains("/sdcard/xash", sigMsg);
        Assert.Contains("Uninstall", sigMsg);
    }

    [Fact]
    public void GameInstallEvaluator_PreservePathsAndSystemRoots_BlockUnsafeDeletion()
    {
        string[] preserved = ["/sdcard/xash"];

        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/sdcard", preserved));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/storage/emulated/0", preserved));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/sdcard/Android/data", preserved));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/sdcard/xash", preserved));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/storage/emulated/0/xash/valve/config.cfg", preserved));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/sdcard/Mods/../../xash/valve", preserved));

        Assert.True(GameInstallEvaluator.IsSafeDeletionPath("/sdcard/Android/data/com.qcxr.qcxr/files/instances/1.21.4/mods/librehaptics-questcraft-1.0.0.jar", preserved));
    }

    [Fact]
    public async Task VerifySha256Async_AcceptsMatchingHashAndRejectsTamperedFile()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"lh_sha_test_{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(tempFile, Encoding.UTF8.GetBytes("LibreHaptics-Payload-v2"));
            string expectedHex = await ModArchiveExtractor.ComputeSha256HexAsync(tempFile);

            Assert.True(await ModArchiveExtractor.VerifySha256Async(tempFile, expectedHex));
            Assert.True(await ModArchiveExtractor.VerifySha256Async(tempFile, expectedHex.ToUpperInvariant()));
            Assert.True(await ModArchiveExtractor.VerifySha256Async(tempFile, null));

            await File.WriteAllBytesAsync(tempFile, Encoding.UTF8.GetBytes("LibreHaptics-Payload-TAMPERED"));
            Assert.False(await ModArchiveExtractor.VerifySha256Async(tempFile, expectedHex));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ExtractSafeToDirectory_ExtractsValidArchiveNestedFiles()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lh_zip_ok_{Guid.NewGuid():N}");
        string zipPath = Path.Combine(tempRoot, "mod_bundle.zip");
        string destDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(tempRoot);

        try
        {
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var e1 = archive.CreateEntry("mods/librehaptics-questcraft-1.0.jar");
                using (var w = new StreamWriter(e1.Open())) w.Write("JAR_CONTENT");

                var e2 = archive.CreateEntry("config/librehaptics.json");
                using (var w = new StreamWriter(e2.Open())) w.Write("{\"enabled\":true}");
            }

            var extracted = ModArchiveExtractor.ExtractSafeToDirectory(zipPath, destDir);
            Assert.Equal(2, extracted.Count);
            Assert.True(File.Exists(Path.Combine(destDir, "mods", "librehaptics-questcraft-1.0.jar")));
            Assert.Equal("{\"enabled\":true}", File.ReadAllText(Path.Combine(destDir, "config", "librehaptics.json")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ModArchiveExtractor_RejectsZipSlipTraversalAndAbsolutePathsWithoutWritingOutside()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lh_zip_slip_{Guid.NewGuid():N}");
        string destDir = Path.Combine(tempRoot, "nested", "mods");
        string evilOutsideTarget = Path.GetFullPath(Path.Combine(destDir, "../../evil.jar"));
        string zipTraversalPath = Path.Combine(tempRoot, "traversal.zip");
        string zipAbsolutePath = Path.Combine(tempRoot, "absolute.zip");
        Directory.CreateDirectory(tempRoot);

        try
        {
            using (var archive = ZipFile.Open(zipTraversalPath, ZipArchiveMode.Create))
            {
                var safe = archive.CreateEntry("ok.txt");
                using (var w = new StreamWriter(safe.Open())) w.Write("ok");

                var bad = archive.CreateEntry("../../evil.jar");
                using (var w = new StreamWriter(bad.Open())) w.Write("PWNED");
            }

            Assert.Throws<InvalidDataException>(() =>
                ModArchiveExtractor.ExtractSafeToDirectory(zipTraversalPath, destDir));
            Assert.False(File.Exists(evilOutsideTarget));
            Assert.False(File.Exists(Path.Combine(destDir, "ok.txt")));

            using (var ms = File.OpenRead(zipTraversalPath))
            {
                Assert.Throws<InvalidDataException>(() =>
                    ModArchiveExtractor.EnumerateSafeEntries(ms).ToList());
            }

            using (var archive = ZipFile.Open(zipAbsolutePath, ZipArchiveMode.Create))
            {
                var abs = archive.CreateEntry("/etc/evil.jar");
                using (var w = new StreamWriter(abs.Open())) w.Write("ABS");
            }

            Assert.Throws<InvalidDataException>(() =>
                ModArchiveExtractor.ExtractSafeToDirectory(zipAbsolutePath, destDir));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RequiredGameDataPaths_DeserializesAndReportsMissingDirectories()
    {
        const string json = """
        {
          "id": "standalone-CSVR",
          "title": "Counter-Strike VR",
          "requiredGameDataPaths": ["/sdcard/xash/valve", "/sdcard/xash/cstrike"]
        }
        """;

        var entry = System.Text.Json.JsonSerializer.Deserialize<GameCatalogEntry>(json, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        Assert.NotNull(entry);
        var required = entry!.GetEffectiveRequiredGameDataPaths();
        Assert.Equal(2, required.Count);
        Assert.Contains("/sdcard/xash/valve", required);
        Assert.Contains("/sdcard/xash/cstrike", required);

        // Symulacja: valve istnieje, cstrike brakuje
        var missing = GameInstallEvaluator.FindMissingGameDataPaths(entry, path => path == "/sdcard/xash/valve");
        Assert.Single(missing);
        Assert.Equal("/sdcard/xash/cstrike", missing[0]);

        // Symulacja: oba istnieją -> brak ostrzeżeń
        var noneMissing = GameInstallEvaluator.FindMissingGameDataPaths(entry, _ => true);
        Assert.Empty(noneMissing);
    }

    [Fact]
    public void InGameModManagerMode_DisablesAutoArtifactsSafAndVersionMismatch()
    {
        const string json = """
        {
          "schemaVersion": 3,
          "id": "mod-BladeAndSorcery",
          "name": "Blade & Sorcery (Nomad / PCVR)",
          "version": "1.0.0",
          "targets": {
            "standalone": {
              "androidPackageName": "com.Warpfrog.BladeAndSorcery",
              "launchAfterInstall": true,
              "detection": {
                "matchMode": "all",
                "versionSource": "auto",
                "rules": [
                  {
                    "type": "apk",
                    "packageName": "com.Warpfrog.BladeAndSorcery"
                  }
                ]
              },
              "install": {
                "mode": "in_game_mod_manager",
                "badge": "IN-GAME MOD",
                "instructions": "Open Blade & Sorcery: Nomad -> Mods -> search for \"LibreHaptics\" and install in-game.",
                "steps": []
              }
            }
          }
        }
        """;

        var entries = GameCatalogEnvelope.ParseCatalogJson(json);
        var entry = Assert.Single(entries);

        Assert.True(entry.IsApplicableToStandalone());
        Assert.Equal(GameInstallMode.InGameModManager, entry.GetEffectiveInstallMode());
        Assert.True(entry.IsExternalInstall());
        Assert.Equal("IN-GAME MOD", entry.GetEffectiveInstallBadge());
        Assert.Contains("LibreHaptics", entry.GetEffectiveInstallInstructions());
        Assert.Empty(entry.GetEffectiveArtifacts());
        Assert.False(entry.UsesModFoldersOrSaf());

        // Nawet gdy samo APK gry (v1.4.0) jest zainstalowane, ewaluator nie miesza wersji gry z wersją moda
        var snapshot = new GameInstallDetectionSnapshot(
            Meta: null,
            MetaPackExists: false,
            AnyTrackedArtifactExists: false,
            SystemApkVersion: "1.4.0",
            RuleResults: [new RuleMatchResult(DetectionRuleType.Apk, true, "1.4.0", "APK com.Warpfrog.BladeAndSorcery")],
            StorageAccessRestricted: false);

        var eval = GameInstallEvaluator.Evaluate(entry, snapshot);
        Assert.Equal(GameDownloadStatus.NotDownloaded, eval.Status);
        Assert.False(eval.IsInstalled);
        Assert.Equal(string.Empty, eval.EffectiveInstalledVersion);
        Assert.Equal(string.Empty, eval.DetectionSummary);
    }
}
