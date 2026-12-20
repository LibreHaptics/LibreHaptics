// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;

namespace LibreHaptics.Core.LHFX.Compiler
{
    /// <summary>
    /// Kontekst środowiska wykonawczego zmiennych telemetrii ze Smart Moda gry lub symulatora w LibreHaptics Creator.
    /// Zapewnia ultra-szybki odczyt bez alokacji pamięci w pętli 1000 Hz.
    /// </summary>
    public sealed class TelemetryContext
    {
        private readonly Dictionary<string, float> _variables = new(StringComparer.OrdinalIgnoreCase);

        public TelemetryContext()
        {
            // Domyślne wartości zmiennych systemowych
            _variables["player_hp"] = 100.0f;
            _variables["max_hp"] = 100.0f;
            _variables["last_damage"] = 0.0f;
            _variables["damage_type"] = 0.0f;
            _variables["speed_m_s"] = 0.0f;
            _variables["vehicle_rpm"] = 0.0f;
            _variables["g_force_x"] = 0.0f;
            _variables["g_force_y"] = 0.0f;
            _variables["g_force_z"] = 0.0f;
            _variables["weapon_caliber_mm"] = 9.0f;
            _variables["ammo_in_mag"] = 30.0f;
            _variables["stamina_ratio"] = 1.0f;
            _variables["is_underwater"] = 0.0f;
        }

        public void SetVariable(string name, float value)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            string cleanName = name.StartsWith('$') ? name[1..] : name;
            _variables[cleanName] = value;
        }

        public float GetVariable(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return 0.0f;
            string cleanName = name.StartsWith('$') ? name[1..] : name;
            return _variables.TryGetValue(cleanName, out float val) ? val : 0.0f;
        }

        public bool HasVariable(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string cleanName = name.StartsWith('$') ? name[1..] : name;
            return _variables.ContainsKey(cleanName);
        }

        public IReadOnlyDictionary<string, float> GetAllSnapshot() => new Dictionary<string, float>(_variables, StringComparer.OrdinalIgnoreCase);

        public void CopyFrom(TelemetryContext source)
        {
            foreach (var kvp in source._variables)
            {
                _variables[kvp.Key] = kvp.Value;
            }
        }
    }
}
