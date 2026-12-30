using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Helper service for preparing query metadata, such as expanding SELECT * into explicit columns.
/// </summary>
public class QueryMetadataHelper
{
    public Task<(List<SelectColumn> Columns, List<string> Names)> ExpandColumns(SelectStatement stmt, List<string> sourceColumns) =>
        Task.FromResult(ExpandColumns(stmt, sourceColumns, null));

    /// <param name="tables">The joined tables in order. Null if the query reads one table.</param>
    internal (List<SelectColumn> Columns, List<string> Names) ExpandColumns(
        SelectStatement stmt, List<string> sourceColumns, IReadOnlyList<StarSource>? tables, TableSchema? sourceSchema = null)
    {
        var final = new List<SelectColumn>();
        foreach (var col in stmt.Columns)
        {
            if (!StarSources.IsStar(col.Expression, out var qualifier)) { final.Add(col); continue; }

            // Each side of a join can have a different meaning for the same modifier name.
            foreach (var table in SourcesOf(stmt, col, qualifier, sourceColumns, tables))
            {
                var columns = table.Columns.Select(name => (Name: name, Reference: (Expression)new IdentifierExpression(
                    table.Qualifier == null || name.Contains('.') ? name : $"{table.Qualifier}.{name}")));
                if (col.Expression is StarExpression star)
                {
                    var schema = tables == null ? sourceSchema : table.Aliases;
                    final.AddRange(ApplyModifiers(star, columns, schema));
                }
                else
                {
                    foreach (var (name, reference) in columns) final.Add(new SelectColumn(reference, name));
                }
            }
        }

        var names = new List<string>();
        for (int i = 0; i < final.Count; i++)
        {
            var col = final[i];
            names.Add(col.Alias ?? (col.Expression is IdentifierExpression id ? id.Name.Split('.').Last() : ETL_SQL.Data.GeneratedColumns.Name(i + 1)));
        }
        return stmt.IntoTable != null
            ? (final, RequireUnique(names, stmt.IntoTable.TableName, stmt))
            : GiveUniqueNames(final, names, sourceColumns);
    }

