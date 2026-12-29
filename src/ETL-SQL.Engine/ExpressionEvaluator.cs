using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Engines;
using ETL_SQL.Engine.Services;

namespace ETL_SQL.Engine;
/// <summary>
/// Responsible for evaluating SQL expressions (literals, identifiers, binary ops, functions) against a row context.
/// </summary>
public class ExpressionEvaluator
{
    private static readonly TableSchema _scalarSchema = new TableSchema(new[] { "Value" });
    private static readonly Regex _interpolationRegex = new(@"\$\{(@?[a-zA-Z_][a-zA-Z0-9_]*)\}", RegexOptions.Compiled);
    private readonly IExecutionContext _context;
    private readonly ILogger _logger;
    private static readonly ConcurrentDictionary<(Type, string), MemberInfo?> _reflectionCache = new();
    private readonly ConcurrentDictionary<Statement, OuterReads> _outerRefCache = new();
    // The subqueries that run now. Each records the outer columns that it reads.
    private readonly List<OuterReads.Frame> _outerReadFrames = [];
    private readonly ConcurrentDictionary<(TableSchema?, string), string?> _identifierCache = new();
    private readonly ConcurrentDictionary<FunctionCallExpression, FunctionLookupKeys> _functionKeyCache = new();

    private readonly record struct FunctionLookupKeys(string WindowKey, string AggregateKey);

    public void ClearCaches()
    {
        _outerRefCache.Clear();
        _identifierCache.Clear();
        _functionKeyCache.Clear();
    }

    public ExpressionEvaluator(IExecutionContext context)
    {
        _context = context;
        _logger = context.Logger;
    }

