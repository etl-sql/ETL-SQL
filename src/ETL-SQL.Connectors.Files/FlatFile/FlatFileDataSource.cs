using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Files;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;

namespace ETL_SQL.Connectors.FlatFile
{
    /// <summary>
    /// Data source implementation for reading and writing delimited text files (CSV, TSV, etc.).
    /// </summary>
    public class FlatFileDataSource : IDatabaseSource, IFileBackedDataSource
    {
        private readonly string _filePath;
        private readonly string _givenPath;
        private readonly bool _hasHeader;
        private readonly char _delimiter;
        private readonly Encoding _encoding;
        private readonly char? _textQualifier;
        private readonly int _startAtRows;
        private readonly int _endAtRows;
        private readonly string? _countAtEndPattern;
        private readonly string? _headerFile;
        /// <summary>Whether HEADER names a checked file. Other text is the header line, also if a file has that name.</summary>
        private readonly bool _headerIsFile;
        private readonly string _rowDelimiter;
        private readonly bool _writesRowDelimiter;
        private readonly char? _escapeChar;
        private readonly string[]? _nullAsValues;  // one or more sentinel strings that map to null on read
        private readonly string? _nullAsWriteValue;  // the sentinel written for null values on write (first element)
        private readonly string? _dateFormat;
        private readonly bool _strictSchema;
        private readonly IEnumerable<ColumnDefinition>? _templateSchema;
        private readonly bool _ignoreExtraColumns;
        private readonly bool _nullMissingColumns;
        private readonly bool _mapByHeaderName;
        private readonly bool _compress;
        private readonly EncryptionOptions _encryption;

        /// <summary>The file to read: <see cref="_filePath"/>, or an encrypted file under an older name (#539).</summary>
        private string ReadPath => _encryption.ReadPath(_filePath, _givenPath, _compress);
        private readonly Dictionary<string, string>? _options;
        private readonly List<FixedWidthColumn>? _fixedColumns;
        private readonly bool _trim = true;
        private readonly CultureInfo _culture = CultureInfo.InvariantCulture;
        private readonly bool _cultureNamed;
        private readonly CultureText? _cultureText;
        private readonly ILogger? _logger;
        private readonly IExecutionContext? _context; // Optional for backward compatibility, but required for security enforcement
        private bool _hasValidatedAccess = false;
        /// <summary>
        /// A cell as the file holds it, the same on every host: DATE_FORMAT for dates when set, then
        /// the CULTURE option's format when named, otherwise the CAST AS STRING text (ISO dates,
        /// invariant numbers). The reader parses with the same settings.
        /// </summary>
        private string FormatCell(object? value) => value switch
        {
            null => "",
            DateOnly date when _dateFormat != null => date.ToString(_dateFormat, _culture),
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly or TimeSpan => ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value) ?? "", // the form of a culture has no seconds
            DateTime date when _dateFormat != null => date.ToString(_dateFormat, _culture),
            DateTimeOffset offset when _dateFormat != null => offset.ToString(_dateFormat, _culture),
            IFormattable formattable when _cultureNamed => formattable.ToString(null, _culture),
            _ => ETL_SQL.Core.Data.TypeConverter.ToInvariantText(value) ?? ""
        };

        private class FixedWidthColumn
        {
            public string Name { get; set; } = "";
            public int Start { get; set; }
            /// <summary>Physical character width of the slot in the file.</summary>
            public int Length { get; set; }
            /// <summary>
            /// For integer types declared as INT(N), this is N — the number of significant
            /// digit characters. The physical <see cref="Length"/> is N+1 to accommodate a
            /// leading minus sign. Null for non-integer types.
            /// </summary>
            public int? DeclaredDigits { get; set; }
            /// <summary>
            /// Sign constraint from INT(N,+) / INT(N,-). <see cref="IntegerSign.Any"/> for a bare
            /// INT(N). A positive-only column carries no sign slot, so its
            /// <see cref="Length"/> equals <see cref="DeclaredDigits"/>.
            /// </summary>
            public IntegerSign Sign { get; set; } = IntegerSign.Any;
        }

        /// <summary>Sign constraint declared on a fixed-width integer column.</summary>
        internal enum IntegerSign
        {
            /// <summary>Bare INT(N) — positive or negative.</summary>
            Any,
            /// <summary>INT(N,+) — positive values only.</summary>
            PositiveOnly,
            /// <summary>INT(N,-) — negative values only.</summary>
            NegativeOnly,
        }

        public string Path => _filePath;
        public Dictionary<string, string>? Options => _options;
        public IDataSource WithTable(string tableName) => this;
        public string ConnectorType => "FLATFILE";
        public WriteContract Writes => FlatFileConnector.Contract;

        private static Encoding WithoutByteOrderMark(Encoding encoding) => encoding switch
        {
            UTF8Encoding => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            UnicodeEncoding => new UnicodeEncoding(bigEndian: encoding.CodePage == 1201, byteOrderMark: false),
            UTF32Encoding => new UTF32Encoding(bigEndian: encoding.CodePage == 12001, byteOrderMark: false),
            _ => encoding,
        };

