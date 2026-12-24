using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Helper service for preparing query metadata, such as expanding SELECT * into explicit columns.
/// </summary>
public class QueryMetadataHelper
{
    public async Task<(List<SelectColumn> Columns, List<string> Names)> ExpandColumns(SelectStatement stmt, List<string> sourceColumns)
    {
        var final = new List<SelectColumn>();
        foreach (var col in stmt.Columns)
        {
            if (col.Expression is StarExpression star)
            {
                var excl = new HashSet<string>(star.Exclude, StringComparer.OrdinalIgnoreCase);
                var replaceMap = star.Replace.ToDictionary(r => r.Column, r => r.Value, StringComparer.OrdinalIgnoreCase);
                var renameMap = star.Rename.ToDictionary(r => r.Column, r => r.NewName, StringComparer.OrdinalIgnoreCase);
                System.Text.RegularExpressions.Regex? patternRegex = star.Pattern != null
                    ? new System.Text.RegularExpressions.Regex(star.Pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    : null;
                foreach (var sc in sourceColumns)
                {
                    var baseName = sc.Contains('.') ? sc.Split('.').Last() : sc;
                    if (excl.Contains(sc) || excl.Contains(baseName)) continue;
                    if (patternRegex != null && !patternRegex.IsMatch(baseName)) continue;
                    Expression colExpr = replaceMap.TryGetValue(baseName, out var rv) ? rv
                                       : replaceMap.TryGetValue(sc, out var rv2) ? rv2
                                       : new IdentifierExpression(sc);
                    string alias = renameMap.TryGetValue(baseName, out var nn) ? nn
                                 : renameMap.TryGetValue(sc, out var nn2) ? nn2
                                 : sc;
                    final.Add(new SelectColumn(colExpr, alias));
                }
            }
            else if (col.Expression is IdentifierExpression id && (id.Name == "*" || id.Name.EndsWith(".*")))
            {
                foreach (var sc in sourceColumns) final.Add(new SelectColumn(new IdentifierExpression(sc), sc));
            }
            else final.Add(col);
        }


        var names = new List<string>();
        for (int i = 0; i < final.Count; i++)
        {
            var col = final[i];
            names.Add(col.Alias ?? (col.Expression is IdentifierExpression id ? id.Name.Split('.').Last() : $"column{i + 1}"));
        }
        return stmt.IntoTable != null
            ? (final, RequireUnique(names, stmt.IntoTable.TableName, stmt))
            : GiveUniqueNames(final, names, sourceColumns);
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
            $"INTO {target}: the query returns more than one column named '{repeated.Key}'. Give each column its own name with AS.",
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

    private static bool WritesRepeatedNames(Statement? query) => query switch
    {
        SetOperationStatement setOperation => WritesRepeatedNames(setOperation.Left),
        SelectStatement select => WrittenNames(select) is var names
            && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count,
        _ => false
    };

    /// <summary>
    /// Gives the rows of <paramref name="query"/> the columns of the table that receives them. That normally matches by
    /// name first, which would load the first of two columns with the same name and lose the other (#351). A query with
    /// repeated names is therefore matched by position.
    /// </summary>
    internal static async IAsyncEnumerable<DataTable> AlignAsync(
        IExecutionContext context, IAsyncEnumerable<DataTable> batches, Statement? query, List<string> targetColumns)
    {
        var writesRepeatedNames = WritesRepeatedNames(query);
        await foreach (var batch in batches)
        {
            if (batch.ColumnNames.Count > 0 && (writesRepeatedNames || batch.HadRepeatedNames))
            {
                if (batch.ColumnNames.Count != targetColumns.Count)
                    throw new ExecutionException(
                        $"The query returns {batch.ColumnNames.Count} columns for {targetColumns.Count} target columns, and more than one has the same name. Give each column its own name with AS.",
                        null, query?.Line ?? 0, query?.Column ?? 0);
                yield return batch.WithColumnNames(targetColumns);
                continue;
            }
            await foreach (var aligned in context.AlignColumns(One(batch), targetColumns)) yield return aligned;
        }
    }

    private static async IAsyncEnumerable<DataTable> One(DataTable batch)
    {
        yield return batch;
        await Task.CompletedTask;
    }
}
