using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// Record 42 TTE-2: the parent-side static no-effect classification of a staged script. A script is effect-free
/// only when every statement, clause and function in it is on the allowlists below: local reads, variables,
/// control flow and diagnostics, with no write, EXEC, gateway, connector access, file output, HTTP or notification.
/// Anything the classifier does not recognise counts as effect-capable (U-B1), and so does a script with a parse
/// error. A failure after AUTH of an effect-free script is FAILED without a hold.
/// </summary>
public static class NoEffectClassifier
{
    /// <summary>Statements that change nothing outside the run's own variables and output.</summary>
    private static readonly HashSet<Type> Statements =
    [
        typeof(SelectStatement), typeof(DeclareStatement), typeof(SetVariableStatement), typeof(PrintStatement),
        typeof(IfStatement), typeof(WhileStatement), typeof(BlockStatement), typeof(BreakStatement),
        typeof(ContinueStatement), typeof(ReturnStatement), typeof(AssertStatement), typeof(RaiseErrorStatement),
        typeof(ThrowStatement), typeof(TryCatchStatement), typeof(NoOpStatement), typeof(GoStatement),
    ];

    /// <summary>The non-statement nodes those statements are built from.</summary>
    private static readonly HashSet<Type> Parts =
    [
        typeof(Script), typeof(TableReference), typeof(SelectColumn), typeof(JoinClause), typeof(OrderByClause),
        typeof(CteDefinition), typeof(WindowClause), typeof(WindowFrame), typeof(NamedWindowDefinition),
        typeof(BetweenExpression), typeof(BinaryExpression), typeof(CaseExpression), typeof(ExistsExpression),
        typeof(FunctionCallExpression), typeof(IdentifierExpression), typeof(InExpression),
        typeof(IsDistinctFromExpression), typeof(IsNullExpression), typeof(LikeExpression), typeof(ListExpression),
        typeof(LiteralExpression), typeof(MemberAccessExpression), typeof(StarExpression),
        typeof(SubqueryExpression), typeof(UnaryExpression), typeof(VariableExpression),
    ];

