using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Manages DDL operations including creating and dropping tables, indexes, procedures, and functions.
/// Orchestrates schema changes across various data sources.
/// </summary>
public class SchemaManager(ILogger logger, Evaluator evaluator, VariableScopeManager variableScopeManager)
{
    private readonly ILogger _logger = logger;
    private readonly Evaluator _evaluator = evaluator;
    private readonly VariableScopeManager _variableScopeManager = variableScopeManager;

    // Index name -> the in-memory table it is on. An in-memory table keeps its indexes by column,
    // not by name, so without this DROP INDEX and REINDEX could not tell a real index from a typo.
    private readonly Dictionary<string, MemoryIndex> _memoryIndexes = new(StringComparer.OrdinalIgnoreCase);

    // The indexes that ALTER TABLE changed in the open transaction, the last one on top.
    private readonly Stack<(string Name, MemoryIndex Index)> _indexesBeforeAlter = new();

    private sealed record MemoryIndex(string Table, List<string> Columns, bool IsUnique);

    private void ForgetIndexesOf(string table)
    {
        foreach (var index in _memoryIndexes.Where(e => e.Value.Table.Equals(table, StringComparison.OrdinalIgnoreCase)).Select(e => e.Key).ToList())
            _memoryIndexes.Remove(index);
    }

    /// <summary>The indexes to save with a temp table.</summary>
    internal List<SavedIndex> IndexesOf(string table, InMemoryDataSource source) =>
        _memoryIndexes.Where(e => e.Value.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && e.Value.Columns.All(source.Schema.ContainsKey))
            .Select(e => new SavedIndex(e.Key, e.Value.Columns, e.Value.IsUnique)).ToList();

    internal async Task RestoreIndexesAsync(string table, InMemoryDataSource source, IEnumerable<SavedIndex> indexes)
    {
        foreach (var index in indexes) await CreateMemoryIndexAsync(source, index.Name, new MemoryIndex(table, index.Columns, index.IsUnique));
    }

    /// <summary>ALTER TABLE renamed a column, or dropped it when <paramref name="newName"/> is null.</summary>
    internal void ChangeIndexedColumn(string table, string column, string? newName)
    {
        bool Is(string name) => name.Equals(column, StringComparison.OrdinalIgnoreCase);
        foreach (var (name, index) in _memoryIndexes.Where(e => e.Value.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && e.Value.Columns.Exists(Is)).ToList())
        {
            if (_evaluator.TranCount > 0) _indexesBeforeAlter.Push((name, index));
            if (newName == null) _memoryIndexes.Remove(name);
            else _memoryIndexes[name] = index with { Columns = index.Columns.ConvertAll(c => Is(c) ? newName : c) };
        }
    }

    internal void ForgetIndexChanges() => _indexesBeforeAlter.Clear();

    /// <summary>A rollback brings the table from before ALTER TABLE back, with its indexes.</summary>
    internal void UndoIndexChanges()
    {
        while (_indexesBeforeAlter.TryPop(out var before)) _memoryIndexes[before.Name] = before.Index;
    }

    /// <summary>
    /// Executes <c>REINDEX name</c>. In-memory indexes are kept current on every write, so there
    /// is nothing to rebuild; the statement only has to fail on a name that is not an index, a
    /// table or a collation.
    /// </summary>
    public void EvaluateReindex(ReindexStatement stmt, IDictionary<string, IDataSource> connections)
    {
        if (_memoryIndexes.ContainsKey(stmt.Name)
            || connections.ContainsKey(stmt.Name)
            || stmt.Name.Equals("BINARY", StringComparison.OrdinalIgnoreCase)
            || stmt.Name.Equals("NOCASE", StringComparison.OrdinalIgnoreCase)
            || stmt.Name.Equals("RTRIM", StringComparison.OrdinalIgnoreCase))
            return;

        throw new ExecutionException($"Unknown index or table '{stmt.Name}' at Line {stmt.Line}. REINDEX takes the name of an index, a table or a collation.");
    }

