using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Dialects;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;
using ETL_SQL.Engine.Functions;

namespace ETL_SQL.Engine.Services;

// COMPAT_BREAK: 0.25 — a part without a form in the database was sent in ETL-SQL syntax (#535).
/// <summary>A part of a query that the database can't be sent, because it has no form there with the same meaning.</summary>
public sealed class NotSentException(string part, string reason) : NotSupportedException(reason)
{
    /// <summary>The part, such as <c>QUALIFY</c>.</summary>
    public string Part { get; } = part;

    /// <summary>Tables, by their names in the database. With the types of their columns, the part may have a form there.</summary>
    public IReadOnlyCollection<string> UnreadTables { get; init; } = [];
}

/// <summary>
/// Translates a query for a database (#535). <b>The translated query means the same as the one in the script, or there is
/// none.</b> This class knows every part of the language, and <see cref="SqlDialect"/> says how a database writes it. A
/// part that either of them does not know is refused by name with <see cref="NotSentException"/>. Never copy a part in
/// ETL-SQL's own syntax: a database may read it in another way.
/// </summary>
public class QueryCompiler(Evaluator evaluator)
{
    /// <summary>Translates a value, such as in DEFAULT, or a condition, such as in CHECK.</summary>
    public CompiledSql CompileExpression(Expression e, SqlDialect dialect, bool isCondition = false)
    {
        var translation = new Translation(evaluator, dialect, null);
        return translation.Finish(isCondition ? translation.Condition(e) : translation.Value(e));
    }

    /// <summary>Translates a query, or a statement that changes data or a table.</summary>
    /// <param name="s">The statement.</param>
    /// <param name="d">The database.</param>
    /// <param name="connection">The connection that has to hold every table of the query. Null if the statement names tables
    /// without a connection, as in EXEC ... AT.</param>
    /// <param name="columns">The types of the columns, for a calculation.</param>
    public CompiledSql CompileQuery(Statement s, SqlDialect dialect, string? connection = null, ColumnKinds? columns = null)
    {
        var translation = new Translation(evaluator, dialect, connection, columns);
        return translation.Finish(translation.Query(s, isResult: true));
    }

    /// <summary>What a declared type means for a calculation: Column for a number, and Unknown for a type that has no form there.</summary>
    internal static SqlKind KindOfColumn(DeclaredType? type) => type?.Type.ValueType is not { } value ? SqlKind.Unknown
        : value == typeof(DateOnly) ? SqlKind.Date
        : value == typeof(DateTime) ? SqlKind.DateTime
        : value == typeof(string) ? SqlKind.Text
        : value == typeof(decimal) || value == typeof(double) || value == typeof(float)
            || value == typeof(long) || value == typeof(int) || value == typeof(short) || value == typeof(byte) ? SqlKind.Column
        : SqlKind.Unknown;

    private sealed class Translation(Evaluator evaluator, SqlDialect dialect, string? connection, ColumnKinds? columns = null)
    {
        private readonly Dictionary<string, object?> _parameters = [];
        private readonly Dictionary<(Type, object), string> _names = [];
        private readonly Dictionary<string, CteDefinition> _ctes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _connections = new(StringComparer.OrdinalIgnoreCase);
        private bool _isOnlyCompared;

        public CompiledSql Finish(string sql) => new(sql, _parameters);

        private NotSentException NotSent(string part) =>
            new(part, $"{part} cannot be sent to {dialect.Name}: it has no form there with the same meaning.");

        // ---- Values and conditions -----------------------------------------------------------------------------------

        /// <summary>An expression where the database expects a condition: WHERE, ON, HAVING, WHEN, CHECK, and beside AND.</summary>
        public string Condition(Expression e)
        {
            var before = _isOnlyCompared;
            _isOnlyCompared = true;
            try
            {
                return e switch
                {
                    LiteralExpression { Value: bool truth } => truth ? "(1 = 1)" : "(1 = 0)",
                    _ when IsPredicate(e) => Predicate(e),
                    // A function of the database can be a condition itself, such as CONTAINS.
                    FunctionCallExpression call when !IsKnown(call) => Function(call),
                    _ when KindOf(e) is SqlKind.Whole or SqlKind.Fraction => $"({Value(e)} <> 0)",
                    _ => dialect.WriteValueAsCondition(Value(e)) ?? throw NotSent("A value as a condition")
                };
            }
            finally { _isOnlyCompared = before; }
        }

        /// <param name="e">The expression.</param>
        /// <param name="isResult">It is a column of the result, where the type of the value is seen.</param>
        public string Value(Expression e, bool isResult = false)
        {
            if (IsPredicate(e))
                return dialect.WriteConditionAsValue(Predicate(e), isResult) ?? throw NotSent("A condition as a value");

            switch (e)
            {
                case LiteralExpression literal: return Literal(literal.Value, isResult);
                case MemberAccessExpression or VariableExpression or IdentifierExpression { Name: ['@', ..] }: return Variable(e);
                case IdentifierExpression column: return Column(column.Name);
                case BinaryExpression binary: return Calculation(binary);
                case FunctionCallExpression call: return Function(call);
                case CaseExpression choice: return Case(choice);
                case SubqueryExpression { Quantifier: SubqueryQuantifier.None } query: return $"({Query(query.Query)})";
                default: throw NotSent(NameOf(e));
            }
        }

        private static bool IsPredicate(Expression e) => e switch
        {
            BinaryExpression binary => binary.Operator is TokenType.AND or TokenType.OR or TokenType.LIKE or TokenType.REGEX_MATCH or TokenType.REGEX_IMATCH
                || Comparison(binary.Operator) != null,
            LikeExpression or InExpression or BetweenExpression or IsNullExpression or IsDistinctFromExpression or ExistsExpression => true,
            UnaryExpression { Operator: TokenType.NOT } => true,
            _ => false
        };

        private static string? Comparison(TokenType op) => op switch
        {
            TokenType.EQUALS => "=",
            TokenType.NOT_EQUALS => "<>",
            TokenType.LESS_THAN => "<",
            TokenType.GREATER_THAN => ">",
            TokenType.LESS_EQUALS => "<=",
            TokenType.GREATER_EQUALS => ">=",
            _ => null
        };

