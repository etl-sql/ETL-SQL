import { escHtml } from './orchestrator-admin-ui.js';

export interface DispatchHoldRow {
  holdId?: string;
  jobId?: string;
  occurrenceId?: string;
  reason?: string;
  state?: string;
}

export interface HeldDeliveryRow {
  consumerId?: string;
  completionId?: string;
  jobId?: string;
  occurrenceId?: string;
  deliveryState?: string;
  completionStatus?: string;
}

export interface DispatchPanelState {
  enabled: boolean;
  disabledCode?: string;
  holds: DispatchHoldRow[];
  heldDeliveries: HeldDeliveryRow[];
}

export function renderDispatchInactiveBanner(code = 'DURABLE_DISPATCH_DISABLED'): string {
  return `<div class="notice-banner" data-dispatch-state="inactive">
    <strong>Durable dispatch is inactive.</strong>
    <span>${escHtml(code)} — operator hold and delivery reconciliation controls remain disabled until activation is authorized.</span>
  </div>`;
}

export function renderDispatchHoldsTable(holds: DispatchHoldRow[]): string {
  if (!holds.length) {
    return `<div class="empty-state">No open dispatch holds.</div>`;
  }
  return `<table class="data-table" data-dispatch-table="holds">
    <thead><tr>
      <th>Hold ID</th><th>Job</th><th>Occurrence</th><th>Reason</th><th>State</th><th>Actions</th>
    </tr></thead>
    <tbody>
      ${holds.map(h => `<tr>
        <td><code>${escHtml(h.holdId ?? '')}</code></td>
        <td>${escHtml(h.jobId ?? '—')}</td>
        <td><code>${escHtml(h.occurrenceId ?? '—')}</code></td>
        <td>${escHtml(h.reason ?? '—')}</td>
        <td>${escHtml(h.state ?? 'Held')}</td>
        <td>
          <button class="btn btn-sm btn-outline" data-action="dispatch-settle-hold" data-hold-id="${escHtml(h.holdId ?? '')}">Settle</button>
          <button class="btn btn-sm btn-outline" data-action="dispatch-attest-hold" data-hold-id="${escHtml(h.holdId ?? '')}">Attest</button>
          <button class="btn btn-sm btn-outline" data-action="dispatch-release-hold" data-hold-id="${escHtml(h.holdId ?? '')}" data-job-id="${escHtml(h.jobId ?? '')}">Release</button>
        </td>
      </tr>`).join('')}
    </tbody>
  </table>`;
}

export function renderHeldDeliveriesTable(deliveries: HeldDeliveryRow[]): string {
  if (!deliveries.length) {
    return `<div class="empty-state">No held completion deliveries.</div>`;
  }
  return `<table class="data-table" data-dispatch-table="held-deliveries">
    <thead><tr>
      <th>Consumer</th><th>Completion ID</th><th>Job</th><th>Status</th><th>Delivery State</th><th>Actions</th>
    </tr></thead>
    <tbody>
      ${deliveries.map(d => `<tr>
        <td>${escHtml(d.consumerId ?? '')}</td>
        <td><code>${escHtml(d.completionId ?? '')}</code></td>
        <td>${escHtml(d.jobId ?? '—')}</td>
        <td>${escHtml(d.completionStatus ?? '—')}</td>
        <td>${escHtml(d.deliveryState ?? 'Uncertain')}</td>
        <td>
          <button class="btn btn-sm btn-outline" data-action="dispatch-settle-delivery" data-consumer-id="${escHtml(d.consumerId ?? '')}" data-completion-id="${escHtml(d.completionId ?? '')}">Settle</button>
          <button class="btn btn-sm btn-outline" data-action="dispatch-attest-sender-lost" data-consumer-id="${escHtml(d.consumerId ?? '')}" data-completion-id="${escHtml(d.completionId ?? '')}">Attest Lost</button>
        </td>
      </tr>`).join('')}
    </tbody>
  </table>`;
}

export function renderDispatchOperatorPanel(state: DispatchPanelState): string {
  if (!state.enabled) {
    return renderDispatchInactiveBanner(state.disabledCode);
  }
  return `<section class="dispatch-operator-panel" data-dispatch-state="active">
    <h3>Dispatch Holds</h3>
    ${renderDispatchHoldsTable(state.holds)}
    <h3>Held Completion Deliveries</h3>
    ${renderHeldDeliveriesTable(state.heldDeliveries)}
  </section>`;
}
