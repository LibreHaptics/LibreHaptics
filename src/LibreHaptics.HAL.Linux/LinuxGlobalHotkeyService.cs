// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.Player.Core.Abstractions;
using Tmds.DBus.Protocol;

namespace LibreHaptics.HAL.Linux;

/// <summary>
/// Non-blocking XDG Desktop Portal (<c>org.freedesktop.portal.GlobalShortcuts</c>) global Emergency Stop
/// registration for Linux desktop sessions (Wayland/X11), with automatic graceful fallback to tray/CLI.
/// </summary>
public sealed class LinuxGlobalHotkeyService : IGlobalHotkeyService
{
    private const string PortalBusName = "org.freedesktop.portal.Desktop";
    private const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    private const string GlobalShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    private const string RequestInterface = "org.freedesktop.portal.Request";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string ShortcutId = "emergency-stop";
    private const string FallbackStatus = "Use Tray or bind 'librehaptics --estop' in compositor settings";

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _initTask;
    private Connection? _connection;
    private IDisposable? _activatedSubscription;

    private volatile bool _registered;
    private volatile string _statusText = FallbackStatus;
    private bool _disposed;

    public bool IsRegistered => _registered;
    public string StatusText => _statusText;

    public event Action? EmergencyStopTriggered;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!OperatingSystem.IsLinux())
        {
            _registered = false;
            _statusText = "Linux hotkey unsupported on current OS";
            return;
        }

        string? wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        string? x11 = Environment.GetEnvironmentVariable("DISPLAY");
        if (string.IsNullOrWhiteSpace(wayland) && string.IsNullOrWhiteSpace(x11))
        {
            _registered = false;
            _statusText = "Headless mode: use 'librehaptics --estop'";
            return;
        }

        if (string.IsNullOrWhiteSpace(Address.Session))
        {
            _registered = false;
            _statusText = FallbackStatus;
            return;
        }

        lock (_lock)
        {
            if (_initTask != null)
                return;

            _cts = new CancellationTokenSource();
            _initTask = Task.Run(() => InitializePortalAsync(_cts.Token));
        }
    }

    private async Task InitializePortalAsync(CancellationToken ct)
    {
        try
        {
            string? sessionAddress = Address.Session;
            if (string.IsNullOrWhiteSpace(sessionAddress))
            {
                _registered = false;
                _statusText = FallbackStatus;
                return;
            }

            var conn = new Connection(sessionAddress);
            lock (_lock)
            {
                if (_disposed || ct.IsCancellationRequested)
                {
                    conn.Dispose();
                    return;
                }
                _connection = conn;
            }

            await conn.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);

            uint portalVersion = await ProbeGlobalShortcutsVersionAsync(conn, ct).ConfigureAwait(false);
            if (portalVersion == 0)
            {
                _registered = false;
                _statusText = FallbackStatus;
                return;
            }

            IDisposable activatedSub = await conn.AddMatchAsync<string>(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = PortalBusName,
                    Path = PortalObjectPath,
                    Interface = GlobalShortcutsInterface,
                    Member = "Activated"
                },
                static (Message message, object? _) =>
                {
                    var reader = message.GetBodyReader();
                    _ = reader.ReadObjectPathAsString();
                    return reader.ReadString();
                },
                OnShortcutActivatedNotification,
                ObserverFlags.None,
                null,
                null,
                false).ConfigureAwait(false);

            lock (_lock)
            {
                if (_disposed || ct.IsCancellationRequested)
                {
                    activatedSub.Dispose();
                    return;
                }
                _activatedSubscription = activatedSub;
            }

            string? sessionHandle = await CreatePortalSessionAsync(conn, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(sessionHandle))
            {
                _registered = false;
                _statusText = FallbackStatus;
                return;
            }

            bool bound = await BindEmergencyStopShortcutAsync(conn, sessionHandle, ct).ConfigureAwait(false);
            if (bound)
            {
                _registered = true;
                _statusText = "Active: Ctrl+Alt+Shift+Escape (XDG Portal)";
            }
            else
            {
                _registered = false;
                _statusText = FallbackStatus;
            }
        }
        catch
        {
            _registered = false;
            _statusText = FallbackStatus;
        }
    }

    private void OnShortcutActivatedNotification(Exception? ex, string shortcutId, object? readerState, object? handlerState)
    {
        if (ex != null || !string.Equals(shortcutId, ShortcutId, StringComparison.Ordinal))
            return;

        try
        {
            EmergencyStopTriggered?.Invoke();
        }
        catch
        {
            // Subscriber errors must never disrupt D-Bus dispatch
        }
    }

    private static async Task<uint> ProbeGlobalShortcutsVersionAsync(Connection conn, CancellationToken ct)
    {
        try
        {
            MessageBuffer msg = BuildGetPropertyMessage(conn);
            return await conn.CallMethodAsync(
                msg,
                static (Message message, object? _) => message.GetBodyReader().ReadVariantValue().GetUInt32(),
                null).WaitAsync(TimeSpan.FromMilliseconds(1200), ct).ConfigureAwait(false);
        }
        catch
        {
            return 0;
        }
    }

    private static MessageBuffer BuildGetPropertyMessage(Connection conn)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalBusName,
            path: PortalObjectPath,
            @interface: PropertiesInterface,
            member: "Get",
            signature: "ss",
            flags: MessageFlags.None);
        writer.WriteString(GlobalShortcutsInterface);
        writer.WriteString("version");
        return writer.CreateMessage();
    }

    private static async Task<string?> CreatePortalSessionAsync(Connection conn, CancellationToken ct)
    {
        string uniqueSender = (conn.UniqueName ?? ":1.0").TrimStart(':').Replace('.', '_');
        string handleToken = $"lh_req_{Environment.ProcessId}_{Guid.NewGuid():N}".Substring(0, 28);
        string sessionToken = $"lh_sess_{Environment.ProcessId}";
        string expectedRequestPath = $"/org/freedesktop/portal/desktop/request/{uniqueSender}/{handleToken}";

        var tcs = new TaskCompletionSource<(uint Response, string? SessionHandle)>(TaskCreationOptions.RunContinuationsAsynchronously);

        using IDisposable responseSub = await conn.AddMatchAsync<(uint Response, string? SessionHandle)>(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = PortalBusName,
                Path = expectedRequestPath,
                Interface = RequestInterface,
                Member = "Response"
            },
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                uint response = reader.ReadUInt32();
                Dictionary<string, VariantValue> results = reader.ReadDictionaryOfStringToVariantValue();
                string? handle = null;
                if (results.TryGetValue("session_handle", out VariantValue val))
                {
                    handle = val.Type == VariantValueType.ObjectPath
                        ? val.GetObjectPathAsString()
                        : val.GetString();
                }
                return (response, handle);
            },
            (Exception? ex, (uint Response, string? SessionHandle) value, object? _, object? _) =>
            {
                if (ex == null)
                    tcs.TrySetResult(value);
            },
            ObserverFlags.None,
            null,
            null,
            false).ConfigureAwait(false);

        MessageBuffer msg = BuildCreateSessionMessage(conn, handleToken, sessionToken);
        _ = await conn.CallMethodAsync(
            msg,
            static (Message message, object? _) => message.GetBodyReader().ReadObjectPathAsString(),
            null).WaitAsync(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(1500);
        try
        {
            var result = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (result.Response != 0)
                return null;

            return string.IsNullOrWhiteSpace(result.SessionHandle)
                ? $"/org/freedesktop/portal/desktop/session/{uniqueSender}/{sessionToken}"
                : result.SessionHandle;
        }
        catch
        {
            return null;
        }
    }

    private static MessageBuffer BuildCreateSessionMessage(
        Connection conn,
        string handleToken,
        string sessionToken)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalBusName,
            path: PortalObjectPath,
            @interface: GlobalShortcutsInterface,
            member: "CreateSession",
            signature: "a{sv}",
            flags: MessageFlags.None);

        var options = new Dictionary<string, VariantValue>
        {
            ["handle_token"] = VariantValue.String(handleToken),
            ["session_handle_token"] = VariantValue.String(sessionToken)
        };
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }

    private static async Task<bool> BindEmergencyStopShortcutAsync(
        Connection conn,
        string sessionHandle,
        CancellationToken ct)
    {
        string uniqueSender = (conn.UniqueName ?? ":1.0").TrimStart(':').Replace('.', '_');
        string handleToken = $"lh_bind_{Environment.ProcessId}_{Guid.NewGuid():N}".Substring(0, 28);
        string expectedRequestPath = $"/org/freedesktop/portal/desktop/request/{uniqueSender}/{handleToken}";

        var tcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);

        using IDisposable responseSub = await conn.AddMatchAsync<uint>(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = PortalBusName,
                Path = expectedRequestPath,
                Interface = RequestInterface,
                Member = "Response"
            },
            static (Message message, object? _) => message.GetBodyReader().ReadUInt32(),
            (Exception? ex, uint response, object? _, object? _) =>
            {
                if (ex == null)
                    tcs.TrySetResult(response);
            },
            ObserverFlags.None,
            null,
            null,
            false).ConfigureAwait(false);

        MessageBuffer msg = BuildBindShortcutsMessage(conn, sessionHandle, handleToken);
        _ = await conn.CallMethodAsync(
            msg,
            static (Message message, object? _) => message.GetBodyReader().ReadObjectPathAsString(),
            null).WaitAsync(TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);

        // Wait only briefly so portal confirmation prompts never block initialization or runtime
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(1200);
        try
        {
            uint response = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return response == 0;
        }
        catch
        {
            return false;
        }
    }

    private static MessageBuffer BuildBindShortcutsMessage(
        Connection conn,
        string sessionHandle,
        string handleToken)
    {
        using var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalBusName,
            path: PortalObjectPath,
            @interface: GlobalShortcutsInterface,
            member: "BindShortcuts",
            signature: "oa(sa{sv})sa{sv}",
            flags: MessageFlags.None);

        writer.WriteObjectPath(sessionHandle);

        ArrayStart shortcutsArray = writer.WriteArrayStart(DBusType.Struct);
        writer.WriteStructureStart();
        writer.WriteString(ShortcutId);
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["description"] = VariantValue.String("Emergency stop all active LibreHaptics outputs"),
            ["preferred_trigger"] = VariantValue.String("CTRL+ALT+SHIFT+Escape")
        });
        writer.WriteArrayEnd(shortcutsArray);

        writer.WriteString(string.Empty); // parent_window
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["handle_token"] = VariantValue.String(handleToken)
        });
        return writer.CreateMessage();
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Connection? conn;
        IDisposable? sub;

        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;

            cts = _cts;
            conn = _connection;
            sub = _activatedSubscription;
            _cts = null;
            _connection = null;
            _activatedSubscription = null;
        }

        try { cts?.Cancel(); } catch { }
        try { sub?.Dispose(); } catch { }
        try { conn?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }
    }
}
