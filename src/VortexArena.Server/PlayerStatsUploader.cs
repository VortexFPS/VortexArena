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
    /// Create a <see cref="PlayerStats.ReportUploader"/> delegate. Pass a custom
    /// <paramref name="handler"/> in unit tests for deterministic, zero-network verification.
    /// </summary>
    public static Func<string, string, Task<bool>> Create(
        HttpMessageHandler? handler = null,
        Func<byte[], string?>? signDetached = null,
        Action<string>? log = null,
        string? localOutputDirectory = null,
        TimeSpan? timeout = null,
        string? userAgent = null)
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
                using var req = new HttpRequestMessage(HttpMethod.Post, parsed)
                {
                    Content = new ByteArrayContent(payload),
                };
                req.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=utf-8");
                req.Headers.TryAddWithoutValidation("Accept", "text/plain, application/json;q=0.8");
                if (handler is not null)
                    req.Headers.TryAddWithoutValidation("User-Agent", ua);

                if (signDetached is not null)
                {
                    try
                    {
                        string? sig = signDetached(payload);
                        if (!string.IsNullOrWhiteSpace(sig))
                            req.Headers.TryAddWithoutValidation(DetachedSignatureHeaderName, sig);
                    }
                    catch (Exception ex)
                    {
                        emit($"[PlayerStats] Failed to sign gamereport payload: {ex.Message}");
                    }
                }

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
                    using HttpResponseMessage resp = await http.SendAsync(
                        req,
                        HttpCompletionOption.ResponseHeadersRead,
                        cts?.Token ?? CancellationToken.None).ConfigureAwait(false);

                    int code = (int)resp.StatusCode;
                    if (resp.IsSuccessStatusCode)
                    {
                        emit($"[PlayerStats] Uploaded V9 game report to {parsed.Host} (HTTP {code}).");
                        return true;
                    }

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
}
