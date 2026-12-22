// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using CommunityToolkit.Mvvm.ComponentModel;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.App.Settings;

namespace LibreHaptics.Creator.App.ViewModels
{
    public sealed partial class ModelCreditsViewModel : ViewModelBase
    {
        [ObservableProperty]
        private string _creditsText = ModelCreditsService.GetCreditsText();

        public LocalizationService L10n => LocalizationService.Instance;

        public void Refresh()
        {
            CreditsText = ModelCreditsService.GetCreditsText();
        }
    }
}
