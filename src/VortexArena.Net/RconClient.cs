using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Net;

/// <summary>Outcome of one client-side <c>rcon</c> UDP exchange against a DarkPlaces/VortexArena server.</summary>
public readonly record struct RconSendResult(bool Ok, string Output, string? Error = null);

/// <summary>
/// Godot-free DarkPlaces/VortexArena UDP <c>rcon</c>/<c>srcon</c> client matching <see cref="RconServer"/> and
/// <see cref="RconProtocol"/>. Supports all three DP <c>rcon_secure</c> modes:
/// <list type="bullet">
///   <item><c>0</c> — plaintext <c>rcon &lt;password&gt; &lt;command&gt;</c> (server restricts to localhost).</item>
///   <item><c>1</c> — HMAC-MD4 TIME (<c>srcon HMAC-MD4 TIME ...</c>).</item>
///   <item><c>2</c> — challenge-response (<c>getchallenge</c> → <c>srcon HMAC-MD4 CHALLENGE ...</c>).</item>
/// </list>
/// Never echoes the password in any error or diagnostic message.
/// </summary>
public static class RconClient
{
    public const int DefaultRconPort = 26001;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2.5);
    public static readonly TimeSpan DefaultFollowUpWindow = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Resolve <paramref name="address"/> (<c>host</c>, <c>host:port</c>, or <c>[ipv6]:port</c>) into a UDP
    /// <see cref="IPEndPoint"/>, defaulting to <paramref name="defaultPort"/> when no port is given.
    /// </summary>
    public static bool TryResolveEndpoint(string address, int defaultPort, out IPEndPoint? endpoint, out string? error)
    {
        endpoint = null;
        error = null;
        if (string.IsNullOrWhiteSpace(address))
        {
            error = "rcon: empty target address.";
            return false;
        }

        string trimmed = address.Trim();
        string host;
        int port = defaultPort;

        if (trimmed.StartsWith('['))
        {
            int close = trimmed.IndexOf(']');
            if (close <= 1)
            {
                error = $"rcon: malformed IPv6 address \"{trimmed}\".";
                return false;
            }
            host = trimmed.Substring(1, close - 1);
            if (close + 1 < trimmed.Length)
            {
                if (trimmed[close + 1] != ':'
                    || !int.TryParse(trimmed.AsSpan(close + 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                    || port < 1 || port > 65535)
                {
                    error = $"rcon: invalid port in \"{trimmed}\".";
                    return false;
                }
            }
        }
        else
        {
            int firstColon = trimmed.IndexOf(':');
            int lastColon = trimmed.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
            {
                host = trimmed.Substring(0, firstColon);
                if (!int.TryParse(trimmed.AsSpan(firstColon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                    || port < 1 || port > 65535)
                {
                    error = $"rcon: invalid port in \"{trimmed}\".";
                    return false;
                }
            }
            else
            {
                host = trimmed;
            }
        }

        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            endpoint = new IPEndPoint(ip, port);
            return true;
        }

        try
        {
            IPAddress[] resolved = Dns.GetHostAddresses(host);
            IPAddress? chosen = null;
            foreach (IPAddress candidate in resolved)
            {
                if (candidate.AddressFamily == AddressFamily.InterNetwork)
                {
                    chosen = candidate;
                    break;
                }
                chosen ??= candidate;
            }
            if (chosen is null)
            {
                error = $"rcon: could not resolve host \"{host}\".";
                return false;
            }
            endpoint = new IPEndPoint(chosen, port);
            return true;
        }
        catch (Exception ex)
        {
            error = $"rcon: could not resolve host \"{host}\" ({ex.Message}).";
            return false;
        }
    }

    /// <summary>
    /// Send one rcon command to <paramref name="target"/> and await the server's reply datagram(s). Collects
    /// multi-chunk <c>\xFF\xFF\xFF\xFFn</c> replies arriving within <paramref name="followUpWindow"/>.
    /// </summary>
    public static async Task<RconSendResult> SendAsync(
        IPEndPoint target,
        string password,
        int secureLevel,
        string command,
        TimeSpan? timeout = null,
        TimeSpan? followUpWindow = null,
        Func<long>? unixTime = null,
        CancellationToken ct = default)
    {
        if (target is null)
            return new RconSendResult(false, "", "rcon: no target endpoint.");
        if (string.IsNullOrEmpty(password))
            return new RconSendResult(false, "", "rcon: rcon_password is not set.");
        if (string.IsNullOrWhiteSpace(command))
            return new RconSendResult(false, "", "usage: rcon <command>");

        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        TimeSpan effectiveFollowUp = followUpWindow ?? DefaultFollowUpWindow;
        Func<long> clock = unixTime ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        try
        {
            using var udp = new UdpClient(target.AddressFamily);
            udp.Connect(target);

            byte[] packet;
            if (secureLevel <= 0)
            {
                packet = RconProtocol.BuildInsecureRequest(password, command);
            }
            else if (secureLevel == 1)
            {
                packet = RconProtocol.BuildTimeRequest(password, clock(), command);
            }
            else
            {
                byte[] getChallenge = RconProtocol.BuildGetChallenge();
                await udp.SendAsync(getChallenge, getChallenge.Length).ConfigureAwait(false);

                string? challenge = await ReceiveChallengeAsync(udp, effectiveTimeout, ct).ConfigureAwait(false);
                if (challenge is null)
                    return new RconSendResult(false, "", $"rcon: timed out waiting for challenge from {target}.");
                packet = RconProtocol.BuildChallengeRequest(password, challenge, command);
            }

            await udp.SendAsync(packet, packet.Length).ConfigureAwait(false);

            var sb = new StringBuilder();
            bool gotAny = false;
            DateTime deadline = DateTime.UtcNow + effectiveTimeout;

            while (true)
            {
                TimeSpan remaining = gotAny
                    ? MinTimeSpan(effectiveFollowUp, deadline - DateTime.UtcNow)
                    : deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    break;

                byte[]? datagram = await ReceiveWithTimeoutAsync(udp, remaining, ct).ConfigureAwait(false);
                if (datagram is null)
                    break;

                if (RconProtocol.TryParseResponse(datagram, out string chunk))
                {
                    sb.Append(chunk);
                    gotAny = true;
                    if (effectiveFollowUp <= TimeSpan.Zero)
                        break;
                }
            }

            if (!gotAny)
                return new RconSendResult(false, "", $"rcon: timed out waiting for reply from {target}.");

            return new RconSendResult(true, sb.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new RconSendResult(false, "", "rcon: cancelled.");
        }
        catch (Exception ex)
        {
            return new RconSendResult(false, "", $"rcon: {ex.Message}");
        }
    }

    private static async Task<string?> ReceiveChallengeAsync(UdpClient udp, TimeSpan timeout, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return null;

            byte[]? datagram = await ReceiveWithTimeoutAsync(udp, remaining, ct).ConfigureAwait(false);
            if (datagram is null)
                return null;

            if (RconProtocol.TryParseChallengeReply(datagram, out string token))
                return token;
        }
    }

    private static async Task<byte[]?> ReceiveWithTimeoutAsync(UdpClient udp, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            UdpReceiveResult res = await udp.ReceiveAsync(linked.Token).ConfigureAwait(false);
            return res.Buffer;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset)
        {
            return null;
        }
    }

    private static TimeSpan MinTimeSpan(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
