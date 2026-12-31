using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace ETL_SQL.Tests.Engine;

/// <summary>
/// A query for a database is complete, or it is not sent (#535). Twice a part of a query was left out without notice: a
/// clause (#359) and a part of a function call (#533). These tests change one part of a query at a time. If the translation
/// stays the same, the translator does not look at that part.
/// </summary>
public class TranslationCompletenessTests(ITestOutputHelper output)
{
    private static readonly string[] s_dialects = ["MSSQL", "POSTGRES", "ORACLE", "MYSQL", "SNOWFLAKE", "BIGQUERY", "ODBC"];

    /// <summary>Parts that do not change the meaning of a query, so the translator may leave them out.</summary>
    private static readonly HashSet<string> s_withoutMeaning =
    [
        .. typeof(AstNode).GetProperties().Select(property => property.Name),
        // How the engine joins, and how the script wrote the value. The value itself has the type.
        "JoinClause.Hint", "LiteralExpression.Type",
        // Set by the engine while it runs a query, never by the parser.
        "IdentifierExpression.IsSourceColumn", "InExpression.Subquery", "InsertStatement.IsDatasetStorageWrite",
        // The parser puts the alias into the table, and the definition of a window into the call.
        "MergeStatement.SourceAlias", "MergeStatement.TargetAlias", "FunctionCallExpression.WindowName", "WindowClause.BaseName",
        // A second copy of what the node has under another name.
        .. from type in new[] { typeof(SubstringExpression), typeof(TrimExpression), typeof(PositionExpression), typeof(OverlayExpression), typeof(ExtractExpression) }
           from name in new[] { "FunctionName", "Arguments" } select $"{type.Name}.{name}",
        "MergeUpdateClause.Assignments", "MergeInsertClause.Columns", "MergeInsertClause.Values",
        "SelectColumn.DerivedFromDescriptions", "SelectColumn.Metadata", "TableReference.Metadata", "IdentifierExpression.Metadata",
    ];

