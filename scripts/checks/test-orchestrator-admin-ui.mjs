// Unit tests for the Orchestrator Admin UI rendering helper components
// (src/ETL-SQL.Portal/wwwroot/js/orchestrator-admin-ui.js).

import path from 'node:path';
import { pathToFileURL } from 'node:url';

const mod = await import(
    pathToFileURL(path.resolve('src/ETL-SQL.Portal/wwwroot/js/orchestrator-admin-ui.js')).href);

const {
    escHtml, fmtDt, fmtTimeAgo, formatBytes,
    filterAndPaginateJobs,
    renderSchedulesTable,
    renderNotificationsTable,
    renderWatermarksTable,
    renderJobAuditTrail,
    renderCalendarTimeline,
    renderRunWaterfallHtml,
    renderFleetNodesHtml,
    renderSandboxPoolsHtml
} = mod;

function assert(cond, msg) { if (!cond) throw new Error('FAIL: ' + msg); }

// ── 1. escHtml tests ──────────────────────────────────────────────────────────
assert(escHtml(null) === '', 'null escapes to empty string');
assert(escHtml(undefined) === '', 'undefined escapes to empty string');
assert(escHtml('hello & <world> "test" \'quote\'') === 'hello &amp; &lt;world&gt; &quot;test&quot; &#39;quote&#39;',
    'special HTML characters are escaped');

// ── 2. Date formatting tests ──────────────────────────────────────────────────
assert(fmtDt(null) === '—', 'null date returns dash');
assert(fmtDt('invalid-date') === '—', 'invalid date returns dash');
const nowIso = new Date().toISOString();
assert(fmtDt(nowIso) !== '—', 'valid date formats to string');
assert(fmtTimeAgo(null) === '—', 'null timeAgo returns dash');
assert(typeof fmtTimeAgo(nowIso) === 'string', 'valid timeAgo returns relative string');

// ── 3. Filter and Paginate Jobs tests ─────────────────────────────────────────
const sampleJobs = [
    { Name: 'daily_sales', DisplayName: 'Daily Sales Load', TargetPath: 'sales.etlsql', IsEnabled: true, CreatedBy: 'user:alice', Interval: 1, Unit: 'DAY' },
    { Name: 'hourly_orders', DisplayName: 'Orders Sync', TargetPath: 'orders.etlsql', IsEnabled: true, CreatedBy: 'user:bob', Interval: 1, Unit: 'HOUR' },
    { Name: 'weekly_audit', DisplayName: 'Security Audit', TargetPath: 'audit.etlsql', IsEnabled: false, CreatedBy: 'user:charlie', Interval: 1, Unit: 'WEEK' },
    { Name: 'inventory_snapshot', DisplayName: 'Inventory ETL', TargetPath: 'bundle://inventory/v1', IsEnabled: true, CreatedBy: 'user:alice', Interval: 6, Unit: 'HOUR' },
];

// Search filter
const searchResult = filterAndPaginateJobs(sampleJobs, { search: 'orders', status: 'all', page: 1, pageSize: 10 });
assert(searchResult.total === 1, 'search matches single job');
assert(searchResult.items[0].Name === 'hourly_orders', 'matched expected job');

// Status filter
const enabledResult = filterAndPaginateJobs(sampleJobs, { search: '', status: 'enabled', page: 1, pageSize: 10 });
assert(enabledResult.total === 3, 'enabled filter returned 3 active jobs');
assert(enabledResult.items.every(j => j.IsEnabled === true), 'all returned jobs are enabled');

const disabledResult = filterAndPaginateJobs(sampleJobs, { search: '', status: 'disabled', page: 1, pageSize: 10 });
assert(disabledResult.total === 1, 'disabled filter returned 1 disabled job');
assert(disabledResult.items[0].Name === 'weekly_audit', 'matched disabled job');

// Pagination slice
const page1 = filterAndPaginateJobs(sampleJobs, { search: '', status: 'all', page: 1, pageSize: 2 });
assert(page1.items.length === 2, 'page 1 has 2 items');
assert(page1.totalPages === 2, 'total pages is 2');
assert(page1.startIdx === 1 && page1.endIdx === 2, 'indices match bounds');

const page2 = filterAndPaginateJobs(sampleJobs, { search: '', status: 'all', page: 2, pageSize: 2 });
assert(page2.items.length === 2, 'page 2 has 2 items');
assert(page2.page === 2, 'current page is 2');
assert(page2.startIdx === 3 && page2.endIdx === 4, 'indices match page 2 bounds');