    /// <summary>Executes a CREATE TABLE statement.</summary>
    public async Task EvaluateCreateTable(CreateTableStatement stmt, IDictionary<string, IDataSource> connections)
    {
        string connName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;
        bool isTemp = stmt.TargetTable.TableName.StartsWith("#") && stmt.TargetTable.ConnectionName == null;
        // A table of this session: a temp table, a table variable, or a table with a plain name and no connection.
        var hasSource = connections.TryGetValue(connName, out var existing);
        var isSessionTable = stmt.TargetTable.ConnectionName == null && existing is (InMemoryDataSource or AppendOnlyColumnDataSource);
        // COMPAT_BREAK: 0.24.0 — CREATE TABLE on a file connection did nothing (#398).
        if (hasSource && !isTemp && !isSessionTable && existing is not IDatabaseSource or IFileBackedDataSource)
            throw new ExecutionException(
                $"CREATE TABLE cannot create a table on the connection {connName}, because it is not a database. Write rows to it with SELECT ... INTO or INSERT INTO, or create a temp table such as #{stmt.TargetTable.TableName}.",
                null, stmt.Line, stmt.Column);

        if (_evaluator.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would create table {connName}", ConsoleColor.Yellow);
            return;
        }

        // CREATE OR REPLACE TABLE: drop any existing relational table first. (Temp/in-memory tables are
        // replaced by the overwrite below, so they need no explicit drop.)
        if (stmt.OrReplace && !isTemp && connections.TryGetValue(connName, out var toReplace) && toReplace is IDatabaseSource replaceSql)
        {
            await foreach (var _ in MutationGuard.Statement(replaceSql, () => replaceSql.ExecuteRawSql($"DROP TABLE IF EXISTS {_evaluator.GetSqlTableName(stmt.TargetTable, replaceSql.SqlDialect)};", null, _evaluator.CancellationToken))) { }
        }

        if (isTemp || isSessionTable || !connections.ContainsKey(connName))
        {
            // COMPAT_BREAK: 0.24.0 — IF NOT EXISTS replaced an existing table with an empty one (#380).
            if (stmt.IfNotExists && connections.ContainsKey(connName)) return;
            // COMPAT_BREAK: 0.24.0 — a second CREATE TABLE replaced the table, and its rows were lost (#389).
            if (!stmt.OrReplace && connections.ContainsKey(connName))
                throw new ExecutionException(
                    $"The table {connName} exists. Use DROP TABLE first, or CREATE OR REPLACE TABLE to replace it and its rows. CREATE TABLE IF NOT EXISTS keeps it.",
                    null, stmt.Line, stmt.Column);
            foreach (var column in stmt.Columns) ETL_SQL.Core.Data.TypeConverter.RequireKnown(column.DataType);
            if (stmt.Columns.Find(column => column.IsIdentity) is { } identity) RequireNumberType(identity);

            if (isTemp && !connections.ContainsKey(connName))
                LiveObjectLimits.EnsureTempTableCapacity(_evaluator);

            if (isTemp && _evaluator.UseColumnarTempTables && !_evaluator.IsPersistentSession && IsColumnarEligible(stmt))
            {
                connections[connName] = new AppendOnlyColumnDataSource(
                    stmt.Columns,
                    segmentRowCapacity: _evaluator.BatchSize,
                    memoryArbiter: ((IExecutionContext)_evaluator).MemoryArbiter,
                    tableConstraints: stmt.TableConstraints,
                    segmentByteCapacity: ((IExecutionContext)_evaluator).EffectiveBatchTargetBytes)
                {
                    ExecutionContext = _evaluator
                };
                return;
            }
            var mem = new InMemoryDataSource();
            mem.ExecutionContext = _evaluator;
            mem.Validator = _evaluator;
            mem.SetSchema(stmt.Columns, stmt.TableConstraints);
            connections[connName] = mem;
        }
        else
        {
            if (connections.TryGetValue(connName, out var conn) && conn is IDatabaseSource sqlConn)
            {
                var sql = _evaluator.CompileQuery(stmt with { OrReplace = false }, sqlConn.SqlDialect).Sql;
                await foreach (var _ in MutationGuard.Statement(sqlConn, () => sqlConn.ExecuteRawSql(sql, null, _evaluator.CancellationToken))) { }
            }
        }
    }

    private static void RequireNumberType(ColumnDefinition identity)
    {
        var type = ETL_SQL.Core.Data.TypeCatalog.Find(identity.DataType)?.ValueType;
        var isWhole = type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
            || type == typeof(decimal) && !identity.DataType.Equals("MONEY", StringComparison.OrdinalIgnoreCase)
                && (!identity.DataType.Contains(',') || identity.DataType.Replace(" ", "").EndsWith(",0)", StringComparison.Ordinal));
        if (!isWhole)
            throw new ExecutionException(
                $"IDENTITY column '{identity.ColumnName}' needs a whole-number type, such as INT or BIGINT, not {identity.DataType}.",
                null, identity.Line, identity.Column);
    }

