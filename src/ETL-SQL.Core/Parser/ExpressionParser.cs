using System;
using System.Collections.Generic;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Parser;
/// <summary>
/// Recursive descent parser for expressions in the ETL-SQL language.
/// Supports standard SQL operations, window functions, and custom ETL extensions.
/// </summary>
public partial class ExpressionParser
{
    private const int MaxExpressionDepth = 100;
    private readonly IParser _parser;
    private int _expressionDepth;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExpressionParser"/> class.
    /// </summary>
    /// <param name="parser">The parent parser instance for token access.</param>
    public ExpressionParser(IParser parser)
    {
        _parser = parser;
    }

    /// <summary>
    /// Consumes sequential COLUMN_TAG tokens and parses them into a metadata dictionary.
    /// </summary>
    public Dictionary<string, string> ParseMetadataTags()
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (_parser.Match(TokenType.COLUMN_TAG))
        {
            _parser.ParseMetadataTags(_parser.Previous.Value, metadata);
        }
        return metadata;
    }

    /// <summary>
    /// Parses an expression starting from the lowest precedence operator (OR).
    /// </summary>
    /// <returns>The root <see cref="Expression"/> node.</returns>
    public Expression ParseExpression() => Nested(ParseArrow);

    // The depth of a DEFAULT expression, where NOT NULL is the next rule of the column.
    private int _columnDefaultDepth = -1;

    /// <summary>Parses the value of DEFAULT in a column definition: <c>DEFAULT 7 NOT NULL</c> is not <c>7 IS NOT NULL</c>.</summary>
    public Expression ParseColumnDefault()
    {
        var outer = _columnDefaultDepth;
        _columnDefaultDepth = _expressionDepth + 1;
        try
        {
            return ParseExpression();
        }
        finally
        {
            _columnDefaultDepth = outer;
        }
    }

    private Expression Nested(Func<Expression> parse)
    {
        ETL_SQL.Core.Common.StackGuard.Check(_parser.Current.Line, _parser.Current.Column);
        _expressionDepth++;
        try
        {
            if (_expressionDepth > MaxExpressionDepth)
            {
                throw new SyntaxException(
                    $"Expression nesting exceeds the maximum supported depth of {MaxExpressionDepth}.",
                    _parser.Current.Line,
                    _parser.Current.Column);
            }

            return parse();
        }
        finally
        {
            _expressionDepth--;
        }
    }

    /// <summary>
    /// The => arrow conditional: <c>cond => a : b</c> lowers at parse time to
    /// <c>CASE WHEN cond THEN a ELSE b END</c>, and chains flatten into one CASE —
    /// <c>c1 => v1 : c2 => v2 : v3</c> becomes <c>CASE WHEN c1 THEN v1 WHEN c2 THEN v2 ELSE v3 END</c>.
    /// Like ?? → COALESCE and IIF → CASE, the evaluator, lineage, and pushdown all see the canonical
    /// CASE node (short-circuit, universal SQL). Lowest precedence (below OR), so
    /// <c>a OR b => x : y</c> means <c>(a OR b) => x : y</c>. The final else branch is REQUIRED:
    /// a dangling <c>expr => val</c> is a syntax error, never an implicit NULL.
    /// </summary>
    /// <summary>
    /// Parses an expression at comparison precedence — everything below <c>AND</c>/<c>OR</c>.
    /// Data-quality rules need this: inside an <c>EXPECT</c> clause <c>AND</c> combines *rules*
    /// (<c>EXPECT EXPR a &lt;= b AND NOT NULL</c>), so a predicate that greedily consumed the
    /// <c>AND</c> would swallow the next rule. A compound predicate is written parenthesized,
    /// <c>EXPR (a &lt;= b AND c &gt; d)</c>, which reaches the full expression grammar again.
    /// </summary>
    public Expression ParseExpressionNoLogical() => ParseComparison();

    /// <summary>
    /// Parses an expression at additive precedence, for the bounds of a column rule's
    /// <c>EXPECT BETWEEN &lt;a&gt; AND &lt;b&gt;</c>, so a bound cannot swallow the <c>AND</c> that
    /// separates it from the upper bound.
    /// </summary>
    public Expression ParseExpressionTerm() => ParseTerm();

    private Expression ParseArrow()
    {
        var operand = ParseOr();
        if (_parser.Current.Type != TokenType.ARROW) return operand;

        var arrowToken = _parser.Current;
        var whenClauses = new List<(Expression Condition, Expression Result)>();
        while (_parser.Match(TokenType.ARROW))
        {
            var result = ParseOr();
            whenClauses.Add((operand, result));
            _parser.Consume(TokenType.COLON,
                "Expected ':' after '=>' result — the arrow conditional requires an else branch (cond => value : else)");
            operand = ParseOr();
            // Loop: if another '=>' follows, that operand was the next WHEN condition;
            // otherwise it is the final ELSE.
        }
        return new CaseExpression(whenClauses, operand)
        { Line = arrowToken.Line, Column = arrowToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
    }

    private Expression ParseOr()
    {
        var left = ParseAnd();
        var length = 0;
        for (; _parser.Match(TokenType.OR); length++)
        {
            var op = TokenType.OR;
            var right = ParseAnd();
            left = new BinaryExpression(left, op, right) { Line = left.Line, Column = left.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        return Balance(left, length);
    }

    private Expression ParseAnd()
    {
        var left = ParseNot();
        var length = 0;
        for (; _parser.Match(TokenType.AND); length++)
        {
            var op = TokenType.AND;
            var right = ParseNot();
            left = new BinaryExpression(left, op, right) { Line = left.Line, Column = left.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        return Balance(left, length);
    }

    private const int MaxOperatorsInARow = 500;

    /// <summary>a + b + c is as deep as it is long, and many parts of the product walk that depth.</summary>
    private void RequireLength(int operators)
    {
        if (operators > MaxOperatorsInARow)
            throw new SyntaxException(
                $"The expression has more than {MaxOperatorsInARow} operators in a row. Split it into smaller expressions.",
                _parser.Current.Line, _parser.Current.Column);
    }

    private const int LongestPlainCondition = 250;

    /// <summary>
    /// Makes a balanced tree of a long run of the same AND or OR. It reads the operands in the same order and gives the
    /// same answer, but 1,000 operands are 10 deep, not 1,000 (#361). A short run keeps its shape, because the hash of a
    /// script depends on it.
    /// </summary>
    /// <param name="run">The run as parsed: each operator has the operators before it on its left.</param>
    /// <param name="length">The number of operators.</param>
    private static Expression Balance(Expression run, int length)
    {
        if (length <= LongestPlainCondition) return run;
        var op = ((BinaryExpression)run).Operator;
        var operands = new Expression[length + 1];
        var ends = new (int Line, int Column)[length + 1];
        for (int i = length; i > 0; i--)
        {
            var node = (BinaryExpression)run;
            operands[i] = node.Right;
            ends[i] = (node.EndLine, node.EndColumn);
            run = node.Left;
        }
        operands[0] = run;
        return Join(0, operands.Length);

        Expression Join(int start, int end)
        {
            if (end - start == 1) return operands[start];
            var middle = (start + end) / 2;
            return new BinaryExpression(Join(start, middle), op, Join(middle, end))
            { Line = operands[start].Line, Column = operands[start].Column, EndLine = ends[end - 1].Line, EndColumn = ends[end - 1].Column };
        }
    }

    private Expression ParseNot()
    {
        if (_parser.Match(TokenType.NOT))
        {
            var notToken = _parser.Previous;
            var expr = Nested(ParseNot);
            // A bare NOT EXISTS (...) is the negated EXISTS node. The operand is parsed in full first,
            // so NOT EXISTS (...) = TRUE negates the comparison, as NOT does for any other operand.
            if (expr is ExistsExpression { IsNot: false } exists)
                return new ExistsExpression(exists.Subquery, true) { Line = notToken.Line, Column = notToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
            return new UnaryExpression(TokenType.NOT, expr) { Line = notToken.Line, Column = notToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        return ParseComparison();
    }

    /// <summary>Reads <c>ANY (SELECT ...)</c>, <c>SOME (SELECT ...)</c> or <c>ALL (SELECT ...)</c> after a comparison operator.</summary>
    private SubqueryExpression? ParseQuantifiedSubquery(TokenType op)
    {
        var word = _parser.Current;
        if (op is TokenType.REGEX_MATCH or TokenType.REGEX_IMATCH || _parser.Peek.Type != TokenType.LPAREN) return null;
        if (word.Type is not (TokenType.ANY or TokenType.ALL) && !IsWord(word, "SOME")) return null;
        // SOME (x) and ANY (x) without a query can be a call of a function that the script defines.
        if (_parser.Peek2.Type is not (TokenType.SELECT or TokenType.WITH or TokenType.LPAREN)) return null;

        _parser.Advance();
        _parser.Consume(TokenType.LPAREN, "Expected '(' after ANY, SOME or ALL");
        if (!_parser.IsQueryStart())
            throw new SyntaxException("ANY, SOME and ALL need a subquery", _parser.Current.Line, _parser.Current.Column);
        var query = _parser.ParseQuery();
        _parser.Consume(TokenType.RPAREN, "Expected ')' after subquery");
        return new SubqueryExpression(query)
        {
            Quantifier = word.Type == TokenType.ALL ? SubqueryQuantifier.All : SubqueryQuantifier.Any,
            Line = word.Line,
            Column = word.Column,
            EndLine = _parser.LastTokenEndLine,
            EndColumn = _parser.LastTokenEndColumn
        };
    }

    private bool PeekAtTimeZone()
    {
        if (_parser.Current.Type != TokenType.AT) return false;
        return _parser.Peek.Type == TokenType.TIME && _parser.Peek2.Type == TokenType.ZONE;
    }

    private Expression ParseComparison()
    {
        var left = ParseCoalesce();
        while (_parser.Current.Type == TokenType.EQUALS || _parser.Current.Type == TokenType.NOT_EQUALS ||
               _parser.Current.Type == TokenType.LESS_THAN || _parser.Current.Type == TokenType.GREATER_THAN ||
               _parser.Current.Type == TokenType.LESS_EQUALS || _parser.Current.Type == TokenType.GREATER_EQUALS ||
               _parser.Current.Type == TokenType.IN || _parser.Current.Type == TokenType.LIKE || _parser.Current.Type == TokenType.ILIKE ||
               _parser.Current.Type == TokenType.REGEX_MATCH || _parser.Current.Type == TokenType.REGEX_IMATCH ||
               _parser.Current.Type == TokenType.IS || _parser.Current.Type == TokenType.NOT ||
               _parser.Current.Type == TokenType.BETWEEN)
        {
            bool isNot = false;
            if (_parser.Match(TokenType.NOT))
            {
                isNot = true;
                if (_parser.Current.Type == TokenType.NULL)
                {
                    if (_expressionDepth == _columnDefaultDepth)
                    {
                        _parser.Backtrack();
                        break;
                    }
                    var nullToken = _parser.Advance();
                    left = new IsNullExpression(left, true) { Line = nullToken.Line, Column = nullToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
                    continue;
                }
                if (_parser.Current.Type != TokenType.IN && _parser.Current.Type != TokenType.LIKE &&
                    _parser.Current.Type != TokenType.ILIKE && _parser.Current.Type != TokenType.BETWEEN)
                {
                    _parser.Backtrack();
                    break;
                }
            }

            var opToken = _parser.Advance();
            var op = opToken.Type;

            if (op == TokenType.IS)
            {
                bool not = false;
                if (_parser.Match(TokenType.NOT))
                {
                    not = true;
                }
                if (_parser.Match(TokenType.DISTINCT))
                {
                    _parser.Consume(TokenType.FROM, "Expected 'FROM' after IS [NOT] DISTINCT");
                    var rightExpr = ParseCoalesce();
                    left = new IsDistinctFromExpression(left, rightExpr, not) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
                }
                else
                {
                    _parser.Consume(TokenType.NULL, "Expected 'NULL' or 'DISTINCT FROM' after IS [NOT]");
                    left = new IsNullExpression(left, not) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
                }
            }
            else if (op == TokenType.IN)
            {
                Expression rightExpr;
                if (_parser.Match(TokenType.LPAREN))
                {
                    if (_parser.IsQueryStart())
                    {
                        var subq = _parser.ParseQuery();
                        rightExpr = new SubqueryExpression(subq);
                    }
                    else if (_parser.Current.Type == TokenType.VARIABLE && _parser.Peek.Type == TokenType.RPAREN)
                    {
                        rightExpr = _parser.ParseExpression();
                    }
                    else
                    {
                        var inList = new List<Expression>();
                        if (_parser.Current.Type != TokenType.RPAREN)
                        {
                            inList.Add(_parser.ParseExpression());
                            while (_parser.Match(TokenType.COMMA))
                            {
                                inList.Add(_parser.ParseExpression());
                            }
                        }
                        rightExpr = new ListExpression(inList);
                    }
                    _parser.Consume(TokenType.RPAREN, "Expected ')' after IN list");
                }
                else
                {
                    rightExpr = ParseCoalesce();
                }
                left = new InExpression(left, rightExpr, isNot) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
            }
            else if (op == TokenType.LIKE || op == TokenType.ILIKE)
            {
                bool ilike = op == TokenType.ILIKE;
                // LIKE ANY (...) / LIKE ALL (...): match against a list of patterns (OR / AND).
                if (_parser.Current.Type == TokenType.ANY || _parser.Current.Type == TokenType.ALL)
                {
                    bool isAll = _parser.Current.Type == TokenType.ALL;
                    _parser.Advance();
                    _parser.Consume(TokenType.LPAREN, "Expected '(' after LIKE ANY/ALL");
                    var patterns = new List<Expression> { _parser.ParseExpression() };
                    while (_parser.Match(TokenType.COMMA))
                    {
                        if (_parser.Current.Type == TokenType.RPAREN) break;
                        patterns.Add(_parser.ParseExpression());
                    }
                    _parser.Consume(TokenType.RPAREN, "Expected ')' after LIKE ANY/ALL patterns");

                    Expression? combined = null;
                    foreach (var p in patterns)
                    {
                        Expression le = new LikeExpression(left, p, false, null, ilike) { Line = opToken.Line, Column = opToken.Column };
                        combined = combined == null ? le : new BinaryExpression(combined, isAll ? TokenType.AND : TokenType.OR, le);
                    }
                    combined ??= new LiteralExpression(isAll, TokenType.NUMBER); // empty list: ALL→true, ANY→false
                    left = isNot ? new UnaryExpression(TokenType.NOT, combined) { Line = opToken.Line, Column = opToken.Column } : combined;
                }
                else
                {
                    var right = ParseCoalesce();
                    Expression? escapeChar = null;
                    if (_parser.Match(TokenType.ESCAPE))
                    {
                        escapeChar = ParseCoalesce();
                    }
                    left = new LikeExpression(left, right, isNot, escapeChar, ilike) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
                }
            }
            else if (op == TokenType.BETWEEN)
            {
                // A bound is read at coalesce level, like any other comparison operand: nothing at
                // that level consumes AND, so `x BETWEEN a || 'b' AND c ?? 0` still splits at AND.
                var start = ParseCoalesce();
                _parser.Consume(TokenType.AND, "Expected 'AND' after BETWEEN start expression");
                var end = ParseCoalesce();
                left = new BetweenExpression(left, start, end, isNot) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
            }
            else
            {
                // Coalesce level so `x = amount ?? 0` parses as `x = (amount ?? 0)` — ?? binds
                // tighter than comparison on both sides. Strictly more accepting than ParseTerm.
                var right = ParseQuantifiedSubquery(op) ?? ParseCoalesce();
                left = new BinaryExpression(left, op, right) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
            }
        }
        return left;
    }

    /// <summary>
    /// The ?? null-coalescing shorthand: <c>a ?? b [?? c ...]</c> lowers at parse time to the
    /// existing <c>COALESCE(a, b, c)</c> function call, so the evaluator, lineage tracking, and SQL
    /// pushdown all see plain COALESCE (universal SQL) — no new runtime semantics. Binds tighter
    /// than comparisons (<c>amount ?? 0 &gt; 5</c> means <c>(amount ?? 0) &gt; 5</c>) and looser
    /// than arithmetic (<c>a + b ?? 0</c> means <c>(a + b) ?? 0</c>). CASE/COALESCE remain the
    /// documented portable standard; this is an ETL-SQL dialect convenience.
    /// </summary>
    private Expression ParseCoalesce()
    {
        var left = ParseShift();
        if (_parser.Current.Type != TokenType.DOUBLE_QUESTION) return left;

        var opToken = _parser.Current;
        var args = new List<Expression> { left };
        while (_parser.Match(TokenType.DOUBLE_QUESTION))
            args.Add(ParseShift());
        return new FunctionCallExpression("COALESCE", args) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
    }

    /// <summary>
    /// IIF(cond, a, b) is T-SQL shorthand for <c>CASE WHEN cond THEN a ELSE b END</c>; lowering it at
    /// parse time (like ?? → COALESCE) gives it true CASE semantics — <b>short-circuit evaluation</b>
    /// (the untaken branch never runs, so <c>IIF(x = 0, 0, 1/x)</c> is safe, matching T-SQL) — and
    /// pushes down to every connector as universal CASE instead of a T-SQL-only function. Only the
    /// plain three-argument form lowers; anything else falls through to the runtime function.
    /// </summary>
    private static Expression LowerIifToCase(FunctionCallExpression call)
    {
        if (!call.FunctionName.Equals("IIF", StringComparison.OrdinalIgnoreCase)) return call;
        if (call.Arguments.Count != 3 || call.IsDistinct
            || call.Filter != null || call.Window != null || call.WithinGroupOrderBy != null) return call;

        return new CaseExpression(
            new List<(Expression Condition, Expression Result)> { (call.Arguments[0], call.Arguments[1]) },
            call.Arguments[2])
        { Line = call.Line, Column = call.Column, EndLine = call.EndLine, EndColumn = call.EndColumn };
    }

    private Expression ParseShift()
    {
        var left = ParseConcat();
        for (int length = 1; _parser.Current.Type == TokenType.LSHIFT || _parser.Current.Type == TokenType.RSHIFT; length++)
        {
            RequireLength(length);
            var opToken = _parser.Advance();
            var op = opToken.Type;
            var right = ParseConcat();
            left = new BinaryExpression(left, op, right) { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        return left;
    }

    /// <summary>
    /// SQL string concatenation binds less tightly than arithmetic and more tightly than shifts and
    /// comparisons. The token value check keeps the <c>CONCAT(...)</c> function keyword from being
    /// accepted as an infix operator.
    /// </summary>
    private Expression ParseConcat()
    {
        var left = ParseTerm();
        for (int length = 1; _parser.Current.Type == TokenType.CONCAT && _parser.Current.Value == "||"; length++)
        {
            RequireLength(length);
            _parser.Advance();
            var right = ParseTerm();
            left = new BinaryExpression(left, TokenType.CONCAT, right)
            {
                Line = left.Line,
                Column = left.Column,
                EndLine = _parser.LastTokenEndLine,
                EndColumn = _parser.LastTokenEndColumn
            };
        }
        return left;
    }

    private Expression ParseTerm()
    {
        var left = ParseFactor();
        for (int length = 1; _parser.Current.Type == TokenType.PLUS || _parser.Current.Type == TokenType.MINUS; length++)
        {
            RequireLength(length);
            var opToken = _parser.Advance();
            var op = opToken.Type;
            var right = ParseFactor();
            left = new BinaryExpression(left, op, right) { Line = opToken.Line, Column = opToken.Column };
        }
        return left;
    }

    private Expression ParseFactor()
    {
        var left = ParseJsonAccess();
        for (int length = 1; _parser.Current.Type == TokenType.STAR || _parser.Current.Type == TokenType.SLASH || _parser.Current.Type == TokenType.MODULO; length++)
        {
            RequireLength(length);
            var opToken = _parser.Advance();
            var op = opToken.Type;
            var right = ParseJsonAccess();
            left = new BinaryExpression(left, op, right) { Line = opToken.Line, Column = opToken.Column };
        }
        return left;
    }

    /// <summary>
    /// The -> / ->> JSON access operators (PostgreSQL/MySQL/SQLite style): <c>json -> key</c> returns
    /// the field or array element as JSON (chainable), <c>json ->> key</c> returns it as text. Both
    /// lower at parse time to the JSON_GET / JSON_GET_TEXT functions — canonical AST, so the
    /// evaluator, lineage, and pushdown see plain function calls. Left-associative and binding
    /// tighter than arithmetic: <c>a -> 'x' ->> 'y'</c> is <c>JSON_GET_TEXT(JSON_GET(a,'x'),'y')</c>.
    /// The key may be any expression — a string field name, an integer array index, or a variable.
    /// </summary>
    private Expression ParseJsonAccess()
    {
        var left = ParsePrimary();
        while (_parser.Current.Type == TokenType.JSON_ARROW || _parser.Current.Type == TokenType.JSON_ARROW_TEXT)
        {
            var opToken = _parser.Advance();
            var right = ParsePrimary();
            var fn = opToken.Type == TokenType.JSON_ARROW ? "JSON_GET" : "JSON_GET_TEXT";
            left = new FunctionCallExpression(fn, new List<Expression> { left, right })
            { Line = opToken.Line, Column = opToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        return left;
    }

    private Expression ParsePrimary()
    {
        ETL_SQL.Core.Common.StackGuard.Check(_parser.Current.Line, _parser.Current.Column);
        var expr = ParsePrimaryBase();

        // Postfix: AT TIME ZONE
        while (true)
        {
            if (_parser.Current.Type == TokenType.AT)
            {
                if (PeekAtTimeZone())
                {
                    _parser.Advance(); // consume AT
                    _parser.Advance(); // consume TIME
                    _parser.Consume(TokenType.ZONE, "Expected 'ZONE' after 'AT TIME'");
                    // Not ParsePrimary: it would read the next AT TIME ZONE as a part of this zone (#431).
                    var zone = ParsePrimaryBase();
                    expr = new AtTimeZoneExpression(expr, zone)
                    {
                        Line = expr.Line,
                        Column = expr.Column,
                        EndLine = _parser.LastTokenEndLine,
                        EndColumn = _parser.LastTokenEndColumn
                    };
                    continue;
                }
            }
            break;
        }
        return expr;
    }

    private Expression ParsePrimaryBase()
    {
        if (_parser.Match(TokenType.EXISTS))
        {
            var t = _parser.Previous;
            _parser.Consume(TokenType.LPAREN, "Expected '(' after EXISTS");
            var subquery = _parser.ParseQuery();
            _parser.Consume(TokenType.RPAREN, "Expected ')' after subquery");
            return new ExistsExpression(subquery, false) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        if (_parser.Current.Type == TokenType.TRIM && _parser.Peek.Type == TokenType.LPAREN)
        {
            _parser.Advance();
            return ParseTrim();
        }
        if (_parser.Match(TokenType.SUBSTRING))
        {
            return ParseSubstring();
        }
        if (_parser.Match(TokenType.POSITION))
        {
            return ParsePosition();
        }
        if (_parser.Match(TokenType.EXTRACT))
        {
            return ParseExtract();
        }
        if (_parser.Match(TokenType.OVERLAY))
        {
            return ParseOverlay();
        }
        if (_parser.Match(TokenType.LBRACKET))
        {
            var items = new List<Expression>();
            if (_parser.Current.Type != TokenType.RBRACKET)
            {
                items.Add(_parser.ParseExpression());
                while (_parser.Match(TokenType.COMMA))
                {
                    items.Add(_parser.ParseExpression());
                }
            }
            _parser.Consume(TokenType.RBRACKET, "Expected ']' at the end of list expression");
            return new ListExpression(items) { Line = _parser.Previous.Line, Column = _parser.Previous.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        if (_parser.Match(TokenType.NUMBER))
        {
            var t = _parser.Previous;
            return new LiteralExpression(decimal.Parse(t.Value, System.Globalization.CultureInfo.InvariantCulture), TokenType.NUMBER) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.FLOAT_NUMBER))
        {
            var t = _parser.Previous;
            var number = double.Parse(t.Value, System.Globalization.CultureInfo.InvariantCulture);
            if (!double.IsFinite(number)) throw new SyntaxException($"The number {t.Value} is too large for FLOAT", t.Line, t.Column);
            return new LiteralExpression(number, TokenType.FLOAT_NUMBER) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.TRUE))
        {
            var t = _parser.Previous;
            return new LiteralExpression(true, TokenType.TRUE) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.FALSE))
        {
            var t = _parser.Previous;
            return new LiteralExpression(false, TokenType.FALSE) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.ON))
        {
            var t = _parser.Previous;
            return new LiteralExpression(true, TokenType.ON) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.OFF))
        {
            var t = _parser.Previous;
            return new LiteralExpression(false, TokenType.OFF) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.NULL))
        {
            var t = _parser.Previous;
            return new LiteralExpression(null, TokenType.NULL) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.STRING_LITERAL))
        {
            var t = _parser.Previous;
            return new LiteralExpression(t.Value, TokenType.STRING_LITERAL) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.CURRENT_TIMESTAMP) || _parser.Match(TokenType.CURRENT_DATE) || _parser.Match(TokenType.CURRENT_TIME) || _parser.Match(TokenType.SYSDATE))
        {
            var t = _parser.Previous;
            if (_parser.Match(TokenType.LPAREN))
            {
                _parser.Consume(TokenType.RPAREN, $"Expected ')' after {t.Value}");
            }
            return new FunctionCallExpression(t.Value, new List<Expression>()) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        if (_parser.Match(TokenType.CAST) || _parser.Match(TokenType.TRY_CAST))
        {
            var t = _parser.Previous;
            var funcName = t.Type == TokenType.TRY_CAST ? "TRY_CAST" : "CAST";
            _parser.Consume(TokenType.LPAREN, "Expected '(' after CAST/TRY_CAST");
            var expr = _parser.ParseExpression();
            _parser.Consume(TokenType.AS, "Expected 'AS' after expression in CAST/TRY_CAST");

            string targetType = _parser.ParseType();
            _parser.Consume(TokenType.RPAREN, "Expected ')' at end of CAST/TRY_CAST");
            return new FunctionCallExpression(funcName, new List<Expression> { expr, new LiteralExpression(targetType, TokenType.STRING_LITERAL) }) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        if (_parser.Match(TokenType.CONVERT) ||
            (_parser.Current.Type == TokenType.IDENTIFIER &&
             string.Equals(_parser.Current.Value, "TRY_CONVERT", StringComparison.OrdinalIgnoreCase) &&
             _parser.Match(TokenType.IDENTIFIER)))
        {
            var t = _parser.Previous;
            var isTry = t.Type != TokenType.CONVERT;
            _parser.Consume(TokenType.LPAREN, "Expected '(' after CONVERT/TRY_CONVERT");
            string targetType = _parser.ParseType();
            _parser.Consume(TokenType.COMMA, "Expected ',' after target type in CONVERT/TRY_CONVERT");
            var expr = _parser.ParseExpression();
            Expression? style = null;
            if (_parser.Match(TokenType.COMMA))
                style = _parser.ParseExpression();
            _parser.Consume(TokenType.RPAREN, "Expected ')' at end of CONVERT/TRY_CONVERT");

            var typeLiteral = new LiteralExpression(targetType, TokenType.STRING_LITERAL);
            if (style == null)
            {
                // Lower 2-arg CONVERT/TRY_CONVERT to CAST/TRY_CAST so engine, pushdown, lineage,
                // and formatter all handle it uniformly (#187).
                return new FunctionCallExpression(isTry ? "TRY_CAST" : "CAST", new List<Expression> { expr, typeLiteral })
                { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
            }
            return new FunctionCallExpression(isTry ? "TRY_CONVERT" : "CONVERT", new List<Expression> { typeLiteral, expr, style })
            { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        if (_parser.Match(TokenType.CASE))
        {
            var t = _parser.Previous;
            Expression? inputExpr = null;
            if (_parser.Current.Type != TokenType.WHEN)
            {
                inputExpr = _parser.ParseExpression();
            }

            var clauses = new List<(Expression Condition, Expression Result)>();
            Expression? elseResult = null;

            while (_parser.Match(TokenType.WHEN))
            {
                var condition = _parser.ParseExpression();
                _parser.Consume(TokenType.THEN, "Expected THEN after WHEN expression");
                var result = _parser.ParseExpression();
                clauses.Add((condition, result));
            }

            if (_parser.Match(TokenType.ELSE))
            {
                elseResult = _parser.ParseExpression();
            }

            _parser.Consume(TokenType.END, "Expected END at the conclusion of CASE statement");
            return new CaseExpression(clauses, elseResult, inputExpr) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        if (_parser.Match(TokenType.PARAMETER))
        {
            var t = _parser.Previous;
            int? index = null;
            if (t.Value.Length > 1 && int.TryParse(t.Value.Substring(1), out int idx))
            {
                index = idx;
            }
            return new ParameterExpression(t.Value, index) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
        }
        if (_parser.Match(TokenType.VARIABLE))
        {
            var t = _parser.Previous;
            Expression expr = new VariableExpression(t.Value) { Line = t.Line, Column = t.Column, EndLine = t.EndLine, EndColumn = t.EndColumn };
            while (_parser.Match(TokenType.DOT))
            {
                if (!_parser.IsIdentifier(_parser.Current) && !LanguageMetadata.IsKeyword(_parser.Current.Value))
                    throw new SyntaxException("Expected member name after '.'", _parser.Current.Line, _parser.Current.Column);
                var member = _parser.Advance();
                expr = new MemberAccessExpression(expr, member.Value) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
            }
            return expr;
        }

        if (_parser.IsIdentifier(_parser.Current))
        {
            var t = _parser.Advance();
            var name = t.Value;
            if (_parser.Match(TokenType.LPAREN))
            {
                bool isFuncDistinct = _parser.Match(TokenType.DISTINCT);
                if (!isFuncDistinct) _parser.Match(TokenType.ALL);
                var args = new List<Expression>();
                if (_parser.Current.Type != TokenType.RPAREN)
                {
                    if (_parser.Current.Type == TokenType.STAR)
                    {
                        // COUNT(DISTINCT *) is not SQL; it was accepted and ignored the DISTINCT.
                        if (isFuncDistinct)
                            throw new SyntaxException($"DISTINCT cannot be applied to * in {name}(...); name the columns", _parser.Current.Line, _parser.Current.Column);
                        var starToken = _parser.Advance();
                        args.Add(new IdentifierExpression("*") { Line = starToken.Line, Column = starToken.Column });
                    }
                    else
                    {
                        args.Add(_parser.ParseExpression());
                    }

                    while (_parser.Match(TokenType.COMMA))
                    {
                        if (_parser.Current.Type == TokenType.RPAREN) break; // tolerate trailing comma
                        if (_parser.Current.Type == TokenType.STAR)
                        {
                            var starToken = _parser.Advance();
                            args.Add(new IdentifierExpression("*") { Line = starToken.Line, Column = starToken.Column, EndLine = starToken.EndLine, EndColumn = starToken.EndColumn });
                        }
                        else
                        {
                            args.Add(_parser.ParseExpression());
                        }
                    }
                }
                // DuckDB count() shorthand: treat a zero-argument COUNT as COUNT(*).
                if (args.Count == 0 && name.Equals("COUNT", System.StringComparison.OrdinalIgnoreCase))
                {
                    args.Add(new IdentifierExpression("*") { Line = t.Line, Column = t.Column });
                }
                _parser.Consume(TokenType.RPAREN, "Expected ')' after function arguments");
                var funcCall = new FunctionCallExpression(name, args) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn, IsDistinct = isFuncDistinct };

                if (_parser.Match(TokenType.FILTER))
                {
                    _parser.Consume(TokenType.LPAREN, "Expected '(' after FILTER");
                    _parser.Consume(TokenType.WHERE, "Expected 'WHERE' inside FILTER");
                    funcCall.Filter = _parser.ParseExpression();
                    _parser.Consume(TokenType.RPAREN, "Expected ')' to close FILTER clause");
                }

                var nullsClause = ParseNullTreatment(funcCall);

                if (_parser.Match(TokenType.OVER))
                {
                    if (_parser.Current.Type == TokenType.LPAREN)
                    {
                        _parser.Advance();
                        funcCall.Window = ParseWindowSpecificationBody(t);
                        _parser.Consume(TokenType.RPAREN, "Expected ')' to close OVER clause");
                    }
                    else if (_parser.IsIdentifier(_parser.Current))
                    {
                        funcCall.WindowName = _parser.Advance().Value;
                    }
                    else
                    {
                        throw new SyntaxException("Expected window name or '(' after OVER", _parser.Current.Line, _parser.Current.Column);
                    }
                }
                else if (nullsClause != null)
                {
                    throw NullTreatmentError(nullsClause);
                }

                if (_parser.Match(TokenType.WITHIN))
                {
                    _parser.Consume(TokenType.GROUP, "Expected 'GROUP' after 'WITHIN'");
                    _parser.Consume(TokenType.LPAREN, "Expected '(' after 'WITHIN GROUP'");
                    _parser.Consume(TokenType.ORDER, "Expected 'ORDER' inside WITHIN GROUP");
                    _parser.Consume(TokenType.BY, "Expected 'BY' after 'ORDER'");

                    var orderBy = new List<OrderByClause>();
                    do
                    {
                        var orderExpr = _parser.ParseExpression();
                        bool descending = false;
                        if (_parser.Match(TokenType.DESC)) descending = true;
                        else _parser.Match(TokenType.ASC);
                        orderBy.Add(new OrderByClause(orderExpr, descending, _parser.ParseNullsPlacement()));
                    } while (_parser.Match(TokenType.COMMA));

                    _parser.Consume(TokenType.RPAREN, "Expected ')' to close WITHIN GROUP");
                    funcCall.WithinGroupOrderBy = orderBy;
                }
                return LowerIifToCase(funcCall);
            }


            while (_parser.Match(TokenType.DOT))
            {
                if (_parser.Match(TokenType.STAR))
                {
                    name += ".*";
                    break;
                }
                if (_parser.IsIdentifier(_parser.Current) || LanguageMetadata.IsKeyword(_parser.Current.Value))
                {
                    var nextPart = _parser.Advance();
                    name += "." + nextPart.Value;
                }
                else
                {
                    // Resilience: Stop but keep the current name (ending in dot)
                    break;
                }
            }

            return new IdentifierExpression(name) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }

        if (_parser.Match(TokenType.LPAREN))
        {
            var parenToken = _parser.Previous;
            if (_parser.IsQueryStart())
            {
                var select = _parser.ParseQuery();
                _parser.Consume(TokenType.RPAREN, "Expected ')' after subquery");
                return new SubqueryExpression(select) { Line = parenToken.Line, Column = parenToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
            }

            var exprs = new List<Expression>();
            exprs.Add(_parser.ParseExpression());

            // Only treat as a ListExpression if a comma follows and we haven't hit the end of the group.
            // This prevents over-greedy consumption for simple parenthesized expressions.
            while (_parser.Match(TokenType.COMMA))
            {
                exprs.Add(_parser.ParseExpression());
            }

            _parser.Consume(TokenType.RPAREN, "Expected ')' after group expression");
            return exprs.Count == 1 ? exprs[0] : new ListExpression(exprs) { Line = parenToken.Line, Column = parenToken.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }

        if (_parser.Match(TokenType.MINUS))
        {
            var t = _parser.Previous;
            var expr = Nested(ParsePrimary);
            return new BinaryExpression(new LiteralExpression(0m, TokenType.NUMBER), TokenType.MINUS, expr) { Line = t.Line, Column = t.Column, EndLine = expr.EndLine, EndColumn = expr.EndColumn };
        }

        if (_parser.Match(TokenType.PLUS))
        {
            return Nested(ParsePrimary);
        }

        // Fallback: keyword tokens that are used as identifiers in expression context.
        // Symbols (STAR and above) are never identifiers. For everything else:
        //  - followed by '(' → function call (e.g. DIRECTORY(...), USE DOCKER(...))
        //  - followed by '.' → identifier prefix (e.g. DOCKER.CONNECTION_STRING)
        //  - followed by other → bare identifier (covers e.g. connector-type names used as table refs)
        // Identifier fallback: allows keywords like POWER, X_AXIS, or SOLID as identifiers/function names
        // but explicitly prevents greedy consumption of structural symbols.
        if (_parser.Current.Type < TokenType.STAR || (_parser.IsIdentifier(_parser.Current) &&
            _parser.Current.Type != TokenType.RPAREN &&
            _parser.Current.Type != TokenType.COMMA &&
            _parser.Current.Type != TokenType.SEMICOLON))
        {
            var t = _parser.Advance();
            var name = t.Value;
            if (_parser.Match(TokenType.LPAREN))
            {
                var args = new List<Expression>();
                if (_parser.Current.Type != TokenType.RPAREN)
                    args.Add(_parser.ParseExpression());
                while (_parser.Match(TokenType.COMMA))
                    args.Add(_parser.ParseExpression());
                _parser.Consume(TokenType.RPAREN, "Expected ')' after function arguments");
                return LowerIifToCase(new FunctionCallExpression(name, args) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn });
            }
            while (_parser.Match(TokenType.DOT))
            {
                if (_parser.Match(TokenType.STAR)) { name += ".*"; break; }
                if (_parser.IsIdentifier(_parser.Current) || LanguageMetadata.IsKeyword(_parser.Current.Value))
                    name += "." + _parser.Advance().Value;
                else break;
            }
            return new IdentifierExpression(name) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }

        throw _parser.Unexpected($"Expected expression primary but got {_parser.Current.Type} ('{_parser.Current.Value}')");
    }

    /// <summary>
    /// Reads <c>IGNORE NULLS</c> or <c>RESPECT NULLS</c>, and returns its first token. Both words stay usable as
    /// names, so <c>IGNORE</c> alone is an alias.
    /// </summary>
    private Token? ParseNullTreatment(FunctionCallExpression call)
    {
        var word = _parser.Current;
        bool ignore = IsWord(word, "IGNORE");
        if ((!ignore && !IsWord(word, "RESPECT")) || !IsWord(_parser.Peek, "NULLS")) return null;
        if (call.FunctionName.ToUpperInvariant() is not ("FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE" or "LAG" or "LEAD"))
            throw NullTreatmentError(word);

        _parser.Advance();
        _parser.Advance();
        call.IgnoreNulls = ignore;
        return word;
    }

    private static bool IsWord(Token token, string word)
        => token.Type == TokenType.IDENTIFIER && token.Value.Equals(word, System.StringComparison.OrdinalIgnoreCase);

    private static SyntaxException NullTreatmentError(Token word)
        => new($"{word.Value.ToUpperInvariant()} NULLS is only for the window functions FIRST_VALUE, LAST_VALUE, NTH_VALUE, LAG and LEAD, before OVER", word.Line, word.Column);

    public WindowClause ParseWindowSpecificationBody(Token startToken)
    {
        string? baseName = null;
        if (_parser.IsIdentifier(_parser.Current)
            && _parser.Current.Type is not TokenType.PARTITION
            && _parser.Current.Type is not TokenType.ORDER
            && _parser.Current.Type is not TokenType.ROWS
            && _parser.Current.Type is not TokenType.RANGE
            && _parser.Current.Type is not TokenType.GROUPS)
        {
            baseName = _parser.Advance().Value;
        }

        var partitionBy = new List<Expression>();
        if (_parser.Match(TokenType.PARTITION))
        {
            _parser.Consume(TokenType.BY, "Expected 'BY' after 'PARTITION'");
            partitionBy.Add(_parser.ParseExpression());
            while (_parser.Match(TokenType.COMMA))
            {
                partitionBy.Add(_parser.ParseExpression());
            }
        }

        var orderBy = new List<OrderByClause>();
        if (_parser.Match(TokenType.ORDER))
        {
            _parser.Consume(TokenType.BY, "Expected 'BY' after 'ORDER'");
            do
            {
                var orderExpr = _parser.ParseExpression();
                bool descending = false;
                if (_parser.Match(TokenType.DESC)) descending = true;
                else _parser.Match(TokenType.ASC);
                orderBy.Add(new OrderByClause(orderExpr, descending, _parser.ParseNullsPlacement()));
            } while (_parser.Match(TokenType.COMMA));
        }

        WindowFrame? frame = null;
        if (_parser.Match(TokenType.ROWS) || _parser.Match(TokenType.RANGE) || _parser.Match(TokenType.GROUPS))
        {
            var frameType = _parser.Previous.Type switch
            {
                TokenType.ROWS => WindowFrameType.ROWS,
                TokenType.GROUPS => WindowFrameType.GROUPS,
                _ => WindowFrameType.RANGE
            };
            if (_parser.Match(TokenType.BETWEEN))
            {
                var startBound = ParseFrameBound();
                _parser.Consume(TokenType.AND, "Expected 'AND' in BETWEEN frame");
                var endBound = ParseFrameBound();
                frame = new WindowFrame(frameType, startBound.Type, startBound.Value, endBound.Type, endBound.Value);
            }
            else
            {
                var bound = ParseFrameBound();
                frame = new WindowFrame(frameType, bound.Type, bound.Value);
            }

            if (_parser.Match(TokenType.EXCLUDE))
            {
                frame = frame with { Exclusion = ParseFrameExclusion() };
            }
        }
        else if (orderBy.Count > 0)
        {
            // Standard SQL behavior: default frame for ORDER BY is RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW
            frame = new WindowFrame(WindowFrameType.RANGE, WindowFrameBoundType.UNBOUNDED_PRECEDING, null, WindowFrameBoundType.CURRENT_ROW, null);
        }

        return new WindowClause(partitionBy, orderBy, frame)
        {
            BaseName = baseName,
            Line = startToken.Line,
            Column = startToken.Column,
            EndLine = _parser.LastTokenEndLine,
            EndColumn = _parser.LastTokenEndColumn
        };
    }

    private SubstringExpression ParseSubstring()
    {
        var t = _parser.Previous;
        _parser.Consume(TokenType.LPAREN, "Expected '(' after SUBSTRING");
        var str = _parser.ParseExpression();

        Expression start;
        Expression? length = null;

        if (_parser.Match(TokenType.FROM))
        {
            start = _parser.ParseExpression();
            if (_parser.Match(TokenType.FOR))
            {
                length = _parser.ParseExpression();
            }
        }
        else
        {
            _parser.Consume(TokenType.COMMA, "Expected ',' or 'FROM' in SUBSTRING");
            start = _parser.ParseExpression();
            if (_parser.Match(TokenType.COMMA))
            {
                length = _parser.ParseExpression();
            }
        }

        _parser.Consume(TokenType.RPAREN, "Expected ')' after SUBSTRING arguments");
        return new SubstringExpression(str, start, length) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
    }

    private PositionExpression ParsePosition()
    {
        var t = _parser.Previous;
        _parser.Consume(TokenType.LPAREN, "Expected '(' after POSITION");
        var substr = ParseTerm();
        _parser.Consume(TokenType.IN, "Expected 'IN' in POSITION");
        var str = _parser.ParseExpression();
        _parser.Consume(TokenType.RPAREN, "Expected ')' after POSITION arguments");
        return new PositionExpression(substr, str) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
    }

    private ExtractExpression ParseExtract()
    {
        var t = _parser.Previous;
        _parser.Consume(TokenType.LPAREN, "Expected '(' after EXTRACT");
        var field = _parser.Advance().Value; // e.g. YEAR, MONTH
        _parser.Consume(TokenType.FROM, "Expected 'FROM' in EXTRACT");
        var source = _parser.ParseExpression();
        _parser.Consume(TokenType.RPAREN, "Expected ')' after EXTRACT arguments");
        return new ExtractExpression(field, source) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
    }

    private OverlayExpression ParseOverlay()
    {
        var t = _parser.Previous;
        _parser.Consume(TokenType.LPAREN, "Expected '(' after OVERLAY");
        var str = _parser.ParseExpression();
        _parser.Consume(TokenType.PLACING, "Expected 'PLACING' in OVERLAY");
        var overlay = _parser.ParseExpression();
        _parser.Consume(TokenType.FROM, "Expected 'FROM' in OVERLAY");
        var start = _parser.ParseExpression();
        Expression? length = null;
        if (_parser.Match(TokenType.FOR))
        {
            length = _parser.ParseExpression();
        }
        _parser.Consume(TokenType.RPAREN, "Expected ')' after OVERLAY arguments");
        return new OverlayExpression(str, overlay, start, length) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
    }

    private TrimExpression ParseTrim()
    {
        var t = _parser.Previous;
        _parser.Consume(TokenType.LPAREN, "Expected '(' after TRIM");

        TrimType type = TrimType.BOTH;
        Expression? characters = null;

        if (_parser.Match(TokenType.LEADING)) type = TrimType.LEADING;
        else if (_parser.Match(TokenType.TRAILING)) type = TrimType.TRAILING;
        else if (_parser.Match(TokenType.BOTH)) type = TrimType.BOTH;

        if (type != TrimType.BOTH || _parser.Current.Type != TokenType.FROM)
        {
            if (_parser.Current.Type != TokenType.FROM)
            {
                characters = _parser.ParseExpression();
            }
        }

        if (_parser.Match(TokenType.FROM))
        {
            var str = _parser.ParseExpression();
            _parser.Consume(TokenType.RPAREN, "Expected ')' after TRIM arguments");
            return new TrimExpression(type, characters, str) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
        else
        {
            // Simple TRIM(expr) case
            var str = characters ?? _parser.ParseExpression();
            _parser.Consume(TokenType.RPAREN, "Expected ')' after TRIM");
            return new TrimExpression(TrimType.BOTH, null, str) { Line = t.Line, Column = t.Column, EndLine = _parser.LastTokenEndLine, EndColumn = _parser.LastTokenEndColumn };
        }
    }

    private WindowFrameBound ParseFrameBound()
    {
        if (_parser.Match(TokenType.CURRENT))
        {
            _parser.Consume(TokenType.ROW, "Expected 'ROW' after 'CURRENT'");
            return new WindowFrameBound(WindowFrameBoundType.CURRENT_ROW);
        }
        if (_parser.Match(TokenType.UNBOUNDED))
        {
            if (_parser.Match(TokenType.PRECEDING)) return new WindowFrameBound(WindowFrameBoundType.UNBOUNDED_PRECEDING);
            _parser.Consume(TokenType.FOLLOWING, "Expected 'FOLLOWING' after 'UNBOUNDED'");
            return new WindowFrameBound(WindowFrameBoundType.UNBOUNDED_FOLLOWING);
        }

        var val = ParseExpression();
        if (_parser.Match(TokenType.PRECEDING)) return new WindowFrameBound(WindowFrameBoundType.PRECEDING, val);
        if (_parser.Match(TokenType.FOLLOWING)) return new WindowFrameBound(WindowFrameBoundType.FOLLOWING, val);

        throw new SyntaxException("Expected PRECEDING, FOLLOWING, CURRENT ROW, or UNBOUNDED", _parser.Current.Line, _parser.Current.Column);
    }

    private WindowFrameExclusion ParseFrameExclusion()
    {
        if (_parser.Match(TokenType.CURRENT))
        {
            _parser.Consume(TokenType.ROW, "Expected ROW after EXCLUDE CURRENT");
            return WindowFrameExclusion.CurrentRow;
        }

        if (_parser.Match(TokenType.GROUP)) return WindowFrameExclusion.Group;
        if (_parser.Match(TokenType.TIES)) return WindowFrameExclusion.Ties;
        if (_parser.Match(TokenType.NO))
        {
            _parser.Consume(TokenType.OTHERS, "Expected OTHERS after EXCLUDE NO");
            return WindowFrameExclusion.NoOthers;
        }

        throw new SyntaxException("Expected CURRENT ROW, GROUP, TIES, or NO OTHERS after EXCLUDE", _parser.Current.Line, _parser.Current.Column);
    }

    private struct WindowFrameBound
    {
        public WindowFrameBoundType Type { get; }
        public Expression? Value { get; }
        public WindowFrameBound(WindowFrameBoundType type, Expression? value = null) { Type = type; Value = value; }
    }
}
