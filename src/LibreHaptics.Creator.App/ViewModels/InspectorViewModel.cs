// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.Core.History;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Loom.Envelopes;

namespace LibreHaptics.Creator.App.ViewModels
{
    /// <summary>
    /// Single multi-select option for the device filter (CheckBox in the Inspector).
    /// </summary>
    public sealed partial class DeviceFilterOption : ViewModelBase
    {
        [ObservableProperty]
        private string _deviceId = "All";

        [ObservableProperty]
        private bool _isSelected;
    }

    public sealed partial class InspectorViewModel : ViewModelBase, IDisposable
    {
        public event EventHandler? LayerModified;
        public event EventHandler? AssetMetadataModified;

        /// <summary>
        /// Raised after an undoable change to the layer identifier (Id).
        /// MainWindowViewModel forwards this to TimelineViewModel.NotifyLayerRenamed.
        /// </summary>
        public event EventHandler<LhfxLayer>? LayerIdChanged;

        /// <summary>
        /// Raised when the user clicks "Apply 3D Ballistics" in the Inspector.
        /// MainWindowViewModel reads the viewport ballistic solution and records an undoable edit.
        /// </summary>
        public event EventHandler? ApplyViewportBallisticsRequested;

        /// <summary>
        /// Raised when the user requests a one-shot C.2 ballistic penetration test packet over live IPC.
        /// </summary>
        public event EventHandler? BallisticTestShotRequested;

        private readonly HistoryManager? _history;
        private readonly FastFormulaCompiler _formulaCompiler = new();

        private LhfxAsset? _boundAsset;
        private LhfxLayer? _boundLayer;
        private bool _isApplyingLayerChange;
        private bool _isApplyingAssetChange;
        private bool _isApplyingUndoRedo;

        // Slider coalescing: groups rapid edits to a single property into one history command (on Dispatcher.UIThread).
        private readonly DispatcherTimer _coalesceTimer;
        private string? _pendingProperty;
        private object? _pendingOldValue;
        private bool _pendingHasOldValue;

        public InspectorViewModel()
            : this(history: null)
        {
        }

