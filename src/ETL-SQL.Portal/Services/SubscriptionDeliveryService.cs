using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;
using DatabaseProvider = ETL_SQL.Common.DatabaseProvider;

namespace ETL_SQL.Portal.Services;

public enum SubscriptionDeliveryOutcome { Delivered, Denied, Failed, Skipped }

public sealed record SubscriptionDeliveryResult(SubscriptionDeliveryOutcome Outcome, string? Reason)
{
    public static SubscriptionDeliveryResult Delivered() => new(SubscriptionDeliveryOutcome.Delivered, null);
    public static SubscriptionDeliveryResult Denied(string reason) => new(SubscriptionDeliveryOutcome.Denied, reason);
    public static SubscriptionDeliveryResult Failed(string reason) => new(SubscriptionDeliveryOutcome.Failed, reason);
    public static SubscriptionDeliveryResult Skipped(string reason) => new(SubscriptionDeliveryOutcome.Skipped, reason);
}

/// <summary>
/// Executes a composed delivery script. Abstracted so authorization and script composition
/// are testable without a live SMTP server; the engine implementation always runs in-process
/// so the composed script (which holds the SMTP credential in memory) never leaves the portal.
/// </summary>
public interface ISubscriptionScriptRunner
{
    Task<(bool Success, string? Error)> RunAsync(string scriptText, string sessionId, CancellationToken ct,
        ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null);
}

internal interface ITrustedSubscriptionScriptRunner : ISubscriptionScriptRunner;

public sealed class EngineSubscriptionScriptRunner(IScriptExecutor executor) : ITrustedSubscriptionScriptRunner
{
    public async Task<(bool Success, string? Error)> RunAsync(string scriptText, string sessionId, CancellationToken ct,
        ETL_SQL.Core.Governance.ExecutionIdentity? executionIdentity = null)
    {
        // An unattended hosted run: statement-level retries need positive evidence of no effect (RG10).
        using var hostedRun = ETL_SQL.Core.Execution.Effects.HostedExecution.Enter();
        var result = await executor.ExecuteTextAsync(scriptText, sessionId, ct, executionIdentity: executionIdentity);
        return (result.Success, result.Success ? null : result.ErrorMessage);
    }
}

