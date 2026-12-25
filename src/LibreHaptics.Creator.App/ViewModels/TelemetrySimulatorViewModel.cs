// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.App.Localization;

namespace LibreHaptics.Creator.App.ViewModels
{
    /// <summary>
    /// Editable key-formula pair persisted in <see cref="LhfxAsset.TelemetryBindings"/>.
    /// </summary>
    public sealed partial class TelemetryBindingEntry : ViewModelBase
    {
        private readonly Action<TelemetryBindingEntry>? _onChanged;
        private readonly Action<TelemetryBindingEntry>? _onRemove;
        private bool _suppressCallbacks;

        public TelemetryBindingEntry(
            string key,
            string expression,
            Action<TelemetryBindingEntry>? onChanged = null,
            Action<TelemetryBindingEntry>? onRemove = null)
        {
            _suppressCallbacks = true;
            _key = key;
            _expression = expression;
            _onChanged = onChanged;
            _onRemove = onRemove;
            _suppressCallbacks = false;
        }

        [ObservableProperty]
        private string _key = string.Empty;

        [ObservableProperty]
        private string _expression = string.Empty;

        [ObservableProperty]
        private bool _isValid = true;

        [ObservableProperty]
        private string _validationMessage = string.Empty;

        [ObservableProperty]
        private float _evaluatedValue;

        partial void OnKeyChanged(string value)
        {
            if (!_suppressCallbacks) _onChanged?.Invoke(this);
        }

        partial void OnExpressionChanged(string value)
        {
            if (!_suppressCallbacks) _onChanged?.Invoke(this);
        }

        [RelayCommand]
        public void Remove() => _onRemove?.Invoke(this);
    }

    public sealed partial class TelemetrySimulatorViewModel : ViewModelBase
    {
        private readonly TelemetryContext _context = new();
        private readonly FastFormulaCompiler _compiler = new();
        private readonly Dictionary<string, CompiledFormula> _compiledFormulas = new();
        private readonly Dictionary<string, CompiledFormula> _compiledBindings = new(StringComparer.OrdinalIgnoreCase);
        private readonly DispatcherTimer _sweepTimer;
        private bool _isLoadingBindings;

        private float _sweepPhase = 0.0f;

        public event EventHandler<TelemetryContext>? TelemetryChanged;
        public event EventHandler? TelemetryBindingsChanged;

        public ObservableCollection<TelemetryBindingEntry> TelemetryBindings { get; } = new();

        [ObservableProperty]
        private string _newBindingKey = "layers.primary_kinetic.intensity";

        [ObservableProperty]
        private string _newBindingExpression = "Clamp($energy * 0.9, 0.0, 1.5)";

        [ObservableProperty]
        private string _newBindingValidationMessage = string.Empty;

        [ObservableProperty]
        private bool _isNewBindingValid = true;

        [ObservableProperty]
        private float _playerHp = 20.0f;

        [ObservableProperty]
        private float _maxHp = 100.0f;

        [ObservableProperty]
        private float _lastDamage = 45.0f;

        [ObservableProperty]
        private int _damageType = 1; // 1 = Bullet

        [ObservableProperty]
        private float _speedMs = 14.2f;

        [ObservableProperty]
        private float _vehicleRpm = 6200.0f;

        [ObservableProperty]
        private float _gForceZ = 1.4f;

        // ABI v1.1 packet-driven variables (Populated via TelemetryContext.PopulateFromPacket)
        [ObservableProperty]
        private float _packetEnergy = 0.85f;

        [ObservableProperty]
        private float _packetSharpness = 0.75f;

        [ObservableProperty]
        private float _packetSpread = 0.25f;

        [ObservableProperty]
        private float _packetDecayMs = 80.0f;

        [ObservableProperty]
        private float _packetBaseFreqHz = 140.0f;

        [ObservableProperty]
        private bool _isAutoSweepRunning;

        public string PlayerHpDisplay => $"{PlayerHp:F0} / {MaxHp:F0}";

