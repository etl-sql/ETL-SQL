using System.Threading.Tasks;
using ETL_SQL.App;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

[Trait("Category", "Integration")]
[Trait("Connector", "POSTGRES")]
public sealed class PostgresMergeLineageTests
{
    [Fact]
    public async Task MergeLineageUsesQualifiedPostgresTarget()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var eval = services.GetRequiredService<Evaluator>();
        await TestHelpers.Execute(eval, $"""
            CREATE CONNECTION pg AS POSTGRES('{postgres.GetConnectionString()}');
            SELECT 1 AS id /* @owner: 'Team A'; */ INTO #source_rows;
            CREATE TABLE pg.lineage_target (id INT);
            BEGIN TRANSACTION;
            MERGE INTO pg.lineage_target AS tgt USING #source_rows AS src ON tgt.id = src.id
            WHEN NOT MATCHED THEN INSERT (id) VALUES (src.id);
            ROLLBACK;
            """);

        var entries = eval.LineageTracker.GetFullLineage();
        var insert = Assert.Single(entries, e => e.Operation == "MERGE INSERT");
        Assert.Equal("pg.lineage_target", insert.TargetTable);
        Assert.Equal("#source_rows", Assert.Single(insert.SourceTables));
        Assert.Equal("Team A", insert.Metadata["owner"]);
        var json = ETL_SQL.Engine.Lineage.OpenLineageExporter.BuildRunEvent(eval.LineageTracker, "test", "merge");
        Assert.DoesNotContain("\"name\":\"pg\"", json);
        Assert.DoesNotContain("\"name\":\"src\"", json);
    }
}
