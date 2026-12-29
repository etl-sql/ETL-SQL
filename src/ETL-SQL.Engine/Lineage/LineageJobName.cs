using System;
using System.Collections.Generic;
using System.IO;

namespace ETL_SQL.Engine.Lineage;

/// <summary>
/// The OpenLineage <c>job.name</c> of a run, from explicit identity only: the run's job name, then the script's declared
/// <c>@job</c>, then its declared <c>@name</c>, then the script file's name without directory or extension, then
/// <see cref="Anonymous"/>. Never the script's <c>@author</c>, and never the account the process runs as.
/// </summary>
/// <remarks>
/// A file-name stem and <see cref="Anonymous"/> are not unique: two scripts with the same file name in different
/// folders, or any two scripts run without a file, share a job name. Declare <c>@job</c> where that matters.
/// </remarks>
public static class LineageJobName
{
    /// <summary>The job name of a run with no job, no declared identity and no script file.</summary>
    public const string Anonymous = "etl-sql-script";

    public static string Resolve(string? jobName, IReadOnlyDictionary<string, string>? metadata, string? scriptPath)
    {
        if (Declared(jobName) is { } job) return job;
        if (metadata is not null)
        {
            if (metadata.TryGetValue("job", out var declaredJob) && Declared(declaredJob) is { } fromJob) return fromJob;
            if (metadata.TryGetValue("name", out var declaredName) && Declared(declaredName) is { } fromName) return fromName;
        }
        // COMPAT_BREAK: 0.24 — the name could default to the operating-system user name.
        return FileStem(scriptPath) ?? Anonymous;
    }

    /// <summary>The file name of a script path without any directory, drive, share or extension; null when nothing usable is left.</summary>
    public static string? FileStem(string? scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return null;
        // Both separators, whatever the host: a path recorded on one platform may be exported on another.
        var last = scriptPath.Replace('\\', '/');
        var slash = last.LastIndexOf('/');
        if (slash >= 0) last = last[(slash + 1)..];
        var colon = last.LastIndexOf(':');
        if (colon >= 0) last = last[(colon + 1)..];
        var stem = Path.GetFileNameWithoutExtension(last).Trim();
        return stem.Length == 0 || stem is "." or ".." ? null : stem;
    }

    private static string? Declared(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
