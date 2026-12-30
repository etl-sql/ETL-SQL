using System;
using System.Collections.Generic;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Parser.Components;

public class ExtensionParser : ParserComponent
{
    public ExtensionParser(IParser parser, StatementParser parent) : base(parser, parent) { }

    public Statement ParseSendEmail(bool isSqlStyle)
    {
        var startToken = _parser.Previous;
        Expression? to = null, from = null, subject = null, body = null, connectionName = null;
        var attachments = new List<Expression>();
        var cc = new List<Expression>();
        var bcc = new List<Expression>();

        if (!isSqlStyle && _parser.Current.Type != TokenType.LPAREN) isSqlStyle = true;

        if (isSqlStyle)
        {
            if (_parser.Current.Type == TokenType.LPAREN)
                throw new SyntaxException("Function-style SEND EMAIL has been retired. Use SEND EMAIL TO ... FROM ... SUBJECT ... BODY ... AT <connection>.", startToken.Line, startToken.Column);

            while (true)
            {
                if (Match(TokenType.TO)) { to = ParseExpression(); }
                else if (Match(TokenType.FROM)) { from = ParseExpression(); }
                else if (Match(TokenType.SUBJECT)) { subject = ParseExpression(); }
                else if (Match(TokenType.BODY)) { body = ParseExpression(); }
                else if (Match(TokenType.CC))
                {
                    if (Match(TokenType.LBRACKET))
                    {
                        if (_parser.Current.Type != TokenType.RBRACKET) { cc.Add(ParseExpression()); while (Match(TokenType.COMMA)) cc.Add(ParseExpression()); }
                        Consume(TokenType.RBRACKET, "Expected ']'");
                    }
                    else { cc.Add(ParseExpression()); while (Match(TokenType.COMMA)) cc.Add(ParseExpression()); }
                }
                else if (Match(TokenType.BCC))
                {
                    if (Match(TokenType.LBRACKET))
                    {
                        if (_parser.Current.Type != TokenType.RBRACKET) { bcc.Add(ParseExpression()); while (Match(TokenType.COMMA)) bcc.Add(ParseExpression()); }
                        Consume(TokenType.RBRACKET, "Expected ']'");
                    }
                    else { bcc.Add(ParseExpression()); while (Match(TokenType.COMMA)) bcc.Add(ParseExpression()); }
                }
                else if (Match(TokenType.ATTACH))
                {
                    if (Match(TokenType.LBRACKET))
                    {
                        if (_parser.Current.Type != TokenType.RBRACKET) { attachments.Add(ParseExpression()); while (Match(TokenType.COMMA)) attachments.Add(ParseExpression()); }
                        Consume(TokenType.RBRACKET, "Expected ']'");
                    }
                    else { attachments.Add(ParseExpression()); while (Match(TokenType.COMMA)) attachments.Add(ParseExpression()); }
                }
                else if (Match(TokenType.AT)) { connectionName = ParseExpression(); }
                else if (Match(TokenType.LF) || Match(TokenType.CR) || Match(TokenType.CRLF)) { continue; }
                else break;
            }

            if (to == null) throw new SyntaxException("SEND EMAIL requires a TO clause", _parser.Current.Line, _parser.Current.Column);
            if (from == null) throw new SyntaxException("SEND EMAIL requires a FROM clause", _parser.Current.Line, _parser.Current.Column);
            if (subject == null) throw new SyntaxException("SEND EMAIL requires a SUBJECT clause", _parser.Current.Line, _parser.Current.Column);
            if (body == null) throw new SyntaxException("SEND EMAIL requires a BODY clause", _parser.Current.Line, _parser.Current.Column);
            if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        }
        else
        {
            Consume(TokenType.LPAREN, "Expected '('");
            connectionName = ParseExpression(); Consume(TokenType.COMMA, "Expected ','");
            to = ParseExpression(); Consume(TokenType.COMMA, "Expected ','");
            from = ParseExpression(); Consume(TokenType.COMMA, "Expected ','");
            subject = ParseExpression(); Consume(TokenType.COMMA, "Expected ','");
            body = ParseExpression();

            if (Match(TokenType.COMMA))
            {
                if (Match(TokenType.LBRACKET))
                {
                    if (_parser.Current.Type != TokenType.RBRACKET) { cc.Add(ParseExpression()); while (Match(TokenType.COMMA)) cc.Add(ParseExpression()); }
                    Consume(TokenType.RBRACKET, "Expected ']'");
                }
                else if (_parser.Current.Type != TokenType.COMMA && _parser.Current.Type != TokenType.RPAREN)
                    cc.Add(ParseExpression());
            }
            if (Match(TokenType.COMMA))
            {
                if (Match(TokenType.LBRACKET))
                {
                    if (_parser.Current.Type != TokenType.RBRACKET) { bcc.Add(ParseExpression()); while (Match(TokenType.COMMA)) bcc.Add(ParseExpression()); }
                    Consume(TokenType.RBRACKET, "Expected ']'");
                }
                else if (_parser.Current.Type != TokenType.COMMA && _parser.Current.Type != TokenType.RPAREN)
                    bcc.Add(ParseExpression());
            }
            if (Match(TokenType.COMMA))
            {
                if (Match(TokenType.LBRACKET))
                {
                    if (_parser.Current.Type != TokenType.RBRACKET) { attachments.Add(ParseExpression()); while (Match(TokenType.COMMA)) attachments.Add(ParseExpression()); }
                    Consume(TokenType.RBRACKET, "Expected ']'");
                }
                else if (_parser.Current.Type != TokenType.COMMA && _parser.Current.Type != TokenType.RPAREN)
                    attachments.Add(ParseExpression());
            }
            Consume(TokenType.RPAREN, "Expected ')'");
        }

        var stmt = new EmailStatement(to, from, subject, body, connectionName)
        {
            IsSqlStyle = isSqlStyle,
            Cc = cc,
            Bcc = bcc,
            Attachments = attachments,
            Line = startToken.Line,
            Column = startToken.Column
        };
        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return stmt;
    }

    public Statement ParseFileTransfer(FileTransferType type, bool isSqlStyle)
    {
        var startToken = _parser.Previous;
        Expression? localPath = null;
        string? connectionName = null;
        Expression? remotePath = null;
        Expression? overwrite = null;
        Expression? recursive = null;
        Expression? verify = null;

        if (!isSqlStyle && _parser.Current.Type != TokenType.LPAREN) isSqlStyle = true;

        if (isSqlStyle)
        {
            if (_parser.Current.Type == TokenType.LPAREN)
            {
                var replacement = type == FileTransferType.Send
                    ? "SEND FILE <local> TO <remote> AT <connection>"
                    : "RECEIVE FILE FROM <remote> TO <local> AT <connection>";
                throw new SyntaxException($"Function-style {(type == FileTransferType.Send ? "SEND FILE" : "RECEIVE FILE")} has been retired. Use {replacement}.", startToken.Line, startToken.Column);
            }

            while (true)
            {
                if (Match(TokenType.FROM))
                {
                    if (type == FileTransferType.Send) throw new SyntaxException("FROM is not valid for SEND FILE.", _parser.Current.Line, _parser.Current.Column);
                    remotePath = ParseExpression();
                }
                else if (Match(TokenType.TO))
                {
                    if (type == FileTransferType.Send) remotePath = ParseExpression();
                    else localPath = ParseExpression();
                }
                else if (Match(TokenType.AT)) { connectionName = ConsumeIdentifier("Expected connection name after AT").Value; }
                else if (Match(TokenType.WITH))
                {
                    var opts = type == FileTransferType.Send
                        ? ParseWithOptions("SEND FILE", "OVERWRITE", "VERIFY")
                        : ParseWithOptions("RECEIVE FILE", "OVERWRITE", "RECURSIVE", "VERIFY");
                    overwrite = opts.GetValueOrDefault("OVERWRITE") ?? overwrite;
                    recursive = opts.GetValueOrDefault("RECURSIVE") ?? recursive;
                    verify = opts.GetValueOrDefault("VERIFY") ?? verify;
                }
                else if (Match(TokenType.COMMA)) { continue; }
                else if (localPath == null && type == FileTransferType.Send && (!LanguageMetadata.IsKeyword(_parser.Current.Value) || _parser.Current.Type == TokenType.STRING_LITERAL))
                    localPath = ParseExpression();
                else if (connectionName == null && _parser.Current.Type == TokenType.IDENTIFIER && !LanguageMetadata.IsKeyword(_parser.Current.Value))
                    connectionName = Advance().Value;
                else if (remotePath == null && (!LanguageMetadata.IsKeyword(_parser.Current.Value) || _parser.Current.Type == TokenType.STRING_LITERAL))
                    remotePath = ParseExpression();
                else if (localPath == null && type == FileTransferType.Receive && (!LanguageMetadata.IsKeyword(_parser.Current.Value) || _parser.Current.Type == TokenType.STRING_LITERAL))
                    localPath = ParseExpression();
                else if (Match(TokenType.LF) || Match(TokenType.CR) || Match(TokenType.CRLF)) { continue; }
                else break;
            }

            if (localPath == null && type == FileTransferType.Send) throw new SyntaxException("Local source path is mandatory for SEND FILE", _parser.Current.Line, _parser.Current.Column);
            if (remotePath == null && type == FileTransferType.Receive) throw new SyntaxException("Remote source path is mandatory for RECEIVE FILE", _parser.Current.Line, _parser.Current.Column);
            if (connectionName == null) throw new SyntaxException("Connection name (using AT) is mandatory", _parser.Current.Line, _parser.Current.Column);
            if (remotePath == null && type == FileTransferType.Send) throw new SyntaxException("Remote destination path (using TO) is mandatory for SEND FILE", _parser.Current.Line, _parser.Current.Column);
            if (localPath == null && type == FileTransferType.Receive) throw new SyntaxException("Local destination path is mandatory for RECEIVE FILE", _parser.Current.Line, _parser.Current.Column);
            if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        }
        else
        {
            Consume(TokenType.LPAREN, "Expected '('");
            if (type == FileTransferType.Send)
            {
                localPath = ParseExpression(); Consume(TokenType.COMMA, "Expected ',' after local path");
                connectionName = ConsumeIdentifier("Expected connection name").Value; Consume(TokenType.COMMA, "Expected ',' after connection name");
                remotePath = ParseExpression();
            }
            else
            {
                connectionName = ConsumeIdentifier("Expected connection name").Value; Consume(TokenType.COMMA, "Expected ',' after connection name");
                remotePath = ParseExpression(); Consume(TokenType.COMMA, "Expected ',' after remote path");
                localPath = ParseExpression();
            }
            if (Match(TokenType.COMMA)) overwrite = ParseExpression();
            Consume(TokenType.RPAREN, "Expected ')'");
        }

        var stmt = new FileTransferStatement
        {
            Type = type,
            LocalPath = localPath!,
            ConnectionName = connectionName!,
            RemotePath = remotePath!,
            Overwrite = overwrite,
            Recursive = recursive,
            Verify = verify,
            IsSqlStyle = isSqlStyle,
            Line = startToken.Line,
            Column = startToken.Column
        };
        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return stmt;
    }

