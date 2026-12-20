// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Text;

namespace LibreHaptics.Common.ABI
{
    /// <summary>
    /// Kanoniczny 32-bitowy generator hashu FNV-1a (ASCII lowercase) dla pola <see cref="LH_EventPacket.effect_hash"/>
    /// i identyfikatorów zasobów LHFX (<c>metadata.id</c>). Zgodny 1:1 z <c>lh_fnv1a_hash</c> w C/Java/Lua oraz <c>LhfxAssetRegistry</c> w PlayerLite.
    /// Wektory kontrolne: <c>"Flashlight" -> 0xE7060113</c>, <c>"Shotgun2x" -> 0x850757E7</c>.
    /// </summary>
    public static class LH_EffectHash
    {
        public const uint FnvOffsetBasis = 2166136261u;
        public const uint FnvPrime = 16777619u;

        /// <summary>
        /// Wylicza 32-bitowy hash FNV-1a po bajtach UTF-8 ciągu z konwersją znaków ASCII A..Z na małe litery.
        /// Pusty ciąg lub <c>null</c> zwraca <c>0u</c>.
        /// </summary>
        public static uint ComputeFnv1a32(string? effectId)
        {
            if (string.IsNullOrEmpty(effectId))
                return 0u;

            byte[] utf8 = Encoding.UTF8.GetBytes(effectId);
            uint hash = FnvOffsetBasis;

            for (int i = 0; i < utf8.Length; i++)
            {
                byte b = utf8[i];
                if (b is >= (byte)'A' and <= (byte)'Z')
                {
                    b = (byte)(b + 32);
                }

                hash ^= b;
                hash *= FnvPrime;
            }

            return hash;
        }

        public static string FormatHex(uint hash) => $"0x{hash:X8}";

        public static string ComputeHex(string? effectId) => FormatHex(ComputeFnv1a32(effectId));
    }
}
