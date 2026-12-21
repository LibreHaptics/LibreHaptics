// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.HAL;

namespace LibreHaptics.Player.Core.Abstractions;

/// <summary>
/// Clean boundary between the Avalonia UI and the Loom runtime (Android service Intent IPC vs PC in-process or future daemon).
/// </summary>
public interface ILoomRuntimeController : IDisposable
{
    event Action<LoomServiceStatusDto>? StatusUpdated;
    LoomServiceStatusDto? LastStatus { get; }

    void Start();
    void Stop();

    void SendCommand(
        string action,
        string? bleAddress = null,
        string? gameId = null,
        BhapticsDeviceModel? bhapticsModel = null,
        int? actuatorChannel = null);

    void UpdateWatchedExecutables(IReadOnlyDictionary<string, IReadOnlyList<string>> gameExecutables)
    {
    }
}
