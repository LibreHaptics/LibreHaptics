// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Wirtualny serwer OWO UDP (domyślnie port 54020 + opcjonalny discovery 54010).
/// Odbiera GameAuth oraz ciągi .owo, mapując mięśnie 0–9 (reguła parzystości: parzyste = Prawa, nieparzyste = Lewa)
/// oraz kwadranty (_FL, _FR, _BL, _BR) na warstwy EMS w przestrzeni TCS.
/// </summary>
public sealed class VirtualOwoServer : IDisposable
{
    public const int DefaultPort = 54020;
    public const int DefaultDiscoveryPort = 54010;

    private readonly LoomLiteEngine _engine;
    private readonly int _listenPort;
    private readonly int? _discoveryPort;
    private UdpClient? _udpClient;
    private UdpClient? _discoveryClient;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _discoveryTask;
    private bool _disposed;

    public int BoundPort { get; private set; }
    public int? BoundDiscoveryPort { get; private set; }
    public long ReceivedMessageCount { get; private set; }
    public int AuthCount { get; private set; }

    public VirtualOwoServer(
        LoomLiteEngine engine,
        int listenPort = DefaultPort,
        int? discoveryPort = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _listenPort = listenPort;
        _discoveryPort = discoveryPort;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cts != null) return;

        try
        {
            _cts = new CancellationTokenSource();
            _udpClient = CreateReusableUdpClient(IPAddress.Loopback, _listenPort);
            BoundPort = ((IPEndPoint)_udpClient.Client.LocalEndPoint!).Port;
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_udpClient, _cts.Token, isDiscovery: false));

            if (_discoveryPort.HasValue)
            {
                _discoveryClient = CreateReusableUdpClient(IPAddress.Any, _discoveryPort.Value);
                BoundDiscoveryPort = ((IPEndPoint)_discoveryClient.Client.LocalEndPoint!).Port;
                _discoveryTask = Task.Run(() => ReceiveLoopAsync(_discoveryClient, _cts.Token, isDiscovery: true));
            }
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private static UdpClient CreateReusableUdpClient(IPAddress address, int port)
    {
        var client = new UdpClient(address.AddressFamily);
        try
        {
            PacketBatchDispatcher.DisableWindowsUdpConnReset(client.Client);
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(address, port));
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationToken ct, bool isDiscovery)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                string message = Encoding.UTF8.GetString(result.Buffer);
                if (isDiscovery)
                {
                    if (message.Contains("DISCOVER", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] reply = Encoding.UTF8.GetBytes($"OWO_VIRTUAL:{BoundPort}");
                        await client.SendAsync(reply, reply.Length, result.RemoteEndPoint).ConfigureAwait(false);
                    }
                    continue;
                }

                string? response = ProcessMessage(message);
                if (!string.IsNullOrEmpty(response))
                {
                    byte[] respBytes = Encoding.UTF8.GetBytes(response);
                    await client.SendAsync(respBytes, respBytes.Length, result.RemoteEndPoint).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Izolacja błędów sieciowych od głównego silnika
            }
        }
    }

    /// <summary>
    /// Przetwarza wiadomość tekstową protokołu OWO (GameAuth lub sensację .owo).
    /// </summary>
    public string? ProcessMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        ReceivedMessageCount++;

        string trimmed = message.Trim();

        // 1. Ping (lokalny handshake klienta NuGet OWO na 127.0.0.1)
        if (string.Equals(trimmed, "ping", StringComparison.OrdinalIgnoreCase))
        {
            return "pong";
        }

        // 2. GameAuth
        if (trimmed.StartsWith("GameAuth", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("okay", StringComparison.OrdinalIgnoreCase))
        {
            AuthCount++;
            return "CONNECTED";
        }

        // 3. Stop
        if (string.Equals(trimmed, "STOP", StringComparison.OrdinalIgnoreCase))
        {
            _engine.StopAllVoices();
            return "STOPPED";
        }

        // 4. Parsowanie formatu OWO: id~Name~segments~preset~category (z opóźnieniami segmentów &)
        string? sourceKey = ExtractSensationName(trimmed);
        var scheduled = ParseOwoPayloadToScheduledPackets(trimmed);
        foreach (var (packet, ems, startDelayMs) in scheduled)
        {
            _engine.EnqueuePacket(in packet, ems, startDelayMs, sourceKey);
        }

        return null;
    }

    private static string? ExtractSensationName(string payload)
    {
        string[] parts = payload.Split('~');
        return parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1])
            ? parts[1].Trim()
            : payload.Trim();
    }

    /// <summary>
    /// Parsuje ciąg .owo na pakiety LH_EventPacket wraz z parametrami EMS w TCS (wstecznie kompatybilne).
    /// Obsługuje mięśnie 0–9 (parzyste = Prawa strona, nieparzyste = Lewa strona) oraz kwadranty _FL/_FR/_BL/_BR.
    /// </summary>
    public static List<(LH_EventPacket Packet, EmsFrameParameters Ems)> ParseOwoPayloadToPackets(string payload)
    {
        var scheduled = ParseOwoPayloadToScheduledPackets(payload);
        var list = new List<(LH_EventPacket, EmsFrameParameters)>(scheduled.Count);
        foreach (var (pkt, ems, _) in scheduled)
        {
            list.Add((pkt, ems));
        }
        return list;
    }

    /// <summary>
    /// Parsuje ciąg .owo na zaplanowane pakiety z opóźnieniem startu <c>StartDelayMs</c> dla wieloetapowych
    /// sensacji rozdzielonych znakiem <c>&amp;</c> (pole <c>n5</c> w ms lub kaskadowe kolejkowanie po czasie poprzedniego segmentu).
    /// </summary>
    public static List<(LH_EventPacket Packet, EmsFrameParameters Ems, double StartDelayMs)> ParseOwoPayloadToScheduledPackets(string payload)
    {
        var results = new List<(LH_EventPacket, EmsFrameParameters, double)>();
        if (string.IsNullOrWhiteSpace(payload)) return results;

        // Format pełny: id~Name~n1,n2,n3,n4,n5,n6|muscleId%pct,...~preset~category
        string[] tildeParts = payload.Split('~');
        if (tildeParts.Length >= 3)
        {
            string name = tildeParts[1].Trim();
            string segmentsPart = tildeParts[2].Trim();

            double cumulativeDelayMs = 0.0;
            double prevDurationMs = 0.0;
            int segIndex = 0;

            foreach (string segment in segmentsPart.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] segSplit = segment.Split('|');
                float[] nums = ParseNumbers(segSplit[0]);

                float freq = nums.Length > 0 ? Math.Clamp(nums[0], 1f, 150f) : 100f;
                float durationMs = nums.Length > 1 ? Math.Clamp(nums[1] * 100f, 20f, 2000f) : 120f;
                float intensityPct = nums.Length > 2 ? Math.Clamp(nums[2], 0f, 100f) : 70f;
                float rampMs = nums.Length > 3 ? Math.Clamp(nums[3], 0f, 500f) : 10f;
                double explicitDelayMs = nums.Length > 4 ? Math.Max(0.0, nums[4]) : 0.0;

                if (segIndex == 0)
                {
                    cumulativeDelayMs = explicitDelayMs;
                }
                else
                {
                    cumulativeDelayMs += explicitDelayMs > 0.0 ? explicitDelayMs : prevDurationMs;
                }

                if (segSplit.Length > 1 && !string.IsNullOrWhiteSpace(segSplit[1]))
                {
                    foreach (string muscleToken in segSplit[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] mp = muscleToken.Split('%');
                        if (int.TryParse(mp[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int muscleId))
                        {
                            float musclePct = mp.Length > 1 &&
                                float.TryParse(mp[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float p) &&
                                float.IsFinite(p)
                                ? Math.Clamp(p, 0f, 100f)
                                : 100f;

                            var (pos, zone) = MapOwoMuscleWithParity(muscleId);
                            float energy = Math.Clamp((intensityPct / 100f) * (musclePct / 100f), 0f, 1.5f);
                            float sharpness = Math.Clamp(1.0f - (rampMs / 500f), 0.1f, 1.0f);

                            var pkt = LH_EventPacket.CreateKinetic(
                                pos.ToSystemVector3(),
                                energy,
                                sharpness,
                                freq,
                                durationMs,
                                spreadRadius: 0.20f,
                                bus: LH_BusID.CriticalImpact,
                                zone: zone);

                            var ems = new EmsFrameParameters(
                                MaxCurrentMa: energy * 60f,
                                FrequencyHz: freq,
                                PulseWidthUs: 240f,
                                Enabled: energy > 0.01f);

                            results.Add((pkt, ems, cumulativeDelayMs));
                        }
                    }
                }
                else
                {
                    // Brak listy mięśni — sprawdzamy sufiksy kwadrantów (_FL, _FR, _BL, _BR) w nazwie
                    var (pos, zone) = ResolveQuadrantOrName(name);
                    float energy = Math.Clamp(intensityPct / 100f, 0f, 1.5f);
                    var pkt = LH_EventPacket.CreateKinetic(pos.ToSystemVector3(), energy, 0.7f, freq, durationMs, 0.30f, LH_BusID.CriticalImpact, zone);
                    var ems = new EmsFrameParameters(energy * 60f, freq, 240f, energy > 0.01f);
                    results.Add((pkt, ems, cumulativeDelayMs));
                }

                prevDurationMs = durationMs;
                segIndex++;
            }

            if (results.Count > 0) return results;
        }

        // Format uproszczony z nazwą lub kwadrantem (np. "Hit_FL" lub "Sensation_BR")
        var (fallbackPos, fallbackZone) = ResolveQuadrantOrName(payload);
        var fallbackPkt = SemanticAnalyzer.SynthesizePacket(payload);
        fallbackPkt.EntryPosition = fallbackPos.ToSystemVector3();
        fallbackPkt.zone_hint = fallbackZone;
        var fallbackEms = new EmsFrameParameters(fallbackPkt.energy * 50f, Math.Clamp(fallbackPkt.base_freq_hz, 1f, 150f), 200f, true);
        results.Add((fallbackPkt, fallbackEms, 0.0));
        return results;
    }

    /// <summary>
    /// Mapuje indeks mięśnia OWO (0–9) do TCS z zachowaniem reguły parzystości
    /// (parzyste = prawa strona X &gt; 0, nieparzyste = lewa strona X &lt; 0).
    /// </summary>
    public static (TcsVector3 Position, LH_ZoneHint Zone) MapOwoMuscleWithParity(int muscleId)
    {
        var (pos, zone) = TcsCoordinateSystem.GetOwoMuscleCoordinates(muscleId);
        // Weryfikacja parzystości z dokumentacji: parzyste = Prawa (X > 0), nieparzyste = Lewa (X < 0)
        bool isRightSide = (muscleId % 2) == 0;
        float absX = MathF.Abs(pos.X);
        float correctedX = isRightSide ? absX : -absX;
        return (new TcsVector3(correctedX, pos.Y, pos.Z), zone);
    }

    /// <summary>
    /// Mapuje kwadranty (_FL, _FR, _BL, _BR) lub nazwę tekstową na współrzędne TCS.
    /// </summary>
    public static (TcsVector3 Position, LH_ZoneHint Zone) ResolveQuadrantOrName(string name)
    {
        if (name.Contains("_FL", StringComparison.OrdinalIgnoreCase))
            return (new TcsVector3(-0.5f, 0.2f, 1.0f), LH_ZoneHint.Torso);
        if (name.Contains("_FR", StringComparison.OrdinalIgnoreCase))
            return (new TcsVector3(0.5f, 0.2f, 1.0f), LH_ZoneHint.Torso);
        if (name.Contains("_BL", StringComparison.OrdinalIgnoreCase))
            return (new TcsVector3(-0.5f, 0.2f, -1.0f), LH_ZoneHint.Torso);
        if (name.Contains("_BR", StringComparison.OrdinalIgnoreCase))
            return (new TcsVector3(0.5f, 0.2f, -1.0f), LH_ZoneHint.Torso);

        var pkt = SemanticAnalyzer.SynthesizePacket(name);
        return (new TcsVector3(pkt.entry_pos_x, pkt.entry_pos_y, pkt.entry_pos_z), pkt.zone_hint);
    }

    private static float[] ParseNumbers(string raw)
    {
        string[] parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<float>(parts.Length);
        foreach (var p in parts)
        {
            if (float.TryParse(p.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float val) &&
                float.IsFinite(val))
            {
                list.Add(val);
            }
        }
        return list.ToArray();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _udpClient?.Dispose();
        _discoveryClient?.Dispose();
        _udpClient = null;
        _discoveryClient = null;
        try { _receiveTask?.Wait(300); } catch { }
        try { _discoveryTask?.Wait(300); } catch { }
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
