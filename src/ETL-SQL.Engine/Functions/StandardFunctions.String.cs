using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Functions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Functions
{
    public static partial class StandardFunctions
    {
        /// <summary>
        /// A string function's argument as text: the same text as CAST AS STRING, so a date or a
        /// number reads alike on every host.
        /// </summary>
        private static string? Text(object? value) => TypeConverter.ToInvariantText(value);

        /// <summary>
        /// INITCAP as Oracle and Postgres define it: a word is a run of letters and digits, its first
        /// character is upper case and the rest lower case (O'Neil, Mcdonald-Smith). Casing is invariant.
        /// </summary>
        private static string? InitCap(string? text)
        {
            if (text == null) return null;
            var chars = new char[text.Length];
            var inWord = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                chars[i] = inWord ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c);
                inWord = char.IsLetterOrDigit(c);
            }
            return new string(chars);
        }

        private static void RegisterStringFunctions(IFunctionRegistry registry)
        {
            registry.RegisterWithHelp("UPPER", (args, ctx) => Text(args[0])?.ToUpperInvariant(), "UPPER(str): Returns the string in all-caps.");
            registry.RegisterWithHelp("LOWER", (args, ctx) => Text(args[0])?.ToLowerInvariant(), "LOWER(str): Returns the string in all-lowercase.");
            registry.RegisterWithHelp("LEN", Len, "LEN(string): Returns the character count of the string. Returns NULL if input is NULL.");
            registry.RegisterWithHelp("LENGTH", Len, "LENGTH(string|list): Returns the character count of a string or the number of items in a list. Returns NULL if input is NULL.");
            registry.RegisterWithHelp("TRIM", (args, ctx) => args[0] == null ? null : Text(args[0])?.Trim(), "TRIM(str): Removes leading and trailing whitespaces.");
            registry.RegisterWithHelp("LTRIM", (args, ctx) => args[0] == null ? null : Text(args[0])?.TrimStart(), "LTRIM(str): Removes leading whitespaces.");
            registry.RegisterWithHelp("RTRIM", (args, ctx) => args[0] == null ? null : Text(args[0])?.TrimEnd(), "RTRIM(str): Removes trailing whitespaces.");
            registry.RegisterWithHelp("REVERSE", (args, ctx) => args[0] == null ? null : new string((Text(args[0]) ?? "").Reverse().ToArray()), "REVERSE(str): Reverses the characters in the string.");

            registry.RegisterWithHelp("CONCAT", (args, ctx) =>
            {
                long totalLength = args.Sum(a => (long)(Text(a)?.Length ?? 0));
                ctx.SecurityService.ValidateStringSize(totalLength, ctx.MaxStringResultSize, ctx.AllowLargeStringResults, ctx.CurrentScriptPath);
                return string.Join("", args.Select(a => Text(a) ?? ""));
            }, "CONCAT(str1, str2, ...): Concatenates multiple strings into one.");

            registry.RegisterWithHelp("SUBSTRING", Substring, "SUBSTRING(str, start, length): Extracts a substring using 1-based indexing.");
            registry.RegisterWithHelp("SUBSTR", Substr, "SUBSTR(str, start[, length]): Extracts a substring (Oracle-style).");
            registry.RegisterWithHelp("LEFT", Left, "LEFT(str, n): Extracts n characters from the left side of the string.");
            registry.RegisterWithHelp("RIGHT", Right, "RIGHT(str, n): Extracts n characters from the right side of the string.");
            registry.RegisterWithHelp("CHARINDEX", CharIndex, "CHARINDEX(sub, str): Returns the 1-based index of a substring within a string.");
            registry.RegisterWithHelp("INSTR", InStr, "INSTR(str, sub): Returns the 1-based index of a substring within a string.");
            registry.RegisterWithHelp("REPLACE", (args, ctx) => args.Count >= 3 ? Text(args[0])?.Replace(Text(args[1]) ?? "", Text(args[2]) ?? "") : args[0], "REPLACE(str, old, new): Replaces occurrences of a substring.");
            registry.RegisterWithHelp("REMOVE_HIDDEN_CHARACTERS", RemoveHiddenCharacters, "REMOVE_HIDDEN_CHARACTERS(str[, char1, char2, ...]): Cleans invisible/whitespace characters. With no extra args, replaces whitespace-class characters (tab, newline, carriage return, vertical tab, form feed, NBSP and other Unicode spaces) with a single standard space and strips zero-width characters (zero-width space/joiner, BOM, soft hyphen). Pass one or more literal strings to replace ONLY those with a space (e.g. CHAR(13), CHAR(10)).");
            registry.RegisterWithHelp("REMOVE_HTML_CHARACTERS", RemoveHtmlCharacters, "REMOVE_HTML_CHARACTERS(str): Decodes literal HTML entities (e.g. &nbsp; &mdash; &#8217;), then normalizes typographic/\"smart\" Unicode characters to plain ASCII equivalents (curly quotes -> \" and ', en/em dashes -> -, ellipsis -> ..., bullet -> *, NBSP -> space) and strips zero-width characters. Fixes invisible mismatches that break string comparisons.");
            registry.RegisterWithHelp("INITCAP", (args, ctx) => InitCap(Text(args[0])), "INITCAP(str): Capitalizes the first letter of each word.");
            registry.RegisterWithHelp("CLEAN_STRING", CleanString, "CLEAN_STRING(str): Removes control characters, trims whitespace, and collapses multiple whitespace characters into single spaces.");
            registry.RegisterWithHelp("CLEAN_TEXT", CleanText, "CLEAN_TEXT(value [, rules]): Applies ordered text cleaning rules (TRIM, COLLAPSE_WHITESPACE, STRIP_CONTROL, NULL_IF_EMPTY, UPPER, LOWER, TITLE, INITCAP, PHONE, EMAIL, POSTAL_CODE). Default rules: 'STRIP_CONTROL, COLLAPSE_WHITESPACE, TRIM'.");
            registry.RegisterWithHelp("STANDARDIZE", StandardizeText, "STANDARDIZE(value, format): Standardizes a text value into a canonical format (PHONE, EMAIL, POSTAL_CODE).");
            registry.RegisterWithHelp("MASK_EMAIL", MaskEmail, "MASK_EMAIL(email): Sanitizes an email address for governance/reporting (e.g. j***n@example.com).");
            registry.RegisterWithHelp("MASK_PHONE", MaskPhone, "MASK_PHONE(phone): Sanitizes a phone number for governance/reporting (e.g. ***-***-1234).");
            registry.RegisterWithHelp("MASK_SSN", MaskSsn, "MASK_SSN(ssn): Sanitizes an SSN for governance/reporting (e.g. ***-**-6789).");


            registry.RegisterWithHelp("STUFF", Stuff, "STUFF(str, start, len, new_str): Replaces a portion of a string with another string.");
            registry.RegisterWithHelp("STRING_ESCAPE", StringEscape, "STRING_ESCAPE(text, type): Escapes special characters (e.g. 'json').");
            registry.RegisterWithHelp("STRING_SPLIT", StringSplit, "STRING_SPLIT(str, sep): Splits a string into a list of substrings.");
            registry.RegisterWithHelp("ASCII", (args, ctx) => Text(args[0]) == null || Text(args[0])!.Length == 0 ? null : (decimal)Text(args[0])![0], "ASCII(str): Returns the ASCII code of the first character.");
            registry.RegisterWithHelp("CHAR", (args, ctx) => args.Count >= 1 && args[0] != null ? ((char)Convert.ToInt32(args[0])).ToString() : null, "CHAR(n): Converts an ASCII code to a character.");
            registry.RegisterWithHelp("FORMAT", Format, "FORMAT(val, fmt): Formats a value based on a .NET format string.");
            registry.RegisterWithHelp("PATINDEX", PatIndex, "PATINDEX(pat, str): Returns the 1-based start position of a pattern in a string.");
            registry.RegisterWithHelp("STR", Str, "STR(f[, len[, dec]]): Returns character data converted from numeric data.");
            registry.RegisterWithHelp("QUOTENAME", QuoteName, "QUOTENAME(str[, char]): Returns a delimited identifier (default []).");
            registry.RegisterWithHelp("TRANSLATE", Translate, "TRANSLATE(str, from, to): Replaces characters specified in 'from' with 'to'.");
            registry.RegisterWithHelp("UNICODE", (args, ctx) => Text(args[0]) == null || Text(args[0])!.Length == 0 ? null : (decimal)Text(args[0])![0], "UNICODE(str): Returns the Unicode point of the first character.");
            registry.RegisterWithHelp("DATALENGTH", DataLength, "DATALENGTH(val): Returns the number of bytes used to represent any expression.");
            registry.RegisterWithHelp("TO_STR", (args, ctx) => TypeConverter.ToInvariantText(args[0]), "TO_STR(val): Converts a value to a string (same text as CAST AS STRING).");

            registry.RegisterWithHelp("REPLICATE", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null) return null;
                string s = Text(args[0])!;
                int n = Math.Max(0, Convert.ToInt32(args[1]));
                long totalLength = (long)s.Length * n;
                ctx.SecurityService.ValidateStringSize(totalLength, ctx.MaxStringResultSize, ctx.AllowLargeStringResults, ctx.CurrentScriptPath);
                return string.Concat(Enumerable.Repeat(s, n));
            }, "REPLICATE(str, n): Repeats a string n times.");

            registry.RegisterWithHelp("CONCAT_WS", ConcatWs, "CONCAT_WS(sep, str1, str2, ...): Concatenates strings with a separator.");
            registry.RegisterWithHelp("SPLIT_PART", SplitPart, "SPLIT_PART(str, sep, part): Returns the nth part of a string after splitting by a separator.");
            registry.RegisterWithHelp("SPACE", (args, ctx) => args[0] == null ? null : new string(' ', Math.Max(0, Convert.ToInt32(args[0]))), "SPACE(n): Returns a string of n spaces.");
            registry.RegisterWithHelp("REGEXP_LIKE", RegexpLike, "REGEXP_LIKE(str, pattern): Returns 1 if the string matches the pattern, 0 otherwise.");
            registry.RegisterWithHelp("REGEXP_SUBSTR", RegexpSubstr, "REGEXP_SUBSTR(str, pattern): Returns the substring that matches the pattern.");
            registry.RegisterWithHelp("REGEXP_REPLACE", RegexpReplace, "REGEXP_REPLACE(str, pat, repl): Replaces matches of a pattern with a replacement string.");
            registry.RegisterWithHelp("REGEXP_INSTR", RegexpInstr, "REGEXP_INSTR(str, pattern): Returns the 1-based position of the first pattern match.");
            registry.RegisterWithHelp("REGEXP_COUNT", RegexpCount, "REGEXP_COUNT(str, pattern): Returns the number of times a pattern occurs in the string.");
            registry.RegisterWithHelp("LPAD", Lpad, "LPAD(str, length [, pad_str]): Left-pads str to length using pad_str (defaults to space). Truncates if str exceeds length.");
            registry.RegisterWithHelp("RPAD", Rpad, "RPAD(str, length [, pad_str]): Right-pads str to length using pad_str (defaults to space). Truncates if str exceeds length.");
            registry.RegisterWithHelp("REPEAT", (args, ctx) =>
            {
                if (args.Count < 2 || args[0] == null) return null;
                string s = Text(args[0])!;
                int n = Math.Max(0, Convert.ToInt32(args[1]));
                long totalLength = (long)s.Length * n;
                ctx.SecurityService.ValidateStringSize(totalLength, ctx.MaxStringResultSize, ctx.AllowLargeStringResults, ctx.CurrentScriptPath);
                return string.Concat(Enumerable.Repeat(s, n));
            }, "REPEAT(str, n): Repeats a string n times.");
        }

        private static object? Lpad(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return null;
            string str = Text(args[0])!;
            if (!int.TryParse(Text(args[1]), out int length)) return null;
            if (length <= 0) return "";

            ctx.SecurityService.ValidateStringSize(length, ctx.MaxStringResultSize, ctx.AllowLargeStringResults, ctx.CurrentScriptPath);

            if (str.Length >= length)
            {
                return str.Substring(0, length);
            }

            string padStr = args.Count >= 3 && args[2] != null ? Text(args[2])! : " ";
            if (string.IsNullOrEmpty(padStr)) return str;

            int padLength = length - str.Length;
            var sb = new System.Text.StringBuilder(length);
            while (sb.Length < padLength)
            {
                sb.Append(padStr);
            }
            string padding = sb.ToString().Substring(0, padLength);
            return padding + str;
        }

        private static object? Rpad(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return null;
            string str = Text(args[0])!;
            if (!int.TryParse(Text(args[1]), out int length)) return null;
            if (length <= 0) return "";

            ctx.SecurityService.ValidateStringSize(length, ctx.MaxStringResultSize, ctx.AllowLargeStringResults, ctx.CurrentScriptPath);

            if (str.Length >= length)
            {
                return str.Substring(0, length);
            }

            string padStr = args.Count >= 3 && args[2] != null ? Text(args[2])! : " ";
            if (string.IsNullOrEmpty(padStr)) return str;

            int padLength = length - str.Length;
            var sb = new System.Text.StringBuilder(length);
            while (sb.Length < padLength)
            {
                sb.Append(padStr);
            }
            string padding = sb.ToString().Substring(0, padLength);
            return str + padding;
        }

        private static object? Len(List<object?> args, IExecutionContext ctx)
        {
            if (args[0].IsNull()) return null;
            return args[0] is System.Collections.ICollection coll ? (decimal)coll.Count : (decimal)(Text(args[0])?.Length ?? 0);
        }

        /// <summary>SUBSTRING, but a negative start counts from the end.</summary>
        private static object? Substr(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count >= 2 && Text(args[0]) is { } text && Convert.ToInt32(args[1]) is < 0 and var start)
                args = [text, text.Length + start + 1, .. args.Skip(2)];
            return Substring(args, ctx);
        }

        private static object? Substring(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2) return args.FirstOrDefault();
            string? s = Text(args[0]);
            if (s == null) return null;
            int start = Convert.ToInt32(args[1]);
            int? len = args.Count >= 3 ? Convert.ToInt32(args[2]) : null;

            if (len != null && len <= 0) return "";

            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                int pos = i + 1;
                if (pos >= start && (len == null || pos < start + len))
                {
                    sb.Append(s[i]);
                }
            }
            return sb.ToString();
        }

        private static object? Left(List<object?> args, IExecutionContext ctx)
        {
            string? s = Text(args[0]);
            if (s == null) return null;
            int len = Convert.ToInt32(args[1]);
            return len <= 0 ? "" : (len >= s.Length ? s : s.Substring(0, len));
        }

        private static object? Right(List<object?> args, IExecutionContext ctx)
        {
            string? s = Text(args[0]);
            if (s == null) return null;
            int len = Convert.ToInt32(args[1]);
            return len <= 0 ? "" : (len >= s.Length ? s : s.Substring(s.Length - len));
        }

        private static object? CharIndex(List<object?> args, IExecutionContext ctx)
        {
            return args.Count >= 2 && Text(args[1]) != null ? (decimal)(Text(args[1])!.IndexOf(Text(args[0]) ?? "", StringComparison.OrdinalIgnoreCase) + 1) : 0m;
        }

        private static object? InStr(List<object?> args, IExecutionContext ctx)
        {
            return args.Count >= 2 && Text(args[0]) != null ? (decimal)(Text(args[0])!.IndexOf(Text(args[1]) ?? "", StringComparison.OrdinalIgnoreCase) + 1) : 0m;
        }

        private static object? Stuff(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 4) return args.FirstOrDefault();
            string s = Text(args[0]) ?? "";
            int start = Convert.ToInt32(args[1]);
            int length = Convert.ToInt32(args[2]);
            string newS = Text(args[3]) ?? "";

            if (start < 1) start = 1;
            if (start > s.Length + 1) return s + newS;

            var sb = new System.Text.StringBuilder(s);
            if (start <= s.Length)
            {
                int removeLen = Math.Min(length, s.Length - start + 1);
                sb.Remove(start - 1, removeLen);
            }
            sb.Insert(start - 1, newS);
            return sb.ToString();
        }

        private static object? StringEscape(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2) return args.FirstOrDefault();
            string s = Text(args[0]) ?? "";
            string type = Text(args[1])?.ToLowerInvariant() ?? "";

            if (type == "json") return System.Text.Json.JsonSerializer.Serialize(s).Trim('"');
            return s;
        }

        private static async Task<object?> StringSplit(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null) return new DataTable();
            string s = Text(args[0])!;
            string sep = Text(args[1]) ?? ",";

            var dt = new DataTable();
            dt.SetColumns(new[] { "Value" });

            var parts = s.Split(new[] { sep }, StringSplitOptions.None);
            foreach (var part in parts)
            {
                await dt.AddRowAsync(new Row { ["Value"] = part.Trim() });
            }

            return dt;
        }

        private static object? Format(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2) return args.FirstOrDefault();
            object? val = args[0];
            string fmt = Text(args[1]) ?? "";

            if (val is DateOnly dOnly)
            {
                try { return dOnly.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture); }
                catch (FormatException) { return dOnly.ToDateTime(TimeOnly.MinValue).ToString(fmt, System.Globalization.CultureInfo.InvariantCulture); }
            }
            if (val is IFormattable formattable) return formattable.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture);
            return val?.ToString();
        }

        private static object? PatIndex(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2) return 0m;
            string pat = Text(args[0]) ?? "";
            string s = Text(args[1]) ?? "";

            string regexPat = "^" + System.Text.RegularExpressions.Regex.Escape(pat).Replace("%", ".*").Replace("_", ".") + "$";
            try
            {
                var match = Regex.Match(s, regexPat, RegexOptions.IgnoreCase, RegexTimeout(ctx));
                return match.Success ? (decimal)(match.Index + 1) : 0m;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in PATINDEX.");
                return null;
            }
        }

        private static object? Str(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1) return null;
            double val = Convert.ToDouble(args[0]);
            int length = args.Count >= 2 ? Convert.ToInt32(args[1]) : 10;
            int decimals = args.Count >= 3 ? Convert.ToInt32(args[2]) : 0;

            string fmt = "F" + decimals;
            string s = val.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture);
            return s.Length > length ? new string('*', length) : s.PadLeft(length);
        }

        private static object? QuoteName(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1) return null;
            string s = Text(args[0]) ?? "";
            char quote = args.Count >= 2 ? (Text(args[1])?.FirstOrDefault() ?? '[') : '[';

            return quote switch
            {
                '[' => "[" + s.Replace("]", "]]") + "]",
                '\'' => "'" + s.Replace("'", "''") + "'",
                '"' => "\"" + s.Replace("\"", "\"\"") + "\"",
                _ => "[" + s.Replace("]", "]]") + "]"
            };
        }

        private static object? Translate(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 3) return args.FirstOrDefault();
            string s = Text(args[0]) ?? "";
            string from = Text(args[1]) ?? "";
            string to = Text(args[2]) ?? "";

            var map = new Dictionary<char, char>();
            for (int i = 0; i < Math.Min(from.Length, to.Length); i++) map.TryAdd(from[i], to[i]);

            var sb = new System.Text.StringBuilder();
            foreach (char c in s) sb.Append(map.TryGetValue(c, out var r) ? r : c);
            return sb.ToString();
        }

        private static object? DataLength(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            if (args[0] is byte[] b) return (decimal)b.Length;
            if (args[0] is string s) return (decimal)(s.Length * 2); // Assume UTF-16
            return (decimal)System.Runtime.InteropServices.Marshal.SizeOf(args[0]!);
        }

        private static object? ConcatWs(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2) return null;
            string sep = Text(args[0]) ?? "";
            var values = args.Skip(1).Where(a => !a.IsNull()).Select(a => Text(a) ?? "");
            return string.Join(sep, values);
        }

        private static object? SplitPart(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 3 || args[0] == null) return null;
            string s = Text(args[0])!;
            string sep = Text(args[1]) ?? "";
            int part = Convert.ToInt32(args[2]);
            if (part <= 0) return null;
            var parts = s.Split(new[] { sep }, StringSplitOptions.None);
            return part <= parts.Length ? parts[part - 1] : "";
        }

        private static object? RegexpLike(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return 0m;
            try
            {
                return Regex.IsMatch(Text(args[0])!, Text(args[1])!, RegexOptions.IgnoreCase, RegexTimeout(ctx)) ? 1m : 0m;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_LIKE.");
                return null;
            }
        }

        private static object? RegexpSubstr(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return null;
            try
            {
                var match = Regex.Match(Text(args[0])!, Text(args[1])!, RegexOptions.IgnoreCase, RegexTimeout(ctx));
                return match.Success ? match.Value : null;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_SUBSTR.");
                return null;
            }
        }

        private static object? RegexpReplace(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 3 || args[0] == null || args[1] == null) return args.FirstOrDefault();
            try
            {
                return Regex.Replace(Text(args[0])!, Text(args[1])!, Text(args[2]) ?? "", RegexOptions.IgnoreCase, RegexTimeout(ctx));
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_REPLACE.");
                return args[0];
            }
        }

        private static object? RegexpInstr(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return 0m;
            try
            {
                var match = Regex.Match(Text(args[0])!, Text(args[1])!, RegexOptions.IgnoreCase, RegexTimeout(ctx));
                return match.Success ? (decimal)(match.Index + 1) : 0m;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_INSTR.");
                return null;
            }
        }

        private static object? RegexpCount(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return 0m;
            try
            {
                return (decimal)Regex.Matches(Text(args[0])!, Text(args[1])!, RegexOptions.IgnoreCase, RegexTimeout(ctx)).Count;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_COUNT.");
                return null;
            }
        }

        private static TimeSpan RegexTimeout(IExecutionContext ctx)
            => TimeSpan.FromMilliseconds(Math.Max(1, ctx.RegexMatchTimeoutMs));

        // --- Hidden / typographic character cleanup --------------------------------------------------
        // Code points are listed numerically (not as literals) so the source stays plain ASCII and the
        // invisible characters themselves never appear in this file.

        /// <summary>Whitespace-class code points that REMOVE_HIDDEN_CHARACTERS collapses to a single standard space.</summary>
        private static readonly HashSet<char> HiddenWhitespaceChars = new(new[]
        {
            0x0009, // horizontal tab
            0x000A, // line feed (newline)
            0x000B, // vertical tab
            0x000C, // form feed
            0x000D, // carriage return
            0x0085, // next line (NEL)
            0x00A0, // no-break space (&nbsp;)
            0x1680, // ogham space mark
            0x2000, 0x2001, 0x2002, 0x2003, 0x2004, 0x2005, 0x2006, 0x2007, 0x2008, 0x2009, 0x200A, // en quad .. hair space
            0x2028, // line separator
            0x2029, // paragraph separator
            0x202F, // narrow no-break space
            0x205F, // medium mathematical space
            0x3000, // ideographic space
        }.Select(cp => (char)cp));

        /// <summary>Zero-width / invisible formatting code points stripped entirely (replaced with nothing).</summary>
        private static readonly HashSet<char> ZeroWidthChars = new(new[]
        {
            0x00AD, // soft hyphen
            0x200B, // zero-width space
            0x200C, // zero-width non-joiner
            0x200D, // zero-width joiner
            0x2060, // word joiner
            0xFEFF, // zero-width no-break space / BOM
        }.Select(cp => (char)cp));

        /// <summary>Typographic ("smart") code points mapped to plain ASCII equivalents by REMOVE_HTML_CHARACTERS.</summary>
        private static readonly Dictionary<char, string> HtmlCharReplacements = new()
        {
            // Double quotes
            { (char)0x201C, "\"" }, // left double quotation mark
            { (char)0x201D, "\"" }, // right double quotation mark
            { (char)0x201E, "\"" }, // double low-9 quotation mark
            { (char)0x201F, "\"" }, // double high-reversed-9 quotation mark
            { (char)0x00AB, "\"" }, // left-pointing double angle quotation mark
            { (char)0x00BB, "\"" }, // right-pointing double angle quotation mark
            // Single quotes / apostrophes
            { (char)0x2018, "'" },  // left single quotation mark
            { (char)0x2019, "'" },  // right single quotation mark (the big offender in possessives)
            { (char)0x201A, "'" },  // single low-9 quotation mark
            { (char)0x201B, "'" },  // single high-reversed-9 quotation mark
            { (char)0x2039, "'" },  // single left-pointing angle quotation mark
            { (char)0x203A, "'" },  // single right-pointing angle quotation mark
            { (char)0x00B4, "'" },  // acute accent
            // Dashes
            { (char)0x2013, "-" },  // en dash
            { (char)0x2014, "-" },  // em dash
            { (char)0x2015, "-" },  // horizontal bar
            { (char)0x2212, "-" },  // minus sign
            // Spaces
            { (char)0x00A0, " " },  // no-break space
            // Other common typographic characters
            { (char)0x2026, "..." }, // horizontal ellipsis
            { (char)0x2022, "*" },   // bullet
            { (char)0x00B7, "*" },   // middle dot
        };

        private static object? RemoveHiddenCharacters(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count == 0 || args[0] == null) return null;
            string s = Text(args[0])!;

            // Explicit character list: replace only the supplied literal strings with a standard space.
            if (args.Count > 1)
            {
                for (int i = 1; i < args.Count; i++)
                {
                    string target = Text(args[i]) ?? "";
                    if (target.Length == 0) continue;
                    s = s.Replace(target, " ");
                }
                return s;
            }

            // Default: whitespace-class -> single space, zero-width -> stripped, everything else untouched.
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (ZeroWidthChars.Contains(c)) continue;
                sb.Append(HiddenWhitespaceChars.Contains(c) ? ' ' : c);
            }
            return sb.ToString();
        }

        private static object? RemoveHtmlCharacters(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count == 0 || args[0] == null) return null;
            string s = Text(args[0])!;

            // Decode literal HTML entities (named and numeric) to their characters first, so an
            // embedded &mdash; / &nbsp; / &#8217; flows through the ASCII normalization below.
            if (s.IndexOf('&') >= 0) s = System.Net.WebUtility.HtmlDecode(s);

            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (ZeroWidthChars.Contains(c)) continue;
                if (HtmlCharReplacements.TryGetValue(c, out var repl)) sb.Append(repl);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static object? CleanText(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args.Count > 2)
                throw new ETL_SQL.Core.Common.Exceptions.ExecutionException("CLEAN_TEXT requires 1 or 2 arguments: value [, rules].");
            if (args[0] == null) return null;
            if (args.Count == 2 && args[1] == null) return null;

            var rules = args.Count == 2
                ? TextCleaningEngine.ParseRules(Text(args[1]))
                : TextCleaningEngine.ParseRules(null);
            return TextCleaningEngine.ApplyRules(Text(args[0]), rules);
        }

        private static object? StandardizeText(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count != 2)
                throw new ETL_SQL.Core.Common.Exceptions.ExecutionException("STANDARDIZE requires 2 arguments: value, format.");
            if (args[0] == null || args[1] == null) return null;
            return TextCleaningEngine.Standardize(Text(args[0]), Text(args[1]));
        }

        private static object? CleanString(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            string raw = Text(args[0]) ?? "";
            // Replace control characters with space
            char[] chars = raw.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
            string cleaned = new string(chars);
            // Collapse multiple spaces
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
            return cleaned;
        }

        private static object? MaskEmail(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            string email = Text(args[0])?.Trim() ?? "";
            if (string.IsNullOrEmpty(email) || !email.Contains('@')) return "***@***.com";

            var parts = email.Split('@', 2);
            string user = parts[0];
            string domain = parts[1];

            if (user.Length <= 2)
            {
                return $"*@{domain}";
            }

            string maskedUser = $"{user[0]}***{user[^1]}";
            return $"{maskedUser}@{domain}";
        }

        private static object? MaskPhone(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            string phone = Text(args[0])?.Trim() ?? "";
            string digitsOnly = new string(phone.Where(char.IsDigit).ToArray());

            if (digitsOnly.Length < 4) return "***-***-****";

            string last4 = digitsOnly[^4..];
            return $"***-***-{last4}";
        }

        private static object? MaskSsn(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 1 || args[0] == null) return null;
            string ssn = Text(args[0])?.Trim() ?? "";
            string digitsOnly = new string(ssn.Where(char.IsDigit).ToArray());

            if (digitsOnly.Length < 4) return "***-**-****";

            string last4 = digitsOnly[^4..];
            return $"***-**-{last4}";
        }
    }
}
