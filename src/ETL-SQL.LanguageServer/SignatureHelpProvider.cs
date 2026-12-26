using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Data;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using TextDocumentSelector = OmniSharp.Extensions.LanguageServer.Protocol.Models.TextDocumentSelector;

namespace ETL_SQL.LSP
{
    /// <summary>
    /// Handles signature help requests. Shows parameter hints for built-in functions
    /// and connector options (e.g. inside CREATE CONNECTION ... WITH(...)).
    /// </summary>
    public class SignatureHelpProvider : ISignatureHelpHandler
    {
        private readonly IMetadataManager _metadata;
        private readonly DocumentStateStore _store;

        // Canonical signatures for every built-in function.
        private static readonly Dictionary<string, (string Label, string Doc, string[] Params)> _builtIns =
            new(StringComparer.OrdinalIgnoreCase)
        {
            // String
            { "UPPER",        ("UPPER(string)",                      "Converts a string to uppercase.",                             new[] { "string" }) },
            { "LOWER",        ("LOWER(string)",                      "Converts a string to lowercase.",                             new[] { "string" }) },
            { "LEN",          ("LEN(string)",                        "Returns the number of characters in a string.",               new[] { "string" }) },
            { "LENGTH",       ("LENGTH(string)",                     "Returns the number of characters in a string.",               new[] { "string" }) },
            { "TRIM",         ("TRIM(string)",                       "Removes leading and trailing spaces.",                        new[] { "string" }) },
            { "LTRIM",        ("LTRIM(string)",                      "Removes leading spaces.",                                     new[] { "string" }) },
            { "RTRIM",        ("RTRIM(string)",                      "Removes trailing spaces.",                                    new[] { "string" }) },
            { "REVERSE",      ("REVERSE(string)",                    "Reverses the characters in a string.",                        new[] { "string" }) },
            { "CONCAT",       ("CONCAT(string1, string2, ...)",      "Concatenates multiple strings.",                              new[] { "string1", "string2" }) },
            { "SUBSTRING",    ("SUBSTRING(string, start, length)",   "Returns a part of a string.",                                 new[] { "string", "start", "length" }) },
            { "SUBSTR",       ("SUBSTR(string, start, length)",      "Returns a part of a string.",                                 new[] { "string", "start", "length" }) },
            { "LEFT",         ("LEFT(string, length)",               "Returns the leftmost part of a string.",                     new[] { "string", "length" }) },
            { "RIGHT",        ("RIGHT(string, length)",              "Returns the rightmost part of a string.",                    new[] { "string", "length" }) },
            { "CHARINDEX",    ("CHARINDEX(substring, string)",       "Returns the position of a substring.",                       new[] { "substring", "string" }) },
            { "INSTR",        ("INSTR(string, substring)",           "Returns the position of a substring.",                       new[] { "string", "substring" }) },
            { "REPLACE",      ("REPLACE(string, old, new)",          "Replaces occurrences of a substring.",                       new[] { "string", "old", "new" }) },
            { "REMOVE_HIDDEN_CHARACTERS", ("REMOVE_HIDDEN_CHARACTERS(string [, char, ...])", "Replaces hidden whitespace chars (tab, newline, CR, NBSP, Unicode spaces) with a space and strips zero-width chars; pass specific chars to target only those.", new[] { "string", "char" }) },
            { "REMOVE_HTML_CHARACTERS", ("REMOVE_HTML_CHARACTERS(string)", "Decodes HTML entities (&nbsp;, &mdash;, &#8217;), normalizes smart/typographic Unicode (curly quotes, dashes, ellipsis, NBSP) to ASCII, and strips zero-width chars.", new[] { "string" }) },
            { "INITCAP",      ("INITCAP(string)",                    "Capitalizes the first letter of each word.",                  new[] { "string" }) },
            { "FORMAT",       ("FORMAT(value, format [, culture])",  "Returns a value formatted with the specified format.",        new[] { "value", "format", "culture" }) },
            { "STUFF",        ("STUFF(string, start, length, replacement)", "Deletes a substring and inserts a new one.",           new[] { "string", "start", "length", "replacement" }) },
            { "REPLICATE",    ("REPLICATE(string, count)",           "Repeats a string a specified number of times.",               new[] { "string", "count" }) },
            { "PATINDEX",     ("PATINDEX(pattern, string)",          "Returns the start position of a pattern.",                    new[] { "pattern", "string" }) },
            { "QUOTENAME",    ("QUOTENAME(string [, quote_char])",   "Returns a delimited identifier.",                             new[] { "string", "quote_char" }) },
            { "TRANSLATE",    ("TRANSLATE(string, from, to)",        "Replaces characters from a set with characters from another.",new[] { "string", "from", "to" }) },
            { "DATALENGTH",   ("DATALENGTH(value)",                  "Returns the number of bytes used to represent an expression.",new[] { "value" }) },
            { "ASCII",        ("ASCII(string)",                      "Returns the ASCII code of the first character.",              new[] { "string" }) },
            { "UNICODE",      ("UNICODE(string)",                    "Returns the Unicode code point of the first character.",      new[] { "string" }) },
            { "CHAR",         ("CHAR(int)",                          "Converts an ASCII code to its character equivalent.",         new[] { "int" }) },
            { "STR",          ("STR(float [, length [, decimal]])",  "Converts numeric data to a character string.",                new[] { "float", "length", "decimal" }) },
            { "STRING_SPLIT", ("STRING_SPLIT(string, separator)",    "Splits a string into a table of substrings.",                 new[] { "string", "separator" }) },
            { "TO_STR",       ("TO_STR(value)",                      "Converts a value to a string (alias for CAST AS STRING).",    new[] { "value" }) },
            { "TRY_CAST",     ("TRY_CAST(expr AS type)",             "Converts to a type, returning NULL on failure.",              new[] { "expr", "type" }) },
            { "LPAD",         ("LPAD(string, length [, pad_string])", "Pads the left side of a string with another string.",         new[] { "string", "length", "pad_string" }) },
            { "RPAD",         ("RPAD(string, length [, pad_string])", "Pads the right side of a string with another string.",        new[] { "string", "length", "pad_string" }) },
            { "REPEAT",       ("REPEAT(string, count)",              "Repeats a string a specified number of times (alias for REPLICATE).", new[] { "string", "count" }) },

            // Math
            { "ABS",          ("ABS(number)",                        "Returns the absolute value.",                                 new[] { "number" }) },
            { "ROUND",        ("ROUND(number, decimals)",            "Rounds to specified decimal places.",                         new[] { "number", "decimals" }) },
            { "CEILING",      ("CEILING(number)",                    "Returns the smallest integer >= the number.",                 new[] { "number" }) },
            { "FLOOR",        ("FLOOR(number)",                      "Returns the largest integer <= the number.",                  new[] { "number" }) },
            { "SQRT",         ("SQRT(number)",                       "Returns the square root.",                                    new[] { "number" }) },
            { "POWER",        ("POWER(base, exponent)",              "Returns base raised to exponent.",                            new[] { "base", "exponent" }) },
            { "CEIL", ("CEIL(number)", "Returns the smallest integer >= the number (alias for CEILING).", new[] { "number" }) },
            { "POW", ("POW(base, exponent)", "Returns base raised to exponent (alias for POWER).", new[] { "base", "exponent" }) },
            { "QUOTIENT", ("QUOTIENT(dividend, divisor)", "Returns the integer quotient of a division.", new[] { "dividend", "divisor" }) },
            { "TRUNCATE", ("TRUNCATE(number, decimals)", "Cuts a number to a number of decimal places, without rounding.", new[] { "number", "decimals" }) },
            { "HOUR", ("HOUR(date)", "Returns the hour of a date or time.", new[] { "date" }) },
            { "MINUTE", ("MINUTE(date)", "Returns the minute of a date or time.", new[] { "date" }) },
            { "SECOND", ("SECOND(date)", "Returns the second of a date or time.", new[] { "date" }) },
            { "DATETRUNC", ("DATETRUNC(part, date)", "Truncates a date to the specified date part (alias for DATE_TRUNC).", new[] { "part", "date" }) },
            { "RANDOM", ("RANDOM()", "Returns a random number from 0 up to 1.", Array.Empty<string>()) },
            { "RANDOM_INT", ("RANDOM_INT(min, max)", "Returns a random whole number from min to max.", new[] { "min", "max" }) },
            { "RANDOM_DECIMAL", ("RANDOM_DECIMAL(min, max)", "Returns a random decimal number from min to max.", new[] { "min", "max" }) },
            { "LISTAGG", ("LISTAGG(expression, separator)", "Joins the values of a group (alias for STRING_AGG).", new[] { "expression", "separator" }) },
            { "MEDIAN", ("MEDIAN(expression)", "Returns the middle value of a group.", new[] { "expression" }) },
            { "MOD",          ("MOD(dividend, divisor)",             "Returns the remainder of a division.",                        new[] { "dividend", "divisor" }) },
            { "SIN",          ("SIN(radians)",                       "Sine of the angle in radians.",                               new[] { "radians" }) },
            { "COS",          ("COS(radians)",                       "Cosine of the angle in radians.",                             new[] { "radians" }) },
            { "TAN",          ("TAN(radians)",                       "Tangent of the angle in radians.",                            new[] { "radians" }) },
            { "ASIN",         ("ASIN(float)",                        "Returns the arcsine in radians.",                             new[] { "float" }) },
            { "ACOS",         ("ACOS(float)",                        "Returns the arccosine in radians.",                           new[] { "float" }) },
            { "ATAN",         ("ATAN(float)",                        "Returns the arctangent in radians.",                          new[] { "float" }) },
            { "ATAN2",        ("ATAN2(y, x)",                        "Returns the angle between the x-axis and point (x,y).",       new[] { "y", "x" }) },
            { "SIGN",         ("SIGN(number)",                       "Returns 1 (positive), -1 (negative), or 0.",                  new[] { "number" }) },
            { "EXP",          ("EXP(n)",                             "Returns e raised to the power n.",                            new[] { "n" }) },
            { "LOG",          ("LOG(n)",                             "Returns the natural logarithm of n.",                         new[] { "n" }) },
            { "LN",           ("LN(n)",                              "Returns the natural logarithm of n.",                         new[] { "n" }) },
            { "BITAND",       ("BITAND(a, b)",                       "Performs a bitwise AND operation on two integers.",           new[] { "a", "b" }) },
            { "BITOR",        ("BITOR(a, b)",                        "Performs a bitwise OR operation on two integers.",            new[] { "a", "b" }) },
            { "BITXOR",       ("BITXOR(a, b)",                       "Performs a bitwise XOR operation on two integers.",           new[] { "a", "b" }) },
            { "BITNOT",       ("BITNOT(a)",                          "Performs a bitwise NOT operation on an integer.",             new[] { "a" }) },
            { "BITSHIFTLEFT", ("BITSHIFTLEFT(a, n)",                 "Performs a bitwise left shift on 'a' by 'n' bits.",           new[] { "a", "n" }) },
            { "BITSHIFTRIGHT",("BITSHIFTRIGHT(a, n)",                "Performs a bitwise right shift on 'a' by 'n' bits.",          new[] { "a", "n" }) },
            { "BIT_COUNT",    ("BIT_COUNT(a)",                       "Returns the number of set bits (popcount) in the integer.",   new[] { "a" }) },
            { "PI",           ("PI()",                               "Returns the value of PI.",                                    Array.Empty<string>()) },
            { "DEGREES",      ("DEGREES(radians)",                   "Converts radians to degrees.",                                new[] { "radians" }) },
            { "RADIANS",      ("RADIANS(degrees)",                   "Converts degrees to radians.",                                new[] { "degrees" }) },
            { "COT",          ("COT(number)",                        "Returns the cotangent of the angle in radians.",              new[] { "number" }) },

            // Date
            { "GETDATE",      ("GETDATE()",                          "Returns the current system date and time.",                   Array.Empty<string>()) },
            { "NOW",          ("NOW()",                              "Returns the current system date and time.",                   Array.Empty<string>()) },
            { "SYSDATE",      ("SYSDATE()",                          "Returns the current system date and time.",                   Array.Empty<string>()) },
            { "SYSDATETIME",  ("SYSDATETIME()",                      "Returns the current system date and time.",                   Array.Empty<string>()) },
            { "DATENAME",     ("DATENAME(part, date)",               "Returns a string representing the specified datepart.",       new[] { "part", "date" }) },
            { "DATEPART",     ("DATEPART(part, date)",               "Returns an integer representing the specified datepart.",     new[] { "part", "date" }) },
            { "DATEDIFF",     ("DATEDIFF(part, start, end)",         "Returns the count of boundaries crossed between two dates.",  new[] { "part", "start", "end" }) },
            { "DATEADD",      ("DATEADD(part, number, date)",        "Returns a date after adding an interval.",                    new[] { "part", "number", "date" }) },
            { "ISDATE",       ("ISDATE(string)",                     "Returns 1 if the expression is a valid date.",                new[] { "string" }) },
            { "EOMONTH",      ("EOMONTH(date)",                      "Returns the last day of the month.",                          new[] { "date" }) },
            { "YEAR",         ("YEAR(date)",                         "Returns the year component of a date.",                       new[] { "date" }) },
            { "MONTH",        ("MONTH(date)",                        "Returns the month component of a date.",                      new[] { "date" }) },
            { "DAY",          ("DAY(date)",                          "Returns the day component of a date.",                        new[] { "date" }) },
            { "DATEFROMPARTS",("DATEFROMPARTS(year, month, day)",    "Constructs a DATE from parts.",                               new[] { "year", "month", "day" }) },
            { "TO_TIMESTAMP", ("TO_TIMESTAMP(seconds)",              "Converts Unix epoch seconds to a DATETIME.",                  new[] { "seconds" }) },
            { "DATE_TRUNC",   ("DATE_TRUNC(part, date)",             "Truncates a date to the specified date part boundary.",       new[] { "part", "date" }) },
            { "DATE_PART",    ("DATE_PART(part, date)",              "Returns an integer representing the specified date part.",    new[] { "part", "date" }) },

            // Logic/Null
            { "COALESCE",     ("COALESCE(expression1, expression2, ...)", "Returns the first non-null expression.",                 new[] { "expression1", "expression2" }) },
            { "ISNULL",       ("ISNULL(check, replacement)",        "Replaces NULL with the specified value.",                      new[] { "check", "replacement" }) },
            { "NVL",          ("NVL(check, replacement)",           "Replaces NULL with the specified value.",                      new[] { "check", "replacement" }) },
            { "NULLIF",       ("NULLIF(expression1, expression2)",  "Returns NULL if the two values are equal.",                    new[] { "expression1", "expression2" }) },
            { "CAST",         ("CAST(expression AS type)",          "Converts an expression to a specified data type.",             new[] { "expression", "type" }) },
            { "CONVERT",      ("CONVERT(type, expression [, style])","Converts an expression to a specified data type.",            new[] { "type", "expression", "style" }) },
            { "GREATEST",     ("GREATEST(value1, value2, ...)",     "Returns the largest value in a list.",                        new[] { "value1", "value2" }) },
            { "LEAST",        ("LEAST(value1, value2, ...)",        "Returns the smallest value in a list.",                       new[] { "value1", "value2" }) },
            { "COUNT",        ("COUNT(expression)",                 "Returns the number of items in a group.",                     new[] { "expression" }) },
            { "CONNECTION_PROPERTY", ("CONNECTION_PROPERTY(conn_name, prop_name)", "Returns the value of a connection property, masking sensitive properties.", new[] { "conn_name", "prop_name" }) },

            // File/directory
            { "FILE_EXISTS",             ("FILE_EXISTS(path)",                              "Returns 1 if the file exists.",                            new[] { "path" }) },
            { "DIRECTORY_EXISTS",        ("DIRECTORY_EXISTS(path)",                         "Returns 1 if the directory exists.",                       new[] { "path" }) },
            { "FILE_LIST",               ("FILE_LIST(path [, recursive])",                  "Returns a list of files in a directory.",                  new[] { "path", "recursive" }) },
            { "ARCHIVE_LIST",            ("ARCHIVE_LIST(path)",                             "Lists entries in a .zip, .tar, .tar.gz, or .gz archive.",  new[] { "path" }) },
            { "EXCEL_SHEET_LIST",        ("EXCEL_SHEET_LIST(path_or_connection)",           "Lists worksheets (SheetIndex, SheetName) in an Excel workbook or EXCEL connection.", new[] { "path_or_connection" }) },
            { "REMOTE_FILE_LIST",        ("REMOTE_FILE_LIST(connectionName [, path [, recursive]])", "Returns files from a remote connection.",        new[] { "connectionName", "path", "recursive" }) },
            { "REMOTE_FILE_EXISTS",      ("REMOTE_FILE_EXISTS(connectionName, path)",       "Returns 1 if the remote file exists.",                     new[] { "connectionName", "path" }) },
            { "REMOTE_DIRECTORY_EXISTS", ("REMOTE_DIRECTORY_EXISTS(connectionName, path)",  "Returns 1 if the remote directory exists.",                new[] { "connectionName", "path" }) },
            { "REMOTE_FILE_SIZE",        ("REMOTE_FILE_SIZE(connectionName, path)",         "Returns the size of a remote file in bytes.",              new[] { "connectionName", "path" }) },
            { "REMOTE_FILE_MODIFIED",    ("REMOTE_FILE_MODIFIED(connectionName, path)",     "Returns the last modified timestamp of a remote file.",    new[] { "connectionName", "path" }) },
            { "FILE_HASH",               ("FILE_HASH(path [, algorithm])",                  "Computes the cryptographic hash of a file.",               new[] { "path", "algorithm" }) },
            { "FILE_SIZE",               ("FILE_SIZE(path)",                                "Returns the size of a local file in bytes.",               new[] { "path" }) },
            { "FILE_LINE_COUNT",         ("FILE_LINE_COUNT(path [, header_rows])",          "Counts lines in a local file, skipping header rows.",      new[] { "path", "header_rows" }) },
            { "FILE_CREATED",            ("FILE_CREATED(path)",                             "Returns the creation timestamp of a local file.",          new[] { "path" }) },
            { "FILE_MODIFIED",           ("FILE_MODIFIED(path)",                            "Returns the last write timestamp of a file.",              new[] { "path" }) },
            { "PATH_COMBINE",            ("PATH_COMBINE(p1, p2 [, ...])",                   "Combines multiple path segments into a single path.",      new[] { "p1", "p2" }) },
            { "PATH_FILENAME",           ("PATH_FILENAME(path)",                            "Extracts the filename and extension from a path.",         new[] { "path" }) },
            { "PATH_FILENAME_NO_EXT",    ("PATH_FILENAME_NO_EXT(path)",                     "Extracts the filename without its extension from a path.", new[] { "path" }) },
            { "PATH_EXTENSION",          ("PATH_EXTENSION(path)",                           "Extracts the extension from a path.",                      new[] { "path" }) },
            { "PATH_CHANGE_EXTENSION",   ("PATH_CHANGE_EXTENSION(path, ext)",               "Replaces or removes the extension of a path.",             new[] { "path", "ext" }) },
            { "PATH_DIRECTORY",          ("PATH_DIRECTORY(path)",                           "Extracts the directory information from a path.",          new[] { "path" }) },

            // List
            { "APPEND_TO_LIST",   ("APPEND_TO_LIST(list, value)",  "Appends a value to a list.",                                   new[] { "list", "value" }) },
            { "REMOVE_FROM_LIST", ("REMOVE_FROM_LIST(list, value)","Removes a value from a list.",                                 new[] { "list", "value" }) },
            { "SORT_LIST",        ("SORT_LIST(list [, direction])", "Sorts the elements of a list, 'ASC' (default) or 'DESC'.",    new[] { "list", "direction" }) },

            // Crypto/ID
            { "HASHBYTES",        ("HASHBYTES('algorithm', expression)", "Returns the hash of the input.",                         new[] { "algorithm", "expression" }) },
            { "NEWID",            ("NEWID()",                       "Returns a new UUID (v4).",                                    Array.Empty<string>()) },
            { "NEWSEQUENTIALID",  ("NEWSEQUENTIALID()",             "Returns a sequential UUID.",                                  Array.Empty<string>()) },
            { "CHECKSUM",         ("CHECKSUM(val1, val2, ...)",     "Returns a hash of the combined inputs.",                      new[] { "val1", "val2" }) },

            // JSON
            { "JSON_VALUE",   ("JSON_VALUE(json, path)",             "Extracts a scalar value from a JSON string.",                new[] { "json", "path" }) },
            { "JSON_QUERY",   ("JSON_QUERY(json, path)",             "Extracts an object or array from a JSON string.",            new[] { "json", "path" }) },
            { "JSON_MODIFY",  ("JSON_MODIFY(json, path, value)",     "Updates a property in a JSON string.",                       new[] { "json", "path", "value" }) },
            { "ISJSON",       ("ISJSON(json)",                       "Returns 1 if the string is valid JSON.",                     new[] { "json" }) },
            { "JSON_EXISTS",  ("JSON_EXISTS(json, path)",            "Returns true if the path exists in the JSON.",               new[] { "json", "path" }) },
            { "JSON_OBJECT",  ("JSON_OBJECT(key:val, ...)",          "Constructs a JSON object.",                                  new[] { "key:val" }) },
            { "JSON_ARRAY",   ("JSON_ARRAY(val, ...)",               "Constructs a JSON array.",                                   new[] { "val" }) },
            { "OPENJSON",     ("OPENJSON(json [, path])",            "Parses JSON text and returns rows.",                         new[] { "json", "path" }) },

            // XML
            { "XMLVALUE",     ("XMLVALUE(xml, xpath)",               "Extracts a scalar value using XPath.",                       new[] { "xml", "xpath" }) },
            { "XMLEXISTS",    ("XMLEXISTS(xml, xpath)",              "Returns true if the XPath matches any nodes.",               new[] { "xml", "xpath" }) },
            { "XMLQUERY",     ("XMLQUERY(xml, xpath)",               "Returns an XML fragment matching the XPath.",                new[] { "xml", "xpath" }) },

            // Regex
            { "REGEXP_LIKE",    ("REGEXP_LIKE(string, pattern)",    "Returns true if string matches the pattern.",                 new[] { "string", "pattern" }) },
            { "REGEXP_SUBSTR",  ("REGEXP_SUBSTR(string, pattern)",  "Returns the matching substring.",                            new[] { "string", "pattern" }) },
            { "REGEXP_REPLACE", ("REGEXP_REPLACE(string, pattern, replacement)", "Replaces pattern occurrences.",                  new[] { "string", "pattern", "replacement" }) },
            { "REGEXP_INSTR",   ("REGEXP_INSTR(string, pattern)",   "Returns the start position of the first match.",             new[] { "string", "pattern" }) },
            { "REGEXP_COUNT",   ("REGEXP_COUNT(string, pattern)",   "Returns the number of pattern occurrences.",                 new[] { "string", "pattern" }) },

            // Window
            { "CUME_DIST",        ("CUME_DIST()",                   "Cumulative distribution of the current row.",                 Array.Empty<string>()) },
            { "PERCENT_RANK",     ("PERCENT_RANK()",                "Relative rank of the current row.",                          Array.Empty<string>()) },
            { "NTH_VALUE",        ("NTH_VALUE(col, n)",             "Returns the value of the n-th row in the window frame.",     new[] { "col", "n" }) },
            { "PERCENTILE_CONT",  ("PERCENTILE_CONT(n)",            "Continuous percentile calculation.",                         new[] { "n" }) },
            { "PERCENTILE_DISC",  ("PERCENTILE_DISC(n)",            "Discrete percentile calculation.",                           new[] { "n" }) },
        };

