using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Server;

/// <summary>
/// Default HTTP / console / file transport for <see cref="PlayerStats.ReportUploader"/> — the C# port of
/// Xonotic's <c>url_multi_fopen(autocvar_g_playerstats_gamereport_uri, FILE_APPEND, ...)</c>
/// (<c>common/playerstats.qc</c>).
///
/// <para>Supports all three <c>g_playerstats_gamereport_uri</c> targets:</para>
/// <list type="bullet">
///   <item><c>"-"</c> — writes the V9 report to the server console/log.</item>
///   <item><c>http://...</c> or <c>https://...</c> — HTTP POST with <c>Content-Type: text/plain; charset=utf-8</c>
///         and optional <c>X-D0-Blind-ID-Detached-Signature</c> header when a server identity signer is wired.</item>
///   <item>A relative file name (no <c>://</c>) — appends the V9 report to that file inside
///         <paramref name="localOutputDirectory"/> when configured.</item>
/// </list>
/// </summary>
public static class PlayerStatsUploader
{
    /// <summary>HTTP header name XonStat checks for a detached <c>d0_blind_id</c> signature.</summary>
    public const string DetachedSignatureHeaderName = "X-D0-Blind-ID-Detached-Signature";

    /// <summary>Default User-Agent matching Xonotic/DarkPlaces server submissions.</summary>
    public const string DefaultUserAgent = "Xonotic VortexArena/1.0";

    /// <summary>Maximum response body bytes read for diagnostic logging on non-2xx responses.</summary>
    public const int MaxErrorBodyReadBytes = 1024;