    /// <summary>One query for each part of the language. A new part needs one here.</summary>
    private static readonly string[] s_samples =
    [
        "SELECT DISTINCT t.a AS x, 'text', 1.5, 2e3, TRUE, NULL, t.* FROM db.s.t AS t WHERE NOT (a = 1 AND b <> 'x' OR c IS NOT NULL) GROUP BY a HAVING COUNT(*) > 1 ORDER BY a DESC NULLS LAST, b",
        "SELECT a, b FROM db.d.s.t AS x INNER JOIN db.u ON x.a = u.a LEFT JOIN db.v ON u.a = v.a RIGHT JOIN db.w ON v.a = w.a FULL OUTER JOIN db.y ON w.a = y.a CROSS JOIN db.z",
        "SELECT x.a FROM db.t x JOIN db.u y ON x.a = y.a",
        "SELECT * FROM db.t JOIN db.u USING (a)",
        "SELECT * FROM db.t NATURAL JOIN db.u",
        "SELECT * FROM db.t x FUZZY JOIN db.u y ON x.a = y.a KEEP BEST 1",
        "SELECT * FROM db.t x CROSS APPLY dbo.parts(x.a, 'k') p",
        "SELECT * FROM (SELECT a FROM db.t WHERE a > 1) AS s",
        "SELECT * FROM (VALUES (1, 'x'), (2, 'y')) AS v (n, s)",
        "SELECT TOP 5 a FROM db.t ORDER BY a",
        "SELECT TOP 5 PERCENT a FROM db.t",
        "SELECT TOP 5 WITH TIES a FROM db.t ORDER BY a",
        "SELECT a FROM db.t ORDER BY a LIMIT 5 OFFSET 2",
        "SELECT a, b INTO #x FROM db.t",
        "SELECT a FROM db.t ORDER BY ALL DESC",
        "SELECT a, COUNT(*) FROM db.t GROUP BY ALL",
        "SELECT a, b, COUNT(*) FROM db.t GROUP BY ROLLUP (a, b)",
        "SELECT a FROM db.t GROUP BY GROUPING SETS ((a), ())",
        "SELECT a FROM db.t QUALIFY ROW_NUMBER() OVER (PARTITION BY b ORDER BY a) = 1",
        "SELECT SUM(a) OVER (w ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING EXCLUDE CURRENT ROW), LAST_VALUE(a) IGNORE NULLS OVER w FROM db.t WINDOW w AS (ORDER BY b)",
        "SELECT a FROM db.t USING SAMPLE 10 PERCENT REPEATABLE (7)",
        "SELECT a FROM db.t FOR JSON PATH, ROOT('r'), INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER",
        "SELECT a FROM db.t FOR XML PATH, ELEMENTS, ROOT('r')",
        "SELECT a EXPECT NOT NULL ON FAILURE QUARANTINE FROM db.t ON FAILURE QUARANTINE TO #bad WITH (HANDLING = SCRIPT, RETENTION = '5 DAYS')",
        "WITH c (n, m) AS (SELECT a, b FROM db.t), d AS (SELECT n FROM c) SELECT n FROM d",
        "WITH RECURSIVE r AS (SELECT 1 AS a UNION ALL SELECT a + 1 FROM r WHERE a < 5) SELECT a FROM r",
        "WITH RECURSIVE r AS (SELECT 1 AS a UNION ALL SELECT a + 1 FROM r WHERE a < 5) SELECT a FROM r UNION SELECT 2",
        "WITH c AS (SELECT a FROM db.t) SELECT a FROM c UNION SELECT a FROM db.u",
        "SELECT a FROM db.t UNION ALL SELECT a FROM db.u",
        "SELECT a FROM db.t EXCEPT SELECT a FROM db.u",
        "SELECT a FROM db.t UNION BY NAME SELECT a FROM db.u",
        "SELECT a FROM db.t UNION SELECT a FROM db.u ORDER BY a LIMIT 5 OFFSET 1",
        "SELECT a FROM db.t UNION SELECT a FROM db.u ORDER BY ALL DESC FETCH FIRST 2 ROWS WITH TIES",
        "SELECT a + 1, a - b, a * 2, 7 / 2, a % 3, a || 'x' || b, a << 1, -a FROM db.t",
        "SELECT CASE WHEN a = 1 THEN 'x' WHEN a > 2 THEN 'y' ELSE 'z' END, CASE a WHEN 1 THEN 'x' END FROM db.t",
        "SELECT a FROM db.t WHERE a BETWEEN 1 AND 5 AND b NOT BETWEEN 'x' AND 'y' AND a IN (1, 2) AND a NOT IN (3, 4)",
        "SELECT a FROM db.t WHERE a IN (SELECT b FROM db.u) AND NOT EXISTS (SELECT 1 FROM db.v) AND EXISTS (SELECT 2 FROM db.w)",
        "SELECT a FROM db.t WHERE a = (SELECT MAX(b) FROM db.u) OR a > ALL (SELECT b FROM db.v) OR a = ANY (SELECT b FROM db.v)",
        "SELECT a FROM db.t WHERE a LIKE 'x%' AND b NOT LIKE '10!%' ESCAPE '!' AND a ILIKE 'y%' AND a ~ '^x' AND a IS DISTINCT FROM b AND b IS NOT DISTINCT FROM 1",
        "SELECT COUNT(DISTINCT a), AVG(DISTINCT a), COUNT(*) FILTER (WHERE a > 1) FROM db.t",
        "SELECT STRING_AGG(a, ',') WITHIN GROUP (ORDER BY b DESC) FROM db.t",
        "SELECT SUBSTRING(a FROM 2 FOR 3), SUBSTRING(a, 2), TRIM(LEADING 'x' FROM a), TRIM(a), POSITION('x' IN a), EXTRACT(MONTH FROM b) FROM db.t",
        "SELECT OVERLAY(a PLACING 'q' FROM 1 FOR 2), OVERLAY(a PLACING 'q' FROM 1) FROM db.t",
        "SELECT CAST(a AS DECIMAL(10, 2)), CAST(b AS DATE), DATEADD(DAY, 2, CAST(b AS DATE)), own_function(a, 1) FROM db.t",
        "SELECT a AT TIME ZONE 'UTC' FROM db.t",
        "SELECT a FROM db.t WHERE a = ?1 AND b = @v AND b = @j.k AND a IN (@l)",
        "SELECT * EXCLUDE (a) REPLACE (b + 1 AS b) RENAME (c AS d) FROM db.t",
        "SELECT t.* EXCLUDE (a) FROM db.t",
        "SELECT COLUMNS('^a') FROM db.t",
        "SELECT SUM(a) OVER w FROM db.t WINDOW w AS (ORDER BY b)",
        "SELECT SUM(a) OVER (w ORDER BY b) FROM db.t WINDOW w AS (PARTITION BY c)",
        "SELECT * FROM JSON_TABLE('[1]', '$[*]' COLUMNS (id FOR ORDINALITY, a INT PATH '$.a' DEFAULT 0 ON EMPTY DEFAULT 1 ON ERROR, b INT EXISTS PATH '$.b')) j",
        """
        MERGE INTO db.t AS x USING db.u AS y ON x.id = y.id
        WHEN MATCHED AND y.a > 1 THEN UPDATE SET a = y.a, b = 'k'
        WHEN MATCHED THEN DELETE
        WHEN NOT MATCHED THEN INSERT (id, a) VALUES (y.id, 5)
        WHEN NOT MATCHED BY SOURCE THEN DELETE
        """,
        "MERGE INTO db.t AS x USING db.u AS y ON x.id = y.id WHEN MATCHED THEN DELETE OUTPUT deleted.id INTO #gone",
        "WITH c AS (SELECT id FROM db.u) MERGE INTO db.t AS x USING c ON x.id = c.id WHEN MATCHED THEN DELETE",
        "INSERT INTO db.t (a, b) VALUES (1, 'x'), (2, NULL)",
        "INSERT OR REPLACE INTO db.t (a) SELECT a FROM db.u",
        "INSERT INTO db.t (a) OUTPUT inserted.a INTO #x VALUES (1)",
        "UPDATE db.t SET a = 1, b = c + 1 WHERE d = 2",
        "UPDATE db.t SET a = 1 OUTPUT deleted.a INTO #x WHERE d = 2",
        "UPDATE db.t SET a = u.a FROM db.t JOIN db.u ON t.b = u.b",
        "DELETE FROM db.t WHERE a = 1",
        "DELETE FROM db.t OUTPUT deleted.a INTO #x WHERE a = 1",
        "WITH c AS (SELECT a FROM db.u) DELETE FROM db.t WHERE a IN (SELECT a FROM c)",
        "WITH c AS (SELECT a FROM db.u) UPDATE db.t SET a = 1 WHERE a IN (SELECT a FROM c)",
        "WITH c AS (SELECT a FROM db.u) INSERT INTO db.t (a) SELECT a FROM c",
    ];

