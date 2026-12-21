using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// NM01: after a native block or <c>EXEC ... AT</c>, <c>@@ROWCOUNT</c> is the rows loaded into the
/// <c>INTO</c> target when there is one, otherwise the database's affected-row count. It read 0 after a
/// DML-only block.
/// </summary>
public sealed class NativeBlockRowCountTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "etlsql-rowcount-" + Guid.NewGuid().ToString("N"));

    public NativeBlockRowCountTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private async Task<long> RowCountAfter(string body)
    {
        var provider = DependencyInjectionSetup.BuildServiceProvider();
        provider.GetRequiredService<ILogger>().SuppressConsole = true;
        var evaluator = provider.GetRequiredService<Evaluator>();
        var dir = _directory.Replace('\\', '/');
        var sql =
            $"CREATE CONNECTION db AS SQLITE(DATABASE = '{dir}/r.db');\n" +
            "EXECUTE db BEGIN\n    CREATE TABLE t (id INTEGER, v INTEGER);\n" +
            "    INSERT INTO t VALUES (1, 0), (2, 0), (3, 0);\nEND\n" +
            body + "\nDECLARE @r = @@ROWCOUNT;";
        await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
        return Convert.ToInt64(evaluator.GetVariable("@r"));
    }

    [Fact]
    public async Task ADmlOnlyBlock_CountsTheAffectedRows()
        => Assert.Equal(2, await RowCountAfter("EXECUTE db BEGIN\n    UPDATE t SET v = 1 WHERE id <= 2;\nEND"));

    [Fact]
    public async Task ABlockWithInto_CountsTheLoadedRows()
        => Assert.Equal(3, await RowCountAfter("EXECUTE db INTO #r BEGIN\n    SELECT * FROM t;\nEND"));

    [Fact]
    public async Task AMixedBlockWithInto_CountsTheLoadedRowsNotTheUpdate()
        => Assert.Equal(1, await RowCountAfter(
            "EXECUTE db INTO #r BEGIN\n    UPDATE t SET v = 1;\n    SELECT * FROM t WHERE id = 1;\nEND"));

    [Fact]
    public async Task ASelectOnlyBlockWithoutInto_ReadsZero()
        => Assert.Equal(0, await RowCountAfter("EXECUTE db BEGIN\n    SELECT * FROM t;\nEND"));

    [Fact]
    public async Task ExecAt_CountsTheAffectedRows()
        => Assert.Equal(3, await RowCountAfter("EXEC ('UPDATE t SET v = 2') AT db;"));

    [Fact]
    public async Task ExecAtWithInto_CountsTheLoadedRows()
        => Assert.Equal(2, await RowCountAfter("EXEC ('SELECT * FROM t WHERE id >= 2') AT db INTO #r;"));
}
