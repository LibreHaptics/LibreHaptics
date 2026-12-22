// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.UI.ViewModels;

/// <summary>
/// Modular ViewModel for the Audio-to-Haptics v3 console (DSP mode selection,
/// front/back balance, manual Gain/Gate/Hold, and 4-Band EQ).
/// </summary>
public sealed partial class AudioToHapticsViewModel : ObservableObject
{
    private static readonly AudioCaptureDeviceInfo SystemDefaultDevice = new(string.Empty, "System Default", true);

    private readonly Action _onSettingsChanged;
    private readonly Action<Action<bool>> _requestCaptureConsent;
    private readonly Action _requestStopCapture;
    private readonly Action<string>? _onConsentError;
    private readonly Action? _requestStartCapture;
    private readonly Action? _requestRefreshAudioDevices;
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _sliderDebounceCts;
    private string _configuredAudioDeviceId = string.Empty;
    private long _startPendingUntilTickMs;
    private bool _suppressEvents;

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private double _sensitivityPct = 65;
    [ObservableProperty] private double _bassGainPct = 75;
    [ObservableProperty] private double _backGainPct = 90;
    [ObservableProperty] private int _selectedModeIndex;
    [ObservableProperty] private bool _allowImpactEms;
    [ObservableProperty] private bool _autoPauseOnMod = true;
    [ObservableProperty] private bool _autoGainControl = true;
    [ObservableProperty] private double _manualGainPct = 150;
    [ObservableProperty] private double _manualGatePct = 8;
    [ObservableProperty] private double _pulseHoldPct = 100;
    [ObservableProperty] private double _outputDelayMs;
    [ObservableProperty] private double _subEqPct = 100;
    [ObservableProperty] private double _bassEqPct = 100;
    [ObservableProperty] private double _midEqPct = 100;
    [ObservableProperty] private double _hiEqPct = 100;
    [ObservableProperty] private double _livePeakLevelPct;
    [ObservableProperty] private double _liveFrontLevelPct;
    [ObservableProperty] private double _liveBackLevelPct;
    [ObservableProperty] private double _liveSubPct;
    [ObservableProperty] private double _liveBassPct;
    [ObservableProperty] private double _liveMidPct;
    [ObservableProperty] private double _liveHiPct;
    [ObservableProperty] private float _liveEffectiveGain = 1.0f;
    [ObservableProperty] private int _livePacketsPerSec;
    [ObservableProperty] private byte _trueGearLastPower;
    [ObservableProperty] private bool _isCaptureActive;
    [ObservableProperty] private bool _isAutoPausedByMod;
    [ObservableProperty] private bool _isAwaitingConsent;
    [ObservableProperty] private bool _isRefreshingAudioDevices;
    [ObservableProperty] private AudioCaptureDeviceInfo _selectedAudioDevice = SystemDefaultDevice;

    public ObservableCollection<AudioCaptureDeviceInfo> AvailableAudioDevices { get; } =
    [
        SystemDefaultDevice
    ];

    public bool IsManualMode => !AutoGainControl;

    public IReadOnlyList<string> AvailableModes { get; } =
    [
        "Beat & Rhythm",
        "Spectrum Wave",
        "Deep Bass",
        "Spatial Stereo",
        "Action Impacts",
        "Full Range"
    ];

    public string SelectedModeDescription => SelectedModeIndex switch
    {
        0 => "Kick & bass on lower torso, snare on upper chest.",
        1 => "Low-to-high frequency map across front & back.",
        2 => "Heavy 20-135 Hz bass across waist & lower back.",
        3 => "Center audio to front, stereo side to flanks & back.",
        4 => "Triggers only on sharp gunshots, hits & blasts.",
        _ => "Smooth full-range bass wave with percussion accents."
    };

    public string FrontBackTelemetryText => $"F:{LiveFrontLevelPct:F0}%  B:{LiveBackLevelPct:F0}%";

    public string BandTelemetryText =>
        $"SUB {LiveSubPct:F0}% · BASS {LiveBassPct:F0}% · MID {LiveMidPct:F0}% · HI {LiveHiPct:F0}%  |  GAIN x{LiveEffectiveGain:F1} ({(AutoGainControl ? "AUTO" : "MAN")}) · {LivePacketsPerSec} pkt/s · TG {TrueGearLastPower}/100";

