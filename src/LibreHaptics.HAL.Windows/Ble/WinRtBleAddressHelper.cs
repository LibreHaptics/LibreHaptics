// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Globalization;
using System.Text;

namespace LibreHaptics.HAL.Windows.Ble;

/// <summary>
/// Helpers for converting between standard colon-delimited BLE MAC strings (<c>AA:BB:CC:DD:EE:FF</c>)
/// and 48-bit Windows Bluetooth unsigned 64-bit addresses.
/// </summary>
public static class WinRtBleAddressHelper
{
    public static bool TryParseMacAddress(string? addressText, out ulong bluetoothAddress)
    {
        bluetoothAddress = 0;
        if (string.IsNullOrWhiteSpace(addressText))
            return false;

        Span<char> hexDigits = stackalloc char[12];
        int count = 0;

        foreach (char c in addressText.Trim())
        {
            if (c is ':' or '-' or ' ')
                continue;

            bool isHex = (c >= '0' && c <= '9') ||
                         (c >= 'a' && c <= 'f') ||
                         (c >= 'A' && c <= 'F');
            if (!isHex || count >= 12)
                return false;

            hexDigits[count++] = c;
        }

        if (count != 12)
            return false;

        return ulong.TryParse(hexDigits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bluetoothAddress)
            && bluetoothAddress != 0;
    }

    public static string FormatMacAddress(ulong bluetoothAddress)
    {
        Span<char> chars = stackalloc char[17];
        int pos = 0;
        for (int shift = 40; shift >= 0; shift -= 8)
        {
            byte b = (byte)((bluetoothAddress >> shift) & 0xFF);
            chars[pos++] = GetHexUpper((b >> 4) & 0xF);
            chars[pos++] = GetHexUpper(b & 0xF);
            if (shift > 0)
                chars[pos++] = ':';
        }
        return new string(chars);
    }

    private static char GetHexUpper(int nibble) =>
        (char)(nibble < 10 ? ('0' + nibble) : ('A' + (nibble - 10)));
}
