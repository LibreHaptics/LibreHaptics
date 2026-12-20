// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;

namespace LibreHaptics.Common.ABI
{
    /// <summary>
    /// Identyfikator szyny miksera haptycznego (Loom Mixer Bus).
    /// </summary>
    public enum LH_BusID : byte
    {
        /// <summary>
        /// Bezpośrednie obrażenia, ciosy, rany postrzałowe. Absolutny priorytet, ducking pozostałych szyn.
        /// </summary>
        CriticalImpact = 0,

        /// <summary>
        /// Odrzut broni, przeładowanie, naciąg cięciwy. Miksowane addytywnie z limiterem nasycenia.
        /// </summary>
        WeaponRecoil = 1,

        /// <summary>
        /// Fale uderzeniowe, wstrząsy podłoża, wiatr, deszcz, woda. Podlega wyciszaniu (ducking).
        /// </summary>
        Environment = 2,

        /// <summary>
        /// Puls serca, zadyszka, dławienie, hipotermia. Stała pętla tła o niskim priorytecie.
        /// </summary>
        PlayerVitals = 3,

        /// <summary>
        /// Potwierdzenia interfejsu, ekwipunek, haptyka dłoni, odsłuch roboczy w Creatorze.
        /// </summary>
        UiFeedback = 4
    }

    /// <summary>
    /// Typ ładunku danych w pakiecie LH.
    /// </summary>
    public enum LH_PayloadType : byte
    {
        /// <summary>
        /// Tor A: Parametryczna synteza fali (ADSR, Glide, Sharpness, WaveShape).
        /// </summary>
        Parametric = 0,

        /// <summary>
        /// Tor B: Bezpośredni strumień PCM (Direct VCM).
        /// </summary>
        PcmStream = 1,

        /// <summary>
        /// Dyskretny wyzwalacz wzorca legacy.
        /// </summary>
        Legacy = 2,

        /// <summary>
        /// Ramka kontrolna (64 B): zmiana aktywnej gry (SetActiveGame) lub zatrzymanie po hashu (StopByHash).
        /// </summary>
        Control = 3
    }

    /// <summary>
    /// Kod operacji w ramce kontrolnej (<see cref="LH_PayloadType.Control"/>, bajt 0x24).
    /// </summary>
    public enum LH_ControlOp : byte
    {
        None = 0,
        SetActiveGame = 1,
        StopByHash = 2
    }

    /// <summary>
    /// Sugestia strefy anatomicznej ciała gracza w układzie TCS.
    /// </summary>
    public enum LH_ZoneHint : byte
    {
        /// <summary>
        /// Standardowa strefa klatki i pleców (X, Y, Z in [-1.0 .. 1.0]).
        /// </summary>
        Torso = 0,

        /// <summary>
        /// Opaska na głowę / gogle VR (Y > 1.0, np. Y = 1.4).
        /// </summary>
        Head = 1,

        /// <summary>
        /// Ramię / przedramię lewe (X &lt; -1.0).
        /// </summary>
        ArmLeft = 2,

        /// <summary>
        /// Ramię / przedramię prawe (X > 1.0).
        /// </summary>
        ArmRight = 3,

        /// <summary>
        /// Dłoń / kontroler lewy (|X| &gt;= 1.8).
        /// </summary>
        HandLeft = 4,

        /// <summary>
        /// Dłoń / kontroler prawy / kolba broni (|X| &gt;= 1.8).
        /// </summary>
        HandRight = 5,

        /// <summary>
        /// Stopy / podłoga wibracyjna (Y &lt; -1.0).
        /// </summary>
        Feet = 6
    }

    /// <summary>
    /// Maska modyfikatorów bitowych pakietu zdarzenia LH.
    /// </summary>
    [Flags]
    public enum LH_Flags : ushort
    {
        None = 0,

        /// <summary>
        /// Wymuszenie hamowania przeciwfazą (180 stopni) na końcu impulsu dla cewek VCM/LRA.
        /// </summary>
        ActiveBraking = 1 << 0,

        /// <summary>
        /// Obejście mechanizmu duckingu i kompresji (zdarzenie krytyczne / preview UI).
        /// </summary>
        BypassLimiter = 1 << 1,

        /// <summary>
        /// Flaga penetracji pocisku (włącza odczyt wektora wylotowego exit_dir i głębokości).
        /// </summary>
        Penetration = 1 << 2,

        /// <summary>
        /// Wymuszenie przekierowania uderzenia na moduł głowy (Headshot).
        /// </summary>
        Headshot = 1 << 3,

        /// <summary>
        /// Jawna zgoda/preferencja na EMS na sprzęcie hybrydowym/EMS (ABI v1.1, 0x0010).
        /// </summary>
        PreferEms = 1 << 4,

        /// <summary>
        /// Jawny zakaz EMS — wyłącznie wibracja/kinetyka (ABI v1.1, 0x0020).
        /// </summary>
        SuppressEms = 1 << 5,

        /// <summary>
        /// Zastępuje aktywny głos o tym samym effect_hash zamiast nakładać kolejną kopię addytywnie (0x0040).
        /// </summary>
        ReplaceByHash = 1 << 6,

        /// <summary>
        /// Natychmiast zatrzymuje aktywne i oczekujące głosy o podanym effect_hash (0x0080).
        /// </summary>
        StopByHash = 1 << 7,

        /// <summary>
        /// Oznacza klatkę efektu ciągłego (aktywuje ochronę 100 ms Watchdog dla pakietów Parametric, 0x0100).
        /// </summary>
        Sustained = 1 << 8,

        /// <summary>
        /// Jawny zakaz wibracji torsu na sprzęcie hybrydowym Vibro+EMS — wyłącznie EMS (0x0200).
        /// </summary>
        SuppressVibro = 1 << 9
    }

    /// <summary>
    /// Kształt fali bazowej dla syntezy haptycznej.
    /// </summary>
    public enum LH_WaveShape : byte
    {
        /// <summary>
        /// Sinusoidalna czysta fala (0).
        /// </summary>
        Sine = 0,

        /// <summary>
        /// Szorstka fala trójkątna (1).
        /// </summary>
        Triangle = 1,

        /// <summary>
        /// Twardy impuls prostokątny (2).
        /// </summary>
        Square = 2,

        /// <summary>
        /// Szum szerokopasmowy wybuchu (3).
        /// </summary>
        Noise = 3,

        /// <summary>
        /// Pojedynczy impuls igłowy (4).
        /// </summary>
        Impulse = 4
    }
}
