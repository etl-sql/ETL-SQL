using System.Threading.Tasks;
using ETL_SQL.App;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ETL_SQL.Tests.Integration;

[Trait("Category", "Integration")]
[Trait("CompatBreak", "0.25")]
[Trait("Connector", "POSTGRES")]
public sealed class PostgresTransformTests
{
    [Fact]
    public async Task GeneratedColumnsUseStoredNamesAndPreviewChecksMissingColumns()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var db = new NpgsqlConnection(postgres.GetConnectionString());
        await db.OpenAsync();
        await using var setup = new NpgsqlCommand("""
            CREATE TABLE dim (id int, tier varchar(10), effective_from date, effective_to date, is_current int);
            CREATE TABLE scaled (v numeric, v_normalized numeric);
            CREATE TABLE incomplete (v numeric);
            CREATE TABLE ambiguous (v numeric, "V_normalized" numeric, "V_NORMALIZED" numeric);
            CREATE TABLE exact_match (v numeric, v_normalized numeric, "v_Normalized" numeric);
            """, db);
        await setup.ExecuteNonQueryAsync();
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var eval = services.GetRequiredService<Evaluator>();
        await TestHelpers.Execute(eval, $"""
            CREATE CONNECTION pg AS POSTGRES('{postgres.GetConnectionString()}');
            SELECT 1 AS id, 'gold' AS tier INTO #snap;
            SELECT 1 AS v INTO #valueset;
            SET WHAT_IF ON;
            TRANSFORM pg.dim FROM #snap USING SCD2 (KEY_COLS='id', TRACK_COLS='tier', EFFECTIVE_DATE='2026-01-01');
            SET WHAT_IF OFF;
            TRANSFORM pg.dim FROM #snap USING SCD2 (KEY_COLS='id', TRACK_COLS='tier', EFFECTIVE_DATE='2026-01-01');
            """);
        await using var check = new NpgsqlCommand("SELECT tier FROM dim WHERE is_current = 1 AND effective_from = DATE '2026-01-01'", db);
        Assert.Equal("gold", await check.ExecuteScalarAsync());
        await TestHelpers.Execute(eval, "TRANSFORM pg.scaled FROM #valueset USING NORMALIZE (VALUE_COL='v', METHOD='MIN_MAX');");
        check.CommandText = "SELECT v FROM scaled";
        Assert.Equal(1m, await check.ExecuteScalarAsync());
        await TestHelpers.Execute(eval, "TRANSFORM pg.exact_match FROM #valueset USING NORMALIZE (VALUE_COL='v', METHOD='MIN_MAX');");
        check.CommandText = """SELECT "v_Normalized" IS NULL AND v_normalized IS NOT NULL FROM exact_match""";
        Assert.Equal(true, await check.ExecuteScalarAsync());
        var ambiguous = await Assert.ThrowsAnyAsync<System.Exception>(() => TestHelpers.Execute(eval,
            "SET WHAT_IF ON; TRANSFORM pg.ambiguous FROM #valueset USING NORMALIZE (VALUE_COL='v', METHOD='MIN_MAX');"));
        Assert.Contains("multiple matches", ambiguous.Message);
        var error = await Assert.ThrowsAnyAsync<System.Exception>(() => TestHelpers.Execute(eval,
            "SET WHAT_IF ON; TRANSFORM pg.incomplete FROM #valueset USING NORMALIZE (VALUE_COL='v', METHOD='MIN_MAX');"));
        Assert.Contains("v_normalized", error.Message, System.StringComparison.OrdinalIgnoreCase);
    }
}
