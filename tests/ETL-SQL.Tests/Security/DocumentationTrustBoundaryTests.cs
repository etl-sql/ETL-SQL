using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Metadata;
using ETL_SQL.Tests.Docs;
using Xunit;
using static ETL_SQL.Tests.Docs.HelpTestHarness;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Adversarial regression tests for the HELP documentation trust boundary. Only text proven to be
/// an embedded resource may skip credential-pattern redaction; user snippets, runtime registry
/// prose, connector metadata and any combination of them must not. Synthetic credentials only.
/// </summary>
public sealed class DocumentationTrustBoundaryTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs)
            try { Directory.Delete(d, true); } catch (IOException) { /* best effort */ }
    }

    public static IEnumerable<object[]> LoggerKinds() => [["EngineLogger"], ["LoggerService"]];

    private static (ILogger Logger, List<string> Captured, IDisposable? Owner) NewLogger(string kind)
    {
        var captured = new List<string>();
        ILogger logger;
        IDisposable? owner = null;
        if (kind == "EngineLogger")
        {
            logger = new EngineLogger("trust") { SuppressConsole = true };
        }
        else
        {
            var service = new LoggerService { SuppressConsole = true };
            logger = service;
            owner = service;
        }
        logger.OnMessage += (m, _, _) => captured.Add(m);
        return (logger, captured, owner);
    }

    private string SnippetDir(params (string File, string Trigger, string Description, string Body)[] snippets)
    {
        var dir = Path.Combine(Path.GetTempPath(), "etlsql-trust-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        foreach (var s in snippets)
            File.WriteAllText(Path.Combine(dir, s.File),
                $"---\ntrigger: {s.Trigger}\nlabel: label\ndescription: {s.Description}\n---\n{s.Body}\n");
        return dir;
    }

    private static async Task<string> RunHelp(string kind, Func<ILogger, Harness> build, string command)
    {
        var (logger, captured, owner) = NewLogger(kind);
        using (owner)
        {
            var h = build(logger);
            await RunAsync(h, command);
            return string.Join("\n", captured);
        }
    }

    // ── Reproduction of the review findings, on both logger implementations ──

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task AmbiguousSnippetHelp_NeverEmitsUnregisteredCredentialFromUserMetadata(string kind)
    {
        var marker = Marker("unregistered");
        var dir = SnippetDir(
            ("a.md", "$zz_alpha", $"Alpha PWD={marker}", "SELECT 1;"),
            ("b.md", "$zz_beta", $"Beta PASSWORD={marker}", "SELECT 2;"));
        var library = new SnippetLibrary(dir);

        foreach (var command in new[] { "HELP '$zz'", "HELP SNIPPETS zz", "HELP SNIPPETS zz_alpha", "HELP SNIPPETS", "HELP ZZ" })
        {
            var output = await RunHelp(kind, l => Create(l, library), command);
            Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task UserSnippetWithCredentialShapedTrigger_IsRejectedAndNeverEchoed(string kind)
    {
        var marker = Marker("trigger");
        // The trigger itself carries the credential shape (the reviewed bypass vector).
        var dir = SnippetDir(
            ("bad.md", $"$PWD={marker}", "desc", "SELECT 1;"),
            ("also-bad.md", $"$has space {marker}", "desc", "SELECT 1;"));
        var library = new SnippetLibrary(dir);

        Assert.DoesNotContain(library.GetAll(), s => s.Trigger.Contains(marker, StringComparison.Ordinal));
        Assert.Equal(2, library.SkippedUserFiles.Count);

        foreach (var command in new[] { "HELP SNIPPETS", "HELP '$'", "HELP SNIPPETS PWD" })
        {
            var output = await RunHelp(kind, l => Create(l, library), command);
            Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task UserSnippetOverridingBuiltInTrigger_DoesNotInheritTrustedStatus(string kind)
    {
        var marker = Marker("override");
        var builtIn = new SnippetLibrary("").GetAll().First();
        var dir = SnippetDir(("override.md", builtIn.Trigger, $"Override PWD={marker}", $"-- PASSWORD={marker}\nSELECT 1;"));
        var library = new SnippetLibrary(dir);

        var output = await RunHelp(kind, l => Create(l, library), $"HELP SNIPPETS {builtIn.Trigger.TrimStart('$')}");
        Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
        Assert.Contains("********", output, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task RuntimeFunctionProse_IsFullyRedacted(string kind)
    {
        var marker = Marker("function");
        var output = await RunHelp(kind, l =>
        {
            var h = Create(l);
            h.Functions.Register("REVIEW_FALLBACK", (_, _) => (object?)null);
            h.Functions.RegisterHelp("REVIEW_FALLBACK", "REVIEW_FALLBACK(x): PASSWORD=" + marker);
            return h;
        }, "HELP FUNCTION REVIEW_FALLBACK");
        Assert.Contains("REVIEW_FALLBACK(x)", output, StringComparison.Ordinal);
        Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task RuntimeRegisteredMarkdown_IsNotTrustedEvenUnderAnEmbeddedTopicName(string kind)
    {
        var marker = Marker("registered-md");
        var output = await RunHelp(kind, l =>
        {
            var h = Create(l);
            h.Docs.RegisterHelp("CONNECTION", "# Review\nPASSWORD=" + marker, "REVIEW_CONNECTOR");
            h.Docs.RegisterHelp("REVIEW_STATEMENT", "# Review\nPWD=" + marker);
            return h;
        }, "HELP CONNECTION REVIEW_CONNECTOR");
        Assert.DoesNotContain(marker, output, StringComparison.Ordinal);

        output = await RunHelp(kind, l =>
        {
            var h = Create(l);
            h.Docs.RegisterHelp("REVIEW_STATEMENT", "# Review\nPWD=" + marker);
            return h;
        }, "HELP REVIEW_STATEMENT");
        Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task MixedContent_EmbeddedPageWithRuntimeOptions_DoesNotElevateTheRuntimePart(string kind)
    {
        var marker = Marker("mixed");
        var output = await RunHelp(kind, l =>
        {
            var h = Create(l);
            h.Connectors.Register(new StubConnector("SNOWFLAKE", "runtime prose", new()
            {
                ["MODE"] = ["ADVERTISED"],
                ["REVIEW_METADATA"] = ["PWD=" + marker],
            }));
            return h;
        }, "HELP CONNECTION SNOWFLAKE");

        Assert.Contains("# SNOWFLAKE", output, StringComparison.Ordinal);                 // embedded part intact
        Assert.Contains("Supported Runtime Options:", output, StringComparison.Ordinal);  // runtime part present
        Assert.DoesNotContain(marker, output, StringComparison.Ordinal);                  // but redacted
    }

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task ConnectorRegistryProse_IsFullyRedacted(string kind)
    {
        var marker = Marker("connector");
        var output = await RunHelp(kind, l =>
        {
            var h = Create(l);
            h.Connectors.Register(new StubConnector("REVIEW_CONNECTOR", "Synthetic. PWD=" + marker,
                new() { ["REVIEW_METADATA"] = ["PASSWORD=" + marker] }));
            return h;
        }, "HELP CONNECTION REVIEW_CONNECTOR");
        Assert.DoesNotContain(marker, output, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(LoggerKinds))]
    public async Task RegisteredRuntimeSecret_IsMaskedInEveryHelpPath(string kind)
    {
        var secret = Marker("registered");
        SecretRedactor.RegisterRuntimeSecret(secret);
        var output = await RunHelp(kind, l =>
        {
            var h = Create(l);
            h.Functions.Register("REVIEW_ECHO", (_, _) => (object?)null);
            h.Functions.RegisterHelp("REVIEW_ECHO", "REVIEW_ECHO echoes " + secret);
            return h;
        }, "HELP FUNCTION REVIEW_ECHO");
        Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.Mask, output, StringComparison.Ordinal);
    }

    // ── The provenance mechanism itself ──

    [Fact]
    public void TrustedDocumentation_IsOnlyIssuedForExactEmbeddedText()
    {
        var embedded = DiscoverabilityByDesignTestsAccess.EmbeddedTextThatOrdinaryRedactionAlters();
        Assert.NotNull(TrustedDocumentation.TryCreate(embedded));

        // Concatenation or any edit of embedded text never produces trusted text.
        Assert.Null(TrustedDocumentation.TryCreate(embedded + "\nPWD=" + Marker("append")));
        Assert.Null(TrustedDocumentation.TryCreate(Marker("prefix") + embedded));
        Assert.Null(TrustedDocumentation.TryCreate(embedded.Replace("PASSWORD", "PASSWORD ", StringComparison.Ordinal) + " "));
        Assert.Null(TrustedDocumentation.TryCreate(null));
        Assert.Null(TrustedDocumentation.TryCreate(string.Empty));
        Assert.Null(TrustedDocumentation.TryCreate("PASSWORD: " + Marker("literal")));
    }

    [Fact]
    public void UserSnippetText_NeverEarnsTrustedStatus()
    {
        var marker = Marker("snippet-body");
        var dir = SnippetDir(("user.md", "$zz_user", $"PWD={marker}", $"-- PASSWORD={marker}\nSELECT 1;"));
        var user = new SnippetLibrary(dir).GetAll().Single(s => s.Trigger == "$zz_user");

        Assert.False(user.IsBuiltIn);
        Assert.Null(TrustedDocumentation.TryCreate(user.Description));
        Assert.Null(TrustedDocumentation.TryCreate(user.TuiBody));
    }

    [Fact]
    public void BuiltInSnippetText_IsTrusted()
    {
        var builtIn = new SnippetLibrary("").GetAll().First(s => s.IsBuiltIn);
        Assert.NotNull(TrustedDocumentation.TryCreate(builtIn.TuiBody));
        Assert.NotNull(TrustedDocumentation.TryCreate(builtIn.Description));
    }

    // ── Both logger implementations enforce equivalent behavior ──

    [Fact]
    public void BothLoggers_RenderTrustedDocumentationIdentically_AndRedactOrdinaryTextIdentically()
    {
        var secret = Marker("parity-registered");
        SecretRedactor.RegisterRuntimeSecret(secret);
        var unregistered = Marker("parity-unregistered");
        var embedded = DiscoverabilityByDesignTestsAccess.EmbeddedTextThatOrdinaryRedactionAlters();
        var trusted = TrustedDocumentation.TryCreate(embedded)!;

        var results = new List<(List<string> Static, List<string> Ordinary)>();
        foreach (var kind in new[] { "EngineLogger", "LoggerService" })
        {
            var (logger, captured, owner) = NewLogger(kind);
            using (owner)
            {
                logger.WriteStaticDocumentation(trusted);
                var staticOut = captured.ToList();
                captured.Clear();
                logger.WriteLine($"PWD={unregistered}; PASSWORD: {unregistered}; {secret}");
                results.Add((staticOut, captured.ToList()));
            }
        }

        foreach (var (staticOut, ordinary) in results)
        {
            Assert.Contains(embedded.Split('\n')[0].TrimEnd('\r'), staticOut[0], StringComparison.Ordinal);
            Assert.DoesNotContain(unregistered, ordinary[0], StringComparison.Ordinal);
            Assert.DoesNotContain(secret, ordinary[0], StringComparison.Ordinal);
        }
        // Same trusted text, same content once each logger's own line prefix is removed.
        Assert.EndsWith(embedded, results[0].Static[0], StringComparison.Ordinal);
        Assert.EndsWith(embedded, results[1].Static[0], StringComparison.Ordinal);
    }

    [Fact]
    public void LoggersWithoutAnOverride_FallBackToFullRedaction()
    {
        var embedded = DiscoverabilityByDesignTestsAccess.EmbeddedTextThatOrdinaryRedactionAlters();
        // Exercise the interface default through a logger that does not override it.
        var plain = new DefaultOnlyLogger();
        ((ILogger)plain).WriteStaticDocumentation(TrustedDocumentation.TryCreate(embedded)!);
        Assert.Equal(SecretRedactor.Redact(embedded), plain.Lines.Single());
    }

    [Fact]
    public void AdjacentHoverPath_RedactsRuntimeMetadataAndRegisteredSecrets()
    {
        var unregistered = Marker("hover-unregistered");
        var registered = Marker("hover-registered");
        SecretRedactor.RegisterRuntimeSecret(registered);

        var docs = new LanguageHelpRegistry();
        docs.RegisterHelp("REVIEW_DYNAMIC_TOPIC", $"# Dynamic\nPWD={unregistered}; {registered}");
        var functions = new ETL_SQL.Engine.Functions.FunctionRegistry();
        functions.Register("REVIEW_HOVER_FN", (_, _) => (object?)null);
        functions.RegisterHelp("REVIEW_HOVER_FN", $"REVIEW_HOVER_FN(): PASSWORD={unregistered}; {registered}");

        var hover = new ETL_SQL.Analysis.Services.LanguageHoverService(docs, functions);

        var (fnMd, _) = hover.Lookup("REVIEW_HOVER_FN");
        Assert.NotNull(fnMd);
        Assert.DoesNotContain(unregistered, fnMd!, StringComparison.Ordinal);
        Assert.DoesNotContain(registered, fnMd!, StringComparison.Ordinal);

        var (dynMd, _) = hover.Lookup("REVIEW_DYNAMIC_TOPIC");
        Assert.NotNull(dynMd);
        Assert.DoesNotContain(unregistered, dynMd!, StringComparison.Ordinal);
        Assert.DoesNotContain(registered, dynMd!, StringComparison.Ordinal);
    }

    private sealed class DefaultOnlyLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public string? SessionId { get; set; }
        public bool IsDebugEnabled => false;
        public bool IsVerboseEnabled => false;
        public bool IsVerbose { get; set; }
        public bool SuppressConsole { get; set; } = true;
        public bool IsJsonMode { get; set; }
        public event Action<string, string?, ConsoleColor>? OnMessage { add { } remove { } }
        public void Log(LogLevel level, string message, Exception? ex = null) =>
            Lines.Add(SecretRedactor.Redact(message) ?? string.Empty);
    }
}

/// <summary>Bridges the shared embedded-text probe used by both test classes.</summary>
internal static class DiscoverabilityByDesignTestsAccess
{
    internal static string EmbeddedTextThatOrdinaryRedactionAlters() =>
        ETL_SQL.Tests.Docs.DiscoverabilityByDesignTests.FindEmbeddedTextThatOrdinaryRedactionAlters();
}
