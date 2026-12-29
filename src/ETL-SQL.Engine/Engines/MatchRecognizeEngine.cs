using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Functions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Engines
{
    public sealed class MatchRecognizeEngine
    {
        private readonly IExecutionContext _context;

        public MatchRecognizeEngine(IExecutionContext context)
        {
            _context = context;
        }

        public async Task<List<Row>> Apply(List<Row> rows, MatchRecognizeClause clause)
        {
            if (string.IsNullOrWhiteSpace(clause.Pattern)) return new List<Row>();

            var pattern = ParsePattern(clause.Pattern);

            // A DEFINE for a variable PATTERN never uses was ignored, so a misspelt variable left
            // its real one undefined (matching every row) with no error. Checked before the
            // empty-input return so the error does not depend on the data.
            var patternVariables = new HashSet<string>(pattern.Select(p => p.Variable), StringComparer.OrdinalIgnoreCase);
            var unused = clause.Definitions.Keys.FirstOrDefault(name => !patternVariables.Contains(name));
            if (unused != null)
                throw new ETL_SQL.Core.Common.Exceptions.ExecutionException(
                    $"MATCH_RECOGNIZE DEFINE names '{unused}', which PATTERN does not use. Pattern variables: {string.Join(", ", patternVariables)}.");

            if (rows.Count == 0) return new List<Row>();
            var partitions = await PartitionRows(rows, clause.PartitionBy);
            var output = new List<Row>();
            int matchNumber = 1;
            var variables = patternVariables.ToList();
            // With SKIP TO NEXT ROW the matches overlap, so the result can be much larger than the input.
            using var memory = _context.MemoryArbiter.AcquireLease();
            var budget = _context.OperatorMemoryGrantMB > 0 ? _context.OperatorMemoryGrantMB * 1024L * 1024L : long.MaxValue;
            long outputBytes = 0;

            void Add(Row row)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                output.Add(row);
                outputBytes += row.EstimateHeapBytes();
                if (outputBytes > budget || memory.RegisterAndCheckSpill(outputBytes))
                    throw new ExecutionException("MATCH_RECOGNIZE exceeded its memory grant. Increase Engine:OperatorMemoryGrantMB, "
                        + "read fewer rows, or use ONE ROW PER MATCH or AFTER MATCH SKIP PAST LAST ROW.");
            }

            foreach (var partition in partitions)
            {
                var ordered = await OrderRows(partition, clause.OrderBy);
                var matcher = new Matcher(this, ordered, pattern, clause.Definitions);
                for (int i = 0; i < ordered.Count;)
                {
                    _context.CancellationToken.ThrowIfCancellationRequested();
                    var match = await matcher.TryMatch(i);
                    if (match == null)
                    {
                        i++;
                        continue;
                    }

                    var totals = await MatchTotals(clause, ordered, match, patternVariables);
                    if (clause.AllRowsPerMatch)
                    {
                        for (var rowIndex = match.Start; rowIndex < match.EndExclusive; rowIndex++)
                        {
                            Add(await BuildOutputRow(clause, ordered, match, matchNumber, rowIndex, totals, variables));
                        }
                    }
                    else
                    {
                        Add(await BuildOutputRow(clause, ordered, match, matchNumber, null, totals, variables));
                    }

                    matchNumber++;
                    i = clause.SkipToNextRow ? i + 1 : match.EndExclusive;
                }
            }

            return output;
        }

        private async Task<List<List<Row>>> PartitionRows(List<Row> rows, List<Expression> partitionBy)
        {
            if (partitionBy.Count == 0) return new List<List<Row>> { rows };

            var groups = new Dictionary<CompoundKey, List<Row>>();
            foreach (var row in rows)
            {
                var keyParts = new object?[partitionBy.Count];
                for (var i = 0; i < keyParts.Length; i++)
                    keyParts[i] = await _context.EvaluateValue(partitionBy[i], row);
                var key = new CompoundKey(0, keyParts);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<Row>();
                    groups[key] = list;
                }
                list.Add(row);
            }
            return groups.Values.ToList();
        }

        private async Task<List<Row>> OrderRows(List<Row> rows, List<OrderByClause> orderBy)
        {
            if (orderBy.Count == 0) return rows;

            var keyed = new List<(Row Row, List<object?> Keys)>();
            foreach (var row in rows)
            {
                var keys = new List<object?>();
                foreach (var order in orderBy)
                {
                    keys.Add(await _context.EvaluateValue(order.Expression, row));
                }
                keyed.Add((row, keys));
            }

            keyed.Sort((a, b) =>
            {
                for (int i = 0; i < orderBy.Count; i++)
                {
                    int cmp = orderBy[i].OutputOrder(_context.CompareConstants(a.Keys[i], b.Keys[i]), a.Keys[i], b.Keys[i]);
                    if (cmp != 0) return cmp;
                }
                return 0;
            });
            return keyed.Select(k => k.Row).ToList();
        }

        /// <summary>
        /// Finds matches in one partition as a greedy regular expression does: each variable takes as many rows as it can
        /// and gives some back when the rest does not fit (#414).
        /// </summary>
        private sealed class Matcher(MatchRecognizeEngine engine, List<Row> rows, List<PatternPart> pattern, Dictionary<string, Expression> definitions)
        {
            // Whether a row fits a variable, and whether the rest of the pattern fits from a row, do not depend on the start.
            private readonly Dictionary<(string Variable, int Row), bool> _fits = [];
            private readonly HashSet<(int Part, int Row)> _failed = [];

            public async Task<PatternMatch?> TryMatch(int start)
            {
                var counts = new int[pattern.Count];
                if (!await Match(0, start, counts)) return null;

                var variables = new List<string>();
                for (var part = 0; part < pattern.Count; part++)
                    variables.AddRange(Enumerable.Repeat(pattern[part].Variable, counts[part]));
                return variables.Count > 0 ? new PatternMatch(start, variables) : null;
            }

            private async Task<bool> Match(int part, int index, int[] counts)
            {
                ETL_SQL.Core.Common.StackGuard.Check();
                if (part == pattern.Count) return true;
                if (_failed.Contains((part, index))) return false;

                var (variable, min, max) = pattern[part];
                var count = 0;
                while (count < max && index + count < rows.Count && await Fits(variable, index + count)) count++;
                for (; count >= min; count--)
                {
                    if (!await Match(part + 1, index + count, counts)) continue;
                    counts[part] = count;
                    return true;
                }
                _failed.Add((part, index));
                return false;
            }

            private async Task<bool> Fits(string variable, int index)
            {
                if (_fits.TryGetValue((variable, index), out var fits)) return fits;
                engine._context.CancellationToken.ThrowIfCancellationRequested();
                return _fits[(variable, index)] = await engine.IsDefined(rows, index, variable, definitions);
            }
        }

        private async Task<bool> IsDefined(List<Row> rows, int index, string variable, Dictionary<string, Expression> definitions)
        {
            if (!definitions.TryGetValue(variable, out var definition)) return true;
            var mrRow = new MatchRecognizeRow(rows, index, variable);
            var value = await _context.EvaluateValue(definition, mrRow);
            return value switch
            {
                null => false,
                bool b => b,
                decimal d => d != 0m,
                int i => i != 0,
                string s => bool.TryParse(s, out var b) ? b : !string.IsNullOrEmpty(s),
                _ => Convert.ToBoolean(value)
            };
        }

        /// <summary>
        /// The column names <see cref="BuildOutputRow"/> gives a match over a source with the given
        /// columns. They follow from the clause, not the rows, so an outer join can name an empty side.
        /// </summary>
        public static List<string> DeclaredColumns(IReadOnlyList<string> sourceColumns, MatchRecognizeClause clause)
        {
            var names = new List<string>();
            if (clause.AllRowsPerMatch)
            {
                names.Add("MATCH_NUMBER");
                names.AddRange(sourceColumns);
                names.Add("CLASSIFIER");
            }
            names.AddRange(clause.PartitionBy.Select(expr => expr.ToSql()));
            names.AddRange(clause.Measures.Select(measure => measure.Alias ?? measure.Expression.ToSql()));
            return names;
        }

        private async Task<Row> BuildOutputRow(MatchRecognizeClause clause, List<Row> rows, PatternMatch match, int matchNumber, int? currentRowIndex,
            Dictionary<string, object?> totals, List<string> variables)
        {
            var output = new Row();

            if (currentRowIndex != null)
            {
                output["MATCH_NUMBER"] = (decimal)matchNumber;

                // ALL ROWS PER MATCH: copy source row columns and emit CLASSIFIER
                if (rows.Count > currentRowIndex.Value)
                {
                    foreach (var (col, val) in rows[currentRowIndex.Value].Columns)
                        output[col] = val;
                }

                output["CLASSIFIER"] = match.VariableAt(currentRowIndex.Value);
            }

            if (rows.Count > 0)
            {
                foreach (var expr in clause.PartitionBy)
                {
                    string name = expr.ToSql();
                    output[name] = await _context.EvaluateValue(expr, rows[0]);
                }
            }

            var context = MeasureContext(rows, match, currentRowIndex ?? match.EndExclusive - 1, variables, totals);
            foreach (var measure in clause.Measures)
                output[measure.Alias ?? measure.Expression.ToSql()] = await _context.EvaluateValue(measure.Expression, context);
            return output;
        }

        /// <summary>
        /// The row that a measure reads: the current row, or the last one of the match. <c>A.price</c> is the value of the
        /// last row of <c>A</c> up to there, and NULL when <c>A</c> has no row.
        /// </summary>
        private static MatchRecognizeRow MeasureContext(List<Row> rows, PatternMatch match, int index, List<string> variables, Dictionary<string, object?> totals)
        {
            var context = new MatchRecognizeRow(rows, index, match.VariableAt(index));
            foreach (var variable in variables)
            {
                var last = index;
                while (last >= match.Start && !match.VariableAt(last).Equals(variable, StringComparison.OrdinalIgnoreCase)) last--;
                foreach (var (column, value) in rows[Math.Max(last, match.Start)].Columns)
                    context[$"{variable}.{column.Split('.').Last()}"] = last >= match.Start ? value : null;
            }
            foreach (var (key, value) in totals) context[key] = value;
            return context;
        }

        /// <summary>
        /// The aggregates, FIRST and LAST in the measures. They read every row of the match, or the rows of the variable that
        /// they name. The keys are those with which the evaluator finds a finished aggregate.
        /// </summary>
        private async Task<Dictionary<string, object?>> MatchTotals(MatchRecognizeClause clause, List<Row> rows, PatternMatch match, HashSet<string> variables)
        {
            var totals = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var call in clause.Measures.SelectMany(measure => new FunctionCalls(new SelectColumn(measure.Expression, null)).Calls))
            {
                var key = $"AGG_{call.ToSql().ToUpperInvariant()}";
                var isFirst = call.FunctionName.Equals("FIRST", StringComparison.OrdinalIgnoreCase);
                var isEdge = isFirst || call.FunctionName.Equals("LAST", StringComparison.OrdinalIgnoreCase);
                if (call.Window != null || totals.ContainsKey(key) || !isEdge && !AggregateEngine.IsAggregateFunction(call)) continue;
                AggregateEngine.RefuseUselessFilter(call);
                if (isEdge && call.Arguments.Count != 1)
                    throw new ExecutionException($"MATCH_RECOGNIZE: {call.FunctionName.ToUpperInvariant()} takes one column or expression.");

                var named = new FunctionCalls(new SelectColumn(call, null)).Identifiers
                    .Select(id => id.Name.Split('.')[0]).Where(variables.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (named.Count > 1)
                    throw new ExecutionException($"MATCH_RECOGNIZE: {call.ToSql()} names more than one pattern variable: {string.Join(", ", named)}.");

                var scope = Enumerable.Range(match.Start, match.EndExclusive - match.Start)
                    .Where(i => named.Count == 0 || match.VariableAt(i).Equals(named[0], StringComparison.OrdinalIgnoreCase))
                    .Select(i => new MatchRecognizeRow(rows, i, match.VariableAt(i))).ToList();
                if (isEdge)
                {
                    totals[key] = scope.Count == 0 ? null : await _context.EvaluateValue(call.Arguments[0], isFirst ? scope[0] : scope[^1]);
                    continue;
                }

                // COUNT(A.*) counts the rows of A.
                var aggregate = call.Arguments is [IdentifierExpression { Name: var name }] && name.EndsWith(".*", StringComparison.Ordinal)
                    ? new FunctionCallExpression(call.FunctionName, [new IdentifierExpression("*")]) { Filter = call.Filter } : call;
                var result = await new AggregateEngine(_context, _context.Logger).ApplyAggregation(
                    scope.Cast<Row>().ToAsyncEnumerable(), null, [new SelectColumn(aggregate, "value")], ["value"]);
                totals[key] = result[0]["value"];
            }
            return totals;
        }

        private static readonly Regex s_patternPart = new(
            @"\G\s*(?<name>[\p{L}_][\w$]*)\s*(?:(?<mark>[+*?])|\{\s*(?<min>\d*)\s*(?<comma>,?)\s*(?<max>\d*)\s*\})?\s*", RegexOptions.CultureInvariant);

        private static List<PatternPart> ParsePattern(string pattern)
        {
            var result = new List<PatternPart>();
            for (var index = 0; index < pattern.Length;)
            {
                // COMPAT_BREAK: 0.24 — other symbols used to be read as variables that every row fits (#414).
                var part = s_patternPart.Match(pattern, index);
                if (!part.Success) throw Unsupported(pattern);
                index = part.Index + part.Length;

                var min = 1;
                var max = 1;
                if (part.Groups["mark"].Success)
                {
                    min = part.Groups["mark"].Value == "+" ? 1 : 0;
                    max = part.Groups["mark"].Value == "?" ? 1 : int.MaxValue;
                }
                else if (part.Groups["comma"].Success)
                {
                    var (low, high, hasComma) = (part.Groups["min"].Value, part.Groups["max"].Value, part.Groups["comma"].Value != "");
                    if (low == "" && high == "" || !hasComma && high != "") throw Unsupported(pattern);
                    if (!int.TryParse(low == "" ? "0" : low, out min)) throw Unsupported(pattern);
                    max = min;
                    if (hasComma && !int.TryParse(high == "" ? int.MaxValue.ToString(CultureInfo.InvariantCulture) : high, out max)) throw Unsupported(pattern);
                    if (max < min || max == 0) throw Unsupported(pattern);
                }
                result.Add(new PatternPart(part.Groups["name"].Value, min, max));
            }
            return result;
        }

        private static ExecutionException Unsupported(string pattern) => new(
            $"MATCH_RECOGNIZE cannot read PATTERN ({pattern}). Use variables with +, *, ?, {{n}}, {{n,}}, {{n,m}} or {{,m}}. Groups and | are not supported.");

        private sealed record PatternMatch(int Start, List<string> Variables)
        {
            public int EndExclusive => Start + Variables.Count;
            public string VariableAt(int row) => Variables[row - Start];
        }

        private sealed record PatternPart(string Variable, int Min, int Max);
    }
}

namespace ETL_SQL.Engine
{
    public class MatchRecognizeRow : Row
    {
        public List<Row> Rows { get; }
        public int Index { get; }
        public string Variable { get; }

        public MatchRecognizeRow(List<Row> rows, int index, string variable)
        {
            Rows = rows;
            Index = index;
            Variable = variable;

            var source = rows[index];
            foreach (var (column, value) in source.Columns)
            {
                this[$"{variable}.{column.Split('.').Last()}"] = value;
                this[column] = value;
            }
        }
    }
}