        private string Predicate(Expression e)
        {
            switch (e)
            {
                case BinaryExpression { Operator: TokenType.AND or TokenType.OR } binary:
                    return $"({Condition(binary.Left)} {binary.Operator} {Condition(binary.Right)})";
                case BinaryExpression { Operator: TokenType.LIKE } binary:
                    return Form("LIKE", "LIKE", binary.Left, binary.Right);
                case BinaryExpression binary when Comparison(binary.Operator) is { } op:
                    RefuseDateText(binary.Left, binary.Right);
                    var right = binary.Right is SubqueryExpression { Quantifier: not SubqueryQuantifier.None } set
                        ? Form(set.Quantifier == SubqueryQuantifier.All ? "ALL" : "ANY", "ANY or ALL", [set], [$"({Query(set.Query)})"])
                        : Value(binary.Right);
                    return $"({Value(binary.Left)} {op} {right})";
                case UnaryExpression { Operator: TokenType.NOT } not:
                    return $"(NOT {Condition(not.Expression)})";
                case IsNullExpression test:
                    return $"({Value(test.Expression)} IS {(test.Not ? "NOT " : "")}NULL)";
                case BetweenExpression range:
                    RefuseDateText(range.Left, range.Start, range.End);
                    return $"({Value(range.Left)} {(range.IsNot ? "NOT " : "")}BETWEEN {Value(range.Start)} AND {Value(range.End)})";
                case LikeExpression like:
                    var name = like.IsCaseInsensitive ? "ILIKE" : "LIKE";
                    var match = like.EscapeChar is { } escape
                        ? Form(name + ":ESCAPE", name + " with ESCAPE", like.Left, like.Pattern, escape)
                        : Form(name, name, like.Left, like.Pattern);
                    return like.IsNot ? $"(NOT ({match}))" : $"({match})";
                case IsDistinctFromExpression same:
                    var text = Form("SAME", "IS DISTINCT FROM", same.Left, same.Right);
                    return same.Not ? $"({text})" : $"(NOT ({text}))";
                case ExistsExpression exists:
                    return $"({(exists.IsNot ? "NOT " : "")}EXISTS ({Query(exists.Subquery)}))";
                case InExpression list:
                    return $"({Value(list.Left)} {(list.IsNot ? "NOT " : "")}IN ({Members(list)}))";
                default:
                    throw NotSent(NameOf(e));
            }
        }

        private string Members(InExpression list)
        {
            if (list.Subquery != null) return Query(list.Subquery);
            if (list.Right is SubqueryExpression { Quantifier: SubqueryQuantifier.None } query) return Query(query.Query);
            var members = new List<string>();
            foreach (var item in list.Right is ListExpression { Items: var items } ? items : [list.Right])
            {
                RefuseDateText(list.Left, item);
                // A list in a variable has one parameter for each value.
                if (ValueOf(item) is IEnumerable values and not (string or byte[] or Row))
                    members.AddRange(values.Cast<object?>().Select(value => value == null ? "NULL" : Bind(value)));
                else members.Add(Value(item));
            }
            return members.Count > 0 ? string.Join(", ", members) : throw NotSent("IN with an empty list");
        }

        private string Case(CaseExpression choice)
        {
            var input = choice.InputExpression == null ? "" : " " + Value(choice.InputExpression);
            var branches = string.Concat(choice.WhenClauses.Select(when =>
                $" WHEN {(choice.InputExpression == null ? Condition(when.Condition) : Value(when.Condition))} THEN {Value(when.Result)}"));
            return $"CASE{input}{branches}{(choice.ElseResult == null ? "" : " ELSE " + Value(choice.ElseResult))} END";
        }

        private string Calculation(BinaryExpression e)
        {
            switch (e.Operator)
            {
                case TokenType.CONCAT:
                    var texts = new List<Expression>();
                    Flatten(e, texts);
                    return $"({Form("||", "||", [.. texts])})";
                case TokenType.PLUS or TokenType.MINUS:
                    // A date plus a number: each database counts something else, or refuses it.
                    if (KindOf(e.Left) is SqlKind.Date or SqlKind.DateTime || KindOf(e.Right) is SqlKind.Date or SqlKind.DateTime)
                    {
                        if (e.Left is not LiteralExpression { Value: 0m } && KindOf(e.Right) == SqlKind.Whole)
                            return Form("DATEADD:DAY", "A date plus a number",
                                e.Operator == TokenType.PLUS ? e.Right : new BinaryExpression(new LiteralExpression(0m, TokenType.NUMBER), TokenType.MINUS, e.Right), e.Left);
                        throw NotSent("A calculation with a date");
                    }
                    RefuseUnlessNumbers(e.Left, e.Right);
                    return $"({Value(e.Left)} {(e.Operator == TokenType.PLUS ? "+" : "-")} {Value(e.Right)})";
                case TokenType.STAR:
                    if (dialect.ReadsTextAsNumber) RefuseUnlessNumbers(e.Left, e.Right);
                    return $"({Value(e.Left)} * {Value(e.Right)})";
                case TokenType.SLASH:
                    // Whether a division drops the fraction depends on the types of both numbers.
                    if ((KindOf(e.Left) == SqlKind.Unknown || KindOf(e.Right) == SqlKind.Unknown)
                        && KindOf(e.Left) != SqlKind.Fraction && KindOf(e.Right) != SqlKind.Fraction)
                        throw NotSent("A division of numbers whose types are not known (a CAST tells the type)");
                    if (dialect.ReadsTextAsNumber) RefuseUnlessNumbers(e.Left, e.Right);
                    return $"({Form("/", "A division of these numbers", e.Left, e.Right)})";
                case TokenType.MODULO:
                    if (dialect.ReadsTextAsNumber) RefuseUnlessNumbers(e.Left, e.Right);
                    return $"({Form("%", "%", e.Left, e.Right)})";
                case TokenType.LSHIFT: return $"({Form("<<", "<<", e.Left, e.Right)})";
                case TokenType.RSHIFT: return $"({Form(">>", ">>", e.Left, e.Right)})";
                default: throw NotSent($"The operator {e.Operator}");
            }

            static void Flatten(Expression part, List<Expression> into)
            {
                if (part is BinaryExpression { Operator: TokenType.CONCAT } join) { Flatten(join.Left, into); Flatten(join.Right, into); }
                else into.Add(part);
            }
        }

        // ---- Functions ----------------------------------------------------------------------------------------------

        private bool IsKnown(FunctionCallExpression call) => FunctionNames.IsBuiltIn(call, evaluator) || evaluator.TryGetFunction(call.FunctionName, out _);

        private string Function(FunctionCallExpression call)
        {
            var name = call.FunctionName.ToUpperInvariant();
            if (call.Window != null || call.WindowName != null) throw NotSent("OVER");
            if (call.IgnoreNulls) throw NotSent("IGNORE NULLS");
            if (call.JsonTable != null) throw NotSent(name);
            if (call.WithinGroupOrderBy is { Count: > 0 }) throw NotSent("WITHIN GROUP");
            if (call.Filter != null && !dialect.HasFilter) throw NotSent("FILTER");

            // SUBSTRING ... FROM and the like are parts of the language, not names of functions.
            var isBuiltIn = call.GetType() != typeof(FunctionCallExpression) || FunctionNames.IsBuiltIn(call, evaluator)
                // TO_TIMESTAMP(text, format) is Oracle's: ETL-SQL's function takes one argument and would refuse the call.
                && evaluator.FunctionRegistry.GetSignature(call.FunctionName)?.Check(call.Arguments.Count) == null;
            if (!isBuiltIn && evaluator.TryGetFunction(call.FunctionName, out _)) throw NotSent($"The script's function {call.FunctionName}");

            string sql;
            if (isBuiltIn && name is "CAST" or "TRY_CAST")
            {
                if (name == "TRY_CAST" || call.Arguments is not [var value, LiteralExpression { Value: string type }]) throw NotSent(name);
                sql = Cast(value, type);
            }
            else
            {
                var (key, part, nodes) = Normalize(name, call);
                if (call.IsDistinct && key == "AVG") key = "AVG:DISTINCT";
                // Every database has DISTINCT for these. An unknown aggregate is the database's own.
                else if (call.IsDistinct && AggregateEngine.IsAggregateFunction(call) && key is not ("COUNT" or "SUM" or "MIN" or "MAX"))
                    throw NotSent($"{name} with DISTINCT");
                var arguments = nodes.Select((node, i) => (call.IsDistinct && i == 0 && key != "AVG:DISTINCT" ? "DISTINCT " : "") + Value(node)).ToList();
                sql = Write(key, nodes, arguments)
                    // The database's own function is sent as it is.
                    ?? (isBuiltIn ? throw NotSent(part ?? name) : $"{call.FunctionName}({string.Join(", ", arguments)})");
            }
            return call.Filter == null ? sql : $"{sql} FILTER (WHERE {Condition(call.Filter)})";
        }