/// <summary>
/// The trusted subscription executor (TODO P0.1/P0.2). Persisted job scripts are credential-free
/// triggers; this service performs the actual export + email delivery in-process:
/// it reloads the subscription owner, active state, report state, and current folder permission
/// immediately before delivery, composes the export/SMTP script in memory only (the SMTP
/// credential is decrypted per delivery and never written to disk), and records the outcome.
/// A denied delivery is recorded without report data and is not treated as a transient failure.
///
/// <para><b>Delivery semantics: at-most-once per recipient and scheduler trigger.</b> Every delivery is
/// claimed in the durable <see cref="SubscriptionDelivery"/> ledger keyed on
/// <c>(SubscriptionId, TriggerKey, RecipientKey)</c>; a duplicate trigger (poller re-observation,
/// scheduler double-fire) is suppressed without re-sending that recipient. The portal never records <c>Delivered</c> unless
/// the in-process runner reports success, so it errs toward recording a failure rather than a false
/// success. The one caveat is SMTP itself: a timeout after the SMTP server has already accepted a
/// message can leave the recipient with a copy the portal records as <c>Failed</c> — at the wire
/// that is at-least-once. The ledger makes every attempt and its outcome observable.</para>
/// </summary>
public class SubscriptionDeliveryService(
    PortalDbContext db,
    PortalConfig config,
    PortalConnectionCatalogService connectionCatalog,
    FolderPermissionService folderPermissions,
    AuditService audit,
    ISubscriptionScriptRunner runner,
    ILogger<SubscriptionDeliveryService> log,
    OrchestratorDbLocator? dbLocator = null,
    IOrchestratorStoreFactory? orchestratorStoreFactory = null,
    OrchestratorProxyService? orchestrator = null)
{
    /// <summary>Ad-hoc (manual) delivery — each call is a distinct trigger and is never deduped
    /// against another. Scheduled deliveries pass the completion's identity as the trigger key.</summary>
    public Task<SubscriptionDeliveryResult> DeliverAsync(int subscriptionId, CancellationToken ct = default)
        => DeliverAsync(subscriptionId, $"manual:{Guid.NewGuid():N}", ct);

    public async Task<SubscriptionDeliveryResult> DeliverAsync(
        int subscriptionId, string triggerKey, CancellationToken ct = default)
    {
        var destination = await ResolveDeliveryDestinationAsync(subscriptionId, ct);
        if (destination is null)
            return SubscriptionDeliveryResult.Skipped("Subscription no longer exists.");

        var recipients = NormalizeRecipients(destination.Recipients);
        var results = new List<SubscriptionDeliveryResult>();
        foreach (var recipient in recipients)
        {
            var recipientKey = RecipientKey(recipient.Value);
            var (ledger, claimed) = await TryClaimAsync(
                subscriptionId, triggerKey, recipientKey, recipient.Value, ct);
            if (!claimed)
                continue;

            SubscriptionDeliveryResult result;
            try
            {
                result = recipient.IsValid
                    ? await ExecuteDeliveryAsync(
                        subscriptionId,
                        destination.NotificationName,
                        destination.SmtpAlias,
                        recipient.Value,
                        ledger.DeliveryId,
                        ct)
                    : SubscriptionDeliveryResult.Failed("Recipient address is invalid.");
            }
            catch (Exception ex)
            {
                // Unknown outcome: record it against this recipient and never re-claim the same
                // trigger. A later, distinct trigger may retry independently.
                result = SubscriptionDeliveryResult.Failed(Sanitize(ex.Message));
            }

            ledger.Outcome = result.Outcome.ToString();
            ledger.Detail = result.Reason;
            ledger.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            results.Add(result);
        }

        if (results.Count == 0)
            return SubscriptionDeliveryResult.Skipped(
                "Duplicate trigger — delivery outcomes already exist for every recipient.");

        var tracked = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (tracked is not null)
        {
            if (results.Any(result => result.Outcome == SubscriptionDeliveryOutcome.Delivered))
                tracked.LastSentAt = DateTime.UtcNow;
            if (results.Any(result => result.Outcome == SubscriptionDeliveryOutcome.Failed))
                tracked.FailCount++;
            else if (results.All(result => result.Outcome == SubscriptionDeliveryOutcome.Delivered))
                tracked.FailCount = 0;
            await db.SaveChangesAsync(ct);
        }

        return Aggregate(results);
    }

    /// <summary>Inserts the InProgress ledger row, or reports the claim lost when the trigger is a
    /// duplicate (unique-index race included).</summary>
    private async Task<(SubscriptionDelivery Ledger, bool Claimed)> TryClaimAsync(
        int subscriptionId,
        string triggerKey,
        string recipientKey,
        string recipient,
        CancellationToken ct)
    {
        if (await db.SubscriptionDeliveries
                .AnyAsync(d => d.SubscriptionId == subscriptionId
                    && d.TriggerKey == triggerKey
                    && d.RecipientKey == recipientKey, ct))
            return (null!, false);

        var ledger = new SubscriptionDelivery
        {
            DeliveryId = $"delivery-{Guid.NewGuid():N}",
            SubscriptionId = subscriptionId,
            TriggerKey = triggerKey,
            RecipientKey = recipientKey,
            Outcome = "InProgress",
            Recipients = recipient,
            StartedAt = DateTime.UtcNow
        };
        db.SubscriptionDeliveries.Add(ledger);
        try
        {
            await db.SaveChangesAsync(ct);
            return (ledger, true);
        }
        catch (DbUpdateException)
        {
            db.Entry(ledger).State = EntityState.Detached;
            return (null!, false);
        }
    }

    private async Task<SubscriptionDeliveryResult> ExecuteDeliveryAsync(
        int subscriptionId,
        string? notificationName,
        string? smtpAlias,
        string recipient,
        string correlationId,
        CancellationToken ct)
    {
        var sub = await db.Subscriptions
            .Include(s => s.Report)
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (sub is null)
            return SubscriptionDeliveryResult.Skipped("Subscription no longer exists.");

        // P0.2: authorization is evaluated at the moment work executes, not at creation time.
        var denial = await AuthorizeAsync(sub, ct);
        if (denial is not null)
        {
            await audit.LogAsync(sub.UserId, "SUBSCRIPTION_DELIVERY_DENIED", "Subscription",
                sub.Id.ToString(), denial, correlationId);
            log.LogWarning("Subscription {SubscriptionId} delivery denied: {Reason}", sub.Id, denial);
            return SubscriptionDeliveryResult.Denied(denial);
        }

        if (!PortalPathGuard.TryResolveScript(
                config, sub.User.TenantId, sub.Report.ScriptPath, out var reportScriptPath))
            return await RecordFailureAsync(sub,
                recipient, "Report script path is outside the configured script root.", correlationId, ct);
        if (!File.Exists(reportScriptPath))
            return await RecordFailureAsync(
                sub, recipient, "Report script file no longer exists.", correlationId, ct);

        // Row-level security: an identity-sensitive report filters rows per viewer, so it must run
        // under *this recipient's* identity to produce their filtered view. Resolve the recipient
        // email to a portal user; if they are not a known user we cannot filter for them, so fail with
        // a clear reason rather than deliver an empty (fail-closed) report. See Docs/Design/RowLevelSecurity.md.
        ETL_SQL.Core.Governance.ExecutionIdentity? recipientIdentity = null;
        try
        {
            if (ETL_SQL.Core.Governance.RowLevelSecurityScan.ReferencesIdentity(
                    await File.ReadAllTextAsync(reportScriptPath, ct)))
            {
                recipientIdentity = await BuildRecipientIdentityAsync(recipient, ct);
                if (recipientIdentity is null)
                    return await RecordFailureAsync(sub, recipient,
                        "Report uses row-level security; recipient is not a known portal user, so their filtered view cannot be produced.",
                        correlationId, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await RecordFailureAsync(sub, recipient,
                "Report script could not be read for row-level-security evaluation.", correlationId, ct);
        }

        var useOrchestratorNotification = !string.IsNullOrWhiteSpace(notificationName)
            && orchestrator is not null && orchestrator.IsConfigured;

        IReadOnlyDictionary<string, string>? smtp = null;
        if (!useOrchestratorNotification && !string.IsNullOrEmpty(smtpAlias))
        {
            try
            {
                var definition = await connectionCatalog.ResolveSystemDefinitionAsync(smtpAlias, ct);
                if (!definition.ConnectorType.Equals("SMTP", StringComparison.OrdinalIgnoreCase))
                    return await RecordFailureAsync(sub, recipient,
                        $"Connection '{smtpAlias}' is a {definition.ConnectorType} connection, not SMTP.",
                        correlationId, ct);
                smtp = definition.Options;
            }
            catch (KeyNotFoundException)
            {
                return await RecordFailureAsync(sub,
                    recipient, $"SMTP connection '{smtpAlias}' no longer exists.", correlationId, ct);
            }
            catch (InvalidOperationException ex)
            {
                return await RecordFailureAsync(sub, recipient, ex.Message, correlationId, ct);
            }
        }
        else if (!useOrchestratorNotification && sub.Format != SubscriptionFormat.Link)
        {
            return await RecordFailureAsync(sub,
                recipient, "Subscription has no SMTP alias for attachment delivery.", correlationId, ct);
        }
        else if (!useOrchestratorNotification)
        {
            return SubscriptionDeliveryResult.Skipped(
                "Link subscription has no SMTP alias — nothing to deliver.");
        }

        string? exportPath = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, config.Resources.ExecutionTimeoutSeconds)));

            if (useOrchestratorNotification)
            {
                if (sub.Format != SubscriptionFormat.Link)
                {
                    var exportScript = ComposeExportScript(
                        sub,
                        reportScriptPath,
                        config.SnapshotDirectory,
                        out exportPath);
                    var export = await RunDeliveryScriptAsync(
                        exportScript,
                        sub.Id,
                        recipient,
                        cts.Token,
                        recipientIdentity,
                        ct);
                    if (!export.Success)
                        return await RecordFailureAsync(
                            sub, recipient, Sanitize(export.Error), correlationId, ct);
                }

                var dispatch = await DispatchSubscriptionNotificationAsync(
                    notificationName!,
                    sub,
                    recipient,
                    exportPath,
                    correlationId,
                    ct);
                if (!dispatch.Success)
                    return await RecordFailureAsync(
                        sub, recipient, Sanitize(dispatch.Error), correlationId, ct);
            }
            else if (runner is ITrustedSubscriptionScriptRunner)
            {
                var systemMailIdentity = new ETL_SQL.Core.Governance.ExecutionIdentity
                {
                    EffectiveUser = "portal-system-subscription",
                    RealUser = "portal-system-subscription",
                    IsAdmin = true
                };

                if (sub.Format != SubscriptionFormat.Link)
                {
                    var exportScript = ComposeExportScript(
                        sub,
                        reportScriptPath,
                        Path.GetTempPath(),
                        out exportPath);
                    var export = await RunDeliveryScriptAsync(
                        exportScript,
                        sub.Id,
                        recipient,
                        cts.Token,
                        recipientIdentity,
                        ct);
                    if (!export.Success)
                        return await RecordFailureAsync(
                            sub, recipient, Sanitize(export.Error), correlationId, ct);
                }

                var mailScript = ComposeSmtpSendScript(sub, recipient, exportPath, smtp!);
                var delivery = await RunDeliveryScriptAsync(
                    mailScript,
                    sub.Id,
                    recipient,
                    cts.Token,
                    systemMailIdentity,
                    ct);
                if (!delivery.Success)
                    return await RecordFailureAsync(
                        sub, recipient, Sanitize(delivery.Error), correlationId, ct);
            }
            else
            {
                var script = ComposeDeliveryScript(
                    sub, recipient, reportScriptPath, smtp!, out exportPath);
                var delivery = await RunDeliveryScriptAsync(
                    script,
                    sub.Id,
                    recipient,
                    cts.Token,
                    recipientIdentity,
                    ct);
                if (!delivery.Success)
                    return await RecordFailureAsync(
                        sub, recipient, Sanitize(delivery.Error), correlationId, ct);
            }

            // Recipient outcome and its audit record share one commit. The address is represented
            // by a fingerprint in operational records; the delivery ledger retains the address for
            // authorized history views.
            audit.Stage(sub.UserId, "SUBSCRIPTION_DELIVERED", "Subscription",
                sub.Id.ToString(),
                $"Report {sub.ReportId} ({sub.Format}); RecipientKey={RecipientKey(recipient)}",
                correlationId);
            await db.SaveChangesAsync(ct);
            log.LogInformation(
                "Subscription {SubscriptionId} delivered to one recipient.", sub.Id);
            return SubscriptionDeliveryResult.Delivered();
        }
        finally
        {
            if (exportPath is not null)
            {
                try { if (File.Exists(exportPath)) File.Delete(exportPath); }
                catch { /* best effort */ }
            }
        }
    }

    private async Task<(bool Success, string? Error)> RunDeliveryScriptAsync(
        string script,
        int subscriptionId,
        string recipient,
        CancellationToken timeoutToken,
        ETL_SQL.Core.Governance.ExecutionIdentity? recipientIdentity,
        CancellationToken callerToken)
    {
        try
        {
            return await runner.RunAsync(
                script,
                $"sub-delivery-{subscriptionId}-{RecipientKey(recipient)[..12]}",
                timeoutToken,
                recipientIdentity);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return (false, "Delivery timed out.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private async Task<(bool Success, string? Error)> DispatchSubscriptionNotificationAsync(
        string notificationName,
        Subscription sub,
        string recipient,
        string? exportPath,
        string correlationId,
        CancellationToken ct)
    {
        var linkBody = $"Your report is ready. View it here: {{portal_url}}/index.html#report/{sub.ReportId}";
        var attachmentBody = $"Please find the attached report: {sub.Report.Name}.";
        var response = await orchestrator!.DispatchNotificationAsync(
            notificationName,
            new OrchestratorNotificationDispatchRequest(
                SourceKind: "SUBSCRIPTION",
                Title: sub.Format == SubscriptionFormat.Link
                    ? $"Report ready: {sub.Report.Name}"
                    : $"Report: {sub.Report.Name}",
                Text: sub.Format == SubscriptionFormat.Link ? linkBody : attachmentBody,
                Trigger: "SCHEDULED_REFRESH",
                Status: "READY",
                JobName: correlationId,
                ReportId: sub.ReportId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                RecipientOverride: recipient,
                AttachmentPaths: exportPath is null ? null : [exportPath]),
            ct);

        if (response is null)
            return (false, "Orchestrator notification dispatcher is unavailable.");
        if (response.StatusCode == HttpStatusCode.OK)
            return (true, null);

        string? detail = null;
        try { detail = await response.Content.ReadAsStringAsync(ct); }
        catch { /* best effort */ }
        return (false,
            string.IsNullOrWhiteSpace(detail)
                ? $"Orchestrator notification dispatch returned {(int)response.StatusCode}."
                : $"Orchestrator notification dispatch returned {(int)response.StatusCode}: {detail}");
    }

    /// <summary>
    /// Resolves a subscription recipient email to the portal user's row-level-security identity so an
    /// identity-sensitive report can be delivered as that recipient's own filtered view. Returns null
    /// when the email is not a known portal user (an external recipient we cannot filter for).
    /// </summary>
    private async Task<ETL_SQL.Core.Governance.ExecutionIdentity?> BuildRecipientIdentityAsync(
        string recipientEmail, CancellationToken ct)
    {
        var target = recipientEmail.Trim();

        // Email is stored PII-encrypted (non-deterministic), so it cannot be queried by value.
        // Materialize active users and compare the decrypted email in memory. This is O(users) per
        // resolution — acceptable for low-frequency subscription delivery; a deterministic email-hash
        // index would be the optimization if that ever changes.
        var candidates = await db.Users.AsNoTracking()
            .Where(u => u.IsActive)
            .Select(u => new { u.Id, u.UserName, u.Email })
            .ToListAsync(ct);
        var match = candidates.FirstOrDefault(u =>
            !string.IsNullOrEmpty(u.Email)
            && string.Equals(u.Email, target, StringComparison.OrdinalIgnoreCase));
        if (match is null) return null;

        var roles = await (from ur in db.UserRoles
                           join r in db.Roles on ur.RoleId equals r.Id
                           where ur.UserId == match.Id && r.Name != null
                           select r.Name!).ToListAsync(ct);
        var groups = await (from ug in db.UserGroups
                            join g in db.Groups on ug.GroupId equals g.Id
                            where ug.UserId == match.Id
                            select g.Name).ToListAsync(ct);

        var name = match.UserName ?? match.Id.ToString();
        return new ETL_SQL.Core.Governance.ExecutionIdentity
        {
            EffectiveUser = name,
            EffectiveUserId = match.Id,
            RealUser = name,
            IsAdmin = roles.Contains("Admin", StringComparer.OrdinalIgnoreCase),
            AdminBypassesRowLevelSecurity = config.Security.AdminBypassRowLevelSecurity,
            Groups = groups,
            Roles = roles
        };
    }

    // ── Delivery-time authorization (P0.2) ────────────────────────────────────

    private async Task<string?> AuthorizeAsync(Subscription sub, CancellationToken ct)
    {
        if (!sub.IsActive)
            return "Subscription is disabled.";

        var owner = sub.User
            ?? await db.Users.FirstOrDefaultAsync(u => u.Id == sub.UserId, ct);
        if (owner is null)
            return "Subscription owner no longer exists.";
        if (!owner.IsActive)
            return "Subscription owner is disabled.";

        if (sub.Report is null || sub.Report.IsDeleted)
            return "Report no longer exists.";
        if (!string.Equals(owner.TenantId, sub.Report.TenantId, StringComparison.Ordinal))
            return "Subscription owner and report belong to different tenants.";

        if (await IsAdminAsync(owner.Id, ct))
            return null;

        var groupIds = new HashSet<int>(await db.UserGroups
            .Where(ug => ug.TenantId == sub.Report.TenantId && ug.UserId == owner.Id)
            .Select(ug => ug.GroupId)
            .ToListAsync(ct));
        var permission = await folderPermissions.GetEffectivePermissionAsync(sub.Report.FolderId, groupIds, owner.Id);
        if (!permission.AtLeast(FolderPermission.Read))
            return "Subscription owner no longer has read permission on the report.";

        return null;
    }

    private Task<bool> IsAdminAsync(int userId, CancellationToken ct) =>
        db.UserRoles
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .AnyAsync(x => x.UserId == userId && x.Name == "Admin", ct);

    private async Task<SubscriptionDeliveryDestination?> ResolveDeliveryDestinationAsync(
        int subscriptionId,
        CancellationToken ct)
    {
        var row = await db.Subscriptions
            .Where(s => s.Id == subscriptionId)
            .Select(s => new { s.SmtpAlias, s.Recipients })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var fallback = new SubscriptionDeliveryDestination(null, row.SmtpAlias, row.Recipients);
        var notification = await TryLoadNotificationAsync(subscriptionId, ct);
        if (notification is null)
            return fallback;

        return new SubscriptionDeliveryDestination(
            notification.Name,
            notification.ConnectionName,
            notification.Recipient ?? row.Recipients);
    }

    private async Task<NotificationDefinition?> TryLoadNotificationAsync(int subscriptionId, CancellationToken ct)
    {
        var notificationName = SubscriptionOrchestration.NotificationName(subscriptionId);
        if (dbLocator is not null && orchestratorStoreFactory is not null)
        {
            var orchDbPath = dbLocator.Resolve();
            var localAvailable = orchestratorStoreFactory.Provider != DatabaseProvider.Sqlite
                || (orchDbPath is not null && File.Exists(orchDbPath));
            if (localAvailable)
            {
                try
                {
                    var store = orchestratorStoreFactory.Create(orchDbPath);
                    await store.InitializeAsync();
                    if (store is IJobCatalogStore catalog)
                    {
                        var local = await catalog.GetNotificationAsync(config.TenantId, notificationName);
                        if (local is not null)
                            return local;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(
                        "Could not load notification metadata for subscription {SubscriptionId}: {Message}",
                        subscriptionId,
                        ETL_SQL.Core.Common.SecretRedactor.Redact(ex.Message));
                }
            }
        }

        if (orchestrator is { IsConfigured: true })
            return await orchestrator.GetNotificationDefinitionAsync(notificationName, ct);

        return null;
    }

    // ── In-memory delivery script (P0.1) ──────────────────────────────────────

    private static string ComposeDeliveryScript(
        Subscription sub,
        string recipient,
        string reportScriptPath,
        IReadOnlyDictionary<string, string> smtp,
        out string? exportPath)
    {
        var sb = new StringBuilder();
        AppendParameters(sb, sub);

        if (sub.Format != SubscriptionFormat.Link)
        {
            var (ext, formatName) = FormatInfo(sub.Format);
            exportPath = Path.Combine(Path.GetTempPath(), $"sub_{sub.Id}_{Guid.NewGuid():N}.{ext}");
            sb.AppendLine($"EXPORT REPORT '{reportScriptPath.Replace("\\", "/")}' FORMAT {formatName} TO '{exportPath.Replace("\\", "/")}';");
            sb.AppendLine();
        }
        else
        {
            exportPath = null;
        }

        sb.Append(ComposeSmtpSendScript(sub, recipient, exportPath, smtp));
        return sb.ToString();
    }

    private static string ComposeSmtpSendScript(
        Subscription sub,
        string recipient,
        string? exportPath,
        IReadOnlyDictionary<string, string> smtp)
    {
        var fromAddr = SmtpOption(smtp, "DEFAULT_FROM") ?? SmtpOption(smtp, "USERNAME") ?? "etlsql@localhost";
        var sb = new StringBuilder();
        AppendSmtpConnection(sb, smtp);
        sb.AppendLine("SEND EMAIL");
        sb.AppendLine($"    TO      '{Esc(recipient)}'");
        sb.AppendLine($"    FROM    '{Esc(fromAddr)}'");
        if (exportPath is not null)
        {
            sb.AppendLine($"    SUBJECT 'Report: {Esc(sub.Report.Name)}'");
            sb.AppendLine($"    BODY    'Please find the attached report: {Esc(sub.Report.Name)}.'");
            sb.AppendLine($"    ATTACH '{exportPath.Replace("\\", "/")}'");
        }
        else
        {
            var portalUrl = $"{{portal_url}}/index.html#report/{sub.ReportId}";
            sb.AppendLine($"    SUBJECT 'Report ready: {Esc(sub.Report.Name)}'");
            sb.AppendLine($"    BODY    'Your report is ready. View it here: {portalUrl}'");
        }
        sb.AppendLine("    AT __sub_smtp;");
        return sb.ToString();
    }

    private static string ComposeExportScript(
        Subscription sub,
        string reportScriptPath,
        string exportRootPath,
        out string? exportPath)
    {
        var sb = new StringBuilder();
        AppendParameters(sb, sub);

        var (ext, formatName) = FormatInfo(sub.Format);
        var exportRoot = string.IsNullOrWhiteSpace(exportRootPath)
            ? Path.GetTempPath()
            : exportRootPath;
        var exportDir = Path.Combine(exportRoot, "subscription-delivery");
        Directory.CreateDirectory(exportDir);
        exportPath = Path.Combine(exportDir, $"sub_{sub.Id}_{Guid.NewGuid():N}.{ext}");
        sb.AppendLine($"EXPORT REPORT '{reportScriptPath.Replace("\\", "/")}' FORMAT {formatName} TO '{exportPath.Replace("\\", "/")}';");

        return sb.ToString();
    }

    private static (string Ext, string FormatName) FormatInfo(SubscriptionFormat format) => format switch
    {
        SubscriptionFormat.CSV => ("csv", "CSV"),
        SubscriptionFormat.Markdown => ("md", "MARKDOWN"),
        _ => ("pdf", "PDF")
    };

    private static void AppendParameters(StringBuilder sb, Subscription sub)
    {
        var parameters = DeserializeParams(sub.ParametersJson);
        if (parameters is { Count: > 0 })
        {
            // RELDATE values are stored as-is and resolved fresh by the engine on each run.
            foreach (var (k, v) in parameters)
            {
                var varName = k.StartsWith('@') ? k : "@" + k;
                sb.AppendLine($"DECLARE {varName} STRING = '{Esc(v)}';");
            }
            sb.AppendLine();
        }
    }

    /// <summary>
    /// Emits the SMTP connection for the delivery script from cataloged options. Values are copied
    /// verbatim, so a <c>SECRET:name</c> reference stays a reference and the engine resolves it on
    /// connect — the credential is never materialised in the Portal process.
    /// </summary>
    private static void AppendSmtpConnection(StringBuilder sb, IReadOnlyDictionary<string, string> smtp)
    {
        sb.AppendLine("CREATE CONNECTION __sub_smtp AS SMTP(");

        var lines = new List<string>();
        foreach (var key in new[] { "HOST", "PORT", "USERNAME", "PASSWORD", "USE_SSL" })
        {
            if (SmtpOption(smtp, key) is not { } value) continue;
            // PORT is the connector's only numeric option; the rest are quoted literals.
            lines.Add(key == "PORT" ? $"    {key} = {value}" : $"    {key} = '{Esc(value)}'");
        }

        sb.AppendLine(string.Join("," + Environment.NewLine, lines));
        sb.AppendLine(");");
        sb.AppendLine();
    }

    private static string? SmtpOption(IReadOnlyDictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    // ── Outcome recording ─────────────────────────────────────────────────────

    private async Task<SubscriptionDeliveryResult> RecordFailureAsync(
        Subscription sub,
        string recipient,
        string reason,
        string correlationId,
        CancellationToken ct)
    {
        // Redact the recipient and any embedded secret (e.g. an SMTP password echoed back
        // in a transport error) before this reason is audited or logged.
        var safeReason = ETL_SQL.Core.Common.SecretRedactor.Redact(
            reason.Replace(
                recipient,
                "[recipient]",
                StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        audit.Stage(sub.UserId, "SUBSCRIPTION_DELIVERY_FAILED", "Subscription",
            sub.Id.ToString(),
            $"RecipientKey={RecipientKey(recipient)}; {safeReason}",
            correlationId);
        await db.SaveChangesAsync(ct);
        log.LogWarning(
            "Subscription {SubscriptionId} delivery failed for one recipient: {Reason}",
            sub.Id,
            safeReason);
        return SubscriptionDeliveryResult.Failed(safeReason);
    }

    private sealed record NormalizedRecipient(string Value, bool IsValid);
    private sealed record SubscriptionDeliveryDestination(
        string? NotificationName,
        string? SmtpAlias,
        string Recipients);

    private static IReadOnlyList<NormalizedRecipient> NormalizeRecipients(string recipients)
    {
        var result = new List<NormalizedRecipient>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in recipients.Split(
                     [';', ','],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (MailAddress.TryCreate(raw, out var parsed))
            {
                var normalized = parsed.Address.Trim().ToLowerInvariant();
                if (seen.Add(normalized))
                    result.Add(new(normalized, true));
            }
            else
            {
                var invalid = raw.Trim();
                if (seen.Add(invalid))
                    result.Add(new(invalid, false));
            }
        }
        if (result.Count == 0)
            result.Add(new("(missing)", false));
        return result;
    }

    private static string RecipientKey(string recipient) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recipient.ToLowerInvariant())));

    private static SubscriptionDeliveryResult Aggregate(
        IReadOnlyCollection<SubscriptionDeliveryResult> results)
    {
        var delivered = results.Count(result => result.Outcome == SubscriptionDeliveryOutcome.Delivered);
        var failed = results.Count(result => result.Outcome == SubscriptionDeliveryOutcome.Failed);
        var denied = results.Count(result => result.Outcome == SubscriptionDeliveryOutcome.Denied);
        if (failed > 0)
            return SubscriptionDeliveryResult.Failed(
                $"{delivered} recipient(s) delivered; {failed} failed; {denied} denied.");
        if (denied > 0)
            return SubscriptionDeliveryResult.Denied(
                $"{delivered} recipient(s) delivered; {denied} denied.");
        if (delivered > 0)
            return SubscriptionDeliveryResult.Delivered();
        return SubscriptionDeliveryResult.Skipped("No recipient required delivery.");
    }

    /// <summary>
    /// The persisted failure detail must never echo the SMTP credential. The password is no longer
    /// known to this process — the script carries a SECRET: reference the engine resolves — so the
    /// former literal replacement had nothing to match on. SecretRedactor covers what can still
    /// appear in engine output.
    /// </summary>
    private static string Sanitize(string? error)
    {
        var message = string.IsNullOrWhiteSpace(error) ? "Delivery failed." : error;
        message = ETL_SQL.Core.Common.SecretRedactor.Redact(message) ?? message;
        return message.Length > 1000 ? message[..1000] : message;
    }

    private static Dictionary<string, string>? DeserializeParams(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json); }
        catch { return null; }
    }

    // The ETL-SQL lexer escapes a quote inside a string literal by doubling it ('' -> '), not with a
    // backslash. A backslash-escaped quote would terminate the string early, so a value containing a
    // single quote (e.g. an SMTP username or report name) must be doubled.
    private static string Esc(string? s) => (s ?? string.Empty).Replace("'", "''");
}