// ── 4. Schedules Table Rendering tests ────────────────────────────────────────
const emptySchedulesHtml = renderSchedulesTable([]);
assert(emptySchedulesHtml.includes('empty-state'), 'empty schedules list renders empty state');

const schedules = [
    { Name: 'nightly_utc', DisplayName: 'Nightly at Midnight', Cron: '0 0 * * *', TimeZone: 'UTC', IsEnabled: true, CreatedBy: 'user:admin', Version: 1 },
    { Name: 'hourly_us', DisplayName: 'Hourly US', Cron: '0 * * * *', TimeZone: 'America/New_York', IsEnabled: false, CreatedBy: 'user:ops', Version: 2 }
];
const schedulesHtml = renderSchedulesTable(schedules, { nightly_utc: 3, hourly_us: 0 });
assert(schedulesHtml.includes('Nightly at Midnight'), 'renders schedule display name');
assert(schedulesHtml.includes('0 0 * * *'), 'renders cron expression');
assert(schedulesHtml.includes('America/New_York'), 'renders timezone');
assert(schedulesHtml.includes('3 jobs'), 'renders linked jobs count');
const uncountedSchedulesHtml = renderSchedulesTable(schedules);
assert(!uncountedSchedulesHtml.includes('Linked Jobs') && !/\d+ jobs?/.test(uncountedSchedulesHtml), 'uncounted schedule links are not shown as zero');
assert(schedulesHtml.includes('data-action="edit-schedule"'), 'renders edit action');
assert(schedulesHtml.includes('data-action="acl-schedule"'), 'renders access action');
assert(schedulesHtml.includes('data-action="delete-schedule"'), 'renders delete action');

// ── 5. Notifications Table Rendering tests ────────────────────────────────────
const emptyNotifsHtml = renderNotificationsTable([]);
assert(emptyNotifsHtml.includes('empty-state'), 'empty notifications list renders empty state');

const notifications = [
    { Name: 'slack_ops', DisplayName: 'Ops Slack Channel', ConnectionName: 'slack_webhook', Recipient: '#ops-data', IsEnabled: true, CreatedBy: 'user:admin', Version: 2 }
];
const notifsHtml = renderNotificationsTable(notifications, { slack_ops: 2 });
assert(notifsHtml.includes('Ops Slack Channel'), 'renders notification display name');
assert(notifsHtml.includes('slack_webhook'), 'renders connection name');
assert(notifsHtml.includes('#ops-data'), 'renders recipient');
assert(notifsHtml.includes('v2'), 'renders notification version');
assert(notifsHtml.includes('data-action="dispatch-notification"'), 'renders test dispatch action button');
assert(notifsHtml.includes('data-action="edit-notification"'), 'renders edit notification action button');
assert(notifsHtml.includes('data-action="acl-notification"'), 'renders notification access action button');
assert(notifsHtml.includes('data-action="toggle-notification"'), 'renders notification enable/disable action button');
assert(notifsHtml.includes('2 jobs'), 'renders counted notification links');
assert(!/\d+ jobs?/.test(renderNotificationsTable(notifications)), 'uncounted notification links are not shown as zero');

// ── 6. Watermarks Table Rendering tests ───────────────────────────────────────
const emptyWatermarksHtml = renderWatermarksTable([], 'daily_sales');
assert(emptyWatermarksHtml.includes('empty-state'), 'empty watermark state renders empty state');
assert(emptyWatermarksHtml.includes('id="addStateBtn"'), 'empty watermark state has add key button');

const watermarks = [
    { StateKey: 'last_order_id', StateValue: '100520', UpdatedAt: '2026-08-16T12:00:00Z' },
    { StateKey: 'max_timestamp', StateValue: '2026-08-16T10:00:00Z', UpdatedAt: '2026-08-16T12:00:00Z' }
];
const watermarksHtml = renderWatermarksTable(watermarks, 'daily_sales');
assert(watermarksHtml.includes('last_order_id'), 'renders state key');
assert(watermarksHtml.includes('100520'), 'renders state value');
assert(watermarksHtml.includes('data-state-action="reset"'), 'renders reset button');
assert(watermarksHtml.includes('data-state-action="edit"'), 'renders edit button');

