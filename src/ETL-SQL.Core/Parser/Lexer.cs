using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Parser;
/// <summary>
/// Lexer for the ETL-SQL language. Converts source code into a stream of tokens.
/// </summary>
public class Lexer
{
    private readonly string _source;

    /// <summary>
    /// The text being lexed. Callers that build a parser from these tokens pass it through so
    /// constructs that quote themselves back report the source as written.
    /// </summary>
    public string Source => _source;
    private int _position;
    private int _line;
    private int _column;

    private static readonly Dictionary<string, TokenType> Keywords = InitializeKeywords();

    private static Dictionary<string, TokenType> InitializeKeywords()
    {
        var dict = new Dictionary<string, TokenType>(StringComparer.OrdinalIgnoreCase);

        // Add all Keywords from all categories
        foreach (var kw in LanguageMetadata.GetAllKeywords())
        {
            if (Enum.TryParse<TokenType>(kw, true, out var type))
                dict[kw] = type;
        }

        // Add all Functions
        foreach (var f in LanguageMetadata.Functions)
        {
            if (Enum.TryParse<TokenType>(f, true, out var type))
                dict[f] = type;
        }

        // Explicit mappings for safety or variations
        dict["GROUP"] = TokenType.GROUP;
        dict["BY"] = TokenType.BY;
        dict["ORDER"] = TokenType.ORDER;
        dict["ROLLUP"] = TokenType.ROLLUP;
        dict["CUBE"] = TokenType.CUBE;
        dict["GROUPING"] = TokenType.GROUPING;
        dict["FILE"] = TokenType.FILE;  // Reserved table name — not a keyword, but must lex as FILE for deprecation detection
        dict["DESCRIBE"] = TokenType.DESCRIBE;
        dict["SEND_EMAIL"] = TokenType.SEND_EMAIL;
        dict["SEND_FILE"] = TokenType.SEND_FILE;
        dict["RECEIVE_FILE"] = TokenType.RECEIVE_FILE;
        dict["FILE_SEND"] = TokenType.FILE_SEND;
        dict["FILE_RECEIVE"] = TokenType.FILE_RECEIVE;
        dict["COPY_FILE"] = TokenType.COPY_FILE;
        dict["MOVE_FILE"] = TokenType.MOVE_FILE;
        dict["RENAME_FILE"] = TokenType.RENAME_FILE;
        dict["DELETE_FILE"] = TokenType.DELETE_FILE;
        dict["COMPRESS_FILE"] = TokenType.COMPRESS_FILE;
        dict["DECOMPRESS_FILE"] = TokenType.DECOMPRESS_FILE;
        dict["ENCRYPT_FILE"] = TokenType.ENCRYPT_FILE;
        dict["DECRYPT_FILE"] = TokenType.DECRYPT_FILE;
        dict["CREATE_DIRECTORY"] = TokenType.CREATE_DIRECTORY;
        dict["DELETE_DIRECTORY"] = TokenType.DELETE_DIRECTORY;
        dict["RENAME_DIRECTORY"] = TokenType.RENAME_DIRECTORY;
        dict["MOVE_DIRECTORY"] = TokenType.MOVE_DIRECTORY;
        dict["COPY_DIRECTORY"] = TokenType.COPY_DIRECTORY;
        dict["DELETE_DIRECTORY_CONTENTS"] = TokenType.DELETE_DIRECTORY_CONTENTS;
        dict["COMPRESS_DIRECTORY"] = TokenType.COMPRESS_DIRECTORY;
        dict["DECOMPRESS_DIRECTORY"] = TokenType.DECOMPRESS_DIRECTORY;
        dict["ENCRYPT_DIRECTORY"] = TokenType.ENCRYPT_DIRECTORY;
        dict["DECRYPT_DIRECTORY"] = TokenType.DECRYPT_DIRECTORY;
        dict["SFTP"] = TokenType.SFTP;
        dict["FTP_CONN"] = TokenType.FTP_CONN;
        dict["AZURE_BLOB"] = TokenType.AZURE_BLOB;
        dict["CLOSE"] = TokenType.CLOSE;
        dict["EACH"] = TokenType.EACH;
        dict["FOREACH"] = TokenType.FOREACH;
        dict["RAISERROR"] = TokenType.RAISEERROR;
        dict["NUMBER"] = TokenType.NUMERIC;

        // ── Report-SQL keywords (Phase 9A) ─────────────────────────────
        // These are registered so the lexer produces typed tokens inside
        // CREATE VISUAL / CREATE PAGE / CREATE DATASET statements.
        // They are non-reserved: outside those contexts the parser treats them as identifiers.
        dict["VISUAL"] = TokenType.VISUAL;
        dict["PAGE"] = TokenType.PAGE;
        dict["DATASET"] = TokenType.DATASET;
        dict["LAYOUT"] = TokenType.LAYOUT;
        dict["MAPPINGS"] = TokenType.MAPPINGS;
        dict["OPTIONS"] = TokenType.OPTIONS;
        dict["ACTIONS"] = TokenType.ACTIONS;
        dict["STRUCTURE"] = TokenType.STRUCTURE;
        dict["MAP"] = TokenType.MAP;
        dict["SERIES"] = TokenType.SERIES;
        // SOURCE is already registered via LanguageMetadata (maps to TokenType.SOURCE)
        dict["BAR"] = TokenType.BAR;
        dict["LINE"] = TokenType.LINE;
        dict["SCATTER"] = TokenType.SCATTER;
        dict["PIE"] = TokenType.PIE;
        dict["SLICER"] = TokenType.SLICER;
        dict["CARD"] = TokenType.CARD;
        dict["HEATMAP"] = TokenType.HEATMAP;
        dict["DONUT"] = TokenType.DONUT;
        dict["HBAR"] = TokenType.HBAR;
        dict["BOXPLOT"] = TokenType.BOXPLOT;
        dict["TREEMAP"] = TokenType.TREEMAP;
        dict["COLORS"] = TokenType.COLORS;
        dict["BOTTOM"] = TokenType.BOTTOM;   // position keyword; TOP/LEFT/RIGHT come from LanguageMetadata
        dict["ON_CLICK"] = TokenType.ON_CLICK;
        dict["DRILL_DOWN"] = TokenType.DRILL_DOWN;
        dict["DRILL_IN"] = TokenType.DRILL_IN;
        dict["DRILL_REPORT"] = TokenType.DRILL_REPORT;
        dict["SET_PARAMETER"] = TokenType.SET_PARAMETER;
        dict["ON_CHANGE"] = TokenType.ON_CHANGE;
        dict["ON_SUBMIT"] = TokenType.ON_SUBMIT;
        dict["REFRESH"] = TokenType.REFRESH;
        // EVERY and COMPRESS are already registered via LanguageMetadata
        dict["TTL"] = TokenType.TTL;
        dict["KEYFILE"] = TokenType.KEYFILE;
        dict["X_AXIS"] = TokenType.X_AXIS;
        dict["TEMPLATE"] = TokenType.TEMPLATE;
        dict["TEMPLATE_PATH"] = TokenType.TEMPLATE_PATH;
        dict["Y_AXIS"] = TokenType.Y_AXIS;
        dict["REPORT"] = TokenType.REPORT;
        dict["EXPORT"] = TokenType.EXPORT;
        dict["PAGES"] = TokenType.PAGES;
        dict["DESCRIPTION"] = TokenType.DESCRIPTION;

        // ── Report-SQL keywords (Phase 9.3) ────────────────────────────
        dict["STYLE"] = TokenType.STYLE;
        dict["CONTAINER"] = TokenType.CONTAINER;
        dict["BOX"] = TokenType.BOX;
        dict["SCROLL"] = TokenType.SCROLL;
        dict["NAVIGATION"] = TokenType.NAVIGATION;
        dict["COMBO"] = TokenType.COMBO;
        dict["TAB"] = TokenType.NAV_TAB;
        dict["BUTTON"] = TokenType.BUTTON;
        dict["LINK"] = TokenType.LINK_NAV;
        dict["DATEPICKER"] = TokenType.DATEPICKER;
        dict["RELDATEPICKER"] = TokenType.RELDATEPICKER;
        dict["SLIDER"] = TokenType.SLIDER;
        dict["MULTISELECT"] = TokenType.MULTISELECT;
        dict["SEARCH"] = TokenType.SEARCH;
        dict["GAUGE"] = TokenType.GAUGE;
        dict["FUNNEL"] = TokenType.FUNNEL;
        dict["WATERFALL"] = TokenType.WATERFALL;
        dict["RADAR"] = TokenType.RADAR;
        dict["BUBBLE"] = TokenType.BUBBLE;
        dict["CANDLESTICK"] = TokenType.CANDLESTICK;
        dict["GANTT"] = TokenType.GANTT;
        dict["FORMATTING"] = TokenType.FORMATTING;
        dict["EXPECT"] = TokenType.EXPECT;
        dict["PLACEHOLDER"] = TokenType.PLACEHOLDER;
        dict["ICON"] = TokenType.ICON;
        dict["PINNABLE"] = TokenType.PINNABLE;
        dict["CONTENT"] = TokenType.CONTENT;
        dict["ON_LOAD"] = TokenType.ON_LOAD;
        dict["MOBILE_LAYOUT"] = TokenType.MOBILE_LAYOUT;
        dict["BREAKPOINT"] = TokenType.BREAKPOINT;
        dict["ANNOTATIONS"] = TokenType.ANNOTATIONS;
        dict["POINT"] = TokenType.POINT;
        dict["COORD"] = TokenType.COORD;
        dict["ACTIVE_STYLE"] = TokenType.ACTIVE_STYLE;
        dict["SEGMENT_STYLE"] = TokenType.SEGMENT_STYLE;
        dict["LINE_DASH"] = TokenType.LINE_DASH;


        // ── Overlay keywords (Phase 9F) ────────────────────────────────
        dict["OVERLAYS"] = TokenType.OVERLAYS;
        dict["GOAL"] = TokenType.GOAL;
        dict["AVERAGE"] = TokenType.AVERAGE;
        dict["MOVING_AVG"] = TokenType.MOVING_AVG;
        dict["LINEAR"] = TokenType.LINEAR;
        dict["EXPONENTIAL"] = TokenType.EXPONENTIAL;
        dict["LOGARITHMIC"] = TokenType.LOGARITHMIC;
        dict["POLYNOMIAL"] = TokenType.POLYNOMIAL;
        dict["POWER"] = TokenType.POWER;
        dict["SOLID"] = TokenType.SOLID;
        dict["DASHED"] = TokenType.DASHED;
        dict["DOTTED"] = TokenType.DOTTED;
        dict["COLOR"] = TokenType.COLOR;
        dict["FONT_COLOR"] = TokenType.FONT_COLOR;
        dict["DATA_BAR"] = TokenType.DATA_BAR;
        dict["COLOR_SCALE"] = TokenType.COLOR_SCALE;
        dict["ICON_SET"] = TokenType.ICON_SET;
        dict["HYPERLINK"] = TokenType.HYPERLINK;
        dict["SPARKLINE"] = TokenType.SPARKLINE;
        dict["SUMMARY"] = TokenType.SUMMARY;
        dict["GRAND_TOTAL"] = TokenType.GRAND_TOTAL;
        dict["GRAND_TOTAL_ROW"] = TokenType.GRAND_TOTAL_ROW;
        dict["GRAND_TOTAL_COLUMN"] = TokenType.GRAND_TOTAL_COLUMN;
        dict["SUMMARIZE_ROW"] = TokenType.SUMMARIZE_ROW;
        dict["SUMMARIZE_COLUMN"] = TokenType.SUMMARIZE_COLUMN;
        dict["FREEZE"] = TokenType.FREEZE;
        dict["TOTAL_POSITION"] = TokenType.TOTAL_POSITION;
        dict["DEFAULT_SORT"] = TokenType.DEFAULT_SORT;
        dict["GRID"] = TokenType.GRID;
        dict["DATA_LABELS"] = TokenType.DATA_LABELS;
        dict["DATA_LABELS_POSITION"] = TokenType.DATA_LABELS_POSITION;
        dict["FONT_FAMILY"] = TokenType.FONT_FAMILY;
        dict["FONT_WEIGHT"] = TokenType.FONT_WEIGHT;
        dict["GAUGE_STYLE"] = TokenType.GAUGE_STYLE;
        dict["SHOW_NO_DATA_PLACEHOLDER"] = TokenType.SHOW_NO_DATA_PLACEHOLDER;
        dict["INTERACTIONS"] = TokenType.INTERACTIONS;
        dict["HIGHLIGHT"] = TokenType.HIGHLIGHT;
        dict["CENTER"] = TokenType.CENTER;
        dict["FONT_SIZE"] = TokenType.FONT_SIZE;
        dict["INSIDE"] = TokenType.INSIDE;
        dict["INSIDE_TOP"] = TokenType.INSIDE_TOP;
        dict["INSIDE_BOTTOM"] = TokenType.INSIDE_BOTTOM;
        dict["INSIDE_LEFT"] = TokenType.INSIDE_LEFT;
        dict["INSIDE_RIGHT"] = TokenType.INSIDE_RIGHT;
        dict["INSIDE_TOP_LEFT"] = TokenType.INSIDE_TOP_LEFT;
        dict["INSIDE_TOP_RIGHT"] = TokenType.INSIDE_TOP_RIGHT;
        dict["INSIDE_BOTTOM_LEFT"] = TokenType.INSIDE_BOTTOM_LEFT;
        dict["INSIDE_BOTTOM_RIGHT"] = TokenType.INSIDE_BOTTOM_RIGHT;
        dict["HEADER"] = TokenType.HEADER;
        dict["FOOTER"] = TokenType.FOOTER;
        dict["NONE"] = TokenType.NONE;
        dict["CSS"] = TokenType.CSS;
        dict["JS"] = TokenType.JS;
        dict["FAVICON"] = TokenType.FAVICON;
        dict["LOGO"] = TokenType.LOGO;
        dict["BACKGROUND"] = TokenType.BACKGROUND;
        dict["HEAD"] = TokenType.HEAD;
        dict["BODY"] = TokenType.BODY;
        dict["THEME"] = TokenType.THEME;
        dict["NAVIGATION"] = TokenType.NAVIGATION;
        dict["RUN_SCRIPT"] = TokenType.RUN_SCRIPT;
        dict["SET_UI_STATE"] = TokenType.SET_UI_STATE;
        dict["APPLY_PARAMETERS"] = TokenType.APPLY_PARAMETERS;
        dict["NAVIGATE_PAGE"] = TokenType.NAVIGATE_PAGE;
        dict["REFRESH_VISUALS"] = TokenType.REFRESH_VISUALS;
        dict["APPLY_BOOKMARK"] = TokenType.APPLY_BOOKMARK;
        dict["RESET_PARAMETERS"] = TokenType.RESET_PARAMETERS;
        dict["OPEN_URL"] = TokenType.OPEN_URL;
        dict["SHOW_MODAL"] = TokenType.SHOW_MODAL;
        dict["HIDE_MODAL"] = TokenType.HIDE_MODAL;
        dict["COLLAPSIBLE"] = TokenType.COLLAPSIBLE;
        dict["BADGE"] = TokenType.BADGE;
        dict["BOOKMARK"] = TokenType.BOOKMARK;

        // ── Portal admin command keywords ──────────────────────
        dict["USER"] = TokenType.USER;
        dict["FOLDER"] = TokenType.FOLDER;
        dict["GRANT"] = TokenType.GRANT;
        dict["REVOKE"] = TokenType.REVOKE;
        dict["BINDING"] = TokenType.BINDING;
        dict["DIRECT"] = TokenType.DIRECT;
        dict["GATEWAY"] = TokenType.GATEWAY;
        dict["PUBLISH"] = TokenType.PUBLISH;
        dict["SUBSCRIPTION"] = TokenType.SUBSCRIPTION;
        dict["DISCONNECT"] = TokenType.DISCONNECT;
        dict["TOKENS"] = TokenType.TOKENS;
        dict["RESTART"] = TokenType.RESTART;
        dict["SHUTDOWN"] = TokenType.SHUTDOWN;
        dict["REBUILD"] = TokenType.REBUILD;
        dict["PORTAL"] = TokenType.PORTAL;
        dict["FAVORITE"] = TokenType.FAVORITE;
        dict["UNFAVORITE"] = TokenType.UNFAVORITE;
        dict["CATALOG"] = TokenType.CATALOG;
        dict["PERMISSIONS"] = TokenType.PERMISSIONS;
        dict["EFFECTIVE"] = TokenType.EFFECTIVE;
        dict["USAGE"] = TokenType.USAGE;
        dict["METRICS"] = TokenType.METRICS;
        dict["VALIDATE"] = TokenType.VALIDATE;
        dict["SHARE"] = TokenType.SHARE;
        dict["LINK"] = TokenType.LINK;
        dict["EXPIRES"] = TokenType.EXPIRES;
        dict["EMBED"] = TokenType.EMBED;
        dict["TOKEN"] = TokenType.TOKEN;
        dict["SAVED"] = TokenType.SAVED;
        dict["VIEW"] = TokenType.VIEW;
        dict["ALERT"] = TokenType.ALERT;


        return dict;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Lexer"/> class with the specified source code.
    /// </summary>
    /// <param name="source">The source code to tokenize.</param>
    public Lexer(string source)
    {
        _source = source;
        _position = 0;
        _line = 1;
        _column = 1;
    }

    private char CurrentChar => _position < _source.Length ? _source[_position] : '\0';

    private void Advance()
    {
        if (CurrentChar == '\n')
        {
            _line++;
            _column = 1;
        }
        else
        {
            _column++;
        }
        _position++;
    }

    private char Peek() => _position + 1 < _source.Length ? _source[_position + 1] : '\0';

    private void SkipWhitespace()
    {
        while (char.IsWhiteSpace(CurrentChar))
        {
            Advance();
        }
    }

    private Token? ReadCommentOrTag(int line, int column, int startOffset)
    {
        if (CurrentChar == '-' && Peek() == '-')
        {
            Advance(); // first -
            Advance(); // second -
            var sb = new StringBuilder();
            while (CurrentChar != '\0' && CurrentChar != '\n')
            {
                sb.Append(CurrentChar);
                Advance();
            }
            string lineContent = sb.ToString().Trim();
            if (lineContent.StartsWith("@"))
                return new Token(TokenType.COLUMN_TAG, lineContent, line, column, _line, _column, startOffset, _position);
            return null;
        }
        else if (CurrentChar == '/' && Peek() == '*')
        {
            Advance(); // /
            Advance(); // *

            var sb = new StringBuilder();
            while (CurrentChar != '\0' && !(CurrentChar == '*' && Peek() == '/'))
            {
                sb.Append(CurrentChar);
                Advance();
            }

            if (CurrentChar == '*')
            {
                Advance(); // *
                Advance(); // /
            }

            string content = sb.ToString().Trim();
            if (content.StartsWith("@"))
            {
                return new Token(TokenType.COLUMN_TAG, content, line, column, _line, _column, startOffset, _position);
            }
        }
        return null;
    }

    /// <summary>
    /// Tokenizes the source code and returns a list of <see cref="Token"/> objects.
    /// </summary>
    /// <returns>A list of tokens extracted from the source.</returns>
    public List<Token> Tokenize()
    {
        var tokens = new List<Token>(Math.Min((_source.Length / 4) + 8, 65_536));

        while (_position < _source.Length)
        {
            if (char.IsWhiteSpace(CurrentChar))
            {
                SkipWhitespace();
                continue;
            }

            var startLine = _line;
            var startColumn = _column;
            var startOffset = _position;

            if ((CurrentChar == '-' && Peek() == '-') || (CurrentChar == '/' && Peek() == '*'))
            {
                var token = ReadCommentOrTag(startLine, startColumn, startOffset);
                if (token != null) tokens.Add(token);
                continue;
            }

            if ((CurrentChar == 'x' || CurrentChar == 'X') && Peek() == '\'')
            {
                tokens.Add(ReadHexLiteral(startLine, startColumn, startOffset));
                continue;
            }

            if (char.IsLetter(CurrentChar) || CurrentChar == '_' || CurrentChar == '#' || CurrentChar == '@'
                || (CurrentChar == '&' && (char.IsLetter(Peek()) || Peek() is '_' or '@'))
                // `$action` (MERGE OUTPUT) is one identifier. The default branch below skips an
                // unknown character, which used to turn it into `action`, an unknown name.
                || (CurrentChar == '$' && (char.IsLetter(Peek()) || Peek() == '_')))
            {
                var word = ReadIdentifierOrKeyword(startLine, startColumn, startOffset);
                tokens.Add(word);
                if (word.Type == TokenType.BEGIN && IsNativeBlockHeader(tokens))
                    ReadNativeBodyIfNeeded(tokens);
                continue;
            }

            if (char.IsDigit(CurrentChar))
            {
                tokens.Add(ReadNumber(startLine, startColumn, startOffset));
                continue;
            }

            if (CurrentChar == '\'')
            {
                tokens.Add(ReadString(startLine, startColumn, startOffset));
                continue;
            }

            if (CurrentChar == '"')
            {
                tokens.Add(ReadQuotedIdentifier(startLine, startColumn, '"', '"', startOffset));
                continue;
            }

            // Operators and punctuations
            switch (CurrentChar)
            {
                case '*':
                    tokens.Add(new Token(TokenType.STAR, "*", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case '+':
                    tokens.Add(new Token(TokenType.PLUS, "+", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case '-':
                    // '--' comments are consumed before this switch, so a '-' here is never a comment.
                    if (Peek() == '>')
                    {
                        // -> / ->> — JSON field/element access (PostgreSQL/MySQL/SQLite style).
                        // Unambiguous: '-' followed by '>' was never valid ('>' is not a prefix operator).
                        Advance();
                        Advance();
                        if (CurrentChar == '>')
                        {
                            Advance();
                            tokens.Add(new Token(TokenType.JSON_ARROW_TEXT, "->>", startLine, startColumn, _line, _column, startOffset, _position));
                        }
                        else
                        {
                            tokens.Add(new Token(TokenType.JSON_ARROW, "->", startLine, startColumn, _line, _column, startOffset, _position));
                        }
                    }
                    else
                    {
                        tokens.Add(new Token(TokenType.MINUS, "-", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                        Advance();
                    }
                    break;
                case '/':
                    tokens.Add(new Token(TokenType.SLASH, "/", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case ',':
                    tokens.Add(new Token(TokenType.COMMA, ",", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case ';':
                    tokens.Add(new Token(TokenType.SEMICOLON, ";", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case '.':
                    tokens.Add(new Token(TokenType.DOT, ".", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case '(':
                    tokens.Add(new Token(TokenType.LPAREN, "(", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case ')':
                    tokens.Add(new Token(TokenType.RPAREN, ")", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case '[':
                    bool isListLiteral = false;
                    int lookAhead = _position + 1;
                    while (lookAhead < _source.Length && _source[lookAhead] != ']' && _source[lookAhead] != '\n')
                    {
                        char c = _source[lookAhead];
                        if (c == ',' || c == '\'' || c == '"')
                        {
                            isListLiteral = true;
                            break;
                        }
                        lookAhead++;
                    }

                    // [] is an empty list. A name can't be empty.
                    if (lookAhead < _source.Length && _source[lookAhead] == ']' && string.IsNullOrWhiteSpace(_source[(_position + 1)..lookAhead]))
                        isListLiteral = true;

                    if (isListLiteral)
                    {
                        tokens.Add(new Token(TokenType.LBRACKET, "[", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                        Advance();
                    }
                    else
                    {
                        tokens.Add(ReadQuotedIdentifier(startLine, startColumn, '[', ']', startOffset));
                    }
                    break;
                case ']':
                    tokens.Add(new Token(TokenType.RBRACKET, "]", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case '=':
                    if (Peek() == '>')
                    {
                        // => — arrow conditional (cond => a : b). Unambiguous: '=' followed by '>'
                        // was never valid ('>' is not a prefix operator).
                        Advance();
                        Advance();
                        tokens.Add(new Token(TokenType.ARROW, "=>", startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else
                    {
                        tokens.Add(new Token(TokenType.EQUALS, "=", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                        Advance();
                    }
                    break;
                case '<':
                    if (Peek() == '<')
                    {
                        Advance();
                        tokens.Add(new Token(TokenType.LSHIFT, "<<", startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else if (Peek() == '=')
                    {
                        Advance();
                        tokens.Add(new Token(TokenType.LESS_EQUALS, "<=", startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else if (Peek() == '>')
                    {
                        Advance();
                        tokens.Add(new Token(TokenType.NOT_EQUALS, "<>", startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else
                    {
                        tokens.Add(new Token(TokenType.LESS_THAN, "<", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    }
                    Advance();
                    break;
                case '>':
                    if (Peek() == '>')
                    {
                        Advance();
                        tokens.Add(new Token(TokenType.RSHIFT, ">>", startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else if (Peek() == '=')
                    {
                        Advance();
                        tokens.Add(new Token(TokenType.GREATER_EQUALS, ">=", startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else
                    {
                        tokens.Add(new Token(TokenType.GREATER_THAN, ">", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    }
                    Advance();
                    break;
                case '~':
                    if (Peek() == '*')
                    {
                        Advance();
                        tokens.Add(new Token(TokenType.REGEX_IMATCH, "~*", startLine, startColumn, _line, _column, startOffset, _position + 1));
                        Advance();
                    }
                    else
                    {
                        tokens.Add(new Token(TokenType.REGEX_MATCH, "~", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                        Advance();
                    }
                    break;
                case '!':
                    if (Peek() == '=')
                    {
                        Advance();
                        tokens.Add(new Token(TokenType.NOT_EQUALS, "!=", startLine, startColumn, _line, _column, startOffset, _position + 1));
                        Advance();
                    }
                    else
                    {
                        tokens.Add(new Token(TokenType.BANG, "!", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                        Advance();
                    }
                    break;
                case '%':
                    tokens.Add(new Token(TokenType.MODULO, "%", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                case '|':
                    if (Peek() == '|')
                    {
                        Advance();
                        Advance();
                        tokens.Add(new Token(TokenType.CONCAT, "||", startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else
                    {
                        tokens.Add(ReadUnknownCharacter(startLine, startColumn, startOffset));
                    }
                    break;
                case '?':
                    Advance();
                    if (CurrentChar == '?')
                    {
                        // ?? — null-coalescing shorthand (a ?? b → COALESCE(a, b)). Unambiguous:
                        // two adjacent positional parameters is never valid syntax.
                        Advance();
                        tokens.Add(new Token(TokenType.DOUBLE_QUESTION, "??", startLine, startColumn, startLine, startColumn + 2, startOffset, startOffset + 2));
                    }
                    else if (char.IsDigit(CurrentChar))
                    {
                        while (char.IsDigit(CurrentChar))
                        {
                            Advance();
                        }
                        tokens.Add(new Token(TokenType.PARAMETER, _source.Substring(startOffset, _position - startOffset), startLine, startColumn, _line, _column, startOffset, _position));
                    }
                    else
                    {
                        tokens.Add(new Token(TokenType.PARAMETER, "?", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    }
                    break;
                case ':':
                    tokens.Add(new Token(TokenType.COLON, ":", startLine, startColumn, startLine, startColumn + 1, startOffset, startOffset + 1));
                    Advance();
                    break;
                default:
                    // The lexer does not throw, so that the editor can still read the rest. COMPAT_BREAK: 0.24 — it used to
                    // remove the character, so SELECT x | y was x with the name y (#416).
                    if (CharUnicodeInfo.GetUnicodeCategory(CurrentChar) is UnicodeCategory.Control or UnicodeCategory.Format) Advance();
                    else tokens.Add(ReadUnknownCharacter(startLine, startColumn, startOffset));
                    break;
            }
        }
        tokens.Add(new Token(TokenType.EOF, "", _line, _column, _line, _column, _position, _position));
        return tokens;
    }

    /// <summary>
    /// True when the BEGIN just added opens a native block: <c>EXEC|EXECUTE conn [INTO t]
    /// [WITH (...)] BEGIN</c>. Not a procedure call, a tool, or a dynamic <c>EXEC (...)</c>.
    /// </summary>
    private static bool IsNativeBlockHeader(List<Token> tokens)
    {
        int parens = 0;
        for (int i = tokens.Count - 2, seen = 0; i >= 0 && seen < 256; i--, seen++)
        {
            var type = tokens[i].Type;
            if (type == TokenType.COLUMN_TAG) continue;
            if (type == TokenType.RPAREN) { parens++; continue; }
            if (type == TokenType.LPAREN) { if (--parens < 0) return false; continue; }
            if (parens > 0) continue;
            if (type is TokenType.SEMICOLON or TokenType.BEGIN or TokenType.END) return false;
            if (type is not (TokenType.EXEC or TokenType.EXECUTE)) continue;

            int name = i + 1, after = i + 2;
            if (after > tokens.Count - 1) return false;
            if (tokens[name].Type is TokenType.LPAREN or TokenType.TOOL) return false;
            return after == tokens.Count - 1 || tokens[after].Type is TokenType.INTO or TokenType.WITH;
        }
        return false;
    }

    /// <summary>
    /// A native block's body is the database's SQL, which may quote text in ways this lexer does
    /// not know (E'it's', q'[it's]', MySQL 'it's', $tag$ ... $tag$). When lexing the body as
    /// ETL-SQL fails, or would end the block at a different END than the database's quoting
    /// does, the body becomes one NATIVE_TEXT token and the parser takes it as written.
    /// Otherwise lexing goes on as before.
    /// </summary>
    private void ReadNativeBodyIfNeeded(List<Token> tokens)
    {
        int bodyStart = _position;
        int end = NativeBlockScanner.FindClosingEnd(_source, bodyStart, backslashEscapes: false, out bool looksBackslashEscaped);
        if (end < 0 || looksBackslashEscaped)
        {
            int escaped = NativeBlockScanner.FindClosingEnd(_source, bodyStart, backslashEscapes: true);
            if (escaped >= 0) end = escaped;
        }
        if (end < 0 || LexesToTheSameEnd(bodyStart, end)) return;

        SkipWhitespace();
        int textStart = _position;
        int textEnd = end;
        while (textEnd > textStart && char.IsWhiteSpace(_source[textEnd - 1])) textEnd--;
        int line = _line, column = _column;
        while (_position < textEnd) Advance();
        if (textEnd > textStart)
            tokens.Add(new Token(TokenType.NATIVE_TEXT, _source.Substring(textStart, textEnd - textStart),
                line, column, _line, _column, textStart, textEnd));
    }

    private bool LexesToTheSameEnd(int bodyStart, int end)
    {
        List<Token> inner;
        try
        {
            inner = new Lexer(_source.Substring(bodyStart, end - bodyStart)).Tokenize();
        }
        catch (SyntaxException)
        {
            return false;
        }

        int depth = 1;
        var previous = TokenType.BEGIN;
        for (int i = 0; i < inner.Count && inner[i].Type != TokenType.EOF; i++)
        {
            depth += Parser.RawBlockDepthDelta(previous, inner[i], inner[Math.Min(i + 1, inner.Count - 1)]);
            if (depth <= 0) return false;
            previous = inner[i].Type;
        }
        return depth == 1;
    }

    private Token ReadUnknownCharacter(int line, int column, int startOffset)
    {
        var isPair = char.IsHighSurrogate(CurrentChar) && char.IsLowSurrogate(Peek());
        Advance();
        if (isPair) Advance();
        return new Token(TokenType.UNKNOWN, _source.Substring(startOffset, _position - startOffset), line, column, _line, _column, startOffset, _position);
    }

    private Token ReadIdentifierOrKeyword(int line, int column, int startOffset)
    {
        // Temporary table prefix support, variables, and Report-SQL datasets
        if (CurrentChar == '#' || CurrentChar == '@' || CurrentChar == '&' || CurrentChar == '$')
        {
            Advance();
            if (CurrentChar == '@')
            {
                Advance();
            }
        }

        while (char.IsLetterOrDigit(CurrentChar) || CurrentChar == '_')
        {
            Advance();
        }

        var text = _source.Substring(startOffset, _position - startOffset);

        // Optimization: Categorized lookup
        if (text.Length > 0)
        {
            char first = text[0];
            if (first == '@') return new Token(TokenType.VARIABLE, text, line, column, _line, _column, startOffset, _position);

            // Keywords never start with #
            if (first != '#' && Keywords.TryGetValue(text, out var type))
                return new Token(type, text, line, column, _line, _column, startOffset, _position);
        }

        return new Token(TokenType.IDENTIFIER, text, line, column, _line, _column, startOffset, _position);
    }

    private Token ReadNumber(int line, int column, int startOffset)
    {
        // Hex literal: 0x... or 0X...
        if (CurrentChar == '0' && (Peek() == 'x' || Peek() == 'X'))
        {
            Advance(); Advance(); // skip "0x"
            var hexStart = _position;
            while (IsHexDigit(CurrentChar)) Advance();
            // A bare "0x" is not a number; lexing it as 0 followed by "x" would silently read as an alias.
            if (_position == hexStart)
                throw new SyntaxException("Hex literal '0x' has no hex digits", line, column);
            // Convert the hex digits (unsigned) to a decimal so the rest of the engine sees a plain number.
            var hexValue = System.Numerics.BigInteger.Parse(
                "0" + _source.Substring(hexStart, _position - hexStart),
                System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture);
            if (hexValue > new System.Numerics.BigInteger(decimal.MaxValue))
                throw new SyntaxException("Hex literal is too large for a number", line, column);
            return new Token(TokenType.NUMBER, hexValue.ToString(System.Globalization.CultureInfo.InvariantCulture), line, column, _line, _column, startOffset, _position);
        }

        bool hasDecimal = false;
        // Allow underscores as digit separators between digits (e.g. 1_000_000); they are stripped below.
        while (char.IsDigit(CurrentChar) || (CurrentChar == '.' && !hasDecimal)
               || (CurrentChar == '_' && _position > startOffset && char.IsDigit(Peek())))
        {
            if (CurrentChar == '.') hasDecimal = true;
            Advance();
        }

        // COMPAT_BREAK: 0.24 — 1e3 was the number 1 with the column name e3 (#453).
        var hasExponent = SkipExponent();
        var raw = _source.Substring(startOffset, _position - startOffset);
        var value = raw.IndexOf('_') >= 0 ? raw.Replace("_", "") : raw;
        return new Token(hasExponent ? TokenType.FLOAT_NUMBER : TokenType.NUMBER, value, line, column, _line, _column, startOffset, _position);
    }

    private bool SkipExponent()
    {
        if (CurrentChar is not ('e' or 'E')) return false;
        var end = _position + 1;
        if (At(end) is '+' or '-') end++;
        var digits = end;
        while (char.IsDigit(At(end))) end++;
        // 1e3x is still the number 1 with the name e3x.
        if (end == digits || char.IsLetter(At(end)) || At(end) == '_') return false;
        while (_position < end) Advance();
        return true;

        char At(int position) => position < _source.Length ? _source[position] : '\0';
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private Token ReadString(int line, int column, int startOffset)
    {
        char quoteChar = CurrentChar;
        Advance(); // skip opening quote

        var sb = new StringBuilder();
        while (CurrentChar != '\0')
        {
            if (CurrentChar == quoteChar)
            {
                if (Peek() == quoteChar)
                {
                    // Escaped quote
                    sb.Append(quoteChar);
                    Advance();
                    Advance();
                }
                else
                {
                    // Closing quote
                    Advance();
                    return new Token(TokenType.STRING_LITERAL, sb.ToString(), line, column, _line, _column, startOffset, _position);
                }
            }
            else
            {
                sb.Append(CurrentChar);
                Advance();
            }
        }

        throw new SyntaxException($"Unterminated string", line, column);
    }
    private Token ReadHexLiteral(int line, int column, int startOffset)
    {
        Advance(); // skip 'x' or 'X'
        Advance(); // skip opening '\''
        var sb = new StringBuilder();
        sb.Append("__HEX_BLOB__");
        while (CurrentChar != '\0' && CurrentChar != '\'')
        {
            sb.Append(CurrentChar);
            Advance();
        }
        if (CurrentChar == '\'')
        {
            Advance(); // skip closing '\''
            return new Token(TokenType.STRING_LITERAL, sb.ToString(), line, column, _line, _column, startOffset, _position);
        }
        throw new SyntaxException("Unterminated hex literal", line, column);
    }
    private Token ReadQuotedIdentifier(int line, int column, char open, char close, int startOffset)
    {
        Advance(); // skip opening
        var sb = new StringBuilder();
        while (CurrentChar != '\0' && CurrentChar != close)
        {
            sb.Append(CurrentChar);
            Advance();
        }

        if (CurrentChar == close)
        {
            Advance(); // skip closing
            return new Token(TokenType.IDENTIFIER, sb.ToString(), line, column, _line, _column, startOffset, _position);
        }
        else
        {
            string name = open == '[' ? "bracketed" : "quoted";
            throw new SyntaxException($"Unterminated {name} identifier", line, column);
        }
    }
}
