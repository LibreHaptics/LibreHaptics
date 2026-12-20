// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.HAL.Windows;

/// <summary>
/// Monitors running Windows game processes via <see cref="Process.GetProcesses()"/>
/// to auto-switch active game profiles and trigger zeroing when a tracked game exits.
/// </summary>
public sealed class WindowsProcessWatcher : IProcessWatcher
{
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _exeToGameId = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private string? _activeGameId;
    private string? _activeProcessName;
    private int _exitMissCount;
    private bool _disposed;

    public bool IsRunning => _pollTask is { IsCompleted: false };
    public string? ActiveGameId => _activeGameId;
    public string? ActiveProcessName => _activeProcessName;

    public event Action<string>? TrackedGameDetected;
    public event Action<string>? TrackedGameExited;

    public void SetWatchedExecutables(IReadOnlyDictionary<string, IReadOnlyList<string>> gameExecutables)
    {
        ArgumentNullException.ThrowIfNull(gameExecutables);

        lock (_lock)
        {
            _exeToGameId.Clear();
            foreach (var kvp in gameExecutables)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value == null)
                    continue;

                foreach (string rawExe in kvp.Value)
                {
                    string fileName = NormalizeExecutableName(rawExe);
                    if (string.IsNullOrEmpty(fileName))
                        continue;

                    _exeToGameId[fileName] = kvp.Key;
                    string withoutExt = Path.GetFileNameWithoutExtension(fileName);
                    if (!string.IsNullOrEmpty(withoutExt))
                        _exeToGameId[withoutExt] = kvp.Key;
                }
            }
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
            return;

        lock (_lock)
        {
            if (_pollTask != null)
                return;

            _cts = new CancellationTokenSource();
            _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? pollTask;
        lock (_lock)
        {
            cts = _cts;
            pollTask = _pollTask;
            _cts = null;
            _pollTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (pollTask != null)
        {
            try { pollTask.Wait(400); } catch { }
        }

        cts?.Dispose();
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                PollProcessesSnapshot();
            }
            catch
            {
                // Transient process access failures are expected on Windows
            }

            try
            {
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void PollProcessesSnapshot()
    {
        Dictionary<string, string> watched;
        lock (_lock)
        {
            if (_exeToGameId.Count == 0)
            {
                if (_activeGameId != null)
                {
                    string prev = _activeGameId;
                    _activeGameId = null;
                    _activeProcessName = null;
                    _exitMissCount = 0;
                    TrackedGameExited?.Invoke(prev);
                }
                return;
            }

            watched = new Dictionary<string, string>(_exeToGameId, StringComparer.OrdinalIgnoreCase);
        }

        string? matchedGameId = null;
        string? matchedProcName = null;

        Process[] processes = Process.GetProcesses();
        try
        {
            foreach (Process proc in processes)
            {
                try
                {
                    if (matchedGameId != null)
                        continue;

                    string name = proc.ProcessName;
                    if (!string.IsNullOrWhiteSpace(name) &&
                        watched.TryGetValue(name, out string? foundGame))
                    {
                        matchedGameId = foundGame;
                        matchedProcName = name;
                    }
                }
                catch
                {
                    // Access denied or process exited before ProcessName query
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            foreach (Process proc in processes)
            {
                try { proc.Dispose(); } catch { }
            }
        }

        if (matchedGameId != null)
        {
            _exitMissCount = 0;
            bool changed = !string.Equals(_activeGameId, matchedGameId, StringComparison.OrdinalIgnoreCase);
            _activeGameId = matchedGameId;
            _activeProcessName = matchedProcName;

            if (changed)
                TrackedGameDetected?.Invoke(matchedGameId);
        }
        else if (_activeGameId != null)
        {
            _exitMissCount++;
            if (_exitMissCount >= 2)
            {
                string exitedGame = _activeGameId;
                _activeGameId = null;
                _activeProcessName = null;
                _exitMissCount = 0;
                TrackedGameExited?.Invoke(exitedGame);
            }
        }
    }

    private static string NormalizeExecutableName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string trimmed = raw.Trim().Trim('"', '\'');
        int lastSlash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        if (lastSlash >= 0 && lastSlash + 1 < trimmed.Length)
            trimmed = trimmed.Substring(lastSlash + 1);

        return trimmed.Trim();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}
