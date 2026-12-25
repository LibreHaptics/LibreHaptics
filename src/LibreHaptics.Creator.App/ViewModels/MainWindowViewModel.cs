// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.Splines;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.App.Rendering.Overlays;
using LibreHaptics.Creator.App.Settings;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Converters.Packaging;
using LibreHaptics.Creator.Core.History;
using LibreHaptics.Creator.Core.IPC;
using LibreHaptics.Creator.Core.Project;
using LibreHaptics.Creator.Core.Safety;

namespace LibreHaptics.Creator.App.ViewModels
{
    public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable
    {
        private readonly HistoryManager _history = new();
        private readonly IHapticFeedbackDispatcher _ipcClient;
        private readonly AutoHapticFeedbackDispatcher? _autoDispatcher;
        private readonly SafeHapticIpcClient? _shmDirectClient;
        private readonly StudioSafetyInterceptor _safetyInterceptor = new();
        private readonly FastFormulaCompiler _previewFormulaCompiler = new();
        private readonly Dictionary<string, Func<TelemetryContext, float>?> _previewFormulaCache = new(StringComparer.Ordinal);
        private readonly DispatcherTimer _telemetryPollTimer;
        private readonly bool _persistSettings;
        private readonly List<string> _recentUdpEndpoints = new();
        private bool _isLoadingSettings;
        private bool _suppressDirtyTracking;
        private float? _spatialPathDurationMs;
        private string _baseWindowTitle = "LibreHaptics Creator - [New Project.lhfxproj]";
        private bool _disposed;

        public ViewportViewModel ViewportVM { get; }
        public TimelineViewModel TimelineVM { get; }
        public InspectorViewModel InspectorVM { get; }
        public TelemetrySimulatorViewModel TelemetryVM { get; }

        /// <summary>Localization service - binding source for the entire window (x:Static).</summary>
        public LocalizationService L10n => LocalizationService.Instance;

        [ObservableProperty]
        private string _windowTitle = "LibreHaptics Creator - [New Project.lhfxproj]";

        [ObservableProperty]
        private bool _hasUnsavedChanges;

        public bool HasSavedProjectPath => !string.IsNullOrWhiteSpace(_currentFilePath);

        private void SetBaseWindowTitle(string title)
        {
            _baseWindowTitle = title;
            UpdateWindowTitle();
        }

        private void UpdateWindowTitle()
        {
            WindowTitle = HasUnsavedChanges ? $"{_baseWindowTitle} *" : _baseWindowTitle;
        }

        private void MarkDirty()
        {
            if (_suppressDirtyTracking || _isLoadingSettings) return;
            if (!HasUnsavedChanges)
            {
                HasUnsavedChanges = true;
            }
        }

        partial void OnHasUnsavedChangesChanged(bool value) => UpdateWindowTitle();

        private float ResolveSpatialPathDurationMs()
        {
            if (_spatialPathDurationMs.HasValue && _spatialPathDurationMs.Value > 1.0f)
            {
                return _spatialPathDurationMs.Value;
            }

            float maxLayerEnd = 0f;
            foreach (var layer in TimelineVM.Layers)
            {
                if (!layer.Enabled || layer.IsMuted) continue;
                float layerLen;
                if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var frames))
                {
                    layerLen = SimpleMotorFrameCodec.ComputeTotalDurationMs(frames);
                }
                else
                {
                    var env = layer.Envelope ?? new LhfxEnvelope();
                    layerLen = Math.Max(1f, env.AttackMs + env.DecayMs + env.ReleaseMs);
                }
                maxLayerEnd = Math.Max(maxLayerEnd, layer.TimeOffsetMs + layerLen);
            }

            if (maxLayerEnd > 1.0f)
            {
                return Math.Clamp(maxLayerEnd, 50.0f, Math.Max(50.0f, TimelineVM.TotalDurationMs));
            }

