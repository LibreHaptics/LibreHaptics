// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Services.Desktop;

namespace LibreHaptics.HAL.Linux;

/// <summary>
/// Monitors Linux <c>/proc</c> entries (native binaries and Wine/Proton command lines)
/// to auto-switch active game profiles and trigger zeroing when a tracked game exits.
/// </summary>
public sealed class LinuxProcessWatcher : IProcessWatcher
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
            ProcessExecutableMatcher.PopulateWatchedMap(gameExecutables, _exeToGameId);
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsLinux())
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
                PollProcSnapshot();
            }
            catch
            {
                // Transient /proc read errors (process exited mid-scan) are expected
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

    private void PollProcSnapshot()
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

        foreach (string procDir in Directory.EnumerateDirectories("/proc"))
        {
            string pidName = Path.GetFileName(procDir);
            if (string.IsNullOrEmpty(pidName) || !char.IsAsciiDigit(pidName[0]))
                continue;

            if (!int.TryParse(pidName, out _))
                continue;

            if (TryMatchProcessDirectory(procDir, watched, out matchedGameId, out matchedProcName))
                break;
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

    private static bool TryMatchProcessDirectory(
        string procDir,
        Dictionary<string, string> watched,
        out string? gameId,
        out string? procName)
    {
        gameId = null;
        procName = null;

        try
        {
            string commPath = Path.Combine(procDir, "comm");
            if (File.Exists(commPath))
            {
                string comm = File.ReadAllText(commPath).Trim();
                if (ProcessExecutableMatcher.TryMatchComm(comm, watched, out gameId, out procName))
                    return true;
            }

            string cmdlinePath = Path.Combine(procDir, "cmdline");
            if (File.Exists(cmdlinePath))
            {
                byte[] bytes = File.ReadAllBytes(cmdlinePath);
                if (ProcessExecutableMatcher.TryMatchCmdlineBytes(bytes, watched, out gameId, out procName))
                    return true;
            }
        }
        catch
        {
            // Ignore race when process exits or permission denied on system PIDs
        }

        return false;
    }

    internal static string NormalizeExecutableName(string? raw)
        => ProcessExecutableMatcher.NormalizeExecutableName(raw);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}
