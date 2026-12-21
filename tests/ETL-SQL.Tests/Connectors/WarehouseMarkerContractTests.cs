using System;
using System.Linq;
using ETL_SQL.Connectors.BigQuery;
using ETL_SQL.Connectors.Snowflake;
using ETL_SQL.Core.Common.Exceptions;
using Google.Cloud.BigQuery.V2;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// EX11: Snowflake and BigQuery accept the documented markers (<c>?</c>, <c>?n</c>, <c>@pN</c>) like
/// every other connection. Snowflake sent the text untranslated and bound values named "0", "1";
/// BigQuery bound <c>@p0</c>, <c>@p1</c>, so a block written with <c>?</c> failed.
/// </summary>
[Trait("CertificationClass", "MetadataOnly")]
public class WarehouseMarkerContractTests
{
    [Fact]
    public void Snowflake_BulkInsert_BindsOneBasedPositionsInColumnOrder()
    {
        var sql = SnowflakeDataSource.BuildInsertSql("T", ["B", "A"]);

        Assert.Equal("INSERT INTO \"T\" (\"B\", \"A\") VALUES (?, ?)", sql);
        Assert.Equal("1", SnowflakeDataSource.PositionName(0));
        Assert.Equal("2", SnowflakeDataSource.PositionName(1));
    }

    [Fact]
    public void Snowflake_BindsOnePositionalValuePerMarker()
    {
        var (sql, bindings) = SnowflakeDataSource.PrepareRawSql(
            "SELECT ?, ?1, @p1 FROM t WHERE note = '?'", new object?[] { 7, null });

        Assert.Equal("SELECT ?, ?, ? FROM t WHERE note = '?'", sql);
        Assert.Equal(new[] { "1", "2", "3" }, bindings.Select(b => b.Name));
        Assert.Equal(new object[] { 7, 7, DBNull.Value }, bindings.Select(b => b.Value));
    }

    [Fact]
    public void Snowflake_WithoutValues_SendsTheTextAsWritten()
    {
        var (sql, bindings) = SnowflakeDataSource.PrepareRawSql("SELECT '?' AS q, $1 FROM @stage", null);

        Assert.Equal("SELECT '?' AS q, $1 FROM @stage", sql);
        Assert.Empty(bindings);
    }

    [Fact]
    public void Snowflake_AMarkerWithoutAValue_FailsBeforeTheQueryIsSent()
    {
        var error = Assert.Throws<ExecutionException>(
            () => SnowflakeDataSource.PrepareRawSql("SELECT ?2", new object?[] { 1 }));
        Assert.Contains("marker ?2 has no value", error.Message);
    }

    [Fact]
    public void BigQuery_TranslatesBareAndIndexedMarkers()
    {
        var (sql, parameters) = BigQueryDataSource.PrepareRawSql(
            "SELECT ?, ?1, @p1 FROM `p.d.t` WHERE note = '?' # ?", new object?[] { 7L, "x" });

        Assert.Equal("SELECT @p0, @p0, @p1 FROM `p.d.t` WHERE note = '?' # ?", sql);
        Assert.NotNull(parameters);
        Assert.Equal(new[] { "p0", "p1" }, parameters!.Select(p => p.Name));
        Assert.Equal(BigQueryDbType.Int64, parameters![0].Type);
        Assert.Equal(BigQueryDbType.String, parameters[1].Type);
    }

    [Fact]
    public void BigQuery_WithoutValues_SendsTheTextAsWritten()
    {
        var (sql, parameters) = BigQueryDataSource.PrepareRawSql("SELECT '?' AS q", null);

        Assert.Equal("SELECT '?' AS q", sql);
        Assert.Null(parameters);
    }
}