    private bool TryResolveIdentifier(string name, Row? context, out object? value)
    {
        if (name.StartsWith("@"))
        {
            if (_context.VarContext.ContainsVariable(name))
            {
                value = RelDateResolver.ResolveVariable(
                    _context.VarContext, name, _context.VarContext.GetVariable(name), _context.WeekStartDay);
                return true;
            }
            value = null;
            return false;
        }

        // 1. Check immediate context (with ambiguity check)
        if (context != null)
        {
            if (context.TryGetValue(name, out value)) return true;
            if (TryResolveIdentifierFallback(name, context, out value)) return true;
        }

        // 2. Check outer scopes (exact match)
        int depth = _context.OuterRowStack.Count;
        foreach (var outer in _context.OuterRowStack)
        {
            depth--;
            if (outer != null && outer.TryGetValue(name, out value))
            {
                RecordOuterRead(name, depth);
                return true;
            }
        }

        // 3. Fallback: search for column in outer scopes
        depth = _context.OuterRowStack.Count;
        foreach (var outer in _context.OuterRowStack)
        {
            depth--;
            if (outer != null && TryResolveIdentifierFallback(name, outer, out value))
            {
                RecordOuterRead(name, depth);
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>A subquery depends on the outer row it was given, and on every row outside that one.</summary>
    private void RecordOuterRead(string name, int depth)
    {
        lock (_outerReadFrames)
        {
            foreach (var frame in _outerReadFrames)
                if (frame.Depth >= depth) frame.Names.Add(name);
        }
    }

    /// <summary>
    /// Provides fallback resolution for identifiers (e.g., matching 'ID' if 'T.ID' exists in the row).
    /// </summary>
    private bool TryResolveIdentifierFallback(string name, Row context, out object? value)
    {
        // A column that is NULL is still found. Before #362, the search went on and could return an outer column.
        var column = string.IsNullOrEmpty(name) ? null : context.HasColumn(name) ? name : FallbackColumn(name, context);
        value = column == null ? null : context[column];
        return column != null;
    }

    private string? FallbackColumn(string name, Row context)
    {

        var schema = context.Schema;

        // Schema-less rows have no stable identity — skip the cache to prevent stale cross-step
        // hits where (null, "col") resolves a key from a previous dynamic row shape.
        if (schema == null)
        {
            var colNames = context.GetColumnNames();
            var allNamesUncached = colNames as IReadOnlyList<string> ?? colNames.ToList();
            var matchUncached = ColumnMatcher.FindMatch(name, allNamesUncached);
            if (matchUncached.IsAmbiguous)
                throw new ExecutionException($"Ambiguous identifier '{name}'. Matches: {string.Join(", ", matchUncached.Candidates)}");
            return matchUncached.ResolvedKey;
        }

        var cacheKey = (schema, name);
        if (_identifierCache.TryGetValue(cacheKey, out var resolvedKey))
        {
            return resolvedKey;
        }

        var nameList = !context.HasDynamicColumns
            ? schema.GetNamesWithAliases()
            : schema.GetNamesWithAliases().Concat(context.GetColumnNames().Skip(schema.ColumnCount)).ToList();
        var match = ColumnMatcher.FindMatch(name, nameList);

        if (match.IsAmbiguous)
            throw new ExecutionException($"Ambiguous identifier '{name}'. Matches: {string.Join(", ", match.Candidates)}");

        _identifierCache[cacheKey] = match.ResolvedKey;
        return match.ResolvedKey;
    }

    /// <summary>
    /// Resolves qualified and unqualified column name references against a set of row column names.
    /// Classifies candidates as strong (exact qualifier match) or weak (unqualified fallback),
    /// and detects cross-qualifier ambiguity.
    /// </summary>
    private static class ColumnMatcher
    {
        public readonly struct MatchResult
        {
            public string? ResolvedKey { get; init; }
            public bool IsAmbiguous { get; init; }
            public IReadOnlyList<string> Candidates { get; init; }

            public static MatchResult NoMatch => new() { Candidates = Array.Empty<string>() };
            public static MatchResult Ambiguous(IReadOnlyList<string> c)
                => new() { IsAmbiguous = true, Candidates = c };
            public static MatchResult Resolved(string key)
                => new() { ResolvedKey = key, Candidates = Array.Empty<string>() };
        }

        public static MatchResult FindMatch(string name, IReadOnlyList<string> allNames)
        {
            var baseName = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
            var qualifier = name.Contains('.') ? name[..name.LastIndexOf('.')] : null;
            var suffix = "." + baseName;

            var strongMatches = new List<string>();
            var weakMatches = new List<string>();

            // When a qualifier is present, build an index from baseName → qualified keys so the
            // "belongs to another qualifier" check is O(1) per candidate instead of O(N).
            Dictionary<string, List<string>>? qualifiedByBase = null;
            if (qualifier != null)
            {
                qualifiedByBase = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var k in allNames)
                {
                    if (!k.Contains('.')) continue;
                    var kBase = k[(k.LastIndexOf('.') + 1)..];
                    if (!qualifiedByBase.TryGetValue(kBase, out var list))
                        qualifiedByBase[kBase] = list = new List<string>();
                    list.Add(k);
                }
            }

            foreach (var k in allNames)
            {
                if (!k.Equals(baseName, StringComparison.OrdinalIgnoreCase)
                    && !k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (qualifier != null)
                {
                    if (k.StartsWith(qualifier + ".", StringComparison.OrdinalIgnoreCase))
                    {
                        strongMatches.Add(k);
                    }
                    else if (k.Contains('.') && qualifier.Contains('.'))
                    {
                        // Three-part name: m.FILE.id → FILE.id — the column qualifier ("FILE") is a
                        // trailing segment of the requested qualifier ("m.FILE"). Match as strong.
                        var kQualifier = k[..k.LastIndexOf('.')];
                        if (qualifier.EndsWith("." + kQualifier, StringComparison.OrdinalIgnoreCase))
                            strongMatches.Add(k);
                    }
                    else if (!k.Contains('.'))
                    {
                        // Include an unqualified column only if no other qualifier owns it.
                        bool belongsToAnother = false;
                        if (qualifiedByBase!.TryGetValue(k, out var qualifiedKeysForK))
                        {
                            foreach (var qk in qualifiedKeysForK)
                            {
                                if (!qk.StartsWith(qualifier + ".", StringComparison.OrdinalIgnoreCase))
                                {
                                    belongsToAnother = true;
                                    break;
                                }
                            }
                        }
                        if (!belongsToAnother)
                            weakMatches.Add(k);
                    }
                }
                else
                {
                    if (!k.Contains('.'))
                        strongMatches.Add(k); // Exact unqualified match
                    else
                        weakMatches.Add(k);   // Weak: bare "ID" matches qualified "#A.ID"
                }
            }

            var finalMatches = strongMatches.Count > 0 ? strongMatches : weakMatches;

            if (finalMatches.Count > 1) return MatchResult.Ambiguous(finalMatches);
            if (finalMatches.Count == 1) return MatchResult.Resolved(finalMatches[0]);
            return MatchResult.NoMatch;
        }
    }

    /// <summary>Evaluates an expression against a row context. The result is one value, so a table is an error.</summary>
    public ValueTask<object?> Evaluate(Expression? expr, Row context, bool decryptSensitive = false)
    {
        var result = EvaluateInternal(expr, context, decryptSensitive);
        if (expr is null or LiteralExpression or IdentifierExpression or VariableExpression or ParameterExpression) return result;
        return result.IsCompletedSuccessfully ? new ValueTask<object?>(OneValue(result.Result, expr)) : OneValueAsync(result, expr);
    }

    /// <summary>Evaluates an expression where a table is allowed: a variable, or what a function returns.</summary>
    public ValueTask<object?> EvaluateValueOrTable(Expression? expr, Row context, bool decryptSensitive = false)
        => EvaluateInternal(expr, context, decryptSensitive);

    private static async ValueTask<object?> OneValueAsync(ValueTask<object?> result, Expression expr) => OneValue(await result, expr);

    // COMPAT_BREAK: 0.24.0 — the value was the text 'ETL_SQL.Data.DataTable' (#379).
    private static object? OneValue(object? value, Expression? expr) => value is DataTable
        ? throw new ExecutionException(expr is FunctionCallExpression call
            ? $"{call.FunctionName.ToUpperInvariant()} returns a table, so it can't be used as a value. Use it in FROM or CROSS APPLY."
            : "A table can't be used as a value. Use it in FROM or CROSS APPLY.", null, expr?.Line ?? 0, expr?.Column ?? 0)
        : value;

    /// <summary>Evaluates an expression as an asynchronous stream of rows.</summary>
    public async IAsyncEnumerable<Row> EvaluateStream(Expression? expr, Row context)
    {
        if (expr == null) yield break;

        if (expr is SubqueryExpression subq)
        {
            // try/finally: a consumer that stops early (FOREACH ... BREAK) or throws disposes the
            // iterator, and the outer-row frame must still come off the stack.
            _context.OuterRowStack.Push(context);
            try
            {
                var aliases = StarSource.DirectoryAliases(subq.Query, _context);
                await foreach (var batch in _context.ExecuteQuery(subq.Query))
                {
                    aliases?.CopyAliasesTo(batch.Schema);
                    foreach (var row in batch.Rows) yield return row;
                }
            }
            finally
            {
                _context.OuterRowStack.Pop();
            }
            yield break;
        }

        if (expr is VariableExpression v)
        {
            var stored = v.Name.Equals("@@RESULTSETS", StringComparison.OrdinalIgnoreCase)
                ? SystemVariableProvider.LatestRowsets(_context).ToArray()
                : EvaluateVariable(v);
            var isProtected = stored is ProtectedValue;
            var val = ProtectedValue.Reveal(stored, RevealCapability.Computation);
            if (val is DataTable dt)
            {
                foreach (var row in dt.Rows) yield return row;
            }
            else if (val is System.Collections.IEnumerable list && val is not string)
            {
                foreach (var item in list)
                {
                    if (item is Row r) yield return r;
                    else if (item is DataTable dtItem) foreach (var dtr in dtItem.Rows) yield return dtr;
                    else yield return new Row(_scalarSchema, new[] { isProtected ? ProtectedValue.Protect(item) : item });
                }
            }
            else if (val != null)
            {
                yield return new Row(_scalarSchema, new[] { stored });
            }
            yield break;
        }

        if (expr is IdentifierExpression id)
        {
            if (_context.Connections.TryGetValue(id.Name, out var source))
            {
                var sql = new SelectStatement(
                    new List<SelectColumn> { new SelectColumn(new IdentifierExpression("*")) },
                    null,
                    new TableReference(id.Name),
                    new List<JoinClause>(),
                    null
                );

                await foreach (var batch in _context.ExecuteQuery(sql))
                {
                    // The implicit SELECT * for FOREACH rebuilds the row schema.
                    var aliases = (source as InMemoryDataSource)?.SourceAliases ?? StarSource.DirectoryAliases(sql, _context);
                    aliases?.CopyAliasesTo(batch.Schema);
                    foreach (var row in batch.Rows) yield return row;
                }
                yield break;
            }
        }

        var single = await EvaluateInternal(expr, context);
        var singleProtected = single is ProtectedValue;
        var singleVal = ProtectedValue.Reveal(single, RevealCapability.Computation);
        if (singleVal is DataTable dt2)
        {
            foreach (var row in dt2.Rows) yield return row;
        }
        else if (singleVal is System.Collections.IEnumerable list2 && singleVal is not string)
        {
            foreach (var item in list2)
            {
                if (item is Row r) yield return r;
                else if (item is DataTable dtItem) foreach (var dtr in dtItem.Rows) yield return dtr;
                else yield return new Row(_scalarSchema, new[] { singleProtected ? ProtectedValue.Protect(item) : item });
            }
        }
        else if (singleVal != null)
        {
            yield return new Row(_scalarSchema, new[] { single });
        }
    }

    /// <summary>Internal recursive entry point for expression evaluation.</summary>
    public ValueTask<object?> EvaluateInternal(Expression? expr, Row context, bool decryptSensitive = false)
    {
        if (expr == null) return default;

        // Fast paths to avoid async state machine for primitives
        if (expr is not LiteralExpression and not IdentifierExpression) ETL_SQL.Core.Common.StackGuard.Check();
        if (expr is LiteralExpression lit)
        {
            if (lit.Value is string s)
            {
                if (s.StartsWith("__HEX_BLOB__", StringComparison.Ordinal))
                {
                    return new ValueTask<object?>(ParseHex(s.Substring(12)));
                }
                // A sealed literal is a protected value, so what it decrypts to is one too.
                if (decryptSensitive && ETL_SQL.Common.CryptoUtils.IsEncrypted(s))
                    return new ValueTask<object?>(ProtectedValue.Protect(_context.DecryptValue(s)));
                return new ValueTask<object?>(s.Contains("${") ? InterpolateStringVariables(s, decryptSensitive) : s);
            }
            return new ValueTask<object?>(lit.Value);
        }

        if (expr is IdentifierExpression id)
            return EvaluateIdentifier(id, context);

        if (expr is VariableExpression v)
            return new ValueTask<object?>(EvaluateVariable(v));

        if (expr is ParameterExpression p)
            return new ValueTask<object?>(EvaluateParameter(p));

        return EvaluateInternalAsync(expr, context, decryptSensitive);
    }

    private async ValueTask<object?> EvaluateInternalAsync(Expression expr, Row context, bool decryptSensitive)
    {
        var scope = new ProtectionScope(decryptSensitive);
        try
        {
            return scope.Close(await EvaluateCompound(expr, context, scope));
        }
        catch (Exception ex) when (scope.MustReplace(ex))
        {
            throw ProtectedValueException.Failed(ex);
        }
    }

    /// <summary>An operand's real value. The scope remembers that it was protected.</summary>
    private async ValueTask<object?> Operand(Expression? expr, Row context, ProtectionScope scope)
        => OneValue(scope.Open(await EvaluateInternal(expr, context, scope.OpenSealed)), expr);

    private async ValueTask<object?> EvaluateCompound(Expression expr, Row context, ProtectionScope scope)
    {
        return expr switch
        {
            MemberAccessExpression ma => await EvaluateMemberAccess(ma, context, scope),
            BinaryExpression bin => await EvaluateBinary(bin, context, scope),
            LikeExpression like => await EvaluateLikeExpr(like, context, scope),
            IsNullExpression isNull => await EvaluateIsNull(isNull, context, scope),
            IsDistinctFromExpression idf => await EvaluateIsDistinctFrom(idf, context, scope),
            CaseExpression c => await EvaluateCase(c, context, scope),
            InExpression inExp => await EvaluateIn(inExp, context, scope),
            BetweenExpression bet => await EvaluateBetween(bet, context, scope),
            ExistsExpression ex => await EvaluateExists(ex, context),
            ListExpression listExpr => await EvaluateList(listExpr, context, scope),
            AtTimeZoneExpression atTz => await EvaluateAtTimeZone(atTz, context, scope),
            SubstringExpression sub => await EvaluateSubstring(sub, context, scope),
            PositionExpression pos => await EvaluatePosition(pos, context, scope),
            ExtractExpression ext => await EvaluateExtract(ext, context, scope),
            OverlayExpression ovl => await EvaluateOverlay(ovl, context, scope),
            TrimExpression trim => await EvaluateTrim(trim, context, scope),
            FunctionCallExpression f => await EvaluateFunction(f, context, scope),
            SubqueryExpression subq => await EvaluateSubquery(subq, context),
            UnaryExpression un => await EvaluateUnary(un, context, scope),
            _ => null
        };
    }

    private async ValueTask<object?> EvaluateUnary(UnaryExpression un, Row context, ProtectionScope scope)
    {
        if (un.Operator == TokenType.NOT)
        {
            var inner = await Operand(un.Expression, context, scope);
            if (inner == null || inner == DBNull.Value) return null;
            if (inner is bool b) return (object?)!b;
            try { return (object?)!Convert.ToBoolean(inner); } catch { return null; }
        }
        if (un.Operator == TokenType.MINUS)
        {
            var inner = await Operand(un.Expression, context, scope);
            if (inner == null || inner == DBNull.Value) return null;
            try
            {
                // 0 - x, because -x of zero is -0.
                if (inner is double wide) return 0d - wide;
                if (inner is float narrow) return 0f - narrow;
                return -NumberText.ToDecimal(inner);
            }
            catch
            {
                return null;
            }
        }
        if (un.Operator == TokenType.PLUS)
        {
            var inner = await Operand(un.Expression, context, scope);
            if (inner == null || inner == DBNull.Value) return null;
            try
            {
                return NumericResult.IsFloat(inner) ? inner : NumberText.ToDecimal(inner);
            }
            catch
            {
                return inner;
            }
        }
        return null;
    }

    /// <summary>Evaluates an IN expression (list or subquery).</summary>
    private async ValueTask<object?> EvaluateIn(InExpression inExp, Row context, ProtectionScope scope)
    {
        var l = await Operand(inExp.Left, context, scope);
        bool hasElements = false;
        bool found = false;
        bool hasNullRight = false;

        if (inExp.Right is SubqueryExpression subq)
        {
            // IN compares against the first projected value, so a second column was silently
            // ignored. `*` is left alone: its width is not known here.
            if (GetExplicitMultiColumnCount(subq.Query) is int columnCount)
                throw new ExecutionException($"A subquery used with IN must return one column; this one returns {columnCount}.");

            // Use cached stream evaluation for subqueries in IN clauses
            await foreach (var streamed in EvaluateStreamSubquery(subq, context))
            {
                var rowVal = scope.Open(streamed);
                hasElements = true;
                if (rowVal.IsNull())
                {
                    hasNullRight = true;
                }
                else if (!l.IsNull())
                {
                    var same = AreEqual(l, rowVal);
                    if (same == true) { found = true; break; }
                    hasNullRight |= same == null;
                }
            }
        }
        else if (inExp.Right is ListExpression list)
        {
            foreach (var item in list.Items)
            {
                var itemVal = await Operand(item, context, scope);
                // IN ([1, 3]) looks at the items, as IN (@list) does (#387).
                if (list.Items.Count == 1 && ListValue.Of(itemVal) is { } items && ListValue.Of(l) == null)
                {
                    foreach (var listed in items)
                    {
                        hasElements = true;
                        var same = l.IsNull() || listed.IsNull() ? null : AreEqual(l, scope.Open(listed));
                        if (same == true) { found = true; break; }
                        hasNullRight |= same == null;
                    }
                    break;
                }
                hasElements = true;
                if (itemVal.IsNull())
                {
                    hasNullRight = true;
                }
                else if (!l.IsNull())
                {
                    var same = AreEqual(l, itemVal);
                    if (same == true) { found = true; break; }
                    hasNullRight |= same == null;
                }
            }
        }
        else
        {
            var rightVal = await Operand(inExp.Right, context, scope);
            if (rightVal is System.Collections.IEnumerable listVal && !(rightVal is string))
            {
                foreach (var listed in listVal)
                {
                    var item = scope.Open(listed);
                    hasElements = true;
                    if (item.IsNull())
                    {
                        hasNullRight = true;
                    }
                    else if (!l.IsNull())
                    {
                        var same = AreEqual(l, item);
                        if (same == true) { found = true; break; }
                        hasNullRight |= same == null;
                    }
                }
            }
            else
            {
                hasElements = true;
                if (rightVal.IsNull())
                {
                    hasNullRight = true;
                }
                else if (!l.IsNull())
                {
                    var same = AreEqual(l, rightVal);
                    found = same == true;
                    hasNullRight |= same == null;
                }
            }
        }

        if (!hasElements)
        {
            return inExp.IsNot ? true : false;
        }

        if (found)
        {
            return inExp.IsNot ? false : true;
        }

        if (l.IsNull() || hasNullRight)
        {
            return null;
        }

        return inExp.IsNot ? true : false;
    }

    private async ValueTask<object?> EvaluateBetween(BetweenExpression bet, Row context, ProtectionScope scope)
    {
        var val = await Operand(bet.Left, context, scope);
        if (val.IsNull()) return null;

        var start = await Operand(bet.Start, context, scope);
        var end = await Operand(bet.End, context, scope);

        // Three-valued logic for: val >= start AND val <= end
        bool? leftCond = null;
        if (!start.IsNull())
        {
            leftCond = CompareConstants(val, start) >= 0;
        }

        bool? rightCond = null;
        if (!end.IsNull())
        {
            rightCond = CompareConstants(val, end) <= 0;
        }

        // Evaluate leftCond AND rightCond in three-valued logic
        bool? isBetween;
        if (leftCond == false || rightCond == false)
        {
            isBetween = false;
        }
        else if (leftCond == null || rightCond == null)
        {
            isBetween = null;
        }
        else
        {
            isBetween = true;
        }

        if (isBetween == null) return null;

        bool finalResult = isBetween.Value;
        return bet.IsNot ? !finalResult : finalResult;
    }


    /// <summary>Evaluates an EXISTS clause.</summary>
    private async ValueTask<object?> EvaluateExists(ExistsExpression ex, Row context)
    {
        if (ex.Subquery is SelectStatement or SetOperationStatement)
        {
            bool found = await EvaluateExistsSubquery(ex.Subquery, context);
            return ex.IsNot ? !found : found;
        }
        throw new ExecutionException("EXISTS subquery must be a query statement.");
    }

    /// <summary>Evaluates a list of expressions.</summary>
    private async ValueTask<object?> EvaluateList(ListExpression listExpr, Row context, ProtectionScope scope)
    {
        var result = new List<object?>();
        foreach (var item in listExpr.Items) result.Add(await Operand(item, context, scope));
        return new ListValue(result);
    }

    /// <summary>Evaluates a scalar or aggregate function call.</summary>
    private async ValueTask<object?> EvaluateFunction(FunctionCallExpression f, Row context, ProtectionScope scope)
    {
        Engines.AggregateEngine.RefuseUselessFilter(f);
        if (f.Window != null)
        {
            var keys = GetFunctionLookupKeys(f);
            return context.HasColumn(keys.WindowKey) ? context[keys.WindowKey] : null;
        }

        // Check for pre-calculated aggregate results (used in HAVING clause)
        var aggregateKey = GetFunctionLookupKeys(f).AggregateKey;
        if (context != null && context.TryGetValue(aggregateKey, out var aggVal)) return aggVal;

        var fn = f.FunctionName.ToUpperInvariant();

        if (fn is "PREV" or "NEXT" && context is MatchRecognizeRow || fn == "PREV")
        {
            if (context is MatchRecognizeRow mrRow)
            {
                int offset = 1;
                if (f.Arguments.Count > 1)
                {
                    var offsetVal = await Operand(f.Arguments[1], context, scope);
                    offset = Convert.ToInt32(offsetVal);
                }
                int prevIndex = fn == "PREV" ? mrRow.Index - offset : mrRow.Index + offset;
                if (prevIndex >= 0 && prevIndex < mrRow.Rows.Count)
                {
                    var prefixedPrevRow = new MatchRecognizeRow(mrRow.Rows, prevIndex, mrRow.Variable);
                    return await Operand(f.Arguments[0], prefixedPrevRow, scope);
                }
                return null;
            }
            return null;
        }

        // ANSI String length aliases
        if (fn == "CHARACTER_LENGTH" || fn == "CHAR_LENGTH" || fn == "OCTET_LENGTH")
        {
            var val = await Operand(f.Arguments.FirstOrDefault(), context ?? Row.Empty, scope);
            if (val.IsNull()) return null;
            var s = val!.ToString() ?? "";
            return fn == "OCTET_LENGTH" ? System.Text.Encoding.UTF8.GetByteCount(s) : Characters.Count(s);
        }

        if (fn == "SYSDATE" || fn == "GETDATE" || fn == "CURRENT_TIMESTAMP") return DateTime.Now;
        if (fn == "CURRENT_DATE") return DateOnly.FromDateTime(DateTime.Today);
        if (fn == "CURRENT_TIME") return DateTime.Now.TimeOfDay;

        if (IsLazy(fn, f.Arguments.Count) && _context.FunctionRegistry.IsRegistered(fn))
            return await EvaluateLazily(fn, f.Arguments, context ?? Row.Empty, scope);

        var args = new List<object?>(f.Arguments.Count);
        var carried = new List<object?>(f.Arguments.Count);
        for (int i = 0; i < f.Arguments.Count; i++)
        {
            var arg = f.Arguments[i];
            if (i == 0 && (fn == "DATEPART" || fn == "DATEDIFF" || fn == "DATENAME" || fn == "DATEADD" || fn == "DATE_TRUNC" || fn == "DATETRUNC" || fn == "DATE_PART") && arg is IdentifierExpression idArg)
            {
                args.Add(idArg.Name);
                carried.Add(idArg.Name);
            }
            else
            {
                var value = await EvaluateInternal(arg, context ?? Row.Empty, scope.OpenSealed);
                carried.Add(value);
                var opened = scope.Open(value);
                // UNNEST and FLATTEN read a table, and a function in the script may return its argument.
                if (opened is DataTable && fn is not ("UNNEST" or "FLATTEN") && _context.FunctionRegistry.IsRegistered(fn)) OneValue(opened, arg);
                args.Add(opened);
            }
        }

        if (_context.FunctionRegistry.IsRegistered(fn))
        {
            return await _context.FunctionRegistry.ExecuteAsync(fn, args, _context);
        }

        // Safeguard: Do not route recognized aggregates to ProcedureExecutor
        var aggregateEngine = new Engines.AggregateEngine(_context, _context.Logger);
        if (aggregateEngine.IsAggregate(f))
        {
            throw new ExecutionException($"Aggregate function '{fn}' could not be resolved. Ensure it is used in a SELECT clause with grouping, or check if the query should have been pushed down.");
        }

        // The body of a user-defined function is script code, so it gets the protected arguments
        // themselves: a PRINT inside it must mask them too.
        return await _context.EvaluateUserDefinedFunction(f, carried, context ?? Row.Empty);
    }

    /// <summary>The functions that stop at the argument they return, as CASE does. Another number of arguments goes the normal way.</summary>
    private static bool IsLazy(string function, int arguments) => function switch
    {
        "COALESCE" => arguments > 0,
        "ISNULL" or "IFNULL" or "NVL" => arguments == 2,
        "NVL2" => arguments == 3,
        "DECODE" => arguments >= 3,
        _ => false
    };

    // All arguments were evaluated before, so COALESCE(63, 1/0) was an error (#471).
    private async ValueTask<object?> EvaluateLazily(string function, List<Expression> arguments, Row context, ProtectionScope scope)
    {
        var first = await Operand(arguments[0], context, scope);
        if (function == "NVL2") return await Operand(arguments[first.IsNull() ? 2 : 1], context, scope);
        if (function == "DECODE")
        {
            for (var i = 1; i < arguments.Count - 1; i += 2)
                if (EvaluationUtils.IsSoftEqual(first, await Operand(arguments[i], context, scope))) return await Operand(arguments[i + 1], context, scope);
            return arguments.Count % 2 == 0 ? await Operand(arguments[^1], context, scope) : null;
        }
        for (var i = 1; i < arguments.Count && first.IsNull(); i++) first = await Operand(arguments[i], context, scope);
        return first;
    }

    private FunctionLookupKeys GetFunctionLookupKeys(FunctionCallExpression f)
    {
        return _functionKeyCache.GetOrAdd(f, static expr =>
        {
            var normalized = expr.ToSql().ToUpperInvariant();
            return new FunctionLookupKeys($"WINDOW_{normalized}", $"AGG_{normalized}");
        });
    }

    private async ValueTask<object?> EvaluateAtTimeZone(AtTimeZoneExpression atTz, Row context, ProtectionScope scope)
    {
        var val = await Operand(atTz.Left, context, scope);
        var zone = await Operand(atTz.TimeZone, context, scope);
        if (val is null or DBNull || zone is null or DBNull) return null;

        DateTimeOffset dto;
        if (val is DateTimeOffset valDto)
        {
            dto = valDto;
        }
        else if (val is DateTime valDt)
        {
            var dt = valDt;
            if (dt.Kind == DateTimeKind.Unspecified)
            {
                dt = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            }
            dto = new DateTimeOffset(dt);
        }
        else if (val is DateOnly valDateOnly)
        {
            dto = new DateTimeOffset(DateTime.SpecifyKind(valDateOnly.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc));
        }
        else if (val is string text && DateTime.TryParse(
                     text,
                     System.Globalization.CultureInfo.InvariantCulture,
                     System.Globalization.DateTimeStyles.AssumeUniversal
                     | System.Globalization.DateTimeStyles.AdjustToUniversal,
                     out var parsedUtc))
        {
            dto = new DateTimeOffset(DateTime.SpecifyKind(parsedUtc, DateTimeKind.Utc));
        }
        else if (EvaluationUtils.TryToDateTimeOffset(val, out var parsedDto))
        {
            dto = parsedDto;
        }
        else
        {
            // COMPAT_BREAK: 0.24 — the value was returned unchanged (#431). It can be protected, so the message does not show it.
            throw new ExecutionException("AT TIME ZONE needs a date and time. The value is not one.", null, atTz.Line, atTz.Column);
        }

        try
        {
            var tzInfo = RelDateResolver.FindTimeZone(zone.ToString() ?? "UTC");
            return TimeZoneInfo.ConvertTime(dto, tzInfo);
        }
        catch (TimeZoneNotFoundException ex)
        {
            throw new ExecutionException($"Unknown time zone '{zone}'.", ex);
        }
        catch (InvalidTimeZoneException ex)
        {
            throw new ExecutionException($"Invalid time zone configuration for '{zone}'.", ex);
        }
    }

    private OuterReads OuterReadsOf(Statement query) =>
        _outerRefCache.GetOrAdd(query, static statement => new OuterReads(new SubqueryAnalyzer().GetOuterReferences(statement)));

    /// <summary>
    /// The key holds the outer values that the subquery can read. The text of a subquery does not show whether a column
    /// without a prefix is an outer column, so a run adds the names it read (#362). A run is decided by the values it
    /// read, so an answer is right for each row that has the same values for the same names.
    /// </summary>
    private SubqueryCacheKey BuildSubqueryCacheKey(Statement query, Row context, SubqueryResultType resultType)
    {
        var known = OuterReadsOf(query).Names;
        List<string>? found = null; // only when a known name is not in scope
        var values = new List<object?>(known.Count);
        _context.OuterRowStack.Push(context);
        try
        {
            foreach (var name in known)
            {
                if (!TryResolveIdentifier(name, null, out var value))
                {
                    found ??= known.Take(values.Count).ToList();
                    continue;
                }
                found?.Add(name);
                values.Add(value);
            }
        }
        finally
        {
            _context.OuterRowStack.Pop();
        }

        var capture = values.Count == 0 && _context.CteScopeId == 0 ? null : new SubqueryCapture(_context.CteScopeId, found ?? (IReadOnlyList<string>)known, values);
        return new SubqueryCacheKey(query, new CompoundKey(values.ToArray()), resultType, capture);
    }

    private OuterReads.Frame EnterSubquery(Row context)
    {
        var frame = new OuterReads.Frame(_context.OuterRowStack.Count);
        lock (_outerReadFrames) _outerReadFrames.Add(frame);
        _context.OuterRowStack.Push(context);
        return frame;
    }

    private void LeaveSubquery(OuterReads.Frame frame, Statement query)
    {
        _context.OuterRowStack.Pop();
        lock (_outerReadFrames) _outerReadFrames.Remove(frame);
        OuterReadsOf(query).Add(frame.Names);
    }

    private static int? GetExplicitMultiColumnCount(Statement query) => query switch
    {
        SelectStatement sel when sel.Columns.Count > 1 && !sel.Columns.Any(IsStarColumn) => sel.Columns.Count,
        SetOperationStatement setOp => GetExplicitMultiColumnCount(setOp.Left) ?? GetExplicitMultiColumnCount(setOp.Right),
        _ => null
    };

    private static bool HasAnyStarColumn(Statement query) => query switch
    {
        SelectStatement sel => sel.Columns.Any(IsStarColumn),
        SetOperationStatement setOp => HasAnyStarColumn(setOp.Left) || HasAnyStarColumn(setOp.Right),
        _ => false
    };

    /// <summary>Evaluates a scalar subquery.</summary>
    private async ValueTask<object?> EvaluateSubquery(SubqueryExpression subq, Row context)
    {
        object? result = null;
        var found = false;
        var cacheKey = BuildSubqueryCacheKey(subq.Query, context, SubqueryResultType.Scalar);

        if (_context.SubqueryCache.TryGetValue(cacheKey, out var cachedResult))
        {
            _context.Telemetry.SubqueryCacheHits++;
            return cachedResult!.ScalarValue;
        }

        _context.Telemetry.SubqueryCacheMisses++;

        var frame = EnterSubquery(context);
        try
        {
            await foreach (var batch in _context.ExecuteQuery(subq.Query))
            {
                if (batch.Rows.Count == 0 || batch.ColumnNames.Count == 0) continue;
                // COMPAT_BREAK: 0.24 — the first row and the first column were used (#423).
                if (batch.ColumnNames.Count > 1)
                    throw new ExecutionException("A subquery that is used as one value returned more than one column.");
                if (found || batch.Rows.Count > 1)
                    throw new ExecutionException("A subquery that is used as one value returned more than one row. Use an aggregate such as MAX, or TOP 1 with ORDER BY.");
                result = batch.Rows[0][0];
                found = true;
            }
        }
        finally
        {
            LeaveSubquery(frame, subq.Query);
        }

        await _context.SubqueryCache.SetAsync(BuildSubqueryCacheKey(subq.Query, context, SubqueryResultType.Scalar), new SubqueryResult(result));
        return result;
    }

    private static bool IsStarColumn(SelectColumn column) =>
        column.Expression is IdentifierExpression { Name: var name } && (name == "*" || name.EndsWith(".*", StringComparison.Ordinal));

    private async IAsyncEnumerable<object?> EvaluateStreamSubquery(SubqueryExpression subq, Row context)
    {
        var query = subq.Query;
        var cacheKey = BuildSubqueryCacheKey(query, context, SubqueryResultType.Stream);

        if (_context.SubqueryCache.TryGetValue(cacheKey, out var cachedResult))
        {
            _context.Telemetry.SubqueryCacheHits++;
            if (cachedResult!.InSet != null)
            {
                foreach (var val in cachedResult.InSet) yield return val;
            }
            else if (cachedResult.StreamData != null)
            {
                await foreach (var batch in cachedResult.StreamData.ReadBatches())
                {
                    foreach (var row in batch.Rows) yield return row[0];
                }
            }
            yield break;
        }

        _context.Telemetry.SubqueryCacheMisses++;

        // Materialize or spill fully before yielding so the cache is populated.
        // IN only needs the first projected value, so spilled cache rows use a
        // compact single-column schema instead of copying the full subquery row.
        long rowCount = 0;
        var inSet = new HashSet<object?>(CanonicalEqualityComparer.Instance);
        InMemoryDataSource? spillStore = null;
        DataTable? spillBatch = null;
        var spillSchema = new TableSchema(new[] { "Value" });

        async Task AddSpillValueAsync(object? value)
        {
            if (spillStore == null)
                throw new InvalidOperationException("Subquery spill store has not been initialized.");

            spillBatch ??= new DataTable { Schema = spillSchema };
            await spillBatch.AddRowAsync(new Row(spillSchema, new[] { value }));

            if (spillBatch.Rows.Count >= _context.EffectiveBatchSize)
            {
                await MutationGuard.WriteWorkTable(spillStore, AsyncEnumerable.ToAsyncEnumerable(new[] { spillBatch }), append: true);
                spillBatch = null;
            }
        }

        async Task FlushSpillBatchAsync()
        {
            if (spillStore != null && spillBatch != null && spillBatch.Rows.Count > 0)
            {
                await MutationGuard.WriteWorkTable(spillStore, AsyncEnumerable.ToAsyncEnumerable(new[] { spillBatch }), append: true);
                spillBatch = null;
            }
        }

        var frame = EnterSubquery(context);
        try
        {
            await foreach (var batch in _context.ExecuteQuery(subq.Query))
            {
                foreach (var row in batch.Rows)
                {
                    rowCount++;
                    // `SELECT *` has no width until it runs; the explicit lists are checked before.
                    if (rowCount == 1 && row.Schema?.ColumnCount > 1 && HasAnyStarColumn(query))
                        throw new ExecutionException($"A subquery used with {(subq.Quantifier == SubqueryQuantifier.None ? "IN" : "ANY or ALL")} must return one column; this one returns {row.Schema.ColumnCount}.");
                    var val = row.Schema?.ColumnCount > 0 ? row[0] : null;

                    if (spillStore != null)
                    {
                        await AddSpillValueAsync(val);
                    }
                    else if (rowCount > _context.SubquerySpillThresholdRows)
                    {
                        _context.Telemetry.SubquerySpillCount++;
                        spillStore = new InMemoryDataSource();
                        spillStore.SetSchema(new[] { new ColumnDefinition("Value", "VARIANT", false) });

                        foreach (var existing in inSet!) await AddSpillValueAsync(existing);
                        await AddSpillValueAsync(val);
                        inSet = null;
                    }
                    else
                    {
                        inSet!.Add(val);
                    }
                }
            }
        }
        finally
        {
            LeaveSubquery(frame, query);
        }

        // Cache is now guaranteed to be populated
        SubqueryResult finalResult;
        if (spillStore != null)
        {
            await FlushSpillBatchAsync();
            finalResult = new SubqueryResult(spillStore);
            await _context.SubqueryCache.SetAsync(BuildSubqueryCacheKey(query, context, SubqueryResultType.Stream), finalResult);
            await foreach (var batch in spillStore.ReadBatches())
            {
                foreach (var row in batch.Rows) yield return row[0];
            }
        }
        else
        {
            finalResult = new SubqueryResult(inSet ?? new HashSet<object?>());
            await _context.SubqueryCache.SetAsync(BuildSubqueryCacheKey(query, context, SubqueryResultType.Stream), finalResult);
            foreach (var val in finalResult.InSet!) yield return val;
        }
    }

    private async Task<bool> EvaluateExistsSubquery(Statement query, Row context)
    {
        var cacheKey = BuildSubqueryCacheKey(query, context, SubqueryResultType.Exists);

        if (_context.SubqueryCache.TryGetValue(cacheKey, out var cachedResult))
        {
            _context.Telemetry.SubqueryCacheHits++;
            return (cachedResult!.ScalarValue is bool b && b);
        }

        _context.Telemetry.SubqueryCacheMisses++;
        bool found = false;

        var frame = EnterSubquery(context);
        try
        {
            await foreach (var batch in _context.ExecuteQuery(query))
            {
                if (batch.Rows.Count > 0)
                {
                    found = true;
                    break;
                }
            }
        }
        finally
        {
            LeaveSubquery(frame, query);
        }

        await _context.SubqueryCache.SetAsync(BuildSubqueryCacheKey(query, context, SubqueryResultType.Exists), new SubqueryResult(found));
        return found;
    }

    /// <summary>Checks for soft equality between two objects.</summary>
    public bool IsSoftEqual(object? a, object? b) => EvaluationUtils.IsSoftEqual(a, b, _logger, _context.CaseSensitiveComparison);

    /// <summary>Whether two values that are not NULL are equal, or null when a NULL item in a list leaves that open.</summary>
    private bool? AreEqual(object? a, object? b) =>
        ListValue.Of(a) is { } left && ListValue.Of(b) is { } right ? ListValue.AreEqual(left, right, IsSoftEqual) : IsSoftEqual(a, b);

    /// <summary>Compares two lists as a condition does: a NULL item can make the answer unknown.</summary>
    private bool CompareLists(TokenType op, ListValue left, ListValue right, out object? answer)
    {
        var equal = op is TokenType.EQUALS or TokenType.NOT_EQUALS ? ListValue.AreEqual(left, right, IsSoftEqual) : null;
        var order = op is TokenType.GREATER_THAN or TokenType.LESS_THAN or TokenType.GREATER_EQUALS or TokenType.LESS_EQUALS
            ? ListValue.Compare(left, right, CompareConstants, nullIsUnknown: true) : null;
        bool? result = op switch
        {
            TokenType.EQUALS => equal,
            TokenType.NOT_EQUALS => !equal,
            TokenType.GREATER_THAN => order > 0,
            TokenType.LESS_THAN => order < 0,
            TokenType.GREATER_EQUALS => order >= 0,
            TokenType.LESS_EQUALS => order <= 0,
            _ => null
        };
        if (order == null && equal == null) result = null;
        answer = result;
        return op is TokenType.EQUALS or TokenType.NOT_EQUALS or TokenType.GREATER_THAN or TokenType.LESS_THAN
            or TokenType.GREATER_EQUALS or TokenType.LESS_EQUALS;
    }

    /// <summary>Compares two values for ordering.</summary>
    public int CompareConstants(object? a, object? b) => EvaluationUtils.CompareConstants(a, b, _context.CaseSensitiveComparison);

    /// <summary>Performs mathematical operations between two objects.</summary>
    public object? MathOp(object? a, object? b, TokenType op) => EvaluationUtils.MathOp(a, b, op switch { TokenType.PLUS => "+", TokenType.MINUS => "-", TokenType.STAR => "*", TokenType.SLASH => "/", TokenType.MODULO => "%", _ => "" });

    /// <summary>Evaluates a LIKE pattern match.</summary>
    public bool EvaluateLike(object? input, object? pattern, string? escapeChar = null, bool ignoreCase = false) =>
        EvaluationUtils.EvaluateLike(input, pattern, escapeChar, _context.CaseSensitiveComparison && !ignoreCase, _context.CancellationToken);

    /// <summary>Casts a value to a specific data type.</summary>
    public object? CastToType(object? value, string type) => ProtectedValue.Lift(value, v => EvaluationUtils.CastToType(v, type));

    /// <summary>Evaluates a variable reference (@var or #temp).</summary>
    private object? EvaluateVariable(VariableExpression v)
    {
        if (v.Name.Equals("@@TRANCOUNT", StringComparison.OrdinalIgnoreCase)) return _context.TranCount;
        if (v.Name.Equals("@@RESULTSETS", StringComparison.OrdinalIgnoreCase)) return SystemVariableProvider.Resolve(v.Name, _context);
        if (v.Name.Equals("@@VERSION", StringComparison.OrdinalIgnoreCase)) return LanguageMetadata.GetFullVersionString();
        if (v.Name.Equals("@@ROWCOUNT", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.LastStatementRowsProcessed;
        if (v.Name.Equals("@@ERROR", StringComparison.OrdinalIgnoreCase)) return _context.PreviousErrorNumber;
        if (v.Name.Equals("@@TOTAL_SPILLED_BYTES", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.TotalSpilledBytes;
        if (v.Name.Equals("@@PARTITIONS_COUNT", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.PartitionsCount;
        if (v.Name.Equals("@@AGGREGATE_GROUPS_COUNT", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.AggregateGroupsCount;
        if (v.Name.Equals("@@AGGREGATE_EXPANSION_RATIO", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.AggregateExpansionRatio;
        if (v.Name.Equals("@@LAST_EXEC_MS", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.LastExecutionTimeMs;
        if (v.Name.Equals("@@PEAK_MEMORY_MB", StringComparison.OrdinalIgnoreCase)) return Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024);
        if (v.Name.Equals("@@SUBQUERY_CACHE_HITS", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.SubqueryCacheHits;
        if (v.Name.Equals("@@SUBQUERY_CACHE_MISSES", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.SubqueryCacheMisses;
        if (v.Name.Equals("@@SORT_SPILLS", StringComparison.OrdinalIgnoreCase)) return (long)_context.Telemetry.SortSpillCount;
        if (v.Name.Equals("@@FETCH_STATUS", StringComparison.OrdinalIgnoreCase)) return _context.Telemetry.FetchStatus;

        // Identity variables (row-level security). Null when no identity is injected — a valid
        // fail-closed value, so these must resolve here and never fall through to "Undeclared".
        if (v.Name.Equals("@@CURRENT_USER", StringComparison.OrdinalIgnoreCase)) return _context.ExecutionIdentity?.EffectiveUser;
        if (v.Name.Equals("@@CURRENT_USER_ID", StringComparison.OrdinalIgnoreCase)) return _context.ExecutionIdentity?.EffectiveUserId;
        if (v.Name.Equals("@@REAL_USER", StringComparison.OrdinalIgnoreCase)) return _context.ExecutionIdentity?.RealUser;
        if (v.Name.Equals("@@IS_ADMIN", StringComparison.OrdinalIgnoreCase)) return _context.ExecutionIdentity?.IsAdmin ?? false;

        if (!_context.VarContext.ContainsVariable(v.Name))
            throw EvaluationUtils.UnknownVariable(v.Name);

        var val = RelDateResolver.ResolveVariable(
            _context.VarContext, v.Name, _context.VarContext.GetVariable(v.Name), _context.WeekStartDay);

        return val;
    }

    /// <summary>
    /// Performs inline variable interpolation for string literals containing ${@var} or ${var}. The
    /// text is protected when any variable in it is, so <c>PRINT '${@pw}'</c> prints the mask.
    /// <paramref name="openSealed"/> also decrypts a protected variable that still holds <c>ENC:</c> text.
    /// </summary>
    private object? InterpolateStringVariables(string input, bool openSealed)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("${")) return input;

        var scope = new ProtectionScope();
        var text = _interpolationRegex.Replace(input, match =>
        {
            var varName = match.Groups[1].Value;
            if (!varName.StartsWith("@", StringComparison.Ordinal))
            {
                varName = "@" + varName;
            }

            if (!_context.VarContext.ContainsVariable(varName)) return match.Value;
            var carried = RelDateResolver.ResolveVariable(
                _context.VarContext, varName, _context.VarContext.GetVariable(varName), _context.WeekStartDay);
            var value = scope.Open(carried);
            if (openSealed && carried is ProtectedValue && value is string sealedText && ETL_SQL.Common.CryptoUtils.IsEncrypted(sealedText))
                return _context.DecryptValue(sealedText) ?? string.Empty;
            return value?.ToString() ?? string.Empty;
        });
        return scope.Close(text);
    }

    /// <summary>Evaluates a parameter reference (? or ?n).</summary>
    private object? EvaluateParameter(ParameterExpression p)
    {
        // First check if the index exists in the context's parameters
        if (p.Index.HasValue)
        {
            if (_context.Parameters != null && p.Index.Value <= _context.Parameters.Count)
            {
                return _context.Parameters[p.Index.Value - 1];
            }
            throw new ExecutionException($"Parameter index {p.Index} is out of range. Provided: {_context.Parameters?.Count ?? 0}");
        }

        // For standard '?', it's usually handled by the provider (e.g. MSSQL/Postgres)
        // But if evaluating in engine context, we might want to pop from a queue?
        // For now, we'll throw as it's ambiguous without a specific binding context
        throw new ExecutionException($"Positional parameter '?' is not supported in this evaluation context. Use indexed parameters (?1, ?2) instead.");
    }

    /// <summary>Evaluates a member access expression (e.g., row.Member or object.Property).</summary>
    private async ValueTask<object?> EvaluateMemberAccess(MemberAccessExpression ma, Row context, ProtectionScope scope)
    {
        var val = await Operand(ma.Expression, context, scope);
        if (val == null) return null;

        // Handle Row or IDictionary
        if (val is Row row)
        {
            // Try direct indexer (best for schema-backed columns)
            var r = row[ma.MemberName];
            if (r != null) return r;

            // Fallback: Check if it's explicitly null (HasColumn distinguishes null-stored vs missing)
            if (row.TryGetValue(ma.MemberName, out var dynamicVal)) return dynamicVal;

            return null;
        }
        if (val is IDictionary<string, object?> dict && dict.TryGetValue(ma.MemberName, out var dVal)) return dVal;

        if (val is MinMaxValue mm)
        {
            if (ma.MemberName.Equals("MIN", StringComparison.OrdinalIgnoreCase)) return mm.Min;
            if (ma.MemberName.Equals("MAX", StringComparison.OrdinalIgnoreCase)) return mm.Max;
        }

        // Handle reflection for properties/fields with caching
        var type = val.GetType();
        var member = _reflectionCache.GetOrAdd((type, ma.MemberName), key =>
        {
            var p = key.Item1.GetProperty(key.Item2, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (p != null) return p;
            return (MemberInfo?)key.Item1.GetField(key.Item2, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        });

        if (member is PropertyInfo prop) return prop.GetValue(val);
        if (member is FieldInfo field) return field.GetValue(val);

        return null;
    }

    /// <summary>Evaluates an identifier (column name or special variable).</summary>
    private async ValueTask<object?> EvaluateIdentifier(IdentifierExpression id, Row context)
    {
        if (TryResolveIdentifier(id.Name, context, out var val)) return val;

        // Docker Connection Strings
        if (id.Name.Contains(".CONNECTION_STRING", StringComparison.OrdinalIgnoreCase))
        {
            var alias = id.Name.Replace(".CONNECTION_STRING", "", StringComparison.OrdinalIgnoreCase);
            var connStr = _context.DockerManager.GetConnectionString(DockerScope.For(_context), alias);

            // Direct fallback for plain DOCKER.CONNECTION_STRING
            var isDocker = alias.Equals("DOCKER", StringComparison.OrdinalIgnoreCase);
            if (isDocker) connStr ??= _context.DockerManager.GetLastConnectionString(DockerScope.For(_context));
            if (connStr == "")
                throw new ConnectionNotSavedException($"the Docker container that {id.Name} names",
                    "this run has not started or attached to it; run USE DOCKER after the checkpoint label");
            if (connStr != null || isDocker) return connStr;
        }

        // Existing connections
        if (_context.Connections.ContainsKey(id.Name)) return id.Name;

        // Special identifiers
        if (id.Name.Equals("*", StringComparison.OrdinalIgnoreCase)) return "*";

        // Check function registry for no-arg functions (e.g. SYSDATE, NOW, CURRENT_DATE)
        if (_context.FunctionRegistry.IsRegistered(id.Name))
        {
            return OneValue(await _context.FunctionRegistry.ExecuteAsync(id.Name, new List<object?>(), _context), id);
        }

        // A variable that reached here is not declared. System variables answer by name.
        if (id.Name.StartsWith('@'))
        {
            if (SystemVariableProvider.IsSystemVariable(id.Name)) return SystemVariableProvider.Resolve(id.Name, _context);
            throw EvaluationUtils.UnknownVariable(id.Name);
        }

        // A row that may lack columns (an outer-join row with no match, a spilled row) reads NULL.
        if (context is { MayLackColumns: true }) return null;

        throw EvaluationUtils.UnknownName(id.Name, context, id.Line, id.Column);
    }

    /// <summary>Evaluates a binary operation (arithmetic or logical).</summary>
    private static readonly object BoxedTrue = true;
    private static readonly object BoxedFalse = false;
    private static object BoxBoolean(bool value) => value ? BoxedTrue : BoxedFalse;

    private async ValueTask<object?> EvaluateBinary(BinaryExpression bin, Row context, ProtectionScope scope)
    {
        if (bin.Operator == TokenType.AND)
        {
            var lVal = await Operand(bin.Left, context, scope);
            // IF L is FALSE, result is FALSE (Short-circuit)
            if (!lVal.IsNull() && !Convert.ToBoolean(lVal)) return false;

            var rVal = await Operand(bin.Right, context, scope);
            // IF R is FALSE, result is FALSE
            if (!rVal.IsNull() && !Convert.ToBoolean(rVal)) return false;

            // IF either is NULL, result is NULL (UNKNOWN)
            if (lVal.IsNull() || rVal.IsNull()) return null;

            // Both must be TRUE
            return true;
        }
        if (bin.Operator == TokenType.OR)
        {
            var lVal = await Operand(bin.Left, context, scope);
            // IF L is TRUE, result is TRUE (Short-circuit)
            if (!lVal.IsNull() && Convert.ToBoolean(lVal)) return true;

            var rVal = await Operand(bin.Right, context, scope);
            // IF R is TRUE, result is TRUE
            if (!rVal.IsNull() && Convert.ToBoolean(rVal)) return true;

            // IF either is NULL, result is NULL (UNKNOWN)
            if (lVal.IsNull() || rVal.IsNull()) return null;

            // Both must be FALSE
            return false;
        }

        if (bin.Right is SubqueryExpression { Quantifier: not SubqueryQuantifier.None } quantified)
            return await EvaluateQuantified(bin, quantified, context, scope);

        var leftVal = await Operand(bin.Left, context, scope);
        var rightVal = await Operand(bin.Right, context, scope);

        if (bin.Operator == TokenType.CONCAT)
        {
            if (leftVal.IsNull() || rightVal.IsNull()) return null;
            // Same text as CAST AS STRING, so a date or number concatenates alike on every host.
            var leftText = TypeConverter.ToInvariantText(leftVal) ?? "";
            var rightText = TypeConverter.ToInvariantText(rightVal) ?? "";
            _context.SecurityService.ValidateStringSize(
                (long)leftText.Length + rightText.Length,
                _context.MaxStringResultSize,
                _context.AllowLargeStringResults,
                _context.CurrentScriptPath);
            return leftText + rightText;
        }

        return ApplyOperator(bin, leftVal, rightVal);
    }

    /// <summary>
    /// <c>x &gt; ANY (SELECT ...)</c> is true when one comparison is true, and <c>x &gt; ALL (SELECT ...)</c> is false when one
    /// is false. Without such a value the answer is NULL if a comparison was NULL.
    /// </summary>
    private async ValueTask<object?> EvaluateQuantified(BinaryExpression bin, SubqueryExpression subquery, Row context, ProtectionScope scope)
    {
        if (GetExplicitMultiColumnCount(subquery.Query) is int columnCount)
            throw new ExecutionException($"A subquery used with ANY or ALL must return one column; this one returns {columnCount}.", null, subquery.Line, subquery.Column);

        var left = await Operand(bin.Left, context, scope);
        bool all = subquery.Quantifier == SubqueryQuantifier.All;
        bool unknown = false;
        await foreach (var streamed in EvaluateStreamSubquery(subquery, context))
        {
            var right = scope.Open(streamed);
            var answer = left.IsNull() || right.IsNull() ? null : ApplyOperator(bin, left, right);
            if (answer.IsNull()) unknown = true;
            else if (Convert.ToBoolean(answer) != all) return !all;
        }
        return unknown ? null : all;
    }

    private object? ApplyOperator(BinaryExpression bin, object? leftVal, object? rightVal)
    {
        // Use the registry for arithmetic and simple logical operators
        var result = BinaryOperatorFactory.Execute(bin.Operator, leftVal, rightVal);
        if (result != null) return result;

        // Arithmetic operators don't fall back to soft equality if null
        if (bin.Operator == TokenType.PLUS || bin.Operator == TokenType.MINUS ||
            bin.Operator == TokenType.STAR || bin.Operator == TokenType.SLASH ||
            bin.Operator == TokenType.MODULO ||
            bin.Operator == TokenType.CONCAT ||
            bin.Operator == TokenType.LSHIFT || bin.Operator == TokenType.RSHIFT) return null;

        return bin.Operator switch
        {
            _ when ListValue.Of(leftVal) is { } leftList && ListValue.Of(rightVal) is { } rightList
                && CompareLists(bin.Operator, leftList, rightList, out var answer) => answer,
            // SQL 3VL: comparison with NULL operand yields NULL (UNKNOWN), not false.
            TokenType.EQUALS => (leftVal.IsNull() || rightVal.IsNull()) ? null : BoxBoolean(IsSoftEqual(leftVal, rightVal)),
            TokenType.NOT_EQUALS => (leftVal.IsNull() || rightVal.IsNull()) ? null : BoxBoolean(!IsSoftEqual(leftVal, rightVal)),
            TokenType.GREATER_THAN => (leftVal.IsNull() || rightVal.IsNull()) ? null : (object?)(bool)(CompareConstants(leftVal, rightVal) > 0),
            TokenType.LESS_THAN => (leftVal.IsNull() || rightVal.IsNull()) ? null : (object?)(bool)(CompareConstants(leftVal, rightVal) < 0),
            TokenType.GREATER_EQUALS => (leftVal.IsNull() || rightVal.IsNull()) ? null : (object?)(bool)(CompareConstants(leftVal, rightVal) >= 0),
            TokenType.LESS_EQUALS => (leftVal.IsNull() || rightVal.IsNull()) ? null : (object?)(bool)(CompareConstants(leftVal, rightVal) <= 0),
            TokenType.LIKE => (leftVal.IsNull() || rightVal.IsNull()) ? null : EvaluateLike(leftVal, rightVal),
            TokenType.REGEX_MATCH => EvaluateRegexMatch(leftVal, rightVal, RegexOptions.None),
            TokenType.REGEX_IMATCH => EvaluateRegexMatch(leftVal, rightVal, RegexOptions.IgnoreCase),
            _ => IsSoftEqual(leftVal, rightVal)
        };
    }

    private static object? EvaluateRegexMatch(object? input, object? pattern, RegexOptions options)
    {
        if (input.IsNull() || pattern.IsNull()) return null;
        try
        {
            return Regex.IsMatch(input?.ToString() ?? "", pattern?.ToString() ?? "", options, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            throw new ExecutionException($"Invalid regular expression. {ex.Message}", ex);
        }
    }

    private static byte[] ParseHex(string hex)
    {
        byte[] bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((GetHexVal(hex[i * 2]) << 4) + GetHexVal(hex[i * 2 + 1]));
        }
        return bytes;
    }

    private static int GetHexVal(char hex)
    {
        int val = (int)hex;
        return val - (val < 58 ? 48 : (val < 97 ? 55 : 87));
    }

    /// <summary>Evaluates a LIKE expression.</summary>
    private async ValueTask<object?> EvaluateLikeExpr(LikeExpression like, Row context, ProtectionScope scope)
    {
        var l = await Operand(like.Left, context, scope);
        var r = await Operand(like.Pattern, context, scope);
        string? escapeStr = null;
        if (like.EscapeChar != null)
        {
            var escVal = await Operand(like.EscapeChar, context, scope);
            if (escVal.IsNull()) return null;
            escapeStr = escVal!.ToString();
        }
        // COMPAT_BREAK: 0.22.0 — SQL three-valued logic: LIKE and NOT LIKE with a NULL operand are
        // UNKNOWN, so a WHERE col NOT LIKE '...' no longer keeps the rows where col is NULL.
        if (l.IsNull() || r.IsNull()) return null;
        // COMPAT_BREAK: 0.24.0 — LIKE ignored SET CASE_SENSITIVE ON (#395).
        bool res = EvaluateLike(l, r, escapeStr, like.IsCaseInsensitive);
        return like.IsNot ? !res : res;
    }

    /// <summary>Evaluates an IS NULL or IS NOT NULL expression.</summary>
    private async ValueTask<object?> EvaluateIsNull(IsNullExpression isNull, Row context, ProtectionScope scope)
    {
        var val = await Operand(isNull.Expression, context, scope);
        bool res = val == null || val == DBNull.Value || (val is string s && string.IsNullOrEmpty(s) && _context.VarContext.GetVariable("NULL_AS_EMPTY")?.ToString() == "TRUE");
        return isNull.Not ? !res : res;
    }

    /// <summary>
    /// Evaluates a null-safe comparison. <c>IS DISTINCT FROM</c> returns true when the operands differ
    /// (treating NULL as a value: both NULL = not distinct, exactly one NULL = distinct); <c>IS NOT
    /// DISTINCT FROM</c> returns its negation (null-safe equality). Never yields NULL.
    /// </summary>
    private async ValueTask<object?> EvaluateIsDistinctFrom(IsDistinctFromExpression expr, Row context, ProtectionScope scope)
    {
        var left = await Operand(expr.Left, context, scope);
        var right = await Operand(expr.Right, context, scope);
        bool leftNull = left.IsNull();
        bool rightNull = right.IsNull();
        bool distinct = (leftNull || rightNull)
            ? leftNull != rightNull          // exactly one NULL ⇒ distinct; both NULL ⇒ not distinct
            : !IsSoftEqual(left, right);
        // Not == true ⇒ IS NOT DISTINCT FROM ⇒ null-safe equality.
        return expr.Not ? !distinct : distinct;
    }

    /// <summary>Evaluates a CASE expression.</summary>
    private async ValueTask<object?> EvaluateCase(CaseExpression c, Row context, ProtectionScope scope)
    {
        object? inputVal = null;
        bool hasInput = c.InputExpression != null;
        if (hasInput)
        {
            inputVal = await Operand(c.InputExpression, context, scope);
            // SQL standard: if simple CASE operand is NULL, no WHEN can match — go straight to ELSE
            if (inputVal.IsNull())
                return await Operand(c.ElseResult, context, scope);
        }

        foreach (var clause in c.WhenClauses)
        {
            if (hasInput)
            {
                var whenVal = await Operand(clause.Condition, context, scope);
                if (AreEqual(inputVal, whenVal) == true) return await Operand(clause.Result, context, scope);
            }
            else
            {
                var cond = await Operand(clause.Condition, context, scope);
                if (cond != null && Convert.ToBoolean(cond)) return await Operand(clause.Result, context, scope);
            }
        }
        return await Operand(c.ElseResult, context, scope);
    }

    private async ValueTask<object?> EvaluateSubstring(SubstringExpression sub, Row context, ProtectionScope scope)
    {
        var val = await Operand(sub.String, context, scope);
        if (val.IsNull()) return null;
        var s = val!.ToString() ?? "";

        var startVal = await Operand(sub.Start, context, scope);
        if (startVal.IsNull()) return null;
        int start = Convert.ToInt32(startVal);

        int? len = null;
        if (sub.Length != null)
        {
            var lenVal = await Operand(sub.Length, context, scope);
            if (lenVal.IsNull()) return null;
            len = Convert.ToInt32(lenVal);
        }
        return Characters.Slice(s, start, len);
    }

    private async ValueTask<object?> EvaluatePosition(PositionExpression pos, Row context, ProtectionScope scope)
    {
        var substrVal = await Operand(pos.Substring, context, scope);
        var strVal = await Operand(pos.String, context, scope);
        if (substrVal is null or DBNull || strVal is null or DBNull) return null;

        var substr = substrVal.ToString() ?? "";
        var str = strVal.ToString() ?? "";

        // SQL POSITION returns 1-based index, or 0 if not found
        int index = str.IndexOf(substr, _context.CaseSensitiveComparison ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        return (decimal)Characters.Position(str, index);
    }

    private async ValueTask<object?> EvaluateExtract(ExtractExpression ext, Row context, ProtectionScope scope)
    {
        var val = await Operand(ext.Source, context, scope);
        if (val == null) return null;

        if (val is DBNull) return null;

        // A value that is not a date, or a field that does not exist, is an error. Both gave NULL.
        DateTime dt;
        if (!EvaluationUtils.TryToDateTime(val, out dt))
            throw new ExecutionException($"EXTRACT cannot read '{TypeConverter.ToInvariantText(val)}' as a date.");

        return ext.Field.ToUpperInvariant() switch
        {
            "YEAR" => (object)dt.Year,   // object, so each field keeps its own numeric type
            "MONTH" => dt.Month,
            "DAY" => dt.Day,
            "HOUR" => dt.Hour,
            "MINUTE" => dt.Minute,
            "SECOND" => dt.Second,
            "MILLISECOND" => dt.Millisecond,
            "DOW" => (int)dt.DayOfWeek,
            "DOY" => dt.DayOfYear,
            "EPOCH" => (decimal)(new DateTime(dt.Ticks, dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind).ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds,
            "QUARTER" => (dt.Month - 1) / 3 + 1,
            "WEEK" => System.Globalization.ISOWeek.GetWeekOfYear(dt),
            "ISODOW" => dt.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)dt.DayOfWeek,
            "DECADE" => (int)Math.Floor(dt.Year / 10.0),
            "CENTURY" => (int)Math.Ceiling(dt.Year / 100.0),
            "MILLENNIUM" => (int)Math.Ceiling(dt.Year / 1000.0),
            _ => throw new ExecutionException($"EXTRACT does not know the field '{ext.Field}'.")
        };
    }

    private async ValueTask<object?> EvaluateOverlay(OverlayExpression ovl, Row context, ProtectionScope scope)
    {
        var strVal = await Operand(ovl.String, context, scope);
        var ovlVal = await Operand(ovl.Overlay, context, scope);
        var startVal = await Operand(ovl.Start, context, scope);

        if (strVal.IsNull() || ovlVal.IsNull() || startVal.IsNull()) return null;

        var s = strVal!.ToString() ?? "";
        var o = ovlVal!.ToString() ?? "";
        int start = Convert.ToInt32(startVal);

        if (start < 1) start = 1;
        int len = Characters.Count(o);
        if (ovl.Length != null)
        {
            var lenVal = await Operand(ovl.Length, context, scope);
            // A NULL length used to mean "the length of the replacement".
            if (lenVal.IsNull()) return null;
            len = Convert.ToInt32(lenVal);
        }

        var from = Characters.IndexOf(s, start - 1L);
        return s[..from] + o + s[Characters.IndexOf(s, len, from)..];
    }

    private async ValueTask<object?> EvaluateTrim(TrimExpression trim, Row context, ProtectionScope scope)
    {
        var val = await Operand(trim.String, context, scope);
        if (val.IsNull()) return null;
        var s = val!.ToString() ?? "";

        string? chars = null;
        if (trim.Characters != null)
        {
            var cVal = await Operand(trim.Characters, context, scope);
            // NULL trim characters used to mean "trim white space".
            if (cVal.IsNull()) return null;
            chars = cVal!.ToString();
        }

        return trim.Type switch
        {
            TrimType.LEADING => chars != null ? Characters.Trim(s, chars, true, false) : s.TrimStart(),
            TrimType.TRAILING => chars != null ? Characters.Trim(s, chars, false, true) : s.TrimEnd(),
            _ => chars != null ? Characters.Trim(s, chars, true, true) : s.Trim()
        };
    }
}

