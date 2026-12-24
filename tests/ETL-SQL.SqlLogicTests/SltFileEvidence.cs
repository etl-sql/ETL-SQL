using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ETL_SQL.SqlLogicTests;

/// <summary>
/// Writes one line per file (records, failures, seconds) and one per failed record, while the run goes on. Without a folder
/// it writes nothing.
/// </summary>
internal sealed class SltFileEvidence
{
    private readonly object _lock = new();
    private readonly string? _folder;

    public SltFileEvidence(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        _folder = folder;
        Directory.CreateDirectory(folder);
    }

    public void AddFile(string path, int records, int failed, TimeSpan elapsed) =>
        Append("slt-files.tsv", ShortPath(path), records.ToString(CultureInfo.InvariantCulture),
            failed.ToString(CultureInfo.InvariantCulture), elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture));

    public void AddFailure(string path, SltRecord record, Exception error) =>
        Append("slt-failures.tsv", ShortPath(path), record.LineNumber.ToString(CultureInfo.InvariantCulture),
            record.Type.ToString(), error.Message, record.Sql ?? "");

    public void AddTextAsInteger(string path, int queries)
    {
        if (queries > 0) Append("slt-text-as-integer.tsv", ShortPath(path), queries.ToString(CultureInfo.InvariantCulture));
    }

    private void Append(string file, params string[] values)
    {
        if (_folder == null) return;
        var line = string.Join('\t', values.Select(value => value.ReplaceLineEndings(" ").Replace('\t', ' ')));
        lock (_lock) File.AppendAllText(Path.Combine(_folder, file), line + "\n");
    }

    private static string ShortPath(string path)
    {
        path = path.Replace('\\', '/');
        var start = path.LastIndexOf("/slt_data/", StringComparison.OrdinalIgnoreCase);
        return start < 0 ? path : path[(start + "/slt_data/".Length)..];
    }
}