// ── 7. Change Log (Audit) Rendering tests ─────────────────────────────────────
const originalZone = process.env.TZ;
const originalNow = Date.now;
try {
    Date.now = () => Date.parse('2026-01-05T12:00:09Z');
    for (const zone of ['America/Chicago', 'Asia/Tokyo', 'UTC']) {
        process.env.TZ = zone;
        for (const timestamp of ['2026-01-05T12:00:00', '2026-01-05T12:00:00Z', '2026-01-05T13:00:00+01:00']) {
            const card = renderJobAuditTrail([{ action: 'JobEdit', timestamp }]);
            assert(card.includes('(9s ago)'), 'reads UTC audit timestamps in ' + zone + ': ' + timestamp);
        }
    }
} finally {
    Date.now = originalNow;
    if (originalZone === undefined) delete process.env.TZ;
    else process.env.TZ = originalZone;
}
const emptyAuditHtml = renderJobAuditTrail([]);
assert(emptyAuditHtml.includes('empty-state'), 'empty audit trail renders empty state');

const auditEntries = [
    { Action: 'JobScriptEdited', ActorId: 'user:admin', Timestamp: '2026-08-16T14:00:00Z', Detail: 'Script text updated' },
    { Action: 'ScheduleAttached', ActorId: 'user:ops', Timestamp: '2026-08-16T15:00:00Z', Detail: 'Attached nightly_utc' }
];
const auditHtml = renderJobAuditTrail(auditEntries);
assert(auditHtml.includes('JobScriptEdited'), 'renders action badge');
assert(auditHtml.includes('user:admin'), 'renders actor');
assert(auditHtml.includes('Attached nightly_utc'), 'renders detail text');

// ── 8. Calendar Timeline Rendering tests ──────────────────────────────────────
const calendarHtml = renderCalendarTimeline(sampleJobs, 7);
assert(calendarHtml.includes('orch-calendar-grid'), 'renders calendar grid container');
assert(calendarHtml.includes('Today'), 'renders Today badge on current day');

// ── 9. Run Waterfall & Fleet Telemetry Rendering tests ───────────────────────
assert(formatBytes(1536) === '1.50 KB', 'formats bytes cleanly');
const waterfallHtml = renderRunWaterfallHtml({
    runId: 42, jobName: 'daily_sales', status: 'Failed', completed: true,
    startTime: '2026-10-09T02:00:00Z', endTime: '2026-10-09T02:00:41Z',
    errorMessage: 'Timeout waiting for warehouse', rowsProcessed: 1200,
    scriptHashAtRunTime: 'sha256:abc', statementsTruncated: false,
    statements: [
        { statement: 'SELECT 1;', durationMs: 25, rowsProcessed: 1, failed: false },
        { statement: 'MERGE INTO target;', durationMs: 4000, rowsProcessed: 0, failed: true }
    ]
});
assert(waterfallHtml.includes('Timeout waiting for warehouse'), 'renders run error output');
assert(waterfallHtml.includes('MERGE INTO target;'), 'renders statement SQL in waterfall');
assert(waterfallHtml.includes('4,000 ms') || waterfallHtml.includes('4000 ms'), 'renders statement duration');

const { renderIncident } = await import('../../src/ETL-SQL.Portal/wwwroot/js/triage-ui.js');
const errors = 'Syntax Error at line 3, col 26Syntax Error at line 6: <bad>';
for (const html of [renderRunWaterfallHtml({ errorMessage: errors, rowsProcessed: 0, statements: [] }), renderIncident({ sampleError: errors })]) {
    assert(html.includes('col 26<br>Syntax Error at line 6: &lt;bad&gt;'), 'separates and escapes syntax errors');
}

const nodesHtml = renderFleetNodesHtml([{
    nodeId: 'orch-1:100', role: 'Orchestrator', isLive: true,
    firstSeenUtc: '2026-10-08T00:00:00Z', lastHeartbeatUtc: '2026-10-09T12:00:00Z', expiresAtUtc: '2026-10-09T12:00:30Z',
    machine: 'WIN-NODE-1', pid: 100, startedUtc: '2026-10-08T00:00:00Z',
    capacity: {
        workingSetBytes: 104857600, gcHeapBytes: 52428800, totalAvailableMemoryBytes: 8589934592,
        memoryLoadPercent: 42.5, processCpuPercent: 12.5, hostCpuPercent: 31.0, processorCount: 4,
        isOverloaded: false, stateDiskFreeBytes: 1073741824, spillDiskFreeBytes: 2147483648
    }
}]);
assert(nodesHtml.includes('orch-1:100') && nodesHtml.includes('WIN-NODE-1'), 'renders node heartbeat identity');
assert(nodesHtml.includes('12.5% / 31.0%'), 'renders CPU metrics');

