using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Parser;

public interface IParser
{
    Token Current { get; }
    Token Peek { get; }
    Token Peek2 { get; }
    Token Previous { get; }
    int LastTokenEndLine { get; }
    int LastTokenEndColumn { get; }
    int LastTokenEndOffset { get; }
    Token LookAhead(int distance);
    Token Advance();
    bool Match(TokenType type);

    /// <summary>Reads an optional <c>NULLS FIRST</c> or <c>NULLS LAST</c> after a sort key.</summary>
    bool? ParseNullsPlacement();
    Token Consume(TokenType type, string message);
    Token ConsumeIdentifier(string message);
    /// <summary>The error for the current token, with its own message for a character that is not part of the language.</summary>
    SyntaxException Unexpected(string message);
    Statement ParseStatement();
    Statement ParseQuery();
    bool IsQueryStart();
    bool IsInsertQueryStart();
    Statement AttachCtes(Statement stmt, System.Collections.Generic.List<CteDefinition> ctes, bool isRecursive);
    Statement ParseDuckPivotStatement();
    Statement ParseDuckUnpivotStatement();
    Expression ParseExpression();

    /// <summary>Parses at comparison precedence, stopping below <c>AND</c>/<c>OR</c>.</summary>
    Expression ParseExpressionNoLogical();

    /// <summary>Parses at additive precedence, the level SQL <c>BETWEEN</c> bounds use.</summary>
    Expression ParseExpressionTerm();

    /// <summary>Parses the value of DEFAULT in a column definition, where NOT NULL is the next rule of the column.</summary>
    Expression ParseColumnDefault();

    /// <summary>
    /// The text spanned by a token range, as written. Falls back to rebuilding from the tokens
    /// themselves when the parser was handed tokens with no source, so a construct that quotes
    /// itself back (a data-quality rule, for one) still reads correctly.
    /// </summary>
    string SliceSource(Token start, Token end);

    string? ExactSource(Token start, Token end) => null;
    string ParseType();
    TableReference ParseTableReference(bool allowFunction = true, bool allowWithClause = true, bool allowAlias = true);
    SelectColumn ParseSelectColumn();
    OutputClause ParseOutputClause();
    bool IsIdentifier(Token token);
    bool IsDataType(TokenType type);
    void ParseMetadataTags(string tagContent, Dictionary<string, string> metadata);
    List<JoinClause> ParseJoins();
    void Backtrack();
    string CaptureRawBlock();
}
