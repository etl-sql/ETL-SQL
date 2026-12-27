using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>Statements that write the same column from the same source are different steps (#532).</summary>
public sealed class LineageStatementsStayApartTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("lineage-apart-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private const string Setup = "CREATE TABLE #s (x VARCHAR(20)); INSERT INTO #s VALUES ('Ab'); CREATE TABLE #o (a VARCHAR(20));\n";

    private const string ThreeInserts = Setup + """
        INSERT INTO #o (a) SELECT UPPER(x) FROM #s;
        INSERT INTO #o (a) SELECT LOWER(x) FROM #s;
        INSERT INTO #o (a) SELECT x FROM #s;
        """;

    private const string Query =
        "\nSELECT transformation_kind AS k, transformation_expression AS e, functions_applied AS f FROM eng.lineage WHERE target_table = '#o' AND target_column = 'a';";

    [Fact]
    public async Task Eng_lineage_has_a_row_for_each_statement()
    {
        Assert.Equal("k,e,f: FunctionCall,LOWER(x),LOWER | FunctionCall,UPPER(x),UPPER | PassThrough,null,null", await Run(ThreeInserts + Query));
    }

    [Fact]
    public async Task The_runs_of_a_loop_have_one_row()
    {
        Assert.Equal("k,e,f: FunctionCall,UPPER(x),UPPER", await Run(Setup + """
            DECLARE @i INT = 0;
            WHILE @i < 3
            BEGIN
              INSERT INTO #o (a) SELECT UPPER(x) FROM #s;
              SET @i = @i + 1;
            END;
            """ + Query));
    }

    [Fact]
    public async Task The_markdown_export_has_a_row_for_each_statement()
    {
        var path = Path.Combine(_folder, "o.md");
        await Run(ThreeInserts + $"\nEXPORT LINEAGE FOR #o AS MARKDOWN TO '{path}'; SELECT 1 AS one;");
        var rows = (await File.ReadAllLinesAsync(path)).Where(line => line.Contains("| #o.a |"))
            .Select(line => string.Join(" ", line.Split('|', StringSplitOptions.TrimEntries)[^4..^1]).Trim()).Order(StringComparer.Ordinal);
        Assert.Equal(["FunctionCall LOWER(x) LOWER", "FunctionCall UPPER(x) UPPER", "PassThrough"], rows);
    }

    [Fact]
    public void The_record_of_the_run_belongs_to_the_statement_at_its_position()
    {
        static LineageEntry Entry(int line, TransformationKind kind, string? expression, string? physical) => new("#o", "SELECT INTO")
        {
            TargetColumn = "a",
            SourceTables = ["f"],
            SourceTablesPhysical = [physical],
            SourceColumns = ["x"],
            TransformationKind = kind,
            TransformationExpression = expression,
            Line = line
        };
        LineageEntry[] entries =
        [
            Entry(3, TransformationKind.FunctionCall, "UPPER(x)", null),
            Entry(9, TransformationKind.FunctionCall, "LOWER(x)", null),
            Entry(9, TransformationKind.Unknown, null, "second.csv"),
            Entry(4, TransformationKind.Unknown, null, "first.csv")
        ];
        foreach (var order in new[] { entries, entries.Reverse() })
            Assert.Equal(["LOWER(x) second.csv 9", "UPPER(x) first.csv 3"], LineageDataSource.MergeHops(order)
                .Select(e => $"{e.TransformationExpression} {e.SourceTablesPhysical.Single()} {e.Line}").Order(StringComparer.Ordinal));
    }

    private static async Task<string> Run(string script)
    {
        // The services hold the lineage of all their sessions, so each test needs its own.
        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.LineageEnabled = true;
        await evaluator.Evaluate(TestHelpers.Parse(script));
        return QueryResultText.Describe(evaluator.LastResult!);
    }
}