        /// <summary>One name and one order of arguments for the ways to write the same thing.</summary>
        private (string Key, string? Part, IReadOnlyList<Expression> Arguments) Normalize(string name, FunctionCallExpression call)
        {
            var given = call.Arguments;
            switch (call)
            {
                case SubstringExpression cut: return ("SUBSTRING", null, cut.Length == null ? [cut.String, cut.Start] : [cut.String, cut.Start, cut.Length]);
                case PositionExpression position: return ("POSITION", null, [position.Substring, position.String]);
                case TrimExpression trim:
                    var trimName = trim.Type switch { TrimType.LEADING => "LTRIM", TrimType.TRAILING => "RTRIM", _ => "TRIM" };
                    return (trimName, "TRIM", trim.Characters == null ? [trim.String] : [trim.String, trim.Characters]);
                case OverlayExpression overlay:
                    return ("OVERLAY", null, overlay.Length == null ? [overlay.String, overlay.Overlay, overlay.Start] : [overlay.String, overlay.Overlay, overlay.Start, overlay.Length]);
                case ExtractExpression extract:
                    var field = extract.Field.ToUpperInvariant() switch { "DOY" => "DAYOFYEAR", "WEEKDAY" => "?", var other => other };
                    return ("DATEPART:" + field, $"EXTRACT({extract.Field})", [extract.Source]);
            }

            string? DatePart(int i) => given.ElementAtOrDefault(i) switch
            {
                IdentifierExpression identifier => StandardFunctions.FindDatePart(name, identifier.Name),
                LiteralExpression { Value: string text } => StandardFunctions.FindDatePart(name, text),
                _ => null
            };
            switch (name)
            {
                case "CHAR_LENGTH" or "CHARACTER_LENGTH": return ("LEN", null, given);
                case "SUBSTR" when given.Count >= 2 && given[1] is LiteralExpression { Value: >= 1m }: return ("SUBSTRING", null, given);
                case "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND" when given.Count == 1: return ("DATEPART:" + name, null, given);
                case "DATEPART" or "DATE_PART" when given.Count == 2 && DatePart(0) is { } part: return ("DATEPART:" + part, $"{name}({part})", [given[1]]);
                case "DATENAME" when given.Count == 2 && DatePart(0) is { } part: return ("DATENAME:" + part, $"{name}({part})", [given[1]]);
                case "DATETRUNC" or "DATE_TRUNC" when given.Count == 2 && DatePart(0) is { } part: return ("DATETRUNC:" + part, $"{name}({part})", [given[1]]);
                case "DATEADD" or "DATEDIFF" when given.Count == 3 && DatePart(0) is { } part: return ($"{name}:{part}", $"{name}({part})", [given[1], given[2]]);
                // TRUNC cuts a number or a date. Which one is not always known here.
                case "TRUNC" when given.Count == 1 && KindOf(given[0]) is SqlKind.Date or SqlKind.DateTime: return ("DATETRUNC:DAY", name, given);
                case "TRUNC" when given is [var date, LiteralExpression { Value: string }] && DatePart(1) is { } part: return ("DATETRUNC:" + part, $"{name}({part})", [date]);
                default: return (name, null, given);
            }
        }

        private string Cast(Expression value, string type)
        {
            var open = type.IndexOf('(');
            var typeName = (open < 0 ? type : type[..open]).Trim().ToUpperInvariant();
            var length = open < 0 ? null : type[(open + 1)..].TrimEnd(')', ' ').Trim();
            if (typeName is "CHAR" or "NCHAR" or "JSON" or "XML" or "PATH") throw NotSent($"CAST AS {typeName}");
            if (TypeCatalog.Find(typeName) is not { } known)
                // ETL-SQL does not know the type, so it is the database's own.
                return TypeCatalog.IsUntyped(typeName) ? throw NotSent($"CAST AS {typeName}") : $"CAST({Value(value)} AS {type})";

            if (known.Name == "VARCHAR" && string.Equals(length, "MAX", StringComparison.OrdinalIgnoreCase)) length = null;
            if (length != null && known.Name is not ("VARCHAR" or "DECIMAL")) throw NotSent($"CAST AS {type}");
            var kinds = new[] { KindOf(value), SqlKind.Unknown };
            var arguments = new List<string> { Value(value) };
            if (length != null) arguments.Add(length);
            return Write("CAST:" + known.Name, [value], arguments, kinds) ?? throw NotSent($"CAST AS {type} of this value");
        }

        private string Form(string key, string part, params Expression[] nodes) => Form(key, part, nodes, [.. nodes.Select(node => Value(node))]);

        private string Form(string key, string part, IReadOnlyList<Expression> nodes, IReadOnlyList<string> arguments) =>
            Write(key, nodes, arguments) ?? throw NotSent(part);

        private string? Write(string key, IReadOnlyList<Expression> nodes, IReadOnlyList<string> arguments, IReadOnlyList<SqlKind>? kinds = null) =>
            dialect.Forms.Write(new SqlCall(key, nodes, arguments, kinds ?? [.. nodes.Select(KindOf)], _isOnlyCompared, value => Bind(value)));

        // ---- What is known about a value ----------------------------------------------------------------------------

        private SqlKind KindOf(Expression e)
        {
            switch (e)
            {
                case LiteralExpression literal: return KindOfValue(literal.Value);
                case MemberAccessExpression or VariableExpression or IdentifierExpression { Name: ['@', ..] }: return KindOfValue(ValueOf(e));
                case IdentifierExpression column: return IsNow(column.Name) ? SqlKind.DateTime : FindColumn(column.Name) is (SqlKind.Date or SqlKind.DateTime) and var date ? date : SqlKind.Column;
                case BinaryExpression { Operator: TokenType.CONCAT }: return SqlKind.Text;
                case BinaryExpression { Operator: TokenType.LSHIFT or TokenType.RSHIFT }: return SqlKind.Whole;
                case SubqueryExpression { Quantifier: SubqueryQuantifier.None } query:
                    return CalculatedKindOf(query) is (SqlKind.Date or SqlKind.DateTime) and var first ? first : SqlKind.Unknown;
                case BinaryExpression binary when !IsPredicate(binary): return KindOfResult(KindOf(binary.Left), KindOf(binary.Right));
                case CaseExpression choice: return Same(choice.WhenClauses.Select(when => when.Result).Append(choice.ElseResult));
                case FunctionCallExpression call: return KindOfFunction(call);
                default: return IsPredicate(e) ? SqlKind.Boolean : SqlKind.Unknown;
            }
        }

