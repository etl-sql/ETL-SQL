using System.Text.Json;
using System.Text.RegularExpressions;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Quality;

namespace ETL_SQL.Orchestrator.Storage;

/// <summary>Secret-safe, provider-neutral export/import contract for eligible Orchestrator state.</summary>
public static partial class OrchestratorPromotionPackageService
{
    public const string SchemaVersion = "etl-sql.orchestrator-promotion/v1";

    public sealed record QualityFailureRecord(long SourceRunId, string? TargetTable, string ColumnName,
        string Rule, string Action, long FailureCount, string? Owner);

    public sealed record Package(
        string SchemaVersion,
        DateTimeOffset ExportedUtc,
        IReadOnlyList<JobDefinition> Jobs,
        IReadOnlyList<ScheduleDefinition> Schedules,
        IReadOnlyList<NotificationDefinition> Notifications,
        IReadOnlyList<JobScheduleLink> JobSchedules,
        IReadOnlyList<JobNotificationLink> JobNotifications,
        IReadOnlyList<JobHistoryEntry> QualityHistory,
        IReadOnlyList<QualityFailureRecord> QualityFailures,
        IReadOnlyList<LineageHistoryEntry> LineageAndTags,
        IReadOnlyList<string> RequiredSecretReferences,
        IReadOnlyList<OrchestratorObjectGrant>? ObjectGrants = null);

    /// <summary>
    /// The tenant an import writes into, chosen by the target host. Package tenant IDs are
    /// provenance only (SA06 §4): with a target, every imported row is rewritten to it, collision
    /// checks run inside it, and a package carrying more than one source tenant is refused.
    /// </summary>
    public sealed record ImportTarget
    {
        private ImportTarget(string? tenantId) => TenantId = tenantId;

        /// <summary>The target tenant, or null for the unbound (Solo/Enterprise) scope.</summary>
        public string? TenantId { get; }

        /// <summary>The unbound scope of a single-tenant deployment.</summary>
        public static ImportTarget Unbound { get; } = new((string?)null);

        public static ImportTarget For(TenantContext tenant)
        {
            ArgumentNullException.ThrowIfNull(tenant);
            return new(tenant.Tenant.Value);
        }
    }

