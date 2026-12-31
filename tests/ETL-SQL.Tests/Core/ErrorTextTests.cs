using ETL_SQL.Core.Common;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>#619: a server's message keeps its names and loses its values. The texts are what the servers really send.</summary>
[Trait("CompatBreak", "0.25")]
public sealed class ErrorTextTests
{
    private const string Hidden = ErrorText.NotShown;

    [Theory]
    // SQL Server
    [InlineData("Violation of PRIMARY KEY constraint 'PK_d'. Cannot insert duplicate key in object 'dbo.d'. The duplicate key value is (x). \nThe statement has been terminated.", "Violation of PRIMARY KEY constraint 'PK_d'. Cannot insert duplicate key in object 'dbo.d'. The duplicate key " + Hidden)]
    [InlineData("String or binary data would be truncated in table 'w.dbo.d', column 'b'. Truncated value: 'x'.\nThe statement has been terminated.", "String or binary data would be truncated in table 'w.dbo.d', column 'b'. Truncated value: " + Hidden)]
    [InlineData("Conversion failed when converting the nvarchar value 'it's' to data type int.", "Conversion failed when converting the nvarchar value " + Hidden + " to data type int.")]
    [InlineData("The conversion of the varchar value '99999999999' overflowed an int column.", "The conversion of the varchar value " + Hidden + " overflowed an int column.")]
    // PostgreSQL
    [InlineData("22P02: invalid input syntax for type integer: \"x\"", "22P02: invalid input syntax for type integer: " + Hidden)]
    [InlineData("22003: value \"99999999999\" is out of range for type integer", "22003: value " + Hidden + " is out of range for type integer")]
    [InlineData("22P02: ung\u00FCltige Eingabesyntax f\u00FCr Typ integer: \u00BBx\u00AB", "22P02: ung\u00FCltige Eingabesyntax f\u00FCr Typ integer: " + Hidden)]
    [InlineData("22021: invalid byte sequence for encoding UTF8: 0xff", "22021: invalid byte sequence for encoding UTF8: " + Hidden)]
    [InlineData("23505: duplicate key value violates unique constraint \"d_pkey\"\n\nDETAIL: Key (a)=(x) already exists.", "23505: duplicate key value violates unique constraint \"d_pkey\"")]
    [InlineData("23514: new row for relation \"d\" violates check constraint \"c\"\n\nDETAIL: Failing row contains (1, x).", "23514: new row for relation \"d\" violates check constraint \"c\"")]
    [InlineData("Key (a)=(x) already exists.", "Key (a)" + Hidden)]
    [InlineData("Failing row contains (1, x).", "Failing row " + Hidden)]
    // MySQL. It doesn't escape a quote in a value.
    [InlineData("Duplicate entry 'x' for key 'd.PRIMARY'", "Duplicate entry " + Hidden + " for key 'd.PRIMARY'")]
    [InlineData("Incorrect date value: 'x' for column 'y' z' for column 'born' at row 1", "Incorrect date value: " + Hidden + " for column 'born' at row 1")]
    [InlineData("Truncated value: 'it's cut off", "Truncated value: " + Hidden)]
    // Oracle
    [InlineData("ORA-00001: unique constraint (O.SYS_C1) violated on table O.D columns (A)\nORA-03301: (ORA-00001 details) row with column values (A:'x') already exists", "ORA-00001: unique constraint (O.SYS_C1) violated on table O.D columns (A)\nORA-03301: (ORA-00001 details) row with column " + Hidden)]
    [InlineData("ORA-01722: unable to convert string value containing 'x' to a number: A\nORA-03302: (ORA-01722 details) invalid string value: x", "ORA-01722: unable to convert string value containing " + Hidden)]
    // Neo4j, MongoDB, Snowflake, BigQuery
    [InlineData("Node(2) already exists with label `D` and property `a` = 'x'", "Node(2) already exists with label `D` and property `a` = " + Hidden)]
    [InlineData("E11000 duplicate key error collection: w.d index: a_1 dup key: { a: \"x\" }", "E11000 duplicate key error collection: w.d index: a_1 dup key: " + Hidden)]
    [InlineData("Numeric value 'x' is not recognized", "Numeric value " + Hidden + " is not recognized")]
    [InlineData("Bad int64 value: x", "Bad int64 value: " + Hidden)]
    public void AValue_IsNotShown(string message, string expected) => Check(message, expected);

    private static void Check(string message, string expected)
    {
        Assert.Equal(expected, ErrorText.WithoutValues(message));
        Assert.Equal(expected, ErrorText.WithoutValues(expected)); // a message can pass through the rule twice
    }

    [Theory]
    [InlineData("Invalid column name 'amount'.")]
    [InlineData("Invalid object name 'dbo.orders'.")]
    [InlineData("Incorrect syntax near 'FRM'.")]
    [InlineData("Cannot insert the value NULL into column 'b', table 'w.dbo.d'; column does not allow nulls. INSERT fails.")]
    [InlineData("The INSERT statement conflicted with the FOREIGN KEY constraint \"FK_d\". The conflict occurred in database \"w\", table \"dbo.p\", column 'id'.")]
    [InlineData("42703: column \"amount\" does not exist")]
    [InlineData("42601: syntax error at or near \"FRM\"")]
    [InlineData("23502: null value in column \"b\" of relation \"d\" violates not-null constraint")]
    [InlineData("22001: value too long for type character varying(20)")]
    [InlineData("Unknown column 'amount' in 'field list'")]
    [InlineData("Data too long for column 'b' at row 1")]
    [InlineData("Cannot add or update a child row: a foreign key constraint fails (`w`.`d`, CONSTRAINT `fk` FOREIGN KEY (`p`) REFERENCES `p` (`id`))")]
    [InlineData("ORA-12899: value too large for column \"O\".\"D\".\"B\" (actual: 9000, maximum: 20)")]
    [InlineData("SQLite Error 19: 'UNIQUE constraint failed: d.a'.")]
    [InlineData("SQLite Error 1: 'near \"FRM\": syntax error'.")]
    public void ANameAndTheReason_Stay(string message) => Assert.Equal(message, ErrorText.WithoutValues(message));

    /// <summary>A long message can't hold up the run.</summary>
    [Fact]
    public void ALongMessage_IsReadQuickly()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.DoesNotContain("secret", ErrorText.WithoutValues("column 'a' " + string.Concat(Enumerable.Repeat("'secret ", 200_000))));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{clock.Elapsed}"); // flaky-time-bound-ok: takes milliseconds; each pattern stops itself after 1 s, so only a pattern that runs away reaches 10 s
    }
}