const poolsHtml = renderSandboxPoolsHtml([{
    poolId: 'standard', capacity: 8, queuedCount: 1, activeCount: 2, retainedCount: 0, availableSlots: 6,
    openAdmissions: [{
        admissionId: 'adm-1', poolId: 'standard', tenantId: 'portal-host', state: 'Active', weight: 100,
        leaseOwner: 'orch-1:100', enqueuedUtc: '2026-10-09T11:58:00Z', leaseExpiresUtc: '2026-10-09T12:02:00Z'
    }]
}], true);
assert(poolsHtml.includes('Distributed Admission Ledger Active'), 'renders active ledger mode badge');
assert(poolsHtml.includes('2 / 8 occupied'), 'renders pool occupancy');
assert(poolsHtml.includes('adm-1'), 'renders open admission row');

// Job mutations must have explicit server confirmation, including when the HTTP status is 2xx.
const { createJobActionController, jobVersion, requireMutationStatus } = await import(
    pathToFileURL(path.resolve('src/ETL-SQL.Portal/wwwroot/js/orchestrator-job-actions.js')).href);
async function rejects(promise, message) {
    try { await promise; } catch (error) {
        assert(error.message.includes(message), `expected error containing ${message}`); return;
    }
    throw new Error(`FAIL: expected rejection containing ${message}`);
}
for (const value of [null, undefined, 0, -1, 1.5, '3', Infinity, Number.MAX_SAFE_INTEGER + 1]) {
    await rejects(Promise.resolve().then(() => jobVersion(value)), 'current job version');
}
assert(jobVersion(3) === 3, 'positive loaded version is retained');
await requireMutationStatus(new Response(null, { status: 204 }), 204);
await rejects(requireMutationStatus(new Response(null, { status: 202 }), 204), 'not confirmed');
await rejects(requireMutationStatus(new Response(JSON.stringify({ error: 'Denied.' }), { status: 403 }), 204), 'Denied.');
await rejects(requireMutationStatus(new Response(JSON.stringify(JSON.stringify({ error: 'Conflict.' })), { status: 409 }), 204), 'Conflict.');
await rejects(requireMutationStatus(new Response('untrusted HTML', { status: 503 }), 204), 'Unexpected response (503)');
await rejects(requireMutationStatus(new Response(JSON.stringify({ error: { password: 'never display' } }), { status: 500 }), 204), 'Unexpected response (500)');

const actionNotifications = [], writes = [], changes = [];
let complete;
const controller = createJobActionController({
    findTarget: name => ({ name, version: 3 }),
    setEnabled: (target, enabled, signal) => {
        writes.push({ target, enabled, signal }); return new Promise(resolve => { complete = resolve; });
    },
    deleteJob: async () => new Response(null, { status: 200 }),
    kill: async () => new Response(null, { status: 200 }),
    confirmDelete: async () => true,
    changed: async (action, target) => { changes.push({ action, target }); },
    notify: (message, failed) => actionNotifications.push({ message, failed })
});
const button = () => ({ dataset: { name: 'daily_sales', action: 'toggle', enabled: 'true' }, disabled: false, isConnected: true });
const first = controller.run(button());
await controller.run(button());
assert(writes.length === 1, 'replacement button cannot duplicate a pending job write');
complete(new Response(null, { status: 204 })); await first;
assert(changes.length === 1 && actionNotifications.length === 1 && !actionNotifications[0].failed, 'confirmed write refreshes once');
const disposed = controller.run(button());
controller.dispose();
assert(writes[1].signal.aborted, 'disposal cancels pending job requests');
complete(new Response(null, { status: 204 })); await disposed;
assert(changes.length === 1 && actionNotifications.length === 1, 'ignored cancellation cannot produce late feedback or refresh');
await controller.run(button());
assert(writes.length === 2, 'disposed controller cannot issue a new request');

console.log('ALL orchestrator-admin-ui and job-action unit tests passed successfully.');
