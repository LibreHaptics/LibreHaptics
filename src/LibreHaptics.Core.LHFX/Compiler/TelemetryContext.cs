// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using LibreHaptics.Common.ABI;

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

        /// <summary>
        /// Populates live packet-driven variables from an incoming <see cref="LH_EventPacket"/>
        /// so dynamic <c>.lhfx</c> templates can scale, threshold, and steer layers per hit.
        /// </summary>
        public void PopulateFromPacket(in LH_EventPacket packet)
        {
            float energy = float.IsFinite(packet.energy) ? Math.Clamp(packet.energy, 0f, 10.0f) : 0f;
            float sharpness = float.IsFinite(packet.attack_sharpness) ? Math.Clamp(packet.attack_sharpness, 0f, 1.0f) : 0.5f;
            float baseFreq = float.IsFinite(packet.base_freq_hz) ? Math.Clamp(packet.base_freq_hz, 0f, 1000.0f) : 120.0f;
            float freqGlide = float.IsFinite(packet.freq_glide_hz) ? Math.Clamp(packet.freq_glide_hz, -1000.0f, 1000.0f) : 0f;
            float decayMs = float.IsFinite(packet.decay_ms) ? Math.Clamp(packet.decay_ms, 0f, 10_000.0f) : 60.0f;
            float spread = float.IsFinite(packet.spread_radius) ? Math.Clamp(packet.spread_radius, 0.01f, 2.50f) : 0.35f;
            float posX = float.IsFinite(packet.entry_pos_x) ? Math.Clamp(packet.entry_pos_x, -4.0f, 4.0f) : 0f;
            float posY = float.IsFinite(packet.entry_pos_y) ? Math.Clamp(packet.entry_pos_y, -4.0f, 4.0f) : 0f;
            float posZ = float.IsFinite(packet.entry_pos_z) ? Math.Clamp(packet.entry_pos_z, -4.0f, 4.0f) : 1.0f;

            _variables["energy"] = energy;
            _variables["sharpness"] = sharpness;
            _variables["attack_sharpness"] = sharpness;
            _variables["base_freq_hz"] = baseFreq;
            _variables["freq_glide_hz"] = freqGlide;
            _variables["decay_ms"] = decayMs;
            _variables["spread"] = spread;
            _variables["spread_radius"] = spread;
            _variables["pos_x"] = posX;
            _variables["pos_y"] = posY;
            _variables["pos_z"] = posZ;
            _variables["zone_hint"] = (float)packet.zone_hint;
            _variables["bus_id"] = (float)packet.bus_id;
        }
    }
}
