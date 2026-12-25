// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.Audio.Analysis;
using LibreHaptics.Creator.Audio.Decoders;
using LibreHaptics.Creator.Audio.Mapping;
using LibreHaptics.Creator.Audio.Waveform;
using LibreHaptics.Creator.Core.History;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.Core.Transport;

namespace LibreHaptics.Creator.App.ViewModels
{
    /// <summary>
    /// Single timeline row (track) grouping one or more sequential clips (LhfxLayer)
    /// that share the same TrackId (e.g., consecutive steps of one effect created in Simple Mode).
    /// </summary>
    public sealed partial class TimelineTrackRow : ViewModelBase
    {
        public string TrackId { get; }
        public ObservableCollection<LhfxLayer> Clips { get; } = new();

        public event EventHandler? MuteSoloChanged;

        public TimelineTrackRow(string trackId, IEnumerable<LhfxLayer> clips)
        {
            TrackId = trackId;
            foreach (var c in clips.OrderBy(x => x.TimeOffsetMs))
            {
                Clips.Add(c);
            }
        }

        public LhfxLayer? PrimaryClip => Clips.Count > 0 ? Clips[0] : null;
        public string DisplayName => TrackId;
        public string Modality => Clips.Count > 0 ? Clips[0].Modality : "vibro";
        public int ClipCount => Clips.Count;
        public int StepCount
        {
            get
            {
                if (Clips.Count == 0) return 0;
                int total = 0;
                foreach (var c in Clips)
                {
                    if (SimpleMotorFrameCodec.TryGetExplicitFrames(c, out var frames))
                        total += frames.Count;
                    else
                        total += 1;
                }
                return total;
            }
        }

        public bool HasStepsBadge => Clips.Count > 1 || StepCount > 1;
        public string StepCountBadge => Clips.Count > 1
            ? $"{Clips.Count}×"
            : (StepCount > 1 ? $"{StepCount}s" : string.Empty);

        public float AttackMs => Clips.Count > 0 ? Clips[0].Envelope.AttackMs : 0.0f;
        public float DecayMs => Clips.Count > 0 ? Clips[0].Envelope.DecayMs : 0.0f;

        public bool IsFrameSequence =>
            Clips.Count == 1 && SimpleMotorFrameCodec.HasExplicitFrames(Clips[0]);

        public float TotalEffectDurationMs
        {
            get
            {
                if (Clips.Count == 0) return 0.0f;
                if (Clips.Count == 1 && SimpleMotorFrameCodec.TryGetExplicitFrames(Clips[0], out var frames))
                {
                    return SimpleMotorFrameCodec.ComputeTotalDurationMs(frames);
                }
                var c = Clips[0];
                return c.Envelope.AttackMs + c.Envelope.DecayMs + c.Envelope.ReleaseMs;
            }
        }

        public string DurationSummaryText => IsFrameSequence
            ? $"{TotalEffectDurationMs:F0} ms"
            : $"Att:{AttackMs:F0}ms Dec:{DecayMs:F0}ms";

