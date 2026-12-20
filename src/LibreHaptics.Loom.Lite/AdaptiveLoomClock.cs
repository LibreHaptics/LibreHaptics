// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Tryb pracy zegara adaptacyjnego Loom Lite (kompromis między responsywnością a zużyciem baterii).
/// </summary>
public enum LoomClockMode : byte
{
    /// <summary>Tryb spoczynku (0 Hz / 0% CPU) — wątek uśpiony na ManualResetEventSlim.</summary>
    Idle = 0,

    /// <summary>Tryb normalny (250 Hz / 4 ms) — wibracje tła i efekty ciągłe.</summary>
    Normal = 1,

    /// <summary>Tryb walki (500 Hz / 2 ms) — ostre transjenty na szynach CriticalImpact / WeaponRecoil.</summary>
    Combat = 2
}

/// <summary>
/// Adaptacyjny zegar DSP dla Loom Lite:
/// 0 Hz w spoczynku (0% CPU), konfigurowalne taktowanie Normal (domyślnie 250 Hz) i Combat (domyślnie 500 Hz).
/// </summary>
public sealed class AdaptiveLoomClock : IDisposable
{
    public const int DefaultNormalFrequencyHz = 250;
    public const int DefaultCombatFrequencyHz = 500;
    public const int MinFrequencyHz = 60;
    public const int MaxFrequencyHz = 1000;

    private readonly ManualResetEventSlim _wakeSignal = new(false);
    private readonly double _combatHoldMs;
    private readonly double _idleTimeoutMs;
    private readonly object _stateLock = new();

    private Thread? _workerThread;
    private volatile bool _running;
    private volatile int _normalFrequencyHz = DefaultNormalFrequencyHz;
    private volatile int _combatFrequencyHz = DefaultCombatFrequencyHz;
    private double _timeSinceCombatTriggerMs;
    private double _timeSinceAnyActivityMs;
    private bool _hasActiveVoices;
    private bool _disposed;

    public LoomClockMode CurrentMode { get; private set; } = LoomClockMode.Idle;
    public int NormalFrequencyHz => _normalFrequencyHz;
    public int CombatFrequencyHz => _combatFrequencyHz;

    public int CurrentFrequencyHz => CurrentMode switch
    {
        LoomClockMode.Combat => _combatFrequencyHz,
        LoomClockMode.Normal => _normalFrequencyHz,
        _ => 0
    };

    public double CurrentTickIntervalMs => CurrentMode switch
    {
        LoomClockMode.Combat => 1000.0 / _combatFrequencyHz,
        LoomClockMode.Normal => 1000.0 / _normalFrequencyHz,
        _ => 0.0
    };

    /// <summary>Zdarzenie wywoływane przy zmianie trybu zegara.</summary>
    public event Action<LoomClockMode>? ModeChanged;

    public AdaptiveLoomClock(
        double combatHoldMs = 200.0,
        double idleTimeoutMs = 500.0,
        int normalFrequencyHz = DefaultNormalFrequencyHz,
        int combatFrequencyHz = DefaultCombatFrequencyHz)
    {
        _combatHoldMs = Math.Max(10.0, combatHoldMs);
        _idleTimeoutMs = Math.Max(20.0, idleTimeoutMs);
        SetFrequencies(normalFrequencyHz, combatFrequencyHz);
    }

    /// <summary>
    /// Aktualizuje częstotliwości taktowania Normal i Combat w locie (zakres 60..1000 Hz, Combat &gt;= Normal).
    /// </summary>
    public void SetFrequencies(int normalFrequencyHz, int combatFrequencyHz)
    {
        int clampedNormal = Math.Clamp(normalFrequencyHz, MinFrequencyHz, MaxFrequencyHz);
        int clampedCombat = Math.Clamp(Math.Max(combatFrequencyHz, clampedNormal), MinFrequencyHz, MaxFrequencyHz);
        lock (_stateLock)
        {
            _normalFrequencyHz = clampedNormal;
            _combatFrequencyHz = clampedCombat;
        }
    }

    /// <summary>
    /// Rejestruje napływ zdarzenia haptycznego i natychmiast wybudza / przyspiesza zegar.
    /// </summary>
    public void NotifyEvent(LH_BusID bus, float intensity)
    {
        if (!float.IsFinite(intensity)) intensity = 0f;

        LoomClockMode? changedTo = null;
        lock (_stateLock)
        {
            if (_disposed) return;

            _timeSinceAnyActivityMs = 0.0;
            bool isSharpTransient = (bus == LH_BusID.CriticalImpact && intensity > 0.15f)
                                 || (bus == LH_BusID.WeaponRecoil && intensity > 0.35f)
                                 || (intensity > 0.5f && (bus == LH_BusID.CriticalImpact || bus == LH_BusID.WeaponRecoil));

            if (isSharpTransient)
            {
                _timeSinceCombatTriggerMs = 0.0;
                if (CurrentMode != LoomClockMode.Combat)
                {
                    CurrentMode = LoomClockMode.Combat;
                    changedTo = CurrentMode;
                }
            }
            else if (CurrentMode == LoomClockMode.Idle)
            {
                CurrentMode = LoomClockMode.Normal;
                changedTo = CurrentMode;
            }

            try { _wakeSignal.Set(); } catch (ObjectDisposedException) { }
        }

        if (changedTo.HasValue)
            ModeChanged?.Invoke(changedTo.Value);
    }