    public sealed record ImportResult(int Jobs, int Schedules, int Notifications, int JobSchedules,
        int JobNotifications, int QualityRuns, int QualityFailures, int LineageEntries);
    public sealed record ValidationFinding(string Code, string Severity, string Resource, string Message);
    public sealed record ValidationResult(IReadOnlyList<ValidationFinding> Findings)
    {
        public bool IsValid => Findings.All(f => !string.Equals(f.Severity, "Error", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<Package> ExportAsync(
        TenantContext tenant,
        IJobHistoryStore history,
        IJobCatalogStore catalog,
        ILineageCatalogStore lineage,
        int historyLimit = 10_000,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ct.ThrowIfCancellationRequested();
        var tenantId = tenant.Tenant.Value;

        IReadOnlyList<JobDefinition> jobs;
        if (history is ITenantJobEvidenceStore evidenceStore)
        {
            jobs = (await evidenceStore.GetAllJobsAsync(tenant)).OrderBy(j => j.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        else
        {
            jobs = (await history.GetAllJobsAsync())
                .Where(j => string.Equals(j.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(j => j.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        var tenantJobNames = jobs.Select(j => j.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var schedules = (await catalog.GetSchedulesAsync(historyLimit))
            .Where(s => string.Equals(s.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();

        var notifications = (await catalog.GetNotificationsAsync(historyLimit))
            .Where(n => string.Equals(n.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToArray();

        var jobSchedules = (await catalog.GetJobSchedulesAsync())
            .Where(l => l.JobName is not null && tenantJobNames.Contains(l.JobName))
            .OrderBy(l => l.JobName, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.ScheduleName, StringComparer.OrdinalIgnoreCase).ToArray();

        var jobNotifications = (await catalog.GetJobNotificationsAsync())
            .Where(l => l.JobName is not null && tenantJobNames.Contains(l.JobName))
            .OrderBy(l => l.JobName, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.NotificationName, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Trigger).ToArray();

        IReadOnlyList<JobHistoryEntry> runs;
        if (history is ITenantJobEvidenceStore evidenceRuns)
        {
            runs = (await evidenceRuns.GetHistoryAsync(tenant, limit: historyLimit))
                .Where(r => r.EndTime.HasValue).OrderBy(r => r.StartTime).ThenBy(r => r.Id).ToArray();
        }
        else
        {
            runs = (await history.GetHistoryAsync(limit: historyLimit))
                .Where(r => r.EndTime.HasValue && tenantJobNames.Contains(r.JobName))
                .OrderBy(r => r.StartTime).ThenBy(r => r.Id).ToArray();
        }

        var runIds = runs.Select(r => r.Id).ToHashSet();

        IReadOnlyList<QualityFailureRecord> failures;
        if (history is ITenantJobEvidenceStore evidenceFailures)
        {
            var rawFailures = new List<QualityFailureRecord>();
            foreach (var jobName in tenantJobNames)
            {
                var dqList = await evidenceFailures.GetDataQualityFailuresForJobAsync(tenant, jobName, historyLimit);
                rawFailures.AddRange(dqList.Select(f => new QualityFailureRecord(f.RunId, f.TargetTable, f.ColumnName, f.Rule, f.Action, f.FailureCount, f.Owner)));
            }
            failures = rawFailures.OrderBy(f => f.SourceRunId).ThenBy(f => f.ColumnName, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        else
        {
            failures = (await history.GetDataQualityFailuresAsync(historyLimit))
                .Where(f => runIds.Contains(f.RunId))
                .Select(f => new QualityFailureRecord(f.RunId, f.TargetTable, f.ColumnName, f.Rule, f.Action, f.FailureCount, f.Owner))
                .OrderBy(f => f.SourceRunId).ThenBy(f => f.ColumnName, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        IReadOnlyList<LineageHistoryEntry> lineageRows;
        if (lineage is ITenantLineageCatalogStore tenantLineage)
        {
            lineageRows = (await tenantLineage.GetRecentLineageAsync(tenant, historyLimit))
                .OrderBy(l => l.RunAt).ThenBy(l => l.Id).ToArray();
        }
        else
        {
            lineageRows = (await lineage.GetRecentLineageAsync(historyLimit))
                .Where(l => string.Equals(l.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(l => l.RunAt).ThenBy(l => l.Id).ToArray();
        }

        var inspectable = jobs.SelectMany(j => new[] { j.Script, j.TargetPath, j.Options })
            .Concat(notifications.SelectMany(n => new[] { n.ConnectionName, n.Recipient, n.Options }))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToArray();
        if (inspectable.Any(value => RawCredentialRegex().IsMatch(value)))
            throw new InvalidOperationException("Orchestrator promotion export refused a raw credential literal; replace it with SECRET:name.");
        var requiredSecrets = inspectable.SelectMany(value => SecretReferenceRegex().Matches(value).Select(match => match.Groups[1].Value))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

        var grants = await ExportObjectGrantsAsync(history, jobs, schedules, notifications, ct);

        return new(SchemaVersion, DateTimeOffset.UtcNow, jobs, schedules, notifications,
            jobSchedules, jobNotifications, runs, failures, lineageRows, requiredSecrets, grants);
    }

    public static async Task<Package> ExportAsync(
        IJobHistoryStore history,
        IJobCatalogStore catalog,
        ILineageCatalogStore lineage,
        int historyLimit = 10_000,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var jobs = (await history.GetAllJobsAsync()).OrderBy(j => j.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var schedules = (await catalog.GetSchedulesAsync(historyLimit)).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var notifications = (await catalog.GetNotificationsAsync(historyLimit)).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var jobSchedules = (await catalog.GetJobSchedulesAsync()).OrderBy(l => l.JobName, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.ScheduleName, StringComparer.OrdinalIgnoreCase).ToArray();
        var jobNotifications = (await catalog.GetJobNotificationsAsync()).OrderBy(l => l.JobName, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.NotificationName, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Trigger).ToArray();
        var runs = (await history.GetHistoryAsync(limit: historyLimit)).Where(r => r.EndTime.HasValue).OrderBy(r => r.StartTime).ThenBy(r => r.Id).ToArray();
        var failures = (await history.GetDataQualityFailuresAsync(historyLimit))
            .Select(f => new QualityFailureRecord(f.RunId, f.TargetTable, f.ColumnName, f.Rule, f.Action, f.FailureCount, f.Owner))
            .OrderBy(f => f.SourceRunId).ThenBy(f => f.ColumnName, StringComparer.OrdinalIgnoreCase).ToArray();
        var lineageRows = (await lineage.GetRecentLineageAsync(historyLimit)).OrderBy(l => l.RunAt).ThenBy(l => l.Id).ToArray();

        var inspectable = jobs.SelectMany(j => new[] { j.Script, j.TargetPath, j.Options })
            .Concat(notifications.SelectMany(n => new[] { n.ConnectionName, n.Recipient, n.Options }))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Cast<string>()
            .ToArray();
        if (inspectable.Any(value => RawCredentialRegex().IsMatch(value)))
            throw new InvalidOperationException("Orchestrator promotion export refused a raw credential literal; replace it with SECRET:name.");
        var requiredSecrets = inspectable.SelectMany(value => SecretReferenceRegex().Matches(value).Select(match => match.Groups[1].Value))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

        var grants = await ExportObjectGrantsAsync(history, jobs, schedules, notifications, ct);

        return new(SchemaVersion, DateTimeOffset.UtcNow, jobs, schedules, notifications,
            jobSchedules, jobNotifications, runs, failures, lineageRows, requiredSecrets, grants);
    }

    public static async Task<ImportResult> ImportAsync(
        Package package,
        IJobHistoryStore history,
        IJobCatalogStore catalog,
        ILineageCatalogStore lineage,
        IReadOnlyDictionary<string, string>? bindings = null,
        CancellationToken ct = default,
        ImportTarget? target = null)
    {
        if (!string.Equals(package.SchemaVersion, SchemaVersion, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported Orchestrator promotion schema '{package.SchemaVersion}'.");
        var map = bindings ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Bind(string value) => map.TryGetValue(value, out var replacement) ? replacement : value;

        var validation = await ValidateAsync(package, history, catalog, map, ct, target);
        if (!validation.IsValid)
            throw new InvalidOperationException(
                "Promotion import validation failed: " + string.Join("; ", validation.Findings
                    .Where(f => f.Severity == "Error").Select(f => $"{f.Resource}: {f.Message}")));
        if (target is not null)
            package = Retarget(package, target);

        // Identity is deployment-local: the package's ids belong to the source and are used only to
        // correlate its own links below. The target assigns its own on insert, so Id is cleared here.
        // Source ids of the objects this import creates, as opposed to identical ones already there.
        var created = new HashSet<(OrchestratorObjectKind Kind, string Id)>();
        foreach (var schedule in package.Schedules)
        {
            ct.ThrowIfCancellationRequested();
            var desired = schedule with { Version = 1, Id = ScheduleId.None };
            var existing = await catalog.GetScheduleAsync(schedule.TenantId, schedule.Name);
            if (existing is null)
            {
                await catalog.SaveScheduleAsync(desired);
                created.Add((OrchestratorObjectKind.Schedule, schedule.Id.Value));
            }
        }
        foreach (var notification in package.Notifications)
        {
            var desired = notification with
            {
                ConnectionName = Bind(notification.ConnectionName),
                Version = 1,
                Id = NotificationId.None
            };
            var existing = await catalog.GetNotificationAsync(notification.TenantId, notification.Name);
            if (existing is null)
            {
                await catalog.SaveNotificationAsync(desired);
                created.Add((OrchestratorObjectKind.Notification, notification.Id.Value));
            }
        }
        foreach (var job in package.Jobs)
        {
            var desired = job with
            {
                TargetPath = job.TargetPath is null ? null : Bind(job.TargetPath),
                LastRun = null,
                NextRun = null,
                IsEnabled = false,
                Version = 1,
                Id = JobId.None
            };
            var existing = await history.GetJobAsync(job.TenantId, job.Name);
            if (existing is null)
            {
                await history.SaveJobAsync(desired);
                created.Add((OrchestratorObjectKind.Job, job.Id.Value));
            }
        }

        // Links are re-resolved against the target. The package's link rows carry source ids, which
        // are matched back to the package's own definitions — unambiguous, unlike a bare name — and
        // each definition is then looked up in the target within its own tenant.
        foreach (var link in package.JobSchedules)
        {
            var sourceJob = package.Jobs.FirstOrDefault(j => j.Id == link.JobId);
            var sourceSchedule = package.Schedules.FirstOrDefault(x => x.Id == link.ScheduleId);
            if (sourceJob is null || sourceSchedule is null) continue;
            var targetJob = await history.GetJobAsync(sourceJob.TenantId, sourceJob.Name);
            var targetSchedule = await catalog.GetScheduleAsync(sourceSchedule.TenantId, sourceSchedule.Name);
            if (targetJob is null || !targetJob.Id.IsAssigned
                || targetSchedule is null || !targetSchedule.Id.IsAssigned) continue;
            await catalog.AddJobScheduleAsync(targetJob.Id, targetSchedule.Id, link.NextRun);
        }
        foreach (var link in package.JobNotifications)
        {
            var sourceJob = package.Jobs.FirstOrDefault(j => j.Id == link.JobId);
            var sourceNotification = package.Notifications.FirstOrDefault(n => n.Id == link.NotificationId);
            if (sourceJob is null || sourceNotification is null) continue;
            var targetJob = await history.GetJobAsync(sourceJob.TenantId, sourceJob.Name);
            var targetNotification =
                await catalog.GetNotificationAsync(sourceNotification.TenantId, sourceNotification.Name);
            if (targetJob is null || !targetJob.Id.IsAssigned
                || targetNotification is null || !targetNotification.Id.IsAssigned) continue;
            await catalog.AddJobNotificationAsync(targetJob.Id, targetNotification.Id, link.Trigger);
        }

        if ((package.ObjectGrants?.Count ?? 0) > 0)
        {
            if (history is not IOrchestratorAuthorizationStore authorization)
                throw new InvalidOperationException("The target store cannot import Orchestrator ACL definitions.");

            foreach (var grant in package.ObjectGrants!)
            {
                // A tenant import grants only on objects it created. An identical object the target
                // tenant already held keeps the ACL it has; the package's principals do not join it.
                if (target is not null && !created.Contains((grant.ObjectKind, grant.ObjectId))) continue;
                var targetId = await ResolveImportedObjectIdAsync(package, grant, history, catalog, ct);
                if (targetId is null) continue;
                await authorization.SaveObjectGrantAsync(grant with { ObjectId = targetId, Version = 1 }, ct);
            }
        }

        var runIds = new Dictionary<long, long>();
        foreach (var run in package.QualityHistory)
        {
            // A run keeps its tenant, and its job id is the source's: re-point it at the target's
            // job of the same name in the same tenant, or leave it unbound when there is none.
            var targetJob = await history.GetJobAsync(run.TenantId, run.JobName);
            var targetJobId = targetJob is { Id.IsAssigned: true } ? targetJob.Id : JobId.None;
            runIds[run.Id] = await history.ImportJobHistoryAsync(run with { JobId = targetJobId });
        }
        foreach (var failure in package.QualityFailures)
        {
            if (!runIds.TryGetValue(failure.SourceRunId, out var targetRun)) continue;
            await history.SaveJobDataQualityFailuresAsync(targetRun,
            [
                new DataQualityRuleFailureMetric(
                    failure.TargetTable, failure.ColumnName, failure.Rule, failure.Action,
                    failure.FailureCount, failure.Owner)
            ]);
        }

        var existingLineage = (await lineage.GetRecentLineageAsync(10_000)).Select(LineageKey).ToHashSet(StringComparer.Ordinal);
        var importedLineage = 0;
        foreach (var row in package.LineageAndTags)
        {
            var key = LineageKey(row);
            if (!existingLineage.Add(key)) continue;
            var entry = new LineageEntry(row.TargetTable, row.Operation)
            {
                TargetColumn = row.TargetColumn,
                SourceTables = row.SourceTables.ToList(),
                SourceColumns = row.SourceColumns?.ToList() ?? [],
                Metadata = new Dictionary<string, string>(row.Tags, StringComparer.OrdinalIgnoreCase),
                SourceFile = row.SourceFile,
                Line = row.Line,
                TransformationKind = Enum.TryParse<TransformationKind>(row.TransformationKind, out var kind) ? kind : TransformationKind.Unknown,
                TransformationExpression = row.TransformationExpression,
                FunctionsApplied = row.FunctionsApplied,
                DerivedFromDescriptions = row.DerivedFromDescriptions
            };
            var scriptPath = row.ScriptPath is null ? null : Bind(row.ScriptPath);
            // The untenanted overload writes the host's own partition. A row exported from a tenant
            // goes back into that tenant, the same authority the package's job rows already carry.
            if (lineage is ITenantLineageCatalogStore tenantLineage
                && TenantId.TryParse(row.TenantId, out var rowTenant)
                && !string.Equals(rowTenant.Value, UntenantedLineagePartition, StringComparison.Ordinal))
                await tenantLineage.SaveLineageAsync(
                    TenantContext.FromHostConfiguration(rowTenant.Value), [entry], row.JobName, scriptPath, row.RunAt);
            else
                await lineage.SaveLineageAsync([entry], row.JobName, scriptPath, row.RunAt);
            importedLineage++;
        }

        return new(package.Jobs.Count, package.Schedules.Count, package.Notifications.Count,
            package.JobSchedules.Count, package.JobNotifications.Count, package.QualityHistory.Count,
            package.QualityFailures.Count, importedLineage);
    }

    public static async Task<ValidationResult> ValidateAsync(
        Package package,
        IJobHistoryStore history,
        IJobCatalogStore catalog,
        IReadOnlyDictionary<string, string>? bindings = null,
        CancellationToken ct = default,
        ImportTarget? target = null)
    {
        var findings = new List<ValidationFinding>();
        if (!string.Equals(package.SchemaVersion, SchemaVersion, StringComparison.Ordinal))
        {
            findings.Add(new("OP001", "Error", "package", $"Unsupported schema '{package.SchemaVersion}'."));
            return new(findings);
        }
        if (target is not null)
        {
            // One source tenant maps onto one target tenant. Two would merge into the target, and
            // the message deliberately names neither: package tenant IDs are provenance only.
            var sourceTenants = SourceTenants(package);
            if (sourceTenants.Count > 1)
            {
                findings.Add(new("OP007", "Error", "package",
                    $"The package holds objects for {sourceTenants.Count} source tenants; a tenant import accepts one."));
                return new(findings);
            }
            // The unbound target is the single-tenant scope. A store that already partitions jobs,
            // schedules or notifications by tenant serves several tenants, and an unbound import
            // there would land outside every one of them: the caller must name the tenant.
            if (target.TenantId is null && await StoreHoldsTenantRowsAsync(history, catalog))
            {
                findings.Add(new("OP008", "Error", "target",
                    "The target store holds tenant-partitioned objects. Name the tenant to import into."));
                return new(findings);
            }
            package = Retarget(package, target);
        }
        var map = bindings ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Bind(string value) => map.TryGetValue(value, out var replacement) ? replacement : value;

        AddDuplicateFindings(package.Jobs.Select(j => j.Name), "job", findings);
        AddDuplicateFindings(package.Schedules.Select(s => s.Name), "schedule", findings);
        AddDuplicateFindings(package.Notifications.Select(n => n.Name), "notification", findings);

        foreach (var grant in package.ObjectGrants ?? [])
        {
            if (string.IsNullOrWhiteSpace(grant.PrincipalId) || string.IsNullOrWhiteSpace(grant.GrantedBy))
                findings.Add(new("OP006", "Error", $"acl:{grant.ObjectId}", "An ACL has no principal or granting authority."));
            if (!PackageContainsObject(package, grant.ObjectKind, grant.ObjectId))
                findings.Add(new("OP006", "Error", $"acl:{grant.ObjectId}", "An ACL refers to an object outside this package."));
        }

        foreach (var schedule in package.Schedules)
        {
            ct.ThrowIfCancellationRequested();
            var desired = schedule with { Version = 1, Id = ScheduleId.None };
            var existing = await catalog.GetScheduleAsync(schedule.TenantId, schedule.Name);
            if (existing is not null && existing with { Version = 1, Id = ScheduleId.None } != desired)
                findings.Add(new("OP003", "Error", $"schedule:{schedule.Name}", "A different target schedule already uses this name."));
        }
        foreach (var notification in package.Notifications)
        {
            var desired = notification with
            {
                ConnectionName = Bind(notification.ConnectionName),
                Version = 1,
                Id = NotificationId.None
            };
            var existing = await catalog.GetNotificationAsync(notification.TenantId, notification.Name);
            if (existing is not null && existing with { Version = 1, Id = NotificationId.None } != desired)
                findings.Add(new("OP003", "Error", $"notification:{notification.Name}", "A different target notification already uses this name."));
        }
        foreach (var job in package.Jobs)
        {
            var desired = job with
            {
                TargetPath = job.TargetPath is null ? null : Bind(job.TargetPath),
                LastRun = null,
                NextRun = null,
                IsEnabled = false,
                Version = 1,
                Id = JobId.None,
                // Text for listings, made from the linked schedules. It is not part of the definition.
                ScheduleLabel = null!
            };
            var existing = await history.GetJobAsync(job.TenantId, job.Name);
            if (existing is not null
                && existing with { LastRun = null, NextRun = null, Version = 1, Id = JobId.None, ScheduleLabel = null! } != desired)
                findings.Add(new("OP003", "Error", $"job:{job.Name}", "A different target job already uses this name."));
        }

        // Availability is keyed by tenant and name together. A name alone would let one tenant's job
        // satisfy another tenant's link and import a cross-tenant attachment.
        static string Key(string? tenantId, string name) =>
            (string.IsNullOrWhiteSpace(tenantId) ? string.Empty : tenantId) + "\u0000" + name.ToLowerInvariant();

        var availableJobs = package.Jobs.Select(j => Key(j.TenantId, j.Name)).ToHashSet(StringComparer.Ordinal);
        availableJobs.UnionWith((await history.GetAllJobsAsync()).Select(j => Key(j.TenantId, j.Name)));
        var availableSchedules = package.Schedules.Select(x => Key(x.TenantId, x.Name)).ToHashSet(StringComparer.Ordinal);
        availableSchedules.UnionWith((await catalog.GetSchedulesAsync()).Select(x => Key(x.TenantId, x.Name)));
        var availableNotifications = package.Notifications.Select(n => Key(n.TenantId, n.Name)).ToHashSet(StringComparer.Ordinal);
        availableNotifications.UnionWith((await catalog.GetNotificationsAsync()).Select(n => Key(n.TenantId, n.Name)));
        foreach (var link in package.JobSchedules)
        {
            var sourceJob = package.Jobs.FirstOrDefault(j => j.Id == link.JobId);
            var sourceSchedule = package.Schedules.FirstOrDefault(x => x.Id == link.ScheduleId);
            var label = $"job-schedule:{link.JobName ?? link.JobId.ToString()}/{link.ScheduleName ?? link.ScheduleId.ToString()}";
            if (sourceJob is null || sourceSchedule is null)
            {
                findings.Add(new("OP004", "Error", label, "The link does not reference objects carried in this package."));
                continue;
            }
            if (!availableJobs.Contains(Key(sourceJob.TenantId, sourceJob.Name))
                || !availableSchedules.Contains(Key(sourceSchedule.TenantId, sourceSchedule.Name)))
                findings.Add(new("OP004", "Error", label, "The referenced job or schedule is absent."));
        }
        foreach (var link in package.JobNotifications)
        {
            var sourceJob = package.Jobs.FirstOrDefault(j => j.Id == link.JobId);
            var sourceNotification = package.Notifications.FirstOrDefault(n => n.Id == link.NotificationId);
            var label = $"job-notification:{link.JobName ?? link.JobId.ToString()}/{link.NotificationName ?? link.NotificationId.ToString()}";
            if (sourceJob is null || sourceNotification is null)
            {
                findings.Add(new("OP004", "Error", label, "The link does not reference objects carried in this package."));
                continue;
            }
            if (!availableJobs.Contains(Key(sourceJob.TenantId, sourceJob.Name))
                || !availableNotifications.Contains(Key(sourceNotification.TenantId, sourceNotification.Name)))
                findings.Add(new("OP004", "Error", label, "The referenced job or notification is absent."));
        }

        var inspectable = package.Jobs.SelectMany(j => new[] { j.Script, j.TargetPath, j.Options })
            .Concat(package.Notifications.SelectMany(n => new[] { n.ConnectionName, n.Recipient, n.Options }))
            .Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>();
        if (inspectable.Any(value => RawCredentialRegex().IsMatch(value)))
            findings.Add(new("OP005", "Error", "package", "Raw credential material is not importable; use SECRET:name."));

        return new(findings.OrderBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.Resource, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public static async Task WriteAsync(Package package, Stream destination, CancellationToken ct = default) =>
        await JsonSerializer.SerializeAsync(destination, package, JsonOptions, ct);

    public static async Task<Package> ReadAsync(Stream source, CancellationToken ct = default) =>
        await JsonSerializer.DeserializeAsync<Package>(source, JsonOptions, ct)
        ?? throw new InvalidDataException("The Orchestrator promotion package is empty or invalid.");

    /// <summary>The partition the untenanted lineage overload writes (the column's default).</summary>
    private const string UntenantedLineagePartition = "portal-host";

    /// <summary>
    /// The distinct source tenants a package carries, across every collection that has its own
    /// tenant. Null and empty are the unbound scope; for lineage alone, so is the untenanted
    /// partition. Links, quality failures and grants attach through these rows.
    /// </summary>
    private static HashSet<string> SourceTenants(Package package)
    {
        static string Key(string? tenantId) => tenantId?.Trim() ?? string.Empty;
        static string LineageTenant(string? tenantId) =>
            string.Equals(tenantId?.Trim(), UntenantedLineagePartition, StringComparison.Ordinal) ? string.Empty : Key(tenantId);

        return package.Jobs.Select(j => Key(j.TenantId))
            .Concat(package.Schedules.Select(s => Key(s.TenantId)))
            .Concat(package.Notifications.Select(n => Key(n.TenantId)))
            .Concat(package.QualityHistory.Select(r => Key(r.TenantId)))
            .Concat(package.LineageAndTags.Select(l => LineageTenant(l.TenantId)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the target store already holds a job, schedule or notification in a named tenant,
    /// which marks it as a tenant-partitioned (Shared) store.
    /// </summary>
    private static async Task<bool> StoreHoldsTenantRowsAsync(IJobHistoryStore history, IJobCatalogStore catalog)
    {
        static bool Named(string? tenantId) => !string.IsNullOrWhiteSpace(tenantId);
        return (await history.GetAllJobsAsync()).Any(j => Named(j.TenantId))
            || (await catalog.GetSchedulesAsync(int.MaxValue)).Any(s => Named(s.TenantId))
            || (await catalog.GetNotificationsAsync(int.MaxValue)).Any(n => Named(n.TenantId));
    }

    /// <summary>Rewrites every tenant-bearing row to the import target's tenant.</summary>
    private static Package Retarget(Package package, ImportTarget target)
    {
        var tenant = target.TenantId;
        return package with
        {
            Jobs = [.. package.Jobs.Select(j => j with { TenantId = tenant })],
            Schedules = [.. package.Schedules.Select(s => s with { TenantId = tenant })],
            Notifications = [.. package.Notifications.Select(n => n with { TenantId = tenant })],
            QualityHistory = [.. package.QualityHistory.Select(r => r with { TenantId = tenant })],
            LineageAndTags = [.. package.LineageAndTags.Select(l => l with { TenantId = tenant ?? UntenantedLineagePartition })]
        };
    }

    private static string LineageKey(LineageHistoryEntry row) => string.Join("\u001f",
        row.TenantId, row.RunAt.ToUniversalTime().ToString("O"), row.JobName, row.ScriptPath, row.TargetTable,
        row.TargetColumn, row.Operation, row.SourceFile, row.Line.ToString());

    private static void AddDuplicateFindings(IEnumerable<string> names, string kind, List<ValidationFinding> findings)
    {
        foreach (var duplicate in names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
            findings.Add(new("OP002", "Error", $"{kind}:{duplicate.Key}", "The package contains a duplicate logical identity."));
    }

    private static async Task<IReadOnlyList<OrchestratorObjectGrant>> ExportObjectGrantsAsync(
        IJobHistoryStore history,
        IReadOnlyList<JobDefinition> jobs,
        IReadOnlyList<ScheduleDefinition> schedules,
        IReadOnlyList<NotificationDefinition> notifications,
        CancellationToken ct)
    {
        if (history is not IOrchestratorAuthorizationStore authorization) return [];
        var objectIds = jobs.Where(x => x.Id.IsAssigned).Select(x => x.Id.Value)
            .Concat(schedules.Where(x => x.Id.IsAssigned).Select(x => x.Id.Value))
            .Concat(notifications.Where(x => x.Id.IsAssigned).Select(x => x.Id.Value))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal);
        var grants = new List<OrchestratorObjectGrant>();
        foreach (var objectId in objectIds)
        {
            ct.ThrowIfCancellationRequested();
            grants.AddRange(await authorization.GetObjectGrantsAsync(objectId, ct));
        }
        return grants.OrderBy(x => x.ObjectId, StringComparer.Ordinal)
            .ThenBy(x => x.PrincipalKind).ThenBy(x => x.PrincipalId, StringComparer.Ordinal).ToArray();
    }

    private static bool PackageContainsObject(Package package, OrchestratorObjectKind kind, string objectId) =>
        kind switch
        {
            OrchestratorObjectKind.Job => package.Jobs.Any(x => x.Id.Value == objectId),
            OrchestratorObjectKind.Schedule => package.Schedules.Any(x => x.Id.Value == objectId),
            OrchestratorObjectKind.Notification => package.Notifications.Any(x => x.Id.Value == objectId),
            _ => false
        };

    private static async Task<string?> ResolveImportedObjectIdAsync(
        Package package,
        OrchestratorObjectGrant grant,
        IJobHistoryStore history,
        IJobCatalogStore catalog,
        CancellationToken ct)
    {
        switch (grant.ObjectKind)
        {
            case OrchestratorObjectKind.Job:
                {
                    var source = package.Jobs.SingleOrDefault(x => x.Id.Value == grant.ObjectId);
                    return source is null ? null : (await history.GetJobAsync(source.TenantId, source.Name))?.Id.Value;
                }
            case OrchestratorObjectKind.Schedule:
                {
                    var source = package.Schedules.SingleOrDefault(x => x.Id.Value == grant.ObjectId);
                    return source is null ? null : (await catalog.GetScheduleAsync(source.TenantId, source.Name))?.Id.Value;
                }
            case OrchestratorObjectKind.Notification:
                {
                    var source = package.Notifications.SingleOrDefault(x => x.Id.Value == grant.ObjectId);
                    return source is null ? null : (await catalog.GetNotificationAsync(source.TenantId, source.Name))?.Id.Value;
                }
            default:
                ct.ThrowIfCancellationRequested();
                return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [GeneratedRegex(@"\bSECRET:([A-Za-z0-9._-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretReferenceRegex();
    [GeneratedRegex(@"\b(?:PASSWORD|API_KEY|TOKEN|CLIENT_SECRET|PRIVATE_KEY)\s*=\s*'(?!SECRET:|ENC:)[^']+'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawCredentialRegex();
}