        public bool IsMuted
        {
            get => Clips.Count > 0 && Clips.All(c => c.IsMuted);
            set
            {
                foreach (var c in Clips) c.IsMuted = value;
                OnPropertyChanged();
                MuteSoloChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public bool IsSolo
        {
            get => Clips.Count > 0 && Clips.All(c => c.IsSolo);
            set
            {
                foreach (var c in Clips) c.IsSolo = value;
                OnPropertyChanged();
                MuteSoloChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void RefreshVisualProperties()
        {
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(Modality));
            OnPropertyChanged(nameof(ClipCount));
            OnPropertyChanged(nameof(StepCount));
            OnPropertyChanged(nameof(HasStepsBadge));
            OnPropertyChanged(nameof(StepCountBadge));
            OnPropertyChanged(nameof(AttackMs));
            OnPropertyChanged(nameof(DecayMs));
            OnPropertyChanged(nameof(TotalEffectDurationMs));
            OnPropertyChanged(nameof(DurationSummaryText));
        }
    }

    public sealed partial class TimelineViewModel : ViewModelBase
    {
        private readonly PlayheadTransport _transport;
        private readonly ScrubbingEngine _scrubbingEngine;
        private readonly DispatcherTimer _playbackTimer;

        private readonly HistoryManager _history;

        public event EventHandler<LhfxLayer?>? SelectedLayerChanged;
        public event EventHandler<(LhfxLayer? Layer, int FrameIndex)>? FrameSelectionChanged;
        public event EventHandler<float>? PlayheadScrubbed;

        /// <summary>
        /// Raised after a layer identifier change (Inspector rename / Undo / Redo)
        /// so the timeline track header refreshes its name without losing selection.
        /// </summary>
        public event EventHandler<LhfxLayer?>? LayerRenamed;

        /// <summary>
        /// Raised after a lightweight visual change to layer parameters (e.g., Inspector slider drag)
        /// to refresh headers and redraw the timeline without rebuilding Tracks.
        /// </summary>
        public event EventHandler? LayerVisualChanged;

        [ObservableProperty]
        private float _currentTimeMs;

        [ObservableProperty]
        private float _totalDurationMs = 2000.0f;

        [ObservableProperty]
        private string _timeDisplay = "00:00.000";

        [ObservableProperty]
        private bool _isPlaying;

        [ObservableProperty]
        private bool _isLooping;

        [ObservableProperty]
        private float _loopStartMs = 0.0f;

        [ObservableProperty]
        private float _loopEndMs = 2000.0f;

        [ObservableProperty]
        private float _tempoBpm = 120.0f;

        [ObservableProperty]
        private string _gridSnap = "10 ms";

        [ObservableProperty]
        private LhfxLayer? _selectedLayer;

        [ObservableProperty]
        private int _selectedFrameIndex = -1;

        [ObservableProperty]
        private float _activeLiveEnergy = 0.0f;

        // Audio Reference Track
        [ObservableProperty]
        private bool _hasAudioTrack;

        [ObservableProperty]
        private string _audioTrackName = string.Empty;

        [ObservableProperty]
        private string? _audioFilePath;

        /// <summary>
        /// Audio track display name; empty = msg.audio_none key in the active language.
        /// </summary>
        public string AudioTrackDisplayName => string.IsNullOrEmpty(AudioTrackName)
            ? L10n.Get("msg.audio_none")
            : AudioTrackName;

        [ObservableProperty]
        private float _audioDurationMs;

        [ObservableProperty]
        private string _waveformPath = string.Empty;

        public DecodedAudio? LoadedAudio { get; private set; }
        public WaveformMipmaps? AudioMipmaps { get; private set; }

        /// <summary>Localization source for bindings (empty audio track placeholder).</summary>
        public LocalizationService L10n => LocalizationService.Instance;

        /// <summary>
        /// Indicates whether any layer is soloed (solo/mute mixing rule).
        /// </summary>
        public bool HasAnySoloLayer => Layers.Count > 0 && Layers.Any(l => l.IsSolo);

        public ObservableCollection<string> AvailableSnaps { get; } = new()
        {
            "1 ms", "5 ms", "10 ms", "25 ms", "50 ms", "100 ms", "1/4 Beat", "1/8 Beat"
        };

        public ObservableCollection<string> AvailableDurations { get; } = new()
        {
            "1.0s", "2.0s", "3.0s", "5.0s", "10.0s"
        };

        [ObservableProperty]
        private string _selectedDurationOption = "2.0s";

        public event EventHandler<LhfxLayer>? LayerDurationResized;

        /// <summary>
        /// Correctly pluralized track count label (e.g. "1 track", "2 tracks").
        /// </summary>
        public string TracksCountLabel => Tracks.Count == 1 ? "1 track" : $"{Tracks.Count} tracks";

        public ObservableCollection<LhfxLayer> Layers { get; } = new();

        /// <summary>
        /// Tracks grouped by EffectiveTrackId - each row may contain multiple sequential clips.
        /// </summary>
        public ObservableCollection<TimelineTrackRow> Tracks { get; } = new();

        private bool _isRebuildingTracks;

        public TimelineViewModel()
            : this(new HistoryManager())
        {
        }

        public TimelineViewModel(HistoryManager history)
        {
            _history = history ?? throw new ArgumentNullException(nameof(history));
            _transport = new PlayheadTransport
            {
                IsLooping = false,
                TotalDurationMs = TotalDurationMs,
                LoopStartMs = 0.0f,
                LoopEndMs = TotalDurationMs
            };
            LoopEndMs = TotalDurationMs;
            _scrubbingEngine = new ScrubbingEngine(_transport);

            _playbackTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16.0) // 60 Hz DAW playback clock
            };
            _playbackTimer.Tick += OnPlaybackTimerTick;

            _transport.PositionChanged += OnTransportPositionChanged;
            _transport.PlaybackStateChanged += OnTransportPlaybackStateChanged;
            _scrubbingEngine.Scrubbed += (s, t) =>
            {
                UpdateActiveLiveEnergy();
                PlayheadScrubbed?.Invoke(this, t);
            };

            _transport.TotalDurationMs = TotalDurationMs;

            Layers.CollectionChanged += (s, e) =>
            {
                RebuildTracks();
                OnPropertyChanged(nameof(TracksCountLabel));
            };
            L10n.PropertyChanged += (s, e) => OnPropertyChanged(nameof(TracksCountLabel));
        }

        /// <summary>
        /// Rebuilds the grouped Tracks list from Layers while preserving track order.
        /// </summary>
        public void RebuildTracks()
        {
            if (_isRebuildingTracks) return;
            _isRebuildingTracks = true;
            try
            {
                var order = new List<string>();
                var groups = new Dictionary<string, List<LhfxLayer>>(StringComparer.OrdinalIgnoreCase);

                foreach (var layer in Layers)
                {
                    string key = layer.EffectiveTrackId;
                    if (!groups.TryGetValue(key, out var list))
                    {
                        list = new List<LhfxLayer>();
                        groups[key] = list;
                        order.Add(key);
                    }
                    list.Add(layer);
                }

                Tracks.Clear();
                foreach (var key in order)
                {
                    var row = new TimelineTrackRow(key, groups[key]);
                    row.MuteSoloChanged += (s, e) => UpdateActiveLiveEnergy();
                    Tracks.Add(row);
                }
                OnPropertyChanged(nameof(TracksCountLabel));
            }
            finally
            {
                _isRebuildingTracks = false;
            }
        }

        private bool _isSyncingDurationOption;

        partial void OnSelectedDurationOptionChanged(string value)
        {
            if (_isSyncingDurationOption) return;
            float ms = value switch
            {
                "1.0s" => 1000.0f,
                "2.0s" => 2000.0f,
                "3.0s" => 3000.0f,
                "5.0s" => 5000.0f,
                "10.0s" => 10000.0f,
                _ => TotalDurationMs
            };
            if (Math.Abs(TotalDurationMs - ms) > 0.5f)
            {
                TotalDurationMs = ms;
            }
        }

        partial void OnTotalDurationMsChanged(float value)
        {
            bool wasFullDuration = Math.Abs(LoopEndMs - _transport.TotalDurationMs) < 0.1f;
            _transport.TotalDurationMs = value;
            if (wasFullDuration || LoopEndMs > value || Math.Abs(LoopEndMs - 1000.0f) < 0.1f || LoopEndMs <= LoopStartMs)
            {
                LoopEndMs = value;
            }
            _transport.LoopEndMs = LoopEndMs;

            string? matching = value switch
            {
                <= 1050f and >= 950f => "1.0s",
                <= 2050f and >= 1950f => "2.0s",
                <= 3050f and >= 2950f => "3.0s",
                <= 5050f and >= 4950f => "5.0s",
                <= 10050f and >= 9950f => "10.0s",
                _ => null
            };
            if (matching != null && SelectedDurationOption != matching)
            {
                _isSyncingDurationOption = true;
                try { SelectedDurationOption = matching; }
                finally { _isSyncingDurationOption = false; }
            }
        }

        public decimal? EditableTempoBpm
        {
            get => (decimal)MathF.Round(TempoBpm, 0);
            set
            {
                if (value.HasValue)
                {
                    TempoBpm = Math.Clamp((float)value.Value, 20.0f, 300.0f);
                }
            }
        }

        public decimal? EditableLoopStartMs
        {
            get => (decimal)MathF.Round(LoopStartMs, 0);
            set
            {
                if (value.HasValue)
                {
                    float maxStart = Math.Max(0.0f, LoopEndMs - 10.0f);
                    LoopStartMs = Math.Clamp((float)value.Value, 0.0f, maxStart);
                }
            }
        }

        public decimal? EditableLoopEndMs
        {
            get => (decimal)MathF.Round(LoopEndMs, 0);
            set
            {
                if (value.HasValue)
                {
                    float minEnd = Math.Min(TotalDurationMs, LoopStartMs + 10.0f);
                    LoopEndMs = Math.Clamp((float)value.Value, minEnd, Math.Max(10.0f, TotalDurationMs));
                }
            }
        }

        partial void OnTempoBpmChanged(float value)
        {
            float clamped = Math.Clamp(value, 20.0f, 300.0f);
            if (MathF.Abs(clamped - value) > 0.01f)
            {
                _tempoBpm = clamped;
            }
            OnPropertyChanged(nameof(EditableTempoBpm));
        }

        partial void OnIsLoopingChanged(bool value)
        {
            _transport.IsLooping = value;
        }

        partial void OnLoopStartMsChanged(float value)
        {
            float maxStart = Math.Max(0.0f, Math.Min(TotalDurationMs, LoopEndMs) - 10.0f);
            float clamped = Math.Clamp(value, 0.0f, maxStart);
            if (MathF.Abs(clamped - value) > 0.01f)
            {
                _loopStartMs = clamped;
            }
            _transport.LoopStartMs = _loopStartMs;
            OnPropertyChanged(nameof(EditableLoopStartMs));
        }

        partial void OnLoopEndMsChanged(float value)
        {
            float minEnd = Math.Min(TotalDurationMs, LoopStartMs + 10.0f);
            float clamped = Math.Clamp(value, minEnd, Math.Max(10.0f, TotalDurationMs));
            if (MathF.Abs(clamped - value) > 0.01f)
            {
                _loopEndMs = clamped;
            }
            _transport.LoopEndMs = _loopEndMs;
            OnPropertyChanged(nameof(EditableLoopEndMs));
        }

        private bool _isUpdatingFromTransport;

        private void OnPlaybackTimerTick(object? sender, EventArgs e)
        {
            if (!_transport.IsPlaying) return;

            float time = _transport.CurrentTimeMs;
            bool stillPlaying = _transport.IsPlaying;
            _isUpdatingFromTransport = true;
            try
            {
                CurrentTimeMs = time;
            }
            finally
            {
                _isUpdatingFromTransport = false;
            }
            UpdateActiveLiveEnergy();
            if (stillPlaying)
            {
                PlayheadScrubbed?.Invoke(this, time);
            }
        }

        private void OnTransportPositionChanged(object? sender, float posMs)
        {
            _isUpdatingFromTransport = true;
            try
            {
                CurrentTimeMs = posMs;
            }
            finally
            {
                _isUpdatingFromTransport = false;
            }
            int seconds = (int)(posMs / 1000.0f);
            int ms = (int)(posMs % 1000.0f);
            TimeDisplay = $"{seconds:D2}:{ms:D3}";
            UpdateActiveLiveEnergy();
        }

        private void OnTransportPlaybackStateChanged(object? sender, EventArgs e)
        {
            IsPlaying = _transport.IsPlaying;
            if (IsPlaying)
            {
                _playbackTimer.Start();
            }
            else
            {
                _playbackTimer.Stop();
            }
        }

        partial void OnCurrentTimeMsChanged(float value)
        {
            int seconds = (int)(value / 1000.0f);
            int ms = (int)(value % 1000.0f);
            TimeDisplay = $"{seconds:D2}:{ms:D3}";
            if (!_isUpdatingFromTransport)
            {
                _scrubbingEngine.OnScrub(value);
            }
        }

        partial void OnAudioTrackNameChanged(string value)
        {
            OnPropertyChanged(nameof(AudioTrackDisplayName));
        }

        partial void OnSelectedLayerChanged(LhfxLayer? value)
        {
            if (value == null || !SimpleMotorFrameCodec.TryGetExplicitFrames(value, out var frames))
            {
                SelectedFrameIndex = -1;
            }
            else if (SelectedFrameIndex < 0 || SelectedFrameIndex >= frames.Count)
            {
                SelectedFrameIndex = frames.Count - 1;
            }
            SelectedLayerChanged?.Invoke(this, value);
        }

        partial void OnSelectedFrameIndexChanged(int value)
        {
            FrameSelectionChanged?.Invoke(this, (SelectedLayer, value));
        }

        /// <summary>
        /// Selects a layer and a specific step (frame) inside a merged effect.
        /// </summary>
        public void SelectLayerAndFrame(LhfxLayer layer, int frameIndex)
        {
            ArgumentNullException.ThrowIfNull(layer);
            bool sameLayer = ReferenceEquals(SelectedLayer, layer);
            SelectedFrameIndex = frameIndex;
            if (!sameLayer)
            {
                SelectedLayer = layer;
            }
            else
            {
                FrameSelectionChanged?.Invoke(this, (layer, frameIndex));
            }
        }

        /// <summary>
        /// Refreshes the header row after a layer Id change. Avalonia does not detect mutations
        /// on a plain POCO inside ItemsControl, so we replace the collection slot with the same
        /// instance to force a header re-render without losing selection.
        /// </summary>
        public void NotifyLayerRenamed(LhfxLayer layer)
        {
            ArgumentNullException.ThrowIfNull(layer);
            int idx = Layers.IndexOf(layer);
            if (idx >= 0)
            {
                Layers[idx] = layer;
                if (ReferenceEquals(SelectedLayer, layer))
                {
                    SelectedLayer = null;
                    SelectedLayer = layer;
                }
            }
            RebuildTracks();
            LayerRenamed?.Invoke(this, layer);
            UpdateActiveLiveEnergy();
        }

        public void LoadLayers(IEnumerable<LhfxLayer> layers)
        {
            Layers.Clear();
            foreach (var l in layers) Layers.Add(l);
            if (Layers.Count > 0) SelectedLayer = Layers[0];
            UpdateActiveLiveEnergy();
        }

        public float UpdateActiveLiveEnergy()
        {
            float total = 0f;
            bool anySolo = HasAnySoloLayer;
            foreach (var layer in Layers)
            {
                if (!layer.Enabled) continue;
                // Solo: when any layer is soloed, all others are ignored (DAW rule)
                if (anySolo && !layer.IsSolo) continue;
                if (layer.IsMuted) continue;
                float localTime = CurrentTimeMs - layer.TimeOffsetMs;
                if (localTime >= 0)
                {
                    if (SimpleMotorFrameCodec.TryEvaluateFrameEnergy(layer, localTime, out float frameGain))
                    {
                        total += frameGain;
                        continue;
                    }

                    var curve = EnvelopeCalculator.ParseCurveType(layer.Envelope.CurveType);
                    float gain = EnvelopeCalculator.CalculateAdsrGain(
                        localTime,
                        layer.Envelope.AttackMs,
                        layer.Envelope.DecayMs,
                        layer.Envelope.SustainLevel,
                        layer.Envelope.ReleaseMs,
                        curve);

                    if (layer.Parameters != null && layer.Parameters.TryGetValue("intensity", out var intObj) && float.TryParse(intObj.ToString(), System.Globalization.NumberStyles.Float, CultureInfo.InvariantCulture, out float fInt))
                    {
                        gain *= fInt;
                    }
                    total += gain;
                }
            }
            ActiveLiveEnergy = Math.Clamp(total, 0.0f, 1.5f);
            return ActiveLiveEnergy;
        }

        [RelayCommand]
        public void TogglePlay()
        {
            _transport.TogglePlayPause();
        }

        [RelayCommand]
        public void Stop()
        {
            _transport.Stop();
        }

        [RelayCommand]
        public void ToggleLoop()
        {
            IsLooping = !IsLooping;
            _transport.IsLooping = IsLooping;
        }

        [RelayCommand]
        public void AddNewVibroLayer()
        {
            var newLayer = new LhfxLayer
            {
                Id = $"vibro_{Layers.Count + 1}",
                Modality = "vibro",
                Enabled = true,
                TimeOffsetMs = CurrentTimeMs,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 2.0f,
                    DecayMs = 45.0f,
                    SustainLevel = 0.0f,
                    ReleaseMs = 0.0f,
                    CurveType = "exponential_decay"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 1.0f,
                    ["sharpness"] = 0.8f,
                    ["base_freq_hz"] = 180.0f,
                    ["wave_shape"] = "sine",
                    ["active_braking"] = true
                }
            };

            _history.ExecuteCommand(new AddLayerCommand(Layers, newLayer, l => SelectedLayer = l));
        }

