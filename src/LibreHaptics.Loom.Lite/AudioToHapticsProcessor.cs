// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Numerics;
using System.Runtime.CompilerServices;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Tryb/algorytm pracy modułu Audio-to-Haptics (konwersja wewnętrznego dźwięku systemowego na pakiety LH 360° Przód + Tył).
/// </summary>
public enum AudioToHapticsMode
{
    /// <summary>5. FPS &amp; Action Impacts — ostre strzały i wybuchy, wycina ciągłą muzykę i dialogi.</summary>
    Impact = 0,
    /// <summary>3. Club Subwoofer 360° — zmodulowany głęboki sub-bas i stopa na brzuch oraz plecy.</summary>
    Bass = 1,
    /// <summary>6. Dynamic Groove Flow — płynne pełne spektrum z AGC i akcentami perkusyjnymi 360°.</summary>
    Full = 2,
    /// <summary>1. Beat &amp; Punch 360° — domyślny algorytm muzyczny z detektorem bitu, AGC i Vocal Guard.</summary>
    BeatPunch360 = 3,
    /// <summary>2. Studio Frequency Wave — styl bHaptics: wysokość na kamizelce odwzorowuje pasmo (Sub→Hi-Hat).</summary>
    FrequencyWave = 4,
    /// <summary>4. 3D Surround Mid/Side — centralny dźwięk Mid na przód, przestrzenne Side (L-R) na plecy i flanki.</summary>
    SurroundMidSide = 5
}

/// <summary>
/// Konfiguracja procesora DSP <see cref="AudioToHapticsProcessor"/>.
/// </summary>
public readonly record struct AudioToHapticsSettings(
    bool Enabled,
    AudioToHapticsMode Mode,
    float Sensitivity,            // 0.0f .. 1.0f (z UI 0..100%)
    float BassGain,               // 0.0f .. 2.0f (z UI 0..100%)
    bool AllowImpactEms,          // domyślnie false -> zawsze LH_Flags.SuppressEms
    bool AutoPauseOnMod,          // domyślnie true -> wstrzymuje ATH przy aktywnym modzie
    float BackIntensity = 0.90f,  // 0.0f .. 1.0f (moc pleców 360°, domyślnie 90%)
    bool AutoGainControl = true,  // true = Auto-AGC, false = ManualGain + ManualGate
    float ManualGain = 1.50f,     // 0.5f .. 4.0f (z UI 50%..400%)
    float ManualGate = 0.08f,     // 0.0f .. 0.45f (z UI 0%..45%)
    float PulseHoldScale = 1.0f,  // 0.5f .. 2.0f (z UI 50%..200%, mnożnik decayMs)
    float SubBandGain = 1.0f,     // 0.0f .. 2.0f (EQ 20–70 Hz)
    float BassBandGain = 1.0f,    // 0.0f .. 2.0f (EQ 70–185 Hz)
    float MidBandGain = 1.0f,     // 0.0f .. 2.0f (EQ 185–950 Hz)
    float HiBandGain = 1.0f,      // 0.0f .. 2.0f (EQ 1200–4800 Hz)
    int OutputDelayMs = 0);       // 0 .. 300 ms output delay calibration

/// <summary>
/// Bezalokacyjny, 4-pasmowy procesor DSP Audio-to-Haptics v3 dla profilu Loom Lite.
/// Wykorzystuje dekompozycję Stereo Mid/Side, filtry Biquad IIR (Sub 20–70 Hz, Bass 70–185 Hz, Mid 185–950 Hz, Crisp 1200–4800 Hz),
/// adaptacyjne AGC lub strojenie ręczne (Manual Gain/Gate + EQ pasm + Pulse Hold), tłumienie mowy (Vocal Guard)
/// oraz niezależną emisję Przód (Z=+1) + Tył (Z=-1) bez samotłumienia CriticalImpact.
/// </summary>
public sealed class AudioToHapticsProcessor
{
    public const string AudioSourceKey = "ATH:SystemAudio";
    public const int HopFrames = 256;
    public const int MaxOutputDelayMs = 300;
    public const long AutoPauseHoldMs = 1500;
    public const long EmsImpactCooldownMs = 180;

    private const long ImpactCooldownMs = 55;
    private const long BeatCooldownMs = 58;
    private const long SnareCooldownMs = 70;
    private const long BassCooldownMs = 54;
    private const long WaveSubCooldownMs = 58;
    private const long WaveBassCooldownMs = 58;
    private const long WaveMidCooldownMs = 66;
    private const long WaveHiCooldownMs = 54;
    private const long SurroundCooldownMs = 56;
    private const long InitialUnsetTickMs = -1_000_000L;
    private const float InitialAgcPeak = 0.24f;
    private const float MinAgcFloor = 0.055f;

    private struct BiquadFilter
    {
        public float B0, B1, B2, A1, A2;
        public float Z1, Z2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float x)
        {
            float y = B0 * x + Z1;
            Z1 = B1 * x - A1 * y + Z2;
            Z2 = B2 * x - A2 * y;
            return y;
        }

        public void ResetState()
        {
            Z1 = 0f;
            Z2 = 0f;
        }

        public static BiquadFilter CreateHighPass(int sampleRate, float freqHz, float q)
        {
            float w0 = 2.0f * MathF.PI * freqHz / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2.0f * q);
            float a0Inv = 1.0f / (1.0f + alpha);

