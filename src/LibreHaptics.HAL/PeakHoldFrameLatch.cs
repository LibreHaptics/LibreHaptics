using System.Diagnostics;

namespace LibreHaptics.HAL;

/// <summary>
/// Bezalokacyjny zatrzask szczytowy (Peak-Hold Latch) z throttlingiem okna transmisji
/// oraz deduplikacją klatek zerowych dla mostków BLE / UDP / WebSocket.
/// Zapobiega gubieniu krótkich transjentów pomiędzy kolejnymi oknami wysyłki.
/// </summary>
public sealed class PeakHoldFrameLatch
{
    private readonly float[] _latchedGains;
    private readonly long _tickFrequency;
    private readonly long _minIntervalTicks;
    private readonly object _lock = new();

    private EmsFrameParameters? _latchedEms;
    private bool _hasPendingData;
    private bool _lastDispatchedNonZero;
    private long _lastDispatchTicks;
    private bool _hasDispatchedOnce;

    /// <summary>Liczba obsługiwanych kanałów w zatrzasku.</summary>
    public int ChannelCount => _latchedGains.Length;

    /// <summary>Minimalny odstęp czasu pomiędzy wysyłanymi klatkami (w ms).</summary>
    public double MinIntervalMs { get; }

    /// <summary>Wskazuje, czy w zatrzasku oczekuje co najmniej jedna niezmaterializowana klatka.</summary>
    public bool HasPendingData
    {
        get
        {
            lock (_lock) return _hasPendingData;
        }
    }

    /// <summary>
    /// Tworzy zatrzask szczytowy dla zadanej liczby kanałów i minimalnego interwału transmisji.
    /// </summary>
    public PeakHoldFrameLatch(int channelCount, double minIntervalMs, long? tickFrequency = null)
    {
        if (channelCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(channelCount));

        _latchedGains = new float[channelCount];
        MinIntervalMs = Math.Max(0.0, minIntervalMs);
        _tickFrequency = tickFrequency is > 0 ? tickFrequency.Value : Stopwatch.Frequency;
        _minIntervalTicks = (long)Math.Round(MinIntervalMs * _tickFrequency / 1000.0);
    }

    /// <summary>
    /// Rejestruje nową klatkę DSP, zachowując maksimum amplitudy per kanał (Peak-Hold)
    /// oraz najsilniejsze aktywne parametry EMS do momentu otwarcia kolejnego okna wysyłki.
    /// </summary>
    public void Latch(ReadOnlySpan<float> gains, EmsFrameParameters? ems = null)
    {
        lock (_lock)
        {
            int count = Math.Min(_latchedGains.Length, gains.Length);
            for (int i = 0; i < count; i++)
            {
                float v = float.IsFinite(gains[i]) ? Math.Clamp(gains[i], 0f, 1f) : 0f;
                if (v > _latchedGains[i])
                    _latchedGains[i] = v;
            }

            if (ems is { Enabled: true } incomingEms)
            {
                if (_latchedEms is not { Enabled: true } currentEms ||
                    incomingEms.MaxCurrentMa >= currentEms.MaxCurrentMa)
                {
                    _latchedEms = incomingEms;
                }
            }
            else if (_latchedEms == null && ems.HasValue)
            {
                _latchedEms = ems;
            }

            _hasPendingData = true;
        }
    }

    /// <summary>
    /// Próbuje pobrać skumulowaną ramkę szczytową, jeśli okno throttlingu jest otwarte.
    /// Zapewnia wysłanie pojedynczej ramki zerującej po wygaśnięciu aktywności (zero-settle)
    /// oraz pomija powtarzające się puste ramki w stanie spoczynku.
    /// </summary>
    public bool TryConsumeReadyFrame(
        long nowTicks,
        Span<float> destinationGains,
        out EmsFrameParameters? ems,
        out bool isAllZero)
    {
        lock (_lock)
        {
            if (!_hasPendingData)
            {
                ems = null;
                isAllZero = true;
                return false;
            }

            if (_hasDispatchedOnce && _minIntervalTicks > 0 && (nowTicks - _lastDispatchTicks) < _minIntervalTicks)
            {
                ems = null;
                isAllZero = false;
                return false;
            }

            int copyCount = Math.Min(_latchedGains.Length, destinationGains.Length);
            float maxGain = 0f;
            for (int i = 0; i < copyCount; i++)
            {
                float v = _latchedGains[i];
                destinationGains[i] = v;
                if (v > maxGain) maxGain = v;
            }
            if (destinationGains.Length > copyCount)
            {
                destinationGains[copyCount..].Clear();
            }

            ems = _latchedEms;
            bool hasActiveEms = ems is { Enabled: true, MaxCurrentMa: > 0.1f };
            isAllZero = maxGain <= 0.004f && !hasActiveEms;

            Array.Clear(_latchedGains);
            _latchedEms = null;
            _hasPendingData = false;

            if (isAllZero && !_lastDispatchedNonZero)
            {
                return false;
            }

            _lastDispatchedNonZero = !isAllZero;
            _lastDispatchTicks = nowTicks;
            _hasDispatchedOnce = true;
            return true;
        }
    }

    /// <summary>
    /// Zwraca liczbę milisekund pozostałych do otwarcia kolejnego okna wysyłki,
    /// lub <see cref="Timeout.Infinite"/> gdy brak oczekujących danych.
    /// </summary>
    public int GetRemainingWaitMs(long nowTicks)
    {
        lock (_lock)
        {
            if (!_hasPendingData) return Timeout.Infinite;
            if (!_hasDispatchedOnce || _minIntervalTicks <= 0) return 0;

            long remainingTicks = _minIntervalTicks - (nowTicks - _lastDispatchTicks);
            if (remainingTicks <= 0) return 0;

            double remMs = remainingTicks * 1000.0 / _tickFrequency;
            return Math.Max(1, (int)Math.Ceiling(remMs));
        }
    }

    /// <summary>
    /// Czyści stan zatrzasku (np. przy EmergencyStop lub Shutdown).
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_latchedGains);
            _latchedEms = null;
            _hasPendingData = false;
            _lastDispatchedNonZero = false;
            _lastDispatchTicks = 0;
            _hasDispatchedOnce = false;
        }
    }
}