    /// <summary>
    /// Built-in functions that compute a value from their arguments, the clock or a random source and touch
    /// nothing else. Functions that read job state, connections, the environment or files are left out.
    /// </summary>
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        // String
        "ASCII", "CHAR", "CHARINDEX", "CONCAT", "CONCAT_WS", "DATALENGTH", "FORMAT", "INITCAP", "INSTR", "LEFT",
        "LEN", "LENGTH", "LOWER", "LPAD", "LTRIM", "PATINDEX", "QUOTENAME", "REPEAT", "REPLACE", "REPLICATE",
        "REVERSE", "RIGHT", "RPAD", "RTRIM", "SPACE", "SPLIT_PART", "STR", "STRING_ESCAPE", "STUFF", "SUBSTR",
        "SUBSTRING", "TO_STR", "TRANSLATE", "TRIM", "UNICODE", "UPPER",
        // Math
        "ABS", "ACOS", "ASIN", "ATAN", "ATAN2", "CEIL", "CEILING", "COS", "COT", "DEGREES", "EXP", "FLOOR", "LN", "LOG", "LOG10",
        "MOD", "PI", "POW", "POWER", "QUOTIENT", "RADIANS", "RAND", "RANDOM", "RANDOM_DECIMAL", "RANDOM_INT", "ROUND", "SAFE_DIVIDE", "SIGN", "SIN", "SQRT", "TAN", "TRUNCATE",
        // Date
        "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "DATEADD", "DATEDIFF", "DATENAME", "DATEPART",
        "DATETIMEFROMPARTS", "DATETRUNC", "DATE_PART", "DATE_TRUNC", "DAY", "EOMONTH", "GETDATE", "HOUR", "ISDATE", "MINUTE", "MONTH", "NOW",
        "SECOND", "SYSDATE", "TIMEFROMPARTS", "TO_DATE", "TO_TIMESTAMP", "YEAR",
        // Logic and conversion
        "COALESCE", "GREATEST", "IFNULL", "IIF", "ISNULL", "LEAST", "NULLIF", "NVL", "NVL2", "CAST", "TRY_CAST",
        "HASHBYTES", "CHECKSUM", "BINARY_CHECKSUM", "NEWID",
        "ERROR_LINE", "ERROR_MESSAGE", "ERROR_NUMBER", "ERROR_SEVERITY", "ERROR_STATE",
        // Aggregates and windows
        "AVG", "COUNT", "MAX", "MIN", "SUM", "STDDEV", "VAR", "ROW_NUMBER", "RANK", "DENSE_RANK", "NTILE", "LAG",
        "LEAD", "FIRST_VALUE", "LAST_VALUE",
    };

    private const string DualSource = "DUAL";

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    /// <summary>Whether <paramref name="scriptText"/> can have no effect outside the run.</summary>
    /// <param name="scriptText">The staged script, as bound by its SHA-256.</param>
    /// <param name="connectorTypeOf">The catalog's connector type for a connection name, or null when the catalog has
    /// no connection of that name.</param>
    public static bool IsEffectFree(string scriptText, Func<string, string?> connectorTypeOf) =>
        Explain(scriptText, connectorTypeOf) is null;

    /// <summary>
    /// Null when <paramref name="scriptText"/> is effect-free; otherwise the line and kind of the first element
    /// that makes it effect-capable. The answer names a statement, clause or function kind, never a value.
    /// </summary>
    public static string? Explain(string scriptText, Func<string, string?> connectorTypeOf)
    {
        ArgumentNullException.ThrowIfNull(scriptText);
        ArgumentNullException.ThrowIfNull(connectorTypeOf);
        Script script;
        try
        {
            script = new Parser.Parser(new Lexer(scriptText).Tokenize(), scriptText).Parse();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Text the parser cannot read is not classified, so it is effect-capable.
            return "unparsed: " + ex.GetType().Name;
        }

        if (script.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
            return string.Create(CultureInfo.InvariantCulture, $"line {error.Line}: unparsed");
        // A SELECT without FROM reads the engine's one-row DUAL source, unless a catalog connection has that name.
        var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (connectorTypeOf(DualSource) is null) local.Add(DualSource);
        return Visit(script, local, 0);
    }

    private static string? Visit(object? node, IReadOnlySet<string> localNames, int line)
    {
        switch (node)
        {
            case null or string:
                return null;
            case IDictionary dictionary:
                foreach (DictionaryEntry entry in dictionary)
                    if (Visit(entry.Value, localNames, line) is { } reason) return reason;
                return null;
            case IEnumerable items:
                foreach (var item in items)
                    if (Visit(item, localNames, line) is { } reason) return reason;
                return null;
        }

        var type = node.GetType();
        if (type.IsPrimitive || type.IsEnum || type == typeof(decimal) || type == typeof(DateTime)) return null;
        if (node is AstNode { Line: > 0 } ast) line = ast.Line;
        string At(string what) => string.Create(CultureInfo.InvariantCulture, $"line {line}: {what}");
        if (!Statements.Contains(type) && !Parts.Contains(type)) return At(type.Name);

        // A CTE body sees the outer names and the CTEs before it, never itself or a later one: those names reach
        // real tables. A recursive CTE is therefore effect-capable. The statement's own body sees every CTE.
        var ctesVisited = false;
        if (node is Statement { Ctes: { Count: > 0 } ctes })
        {
            var scope = new HashSet<string>(localNames, StringComparer.OrdinalIgnoreCase);
            foreach (var cte in ctes)
            {
                if (Visit(cte, scope, line) is { } reason) return reason;
                scope.Add(cte.Name);
            }

            localNames = scope;
            ctesVisited = true;
        }

        switch (node)
        {
            case SelectStatement { IntoTable: not null }:
                return At("SELECT INTO");
            case TableReference table when !IsLocal(table, localNames):
                return At("table source");
            case FunctionCallExpression call when !Functions.Contains(call.FunctionName):
                return At("function " + call.FunctionName.ToUpperInvariant());
        }

        foreach (var property in Properties.GetOrAdd(type, Readable))
        {
            if (ctesVisited && property.Name == nameof(Statement.Ctes)) continue;
            if (Visit(property.GetValue(node), localNames, line) is { } reason) return reason;
        }

        return null;
    }

    /// <summary>
    /// A table the run holds itself: a temporary table or table variable, a CTE of the enclosing statement, a
    /// derived table, inline VALUES or the empty source of a SELECT without FROM. A bare name could be a catalog
    /// connection's table, so it is not local.
    /// </summary>
    private static bool IsLocal(TableReference table, IReadOnlySet<string> localNames) =>
        table.ConnectionName is null && table.DatabaseName is null && table.SchemaName is null
        // Source options and metadata name files, endpoints and settings.
        && table.Options.Count == 0 && table.Metadata.Count == 0
        && (string.IsNullOrEmpty(table.TableName)
            || table.TableName[0] is '#' or '@'
            || localNames.Contains(table.TableName)
            || table.Subquery is not null
            || table.ValuesRows is not null);

    private static PropertyInfo[] Readable(Type type) =>
        type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.Name is not ("Line" or "Column" or "EndLine" or "EndColumn" or "EqualityContract"
                or "Diagnostics" or "Alias" or "TableName" or "ConnectionName" or "DatabaseName" or "SchemaName"
                or "FunctionName"))
            .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true })
            .ToArray();
}