            return new BiquadFilter
            {
                B0 = ((1.0f + cosW0) * 0.5f) * a0Inv,
                B1 = (-(1.0f + cosW0)) * a0Inv,
                B2 = ((1.0f + cosW0) * 0.5f) * a0Inv,
                A1 = (-2.0f * cosW0) * a0Inv,
                A2 = (1.0f - alpha) * a0Inv
            };
        }

        public static BiquadFilter CreateLowPass(int sampleRate, float freqHz, float q)
        {
            float w0 = 2.0f * MathF.PI * freqHz / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2.0f * q);
            float a0Inv = 1.0f / (1.0f + alpha);

            return new BiquadFilter
            {
                B0 = ((1.0f - cosW0) * 0.5f) * a0Inv,
                B1 = (1.0f - cosW0) * a0Inv,
                B2 = ((1.0f - cosW0) * 0.5f) * a0Inv,
                A1 = (-2.0f * cosW0) * a0Inv,
                A2 = (1.0f - alpha) * a0Inv
            };
        }

        public static BiquadFilter CreateBandPass(int sampleRate, float freqHz, float q)
        {
            float w0 = 2.0f * MathF.PI * freqHz / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2.0f * q);
            float a0Inv = 1.0f / (1.0f + alpha);

            return new BiquadFilter
            {
                B0 = alpha * a0Inv,
                B1 = 0f,
                B2 = (-alpha) * a0Inv,
                A1 = (-2.0f * cosW0) * a0Inv,
                A2 = (1.0f - alpha) * a0Inv
            };
        }
    }

    private readonly float _fastAttackAlpha;
    private readonly float _subDecayAlpha;
    private readonly float _bassDecayAlpha;
    private readonly float _midDecayAlpha;
    private readonly float _hiDecayAlpha;
    private readonly float _slowAttackAlpha;
    private readonly float _slowDecayAlpha;

    // 10 prealokowanych filtrów Biquad (Mid + Side) — zero alokacji w gorącej pętli
    private BiquadFilter _dcMid;
    private BiquadFilter _dcSide;
    private BiquadFilter _subMid;
    private BiquadFilter _subSide;
    private BiquadFilter _bassMid;
    private BiquadFilter _bassSide;
    private BiquadFilter _midMid;
    private BiquadFilter _midSide;
    private BiquadFilter _hiMid;
    private BiquadFilter _hiSide;

    private sealed class SettingsSnapshot(AudioToHapticsSettings value)
    {
        public readonly AudioToHapticsSettings Value = value;
    }

    private volatile SettingsSnapshot _settingsBox;
    private long _lastExternalTelemetryMs = InitialUnsetTickMs;
    private long _lastImpactMs = InitialUnsetTickMs;
    private long _lastBassMs = InitialUnsetTickMs;
    private long _lastBeatMs = InitialUnsetTickMs;
    private long _lastSnareMs = InitialUnsetTickMs;
    private long _lastWaveSubMs = InitialUnsetTickMs;
    private long _lastWaveBassMs = InitialUnsetTickMs;
    private long _lastWaveMidMs = InitialUnsetTickMs;
    private long _lastWaveHiMs = InitialUnsetTickMs;
    private long _lastSurroundFrontMs = InitialUnsetTickMs;
    private long _lastSurroundBackMs = InitialUnsetTickMs;
    private long _lastSurroundLfeMs = InitialUnsetTickMs;
    private long _lastEmsMs = InitialUnsetTickMs;

    private float _envSubFast;
    private float _envSubSlow;
    private float _prevEnvSubFast;
    private float _envBassFast;
    private float _envBassSlow;
    private float _prevEnvBassFast;
    private float _envMidFast;
    private float _envMidSlow;
    private float _prevEnvMidFast;
    private float _envHiFast;
    private float _envHiSlow;
    private float _prevEnvHiFast;
    private float _prevSubLevel;

    private float _agcTotalPeak = InitialAgcPeak;
    private float _agcSubPeak = InitialAgcPeak;
    private float _agcBassPeak = InitialAgcPeak;
    private float _agcMidPeak = InitialAgcPeak;
    private float _agcHiPeak = InitialAgcPeak;

    private int _hiAltCounter;
    private int _hopCount;
    private float _sumSqL;
    private float _sumSqR;
    private float _sumSqMidTotal;
    private float _sumSqSideTotal;
    private float _sumSqSubMid;
    private float _sumSqSubSide;
    private float _sumSqBassMid;
    private float _sumSqBassSide;
    private float _sumSqMidMid;
    private float _sumSqMidSide;
    private float _sumSqHiMid;
    private float _sumSqHiSide;

    public int SampleRate { get; }
    public float CurrentPeakLevel { get; private set; }
    public float CurrentFrontLevel { get; private set; }
    public float CurrentBackLevel { get; private set; }
    public float CurrentSubLevel { get; private set; }
    public float CurrentBassLevel { get; private set; }
    public float CurrentMidLevel { get; private set; }
    public float CurrentHiLevel { get; private set; }
    public float CurrentEffectiveGain { get; private set; } = 1.0f;
    public int CurrentOutputDelayMs => _settingsBox.Value.OutputDelayMs;
    public float LastRmsLeft { get; private set; }
    public float LastRmsRight { get; private set; }
    public bool IsAutoPausedByMod { get; private set; }

    public AudioToHapticsProcessor(int sampleRate = 48000)
    {
        if (sampleRate is < 16000 or > 96000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "SampleRate musi mieścić się w zakresie [16000 .. 96000] Hz.");

        SampleRate = sampleRate;
        _settingsBox = new SettingsSnapshot(new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.BeatPunch360,
            Sensitivity: 0.65f,
            BassGain: 1.0f,
            AllowImpactEms: false,
            AutoPauseOnMod: true,
            BackIntensity: 0.90f));

        _dcMid = BiquadFilter.CreateHighPass(sampleRate, freqHz: 18f, q: 0.7071f);
        _dcSide = BiquadFilter.CreateHighPass(sampleRate, freqHz: 18f, q: 0.7071f);

        _subMid = BiquadFilter.CreateLowPass(sampleRate, freqHz: 68f, q: 0.75f);
        _subSide = BiquadFilter.CreateLowPass(sampleRate, freqHz: 68f, q: 0.75f);

        _bassMid = BiquadFilter.CreateBandPass(sampleRate, freqHz: 120f, q: 0.90f);
        _bassSide = BiquadFilter.CreateBandPass(sampleRate, freqHz: 120f, q: 0.90f);

        _midMid = BiquadFilter.CreateBandPass(sampleRate, freqHz: 450f, q: 0.70f);
        _midSide = BiquadFilter.CreateBandPass(sampleRate, freqHz: 450f, q: 0.70f);

        _hiMid = BiquadFilter.CreateBandPass(sampleRate, freqHz: 2400f, q: 0.75f);
        _hiSide = BiquadFilter.CreateBandPass(sampleRate, freqHz: 2400f, q: 0.75f);

        _fastAttackAlpha = ComputeOnePoleAlpha(sampleRate, tauMs: 3.2f);
        _subDecayAlpha = ComputeOnePoleAlpha(sampleRate, tauMs: 38.0f);
        _bassDecayAlpha = ComputeOnePoleAlpha(sampleRate, tauMs: 32.0f);
        _midDecayAlpha = ComputeOnePoleAlpha(sampleRate, tauMs: 26.0f);
        _hiDecayAlpha = ComputeOnePoleAlpha(sampleRate, tauMs: 18.0f);
        _slowAttackAlpha = ComputeOnePoleAlpha(sampleRate, tauMs: 110.0f);
        _slowDecayAlpha = ComputeOnePoleAlpha(sampleRate, tauMs: 220.0f);
    }

    public void UpdateSettings(in AudioToHapticsSettings settings)
    {
        var sanitized = new AudioToHapticsSettings(
            Enabled: settings.Enabled,
            Mode: settings.Mode,
            Sensitivity: Math.Clamp(settings.Sensitivity, 0f, 1f),
            BassGain: Math.Clamp(settings.BassGain, 0f, 2f),
            AllowImpactEms: settings.AllowImpactEms,
            AutoPauseOnMod: settings.AutoPauseOnMod,
            BackIntensity: Math.Clamp(settings.BackIntensity, 0f, 1f),
            AutoGainControl: settings.AutoGainControl,
            ManualGain: Math.Clamp(settings.ManualGain, 0.5f, 4.0f),
            ManualGate: Math.Clamp(settings.ManualGate, 0f, 0.45f),
            PulseHoldScale: Math.Clamp(settings.PulseHoldScale, 0.5f, 2.0f),
            SubBandGain: Math.Clamp(settings.SubBandGain, 0f, 2.0f),
            BassBandGain: Math.Clamp(settings.BassBandGain, 0f, 2.0f),
            MidBandGain: Math.Clamp(settings.MidBandGain, 0f, 2.0f),
            HiBandGain: Math.Clamp(settings.HiBandGain, 0f, 2.0f),
            OutputDelayMs: Math.Clamp(settings.OutputDelayMs, 0, MaxOutputDelayMs));
        _settingsBox = new SettingsSnapshot(sanitized);

        if (!sanitized.Enabled)
        {
            CurrentPeakLevel = 0f;
            CurrentFrontLevel = 0f;
            CurrentBackLevel = 0f;
            CurrentSubLevel = 0f;
            CurrentBassLevel = 0f;
            CurrentMidLevel = 0f;
            CurrentHiLevel = 0f;
        }
    }

    /// <summary>
    /// Rejestruje znacznik czasu ostatniego pakietu z natywnego moda / emulatora w celu Auto-Pause.
    /// </summary>
    public void NotifyExternalTelemetry(long nowTickMs)
    {
        Interlocked.Exchange(ref _lastExternalTelemetryMs, nowTickMs);
    }

    public void Reset()
    {
        _dcMid.ResetState();
        _dcSide.ResetState();
        _subMid.ResetState();
        _subSide.ResetState();
        _bassMid.ResetState();
        _bassSide.ResetState();
        _midMid.ResetState();
        _midSide.ResetState();
        _hiMid.ResetState();
        _hiSide.ResetState();

        _envSubFast = 0f;
        _envSubSlow = 0f;
        _prevEnvSubFast = 0f;
        _envBassFast = 0f;
        _envBassSlow = 0f;
        _prevEnvBassFast = 0f;
        _envMidFast = 0f;
        _envMidSlow = 0f;
        _prevEnvMidFast = 0f;
        _envHiFast = 0f;
        _envHiSlow = 0f;
        _prevEnvHiFast = 0f;
        _prevSubLevel = 0f;

        _agcTotalPeak = InitialAgcPeak;
        _agcSubPeak = InitialAgcPeak;
        _agcBassPeak = InitialAgcPeak;
        _agcMidPeak = InitialAgcPeak;
        _agcHiPeak = InitialAgcPeak;

        _hiAltCounter = 0;
        _hopCount = 0;
        _sumSqL = 0f;
        _sumSqR = 0f;
        _sumSqMidTotal = 0f;
        _sumSqSideTotal = 0f;
        _sumSqSubMid = 0f;
        _sumSqSubSide = 0f;
        _sumSqBassMid = 0f;
        _sumSqBassSide = 0f;
        _sumSqMidMid = 0f;
        _sumSqMidSide = 0f;
        _sumSqHiMid = 0f;
        _sumSqHiSide = 0f;

        CurrentPeakLevel = 0f;
        CurrentFrontLevel = 0f;
        CurrentBackLevel = 0f;
        CurrentSubLevel = 0f;
        CurrentBassLevel = 0f;
        CurrentMidLevel = 0f;
        CurrentHiLevel = 0f;
        CurrentEffectiveGain = 1.0f;
        LastRmsLeft = 0f;
        LastRmsRight = 0f;
        IsAutoPausedByMod = false;

        Interlocked.Exchange(ref _lastExternalTelemetryMs, InitialUnsetTickMs);
        _lastImpactMs = InitialUnsetTickMs;
        _lastBassMs = InitialUnsetTickMs;
        _lastBeatMs = InitialUnsetTickMs;
        _lastSnareMs = InitialUnsetTickMs;
        _lastWaveSubMs = InitialUnsetTickMs;
        _lastWaveBassMs = InitialUnsetTickMs;
        _lastWaveMidMs = InitialUnsetTickMs;
        _lastWaveHiMs = InitialUnsetTickMs;
        _lastSurroundFrontMs = InitialUnsetTickMs;
        _lastSurroundBackMs = InitialUnsetTickMs;
        _lastSurroundLfeMs = InitialUnsetTickMs;
        _lastEmsMs = InitialUnsetTickMs;
    }

    /// <summary>
    /// Przetwarza bufor PCM16 Stereo w krokach co 256 ramek i wpisuje wykryte pakiety do <paramref name="outputPackets"/>.
    /// Metoda nie wykonuje żadnych alokacji na stercie.
    /// </summary>
    public int ProcessPcm16Stereo(
        ReadOnlySpan<short> interleavedStereoPcm16,
        long nowTickMs,
        Span<LH_EventPacket> outputPackets)
    {
        var settings = _settingsBox.Value;
        long lastExt = Interlocked.Read(ref _lastExternalTelemetryMs);
        long extElapsed = nowTickMs - lastExt;
        bool autoPaused = settings.AutoPauseOnMod && extElapsed >= 0 && extElapsed < AutoPauseHoldMs;
        IsAutoPausedByMod = autoPaused;

        int written = 0;
        int completedHops = 0;
        const float Pcm16Scale = 1.0f / 32768.0f;
        const float InvHop = 1.0f / HopFrames;

        for (int i = 0; i + 1 < interleavedStereoPcm16.Length; i += 2)
        {
            float left = interleavedStereoPcm16[i] * Pcm16Scale;
            float right = interleavedStereoPcm16[i + 1] * Pcm16Scale;

            _sumSqL += left * left;
            _sumSqR += right * right;

            // Dekompozycja Mid/Side — symetryczna dla L i R, bez znoszenia efektów przeciwfazowych
            float midRaw = 0.5f * (left + right);
            float sideRaw = 0.5f * (left - right);
            float midClean = _dcMid.Process(midRaw);
            float sideClean = _dcSide.Process(sideRaw);

            _sumSqMidTotal += midClean * midClean;
            _sumSqSideTotal += sideClean * sideClean;

            float ySubM = _subMid.Process(midClean);
            float ySubS = _subSide.Process(sideClean);
            float yBassM = _bassMid.Process(midClean);
            float yBassS = _bassSide.Process(sideClean);
            float yMidM = _midMid.Process(midClean);
            float yMidS = _midSide.Process(sideClean);
            float yHiM = _hiMid.Process(midClean);
            float yHiS = _hiSide.Process(sideClean);

            _sumSqSubMid += ySubM * ySubM;
            _sumSqSubSide += ySubS * ySubS;
            _sumSqBassMid += yBassM * yBassM;
            _sumSqBassSide += yBassS * yBassS;
            _sumSqMidMid += yMidM * yMidM;
            _sumSqMidSide += yMidS * yMidS;
            _sumSqHiMid += yHiM * yHiM;
            _sumSqHiSide += yHiS * yHiS;

            float magSub = MathF.Sqrt(ySubM * ySubM + ySubS * ySubS) * 2.0f;
            float magBass = MathF.Sqrt(yBassM * yBassM + yBassS * yBassS) * 2.3f;
            float magMid = MathF.Sqrt(yMidM * yMidM + yMidS * yMidS) * 2.3f;
            float magHi = MathF.Sqrt(yHiM * yHiM + yHiS * yHiS) * 2.4f;

            _envSubFast = UpdateEnvelope(_envSubFast, magSub, _fastAttackAlpha, _subDecayAlpha);
            _envSubSlow = UpdateEnvelope(_envSubSlow, magSub, _slowAttackAlpha, _slowDecayAlpha);

            _envBassFast = UpdateEnvelope(_envBassFast, magBass, _fastAttackAlpha, _bassDecayAlpha);
            _envBassSlow = UpdateEnvelope(_envBassSlow, magBass, _slowAttackAlpha, _slowDecayAlpha);

            _envMidFast = UpdateEnvelope(_envMidFast, magMid, _fastAttackAlpha, _midDecayAlpha);
            _envMidSlow = UpdateEnvelope(_envMidSlow, magMid, _slowAttackAlpha, _slowDecayAlpha);

            _envHiFast = UpdateEnvelope(_envHiFast, magHi, _fastAttackAlpha, _hiDecayAlpha);
            _envHiSlow = UpdateEnvelope(_envHiSlow, magHi, _slowAttackAlpha, _slowDecayAlpha);

            _hopCount++;
            if (_hopCount < HopFrames)
                continue;

            long hopTimeMs = nowTickMs + (completedHops * 1000L * HopFrames) / SampleRate;
            completedHops++;

            float rmsL = MathF.Sqrt(_sumSqL * InvHop);
            float rmsR = MathF.Sqrt(_sumSqR * InvHop);
            LastRmsLeft = rmsL;
            LastRmsRight = rmsR;

            float rawPan = (rmsR - rmsL) / (rmsR + rmsL + 1e-6f);
            float panX = rawPan == 0f
                ? 0f
                : Math.Clamp(MathF.Sign(rawPan) * MathF.Pow(MathF.Abs(rawPan), 0.72f) * 1.25f, -0.95f, 0.95f);

            float rmsMidTotal = MathF.Sqrt(_sumSqMidTotal * InvHop);
            float rmsSideTotal = MathF.Sqrt(_sumSqSideTotal * InvHop);
            float sideWidth = Math.Clamp(rmsSideTotal / (rmsMidTotal + rmsSideTotal + 1e-6f), 0f, 1f);

            float rmsSubM = MathF.Sqrt(_sumSqSubMid * InvHop);
            float rmsSubS = MathF.Sqrt(_sumSqSubSide * InvHop);
            float rmsBassM = MathF.Sqrt(_sumSqBassMid * InvHop);
            float rmsBassS = MathF.Sqrt(_sumSqBassSide * InvHop);
            float rmsMidM = MathF.Sqrt(_sumSqMidMid * InvHop);
            float rmsMidS = MathF.Sqrt(_sumSqMidSide * InvHop);
            float rmsHiM = MathF.Sqrt(_sumSqHiMid * InvHop);
            float rmsHiS = MathF.Sqrt(_sumSqHiSide * InvHop);

            float rawSubLevel = MathF.Sqrt(rmsSubM * rmsSubM + rmsSubS * rmsSubS) * 2.0f;
            float rawBassLevel = MathF.Sqrt(rmsBassM * rmsBassM + rmsBassS * rmsBassS) * 2.0f;
            float rawMidLevel = MathF.Sqrt(rmsMidM * rmsMidM + rmsMidS * rmsMidS) * 2.0f;
            float rawHiLevel = MathF.Sqrt(rmsHiM * rmsHiM + rmsHiS * rmsHiS) * 2.2f;

            // Płynny wskaźnik wysterowania sygnału dla paska w UI
            float hopPeak = Math.Clamp(MathF.Max(rmsL, rmsR) * 1.4142135f, 0f, 1f);
            CurrentPeakLevel = !settings.Enabled
                ? 0f
                : (hopPeak >= CurrentPeakLevel ? hopPeak : DecayLevel(CurrentPeakLevel, 0.82f));

            // Dynamika ataku (Onset Flux) — odróżnia faktyczne narastanie bitu od opadającego ogona ciszy
            float subFluxRaw = MathF.Max(MathF.Max(0f, _envSubFast - _prevEnvSubFast) * 1.35f, MathF.Max(0f, _envSubFast - 1.25f * _envSubSlow));
            float bassFluxRaw = MathF.Max(MathF.Max(0f, _envBassFast - _prevEnvBassFast) * 1.15f, MathF.Max(0f, _envBassFast - 1.25f * _envBassSlow));
            float midFluxRaw = MathF.Max(0f, _envMidFast - 1.30f * _envMidSlow);
            float hiFluxRaw = MathF.Max(0f, _envHiFast - 1.30f * _envHiSlow);

            // Adaptacyjne AGC (lub tryb Manual Gain + Gate) + 4-pasmowy EQ
            _agcTotalPeak = UpdateAgcPeak(_agcTotalPeak, MathF.Max(rmsMidTotal, rmsSideTotal));
            _agcSubPeak = UpdateAgcPeak(_agcSubPeak, MathF.Max(_envSubFast, rawSubLevel));
            _agcBassPeak = UpdateAgcPeak(_agcBassPeak, MathF.Max(_envBassFast, rawBassLevel));
            _agcMidPeak = UpdateAgcPeak(_agcMidPeak, MathF.Max(_envMidFast, rawMidLevel));
            _agcHiPeak = UpdateAgcPeak(_agcHiPeak, MathF.Max(_envHiFast, rawHiLevel));

            float normSub, normBass, normMid, normHi;
            float normSubFlux, normBassFlux, normMidFlux, normHiFlux;
            float normMidTotal, normSideTotal;
            float threshold;

            if (settings.AutoGainControl)
            {
                const float NoiseFloor = 0.008f;
                const float HiNoiseFloor = 0.007f;

                normSub = rawSubLevel > NoiseFloor ? Math.Clamp((rawSubLevel / _agcSubPeak) * settings.SubBandGain, 0f, 1.85f) : 0f;
                normBass = rawBassLevel > NoiseFloor ? Math.Clamp((rawBassLevel / _agcBassPeak) * settings.BassBandGain, 0f, 1.85f) : 0f;
                normMid = rawMidLevel > NoiseFloor ? Math.Clamp((rawMidLevel / _agcMidPeak) * settings.MidBandGain, 0f, 1.85f) : 0f;
                normHi = rawHiLevel > HiNoiseFloor ? Math.Clamp((rawHiLevel / _agcHiPeak) * settings.HiBandGain, 0f, 1.85f) : 0f;

                bool subActive = rawSubLevel > NoiseFloor && rawSubLevel >= _envSubFast * 0.28f;
                bool bassActive = rawBassLevel > NoiseFloor && rawBassLevel >= _envBassFast * 0.28f;
                bool midActive = rawMidLevel > NoiseFloor && rawMidLevel >= _envMidFast * 0.28f;
                bool hiActive = rawHiLevel > HiNoiseFloor && rawHiLevel >= _envHiFast * 0.28f;

                normSubFlux = subActive ? Math.Clamp((subFluxRaw / _agcSubPeak) * settings.SubBandGain, 0f, 1.85f) : 0f;
                normBassFlux = bassActive ? Math.Clamp((bassFluxRaw / _agcBassPeak) * settings.BassBandGain, 0f, 1.85f) : 0f;
                normMidFlux = midActive ? Math.Clamp((midFluxRaw / _agcMidPeak) * settings.MidBandGain, 0f, 1.85f) : 0f;
                normHiFlux = hiActive ? Math.Clamp((hiFluxRaw / _agcHiPeak) * settings.HiBandGain, 0f, 1.85f) : 0f;

                normMidTotal = rmsMidTotal > NoiseFloor ? Math.Clamp(rmsMidTotal / _agcTotalPeak, 0f, 1.65f) : 0f;
                normSideTotal = rmsSideTotal > NoiseFloor ? Math.Clamp(rmsSideTotal / _agcTotalPeak, 0f, 1.65f) : 0f;

                CurrentEffectiveGain = Math.Clamp(1.0f / MathF.Max(MinAgcFloor, _agcTotalPeak), 0.5f, 12.0f);
                threshold = Math.Clamp(0.24f - 0.20f * settings.Sensitivity, 0.025f, 0.26f);
            }
            else
            {
                float g = settings.ManualGain;
                float gate = MathF.Max(0.004f, settings.ManualGate);

                bool subAboveGate = (rawSubLevel * g) > gate;
                bool bassAboveGate = (rawBassLevel * g) > gate;
                bool midAboveGate = (rawMidLevel * g) > gate;
                bool hiAboveGate = (rawHiLevel * g) > (gate * 0.85f);

                normSub = subAboveGate ? Math.Clamp(rawSubLevel * g * settings.SubBandGain, 0f, 1.85f) : 0f;
                normBass = bassAboveGate ? Math.Clamp(rawBassLevel * g * settings.BassBandGain, 0f, 1.85f) : 0f;
                normMid = midAboveGate ? Math.Clamp(rawMidLevel * g * settings.MidBandGain, 0f, 1.85f) : 0f;
                normHi = hiAboveGate ? Math.Clamp(rawHiLevel * g * settings.HiBandGain, 0f, 1.85f) : 0f;

                bool subActive = subAboveGate && rawSubLevel >= _envSubFast * 0.28f;
                bool bassActive = bassAboveGate && rawBassLevel >= _envBassFast * 0.28f;
                bool midActive = midAboveGate && rawMidLevel >= _envMidFast * 0.28f;
                bool hiActive = hiAboveGate && rawHiLevel >= _envHiFast * 0.28f;

                normSubFlux = subActive ? Math.Clamp(subFluxRaw * g * settings.SubBandGain, 0f, 1.85f) : 0f;
                normBassFlux = bassActive ? Math.Clamp(bassFluxRaw * g * settings.BassBandGain, 0f, 1.85f) : 0f;
                normMidFlux = midActive ? Math.Clamp(midFluxRaw * g * settings.MidBandGain, 0f, 1.85f) : 0f;
                normHiFlux = hiActive ? Math.Clamp(hiFluxRaw * g * settings.HiBandGain, 0f, 1.85f) : 0f;

                normMidTotal = (rmsMidTotal * g) > gate ? Math.Clamp(rmsMidTotal * g, 0f, 1.65f) : 0f;
                normSideTotal = (rmsSideTotal * g) > gate ? Math.Clamp(rmsSideTotal * g, 0f, 1.65f) : 0f;

                CurrentEffectiveGain = g;
                threshold = Math.Clamp(0.02f + settings.ManualGate * (1.10f - 0.70f * settings.Sensitivity), 0.015f, 0.45f);
            }

            if (!settings.Enabled)
            {
                CurrentSubLevel = 0f;
                CurrentBassLevel = 0f;
                CurrentMidLevel = 0f;
                CurrentHiLevel = 0f;
            }
            else
            {
                float subGauge = Math.Clamp(normSub * 0.75f, 0f, 1f);
                float bassGauge = Math.Clamp(normBass * 0.75f, 0f, 1f);
                float midGauge = Math.Clamp(normMid * 0.75f, 0f, 1f);
                float hiGauge = Math.Clamp(normHi * 0.75f, 0f, 1f);

                CurrentSubLevel = subGauge >= CurrentSubLevel ? subGauge : DecayLevel(CurrentSubLevel, 0.82f);
                CurrentBassLevel = bassGauge >= CurrentBassLevel ? bassGauge : DecayLevel(CurrentBassLevel, 0.82f);
                CurrentMidLevel = midGauge >= CurrentMidLevel ? midGauge : DecayLevel(CurrentMidLevel, 0.82f);
                CurrentHiLevel = hiGauge >= CurrentHiLevel ? hiGauge : DecayLevel(CurrentHiLevel, 0.82f);
            }

            // Tłumienie ciągłej mowy / wokalu (Vocal Guard):
            // jednostajne pasmo średnie o niskim kontraście ataku i braku stereofonicznego Side dostaje silne tłumienie.
            bool isSteadyVocal = rmsMidM > 2.0f * rmsMidS &&
                                 _envMidFast < 1.25f * _envMidSlow &&
                                 normSubFlux < 0.14f &&
                                 normBassFlux < 0.14f;
            float vocalGuard = isSteadyVocal ? 0.12f : 1.0f;

            float prevSubLevelSaved = _prevSubLevel;
            _prevEnvSubFast = _envSubFast;
            _prevEnvBassFast = _envBassFast;
            _prevEnvMidFast = _envMidFast;
            _prevEnvHiFast = _envHiFast;
            _prevSubLevel = rawSubLevel;

            ResetHopAccumulators();

            // Płynny spadek liczników Przód / Tył co hop (nadpisywane w górę przy emisji w tym hopie)
            float hopFrontPeak = 0f;
            float hopBackPeak = 0f;

            if (settings.Enabled && !autoPaused)
            {
                float agcBassScale = Math.Clamp(0.65f + 0.55f * settings.BassGain, 0.25f, 2.20f);

                switch (settings.Mode)
                {
                    case AudioToHapticsMode.BeatPunch360:
                        ProcessBeatPunch360(
                            in settings, hopTimeMs, threshold, panX, agcBassScale, vocalGuard,
                            rawSubLevel, rawBassLevel,
                            normSub, normBass, normSubFlux, normBassFlux, normMidFlux, normHiFlux,
                            outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
                        break;

                    case AudioToHapticsMode.FrequencyWave:
                        ProcessFrequencyWave(
                            in settings, hopTimeMs, threshold, panX, agcBassScale, vocalGuard,
                            normSub, normBass, normMid, normHi,
                            normSubFlux, normBassFlux, normMidFlux, normHiFlux,
                            rmsMidM, rmsMidS,
                            outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
                        break;

                    case AudioToHapticsMode.Bass:
                        ProcessClubSubwoofer360(
                            in settings, hopTimeMs, threshold, panX, agcBassScale,
                            normSub, normBass, normSubFlux, normBassFlux,
                            outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
                        break;

                    case AudioToHapticsMode.SurroundMidSide:
                        ProcessSurroundMidSide(
                            in settings, hopTimeMs, threshold, rawPan, agcBassScale, sideWidth,
                            rawSubLevel, rawMidLevel, normMid,
                            normMidTotal, normSideTotal, normSub, normBass, normMidFlux, normHiFlux,
                            outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
                        break;

                    case AudioToHapticsMode.Full:
                        ProcessDynamicGrooveFlow(
                            in settings, hopTimeMs, threshold, panX, agcBassScale, vocalGuard,
                            normSub, normBass, normMid, normBassFlux, normMidFlux, normHiFlux,
                            outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
                        break;

                    case AudioToHapticsMode.Impact:
                    default:
                        ProcessImpactAction(
                            in settings, hopTimeMs, threshold, panX,
                            rawSubLevel, prevSubLevelSaved,
                            bassFluxRaw, midFluxRaw, hiFluxRaw,
                            outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
                        break;
                }
            }

            if (!settings.Enabled)
            {
                CurrentFrontLevel = 0f;
                CurrentBackLevel = 0f;
            }
            else
            {
                CurrentFrontLevel = hopFrontPeak >= CurrentFrontLevel ? hopFrontPeak : DecayLevel(CurrentFrontLevel, 0.84f);
                CurrentBackLevel = hopBackPeak >= CurrentBackLevel ? hopBackPeak : DecayLevel(CurrentBackLevel, 0.84f);
            }
        }

        return written;
    }

    private void ProcessBeatPunch360(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        float threshold,
        float panX,
        float bassScale,
        float vocalGuard,
        float rawSubLevel,
        float rawBassLevel,
        float normSub,
        float normBass,
        float normSubFlux,
        float normBassFlux,
        float normMidFlux,
        float normHiFlux,
        Span<LH_EventPacket> outputPackets,
        ref int written,
        ref float hopFrontPeak,
        ref float hopBackPeak)
    {
        float slowSubNorm = settings.AutoGainControl
            ? (_envSubSlow / _agcSubPeak) * settings.SubBandGain
            : _envSubSlow * settings.ManualGain * settings.SubBandGain;

        float lowSustainAccent = rawSubLevel > 0.03f
            ? MathF.Max(0f, normSub - 1.10f * slowSubNorm)
            : 0f;
        bool hasRealLowOrBeat = rawSubLevel > 0.035f || normBassFlux >= 0.12f || normSubFlux >= 0.12f;
        bool suppressLowBody = vocalGuard < 0.5f ||
                               !hasRealLowOrBeat ||
                               IsSteadyLowLeakOnly(vocalGuard, rawSubLevel, rawBassLevel);
        float lowBody = suppressLowBody ? 0f : (0.34f * normSub + 0.24f * normBass);
        float beatScore = (0.92f * normSubFlux + 0.88f * normBassFlux + 0.35f * lowSustainAccent + lowBody) * bassScale;
        if (suppressLowBody)
            beatScore *= 0.20f;

        if (beatScore > threshold * 0.90f && (hopTimeMs - _lastBeatMs) >= BeatCooldownMs)
        {
            _lastBeatMs = hopTimeMs;
            float energy = Math.Clamp(beatScore * (0.95f + 0.75f * settings.Sensitivity), 0.24f, 1.0f);
            float decayMs = ScaleDecay(68f + 24f * energy, in settings);

            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(panX * 0.70f, -0.50f, 1.0f),
                backPos: new Vector3(panX * 0.70f, -0.45f, -1.0f),
                frontEnergy: energy,
                backScale: 0.96f,
                sharpness: 0.85f,
                baseFreqHz: 56f,
                decayMs: decayMs,
                spreadRadius: 0.62f,
                bus: LH_BusID.WeaponRecoil,
                allowEmsOnFront: true,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);

            // Dolne podparcie masy stopy (na szynie Environment — zero samotłumienia CriticalImpact!)
            if (energy >= 0.50f)
            {
                EmitTorsoPair(
                    in settings, hopTimeMs,
                    frontPos: new Vector3(panX * 0.55f, -0.74f, 1.0f),
                    backPos: new Vector3(panX * 0.55f, -0.74f, -1.0f),
                    frontEnergy: energy * 0.85f,
                    backScale: 1.0f,
                    sharpness: 0.55f,
                    baseFreqHz: 42f,
                    decayMs: ScaleDecay(84f, in settings),
                    spreadRadius: 0.65f,
                    bus: LH_BusID.Environment,
                    allowEmsOnFront: false,
                    panX: panX,
                    outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
            }
        }

        float snareScore = (0.85f * normMidFlux + 0.58f * normHiFlux) * vocalGuard;
        if (snareScore > threshold * 1.02f && (hopTimeMs - _lastSnareMs) >= SnareCooldownMs)
        {
            _lastSnareMs = hopTimeMs;
            float energy = Math.Clamp(snareScore * (0.82f + 0.62f * settings.Sensitivity), 0.18f, 0.96f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(panX, 0.35f, 1.0f),
                backPos: new Vector3(panX * 0.85f, 0.35f, -1.0f),
                frontEnergy: energy,
                backScale: 0.82f,
                sharpness: 0.90f,
                baseFreqHz: 145f,
                decayMs: ScaleDecay(52f + 16f * energy, in settings),
                spreadRadius: 0.54f,
                bus: LH_BusID.WeaponRecoil,
                allowEmsOnFront: true,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }
    }

    private void ProcessFrequencyWave(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        float threshold,
        float panX,
        float bassScale,
        float vocalGuard,
        float normSub,
        float normBass,
        float normMid,
        float normHi,
        float normSubFlux,
        float normBassFlux,
        float normMidFlux,
        float normHiFlux,
        float rmsMidM,
        float rmsMidS,
        Span<LH_EventPacket> outputPackets,
        ref int written,
        ref float hopFrontPeak,
        ref float hopBackPeak)
    {
        // Rząd 1 (Pas & Lędźwie, Y = -0.75): Sub-Bass 20–70 Hz
        float subScore = (0.75f * normSubFlux + 0.52f * normSub) * bassScale;
        if (subScore > threshold && (hopTimeMs - _lastWaveSubMs) >= WaveSubCooldownMs)
        {
            _lastWaveSubMs = hopTimeMs;
            float energy = Math.Clamp(subScore * (0.90f + 0.72f * settings.Sensitivity), 0.20f, 1.0f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(panX * 0.55f, -0.75f, 1.0f),
                backPos: new Vector3(panX * 0.55f, -0.75f, -1.0f),
                frontEnergy: energy,
                backScale: 1.00f,
                sharpness: 0.60f,
                baseFreqHz: 42f,
                decayMs: ScaleDecay(76f, in settings),
                spreadRadius: 0.52f,
                bus: LH_BusID.Environment,
                allowEmsOnFront: false,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }

        // Rząd 2 (Brzuch & Dolne plecy, Y = -0.28): Bass / Kick 70–185 Hz
        float bassScore = (0.76f * normBassFlux + 0.40f * normBass) * bassScale;
        if (bassScore > threshold * 0.98f && (hopTimeMs - _lastWaveBassMs) >= WaveBassCooldownMs)
        {
            _lastWaveBassMs = hopTimeMs;
            float energy = Math.Clamp(bassScore * (0.90f + 0.68f * settings.Sensitivity), 0.18f, 1.0f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(panX * 0.70f, -0.28f, 1.0f),
                backPos: new Vector3(panX * 0.70f, -0.28f, -1.0f),
                frontEnergy: energy,
                backScale: 0.92f,
                sharpness: 0.75f,
                baseFreqHz: 95f,
                decayMs: ScaleDecay(66f, in settings),
                spreadRadius: 0.52f,
                bus: LH_BusID.WeaponRecoil,
                allowEmsOnFront: true,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }

        // Rząd 3 (Klatka & Łopatki, Y = +0.25): Mid / Melodia (z Vocal Guard, szerokość Side wzmacnia plecy)
        float midScore = (0.82f * normMidFlux + 0.28f * normMid) * vocalGuard;
        if (midScore > threshold * 1.10f && (hopTimeMs - _lastWaveMidMs) >= WaveMidCooldownMs)
        {
            _lastWaveMidMs = hopTimeMs;
            float energy = Math.Clamp(midScore * (0.82f + 0.60f * settings.Sensitivity), 0.16f, 0.94f);
            float midSideMix = Math.Clamp(0.60f + 0.55f * (rmsMidS / (rmsMidM + rmsMidS + 1e-6f)), 0.55f, 1.0f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(panX, 0.25f, 1.0f),
                backPos: new Vector3(panX * 0.90f, 0.25f, -1.0f),
                frontEnergy: energy,
                backScale: midSideMix,
                sharpness: 0.80f,
                baseFreqHz: 155f,
                decayMs: ScaleDecay(54f, in settings),
                spreadRadius: 0.48f,
                bus: LH_BusID.WeaponRecoil,
                allowEmsOnFront: false,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }

        // Rząd 4 (Górne barki / obojczyki, Y = +0.75): Crisp / Hi-Hat 1200–4800 Hz
        float hiScore = 0.88f * normHiFlux + 0.35f * normHi;
        if (hiScore > threshold * 0.92f && (hopTimeMs - _lastWaveHiMs) >= WaveHiCooldownMs)
        {
            _lastWaveHiMs = hopTimeMs;
            _hiAltCounter++;
            float shoulderX = MathF.Abs(panX) > 0.15f
                ? MathF.Sign(panX) * 0.65f
                : ((_hiAltCounter & 1) == 0 ? 0.60f : -0.60f);

            float energy = Math.Clamp(hiScore * (0.82f + 0.60f * settings.Sensitivity), 0.16f, 0.90f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(shoulderX, 0.75f, 1.0f),
                backPos: new Vector3(shoulderX, 0.75f, -1.0f),
                frontEnergy: energy,
                backScale: 0.82f,
                sharpness: 0.95f,
                baseFreqHz: 220f,
                decayMs: ScaleDecay(40f, in settings),
                spreadRadius: 0.40f,
                bus: LH_BusID.UiFeedback,
                allowEmsOnFront: false,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }
    }

    private void ProcessClubSubwoofer360(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        float threshold,
        float panX,
        float bassScale,
        float normSub,
        float normBass,
        float normSubFlux,
        float normBassFlux,
        Span<LH_EventPacket> outputPackets,
        ref int written,
        ref float hopFrontPeak,
        ref float hopBackPeak)
    {
        // Znormalizowane przez AGC / ManualGain uderzenie subwoofera + podwójna strefa pas+brzuch 360°
        float lowBody = MathF.Max(normSub, normBass * 0.72f) * bassScale;
        float clubPunch = (0.75f * normSubFlux + 0.55f * normBassFlux) * bassScale;
        float score = MathF.Max(lowBody, clubPunch);

        if (score > threshold * 0.65f && (hopTimeMs - _lastBassMs) >= BassCooldownMs)
        {
            _lastBassMs = hopTimeMs;
            float energy = Math.Clamp(score * (0.85f + 0.75f * settings.Sensitivity), 0.24f, 1.0f);
            float decayMs = ScaleDecay(86f + 26f * energy, in settings);

            // Tryb Bass/Club Subwoofer ZAWSZE wymusza SuppressEms i szynę Environment (brak self-duckingu)
            if (written < outputPackets.Length)
            {
                outputPackets[written++] = LH_EventPacket.CreateKinetic(
                    position: new Vector3(panX * 0.60f, -0.68f, 1.0f),
                    energy: energy,
                    sharpness: 0.45f,
                    baseFreqHz: 40f,
                    decayMs: decayMs,
                    spreadRadius: 0.68f,
                    bus: LH_BusID.Environment,
                    zone: LH_ZoneHint.Torso,
                    flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
                hopFrontPeak = MathF.Max(hopFrontPeak, energy);
            }

            if (written < outputPackets.Length)
            {
                float upperBeltEnergy = energy * 0.90f;
                outputPackets[written++] = LH_EventPacket.CreateKinetic(
                    position: new Vector3(panX * 0.60f, -0.18f, 1.0f),
                    energy: upperBeltEnergy,
                    sharpness: 0.50f,
                    baseFreqHz: 52f,
                    decayMs: decayMs,
                    spreadRadius: 0.68f,
                    bus: LH_BusID.Environment,
                    zone: LH_ZoneHint.Torso,
                    flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
                hopFrontPeak = MathF.Max(hopFrontPeak, upperBeltEnergy);
            }

            float backEnergy = energy * settings.BackIntensity;
            if (settings.BackIntensity > 0.02f && backEnergy >= 0.06f && written < outputPackets.Length)
            {
                float clampedBack = MathF.Min(1.0f, backEnergy);
                outputPackets[written++] = LH_EventPacket.CreateKinetic(
                    position: new Vector3(panX * 0.60f, -0.68f, -1.0f),
                    energy: clampedBack,
                    sharpness: 0.45f,
                    baseFreqHz: 40f,
                    decayMs: decayMs,
                    spreadRadius: 0.72f,
                    bus: LH_BusID.Environment,
                    zone: LH_ZoneHint.Torso,
                    flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
                hopBackPeak = MathF.Max(hopBackPeak, clampedBack);
            }

            float backUpperEnergy = energy * 0.90f * settings.BackIntensity;
            if (settings.BackIntensity > 0.02f && backUpperEnergy >= 0.06f && written < outputPackets.Length)
            {
                float clampedBackUpper = MathF.Min(1.0f, backUpperEnergy);
                outputPackets[written++] = LH_EventPacket.CreateKinetic(
                    position: new Vector3(panX * 0.60f, -0.18f, -1.0f),
                    energy: clampedBackUpper,
                    sharpness: 0.50f,
                    baseFreqHz: 52f,
                    decayMs: decayMs,
                    spreadRadius: 0.72f,
                    bus: LH_BusID.Environment,
                    zone: LH_ZoneHint.Torso,
                    flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
                hopBackPeak = MathF.Max(hopBackPeak, clampedBackUpper);
            }
        }
    }

    private void ProcessSurroundMidSide(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        float threshold,
        float rawPan,
        float bassScale,
        float sideWidth,
        float rawSubLevel,
        float rawMidLevel,
        float normMid,
        float normMidTotal,
        float normSideTotal,
        float normSub,
        float normBass,
        float normMidFlux,
        float normHiFlux,
        Span<LH_EventPacket> outputPackets,
        ref int written,
        ref float hopFrontPeak,
        ref float hopBackPeak)
    {
        float surroundPanX = rawPan == 0f
            ? 0f
            : Math.Clamp(MathF.Sign(rawPan) * MathF.Pow(MathF.Abs(rawPan), 0.62f) * 1.45f, -0.95f, 0.95f);

        float midDominance = MathF.Max(0f, normMidTotal - 0.20f * normSideTotal);
        float sideDominance = MathF.Max(0f, normSideTotal - 0.12f * normMidTotal);

        float frontScore = (midDominance * 0.95f) + 0.45f * normMidFlux * (1.0f - sideWidth);
        if (frontScore > threshold * 0.80f &&
            (hopTimeMs - _lastSurroundFrontMs) >= SurroundCooldownMs &&
            written < outputPackets.Length)
        {
            _lastSurroundFrontMs = hopTimeMs;
            float energy = Math.Clamp(frontScore * (0.95f + 0.72f * settings.Sensitivity), 0.20f, 1.0f);
            var (flags, zone) = ResolveEmsFlagsAndZone(in settings, hopTimeMs, energy, surroundPanX, allowEms: true);

            outputPackets[written++] = LH_EventPacket.CreateKinetic(
                position: new Vector3(surroundPanX, 0.15f, 1.0f),
                energy: energy,
                sharpness: 0.78f,
                baseFreqHz: 115f,
                decayMs: ScaleDecay(72f, in settings),
                spreadRadius: 0.46f,
                bus: LH_BusID.WeaponRecoil,
                zone: zone,
                flags: flags);
            hopFrontPeak = MathF.Max(hopFrontPeak, energy);
        }

        float backScore = (sideDominance * 1.15f + 0.50f * normHiFlux * sideWidth) * settings.BackIntensity;
        if (settings.BackIntensity > 0.02f &&
            backScore > threshold * 0.70f &&
            (hopTimeMs - _lastSurroundBackMs) >= SurroundCooldownMs &&
            written < outputPackets.Length)
        {
            _lastSurroundBackMs = hopTimeMs;
            float energy = Math.Clamp(backScore * (0.95f + 0.72f * settings.Sensitivity), 0.20f, 1.0f);
            // Gdy źródło jest szeroko po boku i ma składową Side — kierujemy w flankę boczną z przewagą tyłu
            Vector3 rearPos = MathF.Abs(surroundPanX) > 0.45f && sideWidth > 0.30f
                ? new Vector3(MathF.Sign(surroundPanX) * 0.88f, 0.10f, -0.25f)
                : new Vector3(surroundPanX, 0.15f, -1.0f);

            outputPackets[written++] = LH_EventPacket.CreateKinetic(
                position: rearPos,
                energy: energy,
                sharpness: 0.72f,
                baseFreqHz: 105f,
                decayMs: ScaleDecay(76f, in settings),
                spreadRadius: 0.50f,
                bus: LH_BusID.Environment,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
            hopBackPeak = MathF.Max(hopBackPeak, energy);
        }

        // Otaczające LFE (< 70 Hz) wyłącznie gdy występuje prawdziwy sub-bas (bez przecieku ze średnich tonów)
        bool hasRealSub = rawSubLevel > 0.018f &&
                          rawSubLevel > 0.40f * rawMidLevel &&
                          normSub > 0.45f * normMid;
        float lfeScore = hasRealSub ? MathF.Max(normSub, normBass * 0.55f) * bassScale : 0f;
        if (lfeScore > threshold * 1.00f && (hopTimeMs - _lastSurroundLfeMs) >= WaveSubCooldownMs)
        {
            _lastSurroundLfeMs = hopTimeMs;
            float energy = Math.Clamp(lfeScore * (0.72f + 0.62f * settings.Sensitivity), 0.18f, 0.92f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(surroundPanX * 0.5f, -0.65f, 1.0f),
                backPos: new Vector3(surroundPanX * 0.5f, -0.65f, -1.0f),
                frontEnergy: energy,
                backScale: 1.0f,
                sharpness: 0.42f,
                baseFreqHz: 42f,
                decayMs: ScaleDecay(84f, in settings),
                spreadRadius: 0.62f,
                bus: LH_BusID.Environment,
                allowEmsOnFront: false,
                panX: surroundPanX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }
    }

    private void ProcessDynamicGrooveFlow(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        float threshold,
        float panX,
        float bassScale,
        float vocalGuard,
        float normSub,
        float normBass,
        float normMid,
        float normBassFlux,
        float normMidFlux,
        float normHiFlux,
        Span<LH_EventPacket> outputPackets,
        ref int written,
        ref float hopFrontPeak,
        ref float hopBackPeak)
    {
        // Górne akcenty transjentowe + kontrolowana baza melodyjna (perkusja, akordy)
        float accentScore = 0.72f * normBassFlux + 0.80f * normMidFlux * vocalGuard + 0.48f * normHiFlux + 0.22f * normMid * vocalGuard;
        if (accentScore > threshold && (hopTimeMs - _lastImpactMs) >= ImpactCooldownMs)
        {
            _lastImpactMs = hopTimeMs;
            float energy = Math.Clamp(accentScore * (0.95f + 0.75f * settings.Sensitivity), 0.18f, 1.0f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(panX, 0.25f, 1.0f),
                backPos: new Vector3(panX * 0.8f, 0.20f, -1.0f),
                frontEnergy: energy,
                backScale: 0.88f,
                sharpness: 0.80f,
                baseFreqHz: 115f,
                decayMs: ScaleDecay(72f + 22f * energy, in settings),
                spreadRadius: 0.58f,
                bus: LH_BusID.WeaponRecoil,
                allowEmsOnFront: true,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }

        // Dolna fala basowa 360° podążająca za muzyką i sub-basem
        float grooveSub = MathF.Max(normSub, normBass * 0.70f) * bassScale;
        if (grooveSub > threshold * 0.75f && (hopTimeMs - _lastBassMs) >= BassCooldownMs)
        {
            _lastBassMs = hopTimeMs;
            float energy = Math.Clamp(grooveSub * (0.80f + 0.68f * settings.Sensitivity), 0.18f, 0.96f);
            EmitTorsoPair(
                in settings, hopTimeMs,
                frontPos: new Vector3(panX * 0.6f, -0.45f, 1.0f),
                backPos: new Vector3(panX * 0.6f, -0.45f, -1.0f),
                frontEnergy: energy,
                backScale: 0.98f,
                sharpness: 0.38f,
                baseFreqHz: 45f,
                decayMs: ScaleDecay(90f, in settings),
                spreadRadius: 0.68f,
                bus: LH_BusID.Environment,
                allowEmsOnFront: false,
                panX: panX,
                outputPackets, ref written, ref hopFrontPeak, ref hopBackPeak);
        }
    }

    private void ProcessImpactAction(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        float threshold,
        float panX,
        float rawSubLevel,
        float prevSubLevelSaved,
        float bassFluxRaw,
        float midFluxRaw,
        float hiFluxRaw,
        Span<LH_EventPacket> outputPackets,
        ref int written,
        ref float hopFrontPeak,
        ref float hopBackPeak)
    {
        float rawScale = settings.AutoGainControl
            ? Math.Clamp(0.24f / MathF.Max(MinAgcFloor, _agcTotalPeak), 1.0f, 3.0f)
            : (settings.ManualGain / 1.5f);

        float eqLow = MathF.Max(settings.SubBandGain, settings.BassBandGain);
        float eqHigh = MathF.Max(settings.MidBandGain, settings.HiBandGain);
        float fluxSub = MathF.Max(0f, rawSubLevel - prevSubLevelSaved);
        float impactScore = (0.70f * bassFluxRaw * settings.BassBandGain
                           + 0.80f * MathF.Max(midFluxRaw, hiFluxRaw) * eqHigh
                           + 0.35f * fluxSub * eqLow) * rawScale;

        if (impactScore > threshold && (hopTimeMs - _lastImpactMs) >= ImpactCooldownMs)
        {
            _lastImpactMs = hopTimeMs;

            float energy = Math.Clamp(impactScore * (1.2f + 1.1f * settings.Sensitivity), 0.16f, 1.0f);
            float baseFreqHz = 75f + 35f * Math.Clamp((midFluxRaw + hiFluxRaw) / (bassFluxRaw + 1e-4f), 0f, 1f);
            float baseDecayMs = 64f + 36f * energy;
            float decayMs = ScaleDecay(baseDecayMs, in settings);

            var (flags, zone) = ResolveEmsFlagsAndZone(in settings, hopTimeMs, energy, panX, allowEms: true);

            if (written < outputPackets.Length)
            {
                outputPackets[written++] = LH_EventPacket.CreateKinetic(
                    position: new Vector3(panX, 0.15f, 1.0f),
                    energy: energy,
                    sharpness: 0.85f,
                    baseFreqHz: baseFreqHz,
                    decayMs: decayMs,
                    spreadRadius: 0.58f,
                    bus: LH_BusID.WeaponRecoil,
                    zone: zone,
                    flags: flags);
                hopFrontPeak = MathF.Max(hopFrontPeak, energy);
            }

            // Wybuchy i uderzenia z prawdziwym sub-basem przenoszą falę uderzeniową również na plecy (Z = -1.0)
            bool hasSubExplosion = (rawSubLevel * rawScale) > threshold * 0.85f &&
                                   rawSubLevel > 0.45f * (_envBassFast + _envMidFast);
            float backEnergy = energy * 0.90f * settings.BackIntensity;
            if (hasSubExplosion && settings.BackIntensity > 0.02f && backEnergy >= 0.08f && written < outputPackets.Length)
            {
                outputPackets[written++] = LH_EventPacket.CreateKinetic(
                    position: new Vector3(panX * 0.70f, -0.10f, -1.0f),
                    energy: MathF.Min(1.0f, backEnergy),
                    sharpness: 0.65f,
                    baseFreqHz: 48f,
                    decayMs: ScaleDecay(baseDecayMs + 15f, in settings),
                    spreadRadius: 0.72f,
                    bus: LH_BusID.Environment,
                    zone: LH_ZoneHint.Torso,
                    flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
                hopBackPeak = MathF.Max(hopBackPeak, MathF.Min(1.0f, backEnergy));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ScaleDecay(float baseMs, in AudioToHapticsSettings settings)
        => Math.Clamp(baseMs * settings.PulseHoldScale, 20f, 220f);

    private void EmitTorsoPair(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        Vector3 frontPos,
        Vector3 backPos,
        float frontEnergy,
        float backScale,
        float sharpness,
        float baseFreqHz,
        float decayMs,
        float spreadRadius,
        LH_BusID bus,
        bool allowEmsOnFront,
        float panX,
        Span<LH_EventPacket> outputPackets,
        ref int written,
        ref float hopFrontPeak,
        ref float hopBackPeak)
    {
        float clampedFront = Math.Clamp(frontEnergy, 0.05f, 1.0f);
        if (written < outputPackets.Length)
        {
            var (flags, zone) = ResolveEmsFlagsAndZone(in settings, hopTimeMs, clampedFront, panX, allowEmsOnFront);
            outputPackets[written++] = LH_EventPacket.CreateKinetic(
                position: frontPos,
                energy: clampedFront,
                sharpness: sharpness,
                baseFreqHz: baseFreqHz,
                decayMs: decayMs,
                spreadRadius: spreadRadius,
                bus: bus,
                zone: zone,
                flags: flags);
            hopFrontPeak = MathF.Max(hopFrontPeak, clampedFront);
        }

        float backEnergy = Math.Clamp(clampedFront * backScale * settings.BackIntensity, 0f, 1.0f);
        if (settings.BackIntensity > 0.02f && backEnergy >= 0.06f && written < outputPackets.Length)
        {
            outputPackets[written++] = LH_EventPacket.CreateKinetic(
                position: backPos,
                energy: backEnergy,
                sharpness: sharpness,
                baseFreqHz: baseFreqHz,
                decayMs: decayMs,
                spreadRadius: spreadRadius,
                bus: bus,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
            hopBackPeak = MathF.Max(hopBackPeak, backEnergy);
        }
    }

    private (LH_Flags Flags, LH_ZoneHint Zone) ResolveEmsFlagsAndZone(
        in AudioToHapticsSettings settings,
        long hopTimeMs,
        float energy,
        float panX,
        bool allowEms)
    {
        if (allowEms &&
            settings.AllowImpactEms &&
            energy >= 0.72f &&
            (hopTimeMs - _lastEmsMs) >= EmsImpactCooldownMs)
        {
            _lastEmsMs = hopTimeMs;
            LH_ZoneHint zone = MathF.Abs(panX) > 0.50f
                ? (panX < 0f ? LH_ZoneHint.ArmLeft : LH_ZoneHint.ArmRight)
                : LH_ZoneHint.Torso;
            return (LH_Flags.ActiveBraking | LH_Flags.PreferEms, zone);
        }

        return (LH_Flags.ActiveBraking | LH_Flags.SuppressEms, LH_ZoneHint.Torso);
    }

    private void ResetHopAccumulators()
    {
        _hopCount = 0;
        _sumSqL = 0f;
        _sumSqR = 0f;
        _sumSqMidTotal = 0f;
        _sumSqSideTotal = 0f;
        _sumSqSubMid = 0f;
        _sumSqSubSide = 0f;
        _sumSqBassMid = 0f;
        _sumSqBassSide = 0f;
        _sumSqMidMid = 0f;
        _sumSqMidSide = 0f;
        _sumSqHiMid = 0f;
        _sumSqHiSide = 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float UpdateAgcPeak(float currentPeak, float observed)
    {
        float target = MathF.Max(MinAgcFloor, observed);
        float next = target > currentPeak
            ? currentPeak + 0.25f * (target - currentPeak)
            : currentPeak * 0.9965f;
        return MathF.Max(MinAgcFloor, next);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DecayLevel(float current, float factor)
    {
        float d = current * factor;
        return d < 0.002f ? 0f : d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float UpdateEnvelope(float current, float input, float attackAlpha, float decayAlpha)
    {
        float alpha = input >= current ? attackAlpha : decayAlpha;
        return current + alpha * (input - current);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSteadyLowLeakOnly(float vocalGuard, float rawSubLevel, float rawBassLevel)
        => vocalGuard < 0.5f && rawSubLevel < 0.04f && rawBassLevel < 0.09f;

    private static float ComputeOnePoleAlpha(int sampleRate, float tauMs)
    {
        if (tauMs <= 0.05f) return 1.0f;
        return 1.0f - MathF.Exp(-1.0f / (sampleRate * (tauMs * 0.001f)));
    }
}
