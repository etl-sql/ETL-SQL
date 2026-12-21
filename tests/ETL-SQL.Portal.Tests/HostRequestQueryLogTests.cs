using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ETL_SQL.WorkstationEditor;
using Microsoft.AspNetCore.Hosting;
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
