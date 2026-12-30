using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Engines;

/// <summary>One table that <c>*</c> stands for: the names it answers to and its columns.</summary>
/// <param name="Qualifier">The name that joined rows use for its columns, as in <c>b.id</c>. Null without a join.</param>
internal sealed record StarSource(IReadOnlyList<string> Names, string? Qualifier, IReadOnlyList<string> Columns)
{
    public TableSchema? Aliases { get; init; }

    internal static bool IsDirectory(TableReference table, IExecutionContext context)
    {
        if (table.Subquery != null || table.TableOperators.Count > 0) return false;
        if (table.FunctionCall is { } call)
            return call.FunctionName.ToUpperInvariant() is "DIRECTORY" or "FILE_LIST";
        return context.Connections.TryGetValue(table.ConnectionName ?? table.TableName, out var source)
            && source.ConnectorType.Equals("DIRECTORY", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Lookup aliases survive an unmodified listing projection into a temporary table.</summary>
    internal static TableSchema? DirectoryAliases(Statement? query, IExecutionContext context)
    {
        if (query is not SelectStatement { Joins: not { Count: > 0 }, Columns: [{ } only], FromTable: { } from }
            || !StarSources.IsStar(only.Expression, out _) || from.Subquery != null || from.TableOperators.Count != 0)
            return null;
        if (IsDirectory(from, context)) return DirectoryListing.CreateSchema();
        if (from.FunctionCall is { } call)
            return call.FunctionName.ToUpperInvariant() switch
            {
                "ARCHIVE_LIST" => ListingSchema.Archive(),
                "REMOTE_FILE_LIST" => ListingSchema.Remote(),
                "EXCEL_SHEET_LIST" => ListingSchema.Worksheets(),
                _ => null
            };
        if (!context.Connections.TryGetValue(from.ConnectionName ?? from.TableName, out var source)) return null;
        return source.ConnectorType.ToUpperInvariant() switch
        {
            "EXCEL" when from.TableName.Equals("_sheets", StringComparison.OrdinalIgnoreCase) => ListingSchema.Worksheets(),
            "SFTP" or "FTP" or "S3" or "AZURE_BLOB" => ListingSchema.Remote(),
            _ => null
        };
    }

    public static StarSource Of(TableReference table, IReadOnlyList<string> columns, bool joined)
    {
        var name = table.Alias ?? table.TableName;
        var names = new List<string>();
        if (!string.IsNullOrEmpty(name)) names.Add(name);
        names.AddRange(OuterJoinShape.OperatorAliases(table));
        if (table.Alias == null)
        {
            // dbo.Orders.* and db.dbo.Orders.* name the table too.
            var full = name;
            foreach (var part in new[] { table.SchemaName, table.DatabaseName, table.ConnectionName })
                if (!string.IsNullOrEmpty(part)) names.Add(full = $"{part}.{full}");
        }
        return new StarSource(names, joined && !string.IsNullOrEmpty(name) ? name : null, columns);
    }

    public bool Answers(string qualifier) => Names.Contains(qualifier, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Finds the columns of every table in a join, so that <c>*</c> returns all of them and <c>b.*</c> returns those of
/// <c>b</c> (#353). The columns come from the table reference where possible. A source that must run to name its columns,
/// such as a dynamic pivot or some table functions, is read once into a work table, and the join reads that table.
/// </summary>
internal sealed class StarSources : IAsyncDisposable
{
    private readonly IExecutionContext _context;
    private readonly List<(string Name, InMemoryDataSource Table)> _workTables = [];

    private StarSources(IExecutionContext context, SelectStatement statement)
    {
        _context = context;
        Statement = statement;
    }

    /// <summary>The statement to run: a source that was read into a work table is replaced by that table.</summary>
    public SelectStatement Statement { get; private set; }

    /// <summary>The tables of the join in order, or null if the statement has no join or no <c>*</c>.</summary>
    public IReadOnlyList<StarSource>? Tables { get; private set; }

    /// <summary>Whether a select item is <c>*</c> or <c>t.*</c>, with or without modifiers.</summary>
    public static bool IsStar(Expression expression, out string? qualifier)
    {
        qualifier = null;
        switch (expression)
        {
            case StarExpression star:
                qualifier = star.Qualifier;
                return true;
            case IdentifierExpression { Name: "*" }:
                return true;
            case IdentifierExpression { Name: var name } when name.EndsWith(".*", StringComparison.Ordinal):
                qualifier = name[..^2];
                return true;
            default:
                return false;
        }
    }

    public static async Task<StarSources> ResolveAsync(
        SelectStatement statement, IReadOnlyList<string> fromColumns, DataTable? firstBatch, IExecutionContext context, ILogger logger)
    {
        var sources = new StarSources(context, statement);
        if (statement.Joins is not { Count: > 0 } || !statement.Columns.Any(column => IsStar(column.Expression, out _)))
            return sources;
        try
        {
            await sources.FindAsync(fromColumns, firstBatch, logger);
            return sources;
        }
        catch
        {
            await sources.DisposeAsync();
            throw;
        }
    }

    private async Task FindAsync(IReadOnlyList<string> fromColumns, DataTable? firstBatch, ILogger logger)
    {
        var from = Statement.FromTable;
        if (fromColumns.Count == 0) fromColumns = await OuterJoinShape.ColumnsOfAsync(from, _context) ?? [];
        var tables = new List<StarSource>
        {
            StarSource.Of(from, fromColumns, joined: true) with { Aliases = firstBatch?.Schema }
        };

        for (int i = 0; i < Statement.Joins!.Count; i++)
        {
            var join = Statement.Joins[i];
            if (!OuterJoinShape.AddsColumns(join)) continue;

            IReadOnlyList<string>? columns = await OuterJoinShape.ColumnsOfAsync(join.Table, _context);
            if (columns == null)
            {
                columns = join.IsApply
                    ? await RunApplyAsync(i, firstBatch, logger)
                    : await ReadOnceAsync(i);
            }
            tables.Add(StarSource.Of(Statement.Joins[i].Table, columns, joined: true) with
            {
                Aliases = StarSource.IsDirectory(join.Table, _context) ? DirectoryListing.CreateSchema() : null
            });
        }
        Tables = tables;
    }

    /// <summary>Reads a joined source into a work table and makes the join use it. Running it twice could repeat a side effect.</summary>
    private async Task<IReadOnlyList<string>> ReadOnceAsync(int index)
    {
        var join = Statement.Joins![index];
        var table = new InMemoryDataSource { ExecutionContext = _context, MaxInMemoryBatches = _context.MaxInMemoryBatches };
        var name = $"__star_{Guid.NewGuid():N}";
        _workTables.Add((name, table));

        IReadOnlyList<string> columns = [];
        async IAsyncEnumerable<DataTable> Batches()
        {
            await foreach (var batch in _context.ResolveAndApplyOperators(join.Table))
            {
                if (columns.Count == 0 && batch.ColumnNames.Count > 0)
                {
                    columns = batch.ColumnNames.ToList();
                    table.SourceAliases = batch.Schema;
                    table.SetSchema(columns.Select(column => new ColumnDefinition(column, "ANY", false)));
                }
                if (batch.Rows.Count > 0) yield return batch;
            }
        }
        await MutationGuard.WriteBatches(table, Batches(), append: true, _context.CancellationToken);
        if (columns.Count == 0) columns = await OuterJoinShape.ColumnsOfAsync(join.Table, _context) ?? throw Unknown(join.Table);

        _context.LocalSources[name] = table;
        var alias = join.Table.Alias ?? OuterJoinShape.OperatorAliases(join.Table).FirstOrDefault() ?? join.Table.TableName;
        var joins = Statement.Joins.ToList();
        joins[index] = join with
        {
            Table = new TableReference(name, alias: alias) { Line = join.Table.Line, Column = join.Table.Column }
        };
        Statement = Statement with { Joins = joins };
        return columns;
    }

    /// <summary>
    /// APPLY runs its right side for each left row, so the names come from joining the first rows. An APPLY without left
    /// rows returns nothing, and its columns stay unknown.
    /// </summary>
    private async Task<IReadOnlyList<string>> RunApplyAsync(int index, DataTable? firstBatch, ILogger logger)
    {
        var join = Statement.Joins![index];
        if (firstBatch is not { Rows.Count: > 0 }) return [];
        // The probe runs every join up to this one, so none of them may have an effect.
        if (!CanRunAgain(join.Table)) throw Unknown(join.Table);
        for (int i = 0; i <= index; i++)
        {
            var earlier = Statement.Joins[i];
            if (earlier.Condition != null && !IsPlain(earlier.Condition)) throw Unknown(join.Table);
            if (i == index || IsStoredTable(earlier.Table) || CanRunAgain(earlier.Table)) continue;
            if (earlier.IsApply) throw Unknown(join.Table);
            await ReadOnceAsync(i);
        }

        var leftName = Statement.FromTable.Alias ?? Statement.FromTable.TableName;
        var prefix = (join.Table.Alias ?? join.Table.TableName) + ".";
        var left = firstBatch.Rows.Select(row => JoinEngine.QualifyForApply(row, leftName)).ToAsyncEnumerable();
        var joins = Statement.Joins.Take(index + 1).ToList();
        await foreach (var row in new JoinEngine(_context, logger).ApplyJoinsStreaming(left, joins, Statement with { Joins = joins, WhereClause = null }))
        {
            if (await OuterJoinShape.ColumnsOfAsync(join.Table, _context) is { } returned) return returned;
            var names = OuterJoinShape.NamesOf(row)
                .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(name => name[prefix.Length..]).ToList();
            if (names.Count > 0) return names;
        }
        return await OuterJoinShape.ColumnsOfAsync(join.Table, _context) ?? throw Unknown(join.Table);
    }

    /// <summary>
    /// Whether running the source once more has no effect. Only the engine's own functions qualify: a function of a
    /// database or of the script could change data, also from inside a subquery or an argument.
    /// </summary>
    private bool CanRunAgain(TableReference table) =>
        table is { FunctionCall: { } function, ConnectionName: null, SchemaName: null, TableOperators.Count: 0 } && IsBuiltIn(function);

    /// <summary>A table, not a subquery, function or view, which could call a function of the script.</summary>
    private bool IsStoredTable(TableReference table) =>
        table is { FunctionCall: null, Subquery: null, TableOperators.Count: 0 }
        && !(table.ConnectionName == null && table.TableName != null && _context is Evaluator evaluator && evaluator.TryGetView(table.TableName, out _));

    // SET_JOB_STATE is the only function of the engine that stores something.
    private bool IsBuiltIn(FunctionCallExpression call) =>
        _context.FunctionRegistry.IsRegistered(call.FunctionName)
        && !call.FunctionName.Equals("SET_JOB_STATE", StringComparison.OrdinalIgnoreCase)
        && call.Arguments.All(IsPlain);

    private bool IsPlain(Expression expression) => expression switch
    {
        LiteralExpression or IdentifierExpression or VariableExpression => true,
        FunctionCallExpression { Window: null } call => IsBuiltIn(call),
        BinaryExpression binary => IsPlain(binary.Left) && IsPlain(binary.Right),
        UnaryExpression unary => IsPlain(unary.Expression),
        IsNullExpression isNull => IsPlain(isNull.Expression),
        BetweenExpression between => IsPlain(between.Left) && IsPlain(between.Start) && IsPlain(between.End),
        LikeExpression like => IsPlain(like.Left) && IsPlain(like.Pattern) && (like.EscapeChar == null || IsPlain(like.EscapeChar)),
        _ => false,
    };

    private static ExecutionException Unknown(TableReference table) => new(
        $"SELECT * cannot find the columns of '{table.Alias ?? table.TableName}' without running it again. Name the columns instead of using *.",
        null, table.Line, table.Column);

    public async ValueTask DisposeAsync()
    {
        foreach (var (name, table) in _workTables)
        {
            _context.LocalSources.Remove(name);
            await table.DisposeAsync();
        }
        _workTables.Clear();
    }
}
