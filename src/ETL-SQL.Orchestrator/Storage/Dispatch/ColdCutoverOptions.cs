namespace ETL_SQL.Orchestrator.Storage.Dispatch;

/// <summary>
/// Configuration for durable cold-worker dispatch cutover (<c>Orchestration:DurableDispatch</c>).
/// Defaults to disabled (<see cref="Enabled"/> = <c>false</c>) until activation is explicitly authorized.
/// </summary>
internal sealed class ColdCutoverOptions
{
    public const string SectionPath = "Orchestration:DurableDispatch";

    public bool Enabled { get; set; }
    public string? NodeId { get; set; }
    public string? RunRoot { get; set; }
    public string? QuarantineRoot { get; set; }
    public TimeSpan AuditSweepInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan RetentionWindow { get; set; } = TimeSpan.FromDays(30);
    public string PortalConsumerId { get; set; } = "portal-completions";

    internal void ValidateWhenEnabled()
    {
        if (!Enabled)
            return;

        if (string.IsNullOrWhiteSpace(NodeId))
            throw new InvalidOperationException($"{SectionPath}:NodeId is required when durable dispatch is enabled.");

        if (string.IsNullOrWhiteSpace(RunRoot) || !Path.IsPathFullyQualified(RunRoot))
            throw new InvalidOperationException($"{SectionPath}:RunRoot must be an absolute path when durable dispatch is enabled.");

        if (string.IsNullOrWhiteSpace(QuarantineRoot) || !Path.IsPathFullyQualified(QuarantineRoot))
            throw new InvalidOperationException($"{SectionPath}:QuarantineRoot must be an absolute path when durable dispatch is enabled.");

        var normalizedRun = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RunRoot));
        var normalizedQuarantine = Path.TrimEndingDirectorySeparator(Path.GetFullPath(QuarantineRoot));
        if (Path.GetPathRoot(normalizedRun) == normalizedRun
            || Path.GetPathRoot(normalizedQuarantine) == normalizedQuarantine
            || IsWithin(normalizedRun, normalizedQuarantine)
            || IsWithin(normalizedQuarantine, normalizedRun))
        {
            throw new InvalidOperationException(
                $"{SectionPath}:RunRoot and QuarantineRoot must be separate private directories.");
        }

        if (AuditSweepInterval <= TimeSpan.Zero)
            throw new InvalidOperationException($"{SectionPath}:AuditSweepInterval must be positive.");

        if (RetentionWindow <= TimeSpan.Zero)
            throw new InvalidOperationException($"{SectionPath}:RetentionWindow must be positive.");

        if (string.IsNullOrWhiteSpace(PortalConsumerId))
            throw new InvalidOperationException($"{SectionPath}:PortalConsumerId must not be empty.");
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
