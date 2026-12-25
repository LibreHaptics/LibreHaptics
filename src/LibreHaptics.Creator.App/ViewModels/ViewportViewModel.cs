// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.App.Rendering;
using LibreHaptics.Creator.App.Rendering.Overlays;
using LibreHaptics.Creator.Core.Geometry;
using LibreHaptics.Creator.Core.Project;
using LibreHaptics.Creator.Core.Routing;

namespace LibreHaptics.Creator.App.ViewModels
{
    /// <summary>
    /// Commit mode for selected Simple Mode motors onto the timeline.
    /// </summary>
    public enum SimpleCommitMode
    {
        AppendToActiveTrack,
        CreateNewTrack,
        UpdateSelectedClip
    }

    /// <summary>
    /// Represents a single step (frame) within a merged effect in Simple Mode.
    /// </summary>
    public sealed partial class SimpleStepItem : ViewModelBase
    {
        private bool _suppressDurationCallback;

        public int Index { get; init; }
        public float StartMs { get; init; }
        public int MotorCount { get; init; }
        public float PeakIntensity { get; init; }
        public Action<int, float>? DurationEdited { get; set; }

        [ObservableProperty]
        private float _durationMs;

        [ObservableProperty]
        private bool _isActive;

        public SimpleStepItem(float initialDurationMs)
        {
            _suppressDurationCallback = true;
            _durationMs = Math.Clamp(initialDurationMs, 10.0f, 5000.0f);
            _suppressDurationCallback = false;
        }

        public decimal? EditableDurationMs
        {
            get => (decimal)MathF.Round(DurationMs, 0);
            set
            {
                if (value.HasValue)
                {
                    float clamped = Math.Clamp((float)value.Value, 10.0f, 5000.0f);
                    if (MathF.Abs(clamped - DurationMs) > 0.1f)
                    {
                        DurationMs = clamped;
                    }
                }
            }
        }

        partial void OnDurationMsChanged(float value)
        {
            float clamped = Math.Clamp(value, 10.0f, 5000.0f);
            if (MathF.Abs(clamped - value) > 0.01f)
            {
                _durationMs = clamped;
            }
            OnPropertyChanged(nameof(EditableDurationMs));
            OnPropertyChanged(nameof(Label));
            OnPropertyChanged(nameof(ShortHeader));
            if (!_suppressDurationCallback)
            {
                DurationEdited?.Invoke(Index, clamped);
            }
        }

        public string ShortHeader => $"#{Index + 1} ({MotorCount}m)";
        public string Label => $"#{Index + 1} · {DurationMs:F0}ms ({MotorCount}m)";
    }

    /// <summary>
    /// Single motor / electrode tile in Simple Mode (2D Grid) with individual intensity.
    /// </summary>
    public sealed partial class SimpleMotorNode : ViewModelBase
    {
        public int Index { get; init; }
        public string FullName { get; init; } = string.Empty;
        public string ShortLabel { get; init; } = string.Empty;
        public Vector3 PositionTcs { get; init; }
        public LH_ZoneHint Zone { get; init; }
        public bool IsFront { get; init; }
        public bool IsEms { get; init; }

        public string ModalityTag => IsEms ? "EMS" : "VIB";

        [ObservableProperty]
        private bool _isSelected;

        /// <summary>
        /// Individual motor intensity (0.05..1.00 = 5%..100%) - bHaptics supports per-motor power.
        /// </summary>
        [ObservableProperty]
        private float _intensity = 1.0f;

        /// <summary>
        /// Live activity preview during timeline playback or scrubbing (0..1).
        /// </summary>
        [ObservableProperty]
        private float _livePreviewIntensity;

        public bool HasLivePreview => LivePreviewIntensity > 0.01f;
        public double LivePreviewOpacity => Math.Clamp(LivePreviewIntensity, 0.0f, 1.0f) * 0.78;

        public int IntensityPercent => (int)MathF.Round(Math.Clamp(Intensity, 0.0f, 1.0f) * 100.0f);

        public string IntensityLabel => $"{IntensityPercent}%";

        /// <summary>Width of the power bar inside the tile (px).</summary>
        public double IntensityBarWidth => IsSelected ? Math.Clamp(Intensity, 0.0f, 1.0f) * 54.0 : 0.0;

        /// <summary>Tile fill opacity - visual 2D motor power heatmap.</summary>
        public double ActiveFillOpacity => IsSelected ? 0.16 + Math.Clamp(Intensity, 0.0f, 1.0f) * 0.68 : 0.0;

        partial void OnIsSelectedChanged(bool value)
        {
            OnPropertyChanged(nameof(IntensityBarWidth));
            OnPropertyChanged(nameof(ActiveFillOpacity));
        }

        partial void OnIntensityChanged(float value)
        {
            float clamped = Math.Clamp(value, 0.05f, 1.0f);
            if (MathF.Abs(clamped - value) > 0.0001f)
            {
                _intensity = clamped;
            }
            OnPropertyChanged(nameof(IntensityPercent));
            OnPropertyChanged(nameof(IntensityLabel));
            OnPropertyChanged(nameof(IntensityBarWidth));
            OnPropertyChanged(nameof(ActiveFillOpacity));
        }

        partial void OnLivePreviewIntensityChanged(float value)
        {
            OnPropertyChanged(nameof(HasLivePreview));
            OnPropertyChanged(nameof(LivePreviewOpacity));
        }
    }

    /// <summary>
    /// Event arguments for adding or updating selected Simple Mode (2D Grid) motors on the timeline.
    /// </summary>
    public sealed class SimpleMotorsCommitEventArgs : EventArgs
    {
        public IReadOnlyList<SimpleMotorNode> SelectedMotors { get; }
        public float Intensity { get; }
        public float DurationMs { get; }
        public string OverlayId { get; }
        public SimpleCommitMode CommitMode { get; }

        public SimpleMotorsCommitEventArgs(
            IReadOnlyList<SimpleMotorNode> selectedMotors,
            float intensity,
            float durationMs,
            string overlayId,
            SimpleCommitMode commitMode = SimpleCommitMode.AppendToActiveTrack)
        {
            SelectedMotors = selectedMotors;
            Intensity = intensity;
            DurationMs = durationMs;
            OverlayId = overlayId;
            CommitMode = commitMode;
        }
    }

    public sealed partial class ViewportViewModel : ViewModelBase
    {
        public event EventHandler? ViewportParametersChanged;
        public event EventHandler? HitPointInteracted;
        public event EventHandler<string>? CameraPresetRequested;
        public event EventHandler? DemoCutRequested;
        public event EventHandler<SimpleMotorsCommitEventArgs>? SimpleMotorsCommitRequested;
        public event EventHandler<int>? SimpleStepSelected;
        public event EventHandler<int>? SimpleStepDeleteRequested;
        public event EventHandler<(int FrameIndex, float NewDurationMs)>? SimpleStepDurationChanged;
        public event EventHandler<(string Mode, float TransitionMs)>? SimpleTransitionSettingsChanged;

