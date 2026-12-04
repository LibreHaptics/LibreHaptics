using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LibreHaptics.Player.Quest.ViewModels;

/// <summary>
/// Modular ViewModel for the Audio to Haptics panel (Android 14 AudioPlaybackCapture,
/// 6 live-switchable DSP algorithms, independent 360 rear gain, manual Gain/Gate/Hold and 4-Band EQ).
/// </summary>
public sealed partial class AudioToHapticsViewModel : ObservableObject
{
    private readonly Action _onSettingsChanged;
    private readonly Action<string>? _onConsentError;
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _sliderDebounceCts;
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
        2 => "Heavy 20–135 Hz bass across waist & lower back.",
        3 => "Center audio to front, stereo side to flanks & back.",
        4 => "Triggers only on sharp gunshots, hits & blasts.",
        _ => "Smooth full-range bass wave with percussion accents."
    };

    public string FrontBackTelemetryText => $"F:{LiveFrontLevelPct:F0}%  B:{LiveBackLevelPct:F0}%";

    public string BandTelemetryText =>
        $"SUB {LiveSubPct:F0}% · BASS {LiveBassPct:F0}% · MID {LiveMidPct:F0}% · HI {LiveHiPct:F0}%  |  GAIN x{LiveEffectiveGain:F1} ({(AutoGainControl ? "AUTO" : "MAN")}) · {LivePacketsPerSec} pkt/s · TG {TrueGearLastPower}/255";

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

    public AudioToHapticsViewModel(Action onSettingsChanged, Action<string>? onConsentError = null)
    {
        _onSettingsChanged = onSettingsChanged;
        _onConsentError = onConsentError;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusBadgeText));
        if (_suppressEvents) return;

        var activity = MainActivity.CurrentInstance;
        if (value)
        {
            if (activity == null)
            {
                _onSettingsChanged();
                return;
            }

            IsAwaitingConsent = true;
            OnPropertyChanged(nameof(StatusBadgeText));

            activity.RequestAudioPlaybackCapture(granted =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    IsAwaitingConsent = false;
                    if (granted)
                    {
                        _onSettingsChanged();
                    }
                    else
                    {
                        _suppressEvents = true;
                        IsEnabled = false;
                        _suppressEvents = false;
                        IsCaptureActive = false;
                        LivePeakLevelPct = 0;
                        LiveFrontLevelPct = 0;
                        LiveBackLevelPct = 0;
                        _onSettingsChanged();
                        _onConsentError?.Invoke("Audio-to-Haptics disabled: system audio capture consent (MediaProjection) was denied.");
                    }
                    OnPropertyChanged(nameof(StatusBadgeText));
                });
            });
        }
        else
        {
            IsAwaitingConsent = false;
            IsCaptureActive = false;
            IsAutoPausedByMod = false;
            LivePeakLevelPct = 0;
            LiveFrontLevelPct = 0;
            LiveBackLevelPct = 0;
            OnPropertyChanged(nameof(StatusBadgeText));

            _onSettingsChanged();
            activity?.SendCommandToService(LoomIpcContract.ActionStopAudioCapture);
        }
    }

    partial void OnSelectedModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedModeDescription));
        if (!_suppressEvents) _onSettingsChanged();
    }

    partial void OnSensitivityPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnBassGainPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnBackGainPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnManualGainPctChanged(double value) => ScheduleDebouncedApply();
    partial void OnManualGatePctChanged(double value) => ScheduleDebouncedApply();
    partial void OnPulseHoldPctChanged(double value) => ScheduleDebouncedApply();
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
            // MediaProjection na Android 14 nie przetrwa restartu procesu — stan ON synchronizujemy z rzeczywistego statusu usługi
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
            SubEqPct = Math.Clamp(cfg.AudioToHapticsSubEqPct, 0, 200);
            BassEqPct = Math.Clamp(cfg.AudioToHapticsBassEqPct, 0, 200);
            MidEqPct = Math.Clamp(cfg.AudioToHapticsMidEqPct, 0, 200);
            HiEqPct = Math.Clamp(cfg.AudioToHapticsHiEqPct, 0, 200);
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
        cfg.AudioToHapticsSubEqPct = Math.Clamp((int)Math.Round(SubEqPct), 0, 200);
        cfg.AudioToHapticsBassEqPct = Math.Clamp((int)Math.Round(BassEqPct), 0, 200);
        cfg.AudioToHapticsMidEqPct = Math.Clamp((int)Math.Round(MidEqPct), 0, 200);
        cfg.AudioToHapticsHiEqPct = Math.Clamp((int)Math.Round(HiEqPct), 0, 200);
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

        if (!IsAwaitingConsent)
        {
            if (dto.AudioCaptureActive && !IsEnabled)
            {
                _suppressEvents = true;
                IsEnabled = true;
                _suppressEvents = false;
            }
            else if (!dto.AudioCaptureActive && IsEnabled)
            {
                _suppressEvents = true;
                IsEnabled = false;
                _suppressEvents = false;
            }
        }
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
