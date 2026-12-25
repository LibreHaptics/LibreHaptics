// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using LibreHaptics.Creator.App.Localization;

namespace LibreHaptics.Creator.App.ViewModels
{
    /// <summary>
    /// Single help entry: tooltip key, group key, and English title/description from LocalizationService.
    /// </summary>
    public sealed class HelpEntry
    {
        public HelpEntry(string tipKey, string groupKey)
        {
            TipKey = tipKey;
            GroupKey = groupKey;
        }

        public string TipKey { get; }
        public string GroupKey { get; }

        /// <summary>Short title (first line before '\n').</summary>
        public string Title => SplitText(LocalizationService.Instance.Get(TipKey)).Title;

        /// <summary>Full description (text after the first '\n', or full text if single-line).</summary>
        public string Description => SplitText(LocalizationService.Instance.Get(TipKey)).Description;

        public string GroupName => LocalizationService.Instance.Get(GroupKey);

        private static (string Title, string Description) SplitText(string text)
        {
            if (string.IsNullOrEmpty(text)) return (string.Empty, string.Empty);
            int nl = text.IndexOf('\n');
            if (nl < 0) return (text.Trim(), text.Trim());
            return (text[..nl].Trim(), text[(nl + 1)..].Trim());
        }
    }

    /// <summary>
    /// Help window (F1) ViewModel: grouped entries and search filter backed by tooltip keys.
    /// </summary>
    public sealed partial class HelpViewModel : ViewModelBase
    {        private static readonly (string TipKey, string GroupKey)[] AllEntries =
        {
            // Viewport
            ("tip.viewport_overlay", "help.group_viewport"), ("tip.viewport_zone", "help.group_viewport"),
            ("tip.viewport_add_node", "help.group_viewport"), ("tip.viewport_demo_cut", "help.group_viewport"),
            ("tip.viewport_clear", "help.group_viewport"), ("tip.viewport_show_path", "help.group_viewport"),
            ("tip.viewport_cam_front", "help.group_viewport"), ("tip.viewport_cam_back", "help.group_viewport"),
            ("tip.viewport_cam_right", "help.group_viewport"), ("tip.viewport_cam_top", "help.group_viewport"),
            ("tip.viewport_cam_reset", "help.group_viewport"), ("tip.viewport_cam_ortho", "help.group_viewport"),
            ("tip.viewport_hit_reset", "help.group_viewport"),
            ("tip.viewport_ballistic", "help.group_viewport"), ("tip.viewport_gizmo", "help.group_viewport"),
            ("tip.viewport_actuator", "help.group_viewport"), ("tip.viewport_pathmode", "help.group_viewport"),
            ("tip.viewport_axis_x", "help.group_viewport"), ("tip.viewport_axis_y", "help.group_viewport"),
            ("tip.viewport_axis_z", "help.group_viewport"), ("tip.viewport_spread", "help.group_viewport"),
            // Timeline
            ("tip.timeline_play", "help.group_timeline"), ("tip.timeline_stop", "help.group_timeline"),
            ("tip.timeline_loop", "help.group_timeline"), ("tip.timeline_clock", "help.group_timeline"),
            ("tip.timeline_loop_start", "help.group_timeline"), ("tip.timeline_loop_end", "help.group_timeline"),
            ("tip.timeline_jump_start", "help.group_timeline"), ("tip.timeline_jump_end", "help.group_timeline"),
            ("tip.timeline_duration", "help.group_timeline"),
            ("tip.timeline_tempo", "help.group_timeline"), ("tip.timeline_snap", "help.group_timeline"),
            ("tip.timeline_live", "help.group_timeline"), ("tip.timeline_zoom_out", "help.group_timeline"),
            ("tip.timeline_zoom_in", "help.group_timeline"), ("tip.timeline_zoom_fit", "help.group_timeline"),
            ("tip.timeline_add_vibro", "help.group_timeline"), ("tip.timeline_add_ems", "help.group_timeline"),
            ("tip.timeline_add_thermal", "help.group_timeline"), ("tip.timeline_add_pressure", "help.group_timeline"),
            ("tip.timeline_auto", "help.group_timeline"), ("tip.timeline_remove_audio", "help.group_timeline"),
            ("tip.timeline_delete_layer", "help.group_timeline"), ("tip.timeline_mute", "help.group_timeline"),
            ("tip.timeline_solo", "help.group_timeline"),
            // Inspector
            ("tip.inspector_effect_id", "help.group_inspector"), ("tip.inspector_effect_hash", "help.group_inspector"),
            ("tip.inspector_inherit_position", "help.group_inspector"),
            ("tip.inspector_layer_id", "help.group_inspector"), ("tip.inspector_modality", "help.group_inspector"),
            ("tip.inspector_target_bus", "help.group_inspector"), ("tip.inspector_priority", "help.group_inspector"),
            ("tip.inspector_attack", "help.group_inspector"), ("tip.inspector_decay", "help.group_inspector"),
            ("tip.inspector_sustain", "help.group_inspector"), ("tip.inspector_release", "help.group_inspector"),
            ("tip.inspector_curve", "help.group_inspector"), ("tip.inspector_base_freq", "help.group_inspector"),
            ("tip.inspector_sharpness", "help.group_inspector"), ("tip.inspector_intensity", "help.group_inspector"),
            ("tip.inspector_glide", "help.group_inspector"), ("tip.inspector_wave_shape", "help.group_inspector"),
            ("tip.inspector_braking", "help.group_inspector"),
            ("tip.inspector_penetration_depth", "help.group_inspector"), ("tip.inspector_ballistics_apply", "help.group_inspector"),
            ("tip.inspector_ballistics_test", "help.group_inspector"),
            ("tip.inspector_ballistics_clear", "help.group_inspector"),
            ("tip.inspector_formula_intensity", "help.group_inspector"), ("tip.inspector_formula_decay", "help.group_inspector"),
            ("tip.inspector_formula_duration_scale", "help.group_inspector"),
            ("tip.inspector_pulse", "help.group_inspector"), ("tip.inspector_ems_charge", "help.group_inspector"),
            ("tip.inspector_muscle", "help.group_inspector"),
            ("tip.inspector_temp_bias", "help.group_inspector"), ("tip.inspector_heating", "help.group_inspector"),
            ("tip.inspector_pressure", "help.group_inspector"), ("tip.inspector_hold", "help.group_inspector"),
            ("tip.inspector_zone_hint", "help.group_inspector"), ("tip.inspector_device_filter", "help.group_inspector"),
            // Haptic accessories (peripheral overlays)
            ("tip.overlay.tactal", "help.group_accessories"), ("tip.overlay.tactosy_arms", "help.group_accessories"),
            ("tip.overlay.tactosy_left", "help.group_accessories"), ("tip.overlay.tactosy_right", "help.group_accessories"),
            ("tip.overlay.tactosy2_left", "help.group_accessories"), ("tip.overlay.tactosy2_right", "help.group_accessories"),
            ("tip.overlay.tactosy_hands", "help.group_accessories"), ("tip.overlay.tactosy_feet", "help.group_accessories"),
            ("tip.overlay.forcetube", "help.group_accessories"), ("tip.overlay.truegear", "help.group_accessories"),
            ("tip.viewport_overlay_desc", "help.group_accessories"),
            ("tip.viewport_secondary_overlay", "help.group_viewport"), ("tip.viewport_zone_fallback", "help.group_viewport"),
            ("tip.viewport_hybrid_modality", "help.group_viewport"), ("tip.viewport_vibro_ducking", "help.group_viewport"),
            ("tip.viewport_routing_summary", "help.group_viewport"),
            // Simple Mode (2D Grid)
            ("tip.viewport_mode_3d", "help.group_viewport"), ("tip.viewport_mode_simple", "help.group_viewport"),
            ("tip.simple_select_front", "help.group_viewport"), ("tip.simple_select_back", "help.group_viewport"),
            ("tip.simple_select_head", "help.group_viewport"), ("tip.simple_select_arms", "help.group_viewport"),
            ("tip.simple_select_legs", "help.group_viewport"), ("tip.simple_clear", "help.group_viewport"),
            ("tip.simple_target_track", "help.group_viewport"), ("tip.simple_apply_all", "help.group_viewport"),
            ("tip.simple_add_to_timeline", "help.group_viewport"),
            ("tip.simple_add_new_track", "help.group_viewport"), ("tip.simple_update_clip", "help.group_viewport"),
            ("tip.simple_step_chip", "help.group_viewport"), ("tip.simple_step_duration", "help.group_viewport"),
            ("tip.simple_delete_step", "help.group_viewport"), ("tip.simple_next_duration", "help.group_viewport"),
            ("tip.simple_transition_mode", "help.group_viewport"), ("tip.simple_transition_ms", "help.group_viewport"),
            ("tip.simple_intensity", "help.group_viewport"), ("tip.simple_motor_intensity", "help.group_viewport"),
            ("tip.simple_motor_tile", "help.group_viewport"),
            // Telemetry
            ("tip.telemetry_title", "help.group_telemetry"), ("tip.telemetry_autosweep", "help.group_telemetry"),
            ("tip.telemetry_preset_full", "help.group_telemetry"), ("tip.telemetry_preset_critical", "help.group_telemetry"),
            ("tip.telemetry_preset_redline", "help.group_telemetry"), ("tip.telemetry_preset_shotgun", "help.group_telemetry"),
            ("tip.telemetry_preset_ricochet", "help.group_telemetry"), ("tip.telemetry_preset_packet", "help.group_telemetry"),
            ("tip.telemetry_pkt_energy", "help.group_telemetry"), ("tip.telemetry_pkt_sharpness", "help.group_telemetry"),
            ("tip.telemetry_pkt_spread", "help.group_telemetry"), ("tip.telemetry_pkt_decay", "help.group_telemetry"),
            ("tip.telemetry_pkt_freq", "help.group_telemetry"),
            ("tip.telemetry_player_hp", "help.group_telemetry"),
            ("tip.telemetry_max_hp", "help.group_telemetry"), ("tip.telemetry_last_damage", "help.group_telemetry"),
            ("tip.telemetry_damage_type", "help.group_telemetry"), ("tip.telemetry_speed", "help.group_telemetry"),
            ("tip.telemetry_rpm", "help.group_telemetry"), ("tip.telemetry_gforce", "help.group_telemetry"),
            ("tip.telemetry_formula", "help.group_telemetry"), ("tip.telemetry_bind_energy", "help.group_telemetry"),
            ("tip.telemetry_validation", "help.group_telemetry"),
            ("tip.telemetry_graph", "help.group_telemetry"), ("tip.telemetry_energy", "help.group_telemetry"),
            ("tip.telemetry_sharpness", "help.group_telemetry"), ("tip.telemetry_freq", "help.group_telemetry"),
            ("tip.telemetry_bindings_key", "help.group_telemetry"), ("tip.telemetry_bindings_expr", "help.group_telemetry"),
            ("tip.telemetry_bindings_add", "help.group_telemetry"), ("tip.telemetry_bindings_remove", "help.group_telemetry"),
            // Export and menu
            ("tip.menu.file_new", "help.group_export"), ("tip.menu.file_open", "help.group_export"),
            ("tip.menu.file_save", "help.group_export"), ("tip.menu.file_save_as", "help.group_export"),
            ("tip.menu.import_tact", "help.group_export"),
            ("tip.menu.import_owo", "help.group_export"), ("tip.menu.import_truegear", "help.group_export"),
            ("tip.menu.import_audio", "help.group_export"),
            ("tip.menu.export_lhfx", "help.group_export"), ("tip.menu.package_pack", "help.group_export"),
            ("tip.menu.edit_undo", "help.group_export"), ("tip.menu.edit_redo", "help.group_export"),
            ("tip.menu.audio_generate", "help.group_export"), ("tip.menu.audio_remove", "help.group_export"),
            ("tip.menu.overlay_x40", "help.group_export"), ("tip.menu.overlay_x16", "help.group_export"),
            ("tip.menu.overlay_owo", "help.group_export"), ("tip.menu.preview_play", "help.group_export"),
            ("tip.menu.preview_stop", "help.group_export"), ("tip.preview_transport_mode", "help.group_export"),
            ("tip.menu.preview_ballistic_shot", "help.group_export"), ("tip.menu.preview_set_game", "help.group_export"),
            ("tip.menu.preview_stop_hash", "help.group_export"), ("tip.menu.preview_udp_localhost", "help.group_export"),
            ("tip.preview_udp_endpoint", "help.group_export"), ("tip.preview_reconnect", "help.group_export"),
            ("tip.preview_active_game", "help.group_export"), ("tip.preview_live_edit", "help.group_export"),
            ("tip.statusbar_telemetry", "help.group_export"), ("tip.statusbar_engine_info", "help.group_export"),
            ("tip.tab_inspector", "help.group_inspector"), ("tip.tab_telemetry", "help.group_telemetry"),
            ("tip.killswitch_stop", "help.group_export"),
            ("tip.killswitch_reset", "help.group_export"),
            ("tip.help_open", "help.group_export"), ("tip.menu.copy_mcp_config", "help.group_export"),
            ("tip.help.model_credits", "help.group_about"),
        };

        private string _searchText = string.Empty;

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (SetProperty(ref _searchText, value))
                {
                    OnPropertyChanged(nameof(FilteredEntries));
                }
            }
        }

        public IReadOnlyList<HelpEntry> FilteredEntries
        {
            get
            {
                var all = AllEntries.Select(e => new HelpEntry(e.TipKey, e.GroupKey)).ToList();
                if (string.IsNullOrWhiteSpace(_searchText)) return all;
                string q = _searchText.Trim();
                return all.Where(e =>
                        e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        e.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        e.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        /// <summary>Number of registered help entries (used by completeness tests).</summary>
        public static int TotalEntryCount => AllEntries.Length;

        public LocalizationService L10n => LocalizationService.Instance;
    }
}
