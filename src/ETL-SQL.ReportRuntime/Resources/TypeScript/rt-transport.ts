/**
 * Copyright 2026 Charles Clemens and ETL-SQL contributors
 * Licensed under the Apache License, Version 2.0.
 *
 * Network transport and VS Code messages.
 */
import { isOfflineSnapshot, recordParametersOffline, savedViewsBase } from './rt-views.js';
import { getActivePageName, getDrillInFlight, isActivePagePaginated, setDrillInFlight } from './rt-actions.js';
import { apiBase, feedback, getLastManifest, pendingParameters, vscode } from './rt-state.js';
import { renderManifest } from './report-runtime.js';
import { updateStagedUI } from './rt-chrome.js';

// ── Portal saved views: per-user CRUD over the shared resolved-state envelope ───────────────
// Every write sends the envelope; the server stamps the script hash it was captured against so a
// later republish of the report surfaces as a drift warning instead of a silently partial view.

export async function savedViewsRequest(path?: string, init?: RequestInit): Promise<unknown> {
    const base = savedViewsBase();
    if (!base) return null;
    try {
        const res = await fetch(base + (path || ''), init);
        if (!res.ok) return null;
        if (res.status === 204) return true;
        return await res.json();
    } catch (e: unknown) {
        console.warn('Saved-view request failed:', (e as { message?: string })?.message);
        return null;
    }
}

export function postDrillIn(visualName: string, clickedValue: unknown): void {
    if (getDrillInFlight()) return;
    setDrillInFlight(true);
    if (vscode) {
        setDrillInFlight(false);
        vscode.postMessage({ type: 'drillIn', visualName, clickedValue });
        return;
    }
    fetch(apiBase + '/drill', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ visualName, direction: 'IN', clickedValue })
    }).then(r => r.ok ? r.json() : null).then(m => {
        setDrillInFlight(false);
        if (m) renderManifest(m);
    }).catch(() => { setDrillInFlight(false); });
}

export function postDrillUp(visualName: string, targetDepth: number): void {
    if (vscode) {
        vscode.postMessage({ type: 'drillUp', visualName, targetDepth });
        return;
    }
    fetch(apiBase + '/drill', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ visualName, direction: 'UP', targetDepth })
    }).then(r => r.ok ? r.json() : null).then(m => { if (m) renderManifest(m); });
}

// Batch-update multiple parameters in a single server round-trip.
export async function postParameters(params: Record<string, unknown>, isInteraction: boolean = false, stage: boolean | null = null, sourceVisual: string | null = null): Promise<unknown> {
    const shouldStage = stage === null
        ? (!isInteraction && isActivePagePaginated())
        : Boolean(stage);
    if (shouldStage && !isInteraction) {
        // Paginated pages stage prompt changes until APPLY_PARAMETERS.
        // Dashboard pages post immediately.
        Object.assign(pendingParameters, params);
        updateStagedUI();
        return null;
    }
    return _postParametersInternal(params, isInteraction, getActivePageName(), sourceVisual);
}

function restoreParameters(conflict: boolean): null {
    const manifest = getLastManifest();
    if (manifest) renderManifest(manifest);
    const message = conflict
        ? 'This selection conflicts with a dependent filter. Clear that filter and try again.'
        : 'Could not update the report. Please try again.';
    if (feedback) feedback.notify(message, { title: 'Selection not applied', tone: 'error' });
    else if (document.getElementById('root')) {
        const alert = document.createElement('div');
        alert.setAttribute('role', 'alert');
        alert.textContent = message;
        document.getElementById('root')!.prepend(alert);
    }
    return null;
}

export async function _postParametersInternal(params: Record<string, unknown>, isInteraction: boolean = false, pageName: string | null = null, sourceVisual: string | null = null): Promise<unknown> {
    // Convert dictionary to required List<ParameterUpdateRequest> format
    const paramList = Object.entries(params).map(([name, value]) => ({
        name: name,
        value: String(value ?? '')
    }));

    // Offline snapshot: the manifest in memory is the entire report, so every consumer of this
    // function is answered from it rather than from an API that is not there. Detail popovers
    // are the reason this matters — they refresh through here on every open, so without this
    // branch a popover in a snapshot viewer showed "could not be loaded" and the offline claim
    // in the tooltip documentation was false. An interaction (`@hover_value`) is transient and
    // must not be written into the report's parameter state.
    if (isOfflineSnapshot()) {
        if (!isInteraction) recordParametersOffline(params);
        return getLastManifest();
    }

    if (vscode) {
        vscode.postMessage({
            type: 'refreshReport',
            parameters: params, // VS Code extension handles the dictionary
            isInteraction: isInteraction,
            pageName: pageName,
            sourceVisual: sourceVisual
        });
        return null;
    }

    try {
        const res = await fetch(apiBase + '/parameters', {
            method:  'POST',
            headers: { 'Content-Type': 'application/json' },
            body:    JSON.stringify({
                params: paramList,
                isInteraction: isInteraction,
                pageName: pageName,
                // Gates EMIT_FILTER: the server narrows the receivers to the source's TARGETS.
                sourceVisual: sourceVisual
            })
        });
        if (!res.ok) return isInteraction ? null : restoreParameters(res.status === 409);
        return await res.json();
    } catch {
        return isInteraction ? null : restoreParameters(false);
    }
}

export async function postRunScript(scriptPath: string, parameters: unknown): Promise<{ message?: string } | unknown> {
    try {
        const res = await fetch(apiBase + '/run-script', {
            method:  'POST',
            headers: { 'Content-Type': 'application/json' },
            body:    JSON.stringify({ scriptPath, parameters })
        });
        if (!res.ok) return { message: `Server error: ${res.status}` };
        return await res.json();
    } catch (e: unknown) {
        return { message: `Request failed: ${(e as { message?: string })?.message}` };
    }
}

export async function postRefreshVisuals(visuals: unknown[]): Promise<unknown> {
    try {
        const res = await fetch(apiBase + '/refresh-visuals', {
            method:  'POST',
            headers: { 'Content-Type': 'application/json' },
            body:    JSON.stringify({ visuals })
        });
        if (!res.ok) {
            console.error('Visual refresh failed:', res.status, await res.text());
            return null;
        }
        return await res.json();
    } catch (e: unknown) {
        console.error('Visual refresh request failed:', e);
        return null;
    }
}
