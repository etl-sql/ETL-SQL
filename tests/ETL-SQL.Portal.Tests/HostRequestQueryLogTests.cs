using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.WorkstationEditor;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ETL_SQL.Portal.Tests;

/// <summary>The Portal, Orchestrator and workstation hosts log requests without their query values, at any level.</summary>
[Trait("Category", "Portal")]
public sealed class HostRequestQueryLogTests
{
    private const string ProbePath = "/api/synthetic-probe?name=SYNTH%20MARK%2F001&SYNTHBARE002";

    [Fact]
    public async Task PortalApplicationLog()
    {
        using var factory = new VerbosePortal();
        var directory = Path.Combine(factory.TempDir, "querylogs");
        using (var host = factory.WithWebHostBuilder(b => Verbose(b, directory)))
        {
            using var client = host.CreateClient();
            using var response = await client.GetAsync(ProbePath);
        }
        AssertMasked(ReadLogs(directory));
    }

    [Fact]
    public async Task OrchestratorApplicationLog()
    {
        using var factory = new VerboseOrchestrator();
        var directory = Path.Combine(factory.TempDir, "querylogs");
        using (var host = factory.WithWebHostBuilder(b => Verbose(b, directory)))
        {
            using var client = host.CreateClient();
            using var response = await client.GetAsync(ProbePath);
        }
        AssertMasked(ReadLogs(directory));
    }

    [Fact]
    public async Task WorkstationProviders()
    {
        var root = Directory.CreateTempSubdirectory("etlsql_ws_log_").FullName;
        var file = Path.Combine(root, "a.etlsql");
        await File.WriteAllTextAsync(file, "PRINT 'x';");
        var captured = new TextProvider();
        try
        {
            await using var app = WorkstationEditorApp.Create([],
                new WorkstationEditorOptions(root, file, 0, false, "SYNTHTOKEN003", StudioMode: true, InstanceId: Guid.NewGuid().ToString("D")),
                services => services.AddLogging(RaiseRequestLevel).AddSingleton<ILoggerProvider>(captured));
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(WorkstationEditorApp.GetListeningUrl(app)) };
            using var probe = await client.GetAsync(ProbePath + "&token=SYNTHTOKEN003");
            await app.StopAsync();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        AssertMasked(captured.ToString());
    }

    [Fact]
    public async Task PortalRequestThatLogsFromSeveralThreads()
    {
        using var factory = new VerbosePortal();
        var directory = Path.Combine(factory.TempDir, "querylogs");
        using (var host = factory.WithWebHostBuilder(b => { Verbose(b, directory); b.ConfigureServices(AddParallelProbe); }))
        {
            using var client = host.CreateClient();
            await AssertParallelLoggingAsync(client);
        }
        AssertParallelMasked(ReadLogs(directory));
    }

    [Fact]
    public async Task OrchestratorRequestThatLogsFromSeveralThreads()
    {
        using var factory = new VerboseOrchestrator();
        var directory = Path.Combine(factory.TempDir, "querylogs");
        using (var host = factory.WithWebHostBuilder(b => { Verbose(b, directory); b.ConfigureServices(AddParallelProbe); }))
        {
            using var client = host.CreateClient();
            await AssertParallelLoggingAsync(client);
        }
        AssertParallelMasked(ReadLogs(directory));
    }

    [Fact]
    public async Task WorkstationRequestThatLogsFromSeveralThreads()
    {
        var root = Directory.CreateTempSubdirectory("etlsql_ws_log_").FullName;
        var file = Path.Combine(root, "a.etlsql");
        await File.WriteAllTextAsync(file, "PRINT 'x';");
        var captured = new TextProvider();
        try
        {
            await using var app = WorkstationEditorApp.Create([],
                new WorkstationEditorOptions(root, file, 0, false, "SYNTHTOKEN003", StudioMode: true, InstanceId: Guid.NewGuid().ToString("D")),
                services => AddParallelProbe(services.AddLogging(RaiseRequestLevel).AddSingleton<ILoggerProvider>(captured)));
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(WorkstationEditorApp.GetListeningUrl(app)) };
            await AssertParallelLoggingAsync(client);
            await app.StopAsync();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        AssertParallelMasked(captured.ToString());
    }

    private const int ParallelRequests = 40;

    private static async Task AssertParallelLoggingAsync(HttpClient client)
    {
        var failed = new List<string>();
        for (var i = 0; i < ParallelRequests && failed.Count == 0; i++)
        {
            using var response = await client.GetAsync(ParallelProbe.Path + "?name=SYNTH%20MARK%2F001");
            if (!response.IsSuccessStatusCode) failed.Add(await response.Content.ReadAsStringAsync());
        }
        Assert.True(failed.Count == 0, "A request failed because its log lines were written at the same time: " + failed.FirstOrDefault());
    }

    private static void AssertParallelMasked(string logs)
    {
        Assert.Equal(ParallelRequests * ParallelProbe.Rounds * ParallelProbe.Threads, logs.Split("parallel probe ********").Length - 1);
        Assert.DoesNotContain("SYNTH", logs, StringComparison.Ordinal);
    }

    private static void AddParallelProbe(IServiceCollection services) => services.AddSingleton<IStartupFilter, ParallelProbe>();

    // Like a health report: one request whose parts run at the same time and write log lines.
    private sealed class ParallelProbe : IStartupFilter
    {
        public const string Path = "/parallel-probe";
        public const int Rounds = 50;
        public const int Threads = 4;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                if (context.Request.Path != Path) { await following(); return; }
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Probe");
                // Every component that adds a feature makes the request look up its cached ones again.
                using var round = new Barrier(Threads, _ => context.Features.Set(this));
                var errors = new ConcurrentQueue<Exception>();
                await Task.WhenAll(Enumerable.Range(0, Threads).Select(_ => Task.Factory.StartNew(() =>
                {
                    for (var i = 0; i < Rounds; i++)
                    {
                        round.SignalAndWait();
                        try { logger.LogError("parallel probe {Value}", "SYNTH MARK/001"); }
                        catch (Exception ex) { errors.Enqueue(ex); } // The other threads still wait for this one.
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
                if (!errors.TryPeek(out var first)) return;
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsync(first.ToString());
            });
            next(app);
        };
    }

    private static void AssertMasked(string logs)
    {
        Assert.True(logs.Contains("/api/synthetic-probe?name=", StringComparison.Ordinal), "No request line in:\n" + logs);
        Assert.DoesNotContain("SYNTH", logs, StringComparison.Ordinal);
        Assert.Matches(@"GET http://\S+/api/synthetic-probe\?name=\*{8}&\*{8}", logs);
    }

    private static void Verbose(IWebHostBuilder builder, string directory) =>
        builder.ConfigureLogging(RaiseRequestLevel).ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:AppLog:Directory"] = directory }));

    // The shipped configuration keeps web server categories at Warning, so request lines need a raised level.
    private static void RaiseRequestLevel(ILoggingBuilder logging) =>
        logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Trace);

    private static string ReadLogs(string directory) => string.Concat(Directory.GetFiles(directory).Select(file =>
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }));

    private sealed class VerbosePortal : PortalWebFactory { protected override bool EnableApplicationFileLogging => true; }
    private sealed class VerboseOrchestrator : OrchestratorWebFactory { protected override bool EnableApplicationFileLogging => true; }

    private sealed class TextProvider : ILoggerProvider, ILogger
    {
        private readonly StringWriter _text = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }
        public override string ToString() { lock (_text) return _text.ToString(); }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_text) _text.WriteLine(formatter(state, exception) + exception);
        }
    }
}
