namespace ETL_SQL.SqlLogicTests;

/// <summary>Everything in tests/slt_data that no lane runs, with the number of records and the reason (#348).</summary>
internal static class SltNotRun
{
    internal sealed record Entry(string Path, string Cause, int Records, string Reason);

    private const string OtherSyntax = "The same check follows in the syntax of the other databases, and that one runs.";
    private const string OtherHalt = "It stops the file only for this database.";

    /// <summary>A path that ends with / stands for the whole folder.</summary>
    internal static readonly IReadOnlyList<Entry> Entries =
    [
        new("evidence/slt_lang_aggfunc.test", "skipif etlsql query", 14, "SQLite counts text as 0 in sums, compares text in an INTEGER result, and has an INTEGER of 64 bits. This engine gives an error."),
        new("evidence/slt_lang_aggfunc.test", "skipif etlsql statement", 3, "INTEGER has 32 bits here, and GROUP_CONCAT takes a separator with DISTINCT, which SQLite refuses."),
        new("evidence/in1.test", "onlyif sqlite query", 82, "IN with an empty list or with only a table name, which is syntax of SQLite."),
        new("evidence/in1.test", "onlyif mysql statement", 2, "MySQL needs a length for a key on text. " + OtherSyntax),
        new("evidence/in1.test", "onlyif mssql halt", 1, OtherHalt),
        new("evidence/in1.test", "onlyif oracle halt", 1, OtherHalt),
        new("evidence/in2.test", "onlyif oracle statement", 1, OtherSyntax),
        new("evidence/slt_lang_createview.test", "onlyif mssql statement", 2, "SQL Server lets a view change its table."),
        new("evidence/slt_lang_createview.test", "onlyif sqlite statement", 8, "Temporary views, and errors that only SQLite must give for changes through a view. The file also checks such an error for every database."),
        new("evidence/slt_lang_reindex.test", "onlyif mssql halt", 1, OtherHalt),
        new("evidence/slt_lang_reindex.test", "onlyif mysql halt", 1, OtherHalt),
        new("evidence/slt_lang_reindex.test", "onlyif oracle halt", 1, OtherHalt),
        new("evidence/slt_lang_replace.test", "onlyif mssql halt", 1, OtherHalt),
        new("evidence/slt_lang_replace.test", "onlyif oracle halt", 1, OtherHalt),
        new("index/", "onlyif mssql statement", 14580, OtherSyntax),
        new("index/", "onlyif mysql query", 41375, "DIV and CAST AS SIGNED of MySQL. " + OtherSyntax),
        new("index/", "skipif etlsql query", 10, "They divide by zero and compare the result with NULL. SQLite gives NULL for the division, and this engine gives an error."),
        new("index/view/10/slt_good_0.test", "empty", 1, "The file is also empty in the SQLite project.")
    ];

    /// <summary>Counts the records of a file that do not run, by cause. It reads only the headers, because the corpus has 2 million records.</summary>
    internal static Dictionary<string, int> Count(IEnumerable<string> lines, string engine)
    {
        var causes = new Dictionary<string, int>();
        var guards = new List<string>();
        var (isEmpty, isHalted) = (true, false);
        foreach (var line in lines)
        {
            isEmpty = false;
            var isGuard = Starts(line, "skipif") || Starts(line, "onlyif");
            if (!isGuard && !Starts(line, "statement") && !Starts(line, "query") && !Starts(line, "halt")) continue;
            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (isGuard)
            {
                var isOurs = words.Length > 1 && words[1].Equals(engine, StringComparison.OrdinalIgnoreCase);
                guards.Add(words[0] == "onlyif" == isOurs ? "" : $"{words[0]} {words.ElementAtOrDefault(1)}");
                continue;
            }
            var stops = guards.Where(guard => guard.Length > 0).ToList();
            guards.Clear();
            if (isHalted) Add("after halt");
            else if (stops.Count > 0) Add($"{string.Join(" + ", stops)} {words[0]}");
            else if (words[0] == "halt") isHalted = true;
        }
        if (isEmpty) Add("empty");
        return causes;

        void Add(string cause) => causes[cause] = causes.GetValueOrDefault(cause) + 1;
        static bool Starts(string line, string word) =>
            line.StartsWith(word, StringComparison.Ordinal) && (line.Length == word.Length || char.IsWhiteSpace(line[word.Length]));
    }
}
