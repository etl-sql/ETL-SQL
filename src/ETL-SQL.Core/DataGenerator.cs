using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Core;

public class DataGenerator
{
    private readonly Random _random;

    public DataGenerator(int? seed = null)
    {
        _random = seed.HasValue ? new Random(seed.Value) : new Random();
    }

    /// <summary>Generates the rows. A wrong rule is an error here, before the first row is asked for.</summary>
    /// <param name="checkTextLength">Throws if a text of this length is over the limit.</param>
    /// <exception cref="ExecutionException">A rule names an unknown generator or has a wrong argument.</exception>
    public IEnumerable<Dictionary<string, object?>> GenerateRows(int rowCount, List<GenerateRule> rules, Action<long> checkTextLength)
    {
        // COMPAT_BREAK: 0.24 — a wrong rule wrote its own text, or NULL, into every row (#435).
        var generators = rules.Select(r => (r.ColumnName, Next: CreateGenerator(r.Rule.Trim(), checkTextLength))).ToList();
        return Rows();

        IEnumerable<Dictionary<string, object?>> Rows()
        {
            for (int i = 0; i < rowCount; i++)
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (column, next) in generators) row[column] = next(i);
                yield return row;
            }
        }
    }

    private Func<int, object?> CreateGenerator(string rule, Action<long> checkTextLength)
    {
        if (rule.Equals("SEQUENCE", StringComparison.OrdinalIgnoreCase)) rule = "SEQUENCE()";
        var match = Regex.Match(rule, @"^(\w+)\((.*)\)$", RegexOptions.Singleline);
        if (!match.Success) return _ => rule.Trim('\'', '\"');

        string[] args = ParseArgs(match.Groups[2].Value);
        switch (match.Groups[1].Value.ToUpperInvariant())
        {
            case "SEQUENCE":
                return CreateSequenceGenerator(rule, args);
            case "RANDOM_INT":
                var (low, high) = Range(rule, args, text => (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n), n));
                return _ => high == int.MaxValue ? (int)_random.NextInt64(low, (long)high + 1) : _random.Next(low, high + 1);
            case "RANDOM_DECIMAL":
                var (min, max) = Range(rule, args.Length == 0 ? ["0", "100"] : args,
                    text => (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var n), n));
                return _ => (decimal)(_random.NextDouble() * ((double)max - (double)min) + (double)min);
            case "RANDOM_DATE":
                var (from, to) = Range(rule, args, text => (EvaluationUtils.SafeTryParseDate(text, out var d), d));
                // Two dates without a time give whole days.
                var unit = from.TimeOfDay == TimeSpan.Zero && to.TimeOfDay == TimeSpan.Zero ? TimeSpan.TicksPerDay : TimeSpan.TicksPerSecond;
                return _ => from.AddTicks(_random.NextInt64((to - from).Ticks / unit + 1) * unit);
            case "RANDOM" when args.Length == 1 && int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length):
                checkTextLength(length);
                return _ => string.Create(length, _random, (text, random) =>
                {
                    const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
                    for (var i = 0; i < text.Length; i++) text[i] = letters[random.Next(letters.Length)];
                });
            case "RANDOM" or "CHOICE":
                if (args.Length == 0) throw Wrong(rule, "it needs at least one value");
                var values = args.Select(Unquote).ToArray();
                return _ => values[_random.Next(values.Length)];
            case "VALUE":
                if (args.Length != 1) throw Wrong(rule, "it needs one value; put quotes around a value with a comma");
                return _ => Unquote(args[0]);
            default:
                throw Wrong(rule, "the generators are SEQUENCE, RANDOM, RANDOM_INT, RANDOM_DECIMAL, RANDOM_DATE, CHOICE and VALUE. Use VALUE('...') for a fixed text");
        }
    }

    private static ExecutionException Wrong(string rule, string reason) => new($"GENERATE cannot use the rule '{rule}': {reason}.");

    private static string Unquote(string text) => text.Trim('\'', '\"');

    private static (T Low, T High) Range<T>(string rule, string[] args, Func<string, (bool Ok, T Value)> parse) where T : IComparable<T>
    {
        if (args.Length != 2) throw Wrong(rule, "it needs a lowest and a highest value");
        T Read(string text) => parse(Unquote(text)) is (true, var value) ? value : throw Wrong(rule, $"{text} is not a value of the right type");
        var (low, high) = (Read(args[0]), Read(args[1]));
        return low.CompareTo(high) <= 0 ? (low, high) : throw Wrong(rule, "the lowest value is greater than the highest");
    }

    private static string[] ParseArgs(string argsContent)
    {
        if (string.IsNullOrWhiteSpace(argsContent)) return Array.Empty<string>();

        var args = new List<string>();
        bool inQuotes = false;
        int start = 0;

        for (int i = 0; i < argsContent.Length; i++)
        {
            if (argsContent[i] == '\'' || argsContent[i] == '\"') inQuotes = !inQuotes;
            if (argsContent[i] == ',' && !inQuotes)
            {
                args.Add(argsContent.Substring(start, i - start).Trim());
                start = i + 1;
            }
        }
        args.Add(argsContent.Substring(start).Trim());

        return args.ToArray();
    }

    // SEQUENCE(start, step, unit)
    private static Func<int, object?> CreateSequenceGenerator(string rule, string[] args)
    {
        if (args.Length > 3) throw Wrong(rule, "it takes a start, a step and a unit");
        string start = args.Length > 0 ? Unquote(args[0]) : "1";
        decimal step = 1;
        if (args.Length > 1 && !decimal.TryParse(args[1], NumberStyles.Number, CultureInfo.InvariantCulture, out step))
            throw Wrong(rule, $"the step {args[1]} is not a number");
        string unit = args.Length > 2 ? Unquote(args[2]).ToUpperInvariant().TrimEnd('S') : "DAY";

        if (EvaluationUtils.SafeTryParseDate(start, out var date))
        {
            Func<double, DateTime> add = unit switch
            {
                "DAY" => date.AddDays,
                "MONTH" => n => date.AddMonths((int)n),
                "YEAR" => n => date.AddYears((int)n),
                "HOUR" => date.AddHours,
                "MINUTE" => date.AddMinutes,
                "SECOND" => date.AddSeconds,
                _ => throw Wrong(rule, $"the unit {args[2]} is not DAY, MONTH, YEAR, HOUR, MINUTE or SECOND"),
            };
            return index => add((double)(index * step));
        }

        if (!decimal.TryParse(start, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
            throw Wrong(rule, $"the start {args[0]} is not a number or a date");
        return index => number + (index * step);
    }

    // Support for stress tests
    public static void Generate(int count = 1000000)
    {
        // 1. BigTable
        string bigPath = "testdata/test_stress_BigTable.csv";
        using (var sw = new System.IO.StreamWriter(bigPath))
        {
            sw.WriteLine("ID,Value,Data");
            var rnd = new Random();
            for (int i = 1; i <= count; i++)
                sw.WriteLine($"{rnd.Next(1, 1500)},Val_{i},RandomData_{rnd.Next(1000, 9999)}");
        }

        // 2. SmallTable (Expected by tests)
        string smallPath = "testdata/test_stress_SmallTable.csv";
        using (var sw = new System.IO.StreamWriter(smallPath))
        {
            sw.WriteLine("ID,Name");
            for (int i = 1; i <= 1000; i++)
                sw.WriteLine($"{i},User_{i}");
        }
    }
}
