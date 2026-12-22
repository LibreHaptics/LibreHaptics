// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LibreHaptics.Creator.App.Localization
{
    /// <summary>
    /// Minimal INotifyPropertyChanged implementation for the localization service
    /// (Avalonia binding works with INPC without depending on CommunityToolkit).
    /// </summary>
    public abstract class NotifyBase : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
