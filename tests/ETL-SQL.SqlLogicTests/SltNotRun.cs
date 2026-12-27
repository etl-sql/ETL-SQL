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
        new("datafusion/", "#522", 2, "A query that makes no sense, but runs here."),
        new("datafusion/", "::", 2, "A cast with :: at a place where ETL-SQL has only CAST."),
        new("datafusion/", "EXPLAIN", 46, "The plan is different in every database."),
        new("datafusion/", "GROUPING_ID", 5, "GROUPING_ID, and GROUPING with several arguments or none."),
        new("datafusion/", "WITH", 3, "VALUES, MATERIALIZED, or a second WITH at a place where ETL-SQL does not have it."),
        new("datafusion/", "accepted", 4, "An error there, and a right answer here: more than 64 keys in GROUPING SETS, and the text TRUE as a condition."),
        new("datafusion/", "answer", 1, "NULL comes first in ORDER BY x DESC of a window there, and last here."),
        new("datafusion/", "file", 19, "A CSV or Parquet file that the test of the other project writes, or a table that reads it."),
        new("datafusion/", "join", 4, "NATURAL SEMI, NATURAL ANTI, RIGHT SEMI and RIGHT ANTI JOIN."),
        new("datafusion/", "names", 4, "Names in quotes are case-sensitive in DataFusion, so \"T1\" and t1 are two tables there."),
        new("datafusion/", "series", 23, "range(), or a function in FROM whose alias names its columns."),
        new("datafusion/", "setting", 28, "SET, RESET or PRAGMA of a setting that only that database has. The queries after it run with our settings."),
        new("datafusion/", "syntax", 12, "Other syntax that ETL-SQL does not have, such as PREPARE, DISTINCT ON, == and JOIN without ON."),
        new("datafusion/", "type", 27, "A list, struct, dictionary or unsigned type, or a table that needs one."),
        new("duckdb/", "#520", 1, "HAVING cannot use a GROUP BY expression with an operator."),
        new("duckdb/", "#521", 1, "A constant key keeps its value in the grouping sets without it."),
        new("duckdb/", "#522", 1, "A query that makes no sense, but runs here."),
        new("duckdb/", "#523", 11, "FILTER on a function that is not an aggregate is ignored."),
        new("duckdb/", "::", 14, "A cast with :: at a place where ETL-SQL has only CAST."),
        new("duckdb/", "EXPLAIN", 4, "The plan is different in every database."),
        new("duckdb/", "GROUPING_ID", 15, "GROUPING_ID, and GROUPING with several arguments or none."),
        new("duckdb/", "WITH", 17, "VALUES, MATERIALIZED, or a second WITH at a place where ETL-SQL does not have it."),
        new("duckdb/", "accepted", 8, "An error there, and a right answer here: window functions with GROUP BY ALL, and GROUPING of an alias."),
        new("duckdb/", "alias", 5, "A subquery that uses an alias of the outer select list."),
        new("duckdb/", "answer", 6, "For DuckDB, two select items with the same expression are two keys in GROUPING SETS. Here they are one. Of two items with the same alias, DuckDB takes the last and ETL-SQL the first."),
        new("duckdb/", "argument order", 13, "ORDER BY or IGNORE NULLS inside the parentheses of a function. ETL-SQL has WITHIN GROUP, and IGNORE NULLS after the parentheses."),
        new("duckdb/", "column", 7, "The hidden column rowid, and computed columns."),
        new("duckdb/", "grouping list", 33, "Several lists in one GROUP BY, such as CUBE (a), CUBE (b), and lists inside lists."),
        new("duckdb/", "interval", 3, "A window frame with an interval as its distance."),
        new("duckdb/", "join", 4, "NATURAL SEMI, NATURAL ANTI, RIGHT SEMI and RIGHT ANTI JOIN."),
        new("duckdb/", "sequence", 15, "CREATE SEQUENCE and its functions."),
        new("duckdb/", "series", 28, "range(), or a function in FROM whose alias names its columns."),
        new("duckdb/", "setting", 31, "SET, RESET or PRAGMA of a setting that only that database has. The queries after it run with our settings."),
        new("duckdb/", "syntax", 12, "Other syntax that ETL-SQL does not have, such as PREPARE, DISTINCT ON, == and JOIN without ON."),
        new("duckdb/", "type", 21, "A list, struct, dictionary or unsigned type, or a table that needs one."),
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
        const string note = "# not run: ";
        string? reason = null;
        var causes = new Dictionary<string, int>();
        var guards = new List<string>();
        var (isEmpty, isHalted) = (true, false);
        foreach (var line in lines)
        {
            isEmpty = false;
            // The imported files of DuckDB and DataFusion name the reason above the record.
            if (line.StartsWith(note, StringComparison.Ordinal)) reason = line[note.Length..].Trim();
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
            var given = reason;
            reason = null;
            if (given != null) Add(stops.Count > 0 ? given : $"{given} is a reason for a record that runs");
            else if (isHalted) Add("after halt");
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
