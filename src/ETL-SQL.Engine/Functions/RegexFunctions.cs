using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Functions;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Functions
{
    /// <summary>
    /// Provides a suite of regular expression functions for string processing.
    /// </summary>
    public static class RegexFunctions
    {
        /// <summary>Registers all REGEXP functions into the registry.</summary>
        public static void Register(IFunctionRegistry registry)
        {
            registry.RegisterWithHelp("REGEXP_LIKE", RegexpLike, "REGEXP_LIKE(str, pattern[, flags]): Returns 1 if the string matches the pattern.");
            registry.RegisterWithHelp("REGEXP_SUBSTR", RegexpSubstr, "REGEXP_SUBSTR(str, pattern[, pos[, occ[, flags]]]): Extracts a substring matching the pattern.");
            registry.RegisterWithHelp("REGEXP_REPLACE", RegexpReplace, "REGEXP_REPLACE(str, pattern, new_str[, pos[, occ[, flags]]]): Replaces matching substrings.");
            registry.RegisterWithHelp("REGEXP_INSTR", RegexpInstr, "REGEXP_INSTR(str, pat[, pos[, occ[, option[, flags]]]]): Returns the position of a match.");
            registry.RegisterWithHelp("REGEXP_COUNT", RegexpCount, "REGEXP_COUNT(str, pattern[, pos[, flags]]): Returns the number of matches found.");
            registry.RegisterWithHelp("REGEXP_MATCHES", RegexpMatches, "REGEXP_MATCHES(str, pattern[, flags]): Returns a table of all matches found.");
            registry.RegisterWithHelp("REGEXP_SPLIT_TO_TABLE", RegexpSplitToTable, "REGEXP_SPLIT_TO_TABLE(str, pattern): Splits a string into a table using regex.");
        }

        // It gave false, 0, NULL or the unchanged text, so NOT REGEXP_LIKE(x, '(') was true for every row (#374).
        private static ExecutionException InvalidPattern(ArgumentException cause) =>
            new($"Invalid regular expression. {cause.Message}", cause);

        /// <summary>A replacement can name a group as <c>\1</c>, as SQL does, or as <c>$1</c>.</summary>
        private static string Replacement(string text) => Regex.Replace(text, @"\\([0-9])", "$${$1}");

        private static RegexOptions GetOptions(string? flags)
        {
            // COMPAT_BREAK: 0.24 — without flags, a pattern used to ignore case; with any flag, it did not (#408).
            var options = RegexOptions.None;
            if (string.IsNullOrEmpty(flags)) return options;

            if (flags.Contains("i")) options |= RegexOptions.IgnoreCase;
            if (flags.Contains("m")) options |= RegexOptions.Multiline;
            if (flags.Contains("s")) options |= RegexOptions.Singleline;
            if (flags.Contains("n")) options |= RegexOptions.ExplicitCapture;
            if (flags.Contains("x")) options |= RegexOptions.IgnorePatternWhitespace;

            return options;
        }

        /// <summary>Returns true if the input matches the pattern.</summary>
        private static object? RegexpLike(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return null;
            string input = args[0]?.ToString() ?? "";
            string pattern = RegexCharacters.For(args[1]?.ToString() ?? "", input);
            string? flags = args.Count >= 3 ? args[2]?.ToString() : null;

            try
            {
                var timeout = TimeSpan.FromMilliseconds(ctx.RegexMatchTimeoutMs);
                return Regex.IsMatch(input, pattern, GetOptions(flags), timeout);
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_LIKE.");
                return null;
            }
            catch (ArgumentException ex)
            {
                throw InvalidPattern(ex);
            }
        }

        /// <summary>Returns the matched substring.</summary>
        private static object? RegexpSubstr(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return null;
            string input = args[0]?.ToString() ?? "";
            string pattern = RegexCharacters.For(args[1]?.ToString() ?? "", input);

            if (args.Count >= 3 && args[2] == null) return null;
            if (args.Count >= 4 && args[3] == null) return null;

            int pos = 1;
            if (args.Count >= 3 && !int.TryParse(args[2]?.ToString(), out pos)) pos = 1;
            int occ = 1;
            if (args.Count >= 4 && !int.TryParse(args[3]?.ToString(), out occ)) occ = 1;
            string? flags = args.Count >= 5 ? args[4]?.ToString() : null;

            if (pos < 1) pos = 1;
            if (occ < 1) occ = 1;
            if (pos > Characters.Count(input)) return null;

            try
            {
                var timeout = TimeSpan.FromMilliseconds(ctx.RegexMatchTimeoutMs);
                var matches = Regex.Matches(input[Characters.IndexOf(input, pos - 1)..], pattern, GetOptions(flags), timeout);
                if (matches.Count >= occ)
                {
                    return matches[occ - 1].Value;
                }
                return null;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_SUBSTR.");
                return null;
            }
            catch (ArgumentException ex)
            {
                throw InvalidPattern(ex);
            }
        }

        /// <summary>Returns the string with matches replaced.</summary>
        private static object? RegexpReplace(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 3 || args[0] == null || args[1] == null || args[2] == null) return null;
            string input = args[0]?.ToString() ?? "";
            string pattern = RegexCharacters.For(args[1]?.ToString() ?? "", input);
            string replacement = Replacement(args[2]?.ToString() ?? "");

            if (args.Count >= 4 && args[3] == null) return null;
            if (args.Count >= 5 && args[4] == null) return null;

            int pos = 1;
            if (args.Count >= 4 && !int.TryParse(args[3]?.ToString(), out pos)) pos = 1;
            int occ = 0; // 0 means all
            if (args.Count >= 5 && !int.TryParse(args[4]?.ToString(), out occ)) occ = 0;
            string? flags = args.Count >= 6 ? args[5]?.ToString() : null;

            if (pos < 1) pos = 1;
            if (pos > Characters.Count(input) + 1) return input;

            try
            {
                var timeout = TimeSpan.FromMilliseconds(ctx.RegexMatchTimeoutMs);
                var regex = new Regex(pattern, GetOptions(flags), timeout);
                string prefix = Characters.First(input, pos - 1);
                string target = input[prefix.Length..];

                if (occ == 0)
                {
                    return prefix + regex.Replace(target, replacement);
                }
                else
                {
                    int count = 0;
                    return prefix + regex.Replace(target, m =>
                    {
                        count++;
                        return count == occ ? m.Result(replacement) : m.Value;
                    });
                }
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_REPLACE.");
                return input;
            }
            catch (ArgumentException ex)
            {
                throw InvalidPattern(ex);
            }
        }

        /// <summary>Returns the 1-based start position of the match.</summary>
        private static object? RegexpInstr(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return null;
            string input = args[0]?.ToString() ?? "";
            string pattern = RegexCharacters.For(args[1]?.ToString() ?? "", input);

            if (args.Count >= 3 && args[2] == null) return null;
            if (args.Count >= 4 && args[3] == null) return null;

            int pos = 1;
            if (args.Count >= 3 && !int.TryParse(args[2]?.ToString(), out pos)) pos = 1;
            int occ = 1;
            if (args.Count >= 4 && !int.TryParse(args[3]?.ToString(), out occ)) occ = 1;
            if (args.Count >= 5 && args[4] == null) return null;
            int option = 0;
            if (args.Count >= 5 && (!int.TryParse(args[4]!.ToString(), out option) || option is not (0 or 1)))
                throw new ExecutionException($"REGEXP_INSTR: the option is '{args[4]}', but it must be 0 (start of the match) or 1 (the position after it).");
            string? flags = args.Count >= 6 ? args[5]?.ToString() : null;

            if (pos < 1) pos = 1;
            if (occ < 1) occ = 1;
            if (pos > Characters.Count(input)) return 0m;

            try
            {
                var timeout = TimeSpan.FromMilliseconds(ctx.RegexMatchTimeoutMs);
                var matches = Regex.Matches(input[Characters.IndexOf(input, pos - 1)..], pattern, GetOptions(flags), timeout);
                if (matches.Count >= occ)
                {
                    return (decimal)Characters.Position(input, Characters.IndexOf(input, pos - 1) + matches[occ - 1].Index + (option == 1 ? matches[occ - 1].Length : 0));
                }
                return 0m;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_INSTR.");
                return null;
            }
            catch (ArgumentException ex)
            {
                throw InvalidPattern(ex);
            }
        }

        /// <summary>Returns the number of matches.</summary>
        private static object? RegexpCount(List<object?> args, IExecutionContext ctx)
        {
            if (args.Count < 2 || args[0] == null || args[1] == null) return null;
            string input = args[0]?.ToString() ?? "";
            string pattern = RegexCharacters.For(args[1]?.ToString() ?? "", input);

            if (args.Count >= 3 && args[2] == null) return null;

            int pos = 1;
            if (args.Count >= 3 && !int.TryParse(args[2]?.ToString(), out pos)) pos = 1;
            string? flags = args.Count >= 4 ? args[3]?.ToString() : null;

            if (pos < 1) pos = 1;
            if (pos > Characters.Count(input)) return 0m;

            try
            {
                var timeout = TimeSpan.FromMilliseconds(ctx.RegexMatchTimeoutMs);
                return (decimal)Regex.Matches(input[Characters.IndexOf(input, pos - 1)..], pattern, GetOptions(flags), timeout).Count;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_COUNT.");
                return null;
            }
            catch (ArgumentException ex)
            {
                throw InvalidPattern(ex);
            }
        }

        /// <summary>Returns a list of all matched substrings.</summary>
        private static object? RegexpMatches(List<object?> args, IExecutionContext ctx)
        {
            // A table without rows: one NULL must not stop a CROSS APPLY (#408).
            if (args[0] is null or DBNull || args[1] is null or DBNull) return new List<object?>();
            string input = args[0]?.ToString() ?? "";
            string pattern = RegexCharacters.For(args[1]?.ToString() ?? "", input);
            string? flags = args.Count >= 3 ? args[2]?.ToString() : null;

            try
            {
                var timeout = TimeSpan.FromMilliseconds(ctx.RegexMatchTimeoutMs);
                return Regex.Matches(input, pattern, GetOptions(flags), timeout)
                            .Cast<Match>()
                            .Select(m => (object?)m.Value)
                            .ToList();
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_MATCHES.");
                return null;
            }
            catch (ArgumentException ex)
            {
                throw InvalidPattern(ex);
            }
        }

        /// <summary>Splits the input into a table based on the pattern.</summary>
        private static async Task<object?> RegexpSplitToTable(List<object?> args, IExecutionContext ctx)
        {
            // A table without rows: one NULL must not stop a CROSS APPLY (#408).
            if (args[0] is null or DBNull || args[1] is null or DBNull) return new List<object?>();
            string input = args[0]?.ToString() ?? "";
            string pattern = RegexCharacters.For(args[1]?.ToString() ?? "", input);

            try
            {
                var timeout = TimeSpan.FromMilliseconds(ctx.RegexMatchTimeoutMs);
                var parts = Regex.Split(input, pattern, GetOptions(null), timeout);
                var dt = new DataTable();
                dt.SetColumns(new[] { "VALUE" });
                foreach (var part in parts)
                {
                    await dt.AddRowAsync(new Row { ["VALUE"] = part });
                }
                return dt;
            }
            catch (RegexMatchTimeoutException)
            {
                ctx.Logger.Warning("Regex timeout exceeded in REGEXP_SPLIT_TO_TABLE.");
                return null;
            }
            catch (ArgumentException ex)
            {
                throw InvalidPattern(ex);
            }
        }
    }
}