    public Statement ParseFileOperation(Token startToken)
    {
        FileOpType type = startToken.Type switch
        {
            TokenType.COPY_FILE or TokenType.COPY => FileOpType.Copy,
            TokenType.MOVE_FILE or TokenType.MOVE => FileOpType.Move,
            TokenType.RENAME_FILE or TokenType.RENAME => FileOpType.Rename,
            TokenType.DELETE_FILE or TokenType.DELETE => FileOpType.Delete,
            TokenType.COMPRESS_FILE or TokenType.COMPRESS => FileOpType.Compress,
            TokenType.DECOMPRESS_FILE or TokenType.DECOMPRESS => FileOpType.Decompress,
            TokenType.ENCRYPT_FILE or TokenType.ENCRYPT => FileOpType.Encrypt,
            TokenType.DECRYPT_FILE or TokenType.DECRYPT => FileOpType.Decrypt,
            TokenType.SIGN => FileOpType.Sign,
            _ => throw new SyntaxException($"Unexpected file operation: {startToken.Type}", startToken.Line, startToken.Column)
        };

        Expression? source = null, dest = null, overwrite = null, password = null, keyFile = null, pgpKey = null;
        Expression? dateSuffix = null, suffixSeparator = null, signingKey = null, signingPassword = null, verifyKey = null, deleteSource = null;
        Expression? format = null, pattern = null;
        Dictionary<string, Expression>? pgpOptions = null;
        string? connectionName = null;
        bool isFunctionStyle = Match(TokenType.LPAREN);
        if (isFunctionStyle)
            throw new SyntaxException($"Function-style {startToken.Value} has been retired. Use {startToken.Value} FILE ...", startToken.Line, startToken.Column);
        bool destinationIsDirectory = false;

        bool ifExists = false;
        if (isFunctionStyle)
        {
            source = ParseExpression();
            if (Match(TokenType.COMMA)) dest = ParseExpression();
            if (Match(TokenType.COMMA))
            {
                if (type == FileOpType.Encrypt || type == FileOpType.Decrypt)
                {
                    password = ParseExpression();
                    if (Match(TokenType.COMMA)) overwrite = ParseExpression();
                    if (Match(TokenType.COMMA)) keyFile = ParseExpression();
                    if (Match(TokenType.COMMA)) pgpKey = ParseExpression();
                }
                else
                {
                    overwrite = ParseExpression();
                    if (Match(TokenType.COMMA)) password = ParseExpression();
                    if (Match(TokenType.COMMA)) keyFile = ParseExpression();
                    if (Match(TokenType.COMMA)) pgpKey = ParseExpression();
                }
            }
            if (Match(TokenType.COMMA))
            {
                var ifExistsExpr = ParseExpression();
                if (ifExistsExpr is LiteralExpression lit && lit.Value is bool b) ifExists = b;
            }
            Consume(TokenType.RPAREN, "Expected ')' after arguments");
        }
        else
        {
            while (true)
            {
                if (Match(TokenType.TO))
                {
                    destinationIsDirectory = Match(TokenType.DIRECTORY);
                    dest = ParseExpression();
                }
                else if (Match(TokenType.PASSWORD))
                {
                    if (_parser.Current.Type == TokenType.LPAREN) { Advance(); password = ParseExpression(); Consume(TokenType.RPAREN, "Expected ')' after PASSWORD value"); }
                    else password = ParseExpression();
                }
                else if (Match(TokenType.KEYFILE)) { keyFile = ParseExpression(); }
                else if (Match(TokenType.PGP_KEY)) { pgpKey = ParseExpression(); }
                else if (MatchIdentifier("SIGNING_KEY")) { signingKey = ParseExpression(); }
                else if (MatchIdentifier("SIGNING_PASSWORD")) { signingPassword = ParseExpression(); }
                else if (MatchIdentifier("VERIFY_KEY")) { verifyKey = ParseExpression(); }
                else if (Match(TokenType.WITH))
                {
                    // The handler applies DATE_SUFFIX only to COPY, MOVE and RENAME (ROADMAP FO08).
                    var name = $"{type.ToString().ToUpperInvariant()} FILE";
                    // DELETE_SOURCE only where the statement writes a new file from the source (ROADMAP FO03).
                    var options = type switch
                    {
                        FileOpType.Copy or FileOpType.Move or FileOpType.Rename => ParseWithOptions(name, "OVERWRITE", "DATE_SUFFIX", "SUFFIX_SEPARATOR"),
                        FileOpType.Encrypt => ParseWithOptions(name, ["OVERWRITE", "DELETE_SOURCE", .. PgpEncryptOptions]),
                        FileOpType.Decrypt => ParseWithOptions(name, ["OVERWRITE", "DELETE_SOURCE", .. PgpDecryptOptions]),
                        FileOpType.Sign => ParseWithOptions(name, ["OVERWRITE", .. PgpSignOptions]),
                        FileOpType.Compress => ParseWithOptions(name, "OVERWRITE", "DELETE_SOURCE", "FORMAT"),
                        FileOpType.Decompress => ParseWithOptions(name, "OVERWRITE", "DELETE_SOURCE", "FORMAT", "PATTERN"),
                        _ => ParseWithOptions(name, "OVERWRITE"),
                    };
                    overwrite = options.GetValueOrDefault("OVERWRITE") ?? overwrite;
                    deleteSource = options.GetValueOrDefault("DELETE_SOURCE") ?? deleteSource;
                    format = options.GetValueOrDefault("FORMAT") ?? format;
                    pattern = options.GetValueOrDefault("PATTERN") ?? pattern;
                    dateSuffix = options.GetValueOrDefault("DATE_SUFFIX") ?? dateSuffix;
                    suffixSeparator = options.GetValueOrDefault("SUFFIX_SEPARATOR") ?? suffixSeparator;
                    foreach (var (key, value) in options)
                        if (key.StartsWith("PGP_", StringComparison.OrdinalIgnoreCase))
                            (pgpOptions ??= new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase))[key.ToUpperInvariant()] = value;
                }
                else if (Match(TokenType.AT)) { connectionName = ConsumeIdentifier("Expected connection name after AT").Value; }
                else if (source == null && (!LanguageMetadata.IsKeyword(_parser.Current.Value) || _parser.Current.Type == TokenType.STRING_LITERAL))
                    source = ParseExpression();
                else if (Match(TokenType.IF)) { Consume(TokenType.EXISTS, "Expected EXISTS after IF"); ifExists = true; }
                else if (Match(TokenType.LF) || Match(TokenType.CR) || Match(TokenType.CRLF)) { continue; }
                else break;
            }
            if (source == null) throw new SyntaxException($"Source path is mandatory for {startToken.Value}", _parser.Current.Line, _parser.Current.Column);
            if (type == FileOpType.Sign)
            {
                if (keyFile != null)
                    throw new SyntaxException("SIGN FILE supports OpenPGP keys only (PGP_KEY); KEYFILE is not supported.", startToken.Line, startToken.Column);
                if (signingKey != null || signingPassword != null || verifyKey != null)
                    throw new SyntaxException("SIGN FILE uses PGP_KEY and optional PASSWORD, not SIGNING_KEY, SIGNING_PASSWORD, or VERIFY_KEY.", startToken.Line, startToken.Column);
                if (pgpKey == null)
                    throw new SyntaxException("SIGN FILE requires a PGP_KEY clause pointing to your OpenPGP private key.", startToken.Line, startToken.Column);
            }
            else
            {
                RejectIgnoredKeyClauses($"{type.ToString().ToUpperInvariant()} FILE", type is FileOpType.Encrypt or FileOpType.Decrypt,
                    type == FileOpType.Encrypt, password, keyFile, pgpKey, startToken);
                RejectMisplacedSigningClauses(type, pgpKey, signingKey, signingPassword, verifyKey, startToken);
            }
            if (pgpOptions != null) ValidatePgpOptions(type, password, pgpKey, signingKey, pgpOptions, startToken);
        }

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new FileOperationStatement(type, source, dest, overwrite, password, keyFile, pgpKey, ifExists, connectionName, dateSuffix, suffixSeparator, destinationIsDirectory)
        {
            SigningKey = signingKey,
            SigningPassword = signingPassword,
            VerifyKey = verifyKey,
            DeleteSource = deleteSource,
            Format = format,
            Pattern = pattern,
            PgpOptions = pgpOptions,
            Line = startToken.Line,
            Column = startToken.Column,
        };
    }

    private static readonly string[] PgpEncryptOptions = ["PGP_CIPHER", "PGP_HASH", "PGP_COMPRESSION", "PGP_ARMOR", "PGP_ALLOW_LEGACY"];
    private static readonly string[] PgpDecryptOptions = ["PGP_REQUIRE_INTEGRITY"];
    private static readonly string[] PgpSignOptions = ["PGP_HASH", "PGP_ARMOR", "PGP_ALLOW_LEGACY"];

    /// <summary>
    /// PGP options apply to PASSWORD and PGP_KEY, not to KEYFILE, and PGP_HASH on ENCRYPT FILE only when it signs. A literal
    /// value is checked here so a typo fails before the run (TODO CR01).
    /// </summary>
    private static void ValidatePgpOptions(FileOpType type, Expression? password, Expression? pgpKey, Expression? signingKey,
        IReadOnlyDictionary<string, Expression> options, Token at)
    {
        var name = $"{type.ToString().ToUpperInvariant()} FILE";
        if (pgpKey == null && password == null)
            throw new SyntaxException($"{name} takes {string.Join(", ", options.Keys)} only with PASSWORD or PGP_KEY.", at.Line, at.Column);
        if (pgpKey == null && options.TryGetValue("PGP_CIPHER", out var choice) && choice is LiteralExpression { Value: string named }
            && named.Trim().Equals("RECIPIENT", StringComparison.OrdinalIgnoreCase))
            throw new SyntaxException("PGP_CIPHER = 'RECIPIENT' takes the cipher from the recipient's key, so it needs PGP_KEY.", at.Line, at.Column);
        if (type == FileOpType.Encrypt && options.ContainsKey("PGP_HASH") && signingKey == null)
            throw new SyntaxException("PGP_HASH sets the signature hash, so ENCRYPT FILE needs SIGNING_KEY to use it.", at.Line, at.Column);
        try
        {
            if (options.TryGetValue("PGP_CIPHER", out var cipher) && cipher is LiteralExpression { Value: string c }) ETL_SQL.Common.PgpProfile.ParseCipher(c);
            if (options.TryGetValue("PGP_HASH", out var hash) && hash is LiteralExpression { Value: string h }) ETL_SQL.Common.PgpProfile.ParseHash(h);
            if (options.TryGetValue("PGP_COMPRESSION", out var comp) && comp is LiteralExpression { Value: string z }) ETL_SQL.Common.PgpProfile.ParseCompression(z);
        }
        catch (ETL_SQL.Core.Common.Exceptions.ExecutionException ex)
        {
            throw new SyntaxException(ex.Message, at.Line, at.Column);
        }
    }

    /// <summary>
    /// The handler reads PASSWORD, KEYFILE and PGP_KEY only for ENCRYPT and DECRYPT, and ENCRYPT
    /// uses one method, preferring PGP_KEY, then KEYFILE, then PASSWORD. A clause the run would ignore
    /// is a syntax error rather than a silent fallback to another key or the session password.
    /// </summary>
    private static void RejectIgnoredKeyClauses(string name, bool isCrypto, bool isEncrypt,
        Expression? password, Expression? keyFile, Expression? pgpKey, Token at)
    {
        if (!isCrypto && (password != null || keyFile != null || pgpKey != null))
            throw new SyntaxException($"{name} does not take PASSWORD, KEYFILE or PGP_KEY; only ENCRYPT FILE and DECRYPT FILE do.", at.Line, at.Column);
        if (keyFile != null && pgpKey != null)
            throw new SyntaxException($"{name} takes KEYFILE (an SSH RSA key) or PGP_KEY, not both.", at.Line, at.Column);
        // COMPAT_BREAK: 0.24. KEYFILE wrote a format that only ETL-SQL reads (#539). DECRYPT FILE still takes it.
        if (isEncrypt && keyFile != null)
            throw new SyntaxException(ETL_SQL.Core.Common.EncryptionOptions.KeyFileRetired, at.Line, at.Column);
        if (isEncrypt && password != null && pgpKey != null)
            throw new SyntaxException($"{name} with PGP_KEY encrypts to a public key and takes no PASSWORD. PASSWORD is the private-key passphrase on DECRYPT FILE.", at.Line, at.Column);
    }

    /// <summary>
    /// SIGNING_KEY signs on ENCRYPT FILE and VERIFY_KEY checks on DECRYPT FILE, both with PGP_KEY only
    /// (ROADMAP FO11). A signing clause the run would ignore is a syntax error, so a script never
    /// believes it checked a signature that it did not.
    /// </summary>
    private static void RejectMisplacedSigningClauses(FileOpType type, Expression? pgpKey,
        Expression? signingKey, Expression? signingPassword, Expression? verifyKey, Token at)
    {
        if (signingKey == null && signingPassword == null && verifyKey == null) return;
        var name = $"{type.ToString().ToUpperInvariant()} FILE";
        if (type is not (FileOpType.Encrypt or FileOpType.Decrypt))
            throw new SyntaxException($"{name} does not take SIGNING_KEY, SIGNING_PASSWORD or VERIFY_KEY; only ENCRYPT FILE and DECRYPT FILE with PGP_KEY do.", at.Line, at.Column);
        if (type == FileOpType.Decrypt && (signingKey != null || signingPassword != null))
            throw new SyntaxException("DECRYPT FILE does not take SIGNING_KEY or SIGNING_PASSWORD. To check who signed the file, use VERIFY_KEY with the sender's public key.", at.Line, at.Column);
        if (type == FileOpType.Encrypt && verifyKey != null)
            throw new SyntaxException("ENCRYPT FILE does not take VERIFY_KEY. To sign the file, use SIGNING_KEY with your private key.", at.Line, at.Column);
        if (pgpKey == null)
            throw new SyntaxException(type == FileOpType.Encrypt
                ? "SIGNING_KEY works with PGP_KEY only. PASSWORD encryption cannot be signed."
                : "VERIFY_KEY works with PGP_KEY only. PASSWORD and KEYFILE files carry no signature.", at.Line, at.Column);
        if (signingPassword != null && signingKey == null)
            throw new SyntaxException("SIGNING_PASSWORD needs SIGNING_KEY: it is the passphrase of the private key that signs.", at.Line, at.Column);
    }

    private static string DirectoryStatementName(DirectoryOpType type) => type switch
    {
        DirectoryOpType.DeleteContents => "DELETE DIRECTORY_CONTENTS",
        _ => $"{type.ToString().ToUpperInvariant()} DIRECTORY",
    };

    public Statement ParseDirectoryOperation(Token startToken)
    {
        DirectoryOpType type = startToken.Type switch
        {
            TokenType.CREATE_DIRECTORY => DirectoryOpType.Create,
            TokenType.DELETE_DIRECTORY or TokenType.DELETE => DirectoryOpType.Delete,
            TokenType.RENAME_DIRECTORY or TokenType.RENAME => DirectoryOpType.Rename,
            TokenType.MOVE_DIRECTORY or TokenType.MOVE => DirectoryOpType.Move,
            TokenType.COPY_DIRECTORY or TokenType.COPY => DirectoryOpType.Copy,
            TokenType.DELETE_DIRECTORY_CONTENTS => DirectoryOpType.DeleteContents,
            TokenType.COMPRESS_DIRECTORY or TokenType.COMPRESS => DirectoryOpType.Compress,
            TokenType.DECOMPRESS_DIRECTORY or TokenType.DECOMPRESS => DirectoryOpType.Decompress,
            TokenType.ENCRYPT_DIRECTORY or TokenType.ENCRYPT => DirectoryOpType.Encrypt,
            TokenType.DECRYPT_DIRECTORY or TokenType.DECRYPT => DirectoryOpType.Decrypt,
            _ => throw new SyntaxException($"Unexpected directory operation: {startToken.Type}", startToken.Line, startToken.Column)
        };

        Expression? path = null, extra = null, overwrite = null, recursive = null, password = null, keyFile = null, pgpKey = null;
        Expression? format = null, pattern = null;
        string? connectionName = null;
        bool ifExists = false;
        bool isFunctionStyle = Match(TokenType.LPAREN);
        if (isFunctionStyle)
            throw new SyntaxException($"Function-style {startToken.Value} has been retired. Use {startToken.Value} DIRECTORY ...", startToken.Line, startToken.Column);

        if (isFunctionStyle)
        {
            path = ParseExpression();
            if (Match(TokenType.COMMA)) extra = ParseExpression();
            if (Match(TokenType.COMMA))
            {
                if (type == DirectoryOpType.Encrypt || type == DirectoryOpType.Decrypt)
                {
                    password = ParseExpression();
                    if (Match(TokenType.COMMA)) overwrite = ParseExpression();
                    if (Match(TokenType.COMMA)) recursive = ParseExpression();
                    if (Match(TokenType.COMMA)) keyFile = ParseExpression();
                    if (Match(TokenType.COMMA)) pgpKey = ParseExpression();
                }
                else
                {
                    overwrite = ParseExpression();
                    if (Match(TokenType.COMMA)) recursive = ParseExpression();
                    if (Match(TokenType.COMMA)) password = ParseExpression();
                    if (Match(TokenType.COMMA)) keyFile = ParseExpression();
                    if (Match(TokenType.COMMA)) pgpKey = ParseExpression();
                }
            }
            if (Match(TokenType.COMMA))
            {
                var ifExistsExpr = ParseExpression();
                if (ifExistsExpr is LiteralExpression lit && lit.Value is bool b) ifExists = b;
            }
            Consume(TokenType.RPAREN, "Expected ')' after arguments");
        }
        else
        {
            while (true)
            {
                if (Match(TokenType.TO)) { extra = ParseExpression(); }
                else if (Match(TokenType.PASSWORD))
                {
                    if (_parser.Current.Type == TokenType.LPAREN) { Advance(); password = ParseExpression(); Consume(TokenType.RPAREN, "Expected ')' after PASSWORD value"); }
                    else password = ParseExpression();
                }
                else if (Match(TokenType.KEYFILE)) { keyFile = ParseExpression(); }
                else if (Match(TokenType.PGP_KEY)) { pgpKey = ParseExpression(); }
                else if (Match(TokenType.RECURSIVE) || MatchIdentifier("RECURSIVE")) { recursive = ParseExpression(); }
                else if (Match(TokenType.WITH))
                {
                    var dirStmtName = DirectoryStatementName(type);
                    var options = type switch
                    {
                        DirectoryOpType.Delete or DirectoryOpType.DeleteContents => ParseWithOptions(dirStmtName, "RECURSIVE"),
                        DirectoryOpType.Compress => ParseWithOptions(dirStmtName, "OVERWRITE", "FORMAT"),
                        DirectoryOpType.Decompress => ParseWithOptions(dirStmtName, "OVERWRITE", "FORMAT", "PATTERN"),
                        _ => ParseWithOptions(dirStmtName, "OVERWRITE"),
                    };
                    overwrite = options.GetValueOrDefault("OVERWRITE") ?? overwrite;
                    recursive = options.GetValueOrDefault("RECURSIVE") ?? recursive;
                    format = options.GetValueOrDefault("FORMAT") ?? format;
                    pattern = options.GetValueOrDefault("PATTERN") ?? pattern;
                }
                else if (Match(TokenType.AT)) { connectionName = ConsumeIdentifier("Expected connection name after AT").Value; }
                else if (path == null && (!LanguageMetadata.IsKeyword(_parser.Current.Value) || _parser.Current.Type == TokenType.STRING_LITERAL))
                    path = ParseExpression();
                else if (Match(TokenType.IF)) { Consume(TokenType.EXISTS, "Expected EXISTS after IF"); ifExists = true; }
                else if (Match(TokenType.LF) || Match(TokenType.CR) || Match(TokenType.CRLF)) { continue; }
                else break;
            }
            if (path == null) throw new SyntaxException($"Path is mandatory for {startToken.Value}", _parser.Current.Line, _parser.Current.Column);
            var name = DirectoryStatementName(type);
            if (keyFile != null || pgpKey != null)
                throw new SyntaxException($"{name} does not support KEYFILE or PGP_KEY. Directories are encrypted with PASSWORD only.", startToken.Line, startToken.Column);
            if (password != null && type is not (DirectoryOpType.Encrypt or DirectoryOpType.Decrypt))
                throw new SyntaxException($"{name} does not take PASSWORD; only ENCRYPT DIRECTORY and DECRYPT DIRECTORY do.", startToken.Line, startToken.Column);
            if (recursive != null && type is not (DirectoryOpType.Delete or DirectoryOpType.DeleteContents))
                throw new SyntaxException($"{name} does not take RECURSIVE; only DELETE DIRECTORY and DELETE DIRECTORY_CONTENTS do.", startToken.Line, startToken.Column);
        }

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new DirectoryOperationStatement(type, path, extra, overwrite, recursive, password, keyFile, pgpKey, ifExists, connectionName)
        {
            Format = format,
            Pattern = pattern,
            Line = startToken.Line,
            Column = startToken.Column
        };

    }

    public Statement ParseDockerVerb(DockerAction action)
    {
        var startToken = _parser.Previous;
        DockerTargetMode mode = DockerTargetMode.LastStarted;
        string? alias = null;

        if (Match(TokenType.ALL))
        {
            Consume(TokenType.DOCKER, "Expected DOCKER after ALL");
            mode = DockerTargetMode.All;
        }
        else if (Match(TokenType.DOCKER))
        {
            // START DOCKER [<alias>]
            if (_parser.Current.Type == TokenType.IDENTIFIER && !LanguageMetadata.IsKeyword(_parser.Current.Value))
            {
                alias = Advance().Value;
                mode = DockerTargetMode.Single;
            }
            else if (_parser.Current.Type == TokenType.STRING_LITERAL)
            {
                alias = Advance().Value.Trim('\'', '\"');
                mode = DockerTargetMode.Single;
            }
        }
        else
        {
            throw new SyntaxException($"Expected DOCKER or ALL DOCKER after {startToken.Value}", _parser.Current.Line, _parser.Current.Column);
        }

        _parser.Match(TokenType.SEMICOLON);
        return new DockerActionStatement(action, alias, mode) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseLineage(Token startToken)
    {
        Match(TokenType.LPAREN);
        var targetTable = _parser.ParseTableReference(allowAlias: false);
        string? columnName = null;
        if (Match(TokenType.COMMA)) columnName = ConsumeIdentifier("Expected column name after comma").Value;
        Match(TokenType.RPAREN);

        string? exportPath = null;
        bool asOpenLineage = false;
        if (_parser.Current.Type == TokenType.EXPORT)
        {
            Advance(); // consume EXPORT
            Consume(TokenType.AS, "Expected AS after EXPORT");
            var olTok = _parser.Current;
            if (!olTok.Value.Equals("OPENLINEAGE", StringComparison.OrdinalIgnoreCase))
                throw new SyntaxException("Expected OPENLINEAGE after AS", olTok.Line, olTok.Column);
            Advance();
            Consume(TokenType.TO, "Expected TO after OPENLINEAGE");
            exportPath = Consume(TokenType.STRING_LITERAL, "Expected file path after TO").Value;
            asOpenLineage = true;
        }
        else if (Match(TokenType.TO))
        {
            exportPath = Consume(TokenType.STRING_LITERAL, "Expected file path after TO").Value;
        }

        Match(TokenType.SEMICOLON);
        return new LineageStatement(targetTable, columnName, exportPath, asOpenLineage) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseExportLineage(Token startToken)
    {
        TableReference? targetTable = null;
        string? columnName = null;

        if (Match(TokenType.FOR))
        {
            if (Match(TokenType.REPORT))
            {
                var reportName = ConsumeIdentifier("Expected report name after EXPORT LINEAGE FOR REPORT").Value;
                targetTable = new TableReference("report:" + reportName);
            }
            else if (Match(TokenType.DATASET))
            {
                var datasetName = ConsumeIdentifier("Expected dataset name after EXPORT LINEAGE FOR DATASET").Value;
                targetTable = new TableReference(datasetName.StartsWith("&") ? "dataset:" + datasetName[1..] : "dataset:" + datasetName);
            }
            else
            {
                if (Match(TokenType.TABLE)) { }
                targetTable = _parser.ParseTableReference(allowAlias: false);
                if (Match(TokenType.COLUMN))
                    columnName = ConsumeIdentifier("Expected column name after COLUMN").Value;
            }
        }

        Consume(TokenType.AS, "Expected AS after EXPORT LINEAGE");
        // MARKDOWN lexes as its own token; OPENLINEAGE is an identifier.
        var formatToken = _parser.Current;
        string format;
        if (formatToken.Type == TokenType.MARKDOWN)
        {
            Advance();
            format = "MARKDOWN";
        }
        else
        {
            format = ConsumeIdentifier("Expected export format after AS").Value;
        }

        bool openLineage = format.Equals("OPENLINEAGE", StringComparison.OrdinalIgnoreCase);
        bool markdown = format.Equals("MARKDOWN", StringComparison.OrdinalIgnoreCase)
                     || format.Equals("MERMAID", StringComparison.OrdinalIgnoreCase);
        if (!openLineage && !markdown)
            throw new SyntaxException(
                $"EXPORT LINEAGE supports AS OPENLINEAGE (machine-readable) or AS MARKDOWN (a Mermaid diagram plus an audit table); '{format}' is not a known format.",
                formatToken.Line, formatToken.Column);

        Consume(TokenType.TO, $"Expected TO after {format}");
        var path = Consume(TokenType.STRING_LITERAL, "Expected file path after TO").Value;
        Match(TokenType.SEMICOLON);

        return new LineageStatement(targetTable, columnName, path, exportAsOpenLineage: openLineage) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseLint(Token startToken)
    {
        string? path = null;
        if (Match(TokenType.STRING_LITERAL)) path = _parser.Previous.Value;
        Match(TokenType.SEMICOLON);
        return new LintStatement(path) { Line = startToken.Line, Column = startToken.Column };
    }
    public Statement ParseWaitFor(Token startToken)
    {
        if (Match(TokenType.FILE))
        {
            Consume(TokenType.UNLOCKED, "Expected UNLOCKED after WAITFOR FILE");
            return ParseWaitForFileStatement(startToken);
        }

        if (Match(TokenType.LPAREN))
        {
            if (Match(TokenType.DELAY))
            {
                var e = ParseExpression(); Consume(TokenType.RPAREN, "Expected ')'");
                if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
                return new WaitForStatement(e, WaitType.Delay) { Line = startToken.Line, Column = startToken.Column };
            }
            if (Match(TokenType.TIME))
            {
                var e = ParseExpression(); Consume(TokenType.RPAREN, "Expected ')'");
                if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
                return new WaitForStatement(e, WaitType.Time) { Line = startToken.Line, Column = startToken.Column };
            }
            var condition = ParseExpression();
            Consume(TokenType.RPAREN, "Expected ')' after WAITFOR condition");
            if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
            return new WaitForStatement(condition, WaitType.Until) { Line = startToken.Line, Column = startToken.Column };
        }

        WaitType type = WaitType.Delay;
        if (Match(TokenType.TIME)) type = WaitType.Time;
        else if (!Match(TokenType.DELAY)) Consume(TokenType.DELAY, "Expected DELAY or TIME after WAITFOR. Use WAIT UNTIL <condition> for condition polling.");
        var expr = ParseExpression();
        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new WaitForStatement(expr, type) { Line = startToken.Line, Column = startToken.Column };
    }

    private WaitForFileStatement ParseWaitForFileStatement(Token startToken)
    {
        var path = ParseExpression();
        Expression? timeout = null;
        Expression? pollInterval = null;

        if (Match(TokenType.WITH))
        {
            Consume(TokenType.LPAREN, "Expected '(' after WITH");
            while (_parser.Current.Type != TokenType.RPAREN && _parser.Current.Type != TokenType.EOF)
            {
                string key = Advance().Value.ToUpperInvariant();
                Consume(TokenType.EQUALS, "Expected '=' after option key");
                var val = ParseExpression();
                if (key == "TIMEOUT") timeout = val;
                else if (key == "POLL_INTERVAL_MS") pollInterval = val;
                if (!Match(TokenType.COMMA)) break;
            }
            Consume(TokenType.RPAREN, "Expected ')' after WITH options");
        }
        else
        {
            while (true)
            {
                if (Match(TokenType.TIMEOUT))
                {
                    timeout = ParseExpression();
                }
                else if (_parser.Current.Type == TokenType.IDENTIFIER && _parser.Current.Value.Equals("POLL_INTERVAL_MS", StringComparison.OrdinalIgnoreCase))
                {
                    Advance();
                    pollInterval = ParseExpression();
                }
                else if (Match(TokenType.POLL_INTERVAL_MS))
                {
                    pollInterval = ParseExpression();
                }
                else break;
            }
        }
        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new WaitForFileStatement(path, timeout, pollInterval) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseWait(Token startToken)
    {
        Consume(TokenType.UNTIL, "Expected UNTIL after WAIT");
        if (Match(TokenType.FILE))
        {
            Consume(TokenType.UNLOCKED, "Expected UNLOCKED after WAIT UNTIL FILE");
            return ParseWaitForFileStatement(startToken);
        }
        var condition = ParseExpression();
        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new WaitForStatement(condition, WaitType.Until) { Line = startToken.Line, Column = startToken.Column };
    }

    /// <summary>
    /// <c>EXECUTE conn INTO #t (@sql)</c> runs SQL text, so after a bare connection name the parentheses are a
    /// variable list only when more of a capture follows: another slot, a block, its options or its SQL text.
    /// </summary>
    private bool IsDynamicSqlAfterInto()
    {
        var depth = 0;
        for (var i = 0; ; i++)
        {
            var type = _parser.LookAhead(i).Type;
            if (type == TokenType.EOF) return false;
            if (type == TokenType.LPAREN) depth++;
            if (type != TokenType.RPAREN || --depth > 0) continue;

            var next = _parser.LookAhead(i + 1);
            var opensList = _parser.LookAhead(i + 2).Type == TokenType.LPAREN;
            return !(next.Type is TokenType.COMMA or TokenType.BEGIN or TokenType.LPAREN
                || opensList && (next.Type == TokenType.WITH || next.Value.Equals("OPTION", StringComparison.OrdinalIgnoreCase)));
        }
    }

    private TableReference? ParseNativeCaptureTarget(out IReadOnlyList<NativeCaptureSlot> slots, bool local = false, bool allowAlias = false, bool allowDynamicSql = false)
    {
        var targets = new List<NativeCaptureSlot>();
        var variables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        do
        {
            var token = _parser.Current;
            if (token.Type is TokenType.LPAREN or TokenType.COMMA || (!local && token.Type == TokenType.VARIABLE))
                throw new SyntaxException($"Expected #temp or _ at INTO slot {targets.Count + 1}.", token.Line, token.Column);
            var target = ParseTableReference(allowFunction: false, allowWithClause: false, allowAlias: allowAlias);
            // A delimited [_] remains a real single destination.
            bool discard = !local && token.Type == TokenType.IDENTIFIER && token.Value == "_" &&
                token.EndOffset - token.Offset <= 1 && target.FullyQualifiedName == "_";
            if (local && _parser.Current.Type == TokenType.COMMA)
                throw new SyntaxException("Local EXEC supports only one INTO target.", token.Line, token.Column);
            var bindings = new List<string>();
            var dynamicSql = allowDynamicSql && targets.Count == 0 && _parser.Current.Type == TokenType.LPAREN && IsDynamicSqlAfterInto();
            if (!local && !dynamicSql && Match(TokenType.LPAREN))
            {
                do
                {
                    var variable = Consume(TokenType.VARIABLE, "Expected a variable in the capture list");
                    if (variable.Value.StartsWith("@@", StringComparison.Ordinal) || !variable.Value.StartsWith('@'))
                        throw new SyntaxException("Expected a writable @variable.", variable.Line, variable.Column);
                    if (!variables.Add(variable.Value))
                        throw new SyntaxException($"Duplicate capture variable {variable.Value}.", variable.Line, variable.Column);
                    bindings.Add(variable.Value);
                } while (Match(TokenType.COMMA));
                Consume(TokenType.RPAREN, "Expected ')' after capture variables");
            }
            if (bindings.Count == 0 && targets.Count == 0 && _parser.Current.Type != TokenType.COMMA && !discard)
            {
                slots = [];
                return target;
            }
            if (!discard)
            {
                if (token.Type == TokenType.STRING_LITERAL || !target.TableName.StartsWith('#') ||
                    target.ConnectionName != null || target.Alias != null ||
                    target.SchemaName != null || target.DatabaseName != null || target.Subquery != null)
                    throw new SyntaxException($"Expected an unqualified #temp table or _ at INTO slot {targets.Count + 1}.", token.Line, token.Column);
                if (!names.Add(target.TableName))
                    throw new SyntaxException($"Duplicate INTO target {target.TableName}.", token.Line, token.Column);
            }
            targets.Add(new NativeCaptureSlot(discard ? null : target, bindings.AsReadOnly()));
        } while (Match(TokenType.COMMA));

        if (targets.Count > 1 && names.Count == 0 && variables.Count == 0)
            throw new SyntaxException("An INTO list must retain at least one result.", _parser.Current.Line, _parser.Current.Column);
        slots = targets.AsReadOnly();
        return null;
    }

    public Statement ParseExecute()
    {
        var executeToken = _parser.Previous;
        var startToken = _parser.Current;
        if (Match(TokenType.TOOL))
        {
            var toolAlias = Consume(TokenType.STRING_LITERAL, "Expected string literal for tool alias").Value;
            TableReference? sourceTable = null;
            if (Match(TokenType.FROM)) sourceTable = ParseTableReference(allowFunction: false, allowWithClause: false, allowAlias: false);

            TableReference? targetTable = null;
            if (Match(TokenType.INTO)) targetTable = ParseTableReference(allowFunction: false, allowWithClause: false, allowAlias: false);

            Dictionary<string, Expression>? parameters = null;
            if (Match(TokenType.WITH))
            {
                Consume(TokenType.LPAREN, "Expected '(' after WITH");
                parameters = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase);
                if (_parser.Current.Type != TokenType.RPAREN)
                {
                    while (true)
                    {
                        var paramName = ConsumeIdentifier("Expected parameter name").Value;
                        Consume(TokenType.EQUALS, "Expected '=' after parameter name");
                        parameters[paramName] = ParseExpression();
                        if (!Match(TokenType.COMMA)) break;
                    }
                }
                Consume(TokenType.RPAREN, "Expected ')' after parameters");
            }

            List<ExpectedSchemaColumn>? expectedSchema = null;
            if (Match(TokenType.EXPECT))
            {
                Consume(TokenType.SCHEMA, "Expected SCHEMA after EXPECT");
                Consume(TokenType.LPAREN, "Expected '(' after SCHEMA");
                expectedSchema = new List<ExpectedSchemaColumn>();
                if (_parser.Current.Type != TokenType.RPAREN)
                {
                    while (true)
                    {
                        var colName = ConsumeIdentifier("Expected column name").Value;
                        string dataType = "VARCHAR";
                        if (_parser.IsIdentifier(_parser.Current))
                        {
                            dataType = Advance().Value;
                            if (Match(TokenType.LPAREN))
                            {
                                dataType += "(" + Consume(TokenType.NUMBER, "Expected length").Value;
                                if (Match(TokenType.COMMA))
                                    dataType += "," + Consume(TokenType.NUMBER, "Expected scale").Value;
                                dataType += ")";
                                Consume(TokenType.RPAREN, "Expected ')' after type length");
                            }
                        }
                        bool notNull = false;
                        if (Match(TokenType.NOT)) { Consume(TokenType.NULL, "Expected NULL after NOT"); notNull = true; }
                        expectedSchema.Add(new ExpectedSchemaColumn { ColumnName = colName, DataType = dataType, NotNull = notNull });
                        if (!Match(TokenType.COMMA)) break;
                    }
                }
                Consume(TokenType.RPAREN, "Expected ')' to close EXPECT SCHEMA list");
            }

            if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
            return new ExecuteToolStatement(toolAlias, sourceTable, targetTable, parameters, expectedSchema)
            {
                Line = startToken.Line,
                Column = startToken.Column
            };
        }

        if (Match(TokenType.LPAREN))
        {
            if (_parent.IsStatementStart(_parser.Current.Type))
            {
                var statements = new List<Statement>();
                while (_parser.Current.Type != TokenType.RPAREN && _parser.Current.Type != TokenType.EOF)
                    statements.Add(_parser.ParseStatement());
                Consume(TokenType.RPAREN, "Expected ')' after EXEC SQL block");

                Expression? blockConnName = null;
                if (Match(TokenType.AT)) blockConnName = ParseExpression();
                if (_parser.Current.Type == TokenType.SEMICOLON) Advance();

                if (blockConnName == null) return new BlockStatement(statements);
                return new ExecuteRemoteBlockStatement(blockConnName, new BlockStatement(statements));
            }
            else
            {
                var sqlExpr = ParseExpression();
                Consume(TokenType.RPAREN, "Expected ')' after EXEC SQL expression");

                Expression? execConnName = null;
                if (Match(TokenType.AT)) execConnName = ParseExpression();

                IReadOnlyList<NativeCaptureSlot> execSlots = [];
                TableReference? execIntoTable = null;
                if (Match(TokenType.INTO)) execIntoTable = ParseNativeCaptureTarget(out execSlots, local: execConnName == null);

                List<Expression>? execParameters = null;
                List<NamedNativeParameter>? execNamedParameters = null;
                if (Match(TokenType.WITH))
                {
                    (execParameters, execNamedParameters) = ParseNativeWithParameters();
                }

                var execOptions = ParseNativeExecutionOptions();

                if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
                return new ExecStatement(sqlExpr, execConnName, execIntoTable, execParameters, execNamedParameters, execOptions) { IntoTables = execSlots };
            }
        }

        Expression identifierExpr;
        if (_parser.Current.Type == TokenType.IDENTIFIER && _parser.Peek.Type == TokenType.LPAREN)
        {
            identifierExpr = new IdentifierExpression(Advance().Value);
        }
        else
        {
            identifierExpr = ParseExpression();
        }

        IReadOnlyList<NativeCaptureSlot> remoteSlots = [];
        TableReference? remoteIntoTable = null;
        if (Match(TokenType.INTO))
            remoteIntoTable = ParseNativeCaptureTarget(out remoteSlots, allowDynamicSql: !identifierExpr.ToSql().Contains('.'));

        List<Expression>? remoteParameters = null;
        List<NamedNativeParameter>? remoteNamedParameters = null;
        if (Match(TokenType.WITH))
        {
            (remoteParameters, remoteNamedParameters) = ParseNativeWithParameters();
        }

        var remoteOptions = ParseNativeExecutionOptions();

        if (_parser.Current.Type == TokenType.BEGIN)
        {
            bool unbalanced = false;
            string sqlText = "";
            try { sqlText = _parser.CaptureRawBlock(); }
            catch (SyntaxException) { unbalanced = true; }
            if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
            return new ExecutePushdownStatement(identifierExpr, sqlText, remoteIntoTable, remoteParameters, remoteNamedParameters, remoteOptions)
            { Line = executeToken.Line, Column = executeToken.Column, IntoTables = remoteSlots, HasUnbalancedBlocks = unbalanced };
        }

        if (_parser.Current.Type == TokenType.LPAREN)
        {
            _parser.Advance();
            var sqlExpr = ParseExpression();
            _parser.Consume(TokenType.RPAREN, "Expected ')' after EXEC expression");
            if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
            return new ExecStatement(sqlExpr, identifierExpr, remoteIntoTable, remoteParameters, remoteNamedParameters, remoteOptions) { IntoTables = remoteSlots };
        }

        if (_parent.IsStatementStart(_parser.Current.Type))
        {
            if (_parser.Current.Type == TokenType.SELECT)
            {
                bool hasIntoTemp = false;
                int i = 1;
                while (true)
                {
                    var tok = _parser.LookAhead(i++);
                    if (tok.Type == TokenType.EOF || tok.Type == TokenType.SEMICOLON || tok.Type == TokenType.FROM) break;
                    if (tok.Type == TokenType.INTO)
                    {
                        var next = _parser.LookAhead(i);
                        if (next.Value.StartsWith("#")) hasIntoTemp = true;
                        break;
                    }
                }

                if (hasIntoTemp)
                {
                    string sqlText = "";
                    while (_parser.Current.Type != TokenType.SEMICOLON && _parser.Current.Type != TokenType.EOF && _parser.Current.Type != TokenType.END)
                    {
                        if (_parser.Current.Type == TokenType.INTO && _parser.LookAhead(1).Value.StartsWith("#"))
                        {
                            Advance();
                            var tempName = Advance().Value;
                            remoteIntoTable = new TableReference(tempName);
                            continue;
                        }
                        var t = Advance();
                        string val = t.Type == TokenType.STRING_LITERAL ? $"'{t.Value.Replace("'", "''")}'" : t.Value;
                        sqlText += val;
                        var next = _parser.Current.Type;
                        bool needsSpace = next != TokenType.DOT && next != TokenType.COMMA && next != TokenType.LPAREN && next != TokenType.RPAREN && next != TokenType.SEMICOLON
                                       && t.Type != TokenType.DOT && t.Type != TokenType.LPAREN;
                        if (needsSpace) sqlText += " ";
                    }
                    if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
                    return new ExecutePushdownStatement(identifierExpr, sqlText.Trim(), remoteIntoTable, remoteParameters, remoteNamedParameters, remoteOptions) { IntoTables = remoteSlots, Line = startToken.Line, Column = startToken.Column };
                }
            }

            var stmt = _parser.ParseStatement();
            return new ExecuteRemoteBlockStatement(identifierExpr, new BlockStatement(new List<Statement> { stmt }));
        }

        string procedureName = identifierExpr.ToSql();
        if (identifierExpr is LiteralExpression lit && lit.Value is string s) procedureName = s;

        var procParameters = new List<ExecuteParameter>();
        if (_parser.Current.Type != TokenType.SEMICOLON && _parser.Current.Type != TokenType.EOF && _parser.Current.Type != TokenType.END
            && _parser.Current.Type != TokenType.INTO)
        {
            procParameters.Add(ParseExecuteParameter());
            while (Match(TokenType.COMMA)) procParameters.Add(ParseExecuteParameter());
        }

        // INTO straight after the name was read above; after the arguments it is read here.
        var procedureInto = remoteIntoTable;
        if (_parser.Current.Type == TokenType.INTO)
        {
            if (procedureInto is not null || remoteSlots.Count > 0)
                throw new SyntaxException("EXECUTE has two INTO clauses", _parser.Current.Line, _parser.Current.Column);
            Advance();
            procedureInto = ParseNativeCaptureTarget(out remoteSlots, allowAlias: true);
        }
        if (remoteParameters is not null || remoteNamedParameters is not null)
            throw new SyntaxException(
                "WITH (...) passes values to a native block or EXEC (...); pass procedure arguments after the procedure name",
                startToken.Line, startToken.Column);

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new ExecuteStatement(procedureName, procParameters)
        {
            IntoTable = procedureInto,
            IntoTables = remoteSlots,
            Line = startToken.Line,
            Column = startToken.Column
        };
    }

    private NativeExecutionOptions? ParseNativeExecutionOptions()
    {
        if (_parser.Current.Type != TokenType.IDENTIFIER
            || !_parser.Current.Value.Equals("OPTION", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var optionToken = Advance();
        Consume(TokenType.LPAREN, "Expected '(' after OPTION");

        Expression? timeoutSeconds = null;
        Expression? retryCount = null;

        if (_parser.Current.Type == TokenType.RPAREN)
            throw new SyntaxException(
                "OPTION (...) requires at least one option (TIMEOUT_SECONDS or RETRY).",
                optionToken.Line, optionToken.Column);

        while (true)
        {
            var keyToken = Advance();
            var key = keyToken.Value;
            Consume(TokenType.EQUALS, $"Expected '=' after OPTION key '{key}'");
            var valueExpr = ParseExpression();

            if (key.Equals("TIMEOUT_SECONDS", StringComparison.OrdinalIgnoreCase))
            {
                if (timeoutSeconds != null)
                    throw new SyntaxException("Duplicate TIMEOUT_SECONDS in OPTION clause.", keyToken.Line, keyToken.Column);
                timeoutSeconds = valueExpr;
            }
            else if (key.Equals("RETRY", StringComparison.OrdinalIgnoreCase))
            {
                if (retryCount != null)
                    throw new SyntaxException("Duplicate RETRY in OPTION clause.", keyToken.Line, keyToken.Column);
                retryCount = valueExpr;
            }
            else
            {
                throw new SyntaxException(
                    $"Unknown EXECUTE/EXEC OPTION '{key}'. Supported options: TIMEOUT_SECONDS, RETRY.",
                    keyToken.Line, keyToken.Column);
            }

            if (!Match(TokenType.COMMA)) break;
        }

        Consume(TokenType.RPAREN, "Expected ')' after OPTION list");
        return new NativeExecutionOptions(timeoutSeconds, retryCount);
    }

    private (List<Expression>? Positional, List<NamedNativeParameter>? Named) ParseNativeWithParameters()
    {
        Consume(TokenType.LPAREN, "Expected '(' after WITH");
        var positional = new List<Expression>();
        var named = new List<NamedNativeParameter>();
        HashSet<string>? seenNames = null;

        if (_parser.Current.Type != TokenType.RPAREN)
        {
            while (true)
            {
                if (_parser.Current.Type == TokenType.VARIABLE && _parser.Peek.Type == TokenType.EQUALS)
                {
                    var bad = _parser.Current;
                    var bare = bad.Value.TrimStart('@');
                    throw new SyntaxException(
                        $"Named WITH parameter '{bad.Value}' cannot start with '@'. Use '{bare} = ...' instead.",
                        bad.Line, bad.Column);
                }

                if (_parser.Peek.Type == TokenType.EQUALS && IsNativeParameterNameToken(_parser.Current))
                {
                    if (positional.Count > 0)
                        throw new SyntaxException(
                            "WITH parameters cannot mix positional and named entries; use all named (name = expr) or all positional expressions.",
                            _parser.Current.Line, _parser.Current.Column);

                    var nameToken = Advance();
                    Advance(); // '='
                    var valueExpr = ParseExpression();
                    seenNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!seenNames.Add(nameToken.Value))
                        throw new SyntaxException(
                            $"Duplicate named parameter '{nameToken.Value}' in WITH clause.",
                            nameToken.Line, nameToken.Column);

                    named.Add(new NamedNativeParameter(nameToken.Value, valueExpr));
                }
                else
                {
                    if (named.Count > 0)
                        throw new SyntaxException(
                            "WITH parameters cannot mix positional and named entries; use all named (name = expr) or all positional expressions.",
                            _parser.Current.Line, _parser.Current.Column);

                    positional.Add(ParseExpression());
                }

                if (!Match(TokenType.COMMA)) break;
            }
        }

        Consume(TokenType.RPAREN, "Expected ')' after WITH parameters");
        return named.Count > 0 ? (null, named) : (positional, null);
    }

    private static bool IsNativeParameterNameToken(Token token)
    {
        if (token.Type is TokenType.STRING_LITERAL or TokenType.NUMBER or TokenType.VARIABLE
            or TokenType.TRUE or TokenType.FALSE or TokenType.NULL)
            return false;
        string v = token.Value;
        if (string.IsNullOrEmpty(v)) return false;
        if (!(char.IsLetter(v[0]) || v[0] == '_')) return false;
        for (int i = 1; i < v.Length; i++)
        {
            if (!(char.IsLetterOrDigit(v[i]) || v[i] == '_')) return false;
        }
        return true;
    }

    private ExecuteParameter ParseExecuteParameter()
    {
        var expr = ParseExpression();
        string? name = null;

        if (expr is BinaryExpression bin && bin.Operator == TokenType.EQUALS && bin.Left is VariableExpression varExpr)
        {
            name = varExpr.Name;
            expr = bin.Right;
        }

        bool isOutput = Match(TokenType.OUTPUT);
        bool isInput = Match(TokenType.INPUT);
        return new ExecuteParameter(expr, name, isOutput, isInput);
    }

    public Statement ParseConvertFileEncoding(Token startToken)
    {
        Consume(TokenType.FILE, "Expected FILE after CONVERT");
        Consume(TokenType.ENCODING, "Expected ENCODING after CONVERT FILE");
        var source = ParseExpression();
        Consume(TokenType.TO, "Expected TO after source file path");
        var destination = ParseExpression();

        Expression? fromEncoding = null;
        Expression? toEncoding = null;
        Expression? overwrite = null;

        if (Match(TokenType.WITH))
        {
            var options = ParseWithOptions("CONVERT FILE ENCODING", "FROM_ENCODING", "TO_ENCODING", "OVERWRITE");
            fromEncoding = options.GetValueOrDefault("FROM_ENCODING");
            toEncoding = options.GetValueOrDefault("TO_ENCODING");
            overwrite = options.GetValueOrDefault("OVERWRITE");
        }

        if (fromEncoding == null) throw new SyntaxException("FROM_ENCODING option is mandatory in CONVERT FILE ENCODING", startToken.Line, startToken.Column);
        if (toEncoding == null) throw new SyntaxException("TO_ENCODING option is mandatory in CONVERT FILE ENCODING", startToken.Line, startToken.Column);

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new ConvertFileEncodingStatement(source, destination, fromEncoding, toEncoding, overwrite) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseSplitFile(Token startToken)
    {
        Consume(TokenType.FILE, "Expected FILE after SPLIT");
        var source = ParseExpression();
        Consume(TokenType.TO, "Expected TO after source file path");
        var destDir = ParseExpression();

        Expression? limitType = null;
        Expression? limitValue = null;
        Expression? prefix = null;
        Expression? overwrite = null;

        Consume(TokenType.WITH, "Expected WITH after destination path in SPLIT FILE");
        var options = ParseWithOptions("SPLIT FILE", "LIMIT_TYPE", "LIMIT_VALUE", "PREFIX", "OVERWRITE");
        limitType = options.GetValueOrDefault("LIMIT_TYPE");
        limitValue = options.GetValueOrDefault("LIMIT_VALUE");
        prefix = options.GetValueOrDefault("PREFIX");
        overwrite = options.GetValueOrDefault("OVERWRITE");

        if (limitType == null) throw new SyntaxException("LIMIT_TYPE option is mandatory in SPLIT FILE", startToken.Line, startToken.Column);
        if (limitValue == null) throw new SyntaxException("LIMIT_VALUE option is mandatory in SPLIT FILE", startToken.Line, startToken.Column);

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new SplitFileStatement(source, destDir, limitType, limitValue, prefix, overwrite) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseMergeFiles(Token startToken)
    {
        var source = ParseExpression();
        Consume(TokenType.TO, "Expected TO after source in MERGE FILES");
        var destination = ParseExpression();

        Expression? header = null;
        Expression? overwrite = null;

        if (Match(TokenType.WITH))
        {
            var options = ParseWithOptions("MERGE FILES", "HEADER", "OVERWRITE");
            header = options.GetValueOrDefault("HEADER");
            overwrite = options.GetValueOrDefault("OVERWRITE");
        }

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new MergeFilesStatement(source, destination, header, overwrite) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseSyncDirectory(Token startToken)
    {
        Consume(TokenType.DIRECTORY, "Expected DIRECTORY after SYNC");
        var source = ParseExpression();
        string? sourceConn = null;
        if (Match(TokenType.AT)) sourceConn = ConsumeIdentifier("Expected connection name after AT").Value;
        Consume(TokenType.TO, "Expected TO after source directory path");
        var destination = ParseExpression();
        string? destConn = null;
        if (Match(TokenType.AT)) destConn = ConsumeIdentifier("Expected connection name after AT").Value;

        Expression? deleteExtra = null;
        Expression? overwrite = null;
        Expression? recursive = null;

        if (Match(TokenType.WITH))
        {
            var options = ParseWithOptions("SYNC DIRECTORY", "DELETE_EXTRA", "OVERWRITE", "RECURSIVE");
            deleteExtra = options.GetValueOrDefault("DELETE_EXTRA");
            overwrite = options.GetValueOrDefault("OVERWRITE");
            recursive = options.GetValueOrDefault("RECURSIVE");
        }

        if (destConn == null && sourceConn == null && Match(TokenType.AT))
            destConn = ConsumeIdentifier("Expected connection name after AT").Value;

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new SyncDirectoryStatement(source, destination, deleteExtra, overwrite, recursive, sourceConn, destConn) { Line = startToken.Line, Column = startToken.Column };
    }

    public Statement ParseVerifyFile(Token startToken)
    {
        Consume(TokenType.FILE, "Expected FILE after VERIFY");
        if (Match(TokenType.INTEGRITY))
            return ParseVerifyFileIntegrityBody(startToken);
        if (MatchIdentifier("SIGNATURE"))
            return ParseVerifyFileSignatureBody(startToken);

        throw new SyntaxException("Expected INTEGRITY or SIGNATURE after VERIFY FILE", _parser.Current.Line, _parser.Current.Column);
    }

    private Statement ParseVerifyFileSignatureBody(Token startToken)
    {
        var source = ParseExpression();
        Expression? signatureFile = null;
        Expression? pgpKey = null;

        while (true)
        {
            if (MatchIdentifier("SIGNATURE"))
            {
                signatureFile = ParseExpression();
            }
            else if (Match(TokenType.PGP_KEY))
            {
                pgpKey = ParseExpression();
            }
            else if (Match(TokenType.PASSWORD) || Match(TokenType.KEYFILE)
                || MatchIdentifier("SIGNING_KEY") || MatchIdentifier("SIGNING_PASSWORD") || MatchIdentifier("VERIFY_KEY"))
            {
                throw new SyntaxException(
                    $"VERIFY FILE SIGNATURE takes PGP_KEY (the sender's OpenPGP public key) and optional SIGNATURE '<path>', not {_parser.Previous.Value.ToUpperInvariant()}.",
                    startToken.Line, startToken.Column);
            }
            else if (Match(TokenType.WITH))
            {
                throw new SyntaxException("VERIFY FILE SIGNATURE does not take a WITH clause.", startToken.Line, startToken.Column);
            }
            else if (Match(TokenType.LF) || Match(TokenType.CR) || Match(TokenType.CRLF))
            {
                continue;
            }
            else
            {
                break;
            }
        }

        if (pgpKey == null)
            throw new SyntaxException("VERIFY FILE SIGNATURE requires a PGP_KEY clause pointing to the sender's OpenPGP public key.", startToken.Line, startToken.Column);

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new FileOperationStatement(FileOpType.VerifySignature, source, destination: signatureFile, pgpKey: pgpKey)
        {
            Line = startToken.Line,
            Column = startToken.Column
        };
    }

    public Statement ParseVerifyFileIntegrity(Token startToken)
    {
        Consume(TokenType.FILE, "Expected FILE after VERIFY");
        Consume(TokenType.INTEGRITY, "Expected INTEGRITY after VERIFY FILE");
        return ParseVerifyFileIntegrityBody(startToken);
    }

    private Statement ParseVerifyFileIntegrityBody(Token startToken)
    {
        var source = ParseExpression();

        Expression? hashFile = null;
        Expression? expectedHash = null;
        Expression? algorithm = null;

        Consume(TokenType.WITH, "Expected WITH after file path in VERIFY FILE INTEGRITY");
        Consume(TokenType.LPAREN, "Expected '(' after WITH");
        while (_parser.Current.Type != TokenType.RPAREN && _parser.Current.Type != TokenType.EOF)
        {
            string key = Advance().Value.ToUpperInvariant();
            Consume(TokenType.EQUALS, "Expected '=' after option key");
            var val = ParseExpression();
            if (key == "HASH_FILE") hashFile = val;
            else if (key == "EXPECTED_HASH") expectedHash = val;
            else if (key == "ALGORITHM") algorithm = val;
            if (!Match(TokenType.COMMA)) break;
        }
        Consume(TokenType.RPAREN, "Expected ')' after WITH options");

        if (hashFile == null && expectedHash == null)
            throw new SyntaxException("Either HASH_FILE or EXPECTED_HASH must be specified in VERIFY FILE INTEGRITY", startToken.Line, startToken.Column);

        if (_parser.Current.Type == TokenType.SEMICOLON) Advance();
        return new VerifyFileIntegrityStatement(source, hashFile, expectedHash, algorithm) { Line = startToken.Line, Column = startToken.Column };
    }
}
