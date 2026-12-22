// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using Avalonia.Markup.Xaml;

namespace LibreHaptics.Creator.App.Localization
{
    /// <summary>
    /// Markup extension {Loc Key=...} for AXAML: returns text in the active language.
    /// Note: the result is a snapshot (does not auto-refresh on language change),
    /// so use Binding to L10n[key] where live refresh is required
    /// (see App.axaml: L10n = LocalizationService.Instance).
    /// Recommended usage: ToolTip.Tip="{Loc Key=...}" (tooltips are created lazily on hover).
    /// </summary>
    public sealed class LocExtension
    {
        public string? Key { get; set; }

        public object ProvideValue(IServiceProvider serviceProvider)
        {
            if (string.IsNullOrEmpty(Key)) return string.Empty;
            return LocalizationService.Instance.Get(Key);
        }
    }
}
