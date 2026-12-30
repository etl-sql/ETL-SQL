using System;
using System.Collections.Generic;

using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Parser;
/// <summary>
/// Recursive descent parser for the ETL-SQL language.
/// Orchestrates expression and statement parsing.
/// </summary>
public class Parser : IParser
{
    private readonly List<Token> _tokens;
    private int _position;
    private readonly string _source;
    // Monotonic counter for generated aliases of unnamed subqueries. A per-parser counter guarantees
    // uniqueness within a parse; the previous `new Random().Next(1000,9999)` was clock-seeded per call
    // over only 9,000 values and could collide (producing ambiguous aliases / wrong resolution).
    private int _generatedAliasCounter;
    private readonly ExpressionParser _expressionParser;
    private readonly StatementParser _statementParser;
    // Each '(' around a query adds a stack frame; without a cap, a script of a few thousand '('
    // overflows the stack, which no catch can handle, and takes the whole host process down.
    private const int MaxQueryNestingDepth = 100;
    private int _queryNestingDepth;
    private const int MaxStatementDepth = 100;
    private int _statementDepth;

    private static readonly HashSet<TokenType> IdentifierTokens = new()
    {
        TokenType.IDENTIFIER, TokenType.LINEAGE, TokenType.FILE, TokenType.DIRECTORY,
        TokenType.SFTP, TokenType.FTP_CONN, TokenType.FLATFILE, TokenType.JSON, TokenType.XML,
        TokenType.EXCEL, TokenType.AZURE_BLOB, TokenType.SYSDATE, TokenType.CURRENT_TIMESTAMP,
        TokenType.CURRENT_DATE, TokenType.CURRENT_TIME, TokenType.YEAR, TokenType.MONTH,
        TokenType.DAY, TokenType.HOUR, TokenType.MINUTE, TokenType.SECOND,
        TokenType.TELEMETRY, TokenType.POSITION, TokenType.FORMAT, TokenType.TARGET,
        TokenType.TYPE, TokenType.VERSION, TokenType.SOURCE, TokenType.MATCHED,
        TokenType.TABLE, TokenType.TAG, TokenType.VALUE, TokenType.BITS,
        TokenType.ALGORITHM, TokenType.PASSPHRASE, TokenType.COMMENT, TokenType.DATE,
        TokenType.GETDATE, TokenType.RETURNS, TokenType.CONFIG, TokenType.CLOSE,
        TokenType.MIN, TokenType.MAX, TokenType.SUM, TokenType.AVG, TokenType.COUNT,
        TokenType.EVERY,
        TokenType.STEP, TokenType.TOP, TokenType.BOTTOM, TokenType.LEFT, TokenType.RIGHT,
        TokenType.ASC, TokenType.DESC, TokenType.FIRST, TokenType.NEXT, TokenType.ONLY,
        TokenType.NO, TokenType.OTHERS,
        TokenType.ENABLE, TokenType.DISABLE, TokenType.TRIGGER, TokenType.EXPORT
    };

