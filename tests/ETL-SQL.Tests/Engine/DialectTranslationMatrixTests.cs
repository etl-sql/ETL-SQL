using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine
{
    public class DialectTranslationMatrixTests
    {
        private static Script Parse(string source)
        {
            var tokens = new Lexer(source).Tokenize();
            return new Parser(tokens, source).Parse();
        }

        private static string Compile(string query, string dialect)
        {
            var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            var compiler = new QueryCompiler(ev);
            var stmt = Parse(query).Statements[0];
            return compiler.CompileQuery(stmt, TestDialects.Of(dialect)).Sql;
        }

        /// <summary>GitHub #749: MySQL reads || as OR, and nobody knows which database is behind an ODBC driver.</summary>
        [Fact]
        [Trait("CompatBreak", "0.25")]
        public void TextIsNotJoinedWithAnOr()
        {
            Assert.Equal("SELECT (CONCAT(a, @p0, b)) FROM t1", Compile("SELECT a || '-' || b FROM t1;", "MYSQL"));
            Assert.Throws<NotSentException>(() => Compile("SELECT a || b FROM t1;", "ODBC"));
        }

        // What the databases do with these forms is checked by TranslationMeaningTests. Null: the engine runs it.
        [Theory]
        [InlineData("SYSDATE", "GETDATE()", "LOCALTIMESTAMP", "SYSDATE")]
        [InlineData("NOW()", "GETDATE()", "LOCALTIMESTAMP", "SYSDATE")]
        [InlineData("GETDATE()", "GETDATE()", "LOCALTIMESTAMP", "SYSDATE")]
        [InlineData("TRUNC(c1)", null, null, null)]
        [InlineData("TRUNC(c1, 'MM')", "DATEADD(MONTH, DATEDIFF(MONTH, 0, c1), 0)", "DATE_TRUNC('month', CAST(c1 AS TIMESTAMP))", "TRUNC(c1, 'MM')")]
        [InlineData("TRUNC(c1, 'YEAR')", "DATEADD(YEAR, DATEDIFF(YEAR, 0, c1), 0)", "DATE_TRUNC('year', CAST(c1 AS TIMESTAMP))", "TRUNC(c1, 'YYYY')")]
        [InlineData("CAST(c1 AS VARCHAR)", "CONVERT(NVARCHAR(MAX), c1, 121)", "CAST(c1 AS TEXT)", null)]
        [InlineData("TRY_CAST(c1 AS INT)", null, null, null)]
        [InlineData("UPPER(c1)", "UPPER(c1)", "UPPER(c1)", "UPPER(c1)")]
        [InlineData("ISNULL(c1, 'N/A')", "COALESCE(c1, @p0)", "COALESCE(c1, @p0)", "COALESCE(c1, @p0)")]
        [InlineData("YEAR(c1)", "DATEPART(YEAR, c1)", "CAST(EXTRACT(YEAR FROM c1) AS INTEGER)", "TO_NUMBER(TO_CHAR(c1, 'YYYY'))")]
        [InlineData("MONTH(c1)", "DATEPART(MONTH, c1)", "CAST(EXTRACT(MONTH FROM c1) AS INTEGER)", "TO_NUMBER(TO_CHAR(c1, 'MM'))")]
        [InlineData("DAY(c1)", "DATEPART(DAY, c1)", "CAST(EXTRACT(DAY FROM c1) AS INTEGER)", "TO_NUMBER(TO_CHAR(c1, 'DD'))")]
        [InlineData("LEN(c1)", "(LEN(CONVERT(NVARCHAR(MAX), c1, 121) + N'x') - 1)", "LENGTH(CAST(c1 AS TEXT))", "LENGTH(c1)")]
        [InlineData("LENGTH(c1)", "(LEN(CONVERT(NVARCHAR(MAX), c1, 121) + N'x') - 1)", "LENGTH(CAST(c1 AS TEXT))", "LENGTH(c1)")]
        [InlineData("SUBSTRING(c1, 1, 3)", "SUBSTRING(c1, 1, 3)", "SUBSTRING(c1, 1, 3)", "SUBSTR(c1, 1, 3)")]
        [InlineData("'Dept ' || id", "(@p0 + CONVERT(NVARCHAR(MAX), id, 121))", "(CAST(@p0 AS TEXT) || CAST(id AS TEXT))", "(CASE WHEN id IS NOT NULL THEN @p0 || id END)")]
        public void VerifyDialectFunctionRewriting(string value, string? mssql, string? postgres, string? oracle)
        {
            Assert.Equal((mssql, postgres, oracle), (Value(value, "MSSQL", "[t1]"), Value(value, "POSTGRES", "t1"), Value(value, "ORACLE", "T1")));
        }

        private static string? Value(string value, string dialect, string table)
        {
            try { return Compile($"SELECT {value} FROM t1;", dialect)["SELECT ".Length..^$" FROM {table}".Length]; }
            catch (NotSentException) { return null; }
        }
    }
}
