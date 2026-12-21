using ETL_SQL.Core.Execution.Effects;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Record 42 TTE-2: the static no-effect classification. Only allowlisted statements, clauses and functions over
/// tables the run holds itself are effect-free; anything else, unknown or unparsed, is effect-capable (U-B1).
/// </summary>
public sealed class NoEffectClassifierTests
{
    private static string? NoCatalog(string name) => null;

    [Theory]
    [InlineData("PRINT 'hello';")]
    [InlineData("DECLARE @n INT = 1;\nSET @n = @n + 1;\nPRINT @n;")]
    [InlineData("DECLARE @n INT = 0;\nWHILE @n < 3\nBEGIN\n  SET @n = @n + 1;\n  IF @n = 2 BREAK;\nEND;")]
    [InlineData("SELECT 1 AS one, UPPER('a') AS a, DATEADD(day, 1, GETDATE()) AS tomorrow;")]
    [InlineData("SELECT * FROM #staged WHERE id > 3 ORDER BY id;")]
    [InlineData("WITH recent AS (SELECT * FROM #staged) SELECT COUNT(*) AS n FROM recent;")]
    [InlineData("WITH a AS (SELECT * FROM #staged), b AS (SELECT * FROM a) SELECT * FROM b;")]
    [InlineData("SELECT v.x FROM (VALUES (1), (2)) AS v(x);")]
    [InlineData("BEGIN TRY\n  THROW 50000, 'stop', 1;\nEND TRY\nBEGIN CATCH\n  PRINT ERROR_MESSAGE();\nEND CATCH;")]
    [InlineData("SELECT id, ROW_NUMBER() OVER (ORDER BY id) AS rn FROM #staged;")]
    public void LocalReadsVariablesAndControlFlowAreEffectFree(string script) =>
        Assert.Null(NoEffectClassifier.Explain(script, NoCatalog));

    [Theory]
    [InlineData("INSERT INTO #staged (id) VALUES (1);")]
    [InlineData("SELECT 1 AS id INTO #staged;")]
    [InlineData("WITH src AS (SELECT 1 AS id) SELECT * INTO #staged FROM src;")]
    [InlineData("SELECT * FROM warehouse.dbo.orders;")]
    [InlineData("SELECT * FROM orders;")]
    [InlineData("WITH recent AS (SELECT 1 AS id) SELECT * FROM recent;\nSELECT * FROM recent;")]
    [InlineData("WITH a AS (SELECT * FROM orders), orders AS (SELECT 1 AS x) SELECT * FROM a;")]
    [InlineData("WITH orders AS (SELECT * FROM orders) SELECT * FROM orders;")]
    [InlineData("EXEC('PRINT 1');")]
    [InlineData("RUN SCRIPT 'other.etlsql';")]
    [InlineData("SELECT SET_JOB_STATE('k', 'v') AS done;")]
    [InlineData("SELECT ENV('PATH') AS p;")]
    [InlineData("SELECT SOME_UNKNOWN_FUNCTION(1) AS x;")]
    [InlineData("IF 1 = 1\nBEGIN\n  DELETE FROM #staged;\nEND;")]
    [InlineData("SELECT * FROM #staged WHERE id IN (SELECT id FROM orders);")]
    [InlineData("step_one:\nPRINT 1;")]
    [InlineData("SELECT FROM WHERE;")]
    public void AnythingElseIsEffectCapable(string script) =>
        Assert.False(NoEffectClassifier.IsEffectFree(script, NoCatalog), script);

    // A catalog connection named DUAL takes the place of the engine's one-row source, so a SELECT without FROM
    // reads that connection.
    [Fact]
    public void ASelectWithoutFromIsEffectCapableWhenACatalogConnectionIsNamedDual() =>
        Assert.False(NoEffectClassifier.IsEffectFree("SELECT 1 AS one;", name => name == "DUAL" ? "REST" : null));

    [Fact]
    public void TheExplanationNamesTheKindAndLineNeverAValue() =>
        Assert.Equal("line 2: function ENV", NoEffectClassifier.Explain("PRINT 1;\nSELECT ENV('secret-value') AS p;", NoCatalog));
}