        [ObservableProperty]
        private string _selectedOverlayId = "bhaptics_x40";

        // Edit mode toggle: 3D Mode (TCS) <-> Simple Mode (2D motor grid)
        [ObservableProperty]
        private bool _isSimpleGridMode;

        public bool Is3DMode => !IsSimpleGridMode;

        [ObservableProperty]
        private float _simpleIntensity = 1.0f;

        public string SimpleIntensityPercentLabel => $"{(int)MathF.Round(Math.Clamp(SimpleIntensity, 0.05f, 1.0f) * 100.0f)}%";

        partial void OnSimpleIntensityChanged(float value)
        {
            OnPropertyChanged(nameof(SimpleIntensityPercentLabel));
        }

        [ObservableProperty]
        private float _simpleDurationMs = 180.0f;

        public decimal? EditableNextStepDurationMs
        {
            get => (decimal)MathF.Round(SimpleDurationMs, 0);
            set
            {
                if (value.HasValue)
                {
                    SimpleDurationMs = Math.Clamp((float)value.Value, 10.0f, 5000.0f);
                }
            }
        }

        partial void OnSimpleDurationMsChanged(float value)
        {
            float clamped = Math.Clamp(value, 10.0f, 5000.0f);
            if (MathF.Abs(clamped - value) > 0.01f)
            {
                _simpleDurationMs = clamped;
            }
            OnPropertyChanged(nameof(EditableNextStepDurationMs));
        }

        private bool _isSyncingTransitionSettings;

        [ObservableProperty]
        private string _simpleTransitionMode = SimpleMotorFrameCodec.TransitionStep;

        [ObservableProperty]
        private float _simpleTransitionMs = SimpleMotorFrameCodec.DefaultTransitionMs;

        public ObservableCollection<string> AvailableTransitionModes { get; } = new()
        {
            SimpleMotorFrameCodec.TransitionStep,
            SimpleMotorFrameCodec.TransitionLinear,
            SimpleMotorFrameCodec.TransitionSmoothStep
        };

        public bool IsSmoothTransition => !string.Equals(SimpleTransitionMode, SimpleMotorFrameCodec.TransitionStep, StringComparison.OrdinalIgnoreCase);

        public decimal? EditableTransitionMs
        {
            get => (decimal)MathF.Round(SimpleTransitionMs, 0);
            set
            {
                if (value.HasValue)
                {
                    SimpleTransitionMs = Math.Clamp((float)value.Value, 10.0f, 500.0f);
                }
            }
        }

        partial void OnSimpleTransitionModeChanged(string value)
        {
            OnPropertyChanged(nameof(IsSmoothTransition));
            if (!_isSyncingTransitionSettings)
            {
                SimpleTransitionSettingsChanged?.Invoke(this, (SimpleMotorFrameCodec.NormalizeTransitionMode(value), SimpleTransitionMs));
            }
        }

        partial void OnSimpleTransitionMsChanged(float value)
        {
            float clamped = Math.Clamp(value, 0.0f, 500.0f);
            if (MathF.Abs(clamped - value) > 0.01f)
            {
                _simpleTransitionMs = clamped;
            }
            OnPropertyChanged(nameof(EditableTransitionMs));
            if (!_isSyncingTransitionSettings)
            {
                SimpleTransitionSettingsChanged?.Invoke(this, (SimpleMotorFrameCodec.NormalizeTransitionMode(SimpleTransitionMode), clamped));
            }
        }

        [ObservableProperty]
        private int _frontGridColumns = 4;

        [ObservableProperty]
        private int _backGridColumns = 4;

        [ObservableProperty]
        private int _headGridColumns = 6;

        [ObservableProperty]
        private int _leftArmGridColumns = 2;

        [ObservableProperty]
        private int _rightArmGridColumns = 2;

        [ObservableProperty]
        private int _leftLegGridColumns = 1;

        [ObservableProperty]
        private int _rightLegGridColumns = 1;

        [ObservableProperty]
        private bool _hasFrontMotors = true;

        [ObservableProperty]
        private bool _hasBackMotors = true;

        [ObservableProperty]
        private bool _hasHeadMotors;

        [ObservableProperty]
        private bool _hasArmsMotors;

        [ObservableProperty]
        private bool _hasLeftArmMotors;

        [ObservableProperty]
        private bool _hasRightArmMotors;

        [ObservableProperty]
        private bool _hasLegsMotors;

        [ObservableProperty]
        private bool _hasLeftLegMotors;

        [ObservableProperty]
        private bool _hasRightLegMotors;

        [ObservableProperty]
        private int _selectedSimpleMotorCount;

        [ObservableProperty]
        private SimpleMotorNode? _focusedSimpleMotor;

        public bool HasFocusedSimpleMotor => FocusedSimpleMotor != null;

        partial void OnFocusedSimpleMotorChanged(SimpleMotorNode? value)
        {
            OnPropertyChanged(nameof(HasFocusedSimpleMotor));
        }

        [ObservableProperty]
        private string _activeTargetTrackLabel = string.Empty;

        [ObservableProperty]
        private bool _hasTargetEffect;

        [ObservableProperty]
        private bool _canUpdateSelectedClip;

        [ObservableProperty]
        private int _activeStepIndex = -1;

        public ObservableCollection<SimpleStepItem> ActiveEffectSteps { get; } = new();

        public bool HasActiveEffectSteps => ActiveEffectSteps.Count > 0;
        public bool CanDeleteActiveStep => ActiveEffectSteps.Count > 1 && ActiveStepIndex >= 0 && ActiveStepIndex < ActiveEffectSteps.Count;

        public string PrimaryCommitLabel => HasTargetEffect
            ? LocalizationService.Instance.Get("simple.btn_merge_effect")
            : LocalizationService.Instance.Get("simple.btn_create_effect");

        partial void OnHasTargetEffectChanged(bool value)
        {
            OnPropertyChanged(nameof(PrimaryCommitLabel));
        }

        partial void OnActiveStepIndexChanged(int value)
        {
            foreach (var s in ActiveEffectSteps)
            {
                s.IsActive = s.Index == value;
            }
            OnPropertyChanged(nameof(CanDeleteActiveStep));
        }

        public void RefreshPrimaryCommitLabel() => OnPropertyChanged(nameof(PrimaryCommitLabel));

