// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia;
using System;
using System.IO;
using System.Reflection;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.App.Settings;
using LibreHaptics.Creator.Core.Geometry;
using LibreHaptics.Creator.Core.Project;

namespace LibreHaptics.Creator.App;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            switch (args[0])
            {
                case "--help":
                case "-h":
                    Console.WriteLine("Usage: LibreHaptics.Creator.App [--version | --check-runtime]");
                    return 0;

                case "--version":
                    var ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
                    Console.WriteLine($"LibreHaptics Creator {ver}");
                    return 0;

                case "--check-runtime":
                    return RunHeadlessRuntimeCheck();
            }
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static int RunHeadlessRuntimeCheck()
    {
        try
        {
            int keyCount = LocalizationService.Instance.AllKeys.Count;
            if (keyCount <= 0)
            {
                Console.Error.WriteLine("[FAIL] LocalizationService loaded 0 keys.");
                return 1;
            }

            string? modelPath = GlbMeshLoader.FindModelPath();
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            {
                Console.Error.WriteLine("[FAIL] Mannequin model models/human_body.glb not found.");
                return 1;
            }

            var mesh = GlbMeshLoader.LoadNormalized(modelPath);
            if (mesh.Vertices.Length <= 0)
            {
                Console.Error.WriteLine("[FAIL] Mannequin model loaded 0 vertices.");
                return 1;
            }

            var defaultDoc = LhfxProjectDocument.CreateDefault();
            string json = defaultDoc.SerializeJson(indented: false);
            var roundTripped = LhfxProjectDocument.DeserializeJson(json);
            if (roundTripped.Asset.Layers.Count != defaultDoc.Asset.Layers.Count)
            {
                Console.Error.WriteLine("[FAIL] LhfxProjectDocument JSON round-trip layer count mismatch.");
                return 1;
            }

            _ = AppSettingsStore.LoadPreviewSettings();

            Console.WriteLine($"[OK] Creator runtime check passed (l10n={keyCount} keys, glbVertices={mesh.Vertices.Length}, json=OK).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Creator runtime check threw: {ex}");
            return 1;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
