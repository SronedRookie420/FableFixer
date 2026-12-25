using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace FableFixer;

/// <summary>
/// Resilient multi-mirror async downloader with fast failover, stall protection,
/// binary magic-byte verification (CAB/ZIP/GZIP/MSI/EXE), Google Drive confirmation handling,
/// PCGamingWiki, RandomGamers &amp; ReShade.me live-link extraction, and live transfer speed/progress reporting.
/// </summary>
public sealed class MirrorDownloadService
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ChunkStallTimeout = TimeSpan.FromSeconds(25);

    private readonly LogService _log;

    public MirrorDownloadService(LogService log)
    {
        _log = log;
    }

    public async Task<DownloadResult> DownloadPackageAsync(
        DownloadPackageSpec spec,
        IProgress<DownloadProgressInfo>? progress = null,
        bool forceRedownload = false,
        CancellationToken cancellationToken = default)
    {
        string cacheDir = AppMetadata.GetDownloadCacheDirectory();
        Directory.CreateDirectory(cacheDir);

        string destinationPath = Path.Combine(cacheDir, spec.FileName);

        if (!forceRedownload && File.Exists(destinationPath))
        {
            if (ValidateLocalFile(destinationPath, spec.ExpectedFormat, spec.MinBytes, spec.MaxBytes, out _))
            {
                long existingSize = new FileInfo(destinationPath).Length;
                _log.Info($"Using verified cached file: {spec.FileName} ({ShellHelper.FormatBytes(existingSize)})");
                progress?.Report(new DownloadProgressInfo
                {
                    PackageName = spec.DisplayName,
                    MirrorName = "Local Cache",
                    BytesReceived = existingSize,
                    TotalBytes = existingSize,
                    Percentage = 100,
                    StatusText = $"{spec.DisplayName} — Loaded from verified local cache"
                });

                return new DownloadResult
                {
                    Success = true,
                    LocalFilePath = destinationPath,
                    UsedMirrorName = "Local Cache",
                    UsedCache = true
                };
            }

            _log.Warn($"Cached file '{spec.FileName}' failed validation and will be re-downloaded.");
            TryDeleteFile(destinationPath);
        }

        if (spec.Mirrors.Count == 0)
        {
            return new DownloadResult
            {
                Success = false,
                ErrorMessage = $"No download mirrors are configured for {spec.DisplayName}."
            };
        }

        List<string> failureReasons = new();

        for (int i = 0; i < spec.Mirrors.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DownloadMirror mirror = spec.Mirrors[i];
            _log.Info($"[{spec.DisplayName}] Trying mirror {i + 1}/{spec.Mirrors.Count}: {mirror.Name}...");

            progress?.Report(new DownloadProgressInfo
            {
                PackageName = spec.DisplayName,
                MirrorName = mirror.Name,
                Percentage = 0,
                StatusText = $"{spec.DisplayName} — Connecting to {mirror.Name} ({i + 1}/{spec.Mirrors.Count})..."
            });

            string partPath = destinationPath + ".part";
            TryDeleteFile(partPath);

            try
            {
                await DownloadFromSingleMirrorAsync(spec, mirror, partPath, progress, cancellationToken);

                if (!ValidateLocalFile(partPath, spec.ExpectedFormat, spec.MinBytes, spec.MaxBytes, out string invalidReason))
                {
                    TryDeleteFile(partPath);
                    string reason = $"{mirror.Name}: {invalidReason}";
                    failureReasons.Add(reason);
                    _log.Warn($"Mirror rejected ({reason}). Switching to next mirror...");
                    continue;
                }

                File.Move(partPath, destinationPath, overwrite: true);
                long finalSize = new FileInfo(destinationPath).Length;
                _log.Success($"Downloaded {spec.FileName} ({ShellHelper.FormatBytes(finalSize)}) via {mirror.Name}.");

                return new DownloadResult
                {
                    Success = true,
                    LocalFilePath = destinationPath,
                    UsedMirrorName = mirror.Name,
                    UsedCache = false
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDeleteFile(partPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteFile(partPath);
                string reason = $"{mirror.Name}: {ex.Message}";
                failureReasons.Add(reason);
                _log.Warn($"Mirror failed ({reason}). Switching quickly to next backup...");
            }
        }

        string combinedError = $"All {spec.Mirrors.Count} mirror(s) failed for {spec.DisplayName}. " +
                               "You can import the file manually using the Manual Import option.\n" +
                               string.Join("\n", failureReasons.Select(r => $"  • {r}"));

        _log.Error($"Failed to download {spec.DisplayName} from all configured mirrors.");
        return new DownloadResult
        {
            Success = false,
            ErrorMessage = combinedError
        };
    }

    private async Task DownloadFromSingleMirrorAsync(
        DownloadPackageSpec spec,
        DownloadMirror mirror,
        string partFilePath,
        IProgress<DownloadProgressInfo>? progress,
        CancellationToken callerToken)
    {
        CookieContainer cookies = new();
        using SocketsHttpHandler handler = new()
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 12,
            ConnectTimeout = HeaderTimeout,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        using HttpClient client = new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        if (!string.IsNullOrWhiteSpace(mirror.Referer))
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", mirror.Referer);

        string targetUrl = mirror.Url;

        if (mirror.IsPcGamingWikiPage)
            targetUrl = await ResolvePcGamingWikiDownloadUrlAsync(client, mirror.Url, callerToken);
        else if (mirror.IsRandomGamersPage)
            targetUrl = await ResolveRandomGamersDownloadUrlAsync(client, mirror.Url, callerToken);
        else if (mirror.IsReShadePage)
            targetUrl = await ResolveReShadeDownloadUrlAsync(client, mirror.Url, callerToken);

        using HttpResponseMessage initialResponse = await SendWithHeaderTimeoutAsync(client, targetUrl, callerToken);
        HttpResponseMessage activeResponse = initialResponse;

        try
        {
            if (!activeResponse.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)activeResponse.StatusCode} ({activeResponse.ReasonPhrase})");

            if (mirror.IsGoogleDrive && IsHtmlResponse(activeResponse))
            {
                string html = await ReadStringWithTimeoutAsync(activeResponse, callerToken);
                string confirmedUrl = ExtractGoogleDriveConfirmedUrl(html, targetUrl);
                activeResponse.Dispose();

                activeResponse = await SendWithHeaderTimeoutAsync(client, confirmedUrl, callerToken);
                if (!activeResponse.IsSuccessStatusCode)
                    throw new HttpRequestException($"Google Drive confirm HTTP {(int)activeResponse.StatusCode}");
            }

            if (spec.ExpectedFormat != ExpectedFileFormat.Xml && IsHtmlResponse(activeResponse))
                throw new InvalidDataException("Server returned an HTML webpage instead of the requested binary/archive file.");

            long? totalBytes = activeResponse.Content.Headers.ContentLength;
            if (totalBytes.HasValue && totalBytes.Value > spec.MaxBytes)
                throw new InvalidDataException($"Remote file size ({ShellHelper.FormatBytes(totalBytes.Value)}) exceeds safety limit.");

            await using Stream remoteStream = await activeResponse.Content.ReadAsStreamAsync(callerToken);
            await using FileStream localStream = new(
                partFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 131_072,
                useAsync: true);

            byte[] buffer = new byte[131_072];
            long received = 0;
            Stopwatch totalSw = Stopwatch.StartNew();
            Stopwatch reportSw = Stopwatch.StartNew();

            while (true)
            {
                using CancellationTokenSource stallCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
                stallCts.CancelAfter(ChunkStallTimeout);

                int bytesRead;
                try
                {
                    bytesRead = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), stallCts.Token);
                }
                catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Transfer stalled for more than {ChunkStallTimeout.TotalSeconds:F0}s.");
                }

                if (bytesRead == 0)
                    break;

                await localStream.WriteAsync(buffer.AsMemory(0, bytesRead), callerToken);
                received += bytesRead;

                if (received > spec.MaxBytes)
                    throw new InvalidDataException("Downloaded size exceeded maximum expected limit.");

                if (progress != null && reportSw.ElapsedMilliseconds >= 100)
                {
                    reportSw.Restart();
                    ReportProgress(progress, spec, mirror, received, totalBytes, totalSw.Elapsed.TotalSeconds);
                }
            }

            await localStream.FlushAsync(callerToken);

            if (progress != null)
                ReportProgress(progress, spec, mirror, received, totalBytes ?? received, totalSw.Elapsed.TotalSeconds);
        }
        finally
        {
            activeResponse.Dispose();
        }
    }

    private static void ReportProgress(
        IProgress<DownloadProgressInfo> progress,
        DownloadPackageSpec spec,
        DownloadMirror mirror,
        long received,
        long? totalBytes,
        double elapsedSeconds)
    {
        double speed = elapsedSeconds > 0.1 ? received / elapsedSeconds : 0;
        double pct = totalBytes.HasValue && totalBytes.Value > 0
            ? Math.Clamp(received * 100.0 / totalBytes.Value, 0, 100)
            : 0;

        string sizeText = totalBytes.HasValue && totalBytes.Value > 0
            ? $"{ShellHelper.FormatBytes(received)} / {ShellHelper.FormatBytes(totalBytes.Value)} ({pct:F1}%)"
            : ShellHelper.FormatBytes(received);

        string speedText = speed > 0 ? $" • {ShellHelper.FormatBytes((long)speed)}/s" : string.Empty;

        progress.Report(new DownloadProgressInfo
        {
            PackageName = spec.DisplayName,
            MirrorName = mirror.Name,
            BytesReceived = received,
            TotalBytes = totalBytes,
            Percentage = pct,
            SpeedBytesPerSec = speed,
            StatusText = $"{spec.DisplayName} — {sizeText}{speedText} [{mirror.Name}]"
        });
    }

    private static async Task<HttpResponseMessage> SendWithHeaderTimeoutAsync(
        HttpClient client,
        string url,
        CancellationToken callerToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        timeoutCts.CancelAfter(HeaderTimeout);

        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            return await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Connection timed out after {HeaderTimeout.TotalSeconds:F0}s.");
        }
    }

    private static async Task<string> ReadStringWithTimeoutAsync(HttpResponseMessage response, CancellationToken callerToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        timeoutCts.CancelAfter(HeaderTimeout);
        return await response.Content.ReadAsStringAsync(timeoutCts.Token);
    }

    private static async Task<string> ResolvePcGamingWikiDownloadUrlAsync(
        HttpClient client,
        string pageUrl,
        CancellationToken callerToken)
    {
        using HttpResponseMessage pageResp = await SendWithHeaderTimeoutAsync(client, pageUrl, callerToken);
        if (!pageResp.IsSuccessStatusCode)
            throw new HttpRequestException($"PCGamingWiki returned HTTP {(int)pageResp.StatusCode}");

        string html = await ReadStringWithTimeoutAsync(pageResp, callerToken);

        Match match = Regex.Match(
            html,
            @"href\s*=\s*[""']([^""']*\?do=download[^""']*)[""']",
            RegexOptions.IgnoreCase);

        if (!match.Success)
            throw new InvalidDataException("Could not find direct download token on PCGamingWiki page (Cloudflare/layout changed).");

        string rawHref = WebUtility.HtmlDecode(match.Groups[1].Value);
        if (rawHref.StartsWith("//"))
            rawHref = "https:" + rawHref;
        else if (rawHref.StartsWith('/'))
            rawHref = "https://community.pcgamingwiki.com" + rawHref;

        if (!rawHref.Contains("confirm=1", StringComparison.OrdinalIgnoreCase))
            rawHref += rawHref.Contains('?') ? "&confirm=1" : "?confirm=1";

        return rawHref;
    }

    private static async Task<string> ResolveReShadeDownloadUrlAsync(
        HttpClient client,
        string pageUrl,
        CancellationToken callerToken)
    {
        using HttpResponseMessage pageResp = await SendWithHeaderTimeoutAsync(client, pageUrl, callerToken);
        if (!pageResp.IsSuccessStatusCode)
            throw new HttpRequestException($"ReShade.me returned HTTP {(int)pageResp.StatusCode}");

        string html = await ReadStringWithTimeoutAsync(pageResp, callerToken);

        // Strictly pick the standard online-safe ReShade_Setup_X.Y.Z.exe (excluding _Addon builds)
        foreach (Match m in Regex.Matches(
                     html,
                     @"href\s*=\s*[""']([^""']*ReShade_Setup_[0-9]+\.[0-9]+(?:\.[0-9]+)?\.exe)[""']",
                     RegexOptions.IgnoreCase))
        {
            string raw = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            if (raw.Contains("Addon", StringComparison.OrdinalIgnoreCase))
                continue;

            return ResolveRelativeUrl(pageUrl, raw);
        }

        throw new InvalidDataException("Could not find latest standard ReShade_Setup_X.Y.Z.exe link on reshade.me.");
    }

    private static async Task<string> ResolveRandomGamersDownloadUrlAsync(
        HttpClient client,
        string pageUrl,
        CancellationToken callerToken)
    {
        using HttpResponseMessage pageResp = await SendWithHeaderTimeoutAsync(client, pageUrl, callerToken);
        if (!pageResp.IsSuccessStatusCode)
            throw new HttpRequestException($"RandomGamers returned HTTP {(int)pageResp.StatusCode}");

        string html = await ReadStringWithTimeoutAsync(pageResp, callerToken);

        // 1) Look directly after the "ScriptInjector MOD" heading for its Download anchor link (ignoring VirusTotal links)
        int sectionIdx = html.IndexOf("ScriptInjector MOD", StringComparison.OrdinalIgnoreCase);
        if (sectionIdx < 0)
            sectionIdx = html.IndexOf("ScriptInjector", StringComparison.OrdinalIgnoreCase);

        if (sectionIdx >= 0)
        {
            string slice = html.Substring(sectionIdx, Math.Min(900, html.Length - sectionIdx));

            // Prefer an anchor whose visible text says "Download"
            Match anchorDownload = Regex.Match(
                slice,
                @"<a\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>[^<]*Download[^<]*</a>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (anchorDownload.Success)
            {
                string resolved = ResolveRelativeUrl(pageUrl, WebUtility.HtmlDecode(anchorDownload.Groups[1].Value).Trim());
                if (!resolved.Contains("virustotal.com", StringComparison.OrdinalIgnoreCase))
                    return resolved;
            }

            // Otherwise take the first non-VirusTotal href in the ScriptInjector section
            foreach (Match hrefM in Regex.Matches(slice, @"href\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase))
            {
                string raw = WebUtility.HtmlDecode(hrefM.Groups[1].Value).Trim();
                if (string.IsNullOrWhiteSpace(raw)
                    || raw.StartsWith('#')
                    || raw.Contains("virustotal.com", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return ResolveRelativeUrl(pageUrl, raw);
            }
        }

        // 2) Fallback: general WordPress Download Manager / direct archive patterns
        string[] patterns =
        [
            @"data-downloadurl\s*=\s*[""']([^""']+)[""']",
            @"href\s*=\s*[""']([^""']*wpdmdl=[^""']+)[""']",
            @"href\s*=\s*[""']([^""']*sdm_process_download[^""']+)[""']",
            @"href\s*=\s*[""']([^""']*ScriptInjector[^""']*\.(?:zip|7z|rar))[""']"
        ];

        foreach (string pat in patterns)
        {
            Match m = Regex.Match(html, pat, RegexOptions.IgnoreCase);
            if (!m.Success)
                continue;

            string raw = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            return ResolveRelativeUrl(pageUrl, raw);
        }

        throw new InvalidDataException("Could not locate ScriptInjector MOD download link on RandomGamers page.");
    }

    private static string ResolveRelativeUrl(string baseUrl, string rawHref)
    {
        if (rawHref.StartsWith("//"))
            return "https:" + rawHref;
        if (rawHref.StartsWith('/'))
            return new Uri(new Uri(baseUrl), rawHref).ToString();
        if (!rawHref.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !rawHref.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return new Uri(new Uri(baseUrl), rawHref).ToString();
        return rawHref;
    }

    private static string ExtractGoogleDriveConfirmedUrl(string html, string originalUrl)
    {
        Match formMatch = Regex.Match(
            html,
            @"<form[^>]*id=[""']download-form[""'][^>]*action=[""']([^""']+)[""'][^>]*>(.*?)</form>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (formMatch.Success)
        {
            string action = WebUtility.HtmlDecode(formMatch.Groups[1].Value);
            string formBody = formMatch.Groups[2].Value;
            List<string> queryPairs = new();

            foreach (Match input in Regex.Matches(formBody, @"<input[^>]*>", RegexOptions.IgnoreCase))
            {
                string tag = input.Value;
                Match nameM = Regex.Match(tag, @"name=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                Match valM = Regex.Match(tag, @"value=[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                if (nameM.Success)
                {
                    string key = Uri.EscapeDataString(WebUtility.HtmlDecode(nameM.Groups[1].Value));
                    string val = valM.Success ? Uri.EscapeDataString(WebUtility.HtmlDecode(valM.Groups[1].Value)) : string.Empty;
                    queryPairs.Add($"{key}={val}");
                }
            }

            if (queryPairs.Count > 0)
            {
                string sep = action.Contains('?') ? "&" : "?";
                return action + sep + string.Join("&", queryPairs);
            }
        }

        Match hrefMatch = Regex.Match(
            html,
            @"href=[""'](https://drive\.usercontent\.google\.com/download[^""']+)[""']",
            RegexOptions.IgnoreCase);
        if (hrefMatch.Success)
            return WebUtility.HtmlDecode(hrefMatch.Groups[1].Value);

        Match confirmMatch = Regex.Match(html, @"confirm=([0-9A-Za-z_\-]+)", RegexOptions.IgnoreCase);
        if (confirmMatch.Success && !originalUrl.Contains("confirm=" + confirmMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
        {
            string sep = originalUrl.Contains('?') ? "&" : "?";
            return $"{originalUrl}{sep}confirm={confirmMatch.Groups[1].Value}";
        }

        throw new InvalidDataException("Google Drive returned an HTML page without a valid download confirmation link.");
    }

    private static bool IsHtmlResponse(HttpResponseMessage response)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        return !string.IsNullOrWhiteSpace(mediaType)
               && (mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
                   || mediaType.Contains("application/xhtml", StringComparison.OrdinalIgnoreCase));
    }

    public static bool ValidateLocalFile(
        string filePath,
        ExpectedFileFormat expectedFormat,
        long minBytes,
        long maxBytes,
        out string reason)
    {
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            reason = "File does not exist.";
            return false;
        }

        FileInfo fi = new(filePath);
        if (fi.Length < minBytes)
        {
            reason = $"File is too small ({ShellHelper.FormatBytes(fi.Length)}; expected at least {ShellHelper.FormatBytes(minBytes)}).";
            return false;
        }

        if (fi.Length > maxBytes)
        {
            reason = $"File is unexpectedly large ({ShellHelper.FormatBytes(fi.Length)}).";
            return false;
        }

        byte[] header = new byte[Math.Min(128, fi.Length)];
        using (FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (fs.Read(header, 0, header.Length) < 4)
            {
                reason = "File header is truncated.";
                return false;
            }
        }

        if (expectedFormat != ExpectedFileFormat.Xml)
        {
            string prefixAscii = Encoding.ASCII.GetString(header).TrimStart();
            if (prefixAscii.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
                || prefixAscii.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
                || prefixAscii.StartsWith("<head", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Downloaded file is an HTML webpage, not the expected archive/installer.";
                return false;
            }
        }

        switch (expectedFormat)
        {
            case ExpectedFileFormat.Cab:
                if (header[0] != 0x4D || header[1] != 0x53 || header[2] != 0x43 || header[3] != 0x46)
                {
                    reason = "File does not have a valid Microsoft CAB ('MSCF') header.";
                    return false;
                }
                break;

            case ExpectedFileFormat.Zip:
                if (header[0] != 0x50 || header[1] != 0x4B || (header[2] != 0x03 && header[2] != 0x05))
                {
                    reason = "File does not have a valid ZIP ('PK') header.";
                    return false;
                }
                break;

            case ExpectedFileFormat.Gzip:
                if (header[0] != 0x1F || header[1] != 0x8B)
                {
                    reason = "File does not have a valid GZip (.tar.gz) header.";
                    return false;
                }
                break;

            case ExpectedFileFormat.Msi:
                if (header.Length < 8
                    || header[0] != 0xD0 || header[1] != 0xCF || header[2] != 0x11 || header[3] != 0xE0
                    || header[4] != 0xA1 || header[5] != 0xB1 || header[6] != 0x1A || header[7] != 0xE1)
                {
                    reason = "File does not have a valid Windows Installer (.msi) header.";
                    return false;
                }
                break;

            case ExpectedFileFormat.Exe:
                if (header[0] != 0x4D || header[1] != 0x5A)
                {
                    reason = "File does not have a valid Windows executable ('MZ') header.";
                    return false;
                }
                break;

            case ExpectedFileFormat.Xml:
                string xmlHead = Encoding.UTF8.GetString(header).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                if (!xmlHead.StartsWith('<'))
                {
                    reason = "File does not begin with valid XML markup.";
                    return false;
                }
                break;
        }

        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}