    [Fact]
    public void Every_part_of_the_language_is_translated_or_refused()
    {
        var checker = new Checker();
        var bad = s_samples.Select(sql => (sql, error: new Parser(new Lexer(sql).Tokenize(), sql).Parse().Diagnostics.FirstOrDefault()?.Message)).Where(one => one.error != null);
        Assert.True(!bad.Any(), string.Join("\n", bad));
        foreach (var sql in s_samples) checker.Check(sql);

        Assert.True(!checker.Untouched().Any(), "No sample uses:\n" + string.Join("\n", checker.Untouched()));
        Assert.True(checker.Lost.IsEmpty, "The translator does not look at:\n" + string.Join("\n", checker.Lost.OrderBy(lost => lost.Key).Select(lost => $"{lost.Key} for {lost.Value}")));
    }

    [Fact]
    public void No_part_of_an_slt_query_is_lost()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "slt_data"));
        var files = Directory.EnumerateFiles(root, "*.test", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        // Every query of our own files, and a part of the millions of imported ones.
        var own = files.Where(file => Path.GetDirectoryName(file) == root).SelectMany(QueriesOf);
        var imported = files.Where(file => Path.GetDirectoryName(file) != root).ToList();
        var queries = own.Concat(Spread(imported, 200).SelectMany(file => Spread(QueriesOf(file).Take(2000).ToList(), 10))).Distinct().ToList();

        var checker = new Checker();
        Parallel.ForEach(queries, new ParallelOptions { MaxDegreeOfParallelism = 4 }, sql => checker.Check(sql, isSample: false));

        output.WriteLine($"{queries.Count} queries");
        foreach (var (what, count) in checker.Counts.OrderBy(entry => entry.Key.Split(' ')[0]).ThenByDescending(entry => entry.Value)) output.WriteLine($"{count,7} {what}");
        Assert.True(checker.Lost.IsEmpty, "The translator does not look at:\n" + string.Join("\n", checker.Lost.OrderBy(lost => lost.Key).Select(lost => $"{lost.Key} for {lost.Value}")));
        // Without queries that are sent, the check would prove nothing.
        Assert.All(s_dialects, dialect => Assert.True(checker.Counts.GetValueOrDefault($"{dialect} sent") > 500, $"{dialect} is sent too few queries."));
    }

    private static IEnumerable<string> QueriesOf(string file)
    {
        List<string>? query = null;
        foreach (var line in File.ReadLines(file))
        {
            if (line.StartsWith("query ", StringComparison.Ordinal)) query = [];
            else if (query != null && (line.Length == 0 || line.StartsWith("----", StringComparison.Ordinal)))
            {
                yield return string.Join('\n', query);
                query = null;
            }
            else query?.Add(line);
        }
    }

    private static IEnumerable<T> Spread<T>(IReadOnlyList<T> all, int count) =>
        all.Count <= count ? all : Enumerable.Range(0, count).Select(i => all[(int)((long)i * all.Count / count)]);

    private sealed class Checker
    {
        /// <summary>Each part that made no difference, with the first query.</summary>
        public ConcurrentDictionary<string, string> Lost { get; } = new();
        public ConcurrentDictionary<string, int> Counts { get; } = new();
        private readonly ConcurrentDictionary<string, bool> _seen = new();
        private readonly ThreadLocal<QueryCompiler> _compiler = new(() =>
        {
            var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
            evaluator.DeclareVariable("@v", "w");
            evaluator.DeclareVariable("@j", new Dictionary<string, object?> { ["k"] = 3 });
            evaluator.DeclareVariable("@l", new List<object?> { 1, 2 });
            return new QueryCompiler(evaluator);
        });

        public void Check(string sql, bool isSample = true)
        {
            var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
            if (isSample && script.Diagnostics.Count > 0) throw new InvalidOperationException($"{script.Diagnostics[0].Message}: {sql}");
            foreach (var statement in script.Statements)
            {
                if (statement is not (SelectStatement or SetOperationStatement or MergeStatement or InsertStatement or UpdateStatement or DeleteStatement))
                {
                    if (isSample) throw new InvalidOperationException($"{statement.GetType().Name}: {sql}");
                    continue;
                }
                var parts = PartsOf(statement).ToList();
                foreach (var part in parts) _seen[part.DeclaredName] = true;
                foreach (var dialect in s_dialects)
                {
                    var (sent, refused) = Translate(statement, dialect, isSample);
                    Counts.AddOrUpdate($"{dialect} {(sent != null ? "sent" : refused)}", 1, (_, count) => count + 1);
                    if (sent == null) continue;
                    foreach (var part in parts)
                        if (part.Change() is { } undo)
                        {
                            var (changed, _) = Translate(statement, dialect, isSample);
                            undo();
                            if (changed == sent) Lost.TryAdd(part.Name, $"{dialect}: {sql.ReplaceLineEndings(" ")}\n    {sent}");
                        }
                }
            }
        }

        private (string? Sent, string? Refused) Translate(Statement statement, string dialect, bool isSample)
        {
            try
            {
                var compiled = _compiler.Value!.CompileQuery(statement, TestDialects.Of(dialect), isSample ? "db" : null,
                    (_, _) => ETL_SQL.Core.Dialects.SqlKind.Column);
                return ($"{compiled.Sql} {string.Join(" ", compiled.Parameters.Select(p => $"{p.Key}={p.Value}"))}", null);
            }
            catch (NotSentException refused) { return (null, refused.Part); }
            // A changed query can have a name or a type that nobody knows, or miss a part that every query has.
            catch (Exception ex) when (ex is ExecutionException or NullReferenceException or ArgumentException or InvalidOperationException) { return (null, ex.GetType().Name); }
        }

        /// <summary>The parts of the language that no sample uses.</summary>
        public IEnumerable<string> Untouched()
        {
            var types = new HashSet<Type>();
            var nodes = typeof(AstNode).Assembly.GetTypes().Where(type => !type.IsAbstract && type.IsAssignableTo(typeof(AstNode))).ToList();
            var left = new Queue<Type>([typeof(SelectStatement), typeof(SetOperationStatement), typeof(MergeStatement), typeof(InsertStatement), typeof(UpdateStatement), typeof(DeleteStatement)]);
            while (left.TryDequeue(out var type))
            {
                if (!types.Add(type)) continue;
                foreach (var held in Properties(type).SelectMany(property => Held(property.PropertyType)))
                    foreach (var node in held.IsAssignableTo(typeof(AstNode)) ? nodes.Where(node => node.IsAssignableTo(held) && !(held == typeof(Statement) || held == typeof(AstNode)))
                                 : held.IsClass && held.Assembly == typeof(AstNode).Assembly ? [held] : [])
                        left.Enqueue(node);
            }
            return types.SelectMany(type => Properties(type).Select(property => DeclaredName(type, property)).DefaultIfEmpty(type.Name)).Distinct()
                .Where(name => !_seen.ContainsKey(name) && !s_withoutMeaning.Contains(name)).Order();
        }

        private static IEnumerable<Type> Held(Type type) =>
            type.IsArray ? Held(type.GetElementType()!) : type.IsGenericType ? type.GetGenericArguments().SelectMany(Held) : [type];

        private static IEnumerable<PropertyInfo> Properties(Type type) =>
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => Field(property) != null && char.IsUpper(property.Name[0]) && !s_withoutMeaning.Contains(property.Name));

        private static FieldInfo? Field(PropertyInfo property) =>
            property.DeclaringType!.GetField($"<{property.Name}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);

        private static string NameOf(Type type, PropertyInfo property) => $"{type.Name}.{property.Name}";

        /// <summary>One sample for the arguments of any function is enough, but each statement has its own CTEs.</summary>
        private static string DeclaredName(Type type, PropertyInfo property) =>
            NameOf(property.DeclaringType == typeof(Statement) ? type : property.DeclaringType!, property);

        /// <summary>A part that a query has, and a way to change it. The change gives a way back, or null if there is no other value.</summary>
        private sealed record Part(string Name, string DeclaredName, Func<Action?> Change);

        private static IEnumerable<Part> PartsOf(object node)
        {
            var type = node.GetType();
            if (!Properties(type).Any()) yield return new Part(type.Name, type.Name, () => null);
            foreach (var property in Properties(type))
            {
                var name = NameOf(type, property);
                var value = property.GetValue(node);
                if (value is null || value is false && property.PropertyType == typeof(bool) || value is ICollection { Count: 0 } || s_withoutMeaning.Contains(name)) continue;
                var field = Field(property)!;
                // The call of a table function has the name too, and a subquery has no name.
                if (node is TableReference table && (table.FunctionCall != null || table.Subquery != null || table.ValuesRows != null)
                    && property.Name == nameof(TableReference.TableName)) continue;
                // The parser's word for a SELECT without FROM.
                if (value is TableReference { TableName: "DUAL" }) continue;
                yield return new Part(name, DeclaredName(type, property), () =>
                {
                    var other = Other(value);
                    field.SetValue(node, other);
                    return () => field.SetValue(node, value);
                });
                foreach (var held in value is IEnumerable and not string ? ((IEnumerable)value).Cast<object?>().SelectMany(item => item is IEnumerable inner and not string ? inner.Cast<object?>() : [item]) : [value])
                    if (held != null && held.GetType() is { IsClass: true } inside && inside != typeof(string) && inside.Assembly == typeof(AstNode).Assembly)
                        foreach (var part in PartsOf(held)) yield return part;
            }
        }

        private static object? Other(object value) => value switch
        {
            bool truth => !truth,
            string text => text + "x",
            int number => number + 1,
            decimal number => number + 1,
            double number => number + 1,
            Enum option => Enum.GetValues(option.GetType()).Cast<object>().First(other => !other.Equals(option)),
            IList { Count: > 0 } list => Shorter(list),
            _ => null
        };

        private static object Shorter(IList list)
        {
            var element = list.GetType().IsArray ? list.GetType().GetElementType()! : list.GetType().GetGenericArguments().FirstOrDefault() ?? typeof(object);
            var copy = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
            foreach (var item in list.Cast<object?>().Take(list.Count - 1)) copy.Add(item);
            if (!list.GetType().IsArray) return copy;
            var array = Array.CreateInstance(element, copy.Count);
            copy.CopyTo(array, 0);
            return array;
        }
    }
}
