// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Runtime.InteropServices;

namespace LibreHaptics.HAL.Windows;

/// <summary>
/// Requests a 1 ms Windows multimedia timer period while the desktop runtime is active
/// so high-frequency DSP ticks and ingress loops maintain low jitter.
/// </summary>
public sealed class WinMmTimerScope : IDisposable
{
    private readonly uint _periodMs;
    private bool _active;
    private bool _disposed;

    public WinMmTimerScope(uint periodMs = 1)
    {
        _periodMs = Math.Clamp(periodMs, 1u, 16u);
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            _active = timeBeginPeriod(_periodMs) == 0;
        }
        catch
        {
            _active = false;
        }
    }

    public bool IsActive => _active;

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeEndPeriod(uint uPeriod);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_active && OperatingSystem.IsWindows())
        {
            _active = false;
            try
            {
                _ = timeEndPeriod(_periodMs);
            }
            catch
            {
                // Best effort cleanup on exit
            }
        }
    }
}
