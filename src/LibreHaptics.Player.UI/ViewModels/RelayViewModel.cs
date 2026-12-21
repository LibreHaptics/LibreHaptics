// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.ObjectModel;
using System.Net;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Player.Core;

namespace LibreHaptics.Player.UI.ViewModels;

public sealed class DiscoveredRelayHostViewModel
{
    public string IpAddress { get; }
    public int Port { get; }
    public string DeviceName { get; }
    public string EndpointText { get; }
    public string DevicesSummary { get; }
    public string RttText { get; }
    public string PlatformTag { get; }
    public IRelayCommand SelectCommand { get; }

    public DiscoveredRelayHostViewModel(DiscoveredRelayHost host, Action<DiscoveredRelayHost> onSelect)
    {
        IpAddress = host.IpAddress;
        Port = host.Port;
        DeviceName = string.IsNullOrWhiteSpace(host.DeviceName) ? host.IpAddress : host.DeviceName;
        EndpointText = $"{host.IpAddress}:{host.Port}";
        DevicesSummary = string.IsNullOrWhiteSpace(host.ConnectedDevicesSummary)
            ? "No devices reported"
            : host.ConnectedDevicesSummary;
        RttText = $"{host.RttMs:F0} ms";
        PlatformTag = host.IsQuest ? "QUEST" : "LAN";
        SelectCommand = new RelayCommand(() => onSelect(host));
    }
}

