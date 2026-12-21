using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Reporting;
using Microsoft.Extensions.DependencyInjection;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace ETL_SQL.Tests.Reporting.ParameterProtection;

/// <summary>
/// A report's automatic metadata (the manifest's parameters, and the filter banner and every
/// serialization built from them) carries only variables the report declares with nothing protected
/// about them or their values. Values are synthetic markers; PDFs are read stream by stream, inflated.
/// </summary>
public sealed class ReportParametersExcludeProtectedValuesTests : IDisposable
{
    // Unbroken: the renderer may split a drawn run after a hyphen or space, which would hide a marker.
    private const string Marker = "SYNTHRPTPARAM7731";
    private const string ShownMarker = "SYNTHRPTSHOWN4410";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etl-report-params-" + Guid.NewGuid().ToString("N"));

    public ReportParametersExcludeProtectedValuesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private string Q(string name) => Path.Combine(_dir, name).Replace("'", "''");

    private static string Report(string declarations) => $"""
        SET REPORT TITLE = 'Parameter Check';
        {declarations}
        SELECT 1 AS id INTO #t;
        CREATE VISUAL Tbl AS TABLE (SOURCE = #t);
        CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = Tbl));
        CREATE NAVIGATION Nav AS TAB (DEFAULT = P1, PAGES (P1));
        """;