    private static bool IsColumnarEligible(CreateTableStatement statement)
    {
        if (statement.Columns.Any(column => column.IsIdentity
            || column.DefaultExpression != null
            || column.CheckConstraint != null
            || column.ForeignKey != null))
            return false;
        if (statement.TableConstraints.Any(constraint => constraint is TableCheckConstraint or TableForeignKeyConstraint))
            return false;
        try
        {
            foreach (var column in statement.Columns) ColumnBatchAdapter.GetPhysicalType(column.DataType);
            return statement.Columns.Count > 0;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Executes a DROP TABLE statement.</summary>
    public async Task EvaluateDropTable(DropTableStatement stmt, IDictionary<string, IDataSource> connections)
    {
        string connName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;

        if (_evaluator.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would drop table {connName} (IfExists: {stmt.IfExists})", ConsoleColor.Yellow);
            return;
        }

        if (connName.StartsWith("#") && stmt.TargetTable.ConnectionName == null)
        {
            if (connections.TryGetValue(connName, out var src))
            {
                await src.DisposeAsync();
                connections.Remove(connName);
                ForgetIndexesOf(connName);
            }
            else if (!stmt.IfExists)
                throw new ExecutionException($"Table not found: {connName}");
        }
        else if (connections.TryGetValue(connName, out var conn))
        {
            if (conn is IDatabaseSource sqlConn)
            {
                var ifExists = stmt.IfExists ? "IF EXISTS " : "";
                await foreach (var _ in MutationGuard.Statement(sqlConn, () => sqlConn.ExecuteRawSql($"DROP TABLE {ifExists}{_evaluator.GetSqlTableName(stmt.TargetTable, sqlConn.SqlDialect)};", null, _evaluator.CancellationToken))) { }
            }
            else
            {
                await conn.DisposeAsync();
                connections.Remove(connName);
                ForgetIndexesOf(connName);
            }
        }
        else if (!stmt.IfExists)
        {
            throw new ExecutionException($"Table or connection not found: {connName}");
        }
    }

    /// <summary>Executes a DROP CONNECTION statement.</summary>
    public async Task EvaluateDropConnection(DropConnectionStatement stmt, IDictionary<string, IDataSource> connections)
    {
        if (_evaluator.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would drop connection {stmt.ConnectionName}", ConsoleColor.Yellow);
            return;
        }

        if (connections.TryGetValue(stmt.ConnectionName, out var ds))
        {
            await ds.DisposeAsync();
            connections.Remove(stmt.ConnectionName);
            _logger.WriteLine($"Connection {stmt.ConnectionName} dropped.", ConsoleColor.Yellow);
        }
        else if (!stmt.IfExists)
        {
            throw new ExecutionException($"Connection not found: {stmt.ConnectionName}");
        }
    }

    /// <summary>Executes a DROP PROCEDURE statement.</summary>
    public void EvaluateDropProcedure(DropProcedureStatement stmt)
    {
        if (_evaluator.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would drop procedure {stmt.ProcedureName}", ConsoleColor.Yellow);
            return;
        }

        if (!_variableScopeManager.RemoveProcedure(stmt.ProcedureName) && !stmt.IfExists)
            throw new ExecutionException($"Procedure not found: {stmt.ProcedureName}");
    }

    /// <summary>Executes a DROP FUNCTION statement.</summary>
    public void EvaluateDropFunction(DropFunctionStatement stmt)
    {
        if (_evaluator.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would drop function {stmt.FunctionName}", ConsoleColor.Yellow);
            return;
        }

        if (!_variableScopeManager.RemoveFunction(stmt.FunctionName) && !stmt.IfExists)
            throw new ExecutionException($"Function not found: {stmt.FunctionName}");
    }

    /// <summary>Executes a DROP INDEX statement.</summary>
    public async Task EvaluateDropIndex(DropIndexStatement stmt, IDictionary<string, IDataSource> connections)
    {
        if (stmt.Table != null)
        {
            string connName = stmt.Table.ConnectionName ?? stmt.Table.TableName;
            if (_evaluator.IsWhatIf)
            {
                _logger.WriteLine($"WHAT IF: Would drop index {stmt.IndexName} from {connName}", ConsoleColor.Yellow);
                return;
            }
            if (connections.TryGetValue(connName, out var connection) && connection is InMemoryDataSource or AppendOnlyColumnDataSource)
            {
                if (_memoryIndexes.TryGetValue(stmt.IndexName, out var index) && index.Table.Equals(connName, StringComparison.OrdinalIgnoreCase))
                {
                    await DropMemoryIndexAsync(stmt.IndexName, index, connections);
                    _logger.WriteLine($"Index {stmt.IndexName} dropped from {connName}", ConsoleColor.Yellow);
                }
                else if (!stmt.IfExists)
                {
                    throw new ExecutionException($"Unknown index '{stmt.IndexName}' on {connName} at Line {stmt.Line}.");
                }
            }
            else if (connection is IDatabaseSource sqlConn)
            {
                var ifExists = stmt.IfExists ? "IF EXISTS " : "";
                await foreach (var _ in MutationGuard.Statement(sqlConn, () => sqlConn.ExecuteRawSql($"DROP INDEX {ifExists}{stmt.IndexName} ON {_evaluator.GetSqlTableName(stmt.Table, sqlConn.SqlDialect)};", null, _evaluator.CancellationToken))) { }
            }
        }
        else
        {
            if (_memoryIndexes.TryGetValue(stmt.IndexName, out var index))
            {
                var owner = index.Table;
                if (_evaluator.IsWhatIf)
                {
                    _logger.WriteLine($"WHAT IF: Would drop index {stmt.IndexName} from {owner}", ConsoleColor.Yellow);
                    return;
                }
                await DropMemoryIndexAsync(stmt.IndexName, index, connections);
                _logger.WriteLine($"Index {stmt.IndexName} dropped from {owner}", ConsoleColor.Yellow);
                return;
            }

            // Not an in-memory index: a database connection may own it. A source with no SQL
            // engine behind it (MOCKDB) holds no indexes and accepts any statement, so it is not asked.
            bool executedAny = false;
            foreach (var conn in connections.Values)
            {
                if (conn is IDatabaseSource { SupportsSqlPushdown: true } sqlConn)
                {
                    if (_evaluator.IsWhatIf)
                    {
                        _logger.WriteLine($"WHAT IF: Would drop index {stmt.IndexName} from database source", ConsoleColor.Yellow);
                        executedAny = true;
                        continue;
                    }
                    var ifExists = stmt.IfExists ? "IF EXISTS " : "";
                    await foreach (var _ in MutationGuard.Statement(sqlConn, () => sqlConn.ExecuteRawSql($"DROP INDEX {ifExists}{stmt.IndexName};", null, _evaluator.CancellationToken))) { }
                    executedAny = true;
                }
            }

            if (!executedAny && !stmt.IfExists)
            {
                throw new ExecutionException($"Unknown index '{stmt.IndexName}' at Line {stmt.Line}. No in-memory table has an index of that name, and no database connection is open to ask.");
            }
        }
    }

    // COMPAT_BREAK: 0.24 — a unique index of two columns made each of them unique (#430).
    private async Task CreateMemoryIndexAsync(InMemoryDataSource table, string name, MemoryIndex index)
    {
        if (index.IsUnique) await table.CreateIndexAsync(index.Columns, true, _evaluator.CancellationToken);
        else foreach (var column in index.Columns) await table.CreateIndexAsync([column], false, _evaluator.CancellationToken);
        _memoryIndexes[name] = index;
    }

    /// <summary>Removes the index from the table too, so that a unique index stops refusing rows (#430).</summary>
    private async Task DropMemoryIndexAsync(string name, MemoryIndex index, IDictionary<string, IDataSource> connections)
    {
        _memoryIndexes.Remove(name);
        if (!connections.TryGetValue(index.Table, out var source) || source is not InMemoryDataSource table) return;

        if (index.IsUnique) table.DropIndex(index.Columns);
        else foreach (var column in index.Columns) table.DropIndex([column]);
        foreach (var other in _memoryIndexes.Values.Where(other => other.Table.Equals(index.Table, StringComparison.OrdinalIgnoreCase)))
        {
            if (other.IsUnique) await table.CreateIndexAsync(other.Columns, true, _evaluator.CancellationToken);
            else foreach (var column in other.Columns) await table.CreateIndexAsync([column], false, _evaluator.CancellationToken);
        }
    }

    /// <summary>Executes a CREATE INDEX statement.</summary>
    public async Task EvaluateCreateIndex(CreateIndexStatement stmt, IDictionary<string, IDataSource> connections)
    {
        string connName = stmt.TargetTable.ConnectionName ?? stmt.TargetTable.TableName;
        if (!connections.TryGetValue(connName, out var connection)) throw new ExecutionException($"Unknown connection: {connName}");

        if (_evaluator.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would create index {stmt.IndexName} on {connName} ({string.Join(", ", stmt.Columns)})", ConsoleColor.Yellow);
            return;
        }

        if (connection is InMemoryDataSource mem)
        {
            await CreateMemoryIndexAsync(mem, stmt.IndexName, new MemoryIndex(connName, stmt.Columns, stmt.IsUnique));
            _logger.WriteLine($"Index {stmt.IndexName} created on {connName} ({string.Join(", ", stmt.Columns)})", ConsoleColor.Green);
        }
        else if (connection is AppendOnlyColumnDataSource)
        {
            var mutable = (InMemoryDataSource)await TempTableStorageRouter.EnsureMutableAsync(
                _evaluator, connName, connection, "CREATE INDEX");
            await CreateMemoryIndexAsync(mutable, stmt.IndexName, new MemoryIndex(connName, stmt.Columns, stmt.IsUnique));
            _logger.WriteLine($"Index {stmt.IndexName} created on {connName} ({string.Join(", ", stmt.Columns)})", ConsoleColor.Green);
        }
        else
        {
            _logger.WriteLine($"Warning: Indexing not natively supported for {connection.GetType().Name}. Skipping.", ConsoleColor.Yellow);
        }
    }
}
