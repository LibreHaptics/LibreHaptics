using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Stan pojedynczej szyny logicznej miksera Loom Lite.
/// </summary>
public struct LoomLiteBusState
{
    public float Gain;
    public float DuckAttenuation;
    public double DuckHoldRemainingMs;
    public double DuckReleaseRemainingMs;
}

/// <summary>
/// 5-szynowy mikser logiczny Loom Lite z dynamicznym Sidechain Duckingiem (-24 dB, 80 ms hold + 150 ms release)
/// oraz nieliniowym limiterem nasycenia tanh.
/// </summary>
public sealed class LoomMixer
{
    public const int BusCount = 5;
    public const float DuckTriggerThreshold = 0.30f;
    public const float DuckFloorGain = 0.06309573f; // 10^(-24 / 20) = -24 dB
    public const double DuckHoldMs = 80.0;
    public const double DuckReleaseMs = 150.0;
    public const float CullThreshold = 0.005f;

    private readonly object _lock = new();
    private readonly LoomLiteBusState[] _buses = new LoomLiteBusState[BusCount];

    public LoomMixer()
    {
        for (int i = 0; i < BusCount; i++)
        {
            _buses[i] = new LoomLiteBusState
            {
                Gain = 1.0f,
                DuckAttenuation = 1.0f,
                DuckHoldRemainingMs = 0.0,
                DuckReleaseRemainingMs = 0.0
            };
        }
    }

    private static int ResolveBusIndex(LH_BusID bus)
    {
        int idx = (int)bus;
        return (idx >= 0 && idx < BusCount) ? idx : (int)LH_BusID.Environment;
    }

    public void SetBusGain(LH_BusID bus, float gain)
    {
        int idx = (int)bus;
        if (idx >= 0 && idx < BusCount)
        {
            float clamped = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 2.0f) : 1.0f;
            lock (_lock)
            {
                _buses[idx].Gain = clamped;
            }
        }
    }

    public float GetBusGain(LH_BusID bus)
    {
        int idx = ResolveBusIndex(bus);
        lock (_lock)
        {
            return _buses[idx].Gain;
        }
    }

    public float GetEffectiveBusMultiplier(LH_BusID bus)
    {
        int idx = ResolveBusIndex(bus);
        lock (_lock)
        {
            return _buses[idx].Gain * _buses[idx].DuckAttenuation;
        }
    }

    /// <summary>
    /// Wyzwala sidechain ducking przy uderzeniu na szynie CriticalImpact (0):
    /// tłumi szyny Environment (2) i PlayerVitals (3) o -24 dB (80 ms hold + 150 ms release).
    /// </summary>
    public void NotifyPacket(LH_BusID bus, float intensity)
    {
        if (bus == LH_BusID.CriticalImpact && float.IsFinite(intensity) && intensity > DuckTriggerThreshold)
        {
            lock (_lock)
            {
                TriggerDuckLocked(LH_BusID.Environment);
                TriggerDuckLocked(LH_BusID.PlayerVitals);
            }
        }
    }

    private void TriggerDuckLocked(LH_BusID targetBus)
    {
        int idx = (int)targetBus;
        _buses[idx].DuckAttenuation = DuckFloorGain;
        _buses[idx].DuckHoldRemainingMs = DuckHoldMs;
        _buses[idx].DuckReleaseRemainingMs = DuckReleaseMs;
    }

    /// <summary>
    /// Aktualizuje obwiednie Hold/Release sidechain duckingu o zadany krok czasowy w ms.
    /// </summary>
    public void UpdateDucking(double elapsedMs)
    {
        if (!double.IsFinite(elapsedMs) || elapsedMs <= 0.0) return;

        lock (_lock)
        {
            for (int i = 0; i < BusCount; i++)
            {
                ref var bus = ref _buses[i];
                if (bus.DuckHoldRemainingMs > 0.0)
                {
                    double consumed = Math.Min(elapsedMs, bus.DuckHoldRemainingMs);
                    bus.DuckHoldRemainingMs -= consumed;
                    double leftover = elapsedMs - consumed;
                    bus.DuckAttenuation = DuckFloorGain;

                    if (leftover > 0.0 && bus.DuckReleaseRemainingMs > 0.0)
                    {
                        AdvanceRelease(ref bus, leftover);
                    }
                }
                else if (bus.DuckReleaseRemainingMs > 0.0)
                {
                    AdvanceRelease(ref bus, elapsedMs);
                }
                else
                {
                    bus.DuckAttenuation = 1.0f;
                }
            }
        }
    }

    private static void AdvanceRelease(ref LoomLiteBusState bus, double dtMs)
    {
        bus.DuckReleaseRemainingMs = Math.Max(0.0, bus.DuckReleaseRemainingMs - dtMs);
        float progress = 1.0f - (float)(bus.DuckReleaseRemainingMs / DuckReleaseMs);
        bus.DuckAttenuation = DuckFloorGain + (1.0f - DuckFloorGain) * Math.Clamp(progress, 0f, 1f);
    }

    /// <summary>
    /// Zwraca ważoną energię zdarzenia po uwzględnieniu szyny i duckingu.
    /// </summary>
    public float ComputeEffectiveEnergy(LH_BusID bus, float rawEnergy, LH_Flags flags)
    {
        if (!float.IsFinite(rawEnergy) || rawEnergy <= 0f) return 0f;

        if ((flags & LH_Flags.BypassLimiter) != 0)
            return Math.Max(0f, rawEnergy * GetBusGain(bus));

        return Math.Max(0f, rawEnergy * GetEffectiveBusMultiplier(bus));
    }

    /// <summary>
    /// Sprawdza czy wyciszona fala powinna zostać odrzucona PRZED kosztownym H-VBAP.
    /// </summary>
    public bool ShouldCullBeforeHvbap(LH_BusID bus, float rawEnergy, LH_Flags flags)
    {
        if (!float.IsFinite(rawEnergy) || rawEnergy <= 0.0001f)
            return true;

        if ((flags & LH_Flags.BypassLimiter) != 0)
            return false;

        return ComputeEffectiveEnergy(bus, rawEnergy, flags) < CullThreshold;
    }

    /// <summary>
    /// Nieliniowy limiter nasycenia tanh (soft-clipping do przedziału [0..1]).
    /// </summary>
    public static float SoftClip(float value)
    {
        if (!float.IsFinite(value) || value <= 0f) return 0f;
        return MathF.Tanh(value);
    }

    /// <summary>
    /// Nakłada soft-clipping tanh na cały bufor wyjściowy aktuatorów.
    /// </summary>
    public static void ApplySoftClip(Span<float> actuatorBuffer)
    {
        for (int i = 0; i < actuatorBuffer.Length; i++)
        {
            actuatorBuffer[i] = SoftClip(actuatorBuffer[i]);
        }
    }

    public void ResetDucking()
    {
        for (int i = 0; i < BusCount; i++)
        {
            _buses[i].DuckAttenuation = 1.0f;
            _buses[i].DuckHoldRemainingMs = 0.0;
            _buses[i].DuckReleaseRemainingMs = 0.0;
        }
    }
}
