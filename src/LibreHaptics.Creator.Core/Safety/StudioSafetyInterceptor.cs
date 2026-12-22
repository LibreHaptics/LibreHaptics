// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;

namespace LibreHaptics.Creator.Core.Safety
{
    /// <summary>
    /// Active safety filter helping protect designers from excessive EMS pulse charge
    /// and actuator overheating during looped testing.
    /// Software safety filter inspired by IEC 60601-2-10 charge thresholds (Q &lt;= 25 uC reference limit).
    /// Software limits do not certify or replace hardware electrical safety or device calibration.
    /// </summary>
    public sealed class StudioSafetyInterceptor
    {
        public const float MaxChargeMicroCoulombs = 25.0f;
        public const float MaxContinuousTestDurationMs = 3000.0f;

        private float _continuousActiveTimeMs = 0.0f;
        private bool _isEmergencyStopped = false;

        public event EventHandler<string>? SafetyWarningRaised;

        /// <summary>
        /// Formats a safety message via delegate. Defaults to English (Core does not depend on App);
        /// App overrides it with LocalizationService at startup (see MainWindowViewModel).
        /// Codes: "killswitch" | "trim" (args: charge) | "watchdog".
        /// </summary>
        public Func<string, object?[], string> MessageFormatter { get; set; } = DefaultFormat;

        private static string DefaultFormat(string code, object?[] args)
        {
            return code switch
            {
                "killswitch" => "[KILL-SWITCH] Emergency shutoff of haptic hardware output!",
                "trim" => $"[Safety Trim] Clamped EMS charge from {args[0]} uC to {MaxChargeMicroCoulombs} uC software limit.",
                "watchdog" => "[Watchdog] Exceeded 3000 ms continuous excitation limit - automatically dampening loop.",
                _ => code
            };
        }

        public bool IsEmergencyStopped => _isEmergencyStopped;

        public void TriggerKillSwitch()
        {
            _isEmergencyStopped = true;
            _continuousActiveTimeMs = 0.0f;
            SafetyWarningRaised?.Invoke(this, MessageFormatter("killswitch", Array.Empty<object?>()));
        }

        public void ResetEmergencyStop()
        {
            _isEmergencyStopped = false;
            _continuousActiveTimeMs = 0.0f;
        }

        /// <summary>
        /// Resets the continuous motor excitation counter (e.g. when resuming playback or loading a new effect).
        /// </summary>
        public void ResetWatchdog()
        {
            _continuousActiveTimeMs = 0.0f;
        }

        /// <summary>
        /// Validates EMS pulse parameters and trims charge to the software reference cap (Q &lt;= 25 uC).
        /// </summary>
        public (float safeIntensity, int safePulseWidthUs, bool wasTrimmed) ValidateEmsPulse(float intensity, int pulseWidthUs, float maxCurrentMa = 100.0f)
        {
            if (_isEmergencyStopped) return (0.0f, 0, true);
            if (pulseWidthUs <= 0 || maxCurrentMa <= 0f || intensity <= 0f) return (0.0f, Math.Max(0, pulseWidthUs), intensity > 0f);
            intensity = Math.Clamp(intensity, 0.0f, 1.0f);

            float currentMa = intensity * maxCurrentMa;
            // Q = I (mA) * t (us) * 1e-3
            float chargeMicroCoulombs = currentMa * pulseWidthUs * 0.001f;

            if (chargeMicroCoulombs > MaxChargeMicroCoulombs)
            {
                // Compute maximum safe intensity within the software charge cap
                float maxSafeCurrentMa = MaxChargeMicroCoulombs / (pulseWidthUs * 0.001f);
                float clampedIntensity = Math.Clamp(maxSafeCurrentMa / maxCurrentMa, 0.0f, 1.0f);

                SafetyWarningRaised?.Invoke(this, MessageFormatter("trim", new object?[] { chargeMicroCoulombs }));
                return (clampedIntensity, pulseWidthUs, true);
            }

            return (intensity, pulseWidthUs, false);
        }

        /// <summary>
        /// Monitors continuous motor excitation time during loops. If vibration persists past 3000 ms,
        /// the watchdog automatically dampens the signal to help prevent actuator overheating.
        /// </summary>
        public (float energy, bool timeoutReached) UpdateWatchdog(float requestedEnergy, float deltaMs)
        {
            if (_isEmergencyStopped) return (0.0f, true);
            if (deltaMs < 0f) deltaMs = 0f;

            if (requestedEnergy > 0.05f)
            {
                _continuousActiveTimeMs += deltaMs;
                if (_continuousActiveTimeMs >= MaxContinuousTestDurationMs)
                {
                    _continuousActiveTimeMs = Math.Max(_continuousActiveTimeMs - deltaMs, 0.0f);
                    SafetyWarningRaised?.Invoke(this, MessageFormatter("watchdog", Array.Empty<object?>()));
                    return (0.0f, true);
                }
            }
            else
            {
                _continuousActiveTimeMs = Math.Max(0.0f, _continuousActiveTimeMs - deltaMs * 2.0f);
            }

            return (requestedEnergy, false);
        }
    }
}