    public string StatusBadgeText
    {
        get
        {
            if (IsAwaitingConsent) return "WAITING...";
            if (!IsEnabled) return "OFF";
            if (IsCaptureActive && IsAutoPausedByMod) return "PAUSED (MOD)";
            if (IsCaptureActive) return "ACTIVE";
            return "WAITING...";
        }
    }

    public AudioToHapticsViewModel(
        Action onSettingsChanged,
        Action<Action<bool>> requestCaptureConsent,
        Action requestStopCapture,
        Action<string>? onConsentError = null,
        Action? requestStartCapture = null,
        Action? requestRefreshAudioDevices = null)
    {
        _onSettingsChanged = onSettingsChanged;
        _requestCaptureConsent = requestCaptureConsent;
        _requestStopCapture = requestStopCapture;
        _onConsentError = onConsentError;
        _requestStartCapture = requestStartCapture;
        _requestRefreshAudioDevices = requestRefreshAudioDevices;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusBadgeText));
        if (_suppressEvents) return;

        if (value)
        {
            IsAwaitingConsent = true;
            OnPropertyChanged(nameof(StatusBadgeText));

            _requestCaptureConsent(granted =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    IsAwaitingConsent = false;
                    if (granted)
                    {
                        _startPendingUntilTickMs = Environment.TickCount64 + 1500;
                        _onSettingsChanged();
                        _requestStartCapture?.Invoke();
                    }
                    else
                    {
                        _startPendingUntilTickMs = 0;
                        _suppressEvents = true;
                        IsEnabled = false;
                        _suppressEvents = false;
                        IsCaptureActive = false;
                        ZeroLiveMeters();
                        _onSettingsChanged();
                        _onConsentError?.Invoke("Audio-to-Haptics disabled: system audio capture consent was denied or is unavailable.");
                    }
                    OnPropertyChanged(nameof(StatusBadgeText));
                });
            });
        }
        else
        {
            _startPendingUntilTickMs = 0;
            IsAwaitingConsent = false;
            IsCaptureActive = false;
            IsAutoPausedByMod = false;
            ZeroLiveMeters();
            OnPropertyChanged(nameof(StatusBadgeText));

            _onSettingsChanged();
            _requestStopCapture();
        }
    }

    partial void OnSelectedModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedModeDescription));
        if (!_suppressEvents) _onSettingsChanged();
    }

    partial void OnSelectedAudioDeviceChanged(AudioCaptureDeviceInfo value)
    {
        if (_suppressEvents) return;
        _configuredAudioDeviceId = value.Id ?? string.Empty;
        _onSettingsChanged();
    }

    partial void OnSensitivityPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnBassGainPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnBackGainPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnManualGainPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnManualGatePctChanged(double value) => ScheduleDebouncedApply();
    partial void OnPulseHoldPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnOutputDelayMsChanged(double value) => ScheduleDebouncedApply();
    partial void OnSubEqPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnBassEqPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnMidEqPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnHiEqPctChanged(double value) => ScheduleDebouncedApply();

    partial void OnAllowImpactEmsChanged(bool value)
    {
        if (!_suppressEvents) _onSettingsChanged();
    }

    partial void OnAutoPauseOnModChanged(bool value)
    {
        if (!_suppressEvents) _onSettingsChanged();
    }

    partial void OnAutoGainControlChanged(bool value)
    {
        OnPropertyChanged(nameof(IsManualMode));
        OnPropertyChanged(nameof(BandTelemetryText));
        if (!_suppressEvents) _onSettingsChanged();
    }

    partial void OnLiveFrontLevelPctChanged(double value) => OnPropertyChanged(nameof(FrontBackTelemetryText));
    partial void OnLiveBackLevelPctChanged(double value) => OnPropertyChanged(nameof(FrontBackTelemetryText));
    partial void OnLiveSubPctChanged(double value) => OnPropertyChanged(nameof(BandTelemetryText));
    partial void OnLiveBassPctChanged(double value) => OnPropertyChanged(nameof(BandTelemetryText));
    partial void OnLiveMidPctChanged(double value) => OnPropertyChanged(nameof(BandTelemetryText));
    partial void OnLiveHiPctChanged(double value) => OnPropertyChanged(nameof(BandTelemetryText));
    partial void OnLiveEffectiveGainChanged(float value) => OnPropertyChanged(nameof(BandTelemetryText));
    partial void OnLivePacketsPerSecChanged(int value) => OnPropertyChanged(nameof(BandTelemetryText));
    partial void OnTrueGearLastPowerChanged(byte value) => OnPropertyChanged(nameof(BandTelemetryText));
    partial void OnIsCaptureActiveChanged(bool value) => OnPropertyChanged(nameof(StatusBadgeText));
    partial void OnIsAutoPausedByModChanged(bool value) => OnPropertyChanged(nameof(StatusBadgeText));
    partial void OnIsAwaitingConsentChanged(bool value) => OnPropertyChanged(nameof(StatusBadgeText));

    private void ScheduleDebouncedApply()
    {
        if (_suppressEvents) return;

        CancellationToken token;
        lock (_debounceLock)
        {
            _sliderDebounceCts?.Cancel();
            _sliderDebounceCts?.Dispose();
            _sliderDebounceCts = new CancellationTokenSource();
            token = _sliderDebounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(_onSettingsChanged);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public void LoadFromConfig(PlayerConfig cfg)
    {
        _suppressEvents = true;
        try
        {
            IsEnabled = false;
            SensitivityPct = cfg.AudioToHapticsSensitivityPct;
            BassGainPct = cfg.AudioToHapticsBassGainPct;
            BackGainPct = cfg.AudioToHapticsBackPct;
            AllowImpactEms = cfg.AudioToHapticsAllowEms;
            AutoPauseOnMod = cfg.AudioToHapticsAutoPauseOnMod;
            AutoGainControl = cfg.AudioToHapticsAutoGainControl;
            ManualGainPct = Math.Clamp(cfg.AudioToHapticsManualGainPct, 50, 400);
            ManualGatePct = Math.Clamp((int)cfg.AudioToHapticsManualGatePct, 0, 45);
            PulseHoldPct = Math.Clamp(cfg.AudioToHapticsPulseHoldPct, 50, 200);
            OutputDelayMs = Math.Clamp(cfg.AudioToHapticsDelayMs, 0, AudioToHapticsProcessor.MaxOutputDelayMs);
            SubEqPct = Math.Clamp(cfg.AudioToHapticsSubEqPct, 0, 200);
            BassEqPct = Math.Clamp(cfg.AudioToHapticsBassEqPct, 0, 200);
            MidEqPct = Math.Clamp(cfg.AudioToHapticsMidEqPct, 0, 200);
            HiEqPct = Math.Clamp(cfg.AudioToHapticsHiEqPct, 0, 200);

            _configuredAudioDeviceId = cfg.SelectedAudioDeviceId?.Trim() ?? string.Empty;
            int matchIdx = FindDeviceIndexById(AvailableAudioDevices, _configuredAudioDeviceId);
            if (matchIdx < 0 && !string.IsNullOrEmpty(_configuredAudioDeviceId))
            {
                AvailableAudioDevices.Add(new AudioCaptureDeviceInfo(
                    _configuredAudioDeviceId,
                    $"{_configuredAudioDeviceId} (Disconnected)",
                    false));
                matchIdx = AvailableAudioDevices.Count - 1;
            }
            else if (matchIdx < 0)
            {
                AvailableAudioDevices.Insert(0, SystemDefaultDevice);
                matchIdx = 0;
            }
            SelectedAudioDevice = AvailableAudioDevices[matchIdx];

            SelectedModeIndex = (cfg.AudioToHapticsMode?.Trim()) switch
            {
                "FrequencyWave" => 1,
                "Bass" or "SubBassClub" => 2,
                "SurroundMidSide" => 3,
                "Impact" => 4,
                "Full" => 5,
                _ => 0
            };
        }
        finally
        {
            _suppressEvents = false;
        }
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(SelectedModeDescription));
        OnPropertyChanged(nameof(IsManualMode));
        OnPropertyChanged(nameof(BandTelemetryText));
    }

    public void WriteToConfig(PlayerConfig cfg)
    {
        cfg.AudioToHapticsEnabled = IsEnabled;
        cfg.AudioToHapticsSensitivityPct = (byte)Math.Clamp((int)Math.Round(SensitivityPct), 0, 100);
        cfg.AudioToHapticsBassGainPct = (byte)Math.Clamp((int)Math.Round(BassGainPct), 0, 100);
        cfg.AudioToHapticsBackPct = (byte)Math.Clamp((int)Math.Round(BackGainPct), 0, 100);
        cfg.AudioToHapticsAllowEms = AllowImpactEms;
        cfg.AudioToHapticsAutoPauseOnMod = AutoPauseOnMod;
        cfg.AudioToHapticsAutoGainControl = AutoGainControl;
        cfg.AudioToHapticsManualGainPct = Math.Clamp((int)Math.Round(ManualGainPct), 50, 400);
        cfg.AudioToHapticsManualGatePct = (byte)Math.Clamp((int)Math.Round(ManualGatePct), 0, 45);
        cfg.AudioToHapticsPulseHoldPct = Math.Clamp((int)Math.Round(PulseHoldPct), 50, 200);
        cfg.AudioToHapticsDelayMs = Math.Clamp((int)Math.Round(OutputDelayMs), 0, AudioToHapticsProcessor.MaxOutputDelayMs);
        cfg.AudioToHapticsSubEqPct = Math.Clamp((int)Math.Round(SubEqPct), 0, 200);
        cfg.AudioToHapticsBassEqPct = Math.Clamp((int)Math.Round(BassEqPct), 0, 200);
        cfg.AudioToHapticsMidEqPct = Math.Clamp((int)Math.Round(MidEqPct), 0, 200);
        cfg.AudioToHapticsHiEqPct = Math.Clamp((int)Math.Round(HiEqPct), 0, 200);
        cfg.SelectedAudioDeviceId = SelectedAudioDevice.Id ?? string.Empty;
        cfg.AudioToHapticsMode = SelectedModeIndex switch
        {
            1 => "FrequencyWave",
            2 => "SubBassClub",
            3 => "SurroundMidSide",
            4 => "Impact",
            5 => "Full",
            _ => "BeatPunch360"
        };
    }

    public void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        IsCaptureActive = dto.AudioCaptureActive;
        IsAutoPausedByMod = dto.AudioAutoPausedByMod;
        LivePeakLevelPct = Math.Round(Math.Clamp(dto.AudioPeakLevel * 100.0, 0.0, 100.0), 1);
        LiveFrontLevelPct = Math.Round(Math.Clamp(dto.AudioFrontLevel * 100.0, 0.0, 100.0), 0);
        LiveBackLevelPct = Math.Round(Math.Clamp(dto.AudioBackLevel * 100.0, 0.0, 100.0), 0);
        LiveSubPct = Math.Round(Math.Clamp(dto.AudioSubLevel * 100.0, 0.0, 100.0), 0);
        LiveBassPct = Math.Round(Math.Clamp(dto.AudioBassLevel * 100.0, 0.0, 100.0), 0);
        LiveMidPct = Math.Round(Math.Clamp(dto.AudioMidLevel * 100.0, 0.0, 100.0), 0);
        LiveHiPct = Math.Round(Math.Clamp(dto.AudioHiLevel * 100.0, 0.0, 100.0), 0);
        LiveEffectiveGain = MathF.Round(dto.AudioEffectiveGain > 0.01f ? dto.AudioEffectiveGain : 1.0f, 1);
        LivePacketsPerSec = dto.AudioPacketsPerSec;
        TrueGearLastPower = dto.TrueGearLastPower;

        if (dto.AvailableAudioDevices is { Count: > 0 })
        {
            UpdateAvailableAudioDevices(dto.AvailableAudioDevices);
        }

        if (dto.AudioCaptureActive)
        {
            _startPendingUntilTickMs = 0;
        }

        if (!IsAwaitingConsent)
        {
            if (dto.AudioCaptureActive && !IsEnabled)
            {
                _suppressEvents = true;
                IsEnabled = true;
                _suppressEvents = false;
            }
            else if (!dto.AudioCaptureActive && IsEnabled && Environment.TickCount64 >= _startPendingUntilTickMs)
            {
                _suppressEvents = true;
                IsEnabled = false;
                _suppressEvents = false;
            }
        }
    }

    public void UpdateAvailableAudioDevices(IReadOnlyList<AudioCaptureDeviceInfo>? devices)
    {
        var desired = new List<AudioCaptureDeviceInfo> { SystemDefaultDevice };
        var seenIds = new HashSet<string>(StringComparer.Ordinal) { string.Empty };

        if (devices != null)
        {
            foreach (var dev in devices)
            {
                string id = dev.Id?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(id) || !seenIds.Add(id))
                    continue;

                string display = string.IsNullOrWhiteSpace(dev.DisplayName) ? id : dev.DisplayName.Trim();
                desired.Add(new AudioCaptureDeviceInfo(id, display, dev.IsDefault));
            }
        }

        if (!string.IsNullOrEmpty(_configuredAudioDeviceId) && !seenIds.Contains(_configuredAudioDeviceId))
        {
            desired.Add(new AudioCaptureDeviceInfo(
                _configuredAudioDeviceId,
                $"{_configuredAudioDeviceId} (Disconnected)",
                false));
        }

        _suppressEvents = true;
        try
        {
            if (!AvailableAudioDevices.SequenceEqual(desired))
            {
                AvailableAudioDevices.Clear();
                foreach (var item in desired)
                {
                    AvailableAudioDevices.Add(item);
                }
            }

            int matchIdx = FindDeviceIndexById(AvailableAudioDevices, _configuredAudioDeviceId);
            SelectedAudioDevice = matchIdx >= 0 ? AvailableAudioDevices[matchIdx] : AvailableAudioDevices[0];
        }
        finally
        {
            _suppressEvents = false;
        }

        IsRefreshingAudioDevices = false;
    }

    private static int FindDeviceIndexById(IReadOnlyList<AudioCaptureDeviceInfo> list, string? id)
    {
        string targetId = id ?? string.Empty;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id ?? string.Empty, targetId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private void ZeroLiveMeters()
    {
        LivePeakLevelPct = 0;
        LiveFrontLevelPct = 0;
        LiveBackLevelPct = 0;
        LiveSubPct = 0;
        LiveBassPct = 0;
        LiveMidPct = 0;
        LiveHiPct = 0;
        LiveEffectiveGain = 1.0f;
        LivePacketsPerSec = 0;
    }

    [RelayCommand]
    private void RefreshAudioDevices()
    {
        if (_requestRefreshAudioDevices == null)
            return;

        IsRefreshingAudioDevices = true;
        _requestRefreshAudioDevices();
    }

    private void CancelPendingSliderDebounce()
    {
        lock (_debounceLock)
        {
            _sliderDebounceCts?.Cancel();
            _sliderDebounceCts?.Dispose();
            _sliderDebounceCts = null;
        }
    }

    [RelayCommand]
    private void ResetMix()
    {
        CancelPendingSliderDebounce();
        _suppressEvents = true;
        try
        {
            SensitivityPct = 65;
            BassGainPct = 75;
            BackGainPct = 90;
        }
        finally
        {
            _suppressEvents = false;
        }

        _onSettingsChanged();
    }

    [RelayCommand]
    private void ResetManualTuning()
    {
        CancelPendingSliderDebounce();
        _suppressEvents = true;
        try
        {
            AutoGainControl = true;
            ManualGainPct = 150;
            ManualGatePct = 8;
            PulseHoldPct = 100;
            OutputDelayMs = 0;
            SubEqPct = 100;
            BassEqPct = 100;
            MidEqPct = 100;
            HiEqPct = 100;
        }
        finally
        {
            _suppressEvents = false;
        }

        OnPropertyChanged(nameof(IsManualMode));
        OnPropertyChanged(nameof(BandTelemetryText));
        _onSettingsChanged();
    }
}
