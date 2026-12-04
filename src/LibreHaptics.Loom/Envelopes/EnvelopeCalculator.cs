using System;

namespace LibreHaptics.Loom.Envelopes
{
    public enum EnvelopeCurveType : byte
    {
        Linear = 0,
        ExponentialDecay = 1,
        SmoothStep = 2,
        Logarithmic = 3
    }

    /// <summary>
    /// Generator obwiedni czasowych ADSR dla warstw syntezy haptycznej.
    /// </summary>
    public static class EnvelopeCalculator
    {
        /// <summary>
        /// Wylicza współczynnik wzmocnienia krzywej (0.0 .. 1.0) w czasie t w segmencie o długości duration.
        /// </summary>
        public static float CalculateSegmentCurve(float t, float duration, EnvelopeCurveType curve)
        {
            if (duration <= 1e-5f) return 1.0f;
            float u = Math.Clamp(t / duration, 0.0f, 1.0f);

            return curve switch
            {
                EnvelopeCurveType.Linear => u,
                EnvelopeCurveType.ExponentialDecay => MathF.Exp(-4.0f * (1.0f - u)),
                EnvelopeCurveType.SmoothStep => u * u * (3.0f - 2.0f * u),
                EnvelopeCurveType.Logarithmic => MathF.Log(1.0f + 9.0f * u) / MathF.Log(10.0f),
                _ => u
            };
        }

        /// <summary>
        /// Oblicza całkowitą amplitudę obwiedni ADSR w punkcie czasowym timeMs.
        /// Fazy Decay/Release używają krzywej bezpośrednio (progress 0→1):
        /// Decay: 1 - (1-sustain)*progress, Release: sustain*(1-progress).
        /// Attack używa krzywej wzniesienia (ExponentialDecay daje wzniesienie wykładnicze).
        /// </summary>
        public static float CalculateAdsrGain(
            float timeMs,
            float attackMs,
            float decayMs,
            float sustainLevel,
            float releaseMs,
            EnvelopeCurveType curve = EnvelopeCurveType.ExponentialDecay)
        {
            if (timeMs < 0.0f) return 0.0f;
            sustainLevel = Math.Clamp(sustainLevel, 0.0f, 1.0f);

            // 1. Faza Attack: 0.0 -> 1.0
            if (timeMs <= attackMs)
            {
                if (attackMs <= 1e-4f) return 1.0f;
                float uAttack = Math.Clamp(timeMs / attackMs, 0.0f, 1.0f);
                // Attack: dla ExponentialDecay odwracamy, aby wzrost był wykładniczy od 0->1
                // (CalculateSegmentCurve dla ExponentialDecay zwraca 0.018..1 — tzn. już wzrost)
                // Dla pozostałych krzywych segment jest identyczny.
                return CalculateSegmentCurve(timeMs, attackMs, curve);
            }

            // 2. Faza Decay: 1.0 -> sustainLevel
            float tDecay = timeMs - attackMs;
            if (tDecay <= decayMs)
            {
                if (decayMs <= 1e-4f) return sustainLevel;
                float progress = CalculateSegmentCurve(tDecay, decayMs, curve);
                return 1.0f - (1.0f - sustainLevel) * progress;
            }

            // 3. Faza Release: sustainLevel -> 0.0
            float tRelease = tDecay - decayMs;
            if (tRelease <= releaseMs)
            {
                if (releaseMs <= 1e-4f) return 0.0f;
                float progress = CalculateSegmentCurve(tRelease, releaseMs, curve);
                return sustainLevel * (1.0f - progress);
            }

            return 0.0f;
        }

        /// <summary>
        /// Parsuje nazwę krzywej tekstowej do typu enum.
        /// </summary>
        public static EnvelopeCurveType ParseCurveType(string? curve) => (curve?.ToLowerInvariant()) switch
        {
            "linear" => EnvelopeCurveType.Linear,
            "smoothstep" => EnvelopeCurveType.SmoothStep,
            "logarithmic" => EnvelopeCurveType.Logarithmic,
            _ => EnvelopeCurveType.ExponentialDecay
        };
    }
}
