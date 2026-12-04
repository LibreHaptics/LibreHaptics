using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class AdaptiveLoomClockTests
{
    [Fact]
    public void Clock_Transitions_Idle_To_Combat_To_Normal_To_Idle()
    {
        using var clock = new AdaptiveLoomClock(combatHoldMs: 100.0, idleTimeoutMs: 250.0);

        Assert.Equal(LoomClockMode.Idle, clock.CurrentMode);
        Assert.Equal(0, clock.CurrentFrequencyHz);

        // Ostre uderzenie na szynie CriticalImpact budzi zegar do trybu walki 500 Hz
        clock.NotifyEvent(LH_BusID.CriticalImpact, 0.9f);
        Assert.Equal(LoomClockMode.Combat, clock.CurrentMode);
        Assert.Equal(500, clock.CurrentFrequencyHz);
        Assert.Equal(2.0, clock.CurrentTickIntervalMs);

        // Po upływie combatHoldMs zegar schodzi do Normal (250 Hz)
        clock.AdvanceTime(110.0, hasActiveVoices: true);
        Assert.Equal(LoomClockMode.Normal, clock.CurrentMode);
        Assert.Equal(250, clock.CurrentFrequencyHz);
        Assert.Equal(4.0, clock.CurrentTickIntervalMs);

        // Gdy głosy zgasną i minie idleTimeoutMs, zegar zasypia (0 Hz)
        clock.AdvanceTime(260.0, hasActiveVoices: false);
        Assert.Equal(LoomClockMode.Idle, clock.CurrentMode);
        Assert.Equal(0, clock.CurrentFrequencyHz);
    }

    [Fact]
    public void Clock_BackgroundThread_WakesFromIdleAndReturnsToIdle()
    {
        using var clock = new AdaptiveLoomClock(combatHoldMs: 40.0, idleTimeoutMs: 80.0);
        int tickCount = 0;

        clock.Start(_ =>
        {
            Interlocked.Increment(ref tickCount);
            return false;
        });

        Thread.Sleep(30);
        Assert.Equal(0, tickCount);
        Assert.Equal(LoomClockMode.Idle, clock.CurrentMode);

        clock.NotifyEvent(LH_BusID.CriticalImpact, 0.95f);

        bool returnedToIdle = SpinWait.SpinUntil(() => tickCount > 0 && clock.CurrentMode == LoomClockMode.Idle, 1500);
        clock.Stop();

        Assert.True(tickCount > 0);
        Assert.True(returnedToIdle);
    }

    [Fact]
    public void Clock_SupportsConfigurableNormalAndCombatFrequencies_LiveUpdate()
    {
        using var clock = new AdaptiveLoomClock(combatHoldMs: 100.0, idleTimeoutMs: 250.0, normalFrequencyHz: 125, combatFrequencyHz: 250);

        Assert.Equal(125, clock.NormalFrequencyHz);
        Assert.Equal(250, clock.CombatFrequencyHz);

        clock.NotifyEvent(LH_BusID.CriticalImpact, 0.9f);
        Assert.Equal(LoomClockMode.Combat, clock.CurrentMode);
        Assert.Equal(250, clock.CurrentFrequencyHz);
        Assert.Equal(4.0, clock.CurrentTickIntervalMs, 3);

        // Zmiana częstotliwości w locie (Combat zawsze >= Normal)
        clock.SetFrequencies(normalFrequencyHz: 200, combatFrequencyHz: 100);
        Assert.Equal(200, clock.NormalFrequencyHz);
        Assert.Equal(200, clock.CombatFrequencyHz);
        Assert.Equal(200, clock.CurrentFrequencyHz);

        clock.SetFrequencies(normalFrequencyHz: 250, combatFrequencyHz: 1000);
        Assert.Equal(1000, clock.CurrentFrequencyHz);
        Assert.Equal(1.0, clock.CurrentTickIntervalMs, 3);
    }
}
