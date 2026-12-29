using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Reporting
{
    public sealed partial class BrowserReportPdfExporter : IReportPdfExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
        private static readonly TimeSpan DefaultExportTimeout = TimeSpan.FromSeconds(60);

        private readonly Func<string, int, string, IBrowserProcess> _startBrowser;
        private readonly Func<string?, string> _resolveBrowserPath;
        private readonly TimeSpan _timeout;

        internal interface IBrowserProcess : IDisposable
        {
            bool HasExited { get; }
            int ExitCode { get; }
            string? RecentErrorOutput { get; }
            void Kill(bool entireProcessTree);
            Task WaitForExitAsync(CancellationToken cancellationToken);
        }

        public BrowserReportPdfExporter()
            : this(null, null, null)
        {
        }

        internal BrowserReportPdfExporter(
            Func<string, int, string, IBrowserProcess>? startBrowser,
            Func<string?, string>? resolveBrowserPath = null,
            TimeSpan? timeout = null)
        {
            _startBrowser = startBrowser ?? StartBrowser;
            _resolveBrowserPath = resolveBrowserPath ?? ResolveBrowserPath;
            _timeout = timeout ?? DefaultExportTimeout;
        }

        public Task<byte[]> ExportAsync(ReportManifest manifest, PdfExportOptions? options = null, CancellationToken cancellationToken = default)
        {
            options ??= PdfExportOptions.Static;
            if (string.IsNullOrWhiteSpace(options.Host))
                throw new InvalidOperationException("Browser-backed PDF export requires a HOST URL.");
            if (!IsNavigableHost(options.Host))
                throw new InvalidOperationException("Browser-backed PDF export HOST must be an absolute http or https URL.");

            return ExportCoreAsync(options, cancellationToken);
        }

        /// <summary>
        /// True when <paramref name="host"/> is an absolute http(s) URL. The headless browser must
        /// never be pointed at file:, javascript:, data:, or browser-internal pages.
        /// </summary>
        public static bool IsNavigableHost(string? host) =>
            Uri.TryCreate(host, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(uri.Host);

        /// <summary>
        /// The Chrome, Edge, and Chromium executables found on PATH or in the standard install
        /// locations — the same set used when no browser path is configured.
        /// </summary>
        public static IReadOnlyList<string> DiscoverInstalledBrowsers() =>
            FindOnPath(BrowserExecutableNames()).Concat(FindCommonBrowserPaths())
                .Where(File.Exists)
                .Select(Path.GetFullPath)
                .Distinct(PathComparer)
                .ToList();

        /// <summary>
        /// True when <paramref name="path"/> is one of <see cref="DiscoverInstalledBrowsers"/>.
        /// A script-supplied BROWSER_PATH must pass this so a script cannot start an arbitrary binary.
        /// </summary>
        public static bool IsInstalledBrowser(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
            return DiscoverInstalledBrowsers().Contains(fullPath, PathComparer);
        }

        private static StringComparer PathComparer =>
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static string[] BrowserExecutableNames() => OperatingSystem.IsWindows()
            ? new[] { "msedge.exe", "chrome.exe", "chromium.exe" }
            : new[] { "msedge", "google-chrome", "chrome", "chromium", "chromium-browser" };

        private async Task<byte[]> ExportCoreAsync(PdfExportOptions options, CancellationToken cancellationToken = default)
        {
            var browserPath = _resolveBrowserPath(options.BrowserPath);
            var port = GetFreeTcpPort();
            var userDataDir = Path.Combine(Path.GetTempPath(), "etl-sql-browser-pdf-" + Guid.NewGuid().ToString("N"));
            var headerSecrets = ExtractHeaderSecrets(options.RequestHeaders);
            var safeHost = SanitizeUrl(options.Host, headerSecrets);

            using var cts = new CancellationTokenSource(_timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cancellationToken);
            var token = linkedCts.Token;

            IBrowserProcess? process = null;
            try
            {
                Directory.CreateDirectory(userDataDir);
                process = _startBrowser(browserPath, port, userDataDir);

                var wsUrl = await WaitForPageWebSocketAsync(port, process, safeHost, headerSecrets, token);
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri(wsUrl), token);

                var cdp = new CdpClient(socket, headerSecrets);
                await cdp.SendAsync("Page.enable", null, token);
                await cdp.SendAsync("Runtime.enable", null, token);
                await cdp.SendAsync("Network.enable", null, token);

                if (options.RequestHeaders is { Count: > 0 })
                {
                    await cdp.SendAsync("Network.setExtraHTTPHeaders", new { headers = options.RequestHeaders }, token);
                }

                var navDoc = await cdp.SendAsync("Page.navigate", new { url = options.Host }, token);
                var (navFrameId, navLoaderId, navErrorText) = ExtractNavigationResult(navDoc);
                if (!string.IsNullOrWhiteSpace(navErrorText))
                {
                    throw new InvalidOperationException(
                        $"Browser PDF export navigation failed for '{safeHost}': {SanitizeDiagnostic(navErrorText, headerSecrets)}.");
                }

                await WaitForNavigationAsync(cdp, safeHost, navFrameId, navLoaderId, headerSecrets, token);

                var readinessDoc = await cdp.SendAsync("Runtime.evaluate", new
                {
                    expression = BuildReadinessExpression(),
                    awaitPromise = true,
                    returnByValue = true
                }, token);
                ValidateReadinessResponse(readinessDoc, safeHost, headerSecrets);

                var printResult = await cdp.SendAsync("Page.printToPDF", new
                {
                    printBackground = true,
                    preferCSSPageSize = true,
                    marginTop = 0.25,
                    marginBottom = 0.25,
                    marginLeft = 0.25,
                    marginRight = 0.25
                }, token);

                if (!printResult.RootElement.TryGetProperty("result", out var printEnvelope)
                    || !printEnvelope.TryGetProperty("data", out var dataElement)
                    || dataElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidOperationException("Browser PDF export returned no PDF data.");
                }

                var base64 = dataElement.GetString();
                if (string.IsNullOrWhiteSpace(base64))
                    throw new InvalidOperationException("Browser PDF export returned empty PDF data.");

                return Convert.FromBase64String(base64);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
            {
                throw new TimeoutException($"Browser PDF export timed out for '{safeHost}'.", ex);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException($"Browser PDF export returned malformed PDF data for '{safeHost}'.", ex);
            }
            finally
            {
                await CleanupProcessAndProfileAsync(process, userDataDir);
            }
        }

        private static string BuildReadinessExpression() =>
            """
            (async () => {
                const href = window.location ? String(window.location.href || '') : '';
                if (href.startsWith('chrome-error://') || href.startsWith('edge-error://')) {
                    return { ready: false, status: 'navigation-error', reason: 'error-page', message: 'Browser loaded an error page.' };
                }
                const current = window.__etlSqlReportExportState;
                if (current && (current.status === 'error' || current.status === 'blocked')) {
                    return {
                        ready: false,
                        status: current.status,
                        reason: current.reason || null,
                        message: current.message || null
                    };
                }
                if (typeof window.__etlSqlReportWhenExportReady === 'function') {
                    let onState = null;
                    try {
                        const terminalError = new Promise(resolve => {
                            onState = (ev) => {
                                const d = ev && ev.detail ? ev.detail : null;
                                if (d && (d.status === 'error' || d.status === 'blocked')) {
                                    resolve({
                                        ready: false,
                                        status: d.status,
                                        reason: d.reason || null,
                                        message: d.message || null
                                    });
                                }
                            };
                            window.addEventListener('etl-sql-report-export-state', onState);
                        });
                        const readyResult = window.__etlSqlReportWhenExportReady(30000).then(awaited => {
                            const finalState = (awaited && typeof awaited === 'object') ? awaited : window.__etlSqlReportExportState;
                            if (finalState && (finalState.ready === false || finalState.status === 'error' || finalState.status === 'blocked')) {
                                return {
                                    ready: false,
                                    status: finalState.status || 'error',
                                    reason: finalState.reason || null,
                                    message: finalState.message || null
                                };
                            }
                            return { ready: true, status: finalState && finalState.status ? finalState.status : 'ready' };
                        });
                        return await Promise.race([readyResult, terminalError]);
                    } finally {
                        if (onState) window.removeEventListener('etl-sql-report-export-state', onState);
                    }
                }
                if (current && current.ready === false) {
                    return {
                        ready: false,
                        status: current.status || 'error',
                        reason: current.reason || null,
                        message: current.message || null
                    };
                }
                return { ready: true, status: 'ready' };
            })()
            """;

        private static (string? FrameId, string? LoaderId, string? ErrorText) ExtractNavigationResult(JsonDocument navDoc)
        {
            if (!navDoc.RootElement.TryGetProperty("result", out var navResult)
                || navResult.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null);
            }

            var frameId = navResult.TryGetProperty("frameId", out var frameEl) && frameEl.ValueKind == JsonValueKind.String
                ? frameEl.GetString()
                : null;
            var loaderId = navResult.TryGetProperty("loaderId", out var loaderEl) && loaderEl.ValueKind == JsonValueKind.String
                ? loaderEl.GetString()
                : null;
            var errorText = navResult.TryGetProperty("errorText", out var errEl) && errEl.ValueKind == JsonValueKind.String
                ? errEl.GetString()
                : null;

            return (frameId, loaderId, errorText);
        }

        private static async Task WaitForNavigationAsync(
            CdpClient cdp,
            string safeHost,
            string? navFrameId,
            string? navLoaderId,
            string[] headerSecrets,
            CancellationToken token)
        {
            string? mainRequestId = null;

            while (true)
            {
                var (method, evtParams) = await cdp.NextEventAsync(token);

                if (string.Equals(method, "Network.requestWillBeSent", StringComparison.Ordinal))
                {
                    if (IsMatchingMainDocumentEvent(evtParams, navFrameId, navLoaderId, mainRequestId)
                        && evtParams.TryGetProperty("requestId", out var reqIdEl)
                        && reqIdEl.ValueKind == JsonValueKind.String)
                    {
                        mainRequestId = reqIdEl.GetString();
                    }
                    continue;
                }

                if (string.Equals(method, "Network.responseReceived", StringComparison.Ordinal))
                {
                    if (IsMatchingMainDocumentEvent(evtParams, navFrameId, navLoaderId, mainRequestId)
                        && evtParams.TryGetProperty("response", out var responseEl)
                        && responseEl.ValueKind == JsonValueKind.Object
                        && responseEl.TryGetProperty("status", out var statusEl)
                        && statusEl.TryGetInt32(out var status)
                        && status >= 400)
                    {
                        var statusText = responseEl.TryGetProperty("statusText", out var stEl) && stEl.ValueKind == JsonValueKind.String
                            ? stEl.GetString()
                            : null;
                        var responseUrl = responseEl.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                            ? SanitizeUrl(urlEl.GetString(), headerSecrets)
                            : safeHost;
                        var statusDetail = string.IsNullOrWhiteSpace(statusText)
                            ? $"HTTP {status}"
                            : $"HTTP {status} ({SanitizeDiagnostic(statusText, headerSecrets)})";
                        throw new InvalidOperationException(
                            $"Browser PDF export navigation failed for '{responseUrl}' with {statusDetail}.");
                    }
                    continue;
                }

                if (string.Equals(method, "Network.loadingFailed", StringComparison.Ordinal))
                {
                    if (IsMatchingMainDocumentEvent(evtParams, navFrameId, navLoaderId, mainRequestId))
                    {
                        var errorText = evtParams.TryGetProperty("errorText", out var errEl) && errEl.ValueKind == JsonValueKind.String
                            ? errEl.GetString()
                            : null;
                        var canceled = evtParams.TryGetProperty("canceled", out var canceledEl)
                            && canceledEl.ValueKind == JsonValueKind.True;
                        var reason = !string.IsNullOrWhiteSpace(errorText)
                            ? SanitizeDiagnostic(errorText, headerSecrets)
                            : canceled ? "request canceled" : "loading failed";
                        throw new InvalidOperationException(
                            $"Browser PDF export navigation failed for '{safeHost}': {reason}.");
                    }
                    continue;
                }

                if (string.Equals(method, "Page.frameNavigated", StringComparison.Ordinal)
                    && evtParams.TryGetProperty("frame", out var frameEl)
                    && frameEl.ValueKind == JsonValueKind.Object)
                {
                    var eventFrameId = frameEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : null;
                    var hasParent = frameEl.TryGetProperty("parentId", out var parentEl)
                        && parentEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(parentEl.GetString());
                    var isMainFrame = navFrameId != null
                        ? string.Equals(eventFrameId, navFrameId, StringComparison.Ordinal)
                        : !hasParent;

                    if (isMainFrame
                        && frameEl.TryGetProperty("url", out var frameUrlEl)
                        && frameUrlEl.ValueKind == JsonValueKind.String)
                    {
                        var frameUrl = frameUrlEl.GetString();
                        if (!string.IsNullOrWhiteSpace(frameUrl)
                            && (frameUrl.StartsWith("chrome-error://", StringComparison.OrdinalIgnoreCase)
                                || frameUrl.StartsWith("edge-error://", StringComparison.OrdinalIgnoreCase)))
                        {
                            throw new InvalidOperationException(
                                $"Browser PDF export navigation failed for '{safeHost}': browser loaded an error page.");
                        }
                    }
                    continue;
                }

                if (string.Equals(method, "Page.loadEventFired", StringComparison.Ordinal))
                {
                    return;
                }
            }
        }

        private static bool IsMatchingMainDocumentEvent(
            JsonElement evtParams,
            string? navFrameId,
            string? navLoaderId,
            string? mainRequestId)
        {
            if (evtParams.ValueKind != JsonValueKind.Object)
                return false;

            if (mainRequestId != null
                && evtParams.TryGetProperty("requestId", out var reqIdEl)
                && reqIdEl.ValueKind == JsonValueKind.String
                && string.Equals(reqIdEl.GetString(), mainRequestId, StringComparison.Ordinal))
            {
                return true;
            }

            if (evtParams.TryGetProperty("type", out var typeEl)
                && typeEl.ValueKind == JsonValueKind.String
                && !string.Equals(typeEl.GetString(), "Document", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (navFrameId != null
                && evtParams.TryGetProperty("frameId", out var frameEl)
                && frameEl.ValueKind == JsonValueKind.String
                && !string.Equals(frameEl.GetString(), navFrameId, StringComparison.Ordinal))
            {
                return false;
            }

            if (navLoaderId != null
                && evtParams.TryGetProperty("loaderId", out var loaderEl)
                && loaderEl.ValueKind == JsonValueKind.String
                && !string.Equals(loaderEl.GetString(), navLoaderId, StringComparison.Ordinal))
            {
                return false;
            }

            return evtParams.TryGetProperty("type", out _);
        }

        private static void ValidateReadinessResponse(JsonDocument readinessDoc, string safeHost, string[] headerSecrets)
        {
            if (!readinessDoc.RootElement.TryGetProperty("result", out var evalEnvelope)
                || evalEnvelope.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    $"Browser PDF export readiness check returned no response for '{safeHost}'.");
            }

            if (evalEnvelope.TryGetProperty("exceptionDetails", out var exDetails)
                && exDetails.ValueKind == JsonValueKind.Object)
            {
                string? rawError = null;
                if (exDetails.TryGetProperty("exception", out var exceptionObj)
                    && exceptionObj.ValueKind == JsonValueKind.Object)
                {
                    if (exceptionObj.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String)
                        rawError = descEl.GetString();
                    else if (exceptionObj.TryGetProperty("value", out var exValEl))
                        rawError = exValEl.ToString();
                }

                if (string.IsNullOrWhiteSpace(rawError)
                    && exDetails.TryGetProperty("text", out var textEl)
                    && textEl.ValueKind == JsonValueKind.String)
                {
                    rawError = textEl.GetString();
                }

                throw new InvalidOperationException(
                    $"Browser PDF export readiness check failed for '{safeHost}': {SanitizeDiagnostic(rawError, headerSecrets)}.");
            }

            if (!evalEnvelope.TryGetProperty("result", out var remoteObj)
                || remoteObj.ValueKind != JsonValueKind.Object
                || !remoteObj.TryGetProperty("value", out var valueObj)
                || valueObj.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    $"Browser PDF export readiness check returned an unexpected response for '{safeHost}'.");
            }

            if (valueObj.TryGetProperty("ready", out var readyEl) && readyEl.ValueKind == JsonValueKind.True)
                return;

            var status = valueObj.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String
                ? SanitizeDiagnostic(statusEl.GetString(), headerSecrets)
                : "not-ready";
            var reason = valueObj.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                ? SanitizeDiagnostic(reasonEl.GetString(), headerSecrets)
                : null;
            var message = valueObj.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
                ? SanitizeDiagnostic(msgEl.GetString(), headerSecrets)
                : null;

            var parts = new List<string> { $"status: {status}" };
            if (!string.IsNullOrWhiteSpace(reason)) parts.Add($"reason: {reason}");
            if (!string.IsNullOrWhiteSpace(message)) parts.Add(message!);

            throw new InvalidOperationException(
                $"Browser PDF export report is not ready for '{safeHost}' ({string.Join("; ", parts)}).");
        }

        private static async Task CleanupProcessAndProfileAsync(IBrowserProcess? process, string userDataDir)
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await process.WaitForExitAsync(exitCts.Token);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or OperationCanceledException)
                {
                    Trace.TraceWarning("Failed to stop headless browser process cleanly: {0}", ex.GetType().Name);
                }
                finally
                {
                    process.Dispose();
                }
            }

            if (Directory.Exists(userDataDir))
            {
                try
                {
                    Directory.Delete(userDataDir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("Failed to delete temporary browser profile directory: {0}", ex.GetType().Name);
                }
            }
        }

        private static IBrowserProcess StartBrowser(string browserPath, int port, string userDataDir)
        {
            var psi = new ProcessStartInfo
            {
                FileName = browserPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("--headless=new");
            psi.ArgumentList.Add("--disable-gpu");
            psi.ArgumentList.Add("--no-first-run");
            psi.ArgumentList.Add("--no-default-browser-check");
            psi.ArgumentList.Add("--disable-extensions");
            psi.ArgumentList.Add("--remote-allow-origins=*");
            psi.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
            psi.ArgumentList.Add($"--remote-debugging-port={port}");
            psi.ArgumentList.Add($"--user-data-dir={userDataDir}");
            psi.ArgumentList.Add("about:blank");

            var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start configured browser for PDF export.");
            return new ProcessBrowserProcess(process);
        }

        private static async Task<string> WaitForPageWebSocketAsync(
            int port,
            IBrowserProcess process,
            string safeHost,
            string[] headerSecrets,
            CancellationToken ct)
        {
            using var client = PolicyBoundHttp.CreateClient(timeout: TimeSpan.FromSeconds(2));
            var endpoint = $"http://127.0.0.1:{port}/json/list";

            while (!ct.IsCancellationRequested)
            {
                if (process.HasExited)
                {
                    var stderr = string.IsNullOrWhiteSpace(process.RecentErrorOutput)
                        ? string.Empty
                        : $" ({SanitizeDiagnostic(process.RecentErrorOutput, headerSecrets)})";
                    throw new InvalidOperationException(
                        $"Browser exited with code {process.ExitCode} before DevTools endpoint became ready for '{safeHost}'{stderr}.");
                }

                try
                {
                    var json = await client.GetStringAsync(endpoint, ct);
                    var pages = JsonSerializer.Deserialize<List<DevToolsPage>>(json, JsonOptions) ?? new();
                    var ws = pages.FirstOrDefault(p => string.Equals(p.Type, "page", StringComparison.OrdinalIgnoreCase))
                        ?.WebSocketDebuggerUrl;
                    if (!string.IsNullOrWhiteSpace(ws))
                        return ws!;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    Trace.WriteLine($"Waiting for browser DevTools endpoint on port {port}: {ex.GetType().Name}");
                }

                await Task.Delay(150, ct);
            }

            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"Timed out waiting for the browser DevTools endpoint for '{safeHost}'.");
        }

        private static int GetFreeTcpPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static string ResolveBrowserPath(string? configuredPath)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                if (File.Exists(configuredPath))
                    return configuredPath;
                throw new InvalidOperationException($"Configured browser path was not found: '{SanitizeDiagnostic(configuredPath)}'.");
            }

            foreach (var path in FindOnPath(BrowserExecutableNames()).Concat(FindCommonBrowserPaths()))
            {
                if (File.Exists(path))
                    return path;
            }

            throw new InvalidOperationException("No supported Chrome, Edge, or Chromium executable was found. Set BROWSER_PATH to an installed browser.");
        }

        private static IEnumerable<string> FindOnPath(IEnumerable<string> names)
        {
            var pathValue = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathValue.Split(Path.PathSeparator).Where(d => !string.IsNullOrWhiteSpace(d)))
            {
                foreach (var name in names)
                    yield return Path.Combine(dir.Trim(), name);
            }
        }

        private static IEnumerable<string> FindCommonBrowserPaths()
        {
            if (!OperatingSystem.IsWindows())
                yield break;

            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };

            foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                yield return Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
                yield return Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
                yield return Path.Combine(root, "Chromium", "Application", "chrome.exe");
            }
        }

        private static string[] ExtractHeaderSecrets(IReadOnlyDictionary<string, string>? headers)
        {
            if (headers is null || headers.Count == 0)
                return [];

            return headers.Values
                .Where(v => !string.IsNullOrWhiteSpace(v) && v.Length >= 4)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(v => v.Length)
                .ToArray();
        }

        internal static string SanitizeUrl(string? url, string[]? extraSecrets = null)
        {
            if (string.IsNullOrWhiteSpace(url))
                return "(unknown)";

            string sanitized = Uri.TryCreate(url, UriKind.Absolute, out var uri)
                ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}"
                : url;

            return SanitizeDiagnostic(sanitized, extraSecrets);
        }

        internal static string SanitizeDiagnostic(string? text, string[]? extraSecrets = null)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "unknown error";

            var sanitized = EmbeddedHttpUrlPattern().Replace(text, match =>
            {
                if (Uri.TryCreate(match.Value, UriKind.Absolute, out var uri))
                    return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
                return match.Value;
            });

            if (extraSecrets is { Length: > 0 })
            {
                foreach (var secret in extraSecrets)
                    sanitized = sanitized.Replace(secret, SecretRedactor.Mask, StringComparison.Ordinal);
            }

            sanitized = SecretRedactor.Redact(sanitized) ?? string.Empty;
            sanitized = LogSanitizer.Clean(sanitized) ?? string.Empty;
            sanitized = sanitized.Replace('\t', ' ');
            sanitized = WhitespaceRunPattern().Replace(sanitized, " ").Trim();

            const int MaxLength = 300;
            if (sanitized.Length > MaxLength)
                sanitized = sanitized[..(MaxLength - 3)] + "...";

            return string.IsNullOrEmpty(sanitized) ? "unknown error" : sanitized;
        }

        [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
        private static partial Regex EmbeddedHttpUrlPattern();

        [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant, 1000)]
        private static partial Regex WhitespaceRunPattern();

        private sealed record DevToolsPage(string? Type, string? WebSocketDebuggerUrl);

        private sealed class ProcessBrowserProcess : IBrowserProcess
        {
            private readonly Process _process;
            private readonly object _stderrLock = new();
            private readonly StringBuilder _stderr = new();

            public ProcessBrowserProcess(Process process)
            {
                _process = process;
                _process.OutputDataReceived += (_, _) => { };
                _process.ErrorDataReceived += (_, args) =>
                {
                    if (string.IsNullOrWhiteSpace(args.Data)) return;
                    lock (_stderrLock)
                    {
                        if (_stderr.Length >= 2048) return;
                        if (_stderr.Length > 0) _stderr.Append(' ');
                        _stderr.Append(args.Data);
                    }
                };
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
            }

            public bool HasExited => _process.HasExited;
            public int ExitCode => _process.ExitCode;

            public string? RecentErrorOutput
            {
                get
                {
                    lock (_stderrLock)
                    {
                        return _stderr.Length == 0 ? null : _stderr.ToString();
                    }
                }
            }

            public void Kill(bool entireProcessTree) => _process.Kill(entireProcessTree);
            public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);
            public void Dispose() => _process.Dispose();
        }

        private sealed class CdpClient(ClientWebSocket socket, string[] headerSecrets)
        {
            private int _nextId;
            private readonly Queue<(string Method, JsonElement Params)> _pendingEvents = new();

            public async Task<JsonDocument> SendAsync(string method, object? parameters, CancellationToken ct)
            {
                var id = Interlocked.Increment(ref _nextId);
                var message = parameters == null
                    ? JsonSerializer.Serialize(new { id, method })
                    : JsonSerializer.Serialize(new { id, method, @params = parameters });
                await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, ct);

                while (true)
                {
                    var doc = await ReceiveAsync(ct);
                    if (doc.RootElement.TryGetProperty("id", out var responseId)
                        && responseId.TryGetInt32(out var receivedId)
                        && receivedId == id)
                    {
                        if (doc.RootElement.TryGetProperty("error", out var error))
                        {
                            var detail = ExtractCdpErrorMessage(error);
                            doc.Dispose();
                            throw new InvalidOperationException(
                                $"Browser DevTools command '{method}' failed: {SanitizeDiagnostic(detail, headerSecrets)}.");
                        }
                        return doc;
                    }

                    BufferEvent(doc);
                    doc.Dispose();
                }
            }

            public async Task<(string Method, JsonElement Params)> NextEventAsync(CancellationToken ct)
            {
                lock (_pendingEvents)
                {
                    if (_pendingEvents.Count > 0)
                        return _pendingEvents.Dequeue();
                }

                while (true)
                {
                    using var doc = await ReceiveAsync(ct);
                    if (doc.RootElement.TryGetProperty("method", out var eventName))
                    {
                        var method = eventName.GetString();
                        if (!string.IsNullOrWhiteSpace(method))
                        {
                            var evtParams = doc.RootElement.TryGetProperty("params", out var p)
                                ? p.Clone()
                                : default;
                            return (method!, evtParams);
                        }
                    }
                }
            }

            private void BufferEvent(JsonDocument doc)
            {
                if (!doc.RootElement.TryGetProperty("method", out var eventName))
                    return;

                var method = eventName.GetString();
                if (string.IsNullOrWhiteSpace(method))
                    return;

                var evtParams = doc.RootElement.TryGetProperty("params", out var p)
                    ? p.Clone()
                    : default;

                lock (_pendingEvents)
                {
                    _pendingEvents.Enqueue((method!, evtParams));
                }
            }

            private static string ExtractCdpErrorMessage(JsonElement error)
            {
                if (error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("message", out var msgEl)
                    && msgEl.ValueKind == JsonValueKind.String)
                {
                    return msgEl.GetString() ?? error.ToString();
                }

                return error.ToString();
            }

            private async Task<JsonDocument> ReceiveAsync(CancellationToken ct)
            {
                var buffer = new byte[64 * 1024];
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new InvalidOperationException("Browser DevTools connection closed before PDF export completed.");
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                return JsonDocument.Parse(ms.ToArray());
            }
        }
    }
}
