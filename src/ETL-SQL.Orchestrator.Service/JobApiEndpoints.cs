using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Diagnostics;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Observability;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Engine.Scheduling;
using ETL_SQL.Orchestrator.Channels;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Reporting;
using ETL_SQL.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Orchestrator.Service
{
    /// <summary>
    /// Minimal-API endpoints exposed by the Orchestrator Service over HTTP.
    ///
    /// Ad-hoc execution routes (all require X-Orchestrator-Key header):
    ///   POST   /jobs          — submit a script for ad-hoc execution
    ///   DELETE /jobs/{id}     — cancel a running or queued ad-hoc job
    ///   GET    /jobs/{id}     — get the status of an ad-hoc job
    ///   GET    /health        — liveness probe (always 200 OK, no auth)
    ///   GET    /metrics       — concurrency metrics (no auth)
    ///
    /// Scheduled job management (all require X-Orchestrator-Key header):
    ///   GET    /api/scheduled-jobs              — list all jobs (enabled + disabled)
    ///   POST   /api/scheduled-jobs              — create a job
    ///   PUT    /api/scheduled-jobs/{name}       — update a job (enable/disable/reschedule)
    ///   DELETE /api/scheduled-jobs/{name}       — delete job and its history
    ///   GET    /api/scheduled-jobs/{name}/history — execution history for a job
    ///   POST   /api/scheduled-jobs/{name}/trigger — trigger an immediate out-of-schedule run
    ///   POST   /api/scheduled-jobs/{name}/kill    — cancel the currently running instance
    ///   GET    /api/data-quality/status           — canonical counts-only run quality status
    ///   GET    /api/data-quality/failures         — normalized rule failure counts
    ///   GET    /api/scripts                     — list .etlsql files under ScriptRoot
    ///   GET    /api/scripts/content             — read script file content (?path=relative)
    ///
    /// Service management (require X-Orchestrator-Key header):
    ///   GET    /management/status  — uptime, version, process info
    ///   POST   /management/stop    — graceful stop (OS supervisor restarts)
    /// </summary>
    public static partial class JobApiEndpoints
    {
        private static readonly ConcurrentDictionary<string, JobEntry> _jobs = new();
        private static readonly DateTime _startTime = DateTime.UtcNow;
        private static readonly TimeSpan AdHocJobTtl = TimeSpan.FromHours(1);

        private static void EvictStaleAdHocJobs()
        {
            var cutoff = DateTimeOffset.UtcNow - AdHocJobTtl;
            foreach (var kvp in _jobs)
            {
                if (kvp.Value.CompletedAt.HasValue && kvp.Value.CompletedAt.Value < cutoff)
                {
                    _jobs.TryRemove(kvp.Key, out _);
                }
            }

            if (_jobs.Count > 1000)
            {
                var excess = _jobs.Values
                    .Where(j => j.CompletedAt.HasValue)
                    .OrderBy(j => j.CompletedAt!.Value)
                    .Take(_jobs.Count - 1000)
                    .ToList();

                foreach (var old in excess)
                {
                    _jobs.TryRemove(old.JobId, out _);
                }
            }
        }

        public static void MapJobApi(this IEndpointRouteBuilder app)
        {
            // ── Health & Metrics (no auth required — liveness/readiness probes) ─
            // The authorization mode is reported here because it is otherwise invisible: it is usually
            // inferred from the bind address rather than configured, and a service that guessed wrong
            // still answers every request happily. Named only — the evidence behind the warning names
            // listen addresses, which an unauthenticated probe has no business reading.
            app.MapGet("/health", (IConfiguration cfg) =>
            {
                var authorization = OrchestratorAuthorizationMode.Resolve(cfg);
                return Results.Ok(new
                {
                    Status = "Healthy",
                    AuthorizationMode = authorization.Name,
                    RequiresCallerIdentity = !authorization.IsLegacy,
                    LegacyModeOnSharedDeployment = authorization.RequiresOperatorAttention
                });
            }).WithName("health");

            // Readiness: 503 while the job store cannot be read, so load balancers fail closed during a
            // shared-database outage. /health above stays liveness-only (restart policies use it).
            app.MapGet("/health/ready", async (IOrchestratorReadinessProbe probe, HttpContext ctx) =>
                await OrchestratorReadiness.IsReadyAsync(probe, ctx.RequestAborted)
                    ? Results.Ok(new { Status = "Ready" })
                    : Results.Json(new { Status = "NotReady", Reason = "job-store-unavailable" },
                        statusCode: StatusCodes.Status503ServiceUnavailable)).WithName("health-ready");

            app.MapGet("/metrics", (SchedulerService scheduler, ChildProcessTracker tracker) =>
            {
                var m = scheduler.GetMetrics();
                return Results.Ok(new
                {
                    active_jobs = m.ActiveJobs,
                    queued_jobs = m.QueuedJobs,
                    max_jobs = m.MaxJobs,
                    available_slots = m.AvailableSlots,
                    active_processes = tracker.ActiveCount
                });
            }).WithName("getMetrics");

            app.MapGet("/metrics/prometheus", async (
                SchedulerService scheduler,
                ChildProcessTracker tracker,
                IJobHistoryStore historyStore,
                IServiceProvider services) =>
            {
                var m = scheduler.GetMetrics();
                return Results.Text(
                    await BuildPrometheusMetricsAsync(
                        m,
                        tracker.ActiveCount,
                        historyStore,
                        services.GetService<IHostMetricsStore>()),
                    "text/plain; version=0.0.4; charset=utf-8");
            }).WithName("getPrometheusMetrics");

            // Platform lifecycle is deliberately not a tenant-admin API. The ordinary API key is
            // necessary but insufficient: the Portal must also issue a short-lived signed identity
            // assertion whose subject type and role identify attributed platform automation and
            // whose tenant is fixed by the signed organization-policy grant.
            app.MapPost("/api/platform/shared-tenants/lifecycle", async (
                HttpContext ctx,
                IConfiguration cfg,
                ISharedTenantLifecycleStore store,
                ISandboxAdmissionLedger admissions,
                SharedTenantLifecycleRequest request,
                CancellationToken cancellationToken) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var caller = RequestCaller(ctx);
                if (!string.Equals(caller.SubjectType, "platform", StringComparison.Ordinal)
                    || !caller.IsInRole("PlatformLifecycle")
                    || string.IsNullOrWhiteSpace(caller.TenantId))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                try
                {
                    if (!Enum.TryParse<SharedTenantLifecycleKind>(request.Kind, true, out var kind))
                        return Results.BadRequest(new { Error = "Lifecycle kind must be Provision, Upgrade, or Delete." });
                    var tenantContext = TenantContext.FromVerifiedCredential(caller.TenantId);
                    var activeAdmissions = 0;
                    if (kind != SharedTenantLifecycleKind.Provision)
                    {
                        await admissions.CancelTenantQueuedAsync(tenantContext, cancellationToken);
                        activeAdmissions = (await admissions.ListTenantOpenAsync(
                                tenantContext, cancellationToken))
                            .Count(value => value.State is SandboxAdmissionState.Active
                                or SandboxAdmissionState.Retained);
                    }
                    var result = await store.ApplySharedTenantLifecycleAsync(
                        tenantContext,
                        new SharedTenantLifecycleCommand(
                            request.OperationId, kind, caller.SubjectId,
                            request.AuthorizationReference, request.TargetRelease,
                            request.MaxConcurrentJobs, request.MaxStorageMb,
                            request.MaxReportSessions, DateTimeOffset.UtcNow,
                            activeAdmissions),
                        cancellationToken);
                    if (kind == SharedTenantLifecycleKind.Delete && result.Status == "Completed")
                        await admissions.PurgeTenantTerminalAsync(tenantContext, cancellationToken);
                    return result.Status == "Draining"
                        ? Results.Accepted(value: result)
                        : Results.Ok(result);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { Error = ex.Message });
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Conflict(new { Error = ex.Message });
                }
                catch (UnauthorizedAccessException)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }).WithName("applySharedTenantLifecycle");

            // ── Ad-hoc job execution (authenticated — see ApiKeyDenied) ──────────
            app.MapPost("/jobs", async (HttpContext ctx, IConfiguration cfg, JobSubmitRequest request, IServiceScopeFactory scopeFactory, ILogger<Program> logger) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (AdHocExecutionDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                EvictStaleAdHocJobs();

                var caller = RequestCaller(ctx);
                var executionIdentity = ToExecutionIdentity(caller);
                if (await DispatchCutoverEndpoints.TryRouteAdHocAsync(ctx, request.ScriptText, request.Label, executionIdentity, ctx.RequestAborted) is { } cutoverResult)
                    return cutoverResult;

                // The id is the only handle to the run, so it is the whole GUID: eight hex digits
                // could be guessed by another caller on a shared host.
                var jobId = Guid.NewGuid().ToString("N");
                var cts = new CancellationTokenSource();
                var entry = new JobEntry(jobId, cts, ctx.TraceIdentifier, caller.PrincipalKey, caller.TenantId);
                _jobs[jobId] = entry;

                logger.LogInformation("Job {JobId} submitted by {Actor} (label={Label})", jobId,
                    caller.AuditActor, ETL_SQL.Core.Common.LogSanitizer.Clean(request.Label));
                _ = RunJobAsync(entry, request, executionIdentity, scopeFactory, logger, cts.Token)
                    .ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            var error = SecretRedactor.Redact(t.Exception?.InnerException?.Message ?? "Unexpected job execution fault.");
                            if (entry.TryFinish(JobRunStatus.Failed, error))
                                logger.LogError("Job {JobId} faulted: {Message}", entry.JobId, error);
                        }
                    }, TaskContinuationOptions.OnlyOnFaulted);

                return Results.Accepted($"/jobs/{jobId}", new { JobId = jobId });
            }).WithName("submitJob");

            app.MapDelete("/jobs/{id}", (string id, HttpContext ctx, IConfiguration cfg, ILogger<Program> logger) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();

                // Another tenant's job answers as no job does, administrator or not.
                if (!_jobs.TryGetValue(id, out var entry) || !SameAdHocTenant(RequestCaller(ctx), entry))
                    return Results.NotFound(new { Error = $"Job '{id}' not found." });
                if (!CanAccessAdHoc(RequestCaller(ctx), entry))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                logger.LogInformation("Cancelling job {JobId} by {Actor}",
                    ETL_SQL.Core.Common.LogSanitizer.Clean(id), RequestActor(ctx));
                // Reports the status the job actually holds: a job that already finished is not
                // rewritten to Cancelled, and is not reported as cancelled either.
                return Results.Ok(new { JobId = id, Status = entry.Cancel().ToString() });
            }).WithName("cancelJob");

            app.MapGet("/jobs/{id}", (string id, HttpContext ctx, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();

                if (!_jobs.TryGetValue(id, out var entry) || !SameAdHocTenant(RequestCaller(ctx), entry))
                    return Results.NotFound(new { Error = $"Job '{id}' not found." });
                if (!CanAccessAdHoc(RequestCaller(ctx), entry))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var includeSensitivePayload = ApiKeyAcceptedForSensitivePayload(ctx, cfg);
                return Results.Ok(new JobStatusResponse
                {
                    JobId = entry.JobId,
                    Status = entry.Status,
                    RowsProcessed = entry.RowsProcessed,
                    ExecutionTimeMs = entry.ExecutionTimeMs,
                    PeakMemoryBytes = entry.PeakMemoryBytes,
                    CpuTimeSeconds = entry.CpuTimeSeconds,
                    ErrorMessage = entry.ErrorMessage,
                    ReportManifestJson = includeSensitivePayload ? entry.ReportManifestJson : null,
                    SharedConnectionDependencies = includeSensitivePayload ? entry.SharedConnectionDependencies : null
                });
            }).WithName("getJobStatus");

            // ── Scheduled job management ──────────────────────────────────────

            app.MapScheduledJobActivity();
            app.MapJobRevisionRuns();
            app.MapJobToolApproval();
            app.MapPortalBridgeEndpoints();

            app.MapGet("/api/scheduled-jobs", async (HttpContext ctx, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg,
                int limit = 100, int offset = 0) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var tenant = RequestTenant(ctx, cfg);
                var caller = RequestCaller(ctx);
                var visible = await ReadVisiblePageAsync(
                    async (take, skip) => (IReadOnlyList<JobDefinition>)(await store.GetJobsPageAsync(tenant, take, skip)).ToList(),
                    async jobs => await authorization.FilterAsync(caller, OrchestratorObjectKind.Job, jobs,
                        job => job.Id.ToString(), job => job.TenantId, job => job.CreatedBy,
                        OrchestratorObjectPermission.Read, ctx.RequestAborted),
                    Math.Clamp(limit, 1, 1000), Math.Max(0, offset));
                return Results.Ok(visible);
            }).WithName("listScheduledJobs");

            app.MapPost("/api/scheduled-jobs", async (HttpContext ctx, CreateScheduledJobRequest req,
                IJobHistoryStore store, IJobCatalogStore catalog, IBundleStore bundleStore,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(req.Name))
                    return Results.BadRequest(new { Error = "Name is required." });
                if (!TryResolveRequestTenant(ctx, cfg, out var requestTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                JobDefinition job;
                var normalized = !string.IsNullOrWhiteSpace(req.TargetPath)
                    || !string.IsNullOrWhiteSpace(req.JobType);
                var existing = await store.GetJobAsync(RequestTenant(ctx, cfg), req.Name);
                if (existing is not null && !CanAccessJobTenant(existing, requestTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var caller = RequestCaller(ctx);
                if (existing is null && !OrchestratorObjectAuthorizationService.CanCreate(caller))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (existing is not null && !await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Job, existing.Id, existing.TenantId,
                        OrchestratorObjectPermission.Manage, existing.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                if (normalized)
                {
                    if (req.Name.StartsWith("sub_", StringComparison.OrdinalIgnoreCase))
                        return Results.BadRequest(new { Error = "Job names beginning with 'sub_' are reserved for generated subscriptions." });
                    if (!Enum.TryParse<JobTargetKind>(req.JobType, ignoreCase: true, out var targetKind))
                        return Results.BadRequest(new { Error = "JobType must be SCRIPT or REPORT." });
                    if (string.IsNullOrWhiteSpace(req.TargetPath))
                        return Results.BadRequest(new { Error = "TargetPath is required." });
                    if (!Enum.TryParse<ObjectCreationMode>(req.Mode, ignoreCase: true, out var mode))
                        mode = ObjectCreationMode.Create;
                    if (existing is not null && mode == ObjectCreationMode.Create)
                        return Results.Conflict(new
                        {
                            Error = $"Job '{req.Name}' already exists. Use CREATE OR ALTER or CREATE OR REPLACE."
                        });

                    var targetPath = targetKind == JobTargetKind.Script
                        ? await PinBundleTargetAsync(req.TargetPath, bundleStore, ResolveBundleTenantOrNull(ctx, cfg))
                        : req.TargetPath;
                    var scriptText = targetKind == JobTargetKind.Script
                        ? new RunScriptStatement(
                            new LiteralExpression(targetPath, TokenType.STRING_LITERAL),
                            []).ToSql()
                        : string.Empty;
                    var scriptHash = targetKind == JobTargetKind.Script
                        ? "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scriptText))).ToLowerInvariant()
                        : null;
                    var patches = existing is not null && mode == ObjectCreationMode.CreateOrAlter;

                    // The interval drives a job only while no schedule is attached to it. A caller
                    // that names one gets it; one that names none keeps the hourly default (or, on
                    // CREATE OR ALTER, what the job already had). It was once discarded here, so a
                    // job created as "daily at 02:00" ran hourly.
                    if (ValidateScheduledJobMetadata(
                            req.Interval, req.Unit, req.AtTime,
                            req.MaxRetries, req.RetryDelaySeconds, req.Options,
                            out var metadataError) is false)
                        return Results.BadRequest(new { Error = metadataError });
                    var intervalUnit = req.Unit?.ToUpperInvariant();

                    job = new JobDefinition(
                        req.Name,
                        scriptText,
                        req.Interval ?? (patches ? existing!.Interval : 1),
                        intervalUnit ?? (patches ? existing!.Unit : "HOUR"),
                        string.IsNullOrEmpty(req.AtTime) ? (patches ? existing!.AtTime : null) : req.AtTime,
                        existing?.LastRun,
                        null,
                        existing?.IsEnabled ?? true,
                        req.MaxRetries ?? (patches ? existing!.MaxRetries : 0),
                        req.RetryDelaySeconds ?? (patches ? existing!.RetryDelaySeconds : 30),
                        scriptHash,
                        targetKind == JobTargetKind.Script ? req.HashPolicy ?? "Warn" : "Off",
                        existing?.Version ?? 1,
                        targetKind,
                        targetPath,
                        req.DisplayName ?? (patches ? existing!.DisplayName : req.Name),
                        req.Description ?? (patches ? existing!.Description : null),
                        req.Options is null ? (patches ? existing!.Options : null) : JsonSerializer.Serialize(req.Options),
                        existing?.CreatedBy ?? caller.PrincipalKey,
                        ReadActor(ctx),
                        existing?.TenantId ?? requestTenant);

                    await store.SaveJobAsync(job);
                    if (existing is not null && mode == ObjectCreationMode.CreateOrReplace)
                    {
                        var replacedId = (await store.GetJobAsync(RequestTenant(ctx, cfg), req.Name))?.Id ?? JobId.None;
                        if (replacedId.IsAssigned)
                        {
                            foreach (var link in await catalog.GetJobSchedulesAsync(replacedId))
                                await catalog.RemoveJobScheduleAsync(replacedId, link.ScheduleId);
                            foreach (var link in await catalog.GetJobNotificationsAsync(replacedId))
                                await catalog.RemoveJobNotificationAsync(replacedId, link.NotificationId, link.Trigger);
                        }
                    }
                }
                else
                {
                    // Compatibility for the Portal management API while its UI is migrated to the
                    // normalized job/schedule endpoints. ETL-SQL source can no longer produce this form.
                    if (string.IsNullOrWhiteSpace(req.ScriptText))
                        return Results.BadRequest(new { Error = "TargetPath is required for normalized jobs." });
                    if (!req.Interval.HasValue || req.Interval <= 0)
                        return Results.BadRequest(new { Error = "Interval must be positive." });

                    var validUnits = new[] { "SECOND", "MINUTE", "HOUR", "DAY", "WEEK", "MONTH" };
                    if (!validUnits.Contains((req.Unit ?? "").ToUpperInvariant()))
                        return Results.BadRequest(new { Error = $"Unit must be one of: {string.Join(", ", validUnits)}" });

                    var scriptText = await PinBundlePathsAsync(req.ScriptText, bundleStore, ResolveBundleTenantOrNull(ctx, cfg));
                    job = new JobDefinition(
                        req.Name, scriptText, req.Interval.Value, (req.Unit ?? "HOUR").ToUpperInvariant(),
                        req.AtTime, null, null, true, req.MaxRetries ?? 0, req.RetryDelaySeconds ?? 30,
                        null, req.HashPolicy ?? "Warn", CreatedBy: caller.PrincipalKey,
                        ModifiedBy: ReadActor(ctx), TenantId: requestTenant);
                    await store.SaveJobAsync(job);
                }

                EmitObjectMutationAudit(
                    caller,
                    $"JOB:{req.Name}",
                    existing is null
                        ? "CREATE_JOB"
                        : string.Equals(req.Mode, nameof(ObjectCreationMode.CreateOrReplace), StringComparison.OrdinalIgnoreCase)
                            ? "REPLACE_JOB"
                            : "ALTER_JOB",
                    $"Job '{req.Name}' {(existing is null ? "created" : "updated")}.",
                    ctx.TraceIdentifier);
                return Results.Created($"/api/scheduled-jobs/{Uri.EscapeDataString(req.Name)}", job);
            }).WithName("createScheduledJob");

            app.MapPut("/api/scheduled-jobs/{name}", async (HttpContext ctx, string name,
                UpdateScheduledJobRequest req, IJobHistoryStore store, IBundleStore bundleStore,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (!TryResolveRequestTenant(ctx, cfg, out var requestTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var expectedVersion = ReadExpectedVersion(ctx);
                if (expectedVersion is null)
                    return Results.Json(
                        new { Error = "If-Match with the current job version is required." },
                        statusCode: StatusCodes.Status428PreconditionRequired);

                var existing = await store.GetJobAsync(RequestTenant(ctx, cfg), Uri.UnescapeDataString(name));
                if (existing == null)
                    return Results.NotFound(new { Error = $"Job '{name}' not found." });
                if (!CanAccessJobTenant(existing, requestTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Job, existing.Id, existing.TenantId,
                        OrchestratorObjectPermission.Manage, existing.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                // The same schedule and policy rules as creation.
                if (!ValidateScheduledJobMetadata(
                        req.Interval, req.Unit, req.AtTime,
                        req.MaxRetries, req.RetryDelaySeconds, req.Options,
                        out var metadataError))
                    return Results.BadRequest(new { Error = metadataError });

                var bundleTenant = ResolveBundleTenantOrNull(ctx, cfg);
                var pinnedScript = req.ScriptText != null ? await PinBundlePathsAsync(req.ScriptText, bundleStore, bundleTenant) : null;
                var targetPath = req.TargetPath;
                if (targetPath is not null && existing.JobType == JobTargetKind.Script)
                    targetPath = await PinBundleTargetAsync(targetPath, bundleStore, bundleTenant);
                if (targetPath is not null && existing.JobType == JobTargetKind.Script)
                    pinnedScript = new RunScriptStatement(
                        new LiteralExpression(targetPath, TokenType.STRING_LITERAL),
                        []).ToSql();
                var scriptHash = pinnedScript is not null && existing.JobType == JobTargetKind.Script
                    ? "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pinnedScript))).ToLowerInvariant()
                    : existing.ScriptHash;
                var updated = existing with
                {
                    Script = pinnedScript ?? existing.Script,
                    TargetPath = targetPath ?? existing.TargetPath,
                    Interval = req.Interval ?? existing.Interval,
                    Unit = req.Unit != null ? req.Unit.ToUpperInvariant() : existing.Unit,
                    AtTime = req.AtTime is null ? existing.AtTime : (string.IsNullOrWhiteSpace(req.AtTime) ? null : req.AtTime.Trim()),
                    IsEnabled = req.IsEnabled ?? existing.IsEnabled,
                    MaxRetries = req.MaxRetries ?? existing.MaxRetries,
                    RetryDelaySeconds = req.RetryDelaySeconds ?? existing.RetryDelaySeconds,
                    DisplayName = req.DisplayName ?? existing.DisplayName,
                    Description = req.Description ?? existing.Description,
                    Options = req.Options is null ? existing.Options : JsonSerializer.Serialize(req.Options),
                    ScriptHash = scriptHash,
                    HashPolicy = req.HashPolicy ?? existing.HashPolicy,
                    ModifiedBy = ReadActor(ctx)
                };

                if (!await store.TrySaveJobAsync(updated, expectedVersion.Value))
                {
                    var current = await store.GetJobAsync(RequestTenant(ctx, cfg), existing.Name);
                    return Results.Conflict(new
                    {
                        Error = "The job changed after it was read. Refresh it and retry.",
                        Current = current
                    });
                }

                EmitObjectMutationAudit(
                    caller, $"JOB:{existing.Name}", "ALTER_JOB",
                    $"Job '{existing.Name}' updated.", ctx.TraceIdentifier);
                // A second event, not a different verb for the same one. This endpoint is both the
                // definition editor and the enable/disable switch, and an auditor asking "who turned
                // this job off" searches for the verb — folding the state change into ALTER_JOB would
                // hide it, while renaming ALTER_JOB to DISABLE_JOB would hide the definition change.
                if (updated.IsEnabled != existing.IsEnabled)
                    EmitObjectMutationAudit(
                        caller,
                        $"JOB:{existing.Name}",
                        updated.IsEnabled ? "ENABLE_JOB" : "DISABLE_JOB",
                        $"Job '{existing.Name}' {(updated.IsEnabled ? "enabled" : "disabled")}.",
                        ctx.TraceIdentifier);
                return Results.Ok(await store.GetJobAsync(RequestTenant(ctx, cfg), existing.Name));
            }).WithName("updateScheduledJob");

            app.MapDelete("/api/scheduled-jobs/{name}", async (HttpContext ctx, string name,
                IJobHistoryStore store, IOrchestratorAuthorizationStore authorizationStore,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var expectedVersion = ReadExpectedVersion(ctx);
                if (expectedVersion is null)
                    return Results.Json(
                        new { Error = "If-Match with the current job version is required." },
                        statusCode: StatusCodes.Status428PreconditionRequired);

                var unescaped = Uri.UnescapeDataString(name);
                var existing = await store.GetJobAsync(RequestTenant(ctx, cfg), unescaped);
                if (existing is null)
                    return Results.NotFound(new { Error = $"Job '{name}' not found." });
                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Job, existing.Id, existing.TenantId,
                        OrchestratorObjectPermission.Manage, existing.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                if (!await store.TryDeleteJobAsync(existing.Id, expectedVersion.Value))
                {
                    var current = await store.GetJobAsync(RequestTenant(ctx, cfg), unescaped);
                    return Results.Conflict(new
                    {
                        Error = "The job changed after it was read. Refresh it and retry.",
                        Current = current
                    });
                }
                // By id, captured before the delete: a job later created with the same name must
                // not inherit these grants.
                if (existing.Id.IsAssigned)
                    await authorizationStore.DeleteObjectGrantsAsync(existing.Id.Value, ctx.RequestAborted);
                EmitObjectMutationAudit(
                    caller, $"JOB:{unescaped}", "DROP_JOB",
                    $"Job '{unescaped}' dropped.", ctx.TraceIdentifier);
                return Results.Ok(new { Deleted = unescaped });
            }).WithName("deleteScheduledJob");

            app.MapGet("/api/scheduled-jobs/{name}/history", async (HttpContext ctx, string name,
                IJobHistoryStore store, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg, SchedulerService scheduler, int limit = 50) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var unescaped = Uri.UnescapeDataString(name);
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), unescaped);
                if (job is null) return Results.NotFound();
                if (!await authorization.CanAsync(
                        RequestCaller(ctx), OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Read, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var history = await store.GetHistoryAsync(job.Id, Math.Clamp(limit, 1, 1000));
                if (!RequiresVerifiedCaller(ctx))
                    return Results.Ok(history);

                var caller = RequestCaller(ctx);
                var runs = new List<JobHistoryEntry>();
                foreach (var run in history)
                {
                    var canCancel = !IsTerminalRunStatus(run)
                        && await CanCancelRunAsync(ctx, scheduler, authorization, caller, job, run.Id);
                    runs.Add(run with { CanCancel = canCancel });
                }
                return Results.Ok(runs);
            }).WithName("getScheduledJobHistory");

            app.MapPost("/api/job-runs/{historyId:long}/resume", async (HttpContext ctx, long historyId,
                SchedulerService scheduler, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg, ILogger<Program> logger) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var requestTenant = RequestTenant(ctx, cfg);
                var history = await store.GetHistoryEntryAsync(historyId);
                if (history is null || !history.JobId.IsAssigned
                    || !string.Equals(history.TenantId, requestTenant, StringComparison.Ordinal))
                    return Results.NotFound(new { Error = $"Run '{historyId}' not found." });

                var job = await store.GetJobByIdAsync(history.JobId);
                if (job is null || job.Id != history.JobId
                    || !string.Equals(job.TenantId, requestTenant, StringComparison.Ordinal))
                    return Results.NotFound(new { Error = $"Job '{history.JobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Execute, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var resumeIdentity = caller.SubjectType.Equals("service", StringComparison.OrdinalIgnoreCase) &&
                                     caller.SubjectId.Equals("legacy-api-key", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : ToExecutionIdentity(caller);
                var result = await scheduler.ResumeJobAsync(historyId, resumeIdentity, requestTenant, job.Id);
                if (result.Status == ResumeTriggerStatus.RunNotFound)
                    return Results.NotFound(new { Error = result.Reason });
                if (result.Status == ResumeTriggerStatus.JobNotFound)
                    return Results.NotFound(new { Error = result.Reason, result.CheckpointLabel });
                if (result.Status is ResumeTriggerStatus.NotResumable or ResumeTriggerStatus.AlreadyRunning)
                    return Results.Conflict(new { Error = result.Reason, result.CheckpointLabel });
                if (result.Status == ResumeTriggerStatus.NodeOverloaded)
                {
                    ctx.Response.Headers.RetryAfter = "30";
                    return Results.Json(new { Error = result.Reason, result.CheckpointLabel },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                logger.LogWarning(
                    "Run {HistoryId} resumed from named checkpoint {CheckpointLabel} by {Actor}.",
                    historyId, result.CheckpointLabel, RequestActor(ctx));
                EmitNamedCheckpointResumeAudit(
                    caller, historyId, job.Name, result.CheckpointLabel!, ctx.TraceIdentifier);
                return Results.Accepted(value: new
                {
                    Message = $"Run {historyId} queued to resume from checkpoint '{result.CheckpointLabel}'.",
                    result.CheckpointLabel
                });
            }).WithName("resumeScheduledJobRun");

            app.MapGet("/api/history", async (HttpContext ctx, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg, string? jobName = null, int limit = 100) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var tenant = RequestTenant(ctx, cfg);
                var caller = RequestCaller(ctx);
                var tenantEvidence = store as ITenantJobEvidenceStore;
                var tenantCtx = ResolveEvidenceTenantOrNull(ctx, cfg);
                return Results.Ok(await ReadVisiblePrefixAsync(
                    async take => (IReadOnlyList<JobHistoryEntry>)(tenantEvidence is not null && tenantCtx is not null
                        ? await tenantEvidence.GetHistoryAsync(tenantCtx, jobName, take)
                        : string.IsNullOrWhiteSpace(jobName)
                            ? await store.GetHistoryAsync(limit: take)
                            : await store.GetHistoryForNameAsync(tenant, jobName, take)).ToList(),
                    rows => FilterReadableJobRowsAsync(
                        rows, row => row.JobName, caller, tenant, store, authorization, ctx.RequestAborted,
                        rowTenantId: row => row.TenantId, rowJobId: row => row.JobId),
                    Math.Clamp(limit, 1, 1000)));
            }).WithName("getAllJobHistory");

            app.MapGet("/api/data-quality/status", async (HttpContext ctx, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg, int limit = 1000) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var tenant = RequestTenant(ctx, cfg);
                var caller = RequestCaller(ctx);
                var tenantEvidence = store as ITenantJobEvidenceStore;
                var tenantCtx = ResolveEvidenceTenantOrNull(ctx, cfg);
                return Results.Ok(await ReadVisiblePrefixAsync(
                    take => tenantEvidence is not null && tenantCtx is not null
                        ? tenantEvidence.GetDataQualityStatusesAsync(tenantCtx, take)
                        : store.GetDataQualityStatusesAsync(take),
                    rows => FilterReadableJobRowsAsync(
                        rows.Where(row => !string.IsNullOrWhiteSpace(row.JobName)).ToList(),
                        row => row.JobName!, caller, tenant, store, authorization, ctx.RequestAborted,
                        rowTenantId: row => row.TenantId, rowJobId: row => row.JobId),
                    Math.Clamp(limit, 1, 10000)));
            }).WithName("getDataQualityStatus");

            app.MapGet("/api/data-quality/failures", async (HttpContext ctx, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg, int limit = 1000) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var tenant = RequestTenant(ctx, cfg);
                var caller = RequestCaller(ctx);
                var tenantEvidence = store as ITenantJobEvidenceStore;
                var tenantCtx = ResolveEvidenceTenantOrNull(ctx, cfg);
                return Results.Ok(await ReadVisiblePrefixAsync(
                    take => tenantEvidence is not null && tenantCtx is not null
                        ? tenantEvidence.GetDataQualityFailuresAsync(tenantCtx, take)
                        : store.GetDataQualityFailuresAsync(take),
                    rows => FilterReadableJobRowsAsync(
                        rows, row => row.JobName, caller, tenant, store, authorization, ctx.RequestAborted,
                        rowTenantId: row => row.TenantId, rowJobId: row => row.JobId),
                    Math.Clamp(limit, 1, 10000)));
            }).WithName("getDataQualityFailures");

            app.MapGet("/api/stewardship/score", async (HttpContext ctx, ITenantLineageCatalogStore store,
                IConfiguration cfg, int limit = 1000) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (!TryResolveLineageTenant(ctx, cfg, out var tenant)) return Results.Forbid();
                var evaluation = await EvaluateStewardshipAsync(store, tenant!, limit);
                return Results.Ok(evaluation.Scores);
            }).WithName("getStewardshipScore");

            app.MapGet("/api/stewardship/gaps", async (HttpContext ctx, ITenantLineageCatalogStore store,
                IConfiguration cfg, int limit = 1000) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (!TryResolveLineageTenant(ctx, cfg, out var tenant)) return Results.Forbid();
                var evaluation = await EvaluateStewardshipAsync(store, tenant!, limit);
                return Results.Ok(evaluation.Gaps);
            }).WithName("getStewardshipGaps");

            app.MapGet("/api/effective-permissions", (HttpContext ctx, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var caller = RequestCaller(ctx);
                var tenant = RequestTenant(ctx, cfg);
                var isViewerOnly = caller.Roles.Count > 0
                    && caller.Roles.All(r => r.Contains("Viewer", StringComparison.OrdinalIgnoreCase));
                var canCreate = !isViewerOnly && caller.Roles.Any(r => r.Equals("Admin", StringComparison.OrdinalIgnoreCase) || r.Equals("OrchestratorManager", StringComparison.OrdinalIgnoreCase));
                var canMutate = !isViewerOnly;
                var canExecute = !isViewerOnly;

                var list = new List<object>();
                foreach (var role in caller.Roles)
                {
                    list.Add(new
                    {
                        PrincipalKey = caller.PrincipalKey,
                        ActorIdentity = caller.AuditActor,
                        Role = role,
                        GroupId = "",
                        Scope = tenant ?? "global",
                        CanCreate = canCreate,
                        CanMutate = canMutate,
                        CanExecute = canExecute,
                        Source = "ORCHESTRATOR"
                    });
                }
                foreach (var group in caller.GroupIds)
                {
                    list.Add(new
                    {
                        PrincipalKey = caller.PrincipalKey,
                        ActorIdentity = caller.AuditActor,
                        Role = "",
                        GroupId = group,
                        Scope = tenant ?? "global",
                        CanCreate = canCreate,
                        CanMutate = canMutate,
                        CanExecute = canExecute,
                        Source = "ORCHESTRATOR"
                    });
                }
                if (list.Count == 0)
                {
                    list.Add(new
                    {
                        PrincipalKey = caller.PrincipalKey,
                        ActorIdentity = caller.AuditActor,
                        Role = "None",
                        GroupId = "",
                        Scope = tenant ?? "global",
                        CanCreate = false,
                        CanMutate = false,
                        CanExecute = false,
                        Source = "ORCHESTRATOR"
                    });
                }
                return Results.Ok(list);
            }).WithName("getEffectivePermissions");

            app.MapGet("/api/capabilities", (HttpContext ctx, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var root = CapabilityReference.GetCapabilityRoot();
                var list = new List<object>();
                if (Directory.Exists(root))
                {
                    var dir = new DirectoryInfo(root);
                    foreach (var f in dir.GetFiles().OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(new
                        {
                            Name = f.Name,
                            SizeBytes = f.Length,
                            MountedPath = f.FullName,
                            IsAvailable = true,
                            LastModifiedUtc = f.LastWriteTimeUtc
                        });
                    }
                }
                return Results.Ok(list);
            }).WithName("getMountedCapabilities");

            app.MapGet("/api/tenant-context", (HttpContext ctx, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var caller = RequestCaller(ctx);
                var tenant = RequestTenant(ctx, cfg) ?? caller.TenantId ?? "standalone";
                return Results.Ok(new
                {
                    TenantId = tenant,
                    RunId = ctx.TraceIdentifier,
                    IsSandboxed = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ETLSQL_CAPABILITY_ROOT")),
                    StorageGrantsCount = 0,
                    CapabilityRoot = CapabilityReference.GetCapabilityRoot()
                });
            }).WithName("getTenantContext");

            app.MapGet("/api/schedules", async (HttpContext ctx, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg,
                int limit = 100, int offset = 0) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var caller = RequestCaller(ctx);
                var visible = await ReadVisiblePageAsync(
                    catalog.GetSchedulesAsync,
                    async schedules => await authorization.FilterAsync(caller, OrchestratorObjectKind.Schedule, schedules,
                        schedule => schedule.Id.ToString(), schedule => schedule.TenantId, schedule => schedule.CreatedBy,
                        OrchestratorObjectPermission.Read, ctx.RequestAborted),
                    Math.Clamp(limit, 1, 1000), Math.Max(0, offset));
                return Results.Ok(visible);
            }).WithName("listSchedules");

            app.MapGet("/api/schedules/{name}", async (HttpContext ctx, string name,
                IJobCatalogStore catalog, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var schedule = await catalog.GetScheduleAsync(RequestTenant(ctx, cfg), Uri.UnescapeDataString(name));
                if (schedule is null) return Results.NotFound();
                return await authorization.CanAsync(RequestCaller(ctx), OrchestratorObjectKind.Schedule,
                        schedule.Id, schedule.TenantId, OrchestratorObjectPermission.Read, schedule.CreatedBy, ctx.RequestAborted)
                    ? Results.Ok(schedule)
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
            }).WithName("getSchedule");

            app.MapPost("/api/schedules", async (HttpContext ctx, CreateScheduleApiRequest req,
                IJobCatalogStore catalog, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(req.Name))
                    return Results.BadRequest(new { Error = "Name is required." });
                if (string.IsNullOrWhiteSpace(req.Cron))
                    return Results.BadRequest(new { Error = "Cron expression is required." });

                var timeZone = string.IsNullOrWhiteSpace(req.TimeZone) ? CronSchedule.DefaultTimeZone : req.TimeZone.Trim();
                try
                {
                    CronSchedule.Validate(req.Cron, timeZone);
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { Error = $"Invalid cron schedule or timezone: {ex.Message}" });
                }

                var caller = RequestCaller(ctx);
                if (!OrchestratorObjectAuthorizationService.CanCreate(caller))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var existing = await catalog.GetScheduleAsync(RequestTenant(ctx, cfg), req.Name.Trim());
                if (existing is not null)
                    return Results.Conflict(new { Error = $"Schedule '{req.Name}' already exists." });

                var schedule = new ScheduleDefinition(
                    Name: req.Name.Trim(),
                    Cron: req.Cron.Trim(),
                    TimeZone: timeZone,
                    IsEnabled: req.IsEnabled,
                    DisplayName: req.DisplayName ?? req.Name.Trim(),
                    Description: req.Description,
                    Options: req.Options is null ? null : JsonSerializer.Serialize(req.Options),
                    CreatedBy: caller.PrincipalKey,
                    ModifiedBy: ReadActor(ctx),
                    TenantId: RequestTenant(ctx, cfg));

                await catalog.SaveScheduleAsync(schedule);
                EmitObjectMutationAudit(caller, $"SCHEDULE:{schedule.Name}", "CREATE_SCHEDULE", $"Schedule '{schedule.Name}' created.", ctx.TraceIdentifier);
                var created = await catalog.GetScheduleAsync(RequestTenant(ctx, cfg), schedule.Name);
                return Results.Created($"/api/schedules/{Uri.EscapeDataString(schedule.Name)}", created ?? schedule);
            }).WithName("createSchedule");

            app.MapPut("/api/schedules/{name}", async (HttpContext ctx, string name,
                UpdateScheduleApiRequest req, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var scheduleName = Uri.UnescapeDataString(name);
                var existing = await catalog.GetScheduleAsync(RequestTenant(ctx, cfg), scheduleName);
                if (existing is null) return Results.NotFound(new { Error = $"Schedule '{scheduleName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Schedule, existing.Id, existing.TenantId,
                        OrchestratorObjectPermission.Manage, existing.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var cron = string.IsNullOrWhiteSpace(req.Cron) ? existing.Cron : req.Cron.Trim();
                var timeZone = string.IsNullOrWhiteSpace(req.TimeZone) ? existing.TimeZone : req.TimeZone.Trim();
                try
                {
                    CronSchedule.Validate(cron, timeZone);
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { Error = $"Invalid cron schedule or timezone: {ex.Message}" });
                }

                var updated = existing with
                {
                    Cron = cron,
                    TimeZone = timeZone,
                    IsEnabled = req.IsEnabled ?? existing.IsEnabled,
                    DisplayName = req.DisplayName ?? existing.DisplayName,
                    Description = req.Description ?? existing.Description,
                    Options = req.Options is null ? existing.Options : JsonSerializer.Serialize(req.Options),
                    ModifiedBy = ReadActor(ctx)
                };

                await catalog.SaveScheduleAsync(updated);
                EmitObjectMutationAudit(caller, $"SCHEDULE:{existing.Name}", "ALTER_SCHEDULE", $"Schedule '{existing.Name}' updated.", ctx.TraceIdentifier);
                if (updated.IsEnabled != existing.IsEnabled)
                {
                    EmitObjectMutationAudit(caller, $"SCHEDULE:{existing.Name}",
                        updated.IsEnabled ? "ENABLE_SCHEDULE" : "DISABLE_SCHEDULE",
                        $"Schedule '{existing.Name}' {(updated.IsEnabled ? "enabled" : "disabled")}.",
                        ctx.TraceIdentifier);
                }
                var saved = await catalog.GetScheduleAsync(RequestTenant(ctx, cfg), existing.Name);
                return Results.Ok(saved ?? updated);
            }).WithName("updateSchedule");

            app.MapDelete("/api/schedules/{name}", async (HttpContext ctx, string name,
                IJobCatalogStore catalog, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var scheduleName = Uri.UnescapeDataString(name);
                var existing = await catalog.GetScheduleAsync(RequestTenant(ctx, cfg), scheduleName);
                if (existing is null) return Results.NotFound(new { Error = $"Schedule '{scheduleName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Schedule, existing.Id, existing.TenantId,
                        OrchestratorObjectPermission.Manage, existing.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var blockingJobs = await catalog.DeleteScheduleAsync(existing.Id);
                if (blockingJobs.Count > 0)
                {
                    return Results.Conflict(new
                    {
                        Error = $"Cannot delete schedule '{scheduleName}' because it is attached to {blockingJobs.Count} job(s).",
                        BlockingJobs = blockingJobs
                    });
                }

                EmitObjectMutationAudit(caller, $"SCHEDULE:{existing.Name}", "DROP_SCHEDULE", $"Schedule '{existing.Name}' deleted.", ctx.TraceIdentifier);
                return Results.Ok(new { Message = $"Schedule '{scheduleName}' deleted." });
            }).WithName("deleteSchedule");

            app.MapGet("/api/scheduled-jobs/{name}/schedules", async (HttpContext ctx, string name,
                IJobHistoryStore store, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var jobName = Uri.UnescapeDataString(name);
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), jobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{jobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Read, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var links = await catalog.GetJobSchedulesAsync(job.Id);
                var schedules = await catalog.GetSchedulesAsync(1000);
                var scheduleMap = schedules.ToDictionary(s => s.Id, s => s.Name);
                var enriched = links.Select(l => new
                {
                    JobId = l.JobId,
                    ScheduleId = l.ScheduleId,
                    LastRun = l.LastRun,
                    NextRun = l.NextRun,
                    JobName = job.Name,
                    ScheduleName = scheduleMap.TryGetValue(l.ScheduleId, out var sName) ? sName : l.ScheduleId.Value
                });
                return Results.Ok(enriched);
            }).WithName("getJobSchedules");

            app.MapPost("/api/scheduled-jobs/{name}/schedules/{scheduleName}", async (HttpContext ctx,
                string name, string scheduleName,
                IJobHistoryStore store, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var unescapedJobName = Uri.UnescapeDataString(name);
                var unescapedScheduleName = Uri.UnescapeDataString(scheduleName);

                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), unescapedJobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{unescapedJobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Manage, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var schedule = await catalog.GetScheduleAsync(job.TenantId, unescapedScheduleName);
                if (schedule is null)
                    return Results.NotFound(new { Error = $"Schedule '{unescapedScheduleName}' not found." });

                var created = await JobScheduleAttachment.AttachAsync(catalog, job.Id, job.TenantId, schedule.Name);
                EmitObjectMutationAudit(caller, $"JOB:{job.Name}", "ATTACH_SCHEDULE",
                    $"Attached schedule '{schedule.Name}' to job '{job.Name}'.", ctx.TraceIdentifier);
                return Results.Ok(new { Attached = true, IsNew = created });
            }).WithName("attachJobSchedule");

            app.MapDelete("/api/scheduled-jobs/{name}/schedules/{scheduleName}", async (HttpContext ctx,
                string name, string scheduleName,
                IJobHistoryStore store, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var unescapedJobName = Uri.UnescapeDataString(name);
                var unescapedScheduleName = Uri.UnescapeDataString(scheduleName);

                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), unescapedJobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{unescapedJobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Manage, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var schedule = await catalog.GetScheduleAsync(job.TenantId, unescapedScheduleName);
                if (schedule is not null)
                {
                    await catalog.RemoveJobScheduleAsync(job.Id, schedule.Id);
                }

                EmitObjectMutationAudit(caller, $"JOB:{job.Name}", "DETACH_SCHEDULE",
                    $"Detached schedule '{unescapedScheduleName}' from job '{job.Name}'.", ctx.TraceIdentifier);
                return Results.Ok(new { Detached = true });
            }).WithName("detachJobSchedule");

            app.MapGet("/api/notifications", async (HttpContext ctx, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg,
                int limit = 100, int offset = 0) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var caller = RequestCaller(ctx);
                var visible = await ReadVisiblePageAsync(
                    catalog.GetNotificationsAsync,
                    async notifications => await authorization.FilterAsync(caller, OrchestratorObjectKind.Notification, notifications,
                        notification => notification.Id.ToString(), notification => notification.TenantId, notification => notification.CreatedBy,
                        OrchestratorObjectPermission.Read, ctx.RequestAborted),
                    Math.Clamp(limit, 1, 1000), Math.Max(0, offset));
                return Results.Ok(visible);
            }).WithName("listNotifications");

            app.MapGet("/api/notifications/{name}", async (HttpContext ctx, string name,
                IJobCatalogStore catalog, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var notification = await catalog.GetNotificationAsync(RequestTenant(ctx, cfg), Uri.UnescapeDataString(name));
                if (notification is null) return Results.NotFound();
                return await authorization.CanAsync(RequestCaller(ctx), OrchestratorObjectKind.Notification,
                        notification.Id, notification.TenantId, OrchestratorObjectPermission.Read, notification.CreatedBy, ctx.RequestAborted)
                    ? Results.Ok(notification)
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
            }).WithName("getNotification");

            app.MapPost("/api/notifications", async (HttpContext ctx, CreateNotificationApiRequest req,
                IJobCatalogStore catalog, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(req.Name))
                    return Results.BadRequest(new { Error = "Name is required." });
                if (string.IsNullOrWhiteSpace(req.ConnectionName))
                    return Results.BadRequest(new { Error = "ConnectionName is required." });

                var caller = RequestCaller(ctx);
                if (!OrchestratorObjectAuthorizationService.CanCreate(caller))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var existing = await catalog.GetNotificationAsync(RequestTenant(ctx, cfg), req.Name.Trim());
                if (existing is not null)
                    return Results.Conflict(new { Error = $"Notification '{req.Name}' already exists." });

                var notification = new NotificationDefinition(
                    Name: req.Name.Trim(),
                    ConnectionName: req.ConnectionName.Trim(),
                    Recipient: string.IsNullOrWhiteSpace(req.Recipient) ? null : req.Recipient.Trim(),
                    IsEnabled: req.IsEnabled,
                    DisplayName: req.DisplayName ?? req.Name.Trim(),
                    Description: req.Description,
                    Options: req.Options is null ? null : JsonSerializer.Serialize(req.Options),
                    CreatedBy: caller.PrincipalKey,
                    ModifiedBy: ReadActor(ctx),
                    TenantId: RequestTenant(ctx, cfg));

                await catalog.SaveNotificationAsync(notification);
                EmitObjectMutationAudit(caller, $"NOTIFICATION:{notification.Name}", "CREATE_NOTIFICATION", $"Notification '{notification.Name}' created.", ctx.TraceIdentifier);
                var created = await catalog.GetNotificationAsync(RequestTenant(ctx, cfg), notification.Name);
                return Results.Created($"/api/notifications/{Uri.EscapeDataString(notification.Name)}", created ?? notification);
            }).WithName("createNotification");

            app.MapPut("/api/notifications/{name}", async (HttpContext ctx, string name,
                UpdateNotificationApiRequest req, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var notificationName = Uri.UnescapeDataString(name);
                var existing = await catalog.GetNotificationAsync(RequestTenant(ctx, cfg), notificationName);
                if (existing is null) return Results.NotFound(new { Error = $"Notification '{notificationName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Notification, existing.Id, existing.TenantId,
                        OrchestratorObjectPermission.Manage, existing.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var updated = existing with
                {
                    ConnectionName = string.IsNullOrWhiteSpace(req.ConnectionName) ? existing.ConnectionName : req.ConnectionName.Trim(),
                    Recipient = req.Recipient ?? existing.Recipient,
                    IsEnabled = req.IsEnabled ?? existing.IsEnabled,
                    DisplayName = req.DisplayName ?? existing.DisplayName,
                    Description = req.Description ?? existing.Description,
                    Options = req.Options is null ? existing.Options : JsonSerializer.Serialize(req.Options),
                    ModifiedBy = ReadActor(ctx)
                };

                await catalog.SaveNotificationAsync(updated);
                EmitObjectMutationAudit(caller, $"NOTIFICATION:{existing.Name}", "ALTER_NOTIFICATION", $"Notification '{existing.Name}' updated.", ctx.TraceIdentifier);
                if (updated.IsEnabled != existing.IsEnabled)
                {
                    EmitObjectMutationAudit(caller, $"NOTIFICATION:{existing.Name}",
                        updated.IsEnabled ? "ENABLE_NOTIFICATION" : "DISABLE_NOTIFICATION",
                        $"Notification '{existing.Name}' {(updated.IsEnabled ? "enabled" : "disabled")}.",
                        ctx.TraceIdentifier);
                }
                var saved = await catalog.GetNotificationAsync(RequestTenant(ctx, cfg), existing.Name);
                return Results.Ok(saved ?? updated);
            }).WithName("updateNotification");

            app.MapDelete("/api/notifications/{name}", async (HttpContext ctx, string name,
                IJobCatalogStore catalog, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var notificationName = Uri.UnescapeDataString(name);
                var existing = await catalog.GetNotificationAsync(RequestTenant(ctx, cfg), notificationName);
                if (existing is null) return Results.NotFound(new { Error = $"Notification '{notificationName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Notification, existing.Id, existing.TenantId,
                        OrchestratorObjectPermission.Manage, existing.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var blockingJobs = await catalog.DeleteNotificationAsync(existing.Id);
                if (blockingJobs.Count > 0)
                {
                    return Results.Conflict(new
                    {
                        Error = $"Cannot delete notification '{notificationName}' because it is attached to {blockingJobs.Count} job(s).",
                        BlockingJobs = blockingJobs
                    });
                }

                EmitObjectMutationAudit(caller, $"NOTIFICATION:{existing.Name}", "DROP_NOTIFICATION", $"Notification '{existing.Name}' deleted.", ctx.TraceIdentifier);
                return Results.Ok(new { Message = $"Notification '{notificationName}' deleted." });
            }).WithName("deleteNotification");

            app.MapGet("/api/scheduled-jobs/{name}/notifications", async (HttpContext ctx, string name,
                IJobHistoryStore store, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var jobName = Uri.UnescapeDataString(name);
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), jobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{jobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Read, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var links = await catalog.GetJobNotificationsAsync(job.Id);
                var notifs = await catalog.GetNotificationsAsync(1000);
                var notifMap = notifs.ToDictionary(n => n.Id, n => n.Name);
                var enriched = links.Select(l => new
                {
                    JobId = l.JobId,
                    NotificationId = l.NotificationId,
                    Trigger = l.Trigger.ToString(),
                    JobName = job.Name,
                    NotificationName = notifMap.TryGetValue(l.NotificationId, out var nName) ? nName : l.NotificationId.Value
                });
                return Results.Ok(enriched);
            }).WithName("getJobNotifications");

            app.MapPost("/api/scheduled-jobs/{name}/notifications/{notificationName}", async (HttpContext ctx,
                string name, string notificationName, LinkJobNotificationApiRequest? req,
                IJobHistoryStore store, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var unescapedJobName = Uri.UnescapeDataString(name);
                var unescapedNotificationName = Uri.UnescapeDataString(notificationName);

                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), unescapedJobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{unescapedJobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Manage, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var notification = await catalog.GetNotificationAsync(job.TenantId, unescapedNotificationName);
                if (notification is null)
                    return Results.NotFound(new { Error = $"Notification '{unescapedNotificationName}' not found." });

                var trigger = NotificationTrigger.Completion;
                if (!string.IsNullOrWhiteSpace(req?.Trigger))
                {
                    if (Enum.TryParse<NotificationTrigger>(req.Trigger, ignoreCase: true, out var parsedTrigger))
                        trigger = parsedTrigger;
                }

                var created = await catalog.AddJobNotificationAsync(job.Id, notification.Id, trigger);
                EmitObjectMutationAudit(caller, $"JOB:{job.Name}", "ATTACH_NOTIFICATION",
                    $"Attached notification '{notification.Name}' ({trigger}) to job '{job.Name}'.", ctx.TraceIdentifier);
                return Results.Ok(new { Attached = true, IsNew = created, Trigger = trigger.ToString() });
            }).WithName("attachJobNotification");

            app.MapDelete("/api/scheduled-jobs/{name}/notifications/{notificationName}", async (HttpContext ctx,
                string name, string notificationName, [Microsoft.AspNetCore.Mvc.FromQuery] string? trigger,
                IJobHistoryStore store, IJobCatalogStore catalog,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var unescapedJobName = Uri.UnescapeDataString(name);
                var unescapedNotificationName = Uri.UnescapeDataString(notificationName);

                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), unescapedJobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{unescapedJobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Manage, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var notification = await catalog.GetNotificationAsync(job.TenantId, unescapedNotificationName);
                if (notification is not null)
                {
                    if (!string.IsNullOrWhiteSpace(trigger) && Enum.TryParse<NotificationTrigger>(trigger, ignoreCase: true, out var parsedTrigger))
                    {
                        await catalog.RemoveJobNotificationAsync(job.Id, notification.Id, parsedTrigger);
                    }
                    else
                    {
                        await catalog.RemoveJobNotificationAsync(job.Id, notification.Id, NotificationTrigger.Success);
                        await catalog.RemoveJobNotificationAsync(job.Id, notification.Id, NotificationTrigger.Failure);
                        await catalog.RemoveJobNotificationAsync(job.Id, notification.Id, NotificationTrigger.Completion);
                    }
                }

                EmitObjectMutationAudit(caller, $"JOB:{job.Name}", "DETACH_NOTIFICATION",
                    $"Detached notification '{unescapedNotificationName}' from job '{job.Name}'.", ctx.TraceIdentifier);
                return Results.Ok(new { Detached = true });
            }).WithName("detachJobNotification");

            // ── Watermarks & Job State ──────────────────────────────────────────

            app.MapGet("/api/scheduled-jobs/{name}/state", async (HttpContext ctx, string name,
                IJobHistoryStore store, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var jobName = Uri.UnescapeDataString(name);
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), jobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{jobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Read, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var states = await store.GetJobStatesAsync(job.Id);
                return Results.Ok(states);
            }).WithName("getJobStates");

            app.MapPut("/api/scheduled-jobs/{name}/state/{key}", async (HttpContext ctx, string name, string key,
                SetJobStateApiRequest req, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var jobName = Uri.UnescapeDataString(name);
                var stateKey = Uri.UnescapeDataString(key);
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), jobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{jobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Manage, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                await store.SetJobStateAsync(job.Id, stateKey, req?.Value);
                EmitObjectMutationAudit(caller, $"JOB:{job.Name}", "SET_JOB_STATE",
                    $"Job '{job.Name}' state key '{stateKey}' updated to '{req?.Value}'.", ctx.TraceIdentifier);
                return Results.Ok(new { Key = stateKey, Value = req?.Value });
            }).WithName("setJobState");

            app.MapDelete("/api/scheduled-jobs/{name}/state/{key}", async (HttpContext ctx, string name, string key,
                IJobHistoryStore store, OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var jobName = Uri.UnescapeDataString(name);
                var stateKey = Uri.UnescapeDataString(key);
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), jobName);
                if (job is null) return Results.NotFound(new { Error = $"Job '{jobName}' not found." });

                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Manage, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                await store.SetJobStateAsync(job.Id, stateKey, null);
                EmitObjectMutationAudit(caller, $"JOB:{job.Name}", "RESET_JOB_STATE",
                    $"Job '{job.Name}' state key '{stateKey}' cleared.", ctx.TraceIdentifier);
                return Results.Ok(new { Key = stateKey, Cleared = true });
            }).WithName("deleteJobState");

            app.MapPost("/api/notifications/{name}/dispatch", async (HttpContext ctx, string name,
                DispatchNotificationApiRequest req, NotificationDispatchService dispatch,
                IJobCatalogStore catalog, OrchestratorObjectAuthorizationService authorization,
                SecurityService security, IConfiguration cfg,
                CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();

                var notificationName = Uri.UnescapeDataString(name);
                var notification = await catalog.GetNotificationAsync(RequestTenant(ctx, cfg), notificationName);
                if (notification is null)
                    return Results.NotFound(new { Error = $"Notification '{notificationName}' was not found." });
                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Notification, notification.Id, notification.TenantId,
                        OrchestratorObjectPermission.Execute, notification.CreatedBy, ct))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var sourceKind = string.IsNullOrWhiteSpace(req.SourceKind)
                    ? "ALERT"
                    : req.SourceKind.Trim().ToUpperInvariant();
                if (sourceKind != "ALERT" && sourceKind != "JOB" && sourceKind != "SUBSCRIPTION")
                    return Results.BadRequest(new { Error = "SourceKind must be ALERT, JOB, or SUBSCRIPTION." });
                if (string.IsNullOrWhiteSpace(req.Title))
                    return Results.BadRequest(new { Error = "Title is required." });
                if (string.IsNullOrWhiteSpace(req.Text))
                    return Results.BadRequest(new { Error = "Text is required." });

                // The host's path policy comes before any existence check. The payload checks that each
                // attachment exists, and answered "does not exist" for paths the policy forbids, so a
                // caller could probe for files anywhere on the host, system directories included.
                foreach (var attachment in req.AttachmentPaths ?? [])
                {
                    if (string.IsNullOrWhiteSpace(attachment) || !Path.IsPathFullyQualified(attachment)) continue;
                    try
                    {
                        security.ValidatePath(attachment);
                    }
                    catch (SecurityException)
                    {
                        return Results.BadRequest(new { Error = "A notification attachment path is outside the host's permitted paths." });
                    }
                }

                NotificationDispatchPayload payload;
                try
                {
                    // Dispatch the notification that was just authorized, by its id. By name alone the
                    // service resolved it again in the unbound scope, so a tenant's caller was checked
                    // against its own notification and then sent a different one, or none.
                    payload = new NotificationDispatchPayload(
                        NotificationName: notificationName,
                        NotificationId: notification.Id,
                        TenantId: notification.TenantId,
                        SourceKind: sourceKind,
                        Title: req.Title.Trim(),
                        Text: req.Text.Trim(),
                        Trigger: req.Trigger,
                        Status: req.Status,
                        JobName: req.JobName,
                        AlertName: req.AlertName,
                        ReportId: req.ReportId,
                        HistoryId: req.HistoryId,
                        RowsProcessed: req.RowsProcessed ?? 0,
                        RecipientOverride: req.RecipientOverride,
                        ErrorMessage: req.ErrorMessage,
                        Actor: ReadActor(ctx),
                        AttachmentPaths: req.AttachmentPaths);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    return Results.BadRequest(new { Error = ex.Message });
                }

                var result = await dispatch.DispatchNotificationAsync(payload, ct);

                // Audited on the attempt rather than only on delivery: a message that left the
                // building and one that was refused downstream are both facts about who asked for it,
                // and only the first is recoverable from the transport's own logs.
                EmitObjectMutationAudit(
                    caller,
                    $"NOTIFICATION:{notificationName}",
                    "DISPATCH_NOTIFICATION",
                    $"Notification '{notificationName}' dispatched from {sourceKind}; "
                        + $"Delivered={result.Delivered}; Skipped={result.Skipped}.",
                    ctx.TraceIdentifier);
                return result.Delivered
                    ? Results.Ok(result)
                    : Results.Json(result, statusCode: result.Skipped
                        ? StatusCodes.Status202Accepted
                        : StatusCodes.Status502BadGateway);
            }).WithName("dispatchNotification");

            app.MapGet("/api/admin/connections", async (HttpContext ctx, IServiceProvider services,
                IConfiguration cfg, ILogger<Program> logger, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                var entries = await ReadConnectionCatalogEntriesAsync(writable, logger, ct);

                return Results.Ok(entries);
            }).WithName("listAdminConnections");

            app.MapGet("/api/admin/connections/export", async (HttpContext ctx, IServiceProvider services,
                IConfiguration cfg, ILogger<Program> logger, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                var entries = await ReadConnectionCatalogEntriesAsync(writable, logger, ct);

                EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_EXPORT", null, $"Count={entries.Count}");
                return Results.Ok(entries);
            }).WithName("exportAdminConnections");

            app.MapPost("/api/admin/connections/import", async (HttpContext ctx,
                List<ConnectionCatalogEntryResponse>? entries, IServiceProvider services, IConfiguration cfg,
                CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });
                if (entries is null || entries.Count == 0)
                    return Results.BadRequest(new { Error = "No entries to import." });

                var caller = RequestCaller(ctx);
                var ownerPrincipal = caller.SubjectType.Equals("service", StringComparison.OrdinalIgnoreCase) &&
                                     caller.SubjectId.Equals("legacy-api-key", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : caller.PrincipalKey;
                var tenantScope = ownerPrincipal is null ? null : caller.TenantId;

                var updated = 0;
                var createdCount = 0;
                try
                {
                    foreach (var entry in entries)
                    {
                        var statusBefore = await writable.GetStatusAsync(entry.Alias, ct);
                        var definition = new SharedConnectionDefinition(
                            entry.Alias,
                            entry.ConnectorType,
                            entry.Target,
                            new Dictionary<string, string>(entry.Options ?? [], StringComparer.OrdinalIgnoreCase),
                            Disabled: false,
                            entry.SensitiveFields,
                            Gateway: entry.Gateway,
                            OwnerPrincipal: entry.OwnerPrincipal ?? ownerPrincipal,
                            AllowedPrincipals: entry.AllowedPrincipals,
                            AllowedGroups: entry.AllowedGroups,
                            TenantId: entry.TenantId ?? tenantScope,
                            RequireAcl: entry.RequireAcl || (ownerPrincipal is not null));
                        var rawCredential = SharedConnectionValidator.FindRawCredential(definition.Options, definition.Target);
                        if (rawCredential is not null)
                        {
                            EmitConnectionAudit(RequestActor(ctx),
                                "SHARED_CONNECTION_IMPORT_DENIED",
                                entry.Alias,
                                $"Connection option '{rawCredential}' must be a SECRET: or ENC: reference.",
                                allowed: false);
                            return Results.BadRequest(new { Error = $"Connection option '{rawCredential}' must be a SECRET: or ENC: reference, not a raw credential value." });
                        }

                        await writable.StoreAsync(definition, ct);
                        if (entry.Status.Equals("disabled", StringComparison.OrdinalIgnoreCase))
                            await writable.DisableAsync(entry.Alias, ct);

                        if (statusBefore == SecretLifecycleStatus.NotFound) createdCount++;
                        else updated++;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Results.BadRequest(new { Error = ex.Message });
                }

                EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_IMPORT", null, $"Created={createdCount}; Updated={updated}");
                return Results.Ok(new { Created = createdCount, Updated = updated });
            }).WithName("importAdminConnections");

            app.MapGet("/api/admin/connections/{alias}", async (HttpContext ctx, string alias,
                IServiceProvider services, IConfiguration cfg, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryValidateCatalogAlias(alias, out var decodedAlias, out var error)) return error!;
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                var status = await writable.GetStatusAsync(decodedAlias, ct);
                if (status == SecretLifecycleStatus.NotFound)
                    return Results.NotFound(new { Error = $"Connection '{decodedAlias}' was not found." });

                var definition = await writable.GetDefinitionAsync(decodedAlias, ct);

                return Results.Ok(ToConnectionCatalogEntry(decodedAlias, status, definition));
            }).WithName("getAdminConnection");

            app.MapPut("/api/admin/connections/{alias}", async (HttpContext ctx, string alias,
                SetConnectionCatalogEntryRequest request, IServiceProvider services, IConfiguration cfg,
                CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryValidateCatalogAlias(alias, out var decodedAlias, out var error)) return error!;
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                var caller = RequestCaller(ctx);
                var isLegacyApiKey = caller.SubjectType.Equals("service", StringComparison.OrdinalIgnoreCase) &&
                                     caller.SubjectId.Equals("legacy-api-key", StringComparison.OrdinalIgnoreCase);
                var entry = new SharedConnectionDefinition(
                    decodedAlias,
                    request?.ConnectorType ?? "",
                    request?.Target,
                    new Dictionary<string, string>(request?.Options ?? [], StringComparer.OrdinalIgnoreCase),
                    Disabled: false,
                    request?.SensitiveFields,
                    Gateway: request?.Gateway,
                    OwnerPrincipal: request?.OwnerPrincipal ?? (isLegacyApiKey ? null : caller.PrincipalKey),
                    AllowedPrincipals: request?.AllowedPrincipals,
                    AllowedGroups: request?.AllowedGroups,
                    TenantId: request?.TenantId ?? (isLegacyApiKey ? null : caller.TenantId),
                    RequireAcl: request?.RequireAcl ?? !isLegacyApiKey);
                var rawCredential = SharedConnectionValidator.FindRawCredential(entry.Options, entry.Target);
                if (rawCredential is not null)
                {
                    EmitConnectionAudit(RequestActor(ctx),
                        "SHARED_CONNECTION_WRITE_DENIED",
                        entry.Alias,
                        $"Connection option '{rawCredential}' must be a SECRET: or ENC: reference.",
                        allowed: false);
                    return Results.BadRequest(new { Error = $"Connection option '{rawCredential}' must be a SECRET: or ENC: reference, not a raw credential value." });
                }

                try
                {
                    var existed = await writable.GetStatusAsync(entry.Alias, ct) != SecretLifecycleStatus.NotFound;
                    await writable.StoreAsync(entry, ct);
                    EmitConnectionAudit(RequestActor(ctx),
                        existed ? "SHARED_CONNECTION_UPDATE" : "SHARED_CONNECTION_CREATE",
                        entry.Alias,
                        $"ConnectorType={entry.ConnectorType}");
                    return Results.NoContent();
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Results.BadRequest(new { Error = ex.Message });
                }
            }).WithName("setAdminConnection");

            app.MapPost("/api/admin/connections/{alias}/enable", async (HttpContext ctx, string alias,
                IServiceProvider services, IConfiguration cfg, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryValidateCatalogAlias(alias, out var decodedAlias, out var error)) return error!;
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                try
                {
                    await writable.EnableAsync(decodedAlias, ct);
                    EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_ENABLE", decodedAlias, "Status=active");
                    return Results.NoContent();
                }
                catch (KeyNotFoundException ex)
                {
                    return Results.NotFound(new { Error = ex.Message });
                }
            }).WithName("enableAdminConnection");

            app.MapPost("/api/admin/connections/{alias}/disable", async (HttpContext ctx, string alias,
                IServiceProvider services, IConfiguration cfg, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryValidateCatalogAlias(alias, out var decodedAlias, out var error)) return error!;
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                try
                {
                    await writable.DisableAsync(decodedAlias, ct);
                    EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_DISABLE", decodedAlias, "Status=disabled");
                    return Results.NoContent();
                }
                catch (KeyNotFoundException ex)
                {
                    return Results.NotFound(new { Error = ex.Message });
                }
            }).WithName("disableAdminConnection");

            app.MapPost("/api/admin/connections/{alias}/test", async (HttpContext ctx, string alias,
                IServiceProvider services, IConfiguration cfg, ConnectionDiagnosticEngine diagnostics,
                ISecretProvider secrets, ETL_SQL.Services.SecurityService security, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryValidateCatalogAlias(alias, out var decodedAlias, out var error)) return error!;
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                var status = await writable.GetStatusAsync(decodedAlias, ct);
                if (status == SecretLifecycleStatus.NotFound)
                    return Results.NotFound(new { Error = $"Connection '{decodedAlias}' was not found." });
                if (status == SecretLifecycleStatus.Disabled)
                {
                    EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_TEST_DENIED", decodedAlias, "Status=disabled", allowed: false);
                    return Results.Conflict(new { Alias = decodedAlias, Status = "disabled" });
                }

                SharedConnectionDefinition entry;
                try
                {
                    var testIdentity = ToExecutionIdentity(RequestCaller(ctx));
                    entry = await writable.ResolveAsync(decodedAlias, testIdentity, ct);
                }
                catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
                {
                    EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_TEST_DENIED", decodedAlias, "Status=unresolvable", allowed: false);
                    return Results.Conflict(new { Alias = decodedAlias, Status = "unresolvable", Error = ex.Message });
                }

                try
                {
                    var target = await ResolveSecretReferenceAsync(entry.Target, secrets, ct);
                    var options = await ResolveSecretReferencesAsync(entry.Options, secrets, ct);
                    var snapshot = ExecutionPolicySnapshot.Capture(
                        EnterprisePolicyRuntime.Current,
                        Environment.UserName,
                        ScriptExecutionMode.Batch,
                        "orchestrator-connection-test");
                    var timeoutSeconds = cfg.GetValue<int?>("Engine:Diagnostics:ProbeTimeoutSeconds") ?? 5;
                    var report = await diagnostics.DiagnoseAsync(
                        decodedAlias, entry.ConnectorType, target, options, security, snapshot, timeoutSeconds, ct);

                    EmitConnectionAudit(RequestActor(ctx),
                        "SHARED_CONNECTION_TEST",
                        decodedAlias,
                        report.Succeeded ? "Outcome=ok" : "Outcome=failed");
                    return Results.Ok(new
                    {
                        Alias = decodedAlias,
                        Succeeded = report.Succeeded,
                        Steps = report.Steps.Select(s => new
                        {
                            s.Layer,
                            Status = s.Status.ToString().ToLowerInvariant(),
                            s.Detail,
                            s.Remedy
                        })
                    });
                }
                catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
                {
                    EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_TEST_DENIED", decodedAlias, "Status=unresolvable", allowed: false);
                    return Results.Conflict(new { Alias = decodedAlias, Status = "unresolvable", Error = ex.Message });
                }
            }).WithName("testAdminConnection");

            app.MapGet("/api/admin/connections/{alias}/impact", async (HttpContext ctx, string alias,
                IServiceProvider services, IConfiguration cfg, IJobHistoryStore store, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryValidateCatalogAlias(alias, out var decodedAlias, out var error)) return error!;
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                if (await writable.GetStatusAsync(decodedAlias, ct) == SecretLifecycleStatus.NotFound)
                    return Results.NotFound(new { Error = $"Connection '{decodedAlias}' was not found." });

                var requestTenant = RequestTenant(ctx, cfg);
                var reference = $"SHARED:{decodedAlias}";
                var consumers = new List<ImpactConsumerResponse>();
                foreach (var job in await store.GetAllJobsAsync())
                {
                    if (!string.IsNullOrWhiteSpace(requestTenant) && !CanAccessJobTenant(job, requestTenant))
                        continue;
                    var content = File.Exists(job.Script)
                        ? await ReadBoundedAsync(job.Script, ct)
                        : job.Script;
                    if (ContainsReference(content, reference))
                    {
                        consumers.Add(new ImpactConsumerResponse(
                            "ScheduledJob",
                            job.Name,
                            job.TargetPath ?? job.Script,
                            job.LastRun,
                            null));
                    }
                }

                EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_IMPACT", decodedAlias, $"ConsumerCount={consumers.Count}");
                return Results.Ok(new ImpactReportResponse(reference, consumers.Count, consumers));
            }).WithName("impactAdminConnection");

            app.MapDelete("/api/admin/connections/{alias}", async (HttpContext ctx, string alias,
                IServiceProvider services, IConfiguration cfg, CancellationToken ct) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (ConnectionAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (services.GetService<IConnectionCatalogProvider>() is not IWritableConnectionCatalogProvider writable)
                    return Results.NotFound(new { Error = "No writable connection catalog is configured." });

                try
                {
                    var decodedAlias = Uri.UnescapeDataString(alias);
                    await writable.DeleteAsync(decodedAlias, ct);
                    EmitConnectionAudit(RequestActor(ctx), "SHARED_CONNECTION_DELETE", decodedAlias, "Status=deleted");
                    return Results.NoContent();
                }
                catch (KeyNotFoundException ex)
                {
                    return Results.NotFound(new { Error = ex.Message });
                }
            }).WithName("deleteAdminConnection");

            app.MapGet("/api/lineage/history/table/{name}", async (HttpContext ctx, string name,
                ITenantLineageCatalogStore catalog, IConfiguration cfg, int limit = 100) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (!TryResolveLineageTenant(ctx, cfg, out var tenant)) return Results.Forbid();
                var entries = await catalog.GetHistoryForTableAsync(tenant!, Uri.UnescapeDataString(name), limit);
                return Results.Ok(entries);
            }).WithName("getLineageHistoryForTable");

            app.MapGet("/api/lineage/history/tag/{key}", async (HttpContext ctx, string key,
                ITenantLineageCatalogStore catalog, IConfiguration cfg, string? value = null, int limit = 100) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (!TryResolveLineageTenant(ctx, cfg, out var tenant)) return Results.Forbid();
                var entries = await catalog.GetHistoryForTagAsync(tenant!, Uri.UnescapeDataString(key), value, limit);
                return Results.Ok(entries);
            }).WithName("getLineageHistoryForTag");

            app.MapGet("/api/lineage/history/missing-tags", async (HttpContext ctx,
                ITenantLineageCatalogStore catalog, IConfiguration cfg, int limit = 100) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (!TryResolveLineageTenant(ctx, cfg, out var tenant)) return Results.Forbid();
                var entries = await catalog.GetMissingMetadataAsync(tenant!,
                    ETL_SQL.Common.StewardshipTagCatalog.RequiredStewardshipTags.ToArray(),
                    Math.Clamp(limit, 1, 1000));
                return Results.Ok(entries);
            }).WithName("getLineageHistoryMissingTags");

            app.MapGet("/api/lineage/history/protected-data", async (HttpContext ctx,
                ITenantLineageCatalogStore catalog, IConfiguration cfg, int limit = 100) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                limit = Math.Clamp(limit, 1, 1000);
                if (!TryResolveLineageTenant(ctx, cfg, out var tenant)) return Results.Forbid();
                var entries = await catalog.GetRecentLineageAsync(tenant!, Math.Max(limit * 20, 1000));
                return Results.Ok(LineageProtectedData.FromHistory(entries).Take(limit));
            }).WithName("getLineageHistoryProtectedData");

            app.MapGet("/api/lineage/history/protected-data/suggestions", async (HttpContext ctx,
                ITenantLineageCatalogStore catalog, IConfiguration cfg, int limit = 100) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                limit = Math.Clamp(limit, 1, 1000);
                if (!TryResolveLineageTenant(ctx, cfg, out var tenant)) return Results.Forbid();
                var entries = await catalog.GetRecentLineageAsync(tenant!, Math.Max(limit * 20, 1000));
                return Results.Ok(LineageProtectedData.SuggestFromHistory(entries).Take(limit));
            }).WithName("getLineageHistoryProtectedDataSuggestions");

            app.MapPost("/api/scheduled-jobs/{name}/trigger", async (HttpContext ctx, string name,
                SchedulerService scheduler, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg,
                ILogger<Program> logger, TriggerScheduledJobRequest? request = null) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();

                var unescaped = Uri.UnescapeDataString(name);
                if (!TryNormalizeVariableOverrides(request?.Variables, out var overrides, out var validationError))
                    return Results.BadRequest(new { Error = validationError });
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), unescaped);
                if (job is null) return Results.NotFound(new { Error = $"Job '{name}' not found." });
                var required = overrides.Count == 0
                    ? OrchestratorObjectPermission.Execute
                    : OrchestratorObjectPermission.Override;
                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        required, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var triggerIdentity = caller.SubjectType.Equals("service", StringComparison.OrdinalIgnoreCase) &&
                                      caller.SubjectId.Equals("legacy-api-key", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : ToExecutionIdentity(caller);
                if (await DispatchCutoverEndpoints.TryRouteTriggerAsync(ctx, job.Id.Value, ToExecutionIdentity(caller), ctx.RequestAborted) is { } cutoverTrigger)
                    return cutoverTrigger;
                var triggerResult = await scheduler.TriggerJobWithOverridesAsync(job.Id, overrides, triggerIdentity);
                if (triggerResult == ManualTriggerResult.JobNotFound)
                    return Results.NotFound(new { Error = $"Job '{name}' not found." });
                if (triggerResult == ManualTriggerResult.AlreadyRunning)
                    return Results.Conflict(new
                    {
                        Error = $"Job '{unescaped}' already has an execution in progress. Retry the one-run trigger after it finishes."
                    });
                if (triggerResult == ManualTriggerResult.NodeOverloaded)
                {
                    ctx.Response.Headers.RetryAfter = "30";
                    return Results.Json(
                        new { Error = $"Job '{unescaped}' was not started: this Orchestrator node is overloaded. Retry shortly." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                var actor = RequestActor(ctx);
                logger.LogInformation(
                    "Job {JobName} triggered out of schedule by {Actor} with {OverrideCount} variable overrides ({OverrideNames}).",
                    unescaped, actor, overrides.Count, string.Join(',', overrides.Keys));
                // Warning, not Information: a manual trigger is a run that the schedule did not ask
                // for, which is the thing an operator is looking for when a job ran at an odd hour.
                EmitObjectMutationAudit(
                    caller, $"JOB:{unescaped}", "TRIGGER_JOB",
                    $"Job '{unescaped}' queued for immediate execution out of schedule.",
                    ctx.TraceIdentifier, SecurityEventSeverity.Warning);
                if (overrides.Count > 0)
                    EmitVariableOverrideAudit(caller, unescaped, overrides.Keys, ctx.TraceIdentifier);
                return Results.Accepted(uri: (string?)null, value: new { Message = $"Job '{unescaped}' queued for immediate execution." });
            }).WithName("triggerScheduledJob");

            app.MapPost("/api/scheduled-jobs/{name}/kill", async (HttpContext ctx, string name,
                IJobManager jobManager, IJobHistoryStore store,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg,
                ILogger<Program> logger) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();

                var unescaped = Uri.UnescapeDataString(name);
                var job = await store.GetJobAsync(RequestTenant(ctx, cfg), unescaped);
                if (job is null) return Results.NotFound(new { Error = $"Job '{name}' not found." });
                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Manage, job.CreatedBy, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (await DispatchCutoverEndpoints.TryRouteCancelAsync(ctx, job.Id.Value, ToExecutionIdentity(caller), ctx.RequestAborted) is { } cutoverCancel)
                    return cutoverCancel;
                var history = await store.GetHistoryAsync(job.Id, 10);
                var running = history.FirstOrDefault(h => h.Status == "RUNNING" && h.EndTime == null);
                if (running == null)
                    return Results.NotFound(new { Error = $"No running instance of job '{name}' found." });

                var killed = jobManager.KillJob(running.Id);
                // Another node behind the load balancer may be running it: record the request for
                // that node, which stops the run within Scheduler:CancelPollSeconds.
                var recorded = !killed && jobManager is SchedulerService scheduler
                    && await scheduler.RequestRunCancelAsync(running.Id, caller.PrincipalKey) == RunCancelDelivery.Recorded;
                if (killed || recorded)
                {
                    logger.LogWarning(
                        "Job {JobName} (historyId={HistoryId}) killed by {Actor}.",
                        unescaped, running.Id, RequestActor(ctx));
                    EmitObjectMutationAudit(
                        caller, $"JOB:{unescaped}", "KILL_JOB",
                        $"Run {running.Id} of job '{unescaped}' cancelled.",
                        ctx.TraceIdentifier, SecurityEventSeverity.Warning);
                }
                if (killed)
                    return Results.Ok(new { Message = $"Job '{unescaped}' (historyId={running.Id}) kill signal sent." });
                return recorded
                    ? Results.Accepted($"/api/job-runs/{running.Id}", new { Message = $"Job '{unescaped}' (historyId={running.Id}) runs on another node; the kill request was recorded for it." })
                    : Results.Problem($"Kill signal for history entry {running.Id} did not match a running job.");
            }).WithName("killScheduledJob");

            // ── Per-object authorization ─────────────────────────────────────

            app.MapGet("/api/authorization/{kind}/{name}", async (
                HttpContext ctx,
                string kind,
                string name,
                IJobHistoryStore jobs,
                IJobCatalogStore catalog,
                IOrchestratorAuthorizationStore grants,
                OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (GrantModelUnavailable(cfg) is { } unavailable) return unavailable;
                if (!TryParseObjectKind(kind, out var objectKind))
                    return Results.BadRequest(new { Error = "Kind must be JOB, SCHEDULE, NOTIFICATION, or BUNDLE." });
                var objectName = Uri.UnescapeDataString(name);
                var owner = await ReadObjectOwnerAsync(objectKind, objectName, RequestTenant(ctx, cfg), jobs, catalog, grants);
                if (owner.Exists == false) return Results.NotFound();
                if (!await authorization.CanAsync(
                        RequestCaller(ctx), objectKind, owner.Id!, owner.TenantId,
                        OrchestratorObjectPermission.Manage, owner.Owner, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var stored = await grants.GetObjectGrantsAsync(owner.Id!, ctx.RequestAborted);
                return Results.Ok(stored.Select(ObjectGrantResponse.From).ToList());
            }).WithName("getOrchestratorObjectGrants");

            app.MapPut("/api/authorization/{kind}/{name}/{principalKind}/{principalId}", async (
                HttpContext ctx,
                string kind,
                string name,
                string principalKind,
                string principalId,
                SetObjectGrantRequest request,
                IJobHistoryStore jobs,
                IJobCatalogStore catalog,
                IOrchestratorAuthorizationStore grants,
                OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (GrantModelUnavailable(cfg) is { } unavailable) return unavailable;
                if (!TryParseObjectKind(kind, out var objectKind)
                    || !Enum.TryParse<OrchestratorPrincipalKind>(principalKind, true, out var parsedPrincipalKind)
                    || !Enum.TryParse<OrchestratorObjectPermission>(request.Permission, true, out var permission))
                    return Results.BadRequest(new
                    {
                        Error = "Use JOB|SCHEDULE|NOTIFICATION|BUNDLE, USER|GROUP|SERVICE, and READ|EXECUTE|OVERRIDE|MANAGE."
                    });
                var objectName = Uri.UnescapeDataString(name);
                var normalizedPrincipalId = Uri.UnescapeDataString(principalId).Trim();
                if (normalizedPrincipalId.Length is 0 or > 128)
                    return Results.BadRequest(new { Error = "PrincipalId must contain 1 to 128 characters." });
                var owner = await ReadObjectOwnerAsync(objectKind, objectName, RequestTenant(ctx, cfg), jobs, catalog, grants);
                if (owner.Exists == false) return Results.NotFound();
                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, objectKind, owner.Id!, owner.TenantId,
                        OrchestratorObjectPermission.Manage, owner.Owner, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var grant = new OrchestratorObjectGrant(
                    owner.Id!, objectKind, parsedPrincipalKind, normalizedPrincipalId,
                    permission, caller.PrincipalKey);
                await grants.SaveObjectGrantAsync(grant, ctx.RequestAborted);
                EmitObjectAuthorizationAudit(caller, grant, objectName, "GRANT", ctx.TraceIdentifier);
                return Results.Ok(ObjectGrantResponse.From(grant));
            }).WithName("setOrchestratorObjectGrant");

            app.MapDelete("/api/authorization/{kind}/{name}/{principalKind}/{principalId}", async (
                HttpContext ctx,
                string kind,
                string name,
                string principalKind,
                string principalId,
                IJobHistoryStore jobs,
                IJobCatalogStore catalog,
                IOrchestratorAuthorizationStore grants,
                OrchestratorObjectAuthorizationService authorization,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (GrantModelUnavailable(cfg) is { } unavailable) return unavailable;
                if (!TryParseObjectKind(kind, out var objectKind)
                    || !Enum.TryParse<OrchestratorPrincipalKind>(principalKind, true, out var parsedPrincipalKind))
                    return Results.BadRequest(new { Error = "Kind or principal kind is invalid." });
                var objectName = Uri.UnescapeDataString(name);
                var normalizedPrincipalId = Uri.UnescapeDataString(principalId).Trim();
                var owner = await ReadObjectOwnerAsync(objectKind, objectName, RequestTenant(ctx, cfg), jobs, catalog, grants);
                if (owner.Exists == false) return Results.NotFound();
                var caller = RequestCaller(ctx);
                if (!await authorization.CanAsync(
                        caller, objectKind, owner.Id!, owner.TenantId,
                        OrchestratorObjectPermission.Manage, owner.Owner, ctx.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var deleted = await grants.DeleteObjectGrantAsync(
                    owner.Id!, parsedPrincipalKind, normalizedPrincipalId, ctx.RequestAborted);
                if (deleted)
                {
                    EmitObjectAuthorizationAudit(
                        caller,
                        new OrchestratorObjectGrant(
                            owner.Id!, objectKind, parsedPrincipalKind, normalizedPrincipalId,
                            OrchestratorObjectPermission.Read, caller.PrincipalKey),
                        objectName,
                        "REVOKE",
                        ctx.TraceIdentifier);
                }
                return deleted ? Results.NoContent() : Results.NotFound();
            }).WithName("deleteOrchestratorObjectGrant");

            // ── Ownership ─────────────────────────────────────────────────────
            //
            // Administrator-only, and deliberately not merely MANAGE. Ownership is the authority that
            // grants are administered *from* — an owner may manage their object, including who else
            // reaches it — so an owner who could hand ownership on would be able to widen access
            // without anyone administering it. Reassignment is therefore an administrative act, which
            // also gives the departure case an answer: an owner who leaves no longer strands the
            // object, because someone can be made accountable for it.

            app.MapGet("/api/authorization/unowned", async (
                HttpContext ctx,
                IOrchestratorAuthorizationStore grants,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (GrantModelUnavailable(cfg) is { } unavailable) return unavailable;
                if (!IsObjectAdministrator(RequestCaller(ctx)))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                var unowned = await grants.GetUnownedObjectsAsync(RequestTenant(ctx, cfg), ctx.RequestAborted);
                return Results.Ok(unowned.Select(UnownedObjectResponse.From).ToList());
            }).WithName("getUnownedOrchestratorObjects");

            app.MapPut("/api/authorization/{kind}/{name}/owner", async (
                HttpContext ctx,
                string kind,
                string name,
                SetObjectOwnerRequest request,
                IJobHistoryStore jobs,
                IJobCatalogStore catalog,
                IOrchestratorAuthorizationStore grants,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (GrantModelUnavailable(cfg) is { } unavailable) return unavailable;
                if (!TryParseObjectKind(kind, out var objectKind))
                    return Results.BadRequest(new { Error = "Kind must be JOB, SCHEDULE, NOTIFICATION, or BUNDLE." });
                if (!TryParseOwner(request?.PrincipalKind, request?.PrincipalId, objectKind, out var ownerKey, out var error))
                    return Results.BadRequest(new { Error = error });

                var caller = RequestCaller(ctx);
                // Resolved within the caller's tenant before the role is checked, so an administrator
                // of one tenant learns nothing about another tenant's names.
                var objectName = Uri.UnescapeDataString(name);
                var owner = await ReadObjectOwnerAsync(objectKind, objectName, RequestTenant(ctx, cfg), jobs, catalog, grants);
                if (owner.Exists == false) return Results.NotFound();
                if (!IsObjectAdministrator(caller))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);

                if (!await grants.SetObjectOwnerAsync(owner.Id!, objectKind, ownerKey, ctx.RequestAborted))
                    return Results.NotFound();
                EmitOwnershipAudit(caller, objectKind, objectName, owner.Owner, ownerKey, ctx.TraceIdentifier);
                return Results.Ok(new
                {
                    ObjectId = owner.Id,
                    Kind = objectKind.ToString().ToUpperInvariant(),
                    Name = objectName,
                    PreviousOwner = owner.Owner,
                    Owner = ownerKey
                });
            }).WithName("setOrchestratorObjectOwner");

            app.MapPost("/api/authorization/adopt", async (
                HttpContext ctx,
                AdoptUnownedObjectsRequest request,
                IOrchestratorAuthorizationStore grants,
                IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (GrantModelUnavailable(cfg) is { } unavailable) return unavailable;
                if (!IsObjectAdministrator(RequestCaller(ctx)))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                OrchestratorObjectKind? onlyKind = null;
                if (!string.IsNullOrWhiteSpace(request?.Kind))
                {
                    if (!TryParseObjectKind(request.Kind, out var parsedKind))
                        return Results.BadRequest(new { Error = "Kind must be JOB, SCHEDULE, NOTIFICATION, or BUNDLE." });
                    onlyKind = parsedKind;
                }
                if (!TryParseOwner(request?.PrincipalKind, request?.PrincipalId, onlyKind, out var ownerKey, out var error))
                    return Results.BadRequest(new { Error = error });

                var caller = RequestCaller(ctx);
                var unowned = await grants.GetUnownedObjectsAsync(RequestTenant(ctx, cfg), ctx.RequestAborted);
                var adopted = new List<UnownedObjectResponse>();
                foreach (var candidate in unowned)
                {
                    if (onlyKind is { } wanted && candidate.ObjectKind != wanted) continue;
                    // Audited one object at a time rather than once for the batch: adoption is how a
                    // box that has just attached a Portal assigns accountability for everything it
                    // already had, and "who became responsible for this object, and when" has to be
                    // answerable per object rather than by reading a count.
                    if (!await grants.SetObjectOwnerAsync(
                            candidate.ObjectId, candidate.ObjectKind, ownerKey, ctx.RequestAborted))
                        continue;
                    EmitOwnershipAudit(
                        caller, candidate.ObjectKind, candidate.Name, null, ownerKey, ctx.TraceIdentifier);
                    adopted.Add(UnownedObjectResponse.From(candidate));
                }
                return Results.Ok(new { Owner = ownerKey, Count = adopted.Count, Adopted = adopted });
            }).WithName("adoptUnownedOrchestratorObjects");

            // ── Script browser ────────────────────────────────────────────────

            app.MapGet("/api/scripts", (HttpContext ctx, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();

                var root = GetScriptRoot(cfg);
                if (!Directory.Exists(root))
                    return Results.Ok(new { Root = root, Files = Array.Empty<string>() });

                var files = Directory.EnumerateFiles(root, "*.etlsql", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                    .OrderBy(f => f)
                    .ToArray();

                return Results.Ok(new { Root = root, Files = files });
            }).WithName("listScripts");

            app.MapGet("/api/scripts/content", async (HttpContext ctx, IConfiguration cfg, string path) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(path))
                    return Results.BadRequest(new { Error = "path query parameter is required." });

                var fullRoot = Path.GetFullPath(GetScriptRoot(cfg));
                if (!Directory.Exists(fullRoot))
                    return Results.NotFound(new { Error = $"Script '{path}' not found." });

                // Allowlist: only an actual *.etlsql script under the configured root may be read. The
                // request value is used solely to select a match; the path handed to the reader comes
                // from the directory enumeration, never directly from the request. This both prevents
                // traversal outside the root and reading non-script files.
                var requested = Path.GetFullPath(Path.Combine(fullRoot, path));
                var match = Directory.EnumerateFiles(fullRoot, "*.etlsql", SearchOption.AllDirectories)
                    .FirstOrDefault(f => string.Equals(Path.GetFullPath(f), requested, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                    return Results.NotFound(new { Error = $"Script '{path}' not found." });

                var content = await File.ReadAllTextAsync(match);
                return Results.Ok(new { Path = path, Content = content });
            }).WithName("getScriptContent");

            // ── Published bundle lockbox ───────────────────────────────────

            app.MapGet("/api/bundles", async (HttpContext ctx, IBundleStore store, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (BundleReadDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out var bundleTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (bundleTenant is not null)
                {
                    if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await tenantStore.GetBundlesAsync(bundleTenant));
                }
                return Results.Ok(await store.GetBundlesAsync());
            }).WithName("listBundles");

            app.MapPost("/api/bundles", async (HttpContext ctx, PublishBundleApiRequest req,
                IBundleStore store, IOrchestratorAuthorizationStore ownership,
                OrchestratorObjectAuthorizationService authorization, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (BundlePublishDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out var bundleTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (req.Bundle == null)
                    return Results.BadRequest(new { Error = "Bundle is required." });
                if (string.IsNullOrWhiteSpace(req.Bundle.BundleName))
                    return Results.BadRequest(new { Error = "BundleName is required." });
                if (string.IsNullOrWhiteSpace(req.Bundle.EntryPath))
                    return Results.BadRequest(new { Error = "EntryPath is required." });
                if (req.Bundle.Files == null || req.Bundle.Files.Count == 0)
                    return Results.BadRequest(new { Error = "At least one file is required." });

                // An installation with only an API key has no users. The key may publish everything.
                var authority = BundlePublishAuthority.Unchecked;
                var bundle = req.Bundle;
                if (!OrchestratorAuthorizationMode.IsLegacy(cfg))
                {
                    var caller = RequestCaller(ctx);
                    var decision = await BundlePublishRights.DecideAsync(
                        bundle.BundleName,
                        await ownership.GetObjectOwnershipAsync(
                            bundleTenant?.Tenant.Value, OrchestratorObjectKind.Bundle, bundle.BundleName, ctx.RequestAborted),
                        caller.PrincipalKey, caller.EffectiveGroups, req.OwnerGroup,
                        existing => authorization.CanAsync(
                            caller, OrchestratorObjectKind.Bundle, existing.ObjectId, existing.TenantId,
                            OrchestratorObjectPermission.Manage, existing.Owner, ctx.RequestAborted));
                    if (decision.Authority is null)
                        return Results.Json(new { Error = decision.Message }, statusCode: decision.Refusal switch
                        {
                            BundlePublishRefusal.UnknownGroup => StatusCodes.Status400BadRequest,
                            BundlePublishRefusal.OtherOwner => StatusCodes.Status409Conflict,
                            _ => StatusCodes.Status403Forbidden
                        });
                    authority = decision.Authority;
                    // The version names the verified caller, not whoever the request says it is.
                    bundle = bundle with { Publisher = RequestActor(ctx) };
                }
                else if (!string.IsNullOrWhiteSpace(req.OwnerGroup))
                {
                    return Results.BadRequest(new { Error = "OWNER_GROUP needs users and groups. This Orchestrator only has an API key." });
                }

                var reencrypted = BundlePublishSupport.ReEncryptRequest(bundle, req.Password, SecurityService.GetMachineKey());
                try
                {
                    if (bundleTenant is null)
                        return Results.Ok(await store.PublishBundleAsync(reencrypted, authority));
                    if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await tenantStore.PublishBundleAsync(bundleTenant, reencrypted, authority));
                }
                catch (BundleOwnershipChangedException ex)
                {
                    return Results.Conflict(new { Error = ex.Message });
                }
            }).WithName("publishBundle");

            app.MapGet("/api/bundles/unassigned", async (HttpContext ctx, IBundleStore store, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (LegacyBundleAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out _))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                return Results.Ok(await tenantStore.GetUnassignedDefaultBundlesAsync(ctx.RequestAborted));
            }).WithName("listUnassignedDefaultBundles");

            app.MapPost("/api/bundles/reassign", async (HttpContext ctx, ReassignDefaultBundlesRequest? req,
                IBundleStore store, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (LegacyBundleAdministrationDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out var bundleTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (bundleTenant is null)
                {
                    return Results.BadRequest(new
                    {
                        Error = "A target tenant context (caller tenant claim or Orchestrator:TenantId) is required to reassign legacy bundles."
                    });
                }
                if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

                try
                {
                    var reassigned = await tenantStore.ReassignDefaultBundlesAsync(
                        bundleTenant,
                        req?.BundleName,
                        req?.IncludeUnbound ?? false,
                        ctx.RequestAborted);
                    return Results.Ok(new
                    {
                        TenantId = bundleTenant.Tenant.Value,
                        ReassignedVersions = reassigned
                    });
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Conflict(new { Error = ex.Message });
                }
            }).WithName("reassignDefaultBundles");

            app.MapGet("/api/bundles/{name}/versions", async (HttpContext ctx, string name,
                IBundleStore store, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (BundleReadDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out var bundleTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var unescaped = Uri.UnescapeDataString(name);
                if (bundleTenant is not null)
                {
                    if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    return Results.Ok(await tenantStore.GetVersionsAsync(bundleTenant, unescaped));
                }
                return Results.Ok(await store.GetVersionsAsync(unescaped));
            }).WithName("listBundleVersions");

            app.MapGet("/api/bundles/{name}/versions/{version:int}", async (HttpContext ctx, string name, int version,
                IBundleStore store, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (BundleReadDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out var bundleTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var unescaped = Uri.UnescapeDataString(name);
                BundleVersionInfo? result;
                if (bundleTenant is not null)
                {
                    if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    result = await tenantStore.GetVersionAsync(bundleTenant, unescaped, version);
                }
                else
                {
                    result = await store.GetVersionAsync(unescaped, version);
                }
                return result == null ? Results.NotFound(new { Error = $"Bundle '{name}' version {version} not found." }) : Results.Ok(result);
            }).WithName("getBundleVersion");

            app.MapGet("/api/bundles/{name}/versions/{version:int}/files", async (HttpContext ctx, string name, int version,
                IBundleStore store, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (BundleReadDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out var bundleTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var unescaped = Uri.UnescapeDataString(name);
                if (bundleTenant is not null)
                {
                    if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    if (await tenantStore.GetVersionAsync(bundleTenant, unescaped, version) == null)
                        return Results.NotFound(new { Error = $"Bundle '{name}' version {version} not found." });
                    return Results.Ok(await tenantStore.GetFilesAsync(bundleTenant, unescaped, version));
                }
                if (await store.GetVersionAsync(unescaped, version) == null)
                    return Results.NotFound(new { Error = $"Bundle '{name}' version {version} not found." });
                return Results.Ok(await store.GetFilesAsync(unescaped, version));
            }).WithName("listBundleFiles");

            app.MapGet("/api/bundles/{name}/versions/{version:int}/dependencies", async (HttpContext ctx, string name, int version,
                IBundleStore store, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                if (BundleReadDenied(ctx, cfg)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!TryResolveBundleTenant(ctx, cfg, out var bundleTenant))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var unescaped = Uri.UnescapeDataString(name);
                if (bundleTenant is not null)
                {
                    if (RequireTenantBundleStore(ctx, store) is not { } tenantStore)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    if (await tenantStore.GetVersionAsync(bundleTenant, unescaped, version) == null)
                        return Results.NotFound(new { Error = $"Bundle '{name}' version {version} not found." });
                    return Results.Ok(await tenantStore.GetDependenciesAsync(bundleTenant, unescaped, version));
                }
                if (await store.GetVersionAsync(unescaped, version) == null)
                    return Results.NotFound(new { Error = $"Bundle '{name}' version {version} not found." });
                return Results.Ok(await store.GetDependenciesAsync(unescaped, version));
            }).WithName("listBundleDependencies");

            // ── Service management ────────────────────────────────────────────

            app.MapGet("/management/status", (HttpContext ctx, IConfiguration cfg) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();

                var proc = Process.GetCurrentProcess();
                return Results.Ok(new
                {
                    Status = "Running",
                    UptimeSeconds = (DateTime.UtcNow - _startTime).TotalSeconds,
                    ProcessId = proc.Id,
                    StartedAt = _startTime,
                    Version = typeof(JobApiEndpoints).Assembly.GetName().Version?.ToString() ?? "unknown"
                });
            }).WithName("serviceStatus");

            app.MapPost("/management/stop", (HttpContext ctx, IConfiguration cfg,
                IHostApplicationLifetime lifetime, ILogger<Program> logger) =>
            {
                if (ApiKeyDenied(ctx, cfg)) return Results.Unauthorized();
                var caller = RequestCaller(ctx);
                // Stopping the scheduler halts every tenant's jobs on this host, so where callers
                // carry an identity it takes a host-level administrator (never a tenant-scoped Admin
                // on a shared Orchestrator). In legacy mode the API key is the only identity there
                // is, and holding it is the authorization.
                if (!IsHostAdministrator(ctx, cfg))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                EmitObjectMutationAudit(
                    caller,
                    $"SERVICE:{Environment.MachineName}",
                    "STOP",
                    "Graceful stop requested via management API",
                    ctx.TraceIdentifier,
                    SecurityEventSeverity.Warning);
                logger.LogWarning("Graceful stop requested via management API.");
                lifetime.StopApplication();
                return Results.Ok(new { Message = "Stop signal sent. Service will shut down and restart if managed by OS supervisor." });
            }).WithName("serviceStop");
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static string? _cachedApiKey;
        private static string[] _cachedPreviousApiKeys = Array.Empty<string>();
        private static byte[]? _cachedApiKeyDigest;
        private static byte[][] _cachedPreviousApiKeyDigests = Array.Empty<byte[]>();
        private static string? _cachedScriptRoot;
        private static string? _cachedConfigFingerprint;
        private static readonly object _configLock = new();
        private static bool _configInitialized = false;

        private static void InitializeCache(IConfiguration cfg)
        {
            var apiKey = cfg["Orchestrator:ApiKey"];
            var previousApiKeys = cfg.GetSection("Orchestrator:PreviousApiKeys").Get<string[]>() ?? Array.Empty<string>();
            var maxPreviousApiKeys = Math.Max(0, cfg.GetValue<int?>("Orchestrator:MaxPreviousApiKeys") ?? 1);
            var scriptRoot = cfg["Orchestrator:ScriptRoot"] ?? AppDomain.CurrentDomain.BaseDirectory;
            var fingerprint = string.Join('\u001f', [apiKey ?? "", scriptRoot, maxPreviousApiKeys.ToString(), .. previousApiKeys]);
            if (_configInitialized && string.Equals(_cachedConfigFingerprint, fingerprint, StringComparison.Ordinal))
                return;

            lock (_configLock)
            {
                if (_configInitialized && string.Equals(_cachedConfigFingerprint, fingerprint, StringComparison.Ordinal))
                    return;

                _cachedApiKey = apiKey;
                _cachedPreviousApiKeys = previousApiKeys;
                _cachedScriptRoot = scriptRoot;
                _cachedApiKeyDigest = null;

                if (!string.IsNullOrWhiteSpace(_cachedApiKey))
                {
                    _cachedApiKeyDigest = SHA256.HashData(Encoding.UTF8.GetBytes(_cachedApiKey));
                }

                var digests = new List<byte[]>();
                foreach (var k in _cachedPreviousApiKeys.Take(maxPreviousApiKeys).Where(key => !string.IsNullOrWhiteSpace(key)))
                {
                    digests.Add(SHA256.HashData(Encoding.UTF8.GetBytes(k)));
                }
                _cachedPreviousApiKeyDigests = digests.ToArray();

                _cachedConfigFingerprint = fingerprint;
                _configInitialized = true;
            }
        }

        private const string CallerItemKey = "ETL_SQL.Orchestrator.VerifiedCaller";

        /// <summary>The cryptographically verified caller, or the explicit legacy service principal.</summary>
        internal static OrchestratorCaller RequestCaller(HttpContext ctx) =>
            ctx.Items.TryGetValue(CallerItemKey, out var value) && value is OrchestratorCaller caller
                ? caller
                : new OrchestratorCaller("service", "unverified", "Unverified caller", [], []);

        /// <summary>
        /// The tenant this request's object names resolve in. Every name-addressed catalog lookup goes
        /// through it: a name identifies an object only within a tenant, so resolving without one would
        /// be the ambiguity the surrogate id exists to remove, reintroduced at the edge.
        /// </summary>
        internal static string? RequestTenant(HttpContext context, IConfiguration configuration) =>
            TryResolveRequestTenant(context, configuration, out var tenantId) ? tenantId : null;

        /// <summary>
        /// True for a verified caller whose tenant is not the one this Orchestrator belongs to. A caller that
        /// can't be verified is left to the endpoint, which refuses it.
        /// </summary>
        internal static bool IsCallerOfAnotherTenant(HttpContext context, IConfiguration configuration) =>
            !string.IsNullOrWhiteSpace(configuration["Orchestrator:TenantId"])
            && OrchestratorAuthorizationMode.RequiresFederatedIdentity(configuration)
            && FederatedIdentityAccepted(context, configuration)
            && !TryResolveRequestTenant(context, configuration, out _);

        internal static bool TryResolveRequestTenant(
            HttpContext context,
            IConfiguration configuration,
            out string? tenantId)
        {
            tenantId = RequestCaller(context).TenantId;
            var configuredValue = configuration["Orchestrator:TenantId"];
            if (string.IsNullOrWhiteSpace(configuredValue))
                return true;

            var configured = TenantId.FromTrustedSource(configuredValue).Value;
            if (tenantId is not null && !string.Equals(tenantId, configured, StringComparison.Ordinal))
                return false;
            tenantId = configured;
            return true;
        }

        private static bool TryResolveBundleTenant(
            HttpContext context,
            IConfiguration configuration,
            out TenantContext? tenant)
        {
            tenant = null;
            if (!TryResolveRequestTenant(context, configuration, out var resolvedTenantId))
                return false;

            var callerTenant = RequestCaller(context).TenantId;
            if (!string.IsNullOrWhiteSpace(callerTenant))
                tenant = TenantContext.FromVerifiedCredential(callerTenant);
            else if (!string.IsNullOrWhiteSpace(resolvedTenantId))
                tenant = TenantContext.FromHostConfiguration(resolvedTenantId);
            return true;
        }

        private static TenantContext? ResolveBundleTenantOrNull(
            HttpContext context,
            IConfiguration configuration) =>
            TryResolveBundleTenant(context, configuration, out var tenant) ? tenant : null;

        private static ITenantBundleStore? RequireTenantBundleStore(HttpContext ctx, IBundleStore store) =>
            store as ITenantBundleStore ?? ctx.RequestServices.GetService<ITenantBundleStore>();

        private static bool TryResolveLineageTenant(
            HttpContext context,
            IConfiguration configuration,
            out TenantContext? tenant)
        {
            tenant = null;
            if (!TryResolveRequestTenant(context, configuration, out var tenantId))
                return false;

            var callerTenant = RequestCaller(context).TenantId;
            tenant = !string.IsNullOrWhiteSpace(callerTenant)
                ? TenantContext.FromVerifiedCredential(callerTenant)
                : TenantContext.FromHostConfiguration(
                    string.IsNullOrWhiteSpace(tenantId) ? "portal-host" : tenantId);
            return true;
        }

        internal static bool CanAccessJobTenant(JobDefinition job, string? requestTenant) =>
            job.TenantId is null ||
            string.Equals(job.TenantId, requestTenant, StringComparison.Ordinal);

        /// <summary>Stable, sanitized audit identity derived only from the verified assertion.</summary>
        internal static string RequestActor(HttpContext ctx)
        {
            var actor = RequestCaller(ctx).AuditActor;
            return actor.Length <= 192 ? actor : actor[..192];
        }

        internal static ExecutionIdentity ToExecutionIdentity(OrchestratorCaller caller) => new()
        {
            EffectiveUser = caller.PrincipalKey,
            RealUser = caller.AuditActor,
            IsAdmin = caller.IsInRole("Admin"),
            TenantId = caller.TenantId,
            Roles = caller.Roles,
            // The token's ceiling travels with the identity into the engine. Without it an ad-hoc
            // script submitted by a service principal is judged scopeless — denied every object
            // permission — while the same verb sent to an endpoint here is allowed.
            Scopes = caller.EffectiveScopes,
            // Names, not principal keys. Row-level security asks HAS_GROUP('Finance') — the name a
            // script author wrote — while a grant resolves against the opaque key. This carried the
            // key's predecessor, the numeric group id, so HAS_GROUP could never match in a scheduled
            // job even though it matched in the Portal's own execution path.
            Groups = caller.EffectiveGroupNames,
            PrincipalGroups = caller.EffectiveGroups,
            ToolPrincipal = ProjectToolPrincipal(caller)
        };

        private static ToolExecutionPrincipal? ProjectToolPrincipal(OrchestratorCaller caller)
        {
            if (string.IsNullOrWhiteSpace(caller.TenantId)) return null;

            var kind = caller.SubjectType.ToLowerInvariant() switch
            {
                "user" => ToolPrincipalKind.User,
                "service" => ToolPrincipalKind.Service,
                _ => (ToolPrincipalKind?)null
            };
            return kind is { } subjectKind
                ? new ToolExecutionPrincipal(caller.TenantId, subjectKind, caller.SubjectId, caller.GroupIds,
                    OrchestratorObjectAuthorizationService.WithinScopeCeiling(caller, OrchestratorObjectPermission.Execute))
                : null;
        }

        /// <summary>An ad-hoc job belongs to the tenant that submitted it; a role does not cross that.</summary>
        private static bool SameAdHocTenant(OrchestratorCaller caller, JobEntry entry) =>
            OrchestratorObjectAuthorizationService.TenantsMatch(caller.TenantId, entry.TenantId);

        private static bool CanAccessAdHoc(OrchestratorCaller caller, JobEntry entry) =>
            caller.IsInRole("Admin")
            || string.Equals(caller.PrincipalKey, entry.OwnerPrincipal, StringComparison.OrdinalIgnoreCase);

        // Bounds the rows a list endpoint reads from the store on one request while it fills a page.
        private const int MaxScannedListRows = 50_000;

        /// <summary>
        /// One page of the rows a caller may see, from a store that pages by (limit, offset).
        ///
        /// <para>Authorization filters rows after they are read, so applying the caller's limit and
        /// offset to the store's rows returned short or empty pages whenever earlier rows belonged to
        /// other tenants or principals. The limit and offset here count visible rows; the store is
        /// read in batches until the page is full or the store has no more.</para>
        /// </summary>
        internal static async Task<IReadOnlyList<T>> ReadVisiblePageAsync<T>(
            Func<int, int, Task<IReadOnlyList<T>>> readRaw,
            Func<IReadOnlyList<T>, Task<List<T>>> visibleOf,
            int limit,
            int offset)
        {
            var page = new List<T>(Math.Min(limit, 1000));
            var batch = Math.Max(limit + offset, 100);
            var skipped = 0;
            for (var rawOffset = 0; rawOffset < MaxScannedListRows;)
            {
                var raw = await readRaw(batch, rawOffset);
                foreach (var row in await visibleOf(raw))
                {
                    if (skipped < offset) { skipped++; continue; }
                    page.Add(row);
                    if (page.Count == limit) return page;
                }
                if (raw.Count < batch) break;
                rawOffset += raw.Count;
            }
            return page;
        }

        /// <summary>
        /// The first <paramref name="limit"/> visible rows from a store that can only be asked for its
        /// newest N. Asks for a larger N until enough rows are visible or the store runs out, for the
        /// same reason as <see cref="ReadVisiblePageAsync"/>.
        /// </summary>
        internal static async Task<IReadOnlyList<T>> ReadVisiblePrefixAsync<T>(
            Func<int, Task<IReadOnlyList<T>>> readNewest,
            Func<IReadOnlyList<T>, Task<IReadOnlyList<T>>> visibleOf,
            int limit)
        {
            for (var take = limit; ; take = Math.Min(take * 4, MaxScannedListRows))
            {
                var raw = await readNewest(take);
                var visible = await visibleOf(raw);
                if (visible.Count >= limit) return visible.Take(limit).ToList();
                if (raw.Count < take || take >= MaxScannedListRows) return visible;
            }
        }

        private static TenantContext? ResolveEvidenceTenantOrNull(
            HttpContext context,
            IConfiguration configuration)
        {
            if (!TryResolveRequestTenant(context, configuration, out var resolvedTenantId))
                return null;

            var callerTenant = RequestCaller(context).TenantId;
            if (!string.IsNullOrWhiteSpace(callerTenant))
                return TenantContext.FromVerifiedCredential(callerTenant);
            if (!string.IsNullOrWhiteSpace(resolvedTenantId))
                return TenantContext.FromHostConfiguration(resolvedTenantId);
            return null;
        }

        private static async Task<IReadOnlyList<T>> FilterReadableJobRowsAsync<T>(
            IReadOnlyList<T> rows,
            Func<T, string> jobName,
            OrchestratorCaller caller,
            string? tenantId,
            IJobHistoryStore jobs,
            OrchestratorObjectAuthorizationService authorization,
            CancellationToken cancellationToken,
            Func<T, string?>? rowTenantId = null,
            Func<T, JobId>? rowJobId = null)
        {
            var access = new Dictionary<string, (bool CanRead, JobId JobId)>(StringComparer.OrdinalIgnoreCase);
            var visible = new List<T>();
            foreach (var row in rows)
            {
                if (rowTenantId is not null
                    && !OrchestratorObjectAuthorizationService.TenantsMatch(tenantId, rowTenantId(row)))
                    continue;

                var name = jobName(row);
                if (!access.TryGetValue(name, out var cached))
                {
                    var job = await jobs.GetJobAsync(tenantId, name);
                    var canRead = job is not null && await authorization.CanAsync(
                        caller, OrchestratorObjectKind.Job, job.Id, job.TenantId,
                        OrchestratorObjectPermission.Read, job.CreatedBy, cancellationToken);
                    cached = (canRead, job?.Id ?? default);
                    access[name] = cached;
                }
                if (!cached.CanRead) continue;
                if (rowJobId is not null)
                {
                    var actualJobId = rowJobId(row);
                    if (actualJobId.IsAssigned && cached.JobId.IsAssigned && actualJobId != cached.JobId)
                        continue;
                }
                visible.Add(row);
            }
            return visible;
        }

        internal static bool TryNormalizeVariableOverrides(
            IReadOnlyDictionary<string, string>? requested,
            out IReadOnlyDictionary<string, string> normalized,
            out string? error)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            normalized = result;
            error = null;
            if (requested is null || requested.Count == 0) return true;
            if (requested.Count > 32)
            {
                error = "At most 32 variable overrides may be supplied.";
                return false;
            }

            foreach (var (rawName, value) in requested)
            {
                var name = rawName?.Trim() ?? string.Empty;
                if (name.StartsWith('@')) name = name[1..];
                if (name.Length is 0 or > 128 || !IsVariableName(name))
                {
                    error = $"Variable name '{rawName}' is invalid. Use letters, numbers, and underscores, beginning with a letter or underscore.";
                    return false;
                }
                if (value is null || value.Length > 4096)
                {
                    error = $"Variable '@{name}' must have a value no longer than 4096 characters.";
                    return false;
                }
                if (!result.TryAdd("@" + name, value))
                {
                    error = $"Variable '@{name}' was supplied more than once.";
                    return false;
                }
            }
            return true;
        }

        private static bool IsVariableName(string name) =>
            (char.IsLetter(name[0]) || name[0] == '_')
            && name.Skip(1).All(c => char.IsLetterOrDigit(c) || c == '_');

        private static void EmitVariableOverrideAudit(
            OrchestratorCaller caller,
            string jobName,
            IEnumerable<string> variableNames,
            string correlationId)
        {
            var names = variableNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                SecurityEventSeverity.Warning,
                SecurityEventType.OverrideAttempt,
                caller.AuditActor,
                caller.PrincipalKey,
                $"JOB:{jobName}",
                SecurityEventDecision.Allowed,
                $"MANUAL_TRIGGER_VARIABLE_OVERRIDE: Count={names.Length}; Names={string.Join(',', names)}") with
            {
                HostName = Environment.MachineName,
                TenantId = caller.TenantId,
                JobId = jobName,
                CorrelationId = correlationId
            });
        }

        private static void EmitNamedCheckpointResumeAudit(
            OrchestratorCaller caller,
            long historyId,
            string jobName,
            string checkpointLabel,
            string correlationId)
        {
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                SecurityEventSeverity.Warning,
                SecurityEventType.CatalogMutation,
                caller.AuditActor,
                caller.PrincipalKey,
                $"JOB_RUN:{historyId}",
                SecurityEventDecision.Allowed,
                $"RESUME_JOB: Job={jobName}; Label={checkpointLabel}") with
            {
                HostName = Environment.MachineName,
                TenantId = caller.TenantId,
                JobId = jobName,
                CorrelationId = correlationId
            });
        }

        private static bool TryParseObjectKind(string raw, out OrchestratorObjectKind objectKind) =>
            Enum.TryParse(raw, ignoreCase: true, out objectKind);

        /// <summary>
        /// Resolves an addressable object name to the identity, tenant binding, and owner the
        /// authorization decision needs. Grant administration is the one surface that starts from a
        /// name rather than a loaded definition, so the resolution happens here once instead of each
        /// endpoint re-deriving it.
        /// </summary>
        private static async Task<(bool Exists, string? Owner, string? Id, string? TenantId)> ReadObjectOwnerAsync(
            OrchestratorObjectKind objectKind,
            string objectName,
            string? tenantId,
            IJobHistoryStore jobs,
            IJobCatalogStore catalog,
            IOrchestratorAuthorizationStore ownership) => objectKind switch
            {
                OrchestratorObjectKind.Job => await jobs.GetJobAsync(tenantId, objectName) is { } job
                    ? (true, job.CreatedBy, job.Id.ToString(), job.TenantId)
                    : (false, null, null, null),
                OrchestratorObjectKind.Schedule => await catalog.GetScheduleAsync(tenantId, objectName) is { } schedule
                    ? (true, schedule.CreatedBy, schedule.Id.ToString(), schedule.TenantId)
                    : (false, null, null, null),
                OrchestratorObjectKind.Notification => await catalog.GetNotificationAsync(tenantId, objectName) is { } notification
                    ? (true, notification.CreatedBy, notification.Id.ToString(), notification.TenantId)
                    : (false, null, null, null),
                OrchestratorObjectKind.Bundle => await ownership.GetObjectOwnershipAsync(tenantId, objectKind, objectName) is { } bundle
                    ? (true, bundle.Owner, bundle.ObjectId, bundle.TenantId)
                    : (false, null, null, null),
                _ => (false, null, null, null)
            };

        /// <summary>
        /// Whether this caller may reassign ownership.
        ///
        /// <para>The <c>Admin</c> role, and — for a token issued to an automation — the
        /// <c>orchestrator.admin</c> scope as well. A scope never substitutes for the role and the
        /// role never bypasses the scope: a narrow token held by an administrator is narrow, which is
        /// the entire reason for issuing one.</para>
        /// </summary>
        /// <summary>
        /// The shared connection catalog holds every tenant's connection definitions and their secret
        /// references, so reading or changing it through the admin routes takes an administrator
        /// wherever callers carry an identity. In legacy mode the API key is the only identity there
        /// is, and holding it is the authorization — as for <c>/management/stop</c>.
        /// </summary>
        private static bool IsTenantScopedOnSharedHost(OrchestratorCaller caller, IConfiguration cfg) =>
            !string.IsNullOrWhiteSpace(caller.TenantId)
            && string.IsNullOrWhiteSpace(cfg["Orchestrator:TenantId"]);

        private static bool IsHostAdministrator(HttpContext ctx, IConfiguration cfg)
        {
            if (OrchestratorAuthorizationMode.IsLegacy(cfg)) return true;
            var caller = RequestCaller(ctx);
            if (caller.IsInRole("PortalSystem")) return true;
            // COMPAT_BREAK: 0.24 — any Portal admin used to administer a host with no Orchestrator:TenantId.
            if (IsTenantScopedOnSharedHost(caller, cfg)) return false;
            return IsObjectAdministrator(caller);
        }

        private static bool ConnectionAdministrationDenied(HttpContext ctx, IConfiguration cfg) =>
            !IsHostAdministrator(ctx, cfg);

        // Roles that see Orchestrator state but never run anything through it.
        private static readonly string[] ReadOnlyRoles = ["OrchestratorViewer", "FleetReader", "StewardshipViewer"];

        /// <summary>
        /// An ad-hoc job runs a script the caller supplies, so it takes the execute scope ceiling and
        /// a role that runs scripts. Report viewers keep that right: the Portal submits their report
        /// executions here as themselves. A caller with no role, or only read-only roles, cannot.
        /// The engine still refuses each statement the caller's policy does not allow.
        /// </summary>
        internal static bool AdHocExecutionDenied(HttpContext ctx, IConfiguration cfg)
        {
            if (OrchestratorAuthorizationMode.IsLegacy(cfg)) return false;
            var caller = RequestCaller(ctx);
            if (!OrchestratorObjectAuthorizationService.WithinScopeCeiling(caller, OrchestratorObjectPermission.Execute))
                return true;
            // A service token was issued for a stated purpose; its execute scope is that purpose.
            if (IsServiceCaller(caller)) return false;
            return !caller.Roles.Any(role => !ReadOnlyRoles.Contains(role, StringComparer.OrdinalIgnoreCase));
        }

        private static bool IsServiceCaller(OrchestratorCaller caller) =>
            caller.SubjectType.Equals("service", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Publishing a bundle authors a tenant-scoped catalog object, so it follows
        /// <see cref="OrchestratorObjectAuthorizationService.CanCreate"/>: Admin or OrchestratorManager,
        /// within a manage scope ceiling. Reading takes any role and the read ceiling.
        /// </summary>
        private static bool BundlePublishDenied(HttpContext ctx, IConfiguration cfg) =>
            !OrchestratorAuthorizationMode.IsLegacy(cfg)
            && !OrchestratorObjectAuthorizationService.CanCreate(RequestCaller(ctx));

        // Legacy 'default'/unbound bundles predate tenant scoping and belong to no tenant, so
        // listing or claiming them is an administrator action, not a job author's.
        private static bool LegacyBundleAdministrationDenied(HttpContext ctx, IConfiguration cfg) =>
            !OrchestratorAuthorizationMode.IsLegacy(cfg)
            && !IsObjectAdministrator(RequestCaller(ctx));

        private static bool BundleReadDenied(HttpContext ctx, IConfiguration cfg)
        {
            if (OrchestratorAuthorizationMode.IsLegacy(cfg)) return false;
            var caller = RequestCaller(ctx);
            return (!IsServiceCaller(caller) && caller.Roles.Count == 0)
                || !OrchestratorObjectAuthorizationService.WithinScopeCeiling(caller, OrchestratorObjectPermission.Read);
        }

        private static bool IsObjectAdministrator(OrchestratorCaller caller)
        {
            if (!caller.IsInRole("Admin")) return false;
            if (!caller.SubjectType.Equals("service", StringComparison.OrdinalIgnoreCase)) return true;
            return caller.EffectiveScopes.Contains(
                OrchestratorObjectAuthorizationService.ScopeAdmin, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Refuses the whole per-object authorization surface while the service runs in legacy mode,
        /// where the API key is the only identity there is.
        ///
        /// <para>This is the solo boundary, held at the service rather than at any one client. In
        /// legacy mode a grant names a principal that does not exist here and cannot be resolved by
        /// anything — writing one would start a second identity model inside the Orchestrator, which is
        /// the outcome the Portal-as-control-plane design exists to prevent. It would also be worse
        /// than useless: the legacy caller already passes every object decision, so the grant would
        /// restrict nothing while looking exactly like access control.</para>
        ///
        /// <para>Reads are refused too. "No grants" and "grants do not apply here" are the same empty
        /// list to a reader, and only the first is a fact about the objects.</para>
        /// </summary>
        private static IResult? GrantModelUnavailable(IConfiguration cfg) =>
            OrchestratorAuthorizationMode.IsLegacy(cfg)
                ? Results.Conflict(new
                {
                    Error = "Per-object grants and ownership require federated identity. This "
                        + "Orchestrator is running in legacy mode, where the API key is the only "
                        + "identity and no principals exist. Pair a Portal, configure "
                        + "Orchestrator:IdentitySigningSecret, and set "
                        + "Orchestrator:RequireFederatedIdentity=true."
                })
                : null;

        /// <summary>
        /// Builds the stored owner key from a principal kind and id.
        ///
        /// <para>A group may own bundles and nothing else. A job runs with its owner's identity, which has
        /// to be one user or service account; for team-wide access to a job, grant the group a right.</para>
        /// </summary>
        private static bool TryParseOwner(
            string? principalKind, string? principalId, OrchestratorObjectKind? objectKind, out string ownerKey, out string error)
        {
            ownerKey = "";
            error = "";
            var id = (principalId ?? "").Trim();
            if (!Enum.TryParse<OrchestratorPrincipalKind>(principalKind, true, out var kind)
                || (kind == OrchestratorPrincipalKind.Group && objectKind != OrchestratorObjectKind.Bundle))
            {
                error = "Owner principal kind must be USER or SERVICE. A GROUP can only own objects of kind BUNDLE.";
                return false;
            }
            if (id.Length is 0 or > 128)
            {
                error = "PrincipalId must contain 1 to 128 characters.";
                return false;
            }
            ownerKey = $"{kind.ToString().ToLowerInvariant()}:{id}";
            return true;
        }

        private static void EmitOwnershipAudit(
            OrchestratorCaller caller,
            OrchestratorObjectKind objectKind,
            string objectName,
            string? previousOwner,
            string newOwner,
            string correlationId)
        {
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                SecurityEventSeverity.Warning,
                SecurityEventType.CatalogMutation,
                caller.AuditActor,
                caller.PrincipalKey,
                $"{objectKind.ToString().ToUpperInvariant()}:{objectName}",
                SecurityEventDecision.Allowed,
                $"OWNER_SET: From={previousOwner ?? "(unowned)"}; To={newOwner}") with
            {
                HostName = Environment.MachineName,
                TenantId = caller.TenantId,
                CorrelationId = correlationId
            });
        }

        /// <summary>
        /// One audit event for a catalog-object mutation reached over HTTP.
        ///
        /// <para>Deliberately the same shape the engine handlers emit through
        /// <c>CatalogStatementSupport.AuditMutation</c>: <see cref="SecurityEventType.CatalogMutation"/>,
        /// a <c>KIND:name</c> target, an <c>ACTION: reason</c> line, the display-qualified actor and
        /// the bare principal key as the effective identity. The same act performed from script and
        /// over the API has to read as one kind of event, or answering "who changed this job" first
        /// requires knowing which door they came through.</para>
        ///
        /// <para>Severity carries the difference that matters to a reader: definition changes are
        /// <see cref="SecurityEventSeverity.Information"/>, while acts that interrupt or step outside
        /// the schedule are raised by their call site.</para>
        /// </summary>
        private static void EmitObjectMutationAudit(
            OrchestratorCaller caller,
            string target,
            string action,
            string reason,
            string correlationId,
            SecurityEventSeverity severity = SecurityEventSeverity.Information)
        {
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                severity,
                SecurityEventType.CatalogMutation,
                caller.AuditActor,
                caller.PrincipalKey,
                target,
                SecurityEventDecision.Allowed,
                $"{action}: {reason}") with
            {
                HostName = Environment.MachineName,
                TenantId = caller.TenantId,
                CorrelationId = correlationId
            });
        }

        private static void EmitObjectAuthorizationAudit(
            OrchestratorCaller caller,
            OrchestratorObjectGrant grant,
            string objectName,
            string action,
            string correlationId)
        {
            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                SecurityEventSeverity.Warning,
                SecurityEventType.CatalogMutation,
                caller.AuditActor,
                caller.PrincipalKey,
                $"{grant.ObjectKind.ToString().ToUpperInvariant()}:{objectName}",
                SecurityEventDecision.Allowed,
                $"ACL_{action}: {grant.PrincipalKind}:{grant.PrincipalId}; Permission={grant.Permission}") with
            {
                HostName = Environment.MachineName,
                TenantId = caller.TenantId,
                CorrelationId = correlationId
            });
        }

        private static bool RequiresVerifiedCaller(HttpContext ctx) =>
            ctx.Request.Headers.ContainsKey(OrchestratorIdentityAssertion.RequireVerifiedCallerHeader);

        internal static bool ApiKeyDenied(HttpContext ctx, IConfiguration cfg)
        {
            InitializeCache(cfg);
            ctx.Request.Headers.TryGetValue("X-Orchestrator-Key", out var provided);
            if (!ApiKeyAcceptedInternal(provided.ToString())) return true;
            return !FederatedIdentityAccepted(ctx, cfg);
        }

        private static ILogger<Program>? LegacyModeProxyLogger(HttpContext ctx) =>
            ctx.RequestServices?.GetService<ILogger<Program>>();

        internal static bool FederatedIdentityAccepted(HttpContext ctx, IConfiguration cfg)
        {
            var signingSecret = cfg["Orchestrator:IdentitySigningSecret"];
            if (!OrchestratorAuthorizationMode.RequiresFederatedIdentity(cfg))
            {
                if (RequiresVerifiedCaller(ctx)) return false;

                // The one place a legacy-mode request is recognised as such, and so the place to notice
                // that it came through a proxy — which is how a "loopback, therefore Solo" guess turns
                // out to have a whole organization behind it.
                if (OrchestratorAuthorizationMode.NoteProxiedRequest(ctx))
                {
                    LegacyModeProxyLogger(ctx)?.LogWarning(
                        "{Message}", OrchestratorAuthorizationMode.Resolve(cfg).Describe());
                }

                ctx.Items[CallerItemKey] = new OrchestratorCaller(
                    "service", "legacy-api-key", "Legacy API-key client", [], []);
                return true;
            }
            if (string.IsNullOrWhiteSpace(signingSecret)) return false;

            ctx.Request.Headers.TryGetValue(OrchestratorIdentityAssertion.HeaderName, out var assertion);
            if (!OrchestratorIdentityAssertion.TryValidate(
                    assertion.ToString(), signingSecret, out var caller, out _)
                || caller is null)
                return false;

            ctx.Items[CallerItemKey] = caller;
            return true;
        }

        private static bool ApiKeyAcceptedForSensitivePayload(HttpContext ctx, IConfiguration cfg)
        {
            InitializeCache(cfg);
            ctx.Request.Headers.TryGetValue("X-Orchestrator-Key", out var provided);
            return ApiKeyAcceptedInternal(provided.ToString(), requireConfiguredKey: true);
        }

        internal static bool ApiKeyAcceptedInternal(
            string? provided,
            bool requireConfiguredKey = false)
        {
            var configuredCount = (_cachedApiKeyDigest != null ? 1 : 0) + _cachedPreviousApiKeyDigests.Length;
            if (configuredCount == 0)
                return !requireConfiguredKey;
            if (string.IsNullOrEmpty(provided))
                return false;

            var providedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(provided));

            if (_cachedApiKeyDigest != null && CryptographicOperations.FixedTimeEquals(_cachedApiKeyDigest, providedDigest))
                return true;

            foreach (var prevDigest in _cachedPreviousApiKeyDigests)
            {
                if (CryptographicOperations.FixedTimeEquals(prevDigest, providedDigest))
                    return true;
            }

            return false;
        }

        internal static bool ApiKeyAccepted(
            IConfiguration cfg,
            string? provided,
            bool requireConfiguredKey = false)
        {
            InitializeCache(cfg);
            return ApiKeyAcceptedInternal(provided, requireConfiguredKey);
        }

        private static string GetScriptRoot(IConfiguration cfg)
        {
            InitializeCache(cfg);
            return _cachedScriptRoot!;
        }

        private static async Task<string> PinBundlePathsAsync(
            string scriptText,
            IBundleStore store,
            TenantContext? tenant = null)
        {
            var parsed = new Parser(new Lexer(scriptText).Tokenize(), scriptText).Parse();
            if (parsed.Statements.Count != 1 || parsed.Statements[0] is not RunScriptStatement run)
                return scriptText;
            if (run.PathExpression is not LiteralExpression lit || lit.Value is not string path)
                return scriptText;
            if (!BundleUri.TryParse(path, out var uri) || uri == null || uri.Version.HasValue)
                return scriptText;
            BundleVersionInfo? latest;
            if (tenant is not null)
            {
                if (store is not ITenantBundleStore tenantStore)
                    throw new InvalidOperationException("Tenant-bound bundle resolution requires ITenantBundleStore.");
                latest = await tenantStore.GetLatestVersionAsync(tenant, uri.BundleName);
            }
            else
            {
                latest = await store.GetLatestVersionAsync(uri.BundleName);
            }
            return latest == null
                ? scriptText
                : new RunScriptStatement(new LiteralExpression(uri.ToPinnedString(latest.Version), TokenType.STRING_LITERAL), run.Parameters).ToSql();
        }

        private static async Task<string> PinBundleTargetAsync(
            string targetPath,
            IBundleStore store,
            TenantContext? tenant = null)
        {
            if (!BundleUri.TryParse(targetPath, out var uri) || uri == null || uri.Version.HasValue)
                return targetPath;
            BundleVersionInfo? latest;
            if (tenant is not null)
            {
                if (store is not ITenantBundleStore tenantStore)
                    throw new InvalidOperationException("Tenant-bound bundle resolution requires ITenantBundleStore.");
                latest = await tenantStore.GetLatestVersionAsync(tenant, uri.BundleName);
            }
            else
            {
                latest = await store.GetLatestVersionAsync(uri.BundleName);
            }
            return latest == null ? targetPath : uri.ToPinnedString(latest.Version);
        }

        private static string ReadActor(HttpContext context) => RequestActor(context);

        private static void EmitConnectionAudit(
            string actor,
            string action,
            string? alias,
            string reason,
            bool allowed = true)
        {
            var target = string.IsNullOrWhiteSpace(alias)
                ? "SHARED_CONNECTION:*"
                : $"SHARED_CONNECTION:{alias}";

            SecurityEventRuntime.Emit(SecurityEventContract.Create(
                allowed ? SecurityEventSeverity.Information : SecurityEventSeverity.Error,
                allowed ? SecurityEventType.CatalogMutation : SecurityEventType.OperationDenied,
                actor,
                actor,
                target,
                allowed ? SecurityEventDecision.Allowed : SecurityEventDecision.Denied,
                $"{action}: {reason}") with
            {
                HostName = Environment.MachineName
            });
        }

        private static async Task<string> BuildPrometheusMetricsAsync(
            JobThrottleMetrics metrics,
            int activeProcesses,
            IJobHistoryStore historyStore,
            IHostMetricsStore? hostMetricsStore)
        {
            var labels = new Dictionary<string, string>
            {
                [ObservabilityConventions.PrometheusLabel(ObservabilityConventions.Tags.Environment)] =
                    Environment.GetEnvironmentVariable("ETLSQL_ENV") ?? "default",
                [ObservabilityConventions.PrometheusLabel(ObservabilityConventions.Tags.Node)] = Environment.MachineName,
                [ObservabilityConventions.PrometheusLabel(ObservabilityConventions.Tags.Component)] = "orchestrator"
            };

            var now = DateTime.UtcNow;
            var windowStart = now.AddHours(-1);
            var completed = (await historyStore.GetCompletedHistoryAsync(windowStart, now, limit: 10000))
                .Where(entry => entry.EndTime is not null)
                .ToList();
            var failed = completed.Count(entry =>
                string.Equals(entry.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Status, "INTERRUPTED", StringComparison.OrdinalIgnoreCase));
            var avgDurationMs = completed.Count == 0
                ? 0
                : completed.Average(entry => Math.Max(0, (entry.EndTime!.Value - entry.StartTime).TotalMilliseconds));
            var rowsProcessed = completed.Sum(entry => Math.Max(0, entry.RowsProcessed));
            var peakMemoryBytes = completed.Count == 0
                ? 0
                : completed.Max(entry => Math.Max(0, entry.PeakMemoryBytes));
            var cpuTimeSeconds = completed.Sum(entry => Math.Max(0, entry.CpuTimeSeconds));

            HostMetricSample? host = null;
            if (hostMetricsStore is not null)
            {
                host = (await hostMetricsStore.GetHostMetricsAsync(Environment.MachineName, windowStart, limit: 1))
                    .FirstOrDefault();
            }

            var sb = new StringBuilder();
            AppendGauge(sb, "etlsql_orchestrator_jobs_active",
                "Currently active Orchestrator jobs.", metrics.ActiveJobs, labels);
            AppendGauge(sb, "etlsql_orchestrator_jobs_queued",
                "Currently queued Orchestrator jobs.", metrics.QueuedJobs, labels);
            AppendGauge(sb, "etlsql_orchestrator_jobs_max",
                "Maximum concurrent Orchestrator jobs allowed.", metrics.MaxJobs, labels);
            AppendGauge(sb, "etlsql_orchestrator_jobs_available_slots",
                "Available Orchestrator execution slots.", metrics.AvailableSlots, labels);
            AppendGauge(sb, "etlsql_orchestrator_processes_active",
                "Currently active child processes.", activeProcesses, labels);
            AppendGauge(sb, "etlsql_orchestrator_database_reachable",
                "Whether the Orchestrator database was reachable while composing this metrics snapshot.", 1, labels);
            AppendGauge(sb, "etlsql_orchestrator_jobs_completed_1h",
                "Orchestrator jobs completed in the last hour.", completed.Count, labels);
            AppendGauge(sb, "etlsql_orchestrator_jobs_failed_1h",
                "Orchestrator jobs failed or interrupted in the last hour.", failed, labels);
            AppendGauge(sb, "etlsql_orchestrator_job_duration_average_ms_1h",
                "Average Orchestrator job execution duration in milliseconds over the last hour.", avgDurationMs, labels);
            AppendGauge(sb, "etlsql_orchestrator_rows_processed_1h",
                "Rows processed by Orchestrator jobs completed in the last hour.", rowsProcessed, labels);
            AppendGauge(sb, "etlsql_orchestrator_peak_memory_bytes_1h",
                "Maximum peak memory reported by Orchestrator jobs completed in the last hour.", peakMemoryBytes, labels);
            AppendGauge(sb, "etlsql_orchestrator_cpu_time_seconds_1h",
                "Total CPU time reported by Orchestrator jobs completed in the last hour.", cpuTimeSeconds, labels);
            if (host is not null)
            {
                AppendGauge(sb, "etlsql_orchestrator_memory_load_percent",
                    "Latest sampled Orchestrator node memory load percentage.", host.MemoryLoadPercent, labels);
                AppendGauge(sb, "etlsql_orchestrator_process_cpu_percent",
                    "Latest sampled Orchestrator process CPU percentage.", host.ProcessCpuPercent, labels);
                if (host.HostCpuPercent is double hostCpuPercent)
                {
                    AppendGauge(sb, "etlsql_orchestrator_host_cpu_percent",
                        "Latest sampled Orchestrator host CPU percentage.", hostCpuPercent, labels);
                }
                AppendGauge(sb, "etlsql_orchestrator_state_disk_free_bytes",
                    "Latest sampled free bytes for Orchestrator state storage.", host.StateDiskFreeBytes, labels);
                AppendGauge(sb, "etlsql_orchestrator_spill_disk_free_bytes",
                    "Latest sampled free bytes for Orchestrator spill storage.", host.SpillDiskFreeBytes, labels);
            }
            AppendRuntimeGauges(sb, labels);
            return sb.ToString();
        }

        private static void AppendRuntimeGauges(StringBuilder sb, IReadOnlyDictionary<string, string> labels)
        {
            var process = Process.GetCurrentProcess();
            process.Refresh();
            AppendGauge(sb, "etlsql_runtime_process_working_set_bytes",
                "Current process working set in bytes.", process.WorkingSet64, labels);
            AppendGauge(sb, "etlsql_runtime_process_private_memory_bytes",
                "Current process private memory in bytes.", process.PrivateMemorySize64, labels);
            AppendGauge(sb, "etlsql_runtime_gc_heap_bytes",
                "Approximate managed heap bytes reported by GC.GetTotalMemory.", GC.GetTotalMemory(forceFullCollection: false), labels);
            AppendGauge(sb, "etlsql_runtime_gc_collections_gen0_total",
                "Total generation 0 garbage collections since process start.", GC.CollectionCount(0), labels);
            AppendGauge(sb, "etlsql_runtime_gc_collections_gen1_total",
                "Total generation 1 garbage collections since process start.", GC.CollectionCount(1), labels);
            AppendGauge(sb, "etlsql_runtime_gc_collections_gen2_total",
                "Total generation 2 garbage collections since process start.", GC.CollectionCount(2), labels);
        }

        private static void AppendGauge(
            StringBuilder sb,
            string name,
            string help,
            double value,
            IReadOnlyDictionary<string, string> labels)
        {
            sb.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
            sb.Append("# TYPE ").Append(name).AppendLine(" gauge");
            sb.Append(name).Append(FormatLabels(labels)).Append(' ')
                .AppendLine(value.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
        }

        private static string FormatLabels(IReadOnlyDictionary<string, string> labels) =>
            "{" + string.Join(",", labels.Select(label =>
                $"{label.Key}=\"{EscapeLabelValue(label.Value)}\"")) + "}";

        private static string EscapeLabelValue(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);

        // ── Ad-hoc job runner ────────────────────────────────────────────────

        private static async Task RunJobAsync(JobEntry entry, JobSubmitRequest request,
            ExecutionIdentity executionIdentity,
            IServiceScopeFactory scopeFactory, ILogger logger, CancellationToken ct)
        {
            // Cancelled while still queued: there is nothing to run.
            if (!entry.TryStart())
            {
                entry.Cts.Dispose();
                entry.CompletedAt = DateTimeOffset.UtcNow;
                return;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Activity? activity = null;
            var outcome = JobRunStatus.Failed;
            string? errorMessage = null;
            string? reportManifestJson = null;
            IReadOnlyList<string>? sharedConnectionDependencies = null;
            try
            {
                activity = OrchestratorObservability.StartAdHocJobActivity(entry.JobId, entry.CorrelationId);
                // An unattended hosted run: statement-level retries need positive evidence of no effect (RG10).
                using var hostedRun = ETL_SQL.Core.Execution.Effects.HostedExecution.Enter();
                using var scope = scopeFactory.CreateScope();
                var executor = scope.ServiceProvider.GetRequiredService<IScriptExecutor>();
                var isReport = request.Metadata?.GetValueOrDefault("IsReport") == "true";
                var jobName = request.GetLineageJobName(entry.JobId);
                WorkerReport? output = null;
                ScriptExecutionResult result;
                if (isReport && executor is IReportWorker worker)
                    (result, output) = await worker.ExecuteReportAsync(request.ScriptText, request.SessionId, ct, jobName, executionIdentity);
                else
                    result = await executor.ExecuteTextAsync(request.ScriptText, request.SessionId, ct, jobName, executionIdentity: executionIdentity);
                entry.RowsProcessed = result.RowsProcessed;
                entry.PeakMemoryBytes = result.PeakMemoryBytes;
                entry.CpuTimeSeconds = result.CpuTimeSeconds;
                outcome = result.Success ? JobRunStatus.Completed : JobRunStatus.Failed;
                errorMessage = result.ErrorMessage;

                if (result.Success && entry.Status == JobRunStatus.Running && isReport && request.Metadata is not null)
                {
                    logger.LogInformation("Job {JobId} is a report; building manifest", entry.JobId);
                    ct.ThrowIfCancellationRequested();
                    ReportManifest manifest;
                    if (output is { Manifest.ValueKind: JsonValueKind.Object, Dependencies: not null })
                    {
                        manifest = output.Manifest.Deserialize<ReportManifest>()
                            ?? throw new InvalidOperationException("Missing worker report manifest.");
                        sharedConnectionDependencies = output.Dependencies;
                    }
                    else if (executor is ScriptExecutorAdapter { LastEvaluator: { } evaluator })
                    {
                        manifest = await new ManifestBuilder(evaluator).BuildAsync("remote_script.rptsql");
                        sharedConnectionDependencies = evaluator.SharedConnectionDependencies
                            .OrderBy(alias => alias, StringComparer.OrdinalIgnoreCase).ToArray();
                    }
                    else
                    {
                        // COMPAT_BREAK: 0.22 — an unsupported report executor cannot publish an empty success.
                        throw new InvalidOperationException("The executor did not return a report manifest.");
                    }
                    reportManifestJson = JsonSerializer.Serialize(manifest);

                    var snapshotDir = "Snapshots";
                    Directory.CreateDirectory(snapshotDir);
                    var reportId = request.Metadata.GetValueOrDefault("ReportId", "unknown");
                    var sessionId = request.SessionId ?? entry.JobId;
                    if (reportId.Contains("..") || reportId.Contains('/') || reportId.Contains('\\') ||
                        sessionId.Contains("..") || sessionId.Contains('/') || sessionId.Contains('\\'))
                    {
                        throw new SecurityException("Invalid character or traversal sequence in ReportId or SessionId.");
                    }
                    var manifestPath = Path.Combine(snapshotDir, $"report_{reportId}_{sessionId}.snapshot.json");

                    var store = new SnapshotStore();
                    ct.ThrowIfCancellationRequested();
                    await store.SaveAsync(manifest, manifestPath);
                    logger.LogInformation("Manifest saved to {Path}", ETL_SQL.Core.Common.LogSanitizer.Clean(manifestPath));
                }
            }
            catch (OperationCanceledException)
            {
                outcome = JobRunStatus.Cancelled;
                errorMessage = null;
                reportManifestJson = null;
                logger.LogInformation("Job {JobId} was cancelled", entry.JobId);
            }
            catch (Exception ex)
            {
                outcome = JobRunStatus.Failed;
                errorMessage = SecretRedactor.Redact(ex.Message);
                reportManifestJson = null;
                logger.LogError("Job {JobId} failed unexpectedly: {Message}. StackTrace: {Stack}",
                    entry.JobId, errorMessage, SecretRedactor.Redact(ex.StackTrace));
            }
            finally
            {
                sw.Stop();
                entry.ExecutionTimeMs = sw.ElapsedMilliseconds;
                entry.Cts.Dispose();
                entry.CompletedAt = DateTimeOffset.UtcNow;
                // Publish terminal status only after output preparation and scope cleanup. A
                // concurrent cancellation keeps its terminal state and receives no late payload.
                entry.TryFinish(outcome, errorMessage, reportManifestJson, sharedConnectionDependencies);
                logger.LogInformation("Job {JobId} {Status} in {ElapsedMs}ms, rows={Rows}",
                    entry.JobId, entry.Status, entry.ExecutionTimeMs, entry.RowsProcessed);
                using (activity)
                {
                    OrchestratorObservability.CompleteAdHocJobActivity(
                        activity,
                        entry.JobId,
                        entry.Status,
                        entry.ExecutionTimeMs,
                        entry.RowsProcessed,
                        entry.PeakMemoryBytes,
                        entry.CpuTimeSeconds);
                }
            }
        }

        private static bool ValidateScheduledJobMetadata(
            int? interval,
            string? unit,
            string? atTime,
            int? maxRetries,
            int? retryDelaySeconds,
            Dictionary<string, string>? options,
            out string? error)
        {
            if (interval is <= 0)
            {
                error = "Interval must be positive.";
                return false;
            }
            if (unit?.ToUpperInvariant() is not (null or "SECOND" or "MINUTE" or "HOUR" or "DAY" or "WEEK" or "MONTH"))
            {
                error = "Unit must be one of: SECOND, MINUTE, HOUR, DAY, WEEK, MONTH";
                return false;
            }
            if (!string.IsNullOrEmpty(atTime) && !TimeSpan.TryParse(atTime, CultureInfo.InvariantCulture, out _))
            {
                error = "AtTime must be a time of day, such as 02:00.";
                return false;
            }
            if (maxRetries is < 0)
            {
                error = "MaxRetries must be zero or greater.";
                return false;
            }
            if (retryDelaySeconds is <= 0)
            {
                error = "RetryDelaySeconds must be positive.";
                return false;
            }
            if (options is not null)
            {
                foreach (var (key, value) in options)
                {
                    if (!key.Equals("TimeoutSeconds", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrWhiteSpace(value)
                        && (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0))
                    {
                        error = "TimeoutSeconds must be a positive integer in seconds.";
                        return false;
                    }
                }
            }
            error = null;
            return true;
        }

        // ── Request / response models ─────────────────────────────────────────

        private sealed record CreateScheduledJobRequest(
            string Name,
            string? ScriptText = null,
            int? Interval = null,
            string? Unit = null,
            string? AtTime = null,
            int? MaxRetries = null,
            int? RetryDelaySeconds = null,
            string? HashPolicy = "Warn",
            string? JobType = null,
            string? TargetPath = null,
            string? DisplayName = null,
            string? Description = null,
            Dictionary<string, string>? Options = null,
            string? Mode = null
        );

        private sealed record UpdateScheduledJobRequest(
            string? ScriptText = null,
            int? Interval = null,
            string? Unit = null,
            string? AtTime = null,
            bool? IsEnabled = null,
            int? MaxRetries = null,
            int? RetryDelaySeconds = null,
            string? HashPolicy = null,
            string? TargetPath = null,
            string? DisplayName = null,
            string? Description = null,
            Dictionary<string, string>? Options = null
        );

        private sealed record TriggerScheduledJobRequest(
            Dictionary<string, string>? Variables = null
        );

        private sealed record SetObjectGrantRequest(string Permission);

        private sealed record SetObjectOwnerRequest(string? PrincipalKind, string? PrincipalId);

        private sealed record AdoptUnownedObjectsRequest(
            string? PrincipalKind, string? PrincipalId, string? Kind = null);

        private sealed record CreateScheduleApiRequest(
            string Name,
            string Cron,
            string? TimeZone = null,
            bool IsEnabled = true,
            string? DisplayName = null,
            string? Description = null,
            Dictionary<string, string>? Options = null
        );

        private sealed record UpdateScheduleApiRequest(
            string? Cron = null,
            string? TimeZone = null,
            bool? IsEnabled = null,
            string? DisplayName = null,
            string? Description = null,
            Dictionary<string, string>? Options = null
        );

        private sealed record CreateNotificationApiRequest(
            string Name,
            string ConnectionName,
            string? Recipient = null,
            bool IsEnabled = true,
            string? DisplayName = null,
            string? Description = null,
            Dictionary<string, string>? Options = null
        );

        private sealed record UpdateNotificationApiRequest(
            string? ConnectionName = null,
            string? Recipient = null,
            bool? IsEnabled = null,
            string? DisplayName = null,
            string? Description = null,
            Dictionary<string, string>? Options = null
        );

        private sealed record LinkJobNotificationApiRequest(
            string? Trigger = null
        );

        private sealed record SetJobStateApiRequest(
            string? Value = null
        );

        /// <summary>One object an administrator has to make someone accountable for.</summary>
        public sealed record UnownedObjectResponse(string ObjectId, string Kind, string Name)
        {
            public static UnownedObjectResponse From(OrchestratorObjectOwnership ownership) => new(
                ownership.ObjectId, ownership.ObjectKind.ToString().ToUpperInvariant(), ownership.Name);
        }

        /// <summary>
        /// One grant, in the vocabulary the API accepts on the way in.
        ///
        /// <para>The stored record carries enums, which serialize as their ordinals — so a caller who
        /// sets <c>EXECUTE</c> reads back <c>1</c>, and every consumer has to know the declaration
        /// order of an enum it cannot see to make sense of the answer. Both consumers assumed the
        /// names: the CLI printed the numbers, and the Portal's Access panel called
        /// <c>toUpperCase</c> on one and rendered nothing at all. Naming them here makes the response
        /// round-trip into the request that produced it.</para>
        /// </summary>
        public sealed record ObjectGrantResponse(
            string ObjectId,
            string ObjectKind,
            string PrincipalKind,
            string PrincipalId,
            string Permission,
            string GrantedBy,
            long Version)
        {
            public static ObjectGrantResponse From(OrchestratorObjectGrant grant) => new(
                grant.ObjectId,
                grant.ObjectKind.ToString().ToUpperInvariant(),
                grant.PrincipalKind.ToString().ToUpperInvariant(),
                grant.PrincipalId,
                grant.Permission.ToString().ToUpperInvariant(),
                grant.GrantedBy,
                grant.Version);
        }

        private sealed record DispatchNotificationApiRequest(
            string? SourceKind = null,
            string? Title = null,
            string? Text = null,
            string? Trigger = null,
            string? Status = null,
            string? JobName = null,
            string? AlertName = null,
            string? ReportId = null,
            long? HistoryId = null,
            long? RowsProcessed = null,
            string? RecipientOverride = null,
            string? ErrorMessage = null,
            IReadOnlyList<string>? AttachmentPaths = null
        );

        private static async Task<Dictionary<string, string>> ResolveSecretReferencesAsync(
            IReadOnlyDictionary<string, string> values,
            ISecretProvider secrets,
            CancellationToken ct)
        {
            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in values)
                resolved[key] = await ResolveSecretReferenceAsync(value, secrets, ct) ?? string.Empty;
            return resolved;
        }

        private static async Task<string?> ResolveSecretReferenceAsync(
            string? value,
            ISecretProvider secrets,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase))
                return value;
            var name = value["SECRET:".Length..].Trim();
            return (await secrets.ResolveAsync(name, ct)).Value;
        }

        private sealed record ReassignDefaultBundlesRequest(
            string? BundleName = null,
            bool IncludeUnbound = false
        );

        private sealed record SetConnectionCatalogEntryRequest(
            string ConnectorType,
            string? Target,
            Dictionary<string, string>? Options,
            List<string>? SensitiveFields = null,
            string? OwnerPrincipal = null,
            List<string>? AllowedPrincipals = null,
            List<string>? AllowedGroups = null,
            string? TenantId = null,
            bool? RequireAcl = null,
            GatewayResourceBinding? Gateway = null
        );

        private sealed record ConnectionCatalogEntryResponse(
            string Alias,
            string ConnectorType,
            string? Target,
            Dictionary<string, string> Options,
            string Status,
            IReadOnlyCollection<string>? SensitiveFields = null,
            string? OwnerPrincipal = null,
            IReadOnlyCollection<string>? AllowedPrincipals = null,
            IReadOnlyCollection<string>? AllowedGroups = null,
            string? TenantId = null,
            bool RequireAcl = false,
            GatewayResourceBinding? Gateway = null,
            string? ReadError = null
        );

        private sealed record ImpactConsumerResponse(
            string Type,
            string Name,
            string? Detail,
            DateTime? LastUsedAtUtc,
            long? UseCount);

        private sealed record ImpactReportResponse(
            string Reference,
            int ConsumerCount,
            IReadOnlyList<ImpactConsumerResponse> Consumers);

        /// <summary>
        /// Lists every catalog entry. An entry whose definition cannot be read (corrupt, or protected
        /// under another node's key) is still listed, with <c>ReadError</c> naming the failure, so a
        /// list or export never presents it as an empty, healthy connection.
        /// </summary>
        private static async Task<List<ConnectionCatalogEntryResponse>> ReadConnectionCatalogEntriesAsync(
            IWritableConnectionCatalogProvider writable, ILogger logger, CancellationToken ct)
        {
            var entries = new List<ConnectionCatalogEntryResponse>();
            foreach (var alias in await writable.ListAsync(ct))
            {
                var status = await writable.GetStatusAsync(alias, ct);
                SharedConnectionDefinition? definition = null;
                string? readError = null;
                if (status != SecretLifecycleStatus.NotFound)
                {
                    try { definition = await writable.GetDefinitionAsync(alias, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The type only: a decrypt or parse message can quote protected content.
                        readError = ex.GetType().Name;
                        logger.LogWarning("Shared connection {Alias} could not be read: {ErrorType}", alias, readError);
                    }
                }

                entries.Add(ToConnectionCatalogEntry(alias, status, definition) with { ReadError = readError });
            }
            return entries;
        }

        private static ConnectionCatalogEntryResponse ToConnectionCatalogEntry(
            string alias,
            SecretLifecycleStatus status,
            SharedConnectionDefinition? definition)
        {
            var options = definition?.Options is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(definition.Options, StringComparer.OrdinalIgnoreCase);
            return new ConnectionCatalogEntryResponse(
                alias,
                definition?.ConnectorType ?? "",
                definition?.Target,
                options,
                status.ToString().ToLowerInvariant(),
                definition?.SensitiveFields,
                definition?.OwnerPrincipal,
                definition?.AllowedPrincipals,
                definition?.AllowedGroups,
                definition?.TenantId,
                definition?.RequireAcl ?? false,
                definition?.Gateway);
        }

        private static async Task<StewardshipEvaluation> EvaluateStewardshipAsync(
            ITenantLineageCatalogStore store, TenantContext tenant, int limit)
        {
            var history = await store.GetRecentLineageAsync(tenant, Math.Clamp(limit, 1, 10000));
            WorkspacePolicyDocument? policy = null;
            var policyPath = WorkspacePolicyLoader.Find(Environment.CurrentDirectory);
            if (policyPath != null)
            {
                var loaded = WorkspacePolicyLoader.Load(policyPath);
                if (!loaded.IsValid)
                    throw new InvalidOperationException($"Workspace policy '{policyPath}' is invalid.");
                policy = loaded.Policy;
            }
            return StewardshipScoring.Evaluate(StewardshipScoring.FromHistory(history), policy);
        }

        private static async Task<string?> ReadBoundedAsync(string path, CancellationToken ct)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > 1024 * 1024)
                    return null;
                return await File.ReadAllTextAsync(path, ct);
            }
            catch
            {
                return null;
            }
        }

        private static bool ContainsReference(string? text, string reference)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            var index = 0;
            while ((index = text.IndexOf(reference, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var end = index + reference.Length;
                if (end >= text.Length || !IsNameChar(text[end]))
                    return true;
                index = end;
            }

            return false;
        }

        private static bool IsNameChar(char c) =>
            char.IsLetterOrDigit(c) || c is '_' or '.' or '-';

        private static long? ReadExpectedVersion(HttpContext context)
        {
            var value = context.Request.Headers.IfMatch.ToString().Trim().Trim('"');
            return long.TryParse(value, out var version) && version > 0 ? version : null;
        }

        private static bool TryValidateCatalogAlias(string alias, out string decodedAlias, out IResult? errorResult)
        {
            decodedAlias = Uri.UnescapeDataString(alias ?? "");
            if (string.IsNullOrWhiteSpace(decodedAlias) || decodedAlias.Contains("..") || decodedAlias.Contains('/') || decodedAlias.Contains('\\'))
            {
                errorResult = Results.BadRequest(new { Error = $"Invalid connection alias '{decodedAlias}'." });
                return false;
            }

            try
            {
                SecretNameValidator.Validate(decodedAlias);
                errorResult = null;
                return true;
            }
            catch (ArgumentException ex)
            {
                errorResult = Results.BadRequest(new { Error = ex.Message });
                return false;
            }
        }

        private sealed record PublishBundleApiRequest(
            BundlePublishRequest Bundle,
            string? Password = null,
            string? OwnerGroup = null
        );

        private sealed record SharedTenantLifecycleRequest(
            string OperationId,
            string Kind,
            string AuthorizationReference,
            string TargetRelease,
            int MaxConcurrentJobs,
            int MaxStorageMb,
            int MaxReportSessions);

        private sealed class JobEntry(
            string jobId,
            CancellationTokenSource cts,
            string? correlationId,
            string ownerPrincipal,
            string? tenantId)
        {
            private readonly object gate = new();
            private JobRunStatus status = JobRunStatus.Queued;

            public string JobId { get; } = jobId;
            public CancellationTokenSource Cts { get; } = cts;
            public string? CorrelationId { get; } = correlationId;
            public string OwnerPrincipal { get; } = ownerPrincipal;
            public string? TenantId { get; } = tenantId;

            // The runner and the cancel endpoint both move the status. Every move goes through the
            // gate and only out of a non-terminal state, so neither can overwrite the other's outcome.
            public JobRunStatus Status { get { lock (gate) return status; } }

            private static bool IsTerminal(JobRunStatus value) =>
                value is JobRunStatus.Completed or JobRunStatus.Failed or JobRunStatus.Cancelled;

            public bool TryStart()
            {
                lock (gate)
                {
                    if (status != JobRunStatus.Queued) return false;
                    status = JobRunStatus.Running;
                    return true;
                }
            }

            public bool TryFinish(
                JobRunStatus outcome,
                string? errorMessage = null,
                string? reportManifestJson = null,
                IReadOnlyList<string>? sharedConnectionDependencies = null)
            {
                lock (gate)
                {
                    if (IsTerminal(status)) return false;
                    ErrorMessage = errorMessage;
                    ReportManifestJson = reportManifestJson;
                    SharedConnectionDependencies = sharedConnectionDependencies;
                    status = outcome;
                    return true;
                }
            }

            /// <summary>Cancels a job that has not finished and returns the status it holds afterwards.</summary>
            public JobRunStatus Cancel()
            {
                lock (gate)
                {
                    if (IsTerminal(status)) return status;
                    status = JobRunStatus.Cancelled;
                }
                try { Cts.Cancel(); } catch (ObjectDisposedException) { }
                return JobRunStatus.Cancelled;
            }
            public long RowsProcessed { get; set; }
            public long ExecutionTimeMs { get; set; }
            public long PeakMemoryBytes { get; set; }
            public double CpuTimeSeconds { get; set; }
            public string? ErrorMessage { get; set; }
            public string? ReportManifestJson { get; set; }
            public IReadOnlyList<string>? SharedConnectionDependencies { get; set; }
            public DateTimeOffset? CompletedAt { get; set; }
        }
    }
}
