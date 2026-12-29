using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.Tests.Core;

/// <summary>
/// A native EXECUTE block holds the database's SQL, quoted the database's way. The ETL-SQL lexer
/// used to read it as ETL-SQL first, so E'\'' (PostgreSQL), 'it\'s' (MySQL) and q'[it's]'
/// (Oracle) failed with "Unterminated string" before parsing began, and BEGIN TRANSACTION
/// inside a block left it unclosed.
/// </summary>
public sealed class NativeBlockQuotingTests
{
    private static Script ParseWithSource(string sql) => new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static ExecutePushdownStatement Block(string sql)
    {
        var statement = Assert.IsType<ExecutePushdownStatement>(ParseWithSource(sql).Statements[0]);
        Assert.False(statement.HasUnbalancedBlocks);
        return statement;
    }

    [Theory]
    [InlineData(@"SELECT E'it\'s' AS a;")]
    [InlineData(@"SELECT E'END\'s' AS a;")]
    [InlineData(@"SELECT 'it\'s' AS a;")]
    [InlineData(@"SELECT 'it\'s ?' AS s, 'END\'' AS e, ?1 AS v; # it's")]
    [InlineData(@"SELECT 'C:\' AS path, 'END' AS e;")]
    [InlineData(@"SELECT q'[it's]' AS a FROM dual;")]
    [InlineData(@"SELECT Q'{it's END}' AS a FROM dual;")]
    [InlineData(@"SELECT nq'(it's)' AS a FROM dual;")]
    [InlineData("DO $$ BEGIN RAISE NOTICE 'it''s'; END $$;")]
    [InlineData("DO $body$ BEGIN PERFORM 1; END $body$;")]
    [InlineData("SELECT `it's` FROM t;")]
    [InlineData("SELECT [it's] FROM t;")]
    [InlineData("SELECT \"it's\" FROM t;")]
    [InlineData("SELECT 1; -- it's\nSELECT 2;")]
    [InlineData("SELECT 1; /* it's END */ SELECT 2;")]
    public void NativeQuoting_IsKeptVerbatim(string body)
    {
        var statement = Block($"EXECUTE db INTO #r WITH (1)\nBEGIN\n    {body}\nEND\nPRINT 'after';");
        Assert.Equal(body, statement.SqlText);
    }

    [Fact]
    public void TheStatementAfterTheBlock_StillParses()
    {
        var script = ParseWithSource("EXECUTE db\nBEGIN\n    SELECT E'it\\'s';\nEND\nPRINT 'after';");
        Assert.Equal(2, script.Statements.Count);
        Assert.IsType<PrintStatement>(script.Statements[1]);
    }

    [Theory]
    [InlineData("BEGIN TRANSACTION; INSERT INTO t VALUES (1); COMMIT;")]
    [InlineData("BEGIN TRAN; INSERT INTO t VALUES (1); COMMIT TRAN;")]
    [InlineData("BEGIN DISTRIBUTED TRANSACTION; COMMIT;")]
    [InlineData("BEGIN; INSERT INTO t VALUES (1); COMMIT;")]
    [InlineData("BEGIN WORK; COMMIT WORK;")]
    [InlineData("BEGIN ISOLATION LEVEL SERIALIZABLE; COMMIT;")]
    [InlineData("BEGIN IMMEDIATE; COMMIT;")]
    [InlineData("BEGIN TRY SELECT 1; END TRY BEGIN CATCH SELECT 2; END CATCH")]
    [InlineData("SELECT CASE WHEN 1 = 1 THEN 'a' END;")]
    public void TransactionStarts_DoNotOpenALevel_ButBlocksStillDo(string body)
    {
        Assert.Equal(body, Block($"EXECUTE db\nBEGIN\n    {body}\nEND").SqlText);
    }

    // The END of END LOOP, END IF and the like closes no BEGIN (#515).
    [Theory]
    [InlineData("BEGIN IF 1 = 1 THEN NULL; END IF; END;")]
    [InlineData("BEGIN FOR i IN 1..3 LOOP NULL; END LOOP; END;")]
    [InlineData("BEGIN <<outer>> LOOP EXIT; END LOOP outer; END;")]
    [InlineData("BEGIN l: LOOP LEAVE l; END LOOP `l`; END;")]
    [InlineData("BEGIN WHILE x < 3 DO SET x = x + 1; END WHILE; END;")]
    [InlineData("BEGIN REPEAT SET x = x + 1; UNTIL x > 3 END REPEAT; END;")]
    [InlineData("BEGIN FOR r IN c DO NULL; END FOR; END;")]
    [InlineData("BEGIN IF a THEN NULL; end\n if ; END;")]
    [InlineData("BEGIN CASE x WHEN 1 THEN IF a THEN SELECT 1; END IF; END CASE; END;")]
    [InlineData("CREATE PROCEDURE p() BEGIN IF 1 = 1 THEN SELECT 'it''s END'; END IF; END;")]
    [InlineData("SELECT id FROM t ORDER BY CASE WHEN id = 1 THEN 0 END FOR UPDATE;")]
    [InlineData("BEGIN SELECT 1; END IF 1 = 1 SELECT 2;")]
    public void ProceduralEnds_DoNotCloseTheBlock(string body)
    {
        var script = ParseWithSource($"EXECUTE db\nBEGIN\n    {body}\nEND\nPRINT 'after';");
        Assert.Equal(2, script.Statements.Count);
        Assert.Equal(body, Assert.IsType<ExecutePushdownStatement>(script.Statements[0]).SqlText);
    }

