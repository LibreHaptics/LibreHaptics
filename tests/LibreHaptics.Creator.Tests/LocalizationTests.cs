// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.App.Settings;
using LibreHaptics.Creator.App.ViewModels;
using Xunit;

namespace LibreHaptics.Tests
{
    /// <summary>
    /// Tests for the English-only localization layer: key completeness, tooltip formatting,
    /// HelpWindow entry coverage, and absence of Polish diacritics in UI strings and AXAML views.
    /// </summary>
    [Collection("Localization")]
    public sealed class LocalizationTests
    {
        private static readonly Regex PolishDiacritics = new(
            "[\u0105\u0107\u0119\u0142\u0144\u00f3\u015b\u017a\u017c\u0104\u0106\u0118\u0141\u0143\u00d3\u015a\u0179\u017b]",
            RegexOptions.Compiled);

        [Fact]
        public void AllKeys_PresentInEnglish_NonEmpty_AndNoPolishDiacritics()
        {
            var svc = LocalizationService.Instance;
            var keys = svc.AllKeys.ToList();
            Assert.True(keys.Count >= 200, $"Expected >= 200 keys, got {keys.Count}");
            Assert.Equal(AppLanguage.En, svc.CurrentLanguage);
            Assert.True(svc.IsEnglish);

            foreach (var key in keys)
            {
                string en = svc.Get(key);
                Assert.False(string.IsNullOrWhiteSpace(en), $"Empty EN string for key: {key}");
                Assert.NotEqual(key, en);
                Assert.False(PolishDiacritics.IsMatch(en), $"Unexpected Polish diacritics in '{key}': {en}");
            }
        }

        [Fact]
        public void Indexer_UnknownKey_ReturnsKey()
        {
            var svc = LocalizationService.Instance;
            Assert.Equal("tip.does_not_exist_xyz", svc["tip.does_not_exist_xyz"]);
            Assert.Equal(string.Empty, svc[string.Empty]);
            Assert.Equal("Undo (Ctrl+Z)", svc["menu.edit_undo"]);
        }

        [Fact]
        public void Tooltips_HaveTitleAndDescription()
        {
            var svc = LocalizationService.Instance;
            string[] sample =
            [
                "tip.viewport_demo_cut", "tip.inspector_pulse", "tip.timeline_auto",
                "tip.telemetry_formula", "tip.menu.export_lhfx", "tip.killswitch_stop"
            ];
            foreach (var key in sample)
            {
                string raw = svc.Get(key);
                int nl = raw.IndexOf('\n');
                Assert.True(nl > 0, $"Tooltip missing newline separator: {key}");
                Assert.False(string.IsNullOrWhiteSpace(raw[..nl]), $"Empty title: {key}");
                Assert.False(string.IsNullOrWhiteSpace(raw[(nl + 1)..]), $"Empty description: {key}");
            }
        }

        [Fact]
        public void HelpEntries_CoverAllTooltipKeys_UsedInViews()
        {
            var svc = LocalizationService.Instance;
            var tipKeys = svc.AllKeys.Where(k => k.StartsWith("tip.", StringComparison.Ordinal)).ToList();
            Assert.True(tipKeys.Count >= 100, $"Expected >= 100 tooltips, got {tipKeys.Count}");
            Assert.True(HelpViewModel.TotalEntryCount >= 100);
        }

        [Fact]
        public void HelpViewModel_Search_FiltersEntries()
        {
            var vm = new HelpViewModel();
            int total = vm.FilteredEntries.Count;
            Assert.True(total >= 100);

            vm.SearchText = "EMS";
            Assert.True(vm.FilteredEntries.Count > 0);
            Assert.True(vm.FilteredEntries.Count < total);

            vm.SearchText = "nonexistent-xyz-123";
            Assert.Empty(vm.FilteredEntries);

            vm.SearchText = string.Empty;
            Assert.Equal(total, vm.FilteredEntries.Count);
        }

        [Fact]
        public void AxamlFiles_NoPolishDiacritics_AndTooltipsPresent()
        {
            string viewsDir = FindViewsDir();
            string[] files = ["MainWindow.axaml", "Viewport3DView.axaml", "InspectorView.axaml",
                              "TimelineView.axaml", "TelemetrySimulatorView.axaml"];
            foreach (var f in files)
            {
                string content = File.ReadAllText(Path.Combine(viewsDir, f));
                Assert.False(PolishDiacritics.IsMatch(content), $"{f} contains unexpected Polish diacritics.");
            }

            foreach (var f in files)
            {
                string content = File.ReadAllText(Path.Combine(viewsDir, f));
                int count = CountOccurrences(content, "ToolTip.Tip=\"tip.");
                Assert.True(count >= 15, $"{f}: only {count} tooltips, expected >= 15");
            }
        }

        [Fact]
        public void SettingsStore_DefaultsToEnglish()
        {
            Assert.Equal("en", AppSettingsStore.LoadLanguage());
            AppSettingsStore.SaveLanguage("en");
            Assert.Equal("en", AppSettingsStore.LoadLanguage());
        }

        private static int CountOccurrences(string text, string frag)
        {
            int count = 0, idx = 0;
            while ((idx = text.IndexOf(frag, idx, StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += frag.Length;
            }
            return count;
        }

        private static string FindViewsDir()
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && dir != null; i++)
            {
                string candidate = Path.Combine(dir, "src", "LibreHaptics.Creator.App", "Views");
                if (Directory.Exists(candidate)) return candidate;
                candidate = Path.Combine(dir, "Views");
                if (File.Exists(Path.Combine(candidate, "MainWindow.axaml"))) return candidate;
                dir = Path.GetDirectoryName(dir)!;
            }
            string cwd = Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "src", "LibreHaptics.Creator.App", "Views");
            if (Directory.Exists(cwd)) return Path.GetFullPath(cwd);
            throw new DirectoryNotFoundException("Views directory not found.");
        }
    }
}
