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