        public FlatFileDataSource(IExecutionContext? context, string filePath, Dictionary<string, string>? options = null, IEnumerable<ColumnDefinition>? templateSchema = null)
        {
            _context = context;
            _logger = context?.Logger;
            _options = options;
            _templateSchema = templateSchema;
            _hasHeader = true;
            _delimiter = ',';
            _encoding = Encoding.UTF8;
            _textQualifier = '"';
            _startAtRows = 0;
            _endAtRows = 0;
            _countAtEndPattern = null;
            _headerFile = null;
            _rowDelimiter = "\n";

            if (options != null)
            {
                if (options.TryGetValue("HEADER", out var h))
                {
                    if (FileOptionValues.Switch(h) is { } hasHeader) _hasHeader = hasHeader;
                    else
                    {
                        if (h.Contains('\n') || h.Contains('\r') || h.Contains(',') || h.Contains('|') || h.Contains('\t') || h.Contains(';'))
                        {
                            _headerFile = h;
                        }
                        else if (context != null)
                        {
                            var resolved = context.ResolvePath(h);
                            if (System.IO.File.Exists(resolved))
                            {
                                context.SecurityService.ValidatePath(resolved);
                                context.SecurityService.ValidateFileType(resolved, context.AllowUnknownFileTypes);
                                _headerFile = resolved;
                                _headerIsFile = true;
                            }
                            else
                            {
                                throw FileOptionValues.Refused("HEADER", h, "ON, OFF, a line with the column names, or a file that has this line");
                            }
                        }
                        else
                        {
                            _headerFile = h;
                        }
                    }
                }

                if (options.TryGetValue("DELIMITER", out var d))
                {
                    _delimiter = d.ToUpperInvariant() switch
                    {
                        "PIPE" => '|',
                        "TAB" or "\\T" => '\t',
                        "COMMA" => ',',
                        "SEMICOLON" => ';',
                        "COLON" => ':',
                        "TILDE" => '~',
                        _ => d.Length == 1 ? d[0] : throw FileOptionValues.Refused("DELIMITER", d, "COMMA, PIPE, TAB, SEMICOLON, COLON, TILDE, or one character")
                    };
                }

                if (options.TryGetValue("ROW_DELIMITER", out var rd))
                {
                    _writesRowDelimiter = true;
                    _rowDelimiter = rd.ToUpperInvariant() switch
                    {
                        "LF" => "\n",
                        "CR" => "\r",
                        "CRLF" => "\r\n",
                        "TILDE" => "~",
                        "SEMICOLON" => ";",
                        "COLON" => ":",
                        "COMMA" => ",",
                        "TAB" => "\t",
                        "PIPE" => "|",
                        "" => throw FileOptionValues.Refused("ROW_DELIMITER", rd, "LF, CR, CRLF, or a text"),
                        _ => rd.Replace("\\r", "\r").Replace("\\n", "\n").Replace("\\t", "\t")
                    };
                }

                if (options.TryGetValue("ESCAPE_CHAR", out var esc))
                {
                    _escapeChar = esc.Length == 1 ? esc[0] : throw FileOptionValues.Refused("ESCAPE_CHAR", esc, "one character");
                }

                if (options.TryGetValue("NULL_AS", out var nullas))
                {
                    _nullAsValues = ParseNullAsValues(nullas);
                    _nullAsWriteValue = _nullAsValues.Length > 0 ? _nullAsValues[0] : null;
                }

                if (options.TryGetValue("DATE_FORMAT", out var df))
                {
                    _dateFormat = df;
                }

                _strictSchema = FileOptionValues.IsOn(options, "STRICT_SCHEMA", _strictSchema);
                _ignoreExtraColumns = FileOptionValues.IsOn(options, "IGNORE_EXTRA_COLUMNS", _ignoreExtraColumns);
                _nullMissingColumns = FileOptionValues.IsOn(options, "NULL_MISSING_COLUMNS", _nullMissingColumns);
                _mapByHeaderName = FileOptionValues.IsOn(options, "MAP_BY_HEADER_NAME", _mapByHeaderName);
                _encoding = FileOptionValues.Encoding(options, _encoding);

                // Culture is already initialized to InvariantCulture
                if (options.TryGetValue("CULTURE", out var cult))
                {
                    try { _culture = CultureInfo.GetCultureInfo(cult, predefinedOnly: true); _cultureNamed = true; _cultureText = new CultureText(_culture); }
                    catch (CultureNotFoundException) { throw FileOptionValues.Refused("CULTURE", cult, "the name of a culture, such as de-DE"); }
                }

                if (options.TryGetValue("TEXT_QUALIFIER", out var tq))
                {
                    _textQualifier = tq.ToUpperInvariant() switch
                    {
                        "DOUBLEQUOTE" => '"',
                        "DOUBLEQUOTES" => '"',
                        "\"" => '"',
                        "SINGLEQUOTE" => '\'',
                        "SINGLEQUOTES" => '\'',
                        "\'" => '\'',
                        "" or "NONE" => null,
                        _ => tq.Length == 1 ? tq[0] : throw FileOptionValues.Refused("TEXT_QUALIFIER", tq, "DOUBLEQUOTE, SINGLEQUOTE, NONE, or one character")
                    };
                }

                // A quote that escapes itself is what a quoted field does without the option.
                if (_escapeChar == _textQualifier) _escapeChar = null;

                _startAtRows = FileOptionValues.Count(options, "START_AT");
                _endAtRows = FileOptionValues.Count(options, "END_AT");

                if (options.TryGetValue("COUNT_AT_END", out var cae))
                {
                    if (FileOptionValues.Switch(cae) == false) cae = null;
                    else if (!cae.Contains("COUNT", StringComparison.Ordinal))
                        throw FileOptionValues.Refused("COUNT_AT_END", cae, "OFF, or the text of the last line with the word COUNT, such as 'Total: COUNT'");
                    _countAtEndPattern = cae;
                }

                _compress = FileOptionValues.IsOn(options, "COMPRESS", _compress);
                _trim = FileOptionValues.IsOn(options, "TRIM", _trim);
                var writesByteOrderMark = FileOptionValues.IsOn(options, "BOM", true);
                FileOptionValues.IsOn(options, "TRUNCATE_STRING", false);
                FileOptionValues.IsOn(options, "SKIP_ERROR", false);

                if (options.TryGetValue("FORMAT", out var format) && format.Trim().ToUpperInvariant() is not ("FIXED" or "DELIMITED" or "CSV"))
                    throw FileOptionValues.Refused("FORMAT", format, "DELIMITED or FIXED");

                if (options.TryGetValue("FORMAT", out var fmt) && fmt.ToUpperInvariant() == "FIXED")
                {
                    if (templateSchema == null)
                        throw new ExecutionException("TEMPLATE table required for FORMAT='FIXED'.");

                    _fixedColumns = new List<FixedWidthColumn>();
                    int currentStart = 0;
                    foreach (var col in templateSchema)
                    {
                        int? width = GetWidthFromColumn(col);
                        if (!width.HasValue)
                            throw new ExecutionException($"Width not defined for fixed-width column '{col.ColumnName}'. Use VARCHAR(N), CHAR(N), INT(N), or /* @width: N */.");

                        _fixedColumns.Add(new FixedWidthColumn
                        {
                            Name = col.ColumnName,
                            Start = currentStart,
                            Length = width.Value,
                            DeclaredDigits = GetIntegerDeclaredDigits(col),
                            Sign = GetSignConstraint(col)
                        });
                        currentStart += width.Value;
                    }
                }

                // GitHub #165: BOM=OFF writes UTF-8, UTF-16 and UTF-32 without a byte order mark, for
                // strict readers that would otherwise see it in the first header name. The default
                // stays ON. Reading is unchanged: a byte order mark is still recognized and skipped.
                if (!writesByteOrderMark)
                {
                    _encoding = WithoutByteOrderMark(_encoding);
                }
            }

            _encryption = new EncryptionOptions(options, context);

            var cleanPath = filePath.Trim('\'', '\"', ' ', '\t', '\r', '\n');
            if (context == null)
                throw new ArgumentNullException(nameof(context), "An execution context is required for path resolution and Zero-Trust path validation.");

            var resolvedPath = context.ResolvePath(cleanPath);
            _givenPath = resolvedPath;
            _filePath = _encryption.NameFor(resolvedPath, _compress);

            // Security Hardening: Defense in depth
            context.SecurityService.ValidatePath(_filePath);
            context.SecurityService.ValidateFileType(_filePath, context.AllowUnknownFileTypes);
        }

