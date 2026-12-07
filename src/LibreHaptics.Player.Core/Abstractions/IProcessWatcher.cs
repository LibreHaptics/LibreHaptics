namespace LibreHaptics.Player.Core.Abstractions;

/// <summary>
/// Monitors running desktop game processes for automatic profile selection and crash zeroing.
/// </summary>
public interface IProcessWatcher : IDisposable
{
    bool IsRunning { get; }
    string? ActiveGameId { get; }
    string? ActiveProcessName { get; }

    event Action<string>? TrackedGameDetected;
    event Action<string>? TrackedGameExited;

    void SetWatchedExecutables(IReadOnlyDictionary<string, IReadOnlyList<string>> gameExecutables);
    void Start();
    void Stop();
}