        [RelayCommand]
        public void AddNewEmsLayer()
        {
            var newLayer = new LhfxLayer
            {
                Id = $"ems_{Layers.Count + 1}",
                Modality = "ems",
                Enabled = true,
                TimeOffsetMs = CurrentTimeMs,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 6.0f,
                    DecayMs = 120.0f,
                    SustainLevel = 0.4f,
                    ReleaseMs = 40.0f,
                    CurveType = "smoothstep"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 0.85f,
                    ["pulse_width_us"] = 240, // 240us * 100mA = 24uC < 25uC limit
                    ["base_freq_hz"] = 90.0f,
                    ["frequency_hz"] = 90.0f,
                    ["muscle_group_hint"] = "pectoral_l"
                }
            };

            _history.ExecuteCommand(new AddLayerCommand(Layers, newLayer, l => SelectedLayer = l));
        }

        [RelayCommand]
        public void AddNewThermalLayer()
        {
            var newLayer = new LhfxLayer
            {
                Id = $"thermal_{Layers.Count + 1}",
                Modality = "thermal",
                Enabled = true,
                TimeOffsetMs = CurrentTimeMs,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 40.0f,
                    DecayMs = 250.0f,
                    SustainLevel = 0.7f,
                    ReleaseMs = 100.0f,
                    CurveType = "linear"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["temperature_bias"] = 0.80f,
                    ["heating_rate_c_s"] = 18.0f,
                    ["ramp_rate_c_per_s"] = 18.0f
                }
            };

