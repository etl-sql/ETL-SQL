using System;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Engine;
using Xunit;
using static ETL_SQL.Tests.Integration.ExecuteParameterContractTests;

namespace ETL_SQL.Tests.Integration;

/// <summary>MySQL warnings and Oracle DBMS_OUTPUT lines used to be lost (#218). They belong in the output of the run.</summary>
[Trait("Category", "Integration")]
[Trait("Connector", "MYSQL")]
[Collection("MySQL collection")]
public sealed class MySqlServerWarningTests(MySqlFixture fixture)
{
    private Task<Evaluator> Connect() =>
        ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS MYSQL('{fixture.MySqlConnectionString}');");

    private static string[] Warnings(Evaluator evaluator) =>
        evaluator.Messages.Select(m => m.Message).Where(m => m.Contains("MySQL warning")).ToArray();

    [Fact]
    public async Task A_native_statement_logs_its_warning_once_and_keeps_its_result()
    {
        await using var ev = await Connect();
        await Run(ev, "EXECUTE db\nBEGIN\n    SELECT CAST('12abc' AS SIGNED) AS n;\nEND");
        Assert.Equal(12, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["n"]));
        Assert.Contains("MySQL warning 1292: Truncated incorrect INTEGER value: (value not shown)", Assert.Single(Warnings(ev)));

