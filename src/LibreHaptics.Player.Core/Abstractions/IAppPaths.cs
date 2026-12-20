// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

namespace LibreHaptics.Player.Core.Abstractions;

/// <summary>
/// Platform-resolved directory layout for configuration, cache, logs, packs, and runtime files.
/// </summary>
public interface IAppPaths
{
    string ConfigDirectory { get; }
    string CacheDirectory { get; }
    string LogsDirectory { get; }
    string DefaultPacksDirectory { get; }
    string UserOverridesDirectory { get; }
    string RuntimeDirectory { get; }
}