            _history.ExecuteCommand(new AddLayerCommand(Layers, newLayer, l => SelectedLayer = l));
        }

        [RelayCommand]
        public void AddNewPressureLayer()
        {
            var newLayer = new LhfxLayer
            {
                Id = $"pressure_{Layers.Count + 1}",
                Modality = "pressure",
                Enabled = true,
                TimeOffsetMs = CurrentTimeMs,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 30.0f,
                    DecayMs = 80.0f,
                    SustainLevel = 0.85f,
                    ReleaseMs = 60.0f,
                    CurveType = "linear"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["pressure_level"] = 0.90f,
                    ["hold_ms"] = 350.0f,
                    ["hold_duration_ms"] = 350.0f
                }
            };

            _history.ExecuteCommand(new AddLayerCommand(Layers, newLayer, l => SelectedLayer = l));
        }

        [RelayCommand]
        public void DeleteSelectedLayer()
        {
            if (SelectedLayer != null)
            {
                int idx = Layers.IndexOf(SelectedLayer);
                var layer = SelectedLayer;
                _history.ExecuteCommand(new RemoveLayerCommand(Layers, layer, idx, l => SelectedLayer = l));
            }
        }

        [RelayCommand]
        public void LoadAudioFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

            byte[] bytes = File.ReadAllBytes(filePath);
            LoadedAudio = WavAudioDecoder.Decode(bytes);
            AudioMipmaps = new WaveformMipmaps(LoadedAudio.Samples);

            AudioFilePath = filePath;
            AudioTrackName = Path.GetFileName(filePath);
            AudioDurationMs = LoadedAudio.DurationMs;
            HasAudioTrack = true;
            UpdateWaveformPath();

            if (AudioDurationMs > TotalDurationMs)
            {
                TotalDurationMs = AudioDurationMs;
                _transport.TotalDurationMs = AudioDurationMs;
            }
        }

        private void UpdateWaveformPath()
        {
            if (AudioMipmaps == null || LoadedAudio == null) { WaveformPath = string.Empty; return; }
            const int steps = 100;
            const float w = 400f, h = 24f;
            var (peaks, step) = AudioMipmaps.GetOptimalLod(300f);
            if (peaks.Length == 0) { WaveformPath = string.Empty; return; }
            var sb = new StringBuilder();
            for (int i = 0; i < steps; i++)
            {
                int idx = Math.Min((int)((i / (float)steps) * peaks.Length), peaks.Length - 1);
                float min = peaks[idx].Min, max = peaks[idx].Max;
                float x = (i / (float)(steps - 1)) * w;
                float yTop = (h / 2f) - (max * (h / 2f));
                float yBot = (h / 2f) - (min * (h / 2f));
                sb.Append(CultureInfo.InvariantCulture, $"M {x:F1},{yTop:F1} L {x:F1},{yBot:F1} ");
            }
            WaveformPath = sb.ToString();
        }

        [RelayCommand]
        public void GenerateHapticsFromAudio()
        {
            if (LoadedAudio == null) return;

            var analyzer = new AudioSpectralAnalyzer();
            var transients = analyzer.DetectTransients(LoadedAudio.Samples, LoadedAudio.SampleRate, sensitivityThreshold: 0.30f, debounceMs: 45.0f);
            var generatedLayers = AudioToHapticMapper.MapTransientsToLayers(transients, generateEmsSnap: true, generateSubBass: true);

            foreach (var l in generatedLayers)
            {
                _history.ExecuteCommand(new AddLayerCommand(Layers, l, sel => SelectedLayer = sel));
            }

            if (generatedLayers.Count > 0)
            {
                SelectedLayer = generatedLayers[^1];
            }
            UpdateActiveLiveEnergy();
        }

        [RelayCommand]
        public void RemoveAudioTrack()
        {
            LoadedAudio = null;
            AudioMipmaps = null;
            HasAudioTrack = false;
            AudioTrackName = "";
            AudioFilePath = null;
            WaveformPath = string.Empty;
        }

        public void ScrubTo(float timeMs)
        {
            _scrubbingEngine.OnScrub(timeMs, forceImmediate: true);
            UpdateActiveLiveEnergy();
        }

        public void FlushScrub()
        {
            _scrubbingEngine.FlushPending();
        }

        public float GetSnapIntervalMs()
        {
            return GridSnap switch
            {
                "1 ms" => 1.0f,
                "5 ms" => 5.0f,
                "10 ms" => 10.0f,
                "25 ms" => 25.0f,
                "50 ms" => 50.0f,
                "100 ms" => 100.0f,
                "1/4 Beat" => (60000.0f / Math.Max(10.0f, TempoBpm)) / 4.0f,
                "1/8 Beat" => (60000.0f / Math.Max(10.0f, TempoBpm)) / 8.0f,
                _ => 10.0f
            };
        }

        public void SetSnapIntervalMs(float intervalMs)
        {
            GridSnap = intervalMs switch
            {
                <= 1.5f => "1 ms",
                <= 7.5f => "5 ms",
                <= 17.5f => "10 ms",
                <= 37.5f => "25 ms",
                <= 75.0f => "50 ms",
                _ => "100 ms"
            };
        }

        [RelayCommand]
        public void DeleteLayer(LhfxLayer? layer)
        {
            if (layer == null) return;
            int idx = Layers.IndexOf(layer);
            if (idx >= 0)
            {
                _history.ExecuteCommand(new RemoveLayerCommand(Layers, layer, idx, l => SelectedLayer = l));
                UpdateActiveLiveEnergy();
            }
        }

        [RelayCommand]
        public void DeleteTrack(TimelineTrackRow? track)
        {
            if (track == null || track.Clips.Count == 0) return;

            var clipsToRemove = track.Clips
                .Select(c => (Layer: c, Index: Layers.IndexOf(c)))
                .Where(x => x.Index >= 0)
                .OrderByDescending(x => x.Index)
                .ToList();

            if (clipsToRemove.Count == 0) return;

            if (clipsToRemove.Count == 1)
            {
                var (layer, idx) = clipsToRemove[0];
                _history.ExecuteCommand(new RemoveLayerCommand(Layers, layer, idx, l => SelectedLayer = l));
            }
            else
            {
                var subCommands = clipsToRemove
                    .Select(x => (IUndoableCommand)new RemoveLayerCommand(Layers, x.Layer, x.Index, l => SelectedLayer = l))
                    .ToList();
                _history.ExecuteCommand(new CompositeCommand($"Removed track {track.TrackId}", subCommands));
            }

            UpdateActiveLiveEnergy();
        }

        [RelayCommand]
        public void JumpToStart()
        {
            _isUpdatingFromTransport = true;
            try
            {
                _transport.CurrentTimeMs = 0.0f;
                CurrentTimeMs = 0.0f;
            }
            finally
            {
                _isUpdatingFromTransport = false;
            }
            UpdateActiveLiveEnergy();
        }

        [RelayCommand]
        public void JumpToEnd()
        {
            _isUpdatingFromTransport = true;
            try
            {
                _transport.CurrentTimeMs = TotalDurationMs;
                CurrentTimeMs = TotalDurationMs;
            }
            finally
            {
                _isUpdatingFromTransport = false;
            }
            UpdateActiveLiveEnergy();
        }

        /// <summary>
        /// Adds a layer to the timeline with full Undo/Redo support (e.g., from Simple Mode 2D Grid).
        /// </summary>
        public void AddLayerUndoable(LhfxLayer layer)
        {
            ArgumentNullException.ThrowIfNull(layer);
            _history.ExecuteCommand(new AddLayerCommand(Layers, layer, l => SelectedLayer = l));
            UpdateActiveLiveEnergy();
        }

        /// <summary>
        /// Adds one or more layers as an atomic Undo/Redo step (e.g., Vibro + EMS from TrueGear).
        /// </summary>
        public void AddLayersUndoable(IReadOnlyList<LhfxLayer> layers, string description)
        {
            ArgumentNullException.ThrowIfNull(layers);
            if (layers.Count == 0) return;

            if (layers.Count == 1)
            {
                AddLayerUndoable(layers[0]);
                return;
            }

            var cmds = layers
                .Select(layer => (IUndoableCommand)new AddLayerCommand(Layers, layer, l => SelectedLayer = l))
                .ToList();
            _history.ExecuteCommand(new CompositeCommand(description, cmds));
            UpdateActiveLiveEnergy();
        }

        /// <summary>
        /// Executes any undoable command on the shared timeline history.
        /// </summary>
        public void ExecuteUndoable(IUndoableCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);
            _history.ExecuteCommand(command);
            RebuildTracks();
            UpdateActiveLiveEnergy();
        }

        public void NotifyLayerDurationResized(LhfxLayer layer)
        {
            RebuildTracks();
            UpdateActiveLiveEnergy();
            LayerDurationResized?.Invoke(this, layer);
        }

        public static List<SimpleMotorFrame> CloneSimpleMotorFrames(IEnumerable<SimpleMotorFrame> frames)
        {
            var copy = new List<SimpleMotorFrame>();
            foreach (var f in frames)
            {
                copy.Add(new SimpleMotorFrame
                {
                    StartMs = f.StartMs,
                    DurationMs = f.DurationMs,
                    MotorIntensities = new Dictionary<string, float>(f.MotorIntensities, StringComparer.OrdinalIgnoreCase)
                });
            }
            return copy;
        }

        public void CommitLayerMoveUndoable(LhfxLayer layer, float oldOffsetMs, float newOffsetMs)
        {
            ArgumentNullException.ThrowIfNull(layer);
            if (MathF.Abs(newOffsetMs - oldOffsetMs) < 0.01f) return;

            // Restore pre-drag state before registering command so Undo/Redo transitions cleanly.
            layer.TimeOffsetMs = oldOffsetMs;
            var cmd = new DelegateCommand(
                $"Move layer {layer.Id}",
                execute: () =>
                {
                    layer.TimeOffsetMs = newOffsetMs;
                    UpdateActiveLiveEnergy();
                    LayerVisualChanged?.Invoke(this, EventArgs.Empty);
                },
                undo: () =>
                {
                    layer.TimeOffsetMs = oldOffsetMs;
                    UpdateActiveLiveEnergy();
                    LayerVisualChanged?.Invoke(this, EventArgs.Empty);
                });
            _history.ExecuteCommand(cmd);
        }

        public void CommitLayerResizeUndoable(
            LhfxLayer layer,
            float oldDecayMs,
            float oldReleaseMs,
            float newDecayMs,
            float newReleaseMs,
            List<SimpleMotorFrame>? oldFrames = null,
            List<SimpleMotorFrame>? newFrames = null)
        {
            ArgumentNullException.ThrowIfNull(layer);
            bool decayChanged = MathF.Abs(newDecayMs - oldDecayMs) >= 0.01f;
            bool releaseChanged = MathF.Abs(newReleaseMs - oldReleaseMs) >= 0.01f;
            bool framesChanged = oldFrames != null && newFrames != null &&
                                 (oldFrames.Count != newFrames.Count ||
                                  oldFrames.Zip(newFrames).Any(p => MathF.Abs(p.First.DurationMs - p.Second.DurationMs) >= 0.01f));
            if (!decayChanged && !releaseChanged && !framesChanged) return;

            var oldFramesCopy = oldFrames != null ? CloneSimpleMotorFrames(oldFrames) : null;
            var newFramesCopy = newFrames != null ? CloneSimpleMotorFrames(newFrames) : null;

            layer.Envelope ??= new LhfxEnvelope();
            layer.Envelope.DecayMs = oldDecayMs;
            layer.Envelope.ReleaseMs = oldReleaseMs;
            if (oldFramesCopy != null)
            {
                SimpleMotorFrameCodec.ApplyFramesToLayer(layer, CloneSimpleMotorFrames(oldFramesCopy));
            }

            var cmd = new DelegateCommand(
                $"Resize layer {layer.Id}",
                execute: () =>
                {
                    layer.Envelope ??= new LhfxEnvelope();
                    layer.Envelope.DecayMs = newDecayMs;
                    layer.Envelope.ReleaseMs = newReleaseMs;
                    if (newFramesCopy != null)
                    {
                        SimpleMotorFrameCodec.ApplyFramesToLayer(layer, CloneSimpleMotorFrames(newFramesCopy));
                    }
                    NotifyLayerDurationResized(layer);
                    LayerVisualChanged?.Invoke(this, EventArgs.Empty);
                },
                undo: () =>
                {
                    layer.Envelope ??= new LhfxEnvelope();
                    layer.Envelope.DecayMs = oldDecayMs;
                    layer.Envelope.ReleaseMs = oldReleaseMs;
                    if (oldFramesCopy != null)
                    {
                        SimpleMotorFrameCodec.ApplyFramesToLayer(layer, CloneSimpleMotorFrames(oldFramesCopy));
                    }
                    NotifyLayerDurationResized(layer);
                    LayerVisualChanged?.Invoke(this, EventArgs.Empty);
                });
            _history.ExecuteCommand(cmd);
        }

        /// <summary>
        /// Refreshes existing track rows and the timeline control without rebuilding Tracks.
        /// </summary>
        public void NotifyLayerVisualChanged()
        {
            foreach (var row in Tracks)
            {
                row.RefreshVisualProperties();
            }
            UpdateActiveLiveEnergy();
            LayerVisualChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