    /// <summary>Maximum sanitized characters included from a non-2xx response body in logs.</summary>
    public const int MaxErrorBodyLogChars = 240;

    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        return client;
    });

    /// <summary>
    /// Builds the exact byte buffer signed by DarkPlaces <c>crypto_uri_postbuf</c> (<c>prvm_cmds.c:6283-6293</c>)
    /// and verified by <c>xonstat-go</c> (<c>pkg/d0/verification.go:25-29</c>):
    /// <c>postdata + '\0' + queryString</c> (without leading <c>'?'</c>) for non-empty POST bodies,
    /// or <c>queryString</c> alone when the POST body is empty.
    /// </summary>
    public static byte[] BuildDetachedSignatureInput(byte[] payload, string? queryString = null)
    {
        string qs = queryString ?? "";
        if (qs.StartsWith('?'))
            qs = qs[1..];
        byte[] qsBytes = qs.Length > 0 ? Encoding.UTF8.GetBytes(qs) : Array.Empty<byte>();
        if (payload.Length == 0)
            return qsBytes;

        byte[] buffer = new byte[payload.Length + 1 + qsBytes.Length];
        Buffer.BlockCopy(payload, 0, buffer, 0, payload.Length);
        buffer[payload.Length] = 0;
        if (qsBytes.Length > 0)
            Buffer.BlockCopy(qsBytes, 0, buffer, payload.Length + 1, qsBytes.Length);
        return buffer;
    }

    /// <summary>
    /// Create a <see cref="PlayerStats.ReportUploader"/> delegate. Pass a custom
    /// <paramref name="handler"/> in unit tests for deterministic, zero-network verification.
    /// </summary>
    public static Func<string, string, Task<bool>> Create(
        HttpMessageHandler? handler = null,
        Func<byte[], string?>? signDetached = null,
        Action<string>? log = null,
        string? localOutputDirectory = null,
        TimeSpan? timeout = null,
        string? userAgent = null,
        bool requireSignatureForOfficialXonStat = true)
    {
        Action<string> emit = log ?? (msg => Log.Info(msg));
        string ua = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent.Trim();

        return async (uri, reportBody) =>
        {
            string target = (uri ?? "").Trim();
            if (target.Length == 0)
                return false;

            // Mode 1: "-" writes the V9 report to the console/log (xonotic-server.cfg:642).
            if (target == "-")
            {
                emit($"[PlayerStats] GameReport V9:\n{reportBody}");
                return true;
            }

            // Mode 2: HTTP / HTTPS POST to XonStat (e.g. https://stats.xonotic.org/stats/submit).
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(target, UriKind.Absolute, out Uri? parsed))
                {
                    emit($"[PlayerStats] Invalid gamereport URI: '{target}'");
                    return false;
                }

                byte[] payload = Encoding.UTF8.GetBytes(reportBody ?? "");
                string? sig = null;
                if (signDetached is not null)
                {
                    try
                    {
                        byte[] signedInput = BuildDetachedSignatureInput(payload, parsed.Query);
                        sig = signDetached(signedInput);
                    }
                    catch (Exception ex)
                    {
                        emit($"[PlayerStats] Failed to sign gamereport payload: {ex.Message}");
                    }
                }

                // Official XonStat enforces D0Verify middleware and always rejects unsigned POSTs with HTTP 400.
                if (requireSignatureForOfficialXonStat
                    && PlayerStats.IsOfficialXonStatUri(target)
                    && string.IsNullOrWhiteSpace(sig))
                {
                    emit($"[PlayerStats] Skipping upload to {parsed}: no server d0_blind_id identity configured ({DetachedSignatureHeaderName} required).");
                    return false;
                }

                using var req = new HttpRequestMessage(HttpMethod.Post, parsed)
                {
                    Content = new ByteArrayContent(payload),
                };
                req.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=utf-8");
                req.Headers.TryAddWithoutValidation("Accept", "text/plain, application/json;q=0.8");
                if (handler is not null || !string.Equals(ua, DefaultUserAgent, StringComparison.Ordinal))
                    req.Headers.TryAddWithoutValidation("User-Agent", ua);

                if (!string.IsNullOrWhiteSpace(sig))
                    req.Headers.TryAddWithoutValidation(DetachedSignatureHeaderName, sig);

                HttpClient? ownedClient = null;
                try
                {
                    HttpClient http;
                    if (handler is not null)
                    {
                        ownedClient = new HttpClient(handler, disposeHandler: false)
                        {
                            Timeout = timeout ?? TimeSpan.FromSeconds(15),
                        };
                        http = ownedClient;
                    }
                    else
                    {
                        http = SharedHttp.Value;
                    }

                    using var cts = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : null;
                    CancellationToken ct = cts?.Token ?? CancellationToken.None;
                    using HttpResponseMessage resp = await http.SendAsync(
                        req,
                        HttpCompletionOption.ResponseHeadersRead,
                        ct).ConfigureAwait(false);

                    int code = (int)resp.StatusCode;
                    if (resp.IsSuccessStatusCode)
                    {
                        emit($"[PlayerStats] Uploaded V9 game report to {parsed.Host} (HTTP {code}).");
                        return true;
                    }

                    string detail = await ReadTruncatedResponseBodyAsync(resp.Content, MaxErrorBodyReadBytes, ct).ConfigureAwait(false);
                    if (detail.Length > 0)
                        emit($"[PlayerStats] Upload to {parsed} failed: HTTP {code} ({resp.ReasonPhrase}): {detail}");
                    else
                        emit($"[PlayerStats] Upload to {parsed} failed: HTTP {code} ({resp.ReasonPhrase}).");
                    return false;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
                {
                    emit($"[PlayerStats] Upload to {parsed} error: {ex.Message}");
                    return false;
                }
                finally
                {
                    ownedClient?.Dispose();
                }
            }

            // Mode 3: local filename (when no URI scheme and a safe output directory is configured).
            if (!target.Contains("://", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(localOutputDirectory))
            {
                string safeName = Path.GetFileName(target);
                if (string.IsNullOrWhiteSpace(safeName))
                    return false;
                try
                {
                    Directory.CreateDirectory(localOutputDirectory);
                    string dest = Path.Combine(localOutputDirectory, safeName);
                    await File.AppendAllTextAsync(dest, reportBody ?? "", Encoding.UTF8).ConfigureAwait(false);
                    emit($"[PlayerStats] Appended V9 game report to '{dest}'.");
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    emit($"[PlayerStats] Failed writing local game report '{safeName}': {ex.Message}");
                    return false;
                }
            }

            emit($"[PlayerStats] Unsupported gamereport URI: '{target}'");
            return false;
        };
    }

    /// <summary>
    /// Sanitizes and truncates an HTTP error response body for single-line diagnostic logging:
    /// strips control characters, collapses whitespace/newlines, and caps length to <paramref name="maxChars"/>.
    /// </summary>
    public static string SanitizeErrorBody(string? raw, int maxChars = MaxErrorBodyLogChars)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
            return "";

        var sb = new StringBuilder(Math.Min(raw.Length, maxChars + 3));
        bool lastWasSpace = true; // trims leading whitespace
        bool truncated = false;

        foreach (char c in raw)
        {
            if (c is '\r' or '\n' or '\t' or ' ')
            {
                if (!lastWasSpace)
                {
                    if (sb.Length >= maxChars)
                    {
                        truncated = true;
                        break;
                    }
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }

            if (char.IsControl(c))
                continue;

            if (sb.Length >= maxChars)
            {
                truncated = true;
                break;
            }

            sb.Append(c);
            lastWasSpace = false;
        }

        while (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        if (sb.Length == 0)
            return "";

        if (truncated)
        {
            if (sb.Length > maxChars - 3 && maxChars >= 3)
                sb.Length = maxChars - 3;
            while (sb.Length > 0 && sb[^1] == ' ')
                sb.Length--;
            sb.Append("...");
        }

        return sb.ToString();
    }

    private static async Task<string> ReadTruncatedResponseBodyAsync(HttpContent? content, int maxBytes, CancellationToken ct)
    {
        if (content is null || maxBytes <= 0)
            return "";

        try
        {
            await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] buf = new byte[maxBytes + 1];
            int total = 0;
            while (total < buf.Length)
            {
                int read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
                total += read;
            }

            if (total == 0)
                return "";

            bool hitByteCap = total > maxBytes;
            int decodeLen = hitByteCap ? maxBytes : total;
            string text = Encoding.UTF8.GetString(buf, 0, decodeLen);
            if (hitByteCap)
                text += " ...";
            return SanitizeErrorBody(text, MaxErrorBodyLogChars);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            return "";
        }
    }
}
