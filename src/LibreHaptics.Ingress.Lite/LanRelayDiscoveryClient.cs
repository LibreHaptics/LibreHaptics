// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// UDP broadcast discovery client that locates active <see cref="LanRelayReceiver"/> hosts on the local LAN.
/// </summary>
public static class LanRelayDiscoveryClient
{
    public static async Task<List<DiscoveredRelayHost>> DiscoverAsync(
        int discoveryPort = LanRelayProtocol.DefaultDiscoveryPort,
        int timeoutMs = 1200,
        IEnumerable<IPAddress>? explicitProbeTargets = null,
        CancellationToken ct = default)
    {
        int clampedTimeout = Math.Clamp(timeoutMs, 200, 5000);
        int clampedPort = discoveryPort is > 0 and <= 65535 ? discoveryPort : LanRelayProtocol.DefaultDiscoveryPort;
        uint nonce = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

        var targets = explicitProbeTargets != null
            ? explicitProbeTargets.Where(t => t != null).Distinct().ToList()
            : LanNetworkHelper.GetDirectedBroadcastAddresses().ToList();

        var found = new Dictionary<(string Ip, int Port), DiscoveredRelayHost>();
        using var client = new UdpClient(AddressFamily.InterNetwork);
        PacketBatchDispatcher.DisableWindowsUdpConnReset(client.Client);
        client.EnableBroadcast = true;
        client.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        ushort replyPort = (ushort)((IPEndPoint)client.Client.LocalEndPoint!).Port;

        byte[] probeBytes = new byte[LanRelayProtocol.MaxPacketBytes];
        int probeLen = LanRelayProtocol.EncodeDiscoveryProbe(probeBytes, nonce, replyPort);

        var sw = Stopwatch.StartNew();
        await SendProbesAsync(client, probeBytes, probeLen, targets, clampedPort).ConfigureAwait(false);
        bool sentSecondProbe = false;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(clampedTimeout);

        while (!linkedCts.IsCancellationRequested)
        {
            if (!sentSecondProbe && sw.ElapsedMilliseconds >= 350)
            {
                sentSecondProbe = true;
                await SendProbesAsync(client, probeBytes, probeLen, targets, clampedPort).ConfigureAwait(false);
            }

            try
            {
                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
                if (!sentSecondProbe)
                {
                    int waitMs = Math.Max(20, 350 - (int)sw.ElapsedMilliseconds);
                    stepCts.CancelAfter(waitMs);
                }

                var result = await client.ReceiveAsync(stepCts.Token).ConfigureAwait(false);
                if (!LanNetworkHelper.IsAllowedLanAddress(result.RemoteEndPoint.Address))
                    continue;

                if (!TryDecodeAnnounceDatagram(result.Buffer, out var announce))
                    continue;

                if (announce.Nonce != nonce || announce.RelayPort == 0)
                    continue;

                string ipText = result.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                    ? result.RemoteEndPoint.Address.MapToIPv4().ToString()
                    : result.RemoteEndPoint.Address.ToString();

                var key = (ipText, (int)announce.RelayPort);
                if (!found.ContainsKey(key))
                {
                    found[key] = new DiscoveredRelayHost(
                        IpAddress: ipText,
                        Port: announce.RelayPort,
                        DeviceName: string.IsNullOrWhiteSpace(announce.DeviceName) ? ipText : announce.DeviceName,
                        ConnectedDevicesSummary: announce.ConnectedDevicesSummary,
                        IsQuest: announce.IsQuest,
                        PinRequired: announce.PinRequired,
                        RttMs: Math.Round(sw.Elapsed.TotalMilliseconds, 1));
                }
            }
            catch (OperationCanceledException)
            {
                if (linkedCts.IsCancellationRequested)
                    break;
            }
            catch
            {
                break;
            }
        }

        return found.Values
            .OrderByDescending(h => h.IsQuest)
            .ThenBy(h => h.RttMs)
            .ThenBy(h => h.IpAddress, StringComparer.Ordinal)
            .ToList();
    }

    private static bool TryDecodeAnnounceDatagram(byte[] datagram, out LanRelayDiscoveryAnnounceMessage announce)
    {
        announce = default;
        if (!LanRelayProtocol.TryDecodeHeader(datagram, out var msgType, out byte flags, out _, out var payload))
            return false;

        return msgType == LanRelayMessageType.DiscoveryAnnounce &&
               LanRelayProtocol.TryDecodeDiscoveryAnnounce(flags, payload, out announce);
    }

    private static async Task SendProbesAsync(
        UdpClient client,
        byte[] probeBytes,
        int probeLen,
        IReadOnlyList<IPAddress> targets,
        int discoveryPort)
    {
        for (int i = 0; i < targets.Count; i++)
        {
            try
            {
                await client.SendAsync(probeBytes.AsMemory(0, probeLen), new IPEndPoint(targets[i], discoveryPort)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