            return Math.Max(50.0f, TimelineVM.TotalDurationMs);
        }

        [ObservableProperty]
        private string _statusMessage = "Ready (Creator-First Standalone Mode)";

        [ObservableProperty]
        private bool _canUndo;

        [ObservableProperty]
        private bool _canRedo;

        [ObservableProperty]
        private bool _isIpcConnected;

        [ObservableProperty]
        private bool _hasLiveTelemetry;

        [ObservableProperty]
        private string _liveTelemetrySummary = string.Empty;

        [ObservableProperty]
        private string _liveTelemetryHardwareLabel = "None";

        [ObservableProperty]
        private byte _liveTelemetrySaturationPct;

        [ObservableProperty]
        private byte _liveTelemetryBatteryPct;

        [ObservableProperty]
        private float _liveTelemetryLatencyMs;

        [ObservableProperty]
        private bool _isEmergencyStopped;

        [ObservableProperty]
        private LivePreviewTransportMode _livePreviewMode = LivePreviewTransportMode.AutoShmThenUdp;

        [ObservableProperty]
        private string _udpPreviewEndpoint = $"{LH_IpcConstants.DefaultUdpHost}:{LH_IpcConstants.DefaultUdpPort}";

        [ObservableProperty]
        private string _activeGameId = "creator_preview";

        [ObservableProperty]
        private long _shmDroppedPackets;

        [ObservableProperty]
        private bool _liveAuditionOnEdit;

        partial void OnLiveAuditionOnEditChanged(bool value)
        {
            if (!value && !TimelineVM.IsPlaying)
            {
                StopAllActivePreviewLayers();
            }
        }

        [RelayCommand]
        public void ToggleLiveAuditionOnEdit() => LiveAuditionOnEdit = !LiveAuditionOnEdit;

        public IReadOnlyList<LivePreviewTransportMode> AvailableLivePreviewModes { get; } =
            new[]
            {
                LivePreviewTransportMode.AutoShmThenUdp,
                LivePreviewTransportMode.ShmOnly,
                LivePreviewTransportMode.UdpOnly
            };

        public bool IsUdpEndpointEditable => LivePreviewMode != LivePreviewTransportMode.ShmOnly;

        private LhfxProjectDocument _currentProject;
        private string? _currentFilePath;
        private string? _lastOpenedLhfxPath;

        public MainWindowViewModel()
            : this(customDispatcher: null, loadPersistedSettings: true)
        {
        }

        public MainWindowViewModel(IHapticFeedbackDispatcher? customDispatcher, bool loadPersistedSettings = false)
        {
            _persistSettings = loadPersistedSettings;
            string initialHost = LH_IpcConstants.DefaultUdpHost;
            int initialPort = LH_IpcConstants.DefaultUdpPort;
            LivePreviewTransportMode initialMode = LivePreviewTransportMode.AutoShmThenUdp;

            if (loadPersistedSettings)
            {
                var saved = AppSettingsStore.LoadPreviewSettings();
                if (Enum.TryParse<LivePreviewTransportMode>(saved.TransportMode, ignoreCase: true, out var parsedMode))
                {
                    initialMode = parsedMode;
                }
                if (TryParseHostPort(saved.UdpEndpoint, out string parsedHost, out int parsedPort))
                {
                    initialHost = parsedHost;
                    initialPort = parsedPort;
                }
                _isLoadingSettings = true;
                LivePreviewMode = initialMode;
                UdpPreviewEndpoint = $"{initialHost}:{initialPort}";
                ActiveGameId = string.IsNullOrWhiteSpace(saved.ActiveGameId) ? "creator_preview" : saved.ActiveGameId;
                if (saved.RecentUdpEndpoints != null)
                {
                    _recentUdpEndpoints.AddRange(saved.RecentUdpEndpoints);
                }
                _isLoadingSettings = false;
            }

            if (customDispatcher != null)
            {
                _ipcClient = customDispatcher;
                _autoDispatcher = customDispatcher as AutoHapticFeedbackDispatcher;
                _shmDirectClient = customDispatcher as SafeHapticIpcClient;
            }
            else
            {
                _autoDispatcher = new AutoHapticFeedbackDispatcher(
                    initialMode,
                    initialHost,
                    initialPort);
                _ipcClient = _autoDispatcher;
            }

            _telemetryPollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _telemetryPollTimer.Tick += (_, _) => PollLiveTelemetry();

            ViewportVM = new ViewportViewModel();
            TimelineVM = new TimelineViewModel(_history);
            InspectorVM = new InspectorViewModel(_history);
            TelemetryVM = new TelemetrySimulatorViewModel();

            _currentProject = LhfxProjectDocument.CreateDefault();
            TimelineVM.LoadLayers(_currentProject.Asset.Layers);
            InspectorVM.BindAssetMetadata(_currentProject.Asset);
            if (TimelineVM.SelectedLayer != null)
            {
                InspectorVM.BindLayer(TimelineVM.SelectedLayer);
            }

            _safetyInterceptor.SafetyWarningRaised += (s, msg) =>
            {
                StatusMessage = msg;
            };

            // Safety messages in the active language (localization formatting delegate).
            _safetyInterceptor.MessageFormatter = (code, args) => code switch
            {
                "killswitch" => L10n.Get("msg.safety_killswitch"),
                "trim" => string.Format(L10n.Get("msg.safety_trim"), args.Length > 0 && args[0] is float c ? c : 0f),
                "watchdog" => L10n.Get("msg.safety_watchdog"),
                _ => code
            };

            TimelineVM.SelectedLayerChanged += (s, layer) =>
            {
                if (layer != null) InspectorVM.BindLayer(layer);
                if (ViewportVM.IsSimpleGridMode && !_isCommittingSimpleMotors)
                {
                    if (layer != null)
                        ViewportVM.LoadSimpleMotorsFromLayer(layer, TimelineVM.SelectedFrameIndex >= 0 ? TimelineVM.SelectedFrameIndex : null);
                    else
                        ViewportVM.ClearActiveEffectSteps();
                }
                RefreshSimpleTargetTrackState();
            };

            TimelineVM.FrameSelectionChanged += (s, args) =>
            {
                if (ViewportVM.IsSimpleGridMode && !_isCommittingSimpleMotors && args.Layer != null)
                {
                    ViewportVM.LoadSimpleMotorsFromLayer(args.Layer, args.FrameIndex);
                }
            };

            TimelineVM.Layers.CollectionChanged += (s, e) => RefreshSimpleTargetTrackState();

            ViewportVM.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(ViewportViewModel.SelectedOverlayId) ||
                    e.PropertyName == nameof(ViewportViewModel.IsSimpleGridMode))
                {
                    if (ViewportVM.IsSimpleGridMode)
                    {
                        var target = FindExistingTargetLayer(ViewportVM.SelectedOverlayId, preferredModality: null);
                        if (target != null)
                            ViewportVM.LoadSimpleMotorsFromLayer(target);
                        else
                            ViewportVM.ClearActiveEffectSteps();
                    }
                    RefreshSimpleTargetTrackState();
                }
            };

            ViewportVM.SimpleStepSelected += (s, frameIdx) =>
            {
                var target = TimelineVM.SelectedLayer;
                if (target == null || !LayerMatchesOverlay(target, ViewportVM.SelectedOverlayId))
                {
                    target = FindExistingTargetLayer(ViewportVM.SelectedOverlayId, preferredModality: null);
                }
                if (target != null)
                {
                    TimelineVM.SelectLayerAndFrame(target, frameIdx);
                    ViewportVM.LoadSimpleMotorsFromLayer(target, frameIdx);
                }
            };

            ViewportVM.SimpleStepDeleteRequested += (s, frameIdx) =>
            {
                DeleteSimpleStepFromLayer(frameIdx);
            };

            ViewportVM.SimpleStepDurationChanged += (s, e) =>
            {
                ResizeSimpleStepDuration(e.FrameIndex, e.NewDurationMs);
            };

            ViewportVM.SimpleTransitionSettingsChanged += (s, e) =>
            {
                ApplySimpleTransitionSettings(e.Mode, e.TransitionMs);
            };

            TimelineVM.PlayheadScrubbed += (s, timeMs) =>
            {
                SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying || LiveAuditionOnEdit, allowStoppedPointFallback: false);
            };

            InspectorVM.LayerIdChanged += (s, layer) =>
            {
                if (layer != null) TimelineVM.NotifyLayerRenamed(layer);
            };

            InspectorVM.ApplyViewportBallisticsRequested += (s, e) =>
            {
                ApplyViewportBallisticsToSelectedLayer();
            };

            InspectorVM.BallisticTestShotRequested += (s, e) =>
            {
                TriggerBallisticTestShot();
            };

            InspectorVM.AssetMetadataModified += (s, e) =>
            {
                MarkDirty();
            };

            TelemetryVM.TelemetryBindingsChanged += (s, e) =>
            {
                TelemetryVM.SyncBindingsToAsset(_currentProject.Asset);
                MarkDirty();
                SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
            };

            ViewportVM.TrajectoryPoints.CollectionChanged += (s, e) =>
            {
                if (!_suppressDirtyTracking)
                {
                    if (ViewportVM.TrajectoryPoints.Count < 2)
                    {
                        _spatialPathDurationMs = null;
                    }
                    MarkDirty();
                }
            };

            ViewportVM.HitPointInteracted += (s, e) =>
            {
                SendPreviewFrame(
                    dispatchToHardware: TimelineVM.IsPlaying || LiveAuditionOnEdit,
                    allowStoppedPointFallback: LiveAuditionOnEdit && !TimelineVM.IsPlaying);
            };

            ViewportVM.ViewportParametersChanged += (s, e) =>
            {
                SendPreviewFrame(dispatchToHardware: false, allowStoppedPointFallback: false);
            };

            ViewportVM.DemoCutRequested += (s, e) =>
            {
                SetupDemoCutOnTimeline();
            };

            ViewportVM.SimpleMotorsCommitRequested += (s, args) =>
            {
                AddSimpleMotorsLayer(args);
            };

            TimelineVM.LayerDurationResized += (s, layer) =>
            {
                if (layer == TimelineVM.SelectedLayer)
                {
                    InspectorVM.BindLayer(layer);
                }
                SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
            };

            TimelineVM.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(TimelineViewModel.IsPlaying))
                {
                    if (TimelineVM.IsPlaying)
                    {
                        _safetyInterceptor.ResetWatchdog();
                        _lastPreviewTimeMs = TimelineVM.CurrentTimeMs;
                        _smoothedPlaybackStepMs = 35.0f;
                        SendPreviewFrame(dispatchToHardware: true, allowStoppedPointFallback: false);
                    }
                    else
                    {
                        if (_activePreviewLayerZones.Count > 0 && _ipcClient.IsConnected)
                        {
                            StopAllActivePreviewLayers();
                        }
                        SendPreviewFrame(dispatchToHardware: false, allowStoppedPointFallback: false);
                    }
                }
            };

            TelemetryVM.TelemetryChanged += (s, ctx) =>
            {
                SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
            };

            InspectorVM.LayerModified += (s, e) =>
            {
                if (InspectorVM.Modality == "ems")
                {
                    var (safeInt, safePw, wasTrimmed) = _safetyInterceptor.ValidateEmsPulse(
                        InspectorVM.Intensity,
                        InspectorVM.PulseWidthUs);

                    if (wasTrimmed)
                    {
                        InspectorVM.Intensity = safeInt;
                    }
                }

                TimelineVM.NotifyLayerVisualChanged();
                MarkDirty();
                SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
            };

            _history.HistoryChanged += (s, e) =>
            {
                CanUndo = _history.CanUndo;
                CanRedo = _history.CanRedo;
                MarkDirty();
                // After Undo/Redo or flushing slider history, refresh tracks, Inspector, and Simple Mode steps.
                TimelineVM.RebuildTracks();
                if (TimelineVM.SelectedLayer != null)
                {
                    InspectorVM.BindLayer(TimelineVM.SelectedLayer);
                    if (ViewportVM.IsSimpleGridMode && !_isCommittingSimpleMotors)
                    {
                        int? preferredFrame = TimelineVM.SelectedFrameIndex >= 0
                            ? TimelineVM.SelectedFrameIndex
                            : null;
                        ViewportVM.LoadSimpleMotorsFromLayer(TimelineVM.SelectedLayer, preferredFrame);
                    }
                }
                else if (ViewportVM.IsSimpleGridMode && !_isCommittingSimpleMotors)
                {
                    ViewportVM.ClearActiveEffectSteps();
                }
                RefreshSimpleTargetTrackState();
                SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
            };

            IsIpcConnected = _ipcClient.TryConnect();
            UpdateTransportStatusMessage();
            PollLiveTelemetry();
            _telemetryPollTimer.Start();

            L10n.PropertyChanged += (s, e) =>
            {
                RefreshLocalizedStatus();
                RefreshSimpleTargetTrackState();
            };
            RefreshSimpleTargetTrackState();
        }

        partial void OnLivePreviewModeChanged(LivePreviewTransportMode value)
        {
            OnPropertyChanged(nameof(IsUdpEndpointEditable));
            if (_isLoadingSettings) return;
            PersistPreviewSettings();
            if (_autoDispatcher == null) return;

            IsIpcConnected = _autoDispatcher.SetMode(value);
            UpdateTransportStatusMessage();
        }

        partial void OnUdpPreviewEndpointChanged(string value)
        {
            if (_isLoadingSettings) return;
            if (_autoDispatcher == null)
            {
                if (TryParseHostPort(value, out _, out _)) PersistPreviewSettings();
                return;
            }
            if (ApplyUdpEndpointInternal(value, reportInvalid: false))
            {
                PersistPreviewSettings();
            }
        }

        partial void OnActiveGameIdChanged(string value)
        {
            if (_isLoadingSettings) return;
            PersistPreviewSettings();
        }

        private void PersistPreviewSettings()
        {
            if (!_persistSettings) return;
            string endpoint = TryParseHostPort(UdpPreviewEndpoint, out string h, out int p)
                ? $"{h}:{p}"
                : $"{LH_IpcConstants.DefaultUdpHost}:{LH_IpcConstants.DefaultUdpPort}";
            if (!_recentUdpEndpoints.Contains(endpoint, StringComparer.OrdinalIgnoreCase))
            {
                _recentUdpEndpoints.Insert(0, endpoint);
                if (_recentUdpEndpoints.Count > 8)
                    _recentUdpEndpoints.RemoveRange(8, _recentUdpEndpoints.Count - 8);
            }
            AppSettingsStore.SavePreviewSettings(new PreviewSettings(
                LivePreviewMode.ToString(),
                endpoint,
                string.IsNullOrWhiteSpace(ActiveGameId) ? "creator_preview" : ActiveGameId.Trim(),
                _recentUdpEndpoints));
        }

        [RelayCommand]
        public void ApplyLocalhostUdpPreset()
        {
            UdpPreviewEndpoint = $"{LH_IpcConstants.DefaultUdpHost}:{LH_IpcConstants.DefaultUdpPort}";
            if (LivePreviewMode == LivePreviewTransportMode.ShmOnly)
            {
                LivePreviewMode = LivePreviewTransportMode.AutoShmThenUdp;
            }
            ReconnectLivePreview();
        }

        [RelayCommand]
        public void SendSetActiveGame(string? gameIdOverride = null)
        {
            string targetId = string.IsNullOrWhiteSpace(gameIdOverride) ? ActiveGameId : gameIdOverride.Trim();
            if (string.IsNullOrWhiteSpace(targetId)) targetId = "creator_preview";
            ActiveGameId = targetId;

            if (!_ipcClient.IsConnected)
            {
                IsIpcConnected = _ipcClient.TryConnect();
            }
            if (!_ipcClient.IsConnected)
            {
                StatusMessage = L10n.Get("msg.ipc_standalone");
                return;
            }

            var pkt = SafeHapticIpcClient.CreateSetActiveGamePacket(targetId);
            bool sent = _ipcClient.SendPacket(in pkt);
            StatusMessage = sent
                ? string.Format(L10n.Get("msg.preview_game_sent"), targetId)
                : L10n.Get("msg.ipc_standalone");
        }

        [RelayCommand]
        public void StopCurrentEffectHash()
        {
            string effectId = InspectorVM.EffectId;
            if (string.IsNullOrWhiteSpace(effectId)) return;
            uint hash = LH_EffectHash.ComputeFnv1a32(effectId);

            if (!_ipcClient.IsConnected)
            {
                IsIpcConnected = _ipcClient.TryConnect();
            }
            if (!_ipcClient.IsConnected)
            {
                StatusMessage = L10n.Get("msg.ipc_standalone");
                return;
            }

            var stopPkt = LH_EventPacket.CreateStopByHash(hash, asControlPacket: false);
            bool sent = _ipcClient.SendPacket(in stopPkt);
            StatusMessage = sent
                ? string.Format(L10n.Get("msg.preview_stop_hash_sent"), effectId, hash)
                : L10n.Get("msg.ipc_standalone");
        }

        [RelayCommand]
        public void TriggerBallisticTestShot()
        {
            if (IsEmergencyStopped)
            {
                StatusMessage = L10n.Get("msg.killswitch");
                return;
            }

            var entry = ViewportVM.GetHitPosition();
            var exitDir = InspectorVM.HasBallisticPenetration
                ? new System.Numerics.Vector3(InspectorVM.ExitDirX, InspectorVM.ExitDirY, InspectorVM.ExitDirZ)
                : (ViewportVM.HasBallisticSolution
                    ? ViewportVM.LastBallisticDirection
                    : new System.Numerics.Vector3(0f, 0f, -1f));
            float depth = InspectorVM.PenetrationDepth > 0.001f
                ? Math.Clamp(InspectorVM.PenetrationDepth, 0.01f, 1.0f)
                : (ViewportVM.HasBallisticSolution && ViewportVM.LastBallisticNormalizedDepth > 0.001f
                    ? ViewportVM.LastBallisticNormalizedDepth
                    : 0.75f);
            float exitEnergy = Math.Clamp(InspectorVM.Intensity > 0.01f ? InspectorVM.Intensity : 0.9f, 0.1f, 1.5f);
            float spread = Math.Clamp(ViewportVM.SpreadRadius, 0.01f, 2.50f);
            var zone = new LibreHaptics.Common.Coordinates.TcsVector3(entry.X, entry.Y, entry.Z).DetermineZoneHint();

            if (!_ipcClient.IsConnected)
            {
                IsIpcConnected = _ipcClient.TryConnect();
            }
            if (!_ipcClient.IsConnected)
            {
                StatusMessage = L10n.Get("msg.ipc_standalone");
                return;
            }

            var pkt = LH_EventPacket.CreatePenetration(
                entry,
                exitDir,
                depth,
                exitEnergy,
                spread,
                bus: LH_BusID.CriticalImpact,
                zone: zone,
                flags: LH_Flags.BypassLimiter | LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
            bool sent = _ipcClient.SendPacket(in pkt);
            StatusMessage = sent
                ? string.Format(L10n.Get("msg.ballistic_shot_sent"), depth, exitEnergy)
                : L10n.Get("msg.ipc_standalone");
        }

        [RelayCommand]
        public void SelectPreviewMode(string modeName)
        {
            if (Enum.TryParse<LivePreviewTransportMode>(modeName, ignoreCase: true, out var parsed))
            {
                LivePreviewMode = parsed;
            }
        }

        [RelayCommand]
        public void ReconnectLivePreview()
        {
            if (_autoDispatcher != null)
            {
                if (IsUdpEndpointEditable && !ApplyUdpEndpointInternal(UdpPreviewEndpoint, reportInvalid: true))
                {
                    return;
                }
                IsIpcConnected = _autoDispatcher.TryConnect();
            }
            else
            {
                IsIpcConnected = _ipcClient.TryConnect();
            }
            UpdateTransportStatusMessage();
        }

        private bool ApplyUdpEndpointInternal(string endpointText, bool reportInvalid)
        {
            if (_autoDispatcher == null) return false;
            if (!TryParseHostPort(endpointText, out string host, out int port))
            {
                if (reportInvalid)
                {
                    StatusMessage = L10n.Get("msg.ipc_invalid_endpoint");
                }
                return false;
            }

            IsIpcConnected = _autoDispatcher.ConfigureUdpEndpoint(host, port);
            UpdateTransportStatusMessage();
            return true;
        }

        public static bool TryParseHostPort(string? raw, out string host, out int port)
        {
            host = LH_IpcConstants.DefaultUdpHost;
            port = LH_IpcConstants.DefaultUdpPort;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string trimmed = raw.Trim();
            int colonIdx = trimmed.LastIndexOf(':');
            if (colonIdx > 0 && colonIdx < trimmed.Length - 1)
            {
                string h = trimmed[..colonIdx].Trim();
                string pStr = trimmed[(colonIdx + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(h) && int.TryParse(pStr, out int parsedPort) && parsedPort is >= 1 and <= 65535)
                {
                    host = h;
                    port = parsedPort;
                    return true;
                }
                return false;
            }

            host = trimmed;
            return true;
        }

        private void UpdateTransportStatusMessage()
        {
            if (IsEmergencyStopped)
            {
                StatusMessage = L10n.Get("msg.killswitch");
                return;
            }

            if (!IsIpcConnected)
            {
                StatusMessage = L10n.Get("msg.ipc_standalone");
                return;
            }

            if (_autoDispatcher != null)
            {
                StatusMessage = _autoDispatcher.IsShmActive
                    ? string.Format(L10n.Get("msg.ipc_connected_shm"), _autoDispatcher.ChannelName)
                    : string.Format(L10n.Get("msg.ipc_connected_udp"), _autoDispatcher.UdpHost, _autoDispatcher.UdpPort);
            }
            else
            {
                StatusMessage = L10n.Get("msg.ipc_connected");
            }
        }

        /// <summary>
        /// Refreshes language-dependent messages (persistently visible statuses).
        /// Called on language change; operational statuses (errors) remain until the next action.
        /// </summary>
        private void RefreshLocalizedStatus()
        {
            if (IsEmergencyStopped)
                StatusMessage = L10n.Get("msg.killswitch");
            // Other (operational) statuses refresh on the next user action.
        }

        // File dialogs are handled in Views/MainWindow.axaml.cs and delegate to these methods.

        private bool _isUpdatingPreview;
        private bool _isCommittingSimpleMotors;
        private float _lastPreviewTimeMs;
        private float _smoothedPlaybackStepMs = 35.0f;
        private readonly Dictionary<uint, LH_ZoneHint> _activePreviewLayerZones = new();

        /// <summary>
        /// Polls back-channel compositor telemetry from 128 KB SHM (offset 0x1FF00) and updates status bar properties.
        /// </summary>
        public void PollLiveTelemetry()
        {
            LH_DeviceTelemetry tel = default;
            bool ok = false;
            if (_autoDispatcher != null)
            {
                ok = _autoDispatcher.TryGetTelemetry(out tel);
            }
            else if (_shmDirectClient != null)
            {
                ok = _shmDirectClient.TryGetTelemetry(out tel);
            }

            ShmDroppedPackets = _autoDispatcher?.ShmDroppedPackets ?? _shmDirectClient?.DroppedPackets ?? 0;

            if (ok && ShmTelemetryFormatter.IsPopulated(in tel))
            {
                HasLiveTelemetry = true;
                LiveTelemetryHardwareLabel = ShmTelemetryFormatter.FormatHardwareMask(tel.active_hardware_mask);
                LiveTelemetrySaturationPct = tel.mixer_saturation_pct;
                LiveTelemetryBatteryPct = tel.battery_charge_pct;
                LiveTelemetryLatencyMs = tel.estimated_output_latency_ms;
                LiveTelemetrySummary = ShmTelemetryFormatter.FormatCompactSummary(in tel);
            }
            else
            {
                HasLiveTelemetry = false;
                LiveTelemetrySummary = string.Empty;
                LiveTelemetryHardwareLabel = "None";
                LiveTelemetrySaturationPct = 0;
                LiveTelemetryBatteryPct = 0;
                LiveTelemetryLatencyMs = 0f;
            }
        }

        private void ApplyViewportBallisticsToSelectedLayer()
        {
            var layer = TimelineVM.SelectedLayer;
            if (layer == null || !string.Equals(layer.Modality, "vibro", StringComparison.OrdinalIgnoreCase))
            {
                layer = TimelineVM.Layers.FirstOrDefault(l => string.Equals(l.Modality, "vibro", StringComparison.OrdinalIgnoreCase) && l.Enabled && !l.IsMuted)
                    ?? TimelineVM.Layers.FirstOrDefault();
            }
            if (layer == null) return;

            var entry = ViewportVM.GetHitPosition();
            var exitDir = ViewportVM.HasBallisticSolution
                ? ViewportVM.LastBallisticDirection
                : new System.Numerics.Vector3(0f, 0f, -1f);
            float depth = ViewportVM.HasBallisticSolution && ViewportVM.LastBallisticNormalizedDepth > 0.001f
                ? ViewportVM.LastBallisticNormalizedDepth
                : 0.75f;

            var oldParams = CloneParametersDictionary(layer.Parameters);
            var targetLayer = layer;
            var cmd = new DelegateCommand(
                $"Apply 3D ballistics to {targetLayer.Id}",
                execute: () =>
                {
                    targetLayer.Parameters ??= new Dictionary<string, object>();
                    targetLayer.Parameters["penetration_depth"] = MathF.Round(depth, 3);
                    targetLayer.Parameters["exit_dir_x"] = MathF.Round(exitDir.X, 3);
                    targetLayer.Parameters["exit_dir_y"] = MathF.Round(exitDir.Y, 3);
                    targetLayer.Parameters["exit_dir_z"] = MathF.Round(exitDir.Z, 3);
                },
                undo: () =>
                {
                    targetLayer.Parameters = CloneParametersDictionary(oldParams);
                });

            _history.ExecuteCommand(cmd);
            InspectorVM.BindLayer(targetLayer);
            StatusMessage = string.Format(L10n.Get("msg.ballistics_applied"), targetLayer.Id, depth, entry.Z >= 0f ? "front" : "back");
        }

        private void StopAllActivePreviewLayers()
        {
            if (_activePreviewLayerZones.Count == 0) return;
            foreach (var hash in _activePreviewLayerZones.Keys.ToList())
            {
                var stopPkt = LH_EventPacket.CreateStopByHash(hash, asControlPacket: false);
                _ipcClient.SendPacket(in stopPkt);
            }
            _activePreviewLayerZones.Clear();
        }

        private void SetupDemoCutOnTimeline()
        {
            const float DemoClipDurationMs = 180.0f;
            _spatialPathDurationMs = DemoClipDurationMs;
            TimelineVM.TotalDurationMs = 1000.0f;
            TimelineVM.LoopStartMs = 0.0f;
            TimelineVM.LoopEndMs = 1000.0f;
            TimelineVM.CurrentTimeMs = 0.0f;

            var cutLayer = TimelineVM.Layers.FirstOrDefault(l => l.Id == "demo_sword_cut");
            if (cutLayer == null)
            {
                cutLayer = new LhfxLayer
                {
                    Id = "demo_sword_cut",
                    Modality = "vibro",
                    Enabled = true,
                    TimeOffsetMs = 0.0f,
                    Envelope = new LhfxEnvelope
                    {
                        AttackMs = 1.0f,
                        DecayMs = DemoClipDurationMs - 1.0f,
                        SustainLevel = 0.0f,
                        ReleaseMs = 0.0f,
                        CurveType = "exponential_decay"
                    },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 1.0f,
                        ["sharpness"] = 0.9f,
                        ["base_freq_hz"] = 220.0f,
                        ["wave_shape"] = "sine",
                        ["active_braking"] = true
                    }
                };
                TimelineVM.Layers.Add(cutLayer);
            }
            else
            {
                // Refresh existing demo layer parameters to a realistic ~180 ms slash.
                cutLayer.Modality = "vibro";
                cutLayer.Enabled = true;
                cutLayer.TimeOffsetMs = 0.0f;
                cutLayer.Envelope ??= new LhfxEnvelope();
                cutLayer.Envelope.AttackMs = 1.0f;
                cutLayer.Envelope.DecayMs = DemoClipDurationMs - 1.0f;
                cutLayer.Envelope.SustainLevel = 0.0f;
                cutLayer.Envelope.ReleaseMs = 0.0f;
                cutLayer.Envelope.CurveType = "exponential_decay";
            }

            TimelineVM.SelectedLayer = cutLayer;
            TimelineVM.UpdateActiveLiveEnergy();

            if (ViewportVM.TrajectoryPoints.Count >= 2)
            {
                var startPos = CatmullRomSpline.EvaluatePath(ViewportVM.TrajectoryPoints, 0.0f);
                ViewportVM.SetHitPosition(startPos, triggerTrajectoryNode: false, notifyAudition: false);
            }

            _safetyInterceptor.ResetWatchdog();
            SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
        }

        /// <summary>
        /// Refreshes the active effect label in Simple Mode and the state of the Append/Create and Update Step buttons.
        /// </summary>
        private void RefreshSimpleTargetTrackState()
        {
            string overlayId = ViewportVM.SelectedOverlayId;
            var sel = TimelineVM.SelectedLayer;

            bool selMatchesOverlay = sel != null && LayerMatchesOverlay(sel, overlayId);
            ViewportVM.CanUpdateSelectedClip = selMatchesOverlay;

            var targetLayer = FindExistingTargetLayer(overlayId, preferredModality: null);
            ViewportVM.HasTargetEffect = targetLayer != null;

            if (targetLayer != null)
            {
                var frames = SimpleMotorFrameCodec.ParseFramesOrFallback(targetLayer);
                float totalMs = frames.Count > 0
                    ? SimpleMotorFrameCodec.ComputeTotalDurationMs(frames)
                    : targetLayer.Envelope.AttackMs + targetLayer.Envelope.DecayMs + targetLayer.Envelope.ReleaseMs;
                ViewportVM.ActiveTargetTrackLabel = $"{targetLayer.EffectiveTrackId} ({totalMs:F0} ms)";
            }
            else
            {
                ViewportVM.ActiveTargetTrackLabel = L10n.Get("simple.target_track_new");
            }
        }

        private LhfxLayer? FindExistingTargetLayer(string overlayId, string? preferredModality)
        {
            // 1. Prefer the currently selected layer if it matches the overlay (and optional modality).
            var sel = TimelineVM.SelectedLayer;
            if (sel != null && LayerMatchesOverlay(sel, overlayId) &&
                (preferredModality == null || string.Equals(sel.Modality, preferredModality, StringComparison.OrdinalIgnoreCase)))
            {
                return sel;
            }

            // 2. If a sibling track on the same overlay is selected (e.g., TrueGear Vibro <-> EMS), look for a matching modality at the same index.
            for (int i = TimelineVM.Layers.Count - 1; i >= 0; i--)
            {
                var l = TimelineVM.Layers[i];
                if (LayerMatchesOverlay(l, overlayId) &&
                    (preferredModality == null || string.Equals(l.Modality, preferredModality, StringComparison.OrdinalIgnoreCase)))
                {
                    return l;
                }
            }

            return null;
        }

        private static bool LayerMatchesOverlay(LhfxLayer layer, string overlayId)
        {
            return layer.DeviceFilter != null &&
                   layer.DeviceFilter.Any(d => ViewportViewModel.OverlayMatchesDeviceId(overlayId, d));
        }

        private string GenerateNextTrackId(string overlayId, string modality, bool includeModalitySuffix)
        {
            string prefix = includeModalitySuffix ? $"{overlayId}_{modality}" : overlayId;
            var existingTrackIds = new HashSet<string>(
                TimelineVM.Layers.Select(l => l.EffectiveTrackId)
                    .Concat(TimelineVM.Layers.Select(l => l.Id)),
                StringComparer.OrdinalIgnoreCase);

            int idx = 1;
            while (existingTrackIds.Contains($"{prefix}_{idx}"))
            {
                idx++;
            }
            return $"{prefix}_{idx}";
        }

        private static string ResolveEmsMuscleHint(IReadOnlyList<SimpleMotorNode> motors)
        {
            if (motors.All(m => m.Zone == LH_ZoneHint.ArmLeft)) return "arm_l";
            if (motors.All(m => m.Zone == LH_ZoneHint.ArmRight)) return "arm_r";
            if (motors.All(m => m.Zone is LH_ZoneHint.ArmLeft or LH_ZoneHint.ArmRight)) return "arms";
            if (motors.All(m => !m.IsFront)) return "dorsal";
            return "pectoral";
        }

        private static Dictionary<string, float> BuildMotorIntensityMap(IReadOnlyList<SimpleMotorNode> motors)
        {
            var map = new Dictionary<string, float>(motors.Count);
            foreach (var m in motors)
            {
                map[m.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
                    MathF.Round(Math.Clamp(m.Intensity, 0.05f, 1.0f), 3);
            }
            return map;
        }

        private static string? ResolveZoneHintForMotors(IReadOnlyList<SimpleMotorNode> motors)
        {
            return motors.Select(m => m.Zone).Distinct().Count() == 1
                ? motors[0].Zone.ToString()
                : null;
        }

        /// <summary>
        /// Builds or merges sequential steps (frames) into ONE unified haptic effect (LhfxLayer) on the timeline.
        /// For TrueGear (vibro + EMS), keeps both overlay tracks synchronized in parallel.
        /// </summary>
        private void AddSimpleMotorsLayer(SimpleMotorsCommitEventArgs args)
        {
            if (args.SelectedMotors.Count == 0)
            {
                StatusMessage = L10n.Get("msg.simple_none_selected");
                return;
            }

            if (args.CommitMode == SimpleCommitMode.UpdateSelectedClip)
            {
                UpdateSelectedSimpleClipFromGrid(args);
                return;
            }

            // Split into modality groups (e.g., TrueGear: torso vibro + bicep EMS on separate tracks).
            var groups = new List<(string Modality, List<SimpleMotorNode> Motors)>();
            var vibroMotors = args.SelectedMotors.Where(m => !m.IsEms).ToList();
            var emsMotors = args.SelectedMotors.Where(m => m.IsEms).ToList();
            if (vibroMotors.Count > 0) groups.Add(("vibro", vibroMotors));
            if (emsMotors.Count > 0) groups.Add(("ems", emsMotors));

            bool overlayHasBothModalities = string.Equals(args.OverlayId, "truegear_vest", StringComparison.OrdinalIgnoreCase);
            float duration = Math.Clamp(args.DurationMs, 10.0f, 5000.0f);
            float snap = TimelineVM.GetSnapIntervalMs();

            // Compute the shared end time of the existing effect (to sync mixed groups such as TrueGear Vibro + EMS).
            float? synchronizedAppendAbsMs = null;
            if (args.CommitMode == SimpleCommitMode.AppendToActiveTrack)
            {
                foreach (var (modality, _) in groups)
                {
                    var match = FindExistingTargetLayer(args.OverlayId, modality);
                    if (match != null)
                    {
                        var existingFrames = SimpleMotorFrameCodec.ParseFramesOrFallback(match);
                        float existingEndAbs = match.TimeOffsetMs + SimpleMotorFrameCodec.ComputeTotalDurationMs(existingFrames);
                        if (!synchronizedAppendAbsMs.HasValue || existingEndAbs > synchronizedAppendAbsMs.Value)
                        {
                            synchronizedAppendAbsMs = existingEndAbs;
                        }
                    }
                }
            }

            var undoCommands = new List<IUndoableCommand>(groups.Count);
            LhfxLayer? primaryTouchedLayer = null;
            int primaryFrameIndex = 0;
            bool mergedIntoExisting = false;
            float finalEffectEndAbs = TimelineVM.CurrentTimeMs;
            System.Numerics.Vector3 lastCentroid = System.Numerics.Vector3.Zero;

            foreach (var (modality, groupMotors) in groups)
            {
                System.Numerics.Vector3 weightedSum = System.Numerics.Vector3.Zero;
                float weightSum = 0.0f;
                foreach (var m in groupMotors)
                {
                    float w = Math.Clamp(m.Intensity, 0.05f, 1.0f);
                    weightedSum += m.PositionTcs * w;
                    weightSum += w;
                }
                lastCentroid = weightSum > 0.0f ? weightedSum / weightSum : System.Numerics.Vector3.Zero;

                var intensityMap = BuildMotorIntensityMap(groupMotors);
                LhfxLayer? existingLayer = args.CommitMode == SimpleCommitMode.AppendToActiveTrack
                    ? FindExistingTargetLayer(args.OverlayId, modality)
                    : null;

                if (existingLayer != null)
                {
                    mergedIntoExisting = true;
                    var oldParams = CloneParametersDictionary(existingLayer.Parameters);
                    var oldEnv = CloneEnvelope(existingLayer.Envelope);
                    string? oldZone = existingLayer.ZoneHint;

                    var frames = SimpleMotorFrameCodec.ParseFramesOrFallback(existingLayer);
                    float existingEndLocal = SimpleMotorFrameCodec.ComputeTotalDurationMs(frames);
                    float existingEndAbs = existingLayer.TimeOffsetMs + existingEndLocal;

                    // If the user deliberately moved the playhead past the end of the effect, keep a gap within the same effect;
                    // otherwise append the new step directly after the previous step.
                    float newLocalStart = TimelineVM.CurrentTimeMs > existingEndAbs + 1.0f
                        ? MathF.Round((TimelineVM.CurrentTimeMs - existingLayer.TimeOffsetMs) / snap) * snap
                        : existingEndLocal;

                    frames.Add(new SimpleMotorFrame
                    {
                        StartMs = Math.Max(0.0f, newLocalStart),
                        DurationMs = duration,
                        MotorIntensities = new Dictionary<string, float>(intensityMap)
                    });

                    var newFramesSnapshot = SimpleMotorFrameCodec.CloneFrames(frames);
                    string? newZone = existingLayer.ZoneHint == ResolveZoneHintForMotors(groupMotors)
                        ? existingLayer.ZoneHint
                        : null;

                    int addedStepIdx = newFramesSnapshot.Count - 1;
                    float effectEndAbs = existingLayer.TimeOffsetMs + SimpleMotorFrameCodec.ComputeTotalDurationMs(newFramesSnapshot);
                    if (effectEndAbs > finalEffectEndAbs) finalEffectEndAbs = effectEndAbs;

                    var layerRef = existingLayer;
                    undoCommands.Add(new DelegateCommand(
                        $"Merged step #{addedStepIdx + 1} into effect {layerRef.Id}",
                        execute: () =>
                        {
                            SimpleMotorFrameCodec.ApplyFramesToLayer(layerRef, newFramesSnapshot);
                            layerRef.ZoneHint = newZone;
                        },
                        undo: () =>
                        {
                            layerRef.Parameters = CloneParametersDictionary(oldParams);
                            layerRef.Envelope = CloneEnvelope(oldEnv);
                            layerRef.ZoneHint = oldZone;
                        }));

                    primaryTouchedLayer ??= existingLayer;
                    primaryFrameIndex = addedStepIdx;
                }
                else
                {
                    string trackId = GenerateNextTrackId(args.OverlayId, modality, includeModalitySuffix: overlayHasBothModalities);
                    float startOffsetMs = args.CommitMode == SimpleCommitMode.AppendToActiveTrack && synchronizedAppendAbsMs.HasValue
                        ? synchronizedAppendAbsMs.Value
                        : TimelineVM.CurrentTimeMs;

                    var initialFrames = new List<SimpleMotorFrame>
                    {
                        new SimpleMotorFrame
                        {
                            StartMs = 0.0f,
                            DurationMs = duration,
                            MotorIntensities = new Dictionary<string, float>(intensityMap)
                        }
                    };

                    var parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = MathF.Round(groupMotors.Max(m => Math.Clamp(m.Intensity, 0.05f, 1.0f)), 3),
                        ["sharpness"] = 0.85f,
                        ["base_freq_hz"] = modality == "ems" ? 90.0f : 180.0f,
                        ["wave_shape"] = "sine",
                        ["active_braking"] = true,
                    };
                    if (modality == "ems")
                    {
                        parameters["pulse_width_us"] = 220;
                        parameters["frequency_hz"] = 90.0f;
                        parameters["muscle_group_hint"] = ResolveEmsMuscleHint(groupMotors);
                    }

                    var layer = new LhfxLayer
                    {
                        Id = trackId,
                        TrackId = trackId,
                        Modality = modality,
                        Enabled = true,
                        TimeOffsetMs = Math.Max(0.0f, startOffsetMs),
                        ZoneHint = ResolveZoneHintForMotors(groupMotors),
                        DeviceFilter = new List<string> { args.OverlayId },
                        Envelope = new LhfxEnvelope(),
                        Parameters = parameters
                    };
                    SimpleMotorFrameCodec.SetTransitionSettings(layer, ViewportVM.SimpleTransitionMode, ViewportVM.SimpleTransitionMs);
                    SimpleMotorFrameCodec.ApplyFramesToLayer(layer, initialFrames);

                    float effectEndAbs = layer.TimeOffsetMs + duration;
                    if (effectEndAbs > finalEffectEndAbs) finalEffectEndAbs = effectEndAbs;

                    undoCommands.Add(new AddLayerCommand(TimelineVM.Layers, layer, l => TimelineVM.SelectedLayer = l));
                    primaryTouchedLayer ??= layer;
                    primaryFrameIndex = 0;
                }
            }

            if (finalEffectEndAbs > TimelineVM.TotalDurationMs && TimelineVM.TotalDurationMs < 10000.0f)
            {
                TimelineVM.TotalDurationMs = Math.Min(10000.0f, MathF.Ceiling(finalEffectEndAbs / 1000.0f) * 1000.0f);
            }

            _isCommittingSimpleMotors = true;
            try
            {
                ViewportVM.SetHitPosition(lastCentroid);
                IUndoableCommand rootCmd = undoCommands.Count == 1
                    ? undoCommands[0]
                    : new CompositeCommand($"Merged effect ({args.OverlayId})", undoCommands);
                TimelineVM.ExecuteUndoable(rootCmd);

                if (primaryTouchedLayer != null)
                {
                    TimelineVM.SelectLayerAndFrame(primaryTouchedLayer, primaryFrameIndex);
                    InspectorVM.BindLayer(primaryTouchedLayer);
                    ViewportVM.LoadSimpleMotorsFromLayer(primaryTouchedLayer, primaryFrameIndex);
                }

                // Move the playhead to the end of the merged effect, ready for the next step.
                TimelineVM.CurrentTimeMs = Math.Clamp(finalEffectEndAbs, 0.0f, TimelineVM.TotalDurationMs);
            }
            finally
            {
                _isCommittingSimpleMotors = false;
            }

            RefreshSimpleTargetTrackState();
            if (mergedIntoExisting && primaryTouchedLayer != null)
            {
                var allFrames = SimpleMotorFrameCodec.ParseFramesOrFallback(primaryTouchedLayer);
                StatusMessage = string.Format(
                    L10n.Get("msg.simple_merged_step"),
                    primaryTouchedLayer.Id,
                    allFrames.Count,
                    SimpleMotorFrameCodec.ComputeTotalDurationMs(allFrames));
            }
            else
            {
                StatusMessage = string.Format(
                    L10n.Get("msg.simple_added_layer"),
                    args.SelectedMotors.Count,
                    primaryTouchedLayer?.TimeOffsetMs ?? TimelineVM.CurrentTimeMs);
            }
            SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
        }

        private void UpdateSelectedSimpleClipFromGrid(SimpleMotorsCommitEventArgs args)
        {
            var target = TimelineVM.SelectedLayer;
            if (target == null)
            {
                StatusMessage = L10n.Get("msg.simple_no_clip_selected");
                return;
            }

            // Filter motors matching the edited effect's modality (or all when there is no conflict).
            bool targetIsEms = string.Equals(target.Modality, "ems", StringComparison.OrdinalIgnoreCase);
            var matchingMotors = args.SelectedMotors.Where(m => m.IsEms == targetIsEms).ToList();
            if (matchingMotors.Count == 0) matchingMotors = args.SelectedMotors.ToList();

            var frames = SimpleMotorFrameCodec.ParseFramesOrFallback(target);
            int frameIdx = ViewportVM.ActiveStepIndex;
            if (frameIdx < 0 || frameIdx >= frames.Count)
                frameIdx = Math.Clamp(TimelineVM.SelectedFrameIndex, 0, Math.Max(0, frames.Count - 1));

            float duration = Math.Clamp(args.DurationMs, 10.0f, 5000.0f);
            var newMap = BuildMotorIntensityMap(matchingMotors);

            var oldParams = CloneParametersDictionary(target.Parameters);
            var oldEnv = CloneEnvelope(target.Envelope);
            string? oldZone = target.ZoneHint;

            if (frames.Count == 0)
            {
                frames.Add(new SimpleMotorFrame
                {
                    StartMs = 0.0f,
                    DurationMs = duration,
                    MotorIntensities = new Dictionary<string, float>(newMap)
                });
                frameIdx = 0;
            }
            else
            {
                float oldStepDuration = frames[frameIdx].DurationMs;
                float deltaDur = duration - oldStepDuration;
                frames[frameIdx].DurationMs = duration;
                frames[frameIdx].MotorIntensities = new Dictionary<string, float>(newMap);

                // Shift subsequent steps by the duration delta of the edited step.
                if (MathF.Abs(deltaDur) > 0.01f)
                {
                    for (int i = frameIdx + 1; i < frames.Count; i++)
                    {
                        frames[i].StartMs = Math.Max(0.0f, frames[i].StartMs + deltaDur);
                    }
                }
            }

            var newFramesSnapshot = SimpleMotorFrameCodec.CloneFrames(frames);
            string? newZone = ResolveZoneHintForMotors(matchingMotors);
            if (newFramesSnapshot.Count > 1) newZone = null;

            var cmd = new DelegateCommand(
                $"Updated step #{frameIdx + 1} in {target.Id}",
                execute: () =>
                {
                    SimpleMotorFrameCodec.ApplyFramesToLayer(target, newFramesSnapshot);
                    target.ZoneHint = newZone;
                },
                undo: () =>
                {
                    target.Parameters = CloneParametersDictionary(oldParams);
                    target.Envelope = CloneEnvelope(oldEnv);
                    target.ZoneHint = oldZone;
                });

            _isCommittingSimpleMotors = true;
            try
            {
                TimelineVM.ExecuteUndoable(cmd);
                TimelineVM.SelectLayerAndFrame(target, frameIdx);
                InspectorVM.BindLayer(target);
                ViewportVM.LoadSimpleMotorsFromLayer(target, frameIdx);
            }
            finally
            {
                _isCommittingSimpleMotors = false;
            }

            RefreshSimpleTargetTrackState();
            StatusMessage = string.Format(L10n.Get("msg.simple_updated_step"), frameIdx + 1, target.Id, matchingMotors.Count);
            SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
        }

        private void DeleteSimpleStepFromLayer(int frameIndex)
        {
            var target = TimelineVM.SelectedLayer;
            if (target == null) return;

            var frames = SimpleMotorFrameCodec.ParseFramesOrFallback(target);
            if (frames.Count <= 1 || frameIndex < 0 || frameIndex >= frames.Count) return;

            var oldParams = CloneParametersDictionary(target.Parameters);
            var oldEnv = CloneEnvelope(target.Envelope);
            string? oldZone = target.ZoneHint;

            float removedDuration = frames[frameIndex].DurationMs;
            frames.RemoveAt(frameIndex);
            for (int i = frameIndex; i < frames.Count; i++)
            {
                frames[i].StartMs = Math.Max(0.0f, frames[i].StartMs - removedDuration);
            }
            var newFramesSnapshot = SimpleMotorFrameCodec.CloneFrames(frames);
            int nextSelected = Math.Clamp(frameIndex, 0, newFramesSnapshot.Count - 1);

            var cmd = new DelegateCommand(
                $"Removed step #{frameIndex + 1} from {target.Id}",
                execute: () => SimpleMotorFrameCodec.ApplyFramesToLayer(target, newFramesSnapshot),
                undo: () =>
                {
                    target.Parameters = CloneParametersDictionary(oldParams);
                    target.Envelope = CloneEnvelope(oldEnv);
                    target.ZoneHint = oldZone;
                });

            _isCommittingSimpleMotors = true;
            try
            {
                TimelineVM.ExecuteUndoable(cmd);
                TimelineVM.SelectLayerAndFrame(target, nextSelected);
                InspectorVM.BindLayer(target);
                ViewportVM.LoadSimpleMotorsFromLayer(target, nextSelected);
            }
            finally
            {
                _isCommittingSimpleMotors = false;
            }

            RefreshSimpleTargetTrackState();
            SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
        }

        private void ResizeSimpleStepDuration(int frameIndex, float newDurationMs)
        {
            var target = TimelineVM.SelectedLayer;
            if (target == null || !LayerMatchesOverlay(target, ViewportVM.SelectedOverlayId))
            {
                target = FindExistingTargetLayer(ViewportVM.SelectedOverlayId, preferredModality: null);
            }
            if (target == null) return;

            var frames = SimpleMotorFrameCodec.ParseFramesOrFallback(target);
            if (frameIndex < 0 || frameIndex >= frames.Count) return;

            float clampedDur = Math.Clamp(newDurationMs, 10.0f, 5000.0f);
            float oldStepDuration = frames[frameIndex].DurationMs;
            if (MathF.Abs(clampedDur - oldStepDuration) < 0.05f) return;

            var oldParams = CloneParametersDictionary(target.Parameters);
            var oldEnv = CloneEnvelope(target.Envelope);
            string? oldZone = target.ZoneHint;

            float deltaDur = clampedDur - oldStepDuration;
            frames[frameIndex].DurationMs = clampedDur;
            for (int i = frameIndex + 1; i < frames.Count; i++)
            {
                frames[i].StartMs = Math.Max(0.0f, frames[i].StartMs + deltaDur);
            }
            var newFramesSnapshot = SimpleMotorFrameCodec.CloneFrames(frames);

            float newEndAbs = target.TimeOffsetMs + SimpleMotorFrameCodec.ComputeTotalDurationMs(newFramesSnapshot);
            if (newEndAbs > TimelineVM.TotalDurationMs && TimelineVM.TotalDurationMs < 10000.0f)
            {
                TimelineVM.TotalDurationMs = Math.Min(10000.0f, MathF.Ceiling(newEndAbs / 1000.0f) * 1000.0f);
            }

            var cmd = new DelegateCommand(
                $"Changed step #{frameIndex + 1} duration in {target.Id} ({clampedDur:F0} ms)",
                execute: () => SimpleMotorFrameCodec.ApplyFramesToLayer(target, newFramesSnapshot),
                undo: () =>
                {
                    target.Parameters = CloneParametersDictionary(oldParams);
                    target.Envelope = CloneEnvelope(oldEnv);
                    target.ZoneHint = oldZone;
                });

            _isCommittingSimpleMotors = true;
            try
            {
                TimelineVM.ExecuteUndoable(cmd);
                TimelineVM.SelectLayerAndFrame(target, frameIndex);
                InspectorVM.BindLayer(target);
                ViewportVM.LoadSimpleMotorsFromLayer(target, frameIndex);
            }
            finally
            {
                _isCommittingSimpleMotors = false;
            }

            RefreshSimpleTargetTrackState();
            StatusMessage = string.Format(L10n.Get("msg.simple_step_resized"), frameIndex + 1, clampedDur, SimpleMotorFrameCodec.ComputeTotalDurationMs(newFramesSnapshot));
            SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
        }

        private void ApplySimpleTransitionSettings(string mode, float transitionMs)
        {
            string overlayId = ViewportVM.SelectedOverlayId;
            var targets = new List<LhfxLayer>();

            var sel = TimelineVM.SelectedLayer;
            if (sel != null && LayerMatchesOverlay(sel, overlayId) && SimpleMotorFrameCodec.HasExplicitFrames(sel))
            {
                targets.Add(sel);
            }
            else
            {
                foreach (var l in TimelineVM.Layers)
                {
                    if (LayerMatchesOverlay(l, overlayId) && SimpleMotorFrameCodec.HasExplicitFrames(l))
                    {
                        targets.Add(l);
                    }
                }
            }

            if (targets.Count == 0) return;

            string cleanMode = SimpleMotorFrameCodec.NormalizeTransitionMode(mode);
            float cleanMs = Math.Clamp(transitionMs, 0.0f, 500.0f);

            var cmds = new List<IUndoableCommand>(targets.Count);
            foreach (var layer in targets)
            {
                var (prevMode, prevMs) = SimpleMotorFrameCodec.GetTransitionSettings(layer);
                if (string.Equals(prevMode, cleanMode, StringComparison.OrdinalIgnoreCase) &&
                    MathF.Abs(prevMs - cleanMs) < 0.1f)
                {
                    continue;
                }

                var layerRef = layer;
                cmds.Add(new DelegateCommand(
                    $"Transition mode {layerRef.Id}: {cleanMode}",
                    execute: () => SimpleMotorFrameCodec.SetTransitionSettings(layerRef, cleanMode, cleanMs),
                    undo: () => SimpleMotorFrameCodec.SetTransitionSettings(layerRef, prevMode, prevMs)));
            }

            if (cmds.Count == 0) return;

            _isCommittingSimpleMotors = true;
            try
            {
                IUndoableCommand root = cmds.Count == 1
                    ? cmds[0]
                    : new CompositeCommand($"Transition mode ({overlayId}): {cleanMode}", cmds);
                TimelineVM.ExecuteUndoable(root);
                TimelineVM.NotifyLayerDurationResized(targets[0]);
            }
            finally
            {
                _isCommittingSimpleMotors = false;
            }

            SendPreviewFrame(dispatchToHardware: TimelineVM.IsPlaying, allowStoppedPointFallback: false);
        }

        private static Dictionary<string, object> CloneParametersDictionary(Dictionary<string, object>? source)
        {
            var copy = new Dictionary<string, object>();
            if (source == null) return copy;
            foreach (var kv in source)
            {
                if (kv.Value is IEnumerable<SimpleMotorFrame> frames)
                    copy[kv.Key] = SimpleMotorFrameCodec.CloneFrames(frames);
                else if (kv.Value is Dictionary<string, float> floatDict)
                    copy[kv.Key] = new Dictionary<string, float>(floatDict);
                else
                    copy[kv.Key] = kv.Value;
            }
            return copy;
        }

        private static LhfxEnvelope CloneEnvelope(LhfxEnvelope? env)
        {
            if (env == null) return new LhfxEnvelope();
            return new LhfxEnvelope
            {
                AttackMs = env.AttackMs,
                DecayMs = env.DecayMs,
                SustainLevel = env.SustainLevel,
                ReleaseMs = env.ReleaseMs,
                CurveType = env.CurveType
            };
        }

        private void SendPreviewFrame(bool dispatchToHardware = false, bool allowStoppedPointFallback = false)
        {
            if (_isUpdatingPreview || _safetyInterceptor.IsEmergencyStopped) return;
            _isUpdatingPreview = true;
            try
            {
                bool shouldDispatch = dispatchToHardware && _ipcClient.IsConnected;

                if (ViewportVM.TrajectoryPoints.Count >= 2 && (TimelineVM.IsPlaying || TimelineVM.CurrentTimeMs > 0))
                {
                    float pathDurationMs = ResolveSpatialPathDurationMs();
                    float progress = pathDurationMs > 0 ? Math.Clamp(TimelineVM.CurrentTimeMs / pathDurationMs, 0f, 1f) : 0f;
                    var animPos = CatmullRomSpline.EvaluatePath(ViewportVM.TrajectoryPoints, progress);
                    ViewportVM.SetHitPosition(animPos, triggerTrajectoryNode: false, notifyAudition: false);
                }

                // Evaluate multi-step frames for 2D grid live preview highlight.
                Dictionary<int, float>? liveOverlayMotors = null;
                if (EvaluateActiveMotorFramesAtTime(TimelineVM.CurrentTimeMs, ViewportVM.SelectedOverlayId, out var frameMotors, out var framePos, out float frameSpread, out _))
                {
                    liveOverlayMotors = frameMotors;
                    if (TimelineVM.IsPlaying)
                    {
                        ViewportVM.SetHitPosition(framePos, triggerTrajectoryNode: false, notifyAudition: false);
                        ViewportVM.SetSpreadRadiusSilent(frameSpread);
                    }
                }

                if (ViewportVM.IsSimpleGridMode)
                {
                    ViewportVM.UpdateLivePreviewMotors(TimelineVM.IsPlaying ? liveOverlayMotors : null);
                }

                var hitPos = ViewportVM.GetHitPosition();

                // Build live TelemetryContext (game + packet variables + current TCS hit point + asset bindings).
                var evalCtx = new TelemetryContext();
                TelemetryVM.CopyContextInto(evalCtx);
                evalCtx.SetVariable("pos_x", hitPos.X);
                evalCtx.SetVariable("pos_y", hitPos.Y);
                evalCtx.SetVariable("pos_z", hitPos.Z);
                var evaluatedBindings = EvaluatePreviewBindings(_currentProject.Asset, evalCtx);
                float dynamicEnergyMult = evaluatedBindings.TryGetValue("dynamic_energy", out float de)
                    ? Math.Clamp(de, 0.0f, 2.0f)
                    : 1.0f;

                float rawEnergy = (TimelineVM.IsPlaying ? TimelineVM.ActiveLiveEnergy : (TimelineVM.ActiveLiveEnergy > 0.001f ? TimelineVM.ActiveLiveEnergy : 1.0f))
                                   * dynamicEnergyMult;

                // Watchdog accumulates only actual elapsed playback time; loop wrap resets the cycle.
                float deltaMs = 0.0f;
                if (TimelineVM.IsPlaying)
                {
                    if (TimelineVM.CurrentTimeMs < _lastPreviewTimeMs)
                    {
                        _safetyInterceptor.ResetWatchdog();
                    }
                    else
                    {
                        float rawStepMs = TimelineVM.CurrentTimeMs - _lastPreviewTimeMs;
                        deltaMs = Math.Clamp(rawStepMs, 0.0f, 50.0f);
                        if (rawStepMs >= 5.0f && rawStepMs <= 200.0f)
                        {
                            _smoothedPlaybackStepMs = (_smoothedPlaybackStepMs * 0.7f) + (Math.Clamp(rawStepMs, 16.0f, 80.0f) * 0.3f);
                        }
                    }
                }
                _lastPreviewTimeMs = TimelineVM.CurrentTimeMs;

                var (safeEnergy, timeoutReached) = _safetyInterceptor.UpdateWatchdog(rawEnergy, deltaMs);
                if (timeoutReached && TimelineVM.IsPlaying && _ipcClient.IsConnected)
                {
                    TimelineVM.Stop();
                }

                float fallbackSharpness = TelemetryVM.CalculatedSharpness;
                float fallbackFreq = TelemetryVM.CalculatedFreq;
                var currentFrameActive = new Dictionary<uint, LH_ZoneHint>();
                bool anyActiveEms = false;
                bool anyActiveVibro = false;
                float peakActiveSharpness = fallbackSharpness;

                bool anySolo = TimelineVM.HasAnySoloLayer;
                float tMs = TimelineVM.CurrentTimeMs;

                // Per-layer independent live preview dispatch (matches Player multi-voice ReplaceByHash/StopByHash).
                foreach (var layer in TimelineVM.Layers)
                {
                    if (!layer.Enabled || layer.IsMuted) continue;
                    if (anySolo && !layer.IsSolo) continue;

                    float localTime = tMs - layer.TimeOffsetMs;
                    if (localTime < 0.0f) continue;

                    var p = layer.Parameters;
                    string modality = layer.Modality ?? "vibro";
                    bool isEms = string.Equals(modality, "ems", StringComparison.OrdinalIgnoreCase);
                    bool isVibro = string.Equals(modality, "vibro", StringComparison.OrdinalIgnoreCase);
                    if (!isEms && !isVibro) continue;

                    float durScale = Math.Clamp(
                        ResolvePreviewParam(layer.Id, p, "duration_scale", null, 1.0f, evalCtx, evaluatedBindings),
                        0.05f, 10.0f);

                    float baseIntensity = Math.Clamp(
                        ResolvePreviewParam(layer.Id, p, "intensity", "energy", 0.8f, evalCtx, evaluatedBindings),
                        0.0f, 1.5f);

                    float layerEnergy = 0f;
                    float resolvedDecayMs = 45f;
                    System.Numerics.Vector3 layerPos = hitPos;
                    float layerSpread = ViewportVM.SpreadRadius;
                    bool isMotorFrameLayer = false;
                    LH_ZoneHint? motorClusterZone = null;
                    LH_ZoneHint layerZone;

                    if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var frames))
                    {
                        isMotorFrameLayer = true;
                        float frameDur = SimpleMotorFrameCodec.ComputeTotalDurationMs(frames);
                        if (localTime > frameDur + 0.01f) continue;
                        if (!SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(layer, localTime, out var motorMap) || motorMap.Count == 0)
                            continue;

                        float peakMotor = 0f;
                        foreach (float mv in motorMap.Values)
                        {
                            if (mv > peakMotor) peakMotor = mv;
                        }
                        layerEnergy = peakMotor * dynamicEnergyMult;
                        if (TimelineVM.IsPlaying)
                        {
                            float remainingFrameMs = Math.Max(10f, frameDur - localTime);
                            float streamingDecayMs = Math.Clamp(_smoothedPlaybackStepMs * 1.5f, 25f, 75f);
                            resolvedDecayMs = Math.Clamp(Math.Min(streamingDecayMs, remainingFrameMs + 10f), 20f, 75f);
                        }
                        else
                        {
                            resolvedDecayMs = 45f;
                        }

                        string matchOverlay = layer.DeviceFilter?.FirstOrDefault() ?? ViewportVM.SelectedOverlayId;
                        var topology = HardwareOverlayDefinitions.CreateById(matchOverlay);
                        var byIdx = topology.ToDictionary(a => a.Index);
                        System.Numerics.Vector3 sum = System.Numerics.Vector3.Zero;
                        float wSum = 0f;
                        var matchedActuators = new List<LibreHaptics.Loom.HVBAP.ActuatorDefinition>(motorMap.Count);
                        foreach (var kv in motorMap)
                        {
                            if (kv.Value > 0.005f && byIdx.TryGetValue(kv.Key, out var act))
                            {
                                sum += act.PositionTcs * kv.Value;
                                wSum += kv.Value;
                                matchedActuators.Add(act);
                            }
                        }
                        if (wSum > 0f)
                        {
                            layerPos = sum / wSum;
                            float maxDist = 0.12f;
                            foreach (var act in matchedActuators)
                            {
                                float d = System.Numerics.Vector3.Distance(layerPos, act.PositionTcs);
                                if (d > maxDist) maxDist = d;
                            }
                            layerSpread = Math.Clamp(maxDist, 0.08f, 0.50f);
                            if (matchedActuators.Select(a => a.Zone).Distinct().Count() == 1)
                            {
                                motorClusterZone = matchedActuators[0].Zone;
                            }
                        }
                    }
                    else
                    {
                        var env = layer.Envelope ?? new LhfxEnvelope();
                        float attackMs = Math.Max(0f, env.AttackMs * durScale);
                        float rawDecay = ResolvePreviewParam(layer.Id, p, "decay_ms", null, Math.Max(1f, env.DecayMs), evalCtx, evaluatedBindings);
                        float decayMs = Math.Max(1f, rawDecay * durScale);
                        float releaseMs = Math.Max(0f, env.ReleaseMs * durScale);
                        float envDur = Math.Max(1f, attackMs + decayMs + releaseMs);
                        if (localTime > envDur + 0.01f) continue;

                        float adsrGain = EnvelopeCalculator.CalculateAdsrGain(
                            localTime,
                            attackMs,
                            decayMs,
                            env.SustainLevel,
                            releaseMs,
                            EnvelopeCalculator.ParseCurveType(env.CurveType));
                        layerEnergy = baseIntensity * adsrGain * dynamicEnergyMult;
                        if (TimelineVM.IsPlaying)
                        {
                            float remainingLayerMs = Math.Max(10f, envDur - localTime);
                            float streamingDecayMs = Math.Clamp(_smoothedPlaybackStepMs * 1.5f, 25f, 75f);
                            resolvedDecayMs = Math.Clamp(Math.Min(streamingDecayMs, remainingLayerMs + 10f), 20f, 75f);
                        }
                        else
                        {
                            resolvedDecayMs = Math.Clamp(decayMs, 25f, 120f);
                        }

                        if (p != null && (p.ContainsKey("pos_x") || p.ContainsKey("pos_y") || p.ContainsKey("pos_z")))
                        {
                            layerPos = new System.Numerics.Vector3(
                                ResolvePreviewParam(layer.Id, p, "pos_x", null, hitPos.X, evalCtx, evaluatedBindings),
                                ResolvePreviewParam(layer.Id, p, "pos_y", null, hitPos.Y, evalCtx, evaluatedBindings),
                                ResolvePreviewParam(layer.Id, p, "pos_z", null, hitPos.Z, evalCtx, evaluatedBindings));
                        }
                    }

                    if (layerEnergy <= 0.001f) continue;
                    if (timeoutReached && TimelineVM.IsPlaying) continue;

                    if (isEms)
                    {
                        int pwUs = Math.Clamp((int)MathF.Round(ResolvePreviewParam(layer.Id, p, "pulse_width_us", null, 180f, evalCtx, evaluatedBindings)), 20, 500);
                        var (safeLayerEms, _, _) = _safetyInterceptor.ValidateEmsPulse(layerEnergy, pwUs);
                        layerEnergy = safeLayerEms;
                        anyActiveEms = true;
                    }
                    else
                    {
                        anyActiveVibro = true;
                    }

                    bool hasExplicitSpreadParam = p != null && (p.ContainsKey("spread_radius") || p.ContainsKey("spread"));
                    if (!isMotorFrameLayer || hasExplicitSpreadParam)
                    {
                        layerSpread = Math.Clamp(
                            ResolvePreviewParam(layer.Id, p, "spread_radius", "spread", isMotorFrameLayer ? layerSpread : ViewportVM.SpreadRadius, evalCtx, evaluatedBindings),
                            0.01f, 2.50f);
                    }
                    float layerSharpness = Math.Clamp(
                        ResolvePreviewParam(layer.Id, p, "sharpness", null, fallbackSharpness, evalCtx, evaluatedBindings),
                        0f, 1f);
                    float layerFreq = Math.Clamp(
                        ResolvePreviewParam(layer.Id, p, "base_freq_hz", "frequency_hz", fallbackFreq, evalCtx, evaluatedBindings),
                        10f, 400f);
                    float layerGlide = Math.Clamp(
                        ResolvePreviewParam(layer.Id, p, "freq_glide_hz", null, 0f, evalCtx, evaluatedBindings),
                        -300f, 300f);
                    LH_WaveShape waveShape = ParseWaveShapeParam(p);
                    bool activeBraking = ReadBoolParam(p, "active_braking", fallback: true);
                    bool allowEms = ReadBoolParam(p, "allow_ems", fallback: false);

                    if (!string.IsNullOrWhiteSpace(layer.ZoneHint) &&
                        Enum.TryParse<LH_ZoneHint>(layer.ZoneHint.Trim(), ignoreCase: true, out var explicitZone) &&
                        Enum.IsDefined(explicitZone))
                    {
                        layerZone = explicitZone;
                    }
                    else if (motorClusterZone.HasValue)
                    {
                        layerZone = motorClusterZone.Value;
                    }
                    else
                    {
                        layerZone = new LibreHaptics.Common.Coordinates.TcsVector3(layerPos.X, layerPos.Y, layerPos.Z).DetermineZoneHint();
                    }

                    peakActiveSharpness = Math.Max(peakActiveSharpness, layerSharpness);

                    LH_Flags flags = LH_Flags.BypassLimiter | LH_Flags.ReplaceByHash;
                    if (layerZone == LH_ZoneHint.Head) flags |= LH_Flags.Headshot;
                    if (isEms)
                    {
                        flags |= LH_Flags.PreferEms | LH_Flags.SuppressVibro;
                    }
                    else
                    {
                        if (activeBraking) flags |= LH_Flags.ActiveBraking;
                        flags |= allowEms ? LH_Flags.PreferEms : LH_Flags.SuppressEms;
                    }

                    uint layerHash = SafeHapticIpcClient.ComputePreviewLayerHash(layer.Id);
                    currentFrameActive[layerHash] = layerZone;

                    if (shouldDispatch)
                    {
                        if (_activePreviewLayerZones.TryGetValue(layerHash, out var prevZone) && prevZone != layerZone)
                        {
                            var stopPrev = LH_EventPacket.CreateStopByHash(layerHash, asControlPacket: false);
                            _ipcClient.SendPacket(in stopPrev);
                        }

                        var packet = LH_EventPacket.CreateKinetic(
                            layerPos,
                            Math.Clamp(layerEnergy, 0f, 1.5f),
                            layerSharpness,
                            layerFreq,
                            decayMs: resolvedDecayMs,
                            spreadRadius: layerSpread,
                            bus: LH_BusID.UiFeedback,
                            zone: layerZone,
                            flags: flags,
                            effectHash: layerHash);
                        packet.freq_glide_hz = layerGlide;
                        packet.wave_shape = waveShape;
                        _ipcClient.SendPacket(in packet);
                    }
                }

                // Stopped single-point drag fallback runs ONLY when explicitly auditioning while paused.
                if (shouldDispatch && allowStoppedPointFallback && currentFrameActive.Count == 0 && !TimelineVM.IsPlaying && safeEnergy > 0.001f)
                {
                    var sel = TimelineVM.SelectedLayer;
                    var selParams = sel?.Parameters;
                    bool selIsEms = sel != null && string.Equals(sel.Modality, "ems", StringComparison.OrdinalIgnoreCase);

                    LH_ZoneHint previewZone;
                    if (sel != null &&
                        !string.IsNullOrWhiteSpace(sel.ZoneHint) &&
                        Enum.TryParse<LH_ZoneHint>(sel.ZoneHint.Trim(), ignoreCase: true, out var selZone) &&
                        Enum.IsDefined(selZone))
                    {
                        previewZone = selZone;
                    }
                    else
                    {
                        previewZone = new LibreHaptics.Common.Coordinates.TcsVector3(
                            hitPos.X, hitPos.Y, hitPos.Z).DetermineZoneHint();
                    }

                    float fbEnergy = safeEnergy;
                    float fbSharpness = sel != null
                        ? Math.Clamp(ResolvePreviewParam(sel.Id, selParams, "sharpness", null, fallbackSharpness, evalCtx, evaluatedBindings), 0f, 1f)
                        : fallbackSharpness;
                    float fbFreq = sel != null
                        ? Math.Clamp(ResolvePreviewParam(sel.Id, selParams, "base_freq_hz", "frequency_hz", fallbackFreq, evalCtx, evaluatedBindings), 10f, 400f)
                        : fallbackFreq;
                    float fbGlide = sel != null
                        ? Math.Clamp(ResolvePreviewParam(sel.Id, selParams, "freq_glide_hz", null, 0f, evalCtx, evaluatedBindings), -300f, 300f)
                        : 0f;
                    LH_WaveShape fbWaveShape = ParseWaveShapeParam(selParams);
                    bool fbActiveBraking = ReadBoolParam(selParams, "active_braking", fallback: true);
                    bool fbAllowEms = ReadBoolParam(selParams, "allow_ems", fallback: false);

                    LH_Flags modalityFlags;
                    if (sel != null)
                    {
                        if (selIsEms)
                        {
                            int pwUs = Math.Clamp((int)MathF.Round(ResolvePreviewParam(sel.Id, selParams, "pulse_width_us", null, 180f, evalCtx, evaluatedBindings)), 20, 500);
                            var (safeFbEms, _, _) = _safetyInterceptor.ValidateEmsPulse(fbEnergy, pwUs);
                            fbEnergy = safeFbEms;
                            modalityFlags = LH_Flags.PreferEms | LH_Flags.SuppressVibro;
                        }
                        else
                        {
                            modalityFlags = (fbActiveBraking ? LH_Flags.ActiveBraking : LH_Flags.None) |
                                            (fbAllowEms ? LH_Flags.PreferEms : LH_Flags.SuppressEms);
                        }
                    }
                    else
                    {
                        modalityFlags = LH_Flags.ActiveBraking | ResolvePreviewModalityFlags();
                    }

                    if (previewZone == LH_ZoneHint.Head) modalityFlags |= LH_Flags.Headshot;
                    if ((modalityFlags & LH_Flags.PreferEms) != 0) anyActiveEms = true;
                    else anyActiveVibro = true;
                    peakActiveSharpness = Math.Max(peakActiveSharpness, fbSharpness);

                    uint fallbackHash = SafeHapticIpcClient.CreatorPreviewEffectHash;
                    currentFrameActive[fallbackHash] = previewZone;

                    if (_activePreviewLayerZones.TryGetValue(fallbackHash, out var prevZone) && prevZone != previewZone)
                    {
                        var stopPrev = LH_EventPacket.CreateStopByHash(fallbackHash, asControlPacket: false);
                        _ipcClient.SendPacket(in stopPrev);
                    }

                    var packet = LH_EventPacket.CreateKinetic(
                        hitPos,
                        fbEnergy,
                        fbSharpness,
                        fbFreq,
                        decayMs: 45f,
                        spreadRadius: ViewportVM.SpreadRadius,
                        bus: LH_BusID.UiFeedback,
                        zone: previewZone,
                        flags: LH_Flags.BypassLimiter | LH_Flags.ReplaceByHash | modalityFlags,
                        effectHash: fallbackHash);
                    packet.freq_glide_hz = fbGlide;
                    packet.wave_shape = fbWaveShape;
                    _ipcClient.SendPacket(in packet);
                }

                // Stop any previously dispatched layer voices that ended, were muted, or were soloed out.
                if (shouldDispatch)
                {
                    if (_activePreviewLayerZones.Count > 0)
                    {
                        foreach (var staleHash in _activePreviewLayerZones.Keys.ToList())
                        {
                            if (!currentFrameActive.ContainsKey(staleHash))
                            {
                                var stopStale = LH_EventPacket.CreateStopByHash(staleHash, asControlPacket: false);
                                _ipcClient.SendPacket(in stopStale);
                            }
                        }
                    }

                    _activePreviewLayerZones.Clear();
                    foreach (var kv in currentFrameActive)
                    {
                        _activePreviewLayerZones[kv.Key] = kv.Value;
                    }
                }

                // Mirror live modality flags & sharpness into the 3D Multi-Device Routing preview.
                ViewportVM.PreviewSharpness = peakActiveSharpness;
                if (anyActiveEms && !anyActiveVibro)
                    ViewportVM.PreviewPacketFlags = LH_Flags.PreferEms | LH_Flags.SuppressVibro;
                else if (anyActiveEms)
                    ViewportVM.PreviewPacketFlags = LH_Flags.PreferEms;
                else if (anyActiveVibro)
                    ViewportVM.PreviewPacketFlags = LH_Flags.SuppressEms;
                else
                    ViewportVM.PreviewPacketFlags = LH_Flags.None;

                ViewportVM.CurrentEnergy = safeEnergy;
            }
            finally
            {
                _isUpdatingPreview = false;
            }
        }

        private Dictionary<string, float> EvaluatePreviewBindings(LhfxAsset asset, TelemetryContext evalCtx)
        {
            var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            if (asset.TelemetryBindings == null || asset.TelemetryBindings.Count == 0)
                return result;

            foreach (var kv in asset.TelemetryBindings)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                string key = kv.Key.Trim().TrimStart('$');
                if (TryEvalPreviewFormula(kv.Value, evalCtx, out float val))
                {
                    result[key] = val;
                    evalCtx.SetVariable(key, val);
                }
            }
            return result;
        }

        private float ResolvePreviewParam(
            string layerId,
            Dictionary<string, object>? parameters,
            string primaryKey,
            string? aliasKey,
            float fallback,
            TelemetryContext evalCtx,
            Dictionary<string, float> bindings)
        {
            float val = fallback;
            if (parameters != null)
            {
                if (TryReadPreviewFloatOrFormula(parameters, primaryKey, evalCtx, out float primary))
                    val = primary;
                else if (aliasKey != null && TryReadPreviewFloatOrFormula(parameters, aliasKey, evalCtx, out float alias))
                    val = alias;
            }

            if (bindings.Count > 0)
            {
                if (bindings.TryGetValue($"layers.{layerId}.{primaryKey}", out float lp)) return lp;
                if (aliasKey != null && bindings.TryGetValue($"layers.{layerId}.{aliasKey}", out float la)) return la;
                if (bindings.TryGetValue(primaryKey, out float gp)) return gp;
                if (aliasKey != null && bindings.TryGetValue(aliasKey, out float ga)) return ga;
            }

            return val;
        }

        private bool TryReadPreviewFloatOrFormula(Dictionary<string, object> parameters, string key, TelemetryContext evalCtx, out float value)
        {
            value = 0f;
            if (!parameters.TryGetValue(key, out var raw) || raw == null) return false;
            if (raw is float f) { value = float.IsFinite(f) ? f : 0f; return float.IsFinite(f); }
            if (raw is double d) { value = (float)d; return double.IsFinite(d); }
            if (raw is int i) { value = i; return true; }
            if (raw is long l) { value = l; return true; }
            if (raw is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.Number && je.TryGetSingle(out float jf)) { value = jf; return float.IsFinite(jf); }
                if (je.ValueKind == JsonValueKind.String) return ParseOrEvalPreviewString(je.GetString(), evalCtx, out value);
                return false;
            }
            if (raw is string s) return ParseOrEvalPreviewString(s, evalCtx, out value);
            return false;
        }

        private bool ParseOrEvalPreviewString(string? raw, TelemetryContext evalCtx, out float value)
        {
            value = 0f;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string trimmed = raw.Trim();
            if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                value = parsed;
                return float.IsFinite(parsed);
            }
            return TryEvalPreviewFormula(trimmed, evalCtx, out value);
        }

        private bool TryEvalPreviewFormula(string expression, TelemetryContext evalCtx, out float value)
        {
            value = 0f;
            if (!_previewFormulaCache.TryGetValue(expression, out var evaluator))
            {
                try
                {
                    var compiled = _previewFormulaCompiler.Compile(expression);
                    evaluator = compiled.Evaluate;
                }
                catch
                {
                    evaluator = null;
                }
                if (_previewFormulaCache.Count < 256)
                    _previewFormulaCache[expression] = evaluator;
            }

            if (evaluator == null) return false;
            float res = evaluator(evalCtx);
            if (!float.IsFinite(res)) return false;
            value = res;
            return true;
        }

        private static LH_WaveShape ParseWaveShapeParam(Dictionary<string, object>? parameters)
        {
            if (parameters == null || !parameters.TryGetValue("wave_shape", out var val) || val == null)
                return LH_WaveShape.Sine;
            string? raw = val is JsonElement je && je.ValueKind == JsonValueKind.String ? je.GetString() : val.ToString();
            return raw?.Trim().ToLowerInvariant() switch
            {
                "triangle" => LH_WaveShape.Triangle,
                "square" => LH_WaveShape.Square,
                "noise" => LH_WaveShape.Noise,
                "impulse" => LH_WaveShape.Impulse,
                _ => LH_WaveShape.Sine
            };
        }

        private static bool ReadBoolParam(Dictionary<string, object>? parameters, string key, bool fallback)
        {
            if (parameters == null || !parameters.TryGetValue(key, out var val) || val == null)
                return fallback;
            if (val is bool b) return b;
            if (val is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.True) return true;
                if (je.ValueKind == JsonValueKind.False) return false;
                if (je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out bool pb)) return pb;
                return fallback;
            }
            return bool.TryParse(val.ToString(), out bool parsed) ? parsed : fallback;
        }

        private LH_Flags ResolvePreviewModalityFlags()
        {
            bool anySolo = TimelineVM.HasAnySoloLayer;
            bool hasActiveEms = false;
            bool hasActiveVibro = false;
            float t = TimelineVM.CurrentTimeMs;

            foreach (var layer in TimelineVM.Layers)
            {
                if (!layer.Enabled || layer.IsMuted) continue;
                if (anySolo && !layer.IsSolo) continue;

                float localTime = t - layer.TimeOffsetMs;
                float duration = SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var frames)
                    ? SimpleMotorFrameCodec.ComputeTotalDurationMs(frames)
                    : Math.Max(1.0f, layer.Envelope.AttackMs + layer.Envelope.DecayMs + layer.Envelope.ReleaseMs);

                if (localTime >= 0.0f && localTime <= duration + 0.01f)
                {
                    if (string.Equals(layer.Modality, "ems", StringComparison.OrdinalIgnoreCase))
                        hasActiveEms = true;
                    else if (string.Equals(layer.Modality, "vibro", StringComparison.OrdinalIgnoreCase))
                        hasActiveVibro = true;
                }
            }

            if (!hasActiveEms && !hasActiveVibro && TimelineVM.SelectedLayer != null)
            {
                if (string.Equals(TimelineVM.SelectedLayer.Modality, "ems", StringComparison.OrdinalIgnoreCase))
                    hasActiveEms = true;
                else if (string.Equals(TimelineVM.SelectedLayer.Modality, "vibro", StringComparison.OrdinalIgnoreCase))
                    hasActiveVibro = true;
            }

            if (hasActiveEms && !hasActiveVibro) return LH_Flags.PreferEms | LH_Flags.SuppressVibro;
            if (hasActiveEms) return LH_Flags.PreferEms;
            if (hasActiveVibro) return LH_Flags.SuppressEms;
            return LH_Flags.None;
        }

        private bool EvaluateActiveMotorFramesAtTime(
            float timeMs,
            string overlayId,
            out Dictionary<int, float> activeMotors,
            out System.Numerics.Vector3 weightedPos,
            out float spread,
            out LH_ZoneHint zone)
        {
            activeMotors = new Dictionary<int, float>();
            weightedPos = ViewportVM.GetHitPosition();
            spread = ViewportVM.SpreadRadius;
            zone = LH_ZoneHint.Torso;

            bool anySolo = TimelineVM.HasAnySoloLayer;
            List<LibreHaptics.Loom.HVBAP.ActuatorDefinition>? actuators = null;

            foreach (var layer in TimelineVM.Layers)
            {
                if (!layer.Enabled || layer.IsMuted) continue;
                if (anySolo && !layer.IsSolo) continue;
                if (!LayerMatchesOverlay(layer, overlayId)) continue;

                float localTime = timeMs - layer.TimeOffsetMs;
                if (localTime < 0.0f) continue;

                if (!SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(layer, localTime, out var frameMotors)) continue;

                foreach (var kv in frameMotors)
                {
                    float val = Math.Clamp(kv.Value, 0.0f, 1.0f);
                    if (val > 0.005f)
                    {
                        if (!activeMotors.TryGetValue(kv.Key, out float prev) || val > prev)
                            activeMotors[kv.Key] = val;
                    }
                }
            }

            if (activeMotors.Count == 0) return false;

            actuators ??= HardwareOverlayDefinitions.CreateById(overlayId);
            var byIdx = actuators.ToDictionary(a => a.Index);

            System.Numerics.Vector3 sum = System.Numerics.Vector3.Zero;
            float wSum = 0.0f;
            var matchedActuators = new List<LibreHaptics.Loom.HVBAP.ActuatorDefinition>(activeMotors.Count);

            foreach (var kv in activeMotors)
            {
                if (byIdx.TryGetValue(kv.Key, out var act))
                {
                    sum += act.PositionTcs * kv.Value;
                    wSum += kv.Value;
                    matchedActuators.Add(act);
                }
            }

            if (wSum > 0.0f)
            {
                weightedPos = sum / wSum;
                float maxDist = 0.12f;
                foreach (var act in matchedActuators)
                {
                    float d = System.Numerics.Vector3.Distance(weightedPos, act.PositionTcs);
                    if (d > maxDist) maxDist = d;
                }
                spread = Math.Clamp(maxDist, 0.08f, 0.50f);
                zone = matchedActuators.Select(a => a.Zone).Distinct().Count() == 1
                    ? matchedActuators[0].Zone
                    : new LibreHaptics.Common.Coordinates.TcsVector3(weightedPos.X, weightedPos.Y, weightedPos.Z).DetermineZoneHint();
                return true;
            }

            return false;
        }

        [RelayCommand]
        public void EmergencyKillSwitch()
        {
            _safetyInterceptor.TriggerKillSwitch();
            _activePreviewLayerZones.Clear();
            _ipcClient.EmergencyStop();
            TimelineVM.Stop();
            IsEmergencyStopped = true;
            StatusMessage = L10n.Get("msg.killswitch");
        }

        [RelayCommand]
        public void ResetEmergencyStop()
        {
            _safetyInterceptor.ResetEmergencyStop();
            IsEmergencyStopped = false;
            StatusMessage = L10n.Get("msg.killswitch_reset");
        }

        [RelayCommand]
        public void Undo()
        {
            _history.Undo();
        }

        [RelayCommand]
        public void Redo()
        {
            _history.Redo();
        }

        [RelayCommand]
        public void NewProject()
        {
            _suppressDirtyTracking = true;
            try
            {
                _currentProject = LhfxProjectDocument.CreateDefault();
                _currentFilePath = null;
                _lastOpenedLhfxPath = null;
                _spatialPathDurationMs = null;
                TimelineVM.RemoveAudioTrack();
                TimelineVM.LoadLayers(_currentProject.Asset.Layers);
                InspectorVM.BindAssetMetadata(_currentProject.Asset);
                ViewportVM.TrajectoryPoints.Clear();
                ViewportVM.ApplyCameraSettings(_currentProject.Camera);
                TelemetryVM.LoadBindingsFromAsset(_currentProject.Asset);
                HasUnsavedChanges = false;
                SetBaseWindowTitle(L10n.Get("app.title_new"));
                StatusMessage = L10n.Get("msg.project_new");
            }
            finally
            {
                _suppressDirtyTracking = false;
            }
        }

        [RelayCommand]
        public void SaveProject(string? filePath = null)
        {
            try
            {
                string targetPath = filePath ?? _currentFilePath ?? Path.Combine(Directory.GetCurrentDirectory(), "HapticProject.lhfxproj");
                float pathDurationMs = ResolveSpatialPathDurationMs();
                _currentProject.Asset.Layers = TimelineVM.Layers.ToList();
                TelemetryVM.SyncBindingsToAsset(_currentProject.Asset);
                _currentProject.SyncSpatialFromTrajectory(
                    ViewportVM.TrajectoryPoints,
                    ViewportVM.GetHitPosition(),
                    ViewportVM.SpreadRadius,
                    pathDurationMs: pathDurationMs,
                    inheritIncomingPosition: InspectorVM.InheritIncomingPosition);
                _currentProject.Camera = ViewportVM.ExportCameraSettings();
                _currentProject.TempoBpm = TimelineVM.TempoBpm;
                _currentProject.SnapIntervalMs = TimelineVM.GetSnapIntervalMs();
                _currentProject.LoopEnabled = TimelineVM.IsLooping;
                _currentProject.LoopStartMs = TimelineVM.LoopStartMs;
                _currentProject.LoopEndMs = TimelineVM.LoopEndMs;
                _currentProject.AudioReference = new AudioReferenceTrack
                {
                    FilePath = TimelineVM.HasAudioTrack ? TimelineVM.AudioFilePath : null
                };
                _currentProject.SaveToFile(targetPath);
                _currentFilePath = targetPath;

                HasUnsavedChanges = false;
                SetBaseWindowTitle($"LibreHaptics Creator - [{Path.GetFileName(targetPath)}]");
                StatusMessage = string.Format(L10n.Get("msg.project_saved"), Path.GetFileName(targetPath));
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.project_save_error"), ex.Message);
            }
        }

        [RelayCommand]
        public void OpenProject(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    StatusMessage = string.Format(L10n.Get("msg.project_not_found"), filePath);
                    return;
                }

                _suppressDirtyTracking = true;
                try
                {
                    _currentProject = LhfxProjectDocument.LoadFromFile(filePath);
                    _currentFilePath = filePath;
                    _lastOpenedLhfxPath = null;
                    TimelineVM.LoadLayers(_currentProject.Asset.Layers);
                    InspectorVM.BindAssetMetadata(_currentProject.Asset);
                    RestoreSpatialFromAsset(_currentProject.Asset);
                    ViewportVM.ApplyCameraSettings(_currentProject.Camera);

                    TimelineVM.TempoBpm = Math.Clamp(_currentProject.TempoBpm, 20.0f, 300.0f);
                    TimelineVM.SetSnapIntervalMs(_currentProject.SnapIntervalMs);
                    TimelineVM.IsLooping = _currentProject.LoopEnabled;
                    TimelineVM.LoopStartMs = Math.Max(0.0f, _currentProject.LoopStartMs);
                    TimelineVM.LoopEndMs = Math.Max(TimelineVM.LoopStartMs + 10.0f, _currentProject.LoopEndMs);

                    if (!string.IsNullOrWhiteSpace(_currentProject.AudioReference?.FilePath) &&
                        File.Exists(_currentProject.AudioReference.FilePath))
                    {
                        TimelineVM.LoadAudioFile(_currentProject.AudioReference.FilePath);
                    }
                    else
                    {
                        TimelineVM.RemoveAudioTrack();
                    }

                    TelemetryVM.LoadBindingsFromAsset(_currentProject.Asset);

                    float projDur = ResolveSpatialPathDurationMs();
                    if (projDur > TimelineVM.TotalDurationMs)
                    {
                        TimelineVM.TotalDurationMs = Math.Clamp(projDur, 100f, 10000f);
                    }

                    HasUnsavedChanges = false;
                    SetBaseWindowTitle($"LibreHaptics Creator - [{Path.GetFileName(filePath)}]");
                    StatusMessage = string.Format(L10n.Get("msg.project_loaded"), Path.GetFileName(filePath), _currentProject.Asset.Layers.Count);
                }
                finally
                {
                    _suppressDirtyTracking = false;
                }
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.project_open_error"), ex.Message);
            }
        }

        private void RestoreSpatialFromAsset(LhfxAsset asset)
        {
            ViewportVM.TrajectoryPoints.Clear();
            _spatialPathDurationMs = null;
            if (asset.Spatial?.Keyframes is { Count: >= 2 } kfs)
            {
                foreach (var kf in kfs)
                {
                    ViewportVM.TrajectoryPoints.Add(new System.Numerics.Vector3(kf.Position.X, kf.Position.Y, kf.Position.Z));
                }
                float kfEnd = kfs.Max(k => k.TimeMs);
                if (kfEnd > 1.0f)
                {
                    _spatialPathDurationMs = kfEnd;
                }
                ViewportVM.ShowSplineTrajectory = true;
                ViewportVM.SetHitPosition(new System.Numerics.Vector3(kfs[0].Position.X, kfs[0].Position.Y, kfs[0].Position.Z), triggerTrajectoryNode: false, notifyAudition: false);
            }
            else if (asset.Spatial?.DefaultPosition is { } pos)
            {
                ViewportVM.SetHitPosition(new System.Numerics.Vector3(pos.X, pos.Y, pos.Z), triggerTrajectoryNode: false, notifyAudition: false);
            }

            ViewportVM.SetSpreadRadiusSilent(Math.Clamp(asset.Spatial?.SpreadRadius ?? 0.08f, 0.01f, 2.50f));
        }

        [RelayCommand]
        public void OpenLhfx(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    StatusMessage = string.Format(L10n.Get("msg.project_not_found"), filePath);
                    return;
                }

                _suppressDirtyTracking = true;
                try
                {
                    var asset = LhfxSerializer.DeserializeFromFile(filePath);
                    _currentProject = LhfxProjectDocument.FromLhfxAsset(asset, filePath);
                    _currentFilePath = null;
                    _lastOpenedLhfxPath = filePath;

                    TimelineVM.LoadLayers(_currentProject.Asset.Layers);
                    InspectorVM.BindAssetMetadata(_currentProject.Asset);
                    RestoreSpatialFromAsset(asset);
                    TelemetryVM.LoadBindingsFromAsset(asset);

                    float assetDur = ResolveSpatialPathDurationMs();
                    if (assetDur > TimelineVM.TotalDurationMs)
                    {
                        TimelineVM.TotalDurationMs = Math.Clamp(assetDur, 100f, 10000f);
                    }

                    if (asset.TelemetryBindings != null &&
                        asset.TelemetryBindings.TryGetValue("dynamic_energy", out string? expr) &&
                        !string.IsNullOrWhiteSpace(expr))
                    {
                        try
                        {
                            _ = new LibreHaptics.Core.LHFX.Compiler.FastFormulaCompiler().Compile(expr);
                            TelemetryVM.CustomFormulaInput = expr;
                        }
                        catch
                        {
                            // Preserve complex telemetry_bindings in the project model without triggering a single-expression UI error.
                        }
                    }

                    HasUnsavedChanges = false;
                    SetBaseWindowTitle($"LibreHaptics Creator - [{Path.GetFileName(filePath)}]");
                    StatusMessage = string.Format(L10n.Get("msg.lhfx_loaded"), Path.GetFileName(filePath), _currentProject.Asset.Layers.Count);
                }
                finally
                {
                    _suppressDirtyTracking = false;
                }
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.lhfx_open_error"), ex.Message);
            }
        }

        [RelayCommand]
        public void ExportLhfx(string? outputPath = null)
        {
            try
            {
                float pathDurationMs = ResolveSpatialPathDurationMs();
                _currentProject.Asset.Layers = TimelineVM.Layers.ToList();
                TelemetryVM.SyncBindingsToAsset(_currentProject.Asset);
                bool allowMuteOverride = TimelineVM.Layers.Count > 0 && TimelineVM.Layers.All(l => !l.Enabled || l.IsMuted);
                _currentProject.SyncSpatialFromTrajectory(
                    ViewportVM.TrajectoryPoints,
                    ViewportVM.GetHitPosition(),
                    ViewportVM.SpreadRadius,
                    pathDurationMs: pathDurationMs,
                    inheritIncomingPosition: InspectorVM.InheritIncomingPosition);
                string json = _currentProject.ExportToLhfx(indented: true, allowMuteOverride: allowMuteOverride);

                string targetFile = outputPath
                    ?? (_currentFilePath != null ? Path.ChangeExtension(_currentFilePath, ".lhfx") : _lastOpenedLhfxPath ?? "HapticEffect.lhfx");
                File.WriteAllText(targetFile, json);

                StatusMessage = string.Format(L10n.Get("msg.export_ok"), Path.GetFileName(targetFile));
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.export_error"), ex.Message);
            }
        }

        [RelayCommand]
        public void PackageLhfxPack(string outputPackPath)
        {
            try
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "lh_pack_" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(tempDir);

                try
                {
                    float pathDurationMs = ResolveSpatialPathDurationMs();
                    _currentProject.Asset.Layers = TimelineVM.Layers.ToList();
                    TelemetryVM.SyncBindingsToAsset(_currentProject.Asset);
                    bool allowMuteOverride = TimelineVM.Layers.Count > 0 && TimelineVM.Layers.All(l => !l.Enabled || l.IsMuted);
                    _currentProject.SyncSpatialFromTrajectory(
                        ViewportVM.TrajectoryPoints,
                        ViewportVM.GetHitPosition(),
                        ViewportVM.SpreadRadius,
                        pathDurationMs: pathDurationMs,
                        inheritIncomingPosition: InspectorVM.InheritIncomingPosition);
                    string effectJson = _currentProject.ExportToLhfx(indented: true, allowMuteOverride: allowMuteOverride);
                    string effectFileName = $"{_currentProject.Asset.Metadata.Id}.lhfx";
                    File.WriteAllText(Path.Combine(tempDir, effectFileName), effectJson);

                    var manifest = new LhfxManifest
                    {
                        PackId = "com.librehaptics." + _currentProject.Asset.Metadata.Id,
                        Name = _currentProject.Asset.Metadata.Name,
                        Version = "1.0.0",
                        Author = "LibreHaptics Creator",
                        Description = "Distribution pack generated by LibreHaptics Creator",
                        TargetGameId = "generic",
                        MinLhVersion = "1.1",
                        SupportedHardware = ["truegear_vest", "bhaptics_x40", "bhaptics_x16", "bhaptics_tactosy_arms", "owo_skin"]
                    };

                    string sha256 = LhfxPackBundler.CreatePack(tempDir, outputPackPath, manifest);
                    StatusMessage = string.Format(L10n.Get("msg.pack_ok"), Path.GetFileName(outputPackPath), sha256[..12]);
                }
                finally
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.pack_error"), ex.Message);
            }
        }

        [RelayCommand]
        public void ImportTact(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    StatusMessage = string.Format(L10n.Get("msg.tact_not_found"), filePath);
                    return;
                }

                string jsonContent = File.ReadAllText(filePath);
                string effectId = Path.GetFileNameWithoutExtension(filePath);
                var asset = TactToLhfxConverter.Convert(jsonContent, effectId);

                _currentProject.Asset = asset;
                TimelineVM.LoadLayers(asset.Layers);
                InspectorVM.BindAssetMetadata(asset);
                TelemetryVM.LoadBindingsFromAsset(asset);
                StatusMessage = string.Format(L10n.Get("msg.tact_imported"), Path.GetFileName(filePath), asset.Layers.Count);
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.tact_import_error"), ex.Message);
            }
        }

        [RelayCommand]
        public void ImportOwo(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    StatusMessage = string.Format(L10n.Get("msg.owo_not_found"), filePath);
                    return;
                }

                string owoContent = File.ReadAllText(filePath);
                string effectId = Path.GetFileNameWithoutExtension(filePath);
                var asset = OwoToLhfxConverter.Convert(owoContent, effectId);

                _currentProject.Asset = asset;
                TimelineVM.LoadLayers(asset.Layers);
                InspectorVM.BindAssetMetadata(asset);
                TelemetryVM.LoadBindingsFromAsset(asset);
                StatusMessage = string.Format(L10n.Get("msg.owo_imported"), Path.GetFileName(filePath), asset.Layers.Count);
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.owo_import_error"), ex.Message);
            }
        }

        [RelayCommand]
        public void ImportTrueGear(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    StatusMessage = string.Format(L10n.Get("msg.truegear_not_found"), filePath);
                    return;
                }

                string jsonContent = File.ReadAllText(filePath);
                string effectId = Path.GetFileNameWithoutExtension(filePath);
                var asset = TrueGearEffAssetConverter.Convert(jsonContent, effectId);

                _currentProject.Asset = asset;
                TimelineVM.LoadLayers(asset.Layers);
                InspectorVM.BindAssetMetadata(asset);
                TelemetryVM.LoadBindingsFromAsset(asset);
                StatusMessage = string.Format(L10n.Get("msg.truegear_imported"), Path.GetFileName(filePath), asset.Layers.Count);
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.truegear_import_error"), ex.Message);
            }
        }

        [RelayCommand]
        public void SelectOverlay(string overlayId)
        {
            ViewportVM.SelectedOverlayId = overlayId;
            StatusMessage = string.Format(L10n.Get("msg.overlay_switched"), overlayId);
        }

        [RelayCommand]
        public void OpenProjectFromDialog()
        {
            StatusMessage = L10n.Get("msg.open_dialog_hint");
        }

        [RelayCommand]
        public void ImportAudioFile(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                {
                    StatusMessage = L10n.Get("msg.audio_missing");
                    return;
                }

                TimelineVM.LoadAudioFile(filePath);
                StatusMessage = string.Format(L10n.Get("msg.audio_loaded"), Path.GetFileName(filePath), TimelineVM.AudioDurationMs);
            }
            catch (Exception ex)
            {
                StatusMessage = string.Format(L10n.Get("msg.audio_error"), ex.Message);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _telemetryPollTimer.Stop();
            InspectorVM.Dispose();
            _ipcClient.Dispose();
        }
    }
}