        /// <summary>
        /// Returns the physical character width for a column in a FORMAT=FIXED layout.
        /// Resolution order:
        ///   1. /* @width: N */ metadata tag — taken as-is (physical chars).
        ///   2. Integer types with precision — INT(N), BIGINT(N), SMALLINT(N), TINYINT(N),
        ///      INTEGER(N): returns N+1 (N digit characters + 1 sign character).
        ///   3. Any other type with parenthesised length — VARCHAR(N), CHAR(N), DECIMAL(p,s),
        ///      etc.: returns the first number in the parentheses as-is.
        /// </summary>
        private static int? GetWidthFromColumn(ColumnDefinition col)
        {
            // Priority 1: explicit @width tag
            if (col.Metadata.TryGetValue("width", out var wStr) && int.TryParse(wStr, out var w))
                return w;

            var match = Regex.Match(col.DataType, @"^(\w+)(?:\((\d+)(?:,(\d+|[+-]))?\))?$",
                RegexOptions.IgnoreCase);
            if (!match.Success) return null;

            var baseType = match.Groups[1].Value;
            int prec = 0;
            var hasPrec = match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out prec);

            // Priority 2: integer type with declared digit count.
            // Physical width = digits + 1 sign slot, except INT(N,+) which is positive-only and
            // therefore needs no sign column. INT(N,-) still needs the slot to hold the '-'.
            if (IsIntegerType(baseType) && hasPrec)
                return GetSignConstraint(col) == IntegerSign.PositiveOnly ? prec : prec + 1;

            // Priority 3: any other sized type — use the length as-is
            if (hasPrec)
                return prec;