        private static SqlKind KindOfResult(SqlKind left, SqlKind right)
        {
            // A date minus a date is a number of days.
            var (leftDate, rightDate) = (left is SqlKind.Date or SqlKind.DateTime, right is SqlKind.Date or SqlKind.DateTime);
            if (leftDate || rightDate) return leftDate && rightDate ? SqlKind.Unknown : leftDate ? left : right;
            if (left == SqlKind.Fraction || right == SqlKind.Fraction) return SqlKind.Fraction;
            if (left == SqlKind.Null || right == SqlKind.Null) return SqlKind.Null;
            if (left == SqlKind.Whole && right == SqlKind.Whole) return SqlKind.Whole;
            return left is SqlKind.Whole or SqlKind.Column && right is SqlKind.Whole or SqlKind.Column ? SqlKind.Column : SqlKind.Unknown;
        }

        private SqlKind Same(IEnumerable<Expression?> values)
        {
            var kinds = values.OfType<Expression>().Select(KindOf).Where(kind => kind != SqlKind.Null).Distinct().ToList();
            return kinds is [var only] ? only : SqlKind.Unknown;
        }

        private SqlKind KindOfFunction(FunctionCallExpression call)
        {
            var name = call.FunctionName.ToUpperInvariant();
            if (!FunctionNames.IsBuiltIn(call, evaluator)) return SqlKind.Unknown;
            if (name == "CAST" && call.Arguments is [_, LiteralExpression { Value: string type }]) return KindOfType(type);
            if (dialect.KeepsWhole(name)) return Same(name is "ABS" or "MIN" or "MAX" or "NULLIF" or "SUM" or "FLOOR" or "CEILING" or "CEIL" or "ROUND" ? call.Arguments.Take(1) : call.Arguments);
            switch (name)
            {
                case "COUNT" or "LEN" or "LENGTH" or "CHAR_LENGTH" or "CHARINDEX" or "INSTR" or "POSITION" or "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE"
                    or "SECOND" or "DATEPART" or "DATE_PART" or "EXTRACT" or "DATEDIFF" or "ASCII":
                    return SqlKind.Whole;
                case "AVG" or "SQRT" or "EXP" or "LN" or "LOG" or "LOG10" or "PI" or "SIN" or "COS" or "TAN" or "ATAN" or "ASIN" or "ACOS"
                    or "STDEV" or "STDDEV" or "STDEVP" or "VAR" or "VARP":
                    return SqlKind.Fraction;
                case "SUM" or "FLOOR" or "CEILING" or "CEIL" or "ROUND" or "TRUNCATE" when call.Arguments.Count > 0 && KindOf(call.Arguments[0]) == SqlKind.Fraction:
                    return SqlKind.Fraction;
                case "GETDATE" or "NOW" or "SYSDATE" or "CURRENT_TIMESTAMP": return SqlKind.DateTime;
                case "CURRENT_DATE": return SqlKind.Date;
                case "DATEADD" when call.Arguments.Count == 3: return KindOf(call.Arguments[2]);
                case "UPPER" or "LOWER" or "TRIM" or "LTRIM" or "RTRIM" or "SUBSTRING" or "SUBSTR" or "LEFT" or "RIGHT" or "REPLACE" or "CONCAT" or "CONCAT_WS"
                    or "REVERSE" or "REPLICATE" or "REPEAT" or "LPAD" or "RPAD" or "DATENAME" or "FORMAT" or "CHAR" or "TRANSLATE":
                    return SqlKind.Text;
                default: return SqlKind.Unknown;
            }
        }

        private static SqlKind KindOfType(string type)
        {
            var value = TypeCatalog.Find(type)?.ValueType;
            // Without places, a DECIMAL is a whole number to the engine and not to every database.
            if (value == typeof(decimal))
                return type.Contains(',') && !type.Replace(" ", "").EndsWith(",0)", StringComparison.Ordinal) ? SqlKind.Fraction : SqlKind.Unknown;
            return value == typeof(string) ? SqlKind.Text : value == null || value == typeof(DateTimeOffset) || !value.IsValueType ? SqlKind.Unknown
                : KindOfValue(Activator.CreateInstance(value));
        }

        private static SqlKind KindOfValue(object? value) => value switch
        {
            null or DBNull => SqlKind.Null,
            int or long or short or byte => SqlKind.Whole,
            // A number that no database holds as an INT can become a DECIMAL there, and a division then keeps the fraction.
            decimal { Scale: 0 } number => Math.Abs(number) <= int.MaxValue ? SqlKind.Whole : SqlKind.Unknown,
            decimal or double or float => SqlKind.Fraction,
            string => SqlKind.Text,
            bool => SqlKind.Boolean,
            DateOnly => SqlKind.Date,
            DateTime => SqlKind.DateTime,
            _ => SqlKind.Unknown
        };

