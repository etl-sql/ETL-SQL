using System;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ETL_SQL.Orchestrator.Service;

internal sealed record HoldSettleRequest(string Disposition, string Reason, string OperationId);
internal sealed record HoldAttestRequest(string ProducerId, string Part, string Reason, string Acknowledgement, string OperationId);
internal sealed record HoldReleaseRequest(string JobId, string[] HoldIds, string Reason, string OperationId);
internal sealed record HeldDeliverySettleRequest(string ConsumerId, string CompletionId, string Resolution, string Reason, string OperationId);
internal sealed record HeldDeliveryAttestSenderLostRequest(string ConsumerId, string CompletionId, string Reason, string OperationId);
internal sealed record LivenessClearRequest(string AttemptIdOrFileName, string Reason, string OperationId);
internal sealed record QuarantineReleaseRequest(string ScopeKind, string ScopeId, string Reason);

/// <summary>
/// Default-off HTTP surface for durable cold-worker dispatch cutover operations, operator holds,
/// held delivery settlement, liveness administration, and remote admission.
/// When <c>Orchestration:DurableDispatch:Enabled</c> is <c>false</c> (the default), every route
/// fails closed with <c>401 Unauthorized</c> (unauthenticated) or <c>503 Service Unavailable</c>
/// (<c>DURABLE_DISPATCH_DISABLED</c>) and touches no dispatch store or schema.
/// </summary>
internal static class DispatchCutoverEndpoints
{
    public const string IdempotencyKeyRequiredCode = "IDEMPOTENCY_KEY_REQUIRED";

    internal static void MapDispatchCutoverApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/dispatch");