        // Separate panels for individual body regions in Simple Mode
        public ObservableCollection<SimpleMotorNode> FrontMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> BackMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> HeadMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> ArmsMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> LeftArmMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> RightArmMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> LegsMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> LeftLegMotorGrid { get; } = new();
        public ObservableCollection<SimpleMotorNode> RightLegMotorGrid { get; } = new();

        public IEnumerable<SimpleMotorNode> AllSimpleMotors =>
            FrontMotorGrid
                .Concat(BackMotorGrid)
                .Concat(HeadMotorGrid)
                .Concat(ArmsMotorGrid)
                .Concat(LegsMotorGrid);

        public ViewportViewModel()
        {
            AvailableSecondaryOverlays.Add("none");
            foreach (var id in HardwareOverlayDefinitions.AllOverlayIds)
            {
                AvailableSecondaryOverlays.Add(id);
            }
            RebuildSimpleMotorGrid();
            RefreshRoutingSummary();
            LocalizationService.Instance.PropertyChanged += (s, e) => OnPropertyChanged(nameof(PrimaryCommitLabel));
        }

        [ObservableProperty]
        private float _hitX = -0.30f;

        [ObservableProperty]
        private float _hitY = 0.40f;

        [ObservableProperty]
        private float _hitZ = 0.65f;

        [ObservableProperty]
        private float _spreadRadius = 0.15f;

        [ObservableProperty]
        private string _activeZoneName = "Torso";

        [ObservableProperty]
        private bool _showBallisticTrajectory = true;

        [ObservableProperty]
        private bool _showSpreadRadiusGizmo = true;

        [ObservableProperty]
        private bool _showSplineTrajectory = true;

        [ObservableProperty]
        private bool _showActuatorCrosshairs = true;

        [ObservableProperty]
        private bool _isTrajectoryMode = false;

        [ObservableProperty]
        private float _currentEnergy = 1.0f;

        [ObservableProperty]
        private bool _isOrthographic;

        public ObservableCollection<Vector3> TrajectoryPoints { get; } = new();

        public ObservableCollection<string> AvailableOverlays { get; } = new(
            HardwareOverlayDefinitions.AllOverlayIds);

        public ObservableCollection<string> AvailableSecondaryOverlays { get; } = new();

        public IReadOnlyList<ZoneFallbackMode> AvailableZoneFallbackModes { get; } = new[]
        {
            ZoneFallbackMode.SmartOffload,
            ZoneFallbackMode.AlwaysMirror,
            ZoneFallbackMode.StrictZones
        };

        public IReadOnlyList<HybridModalityMode> AvailableHybridModalityModes { get; } = new[]
        {
            HybridModalityMode.SmartCrossover,
            HybridModalityMode.ExclusiveSplit,
            HybridModalityMode.LayeredBoost,
            HybridModalityMode.MirrorAll
        };

        [ObservableProperty]
        private string _selectedSecondaryOverlayId = "none";

        [ObservableProperty]
        private ZoneFallbackMode _zoneFallbackMode = ZoneFallbackMode.SmartOffload;

        [ObservableProperty]
        private HybridModalityMode _hybridModalityMode = HybridModalityMode.SmartCrossover;

        [ObservableProperty]
        private float _vibroDuckingUnderEms = 0.40f;

        [ObservableProperty]
        private string _routingSummary = string.Empty;

        public bool HasSecondaryOverlay =>
            !string.IsNullOrWhiteSpace(SelectedSecondaryOverlayId) &&
            !string.Equals(SelectedSecondaryOverlayId, "none", StringComparison.OrdinalIgnoreCase);

        public bool HasHybridModality
        {
            get
            {
                if (HasSecondaryOverlay) return true;
                var cov = MultiDevicePreviewRouter.ComputeTopologyCoverage(
                    HardwareOverlayDefinitions.CreateById(SelectedOverlayId));
                return cov.VibroZones != HapticZoneMask.None && cov.EmsZones != HapticZoneMask.None;
            }
        }

        public string VibroDuckingPercentLabel => $"{(int)MathF.Round(Math.Clamp(VibroDuckingUnderEms, 0f, 1f) * 100f)}%";

        public LH_Flags PreviewPacketFlags { get; set; } = LH_Flags.None;
        public float PreviewSharpness { get; set; } = 0.8f;

        public Vector3 LastBallisticDirection { get; private set; } = new(0f, 0f, -1f);
        public float LastBallisticNormalizedDepth { get; private set; }
        public bool HasBallisticSolution { get; private set; }

        public MultiDeviceRoutingPolicy CurrentRoutingPolicy => new(
            ZoneFallback: ZoneFallbackMode,
            HybridModality: HybridModalityMode,
            VibroDuckingUnderEms: Math.Clamp(VibroDuckingUnderEms, 0f, 1f),
            AntiTetanusVibroFallback: true);

        // Orbit camera state snapshot (synced live with HapticTcsViewportControl when attached)
        public float CameraYaw { get; set; } = 0.2f;
        public float CameraPitch { get; set; } = 0.12f;
        public float CameraDistance { get; set; } = 2.8f;
        public Vector3 CameraTarget { get; set; } = Vector3.Zero;

        public Func<ViewportCameraSettings>? CaptureLiveCameraState { get; set; }
        public Action<ViewportCameraSettings>? ApplyLiveCameraState { get; set; }

        public ViewportCameraSettings ExportCameraSettings()
        {
            var settings = CaptureLiveCameraState?.Invoke() ?? new ViewportCameraSettings
            {
                YawRad = CameraYaw,
                PitchRad = CameraPitch,
                Distance = CameraDistance,
                TargetX = CameraTarget.X,
                TargetY = CameraTarget.Y,
                TargetZ = CameraTarget.Z,
                IsOrthographic = IsOrthographic
            };

            CameraYaw = settings.YawRad;
            CameraPitch = settings.PitchRad;
            CameraDistance = settings.Distance;
            CameraTarget = new Vector3(settings.TargetX, settings.TargetY, settings.TargetZ);

            settings.ActiveOverlayId = SelectedOverlayId;
            settings.SecondaryOverlayId = HasSecondaryOverlay ? SelectedSecondaryOverlayId : "none";
            settings.IsOrthographic = IsOrthographic;
            settings.ZoneFallbackMode = ZoneFallbackMode.ToString();
            settings.HybridModalityMode = HybridModalityMode.ToString();
            settings.VibroDuckingUnderEms = Math.Clamp(VibroDuckingUnderEms, 0f, 1f);
            return settings;
        }