    /// <summary>Runs a calling script that exports the report, with runtime inputs as the CLI injects them.</summary>
    private async Task<string> ExportAsync(string reportDeclarations, string format, IReadOnlyDictionary<string, string>? inputs = null,
        string callerPrelude = "", string? masterPassword = null, string withClause = "")
    {
        File.WriteAllText(Path.Combine(_dir, "report.rptsql"), Report(reportDeclarations));
        var extension = format switch { "PDF" => "pdf", "MARKDOWN" => "md", _ => "csv" };
        var output = Path.Combine(_dir, "out." + extension);
        var sql = $"""
            {callerPrelude}
            EXPORT REPORT '{Q("report.rptsql")}' FORMAT {format} TO '{Q("out." + extension)}'{withClause};
            """;

        await using var provider = DashboardTestHelper.BuildScopeProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        if (masterPassword is not null)
            evaluator.MasterPassword = masterPassword;
        foreach (var (name, value) in inputs ?? new Dictionary<string, string>())
            evaluator.DeclareVariable(name, value, new VariableMetadata { IsInput = true, IsDeclared = false });
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        evaluator.ApplyScriptInputMetadata(script);
        await evaluator.Evaluate(script);

        var bytes = File.ReadAllBytes(output);
        return format == "PDF" ? EveryPdfText(bytes) : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Builds the manifest the way the report builder and player do: the report runs at top level.</summary>
    private static async Task<ReportManifest> BuildAsync(string reportDeclarations, IReadOnlyDictionary<string, string>? inputs = null)
    {
        var source = Report(reportDeclarations);
        await using var provider = DashboardTestHelper.BuildScopeProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        foreach (var (name, value) in inputs ?? new Dictionary<string, string>())
            evaluator.DeclareVariable(name, value, new VariableMetadata { IsInput = true, IsDeclared = false });
        var script = new Parser(new Lexer(source).Tokenize(), source).Parse();
        evaluator.ApplyScriptInputMetadata(script);
        await evaluator.Evaluate(script);
        return await new ManifestBuilder(evaluator).BuildAsync("report.rptsql");
    }

    /// <summary>The raw file, every stream inflated where it is compressed, and the document information.</summary>
    private static string EveryPdfText(byte[] pdf)
    {
        var text = new StringBuilder(Encoding.Latin1.GetString(pdf));
        using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
        foreach (var item in document.Internals.GetAllObjects())
        {
            if (item is PdfDictionary { Stream.Value: { Length: > 0 } bytes })
                text.Append('\n').Append(Encoding.Latin1.GetString(Inflate(bytes)));
        }

        foreach (var key in document.Info.Elements.Keys)
            text.Append('\n').Append(document.Info.Elements[key]);
        return text.ToString();
    }

    private static byte[] Inflate(byte[] bytes)
    {
        if (bytes.Length < 2 || bytes[0] != 0x78)
            return bytes;
        using var input = new MemoryStream(bytes);
        using var inflate = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        inflate.CopyTo(output);
        return output.ToArray();
    }

    public static TheoryData<string> ProtectedInputForms() => new()
    {
        "SECRET INPUT",
        "ENCRYPTED INPUT",
        "SENSITIVE INPUT",
        "VARCHAR(100) PASSWORD INPUT",
        "PASSWORD INPUT",
    };

    [Theory]
    [MemberData(nameof(ProtectedInputForms))]
    public async Task AProtectedInputIsNeverWrittenToAnExportedPdf(string form)
    {
        var pdf = await ExportAsync($"DECLARE @p {form};", "PDF", new Dictionary<string, string> { ["@p"] = Marker });
        Assert.DoesNotContain(Marker, pdf);
    }

    [Theory]
    [InlineData("STATIC")]
    [InlineData("AUTO")]
    public async Task EveryPdfModeWithoutAHostLeavesProtectedValuesOut(string mode)
    {
        // Browser-backed modes print the hosted page, whose manifest the hosted-report test covers.
        var pdf = await ExportAsync("DECLARE @p SECRET INPUT;\nDECLARE @region VARCHAR(50) INPUT;", "PDF",
            new Dictionary<string, string> { ["@p"] = Marker, ["@region"] = ShownMarker }, withClause: $" WITH (PDF_MODE = {mode})");
        Assert.DoesNotContain(Marker, pdf);
        Assert.Contains(ShownMarker, pdf);
    }

    [Fact]
    public async Task ADeclaredReportInputStillAppearsInTheExportedPdf()
    {
        // The positive control: the same scan finds an admitted value, so an absence means something.
        var pdf = await ExportAsync("DECLARE @region VARCHAR(50) INPUT;", "PDF", new Dictionary<string, string> { ["@region"] = ShownMarker });
        Assert.Contains(ShownMarker, pdf);
    }

    [Fact]
    public async Task AProtectedLiteralIsNeverWrittenToAnExportedPdf()
    {
        // A protected literal is sealed with the script password before it runs.
        var pdf = await ExportAsync($"DECLARE @p ENCRYPTED = '{Marker}';", "PDF", masterPassword: "synthetic-pass-7731");
        Assert.DoesNotContain(Marker, pdf);
    }

    [Fact]
    public async Task AnInputTheReportNeverDeclaresIsLeftOut()
    {
        var pdf = await ExportAsync("", "PDF", new Dictionary<string, string> { ["@undeclared"] = Marker });
        Assert.DoesNotContain(Marker, pdf);
    }

    [Theory]
    [InlineData("DECLARE @c ENCRYPTED INPUT;")]
    [InlineData("DECLARE @c VARCHAR(100);\nSET @c = '" + Marker + "';")]
    public async Task ACallingScriptsVariableIsLeftOut(string callerDeclaration)
    {
        var inputs = callerDeclaration.Contains("INPUT", StringComparison.Ordinal)
            ? new Dictionary<string, string> { ["@c"] = Marker }
            : null;
        var pdf = await ExportAsync("", "PDF", inputs, callerDeclaration);
        Assert.DoesNotContain(Marker, pdf);
    }

    [Fact]
    public async Task ASecretReferenceIsLeftOut()
    {
        var pdf = await ExportAsync("DECLARE @ref VARCHAR(100) = 'SECRET:synthetic_rpt_name';", "PDF");
        Assert.DoesNotContain("synthetic_rpt_name", pdf);
    }

    [Fact]
    public async Task ACopyOfAProtectedValueIsProtectedToo()
    {
        var pdf = await ExportAsync("""
            DECLARE @p SECRET INPUT;
            DECLARE @alias VARCHAR(100);
            SET @alias = @p;
            DECLARE @wrapped VARCHAR(200);
            SET @wrapped = 'prefix-' + @p;
            """, "PDF", new Dictionary<string, string> { ["@p"] = Marker });
        Assert.DoesNotContain(Marker, pdf);
    }

    [Theory]
    [InlineData("MARKDOWN")]
    [InlineData("CSV")]
    public async Task OtherFormatsLeaveProtectedValuesOutToo(string format)
    {
        var text = await ExportAsync("DECLARE @p SECRET INPUT;", format, new Dictionary<string, string> { ["@p"] = Marker });
        Assert.DoesNotContain(Marker, text);
    }

    [Fact]
    public async Task TheBuiltManifestCarriesOnlyAdmittedParameters()
    {
        var manifest = await BuildAsync("""
            DECLARE @p SECRET INPUT;
            DECLARE @alias VARCHAR(100);
            SET @alias = @p;
            DECLARE @ref VARCHAR(100) = 'SECRET:synthetic_rpt_name';
            DECLARE @region VARCHAR(50) INPUT;
            DECLARE @label VARCHAR(50) = 'East';
            """, new Dictionary<string, string> { ["@p"] = Marker, ["@region"] = ShownMarker, ["@undeclared"] = Marker });

        Assert.Equal(ShownMarker, manifest.Parameters["@region"]);
        Assert.Equal("East", manifest.Parameters["@label"]);
        foreach (var name in new[] { "@p", "@alias", "@ref", "@undeclared", "@hover_value", "@click_value" })
            Assert.False(manifest.Parameters.ContainsKey(name), name);
        Assert.DoesNotContain(manifest.Parameters.Keys, key => key.StartsWith("@@", StringComparison.Ordinal));

        // A declared protected input is still described, so a reader can be asked for it, without its value.
        Assert.True(manifest.ParameterMetadata.TryGetValue("@p", out var described));
        Assert.Null(described.DefaultValue);

        // Every serialization is built from the manifest: none carries the value.
        var json = JsonSerializer.Serialize(manifest);
        Assert.DoesNotContain(Marker, json);
        Assert.DoesNotContain("synthetic_rpt_name", json);
        Assert.Contains(ShownMarker, json);
    }
}
