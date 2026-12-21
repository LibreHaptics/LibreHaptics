// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Helpers for LAN-only address filtering, pairing PIN generation, local IPv4 discovery,
/// and directed broadcast calculation.
/// </summary>
public static class LanNetworkHelper
{
    public const int MaxPinLength = 16;

    /// <summary>
    /// Trims and caps a pairing PIN to <see cref="MaxPinLength"/> characters.
    /// Returns an empty string when unset or whitespace.
    /// </summary>
    public static string NormalizePin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
            return string.Empty;

        string trimmed = pin.Trim();
        return trimmed.Length > MaxPinLength ? trimmed[..MaxPinLength] : trimmed;
    }

    /// <summary>
    /// Generates a random 4-digit numeric pairing PIN (1000..9999).
    /// </summary>
    public static string GenerateRandomPin()
    {
        return RandomNumberGenerator.GetInt32(1000, 10000).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Returns <c>true</c> only for loopback, RFC1918 private IPv4, IPv4 link-local,
    /// and IPv6 link-local / site-local / unique-local addresses.
    /// </summary>
    public static bool IsAllowedLanAddress(IPAddress? address)
    {
        if (address == null)
            return false;

        IPAddress addr = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(addr))
            return true;

        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!addr.TryWriteBytes(b, out int written) || written != 4)
                return false;

            // 10.0.0.0/8
            if (b[0] == 10)
                return true;

            // 172.16.0.0/12
            if (b[0] == 172 && b[1] is >= 16 and <= 31)
                return true;

            // 192.168.0.0/16
            if (b[0] == 192 && b[1] == 168)
                return true;

            // 169.254.0.0/16 (link-local)
            if (b[0] == 169 && b[1] == 254)
                return true;

            // 127.0.0.0/8 (loopback range)
            if (b[0] == 127)
                return true;

            return false;
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal)
                return true;

            Span<byte> b = stackalloc byte[16];
            if (addr.TryWriteBytes(b, out int written) && written == 16)
            {
                // Unique Local Address fc00::/7
                return (b[0] & 0xFE) == 0xFC;
            }
        }

        return false;
    }

    /// <summary>
    /// Lists local private IPv4 addresses on active non-loopback interfaces,
    /// prioritizing RFC1918 LAN ranges ahead of link-local 169.254.* addresses.
    /// </summary>
    public static IReadOnlyList<string> GetLocalLanIpv4Addresses()
    {
        var preferred = new List<string>();
        var linkLocal = new List<string>();

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                IPInterfaceProperties props;
                try
                {
                    props = ni.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    IPAddress addr = uni.Address;
                    if (addr.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr))
                        continue;

                    if (!IsAllowedLanAddress(addr))
                        continue;

                    string text = addr.ToString();
                    if (text.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        if (!linkLocal.Contains(text, StringComparer.Ordinal))
                            linkLocal.Add(text);
                    }
                    else
                    {
                        if (!preferred.Contains(text, StringComparer.Ordinal))
                            preferred.Add(text);
                    }
                }
            }
        }
        catch
        {
        }

        preferred.AddRange(linkLocal);
        return preferred;
    }

    /// <summary>
    /// Returns the preferred local LAN IPv4 address for display, or <c>127.0.0.1</c> if none is active.
    /// </summary>
    public static string GetPrimaryLocalLanIpv4()
    {
        var list = GetLocalLanIpv4Addresses();
        return list.Count > 0 ? list[0] : IPAddress.Loopback.ToString();
    }

    /// <summary>
    /// Computes directed IPv4 broadcast addresses for active private LAN subnets plus 255.255.255.255.
    /// </summary>
    public static IReadOnlyList<IPAddress> GetDirectedBroadcastAddresses()
    {
        var result = new List<IPAddress>();
        var seen = new HashSet<IPAddress>();

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                IPInterfaceProperties props;
                try
                {
                    props = ni.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    IPAddress ip = uni.Address;
                    IPAddress? mask = uni.IPv4Mask;
                    if (ip.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(ip) ||
                        !IsAllowedLanAddress(ip) ||
                        mask == null ||
                        mask.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    byte[] ipBytes = ip.GetAddressBytes();
                    byte[] maskBytes = mask.GetAddressBytes();
                    if (ipBytes.Length == 4 && maskBytes.Length == 4)
                    {
                        byte[] bcast =
                        [
                            (byte)(ipBytes[0] | ~maskBytes[0]),
                            (byte)(ipBytes[1] | ~maskBytes[1]),
                            (byte)(ipBytes[2] | ~maskBytes[2]),
                            (byte)(ipBytes[3] | ~maskBytes[3])
                        ];
                        var addr = new IPAddress(bcast);
                        if (seen.Add(addr))
                            result.Add(addr);
                    }
                }
            }
        }
        catch
        {
        }

        if (seen.Add(IPAddress.Broadcast))
            result.Add(IPAddress.Broadcast);

        return result;
    }
}