        public void ApplyCameraSettings(ViewportCameraSettings? settings)
        {
            if (settings == null) return;

            CameraYaw = float.IsFinite(settings.YawRad) ? settings.YawRad : 0.2f;
            CameraPitch = float.IsFinite(settings.PitchRad) ? settings.PitchRad : 0.12f;
            CameraDistance = float.IsFinite(settings.Distance) && settings.Distance > 0.1f ? settings.Distance : 2.8f;
            CameraTarget = new Vector3(
                float.IsFinite(settings.TargetX) ? settings.TargetX : 0f,
                float.IsFinite(settings.TargetY) ? settings.TargetY : 0f,
                float.IsFinite(settings.TargetZ) ? settings.TargetZ : 0f);
            IsOrthographic = settings.IsOrthographic;

            if (!string.IsNullOrWhiteSpace(settings.ActiveOverlayId) &&
                HardwareOverlayDefinitions.AllOverlayIds.Contains(settings.ActiveOverlayId, StringComparer.OrdinalIgnoreCase))
            {
                SelectedOverlayId = HardwareOverlayDefinitions.AllOverlayIds.First(id =>
                    string.Equals(id, settings.ActiveOverlayId, StringComparison.OrdinalIgnoreCase));
            }

            if (string.IsNullOrWhiteSpace(settings.SecondaryOverlayId) ||
                string.Equals(settings.SecondaryOverlayId, "none", StringComparison.OrdinalIgnoreCase))
            {
                SelectedSecondaryOverlayId = "none";
            }
            else if (HardwareOverlayDefinitions.AllOverlayIds.Contains(settings.SecondaryOverlayId, StringComparer.OrdinalIgnoreCase))
            {
                string match = HardwareOverlayDefinitions.AllOverlayIds.First(id =>
                    string.Equals(id, settings.SecondaryOverlayId, StringComparison.OrdinalIgnoreCase));
                SelectedSecondaryOverlayId = string.Equals(match, SelectedOverlayId, StringComparison.OrdinalIgnoreCase)
                    ? "none"
                    : match;
            }

            if (Enum.TryParse<ZoneFallbackMode>(settings.ZoneFallbackMode, ignoreCase: true, out var zoneMode))
            {
                ZoneFallbackMode = zoneMode;
            }
            if (Enum.TryParse<HybridModalityMode>(settings.HybridModalityMode, ignoreCase: true, out var hybridMode))
            {
                HybridModalityMode = hybridMode;
            }
            if (float.IsFinite(settings.VibroDuckingUnderEms))
            {
                VibroDuckingUnderEms = Math.Clamp(settings.VibroDuckingUnderEms, 0f, 1f);
            }

            ApplyLiveCameraState?.Invoke(new ViewportCameraSettings
            {
                YawRad = CameraYaw,
                PitchRad = CameraPitch,
                Distance = CameraDistance,
                TargetX = CameraTarget.X,
                TargetY = CameraTarget.Y,
                TargetZ = CameraTarget.Z,
                IsOrthographic = IsOrthographic,
                ActiveOverlayId = SelectedOverlayId,
                SecondaryOverlayId = HasSecondaryOverlay ? SelectedSecondaryOverlayId : "none",
                ZoneFallbackMode = ZoneFallbackMode.ToString(),
                HybridModalityMode = HybridModalityMode.ToString(),
                VibroDuckingUnderEms = VibroDuckingUnderEms
            });
            RefreshRoutingSummary();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        private bool _isBatchUpdating;
        private bool _suppressHitAudition;

        public void SetSpreadRadiusSilent(float value)
        {
            _suppressHitAudition = true;
            try
            {
                SpreadRadius = value;
            }
            finally
            {
                _suppressHitAudition = false;
            }
        }

        partial void OnHitXChanged(float value)
        {
            if (!_isBatchUpdating) UpdateZoneAndNotify();
        }

        partial void OnHitYChanged(float value)
        {
            if (!_isBatchUpdating) UpdateZoneAndNotify();
        }

        partial void OnHitZChanged(float value)
        {
            if (!_isBatchUpdating) UpdateZoneAndNotify();
        }

        partial void OnIsSimpleGridModeChanged(bool value)
        {
            OnPropertyChanged(nameof(Is3DMode));
        }

        partial void OnSpreadRadiusChanged(float value)
        {
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
            if (!_suppressHitAudition)
            {
                HitPointInteracted?.Invoke(this, EventArgs.Empty);
            }
        }
        partial void OnSelectedOverlayIdChanged(string value)
        {
            if (HasSecondaryOverlay && string.Equals(SelectedSecondaryOverlayId, value, StringComparison.OrdinalIgnoreCase))
            {
                SelectedSecondaryOverlayId = "none";
            }
            RebuildSimpleMotorGrid();
            OnPropertyChanged(nameof(HasHybridModality));
            RefreshRoutingSummary();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        partial void OnSelectedSecondaryOverlayIdChanged(string value)
        {
            OnPropertyChanged(nameof(HasSecondaryOverlay));
            OnPropertyChanged(nameof(HasHybridModality));
            RefreshRoutingSummary();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        partial void OnZoneFallbackModeChanged(ZoneFallbackMode value)
        {
            RefreshRoutingSummary();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        partial void OnHybridModalityModeChanged(HybridModalityMode value)
        {
            RefreshRoutingSummary();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        partial void OnVibroDuckingUnderEmsChanged(float value)
        {
            OnPropertyChanged(nameof(VibroDuckingPercentLabel));
            RefreshRoutingSummary();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RefreshRoutingSummary()
        {
            var coverages = new List<BridgeZoneCoverage>(2)
            {
                MultiDevicePreviewRouter.ComputeTopologyCoverage(HardwareOverlayDefinitions.CreateById(SelectedOverlayId))
            };
            if (HasSecondaryOverlay && !string.Equals(SelectedSecondaryOverlayId, SelectedOverlayId, StringComparison.OrdinalIgnoreCase))
            {
                coverages.Add(MultiDevicePreviewRouter.ComputeTopologyCoverage(HardwareOverlayDefinitions.CreateById(SelectedSecondaryOverlayId)));
            }
            var policy = CurrentRoutingPolicy;
            var ctx = MultiDevicePreviewRouter.BuildContext(coverages, in policy);
            RoutingSummary = MultiDevicePreviewRouter.FormatRoutingSummary(in ctx, in policy);
        }
        partial void OnShowBallisticTrajectoryChanged(bool value) => ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        partial void OnShowSpreadRadiusGizmoChanged(bool value) => ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        partial void OnShowSplineTrajectoryChanged(bool value) => ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        partial void OnShowActuatorCrosshairsChanged(bool value) => ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        partial void OnCurrentEnergyChanged(float value) => ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        partial void OnIsOrthographicChanged(bool value) => ViewportParametersChanged?.Invoke(this, EventArgs.Empty);

        private void UpdateZoneAndNotify()
        {
            var tcs = new TcsVector3(HitX, HitY, HitZ);
            ActiveZoneName = tcs.DetermineZoneHint().ToString();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
            if (!_suppressHitAudition)
            {
                HitPointInteracted?.Invoke(this, EventArgs.Empty);
            }
        }

        public Vector3 GetHitPosition() => new(HitX, HitY, HitZ);

        /// <summary>
        /// Sets hit coordinates atomically without intermediate change events, preventing re-entrancy loops.
        /// </summary>
        public void SetHitPosition(Vector3 p, bool triggerTrajectoryNode = false, bool notifyAudition = true)
        {
            _isBatchUpdating = true;
            try
            {
                HitX = p.X;
                HitY = p.Y;
                HitZ = p.Z;
            }
            finally
            {
                _isBatchUpdating = false;
            }

            var tcs = new TcsVector3(HitX, HitY, HitZ);
            ActiveZoneName = tcs.DetermineZoneHint().ToString();

            if (triggerTrajectoryNode && IsTrajectoryMode)
            {
                var pt = GetHitPosition();
                if (TrajectoryPoints.Count == 0 || Vector3.Distance(TrajectoryPoints[^1], pt) >= 0.15f)
                {
                    AddTrajectoryKeyframe();
                }
            }

            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
            if (notifyAudition && !_suppressHitAudition)
            {
                HitPointInteracted?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SetHitFrom3D(Vector3 p)
        {
            SetHitPosition(p, triggerTrajectoryNode: true);
        }

        public void SyncToControl(HapticTcsViewportControl control)
        {
            ArgumentNullException.ThrowIfNull(control);
            control.SetOverlay(SelectedOverlayId);
            control.SetSecondaryOverlay(HasSecondaryOverlay ? SelectedSecondaryOverlayId : null);
            control.RoutingPolicy = CurrentRoutingPolicy;
            control.PreviewPacketFlags = PreviewPacketFlags;
            control.PreviewSharpness = PreviewSharpness;
            control.ShowBallisticTrajectory = ShowBallisticTrajectory;
            control.ShowSpreadRadiusGizmo = ShowSpreadRadiusGizmo;
            control.ShowSplineTrajectory = ShowSplineTrajectory;
            control.ShowActuatorCrosshairs = ShowActuatorCrosshairs;
            control.IsOrthographic = IsOrthographic;
            control.SetTrajectory(TrajectoryPoints);
            // Keep the normal from mouse raycasting; for trajectory/slider positions compute an approximate normal.
            var newHitPos = GetHitPosition();
            if (Vector3.DistanceSquared(control.CurrentHitPosition, newHitPos) > 1e-6f)
            {
                control.CurrentHitPosition = newHitPos;
                control.UpdateApproximateHitNormal();
            }
            control.CurrentSpreadRadius = SpreadRadius;
            control.CurrentEnergy = CurrentEnergy;
            control.UpdateBallisticSolution();
            control.RecalculateActuatorGains();
            HasBallisticSolution = control.HasBallisticSolution;
            LastBallisticDirection = control.BallisticDirection;
            LastBallisticNormalizedDepth = control.NormalizedPenetrationDepth;
            control.RequestNextFrameRendering();
        }

        [RelayCommand]
        public void AddTrajectoryKeyframe()
        {
            var pt = GetHitPosition();
            TrajectoryPoints.Add(pt);
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        public void ClearTrajectory()
        {
            TrajectoryPoints.Clear();
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        public void CreateDemoCutTrajectory()
        {
            TrajectoryPoints.Clear();
            // Diagonal slash trajectory projected directly onto the front chest surface of the active mannequin.
            var mesh = GlbMeshLoader.GetSharedMannequinMesh();
            foreach (var pt in mesh.BuildDemoChestCutWaypoints())
            {
                TrajectoryPoints.Add(pt);
            }
            ShowSplineTrajectory = true;
            ViewportParametersChanged?.Invoke(this, EventArgs.Empty);
            DemoCutRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        public void CameraFront() => CameraPresetRequested?.Invoke(this, "front");

        [RelayCommand]
        public void CameraBack() => CameraPresetRequested?.Invoke(this, "back");

        [RelayCommand]
        public void CameraRight() => CameraPresetRequested?.Invoke(this, "right");

        [RelayCommand]
        public void CameraTop() => CameraPresetRequested?.Invoke(this, "top");

        [RelayCommand]
        public void CameraReset() => CameraPresetRequested?.Invoke(this, "reset");

        [RelayCommand]
        public void ToggleProjection() => CameraPresetRequested?.Invoke(this, "toggle_projection");

        [RelayCommand]
        public void SwitchTo3DMode()
        {
            IsSimpleGridMode = false;
            OnPropertyChanged(nameof(Is3DMode));
            OnPropertyChanged(nameof(IsSimpleGridMode));
        }

        [RelayCommand]
        public void SwitchToSimpleMode()
        {
            IsSimpleGridMode = true;
            OnPropertyChanged(nameof(Is3DMode));
            OnPropertyChanged(nameof(IsSimpleGridMode));
        }

        [RelayCommand]
        public void ResetHitPosition()
        {
            var mesh = GlbMeshLoader.GetSharedMannequinMesh();
            var hit = mesh.RaycastFrontSurface(0.0f, 0.50f);
            var pos = hit.HasHit && hit.Point.Z > 0.0f
                ? hit.Point + (hit.Normal.LengthSquared() > 1e-9f ? Vector3.Normalize(hit.Normal) : Vector3.UnitZ) * 0.01f
                : new Vector3(0.0f, 0.50f, 0.24f);
            SetHitPosition(pos);
        }

        private bool _isBulkSelectingMotors;

        /// <summary>
        /// Rebuilds the 2D motor grids split into separate panels: Torso (Front/Back), Head, Arms (L/R), Legs/Feet (L/R).
        /// </summary>
        public void RebuildSimpleMotorGrid()
        {
            FrontMotorGrid.Clear();
            BackMotorGrid.Clear();
            HeadMotorGrid.Clear();
            ArmsMotorGrid.Clear();
            LeftArmMotorGrid.Clear();
            RightArmMotorGrid.Clear();
            LegsMotorGrid.Clear();
            LeftLegMotorGrid.Clear();
            RightLegMotorGrid.Clear();
            FocusedSimpleMotor = null;

            var actuators = HardwareOverlayDefinitions.CreateById(SelectedOverlayId);

            // 1. Torso Front / Back
            var frontOrdered = actuators
                .Where(a => a.Zone == LH_ZoneHint.Torso && a.IsFront)
                .OrderByDescending(a => MathF.Round(a.PositionTcs.Y, 2))
                .ThenBy(a => a.PositionTcs.X)
                .ToList();
            var backOrdered = actuators
                .Where(a => a.Zone == LH_ZoneHint.Torso && !a.IsFront)
                .OrderByDescending(a => MathF.Round(a.PositionTcs.Y, 2))
                .ThenBy(a => a.PositionTcs.X)
                .ToList();

            // 2. Head
            var headOrdered = actuators
                .Where(a => a.Zone == LH_ZoneHint.Head)
                .OrderBy(a => a.PositionTcs.X)
                .ToList();

            // 3. Arms (arms, biceps, hands, VR stock) - split into L and R
            var leftArmOrdered = actuators
                .Where(a => a.Zone is LH_ZoneHint.ArmLeft or LH_ZoneHint.HandLeft)
                .OrderByDescending(a => MathF.Round(a.PositionTcs.Y, 2))
                .ThenByDescending(a => a.IsFront)
                .ThenBy(a => MathF.Abs(a.PositionTcs.X))
                .ToList();
            var rightArmOrdered = actuators
                .Where(a => a.Zone is LH_ZoneHint.ArmRight or LH_ZoneHint.HandRight)
                .OrderByDescending(a => MathF.Round(a.PositionTcs.Y, 2))
                .ThenByDescending(a => a.IsFront)
                .ThenBy(a => MathF.Abs(a.PositionTcs.X))
                .ToList();

            // 4. Legs / Feet - split into L (X < 0) and R (X >= 0)
            var leftLegOrdered = actuators
                .Where(a => a.Zone == LH_ZoneHint.Feet && a.PositionTcs.X < 0.0f)
                .OrderByDescending(a => MathF.Round(a.PositionTcs.Y, 2))
                .ThenByDescending(a => a.PositionTcs.Z)
                .ToList();
            var rightLegOrdered = actuators
                .Where(a => a.Zone == LH_ZoneHint.Feet && a.PositionTcs.X >= 0.0f)
                .OrderByDescending(a => MathF.Round(a.PositionTcs.Y, 2))
                .ThenByDescending(a => a.PositionTcs.Z)
                .ToList();

            foreach (var a in frontOrdered) FrontMotorGrid.Add(CreateMotorNode(a));
            foreach (var a in backOrdered) BackMotorGrid.Add(CreateMotorNode(a));
            foreach (var a in headOrdered) HeadMotorGrid.Add(CreateMotorNode(a));

            foreach (var a in leftArmOrdered)
            {
                var node = CreateMotorNode(a);
                LeftArmMotorGrid.Add(node);
                ArmsMotorGrid.Add(node);
            }
            foreach (var a in rightArmOrdered)
            {
                var node = CreateMotorNode(a);
                RightArmMotorGrid.Add(node);
                ArmsMotorGrid.Add(node);
            }

            foreach (var a in leftLegOrdered)
            {
                var node = CreateMotorNode(a);
                LeftLegMotorGrid.Add(node);
                LegsMotorGrid.Add(node);
            }
            foreach (var a in rightLegOrdered)
            {
                var node = CreateMotorNode(a);
                RightLegMotorGrid.Add(node);
                LegsMotorGrid.Add(node);
            }

            (FrontGridColumns, BackGridColumns) = SelectedOverlayId switch
            {
                "bhaptics_x40" or "bhaptics_x16" or "truegear_vest" => (4, 4),
                "owo_skin" => (2, 2),
                _ => (4, 4)
            };

            HeadGridColumns = Math.Clamp(HeadMotorGrid.Count, 1, 6);
            LeftArmGridColumns = LeftArmMotorGrid.Count >= 6 ? 2 : Math.Clamp(LeftArmMotorGrid.Count, 1, 3);
            RightArmGridColumns = RightArmMotorGrid.Count >= 6 ? 2 : Math.Clamp(RightArmMotorGrid.Count, 1, 3);
            LeftLegGridColumns = LeftLegMotorGrid.Count >= 4 ? 2 : 1;
            RightLegGridColumns = RightLegMotorGrid.Count >= 4 ? 2 : 1;

            HasFrontMotors = FrontMotorGrid.Count > 0;
            HasBackMotors = BackMotorGrid.Count > 0;
            HasHeadMotors = HeadMotorGrid.Count > 0;
            HasLeftArmMotors = LeftArmMotorGrid.Count > 0;
            HasRightArmMotors = RightArmMotorGrid.Count > 0;
            HasArmsMotors = ArmsMotorGrid.Count > 0;
            HasLeftLegMotors = LeftLegMotorGrid.Count > 0;
            HasRightLegMotors = RightLegMotorGrid.Count > 0;
            HasLegsMotors = LegsMotorGrid.Count > 0;

            // Sync the zone with the selected overlay (e.g., Tactal -> Head, Tactosy Feet -> Feet).
            if (actuators.Count > 0)
            {
                Vector3 avg = Vector3.Zero;
                foreach (var a in actuators) avg += a.PositionTcs;
                avg /= actuators.Count;
                SetHitPosition(avg, triggerTrajectoryNode: false, notifyAudition: false);
            }

            SelectedSimpleMotorCount = 0;
        }

        private SimpleMotorNode CreateMotorNode(LibreHaptics.Loom.HVBAP.ActuatorDefinition a)
        {
            var node = new SimpleMotorNode
            {
                Index = a.Index,
                FullName = a.Name,
                ShortLabel = FormatShortMotorLabel(a.Name, a.Index),
                PositionTcs = a.PositionTcs,
                Zone = a.Zone,
                IsFront = a.IsFront,
                IsEms = a.IsEms,
                Intensity = Math.Clamp(SimpleIntensity, 0.05f, 1.0f)
            };
            node.PropertyChanged += (s, e) =>
            {
                if (_isBulkSelectingMotors) return;

                if (e.PropertyName == nameof(SimpleMotorNode.IsSelected))
                {
                    if (node.IsSelected)
                    {
                        // Clicking an empty tile paints it with the current brush intensity.
                        node.Intensity = Math.Clamp(SimpleIntensity, 0.05f, 1.0f);
                        FocusedSimpleMotor = node;
                    }
                    OnSimpleMotorSelectionChanged();
                }
                else if (e.PropertyName == nameof(SimpleMotorNode.Intensity))
                {
                    if (node.IsSelected)
                    {
                        OnSimpleMotorSelectionChanged();
                    }
                }
            };
            return node;
        }

        private static string FormatShortMotorLabel(string fullName, int index)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return $"M{index + 1}";
            if (fullName.Contains("Bicep_L", StringComparison.OrdinalIgnoreCase)) return "Bicep L";
            if (fullName.Contains("Bicep_R", StringComparison.OrdinalIgnoreCase)) return "Bicep R";

            var parts = fullName.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && (parts[^1].StartsWith('R') || parts[^1].StartsWith('F') || parts[^1].StartsWith('B')))
            {
                if (parts[^2] is "L" or "R")
                    return $"{parts[^2]} {parts[^1]}";
                return parts[^1];
            }
            if (parts.Length >= 3 && parts[^2] is "L" or "R")
            {
                return $"{parts[^2]} {parts[^1]}";
            }
            if (parts.Length >= 2)
            {
                return $"{parts[^2][..Math.Min(5, parts[^2].Length)]} {parts[^1]}";
            }
            return fullName.Length > 9 ? fullName[..9] : fullName;
        }

        private void OnSimpleMotorSelectionChanged()
        {
            var selected = GetSelectedSimpleMotors();
            SelectedSimpleMotorCount = selected.Count;

            if (selected.Count > 0)
            {
                Vector3 weightedSum = Vector3.Zero;
                float weightSum = 0.0f;
                foreach (var m in selected)
                {
                    float w = Math.Clamp(m.Intensity, 0.05f, 1.0f);
                    weightedSum += m.PositionTcs * w;
                    weightSum += w;
                }
                var centroid = weightSum > 0.0f ? weightedSum / weightSum : Vector3.Zero;

                // Fit the spread radius to the span of the selected motor group.
                float maxDist = 0.12f;
                foreach (var m in selected)
                {
                    float d = Vector3.Distance(centroid, m.PositionTcs);
                    if (d > maxDist) maxDist = d;
                }
                SetSpreadRadiusSilent(Math.Clamp(maxDist, 0.08f, 0.50f));
                SetHitPosition(centroid, triggerTrajectoryNode: false, notifyAudition: false);
            }
        }

        public List<SimpleMotorNode> GetSelectedSimpleMotors()
        {
            var list = new List<SimpleMotorNode>();
            foreach (var m in AllSimpleMotors)
            {
                if (m.IsSelected) list.Add(m);
            }
            return list;
        }

        /// <summary>
        /// Focuses a single motor (e.g., right-click on a tile) for precision intensity editing.
        /// </summary>
        public void FocusSimpleMotor(SimpleMotorNode node)
        {
            ArgumentNullException.ThrowIfNull(node);
            FocusedSimpleMotor = node;
        }

        /// <summary>
        /// Adjusts an individual motor's intensity (e.g., mouse wheel over a tile in ±5% steps).
        /// Scrolling up on an unselected motor enables it; going below 5% disables it.
        /// </summary>
        public void AdjustMotorIntensity(SimpleMotorNode node, float delta)
        {
            ArgumentNullException.ThrowIfNull(node);
            FocusedSimpleMotor = node;

            if (!node.IsSelected)
            {
                if (delta > 0.0f)
                {
                    _isBulkSelectingMotors = true;
                    try
                    {
                        node.Intensity = Math.Clamp(delta, 0.05f, 1.0f);
                        node.IsSelected = true;
                    }
                    finally
                    {
                        _isBulkSelectingMotors = false;
                    }
                    OnSimpleMotorSelectionChanged();
                }
                return;
            }

            float next = node.Intensity + delta;
            if (next < 0.049f)
            {
                node.IsSelected = false;
                return;
            }

            node.Intensity = Math.Clamp(MathF.Round(next * 20.0f) / 20.0f, 0.05f, 1.0f);
        }

        /// <summary>
        /// Restores selection, steps, and per-motor intensities on the 2D grid from the selected timeline effect.
        /// </summary>
        public bool LoadSimpleMotorsFromLayer(LhfxLayer? layer, int? frameIndex = null)
        {
            if (layer?.Parameters == null)
            {
                ClearActiveEffectSteps();
                return false;
            }

            // Check whether the layer belongs to the active hardware overlay.
            if (layer.DeviceFilter != null && layer.DeviceFilter.Count > 0 &&
                !layer.DeviceFilter.Any(d => OverlayMatchesDeviceId(SelectedOverlayId, d)))
            {
                ClearActiveEffectSteps();
                return false;
            }

            var frames = SimpleMotorFrameCodec.ParseFramesOrFallback(layer);
            if (frames.Count == 0)
            {
                ClearActiveEffectSteps();
                return false;
            }

            int targetIdx = frameIndex.HasValue && frameIndex.Value >= 0 && frameIndex.Value < frames.Count
                ? frameIndex.Value
                : frames.Count - 1;

            var activeFrame = frames[targetIdx];
            var perMotor = new Dictionary<int, float>();
            foreach (var kv in activeFrame.MotorIntensities)
            {
                if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mIdx))
                    perMotor[mIdx] = Math.Clamp(kv.Value, 0.05f, 1.0f);
            }

            var (mode, transMs) = SimpleMotorFrameCodec.GetTransitionSettings(layer);
            _isSyncingTransitionSettings = true;
            try
            {
                SimpleTransitionMode = mode;
                SimpleTransitionMs = transMs > 0.5f ? transMs : SimpleMotorFrameCodec.DefaultTransitionMs;
            }
            finally
            {
                _isSyncingTransitionSettings = false;
            }

            RebuildActiveEffectSteps(frames, targetIdx);

            _isBulkSelectingMotors = true;
            try
            {
                SimpleMotorNode? firstLoaded = null;
                foreach (var node in AllSimpleMotors)
                {
                    if (perMotor.TryGetValue(node.Index, out float intensity))
                    {
                        node.Intensity = Math.Clamp(intensity, 0.05f, 1.0f);
                        node.IsSelected = true;
                        firstLoaded ??= node;
                    }
                    else
                    {
                        node.IsSelected = false;
                    }
                }
                FocusedSimpleMotor = firstLoaded;
                SimpleDurationMs = Math.Clamp(activeFrame.DurationMs, 10.0f, 5000.0f);
            }
            finally
            {
                _isBulkSelectingMotors = false;
            }

            OnSimpleMotorSelectionChanged();
            return true;
        }

        public void RebuildActiveEffectSteps(IReadOnlyList<SimpleMotorFrame> frames, int activeIndex)
        {
            ActiveEffectSteps.Clear();
            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                var item = new SimpleStepItem(f.DurationMs)
                {
                    Index = i,
                    StartMs = f.StartMs,
                    MotorCount = f.MotorIntensities.Count,
                    PeakIntensity = SimpleMotorFrameCodec.GetFramePeakIntensity(f),
                    IsActive = i == activeIndex,
                    DurationEdited = (idx, newDur) => SimpleStepDurationChanged?.Invoke(this, (idx, newDur))
                };
                ActiveEffectSteps.Add(item);
            }
            ActiveStepIndex = activeIndex;
            OnPropertyChanged(nameof(HasActiveEffectSteps));
            OnPropertyChanged(nameof(CanDeleteActiveStep));
        }

        public void ClearActiveEffectSteps()
        {
            ActiveEffectSteps.Clear();
            ActiveStepIndex = -1;
            OnPropertyChanged(nameof(HasActiveEffectSteps));
            OnPropertyChanged(nameof(CanDeleteActiveStep));
        }

        /// <summary>
        /// Updates the live active-motor preview on the 2D grid during playback/scrubbing (without altering user selection).
        /// </summary>
        public void UpdateLivePreviewMotors(IReadOnlyDictionary<int, float>? activeMotorIntensities)
        {
            foreach (var node in AllSimpleMotors)
            {
                if (activeMotorIntensities != null &&
                    activeMotorIntensities.TryGetValue(node.Index, out float val))
                {
                    node.LivePreviewIntensity = Math.Clamp(val, 0.0f, 1.0f);
                }
                else if (node.LivePreviewIntensity > 0.0f)
                {
                    node.LivePreviewIntensity = 0.0f;
                }
            }
        }

        public static bool OverlayMatchesDeviceId(string overlayId, string deviceId)
        {
            if (string.Equals(overlayId, deviceId, StringComparison.OrdinalIgnoreCase))
                return true;

            static string Canon(string s) => (s?.Trim().ToLowerInvariant()) switch
            {
                "truegear_vest" => "truegear",
                "bhaptics_tactosy_arms" => "tactosy_arms",
                "bhaptics_tactosy_left" => "tactosy_left",
                "bhaptics_tactosy_right" => "tactosy_right",
                "bhaptics_tactosy2_left" => "tactosy2_left",
                "bhaptics_tactosy2_right" => "tactosy2_right",
                "bhaptics_tactosy_hands" => "tactosy_hands",
                "bhaptics_tactosy_feet" => "tactosy_feet",
                "forcetube_stock" => "forcetube",
                var x => x ?? string.Empty
            };
            return string.Equals(Canon(overlayId), Canon(deviceId), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Reads the motor_index -> intensity (0.05..1.0) map from layer parameters (supports motor_frames, motor_intensities, and legacy motor_indices).
        /// </summary>
        public static Dictionary<int, float> ParseMotorIntensities(LhfxLayer layer)
            => SimpleMotorFrameCodec.ParseMotorIntensities(layer);

        [RelayCommand]
        public void SelectSimpleStep(SimpleStepItem? step)
        {
            if (step == null) return;
            SimpleStepSelected?.Invoke(this, step.Index);
        }

        [RelayCommand]
        public void DeleteActiveSimpleStep()
        {
            if (CanDeleteActiveStep)
            {
                SimpleStepDeleteRequested?.Invoke(this, ActiveStepIndex);
            }
        }

        [RelayCommand]
        public void SetBrushIntensityPreset(string? percentStr)
        {
            if (float.TryParse(percentStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
            {
                SimpleIntensity = Math.Clamp(pct / 100.0f, 0.05f, 1.0f);
            }
        }

        [RelayCommand]
        public void ApplyBrushIntensityToSelected()
        {
            float brush = Math.Clamp(SimpleIntensity, 0.05f, 1.0f);
            _isBulkSelectingMotors = true;
            try
            {
                foreach (var m in AllSimpleMotors)
                {
                    if (m.IsSelected) m.Intensity = brush;
                }
            }
            finally
            {
                _isBulkSelectingMotors = false;
            }
            OnSimpleMotorSelectionChanged();
        }

        private void SelectGroupMotors(IEnumerable<SimpleMotorNode> group)
        {
            float brush = Math.Clamp(SimpleIntensity, 0.05f, 1.0f);
            _isBulkSelectingMotors = true;
            try
            {
                SimpleMotorNode? last = null;
                foreach (var m in group)
                {
                    if (!m.IsSelected) m.Intensity = brush;
                    m.IsSelected = true;
                    last = m;
                }
                if (last != null) FocusedSimpleMotor = last;
            }
            finally
            {
                _isBulkSelectingMotors = false;
            }
            OnSimpleMotorSelectionChanged();
        }

        [RelayCommand]
        public void SelectAllFrontMotors() => SelectGroupMotors(FrontMotorGrid);

        [RelayCommand]
        public void SelectAllBackMotors() => SelectGroupMotors(BackMotorGrid);

        [RelayCommand]
        public void SelectAllHeadMotors() => SelectGroupMotors(HeadMotorGrid);

        [RelayCommand]
        public void SelectAllArmsMotors() => SelectGroupMotors(ArmsMotorGrid);

        [RelayCommand]
        public void SelectAllLegsMotors() => SelectGroupMotors(LegsMotorGrid);

        [RelayCommand]
        public void ClearSimpleMotorSelection()
        {
            _isBulkSelectingMotors = true;
            try
            {
                foreach (var m in AllSimpleMotors) m.IsSelected = false;
            }
            finally
            {
                _isBulkSelectingMotors = false;
            }
            SelectedSimpleMotorCount = 0;
        }

        /// <summary>
        /// Adds selected motors as the next step (clip) on the active track for the current overlay.
        /// </summary>
        [RelayCommand]
        public void AddSimpleMotorsToTimeline()
        {
            var selected = GetSelectedSimpleMotors();
            SimpleMotorsCommitRequested?.Invoke(
                this,
                new SimpleMotorsCommitEventArgs(selected, SimpleIntensity, SimpleDurationMs, SelectedOverlayId, SimpleCommitMode.AppendToActiveTrack));
        }

        /// <summary>
        /// Creates a new independent track for the current overlay and adds the selected motors to it.
        /// </summary>
        [RelayCommand]
        public void AddSimpleMotorsAsNewTrack()
        {
            var selected = GetSelectedSimpleMotors();
            SimpleMotorsCommitRequested?.Invoke(
                this,
                new SimpleMotorsCommitEventArgs(selected, SimpleIntensity, SimpleDurationMs, SelectedOverlayId, SimpleCommitMode.CreateNewTrack));
        }

        /// <summary>
        /// Updates the motors, intensities, and duration of the currently selected clip on the timeline.
        /// </summary>
        [RelayCommand]
        public void UpdateSelectedSimpleClip()
        {
            var selected = GetSelectedSimpleMotors();
            SimpleMotorsCommitRequested?.Invoke(
                this,
                new SimpleMotorsCommitEventArgs(selected, SimpleIntensity, SimpleDurationMs, SelectedOverlayId, SimpleCommitMode.UpdateSelectedClip));
        }
    }
}