        await Run(ev, "EXECUTE db\nBEGIN\n    SELECT 1 AS n;\nEND");
        Assert.Empty(Warnings(ev));
    }

    [Fact]
    public async Task A_procedure_with_a_loop_and_an_IF_can_be_created_and_called()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                DROP PROCEDURE IF EXISTS p515;
                CREATE PROCEDURE p515()
                BEGIN
                    DECLARE i INT DEFAULT 0;
                    l: LOOP
                        SET i = i + 1;
                        IF i = 3 THEN LEAVE l; END IF;
                    END LOOP l;
                    WHILE i < 5 DO SET i = i + 1; END WHILE;
                    SELECT i AS n;
                END;
                CALL p515();
            END
            """);
        Assert.Equal("5", Assert.Single(ev.LastResultSets[^1].Rows)["n"]!.ToString());
        await Run(ev, "EXECUTE db\nBEGIN\n    DROP PROCEDURE p515;\nEND");
    }

    [Fact]
    public async Task SHOW_WARNINGS_in_the_block_returns_the_full_text()
    {
        await using var ev = await Connect();
        await Run(ev, "EXECUTE db\nBEGIN\n    SELECT CAST('12abc' AS SIGNED) AS n;\n    SHOW WARNINGS;\nEND");
        Assert.Contains("'12abc'", Assert.Single(ev.LastResultSets[^1].Rows)["Message"]!.ToString());
        Assert.DoesNotContain(Warnings(ev), w => w.Contains("12abc"));
    }

    [Fact]
    public async Task A_warning_inside_a_transaction_is_logged()
    {
        await using var ev = await Connect();
        await Run(ev, """
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                SELECT CAST('1x' AS SIGNED) AS n;
            END
            EXECUTE db
            BEGIN
                SELECT CAST('2x' AS SIGNED) AS n;
            END
            COMMIT;
            """);
        Assert.Collection(Warnings(ev), w => Assert.Contains("1292", w), w => Assert.Contains("1292", w));
    }

    [Fact]
    public async Task A_note_is_not_logged()
    {
        await using var ev = await Connect();
        await Run(ev, "EXECUTE db\nBEGIN\n    DROP TABLE IF EXISTS no_such_table_218;\nEND");
        Assert.DoesNotContain(ev.Messages, m => m.Message.Contains("Unknown table"));
    }

    [Fact]
    public async Task A_procedure_logs_its_own_warning_without_the_secret()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                CREATE PROCEDURE warn_218() SIGNAL SQLSTATE '01000' SET MESSAGE_TEXT = 'Skipped a feed with Password=hunter218;', MYSQL_ERRNO = 1642;
            END
            EXECUTE db.warn_218;
            """);
        var warning = Assert.Single(Warnings(ev));
        Assert.Contains("MySQL warning 1642: Skipped a feed", warning);
        Assert.DoesNotContain("hunter218", warning);
    }

    [Fact]
    public async Task A_procedure_that_returns_rows_logs_its_warning()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                CREATE PROCEDURE rows_218() SELECT CAST('7rows' AS SIGNED) AS n;
            END
            EXECUTE db.rows_218;
            """);
        Assert.EndsWith("value: (value not shown)", Assert.Single(Warnings(ev)));
        Assert.Equal(7, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["n"]));
    }

    [Fact]
    public async Task Reading_the_warnings_leaves_the_session_as_it_was()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                CREATE TABLE count_218 (a INT);
            END
            BEGIN TRANSACTION;
            EXECUTE db
            BEGIN
                INSERT INTO count_218 VALUES (1), (2);
            END
            EXECUTE db
            BEGIN
                SELECT ROW_COUNT() AS n;
            END
            COMMIT;
            """);
        Assert.Equal(2, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["n"]));
    }

    [Fact]
    public async Task Many_warnings_are_cut_with_a_count()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                WITH RECURSIVE s AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM s WHERE n < 60)
                SELECT SUM(CAST(CONCAT(n, 'x') AS SIGNED)) AS total FROM s;
            END
            """);
        var warnings = Warnings(ev);
        Assert.Equal(21, warnings.Length);
        Assert.Contains("40 more MySQL warnings", warnings[^1]);
    }
}

[Trait("Category", "Integration")]
[Trait("Connector", "ORACLE")]
[Collection("Database collection")]
public sealed class OracleServerOutputTests(DatabaseFixture fixture)
{
    private Task<Evaluator> Connect(string option = ", DBMS_OUTPUT = TRUE") =>
        ExecuteParameterContractTests.Connect($"CREATE CONNECTION db AS ORACLE('{fixture.OracleConnectionString}'{option});");

    private static string[] Output(Evaluator evaluator) =>
        evaluator.Messages.Select(m => m.Message).Where(m => m.Contains("o218")).ToArray();

    [Theory]
    [InlineData("")]
    [InlineData(", DBMS_OUTPUT = FALSE")]
    public async Task Output_is_not_logged_unless_the_option_is_on(string option)
    {
        await using var ev = await Connect(option);
        await Run(ev, "EXECUTE db\nBEGIN\n    BEGIN DBMS_OUTPUT.PUT_LINE('o218 hidden'); END;\nEND");
        Assert.Empty(Output(ev));
    }

    [Fact]
    public async Task Every_line_is_logged_once_and_in_order()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                BEGIN
                    EXECUTE IMMEDIATE 'BEGIN FOR i IN 1..250 LOOP DBMS_OUTPUT.PUT_LINE(''o218 line '' || i); END LOOP; END;';
                    DBMS_OUTPUT.NEW_LINE;
                    DBMS_OUTPUT.PUT_LINE('o218 long ' || RPAD('z', 6000, 'z') || '!');
                END;
            END
            """);
        var lines = Output(ev);
        Assert.Equal(251, lines.Length);
        for (int i = 0; i < 250; i++) Assert.EndsWith($"o218 line {i + 1}", lines[i]);
        Assert.EndsWith(new string('z', 6000) + "!", lines[250]);

        await Run(ev, "EXECUTE db\nBEGIN\n    SELECT 1 AS n FROM DUAL;\nEND");
        Assert.Empty(Output(ev));
        Assert.Equal(1, Convert.ToInt32(Assert.Single(ev.LastResult!.Rows)["N"]));
    }

    [Fact]
    public async Task A_loop_and_an_IF_run_in_the_block()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                BEGIN
                    FOR i IN 1..3 LOOP
                        IF i > 1 THEN DBMS_OUTPUT.PUT_LINE('o218 loop ' || i); END IF;
                    END LOOP;
                END;
            END
            """);
        Assert.Equal(["o218 loop 2", "o218 loop 3"], Output(ev));
    }

    [Theory]
    [InlineData("")]
    [InlineData("RAISE_APPLICATION_ERROR(-20218, ''stop'');")]
    public async Task Very_long_output_is_cut_with_a_notice(string ending)
    {
        await using var ev = await Connect();
        ev.MaxMessages = 50_000;
        var failure = await Record.ExceptionAsync(() => Run(ev, $"""
            EXECUTE db
            BEGIN
                BEGIN
                    EXECUTE IMMEDIATE 'BEGIN FOR i IN 1..10250 LOOP DBMS_OUTPUT.PUT_LINE(''o218 '' || i); END LOOP; {ending} END;';
                END;
            END
            """));
        Assert.Equal(ending != "", failure != null);
        Assert.Equal(10_000, Output(ev).Length);
        Assert.Single(ev.Messages, m => m.Message.Contains("The rest of the DBMS_OUTPUT lines is not shown"));

        await Run(ev, "EXECUTE db\nBEGIN\n    SELECT 1 AS n FROM DUAL;\nEND");
        Assert.Empty(Output(ev));
    }

    [Fact]
    public async Task The_lines_before_a_failure_are_logged_and_the_error_stays()
    {
        await using var ev = await Connect();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => Run(ev, """
            EXECUTE db
            BEGIN
                BEGIN
                    DBMS_OUTPUT.PUT_LINE('o218 step 1 done');
                    RAISE_APPLICATION_ERROR(-20218, 'step 2 broke');
                END;
            END
            """));
        Assert.Contains("step 2 broke", failure.ToString());
        Assert.EndsWith("o218 step 1 done", Assert.Single(Output(ev)));
    }

    [Fact]
    public async Task A_procedure_logs_its_output_without_the_secret()
    {
        await using var ev = await Connect();
        await Run(ev, """
            EXECUTE db
            BEGIN
                CREATE OR REPLACE PROCEDURE say_218 AS BEGIN DBMS_OUTPUT.PUT_LINE('o218 connects with Password=hunter218;'); END;
            END
            EXECUTE db.say_218;
            """);
        var line = Assert.Single(Output(ev));
        Assert.Contains("o218 connects", line);
        Assert.DoesNotContain("hunter218", line);
    }
}