        /// <summary>Oracle reads '2024-02-29' only in the date format of its session.</summary>
        private void RefuseDateText(params Expression[] compared)
        {
            if (dialect.ReadsTextAsDate || compared.Any(e => !IsConstant(e) && KindOf(e) == SqlKind.Text)) return;
            foreach (var e in compared)
            {
                if (ValueOf(e) is string { Length: >= 8 } text && char.IsAsciiDigit(text[0]) && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw NotSent("A date written as text (CAST('...' AS DATE) can be sent)");
            }
        }

        // ---- What a calculation reads (#751, #752) -------------------------------------------------------------------------

        /// <summary>The tables that a part of the query can name, and the tables of the query around it.</summary>
        private sealed class Scope(Scope? outer, IReadOnlyList<SelectColumn>? items)
        {
            public Scope? Outer { get; } = outer;
            public IReadOnlyList<SelectColumn>? Items { get; } = items;
            public List<(string Name, Func<string, SqlKind?> Find)> Tables { get; } = [];
            /// <summary>In GROUP BY, HAVING and ORDER BY, a name can also mean an item of the select list.</summary>
            public bool ReadsItems { get; set; }

            /// <summary>What a subquery in FROM can see: the tables before it, and never itself.</summary>
            public Scope Before()
            {
                var before = new Scope(Outer, null);
                before.Tables.AddRange(Tables);
                return before;
            }
        }

        private Scope? _scope;
        private readonly Dictionary<Statement, Scope> _scopes = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _unread = [];

        /// <summary>
        /// Databases disagree about a text or a date in a calculation. ETL-SQL itself adds two texts that look like numbers and
        /// joins all others, which depends on the row.
        /// </summary>
        // COMPAT_BREAK: 0.25 — MySQL gave a number for d + 1 (#751) and 0 for text + text (#752), and others stopped with an error.
        private void RefuseUnlessNumbers(params Expression[] values)
        {
            _unread.Clear();
            // Every value is looked at, so that the types of all tables are read together.
            if (values.Count(value => CalculatedKindOf(value) != SqlKind.Column) == 0) return;
            throw new NotSentException("A calculation with a value that could be a text or a date (|| joins texts)",
                $"A calculation with a value that could be a text or a date cannot be sent to {dialect.Name}: it would mean something else there.")
            { UnreadTables = [.. _unread] };
        }

        /// <summary>Column for a number or NULL, Text, Date or DateTime, and Unknown for a value that could be anything.</summary>
        private SqlKind CalculatedKindOf(Expression e)
        {
            switch (e)
            {
                case LiteralExpression { Value: decimal or double or float or long or int or short or byte or null }: return SqlKind.Column;
                case FunctionCallExpression { Arguments: [_, LiteralExpression { Value: string type }] } cast when cast.FunctionName.ToUpperInvariant() is "CAST" or "TRY_CAST":
                    return KindOfColumn(DeclaredType.Of(type));
                case IdentifierExpression { Name: not ['@', ..] } column when !IsNow(column.Name): return FindColumn(column.Name) ?? SqlKind.Unknown;
                case SubqueryExpression { Quantifier: SubqueryQuantifier.None } query:
                    // The translation says which tables the query has.
                    if (!_scopes.ContainsKey(query.Query)) Query(query.Query);
                    return FirstOf(query.Query);
            }
            switch (KindOf(e))
            {
                case SqlKind.Whole or SqlKind.Fraction or SqlKind.Null: return SqlKind.Column;
                case (SqlKind.Date or SqlKind.DateTime or SqlKind.Text) and var known: return known;
                case SqlKind.Boolean: return SqlKind.Unknown;
            }
            IEnumerable<Expression?> sources = e switch
            {
                BinaryExpression calculation => [calculation.Left, calculation.Right],
                UnaryExpression sign => [sign.Expression],
                CaseExpression choice => choice.WhenClauses.Select(when => when.Result).Append(choice.ElseResult),
                // The result of the database's own function is what that function says.
                FunctionCallExpression call when FunctionNames.IsBuiltIn(call, evaluator) => call.Arguments,
                _ => []
            };
            return sources.OfType<Expression>().Count(source => CalculatedKindOf(source) != SqlKind.Column) == 0 ? SqlKind.Column : SqlKind.Unknown;
        }

        private SqlKind FirstOf(Statement query) =>
            query is SelectStatement { Columns: [{ Expression: not StarExpression } first, ..] } && !IsStar(first) && _scopes.TryGetValue(query, out var scope)
                ? In(scope, () => CalculatedKindOf(first.Expression)) : SqlKind.Unknown;

        private static bool IsStar(SelectColumn item) => item.Expression is StarExpression or IdentifierExpression { Name: "*" } || item.Expression is IdentifierExpression name && name.Name.EndsWith(".*", StringComparison.Ordinal);

        private T In<T>(Scope? scope, Func<T> look)
        {
            var before = _scope;
            _scope = scope;
            try { return look(); }
            finally { _scope = before; }
        }

        /// <summary>Adds a table to the part of the query that is being translated.</summary>
        private void AddTable(string name, string table)
        {
            _scope?.Tables.Add((name, Find));

            SqlKind? Find(string column)
            {
                var kind = columns == null ? SqlKind.Unknown : columns(table, column);
                if (kind == SqlKind.Unknown) _unread.Add(table);
                return kind;
            }
        }

        /// <summary>A column of a query in FROM or in WITH. <paramref name="names"/> are the names that WITH gives.</summary>
        private SqlKind? ColumnOf(Statement query, IReadOnlyList<string>? names, string column)
        {
            if (query is not SelectStatement select || !_scopes.TryGetValue(query, out var scope)) return SqlKind.Unknown;
            var hasStar = select.Columns.Any(IsStar);
            SelectColumn? item;
            if (names is { Count: > 0 })
            {
                var index = names.ToList().FindIndex(name => name.Equals(column, StringComparison.OrdinalIgnoreCase));
                if (index < 0) return null;
                if (hasStar || index >= select.Columns.Count) return SqlKind.Unknown;
                item = select.Columns[index];
            }
            else item = select.Columns.FirstOrDefault(i => !IsStar(i) && IsNamed(i, column));
            if (item != null) return In(scope, () => CalculatedKindOf(item.Expression));
            return hasStar ? FindIn(scope.Tables, column) : null;
        }

        private static bool IsNamed(SelectColumn item, string name) =>
            (item.Alias ?? (item.Expression as IdentifierExpression)?.Name.Split('.')[^1])?.Equals(name, StringComparison.OrdinalIgnoreCase) == true;

        private static SqlKind? FindIn(IEnumerable<(string Name, Func<string, SqlKind?> Find)> tables, string column)
        {
            // Every table is asked, so that the types of all of them are read together.
            var found = tables.Select(table => table.Find(column)).OfType<SqlKind>().Distinct().ToList();
            return found.Count == 0 ? null : found is [var only] ? only : SqlKind.Unknown;
        }

        /// <summary>Null if no table has the column, as far as is known.</summary>
        private SqlKind? FindColumn(string name)
        {
            var parts = name.Split('.');
            for (var scope = _scope; scope != null; scope = scope.Outer)
            {
                var found = FindIn(parts.Length == 1 ? scope.Tables : scope.Tables.Where(table => table.Name.Equals(parts[^2], StringComparison.OrdinalIgnoreCase)), parts[^1]);
                if (parts.Length == 1 && scope.ReadsItems && scope.Items!.FirstOrDefault(i => i.Alias != null && IsNamed(i, name)) is { } item)
                {
                    scope.ReadsItems = false;
                    var kind = In(scope, () => CalculatedKindOf(item.Expression));
                    scope.ReadsItems = true;
                    return found == null || found == kind ? kind : SqlKind.Unknown;
                }
                if (found != null) return found;
            }
            return null;
        }

        // ---- Names, numbers and parameters --------------------------------------------------------------------------

        private static bool IsNow(string name) => name.ToUpperInvariant() is "SYSDATE" or "GETDATE" or "NOW";

        private string Column(string name)
        {
            if (IsNow(name)) return Form(name.ToUpperInvariant(), name, [], []);
            var parts = name.Split('.');
            // db.t.id names the connection, which the database does not know.
            if (parts.Length > 2 && _connections.Contains(parts[0])) parts = parts[1..];
            return string.Join(".", parts.Select(part => part == "*" ? part : dialect.WriteName(part)));
        }

        private static string? VariableName(Expression e) => e switch
        {
            VariableExpression variable => variable.Name,
            IdentifierExpression { Name: ['@', ..] name } => name,
            _ => null
        };

        private static bool IsConstant(Expression e) =>
            e is LiteralExpression || VariableName(e is MemberAccessExpression member ? Root(member) : e) != null;

        private static Expression Root(Expression e) => e is MemberAccessExpression member ? Root(member.Expression) : e;

        /// <summary>The value of a literal, a variable, or a part of a variable such as @row.id. Null for anything else.</summary>
        private object? ValueOf(Expression e)
        {
            if (e is LiteralExpression literal) return literal.Value;
            if (e is not MemberAccessExpression) return VariableName(e) is { } name ? Declared(name) : null;
            if (VariableName(Root(e)) is not { } variable) throw NotSent(NameOf(e));
            Declared(variable);
            var value = evaluator.EvaluateValue(e, Row.Empty);
            return value.IsCompletedSuccessfully ? value.Result : throw NotSent(NameOf(e));
        }

        // An undeclared variable was sent as NULL, so the database filtered on NULL and the script succeeded.
        private object? Declared(string name)
        {
            if (!SystemVariableProvider.IsSystemVariable(name) && !evaluator.ContainsVariable(name)) throw EvaluationUtils.UnknownVariable(name);
            return evaluator.GetVariable(name);
        }

        private string Variable(Expression e)
        {
            var value = ProtectionBoundary.ForNative(ValueOf(e));
            if (value is IEnumerable and not (string or byte[]) || value is Row or DataTable) throw NotSent($"{e.ToSql()}, which holds more than one value");
            return Bind(value, e.ToSql());
        }

        /// <summary>
        /// A number is part of the text: as a parameter it is a DECIMAL, and <c>i / 2</c> keeps its fraction then. Text is
        /// a parameter. The same value has one parameter, or GROUP BY would not find an expression of the select list.
        /// </summary>
        private string Literal(object? value, bool isResult) => value switch
        {
            null or DBNull => "NULL",
            bool truth => dialect.WriteBoolean(truth, isResult) ?? throw NotSent("TRUE or FALSE as a value"),
            int or long or short or byte or decimal => Convert.ToString(value, CultureInfo.InvariantCulture)!,
            double or float => Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("0.0###############E+0", CultureInfo.InvariantCulture),
            _ => Bind(value)
        };

        private string Bind(object? value, string? variable = null)
        {
            var key = variable != null ? (typeof(VariableExpression), variable.ToUpperInvariant()) : (value!.GetType(), value);
            if (_names.TryGetValue(key, out var name)) return name;
            _names[key] = name = "@p" + _parameters.Count;
            _parameters[name] = value;
            return name;
        }

        private string RowCount(Expression e, string part)
        {
            var value = ValueOf(e);
            return value is int or long or short or byte or decimal && Convert.ToDecimal(value, CultureInfo.InvariantCulture) is >= 0 and <= long.MaxValue and var count
                && count == Math.Truncate(count) ? ((long)count).ToString(CultureInfo.InvariantCulture) : throw NotSent($"{part} with this number of rows");
        }

        // ---- Queries ------------------------------------------------------------------------------------------------

        public string Query(Statement query, bool isResult = false)
        {
            var with = With(query);
            return with + query switch
            {
                SelectStatement select => Select(select, isResult),
                SetOperationStatement set => SetOperation(set, isResult),
                MergeStatement merge => Merge(merge),
                InsertStatement insert => Insert(insert),
                UpdateStatement update => Update(update),
                DeleteStatement delete => Delete(delete),
                CreateTableStatement { OrReplace: false } create => DatabaseTableDefinition.Compile(create, dialect, InDefinition(create.Columns, null), TableName),
                AlterTableStatement alter => Alter(alter),
                DropTableStatement drop => $"DROP TABLE {(drop.IfExists ? "IF EXISTS " : "")}{TableName(drop.TargetTable)}",
                TruncateTableStatement truncate => $"TRUNCATE TABLE {TableName(truncate.TargetTable)}",
                _ => throw NotSent(NameOf(query))
            };
        }

        private string With(Statement query)
        {
            if (query.Ctes is not { Count: > 0 } ctes) return "";
            if (query is SelectStatement { IsRecursive: true } or SetOperationStatement { IsRecursive: true }) throw NotSent("WITH RECURSIVE");
            var parts = new List<string>();
            foreach (var cte in ctes)
            {
                // Its own name inside it is a table, or a recursion in databases that don't need the word.
                if (cte.Query.GetSourceTables().Contains(cte.Name, StringComparer.OrdinalIgnoreCase)) throw NotSent("A CTE that names itself");
                var columns = cte.ColumnNames is { Count: > 0 } names ? $" ({string.Join(", ", names.Select(dialect.WriteName))})" : "";
                parts.Add($"{dialect.WriteTableName(cte.Name)}{columns} AS ({Query(cte.Query)})");
                _ctes[cte.Name] = cte;
            }
            return $"WITH {string.Join(", ", parts)} ";
        }

        private string Select(SelectStatement select, bool isResult)
        {
            var scope = new Scope(_scope, select.Columns);
            var sql = In(scope, () => SelectIn(scope, select, isResult));
            _scopes[select] = scope;
            return sql;
        }

        private string SelectIn(Scope scope, SelectStatement select, bool isResult)
        {
            if (select.Columns.Any(ETL_SQL.Core.Quality.ColumnExpectProjection.HasRules) || select.OnFailureActions is { Count: > 0 }) throw NotSent("EXPECT");
            if (select.IntoTable != null) throw NotSent("INTO");
            if (select.QualifyClause != null) throw NotSent("QUALIFY");
            if (select.WindowDefinitions is { Count: > 0 }) throw NotSent("WINDOW");
            if (select.GroupingSet != null) throw NotSent("GROUPING SETS, ROLLUP or CUBE");
            if (select.GroupByAll || select.OrderByAll) throw NotSent("GROUP BY ALL or ORDER BY ALL");
            if (select.Sample != null) throw NotSent("SAMPLE");
            if (select.ForClause != null) throw NotSent("FOR JSON or FOR XML");

            // The tables come first: they say which name in db.t.id is the connection.
            var from = select.FromTable == null || select.FromTable is { TableName: "DUAL", ConnectionName: null, Subquery: null }
                ? dialect.NoTable : $" FROM {Table(select.FromTable)}{string.Concat((select.Joins ?? []).Select(Join))}";
            var (top, limit) = RowLimit(select);
            var sql = "SELECT " + (select.IsDistinct ? "DISTINCT " : "")
                + (top == null ? "" : dialect.WriteTop(top, select.IsTopPercent, select.WithTies) + " ")
                + string.Join(", ", select.Columns.Select(column =>
                    Value(column.Expression, isResult) + (column.Alias == null ? "" : $" AS {dialect.WriteName(column.Alias)}"))) + from;
            if (select.WhereClause != null) sql += " WHERE " + Condition(select.WhereClause);
            scope.ReadsItems = true;
            if (select.GroupBy is { Count: > 0 } keys) sql += " GROUP BY " + string.Join(", ", keys.Select(key => GroupKey(key, select)));
            if (select.HavingClause != null) sql += " HAVING " + Condition(select.HavingClause);
            if (select.OrderBy is { Count: > 0 } order) sql += " ORDER BY " + string.Join(", ", order.Select(key => SortKey(key, select)));
            scope.ReadsItems = false;
            return sql + dialect.WriteLimit(limit, select.Offset == null ? null : RowCount(select.Offset, "OFFSET"));
        }

        private string GroupKey(Expression key, SelectStatement select)
        {
            if (key is not IdentifierExpression && !IsConstant(key)) return Value(key);
            var isOther = key is not IdentifierExpression name || IsConstant(key) || NamesOtherItem(name, select);
            return isOther && !dialect.GroupsBySelectItem ? throw NotSent("GROUP BY with the name or number of a selected column") : Value(key);
        }

        private static bool NamesOtherItem(IdentifierExpression name, SelectStatement select) => !name.IsSourceColumn && select.Columns.Any(column =>
            string.Equals(column.Alias, name.Name, StringComparison.OrdinalIgnoreCase)
            && !(column.Expression is IdentifierExpression source && source.Name.Split('.')[^1].Equals(name.Name, StringComparison.OrdinalIgnoreCase)));

        private string SortKey(OrderByClause key, SelectStatement select)
        {
            var direction = key.Descending ? " DESC" : " ASC";
            if (key.Expression is not LiteralExpression && IsConstant(key.Expression) || key.Expression is LiteralExpression { Value: not decimal { Scale: 0 } }) throw NotSent("ORDER BY with a constant");
            if (key.Expression is not (IdentifierExpression or LiteralExpression) && !dialect.SortsByCalculatedSelectItem
                && Identifiers(key.Expression).Any(name => NamesOtherItem(name, select)))
                throw NotSent("ORDER BY that calculates with the name of a selected column");

            var sql = Value(key.Expression) + direction;
            // NULL is the lowest value in ETL-SQL.
            var byDefault = key.Descending ? !dialect.SortsNullFirst : dialect.SortsNullFirst;
            if (byDefault == key.PlacesNullsFirst) return sql;
            if (!dialect.HasNullsOrder) throw NotSent(key.NullsFirst == null ? "ORDER BY" : "NULLS FIRST or NULLS LAST");
            return sql + (key.PlacesNullsFirst ? " NULLS FIRST" : " NULLS LAST");
        }

        private static IEnumerable<IdentifierExpression> Identifiers(Expression e) => e switch
        {
            IdentifierExpression name => [name],
            BinaryExpression binary => Identifiers(binary.Left).Concat(Identifiers(binary.Right)),
            UnaryExpression unary => Identifiers(unary.Expression),
            FunctionCallExpression call => call.Arguments.SelectMany(Identifiers),
            CaseExpression choice => choice.WhenClauses.SelectMany(when => Identifiers(when.Condition).Concat(Identifiers(when.Result)))
                .Concat(choice.InputExpression == null ? [] : Identifiers(choice.InputExpression)).Concat(choice.ElseResult == null ? [] : Identifiers(choice.ElseResult)),
            _ => []
        };

        /// <summary>TOP and LIMIT in the form that the database has: SQL Server takes TOP, the others LIMIT.</summary>
        private (string? Top, string? Limit) RowLimit(SelectStatement select)
        {
            var (top, limit) = (select.TopCount, select.LimitCount);
            if (select.WithTies && top == null && (select.Offset != null || !dialect.HasTop)) throw NotSent("FETCH ... WITH TIES");
            if (dialect.HasTop)
            {
                if (select.Offset != null && (top != null || select.OrderBy is not { Count: > 0 }) || top != null && limit != null)
                    throw NotSent("This combination of TOP, LIMIT, OFFSET and ORDER BY");
                if (select.Offset == null && top == null) (top, limit) = (limit, null);
                if (select.IsTopPercent && top is not LiteralExpression) throw NotSent("TOP with PERCENT and a calculated number");
                return (top == null ? null : select.IsTopPercent ? Value(top) : RowCount(top, "TOP"), limit == null ? null : RowCount(limit, "LIMIT"));
            }
            if (top != null && (select.IsTopPercent || select.WithTies || limit != null)) throw NotSent("TOP with PERCENT, WITH TIES or LIMIT");
            limit ??= top;
            if ((limit != null || select.Offset != null) && !dialect.HasLimit) throw NotSent("LIMIT or OFFSET");
            return (null, limit == null ? null : RowCount(limit, "LIMIT"));
        }

        private string SetOperation(SetOperationStatement set, bool isResult)
        {
            if (set.ByName) throw NotSent("UNION BY NAME");
            var words = dialect.WriteSetOperation(set.Operation) ?? throw NotSent(set.Operation.ToString().Replace('_', ' '));
            // Without parentheses, which not every database allows here, these clauses and nested parts would apply to
            // other rows than in the engine.
            if (set.Tail != null || HasRowLimitOrOrder(set.Left) || HasRowLimitOrOrder(set.Right))
                throw NotSent("ORDER BY, LIMIT, OFFSET or TOP with a set operation");
            if (set.Left.Ctes is { Count: > 0 } || set.Right.Ctes is { Count: > 0 }) throw NotSent("WITH inside a set operation");
            if (set.Right is SetOperationStatement
                || set.Left is SetOperationStatement inner && (set.Operation == SetOpType.INTERSECT) != (inner.Operation == SetOpType.INTERSECT))
                throw NotSent("This combination of set operations");
            return $"{Query(set.Left, isResult)} {words} {Query(set.Right, isResult)}";
        }

        private static bool HasRowLimitOrOrder(Statement query) =>
            query is SelectStatement { OrderBy.Count: > 0 } or SelectStatement { TopCount: not null }
                or SelectStatement { LimitCount: not null } or SelectStatement { Offset: not null };

        private string Join(JoinClause join)
        {
            if (join.HasSharedColumns) throw NotSent("JOIN with USING or NATURAL");
            if (join.KeepBest != null) throw NotSent("FUZZY JOIN");
            var type = string.Join(' ', join.JoinType.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Except(["JOIN", "OUTER"]));
            var words = type switch
            {
                "" or "INNER" => "INNER JOIN",
                "LEFT" => "LEFT JOIN",
                "RIGHT" => "RIGHT JOIN",
                "FULL" when dialect.HasFullJoin => "FULL JOIN",
                "CROSS" => "CROSS JOIN",
                "CROSS APPLY" when dialect.HasApply => "CROSS APPLY",
                "APPLY" when dialect.HasApply && join.JoinType.Contains("OUTER", StringComparison.OrdinalIgnoreCase) => "OUTER APPLY",
                _ => throw NotSent(type.EndsWith("APPLY", StringComparison.Ordinal) ? join.JoinType : $"{type} JOIN")
            };
            var sql = $" {words} {Table(join.Table)}";
            if (words is not ("CROSS JOIN" or "CROSS APPLY" or "OUTER APPLY")) return $"{sql} ON {Condition(join.Condition)}";
            // The parser gives these joins a condition that is always true.
            return join.Condition is LiteralExpression { Value: true } ? sql : throw NotSent($"{words} with a condition");
        }

        private string Table(TableReference table)
        {
            if (table.TableOperators.Count > 0) throw NotSent("PIVOT, UNPIVOT or MATCH_RECOGNIZE");
            if (table.ValuesRows != null) throw NotSent("VALUES as a table");
            if (table.ColumnAliases is { Count: > 0 }) throw NotSent("Column names after the alias of a table");
            string sql;
            var name = table.Alias ?? table.TableName?.Split('.')[^1] ?? "";
            if (table.Subquery != null)
            {
                sql = $"({In(_scope?.Before(), () => Query(table.Subquery))})";
                _scope?.Tables.Add((name, column => ColumnOf(table.Subquery, null, column)));
            }
            else if (table.FunctionCall != null)
            {
                if (table.ConnectionName == null && IsKnown(table.FunctionCall)) throw NotSent($"{table.FunctionCall.FunctionName} as a table");
                var prefix = string.Concat(new[] { SchemaOf(table), table.DatabaseName, table.SchemaName }.OfType<string>().Select(part => dialect.WriteTableName(part) + "."));
                sql = $"{prefix}{table.FunctionCall.FunctionName}({string.Join(", ", table.FunctionCall.Arguments.Select(argument => Value(argument)))})";
                _scope?.Tables.Add((name, _ => SqlKind.Unknown));
            }
            else if (table is { ConnectionName: null, DatabaseName: null, SchemaName: null } && _ctes.TryGetValue(table.TableName ?? "", out var cte))
            {
                sql = dialect.WriteTableName(cte.Name);
                _scope?.Tables.Add((name, column => ColumnOf(cte.Query, cte.ColumnNames, column)));
            }
            else if (connection != null && table.ConnectionName == null) throw NotSent("A table without a connection");
            else AddTable(name, sql = TableName(table));
            return table.Alias == null ? sql : sql + dialect.WriteTableAlias(table.Alias);
        }

        private string TableName(TableReference table) =>
            (SchemaOf(table) is { } schema ? dialect.WriteTableName(schema) + "." : "") + evaluator.GetSqlTableName(table, dialect);

        /// <summary>
        /// The first part of a name such as sales.t, if it is a schema. In a query for one connection, as in EXEC ... AT, the
        /// script does not write the connection, and the parser takes the schema for one.
        /// </summary>
        private string? SchemaOf(TableReference table)
        {
            if (table.ConnectionName is not { } name) return null;
            if (string.Equals(name, connection, StringComparison.OrdinalIgnoreCase) || evaluator.Connections.ContainsKey(name))
            {
                if (connection != null && !string.Equals(name, connection, StringComparison.OrdinalIgnoreCase)) throw NotSent("A table of another connection");
                _connections.Add(name);
                return null;
            }
            // Only a function can be named without the connection in a query that names it elsewhere.
            return connection == null || table.FunctionCall != null ? name : throw NotSent("A table of another connection");
        }

        // ---- Changes ------------------------------------------------------------------------------------------------

        private string Insert(InsertStatement insert)
        {
            if (insert.Output != null) throw NotSent("OUTPUT");
            if (insert.IsReplace) throw NotSent("INSERT OR REPLACE");
            var columns = insert.Columns is { Count: > 0 } names ? $" ({string.Join(", ", names.Select(dialect.WriteName))})" : "";
            var rows = insert.SelectQuery != null ? "\n" + Query(insert.SelectQuery)
                : " VALUES " + string.Join(", ", insert.Values!.Select(row => $"({string.Join(", ", row.Select(value => Value(value)))})"));
            return $"INSERT INTO {TableName(insert.TargetTable)}{columns}{rows}";
        }

        private string Update(UpdateStatement update)
        {
            if (update.Output != null) throw NotSent("OUTPUT");
            if (update.FromTable != null || update.Joins is { Count: > 0 }) throw NotSent("UPDATE with FROM or JOIN");
            return InTarget(update.TargetTable, table => $"UPDATE {table} SET {string.Join(", ", update.Assignments.Select(Assign))}"
                + (update.WhereClause == null ? "" : $"\nWHERE {Condition(update.WhereClause)}"));
        }

        private string Delete(DeleteStatement delete)
        {
            if (delete.Output != null) throw NotSent("OUTPUT");
            return InTarget(delete.TargetTable, table => $"DELETE FROM {table}{(delete.WhereClause == null ? "" : $"\nWHERE {Condition(delete.WhereClause)}")}");
        }

        private string InTarget(TableReference target, Func<string, string> write)
        {
            var table = TableName(target);
            return In(new Scope(_scope, null), () =>
            {
                AddTable(target.Alias ?? target.TableName.Split('.')[^1], table);
                return write(table);
            });
        }

        /// <summary>Translates a DEFAULT or a CHECK, which can name the new columns and those of the changed table.</summary>
        private Func<Expression, bool, string> InDefinition(IReadOnlyList<ColumnDefinition> added, string? changed) => (e, isCondition) =>
        {
            var own = new Translation(evaluator, dialect, null, columns) { _scope = new Scope(null, null) };
            own._scope.Tables.Add(("", name => added.FirstOrDefault(column => column.ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } column
                ? KindOfColumn(DeclaredType.Of(column.DataType)) : null));
            if (changed != null) own.AddTable("", changed);
            return own.Finish(isCondition ? own.Condition(e) : own.Value(e)).ToEscapedSql(dialect);
        };

        private string Alter(AlterTableStatement alter)
        {
            var table = TableName(alter.TargetTable);
            switch (alter.Action)
            {
                case AlterTableActionType.ADD:
                    if (alter.NewColumn!.ForeignKey != null) throw NotSent("REFERENCES in ALTER TABLE ... ADD");
                    return $"ALTER TABLE {table} ADD {DatabaseTableDefinition.Column(alter.NewColumn, dialect, InDefinition([alter.NewColumn], table))}";
                case AlterTableActionType.DROP_COLUMN:
                    return $"ALTER TABLE {table} DROP COLUMN {dialect.WriteName(alter.ColumnToDelete!)}";
                case AlterTableActionType.RENAME_COLUMN:
                    return dialect.WriteRenameColumn(table, alter.OldColumnName!, alter.NewColumnName!);
                default:
                    throw NotSent($"ALTER TABLE ... {alter.Action}");
            }
        }

        private string Assign(Assignment assignment) => $"{Column(assignment.ColumnName)} = {Value(assignment.Value)}";

        // ---- MERGE --------------------------------------------------------------------------------------------------

        private string Merge(MergeStatement merge) => In(new Scope(_scope, null), () => MergeIn(merge));

        private string MergeIn(MergeStatement merge)
        {
            // The conditions name the tables as the script does, by the alias or else by the table name.
            string AliasOf(TableReference table) => table.Alias is { } alias ? dialect.WriteTableAlias(alias)
                : dialect.WriteTableAlias(string.IsNullOrEmpty(table.TableName) ? "S" : table.TableName.Split('.')[^1]);

            if (merge.Output != null) throw NotSent("OUTPUT");
            var target = TableName(merge.TargetTable);
            AddTable(merge.TargetTable.Alias ?? merge.TargetTable.TableName.Split('.')[^1], target);
            var sql = $"MERGE INTO {target}{AliasOf(merge.TargetTable)}"
                + $" USING {Table(merge.SourceTable)}{(merge.SourceTable.Alias == null ? AliasOf(merge.SourceTable) : "")} ON {Condition(merge.OnCondition)}";
            foreach (var clause in merge.MatchedClauses) sql += MergeAction("MATCHED", clause);
            foreach (var clause in merge.NotMatchedClauses.Where(c => c.Option == MergeSourceOrTarget.Target)) sql += MergeAction("NOT MATCHED", clause);
            foreach (var clause in merge.NotMatchedClauses.Where(c => c.Option == MergeSourceOrTarget.Source)) sql += MergeAction("NOT MATCHED BY SOURCE", clause);
            return sql + ";";
        }

        private string MergeAction(string when, MergeActionClause clause)
        {
            var sql = $"\n WHEN {when}{(clause.Condition == null ? "" : " AND " + Condition(clause.Condition))} THEN ";
            return sql + clause.ActionType switch
            {
                MergeActionType.UPDATE => "UPDATE SET " + string.Join(", ", clause.UpdateAssignments!.Select(Assign)),
                MergeActionType.INSERT => $"INSERT {(clause.InsertColumns == null ? "" : $"({string.Join(", ", clause.InsertColumns.Select(dialect.WriteName))}) ")}"
                    + $"VALUES ({string.Join(", ", clause.InsertValues!.Select(value => Value(value)))})",
                MergeActionType.DELETE => "DELETE",
                _ => throw NotSent($"MERGE with {clause.ActionType}")
            };
        }

        /// <summary>The name of a part that this class does not translate, for the message.</summary>
        private static string NameOf(AstNode node) => node switch
        {
            AtTimeZoneExpression => "AT TIME ZONE",
            StarExpression => "* with EXCLUDE, REPLACE or RENAME",
            MemberAccessExpression => "A part of a value (a.b)",
            ListExpression => "A list as a value",
            ParameterExpression => "The marker ?",
            UnaryExpression unary => $"The operator {unary.Operator}",
            _ => node.GetType().Name.Replace("Expression", "").Replace("Statement", "")
        };
    }
}