    /// <summary>Applies <c>EXCLUDE</c>, <c>REPLACE</c>, <c>RENAME</c> and the pattern of a <c>*</c> to its columns.</summary>
    internal static List<SelectColumn> ApplyModifiers(StarExpression star, IEnumerable<(string Name, Expression Reference)> columns, TableSchema? schema = null)
    {
        string Resolve(string name)
        {
            int index = schema?.GetIndex(name) ?? -1;
            return index < 0 ? name : schema!.GetName(index);
        }

        var result = new List<SelectColumn>();
        var excl = new HashSet<string>(star.Exclude.Select(Resolve), StringComparer.OrdinalIgnoreCase);
        var replaceMap = star.Replace.ToDictionary(r => Resolve(r.Column), r => r.Value, StringComparer.OrdinalIgnoreCase);
        var renameMap = star.Rename.ToDictionary(r => Resolve(r.Column), r => r.NewName, StringComparer.OrdinalIgnoreCase);
        System.Text.RegularExpressions.Regex? patternRegex = star.Pattern != null
            ? new System.Text.RegularExpressions.Regex(star.Pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            : null;
        foreach (var (sc, reference) in columns)
        {
            var baseName = sc.Contains('.') ? sc.Split('.').Last() : sc;
            if (excl.Contains(sc) || excl.Contains(baseName)) continue;
            if (patternRegex != null && !patternRegex.IsMatch(baseName)) continue;
            Expression colExpr = replaceMap.TryGetValue(baseName, out var rv) ? rv
                               : replaceMap.TryGetValue(sc, out var rv2) ? rv2
                               : reference;
            string alias = renameMap.TryGetValue(baseName, out var nn) ? nn
                         : renameMap.TryGetValue(sc, out var nn2) ? nn2
                         : sc;
            result.Add(new SelectColumn(colExpr, alias));
        }
        return result;
    }

    /// <summary>
    /// The columns that one <c>*</c> stands for. In a join each one is read as <c>table.column</c>: a bare name finds the
    /// first table that has it, or the other table on a row without a match.
    /// </summary>
    private static IReadOnlyList<StarSource> SourcesOf(
        SelectStatement stmt, SelectColumn star, string? qualifier, List<string> sourceColumns, IReadOnlyList<StarSource>? tables)
    {
        tables ??= stmt.FromTable == null ? [] : [StarSource.Of(stmt.FromTable, sourceColumns, joined: false)];
        var chosen = qualifier == null ? tables : tables.Where(table => table.Answers(qualifier)).ToList();
        if (qualifier != null && chosen.Count == 0)
            throw new ExecutionException($"{qualifier}.*: the query reads no table named '{qualifier}'.", null, star.Line, star.Column);
        return chosen;
    }

    /// <summary>
    /// The engine reads values by name in many places, so a repeated output name would show the first column's value in
    /// each of them, and DISTINCT would drop rows (#351).
    /// </summary>
    private static (List<SelectColumn>, List<string>) GiveUniqueNames(List<SelectColumn> columns, List<string> names, List<string> sourceColumns)
    {
        var unique = TableSchema.MakeUnique(names, sourceColumns);
        if (ReferenceEquals(unique, names)) return (columns, names);
        for (int i = 0; i < names.Count; i++)
            if (names[i] != unique[i]) columns[i] = columns[i] with { Alias = unique[i] };
        return (columns, unique.ToList());
    }

    /// <summary>A stored table keeps its column names, so the author has to choose them.</summary>
    internal static List<string> RequireUnique(List<string> names, string target, Statement? statement = null)
    {
        var repeated = names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (repeated == null) return names;
        throw new ExecutionException(
            $"INTO {target}: the query returns more than one column named '{repeated.Key}'. Give each column its own name with AS, or leave one out with * EXCLUDE ({repeated.Key}).",
            null, statement?.Line ?? 0, statement?.Column ?? 0);
    }

    /// <summary>
    /// Finds a repeated name before SELECT INTO empties its target. The columns behind * are known only when the query
    /// runs, so <see cref="ExpandColumns"/> checks again.
    /// </summary>
    internal static void RequireUniqueWrittenNames(Statement statement, string target)
    {
        if (statement is SetOperationStatement setOperation) RequireUniqueWrittenNames(setOperation.Left, target);
        else if (statement is SelectStatement select) RequireUnique(WrittenNames(select), target, statement);
    }

    private static List<string> WrittenNames(SelectStatement select) => select.Columns
        .Select(column => column.Alias ?? (column.Expression as IdentifierExpression)?.Name.Split('.').Last())
        .Where(name => name != null && name != "*").Select(name => name!).ToList();

    /// <summary>
    /// Gives the rows of a query the columns of the table or query that receives them, by position (#352). A different
    /// number of columns is an error. Names that also exist at the other side, but at another position, give a warning:
    /// before v0.24.0 such columns were matched by name.
    /// </summary>
    /// <param name="receiver">What receives the rows, for messages: <c>INSERT INTO #t</c>.</param>
    // COMPAT_BREAK: 0.24.0 — INSERT ... SELECT, UNION ALL and recursive CTEs used to match by name first.
    internal static async IAsyncEnumerable<DataTable> AlignByPosition(
        IExecutionContext context, IAsyncEnumerable<DataTable> batches, IReadOnlyList<string> targetColumns, string receiver, AstNode at,
        string? identityColumn = null)
    {
        IReadOnlyList<string>? checkedNames = null;
        await foreach (var batch in batches)
        {
            var names = batch.ColumnNames;
            if (names.Count == 0) { yield return batch; continue; }
            // The query may leave out the IDENTITY column, as in SQL Server.
            if (identityColumn != null && names.Count == targetColumns.Count - 1)
                targetColumns = targetColumns.Where(column => !column.Equals(identityColumn, StringComparison.OrdinalIgnoreCase)).ToList();
            RequireSameCount(names.Count, targetColumns.Count, receiver, at);
            if (checkedNames == null)
            {
                checkedNames = names;
                WarnAboutOrder(context, names, targetColumns, receiver, at);
            }
            yield return batch.WithColumnNames(targetColumns);
        }
    }

    internal static void RequireSameCount(int queryColumns, int targetColumns, string receiver, AstNode at)
    {
        if (queryColumns != targetColumns)
            throw new ExecutionException(
                $"{receiver}: the query returns {queryColumns} column(s), but {targetColumns} are needed. Columns are matched by position."
                + (receiver.StartsWith("INSERT", StringComparison.Ordinal) ? " To fill only some of them, list the target columns." : ""),
                null, at.Line, at.Column);
    }

    private static void WarnAboutOrder(
        IExecutionContext context, IReadOnlyList<string> names, IReadOnlyList<string> targetColumns, string receiver, AstNode at)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i].Equals(targetColumns[i], StringComparison.OrdinalIgnoreCase)
                || !targetColumns.Contains(names[i], StringComparer.OrdinalIgnoreCase)) continue;
            context.Log(
                $"{receiver} at line {at.Line}: columns are matched by position, so '{names[i]}' goes into '{targetColumns[i]}'. "
                + "If that is not intended, list the columns in the same order on both sides.",
                ConsoleColor.Yellow);
            return;
        }
    }

    /// <summary>
    /// SELECT INTO an existing table replaces its rows and matches by name. Stops if the table has no place for a column,
    /// which was dropped without notice before.
    /// </summary>
    internal static async IAsyncEnumerable<DataTable> RequirePlaceForEachColumn(
        IAsyncEnumerable<DataTable> batches, IReadOnlyList<string> targetColumns, string target, AstNode at)
    {
        await foreach (var batch in batches)
        {
            var names = batch.ColumnNames;
            for (int i = 0; i < names.Count; i++)
            {
                // BatchPipelineHelper.MapRow uses the position if neither side knows the other's name.
                var hasPlace = targetColumns.Contains(names[i], StringComparer.OrdinalIgnoreCase)
                    || i < targetColumns.Count && !names.Contains(targetColumns[i], StringComparer.OrdinalIgnoreCase);
                if (!hasPlace)
                    throw new ExecutionException(
                        $"INTO {target}: the table exists and has no column '{names[i]}'. Drop the table first, or leave out the column.",
                        null, at.Line, at.Column);
            }
            yield return batch;
        }
    }
}
