// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

namespace LibreHaptics.Player.Core.Abstractions;

/// <summary>
/// Registers a system-wide emergency stop hotkey (Ctrl+Alt+Shift+Escape) on desktop platforms.
/// </summary>
public interface IGlobalHotkeyService : IDisposable
{
    bool IsRegistered { get; }
    string StatusText { get; }

    event Action? EmergencyStopTriggered;

    void Start();
}