        public InspectorViewModel(HistoryManager? history)
        {
            _history = history;
            _coalesceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _coalesceTimer.Tick += (s, e) =>
            {
                _coalesceTimer.Stop();
                FlushPendingHistoryCommand();
            };
            foreach (var dev in AvailableDevices)
            {
                var opt = new DeviceFilterOption { DeviceId = dev, IsSelected = dev == "All" };
                opt.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(DeviceFilterOption.IsSelected))
                        OnDeviceSelectionChanged(opt);
                };
                DeviceOptions.Add(opt);
            }
            UpdateAdsrPreview();
            UpdateDeviceFilterSummary();
        }

        private bool _isSyncingDevices;

        private void OnDeviceSelectionChanged(DeviceFilterOption changed)
        {
            if (_isSyncingDevices || _boundLayer == null || _isApplyingLayerChange || _isApplyingUndoRedo) return;

            _isSyncingDevices = true;
            try
            {
                if (changed.DeviceId == "All" && changed.IsSelected)
                {
                    // All = clear the rest.
                    foreach (var o in DeviceOptions)
                        if (o.DeviceId != "All" && o.IsSelected) o.IsSelected = false;
                }
                else if (changed.DeviceId != "All" && changed.IsSelected)
                {
                    var all = DeviceOptions.FirstOrDefault(o => o.DeviceId == "All");
                    if (all != null && all.IsSelected) all.IsSelected = false;
                }

                var selected = DeviceOptions.Where(o => o.IsSelected).Select(o => o.DeviceId).ToList();
                var oldValue = _boundLayer.DeviceFilter != null ? new List<string>(_boundLayer.DeviceFilter) : null;
                var newValue = selected.Count == 0 ? null : new List<string>(selected);
                ApplyLayerValue(_boundLayer, "DeviceFilter", newValue);
                PushHistoryCommand("DeviceFilter", oldValue, newValue);
                UpdateDeviceFilterSummary();
                LayerModified?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                _isSyncingDevices = false;
            }
        }

        [ObservableProperty]
        private string _deviceFilterSummary = "All";

        [ObservableProperty]
        private string _adsrPreviewPath = "M 0,42 L 10,4 L 290,42";

        [ObservableProperty]
        private string _totalAdsrDurationLabel = "47 ms";

        private void UpdateDeviceFilterSummary()
        {
            var selected = DeviceOptions.Where(o => o.IsSelected).Select(o => o.DeviceId).ToList();
            if (selected.Count == 0 || selected.Any(d => d.Equals("All", StringComparison.OrdinalIgnoreCase)))
            {
                DeviceFilterSummary = LocalizationService.Instance.Get("device.all");
                return;
            }

            if (selected.Count == 1)
            {
                DeviceFilterSummary = selected[0];
            }
            else
            {
                DeviceFilterSummary = $"{selected.Count}: {string.Join(", ", selected.Take(2))}{(selected.Count > 2 ? "..." : "")}";
            }
        }

        private void UpdateAdsrPreview()
        {
            const float w = 290.0f;
            const float h = 42.0f;
            const int samples = 48;

            float totalMs = Math.Max(AttackMs + DecayMs + ReleaseMs, 1.0f);
            TotalAdsrDurationLabel = $"{totalMs:F0} ms";

            var curve = EnvelopeCalculator.ParseCurveType(CurveType);
            var sb = new StringBuilder(512);

            for (int i = 0; i <= samples; i++)
            {
                float u = i / (float)samples;
                float t = u * totalMs;
                float gain = Math.Clamp(EnvelopeCalculator.CalculateAdsrGain(t, AttackMs, DecayMs, SustainLevel, ReleaseMs, curve), 0.0f, 1.0f);
                float x = u * w;
                float y = (h - 2.0f) - gain * (h - 6.0f);
                sb.Append(i == 0 ? "M " : " L ");
                sb.Append(CultureInfo.InvariantCulture, $"{x:F1},{y:F1}");
            }

            AdsrPreviewPath = sb.ToString();
        }

        private void PushHistoryCommand(string property, object? oldValue, object? newValue)
        {
            if (_history == null || EqualsBoxed(oldValue, newValue)) return;
            QueuePendingHistory(property, oldValue);
        }

        private void QueuePendingHistory(string property, object? oldValue)
        {
            if (_history == null) return;
            if (_pendingProperty != property)
            {
                FlushPendingHistoryCommand();
                _pendingProperty = property;
                _pendingOldValue = oldValue;
                _pendingHasOldValue = true;
            }
            else if (!_pendingHasOldValue)
            {
                _pendingOldValue = oldValue;
                _pendingHasOldValue = true;
            }
            // else: preserve the original oldValue from the start of the slider drag.

            // Restart coalescing window: one slider drag = one history command.
            _coalesceTimer.Stop();
            _coalesceTimer.Start();
        }

        private static string NormalizeDeviceAlias(string deviceId)
        {
            return (deviceId?.Trim().ToLowerInvariant()) switch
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
                var s => s ?? string.Empty
            };
        }

        private void SyncDeviceOptionsFromLayer(LhfxLayer layer)
        {
            _isSyncingDevices = true;
            try
            {
                var current = layer.DeviceFilter;
                bool all = current == null || current.Count == 0 ||
                    current.Any(d => d.Equals("All", StringComparison.OrdinalIgnoreCase));
                foreach (var o in DeviceOptions)
                {
                    o.IsSelected = all
                        ? o.DeviceId == "All"
                        : current!.Any(d =>
                            d.Equals(o.DeviceId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(NormalizeDeviceAlias(d), NormalizeDeviceAlias(o.DeviceId), StringComparison.OrdinalIgnoreCase));
                }
                // No explicit selection and not All -> check All for UI consistency.
                if (!all && !DeviceOptions.Any(o => o.IsSelected))
                {
                    var allOpt = DeviceOptions.FirstOrDefault(o => o.DeviceId == "All");
                    if (allOpt != null) allOpt.IsSelected = true;
                }
                UpdateDeviceFilterSummary();
            }
            finally
            {
                _isSyncingDevices = false;
            }
        }

        [ObservableProperty]
        private string _effectId = "new_effect";

        [ObservableProperty]
        private string _effectHashHex = LH_EffectHash.ComputeHex("new_effect");

        [ObservableProperty]
        private bool _inheritIncomingPosition;

        [ObservableProperty]
        private string _layerId = "kinetic_strike";

        [ObservableProperty]
        private string _modality = "vibro";

        public bool IsVibroModality => string.Equals(Modality, "vibro", StringComparison.OrdinalIgnoreCase);
        public bool IsEmsModality => string.Equals(Modality, "ems", StringComparison.OrdinalIgnoreCase);
        public bool IsThermalModality => string.Equals(Modality, "thermal", StringComparison.OrdinalIgnoreCase);
        public bool IsPressureModality => string.Equals(Modality, "pressure", StringComparison.OrdinalIgnoreCase);

        [ObservableProperty]
        private int _priority = 8;

        [ObservableProperty]
        private string _targetBus = "CRITICAL_IMPACT";

        /// <summary>
        /// Anatomical zone hint for the layer: "Auto (TCS)" (= null in .lhfx) or
        /// Torso / Head / ArmLeft / ArmRight / HandLeft / HandRight / Feet.
        /// </summary>
        [ObservableProperty]
        private string _zoneHint = "Auto (TCS)";

        // ADSR Envelope
        [ObservableProperty]
        private float _attackMs = 2.0f;

        [ObservableProperty]
        private float _decayMs = 45.0f;

        [ObservableProperty]
        private float _sustainLevel = 0.0f;

        [ObservableProperty]
        private float _releaseMs = 0.0f;

        [ObservableProperty]
        private string _curveType = "exponential_decay";

        // Vibro Parameters
        [ObservableProperty]
        private float _intensity = 1.0f;

        [ObservableProperty]
        private float _sharpness = 0.8f;

        [ObservableProperty]
        private float _baseFreqHz = 180.0f;

        [ObservableProperty]
        private float _freqGlideHz = 0.0f;

        [ObservableProperty]
        private string _waveShape = "sine";

        [ObservableProperty]
        private bool _activeBraking = true;

        // C.2 Ballistic Penetration Parameters (vibro layers)
        [ObservableProperty]
        private float _penetrationDepth;

        [ObservableProperty]
        private float _exitDirX;

        [ObservableProperty]
        private float _exitDirY;

        [ObservableProperty]
        private float _exitDirZ = -1.0f;

        public bool HasBallisticPenetration => PenetrationDepth > 0.001f;

        // Per-layer dynamic formulas (LHFX v1.1)
        [ObservableProperty]
        private string _intensityFormula = string.Empty;

        [ObservableProperty]
        private string _decayMsFormula = string.Empty;

        [ObservableProperty]
        private string _durationScaleFormula = string.Empty;

        [ObservableProperty]
        private string _layerFormulaValidationMessage = string.Empty;

        [ObservableProperty]
        private bool _isLayerFormulaValid = true;

        // EMS Parameters
        [ObservableProperty]
        private int _pulseWidthUs = 250;

        [ObservableProperty]
        private string _muscleGroup = "pectoral";

        public float EstimatedEmsChargeUc =>
            MathF.Round(Math.Clamp(Intensity, 0f, 1.5f) * 100f * Math.Clamp(PulseWidthUs, 20, 500) / 1000f, 1);

        public string EmsChargeLabel => string.Create(CultureInfo.InvariantCulture, $"{EstimatedEmsChargeUc:F1} / 25.0 µC");
        public bool IsEmsChargeNearLimit => EstimatedEmsChargeUc > 22.0f;

        // Precision NumericUpDown wrappers
        public decimal? EditableAttackMs
        {
            get => (decimal)MathF.Round(AttackMs, 1);
            set { if (value.HasValue) AttackMs = Math.Clamp((float)value.Value, 0f, 100f); }
        }

        public decimal? EditableDecayMs
        {
            get => (decimal)MathF.Round(DecayMs, 1);
            set { if (value.HasValue) DecayMs = Math.Clamp((float)value.Value, 1f, 5000f); }
        }

        public decimal? EditableSustainLevel
        {
            get => (decimal)MathF.Round(SustainLevel, 2);
            set { if (value.HasValue) SustainLevel = Math.Clamp((float)value.Value, 0f, 1f); }
        }

        public decimal? EditableReleaseMs
        {
            get => (decimal)MathF.Round(ReleaseMs, 1);
            set { if (value.HasValue) ReleaseMs = Math.Clamp((float)value.Value, 0f, 5000f); }
        }

        public decimal? EditableBaseFreqHz
        {
            get => (decimal)MathF.Round(BaseFreqHz, 0);
            set { if (value.HasValue) BaseFreqHz = Math.Clamp((float)value.Value, 10f, 400f); }
        }

        public decimal? EditableSharpness
        {
            get => (decimal)MathF.Round(Sharpness, 2);
            set { if (value.HasValue) Sharpness = Math.Clamp((float)value.Value, 0f, 1f); }
        }

        public decimal? EditableIntensity
        {
            get => (decimal)MathF.Round(Intensity, 2);
            set { if (value.HasValue) Intensity = Math.Clamp((float)value.Value, 0f, 1.5f); }
        }

        public decimal? EditableFreqGlideHz
        {
            get => (decimal)MathF.Round(FreqGlideHz, 0);
            set { if (value.HasValue) FreqGlideHz = Math.Clamp((float)value.Value, -200f, 200f); }
        }

        public decimal? EditablePulseWidthUs
        {
            get => PulseWidthUs;
            set { if (value.HasValue) PulseWidthUs = Math.Clamp((int)Math.Round(value.Value), 20, 500); }
        }

        // Thermal Parameters
        [ObservableProperty]
        private float _temperatureBias = 0.0f;

        [ObservableProperty]
        private float _heatingRate = 18.0f;

        // Pressure Parameters
        [ObservableProperty]
        private float _pressureLevel = 0.5f;

        [ObservableProperty]
        private float _holdMs = 350.0f;

        public ObservableCollection<string> AvailableModalities { get; } = new() { "vibro", "ems", "thermal", "pressure" };
        public ObservableCollection<string> AvailableBuses { get; } = new() { "CRITICAL_IMPACT", "WEAPON_RECOIL", "ENVIRONMENT", "PLAYER_VITALS", "UI_FEEDBACK", "UI_AND_BODY" };
        public ObservableCollection<string> AvailableCurves { get; } = new() { "linear", "exponential_decay", "smoothstep", "logarithmic" };
        public ObservableCollection<string> AvailableWaveShapes { get; } = new() { "sine", "triangle", "square", "noise", "impulse" };
        public ObservableCollection<string> AvailableZoneHints { get; } = new()
            { "Auto (TCS)", "Torso", "Head", "ArmLeft", "ArmRight", "HandLeft", "HandRight", "Feet" };

        /// <summary>
        /// Target hardware for the layer (multi-select). "All" = no filtering (null in .lhfx).
        /// IDs match HardwareOverlayDefinitions.AllOverlayIds + "All".
        /// </summary>
        public ObservableCollection<string> AvailableDevices { get; } = new()
            { "All", "bhaptics_x40", "bhaptics_x16", "bhaptics_tactal", "tactosy_arms", "tactosy_left", "tactosy_right", "tactosy2_left", "tactosy2_right", "tactosy_hands", "tactosy_feet", "owo_skin", "truegear", "forcetube" };

        public ObservableCollection<DeviceFilterOption> DeviceOptions { get; } = new();

        /// <summary>
        /// Binds global metadata of the <see cref="LhfxAsset"/> (Effect ID, FNV-1a effect_hash, target_bus, priority, TCS position inheritance).
        /// </summary>
        public void BindAssetMetadata(LhfxAsset asset)
        {
            ArgumentNullException.ThrowIfNull(asset);
            _isApplyingAssetChange = true;
            try
            {
                _boundAsset = asset;
                asset.Metadata ??= new LhfxMetadata();
                asset.Spatial ??= new LhfxSpatial();

                string resolvedId = string.IsNullOrWhiteSpace(asset.Metadata.Id) ? "new_effect" : asset.Metadata.Id;
                EffectId = resolvedId;
                EffectHashHex = LH_EffectHash.ComputeHex(resolvedId);
                TargetBus = string.IsNullOrWhiteSpace(asset.Metadata.TargetBus) ? "CRITICAL_IMPACT" : asset.Metadata.TargetBus;
                Priority = Math.Clamp(asset.Metadata.Priority, 0, 10);
                InheritIncomingPosition = asset.Spatial.DefaultPosition == null;
            }
            finally
            {
                _isApplyingAssetChange = false;
            }
        }

        public void BindLayer(LhfxLayer layer)
        {
            ArgumentNullException.ThrowIfNull(layer);
            FlushPendingHistoryCommand();
            _isApplyingLayerChange = true;
            _boundLayer = layer;

            LayerId = layer.Id;
            Modality = layer.Modality;
            UpdateModalityFlags();
            ZoneHint = string.IsNullOrWhiteSpace(layer.ZoneHint) ? "Auto (TCS)" : layer.ZoneHint;
            SyncDeviceOptionsFromLayer(layer);

            if (layer.Envelope != null)
            {
                AttackMs = layer.Envelope.AttackMs;
                DecayMs = layer.Envelope.DecayMs;
                SustainLevel = layer.Envelope.SustainLevel;
                ReleaseMs = layer.Envelope.ReleaseMs;
                CurveType = layer.Envelope.CurveType ?? "exponential_decay";
            }

            var p = layer.Parameters;
            IntensityFormula = string.Empty;
            DecayMsFormula = string.Empty;
            DurationScaleFormula = string.Empty;
            WaveShape = "sine";
            PenetrationDepth = 0f;
            ExitDirX = 0f;
            ExitDirY = 0f;
            ExitDirZ = -1.0f;
            IsLayerFormulaValid = true;
            LayerFormulaValidationMessage = string.Empty;

            if (p != null)
            {
                if (IsStringFormulaParam(p, "intensity", out string? intExpr))
                {
                    IntensityFormula = intExpr!;
                }
                else if (TryGetFloat(p, "intensity", out float fInt))
                {
                    Intensity = fInt;
                }
                else if (TryGetFloat(p, "energy", out float fEnergy))
                {
                    Intensity = fEnergy;
                }

                if (IsStringFormulaParam(p, "decay_ms", out string? decExpr))
                    DecayMsFormula = decExpr!;
                if (IsStringFormulaParam(p, "duration_scale", out string? durExpr))
                    DurationScaleFormula = durExpr!;

                if (TryGetFloat(p, "sharpness", out float fSh)) Sharpness = fSh;
                if (TryGetFloat(p, "base_freq_hz", out float fFreq)) BaseFreqHz = fFreq;
                else if (TryGetFloat(p, "frequency_hz", out float fEmsFreq)) BaseFreqHz = fEmsFreq;
                if (TryGetFloat(p, "freq_glide_hz", out float fGlide)) FreqGlideHz = fGlide;
                if (TryGetString(p, "wave_shape", out string? sWave) && !string.IsNullOrWhiteSpace(sWave))
                    WaveShape = NormalizeWaveShape(sWave);
                if (TryGetBool(p, "active_braking", out bool bBrk)) ActiveBraking = bBrk;

                if (TryGetFloat(p, "penetration_depth", out float fPen)) PenetrationDepth = Math.Clamp(fPen, 0f, 1f);
                if (TryGetFloat(p, "exit_dir_x", out float fEx)) ExitDirX = Math.Clamp(fEx, -1f, 1f);
                if (TryGetFloat(p, "exit_dir_y", out float fEy)) ExitDirY = Math.Clamp(fEy, -1f, 1f);
                if (TryGetFloat(p, "exit_dir_z", out float fEz)) ExitDirZ = Math.Clamp(fEz, -1f, 1f);

                if (TryGetInt(p, "pulse_width_us", out int pw)) PulseWidthUs = pw;
                if (TryGetString(p, "muscle_group_hint", out string? sMg)) MuscleGroup = sMg!;
                if (TryGetFloat(p, "temperature_bias", out float fTb)) TemperatureBias = fTb;
                if (TryGetFloat(p, "heating_rate_c_s", out float fHr)) HeatingRate = fHr;
                else if (TryGetFloat(p, "ramp_rate_c_per_s", out float fRr)) HeatingRate = fRr;
                if (TryGetFloat(p, "pressure_level", out float fPl)) PressureLevel = fPl;
                if (TryGetFloat(p, "hold_ms", out float fHm)) HoldMs = fHm;
                else if (TryGetFloat(p, "hold_duration_ms", out float fHd)) HoldMs = fHd;
            }

            OnPropertyChanged(nameof(HasBallisticPenetration));
            ValidateLayerFormulas(out _);

            // Priority/TargetBus (from asset or defaults)
            ZoneHint = string.IsNullOrWhiteSpace(layer.ZoneHint) ? "Auto (TCS)" : layer.ZoneHint;
            SyncDeviceOptionsFromLayer(layer);
            UpdateAdsrPreview();

            _isApplyingLayerChange = false;
        }

        private static string NormalizeWaveShape(string? raw) => (raw?.Trim().ToLowerInvariant()) switch
        {
            "triangle" => "triangle",
            "square" => "square",
            "noise" => "noise",
            "impulse" => "impulse",
            _ => "sine"
        };

        private static bool IsStringFormulaParam(Dictionary<string, object> p, string key, out string? expression)
        {
            expression = null;
            if (!p.TryGetValue(key, out var obj) || obj == null) return false;
            string? str = obj as string;
            if (str == null && obj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.String)
                str = je.GetString();

            if (!string.IsNullOrWhiteSpace(str) &&
                !float.TryParse(str.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                expression = str.Trim();
                return true;
            }
            return false;
        }

        private bool ValidateLayerFormulas(out (bool IntOk, bool DecOk, bool DurOk) flags)
        {
            bool intOk = true;
            bool decOk = true;
            bool durOk = true;
            string? error = null;

            if (!string.IsNullOrWhiteSpace(IntensityFormula))
            {
                try { _ = _formulaCompiler.Compile(IntensityFormula.Trim()); }
                catch (Exception ex) { intOk = false; error ??= $"intensity: {ex.Message}"; }
            }
            if (!string.IsNullOrWhiteSpace(DecayMsFormula))
            {
                try { _ = _formulaCompiler.Compile(DecayMsFormula.Trim()); }
                catch (Exception ex) { decOk = false; error ??= $"decay_ms: {ex.Message}"; }
            }
            if (!string.IsNullOrWhiteSpace(DurationScaleFormula))
            {
                try { _ = _formulaCompiler.Compile(DurationScaleFormula.Trim()); }
                catch (Exception ex) { durOk = false; error ??= $"duration_scale: {ex.Message}"; }
            }

            flags = (intOk, decOk, durOk);
            IsLayerFormulaValid = intOk && decOk && durOk;
            LayerFormulaValidationMessage = IsLayerFormulaValid
                ? (HasAnyLayerFormula() ? LocalizationService.Instance.Get("inspector.formula_valid") : string.Empty)
                : error ?? "Invalid formula";
            return IsLayerFormulaValid;
        }

        private bool HasAnyLayerFormula() =>
            !string.IsNullOrWhiteSpace(IntensityFormula) ||
            !string.IsNullOrWhiteSpace(DecayMsFormula) ||
            !string.IsNullOrWhiteSpace(DurationScaleFormula);

        private static bool TryGetFloat(System.Collections.Generic.Dictionary<string, object> p, string key, out float value)
        {
            value = 0f;
            if (!p.TryGetValue(key, out var obj) || obj == null) return false;
            if (obj is System.Text.Json.JsonElement je)
            {
                if (je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetSingle(out value)) return float.IsFinite(value);
                if (je.ValueKind == System.Text.Json.JsonValueKind.String)
                    return float.TryParse(je.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
                return false;
            }
            if (obj is float f) { value = f; return float.IsFinite(f); }
            if (obj is double d) { value = (float)d; return double.IsFinite(d); }
            if (obj is int i) { value = i; return true; }
            if (obj is long l) { value = l; return true; }
            return float.TryParse(obj.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
        }

        private static bool TryGetInt(System.Collections.Generic.Dictionary<string, object> p, string key, out int value)
        {
            value = 0;
            if (!p.TryGetValue(key, out var obj) || obj == null) return false;
            if (obj is System.Text.Json.JsonElement je)
            {
                if (je.ValueKind == System.Text.Json.JsonValueKind.Number)
                {
                    if (je.TryGetInt32(out value)) return true;
                    if (je.TryGetDouble(out double jd) && double.IsFinite(jd)) { value = (int)Math.Round(jd); return true; }
                }
                if (je.ValueKind == System.Text.Json.JsonValueKind.String)
                    return int.TryParse(je.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
                return false;
            }
            if (obj is int i) { value = i; return true; }
            if (obj is long l) { value = (int)l; return true; }
            if (obj is float f) { value = (int)MathF.Round(f); return true; }
            if (obj is double d) { value = (int)Math.Round(d); return true; }
            return int.TryParse(obj.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetBool(System.Collections.Generic.Dictionary<string, object> p, string key, out bool value)
        {
            value = false;
            if (!p.TryGetValue(key, out var obj) || obj == null) return false;
            if (obj is System.Text.Json.JsonElement je)
            {
                if (je.ValueKind == System.Text.Json.JsonValueKind.True) { value = true; return true; }
                if (je.ValueKind == System.Text.Json.JsonValueKind.False) { value = false; return true; }
                if (je.ValueKind == System.Text.Json.JsonValueKind.String)
                    return bool.TryParse(je.GetString(), out value);
                return false;
            }
            if (obj is bool b) { value = b; return true; }
            return bool.TryParse(obj.ToString(), out value);
        }

        private static bool TryGetString(System.Collections.Generic.Dictionary<string, object> p, string key, out string? value)
        {
            value = null;
            if (!p.TryGetValue(key, out var obj) || obj == null) return false;
            if (obj is System.Text.Json.JsonElement je)
            {
                value = je.ValueKind == System.Text.Json.JsonValueKind.String ? je.GetString() : je.ToString();
                return value != null;
            }
            value = obj.ToString();
            return value != null;
        }

        partial void OnEffectIdChanged(string value)
        {
            EffectHashHex = LH_EffectHash.ComputeHex(value);
            if (_boundAsset != null && !_isApplyingAssetChange)
            {
                _boundAsset.Metadata ??= new LhfxMetadata();
                _boundAsset.Metadata.Id = string.IsNullOrWhiteSpace(value) ? "new_effect" : value.Trim();
                AssetMetadataModified?.Invoke(this, EventArgs.Empty);
            }
        }

        partial void OnTargetBusChanged(string value)
        {
            if (_boundAsset != null && !_isApplyingAssetChange && !string.IsNullOrWhiteSpace(value))
            {
                _boundAsset.Metadata ??= new LhfxMetadata();
                _boundAsset.Metadata.TargetBus = value.Trim();
                AssetMetadataModified?.Invoke(this, EventArgs.Empty);
            }
        }

        partial void OnPriorityChanged(int value)
        {
            int clamped = Math.Clamp(value, 0, 10);
            if (_boundAsset != null && !_isApplyingAssetChange)
            {
                _boundAsset.Metadata ??= new LhfxMetadata();
                _boundAsset.Metadata.Priority = clamped;
                AssetMetadataModified?.Invoke(this, EventArgs.Empty);
            }
        }

        partial void OnInheritIncomingPositionChanged(bool value)
        {
            if (_boundAsset != null && !_isApplyingAssetChange)
            {
                _boundAsset.Spatial ??= new LhfxSpatial();
                _boundAsset.Spatial.DefaultPosition = value
                    ? null
                    : (_boundAsset.Spatial.DefaultPosition ?? new LhfxPosition(0f, 0.4f, 1f));
                AssetMetadataModified?.Invoke(this, EventArgs.Empty);
            }
        }

        partial void OnLayerIdChanged(string value) => SyncToBoundLayer();
        partial void OnModalityChanged(string value)
        {
            UpdateModalityFlags();
            SyncToBoundLayer();
        }
        partial void OnZoneHintChanged(string value) => SyncToBoundLayer();

        private void UpdateModalityFlags()
        {
            OnPropertyChanged(nameof(IsVibroModality));
            OnPropertyChanged(nameof(IsEmsModality));
            OnPropertyChanged(nameof(IsThermalModality));
            OnPropertyChanged(nameof(IsPressureModality));
        }
        partial void OnCurveTypeChanged(string value) { UpdateAdsrPreview(); SyncToBoundLayer(); }
        partial void OnFreqGlideHzChanged(float value) { OnPropertyChanged(nameof(EditableFreqGlideHz)); SyncToBoundLayer(); }
        partial void OnWaveShapeChanged(string value) => SyncToBoundLayer();
        partial void OnPenetrationDepthChanged(float value)
        {
            OnPropertyChanged(nameof(HasBallisticPenetration));
            SyncToBoundLayer();
        }
        partial void OnExitDirXChanged(float value) => SyncToBoundLayer();
        partial void OnExitDirYChanged(float value) => SyncToBoundLayer();
        partial void OnExitDirZChanged(float value) => SyncToBoundLayer();
        partial void OnIntensityFormulaChanged(string value) => SyncToBoundLayer();
        partial void OnDecayMsFormulaChanged(string value) => SyncToBoundLayer();
        partial void OnDurationScaleFormulaChanged(string value) => SyncToBoundLayer();
        partial void OnPulseWidthUsChanged(int value)
        {
            OnPropertyChanged(nameof(EditablePulseWidthUs));
            OnPropertyChanged(nameof(EstimatedEmsChargeUc));
            OnPropertyChanged(nameof(EmsChargeLabel));
            OnPropertyChanged(nameof(IsEmsChargeNearLimit));
            SyncToBoundLayer();
        }
        partial void OnMuscleGroupChanged(string value) => SyncToBoundLayer();
        partial void OnTemperatureBiasChanged(float value) => SyncToBoundLayer();
        partial void OnHeatingRateChanged(float value) => SyncToBoundLayer();
        partial void OnPressureLevelChanged(float value) => SyncToBoundLayer();
        partial void OnHoldMsChanged(float value) => SyncToBoundLayer();
        partial void OnAttackMsChanged(float value) { OnPropertyChanged(nameof(EditableAttackMs)); UpdateAdsrPreview(); SyncToBoundLayer(); }
        partial void OnDecayMsChanged(float value) { OnPropertyChanged(nameof(EditableDecayMs)); UpdateAdsrPreview(); SyncToBoundLayer(); }
        partial void OnSustainLevelChanged(float value) { OnPropertyChanged(nameof(EditableSustainLevel)); UpdateAdsrPreview(); SyncToBoundLayer(); }
        partial void OnReleaseMsChanged(float value) { OnPropertyChanged(nameof(EditableReleaseMs)); UpdateAdsrPreview(); SyncToBoundLayer(); }
        partial void OnBaseFreqHzChanged(float value) { OnPropertyChanged(nameof(EditableBaseFreqHz)); SyncToBoundLayer(); }
        partial void OnIntensityChanged(float value)
        {
            OnPropertyChanged(nameof(EditableIntensity));
            OnPropertyChanged(nameof(EstimatedEmsChargeUc));
            OnPropertyChanged(nameof(EmsChargeLabel));
            OnPropertyChanged(nameof(IsEmsChargeNearLimit));
            SyncToBoundLayer();
        }
        partial void OnSharpnessChanged(float value) { OnPropertyChanged(nameof(EditableSharpness)); SyncToBoundLayer(); }
        partial void OnActiveBrakingChanged(bool value) => SyncToBoundLayer();

        [RelayCommand]
        public void ApplyBallisticsFromViewport()
        {
            ApplyViewportBallisticsRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        public void FireBallisticTestShot()
        {
            BallisticTestShotRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        public void ClearBallistics()
        {
            if (_boundLayer == null) return;
            FlushPendingHistoryCommand();
            var layer = _boundLayer;
            layer.Parameters ??= new Dictionary<string, object>();

            var oldPen = GetParameter(layer, "penetration_depth");
            var oldX = GetParameter(layer, "exit_dir_x");
            var oldY = GetParameter(layer, "exit_dir_y");
            var oldZ = GetParameter(layer, "exit_dir_z");

            if (_history != null && (oldPen != null || oldX != null || oldY != null || oldZ != null))
            {
                _history.ExecuteCommand(new DelegateCommand(
                    $"Clear ballistics on {layer.Id}",
                    execute: () =>
                    {
                        layer.Parameters?.Remove("penetration_depth");
                        layer.Parameters?.Remove("exit_dir_x");
                        layer.Parameters?.Remove("exit_dir_y");
                        layer.Parameters?.Remove("exit_dir_z");
                    },
                    undo: () =>
                    {
                        layer.Parameters ??= new Dictionary<string, object>();
                        if (oldPen != null) layer.Parameters["penetration_depth"] = oldPen;
                        if (oldX != null) layer.Parameters["exit_dir_x"] = oldX;
                        if (oldY != null) layer.Parameters["exit_dir_y"] = oldY;
                        if (oldZ != null) layer.Parameters["exit_dir_z"] = oldZ;
                    }));
            }
            else
            {
                layer.Parameters.Remove("penetration_depth");
                layer.Parameters.Remove("exit_dir_x");
                layer.Parameters.Remove("exit_dir_y");
                layer.Parameters.Remove("exit_dir_z");
            }

            _isApplyingLayerChange = true;
            try
            {
                PenetrationDepth = 0f;
                ExitDirX = 0f;
                ExitDirY = 0f;
                ExitDirZ = -1.0f;
                OnPropertyChanged(nameof(HasBallisticPenetration));
            }
            finally
            {
                _isApplyingLayerChange = false;
            }
            LayerModified?.Invoke(this, EventArgs.Empty);
        }

        private void SyncToBoundLayer()
        {
            if (_boundLayer == null || _isApplyingLayerChange || _isApplyingUndoRedo) return;

            var layer = _boundLayer;
            // Per-property diff snapshot: current layer value (old) vs VM value (new).
            // Slider edits are time-coalesced into a single history command (FlushPendingHistoryCommand).
            CaptureLayerChange(layer, "Id", layer.Id, LayerId);
            CaptureLayerChange(layer, "Modality", layer.Modality, Modality);
            CaptureLayerChange(layer, "ZoneHint", layer.ZoneHint, ZoneHintToModel(ZoneHint));

            layer.Envelope ??= new LhfxEnvelope();
            CaptureLayerChange(layer, "Envelope.AttackMs", layer.Envelope.AttackMs, AttackMs);
            CaptureLayerChange(layer, "Envelope.DecayMs", layer.Envelope.DecayMs, DecayMs);
            CaptureLayerChange(layer, "Envelope.SustainLevel", layer.Envelope.SustainLevel, SustainLevel);
            CaptureLayerChange(layer, "Envelope.ReleaseMs", layer.Envelope.ReleaseMs, ReleaseMs);
            CaptureLayerChange(layer, "Envelope.CurveType", layer.Envelope.CurveType, CurveType);

            layer.Parameters ??= new System.Collections.Generic.Dictionary<string, object>();

            ValidateLayerFormulas(out var formulaValid);

            // Preserve valid dynamic formula strings on intensity instead of overwriting with numeric float.
            string trimmedIntFormula = IntensityFormula?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(trimmedIntFormula))
            {
                if (formulaValid.IntOk)
                    CaptureLayerChange(layer, "intensity", GetParameter(layer, "intensity"), trimmedIntFormula);
            }
            else
            {
                CaptureLayerChange(layer, "intensity", GetParameter(layer, "intensity"), Intensity);
            }

            string trimmedDecayFormula = DecayMsFormula?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(trimmedDecayFormula))
            {
                if (formulaValid.DecOk)
                    CaptureLayerChange(layer, "decay_ms", GetParameter(layer, "decay_ms"), trimmedDecayFormula);
            }
            else if (layer.Parameters.ContainsKey("decay_ms"))
            {
                CaptureLayerChange(layer, "decay_ms", GetParameter(layer, "decay_ms"), null);
            }

            string trimmedDurScaleFormula = DurationScaleFormula?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(trimmedDurScaleFormula))
            {
                if (formulaValid.DurOk)
                    CaptureLayerChange(layer, "duration_scale", GetParameter(layer, "duration_scale"), trimmedDurScaleFormula);
            }
            else if (layer.Parameters.ContainsKey("duration_scale"))
            {
                CaptureLayerChange(layer, "duration_scale", GetParameter(layer, "duration_scale"), null);
            }

            CaptureLayerChange(layer, "sharpness", GetParameter(layer, "sharpness"), Sharpness);
            CaptureLayerChange(layer, "base_freq_hz", GetParameter(layer, "base_freq_hz"), BaseFreqHz);
            if (IsEmsModality)
            {
                CaptureLayerChange(layer, "frequency_hz", GetParameter(layer, "frequency_hz"), BaseFreqHz);
            }
            CaptureLayerChange(layer, "freq_glide_hz", GetParameter(layer, "freq_glide_hz"), FreqGlideHz);
            string normalizedWave = NormalizeWaveShape(WaveShape);
            if (layer.Parameters.ContainsKey("wave_shape") || !string.Equals(normalizedWave, "sine", StringComparison.OrdinalIgnoreCase))
            {
                CaptureLayerChange(layer, "wave_shape", GetParameter(layer, "wave_shape"), normalizedWave);
            }
            CaptureLayerChange(layer, "active_braking", GetParameter(layer, "active_braking"), ActiveBraking);

            if (PenetrationDepth > 0.001f)
            {
                CaptureLayerChange(layer, "penetration_depth", GetParameter(layer, "penetration_depth"), Math.Clamp(PenetrationDepth, 0f, 1f));
                CaptureLayerChange(layer, "exit_dir_x", GetParameter(layer, "exit_dir_x"), Math.Clamp(ExitDirX, -1f, 1f));
                CaptureLayerChange(layer, "exit_dir_y", GetParameter(layer, "exit_dir_y"), Math.Clamp(ExitDirY, -1f, 1f));
                CaptureLayerChange(layer, "exit_dir_z", GetParameter(layer, "exit_dir_z"), Math.Clamp(ExitDirZ, -1f, 1f));
            }
            else if (layer.Parameters.ContainsKey("penetration_depth"))
            {
                CaptureLayerChange(layer, "penetration_depth", GetParameter(layer, "penetration_depth"), null);
                CaptureLayerChange(layer, "exit_dir_x", GetParameter(layer, "exit_dir_x"), null);
                CaptureLayerChange(layer, "exit_dir_y", GetParameter(layer, "exit_dir_y"), null);
                CaptureLayerChange(layer, "exit_dir_z", GetParameter(layer, "exit_dir_z"), null);
            }

            CaptureLayerChange(layer, "pulse_width_us", GetParameter(layer, "pulse_width_us"), PulseWidthUs);
            CaptureLayerChange(layer, "muscle_group_hint", GetParameter(layer, "muscle_group_hint"), MuscleGroup);
            CaptureLayerChange(layer, "temperature_bias", GetParameter(layer, "temperature_bias"), TemperatureBias);
            CaptureLayerChange(layer, "heating_rate_c_s", GetParameter(layer, "heating_rate_c_s"), HeatingRate);
            CaptureLayerChange(layer, "ramp_rate_c_per_s", GetParameter(layer, "ramp_rate_c_per_s"), HeatingRate);
            CaptureLayerChange(layer, "pressure_level", GetParameter(layer, "pressure_level"), PressureLevel);
            CaptureLayerChange(layer, "hold_ms", GetParameter(layer, "hold_ms"), HoldMs);
            CaptureLayerChange(layer, "hold_duration_ms", GetParameter(layer, "hold_duration_ms"), HoldMs);

            LayerModified?.Invoke(this, EventArgs.Empty);
        }

        private void CaptureLayerChange(LhfxLayer layer, string property, object? oldValue, object? newValue)
        {
            // Always sync the layer to the VM value (live state = preview).
            ApplyLayerValue(layer, property, newValue);

            if (EqualsBoxed(oldValue, newValue)) return;

            bool isOptionalField = property is "DeviceFilter" or "ZoneHint"
                or "wave_shape" or "decay_ms" or "duration_scale"
                or "penetration_depth" or "exit_dir_x" or "exit_dir_y" or "exit_dir_z";
            if (oldValue == null && !isOptionalField && property != "Id" && property != "Modality")
            {
                // Missing modality parameter key: initialize without recording history.
                return;
            }

            // New property or idle pending command -> flush the previous command.
            // Same property -> extend the coalescing window (one command per slider drag).
            QueuePendingHistory(property, oldValue);
        }

        /// <summary>
        /// Flushes the pending coalesced history command (public for tests and selection changes).
        /// </summary>
        public void FlushPendingHistoryCommand()
        {
            _coalesceTimer.Stop();
            if (_history == null || _boundLayer == null || _pendingProperty == null || !_pendingHasOldValue)
            {
                _pendingProperty = null;
                _pendingHasOldValue = false;
                return;
            }

            string property = _pendingProperty;
            object? oldValue = _pendingOldValue;
            object? newValue = ReadLayerValue(_boundLayer, property);
            _pendingProperty = null;
            _pendingOldValue = null;
            _pendingHasOldValue = false;

            if (EqualsBoxed(oldValue, newValue)) return;

            var command = new ModifyLayerValueCommand(
                $"Change {property}",
                _boundLayer,
                property,
                oldValue!,
                newValue!);
            _history.ExecuteCommand(command);

            if (property == "Id")
            {
                LayerIdChanged?.Invoke(this, _boundLayer);
            }

            // Sync VM with the value after Undo/Redo without creating new commands.
            _isApplyingUndoRedo = true;
            try
            {
                RebindFromLayer(_boundLayer);
            }
            finally
            {
                _isApplyingUndoRedo = false;
            }
        }

        private void RebindFromLayer(LhfxLayer layer)
        {
            _isApplyingLayerChange = true;
            try
            {
                LayerId = layer.Id;
                Modality = layer.Modality;
                UpdateModalityFlags();
                ZoneHint = string.IsNullOrWhiteSpace(layer.ZoneHint) ? "Auto (TCS)" : layer.ZoneHint;
                SyncDeviceOptionsFromLayer(layer);
                if (layer.Envelope != null)
                {
                    AttackMs = layer.Envelope.AttackMs;
                    DecayMs = layer.Envelope.DecayMs;
                    SustainLevel = layer.Envelope.SustainLevel;
                    ReleaseMs = layer.Envelope.ReleaseMs;
                    CurveType = layer.Envelope.CurveType ?? "exponential_decay";
                }

                IntensityFormula = string.Empty;
                DecayMsFormula = string.Empty;
                DurationScaleFormula = string.Empty;
                WaveShape = "sine";
                PenetrationDepth = 0f;
                ExitDirX = 0f;
                ExitDirY = 0f;
                ExitDirZ = -1.0f;

                if (layer.Parameters != null)
                {
                    if (IsStringFormulaParam(layer.Parameters, "intensity", out string? intExpr))
                        IntensityFormula = intExpr!;
                    else if (TryGetFloat(layer.Parameters, "intensity", out float fInt))
                        Intensity = fInt;
                    else if (TryGetFloat(layer.Parameters, "energy", out float fEnergy))
                        Intensity = fEnergy;

                    if (TryGetFloat(layer.Parameters, "base_freq_hz", out float fFreq))
                        BaseFreqHz = fFreq;
                    else if (TryGetFloat(layer.Parameters, "frequency_hz", out float fEmsFreq))
                        BaseFreqHz = fEmsFreq;

                    if (IsStringFormulaParam(layer.Parameters, "decay_ms", out string? decExpr))
                        DecayMsFormula = decExpr!;
                    if (IsStringFormulaParam(layer.Parameters, "duration_scale", out string? durExpr))
                        DurationScaleFormula = durExpr!;
                    if (TryGetString(layer.Parameters, "wave_shape", out string? sWave) && !string.IsNullOrWhiteSpace(sWave))
                        WaveShape = NormalizeWaveShape(sWave);
                    if (TryGetFloat(layer.Parameters, "penetration_depth", out float fPen))
                        PenetrationDepth = Math.Clamp(fPen, 0f, 1f);
                    if (TryGetFloat(layer.Parameters, "exit_dir_x", out float fEx))
                        ExitDirX = Math.Clamp(fEx, -1f, 1f);
                    if (TryGetFloat(layer.Parameters, "exit_dir_y", out float fEy))
                        ExitDirY = Math.Clamp(fEy, -1f, 1f);
                    if (TryGetFloat(layer.Parameters, "exit_dir_z", out float fEz))
                        ExitDirZ = Math.Clamp(fEz, -1f, 1f);
                }

                OnPropertyChanged(nameof(HasBallisticPenetration));
                ValidateLayerFormulas(out _);
                UpdateAdsrPreview();
            }
            finally
            {
                _isApplyingLayerChange = false;
            }
        }

        /// <summary>
        /// Maps the UI label ("Auto (TCS)") to the model value (null = Auto).
        /// </summary>
        private static string? ZoneHintToModel(string zoneHint)
        {
            if (string.IsNullOrWhiteSpace(zoneHint)) return null;
            string v = zoneHint.Trim();
            if (v.Equals("Auto (TCS)", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("Auto", StringComparison.OrdinalIgnoreCase)) return null;
            return v;
        }

        private static object? GetParameter(LhfxLayer layer, string key)
        {
            if (layer.Parameters != null && layer.Parameters.TryGetValue(key, out var value))
                return value;
            return null;
        }

        private static object? ReadLayerValue(LhfxLayer layer, string property)
        {
            return property switch
            {
                "Id" => layer.Id,
                "Modality" => layer.Modality,
                "ZoneHint" => layer.ZoneHint,
                "DeviceFilter" => layer.DeviceFilter != null ? new List<string>(layer.DeviceFilter) : null,
                "Envelope.AttackMs" => layer.Envelope?.AttackMs,
                "Envelope.DecayMs" => layer.Envelope?.DecayMs,
                "Envelope.SustainLevel" => layer.Envelope?.SustainLevel,
                "Envelope.ReleaseMs" => layer.Envelope?.ReleaseMs,
                "Envelope.CurveType" => layer.Envelope?.CurveType,
                _ => GetParameter(layer, property)
            };
        }

        private static void ApplyLayerValue(LhfxLayer layer, string property, object? value)
        {
            if (property is "DeviceFilter")
            {
                // null = All (no filtering); deep-copy for history safety.
                layer.DeviceFilter = value is List<string> list && list.Count > 0
                    ? new List<string>(list)
                    : null;
                return;
            }
            if (property is "ZoneHint")
            {
                layer.ZoneHint = value as string;
                return;
            }
            if (value == null)
            {
                if (property is "decay_ms" or "duration_scale" or "penetration_depth" or "exit_dir_x" or "exit_dir_y" or "exit_dir_z")
                {
                    layer.Parameters?.Remove(property);
                }
                return;
            }
            switch (property)
            {
                case "Id": layer.Id = (string)value; break;
                case "Modality": layer.Modality = (string)value; break;
                case "Envelope.AttackMs":
                    layer.Envelope ??= new LhfxEnvelope();
                    layer.Envelope.AttackMs = Convert.ToSingle(value);
                    break;
                case "Envelope.DecayMs":
                    layer.Envelope ??= new LhfxEnvelope();
                    layer.Envelope.DecayMs = Convert.ToSingle(value);
                    break;
                case "Envelope.SustainLevel":
                    layer.Envelope ??= new LhfxEnvelope();
                    layer.Envelope.SustainLevel = Convert.ToSingle(value);
                    break;
                case "Envelope.ReleaseMs":
                    layer.Envelope ??= new LhfxEnvelope();
                    layer.Envelope.ReleaseMs = Convert.ToSingle(value);
                    break;
                case "Envelope.CurveType": layer.Envelope ??= new LhfxEnvelope(); layer.Envelope.CurveType = (string)value; break;
                default:
                    layer.Parameters ??= new System.Collections.Generic.Dictionary<string, object>();
                    layer.Parameters[property] = value;
                    break;
            }
        }

        private static bool EqualsBoxed(object? a, object? b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (a is List<string> la && b is List<string> lb)
                return la.Count == lb.Count && la.SequenceEqual(lb, StringComparer.OrdinalIgnoreCase);
            if (a is float fa && b is float fb) return Math.Abs(fa - fb) < 1e-6f;
            if (a is double da && b is double db) return Math.Abs(da - db) < 1e-9;
            if (TryConvertToDouble(a, out double xa) && TryConvertToDouble(b, out double xb))
                return Math.Abs(xa - xb) < 1e-6;
            return Equals(a, b);
        }

        private static bool TryConvertToDouble(object? value, out double result)
        {
            result = 0;
            switch (value)
            {
                case float f: result = f; return true;
                case double d: result = d; return true;
                case int i: result = i; return true;
                case long l: result = l; return true;
                default: return false;
            }
        }

        public void Dispose()
        {
            _coalesceTimer.Stop();
        }
    }
}