        public SignatureHelpProvider(IMetadataManager metadata, DocumentStateStore store)
        {
            _metadata = metadata;
            _store = store;
        }

        public Task<SignatureHelp?> Handle(SignatureHelpParams request, CancellationToken cancellationToken)
        {
            // Signature help only needs the cursor line of the synced document text.
            var text = _store.GetDocumentText(request.TextDocument.Uri);
            if (text == null) return Task.FromResult<SignatureHelp?>(null);

            var lines = text.Split('\n');
            var line = request.Position.Line;
            if (line < 0 || line >= lines.Length) return Task.FromResult<SignatureHelp?>(null);

            var lineText = lines[line].TrimEnd('\r');
            var col = Math.Clamp(request.Position.Character, 0, lineText.Length);
            return Task.FromResult(Resolve(lineText, col));
        }

        /// <summary>
        /// Core signature resolution. Called by Handle; exposed separately for testability.
        /// </summary>
        public SignatureHelp? Resolve(string lineText, int cursorCol)
        {
            var prefix = cursorCol >= 0 && lineText.Length >= cursorCol ? lineText.Substring(0, cursorCol) : lineText;

            int openParen = prefix.LastIndexOf('(');
            if (openParen == -1) return null;

            var funcPart = prefix.Substring(0, openParen).Trim();
            var funcName = funcPart.Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (string.IsNullOrEmpty(funcName)) return null;

            int activeParam = prefix.Substring(openParen + 1).Count(c => c == ',');

            // 1. Connector help (CREATE CONNECTION ... AS TYPE()
            if (prefix.Contains("CREATE", StringComparison.OrdinalIgnoreCase) && prefix.Contains("CONNECTION", StringComparison.OrdinalIgnoreCase))
            {
                var regConnector = _metadata.GetConnector(funcName);
                if (regConnector != null)
                {
                    var options = regConnector.GetSupportedOptions();
                    var sig = new SignatureInformation
                    {
                        Label = $"{regConnector.Name}(options)",
                        Documentation = regConnector.GetHelp(),
                        Parameters = options.Select(o => new ParameterInformation { Label = o.Key, Documentation = string.Join("|", o.Value) })
                            .Append(new ParameterInformation { Label = LineageName.Option, Documentation = "The name that lineage shows instead of the server and database" }).ToList()
                    };
                    return new SignatureHelp { Signatures = new List<SignatureInformation> { sig }, ActiveSignature = 0, ActiveParameter = activeParam };
                }
            }

            // 2. Built-in functions
            if (_builtIns.TryGetValue(funcName, out var info))
            {
                var sig = new SignatureInformation
                {
                    Label = info.Label,
                    Documentation = info.Doc,
                    Parameters = info.Params.Select(p => new ParameterInformation { Label = p }).ToList()
                };
                return new SignatureHelp
                {
                    Signatures = new List<SignatureInformation> { sig },
                    ActiveSignature = 0,
                    ActiveParameter = Math.Max(0, Math.Min(activeParam, info.Params.Length - 1))
                };
            }

            return null;
        }

        public SignatureHelpRegistrationOptions GetRegistrationOptions(SignatureHelpCapability capability, ClientCapabilities clientCapabilities)
            => new SignatureHelpRegistrationOptions
            {
                DocumentSelector = TextDocumentSelector.ForLanguage("etlsql", "rptsql"),
                TriggerCharacters = new Container<string>("(", ",")
            };
    }
}
