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
using ETL_SQL.ReportHosting;
using ETL_SQL.Reporting;
using Microsoft.Extensions.DependencyInjection;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;

namespace ETL_SQL.Tests.Reporting.ParameterProtection;

/// <summary>
/// Every output written from a report's manifest: the report builder's JSON, PDF, Markdown, snapshot
/// and offline viewer, and a hosted report whose parameters a client sets. Values are synthetic markers.
/// </summary>
public sealed class ReportOutputsExcludeProtectedValuesTests : IDisposable
{
    private const string Marker = "SYNTHRPTOUT5182";
    private const string ShownMarker = "SYNTHRPTOUTSHOWN2297";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etl-report-outputs-" + Guid.NewGuid().ToString("N"));

    public ReportOutputsExcludeProtectedValuesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private const string Report = """
        SET REPORT TITLE = 'Output Check';
        DECLARE @p SECRET INPUT;
        DECLARE @alias VARCHAR(100);
        SET @alias = @p;
        DECLARE @region VARCHAR(50) INPUT;
        SELECT 1 AS id INTO #t;
        CREATE VISUAL Tbl AS TABLE (SOURCE = #t);
        CREATE PAGE P1 AS DASHBOARD (TITLE = 'Main', STRUCTURE = 'A', MAP ('A' = Tbl));
        CREATE NAVIGATION Nav AS TAB (DEFAULT = P1, PAGES (P1));
        """;

    /// <summary>Evaluates the report as the report builder does: parameters injected, then the script.</summary>
    private static async Task<ReportManifest> BuildAsBuilderAsync(string scriptPath, IReadOnlyDictionary<string, string> parameters)
    {
        var source = File.ReadAllText(scriptPath);
        await using var provider = DashboardTestHelper.BuildScopeProvider();
        var evaluator = provider.GetRequiredService<Evaluator>();
        evaluator.CurrentScriptPath = scriptPath;
        foreach (var (name, value) in parameters)
            evaluator.DeclareVariable(name, value, new VariableMetadata { IsDeclared = false, IsInput = true });
        await evaluator.Evaluate(new Parser(new Lexer(source).Tokenize(), source).Parse());
        return await new ManifestBuilder(evaluator).BuildAsync(scriptPath);
    }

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

    [Fact]
    public async Task EveryReportBuilderOutputLeavesProtectedValuesOut()
    {
        var script = Path.Combine(_dir, "report.rptsql");
        File.WriteAllText(script, Report);
        var manifest = await BuildAsBuilderAsync(script, new Dictionary<string, string>
        {
            ["@p"] = Marker,
            ["@region"] = ShownMarker,
            ["@undeclared"] = Marker,
        });

        var snapshotPath = Path.Combine(_dir, "report.etlsnap");
        await new SnapshotStore().SaveAsync(manifest, snapshotPath);
        var reloaded = await new SnapshotStore().LoadAsync(snapshotPath);
        Assert.NotNull(reloaded);

        var outputs = new Dictionary<string, string>
        {
            ["report.json"] = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
            ["report.pdf"] = EveryPdfText(await new PdfExporter().ExportAsync(manifest)),
            ["report.md"] = new MarkdownRenderer().Render(manifest),
            ["etlsnap, read back"] = JsonSerializer.Serialize(reloaded),
            ["offline.html"] = OfflineSnapshotViewer.Build(reloaded!),
        };

        foreach (var (output, text) in outputs)
            Assert.False(text.Contains(Marker, StringComparison.Ordinal), output);
        // The positive control: the same reading finds an admitted value where each output shows one.
        Assert.Contains(ShownMarker, outputs["report.json"]);
        Assert.Contains(ShownMarker, outputs["report.pdf"]);
        Assert.Contains(ShownMarker, outputs["etlsnap, read back"]);
    }

    [Fact]
    public async Task AHostedReportNeverCarriesAProtectedValueAClientSets()
    {
        var script = Path.Combine(_dir, "hosted.rptsql");
        File.WriteAllText(script, Report);
        await using var service = new DashboardService(script, DashboardTestHelper.CreateMockScopeFactory());
        await service.GetManifestAsync();

        var manifest = await service.SetParametersAsync([("@p", Marker), ("@region", ShownMarker), ("@invented", Marker)]);

        Assert.Null(manifest.Error);
        var json = JsonSerializer.Serialize(manifest);
        Assert.DoesNotContain(Marker, json);
        Assert.Equal(ShownMarker, manifest.Parameters["@region"]);
        Assert.DoesNotContain(Marker, EveryPdfText(await new PdfExporter().ExportAsync(manifest)));
    }
}
