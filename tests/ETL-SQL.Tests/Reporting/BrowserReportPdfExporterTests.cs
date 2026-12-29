using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Reporting;
using Xunit;

namespace ETL_SQL.Tests.Reporting;

public class BrowserReportPdfExporterTests
{
    [Fact]
    public async Task FailedLaunch_DeletesTemporaryProfileDirectory()
    {
        string? capturedProfileDir = null;
        var exporter = new BrowserReportPdfExporter(
            startBrowser: (_, _, userDataDir) =>
            {
                capturedProfileDir = userDataDir;
                Assert.True(Directory.Exists(userDataDir));
                File.WriteAllText(Path.Combine(userDataDir, "Preferences"), "{}");
                throw new InvalidOperationException("Simulated browser launch failure");
            },
            resolveBrowserPath: _ => "fake-browser");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://portal.example.com/reports/1"
            }));

        Assert.Contains("launch failure", ex.Message);
        Assert.NotNull(capturedProfileDir);
        Assert.False(Directory.Exists(capturedProfileDir));
    }

    [Fact]
    public async Task PrematureBrowserExit_FailsFast_SanitizesDiagnostics_AndDeletesProfile()
    {
        string? capturedProfileDir = null;
        var process = new FakeBrowserProcess
        {
            HasExited = true,
            ExitCode = 21,
            RecentErrorOutput = "fatal: Authorization=top-secret-header-value https://user:pw@portal.example.com/r?token=abc123\r\nline2"
        };

        var exporter = new BrowserReportPdfExporter(
            startBrowser: (_, _, userDataDir) =>
            {
                capturedProfileDir = userDataDir;
                return process;
            },
            resolveBrowserPath: _ => "fake-browser",
            timeout: TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://user:secretpass@portal.example.com/reports/1?api_key=leakme",
                RequestHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer header-secret-token-999"
                }
            }));

        Assert.Contains("exited with code 21", ex.Message);
        Assert.DoesNotContain("top-secret-header-value", ex.Message);
        Assert.DoesNotContain("secretpass", ex.Message);
        Assert.DoesNotContain("leakme", ex.Message);
        Assert.DoesNotContain("abc123", ex.Message);
        Assert.DoesNotContain("\n", ex.Message);
        Assert.DoesNotContain("\r", ex.Message);
        Assert.True(process.Disposed);
        Assert.NotNull(capturedProfileDir);
        Assert.False(Directory.Exists(capturedProfileDir));
    }

    [Fact]
    public async Task NavigationErrorText_RefusesPrintToPdf_SanitizesHost_AndCleansProfile()
    {
        await using var cdp = new MockCdpServer((method, id, _) => method switch
        {
            "Page.navigate" => new(JsonSerializer.Serialize(new
            {
                id,
                result = new { frameId = "main-frame", loaderId = "loader-1", errorText = "net::ERR_CONNECTION_REFUSED" }
            })),
            _ => new(JsonSerializer.Serialize(new { id, result = new { } }))
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://alice:hunter2@portal.example.com/reports/42?access_token=secret-tok"
            }));

        Assert.Contains("net::ERR_CONNECTION_REFUSED", ex.Message);
        Assert.DoesNotContain("hunter2", ex.Message);
        Assert.DoesNotContain("secret-tok", ex.Message);
        Assert.DoesNotContain("Page.printToPDF", cdp.ReceivedMethods);
        Assert.True(state.Process.Killed);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    [Fact]
    public async Task NavigationHttpErrorStatus_RefusesPrintToPdf_AndCleansProfile()
    {
        await using var cdp = new MockCdpServer((method, id, _) =>
        {
            if (method == "Page.navigate")
            {
                return new(
                    JsonSerializer.Serialize(new { id, result = new { frameId = "main-frame", loaderId = "loader-1" } }),
                    [
                        JsonSerializer.Serialize(new
                        {
                            method = "Network.responseReceived",
                            @params = new
                            {
                                requestId = "req-1",
                                frameId = "main-frame",
                                loaderId = "loader-1",
                                type = "Document",
                                response = new
                                {
                                    url = "https://portal.example.com/reports/42?token=secret999",
                                    status = 404,
                                    statusText = "Not Found"
                                }
                            }
                        }),
                        JsonSerializer.Serialize(new { method = "Page.loadEventFired", @params = new { } })
                    ]);
            }

            return new(JsonSerializer.Serialize(new { id, result = new { } }));
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://portal.example.com/reports/42?token=secret999"
            }));

        Assert.Contains("HTTP 404", ex.Message);
        Assert.DoesNotContain("secret999", ex.Message);
        Assert.DoesNotContain("Page.printToPDF", cdp.ReceivedMethods);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    [Fact]
    public async Task NavigationLoadingFailed_RefusesPrintToPdf()
    {
        await using var cdp = new MockCdpServer((method, id, _) =>
        {
            if (method == "Page.navigate")
            {
                return new(
                    JsonSerializer.Serialize(new { id, result = new { frameId = "main-frame", loaderId = "loader-1" } }),
                    [
                        JsonSerializer.Serialize(new
                        {
                            method = "Network.loadingFailed",
                            @params = new
                            {
                                requestId = "req-1",
                                frameId = "main-frame",
                                loaderId = "loader-1",
                                type = "Document",
                                errorText = "net::ERR_NAME_NOT_RESOLVED",
                                canceled = false
                            }
                        })
                    ]);
            }

            return new(JsonSerializer.Serialize(new { id, result = new { } }));
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://portal.example.com/reports/42"
            }));

        Assert.Contains("ERR_NAME_NOT_RESOLVED", ex.Message);
        Assert.DoesNotContain("Page.printToPDF", cdp.ReceivedMethods);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    [Fact]
    public async Task NavigationErrorPage_RefusesPrintToPdf()
    {
        await using var cdp = new MockCdpServer((method, id, _) =>
        {
            if (method == "Page.navigate")
            {
                return new(
                    JsonSerializer.Serialize(new { id, result = new { frameId = "main-frame", loaderId = "loader-1" } }),
                    [
                        JsonSerializer.Serialize(new
                        {
                            method = "Page.frameNavigated",
                            @params = new
                            {
                                frame = new { id = "main-frame", url = "chrome-error://chromewebdata/" }
                            }
                        }),
                        JsonSerializer.Serialize(new { method = "Page.loadEventFired", @params = new { } })
                    ]);
            }

            return new(JsonSerializer.Serialize(new { id, result = new { } }));
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://portal.example.com/reports/42"
            }));

        Assert.Contains("error page", ex.Message);
        Assert.DoesNotContain("Page.printToPDF", cdp.ReceivedMethods);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    [Fact]
    public async Task ReadinessExceptionDetails_RefusesPrintToPdf_AndSanitizesSecrets()
    {
        const string headerToken = "custom-secret-header-token-value";
        await using var cdp = new MockCdpServer((method, id, _) => method switch
        {
            "Page.navigate" => new(
                JsonSerializer.Serialize(new { id, result = new { frameId = "main-frame", loaderId = "loader-1" } }),
                [
                    JsonSerializer.Serialize(new
                    {
                        method = "Network.responseReceived",
                        @params = new
                        {
                            requestId = "req-1",
                            frameId = "main-frame",
                            loaderId = "loader-1",
                            type = "Document",
                            response = new { url = "https://portal.example.com/reports/42", status = 200, statusText = "OK" }
                        }
                    }),
                    JsonSerializer.Serialize(new { method = "Page.loadEventFired", @params = new { } })
                ]),
            "Runtime.evaluate" => new(JsonSerializer.Serialize(new
            {
                id,
                result = new
                {
                    result = new { type = "object", subtype = "error" },
                    exceptionDetails = new
                    {
                        text = "Uncaught (in promise)",
                        exception = new
                        {
                            description = $"Error: Report export readiness timed out. Bearer leak-bearer-123 {headerToken} https://portal.example.com/api?secret=topsecret"
                        }
                    }
                }
            })),
            _ => new(JsonSerializer.Serialize(new { id, result = new { } }))
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://portal.example.com/reports/42",
                RequestHeaders = new Dictionary<string, string>
                {
                    ["X-Custom-Auth"] = headerToken
                }
            }));

        Assert.Contains("readiness check failed", ex.Message);
        Assert.DoesNotContain("leak-bearer-123", ex.Message);
        Assert.DoesNotContain(headerToken, ex.Message);
        Assert.DoesNotContain("topsecret", ex.Message);
        Assert.DoesNotContain("Page.printToPDF", cdp.ReceivedMethods);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    [Fact]
    public async Task ReadinessBlockedOrErrorState_RefusesPrintToPdf()
    {
        await using var cdp = new MockCdpServer((method, id, _) => method switch
        {
            "Page.navigate" => new(
                JsonSerializer.Serialize(new { id, result = new { frameId = "main-frame", loaderId = "loader-1" } }),
                [JsonSerializer.Serialize(new { method = "Page.loadEventFired", @params = new { } })]),
            "Runtime.evaluate" => new(JsonSerializer.Serialize(new
            {
                id,
                result = new
                {
                    result = new
                    {
                        type = "object",
                        value = new
                        {
                            ready = false,
                            status = "blocked",
                            reason = "required-parameters",
                            message = "Missing required parameter"
                        }
                    }
                }
            })),
            _ => new(JsonSerializer.Serialize(new { id, result = new { } }))
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
            {
                Mode = PdfExportMode.Browser,
                Host = "https://portal.example.com/reports/42"
            }));

        Assert.Contains("not ready", ex.Message);
        Assert.Contains("blocked", ex.Message);
        Assert.Contains("required-parameters", ex.Message);
        Assert.DoesNotContain("Page.printToPDF", cdp.ReceivedMethods);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    [Fact]
    public async Task SuccessfulNavigationAndReadiness_SubResource404Ignored_ReturnsPdfAndCleansProfile()
    {
        var expectedPdf = Encoding.ASCII.GetBytes("%PDF-1.4\n%test\n");
        await using var cdp = new MockCdpServer((method, id, _) => method switch
        {
            "Page.navigate" => new(
                JsonSerializer.Serialize(new { id, result = new { frameId = "main-frame", loaderId = "loader-1" } }),
                [
                    JsonSerializer.Serialize(new
                    {
                        method = "Network.responseReceived",
                        @params = new
                        {
                            requestId = "req-doc",
                            frameId = "main-frame",
                            loaderId = "loader-1",
                            type = "Document",
                            response = new { url = "https://portal.example.com/reports/42", status = 200, statusText = "OK" }
                        }
                    }),
                    JsonSerializer.Serialize(new
                    {
                        method = "Network.responseReceived",
                        @params = new
                        {
                            requestId = "req-img",
                            frameId = "main-frame",
                            loaderId = "loader-1",
                            type = "Image",
                            response = new { url = "https://portal.example.com/favicon.ico", status = 404, statusText = "Not Found" }
                        }
                    }),
                    JsonSerializer.Serialize(new { method = "Page.loadEventFired", @params = new { } })
                ]),
            "Runtime.evaluate" => new(JsonSerializer.Serialize(new
            {
                id,
                result = new
                {
                    result = new { type = "object", value = new { ready = true, status = "ready" } }
                }
            })),
            "Page.printToPDF" => new(JsonSerializer.Serialize(new
            {
                id,
                result = new { data = Convert.ToBase64String(expectedPdf) }
            })),
            _ => new(JsonSerializer.Serialize(new { id, result = new { } }))
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var pdf = await exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
        {
            Mode = PdfExportMode.Browser,
            Host = "https://portal.example.com/reports/42"
        });

        Assert.Equal(expectedPdf, pdf);
        Assert.Contains("Network.enable", cdp.ReceivedMethods);
        Assert.Contains("Page.printToPDF", cdp.ReceivedMethods);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    [Fact]
    public async Task CallerCancellation_ThrowsOperationCanceled_StopsProcess_AndCleansProfile()
    {
        using var cts = new CancellationTokenSource();
        var readinessStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var cdp = new MockCdpServer(async (method, id, ct) =>
        {
            if (method == "Page.navigate")
            {
                return new(
                    JsonSerializer.Serialize(new { id, result = new { frameId = "main-frame", loaderId = "loader-1" } }),
                    [JsonSerializer.Serialize(new { method = "Page.loadEventFired", @params = new { } })]);
            }

            if (method == "Runtime.evaluate")
            {
                readinessStarted.TrySetResult();
                var waitForCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = ct.Register(() => waitForCancel.TrySetCanceled(ct));
                await waitForCancel.Task;
            }

            return new(JsonSerializer.Serialize(new { id, result = new { } }));
        });
        cdp.Start();

        var (exporter, state) = CreateExporter(cdp);

        var exportTask = exporter.ExportAsync(new ReportManifest(), new PdfExportOptions
        {
            Mode = PdfExportMode.Browser,
            Host = "https://portal.example.com/reports/42"
        }, cts.Token);

        await readinessStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exportTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain("Page.printToPDF", cdp.ReceivedMethods);
        Assert.True(state.Process.Killed);
        Assert.True(state.Process.Disposed);
        Assert.False(Directory.Exists(state.ProfileDir));
    }

    private static (BrowserReportPdfExporter Exporter, CaptureState State) CreateExporter(MockCdpServer cdp)
    {
        var state = new CaptureState();
        var exporter = new BrowserReportPdfExporter(
            startBrowser: (_, port, userDataDir) =>
            {
                cdp.BindDevToolsPort(port);
                state.ProfileDir = userDataDir;
                return state.Process;
            },
            resolveBrowserPath: _ => "fake-browser",
            timeout: TimeSpan.FromSeconds(15));
        return (exporter, state);
    }

    private sealed class CaptureState
    {
        public string ProfileDir { get; set; } = string.Empty;
        public FakeBrowserProcess Process { get; } = new();
    }

    private sealed class FakeBrowserProcess : BrowserReportPdfExporter.IBrowserProcess
    {
        public bool HasExited { get; set; }
        public int ExitCode { get; set; }
        public string? RecentErrorOutput { get; set; }
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }

        public void Kill(bool entireProcessTree)
        {
            Killed = true;
            HasExited = true;
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    private sealed record CdpReply(string ResponseJson, string[]? FollowUpEventsJson = null);

    private sealed class MockCdpServer : IAsyncDisposable
    {
        private readonly Func<string, int, CancellationToken, Task<CdpReply>> _handler;
        private readonly CancellationTokenSource _cts = new();
        private HttpListener? _listener;
        private Task? _acceptLoop;
        private int _port;

        public ConcurrentQueue<string> ReceivedMethods { get; } = new();

        public MockCdpServer(Func<string, int, CancellationToken, CdpReply> handler)
            : this((m, id, _) => Task.FromResult(handler(m, id, CancellationToken.None)))
        {
        }

        public MockCdpServer(Func<string, int, CancellationToken, Task<CdpReply>> handler)
        {
            _handler = handler;
        }

        public void Start()
        {
            // Deferred until BindDevToolsPort is called with the port chosen by the exporter.
        }

        public void BindDevToolsPort(int port)
        {
            _port = port;
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener is { IsListening: true })
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            if (ctx.Request.Url?.AbsolutePath == "/json/list")
            {
                var json = JsonSerializer.Serialize(new[]
                {
                    new { type = "page", webSocketDebuggerUrl = $"ws://127.0.0.1:{_port}/devtools/page/1" }
                });
                var bytes = Encoding.UTF8.GetBytes(json);
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, ct);
                ctx.Response.Close();
                return;
            }

            if (ctx.Request.IsWebSocketRequest)
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                using var ws = wsCtx.WebSocket;
                var buffer = new byte[64 * 1024];

                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult recv;
                    try
                    {
                        do
                        {
                            recv = await ws.ReceiveAsync(buffer, ct);
                            if (recv.MessageType == WebSocketMessageType.Close)
                                return;
                            ms.Write(buffer, 0, recv.Count);
                        } while (!recv.EndOfMessage);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (WebSocketException)
                    {
                        return;
                    }

                    using var doc = JsonDocument.Parse(ms.ToArray());
                    var method = doc.RootElement.GetProperty("method").GetString()!;
                    var id = doc.RootElement.GetProperty("id").GetInt32();
                    ReceivedMethods.Enqueue(method);

                    var reply = await _handler(method, id, ct);
                    await SendTextAsync(ws, reply.ResponseJson, ct);
                    if (reply.FollowUpEventsJson is not null)
                    {
                        foreach (var evtJson in reply.FollowUpEventsJson)
                            await SendTextAsync(ws, evtJson, ct);
                    }
                }
            }
            else
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
            }
        }

        private static Task SendTextAsync(WebSocket ws, string text, CancellationToken ct) =>
            ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            var listener = Interlocked.Exchange(ref _listener, null);
            if (listener is not null)
            {
                if (listener.IsListening) listener.Stop();
                listener.Close();
            }
            if (_acceptLoop is not null)
            {
                await _acceptLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            _cts.Dispose();
        }
    }
}
