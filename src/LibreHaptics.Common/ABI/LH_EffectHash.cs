// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Text;

namespace LibreHaptics.Common.ABI
{
    /// <summary>
    /// Canonical 32-bit FNV-1a hash generator (ASCII lowercase) for <see cref="LH_EventPacket.effect_hash"/>
    /// and LHFX asset IDs (<c>metadata.id</c>). Matches <c>lh_fnv1a_hash</c> in C/Java/Lua and <c>LhfxAssetRegistry</c> in PlayerLite 1:1.
    /// Test vectors: <c>"Flashlight" -> 0xE7060113</c>, <c>"Shotgun2x" -> 0x850757E7</c>.
    /// </summary>
    public static class LH_EffectHash
    {
        public const uint FnvOffsetBasis = 2166136261u;
        public const uint FnvPrime = 16777619u;

        /// <summary>
        /// Computes a 32-bit FNV-1a hash over UTF-8 bytes of the string, converting ASCII A..Z to lowercase.
        /// Returns <c>0u</c> for <c>null</c> or empty strings.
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
