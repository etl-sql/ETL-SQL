using ETL_SQL.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace ETL_SQL.Tests.Logging;

/// <summary>Request query values never reach a host log provider or the engine's application log.</summary>
public sealed class RequestQueryLogProtectionTests
{
    private const string Hosting = "Microsoft.AspNetCore.Hosting.Diagnostics";
    private const string Query = "?%40note=SYNTH%20MARK%2F%C3%A9&code=7&SYNTHBARE";

    [Fact]
    public void RequestLineKeepsItsShapeAndParameterNamesButNoValue()
    {
        var entry = Assert.Single(Capture(Query, log => log.CreateLogger(Hosting).LogInformation(
            "Request starting {Protocol} {Method} {Path}{QueryString}", "HTTP/1.1", "GET", "/api/manifest", Query)));

        Assert.Equal("Request starting HTTP/1.1 GET /api/manifest?%40note=********&code=********&********", entry.Text);
        Assert.Equal("?%40note=********&code=********&********", entry.Fields["QueryString"]);
        Assert.Equal("/api/manifest", entry.Fields["Path"]);
        Assert.Equal("GET", entry.Fields["Method"]);
    }

    [Theory]
    [InlineData("SYNTH MARK/é")]
    [InlineData("SYNTH%20MARK%2F%C3%A9")]
    [InlineData("SYNTH+MARK%2F%C3%A9")]
    [InlineData("SYNTH%20MARK/%C3%A9")]
    [InlineData("SYNTH MARK/\\u00E9")]
    [InlineData("synth mark/é")]
    [InlineData("SYNTHBARE")]
    public void EveryFormOfAValueIsMaskedInMessagesFieldsScopesAndExceptions(string form)
    {
        var entry = Assert.Single(Capture(Query, log =>
        {
            var logger = log.CreateLogger("App.Reports");
            using (logger.BeginScope(new Dictionary<string, object?> { ["Input"] = form }))
                logger.LogError(new InvalidOperationException("outer " + form, new FormatException("inner " + form)),
                    "Cannot convert '{Input}' for report {Report}", form, "Sales");
        }));

        Assert.Equal("Cannot convert '********' for report Sales", entry.Text);
        Assert.Equal("Sales", entry.Fields["Report"]);
        Assert.DoesNotContain(form, entry.All, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("System.InvalidOperationException: outer ********", entry.All, StringComparison.Ordinal);
        Assert.Contains("System.FormatException: inner ********", entry.All, StringComparison.Ordinal);
    }

    [Fact]
    public void AShortValueIsMaskedAsAWholeWordOnly()
    {
        var entry = Assert.Single(Capture("?n=7", log =>
            log.CreateLogger("App").LogInformation("Value {Value} rejected after 17 rows", 7)));

        Assert.Equal("Value ******** rejected after 17 rows", entry.Text);
        Assert.Equal("********", entry.Fields["Value"]);
    }

    [Fact]
    public void ARequestLineRejectedBeforeTheRequestExistsIsMasked()
    {
        var entry = Assert.Single(Capture(null, log => log.CreateLogger("Microsoft.AspNetCore.Server.Kestrel.BadRequests")
            .LogDebug(new InvalidOperationException("Invalid request line: 'GET /x?SYNTHBARE HTTP/9'"), "Bad request data")));

        Assert.DoesNotContain("SYNTHBARE", entry.All, StringComparison.Ordinal);
        Assert.Contains("GET /x?********", entry.All, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutARequestEventsPassThroughUnchanged()
    {
        var error = new InvalidOperationException("Is it ready? yes");
        var entry = Assert.Single(Capture(null, log =>
            log.CreateLogger("App").LogWarning(error, "SELECT {Sql}", "a ? b")));

        Assert.Equal("SELECT a ? b", entry.Text);
        Assert.Same(error, entry.Error);
    }

    [Fact]
    public void ConfiguredLevelsStillApplyToTheWrappedProviders()
    {
        var entries = Capture(Query, log =>
        {
            Assert.False(log.CreateLogger("Quiet.Area").IsEnabled(LogLevel.Information));
            log.CreateLogger("Quiet.Area").LogInformation("dropped");
            log.CreateLogger("Quiet.Area").LogWarning("kept");
        });

        Assert.Equal("kept", Assert.Single(entries).Text);
    }

    [Fact]
    public void EngineMessagesAreMaskedInTheApplicationLogButNotInTheOutputCallback()
    {
        var directory = Directory.CreateTempSubdirectory("etlsql_query_log_").FullName;
        try
        {
            string? shown = null;
            using (var logger = new LoggerService { SuppressConsole = true, RequestQuery = () => Query })
            {
                logger.OnMessage += (text, _, _) => shown = text;
                logger.InitializeAppLogger(directory);
                logger.Warning("Report note {Note} loaded from {Source}", "SYNTH MARK/é", "Sales");
                logger.Error("Refresh failed", new InvalidOperationException("bad SYNTHBARE"));
            }

            var text = string.Concat(Directory.GetFiles(directory).Select(File.ReadAllText));
            Assert.DoesNotContain("SYNTH", text, StringComparison.Ordinal);
            Assert.Contains("Report note ******** loaded from Sales", text, StringComparison.Ordinal);
            Assert.Contains("bad ********", text, StringComparison.Ordinal);
            Assert.Contains("SYNTHBARE", shown, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RetainedValuesStayMaskedAfterTheirRequestAndTheOldestAreDroppedFirst()
    {
        var query = "?a=SYNTHNOW";
        var retained = new RetainedQueryValues(() => query, capacity: 2);
        retained.Retain("SYNTH & ONE=1");
        retained.Retain("SYNTHTWO");
        retained.Retain("SYNTH & ONE=1");
        retained.Retain("SYNTHTHREE");
        retained.Retain("");

        Assert.Equal("******** ******** ******** SYNTHTWO",
            RequestQueryMask.MaskText("SYNTHNOW SYNTH & ONE=1 SYNTHTHREE SYNTHTWO", retained.Query()));
        query = null;
        Assert.Equal("SYNTHNOW ********", RequestQueryMask.MaskText("SYNTHNOW SYNTHTHREE", retained.Query()));
    }

    private static List<Entry> Capture(string? query, Action<ILoggerFactory> act)
    {
        var provider = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(provider).AddFilter("Quiet", LogLevel.Warning));
        services.AddRequestQueryLogProtection(() => query);
        using var built = services.BuildServiceProvider();
        act(built.GetRequiredService<ILoggerFactory>());
        return provider.Entries;
    }

    private sealed record Entry(string Text, Dictionary<string, object?> Fields, Exception? Error, string All);

    private sealed class CapturingProvider : ILoggerProvider, ISupportExternalScope, Microsoft.Extensions.Logging.ILogger
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
        public List<Entry> Entries { get; } = [];
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(p => p.Key, p => p.Value);
            var scope = new List<string>();
            _scopes.ForEachScope((s, list) => list.Add(s is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(";", pairs.Select(p => p.Key + "=" + p.Value)) : s?.ToString() ?? ""), scope);
            var text = formatter(state, exception);
            Entries.Add(new Entry(text, fields, exception,
                string.Join("\n", [text, state!.ToString(), .. fields.Select(p => p.Key + "=" + p.Value), .. scope, exception?.ToString()])));
        }
    }
}