            return null;
        }

        /// <summary>
        /// If the column is an integer type declared with a precision (e.g. INT(5) or INT(5,+)),
        /// returns that precision (the digit count). Returns null for all other types.
        /// </summary>
        private static int? GetIntegerDeclaredDigits(ColumnDefinition col)
        {
            var match = Regex.Match(col.DataType, @"^(\w+)\((\d+)(?:,[+-])?\)$", RegexOptions.IgnoreCase);
            if (match.Success && IsIntegerType(match.Groups[1].Value)
                && int.TryParse(match.Groups[2].Value, out var digits))
                return digits;
            return null;
        }

        /// <summary>
        /// Reads the optional sign constraint from an integer declaration: <c>INT(5,+)</c> accepts
        /// only positive values, <c>INT(5,-)</c> only negative ones, and a bare <c>INT(5)</c>
        /// accepts either.
        /// </summary>
        private static IntegerSign GetSignConstraint(ColumnDefinition col)
        {
            var match = Regex.Match(col.DataType, @"^(\w+)\(\d+,([+-])\)$", RegexOptions.IgnoreCase);
            if (!match.Success || !IsIntegerType(match.Groups[1].Value)) return IntegerSign.Any;
            return match.Groups[2].Value == "+" ? IntegerSign.PositiveOnly : IntegerSign.NegativeOnly;
        }

        private static readonly HashSet<string> _integerTypeNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "INT", "INTEGER", "BIGINT", "SMALLINT", "TINYINT"
        };

        private static bool IsIntegerType(string typeName) => _integerTypeNames.Contains(typeName);

        /// <summary>
        /// Parses the raw NULL_AS option value into an array of resolved sentinel strings.
        /// Supports a single token (<c>NULL_AS='EMPTY'</c>) and a bracket-delimited list
        /// (<c>NULL_AS=['NULL','EMPTY']</c>). Each token is resolved through the standard
        /// keyword aliases before being stored:
        /// <list type="bullet">
        ///   <item><c>EMPTY</c> → <c>""</c> (empty string)</item>
        ///   <item><c>BACKSLASH_N</c> → <c>\n</c> (the two-char literal backslash-n)</item>
        ///   <item><c>NULL</c> → <c>"NULL"</c> (the word NULL)</item>
        ///   <item>Any other value → used verbatim</item>
        /// </list>
        /// The first element in the returned array is used as the write-side sentinel.
        /// </summary>
        private static string[] ParseNullAsValues(string raw)
        {
            var trimmed = raw.Trim();

            // Bracket-list syntax: ['NULL','EMPTY'] or [NULL, EMPTY]
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                var inner = trimmed.Substring(1, trimmed.Length - 2);
                var tokens = inner.Split(',');
                return tokens
                    .Select(t => ResolveNullAsSentinel(t.Trim().Trim('\'', '"')))
                    .Where(v => v != null)
                    .ToArray()!;
            }

            // Single token
            var single = ResolveNullAsSentinel(trimmed.Trim('\'', '"'));
            return single != null ? new[] { single } : Array.Empty<string>();
        }

        private static string? ResolveNullAsSentinel(string token) =>
            token.ToUpperInvariant() switch
            {
                "EMPTY" => "",
                "BACKSLASH_N" => "\\n",
                "NULL" => "NULL",
                "" => null,   // skip truly empty tokens (e.g. trailing comma)
                _ => token
            };

        /// <summary>
        /// Returns true when <paramref name="val"/> matches any of the configured null sentinels.
        /// An empty-string sentinel matches both an empty string and a whitespace-only value that
        /// has already been trimmed to empty.
        /// </summary>
        private static bool IsNullSentinel(string val, string[] sentinels)
        {
            foreach (var s in sentinels)
            {
                if (s == "" && string.IsNullOrEmpty(val)) return true;
                if (val.Equals(s, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }


        private string[] SplitFixedWidthLine(string line)
        {
            if (_fixedColumns == null) return Array.Empty<string>();
            var result = new string[_fixedColumns.Count];
            for (int i = 0; i < _fixedColumns.Count; i++)
            {
                var col = _fixedColumns[i];
                if (col.Start >= line.Length)
                {
                    result[i] = "";
                    continue;
                }
                int len = Math.Min(col.Length, line.Length - col.Start);
                var val = line.Substring(col.Start, len);
                result[i] = _trim ? val.Trim() : val;
            }
            return result;
        }

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        private string[] SplitLine(string line)
        {
            if (_textQualifier == null && !_escapeChar.HasValue)
                return line.Split(_delimiter);

            char q = _textQualifier ?? '"';
            var fields = new List<string>();
            var sb = new System.Text.StringBuilder();
            int i = 0;

            while (i < line.Length)
            {
                char c = line[i];

                if (_escapeChar.HasValue && c == _escapeChar.Value && i + 1 < line.Length)
                {
                    sb.Append(line[i + 1]);
                    i += 2;
                    continue;
                }

                // COMPAT_BREAK: 0.25 — TRIM = OFF lost the spaces at the start of a field (#636). Those before a quote are not part of it.
                if (char.IsWhiteSpace(c) && c != _delimiter && sb.Length == 0)
                {
                    var start = i;
                    while (i < line.Length && char.IsWhiteSpace(line[i]) && line[i] != _delimiter) i++;
                    if (!_trim && !(_textQualifier.HasValue && i < line.Length && line[i] == q)) sb.Append(line, start, i - start);
                    continue;
                }

                // Inside a field, a quote is an ordinary character: 5" pipe.
                if (_textQualifier.HasValue && c == q && sb.Length == 0)
                {
                    i++;
                    while (i < line.Length)
                    {
                        char qc = line[i];
                        if (_escapeChar.HasValue && qc == _escapeChar.Value && i + 1 < line.Length)
                        {
                            sb.Append(line[i + 1]);
                            i += 2;
                            continue;
                        }

                        if (qc == q)
                        {
                            if (i + 1 < line.Length && line[i + 1] == q)
                            {
                                sb.Append(q);
                                i += 2;
                            }
                            else
                            {
                                i++;
                                break;
                            }
                        }
                        else
                        {
                            sb.Append(qc);
                            i++;
                        }
                    }
                    while (i < line.Length && line[i] != _delimiter) i++;
                }
                else if (c == _delimiter)
                {
                    fields.Add(sb.ToString());
                    sb.Clear();
                    i++;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            fields.Add(sb.ToString());
            return fields.ToArray();
        }

        /// <summary>Without quotes, these characters would start a new row in the file (#446).</summary>
        private void RequireOneRow(string value)
        {
            if (value.Contains('\n') || value.Contains('\r') || value.Contains(_rowDelimiter, StringComparison.Ordinal))
                throw new ExecutionException("A value has a line break or a ROW_DELIMITER, which a file without a TEXT_QUALIFIER, or with a fixed width, cannot hold.");
        }

        private string FormatField(string value)
        {
            if (_escapeChar is { } escape && value.Contains(escape))
                value = value.Replace(escape.ToString(), new string(escape, 2));

            if (_textQualifier == null)
            {
                RequireOneRow(value);
                if (_escapeChar != null) return value.Replace(_delimiter.ToString(), $"{_escapeChar}{_delimiter}");
                return value.Contains(_delimiter)
                    ? throw new ExecutionException($"A value has the delimiter '{_delimiter}', which a file without a TEXT_QUALIFIER or ESCAPE_CHAR cannot hold.")
                    : value;
            }

            char q = _textQualifier.Value;
            bool needsQuoting = value.Contains(_delimiter) || value.Contains(q) || value.Contains('\n') || value.Contains('\r')
                || value.Contains(_rowDelimiter, StringComparison.Ordinal);

            if (!needsQuoting) return value;

            string escaped = value.Replace(q.ToString(), new string(q, 2));
            return $"{q}{escaped}{q}";
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            // #181: a missing file or a directory is an error, not zero rows.
            FileSourceAcquisition.EnsureExists(ReadPath);

            ValidateFileAccess();

            using var stream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
            using var reader = new StreamReader(stream, _encoding);
            var recordReader = OpenRecordReader(reader);

            for (int i = 0; i < _startAtRows; i++)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                await recordReader.SkipLineAsync(effectiveCancellationToken);
            }

            string? headerLine = null;
            if (_headerFile != null)
            {
                if (_headerIsFile)
                {
                    FileConnectorPathHelper.AuthorizeRead(_context, _headerFile);
                    headerLine = (await System.IO.File.ReadAllTextAsync(_headerFile, effectiveCancellationToken)).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                }
                else
                {
                    headerLine = _headerFile;
                }

                if (_hasHeader) await recordReader.ReadRecordAsync(effectiveCancellationToken);
            }
            else
            {
                headerLine = await recordReader.ReadRecordAsync(effectiveCancellationToken);
            }

            if (string.IsNullOrWhiteSpace(headerLine))
            {
                // #181: an empty file has no columns of its own. A template still names them.
                if (_templateSchema != null)
                {
                    var templated = new DataTable();
                    templated.SetColumns(_templateSchema.Select(c => c.ColumnName).ToList());
                    yield return templated;
                }
                yield break;
            }

            var headers = _fixedColumns != null ? SplitFixedWidthLine(headerLine) : SplitLine(headerLine);
            var actualHeaders = new List<string>();
            var sourceMapping = new List<int>();
            var sourceColumnCount = headers.Length;

            if (_templateSchema != null && (_mapByHeaderName || _ignoreExtraColumns || _nullMissingColumns || _strictSchema))
            {
                var expectedCols = _templateSchema.Select(c => c.ColumnName).ToList();
                var csvCols = _hasHeader
                    ? headers.Select(h => h.Trim()).ToList()
                    : Enumerable.Range(1, headers.Length).Select(i => GeneratedColumns.Name(i)).ToList();
                if (_hasHeader) GeneratedColumns.FillBlanks(csvCols, "Col");
                sourceColumnCount = csvCols.Count;

                if (_mapByHeaderName && _hasHeader)
                {
                    EnsureUniqueHeaders(csvCols, "Flat file");

                    var usedCsvIndices = new HashSet<int>();
                    for (int i = 0; i < expectedCols.Count; i++)
                    {
                        var expectedName = expectedCols[i];
                        int csvIndex = csvCols.FindIndex(h => h.Equals(expectedName, StringComparison.OrdinalIgnoreCase));
                        if (csvIndex >= 0)
                        {
                            actualHeaders.Add(expectedCols[i]);
                            sourceMapping.Add(csvIndex);
                            usedCsvIndices.Add(csvIndex);
                        }
                        else
                        {
                            if (_nullMissingColumns)
                            {
                                actualHeaders.Add(expectedCols[i]);
                                sourceMapping.Add(-1);
                            }
                            else if (_strictSchema)
                            {
                                throw new ExecutionException($"Required column '{expectedName}' is missing from the flat file header.");
                            }
                        }
                    }

                    for (int j = 0; j < csvCols.Count; j++)
                    {
                        if (!usedCsvIndices.Contains(j))
                        {
                            if (!_ignoreExtraColumns)
                            {
                                if (_strictSchema)
                                {
                                    throw new ExecutionException($"Flat file contains extra column '{csvCols[j]}' that is not in the expected template schema.");
                                }
                                else
                                {
                                    actualHeaders.Add(csvCols[j]);
                                    sourceMapping.Add(j);
                                }
                            }
                        }
                    }
                }
                else
                {
                    int maxCols = Math.Max(expectedCols.Count, csvCols.Count);
                    for (int i = 0; i < maxCols; i++)
                    {
                        if (i < expectedCols.Count && i < csvCols.Count)
                        {
                            actualHeaders.Add(expectedCols[i]);
                            sourceMapping.Add(i);
                        }
                        else if (i < expectedCols.Count)
                        {
                            if (_nullMissingColumns)
                            {
                                actualHeaders.Add(expectedCols[i]);
                                sourceMapping.Add(-1);
                            }
                            else if (_strictSchema)
                            {
                                throw new ExecutionException($"Flat file contains fewer columns ({csvCols.Count}) than expected ({expectedCols.Count}).");
                            }
                        }
                        else
                        {
                            if (!_ignoreExtraColumns)
                            {
                                if (_strictSchema)
                                {
                                    throw new ExecutionException($"Flat file contains more columns ({csvCols.Count}) than expected ({expectedCols.Count}).");
                                }
                                else
                                {
                                    actualHeaders.Add(csvCols[i]);
                                    sourceMapping.Add(i);
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                if (_hasHeader)
                {
                    actualHeaders = headers.Select(h => h.Trim()).ToList();
                }
                else
                {
                    actualHeaders = _fixedColumns != null
                        ? _fixedColumns.Select(c => c.Name).ToList()
                        : Enumerable.Range(1, headers.Length).Select(i => GeneratedColumns.Name(i)).ToList();
                }
                sourceMapping = Enumerable.Range(0, actualHeaders.Count).ToList();
            }

            var currentBatch = new DataTable();
            var schema = _templateSchema != null || _fixedColumns != null ? new TableSchema(actualHeaders)
                : _hasHeader ? GeneratedColumns.FillBlanks(actualHeaders, "Col")
                : GeneratedColumns.Headerless(actualHeaders, "Col");
            currentBatch.Schema = schema.CopyColumns();
            long targetBytes = _context?.EffectiveBatchTargetBytes ?? ETL_SQL.Core.Spill.SpillFanOut.DefaultTargetBatchBytes;
            long currentBatchBytes = 0;
            var ignoredExtraColumnCount = Math.Max(0, sourceColumnCount - sourceMapping.Where(i => i >= 0).Distinct().Count());
            var nullFilledMissingColumnCount = sourceMapping.Count(i => i < 0);
            var emitResilienceDiagnostics = ignoredExtraColumnCount > 0 || nullFilledMissingColumnCount > 0;
            var affectedRowCount = 0;
            var yieldedAny = false;

            if (!_hasHeader)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                var headerRow = CreateRow(headers, currentBatch, sourceMapping);
                await currentBatch.AddRowAsync(headerRow);
                currentBatchBytes += headerRow.EstimateHeapBytes();
                affectedRowCount++;
                if (currentBatch.Rows.Count >= batchSize || (targetBytes > 0 && currentBatchBytes >= targetBytes))
                {
                    yieldedAny = true;
                    yield return currentBatch;
                    currentBatch = new DataTable();
                    currentBatch.Schema = schema.CopyColumns();
                    currentBatchBytes = 0;
                }
            }

            int totalRowsRead = 0;

            var lineQueue = new Queue<string>();
            string? line;
            while ((line = await recordReader.ReadRecordAsync(effectiveCancellationToken)) != null)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                lineQueue.Enqueue(line);
                if (lineQueue.Count > _endAtRows + (_countAtEndPattern != null ? 1 : 0))
                {
                    var dataLine = lineQueue.Dequeue();
                    await ProcessDataLine(dataLine, currentBatch, actualHeaders, sourceMapping, effectiveCancellationToken);
                    if (currentBatch.Rows.Count > 0)
                        currentBatchBytes += currentBatch.Rows[^1].EstimateHeapBytes();
                    totalRowsRead++;
                    affectedRowCount++;

                    if (currentBatch.Rows.Count >= batchSize || (targetBytes > 0 && currentBatchBytes >= targetBytes))
                    {
                        yieldedAny = true;
                        yield return currentBatch;
                        currentBatch = new DataTable();
                        currentBatch.Schema = schema.CopyColumns();
                        currentBatchBytes = 0;
                    }
                }
            }

            if (_countAtEndPattern != null && lineQueue.Count > _endAtRows)
            {
                var countLine = lineQueue.Dequeue();
                ValidateFooterCount(countLine, totalRowsRead);
            }

            // #181: a header-only file is a valid empty source. Its one empty batch carries the
            // header, so SELECT * keeps the columns.
            if (currentBatch.Rows.Count > 0 || !yieldedAny)
                yield return currentBatch;

            if (emitResilienceDiagnostics)
            {
                _logger?.Info(
                    "FLATFILE schema resilience applied: ignored extra columns={IgnoredExtraColumns}; null-filled missing columns={NullFilledMissingColumns}; affected rows={AffectedRows}.",
                    ignoredExtraColumnCount,
                    nullFilledMissingColumnCount,
                    affectedRowCount);
            }
        }

        private static void EnsureUniqueHeaders(IReadOnlyList<string> headers, string sourceDescription)
        {
            var duplicate = headers
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .GroupBy(h => h, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1);

            if (duplicate != null)
            {
                throw new ExecutionException($"{sourceDescription} header contains duplicate column '{duplicate.Key}'. MAP_BY_HEADER_NAME requires unique source headers.");
            }
        }

        /// <summary>Whether the file ends without a row delimiter, so that an appended row would continue its last row.</summary>
        private bool LastRowIsOpen(string path)
        {
            using var file = System.IO.File.OpenRead(path);
            if (file.Length <= _encoding.GetPreamble().Length) return false;

            string[] endings = _rowDelimiter is "\n" or "\r\n" or "\r" ? ["\n", "\r"] : [_rowDelimiter];
            return !endings.Any(ending =>
            {
                var expected = _encoding.GetBytes(ending);
                if (file.Length < expected.Length) return false;
                var actual = new byte[expected.Length];
                file.Seek(-expected.Length, SeekOrigin.End);
                file.ReadExactly(actual);
                return actual.AsSpan().SequenceEqual(expected);
            });
        }

        private RecordReader OpenRecordReader(StreamReader reader) =>
            new(reader, _rowDelimiter, _delimiter, _fixedColumns == null ? _textQualifier : null, _escapeChar);

        /// <summary>Reads one row at a time. A row delimiter inside a quoted field belongs to the field (#446).</summary>
        private sealed class RecordReader(StreamReader reader, string rowDelimiter, char delimiter, char? qualifier, char? escape)
        {
            /// <summary>Without a limit, a quote that never closes would read the rest of the file into memory.</summary>
            private const int MaxQuotedRecordLength = 16 * 1024 * 1024;

            private enum Place { FieldStart, Field, Quoted, AfterQuoted }

            private readonly bool _endsAtNewLine = rowDelimiter is "\n" or "\r\n" or "\r";
            private readonly char[] _buffer = new char[16 * 1024];
            private readonly StringBuilder _line = new();
            private int _position;
            private int _length;
            private string _ending = "";
            private long _linesRead;

            /// <summary>Reads one line of the file as it is. Quotes have no meaning in the lines above the header.</summary>
            public async Task SkipLineAsync(CancellationToken cancellationToken) => await ReadLineAsync(cancellationToken);

            public async Task<string?> ReadRecordAsync(CancellationToken cancellationToken = default)
            {
                var line = await ReadLineAsync(cancellationToken);
                if (line == null || qualifier == null || !line.Contains(qualifier.Value)) return line;

                var place = Follow(line, Place.FieldStart);
                if (place != Place.Quoted) return line;

                var firstLine = _linesRead;
                var record = new StringBuilder(line);
                while (place == Place.Quoted)
                {
                    record.Append(_ending);
                    line = await ReadLineAsync(cancellationToken);
                    if (line == null)
                        throw new ExecutionException($"The quoted field that starts in the row on line {firstLine} never closes. {Advice}");
                    record.Append(line);
                    if (record.Length > MaxQuotedRecordLength)
                        throw new ExecutionException(
                            $"The quoted field that starts in the row on line {firstLine} does not close within {MaxQuotedRecordLength} characters. {Advice}");
                    place = Follow(line, place);
                }
                return record.ToString();
            }

            private const string Advice = "Correct the file, or set TEXT_QUALIFIER if this character is not a quote.";

            /// <summary>Follows the quotes of a line in the way that <see cref="SplitLine"/> reads them.</summary>
            private Place Follow(string line, Place place)
            {
                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (place != Place.AfterQuoted && c == escape && i + 1 < line.Length)
                    {
                        i++;
                        if (place == Place.FieldStart) place = Place.Field;
                    }
                    else if (place == Place.Quoted)
                    {
                        if (c != qualifier) continue;
                        if (i + 1 < line.Length && line[i + 1] == qualifier) i++;
                        else place = Place.AfterQuoted;
                    }
                    else if (c == delimiter) place = Place.FieldStart;
                    else if (place == Place.FieldStart && !char.IsWhiteSpace(c))
                        place = c == qualifier ? Place.Quoted : Place.Field;
                }
                return place;
            }

            private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
            {
                _line.Clear();
                _ending = "";
                int matched = 0;

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_position >= _length && !await FillAsync(cancellationToken))
                    {
                        if (_line.Length == 0) return null;
                        _linesRead++;
                        return _line.ToString();
                    }

                    if (_endsAtNewLine)
                    {
                        int found = _buffer.AsSpan(_position, _length - _position).IndexOfAny('\r', '\n');
                        if (found < 0)
                        {
                            _line.Append(_buffer, _position, _length - _position);
                            _position = _length;
                            continue;
                        }

                        var line = _line.Length == 0
                            ? new string(_buffer, _position, found)
                            : _line.Append(_buffer, _position, found).ToString();
                        _position += found;
                        _ending = _buffer[_position++] == '\n' ? "\n" : "\r";
                        if (_ending == "\r" && (_position < _length || await FillAsync(cancellationToken)) && _buffer[_position] == '\n')
                        {
                            _position++;
                            _ending = "\r\n";
                        }
                        _linesRead++;
                        return line;
                    }

                    while (_position < _length)
                    {
                        char c = _buffer[_position++];
                        _line.Append(c);

                        if (c == rowDelimiter[matched])
                        {
                            matched++;
                            if (matched == rowDelimiter.Length)
                            {
                                _line.Length -= rowDelimiter.Length;
                                _ending = rowDelimiter;
                                _linesRead++;
                                return _line.ToString();
                            }
                        }
                        else
                        {
                            matched = c == rowDelimiter[0] ? 1 : 0;
                        }
                    }
                }
            }

            private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
            {
                _position = 0;
                _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken);
                return _length > 0;
            }
        }

        private async Task ProcessDataLine(
            string line,
            DataTable batch,
            List<string> actualHeaders,
            List<int> sourceMapping,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = _fixedColumns != null ? SplitFixedWidthLine(line) : SplitLine(line);
            await batch.AddRowAsync(CreateRow(values, batch, sourceMapping));
        }

        private Row CreateRow(string[] values, DataTable batch, List<int> sourceMapping)
        {
            var row = batch.NewRow();
            var columnNames = batch.ColumnNames;
            for (int i = 0; i < columnNames.Count; i++)
            {
                int srcIdx = i < sourceMapping.Count ? sourceMapping[i] : i;
                if (srcIdx < 0 || srcIdx >= values.Length)
                {
                    row[i] = null;
                }
                else
                {
                    string val = _trim ? values[srcIdx].Trim() : values[srcIdx];

                    // A blank field is an absent value, not an empty string. A flat file has no way
                    // to write NULL, so a NULL written out arrives back as an empty field; reading
                    // it as "" made the round trip lossy in a way nothing reported — IS NULL stopped
                    // finding the row, while the value still failed conversion to any numeric
                    // column. Matches the load side, which applies T-SQL's KEEPNULLS by default.
                    // NULL_AS still adds explicit sentinels on top of this.
                    if (string.IsNullOrWhiteSpace(val)
                        || (_nullAsValues != null && IsNullSentinel(val, _nullAsValues)))
                    {
                        row[i] = null;
                    }
                    else
                    {
                        if (_dateFormat != null && DateTime.TryParseExact(val, _dateFormat, _culture, DateTimeStyles.None, out var dt))
                        {
                            row[i] = dt;
                        }
                        else
                        {
                            // COMPAT_BREAK: 0.25 — 12,50 stayed as it was, and 1.234 of a German file was cast to 1.234 (#735)
                            row[i] = _cultureText?.Read(val) ?? val;
                        }
                    }
                }
            }
            return row;
        }

        private void ValidateFooterCount(string footerLine, int actualCount)
        {
            if (string.IsNullOrEmpty(_countAtEndPattern)) return;
            var pattern = _countAtEndPattern.Replace("COUNT", "(\\d+)");
            var match = Regex.Match(footerLine, pattern);
            // COMPAT_BREAK: 0.24 — a last row without a count was dropped without a message (#448).
            if (!match.Success)
                throw new ExecutionException($"The last line of the file does not have the form of COUNT_AT_END '{_countAtEndPattern}'.");
            else
            {
                if (int.TryParse(match.Groups[1].Value, out var expected) && expected != actualCount)
                {
                    _logger?.WriteLine($"[WARNING] CSV Count Mismatch! Expected: {expected}, Actual: {actualCount}", ConsoleColor.Yellow);
                }
            }
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            // Security Hardening: local write guardrail + enterprise policy re-check at the boundary.
            ETL_SQL.Core.Common.FileConnectorPathHelper.AuthorizeWrite(_context, _filePath);

            string tempFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
            string? publicationFile = null;
            string? zippedTemp = null;

            try
            {
                bool appendToExisting = append && System.IO.File.Exists(ReadPath);
                // Rows for a file with a header go under its own columns, whatever order they arrive in (#358).
                var header = appendToExisting && _fixedColumns == null && (_hasHeader || _headerFile != null)
                    ? (await GetColumnsAsync(effectiveCancellationToken)).ToList() : [];
                if (appendToExisting)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    if (!_compress && !_encryption.Enabled)
                    {
                        System.IO.File.Copy(ReadPath, tempFile, true);
                    }
                    else
                    {
                        // A compressed or encrypted file is staged as its plain content, so the new
                        // rows are appended to the existing rows and the whole file is re-packed.
                        // Copying nothing here published a file holding only the new batch.
                        await using var existing = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
                        await using var staged = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None);
                        await existing.CopyToAsync(staged, effectiveCancellationToken);
                    }
                }

                long totalRows = 0;
                var lastRowIsOpen = appendToExisting && LastRowIsOpen(tempFile);
                using (var writer = new StreamWriter(tempFile, appendToExisting, _encoding))
                {
                    if (_writesRowDelimiter) writer.NewLine = _rowDelimiter;
                    if (lastRowIsOpen) await writer.WriteLineAsync().ConfigureAwait(false);
                    bool headersWritten = appendToExisting && new System.IO.FileInfo(tempFile).Length > 0;
                    await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        if (!headersWritten && batch.ColumnNames.Count > 0)
                        {
                            if (_headerIsFile && _headerFile != null)
                            {
                                FileConnectorPathHelper.AuthorizeRead(_context, _headerFile);
                                await writer.WriteLineAsync(
                                    await System.IO.File.ReadAllTextAsync(_headerFile, effectiveCancellationToken).ConfigureAwait(false))
                                    .ConfigureAwait(false);
                            }
                            else if (_hasHeader)
                            {
                                string headerLine;
                                if (_fixedColumns != null)
                                {
                                    var sb = new System.Text.StringBuilder();
                                    foreach (var col in _fixedColumns)
                                    {
                                        var name = col.Name;
                                        sb.Append(name.Length >= col.Length
                                            ? name[..col.Length]
                                            : name.PadRight(col.Length));
                                    }
                                    headerLine = sb.ToString();
                                }
                                else
                                {
                                    headerLine = string.Join(_delimiter.ToString(), batch.ColumnNames.Select(n => FormatField(n)));
                                }
                                await writer.WriteLineAsync(headerLine.AsMemory(), effectiveCancellationToken).ConfigureAwait(false);
                            }
                            headersWritten = true;
                        }

                        var unknown = header.Count == 0 ? null
                            : batch.ColumnNames.FirstOrDefault(name => !header.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase));
                        if (unknown != null)
                            throw new ExecutionException($"Cannot append to this file: its header has no column '{unknown}'.");
                        IReadOnlyList<string?> fields = header.Count == 0 ? (IReadOnlyList<string?>)batch.ColumnNames
                            : header.Select(column => batch.ColumnNames.FirstOrDefault(name => name.Trim().Equals(column, StringComparison.OrdinalIgnoreCase))).ToList();

                        var truncateEnabled = IsTruncateStringEnabled();
                        var skipErrorEnabled = IsSkipErrorEnabled();
                        var errors = new List<string>();
                        int rowNum = 0;

                        foreach (var row in batch.Rows)
                        {
                            effectiveCancellationToken.ThrowIfCancellationRequested();
                            rowNum++;
                            string line;
                            if (_fixedColumns != null)
                            {
                                // Fixed-width: pad/truncate each field to its declared column width, no delimiter
                                var sb = new System.Text.StringBuilder();
                                foreach (var col in _fixedColumns)
                                {
                                    var raw = FormatCell(row[col.Name]);
                                    RequireOneRow(raw);

                                    // A sign constraint is a domain rule, not a width rule, so it is
                                    // checked before overflow: INT(N,+) rejects negatives outright
                                    // rather than silently truncating the '-' away.
                                    if (col.Sign != IntegerSign.Any && raw.Length > 0)
                                    {
                                        var isNegative = raw.TrimStart().StartsWith('-');
                                        var violates = col.Sign == IntegerSign.PositiveOnly ? isNegative : !isNegative;
                                        if (violates)
                                        {
                                            var expected = col.Sign == IntegerSign.PositiveOnly ? "positive" : "negative";
                                            var declared = col.Sign == IntegerSign.PositiveOnly ? "+" : "-";
                                            var signErr = $"Row {rowNum}: Column '{col.Name}' value '{raw}' violates the declared " +
                                                          $"INT({col.DeclaredDigits?.ToString() ?? "N"},{declared}) sign constraint ({expected} values only)";
                                            if (skipErrorEnabled) { raw = ""; }
                                            else { errors.Add(signErr); }
                                        }
                                    }

                                    // For integer columns declared as INT(N): overflow is defined by
                                    // digit count (sign excluded) vs DeclaredDigits, giving a
                                    // symmetric range of -(10^N - 1) to (10^N - 1).
                                    // For all other column types: compare raw string length to the
                                    // physical slot width as before.
                                    bool isOverflow = col.DeclaredDigits.HasValue
                                        ? (raw.TrimStart('-').Length > col.DeclaredDigits.Value)
                                        : (raw.Length > col.Length);

                                    if (isOverflow)
                                    {
                                        if (truncateEnabled)
                                        {
                                            // Truncate to the physical slot (preserves sign if present)
                                            raw = raw.Substring(0, col.Length);
                                        }
                                        else
                                        {
                                            string errMsg;
                                            if (col.DeclaredDigits.HasValue)
                                            {
                                                long maxVal = (long)Math.Pow(10, col.DeclaredDigits.Value) - 1;
                                                errMsg = $"Row {rowNum}: Column '{col.Name}' value '{raw}' exceeds the declared INT({col.DeclaredDigits.Value}) field width " +
                                                         $"(max {col.DeclaredDigits.Value} digits, range -{maxVal} to {maxVal})";
                                            }
                                            else
                                            {
                                                errMsg = $"Row {rowNum}: Column '{col.Name}' is trying to insert a string with length {raw.Length} into a {col.Length} character column (Value: '{raw}')";
                                            }
                                            if (skipErrorEnabled)
                                            {
                                                raw = ""; // skip that column (pad with spaces)
                                            }
                                            else
                                            {
                                                errors.Add(errMsg);
                                            }
                                        }
                                    }
                                    sb.Append(raw.Length >= col.Length
                                        ? raw[..col.Length]
                                        : raw.PadRight(col.Length));
                                }
                                line = sb.ToString();
                            }
                            else
                            {
                                var values = new List<string>();
                                foreach (var col in fields)
                                {
                                    var cellVal = col == null ? null : row[col];
                                    string fieldStr;
                                    if ((cellVal == null || cellVal == DBNull.Value) && _nullAsWriteValue != null)
                                        fieldStr = _nullAsWriteValue;
                                    else
                                        fieldStr = FormatCell(cellVal);
                                    values.Add(FormatField(fieldStr));
                                }
                                line = string.Join(_delimiter.ToString(), values);
                            }
                            await writer.WriteLineAsync(line.AsMemory(), effectiveCancellationToken).ConfigureAwait(false);
                            totalRows++;
                        }

                        if (errors.Count > 0)
                        {
                            throw new ExecutionException("Fixed-width file write validation failed:\n" + string.Join("\n", errors));
                        }
                    }

                    if (!string.IsNullOrEmpty(_countAtEndPattern))
                    {
                        await writer.WriteLineAsync(
                            _countAtEndPattern.Replace("COUNT", totalRows.ToString()).AsMemory(),
                            effectiveCancellationToken).ConfigureAwait(false);
                    }
                }

                string fileToEncrypt = tempFile;
                if (_compress)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    zippedTemp = ETL_SQL.Core.Common.FileConnectorPathHelper.GetWorkFilePath(_context, _filePath, _encryption.Enabled);
                    FileConnectorPathHelper.WriteZip(zippedTemp, tempFile, _filePath, _givenPath, ".csv", _encryption);
                    fileToEncrypt = zippedTemp;
                }

                if (_encryption.Enabled)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    publicationFile = ETL_SQL.Core.Common.FileConnectorPathHelper.GetStagingFilePath(_context, _filePath);
                    await _encryption.EncryptFileAsync(fileToEncrypt, publicationFile, effectiveCancellationToken, _filePath);
                    fileToEncrypt = publicationFile;
                }

                effectiveCancellationToken.ThrowIfCancellationRequested();
                ETL_SQL.Core.Common.FileConnectorPathHelper.PublishStagedFile(fileToEncrypt, _filePath);

                if (zippedTemp != null && System.IO.File.Exists(zippedTemp))
                {
                    TempFileHelper.SafeDelete(zippedTemp, _logger);
                }
                return new WriteResult(totalRows);
            }
            finally
            {
                TempFileHelper.SafeDelete(publicationFile, _logger);
                TempFileHelper.SafeDelete(zippedTemp, _logger);
                TempFileHelper.SafeDelete(tempFile, _logger);
            }
        }

        public Task<IEnumerable<string>> GetColumnsAsync() => GetColumnsAsync(CancellationToken.None);

        public async Task<IEnumerable<string>> GetColumnsAsync(CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            effectiveCancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.File.Exists(ReadPath)) return Enumerable.Empty<string>();

            ValidateFileAccess();

            try
            {
                string? headerLine = null;
                if (_headerFile != null)
                {
                    if (_headerIsFile)
                    {
                        FileConnectorPathHelper.AuthorizeRead(_context, _headerFile);
                        headerLine = (await System.IO.File.ReadAllTextAsync(_headerFile, effectiveCancellationToken)).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    }
                    else
                        headerLine = _headerFile;
                }
                else
                {
                    using var stream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
                    using var reader = new StreamReader(stream, _encoding);
                    var recordReader = OpenRecordReader(reader);
                    for (int i = 0; i < _startAtRows; i++)
                    {
                        effectiveCancellationToken.ThrowIfCancellationRequested();
                        await recordReader.SkipLineAsync(effectiveCancellationToken);
                    }
                    headerLine = await recordReader.ReadRecordAsync(effectiveCancellationToken);
                }

                if (string.IsNullOrWhiteSpace(headerLine)) return Enumerable.Empty<string>();
                var headers = SplitLine(headerLine);
                if (_hasHeader) return HeaderNames(headers);
                return headers.Select((h, i) => GeneratedColumns.Name(i + 1));
            }
            catch (Exception ex) { _logger?.Debug("[FlatFileDataSource.GetColumnsAsync] Failed to read headers from '{FilePath}': {Message}", _filePath, ex.Message); return Enumerable.Empty<string>(); }
        }


        void IFileBackedDataSource.EnsureReadable()
        {
            FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureOpenable(ReadPath);
        }

        async Task<IReadOnlyList<string>?> IFileBackedDataSource.GetReadSchemaAsync(CancellationToken cancellationToken)
        {
            if (!System.IO.File.Exists(ReadPath)) return null;

            // The plain header is read directly. Templates, header files, fixed widths, header-less
            // files and custom row delimiters shape the columns at read time, so the reader decides.
            if (_templateSchema != null || _headerFile != null || _fixedColumns != null || !_hasHeader
                || _rowDelimiter is not ("\n" or "\r\n" or "\r"))
                return await FileSourceAcquisition.EmptyFileReadSchemaAsync(this, ReadPath, cancellationToken);

            FileConnectorPathHelper.AuthorizeRead(_context, ReadPath);
            FileSourceAcquisition.EnsureOpenable(ReadPath);
            ValidateFileAccess();
            using var stream = FileConnectorPathHelper.OpenReadStream(ReadPath, _encryption, _compress, givenPath: _givenPath);
            using var reader = new StreamReader(stream, _encoding);
            var recordReader = OpenRecordReader(reader);
            for (int i = 0; i < _startAtRows; i++)
                await recordReader.SkipLineAsync(cancellationToken);
            var headerLine = await recordReader.ReadRecordAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(headerLine)) return Array.Empty<string>();
            return HeaderNames(SplitLine(headerLine));
        }

        private static IReadOnlyList<string> HeaderNames(IEnumerable<string> headers) =>
            GeneratedColumns.FillBlanks(headers.Select(h => h.Trim()).ToList(), "Col").ColumnNames;

        private void ValidateFileAccess()
        {
            if (_hasValidatedAccess) return;
            _hasValidatedAccess = true;
            if (_context != null)
            {
                CryptoUtils.ValidateFileAccess(ReadPath, _options, _context);
            }
        }

        public async Task TruncateAsync()
        {
            // Security Hardening: Block truncating script files
            _context?.SecurityService.ValidateWriteAccess(_filePath);

            if (!System.IO.File.Exists(ReadPath)) return;

            // COMPAT_BREAK: 0.24 — TRUNCATE used to delete the file.
            // #181: a truncated file is an empty table, not a missing one, because reading a missing
            // file is an error. Keep the header so the columns survive, and write through the normal
            // staged writer so encryption and compression stay intact.
            var header = new DataTable();
            if (_hasHeader && _headerFile == null)
                header.SetColumns((await GetColumnsAsync(CancellationToken.None)).ToList());
            static async IAsyncEnumerable<DataTable> One(DataTable batch) { yield return batch; await Task.CompletedTask; }
            await WriteBatches(One(header), append: false, CancellationToken.None);
        }

        private bool IsTruncateStringEnabled()
        {
            if (_options != null && _options.TryGetValue("TRUNCATE_STRING", out var tsStr))
            {
                return FileOptionValues.Switch(tsStr) == true;
            }
            return _context?.TruncateString ?? false;
        }

        private bool IsSkipErrorEnabled()
        {
            if (_options != null && _options.TryGetValue("SKIP_ERROR", out var seStr))
            {
                return FileOptionValues.Switch(seStr) == true;
            }
            return _context?.SkipError ?? false;
        }

        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
        }

        public async Task<string> GetVersionAsync() => await Task.FromResult("1.0.0");
        public HashSet<string> GetSupportedFunctions() => new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public IAsyncEnumerable<DataTable> ExecuteRawSql(string sql, IEnumerable<object?>? parameters = null) =>
            ExecuteRawSql(sql, parameters, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ExecuteRawSql(
            string sql,
            IEnumerable<object?>? parameters,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            FileNativeSql.EnsureWholeRead(sql, parameters, "FLATFILE");
            await foreach (var batch in ReadBatches(10000, cancellationToken).WithCancellation(cancellationToken))
                yield return batch;
        }

        public string ConnectionString => _filePath;
        public string Dialect => "FLATFILE";
        public bool SupportsSqlPushdown => false;
        public Task<IEnumerable<string>> GetTablesAsync() => Task.FromResult<IEnumerable<string>>(new[] { "FILE" });
        public Task<IEnumerable<string>> GetTablesAsync(CancellationToken cancellationToken)
        {
            EffectiveCancellationToken(cancellationToken).ThrowIfCancellationRequested();
            return GetTablesAsync();
        }
        public Task<IEnumerable<string>> GetViewsAsync() => Task.FromResult<IEnumerable<string>>(Enumerable.Empty<string>());
        public Task<IEnumerable<string>> GetViewsAsync(CancellationToken cancellationToken)
        {
            EffectiveCancellationToken(cancellationToken).ThrowIfCancellationRequested();
            return GetViewsAsync();
        }
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName) => GetColumnsAsync(tableName, CancellationToken.None);
        public Task<IEnumerable<string>> GetColumnsAsync(string tableName, CancellationToken cancellationToken) =>
            string.Equals(tableName, "FILE", StringComparison.OrdinalIgnoreCase)
                ? GetColumnsAsync(cancellationToken)
                : Task.FromResult(Enumerable.Empty<string>());

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
