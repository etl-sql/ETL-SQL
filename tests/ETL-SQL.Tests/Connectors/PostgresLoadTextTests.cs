using ETL_SQL.Connectors.Postgres;
using ETL_SQL.Core.Data;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>What the PostgreSQL connector writes as text: values that it loads, and errors about them.</summary>
public sealed class PostgresLoadTextTests
{
    /// <summary>#593: a load error has the rule, the line, and names that are known.</summary>
    [Theory]
    [InlineData("23514", "new row for relation \"t\" violates check constraint \"ck\"", "COPY t, line 3: \"1\tMARKER\t500\"",
        "23514: new row for relation \"t\" violates check constraint \"ck\" (COPY t, line 3)")]
    [InlineData("22P02", "invalid input syntax for type integer: \"MARKER\"", "COPY t, line 3, column amount: \"MARKER\"",
        "22P02: invalid input syntax for type integer: (value not shown) (COPY t, line 3, column amount)")]
    [InlineData("22P02", "invalid input syntax for type integer: \"MARKER \" and \" MARKER\nMARKER\"", "COPY t, line 3, column amount: \"MARKER\"",
        "22P02: invalid input syntax for type integer: (value not shown) (COPY t, line 3, column amount)")]
    [InlineData("22003", "value \"MARKER\" is out of range for type integer", "COPY t, line 3, column amount: \"MARKER\"",
        "22003: value (value not shown) is out of range for type integer (COPY t, line 3, column amount)")]
    [InlineData("22021", "invalid byte sequence for encoding \"UTF8\": 0xff MARKER", "COPY t, line 3",
        "22021: invalid byte sequence for encoding (value not shown): (value not shown) (COPY t, line 3)")]
    [InlineData("22P02", "ungültige Eingabesyntax für Typ integer: »MARKER«", "COPY t, Zeile 3, Spalte amount: »MARKER«",
        "22P02: ungültige Eingabesyntax für Typ integer: (value not shown) (COPY t, line 3, column amount)")]
    [InlineData("23502", "null value in column \"amount\" of relation \"t\" violates not-null constraint", "COPY t, line 3, column amount: null input",
        "23502: null value in column \"amount\" of relation \"t\" violates not-null constraint (COPY t, line 3, column amount)")]
    [InlineData("P0001", "refused by a trigger", "PL/pgSQL function f() line 9 at RAISE MARKER\nCOPY t, line 3: \"MARKER\"",
        "P0001: refused by a trigger (COPY t, line 3)")]
    [InlineData("23514", "rule", "COPY t, line 3, column MARKER: \"MARKER\"", "23514: rule (COPY t, line 3)")]
    [InlineData("23514", "rule", "MARKER in a form that is not known", "23514: rule (COPY t)")]
    [Trait("CompatBreak", "0.24")]
    public void AnErrorSaysWhereTheRowIs_AndNotWhatItHolds(string state, string message, string where, string expected)
    {
        var text = PostgresDataSource.DescribeCopyError(state, message, where, "public.\"T\"", ["id", "txt", "amount"]);
        Assert.Equal(expected.Replace("COPY t", "COPY T"), text);
        Assert.DoesNotContain("MARKER", text);
    }

    [Fact]
    public void ATime_KeepsItsSeconds()
    {
        var time = new TimeOnly(23, 59, 59).Add(TimeSpan.FromMicroseconds(123456));
        Assert.Equal("23:59:59.123456", PostgresDataSource.FormatCopyValue(time));
        Assert.StartsWith("23:59:59.123456", PostgresDataSource.FormatCopyValue(time.ToTimeSpan()));
        Assert.Equal(TypeConverter.ToInvariantText(time.ToTimeSpan()), TypeConverter.ToInvariantText(time));
        Assert.StartsWith("23:59:59.123456", TypeConverter.ToInvariantText(time));
    }
}