    private static readonly HashSet<string> AggregateFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX"
    };


    private static readonly HashSet<TokenType> DataTypeTokens = new()
    {
        TokenType.TIME, TokenType.JSON, TokenType.XML, TokenType.DATETIME, TokenType.CHAR,
        TokenType.INT, TokenType.INTEGER, TokenType.BIGINT, TokenType.SMALLINT, TokenType.TINYINT,
        TokenType.BIT, TokenType.BOOLEAN, TokenType.BOOL, TokenType.DECIMAL, TokenType.NUMERIC,
        TokenType.MONEY, TokenType.SMALLMONEY, TokenType.FLOAT, TokenType.REAL, TokenType.DOUBLE,
        TokenType.DATE, TokenType.DATETIME2, TokenType.SMALLDATETIME, TokenType.DATETIMEOFFSET,
        TokenType.TIMESTAMP, TokenType.VARCHAR, TokenType.NCHAR, TokenType.NVARCHAR,
        TokenType.TEXT, TokenType.NTEXT, TokenType.BINARY, TokenType.VARBINARY, TokenType.IMAGE,
        TokenType.UNIQUEIDENTIFIER, TokenType.UUID, TokenType.GUID, TokenType.GEOMETRY,
        TokenType.GEOGRAPHY, TokenType.HIERARCHYID, TokenType.VARIANT, TokenType.SQL_VARIANT,
        TokenType.ANY, TokenType.TABLE, TokenType.STRING, TokenType.SENSITIVE, TokenType.SECRET,
        TokenType.VARCHAR2, TokenType.MINMAX, TokenType.MARKDOWN, TokenType.PATH, TokenType.RELDATE
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="Parser"/> class with the specified tokens.
    /// </summary>
    /// <param name="tokens">The list of tokens to parse.</param>
    public Parser(List<Token> tokens, string source = "")
    {
        _tokens = tokens;
        _source = source;
        _position = 0;
        _expressionParser = new ExpressionParser(this);
        _statementParser = new StatementParser(this);
    }

    public Token Current => _position < _tokens.Count ? _tokens[_position] : _tokens[^1];
    public Token Peek => _position + 1 < _tokens.Count ? _tokens[_position + 1] : _tokens[^1];
    public Token Peek2 => _position + 2 < _tokens.Count ? _tokens[_position + 2] : _tokens[^1];
    public Token Previous => _position > 0 ? _tokens[_position - 1] : _tokens[0];

    public Token LookAhead(int distance)
    {
        int pos = _position + distance;
        if (pos < 0) return _tokens[0];
        if (pos >= _tokens.Count) return _tokens[^1];
        return _tokens[pos];
    }

    public int LastTokenEndLine { get; private set; }
    public int LastTokenEndColumn { get; private set; }
    public int LastTokenEndOffset { get; private set; }

    public void Backtrack()
    {
        if (_position > 0) _position--;
        // Minimal backtracking won't break simple range tracking for now.
        // In a better parser, we'd store a history of end positions.
    }

    public Token Advance()
    {
        var token = Current;
        if (token.Type != TokenType.EOF)
        {
            LastTokenEndLine = token.EndLine;
            LastTokenEndColumn = token.EndColumn;
            LastTokenEndOffset = token.EndOffset;
            _position++;
        }
        return token;
    }

    public bool Match(TokenType type)
    {
        if (Current.Type == type)
        {
            Advance();
            return true;
        }
        return false;
    }

    public Token Consume(TokenType type, string message)
    {
        if (Current.Type == type)
        {
            var t = Advance();
            return t;
        }
        throw Unexpected(message);
    }

    public Token ConsumeIdentifier(string message)
    {
        if (IsIdentifier(Current)) return Advance();
        throw Unexpected(message);
    }

    // COMPAT_BREAK: 0.24 — SELECT a 1 was a with the name 1, so a missing comma or operator gave no error (#454).
    /// <summary>Whether the token can name a column or a table. <see cref="IsIdentifier"/> also accepts numbers and variables.</summary>
    private bool IsAlias(Token token) =>
        token.Type is not (TokenType.NUMBER or TokenType.FLOAT_NUMBER or TokenType.VARIABLE or TokenType.BANG) && IsIdentifier(token);

    private Token ConsumeAlias(string message) => IsAlias(Current) ? Advance() : throw Unexpected(message);

    /// <summary>The error for the current token. A character that is not part of the language gets its own message (#416).</summary>
    public SyntaxException Unexpected(string message)
    {
        var text = message.Length == 0 ? "&" : Current.Value;
        if (message.Length == 0 || Current.Type == TokenType.UNKNOWN || Current.Type == TokenType.REGEX_MATCH && text == "~")
        {
            var advice = text switch
            {
                "|" => " Use BITOR(a, b), or || to join text.",
                "&" => " Use BITAND(a, b).",
                "^" => " Use BITXOR(a, b), or POWER(a, b).",
                "~" => " Use BITNOT(a).",
                "`" => " Write a quoted name as [name] or \"name\".",
                "‘" or "’" or "“" or "”" => " Use a straight single quote for text.",
                "«" or "»" => " Replace the snippet placeholder «...» with your own name or value.",
                _ => "",
            };
            message = $"'{text}' is not part of the language.{advice}";
        }
        return new SyntaxException(message, Current.Line, Current.Column);
    }

    public bool IsIdentifier(Token token)
    {
        if (token.Type == TokenType.UNKNOWN) return false;
        if (IsNaturalJoin(token)) return false;

        // Context-aware keyword handling for common join/set keywords used as identifiers/aliases.
        // This allows patterns like "FROM #SmallTable inner" while preserving "INNER JOIN".
        if ((token.Type >= TokenType.JOIN && token.Type <= TokenType.INTERSECT) || IsJoinOrSetWord(token.Value))
        {
            // JOIN, UNION, EXCEPT, INTERSECT are strictly reserved as clause starters.
            if (token.Type == TokenType.JOIN || token.Type == TokenType.UNION ||
                token.Type == TokenType.EXCEPT || token.Type == TokenType.INTERSECT ||
                token.Value.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
                token.Value.Equals("UNION", StringComparison.OrdinalIgnoreCase) ||
                token.Value.Equals("EXCEPT", StringComparison.OrdinalIgnoreCase) ||
                token.Value.Equals("INTERSECT", StringComparison.OrdinalIgnoreCase))
                return false;

            // MINUS before a query is the set operation. As an alias, it made two statements of a MINUS SELECT b.
            if (token.Value.Equals("MINUS", StringComparison.OrdinalIgnoreCase)
                && (Peek.Type is TokenType.SELECT or TokenType.ALL or TokenType.DISTINCT
                    || (Peek.Type == TokenType.LPAREN && Peek2.Type is TokenType.SELECT or TokenType.LPAREN or TokenType.WITH)))
                return false;

            // Join modifiers (INNER, LEFT, etc.) can be aliases if they are not followed
            // by tokens that unambiguously start a JOIN clause.
            var next = Peek;
            if (next.Type == TokenType.JOIN || next.Type == TokenType.HASH ||
                next.Type == TokenType.LOOP || next.Type == TokenType.MERGE ||
                next.Type == TokenType.APPLY || next.Type == TokenType.OUTER ||
                next.Type == TokenType.INNER || next.Type == TokenType.LEFT ||
                next.Type == TokenType.RIGHT || next.Type == TokenType.FULL ||
                next.Type == TokenType.CROSS || next.Type == TokenType.SEMI ||
                next.Type == TokenType.ANTI ||
                IsJoinStarterWord(next.Value))
                return false;

            return true;
        }

        if (IdentifierTokens.Contains(token.Type)) return true;
        if (token.Type == TokenType.EOF) return false;

        // Connector types from metadata are always valid identifiers
        if (LanguageMetadata.IsConnectorType(token.Value)) return true;

        // Data types are allowed as identifiers in many contexts
        if (IsDataType(token.Type)) return true;

        // Report-SQL and overlay tokens are contextual: reserved inside their own clauses,
        // but should be allowed as identifiers/function names elsewhere.
        if (token.Type >= TokenType.VISUAL && token.Type <= TokenType.ICON_SET)
            return true;


        // Symbols and operators should never be identifiers.
        if (token.Type >= TokenType.STAR && token.Type < TokenType.VISUAL) return false;

        // Specific keyword exceptions
        var val = token.Value;
        if (val.Equals("VALUE", StringComparison.OrdinalIgnoreCase)) return true;
        if (val.Equals("EMAIL", StringComparison.OrdinalIgnoreCase)) return true;

        if (!IsKeyword(val)) return true;

        return false;
    }

    private static bool IsJoinOrSetWord(string value)
        => value.Equals("JOIN", StringComparison.OrdinalIgnoreCase)
        || value.Equals("INNER", StringComparison.OrdinalIgnoreCase)
        || value.Equals("LEFT", StringComparison.OrdinalIgnoreCase)
        || value.Equals("RIGHT", StringComparison.OrdinalIgnoreCase)
        || value.Equals("OUTER", StringComparison.OrdinalIgnoreCase)
        || value.Equals("FULL", StringComparison.OrdinalIgnoreCase)
        || value.Equals("CROSS", StringComparison.OrdinalIgnoreCase)
        || value.Equals("APPLY", StringComparison.OrdinalIgnoreCase)
        || value.Equals("SEMI", StringComparison.OrdinalIgnoreCase)
        || value.Equals("ANTI", StringComparison.OrdinalIgnoreCase)
        || value.Equals("HASH", StringComparison.OrdinalIgnoreCase)
        || value.Equals("LOOP", StringComparison.OrdinalIgnoreCase)
        || value.Equals("MERGE", StringComparison.OrdinalIgnoreCase)
        || value.Equals("UNION", StringComparison.OrdinalIgnoreCase)
        || value.Equals("EXCEPT", StringComparison.OrdinalIgnoreCase)
        || value.Equals("MINUS", StringComparison.OrdinalIgnoreCase)
        || value.Equals("INTERSECT", StringComparison.OrdinalIgnoreCase);

    private static bool IsJoinStarterWord(string value)
        => value.Equals("JOIN", StringComparison.OrdinalIgnoreCase)
        || value.Equals("INNER", StringComparison.OrdinalIgnoreCase)
        || value.Equals("LEFT", StringComparison.OrdinalIgnoreCase)
        || value.Equals("RIGHT", StringComparison.OrdinalIgnoreCase)
        || value.Equals("OUTER", StringComparison.OrdinalIgnoreCase)
        || value.Equals("FULL", StringComparison.OrdinalIgnoreCase)
        || value.Equals("CROSS", StringComparison.OrdinalIgnoreCase)
        || value.Equals("APPLY", StringComparison.OrdinalIgnoreCase)
        || value.Equals("HASH", StringComparison.OrdinalIgnoreCase)
        || value.Equals("LOOP", StringComparison.OrdinalIgnoreCase)
        || value.Equals("MERGE", StringComparison.OrdinalIgnoreCase)
        || value.Equals("SEMI", StringComparison.OrdinalIgnoreCase)
        || value.Equals("ANTI", StringComparison.OrdinalIgnoreCase);

    public bool IsDataType(TokenType type) => DataTypeTokens.Contains(type);

    /// <summary>
    /// Parses the entire token stream into a <see cref="Script"/> object.
    /// </summary>
    /// <returns>A script containing the parsed statements and any diagnostics.</returns>
    public Script Parse()
    {
        var script = new Script { SourceText = _source };

        // Capture script metadata from header comments (/* @tag: v */ or -- @tag: v)
        while (Current.Type == TokenType.COLUMN_TAG)
        {
            var content = Advance().Value;
            // Normalize embedded newlines to semicolons so ParseMetadataTags handles
            // both block-comment multi-line format and semicolon-separated inline format
            var normalized = content.Replace('\r', ';').Replace('\n', ';');
            ParseMetadataTags(normalized, script.Metadata);
        }

        while (Current.Type != TokenType.EOF)
        {
            try
            {
                if (Match(TokenType.SEMICOLON)) continue;
                if (Current.Type == TokenType.COLUMN_TAG) { Advance(); continue; } // Skip inline tags

                script.Statements.Add(ParseStatement());
            }
            catch (SyntaxException ex)
            {
                script.Diagnostics.Add(new Diagnostic(ex.Message, ex.Line, ex.Column, DiagnosticSeverity.Error, "SYNTAX"));
                // Error recovery: skip to next semicolon or EOF
                while (Current.Type != TokenType.EOF && Current.Type != TokenType.SEMICOLON)
                {
                    Advance();
                }
                if (Current.Type == TokenType.SEMICOLON) Advance();
            }
            catch (Exception ex)
            {
                script.Diagnostics.Add(new Diagnostic(ex.Message, Current.Line, Current.Column, DiagnosticSeverity.Error, "INTERNAL"));
                // Fallback for unexpected errors
                if (Current.Type != TokenType.EOF) Advance();
            }
        }
        ValidateGotoScoping(script);
        return script;
    }

    /// <summary>Parses a single statement from the current position.</summary>
    public Statement ParseStatement()
    {
        ETL_SQL.Core.Common.StackGuard.Check(Current.Line, Current.Column);
        if (_statementDepth >= MaxStatementDepth)
            throw new SyntaxException($"Statement nesting exceeds the maximum supported depth of {MaxStatementDepth}.", Current.Line, Current.Column);
        var startToken = Current;
        var startOffset = startToken.Offset;
        var startLine = startToken.Line;
        var startColumn = startToken.Column;

        _statementDepth++;
        Statement stmt;
        try { stmt = _statementParser.ParseStatement(); }
        finally { _statementDepth--; }

        var endOffset = LastTokenEndOffset > 0 ? LastTokenEndOffset : (Previous.EndOffset > 0 ? Previous.EndOffset : startOffset);
        var endLine = LastTokenEndLine > 0 ? LastTokenEndLine : (Previous.EndLine > 0 ? Previous.EndLine : startLine);
        var endColumn = LastTokenEndColumn > 0 ? LastTokenEndColumn : (Previous.EndColumn > 0 ? Previous.EndColumn : startColumn);

        return stmt with
        {
            StartOffset = stmt.StartOffset > 0 ? stmt.StartOffset : startOffset,
            EndOffset = stmt.EndOffset > 0 ? stmt.EndOffset : endOffset,
            Line = stmt.Line > 0 ? stmt.Line : startLine,
            Column = stmt.Column > 0 ? stmt.Column : startColumn,
            EndLine = stmt.EndLine > 0 ? stmt.EndLine : endLine,
            EndColumn = stmt.EndColumn > 0 ? stmt.EndColumn : endColumn
        };
    }


    /// <summary>
    /// Returns true if the current position begins a query expression (<c>SELECT</c>, <c>WITH</c>,
    /// or a parenthesized query term / set operation).
    /// </summary>
    public bool IsQueryStart()
    {
        if (Current.Type == TokenType.SELECT || Current.Type == TokenType.WITH)
            return true;
        return Current.Type == TokenType.LPAREN && IsParenthesizedQueryAt(0, requireFollowingQueryContext: true);
    }

    public bool IsInsertQueryStart()
    {
        if (Current.Type != TokenType.LPAREN) return false;
        var next = LookAhead(1);
        if (next.Type == TokenType.SELECT || next.Type == TokenType.WITH)
            return true;
        return next.Type == TokenType.LPAREN && IsParenthesizedQueryAt(1, requireFollowingQueryContext: true);
    }

    private bool IsParenthesizedQueryAt(int offset, bool requireFollowingQueryContext, int nesting = 0)
    {
        if (LookAhead(offset).Type != TokenType.LPAREN) return false;

        var inner = LookAhead(offset + 1);
        if (inner.Type == TokenType.LPAREN)
        {
            // Deeper than ParseQueryTerm accepts is not a query start; whatever parses it next
            // reports the depth instead of this lookahead overflowing the stack.
            if (nesting >= MaxQueryNestingDepth
                || !IsParenthesizedQueryAt(offset + 1, requireFollowingQueryContext: true, nesting + 1))
                return false;
        }
        else if (inner.Type != TokenType.SELECT && inner.Type != TokenType.WITH)
        {
            return false;
        }

        int depth = 1;
        int i = offset + 1;
        while (depth > 0)
        {
            var tok = LookAhead(i);
            if (tok.Type == TokenType.EOF) return false;
            if (tok.Type == TokenType.LPAREN) depth++;
            else if (tok.Type == TokenType.RPAREN) depth--;
            i++;
        }

        if (!requireFollowingQueryContext) return true;
        var after = LookAhead(i);
        return after.Type == TokenType.RPAREN
            || after.Type == TokenType.UNION
            || after.Type == TokenType.EXCEPT
            || after.Type == TokenType.INTERSECT
            || (after.Type == TokenType.IDENTIFIER && after.Value.Equals("MINUS", StringComparison.OrdinalIgnoreCase));
    }

    public Statement AttachCtes(Statement stmt, List<CteDefinition> ctes, bool isRecursive)
    {
        var mergedCtes = stmt.Ctes is { Count: > 0 }
            ? ctes.Concat(stmt.Ctes).ToList()
            : ctes;
        stmt = stmt with { Ctes = mergedCtes };
        if (isRecursive)
        {
            stmt = stmt switch
            {
                SelectStatement select => select with { IsRecursive = true },
                SetOperationStatement setOp => setOp with { IsRecursive = true },
                _ => stmt
            };
        }
        return stmt;
    }

    private const int LongestPlainUnion = 40;

    /// <summary>
    /// Makes a balanced tree of a long run of the same UNION, which gives the same rows in the same order. The tree of
    /// 1,000 parts is then 10 deep, not 1,000 (#361). The last part stays on its own: a recursive CTE needs it there.
    /// A short run keeps its shape, because the hash of a script depends on it.
    /// </summary>
    private static Statement Balance(Statement query, List<SetOperationStatement> run)
    {
        if (run.Count <= LongestPlainUnion) return query;
        var parts = new List<Statement> { run[0].Left };
        parts.AddRange(run.Take(run.Count - 1).Select(operation => operation.Right));
        return new SetOperationStatement(Join(0, parts.Count), run[0].Operation, run[^1].Right);

        Statement Join(int start, int end) => end - start == 1
            ? parts[start]
            : new SetOperationStatement(Join(start, (start + end) / 2), run[0].Operation, Join((start + end) / 2, end));
    }

    /// <summary>Parses a query expression (optional WITH clause, SELECT/parenthesized terms, and set operations).</summary>
    public Statement ParseQuery()
    {
        ETL_SQL.Core.Common.StackGuard.Check(Current.Line, Current.Column);
        bool isRecursive = false;
        List<CteDefinition>? ctes = null;
        if (Match(TokenType.WITH))
        {
            isRecursive = Match(TokenType.RECURSIVE);
            ctes = _statementParser.ParseCtes();
        }

        var left = ParseQueryTerm();
        var run = new List<SetOperationStatement>();
        var steps = 0;
        QueryTail? tail = null;

        while (AtSetOperator())
        {
            var op = SetOpType.UNION;
            bool byName = false;
            if (Match(TokenType.UNION))
            {
                op = MatchSetQuantifier() ? SetOpType.UNION_ALL : SetOpType.UNION;
                if (Current.Type == TokenType.BY) { Advance(); ConsumeWord("NAME", "Expected 'NAME' after 'BY'"); byName = true; }
            }
            else if (Match(TokenType.EXCEPT))
            {
                op = MatchSetQuantifier() ? SetOpType.EXCEPT_ALL : SetOpType.EXCEPT;
            }
            else if (Match(TokenType.INTERSECT))
            {
                op = MatchSetQuantifier() ? SetOpType.INTERSECT_ALL : SetOpType.INTERSECT;
            }
            else // MINUS — Oracle/DuckDB alias for EXCEPT
            {
                Advance();
                op = MatchSetQuantifier() ? SetOpType.EXCEPT_ALL : SetOpType.EXCEPT;
            }

            var right = ParseLaterTerm();
            // COMPAT_BREAK: 0.24 — INTERSECT runs before UNION and EXCEPT. All of them used to run from left to right (#378).
            while (op is not (SetOpType.INTERSECT or SetOpType.INTERSECT_ALL) && Match(TokenType.INTERSECT))
            {
                right = new SetOperationStatement(right, MatchSetQuantifier() ? SetOpType.INTERSECT_ALL : SetOpType.INTERSECT, ParseLaterTerm());
                steps++;
            }
            if (run.Count > 0 && (run[^1].Operation != op || byName))
            {
                left = Balance(left, run);
                run.Clear();
            }
            var operation = new SetOperationStatement(left, op, right) { ByName = byName };
            if (byName || op is not (SetOpType.UNION or SetOpType.UNION_ALL)) steps++;
            else if (run.Count == 0) steps++;
            if (steps > MaxQueryNestingDepth)
                throw new SyntaxException(
                    $"The query has more than {MaxQueryNestingDepth} set operations that cannot be combined. Split it with #temp tables.",
                    Current.Line, Current.Column);
            if (!byName && op is SetOpType.UNION or SetOpType.UNION_ALL) run.Add(operation);
            left = operation;
        }
        left = Balance(left, run);
        if (left is SetOperationStatement whole)
        {
            if (tail == null && Current.Type is TokenType.ORDER or TokenType.LIMIT or TokenType.OFFSET or TokenType.FETCH && whole.Tail == null)
                tail = ParseQueryTail();
            if (tail != null) left = whole with { Tail = tail };
        }

        if (ctes != null)
        {
            left = AttachCtes(left, ctes, isRecursive);
        }

        // Global semicolon consumption for top level queries
        if (Current.Type == TokenType.SEMICOLON) Advance();
        return left;

        Statement ParseLaterTerm()
        {
            var isBareSelect = Current.Type == TokenType.SELECT;
            _keepOrderPositions = isBareSelect;
            var term = ParseQueryTerm();
            if (!isBareSelect) return term;
            if (AtSetOperator()) return ResolveOrderPositions((SelectStatement)term);
            (term, tail) = TakeTail((SelectStatement)term);
            return term;
        }
    }

    /// <summary>Reads the optional <c>ALL</c> or <c>DISTINCT</c> of a set operation. True for <c>ALL</c>.</summary>
    private bool MatchSetQuantifier()
    {
        if (Match(TokenType.ALL)) return true;
        Match(TokenType.DISTINCT);
        return false;
    }

    private bool AtSetOperator() =>
        Current.Type is TokenType.UNION or TokenType.EXCEPT or TokenType.INTERSECT || IsMinusKeyword();

    // Set while the next SELECT is a part of a set operation, where ORDER BY 1 is a column of the whole result.
    private bool _keepOrderPositions;

    /// <summary>
    /// <c>a UNION b ORDER BY x LIMIT 1</c> sorts and limits the whole result. Before #364, only the rows of <c>b</c> were.
    /// Parentheses keep the clauses with one SELECT.
    /// </summary>
    private (Statement Select, QueryTail? Tail) TakeTail(SelectStatement last)
    {
        if (last is { OrderBy: null, OrderByAll: false, LimitCount: null, Offset: null }) return (last, null);
        if (last.WithTies && last.TopCount != null)
            throw new SyntaxException("TOP ... WITH TIES needs its own ORDER BY. Put this SELECT in parentheses.", last.Line, last.Column);
        if (last.Sample != null)
            throw new SyntaxException("USING SAMPLE after ORDER BY, LIMIT or OFFSET needs parentheses around this SELECT.", last.Line, last.Column);
        return (last with { OrderBy = null, OrderByAll = false, OrderByAllDescending = false, LimitCount = null, Offset = null, WithTies = false },
            new QueryTail(last.OrderBy, last.OrderByAll, last.OrderByAllDescending, last.LimitCount, last.Offset, last.WithTies));
    }

    private Statement ParseQueryTerm()
    {
        if (Match(TokenType.SELECT))
            return ParseSelectBody();

        if (Match(TokenType.LPAREN))
        {
            if (++_queryNestingDepth > MaxQueryNestingDepth)
            {
                _queryNestingDepth--;
                throw new SyntaxException(
                    $"Query nesting exceeds the maximum supported depth of {MaxQueryNestingDepth}.",
                    Current.Line, Current.Column);
            }
            try
            {
                var inner = ParseQuery();
                Consume(TokenType.RPAREN, "Expected ')' after parenthesized query");
                return inner;
            }
            finally
            {
                _queryNestingDepth--;
            }
        }

        throw new SyntaxException("Expected SELECT or '(' in query expression", Current.Line, Current.Column);
    }

    public string CaptureRawBlock()
    {
        // Assumes Current is BEGIN
        var startToken = Consume(TokenType.BEGIN, "Expected BEGIN");
        int depth = 1;
        var tokens = new List<Token>();
        var previous = startToken.Type;

        while (depth > 0 && Current.Type != TokenType.EOF)
        {
            depth += RawBlockDepthDelta(previous, Current, Peek);

            if (depth == 0) break;
            previous = Current.Type;
            tokens.Add(Advance());
        }

        var endToken = Consume(TokenType.END, "Expected END");

        if (!string.IsNullOrEmpty(_source))
            return ReconstructFromSource(startToken, endToken);

        // Fallback: reconstruct from tokens if source is missing
        return string.Join(" ", tokens.Select(t => t.Type == TokenType.STRING_LITERAL ? $"'{t.Value.Replace("'", "''")}'" : t.Value));
    }

    /// <summary>
    /// How a token moves the nesting depth of a raw <c>BEGIN ... END</c> block. <c>CASE</c> opens
    /// a level that its <c>END</c> closes, so <c>CASE WHEN ... END</c> inside the block does not end
    /// it early. A <c>CASE</c> straight after <c>END</c> is the procedural <c>END CASE</c> closer,
    /// whose <c>END</c> already closed the level. A <c>BEGIN</c> that starts a transaction
    /// (<c>BEGIN TRANSACTION</c>, <c>BEGIN;</c>) opens nothing, so its block still closes.
    /// </summary>
    internal static int RawBlockDepthDelta(TokenType previous, Token current, Token next) => current.Type switch
    {
        TokenType.BEGIN when NativeBlockScanner.StartsTransaction(next.Type == TokenType.SEMICOLON ? ";" : next.Value) => 0,
        TokenType.BEGIN => 1,
        TokenType.CASE when previous != TokenType.END => 1,
        TokenType.END => -1,
        _ => 0
    };

    private string ReconstructFromSource(Token startToken, Token endToken)
    {
        if (string.IsNullOrEmpty(_source)) return "";
        int start = startToken.EndOffset;
        int end = endToken.Offset;
        if (start < 0 || end > _source.Length || start > end) return "";
        return _source.Substring(start, end - start).Trim();
    }

    private Statement ParseSelectBody()
    {
        var keepOrderPositions = _keepOrderPositions;
        _keepOrderPositions = false;
        var startToken = Current;
        bool isDistinct = Match(TokenType.DISTINCT);
        if (!isDistinct) Match(TokenType.ALL);
        Expression? topCount = null;
        bool isTopPercent = false;
        bool withTies = false;
        if (Match(TokenType.TOP))
        {
            bool hasParen = Match(TokenType.LPAREN);
            if (Current.Type == TokenType.NUMBER)
            {
                var t = Advance();
                topCount = new LiteralExpression(decimal.Parse(t.Value, System.Globalization.CultureInfo.InvariantCulture), TokenType.NUMBER) { Line = t.Line, Column = t.Column };
            }
            else if (Current.Type == TokenType.VARIABLE)
            {
                var t = Advance();
                topCount = new VariableExpression(t.Value) { Line = t.Line, Column = t.Column };
            }
            else throw new SyntaxException("Expected number or variable after TOP", Current.Line, Current.Column);

            if (hasParen) Consume(TokenType.RPAREN, "Expected ')' after TOP");

            if (Match(TokenType.PERCENT)) isTopPercent = true;
            if (Match(TokenType.WITH))
            {
                Consume(TokenType.TIES, "Expected 'TIES' after 'WITH' in TOP clause");
                withTies = true;
            }
        }

        // SELECT col1, col2, ... [INTO table] FROM table [WHERE cond]
        var columns = new List<SelectColumn>();
        TableReference? intoTable = null;

        columns.Add(ParseSelectColumn());
        while (Match(TokenType.COMMA))
        {
            if (AtClauseEnd()) break; // tolerate a trailing comma
            columns.Add(ParseSelectColumn());
        }
        if (Match(TokenType.INTO))
        {
            intoTable = ParseTableReference(allowAlias: false);
        }

        // Riverside: removed swallowed catch block to expose errors.
        TableReference? fromTable = null;
        bool hasExplicitFrom = false;
        var preJoins = new List<JoinClause>();
        if (Match(TokenType.FROM))
        {
            hasExplicitFrom = true;
            bool parenthesizedFrom = false;
            if (Current.Type == TokenType.LPAREN && Peek.Type != TokenType.VALUES && !IsParenthesizedQueryAt(0, requireFollowingQueryContext: false))
            {
                parenthesizedFrom = true;
                Consume(TokenType.LPAREN, "Expected '('");
            }

            fromTable = ParseTableReference();
            ParseCommasAndJoins(preJoins);
            if (parenthesizedFrom)
            {
                Consume(TokenType.RPAREN, "Expected ')' after parenthesized FROM/JOIN list");
                ParseCommasAndJoins(preJoins);
            }
        }
        else
        {
            // Internal "Dual" style table for empty FROM
            fromTable = new TableReference("DUAL");
        }
        if (!hasExplicitFrom)
        {
            RejectBareAggregateIdentifiers(columns);
        }

        var joins = preJoins;

        Expression? whereClause = null;
        if (Match(TokenType.WHERE))
        {
            whereClause = ParseExpression();
        }

        List<Expression>? groupBy = null;
        GroupingSetClause? groupingSet = null;
        bool isGroupByAll = false;
        if (Match(TokenType.GROUP))
        {
            Consume(TokenType.BY, "Expected 'BY' after 'GROUP'");
            if (Current.Type == TokenType.ROLLUP)
            {
                Advance();
                Consume(TokenType.LPAREN, "Expected '(' after ROLLUP");
                var cols = ParseCommaSeparatedExpressions().Select(key => ResolvePositionalReference(key, columns, "GROUP BY")).ToList();
                Consume(TokenType.RPAREN, "Expected ')' after ROLLUP columns");
                groupingSet = new GroupingSetClause(GroupingSetType.Rollup, new List<List<Expression>> { cols });
                groupBy = cols; // plain fallback columns (engine will expand)
            }
            else if (Current.Type == TokenType.CUBE)
            {
                Advance();
                Consume(TokenType.LPAREN, "Expected '(' after CUBE");
                var cols = ParseCommaSeparatedExpressions().Select(key => ResolvePositionalReference(key, columns, "GROUP BY")).ToList();
                Consume(TokenType.RPAREN, "Expected ')' after CUBE columns");
                groupingSet = new GroupingSetClause(GroupingSetType.Cube, new List<List<Expression>> { cols });
                groupBy = cols;
            }
            else if (Current.Type == TokenType.GROUPING && Peek.Type == TokenType.SETS)
            {
                Advance(); // GROUPING
                Advance(); // SETS
                Consume(TokenType.LPAREN, "Expected '(' after GROUPING SETS");
                var sets = new List<List<Expression>>();
                do
                {
                    Consume(TokenType.LPAREN, "Expected '(' for each grouping set");
                    var setExprs = new List<Expression>();
                    if (Current.Type != TokenType.RPAREN)
                    {
                        setExprs.Add(ResolvePositionalReference(ParseExpression(), columns, "GROUP BY"));
                        while (Match(TokenType.COMMA)) setExprs.Add(ResolvePositionalReference(ParseExpression(), columns, "GROUP BY"));
                    }
                    Consume(TokenType.RPAREN, "Expected ')' to close grouping set");
                    sets.Add(setExprs);
                } while (Match(TokenType.COMMA));
                Consume(TokenType.RPAREN, "Expected ')' to close GROUPING SETS");
                groupingSet = new GroupingSetClause(GroupingSetType.GroupingSets, sets);
                // Collect all distinct expressions from the sets as the plain groupBy for compatibility
                groupBy = sets.SelectMany(s => s).Distinct().ToList();
            }
            else if (Current.Type == TokenType.ALL)
            {
                Advance(); // GROUP BY ALL — engine expands to all non-aggregate select expressions
                isGroupByAll = true;
            }
            else
            {
                groupBy = new List<Expression>();
                groupBy.Add(ResolvePositionalReference(ParseExpression(), columns, "GROUP BY"));
                while (Match(TokenType.COMMA))
                {
                    if (AtClauseEnd()) break; // tolerate a trailing comma
                    groupBy.Add(ResolvePositionalReference(ParseExpression(), columns, "GROUP BY"));
                }
            }
        }

        Expression? havingClause = null;
        if (Match(TokenType.HAVING))
        {
            havingClause = ParseExpression();
        }

        var windowDefinitions = ParseWindowDefinitions();

        Expression? qualifyClause = null;
        if (Match(TokenType.QUALIFY))
        {
            qualifyClause = ParseExpression();
        }

        var trailingWindowDefinitions = ParseWindowDefinitions();
        if (trailingWindowDefinitions != null)
        {
            windowDefinitions ??= new List<NamedWindowDefinition>();
            windowDefinitions.AddRange(trailingWindowDefinitions);
        }

        var tail = ParseQueryTail();
        var orderBy = tail.OrderBy;
        var (limitCount, offset) = (tail.LimitCount, tail.Offset);
        if (topCount != null && tail.WithTies)
            throw new SyntaxException("Cannot combine TOP and FETCH ... WITH TIES in the same SELECT", startToken.Line, startToken.Column);

        // USING SAMPLE n PERCENT|% | n ROWS  [REPEATABLE (seed)]
        SampleClause? sample = null;
        if (Current.Type == TokenType.USING && Peek.Type == TokenType.SAMPLE)
        {
            Advance(); // USING
            Advance(); // SAMPLE
            var numTok = Consume(TokenType.NUMBER, "Expected a number after SAMPLE");
            decimal count = decimal.Parse(numTok.Value, System.Globalization.CultureInfo.InvariantCulture);
            // The unit is required, as docs/grammar.ebnf says: a bare number was read as a
            // percentage, so USING SAMPLE 10 meant 10% where it reads as 10 rows.
            bool isPercent;
            if (Match(TokenType.MODULO) || Match(TokenType.PERCENT)) isPercent = true; // n% | n PERCENT
            else if (Match(TokenType.ROWS) || Match(TokenType.ROW)) isPercent = false;  // n ROWS
            else throw new SyntaxException("Expected PERCENT or ROWS after the USING SAMPLE size", Current.Line, Current.Column);
            // A percentage above 100 sampled every row with no error.
            if (isPercent && count > 100)
                throw new SyntaxException($"USING SAMPLE {count} PERCENT is above 100 percent", numTok.Line, numTok.Column);
            int? seed = null;
            if (Match(TokenType.REPEATABLE))
            {
                Consume(TokenType.LPAREN, "Expected '(' after REPEATABLE");
                seed = (int)decimal.Parse(Consume(TokenType.NUMBER, "Expected seed number").Value, System.Globalization.CultureInfo.InvariantCulture);
                Consume(TokenType.RPAREN, "Expected ')' after REPEATABLE seed");
            }
            sample = new SampleClause(count, isPercent, seed);
        }

        var selectStmt = new SelectStatement(columns, intoTable, fromTable, joins, whereClause, groupBy, havingClause, orderBy)
        {
            Line = startToken.Line,
            Column = startToken.Column,
            EndLine = LastTokenEndLine,
            EndColumn = LastTokenEndColumn,
            IsDistinct = isDistinct,
            TopCount = topCount,
            IsTopPercent = isTopPercent,
            WithTies = withTies || tail.WithTies,
            LimitCount = limitCount,
            Offset = offset,
            GroupingSet = groupingSet,
            QualifyClause = qualifyClause,
            WindowDefinitions = windowDefinitions,
            GroupByAll = isGroupByAll,
            OrderByAll = tail.OrderByAll,
            OrderByAllDescending = tail.OrderByAllDescending,
            Sample = sample
        };

        ResolveNamedWindows(selectStmt);

        if (Match(TokenType.FOR))
        {
            selectStmt = selectStmt with
            {
                ForClause = ParseForClause(),
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            };
        }

        var onFailureActions = ParseOnFailureClauses();
        if (onFailureActions != null)
        {
            selectStmt = selectStmt with
            {
                OnFailureActions = onFailureActions,
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            };
        }

        return keepOrderPositions ? selectStmt : ResolveOrderPositions(selectStmt);
    }

    private SelectStatement ResolveOrderPositions(SelectStatement select) => select.OrderBy == null
        ? select
        : select with { OrderBy = select.OrderBy.Select(item => item.On(ResolvePositionalReference(item.Expression, select.Columns, "ORDER BY"))).ToList() };

    /// <summary>Reads <c>ORDER BY</c>, <c>LIMIT</c>, <c>OFFSET</c> and <c>FETCH</c>. A position such as <c>ORDER BY 1</c> stays a number.</summary>
    private QueryTail ParseQueryTail()
    {
        List<OrderByClause>? orderBy = null;
        bool orderByAll = false;
        bool orderByAllDesc = false;
        if (Current.Type == TokenType.ORDER)
        {
            Advance(); // ORDER
            Consume(TokenType.BY, "Expected BY after ORDER");
            if (Current.Type == TokenType.ALL)
            {
                Advance(); // ORDER BY ALL — engine expands to every output column
                orderByAll = true;
                if (Match(TokenType.DESC)) orderByAllDesc = true;
                else Match(TokenType.ASC);
            }
            else
            {
                orderBy = new List<OrderByClause>();
                do
                {
                    var orderExpr = ParseExpression();
                    bool descending = false;
                    if (Current.Type == TokenType.DESC)
                    {
                        descending = true;
                        Advance();
                    }
                    else if (Current.Type == TokenType.ASC)
                    {
                        Advance(); // optional ASC
                    }
                    orderBy.Add(new OrderByClause(orderExpr, descending, ParseNullsPlacement()));
                }
                while (Match(TokenType.COMMA) && !AtClauseEnd());
            }
        }

        Expression? limitCount = null;
        if (Match(TokenType.LIMIT))
        {
            if (Current.Type == TokenType.NUMBER)
            {
                var t = Advance();
                limitCount = new LiteralExpression(decimal.Parse(t.Value, System.Globalization.CultureInfo.InvariantCulture), TokenType.NUMBER) { Line = t.Line, Column = t.Column };
            }
            else if (Current.Type == TokenType.VARIABLE)
            {
                var t = Advance();
                limitCount = new VariableExpression(t.Value) { Line = t.Line, Column = t.Column };
            }
            else throw new SyntaxException("Expected number or variable after LIMIT", Current.Line, Current.Column);
        }

        Expression? offset = null;
        if (Match(TokenType.OFFSET))
        {
            offset = ParseExpression();
            if (!Match(TokenType.ROWS)) Match(TokenType.ROW);
        }

        bool withTies = false;
        if (Match(TokenType.FETCH))
        {
            if (limitCount != null)
                throw new SyntaxException("Cannot combine LIMIT and FETCH in the same SELECT", Current.Line, Current.Column);

            if (!Match(TokenType.FIRST)) Consume(TokenType.NEXT, "Expected FIRST or NEXT after FETCH");
            // FETCH FIRST ROW ONLY takes one row.
            limitCount = Current.Type is TokenType.ROW or TokenType.ROWS
                ? new LiteralExpression(1m, TokenType.NUMBER) { Line = Current.Line, Column = Current.Column }
                : ParseExpression();
            if (!Match(TokenType.ROWS)) Consume(TokenType.ROW, "Expected ROW or ROWS after FETCH count");
            if (Current.Type == TokenType.WITH && Peek.Type == TokenType.TIES)
            {
                if (orderBy == null && !orderByAll)
                    throw new SyntaxException("FETCH ... WITH TIES needs ORDER BY", Current.Line, Current.Column);
                Advance();
                Advance();
                withTies = true;
            }
            else
            {
                Consume(TokenType.ONLY, "Expected ONLY or WITH TIES after FETCH ROWS");
            }
        }

        return new QueryTail(orderBy, orderByAll, orderByAllDesc, limitCount, offset, withTies);
    }

    /// <summary>
    /// Parses trailing <c>ON FAILURE &lt;ACTION&gt; [TO &lt;table&gt;] [WITH (RETENTION = '…')]</c>
    /// blocks (data-quality action routing). <c>FAILURE</c>, <c>QUARANTINE</c>, and <c>WARN</c> are
    /// contextual identifiers (mirroring <c>EXPECT SCHEMA … ON DRIFT WARN</c>); a lone <c>ON</c> not
    /// followed by <c>FAILURE</c> is left untouched. Returns null when no clause is present.
    /// </summary>
    private List<FailureActionClause>? ParseOnFailureClauses()
    {
        List<FailureActionClause>? clauses = null;
        while (Current.Type == TokenType.ON && IsContextualKeyword(Peek, "FAILURE"))
        {
            var clauseToken = Current;
            Advance(); // ON
            Advance(); // FAILURE

            ETL_SQL.Core.Quality.FailAction action;
            if (Match(TokenType.THROW))
            {
                action = ETL_SQL.Core.Quality.FailAction.Throw;
            }
            else if (IsContextualKeyword(Current, "QUARANTINE"))
            {
                Advance();
                action = ETL_SQL.Core.Quality.FailAction.Quarantine;
            }
            else if (IsContextualKeyword(Current, "WARN"))
            {
                Advance();
                action = ETL_SQL.Core.Quality.FailAction.Warn;
            }
            else
            {
                throw new SyntaxException("Expected THROW, WARN, or QUARANTINE after ON FAILURE",
                    Current.Line, Current.Column);
            }

            string? target = null;
            TableReference? targetTable = null;
            if (Current.Type == TokenType.TO)
            {
                if (action == ETL_SQL.Core.Quality.FailAction.Throw)
                    throw new SyntaxException("ON FAILURE THROW does not take a TO target",
                        Current.Line, Current.Column);
                Advance();
                var first = ConsumeIdentifier("Expected target table after ON FAILURE ... TO");
                var parts = new List<string> { first.Value };
                while (Match(TokenType.DOT))
                    parts.Add(ConsumeIdentifier("Expected name after '.' in ON FAILURE target").Value);
                targetTable = parts.Count switch
                {
                    1 => new TableReference(parts[0]),
                    2 => new TableReference(parts[1], connectionName: parts[0]),
                    3 => new TableReference(parts[2], parts[1], connectionName: parts[0]),
                    _ => throw new SyntaxException("Expected [connection.[schema.]]table for ON FAILURE", first.Line, first.Column)
                };
                target = targetTable.FullyQualifiedName;
            }
            else if (action == ETL_SQL.Core.Quality.FailAction.Quarantine)
            {
                throw new SyntaxException(
                    "ON FAILURE QUARANTINE requires TO <table> — quarantined rows have nowhere else to go",
                    Current.Line, Current.Column);
            }

            ETL_SQL.Core.Quality.RetentionInterval? retention = null;
            var handling = ETL_SQL.Core.Quality.QuarantineHandling.Steward;
            if (Current.Type == TokenType.WITH && Peek.Type == TokenType.LPAREN)
            {
                if (target == null)
                    throw new SyntaxException(
                        "WITH (...) requires a TO <table> target on the ON FAILURE clause",
                        Current.Line, Current.Column);
                Advance(); // WITH
                Advance(); // (
                do
                {
                    var optionToken = ConsumeIdentifier("Expected option name inside ON FAILURE WITH (...)");
                    var optionName = optionToken.Value;
                    Consume(TokenType.EQUALS, $"Expected '=' after {optionName}");

                    if (optionName.Equals("RETENTION", StringComparison.OrdinalIgnoreCase))
                    {
                        var intervalToken = Consume(TokenType.STRING_LITERAL,
                            "Expected an interval string after RETENTION = (e.g. '30 DAYS')");
                        if (!ETL_SQL.Core.Quality.RetentionInterval.TryParse(intervalToken.Value, out retention))
                            throw new SyntaxException(
                                $"RETENTION interval '{intervalToken.Value}' is not valid — use '<n> MINUTES|HOURS|DAYS|WEEKS'",
                                intervalToken.Line, intervalToken.Column);
                    }
                    else if (optionName.Equals("HANDLING", StringComparison.OrdinalIgnoreCase))
                    {
                        if (action != ETL_SQL.Core.Quality.FailAction.Quarantine)
                            throw new SyntaxException(
                                "HANDLING applies only to ON FAILURE QUARANTINE — it says who owns the diverted rows",
                                optionToken.Line, optionToken.Column);
                        // Matched on token text, not token type: SCRIPT is a keyword elsewhere
                        // (RUN SCRIPT), so the lexer does not hand it back as an identifier.
                        var modeToken = Current;
                        handling = modeToken.Value.ToUpperInvariant() switch
                        {
                            "SCRIPT" => ETL_SQL.Core.Quality.QuarantineHandling.Script,
                            "STEWARD" => ETL_SQL.Core.Quality.QuarantineHandling.Steward,
                            _ => throw new SyntaxException(
                                $"HANDLING '{modeToken.Value}' is not recognized — use SCRIPT or STEWARD",
                                modeToken.Line, modeToken.Column)
                        };
                        Advance();
                    }
                    else
                    {
                        throw new SyntaxException(
                            $"Unknown ON FAILURE option '{optionName}' — supported options are RETENTION and HANDLING",
                            optionToken.Line, optionToken.Column);
                    }
                }
                while (Match(TokenType.COMMA));
                Consume(TokenType.RPAREN, "Expected ')' after ON FAILURE options");
            }

            clauses ??= new List<FailureActionClause>();
            if (clauses.Any(c => c.Action == action))
                throw new SyntaxException($"Duplicate ON FAILURE {action.ToString().ToUpperInvariant()} clause — " +
                    "at most one routing clause per action", clauseToken.Line, clauseToken.Column);
            clauses.Add(new FailureActionClause(action, target, retention, handling)
            {
                TargetTable = targetTable,
                Line = clauseToken.Line,
                Column = clauseToken.Column,
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            });
        }
        return clauses;
    }

    private static bool IsContextualKeyword(Token token, string word) =>
        token.Type == TokenType.IDENTIFIER && token.Value.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static void RejectBareAggregateIdentifiers(IEnumerable<SelectColumn> columns)
    {
        foreach (var column in columns)
        {
            if (column.Expression is IdentifierExpression identifier &&
                AggregateFunctionNames.Contains(identifier.Name))
            {
                throw new SyntaxException(
                    $"Expected '(' after aggregate function '{identifier.Name}'",
                    identifier.Line,
                    identifier.Column);
            }
        }
    }

    private List<NamedWindowDefinition>? ParseWindowDefinitions()
    {
        if (!Match(TokenType.WINDOW)) return null;

        var windows = new List<NamedWindowDefinition>();
        do
        {
            var nameToken = ConsumeIdentifier("Expected window name after WINDOW");
            Consume(TokenType.AS, "Expected AS after window name");
            Consume(TokenType.LPAREN, "Expected '(' after AS in WINDOW clause");
            var clause = _expressionParser.ParseWindowSpecificationBody(nameToken);
            Consume(TokenType.RPAREN, "Expected ')' to close WINDOW definition");
            windows.Add(new NamedWindowDefinition(nameToken.Value, clause)
            {
                Line = nameToken.Line,
                Column = nameToken.Column,
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            });
        }
        while (Match(TokenType.COMMA));

        return windows;
    }

    private void ResolveNamedWindows(SelectStatement select)
    {
        var definitions = new Dictionary<string, WindowClause>(StringComparer.OrdinalIgnoreCase);
        if (select.WindowDefinitions != null)
        {
            foreach (var definition in select.WindowDefinitions)
            {
                if (!definitions.TryAdd(definition.Name, definition.Clause))
                    throw new SyntaxException($"Duplicate WINDOW definition '{definition.Name}'.", definition.Line, definition.Column);
            }
        }
        var resolving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolved = new Dictionary<string, WindowClause>(StringComparer.OrdinalIgnoreCase);

        WindowClause ResolveDefinition(string name, AstNode location)
        {
            if (resolved.TryGetValue(name, out var cached)) return cached;
            if (!definitions.TryGetValue(name, out var clause))
                throw new SyntaxException($"Unknown window name '{name}'.", location.Line, location.Column);
            if (!resolving.Add(name))
                throw new SyntaxException($"Circular WINDOW reference involving '{name}'.", location.Line, location.Column);

            var merged = ResolveWindowClause(clause);
            resolving.Remove(name);
            resolved[name] = merged;
            return merged;
        }

        WindowClause ResolveWindowClause(WindowClause clause)
        {
            if (string.IsNullOrWhiteSpace(clause.BaseName)) return clause;
            var baseClause = ResolveDefinition(clause.BaseName!, clause);
            return new WindowClause(
                clause.PartitionBy.Count > 0 ? clause.PartitionBy : baseClause.PartitionBy,
                clause.OrderBy.Count > 0 ? clause.OrderBy : baseClause.OrderBy,
                clause.Frame ?? baseClause.Frame)
            {
                Line = clause.Line,
                Column = clause.Column,
                EndLine = clause.EndLine,
                EndColumn = clause.EndColumn
            };
        }

        // Worklist rather than recursion: this walk descends one frame per operand, so a WHERE
        // clause with a few dozen conjuncts — a fifty-way join writes forty-nine — overflowed the
        // stack during parsing, before the statement existed to be rejected. Resolution is
        // per-node and order-independent, so a stack of pending children is equivalent.
        var pending = new Stack<Expression>();

        void ResolveExpression(Expression? expression)
        {
            if (expression != null) pending.Push(expression);

            while (pending.Count > 0)
            {
                var current = pending.Pop();

                void Enqueue(Expression? child)
                {
                    if (child != null) pending.Push(child);
                }

                switch (current)
                {
                    case FunctionCallExpression function:
                        foreach (var argument in function.Arguments) Enqueue(argument);
                        Enqueue(function.Filter);
                        if (function.WithinGroupOrderBy != null)
                        {
                            foreach (var order in function.WithinGroupOrderBy) Enqueue(order.Expression);
                        }
                        if (!string.IsNullOrWhiteSpace(function.WindowName))
                        {
                            function.Window = ResolveDefinition(function.WindowName!, function);
                            function.WindowName = null;
                        }
                        else if (function.Window != null)
                        {
                            ResolveWindowExpressions(function.Window);
                            function.Window = ResolveWindowClause(function.Window);
                        }
                        break;
                    case UnaryExpression unary:
                        Enqueue(unary.Expression);
                        break;
                    case BinaryExpression binary:
                        Enqueue(binary.Left);
                        Enqueue(binary.Right);
                        break;
                    case MemberAccessExpression member:
                        Enqueue(member.Expression);
                        break;
                    case SubqueryExpression:
                        break;
                    case ListExpression list:
                        foreach (var item in list.Items) Enqueue(item);
                        break;
                    case StarExpression star:
                        foreach (var replace in star.Replace) Enqueue(replace.Value);
                        break;
                    case IsNullExpression isNull:
                        Enqueue(isNull.Expression);
                        break;
                    case IsDistinctFromExpression distinct:
                        Enqueue(distinct.Left);
                        Enqueue(distinct.Right);
                        break;
                    case InExpression inExpression:
                        Enqueue(inExpression.Left);
                        Enqueue(inExpression.Right);
                        break;
                    case BetweenExpression between:
                        Enqueue(between.Left);
                        Enqueue(between.Start);
                        Enqueue(between.End);
                        break;
                    case LikeExpression like:
                        Enqueue(like.Left);
                        Enqueue(like.Pattern);
                        Enqueue(like.EscapeChar);
                        break;
                    case CaseExpression caseExpression:
                        Enqueue(caseExpression.InputExpression);
                        foreach (var when in caseExpression.WhenClauses)
                        {
                            Enqueue(when.Condition);
                            Enqueue(when.Result);
                        }
                        Enqueue(caseExpression.ElseResult);
                        break;
                    case AtTimeZoneExpression atTimeZone:
                        Enqueue(atTimeZone.Left);
                        Enqueue(atTimeZone.TimeZone);
                        break;
                }
            }
        }

        void ResolveWindowExpressions(WindowClause window)
        {
            foreach (var partition in window.PartitionBy) ResolveExpression(partition);
            foreach (var order in window.OrderBy) ResolveExpression(order.Expression);
            ResolveExpression(window.Frame?.StartValue);
            ResolveExpression(window.Frame?.EndValue);
        }

        foreach (var definition in select.WindowDefinitions ?? Enumerable.Empty<NamedWindowDefinition>())
        {
            ResolveWindowExpressions(definition.Clause);
            ResolveDefinition(definition.Name, definition);
        }

        foreach (var column in select.Columns) ResolveExpression(column.Expression);
        ResolveExpression(select.WhereClause);
        if (select.GroupBy != null)
        {
            foreach (var group in select.GroupBy) ResolveExpression(group);
        }
        ResolveExpression(select.HavingClause);
        ResolveExpression(select.QualifyClause);
        if (select.OrderBy != null)
        {
            foreach (var order in select.OrderBy) ResolveExpression(order.Expression);
        }
    }

    /// <summary>
    /// Resolves a positional reference (a bare integer literal) in GROUP BY / ORDER BY to the
    /// corresponding expression in the SELECT list (1-based). Non-integer expressions are returned
    /// unchanged, so <c>GROUP BY 1 + 1</c> remains an arithmetic expression rather than a position.
    /// </summary>
    private Expression ResolvePositionalReference(Expression expr, List<SelectColumn> columns, string clause)
    {
        if (expr is not LiteralExpression lit || lit.Type != TokenType.NUMBER
            || lit.Value is not decimal d || d != decimal.Truncate(d))
        {
            return expr;
        }

        if (columns.Any(c => c.Expression is StarExpression || (c.Expression is IdentifierExpression id && (id.Name == "*" || id.Name.EndsWith(".*")))))
        {
            throw new SyntaxException($"{clause} positional reference cannot be used when the SELECT list contains a star projection.", expr.Line, expr.Column);
        }

        int ordinal = (int)d;
        if (ordinal < 1 || ordinal > columns.Count)
        {
            throw new SyntaxException($"{clause} position {ordinal} is out of range (1..{columns.Count}).", expr.Line, expr.Column);
        }

        return columns[ordinal - 1].Expression;
    }

    private List<Expression> ParseCommaSeparatedExpressions()
    {
        var result = new List<Expression>();
        if (Current.Type != TokenType.RPAREN)
        {
            result.Add(ParseExpression());
            while (Match(TokenType.COMMA)) result.Add(ParseExpression());
        }
        return result;
    }

    private ForClause ParseForClause()
    {
        ForType type;
        if (Match(TokenType.JSON)) type = ForType.JSON;
        else if (Match(TokenType.XML)) type = ForType.XML;
        else throw new SyntaxException("Expected JSON or XML after FOR", Current.Line, Current.Column);

        ForMode mode = ForMode.PATH;
        if (Match(TokenType.PATH)) mode = ForMode.PATH;
        else if (Match(TokenType.AUTO)) mode = ForMode.AUTO;
        else if (Match(TokenType.RAW)) mode = ForMode.RAW;
        else if (Match(TokenType.EXPLICIT)) mode = ForMode.EXPLICIT;

        string? rootName = null;
        bool includeNulls = false;
        bool withoutWrapper = false;
        bool useElements = false;

        while (Match(TokenType.COMMA) ||
               Current.Type == TokenType.ROOT ||
               Current.Type == TokenType.INCLUDE_NULL_VALUES ||
               Current.Type == TokenType.WITHOUT_ARRAY_WRAPPER ||
               Current.Type == TokenType.ELEMENTS)
        {
            if (Match(TokenType.ROOT))
            {
                if (Match(TokenType.LPAREN))
                {
                    rootName = Consume(TokenType.STRING_LITERAL, "Expected root name string").Value;
                    Consume(TokenType.RPAREN, "Expected ')' after root name");
                }
                else
                {
                    // Some dialects allow ROOT without parens or with a string immediately
                    if (Current.Type == TokenType.STRING_LITERAL) rootName = Advance().Value;
                    else rootName = "root";
                }
            }
            else if (Match(TokenType.INCLUDE_NULL_VALUES))
            {
                includeNulls = true;
            }
            else if (Match(TokenType.WITHOUT_ARRAY_WRAPPER))
            {
                withoutWrapper = true;
            }
            else if (Match(TokenType.ELEMENTS))
            {
                useElements = true;
            }
            else if (Previous.Type != TokenType.COMMA)
            {
                break;
            }
        }

        return new ForClause(type, mode, rootName)
        {
            IncludeNullValues = includeNulls,
            WithoutArrayWrapper = withoutWrapper,
            UseElements = useElements
        };
    }

    /// <summary>True when the current token is the word <c>MINUS</c> (Oracle/DuckDB alias for EXCEPT).</summary>
    private bool IsMinusKeyword() => Current.Value.Equals("MINUS", StringComparison.OrdinalIgnoreCase)
        && (Current.Type == TokenType.IDENTIFIER || Current.Type == TokenType.MINUS);

    public string ParseType()
    {
        var startToken = Current;
        string typeName = ConsumeIdentifier("Expected type name").Value;
        if (Match(TokenType.LPAREN))
        {
            if (Current.Type == TokenType.NUMBER)
            {
                typeName += "(" + Consume(TokenType.NUMBER, "Expected length").Value;
                if (Match(TokenType.COMMA))
                {
                    typeName += "," + Consume(TokenType.NUMBER, "Expected scale").Value;
                }
                Consume(TokenType.RPAREN, "Expected ')'");
                typeName += ")";
            }
            else if (IsIdentifier(Current) || Current.Type == TokenType.MAX)
            {
                if (Current.Type == TokenType.MAX)
                {
                    typeName += "(MAX)";
                    Advance();
                }
                else
                {
                    // Recurse to handle nested parameterized types: LIST(VARCHAR(200)), LIST(DECIMAL(10,2))
                    string innerType = ParseType();
                    typeName += "(" + innerType + ")";
                }
                Consume(TokenType.RPAREN, "Expected ')' after type parameter");
            }
            else
            {
                Consume(TokenType.RPAREN, "Expected ')' for empty type parameters");
                typeName += "()";
            }
        }
        return typeName;
    }

    public TableReference ParseTableReference(bool allowFunction = true, bool allowWithClause = true, bool allowAlias = true)
    {
        var t = Current;

        TableReference tableRef;

        // Subquery Support: (SELECT ...) / (WITH ...) [AS] Alias
        if (Match(TokenType.LPAREN))
        {
            if (IsQueryStart())
            {
                var subquery = ParseQuery();
                Consume(TokenType.RPAREN, "Expected ')' after subquery in FROM/JOIN");

                string alias = "";
                if (Match(TokenType.AS))
                {
                    alias = ConsumeAlias("Expected alias after AS for subquery").Value;
                }
                else if (Current.Type == TokenType.IDENTIFIER &&
                         !Current.Value.Equals("MATCH_RECOGNIZE", StringComparison.OrdinalIgnoreCase) &&
                         !Current.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase))
                {
                    alias = Advance().Value;
                }
                else
                {
                    alias = "Sub_" + (++_generatedAliasCounter);
                }

                tableRef = new TableReference("SUBQUERY", null, null, null, alias, subquery);
            }
            else if (Current.Type == TokenType.VALUES)
            {
                Advance();
                var rows = new List<List<Expression>>();
                do
                {
                    Consume(TokenType.LPAREN, "Expected '(' before VALUES row");
                    var values = new List<Expression>();
                    values.Add(ParseExpression());
                    while (Match(TokenType.COMMA))
                    {
                        values.Add(ParseExpression());
                    }
                    Consume(TokenType.RPAREN, "Expected ')' after VALUES row");
                    rows.Add(values);
                } while (Match(TokenType.COMMA));

                Consume(TokenType.RPAREN, "Expected ')' after VALUES table constructor");

                string alias;
                if (Match(TokenType.AS))
                {
                    alias = ConsumeAlias("Expected alias after AS for VALUES table constructor").Value;
                }
                else if (IsAlias(Current) &&
                         !Current.Value.Equals("MATCH_RECOGNIZE", StringComparison.OrdinalIgnoreCase) &&
                         !Current.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase))
                {
                    alias = Advance().Value;
                }
                else
                {
                    throw new SyntaxException("Expected alias after VALUES table constructor", Current.Line, Current.Column);
                }

                List<string>? columnAliases = null;
                if (Match(TokenType.LPAREN))
                {
                    columnAliases = new List<string>();
                    columnAliases.Add(ConsumeAlias("Expected column alias in VALUES table constructor").Value);
                    while (Match(TokenType.COMMA))
                    {
                        columnAliases.Add(ConsumeAlias("Expected column alias in VALUES table constructor").Value);
                    }
                    Consume(TokenType.RPAREN, "Expected ')' after VALUES column aliases");
                }

                tableRef = new TableReference("VALUES", null, null, null, alias, valuesRows: rows, columnAliases: columnAliases);
            }
            else
            {
                throw new SyntaxException("Expected SELECT or VALUES after '(' in FROM/JOIN table reference", Current.Line, Current.Column);
            }
        }
        else
        {
            var parts = new List<string>();

            if (Current.Type == TokenType.VARIABLE)
            {
                parts.Add(Consume(TokenType.VARIABLE, "Expected variable table reference").Value);
            }
            else if (Current.Type == TokenType.STRING_LITERAL)
            {
                parts.Add(Consume(TokenType.STRING_LITERAL, "Expected string for table reference").Value);
            }
            else
            {
                parts.Add(ConsumeIdentifier("Expected identifier for table reference").Value);
            }

            while (Match(TokenType.DOT))
            {
                // After a dot in a table reference (schema.table, conn.table), any word token is valid —
                // keywords like TABLE, INDEX, etc. are commonly used as table names.
                // COMPAT_BREAK: 0.25 — FROM xl.Summary read the connection with the alias Summary, for each report or Portal word (#737)
                if (Current.Type < TokenType.STAR || Current.Type >= TokenType.VISUAL && Current.Value is [var first, ..] && (char.IsLetter(first) || first == '_'))
                    parts.Add(Advance().Value);
                else
                    break;
            }

            // Capture table-level metadata if available before alias
            var tableMetadata = _expressionParser.ParseMetadataTags();

            if (allowFunction && Match(TokenType.LPAREN))
            {
                var funcName = parts[^1];
                var funcCall = funcName.ToUpperInvariant() is "JSON_TABLE" or "XMLTABLE"
                    ? ParseJsonTableFunctionCall(funcName, t)
                    : ParseTableFunctionCall(funcName, t);

                if (parts.Count == 4) tableRef = new TableReference(parts[3], parts[2], parts[1], parts[0], functionCall: funcCall);
                else if (parts.Count == 3) tableRef = new TableReference(parts[2], parts[1], null, parts[0], functionCall: funcCall);
                else if (parts.Count == 2) tableRef = new TableReference(parts[1], null, null, parts[0], functionCall: funcCall);
                else tableRef = new TableReference(funcName, functionCall: funcCall);
            }
            else if (parts.Count == 4)
            {
                tableRef = new TableReference(parts[3], parts[2], parts[1], parts[0]);
            }
            else if (parts.Count == 3)
            {
                tableRef = new TableReference(parts[2], parts[1], null, parts[0]);
            }
            else if (parts.Count == 2)
            {
                tableRef = new TableReference(parts[1], null, null, parts[0]);
            }
            else
            {
                tableRef = new TableReference(parts[0]);
            }

            // Optional Alias
            if (allowAlias)
            {
                if (Match(TokenType.AS))
                {
                    tableRef = new TableReference(tableRef.TableName, tableRef.SchemaName, tableRef.DatabaseName, tableRef.ConnectionName, ConsumeAlias("Expected alias after AS").Value, tableRef.Subquery, tableRef.FunctionCall, tableRef.ValuesRows, tableRef.ColumnAliases);
                    // Tags after alias: mytable AS c /* @tag: val */
                    var aliasMetadata = _expressionParser.ParseMetadataTags();
                    foreach (var tag in aliasMetadata) tableRef.Metadata[tag.Key] = tag.Value;
                }
                else if (IsAlias(Current) &&
                         !Current.Value.Equals("MATCH_RECOGNIZE", StringComparison.OrdinalIgnoreCase) &&
                         !Current.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase))
                {
                    // Implicit alias
                    tableRef = new TableReference(tableRef.TableName, tableRef.SchemaName, tableRef.DatabaseName, tableRef.ConnectionName, Advance().Value, tableRef.Subquery, tableRef.FunctionCall, tableRef.ValuesRows, tableRef.ColumnAliases);
                    var aliasMetadata = _expressionParser.ParseMetadataTags();
                    foreach (var tag in aliasMetadata) tableRef.Metadata[tag.Key] = tag.Value;
                }
            }

            // Merge table-level metadata
            if (tableMetadata != null)
            {
                foreach (var tag in tableMetadata) tableRef.Metadata[tag.Key] = tag.Value;
            }
        }

        tableRef = tableRef with
        {
            Line = t.Line,
            Column = t.Column,
            EndLine = LastTokenEndLine,
            EndColumn = LastTokenEndColumn
        };

        // Handle table-level operators
        while (Current.Type == TokenType.PIVOT || Current.Type == TokenType.UNPIVOT || Current.Value.Equals("MATCH_RECOGNIZE", StringComparison.OrdinalIgnoreCase))
        {
            if (Match(TokenType.PIVOT)) tableRef.TableOperators.Add(ParsePivotClause());
            else if (Match(TokenType.UNPIVOT)) tableRef.TableOperators.Add(ParseUnpivotClause());
            else if (MatchWord("MATCH_RECOGNIZE")) tableRef.TableOperators.Add(ParseMatchRecognizeClause());
            tableRef = tableRef with
            {
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            };
        }

        // Handle WITH (...) options (require '(' after WITH so a trailing CTE clause like
        // `INSERT INTO t WITH c AS (...) SELECT ...` is not mistaken for table options)
        if (allowWithClause && Current.Type == TokenType.WITH && Peek.Type == TokenType.LPAREN && Match(TokenType.WITH))
        {
            Consume(TokenType.LPAREN, "Expected '(' after WITH");
            while (Current.Type != TokenType.RPAREN && Current.Type != TokenType.EOF)
            {
                var option = Current;
                // Permissive key: allow identifiers or any keyword (needed for MOCKDB(COLUMNS=...))
                string key;
                if (IsIdentifier(Current) || LanguageMetadata.IsKeyword(Current.Value))
                    key = Advance().Value;
                else
                    throw new SyntaxException("Expected option key", Current.Line, Current.Column);
                Match(TokenType.EQUALS);
                var val = _expressionParser.ParseExpression();
                // COMPAT_BREAK: 0.25
                if (!tableRef.Options.TryAdd(key, val))
                    throw new SyntaxException($"Duplicate table option '{key}' in WITH.", option.Line, option.Column);
                if (!Match(TokenType.COMMA)) break;
            }
            Consume(TokenType.RPAREN, "Expected ')' to close WITH options");
            tableRef = tableRef with
            {
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            };
        }

        // Handle SQLite INDEXED BY / NOT INDEXED clauses and ignore them
        if (Current.Type == TokenType.NOT && Peek.Type == TokenType.IDENTIFIER && Peek.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase))
        {
            Advance(); // consume NOT
            Advance(); // consume INDEXED
            tableRef = tableRef with
            {
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            };
        }
        else if (Current.Type == TokenType.IDENTIFIER && Current.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase) && Peek.Type == TokenType.BY)
        {
            Advance(); // consume INDEXED
            Advance(); // consume BY
            // Parse the index name
            if (IsIdentifier(Current) || LanguageMetadata.IsKeyword(Current.Value) || Current.Type == TokenType.STRING_LITERAL)
            {
                Advance(); // consume index name
            }
            tableRef = tableRef with
            {
                EndLine = LastTokenEndLine,
                EndColumn = LastTokenEndColumn
            };
        }

        return tableRef;
    }

    private FunctionCallExpression ParseTableFunctionCall(string funcName, Token startToken)
    {
        var args = new List<Expression>();
        if (!Match(TokenType.RPAREN))
        {
            args.Add(_expressionParser.ParseExpression());
            while (Match(TokenType.COMMA))
            {
                args.Add(_expressionParser.ParseExpression());
            }
            Consume(TokenType.RPAREN, "Expected ')' after function arguments");
        }
        return new FunctionCallExpression(funcName, args) { Line = startToken.Line, Column = startToken.Column };
    }

    /// <summary>Parses the arguments of JSON_TABLE or XMLTABLE, with an optional COLUMNS list.</summary>
    private FunctionCallExpression ParseJsonTableFunctionCall(string funcName, Token startToken)
    {
        var args = new List<Expression>();
        JsonTableSpec? spec = null;

        if (!Match(TokenType.RPAREN))
        {
            args.Add(_expressionParser.ParseExpression());
            if (Match(TokenType.COMMA))
            {
                args.Add(_expressionParser.ParseExpression());
            }

            if (Match(TokenType.COLUMNS))
            {
                Consume(TokenType.LPAREN, $"Expected '(' after {funcName} COLUMNS");
                var columns = new List<JsonTableColumnSpec>();
                if (Current.Type != TokenType.RPAREN)
                {
                    columns.Add(ParseJsonTableColumnSpec(funcName));
                    while (Match(TokenType.COMMA))
                    {
                        columns.Add(ParseJsonTableColumnSpec(funcName));
                    }
                }
                Consume(TokenType.RPAREN, $"Expected ')' after {funcName} COLUMNS list");
                spec = new JsonTableSpec(columns);
            }
            else
            {
                while (Match(TokenType.COMMA))
                {
                    args.Add(_expressionParser.ParseExpression());
                }
            }

            Consume(TokenType.RPAREN, $"Expected ')' after {funcName} arguments");
        }

        return new FunctionCallExpression(funcName, args) { Line = startToken.Line, Column = startToken.Column, JsonTable = spec };
    }

    private JsonTableColumnSpec ParseJsonTableColumnSpec(string funcName)
    {
        string name = ConsumeIdentifier($"Expected {funcName} column name").Value;

        if (Match(TokenType.FOR))
        {
            ConsumeWord("ORDINALITY", $"Expected ORDINALITY after FOR in {funcName} column");
            return new JsonTableColumnSpec(name, "INT", null, ForOrdinality: true);
        }

        string? typeName = null;
        if (Current.Type != TokenType.PATH && Current.Type != TokenType.EXISTS)
        {
            typeName = ConsumeIdentifier($"Expected {funcName} column type").Value;
            if (Match(TokenType.LPAREN))
            {
                var parts = new List<string>();
                if (Current.Type != TokenType.RPAREN)
                {
                    parts.Add(Advance().Value);
                    while (Match(TokenType.COMMA)) parts.Add(Advance().Value);
                }
                Consume(TokenType.RPAREN, $"Expected ')' after {funcName} type arguments");
                typeName += $"({string.Join(", ", parts)})";
            }
        }

        bool exists = Match(TokenType.EXISTS);
        Consume(TokenType.PATH, $"Expected PATH in {funcName} column");
        var path = _expressionParser.ParseExpression();

        Expression? defaultOnEmpty = null;
        Expression? defaultOnError = null;
        while (Match(TokenType.DEFAULT))
        {
            var defaultValue = _expressionParser.ParseExpression();
            Consume(TokenType.ON, $"Expected ON after {funcName} DEFAULT value");
            if (MatchWord("EMPTY")) defaultOnEmpty = defaultValue;
            else if (MatchWord("ERROR")) defaultOnError = defaultValue;
            else throw new SyntaxException($"Expected EMPTY or ERROR after {funcName} DEFAULT ... ON", Current.Line, Current.Column);
        }

        return new JsonTableColumnSpec(name, typeName, path, Exists: exists, DefaultOnEmpty: defaultOnEmpty, DefaultOnError: defaultOnError);
    }

    private bool MatchWord(string word)
    {
        if (Current.Value.Equals(word, StringComparison.OrdinalIgnoreCase))
        {
            Advance();
            return true;
        }
        return false;
    }

    private void ConsumeWord(string word, string message)
    {
        if (!MatchWord(word)) throw new SyntaxException(message, Current.Line, Current.Column);
    }

    private PivotClause ParsePivotClause()
    {
        Consume(TokenType.LPAREN, "Expected '(' after PIVOT");
        var aggFunc = ConsumeIdentifier("Expected aggregate function name").Value;
        Consume(TokenType.LPAREN, "Expected '(' after aggregate function");

        // Support both COUNT(*) and COUNT(Col)
        string aggCol = "";
        if (Match(TokenType.STAR)) aggCol = "*";
        else aggCol = ConsumeIdentifier("Expected aggregate column name").Value;

        Consume(TokenType.RPAREN, "Expected ')' after aggregate column");
        Consume(TokenType.FOR, "Expected 'FOR' in PIVOT clause");
        var pivotCol = ConsumeIdentifier("Expected pivot column name").Value;
        Consume(TokenType.IN, "Expected 'IN' in PIVOT clause");
        Consume(TokenType.LPAREN, "Expected '(' before pivot values");
        var values = new List<Expression>();
        values.Add(ParseExpression());
        while (Match(TokenType.COMMA))
        {
            values.Add(ParseExpression());
        }
        Consume(TokenType.RPAREN, "Expected ')' after pivot values");
        Consume(TokenType.RPAREN, "Expected ')' to close PIVOT clause");

        string? alias = null;
        if (Match(TokenType.AS)) alias = ConsumeAlias("Expected alias after PIVOT").Value;
        else if (Current.Type == TokenType.IDENTIFIER && IsIdentifier(Current) &&
                 !IsKeyword(Current.Value) &&
                 !Current.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase)) alias = Advance().Value;

        return new PivotClause(aggFunc, aggCol, pivotCol, values) { Alias = alias };
    }

    private UnpivotClause ParseUnpivotClause()
    {
        Consume(TokenType.LPAREN, "Expected '(' after UNPIVOT");
        var valCol = ConsumeIdentifier("Expected value column name").Value;
        Consume(TokenType.FOR, "Expected 'FOR' in UNPIVOT clause");
        var nameCol = ConsumeIdentifier("Expected name column name").Value;
        Consume(TokenType.IN, "Expected 'IN' in UNPIVOT clause");
        Consume(TokenType.LPAREN, "Expected '(' before unpivot columns");
        var cols = new List<string>();
        cols.Add(ConsumeIdentifier("Expected column name").Value);
        while (Match(TokenType.COMMA))
        {
            cols.Add(ConsumeIdentifier("Expected column name").Value);
        }
        Consume(TokenType.RPAREN, "Expected ')' after unpivot columns");
        Consume(TokenType.RPAREN, "Expected ')' to close UNPIVOT clause");

        string? alias = null;
        if (Match(TokenType.AS)) alias = ConsumeAlias("Expected alias after UNPIVOT").Value;
        else if (Current.Type == TokenType.IDENTIFIER && IsIdentifier(Current) &&
                 !IsKeyword(Current.Value) &&
                 !Current.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase)) alias = Advance().Value;

        return new UnpivotClause(valCol, nameCol, cols) { Alias = alias };
    }

    private SelectStatement BuildSelectStar(TableReference source, Token start)
    {
        var columns = new List<SelectColumn> { new SelectColumn(new IdentifierExpression("*"), null, null) };
        return new SelectStatement(columns, null, source, new List<JoinClause>(), null)
        {
            Line = start.Line,
            Column = start.Column,
            EndLine = LastTokenEndLine,
            EndColumn = LastTokenEndColumn
        };
    }

    private PivotAggregate ParsePivotAggregate()
    {
        var func = ConsumeIdentifier("Expected aggregate function name in USING").Value;
        Consume(TokenType.LPAREN, "Expected '(' after aggregate function");
        string? col = Match(TokenType.STAR) ? "*" : ConsumeIdentifier("Expected aggregate column or '*'").Value;
        Consume(TokenType.RPAREN, "Expected ')' after aggregate argument");
        string? alias = null;
        if (Match(TokenType.AS)) alias = ConsumeAlias("Expected alias after AS").Value;
        return new PivotAggregate(func, col, alias);
    }

    /// <summary>DuckDB statement form: PIVOT &lt;src&gt; ON &lt;cols&gt; [IN (&lt;vals&gt;)] USING &lt;aggs&gt; [GROUP BY &lt;cols&gt;].</summary>
    public Statement ParseDuckPivotStatement()
    {
        var start = Current;
        Consume(TokenType.PIVOT, "Expected 'PIVOT'");
        var source = ParseTableReference();
        Consume(TokenType.ON, "Expected 'ON' after PIVOT source table");

        var onCols = new List<string> { ConsumeIdentifier("Expected pivot column name after ON").Value };
        while (Match(TokenType.COMMA)) onCols.Add(ConsumeIdentifier("Expected pivot column name").Value);

        List<Expression>? inValues = null;
        if (Match(TokenType.IN))
        {
            if (onCols.Count > 1)
                throw new SyntaxException("PIVOT ... IN (...) is only supported with a single ON column; omit IN for dynamic discovery with multiple ON columns.", start.Line, start.Column);
            Consume(TokenType.LPAREN, "Expected '(' after IN");
            inValues = new List<Expression> { ParseExpression() };
            while (Match(TokenType.COMMA)) inValues.Add(ParseExpression());
            Consume(TokenType.RPAREN, "Expected ')' after pivot values");
        }

        Consume(TokenType.USING, "Expected 'USING' with one or more aggregates in PIVOT");
        var aggregates = new List<PivotAggregate> { ParsePivotAggregate() };
        while (Match(TokenType.COMMA)) aggregates.Add(ParsePivotAggregate());

        List<string>? groupBy = null;
        if (Match(TokenType.GROUP))
        {
            Consume(TokenType.BY, "Expected 'BY' after 'GROUP'");
            groupBy = new List<string> { ConsumeIdentifier("Expected GROUP BY column").Value };
            while (Match(TokenType.COMMA)) groupBy.Add(ConsumeIdentifier("Expected GROUP BY column").Value);
        }

        source.TableOperators.Add(new DuckPivotClause(onCols, inValues, aggregates, groupBy));
        return BuildSelectStar(source, start);
    }

    /// <summary>DuckDB statement form: UNPIVOT &lt;src&gt; ON &lt;cols | COLUMNS(* EXCLUDE (...))&gt; INTO NAME &lt;n&gt; VALUE &lt;v&gt;.</summary>
    public Statement ParseDuckUnpivotStatement()
    {
        var start = Current;
        Consume(TokenType.UNPIVOT, "Expected 'UNPIVOT'");
        var source = ParseTableReference();
        Consume(TokenType.ON, "Expected 'ON' after UNPIVOT source table");

        bool allExcept = false;
        List<string>? excludeCols = null;
        var onCols = new List<string>();
        if (Match(TokenType.COLUMNS))
        {
            Consume(TokenType.LPAREN, "Expected '(' after COLUMNS");
            Consume(TokenType.STAR, "Expected '*' in COLUMNS(*)");
            allExcept = true;
            excludeCols = new List<string>();
            if (Match(TokenType.EXCLUDE))
            {
                Consume(TokenType.LPAREN, "Expected '(' after EXCLUDE");
                excludeCols.Add(ConsumeIdentifier("Expected excluded column name").Value);
                while (Match(TokenType.COMMA)) excludeCols.Add(ConsumeIdentifier("Expected excluded column name").Value);
                Consume(TokenType.RPAREN, "Expected ')' after EXCLUDE list");
            }
            Consume(TokenType.RPAREN, "Expected ')' to close COLUMNS(...)");
        }
        else
        {
            onCols.Add(ConsumeIdentifier("Expected column name after ON").Value);
            while (Match(TokenType.COMMA)) onCols.Add(ConsumeIdentifier("Expected column name").Value);
        }

        Consume(TokenType.INTO, "Expected 'INTO' in UNPIVOT");
        ConsumeWord("NAME", "Expected 'NAME' after INTO");
        var nameCol = ConsumeIdentifier("Expected name column").Value;
        Consume(TokenType.VALUE, "Expected 'VALUE' after the name column");
        var valueCol = ConsumeIdentifier("Expected value column").Value;

        source.TableOperators.Add(new UnpivotClause(valueCol, nameCol, onCols)
        {
            AllColumnsExcept = allExcept,
            ExcludeColumns = excludeCols
        });
        return BuildSelectStar(source, start);
    }

    private MatchRecognizeClause ParseMatchRecognizeClause()
    {
        var clause = new MatchRecognizeClause();
        Consume(TokenType.LPAREN, "Expected '(' after MATCH_RECOGNIZE");

        while (Current.Type != TokenType.RPAREN && Current.Type != TokenType.EOF)
        {
            if (Match(TokenType.PARTITION))
            {
                Consume(TokenType.BY, "Expected BY after PARTITION in MATCH_RECOGNIZE");
                clause.PartitionBy.Add(ParseExpression());
                while (Match(TokenType.COMMA)) clause.PartitionBy.Add(ParseExpression());
            }
            else if (Match(TokenType.ORDER))
            {
                Consume(TokenType.BY, "Expected BY after ORDER in MATCH_RECOGNIZE");
                clause.OrderBy.AddRange(ParseOrderByList());
            }
            else if (MatchWord("MEASURES"))
            {
                clause.Measures.Add(ParseMeasureColumn());
                while (Match(TokenType.COMMA)) clause.Measures.Add(ParseMeasureColumn());
            }
            else if (MatchWord("ONE"))
            {
                Consume(TokenType.ROW, "Expected ROW after ONE in MATCH_RECOGNIZE");
                ConsumeWord("PER", "Expected PER after ONE ROW in MATCH_RECOGNIZE");
                ConsumeWord("MATCH", "Expected MATCH after ONE ROW PER in MATCH_RECOGNIZE");
                clause.AllRowsPerMatch = false;
            }
            else if (Match(TokenType.ALL))
            {
                Consume(TokenType.ROWS, "Expected ROWS after ALL in MATCH_RECOGNIZE");
                ConsumeWord("PER", "Expected PER after ALL ROWS in MATCH_RECOGNIZE");
                ConsumeWord("MATCH", "Expected MATCH after ALL ROWS PER in MATCH_RECOGNIZE");
                clause.AllRowsPerMatch = true;
            }
            else if (MatchWord("AFTER"))
            {
                ConsumeWord("MATCH", "Expected MATCH after AFTER in MATCH_RECOGNIZE");
                ConsumeWord("SKIP", "Expected SKIP after AFTER MATCH in MATCH_RECOGNIZE");
                // COMPAT_BREAK: 0.24 — every other option was accepted and ignored (#414).
                var rest = new List<string>();
                while (rest.Count < 3 && Current.Type is not (TokenType.RPAREN or TokenType.EOF)) rest.Add(Advance().Value.ToUpperInvariant());
                clause.SkipToNextRow = string.Join(" ", rest) switch
                {
                    "TO NEXT ROW" => true,
                    "PAST LAST ROW" => false,
                    var other => throw new SyntaxException($"AFTER MATCH SKIP {other} is not supported. Use PAST LAST ROW or TO NEXT ROW", Current.Line, Current.Column),
                };
            }
            else if (MatchWord("PATTERN"))
            {
                clause.Pattern = ParsePatternText();
            }
            else if (MatchWord("DEFINE"))
            {
                ParseMatchDefinitions(clause);
            }
            else
            {
                throw new SyntaxException("Unexpected token in MATCH_RECOGNIZE clause", Current.Line, Current.Column);
            }
        }

        Consume(TokenType.RPAREN, "Expected ')' after MATCH_RECOGNIZE");
        if (Match(TokenType.AS)) clause.Alias = ConsumeAlias("Expected alias after MATCH_RECOGNIZE AS").Value;
        else if (IsAlias(Current) &&
                 !Current.Value.Equals("INDEXED", StringComparison.OrdinalIgnoreCase)) clause.Alias = Advance().Value;
        return clause;
    }

    private List<OrderByClause> ParseOrderByList()
    {
        var orderBy = new List<OrderByClause>();
        do
        {
            var orderExpr = ParseExpression();
            bool descending = false;
            if (Match(TokenType.DESC)) descending = true;
            else Match(TokenType.ASC);
            orderBy.Add(new OrderByClause(orderExpr, descending, ParseNullsPlacement()));
        }
        while (Match(TokenType.COMMA));
        return orderBy;
    }

    /// <summary>
    /// Reads an optional <c>NULLS FIRST</c> or <c>NULLS LAST</c> after a sort key. <c>NULLS</c>
    /// is not a reserved word, so it is read only where a sort key can end.
    /// </summary>
    public bool? ParseNullsPlacement()
    {
        if (Current.Type != TokenType.IDENTIFIER
            || !Current.Value.Equals("NULLS", StringComparison.OrdinalIgnoreCase))
            return null;

        Advance();
        if (MatchWord("FIRST")) return true;
        if (MatchWord("LAST")) return false;
        throw new SyntaxException("Expected FIRST or LAST after NULLS", Current.Line, Current.Column);
    }

    private SelectColumn ParseMeasureColumn()
    {
        var expr = ParseExpression();
        string? alias = null;
        if (Match(TokenType.AS)) alias = ConsumeAlias("Expected alias after MATCH_RECOGNIZE measure").Value;
        return new SelectColumn(expr, alias);
    }

    private string ParsePatternText()
    {
        Consume(TokenType.LPAREN, "Expected '(' after PATTERN");
        var parts = new List<string>();
        int depth = 1;
        while (depth > 0 && Current.Type != TokenType.EOF)
        {
            if (Current.Type == TokenType.LPAREN)
            {
                depth++;
                parts.Add(Advance().Value);
            }
            else if (Current.Type == TokenType.RPAREN)
            {
                depth--;
                if (depth > 0) parts.Add(Advance().Value);
                else Advance();
            }
            else
            {
                parts.Add(Advance().Value);
            }
        }
        return string.Join(" ", parts);
    }

    private void ParseMatchDefinitions(MatchRecognizeClause clause)
    {
        do
        {
            string name = ConsumeIdentifier("Expected pattern variable in MATCH_RECOGNIZE DEFINE").Value;
            Consume(TokenType.AS, "Expected AS in MATCH_RECOGNIZE DEFINE");
            clause.Definitions[name] = ParseExpression();
        }
        while (Match(TokenType.COMMA));
    }

    public OutputClause ParseOutputClause()
    {
        var columns = new List<SelectColumn>();
        do
        {
            columns.Add(ParseSelectColumn());
        } while (Match(TokenType.COMMA));

        TableReference? intoTable = null;
        if (Match(TokenType.INTO))
        {
            intoTable = ParseTableReference();
        }

        return new OutputClause(columns, intoTable);
    }

    // Pre-computed static set derived from LanguageMetadata — single source of truth, zero allocation per call.
    // Supplemented with a few parser-specific tokens that must never be treated as implicit aliases.
    private static readonly HashSet<string> _reservedKeywords = BuildReservedKeywords();

    private static HashSet<string> BuildReservedKeywords()
    {
        var set = new HashSet<string>(ETL_SQL.Common.LanguageMetadata.GetAllKeywords(), StringComparer.OrdinalIgnoreCase);
        // Parser-level tokens not in LanguageMetadata (internal SQL keywords used during parsing)
        set.Add("INSERTED"); set.Add("DELETED"); set.Add("ACTION");
        return set;
    }

    private bool IsKeyword(string value) => _reservedKeywords.Contains(value);

    /// <summary>True when the current token closes a comma-separated clause list (used to tolerate trailing commas).</summary>
    private bool AtClauseEnd() => Current.Type is TokenType.FROM or TokenType.INTO or TokenType.WHERE
        or TokenType.GROUP or TokenType.HAVING or TokenType.QUALIFY or TokenType.WINDOW or TokenType.ORDER
        or TokenType.LIMIT or TokenType.OFFSET or TokenType.FETCH or TokenType.FOR
        or TokenType.UNION or TokenType.EXCEPT or TokenType.INTERSECT
        or TokenType.RPAREN or TokenType.SEMICOLON or TokenType.EOF
        // Clauses that start with a contextual word: USING SAMPLE, MINUS, ON FAILURE.
        || (Current.Type == TokenType.USING && Peek.Type == TokenType.SAMPLE)
        || (Current.Type == TokenType.IDENTIFIER && Current.Value.Equals("MINUS", StringComparison.OrdinalIgnoreCase))
        || (Current.Type == TokenType.ON && IsContextualKeyword(Peek, "FAILURE"));

    public SelectColumn ParseSelectColumn()
    {
        Expression expr;
        if (Current.Type == TokenType.STAR)
        {
            var t = Advance();
            expr = ParseStarModifiers(null, t);
        }
        else if (Current.Type == TokenType.COLUMNS && Peek.Type == TokenType.LPAREN)
        {
            // COLUMNS(*) / COLUMNS(* EXCLUDE (...)) / COLUMNS('regex') — multi-column selector.
            var t = Advance(); // COLUMNS
            Consume(TokenType.LPAREN, "Expected '(' after COLUMNS");
            if (Current.Type == TokenType.STRING_LITERAL)
            {
                var pattern = Advance().Value;
                expr = new StarExpression(null, new List<string>(), new List<(string, Expression)>(), new List<(string, string)>())
                { Pattern = pattern, Line = t.Line, Column = t.Column };
            }
            else
            {
                Consume(TokenType.STAR, "Expected '*' or a 'regex' string inside COLUMNS(...)");
                expr = ParseStarModifiers(null, t);
            }
            Consume(TokenType.RPAREN, "Expected ')' to close COLUMNS(...)");
        }
        else
        {
            var start = Current;
            expr = ParseExpression();
            // b.* EXCLUDE (id). The parenthesis tells it from an alias with that name.
            if (expr is IdentifierExpression { Name: var name } && name.EndsWith(".*", StringComparison.Ordinal)
                && Current.Type is TokenType.EXCLUDE or TokenType.REPLACE or TokenType.RENAME && Peek.Type == TokenType.LPAREN)
                expr = ParseStarModifiers(name[..^2], start);
        }

        // A tag comment may sit on either side of the alias — `expr /* @d: ... */ AS name` reads
        // naturally when the tag documents the expression, and is the form the reference examples
        // use, while `expr AS name /* @d: ... */` reads naturally when it documents the output
        // column. Both attach to this column; a tag repeated on both sides takes its later value.
        Dictionary<string, string>? metadata = null;
        void CollectTags()
        {
            while (Match(TokenType.COLUMN_TAG))
            {
                metadata ??= new(StringComparer.OrdinalIgnoreCase);
                ParseMetadataTags(Previous.Value, metadata);
            }
        }

        CollectTags();

        string? alias = null;
        if (Match(TokenType.AS))
        {
            if (IsAlias(Current) || Current.Type == TokenType.STRING_LITERAL)
            {
                alias = Advance().Value;
            }
            else
            {
                throw new SyntaxException($"Expected alias after AS", Current.Line, Current.Column);
            }
        }
        else if (IsAlias(Current) && Current.Type != TokenType.EXPECT)
        {
            // EXPECT starts a data-quality clause, never an implicit alias. IsIdentifier is
            // permissive by design (it lets most keywords be aliases), so the clause keyword has to
            // be excluded here explicitly — otherwise `SELECT c EXPECT NOT NULL` would silently
            // alias the column "EXPECT" and drop the rule. `SELECT c AS EXPECT` still works.
            // `x &y` is meant as BITAND, not as x with the name of the dataset &y (#416).
            if (Current.Value.StartsWith('&') && Current.Offset < _source.Length && _source[Current.Offset] == '&') throw Unexpected("");
            // 0b101 and 5abc are not numbers. They were 0 with the name b101, and 5 with the name abc (#454).
            if (Previous.Type is TokenType.NUMBER or TokenType.FLOAT_NUMBER && Previous.EndOffset == Current.Offset
                && Current.Offset < _source.Length && (char.IsLetter(_source[Current.Offset]) || _source[Current.Offset] == '_'))
                throw new SyntaxException(
                    $"'{_source[Previous.Offset..Current.EndOffset]}' is not a number. Put AS before a column name", Previous.Line, Previous.Column);
            alias = Advance().Value;
        }

        CollectTags();

        // Data-quality expectations sit after the alias: `<expr> [AS <name>] EXPECT <rule>
        // [ON FAILURE <action>]`, repeatable. EXPECT is a reserved token, so it can never be read
        // as the implicit alias above — `SELECT c EXPECT NOT NULL` needs no AS.
        var expectations = new Quality.ColumnExpectClauseParser(this).ParseClauses();

        CollectTags();

        var col = new SelectColumn(expr, alias, metadata)
        {
            Expectations = expectations,
            Line = expr.Line,
            Column = expr.Column,
            EndLine = LastTokenEndLine,
            EndColumn = LastTokenEndColumn
        };
        return col;
    }

    /// <summary>
    /// Parses optional star modifiers after a consumed <c>*</c>: <c>EXCLUDE (cols)</c>,
    /// <c>REPLACE (expr AS col)</c>, <c>RENAME (col AS new)</c> (in that order, DuckDB/Snowflake style).
    /// Returns a plain <c>*</c> identifier when no modifiers are present.
    /// </summary>
    private Expression ParseStarModifiers(string? qualifier, Token starToken)
    {
        List<string>? exclude = null;
        List<(string, Expression)>? replace = null;
        List<(string, string)>? rename = null;

        if (Current.Type == TokenType.EXCLUDE)
        {
            Advance();
            Consume(TokenType.LPAREN, "Expected '(' after EXCLUDE");
            exclude = new List<string> { ConsumeIdentifier("Expected column name in EXCLUDE").Value };
            while (Match(TokenType.COMMA))
            {
                if (Current.Type == TokenType.RPAREN) break;
                exclude.Add(ConsumeIdentifier("Expected column name in EXCLUDE").Value);
            }
            Consume(TokenType.RPAREN, "Expected ')' after EXCLUDE list");
        }

        if (Current.Type == TokenType.REPLACE)
        {
            Advance();
            Consume(TokenType.LPAREN, "Expected '(' after REPLACE");
            replace = new List<(string, Expression)>();
            do
            {
                if (Current.Type == TokenType.RPAREN) break;
                var rexpr = ParseExpression();
                Consume(TokenType.AS, "Expected 'AS' in REPLACE (expression AS column)");
                var rcol = ConsumeIdentifier("Expected column name after AS in REPLACE").Value;
                replace.Add((rcol, rexpr));
            } while (Match(TokenType.COMMA));
            Consume(TokenType.RPAREN, "Expected ')' after REPLACE list");
        }

        if (Current.Type == TokenType.RENAME)
        {
            Advance();
            Consume(TokenType.LPAREN, "Expected '(' after RENAME");
            rename = new List<(string, string)>();
            do
            {
                if (Current.Type == TokenType.RPAREN) break;
                var from = ConsumeIdentifier("Expected column name in RENAME").Value;
                Consume(TokenType.AS, "Expected 'AS' in RENAME (column AS new_name)");
                var to = ConsumeIdentifier("Expected new name after AS in RENAME").Value;
                rename.Add((from, to));
            } while (Match(TokenType.COMMA));
            Consume(TokenType.RPAREN, "Expected ')' after RENAME list");
        }

        if (exclude == null && replace == null && rename == null)
        {
            var starName = qualifier != null ? $"{qualifier}.*" : "*";
            return new IdentifierExpression(starName) { Line = starToken.Line, Column = starToken.Column };
        }

        return new StarExpression(qualifier, exclude ?? new List<string>(), replace ?? new List<(string, Expression)>(), rename ?? new List<(string, string)>())
        {
            Line = starToken.Line,
            Column = starToken.Column,
            EndLine = LastTokenEndLine,
            EndColumn = LastTokenEndColumn
        };
    }

    public void ParseMetadataTags(string tagContent, Dictionary<string, string> metadata)
    {
        // Expected format: @tag: value; @tag2: value2;
        // Quote-aware: a value whose first non-whitespace character is ' or " runs to the
        // matching close quote — ';', ',' and '@' inside it are literal, and a doubled
        // same-kind quote stands for a literal quote (SQL style; no backslash escaping,
        // which would collide with @expect MATCHES regexes). Values are stored verbatim,
        // quotes included — consumers strip them. A quote appearing mid-value in an
        // unquoted value is literal (e.g. @d: John's column). Outside quotes, tags end
        // at ';' or at a ',' that directly precedes the next '@tag'.
        int i = 0;
        int n = tagContent.Length;
        while (i < n)
        {
            while (i < n && tagContent[i] != '@') i++;
            if (i >= n) break;
            i++;

            int nameStart = i;
            while (i < n && tagContent[i] != ':' && tagContent[i] != ';' && tagContent[i] != ',') i++;
            var tagName = tagContent[nameStart..i].Trim();

            if (i >= n || tagContent[i] != ':')
            {
                // Handle @tag (boolean existence or just key name)
                if (tagName.Length > 0) metadata[tagName] = "true";
                if (i < n) i++;
                continue;
            }
            i++; // ':'

            while (i < n && char.IsWhiteSpace(tagContent[i])) i++;
            int valueStart = i;
            if (i < n && (tagContent[i] == '\'' || tagContent[i] == '"'))
            {
                char quote = tagContent[i];
                i++;
                while (i < n)
                {
                    if (tagContent[i] == quote)
                    {
                        if (i + 1 < n && tagContent[i + 1] == quote) { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
            }
            while (i < n && tagContent[i] != ';')
            {
                if (tagContent[i] == ',' && NextTagFollows(tagContent, i + 1)) break;
                i++;
            }
            if (tagName.Length > 0) metadata[tagName] = tagContent[valueStart..i].Trim();
            if (i < n) i++; // ';' or ','
        }
    }

    private static bool NextTagFollows(string content, int index)
    {
        while (index < content.Length && char.IsWhiteSpace(content[index])) index++;
        return index < content.Length && content[index] == '@';
    }

    public Expression ParseExpression() => _expressionParser.ParseExpression();

    /// <inheritdoc cref="ExpressionParser.ParseColumnDefault"/>
    public Expression ParseColumnDefault() => _expressionParser.ParseColumnDefault();

    /// <inheritdoc />
    public Expression ParseExpressionNoLogical() => _expressionParser.ParseExpressionNoLogical();

    /// <inheritdoc />
    public Expression ParseExpressionTerm() => _expressionParser.ParseExpressionTerm();

    /// <inheritdoc />
    string? IParser.ExactSource(Token start, Token end) =>
        !string.IsNullOrEmpty(_source) && start.Offset >= 0 && start.Offset < end.EndOffset && end.EndOffset <= _source.Length
            ? _source[start.Offset..end.EndOffset] : null;

    public string SliceSource(Token start, Token end)
    {
        if (!string.IsNullOrEmpty(_source) &&
            start.Offset >= 0 && end.EndOffset <= _source.Length && start.Offset < end.EndOffset)
            return _source[start.Offset..end.EndOffset].Trim();

        // No source (the parser was handed tokens alone): rebuild from the tokens, re-quoting
        // string literals so the result is still valid script text rather than a lossy summary.
        var startIndex = _tokens.IndexOf(start);
        var endIndex = _tokens.IndexOf(end);
        if (startIndex < 0 || endIndex < startIndex) return start.Value;

        var parts = new List<string>(endIndex - startIndex + 1);
        for (var i = startIndex; i <= endIndex; i++)
        {
            var token = _tokens[i];
            parts.Add(token.Type == TokenType.STRING_LITERAL
                ? $"'{token.Value.Replace("'", "''")}'"
                : token.Value);
        }
        return string.Join(' ', parts);
    }

    /// <summary>
    /// The rest of a FROM list. A comma joins like CROSS JOIN, and <c>, LATERAL (subquery)</c> like CROSS APPLY.
    /// The joins run from left to right, but a join binds more strongly than a comma. For the other joins both give the same
    /// rows. For RIGHT and FULL they do not, so these are refused.
    /// </summary>
    // COMPAT_BREAK: 0.24 — `a, b RIGHT JOIN c` was read as `(a, b) RIGHT JOIN c` (#469).
    private void ParseCommasAndJoins(List<JoinClause> joins)
    {
        var afterComma = false;
        do
        {
            while (Match(TokenType.COMMA))
            {
                afterComma = true;
                var joinType = Match(TokenType.LATERAL) ? "CROSS APPLY" : "CROSS JOIN";
                joins.Add(new JoinClause(joinType, ParseTableReference(), new LiteralExpression(true, TokenType.NUMBER)));
            }
            var next = ParseJoins();
            if (afterComma && next.Find(join => join.JoinType is "RIGHT" or "FULL") is { } outer)
                throw new SyntaxException($"{outer.JoinType} JOIN does not work after a comma in FROM. Use CROSS JOIN in place of the comma, or put this join in a subquery", outer.Line, outer.Column);
            joins.AddRange(next);
        } while (Current.Type == TokenType.COMMA);
    }

    public List<JoinClause> ParseJoins()
    {
        var joins = new List<JoinClause>();
        while (Current.Type == TokenType.JOIN || Current.Type == TokenType.INNER || Current.Type == TokenType.LEFT ||
               Current.Type == TokenType.RIGHT || Current.Type == TokenType.OUTER || Current.Type == TokenType.FULL ||
               Current.Type == TokenType.CROSS || Current.Type == TokenType.APPLY || Current.Type == TokenType.SEMI ||
               Current.Type == TokenType.ANTI || Current.Type == TokenType.HASH || Current.Type == TokenType.LOOP || Current.Type == TokenType.MERGE ||
               Current.Type == TokenType.FUZZY || Current.Type == TokenType.ASOF || AtNaturalJoin())
        {
            var joinToken = Current;
            bool isNatural = AtNaturalJoin();
            if (isNatural) Advance();
            string joinType = "INNER";
            JoinHint hint = JoinHint.None;

            if (Match(TokenType.ASOF))
            {
                // ASOF JOIN / ASOF [LEFT] JOIN — nearest-match temporal/inequality join.
                joinType = "ASOF";
                if (Match(TokenType.LEFT)) { Match(TokenType.OUTER); joinType = "ASOF LEFT"; }
                else Match(TokenType.INNER);
                Consume(TokenType.JOIN, "Expected 'JOIN' after ASOF");
            }
            else if (Match(TokenType.FUZZY))
            {
                joinType = "FUZZY";
                Consume(TokenType.JOIN, "Expected 'JOIN' after FUZZY");
            }
            else if (Match(TokenType.INNER))
            {
                joinType = "INNER";
                if (Match(TokenType.HASH)) hint = JoinHint.Hash;
                else if (Match(TokenType.LOOP)) hint = JoinHint.Loop;
                else if (Match(TokenType.MERGE)) hint = JoinHint.Merge;
                Consume(TokenType.JOIN, "Expected 'JOIN' after INNER [hint]");
            }
            else if (Match(TokenType.LEFT))
            {
                joinType = "LEFT"; Match(TokenType.OUTER);
                if (Match(TokenType.SEMI)) { joinType = "LEFT SEMI"; Consume(TokenType.JOIN, "Expected 'JOIN' after LEFT SEMI"); }
                else if (Match(TokenType.ANTI)) { joinType = "LEFT ANTI"; Consume(TokenType.JOIN, "Expected 'JOIN' after LEFT ANTI"); }
                else if (Match(TokenType.FUZZY)) { joinType = "LEFT FUZZY"; Consume(TokenType.JOIN, "Expected 'JOIN' after LEFT FUZZY"); }
                else
                {
                    if (Match(TokenType.HASH)) hint = JoinHint.Hash;
                    else if (Match(TokenType.LOOP)) hint = JoinHint.Loop;
                    else if (Match(TokenType.MERGE)) hint = JoinHint.Merge;
                    Consume(TokenType.JOIN, "Expected 'JOIN'");
                }
            }
            else if (Match(TokenType.RIGHT))
            {
                joinType = "RIGHT"; Match(TokenType.OUTER);
                if (Match(TokenType.HASH)) hint = JoinHint.Hash;
                else if (Match(TokenType.LOOP)) hint = JoinHint.Loop;
                else if (Match(TokenType.MERGE)) hint = JoinHint.Merge;
                Consume(TokenType.JOIN, "Expected 'JOIN'");
            }
            else if (Match(TokenType.FULL))
            {
                joinType = "FULL"; Match(TokenType.OUTER);
                if (Match(TokenType.HASH)) hint = JoinHint.Hash;
                else if (Match(TokenType.LOOP)) hint = JoinHint.Loop;
                else if (Match(TokenType.MERGE)) hint = JoinHint.Merge;
                Consume(TokenType.JOIN, "Expected 'JOIN'");
            }
            else if (Match(TokenType.HASH))
            {
                hint = JoinHint.Hash;
                Consume(TokenType.JOIN, "Expected 'JOIN' after HASH");
            }
            else if (Match(TokenType.LOOP))
            {
                hint = JoinHint.Loop;
                Consume(TokenType.JOIN, "Expected 'JOIN' after LOOP");
            }
            else if (Match(TokenType.MERGE))
            {
                hint = JoinHint.Merge;
                Consume(TokenType.JOIN, "Expected 'JOIN' after MERGE");
            }
            else if (Match(TokenType.CROSS))
            {
                if (Match(TokenType.APPLY)) joinType = "CROSS APPLY";
                else if (Match(TokenType.JOIN)) joinType = "CROSS JOIN";
                else throw new SyntaxException("Expected JOIN or APPLY after CROSS", Current.Line, Current.Column);
            }
            else if (Match(TokenType.OUTER))
            {
                if (Match(TokenType.APPLY)) joinType = "OUTER APPLY";
                else { joinType = "LEFT"; Consume(TokenType.JOIN, "Expected 'JOIN' after 'OUTER'"); }
            }
            else if (Match(TokenType.SEMI))
            {
                joinType = "SEMI";
                Consume(TokenType.JOIN, "Expected 'JOIN' after 'SEMI'");
            }
            else if (Match(TokenType.ANTI))
            {
                joinType = "ANTI";
                Consume(TokenType.JOIN, "Expected 'JOIN' after 'ANTI'");
            }
            else if (Match(TokenType.APPLY)) { joinType = "CROSS APPLY"; }
            else if (Match(TokenType.JOIN)) { joinType = "INNER"; }

            // LATERAL is the ANSI/DuckDB spelling of APPLY: `JOIN LATERAL`/`CROSS JOIN LATERAL`
            // behave as CROSS APPLY, `LEFT JOIN LATERAL` as OUTER APPLY. The correlated right side
            // is parsed identically; an explicit `ON <predicate>` (if present) is carried through.
            if (Match(TokenType.LATERAL))
            {
                joinType = joinType switch
                {
                    "LEFT" => "OUTER APPLY",
                    "INNER" or "CROSS JOIN" => "CROSS APPLY",
                    _ => throw new SyntaxException($"LATERAL is only supported with [INNER] JOIN, LEFT JOIN, or CROSS JOIN (got '{joinType}').", Current.Line, Current.Column)
                };
            }

            if (isNatural && joinType is not ("INNER" or "LEFT" or "RIGHT" or "FULL"))
                throw new SyntaxException($"NATURAL is only for INNER, LEFT, RIGHT and FULL joins (got '{joinType}')", joinToken.Line, joinToken.Column);

            var joinTable = ParseTableReference();
            List<string>? usingColumns = null;
            Expression? onCondition = null;
            int? keepBest = null;
            if (isNatural)
            {
                onCondition = new LiteralExpression(true, TokenType.NUMBER);
            }
            else if (Current.Type == TokenType.USING && Peek.Type == TokenType.LPAREN
                && joinType is "INNER" or "LEFT" or "RIGHT" or "FULL" or "SEMI" or "ANTI" or "LEFT SEMI" or "LEFT ANTI")
            {
                usingColumns = ParseUsingColumns();
                onCondition = new LiteralExpression(true, TokenType.NUMBER);
            }
            else if (!joinType.Contains("APPLY") && joinType != "CROSS JOIN")
            {
                Consume(TokenType.ON, $"Expected 'ON' after {joinType} JOIN table");
                onCondition = ParseExpression();
            }
            else if (joinType.Contains("APPLY") && Match(TokenType.ON))
            {
                // LATERAL (or APPLY) with an explicit join predicate, e.g. `LEFT JOIN LATERAL (...) ON true`.
                onCondition = ParseExpression();
            }
            else
            {
                // CROSS JOIN, or APPLY without an explicit predicate.
                onCondition = new LiteralExpression(true, TokenType.NUMBER);
            }

            // FUZZY JOIN: optional KEEP BEST <n>
            if (joinType.Contains("FUZZY") && Current.Type == TokenType.KEEP)
            {
                Advance(); // consume KEEP
                // BEST is an identifier token (not a reserved word)
                if (Current.Value?.Equals("BEST", StringComparison.OrdinalIgnoreCase) == true) Advance();
                if (int.TryParse(Current.Value, out var kb) && kb > 0) { keepBest = kb; Advance(); }
                else throw new SyntaxException("Expected a positive integer after KEEP BEST", Current.Line, Current.Column);
            }

            joins.Add(new JoinClause(joinType, joinTable, onCondition!, hint, keepBest)
            {
                Using = usingColumns,
                IsNatural = isNatural,
                Line = joinToken.Line,
                Column = joinToken.Column
            });
        }
        return joins;
    }

    private bool AtNaturalJoin() => IsNaturalJoin(Current);

    /// <summary><c>NATURAL</c> is a name, except before a join. After <c>AS</c> it is always a name.</summary>
    private bool IsNaturalJoin(Token token) =>
        token.Type == TokenType.IDENTIFIER && token.Value.Equals("NATURAL", StringComparison.OrdinalIgnoreCase)
        && Previous.Type != TokenType.AS
        && Peek.Type is TokenType.JOIN or TokenType.INNER or TokenType.LEFT or TokenType.RIGHT or TokenType.FULL or TokenType.CROSS;

    private List<string> ParseUsingColumns()
    {
        Consume(TokenType.USING, "Expected USING");
        Consume(TokenType.LPAREN, "Expected '(' after USING");
        var columns = new List<string>();
        do
        {
            var column = ConsumeIdentifier("Expected a column name in USING");
            if (columns.Contains(column.Value, StringComparer.OrdinalIgnoreCase))
                throw new SyntaxException($"USING has the column '{column.Value}' twice", column.Line, column.Column);
            columns.Add(column.Value);
        }
        while (Match(TokenType.COMMA));
        Consume(TokenType.RPAREN, "Expected ')' after the columns of USING");
        return columns;
    }

    private void ValidateGotoScoping(Script script)
    {
        var labels = new Dictionary<string, (SectionLabelStatement Label, List<AstNode> Ancestors)>(StringComparer.OrdinalIgnoreCase);
        var gotos = new List<(GotoStatement Goto, List<AstNode> Ancestors)>();

        TraverseAstForScoping(script, new List<AstNode>(), labels, gotos, script);

        // Build map of top-level statements to batch index
        var topLevelStatementToBatch = new Dictionary<Statement, int>();
        int currentBatch = 0;
        foreach (var stmt in script.Statements)
        {
            if (stmt is GoStatement)
            {
                currentBatch++;
            }
            else
            {
                topLevelStatementToBatch[stmt] = currentBatch;
            }
        }

        foreach (var item in gotos)
        {
            var gotoStmt = item.Goto;
            var gotoAncestors = item.Ancestors;

            if (!labels.TryGetValue(gotoStmt.LabelName, out var target))
            {
                script.Diagnostics.Add(new Diagnostic($"Label '{gotoStmt.LabelName}' is not defined in this script.", gotoStmt.Line, gotoStmt.Column, DiagnosticSeverity.Error, "SEMANTIC"));
                continue;
            }

            var labelStmt = target.Label;
            var labelAncestors = target.Ancestors;

            // Ensure they are in the same batch
            Statement GetTopLevelStatement(Statement s, List<AstNode> ancestors)
            {
                if (ancestors.Count <= 1) return s;
                return (Statement)ancestors[1];
            }

            var gotoTop = GetTopLevelStatement(gotoStmt, gotoAncestors);
            var labelTop = GetTopLevelStatement(labelStmt, labelAncestors);
            if (topLevelStatementToBatch.TryGetValue(gotoTop, out var gotoBatch) &&
                topLevelStatementToBatch.TryGetValue(labelTop, out var labelBatch) &&
                gotoBatch != labelBatch)
            {
                script.Diagnostics.Add(new Diagnostic($"GOTO cannot jump across GO batch boundaries to label '{gotoStmt.LabelName}'.", gotoStmt.Line, gotoStmt.Column, DiagnosticSeverity.Error, "SEMANTIC"));
                continue;
            }

            // Find lowest common ancestor
            int commonCount = 0;
            int minLen = Math.Min(gotoAncestors.Count, labelAncestors.Count);
            while (commonCount < minLen && gotoAncestors[commonCount] == labelAncestors[commonCount])
            {
                commonCount++;
            }

            // Check nodes in the label's path after the common prefix
            for (int i = commonCount; i < labelAncestors.Count; i++)
            {
                var parent = labelAncestors[i - 1];
                if (parent is WhileStatement || parent is ForStatement || parent is ForeachStatement || parent is IfStatement || parent is TryCatchStatement || parent is ParallelStatement)
                {
                    string typeStr = parent.GetType().Name.Replace("Statement", "");
                    script.Diagnostics.Add(new Diagnostic($"GOTO cannot jump into nested {typeStr} block to label '{gotoStmt.LabelName}'.", gotoStmt.Line, gotoStmt.Column, DiagnosticSeverity.Error, "SEMANTIC"));
                    break;
                }
            }
        }
    }

    private void TraverseAstForScoping(AstNode node, List<AstNode> ancestors, Dictionary<string, (SectionLabelStatement Label, List<AstNode> Ancestors)> labels, List<(GotoStatement Goto, List<AstNode> Ancestors)> gotos, Script script)
    {
        if (node == null) return;

        var currentAncestors = new List<AstNode>(ancestors);

        if (node is SectionLabelStatement label)
        {
            if (labels.ContainsKey(label.LabelName))
            {
                script.Diagnostics.Add(new Diagnostic($"Duplicate label '{label.LabelName}' defined in script.", label.Line, label.Column, DiagnosticSeverity.Error, "SEMANTIC"));
            }
            else
            {
                label.IsTopLevel = !currentAncestors.Any(a => a is WhileStatement || a is ForStatement || a is ForeachStatement || a is IfStatement || a is TryCatchStatement || a is ParallelStatement);
                labels[label.LabelName] = (label, currentAncestors);
            }
        }
        else if (node is GotoStatement @goto)
        {
            gotos.Add((@goto, currentAncestors));
        }

        currentAncestors.Add(node);

        if (node is Script s)
        {
            foreach (var stmt in s.Statements) TraverseAstForScoping(stmt, currentAncestors, labels, gotos, script);
        }
        else if (node is BlockStatement block)
        {
            foreach (var stmt in block.Statements) TraverseAstForScoping(stmt, currentAncestors, labels, gotos, script);
        }
        else if (node is WhileStatement @while)
        {
            TraverseAstForScoping(@while.Condition, currentAncestors, labels, gotos, script);
            TraverseAstForScoping(@while.Body, currentAncestors, labels, gotos, script);
        }
        else if (node is ForStatement @for)
        {
            TraverseAstForScoping(@for.StartValue, currentAncestors, labels, gotos, script);
            TraverseAstForScoping(@for.EndValue, currentAncestors, labels, gotos, script);
            if (@for.StepValue != null) TraverseAstForScoping(@for.StepValue, currentAncestors, labels, gotos, script);
            TraverseAstForScoping(@for.Body, currentAncestors, labels, gotos, script);
        }
        else if (node is ForeachStatement @foreach)
        {
            TraverseAstForScoping(@foreach.ListExpression, currentAncestors, labels, gotos, script);
            TraverseAstForScoping(@foreach.Body, currentAncestors, labels, gotos, script);
        }
        else if (node is IfStatement @if)
        {
            TraverseAstForScoping(@if.Condition, currentAncestors, labels, gotos, script);
            TraverseAstForScoping(@if.IfBody, currentAncestors, labels, gotos, script);
            if (@if.ElseIfClauses != null)
            {
                foreach (var elseif in @if.ElseIfClauses) TraverseAstForScoping(elseif.Body, currentAncestors, labels, gotos, script);
            }
            if (@if.ElseBody != null) TraverseAstForScoping(@if.ElseBody, currentAncestors, labels, gotos, script);
        }
        else if (node is TryCatchStatement tc)
        {
            TraverseAstForScoping(tc.TryBody, currentAncestors, labels, gotos, script);
            TraverseAstForScoping(tc.CatchBody, currentAncestors, labels, gotos, script);
        }
        else if (node is ParallelStatement p)
        {
            TraverseAstForScoping(p.Body, currentAncestors, labels, gotos, script);
        }
    }
}