        // ── Health & observation ──────────────────────────────────────────────
        group.MapGet("/health", async (HttpContext ctx, IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out var runtime) is { } gate)
                return gate;
            return Results.Ok(await runtime!.GetHealthSnapshotAsync(ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapGet("/completions", (HttpContext ctx, IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
            DisabledOrNotActivated(ctx, cfg, options.Value, out _)
            ?? Results.Json(new { code = "NOT_CONFIGURED" }, statusCode: StatusCodes.Status503ServiceUnavailable));

        // ── Operator hold operations ──────────────────────────────────────────
        group.MapGet("/holds", async (
            HttpContext ctx, IConfiguration cfg, IOptions<ColdCutoverOptions> options,
            string? jobId, string? reason, int? limit) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            var who = JobApiEndpoints.ToExecutionIdentity(JobApiEndpoints.RequestCaller(ctx));
            return MapOutcome(await ops.ListHoldsAsync(who, jobId, reason, limit: limit ?? 100, ct: ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapGet("/holds/{holdId}", async (
            HttpContext ctx, string holdId, IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            var who = JobApiEndpoints.ToExecutionIdentity(JobApiEndpoints.RequestCaller(ctx));
            return MapOutcome(await ops.GetHoldAsync(who, holdId, ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/holds/{holdId}/settle", async (
            HttpContext ctx, string holdId, HoldSettleRequest request,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            if (!Enum.TryParse<HoldDisposition>(request.Disposition, ignoreCase: true, out var disposition))
                return Results.BadRequest(new { code = "INVALID_DISPOSITION" });
            var who = JobApiEndpoints.ToExecutionIdentity(JobApiEndpoints.RequestCaller(ctx));
            return MapOutcome(await ops.SettleHoldAsync(who, holdId, disposition, request.Reason, request.OperationId, ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/holds/{holdId}/attest", async (
            HttpContext ctx, string holdId, HoldAttestRequest request,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            if (!Enum.TryParse<RetirementPart>(request.Part, ignoreCase: true, out var part))
                return Results.BadRequest(new { code = "INVALID_RETIREMENT_PART" });
            var who = JobApiEndpoints.ToExecutionIdentity(JobApiEndpoints.RequestCaller(ctx));
            return MapOutcome(await ops.AttestHoldAsync(who, holdId, request.ProducerId, part, request.Reason, request.Acknowledgement, request.OperationId, ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/holds/release", async (
            HttpContext ctx, HoldReleaseRequest request,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            var who = JobApiEndpoints.ToExecutionIdentity(JobApiEndpoints.RequestCaller(ctx));
            return MapOutcome(await ops.ReleaseHoldAsync(who, request.JobId, request.HoldIds, request.Reason, request.OperationId, ctx.RequestAborted).ConfigureAwait(false));
        });

        // ── Held completion deliveries ────────────────────────────────────────
        group.MapGet("/deliveries/held", async (
            HttpContext ctx, IConfiguration cfg, IOptions<ColdCutoverOptions> options,
            string? consumerId, int? limit) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            return MapOutcome(await ops.ListHeldDeliveriesAsync(consumerId, limit ?? 100, ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/deliveries/held/settle", async (
            HttpContext ctx, HeldDeliverySettleRequest request,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            if (!Enum.TryParse<HeldDeliveryResolution>(request.Resolution, ignoreCase: true, out var resolution))
                return Results.BadRequest(new { code = "INVALID_RESOLUTION" });
            var actor = JobApiEndpoints.RequestCaller(ctx).AuditActor;
            return MapOutcome(await ops.SettleHeldDeliveryAsync(request.ConsumerId, request.CompletionId, resolution, actor, request.Reason, request.OperationId, ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/deliveries/held/attest-sender-lost", async (
            HttpContext ctx, HeldDeliveryAttestSenderLostRequest request,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            var actor = JobApiEndpoints.RequestCaller(ctx).AuditActor;
            return MapOutcome(await ops.AttestCompletionSenderLostAsync(request.ConsumerId, request.CompletionId, actor, request.Reason, request.OperationId, ctx.RequestAborted).ConfigureAwait(false));
        });

        // ── Admin liveness, recovery & quarantine ─────────────────────────────
        group.MapGet("/admin/liveness", (HttpContext ctx, IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null || string.IsNullOrWhiteSpace(options.Value.RunRoot))
                return ServiceNotConfigured();
            return Results.Ok(ops.ListWorkerLivenessRecords(options.Value.RunRoot));
        });

        group.MapPost("/admin/liveness/clear", async (
            HttpContext ctx, LivenessClearRequest request,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null || string.IsNullOrWhiteSpace(options.Value.RunRoot))
                return ServiceNotConfigured();
            var actor = JobApiEndpoints.RequestCaller(ctx).AuditActor;
            return MapOutcome(await ops.ClearOrphanedWorkerLivenessRecordAsync(
                options.Value.RunRoot, request.AttemptIdOrFileName, actor, request.Reason, request.OperationId, ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapGet("/admin/recovery", async (HttpContext ctx, IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            return MapOutcome(await ops.ReadRecoveryIntervalAsync(ctx.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/admin/quarantine/release", async (
            HttpContext ctx, QuarantineReleaseRequest request,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var ops = ctx.RequestServices.GetService<ColdCutoverOperatorService>();
            if (ops is null)
                return ServiceNotConfigured();
            var actor = JobApiEndpoints.RequestCaller(ctx).AuditActor;
            return MapOutcome(await ops.ReleaseQuarantineAsync(
                request.ScopeKind, request.ScopeId, actor, request.Reason, ctx.RequestAborted).ConfigureAwait(false));
        });

        // ── Remote admission wire routes (caller strictly from verified auth) ─
        app.MapPost("/" + RemoteAdmissionRoutes.Admit, async (
            HttpContext ctx, RemoteAdmitMessage message,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var endpoint = ctx.RequestServices.GetService<RemoteAdmissionEndpoint>();
            if (endpoint is null)
                return ServiceNotConfigured();
            return Results.Ok(await endpoint.AdmitAsync(VerifiedRemoteCaller(ctx), message, ctx.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/" + RemoteAdmissionRoutes.Renew, async (
            HttpContext ctx, RemoteRenewMessage message,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var endpoint = ctx.RequestServices.GetService<RemoteAdmissionEndpoint>();
            if (endpoint is null)
                return ServiceNotConfigured();
            return Results.Ok(await endpoint.RenewAsync(VerifiedRemoteCaller(ctx), message, ctx.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/" + RemoteAdmissionRoutes.Grant, async (
            HttpContext ctx, RemoteGrantMessage message,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var endpoint = ctx.RequestServices.GetService<RemoteAdmissionEndpoint>();
            if (endpoint is null)
                return ServiceNotConfigured();
            return Results.Ok(await endpoint.GrantAsync(VerifiedRemoteCaller(ctx), message, ctx.RequestAborted).ConfigureAwait(false));
        });

        app.MapPost("/" + RemoteAdmissionRoutes.Report, async (
            HttpContext ctx, RemoteReportMessage message,
            IConfiguration cfg, IOptions<ColdCutoverOptions> options) =>
        {
            if (DisabledOrNotActivated(ctx, cfg, options.Value, out _) is { } gate)
                return gate;
            var endpoint = ctx.RequestServices.GetService<RemoteAdmissionEndpoint>();
            if (endpoint is null)
                return ServiceNotConfigured();
            return Results.Ok(await endpoint.ReportAsync(VerifiedRemoteCaller(ctx), message, ctx.RequestAborted).ConfigureAwait(false));
        });
    }

    private static RemoteAdmissionCaller VerifiedRemoteCaller(HttpContext ctx)
    {
        var caller = JobApiEndpoints.RequestCaller(ctx);
        return new RemoteAdmissionCaller(caller.PrincipalKey, string.IsNullOrWhiteSpace(caller.TenantId) ? "default" : caller.TenantId);
    }

    private static IResult? DisabledOrNotActivated(
        HttpContext ctx, IConfiguration cfg, ColdCutoverOptions options, out ColdCutoverRuntime? runtime)
    {
        runtime = null;
        if (JobApiEndpoints.ApiKeyDenied(ctx, cfg))
            return Results.Unauthorized();

        if (!options.Enabled)
        {
            return Results.Json(
                new { code = ColdCutoverRuntime.DisabledCode, enabled = false },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        runtime = ctx.RequestServices.GetService<ColdCutoverRuntime>();
        if (runtime is null || !runtime.StartupBarrierComplete)
        {
            return Results.Json(
                new { code = ColdCutoverRuntime.StartupBarrierPendingCode, enabled = true },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return null;
    }

    private static IResult ServiceNotConfigured() =>
        Results.Json(new { code = ColdCutoverRuntime.StartupBarrierPendingCode, enabled = true },
            statusCode: StatusCodes.Status503ServiceUnavailable);

    internal static IResult MapOutcome<T>(DispatchOutcome<T> outcome) => outcome.Kind switch
    {
        DispatchOutcomeKind.Acknowledged or DispatchOutcomeKind.Replayed => Results.Ok(outcome.Value),
        DispatchOutcomeKind.RolledBack or DispatchOutcomeKind.Unknown =>
            Results.Json(new { code = outcome.Code ?? DispatchCodes.StoreError }, statusCode: StatusCodes.Status503ServiceUnavailable),
        DispatchOutcomeKind.Refused when outcome.Code == HoldOperations.NotPermitted =>
            Results.Json(new { code = outcome.Code }, statusCode: StatusCodes.Status403Forbidden),
        DispatchOutcomeKind.Refused when outcome.Code == DispatchCodes.NotFound =>
            Results.NotFound(new { code = outcome.Code }),
        _ => Results.Conflict(new { code = outcome.Code })
    };

    internal static IResult MapOutcomeByName(string kind, string? code) =>
        MapOutcome(new DispatchOutcome<bool>(Enum.Parse<DispatchOutcomeKind>(kind), false, code, null));

    /// <summary>
    /// Routes ad-hoc <c>POST /jobs</c> requests to the durable dispatch runtime when enabled.
    /// Returns <c>null</c> when disabled (default) so the legacy execution path stays unchanged.
    /// Never falls back to legacy execution when enabled.
    /// </summary>
    internal static async Task<IResult?> TryRouteAdHocAsync(
        HttpContext ctx, string? script, string? label, ExecutionIdentity identity, CancellationToken ct)
    {
        var options = ctx.RequestServices?.GetService<IOptions<ColdCutoverOptions>>()?.Value;
        if (options is null || !options.Enabled)
            return null;

        var idempotencyKey = ctx.Request.Headers["Idempotency-Key"].ToString().Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return Results.Json(
                new { code = IdempotencyKeyRequiredCode, error = "Idempotency-Key header is required when durable dispatch is enabled." },
                statusCode: StatusCodes.Status400BadRequest);
        }

        var runtime = ctx.RequestServices?.GetService<ColdCutoverRuntime>();
        if (runtime is null || !runtime.StartupBarrierComplete)
        {
            return Results.Json(
                new { code = ColdCutoverRuntime.StartupBarrierPendingCode, enabled = true },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var result = await runtime.RunAdHocAsync(
            new ColdAdHocStart(label ?? "ad-hoc", identity.RealUser, identity, script ?? string.Empty, OperationId: idempotencyKey),
            ct).ConfigureAwait(false);
        return result.Status == DispatchTriggerStatus.Refused
            ? Results.Json(new { code = result.Code }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Accepted(value: new { status = result.Status.ToString(), attemptId = result.AttemptId, code = result.Code });
    }

    /// <summary>
    /// Routes <c>POST /api/scheduled-jobs/{name}/trigger</c> to the durable dispatch runtime when enabled.
    /// Returns <c>null</c> when disabled (default) so the legacy execution path stays unchanged.
    /// </summary>
    internal static async Task<IResult?> TryRouteTriggerAsync(
        HttpContext ctx, string jobId, ExecutionIdentity identity, CancellationToken ct)
    {
        var options = ctx.RequestServices?.GetService<IOptions<ColdCutoverOptions>>()?.Value;
        if (options is null || !options.Enabled)
            return null;

        var idempotencyKey = ctx.Request.Headers["Idempotency-Key"].ToString().Trim();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            idempotencyKey = Guid.NewGuid().ToString("N");

        var runtime = ctx.RequestServices?.GetService<ColdCutoverRuntime>();
        if (runtime is null || !runtime.StartupBarrierComplete)
        {
            return Results.Json(
                new { code = ColdCutoverRuntime.StartupBarrierPendingCode, enabled = true },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var result = await runtime.TriggerAsync(
            new ColdJobStart(jobId, identity.RealUser, OperationId: idempotencyKey),
            ct).ConfigureAwait(false);
        return result.Status == DispatchTriggerStatus.Refused
            ? Results.Json(new { code = result.Code }, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Accepted(value: new { status = result.Status.ToString(), attemptId = result.AttemptId, code = result.Code });
    }

    /// <summary>
    /// Routes <c>POST /api/scheduled-jobs/{name}/kill</c> to the durable dispatch runtime when enabled.
    /// Returns <c>null</c> when disabled (default) so the legacy execution path stays unchanged.
    /// </summary>
    internal static async Task<IResult?> TryRouteCancelAsync(
        HttpContext ctx, string attemptOrJobId, ExecutionIdentity identity, CancellationToken ct)
    {
        var options = ctx.RequestServices?.GetService<IOptions<ColdCutoverOptions>>()?.Value;
        if (options is null || !options.Enabled)
            return null;

        var runtime = ctx.RequestServices?.GetService<ColdCutoverRuntime>();
        if (runtime is null || !runtime.StartupBarrierComplete)
        {
            return Results.Json(
                new { code = ColdCutoverRuntime.StartupBarrierPendingCode, enabled = true },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var operationId = ctx.Request.Headers["Idempotency-Key"].ToString().Trim();
        if (string.IsNullOrWhiteSpace(operationId))
            operationId = Guid.NewGuid().ToString("N");

        var outcome = await runtime.CancelAsync(attemptOrJobId, identity.RealUser, operationId, ct).ConfigureAwait(false);
        return MapOutcome(outcome);
    }
}