        public bool HasDynamicEnergyBinding
        {
            get
            {
                foreach (var entry in TelemetryBindings)
                {
                    if (entry.IsValid &&
                        string.Equals(entry.Key?.Trim().TrimStart('$'), "dynamic_energy", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public string DynamicEnergyBindingBadge => HasDynamicEnergyBinding
            ? L10n.Get("telemetry.binding_active")
            : L10n.Get("telemetry.binding_preview_only");

        private void NotifyDynamicEnergyBindingState()
        {
            OnPropertyChanged(nameof(HasDynamicEnergyBinding));
            OnPropertyChanged(nameof(DynamicEnergyBindingBadge));
        }

        /// <summary>Live telemetry context containing both game variables and packet-driven variables.</summary>
        public TelemetryContext CurrentContext => _context;

        public void CopyContextInto(TelemetryContext target)
        {
            ArgumentNullException.ThrowIfNull(target);
            target.CopyFrom(_context);
        }

        public ObservableCollection<string> DamageTypes { get; } = new()
        {
            "0 - Generic", "1 - Bullet", "2 - Slash", "3 - Fire", "4 - Explosion"
        };

        /// <summary>Localization source for bindings (formula validation message codes).</summary>
        public LocalizationService L10n => LocalizationService.Instance;

        // Computed formula outputs
        [ObservableProperty]
        private float _calculatedEnergy = 1.0f;

        [ObservableProperty]
        private float _calculatedSharpness = 0.8f;

        [ObservableProperty]
        private float _calculatedFreq = 180.0f;

        // Formula Editor and Response Graph f(x)
        [ObservableProperty]
        private string _customFormulaInput = "Clamp(last_damage / 50.0, 0.2, 1.5)";

        [ObservableProperty]
        private string _formulaValidationMessage = "";

        [ObservableProperty]
        private bool _isFormulaValid = true;

        [ObservableProperty]
        private string _responseCurveSvgPath = "M 0,25 L 220,25";

        public TelemetrySimulatorViewModel()
        {
            RegisterFormulas();
            FormulaValidationMessage = L10n.Get("telemetry.formula_ok");
            TelemetryBindings.CollectionChanged += (_, _) => NotifyDynamicEnergyBindingState();
            L10n.PropertyChanged += (_, _) => NotifyDynamicEnergyBindingState();
            EvaluateAll();

            _sweepTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(33.0) // ~30 FPS auto-sweep
            };
            _sweepTimer.Tick += OnSweepTimerTick;
        }

        private void RegisterFormulas()
        {
            _compiledFormulas["energy"] = _compiler.Compile("Clamp(last_damage / 50.0, 0.2, 1.5)");
            _compiledFormulas["sharpness"] = _compiler.Compile("If(damage_type == 1, 0.95, 0.6)");
            _compiledFormulas["freq"] = _compiler.Compile("180.0 - (1.0 - (player_hp / max_hp)) * 80.0");
        }

        private void OnSweepTimerTick(object? sender, EventArgs e)
        {
            _sweepPhase += 0.04f;
            if (_sweepPhase > MathF.PI * 2.0f) _sweepPhase -= MathF.PI * 2.0f;

            // Smooth parameter oscillation
            PlayerHp = 52.5f + MathF.Sin(_sweepPhase) * 42.5f;
            VehicleRpm = 5000.0f + MathF.Cos(_sweepPhase * 1.5f) * 3000.0f;
            LastDamage = MathF.Abs(MathF.Sin(_sweepPhase * 0.7f)) * 90.0f;
        }

        partial void OnPlayerHpChanged(float value)
        {
            float clamped = Math.Clamp(value, 0f, Math.Max(1f, MaxHp));
            if (MathF.Abs(clamped - value) > 0.001f)
            {
                _playerHp = clamped;
            }
            OnPropertyChanged(nameof(PlayerHpDisplay));
            EvaluateAll();
        }

        partial void OnMaxHpChanged(float value)
        {
            float safeMax = Math.Max(1f, value);
            if (MathF.Abs(safeMax - value) > 0.001f)
            {
                _maxHp = safeMax;
            }
            if (PlayerHp > safeMax)
            {
                PlayerHp = safeMax;
                return;
            }
            OnPropertyChanged(nameof(PlayerHpDisplay));
            EvaluateAll();
        }
        partial void OnLastDamageChanged(float value) => EvaluateAll();
        partial void OnDamageTypeChanged(int value) => EvaluateAll();
        partial void OnVehicleRpmChanged(float value) => EvaluateAll();
        partial void OnSpeedMsChanged(float value) => EvaluateAll();
        partial void OnGForceZChanged(float value) => EvaluateAll();
        partial void OnPacketEnergyChanged(float value) => EvaluateAll();
        partial void OnPacketSharpnessChanged(float value) => EvaluateAll();
        partial void OnPacketSpreadChanged(float value) => EvaluateAll();
        partial void OnPacketDecayMsChanged(float value) => EvaluateAll();
        partial void OnPacketBaseFreqHzChanged(float value) => EvaluateAll();
        partial void OnCustomFormulaInputChanged(string value) => ValidateAndCompileFormula(value);
        partial void OnIsAutoSweepRunningChanged(bool value)
        {
            if (value) _sweepTimer.Start();
            else _sweepTimer.Stop();
        }

        public void EvaluateAll()
        {
            var syntheticPacket = LH_EventPacket.CreateKinetic(
                new Vector3(0f, 0.2f, 1.0f),
                Math.Clamp(PacketEnergy, 0f, 2.0f),
                Math.Clamp(PacketSharpness, 0f, 1.0f),
                Math.Clamp(PacketBaseFreqHz, 10f, 400f),
                Math.Clamp(PacketDecayMs, 1f, 5000f),
                Math.Clamp(PacketSpread, 0.01f, 2.50f));
            _context.PopulateFromPacket(in syntheticPacket);

            _context.SetVariable("player_hp", PlayerHp);
            _context.SetVariable("max_hp", MaxHp);
            _context.SetVariable("last_damage", LastDamage);
            _context.SetVariable("damage_type", DamageType);
            _context.SetVariable("speed_m_s", SpeedMs);
            _context.SetVariable("vehicle_rpm", VehicleRpm);
            _context.SetVariable("g_force_z", GForceZ);

            if (_compiledFormulas.TryGetValue("energy", out var fEnergy))
                CalculatedEnergy = fEnergy.Evaluate(_context);

            if (_compiledFormulas.TryGetValue("sharpness", out var fSharp))
                CalculatedSharpness = fSharp.Evaluate(_context);

            if (_compiledFormulas.TryGetValue("freq", out var fFreq))
                CalculatedFreq = fFreq.Evaluate(_context);

            EvaluateTelemetryBindings();

            UpdateResponseCurve();
            TelemetryChanged?.Invoke(this, _context);
        }

        private void EvaluateTelemetryBindings()
        {
            if (TelemetryBindings.Count == 0) return;

            foreach (var entry in TelemetryBindings)
            {
                string key = entry.Key?.Trim().TrimStart('$') ?? string.Empty;
                if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(entry.Expression))
                {
                    entry.EvaluatedValue = 0f;
                    continue;
                }

                if (_compiledBindings.TryGetValue(key, out var compiled))
                {
                    float val = compiled.Evaluate(_context);
                    if (float.IsFinite(val))
                    {
                        entry.EvaluatedValue = val;
                        _context.SetVariable(key, val);
                    }
                    else
                    {
                        entry.EvaluatedValue = 0f;
                    }
                }
            }
        }

        private void RecompileBindingEntry(TelemetryBindingEntry entry, bool notify)
        {
            string key = entry.Key?.Trim().TrimStart('$') ?? string.Empty;
            string expr = entry.Expression?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(key))
            {
                entry.IsValid = false;
                entry.ValidationMessage = L10n.Get("telemetry.binding_key_required");
                return;
            }
            if (string.IsNullOrEmpty(expr))
            {
                entry.IsValid = false;
                entry.ValidationMessage = L10n.Get("telemetry.binding_expr_required");
                _compiledBindings.Remove(key);
                return;
            }

            try
            {
                var compiled = _compiler.Compile(expr);
                entry.IsValid = true;
                entry.ValidationMessage = L10n.Get("telemetry.formula_ok");
                RebuildCompiledBindingsMap();
                if (notify && !_isLoadingBindings)
                {
                    if (string.Equals(key, "dynamic_energy", StringComparison.OrdinalIgnoreCase))
                    {
                        CustomFormulaInput = expr;
                    }
                    EvaluateAll();
                    NotifyDynamicEnergyBindingState();
                    TelemetryBindingsChanged?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    _ = compiled;
                }
            }
            catch (Exception ex)
            {
                entry.IsValid = false;
                entry.ValidationMessage = ex.Message;
                _compiledBindings.Remove(key);
            }
        }

        private void RebuildCompiledBindingsMap()
        {
            _compiledBindings.Clear();
            foreach (var entry in TelemetryBindings)
            {
                string key = entry.Key?.Trim().TrimStart('$') ?? string.Empty;
                string expr = entry.Expression?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(expr)) continue;
                try
                {
                    _compiledBindings[key] = _compiler.Compile(expr);
                    entry.IsValid = true;
                    entry.ValidationMessage = L10n.Get("telemetry.formula_ok");
                }
                catch (Exception ex)
                {
                    entry.IsValid = false;
                    entry.ValidationMessage = ex.Message;
                }
            }
        }

        [RelayCommand]
        public void AddOrUpdateBinding()
        {
            string key = NewBindingKey?.Trim() ?? string.Empty;
            string expr = NewBindingExpression?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(key))
            {
                IsNewBindingValid = false;
                NewBindingValidationMessage = L10n.Get("telemetry.binding_key_required");
                return;
            }
            if (string.IsNullOrEmpty(expr))
            {
                IsNewBindingValid = false;
                NewBindingValidationMessage = L10n.Get("telemetry.binding_expr_required");
                return;
            }

            try
            {
                _ = _compiler.Compile(expr);
            }
            catch (Exception ex)
            {
                IsNewBindingValid = false;
                NewBindingValidationMessage = ex.Message;
                return;
            }

            IsNewBindingValid = true;
            NewBindingValidationMessage = L10n.Get("telemetry.formula_ok");

            TelemetryBindingEntry? existing = null;
            foreach (var item in TelemetryBindings)
            {
                if (string.Equals(item.Key?.Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    existing = item;
                    break;
                }
            }

            _isLoadingBindings = true;
            try
            {
                if (existing != null)
                {
                    existing.Key = key;
                    existing.Expression = expr;
                }
                else
                {
                    TelemetryBindings.Add(new TelemetryBindingEntry(
                        key,
                        expr,
                        onChanged: e => RecompileBindingEntry(e, notify: true),
                        onRemove: RemoveBinding));
                }

                RebuildCompiledBindingsMap();
            }
            finally
            {
                _isLoadingBindings = false;
            }

            if (string.Equals(key.TrimStart('$'), "dynamic_energy", StringComparison.OrdinalIgnoreCase))
            {
                CustomFormulaInput = expr;
            }

            EvaluateAll();
            NotifyDynamicEnergyBindingState();
            TelemetryBindingsChanged?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand]
        public void BindCustomFormulaAsDynamicEnergy()
        {
            string expr = CustomFormulaInput?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(expr))
            {
                IsFormulaValid = false;
                FormulaValidationMessage = L10n.Get("telemetry.binding_expr_required");
                return;
            }

            try
            {
                var compiled = _compiler.Compile(expr);
                _compiledFormulas["energy"] = compiled;
                IsFormulaValid = true;
                FormulaValidationMessage = L10n.Get("telemetry.formula_ok");
            }
            catch (Exception ex)
            {
                IsFormulaValid = false;
                FormulaValidationMessage = ex.Message;
                return;
            }

            NewBindingKey = "dynamic_energy";
            NewBindingExpression = expr;
            AddOrUpdateBinding();
        }