    /// <summary>
    /// Aktualizuje zegar o zadany krok czasowy (w ms) i obsługuje powroty Combat ➔ Normal ➔ Idle.
    /// </summary>
    public LoomClockMode AdvanceTime(double elapsedMs, bool hasActiveVoices)
    {
        LoomClockMode? changedTo = null;
        LoomClockMode modeSnapshot;
        lock (_stateLock)
        {
            if (_disposed) return CurrentMode;

            _hasActiveVoices = hasActiveVoices;

            if (hasActiveVoices)
            {
                _timeSinceAnyActivityMs = 0.0;
            }
            else
            {
                _timeSinceAnyActivityMs += elapsedMs;
            }

            if (CurrentMode == LoomClockMode.Combat)
            {
                _timeSinceCombatTriggerMs += elapsedMs;
                if (_timeSinceCombatTriggerMs >= _combatHoldMs)
                {
                    CurrentMode = LoomClockMode.Normal;
                    changedTo = CurrentMode;
                }
            }

            if (CurrentMode == LoomClockMode.Normal && !hasActiveVoices && _timeSinceAnyActivityMs >= _idleTimeoutMs)
            {
                CurrentMode = LoomClockMode.Idle;
                try { _wakeSignal.Reset(); } catch (ObjectDisposedException) { }
                changedTo = CurrentMode;
            }
            else if (CurrentMode == LoomClockMode.Idle && !hasActiveVoices)
            {
                // Gwarancja spójności: w Idle bez aktywnych głosów sygnał zawsze wyzerowany (brak pętli spin 100% CPU)
                try { _wakeSignal.Reset(); } catch (ObjectDisposedException) { }
            }

            modeSnapshot = CurrentMode;
        }

        if (changedTo.HasValue)
            ModeChanged?.Invoke(changedTo.Value);

        return modeSnapshot;
    }

    /// <summary>
    /// Wymusza natychmiastowe przejście w stan spoczynku (np. po uśpieniu ekranu gogli).
    /// </summary>
    public void ForceIdle()
    {
        bool changed = false;
        lock (_stateLock)
        {
            if (_disposed) return;
            _hasActiveVoices = false;
            if (CurrentMode != LoomClockMode.Idle)
            {
                CurrentMode = LoomClockMode.Idle;
                changed = true;
            }
            try { _wakeSignal.Reset(); } catch (ObjectDisposedException) { }
        }

        if (changed)
            ModeChanged?.Invoke(LoomClockMode.Idle);
    }

    /// <summary>
    /// Uruchamia dedykowany wątek DSP zegara adaptacyjnego.
    /// </summary>
    public void Start(Func<double, bool> onTickCallback)
    {
        ArgumentNullException.ThrowIfNull(onTickCallback);

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running) return;
            _running = true;

            _workerThread = new Thread(() => RunLoop(onTickCallback))
            {
                Name = "LoomLite-AdaptiveDSP",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _workerThread.Start();
        }
    }

    private void RunLoop(Func<double, bool> onTickCallback)
    {
        long lastTicks = Stopwatch.GetTimestamp();
        long nextDeadlineTicks = lastTicks;
        long maxLagTicks = (long)Math.Round(50.0 * Stopwatch.Frequency / 1000.0);

        while (_running)
        {
            if (CurrentMode == LoomClockMode.Idle)
            {
                // 0 Hz / 0% CPU — wątek śpi do momentu wywołania NotifyEvent() lub Stop()
                try
                {
                    _wakeSignal.Wait();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (!_running) break;
                lastTicks = Stopwatch.GetTimestamp();
                nextDeadlineTicks = lastTicks;
            }

            long now = Stopwatch.GetTimestamp();
            double rawElapsedMs = (now - lastTicks) * 1000.0 / Stopwatch.Frequency;
            double nominalMs = CurrentTickIntervalMs > 0.0 ? CurrentTickIntervalMs : 4.0;
            double elapsedMs = rawElapsedMs <= 0.0 ? nominalMs : Math.Clamp(rawElapsedMs, 0.1, 100.0);
            lastTicks = now;

            bool activeVoices;
            try
            {
                activeVoices = onTickCallback(elapsedMs);
            }
            catch
            {
                activeVoices = false;
            }

            AdvanceTime(elapsedMs, activeVoices);

            double targetIntervalMs = CurrentTickIntervalMs;
            if (targetIntervalMs <= 0.0) continue;

            long targetTicks = (long)Math.Round(targetIntervalMs * Stopwatch.Frequency / 1000.0);
            nextDeadlineTicks += targetTicks;

            long afterWork = Stopwatch.GetTimestamp();
            if (afterWork - nextDeadlineTicks > maxLagTicks)
            {
                // Ochrona przed spiralą nadrabiania (catch-up burst) po pauzie OS / GC
                nextDeadlineTicks = afterWork;
            }

            while (_running && CurrentMode != LoomClockMode.Idle)
            {
                long cur = Stopwatch.GetTimestamp();
                double remainingMs = (nextDeadlineTicks - cur) * 1000.0 / Stopwatch.Frequency;
                if (remainingMs <= 0.15)
                    break;

                if (remainingMs >= 1.5)
                {
                    int sleepMs = Math.Max(1, (int)Math.Floor(remainingMs - 0.5));
                    Thread.Sleep(sleepMs);
                }
                else
                {
                    // Bez gorącego busy-spin na baterii Snapdragon XR2: pojedynczy krótki sen OS
                    Thread.Sleep(1);
                    break;
                }
            }
        }
    }

    public void Stop()
    {
        Thread? thread;
        lock (_stateLock)
        {
            _running = false;
            thread = _workerThread;
            _workerThread = null;
            if (!_disposed)
            {
                try { _wakeSignal.Set(); } catch (ObjectDisposedException) { }
            }
        }
        thread?.Join(500);
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            thread = _workerThread;
            _workerThread = null;
            try { _wakeSignal.Set(); } catch (ObjectDisposedException) { }
        }

        bool joined = thread == null || thread.Join(500);
        if (joined)
        {
            try { _wakeSignal.Dispose(); } catch { }
        }
    }
}