    [Theory]
    [InlineData("END\nIF @x = 1 PRINT 'a';", typeof(IfStatement))]
    [InlineData("END IF @x = 1 PRINT 'a';", typeof(IfStatement))]
    [InlineData("END;\nIF @x = 1 PRINT 'a';", typeof(IfStatement))]
    [InlineData("END\nWHILE @x < 1 BEGIN SET @x = 1; END", typeof(WhileStatement))]
    [InlineData("END WHILE @x < 1 BEGIN SET @x = 1; END", typeof(WhileStatement))]
    public void AnIfOrWhileAfterTheBlock_IsTheNextStatement(string rest, System.Type expected)
    {
        var script = ParseWithSource("EXECUTE db\nBEGIN\n    BEGIN IF 1 = 1 THEN NULL; END IF; END;\n" + rest);
        Assert.Equal(2, script.Statements.Count);
        Assert.IsType(expected, script.Statements[1]);
    }

    [Fact]
    public void ETLSqlReadableBodies_StillLexAsTokens()
    {
        // A body ETL-SQL can read is tokenized as before, so editor features keep working on it.
        var tokens = new Lexer("EXECUTE db BEGIN SELECT 'a' AS x; END").Tokenize();
        Assert.DoesNotContain(tokens, t => t.Type == TokenType.NATIVE_TEXT);
        Assert.Contains(tokens, t => t.Type == TokenType.STRING_LITERAL && t.Value == "a");
    }

    [Fact]
    public void UnreadableBody_BecomesOneNativeToken_WithItsPosition()
    {
        const string sql = "EXECUTE db WITH (@x)\nBEGIN\n  SELECT q'[it's]';\nEND";
        var native = Assert.Single(new Lexer(sql).Tokenize(), t => t.Type == TokenType.NATIVE_TEXT);
        Assert.Equal("SELECT q'[it's]';", native.Value);
        Assert.Equal(3, native.Line);
        Assert.Equal(3, native.Column);
        Assert.Equal(sql.IndexOf("SELECT", StringComparison.Ordinal), native.Offset);
    }

    [Theory]
    [InlineData("EXEC dbo.proc @a\nBEGIN\n  PRINT 'x';\nEND")]
    [InlineData("EXEC ('SELECT 1') AT db\nIF 1 = 1\nBEGIN\n  PRINT 'x';\nEND")]
    public void OtherFormsFollowedByABlock_AreNotNative(string sql)
    {
        Assert.DoesNotContain(new Lexer(sql).Tokenize(), t => t.Type == TokenType.NATIVE_TEXT);
    }

    [Fact]
    public void NativeQuoting_OutsideABlock_StillFails()
    {
        Assert.Throws<SyntaxException>(() => new Lexer(@"SELECT 'it\'s' AS a;").Tokenize());
    }

    [Fact]
    public void UnterminatedNativeQuote_IsStillReported()
    {
        Assert.ThrowsAny<Exception>(() => ParseWithSource("EXECUTE db\nBEGIN\n  SELECT 'open;\nEND"));
    }

    [Theory]
    [InlineData("SELECT 1 END", 9)]
    [InlineData("SELECT CASE WHEN 1 THEN 2 END END", 30)]
    [InlineData("BEGIN SELECT 1; END END", 20)]
    [InlineData("BEGIN TRANSACTION; COMMIT; END", 27)]
    [InlineData("SELECT @end, #end, $end$ x $end$ END", 33)]
    [InlineData("SELECT 'END' END", 13)]
    [InlineData("SELECT 'open END", -1)]
    [InlineData("SELECT 1", -1)]
    public void Scanner_FindsTheClosingEnd(string body, int expected)
    {
        Assert.Equal(expected, NativeBlockScanner.FindClosingEnd(body, 0, backslashEscapes: false));
    }

    [Theory]
    [InlineData("SELECT 'it\\'s';\nEND")]
    [InlineData("SELECT 1; # it's\nEND")]
    public void Scanner_BackslashMode_ReadsMySqlEscapesAndHashComments(string body)
    {
        Assert.Equal(-1, NativeBlockScanner.FindClosingEnd(body, 0, backslashEscapes: false));
        Assert.Equal(body.LastIndexOf("END", StringComparison.Ordinal), NativeBlockScanner.FindClosingEnd(body, 0, backslashEscapes: true));
    }

    [Theory]
    [InlineData("INSERT INTO t VALUES (1); COMMIT;", "COMMIT")]
    [InlineData("commit transaction", "COMMIT")]
    [InlineData("INSERT INTO t VALUES (1);\nROLLBACK", "ROLLBACK")]
    [InlineData("ROLLBACK TRANSACTION;", "ROLLBACK")]
    [InlineData("SELECT 'it\\'s'; COMMIT;", "COMMIT")]
    [InlineData("SELECT 'COMMIT', \"ROLLBACK\", [commit], `rollback`;", null)]
    [InlineData("-- COMMIT\n/* ROLLBACK */ SELECT 1;", null)]
    [InlineData("DO $$ BEGIN COMMIT; END $$;", null)]
    [InlineData("SELECT q'[COMMIT]' FROM dual", null)]
    [InlineData("ROLLBACK TO SAVEPOINT s;", null)]
    [InlineData("ROLLBACK TO s", null)]
    [InlineData("SELECT t.commit, @commit, #rollback FROM t;", null)]
    [InlineData("SELECT committed_at FROM t;", null)]
    public void FindTransactionControl_SeesOnlyStatements(string sql, string? expected)
    {
        Assert.Equal(expected, NativeBlockScanner.FindTransactionControl(sql));
    }
}