/// <summary>
/// ViewModel backing the dedicated RELAY tab for PC-to-Quest Wi-Fi packet forwarding.
/// </summary>
public sealed partial class RelayViewModel : ObservableObject
{
    private readonly Action _saveAndReload;
    private readonly Action _sendTestPulse;
    private readonly bool _isDesktopPlatform;
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModeDisabled))]
    [NotifyPropertyChangedFor(nameof(IsModeReceiver))]
    [NotifyPropertyChangedFor(nameof(IsModeSender))]
    [NotifyPropertyChangedFor(nameof(ShowTopBarBadge))]
    [NotifyPropertyChangedFor(nameof(ModeButtonOffPrimary))]
    [NotifyPropertyChangedFor(nameof(ModeButtonReceivePrimary))]
    [NotifyPropertyChangedFor(nameof(ModeButtonSendPrimary))]
    private LanRelayMode _selectedMode = LanRelayMode.Disabled;

    [ObservableProperty] private string _listenPortText = LanRelayProtocol.DefaultRelayPort.ToString();
    [ObservableProperty] private string _targetIp = string.Empty;
    [ObservableProperty] private string _targetPortText = LanRelayProtocol.DefaultRelayPort.ToString();
    [ObservableProperty] private string _pin = string.Empty;
    [ObservableProperty] private bool _mirrorLocalHardware;
    [ObservableProperty] private string _localIpDisplay = LanNetworkHelper.GetPrimaryLocalLanIpv4();
    [ObservableProperty] private bool _isScanningLan;
    [ObservableProperty] private string _feedbackText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FeedbackBgBrush))]
    [NotifyPropertyChangedFor(nameof(FeedbackBorderBrush))]
    [NotifyPropertyChangedFor(nameof(FeedbackFgBrush))]
    private bool _isFeedbackError;

    // Live runtime telemetry
    [ObservableProperty] private string _statusBadgeText = "OFF";
    [ObservableProperty] private IBrush _statusBrush = UiPalette.StatusDisconnected;
    [ObservableProperty] private string _statusDetailText = "Relay is disabled. Local ingress remains loopback-only (127.0.0.1:19800).";
    [ObservableProperty] private string _remoteDevicesText = "No remote devices";
    [ObservableProperty] private string _packetCounterText = "TX: 0 · RX: 0";
    [ObservableProperty] private string _topBarBadgeText = string.Empty;
    [ObservableProperty] private bool _isAuthRejected;
    [ObservableProperty] private long _authRejectedCount;
    [ObservableProperty] private bool _hasScannedOnce;

    public ObservableCollection<DiscoveredRelayHostViewModel> DiscoveredHosts { get; } = new();

    public bool IsDesktopPlatform => _isDesktopPlatform;
    public bool IsModeDisabled => SelectedMode == LanRelayMode.Disabled;
    public bool IsModeReceiver => SelectedMode == LanRelayMode.Receiver;
    public bool IsModeSender => SelectedMode == LanRelayMode.Sender;
    public bool ShowTopBarBadge => SelectedMode != LanRelayMode.Disabled && !string.IsNullOrWhiteSpace(TopBarBadgeText);
    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackText);
    public bool HasDiscoveredHosts => DiscoveredHosts.Count > 0;
    public bool HasNoDiscoveredHosts => DiscoveredHosts.Count == 0 && !IsScanningLan;
    public bool HasAuthRejectedWarning => AuthRejectedCount > 0 || IsAuthRejected;

    public bool ModeButtonOffPrimary => SelectedMode == LanRelayMode.Disabled;
    public bool ModeButtonReceivePrimary => SelectedMode == LanRelayMode.Receiver;
    public bool ModeButtonSendPrimary => SelectedMode == LanRelayMode.Sender;

    public string LocalEndpointPreview =>
        $"{LocalIpDisplay}:{ParsePortOrDefault(ListenPortText, LanRelayProtocol.DefaultRelayPort)}";

    public string ReceiverHintText => _isDesktopPlatform
        ? "Host mode accepts forwarded haptic packets from another PC on your local Wi-Fi."
        : "Recommended on Quest: forward PCVR haptics from LibreHaptics Desktop to vests paired with this headset.";

    public string SenderHintText => _isDesktopPlatform
        ? "Recommended on PC: forward native mods, CS2 GSI, and Audio-to-Haptics over Wi-Fi to your Quest."
        : "Send haptic events from this device to another LibreHaptics LAN Relay receiver.";

    public IBrush FeedbackBgBrush => IsFeedbackError ? UiPalette.KillSwitchIdleBg : UiPalette.BadgeSuccessBg;
    public IBrush FeedbackBorderBrush => IsFeedbackError ? UiPalette.StatusDanger : UiPalette.StatusConnected;
    public IBrush FeedbackFgBrush => IsFeedbackError ? UiPalette.StatusDanger : UiPalette.BadgeSuccessFg;

    public RelayViewModel(
        Action saveAndReload,
        Action sendTestPulse,
        bool isDesktopPlatform)
    {
        _saveAndReload = saveAndReload ?? throw new ArgumentNullException(nameof(saveAndReload));
        _sendTestPulse = sendTestPulse ?? throw new ArgumentNullException(nameof(sendTestPulse));
        _isDesktopPlatform = isDesktopPlatform;
    }

    partial void OnListenPortTextChanged(string value) => OnPropertyChanged(nameof(LocalEndpointPreview));
    partial void OnLocalIpDisplayChanged(string value) => OnPropertyChanged(nameof(LocalEndpointPreview));
    partial void OnFeedbackTextChanged(string value) => OnPropertyChanged(nameof(HasFeedback));
    partial void OnIsScanningLanChanged(bool value) => OnPropertyChanged(nameof(HasNoDiscoveredHosts));
    partial void OnIsAuthRejectedChanged(bool value) => OnPropertyChanged(nameof(HasAuthRejectedWarning));
    partial void OnAuthRejectedCountChanged(long value) => OnPropertyChanged(nameof(HasAuthRejectedWarning));
    partial void OnTopBarBadgeTextChanged(string value) => OnPropertyChanged(nameof(ShowTopBarBadge));

    partial void OnMirrorLocalHardwareChanged(bool value)
    {
        if (!_isLoading && SelectedMode == LanRelayMode.Sender)
        {
            _saveAndReload();
        }
    }

    public void LoadFromConfig(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        _isLoading = true;
        try
        {
            SelectedMode = Enum.IsDefined(cfg.LanRelayMode) ? cfg.LanRelayMode : LanRelayMode.Disabled;
            ListenPortText = (cfg.LanRelayListenPort is > 0 and <= 65535
                ? cfg.LanRelayListenPort
                : LanRelayProtocol.DefaultRelayPort).ToString();
            TargetIp = cfg.LanRelayTargetIp?.Trim() ?? string.Empty;
            TargetPortText = (cfg.LanRelayTargetPort is > 0 and <= 65535
                ? cfg.LanRelayTargetPort
                : LanRelayProtocol.DefaultRelayPort).ToString();
            Pin = LanNetworkHelper.NormalizePin(cfg.LanRelayPin);
            MirrorLocalHardware = cfg.LanRelayMirrorLocalHardware;
            LocalIpDisplay = LanNetworkHelper.GetPrimaryLocalLanIpv4();
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void WriteToConfig(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        cfg.LanRelayMode = SelectedMode;
        cfg.LanRelayListenPort = ParsePortOrDefault(ListenPortText, LanRelayProtocol.DefaultRelayPort);
        cfg.LanRelayTargetIp = TargetIp?.Trim() ?? string.Empty;
        cfg.LanRelayTargetPort = ParsePortOrDefault(TargetPortText, LanRelayProtocol.DefaultRelayPort);
        cfg.LanRelayPin = LanNetworkHelper.NormalizePin(Pin);
        cfg.LanRelayMirrorLocalHardware = MirrorLocalHardware;
    }

    public void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        var activeMode = Enum.IsDefined((LanRelayMode)dto.RelayMode)
            ? (LanRelayMode)dto.RelayMode
            : LanRelayMode.Disabled;

        if (!string.IsNullOrWhiteSpace(dto.RelayLocalAddress))
        {
            int colonIdx = dto.RelayLocalAddress.IndexOf(':');
            string ipOnly = colonIdx > 0 ? dto.RelayLocalAddress[..colonIdx] : dto.RelayLocalAddress;
            if (!string.IsNullOrWhiteSpace(ipOnly) && !string.Equals(LocalIpDisplay, ipOnly, StringComparison.Ordinal))
            {
                LocalIpDisplay = ipOnly;
            }
        }

        IsAuthRejected = dto.RelayAuthRejectedByRemote;
        AuthRejectedCount = dto.RelayAuthRejectedCount;
        PacketCounterText = $"TX: {dto.RelaySentPackets} · RX: {dto.RelayReceivedPackets}";

        RemoteDevicesText = !string.IsNullOrWhiteSpace(dto.RelayRemoteDevicesSummary)
            ? dto.RelayRemoteDevicesSummary
            : "No remote devices";

        if (activeMode == LanRelayMode.Disabled)
        {
            StatusBadgeText = "OFF";
            StatusBrush = UiPalette.StatusDisconnected;
            StatusDetailText = "Relay is disabled. Local ingress remains loopback-only (127.0.0.1:19800).";
            TopBarBadgeText = string.Empty;
            return;
        }

        if (dto.RelayAuthRejectedByRemote)
        {
            StatusBadgeText = "WRONG PIN";
            StatusBrush = UiPalette.StatusDanger;
            StatusDetailText = dto.RelayStatusText;
            TopBarBadgeText = "RELAY: BAD PIN";
            return;
        }

        if (!dto.RelayRunning)
        {
            StatusBadgeText = "INACTIVE";
            StatusBrush = UiPalette.StatusWarning;
            StatusDetailText = string.IsNullOrWhiteSpace(dto.RelayStatusText)
                ? "Configure target IP and pairing PIN, then click SAVE & CONNECT."
                : dto.RelayStatusText;
            TopBarBadgeText = activeMode == LanRelayMode.Receiver ? "RELAY: WAIT" : "RELAY: SETUP";
            return;
        }

        if (dto.RelayPeerConnected)
        {
            StatusBadgeText = activeMode == LanRelayMode.Receiver ? "RECEIVING" : "CONNECTED";
            StatusBrush = UiPalette.StatusConnected;
            StatusDetailText = dto.RelayStatusText;
            TopBarBadgeText = activeMode == LanRelayMode.Receiver
                ? "RELAY: RX"
                : $"RELAY: {dto.RelayRttMs:F0} ms";
        }
        else
        {
            StatusBadgeText = activeMode == LanRelayMode.Receiver ? "LISTENING" : "CONNECTING";
            StatusBrush = UiPalette.StatusWarning;
            StatusDetailText = dto.RelayStatusText;
            TopBarBadgeText = activeMode == LanRelayMode.Receiver ? "RELAY: WAIT" : "RELAY: ...";
        }
    }

    [RelayCommand]
    private void SelectOffMode()
    {
        SelectedMode = LanRelayMode.Disabled;
        SetFeedback("LAN Relay disabled. Local ingress is loopback-only.", isError: false);
        _saveAndReload();
    }

    [RelayCommand]
    private void SelectReceiverMode()
    {
        LocalIpDisplay = LanNetworkHelper.GetPrimaryLocalLanIpv4();
        if (string.IsNullOrWhiteSpace(Pin))
        {
            Pin = LanNetworkHelper.GenerateRandomPin();
        }
        SelectedMode = LanRelayMode.Receiver;
        SetFeedback($"Receiver active on {LocalEndpointPreview}. Enter this IP and PIN on your PC.", isError: false);
        _saveAndReload();
    }

    [RelayCommand]
    private void SelectSenderMode()
    {
        SelectedMode = LanRelayMode.Sender;
        if (!string.IsNullOrWhiteSpace(TargetIp) && !string.IsNullOrWhiteSpace(Pin))
        {
            SetFeedback("Sender mode selected. Connecting to saved target...", isError: false);
            _saveAndReload();
        }
        else
        {
            SetFeedback("Scan your LAN or enter Quest IP and pairing PIN, then click SAVE & CONNECT.", isError: false);
            _ = ScanLanAsync();
        }
    }

    [RelayCommand]
    private void GenerateNewPin()
    {
        Pin = LanNetworkHelper.GenerateRandomPin();
        if (SelectedMode == LanRelayMode.Receiver)
        {
            SetFeedback($"New pairing PIN generated: {Pin}. Update the PIN on your PC.", isError: false);
            _saveAndReload();
        }
        else
        {
            SetFeedback($"Generated pairing PIN: {Pin}.", isError: false);
        }
    }

    [RelayCommand]
    private void RefreshLocalIp()
    {
        LocalIpDisplay = LanNetworkHelper.GetPrimaryLocalLanIpv4();
        SetFeedback($"Local LAN IP refreshed: {LocalIpDisplay}", isError: false);
    }

    [RelayCommand]
    private async Task ScanLanAsync()
    {
        if (IsScanningLan)
            return;

        IsScanningLan = true;
        HasScannedOnce = true;
        SetFeedback("Scanning local Wi-Fi for LibreHaptics receivers...", isError: false);

        try
        {
            var hosts = await LanRelayDiscoveryClient.DiscoverAsync(timeoutMs: 1200).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                DiscoveredHosts.Clear();
                foreach (var host in hosts)
                {
                    DiscoveredHosts.Add(new DiscoveredRelayHostViewModel(host, SelectDiscoveredHost));
                }
                OnPropertyChanged(nameof(HasDiscoveredHosts));
                OnPropertyChanged(nameof(HasNoDiscoveredHosts));

                if (hosts.Count == 0)
                {
                    SetFeedback("No receivers found. Enable Receive mode on Quest (same Wi-Fi) or enter IP manually.", isError: false);
                }
                else
                {
                    SetFeedback($"Found {hosts.Count} receiver(s). Click USE, enter the PIN shown on Quest, and connect.", isError: false);
                }
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetFeedback($"LAN scan failed: {ex.Message}", isError: true);
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsScanningLan = false;
            });
        }
    }

    private void SelectDiscoveredHost(DiscoveredRelayHost host)
    {
        TargetIp = host.IpAddress;
        TargetPortText = host.Port.ToString();
        SetFeedback($"Selected {host.DeviceName} ({host.IpAddress}:{host.Port}). Enter its PIN and click SAVE & CONNECT.", isError: false);
    }

    [RelayCommand]
    private void ApplyRelaySettings()
    {
        if (SelectedMode == LanRelayMode.Disabled)
        {
            _saveAndReload();
            SetFeedback("LAN Relay disabled.", isError: false);
            return;
        }

        string normalizedPin = LanNetworkHelper.NormalizePin(Pin);
        if (normalizedPin.Length < 4)
        {
            SetFeedback("Pairing PIN must be at least 4 characters (up to 16).", isError: true);
            return;
        }
        Pin = normalizedPin;

        if (SelectedMode == LanRelayMode.Receiver)
        {
            if (!TryParsePort(ListenPortText, out int listenPort))
            {
                SetFeedback("Listen port must be between 1 and 65535.", isError: true);
                return;
            }
            ListenPortText = listenPort.ToString();
            LocalIpDisplay = LanNetworkHelper.GetPrimaryLocalLanIpv4();
            _saveAndReload();
            SetFeedback($"Receiver settings applied ({LocalIpDisplay}:{listenPort}).", isError: false);
            return;
        }

        if (SelectedMode == LanRelayMode.Sender)
        {
            string trimmedIp = TargetIp?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmedIp))
            {
                SetFeedback("Enter the receiver IP address (or pick one from LAN scan).", isError: true);
                return;
            }

            if (IPAddress.TryParse(trimmedIp, out var parsedIp) && !LanNetworkHelper.IsAllowedLanAddress(parsedIp))
            {
                SetFeedback("Target IP must be a private LAN or loopback address.", isError: true);
                return;
            }

            if (!TryParsePort(TargetPortText, out int targetPort))
            {
                SetFeedback("Target port must be between 1 and 65535.", isError: true);
                return;
            }

            TargetIp = trimmedIp;
            TargetPortText = targetPort.ToString();
            _saveAndReload();
            SetFeedback($"Connecting to {trimmedIp}:{targetPort}...", isError: false);
        }
    }

    [RelayCommand]
    private void SendTestRelayPulse()
    {
        _sendTestPulse();
    }

    private void SetFeedback(string message, bool isError)
    {
        IsFeedbackError = isError;
        FeedbackText = message;
    }

    private static bool TryParsePort(string? raw, out int port)
    {
        return int.TryParse(raw?.Trim(), out port) && port is >= 1 and <= 65535;
    }

    private static int ParsePortOrDefault(string? raw, int fallback)
    {
        return TryParsePort(raw, out int port) ? port : fallback;
    }
}