        [RelayCommand]
        public void RemoveBinding(TelemetryBindingEntry? entry)
        {
            if (entry == null) return;
            if (TelemetryBindings.Remove(entry))
            {
                RebuildCompiledBindingsMap();
                EvaluateAll();
                NotifyDynamicEnergyBindingState();
                if (!_isLoadingBindings)
                {
                    TelemetryBindingsChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public void LoadBindingsFromAsset(LhfxAsset? asset)
        {
            _isLoadingBindings = true;
            try
            {
                TelemetryBindings.Clear();
                _compiledBindings.Clear();
                IsNewBindingValid = true;
                NewBindingValidationMessage = string.Empty;

                if (asset?.TelemetryBindings != null)
                {
                    foreach (var kv in asset.TelemetryBindings)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                        var entry = new TelemetryBindingEntry(
                            kv.Key.Trim(),
                            kv.Value ?? string.Empty,
                            onChanged: e => RecompileBindingEntry(e, notify: true),
                            onRemove: RemoveBinding);
                        TelemetryBindings.Add(entry);
                    }
                }

                RebuildCompiledBindingsMap();
            }
            finally
            {
                _isLoadingBindings = false;
            }

            EvaluateAll();
            NotifyDynamicEnergyBindingState();
        }

        public void SyncBindingsToAsset(LhfxAsset? asset)
        {
            if (asset == null) return;
            if (TelemetryBindings.Count == 0)
            {
                asset.TelemetryBindings = null;
                return;
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in TelemetryBindings)
            {
                string key = entry.Key?.Trim() ?? string.Empty;
                string expr = entry.Expression?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(expr) || !entry.IsValid) continue;
                map[key] = expr;
            }

            asset.TelemetryBindings = map.Count > 0 ? map : null;
        }

        private void ValidateAndCompileFormula(string formulaText)
        {
            try
            {
                var compiled = _compiler.Compile(formulaText);
                _compiledFormulas["energy"] = compiled;
                IsFormulaValid = true;
                FormulaValidationMessage = L10n.Get("telemetry.formula_ok");
                EvaluateAll();
            }
            catch (Exception ex)
            {
                IsFormulaValid = false;
                FormulaValidationMessage = ex.Message;
            }
        }

        /// <summary>
        /// Generates the SVG path for the f(x) response curve in the panel graph.
        /// Samples the input variable (last_damage in 0..150) and evaluates the energy response.
        /// </summary>
        public void UpdateResponseCurve()
        {
            if (!_compiledFormulas.TryGetValue("energy", out var formula)) return;

            const int steps = 44;
            const float graphWidth = 220.0f;
            const float graphHeight = 44.0f;
            const float maxDomain = 150.0f;

            var testContext = new TelemetryContext();
            var testPacket = LH_EventPacket.CreateKinetic(
                new Vector3(0f, 0.2f, 1.0f),
                Math.Clamp(PacketEnergy, 0f, 2.0f),
                Math.Clamp(PacketSharpness, 0f, 1.0f),
                Math.Clamp(PacketBaseFreqHz, 10f, 400f),
                Math.Clamp(PacketDecayMs, 1f, 5000f),
                Math.Clamp(PacketSpread, 0.01f, 2.50f));
            testContext.PopulateFromPacket(in testPacket);
            testContext.SetVariable("player_hp", PlayerHp);
            testContext.SetVariable("max_hp", MaxHp);
            testContext.SetVariable("damage_type", DamageType);
            testContext.SetVariable("speed_m_s", SpeedMs);
            testContext.SetVariable("vehicle_rpm", VehicleRpm);
            testContext.SetVariable("g_force_z", GForceZ);

            var sb = new StringBuilder();

            for (int i = 0; i <= steps; i++)
            {
                float domainX = (i / (float)steps) * maxDomain;
                testContext.SetVariable("last_damage", domainX);

                float rangeY = formula.Evaluate(testContext);

                float screenX = (domainX / maxDomain) * graphWidth;
                // Y range [0.0 .. 2.0]
                float normalizedY = Math.Clamp(rangeY / 2.0f, 0.0f, 1.0f);
                float screenY = graphHeight - (normalizedY * (graphHeight - 4.0f) + 2.0f);

                string cmd = (i == 0) ? "M" : "L";
                sb.Append(CultureInfo.InvariantCulture, $"{cmd} {screenX:F1},{screenY:F1} ");
            }

            ResponseCurveSvgPath = sb.ToString();
        }

        [RelayCommand]
        public void ToggleAutoSweep()
        {
            IsAutoSweepRunning = !IsAutoSweepRunning;
        }

        [RelayCommand]
        public void ApplyPresetCriticalHealth()
        {
            PlayerHp = 5.0f;
            LastDamage = 60.0f;
            DamageType = 1;
            SpeedMs = 2.0f;
            VehicleRpm = 800.0f;
            GForceZ = 0.2f;
        }

        [RelayCommand]
        public void ApplyPresetFullHealth()
        {
            PlayerHp = 100.0f;
            LastDamage = 0.0f;
            DamageType = 0;
            SpeedMs = 5.0f;
            VehicleRpm = 1200.0f;
            GForceZ = 0.0f;
        }

        [RelayCommand]
        public void ApplyPresetVehicleRedline()
        {
            VehicleRpm = 8500.0f;
            SpeedMs = 65.0f;
            GForceZ = -1.8f;
        }

        [RelayCommand]
        public void ApplyPresetShotgunBlast()
        {
            LastDamage = 95.0f;
            DamageType = 1;
            GForceZ = 2.5f;
        }

        [RelayCommand]
        public void ApplyPresetRicochet()
        {
            LastDamage = 12.0f;
            DamageType = 1;
            GForceZ = 0.5f;
        }

        [RelayCommand]
        public void ApplyPresetDynamicPacketHit()
        {
            PacketEnergy = 1.2f;
            PacketSharpness = 0.90f;
            PacketSpread = 0.35f;
            PacketDecayMs = 110.0f;
            PacketBaseFreqHz = 160.0f;
            CustomFormulaInput = "Clamp($energy * 0.85 + $sharpness * 0.25, 0.1, 1.5)";
        }
    }
}
