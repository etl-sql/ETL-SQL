/**
 * Copyright 2026 Charles Clemens and ETL-SQL contributors
 * Licensed under the Apache License, Version 2.0.
 *
 * Pages, containers, tabs, accordions, and physical layouts.
 */
import { actionsFor, evaluateExpressionAgainstParameters } from './rt-actions.js';
import { _uiStates, getBaselineManifest, getRefreshTimers, isInteractive, parameters, vscode } from './rt-state.js';
import { postParameters, postRefreshVisuals } from './rt-transport.js';
import { renderManifest } from './report-runtime.js';
import { escHtml, getOption, getParam, getStyle, isOn, renderInlineMarkdown, safeImageSrc, safeUrl, toCssLength, toPixels } from './rt-util.js';
import { applyDesignTokens } from './rt-theme.js';
import { renderVisual, resizeChartsIn } from './rt-visual.js';
import { renderButton } from './rt-controls-input.js';

type LayoutRows = unknown[][];
type LayoutValueMap = Record<string, string>;

interface LayoutAction {
    trigger?: string;
    type?: string;
    parameterName?: string;
    value?: unknown;
    [key: string]: unknown;
}

interface LayoutVisual {
    printLayout?: { excludeFromPrint?: boolean };
    name: string;
    id?: string;
    title?: string;
    visualType?: string;
    options?: Record<string, string>;
    styles?: Record<string, unknown>;
    columns?: string[];
    rows?: LayoutRows;
    [key: string]: unknown;
}

interface PhysicalVisual {
    topOffset: number;
    height: number;
    visual?: LayoutVisual;
    startRowIndex?: number;
    endRowIndex?: number;
}

interface PhysicalPage {
    layout?: {
        customWidth?: number;
        customHeight?: number;
        orientation?: string;
        units?: string;
        marginTop?: number;
        marginRight?: number;
        marginBottom?: number;
        marginLeft?: number;
    };
    visuals?: PhysicalVisual[];
}

interface LayoutDetail {
    icon?: string;
    badge?: string;
    [key: string]: unknown;
}

interface LayoutContainer {
    name: string;
    title?: string;
    containerType?: string;
    options?: Record<string, string>;
    styles?: Record<string, unknown>;
    slotMap?: LayoutValueMap;
    slotDetails?: Record<string, LayoutDetail>;
    isCollapsible?: boolean;
    isPinnable?: boolean;
    titleIsMarkdown?: boolean;
    icon?: string;
    refresh?: number;
    structure?: string;
    physicalPages?: PhysicalPage[];
    [key: string]: unknown;
}

interface LayoutPage {
    name: string;
    mode?: string;
    isHidden?: boolean;
    visibleExpression?: string;
    actions?: LayoutAction[];
    options?: Record<string, string>;
    styles?: Record<string, unknown>;
    structure?: string;
    slotMap?: LayoutValueMap;
    mobileLayout?: { breakpoint?: unknown; structure?: string; slotMap?: LayoutValueMap };
    physicalPages?: PhysicalPage[];
    [key: string]: unknown;
}

interface LayoutButton { name: string; [key: string]: unknown }

interface LayoutManifest {
    theme?: string;
    styles?: Record<string, unknown>;
    pages?: LayoutPage[];
    visuals?: LayoutVisual[];
    containers?: LayoutContainer[];
    buttons?: LayoutButton[];
    customThemes?: Array<{ name?: string; designTokens?: Record<string, string> }>;
    [key: string]: unknown;
}

export function isPageVisible(page: LayoutPage | null | undefined, params?: Record<string, unknown> | null): boolean {
    if (!page) return false;
    if (page.isHidden) return false;
    if (page.visibleExpression) {
        return evaluateExpressionAgainstParameters(page.visibleExpression, params || parameters);
    }
    return true;
}

export function executePageOnLoad(page: LayoutPage | null | undefined): void {
    if (!page || !page.actions) return;
    page.actions.forEach(action => {
        const trigger = (action.trigger || 'ON_LOAD').toUpperCase();
        if (trigger === 'ON_LOAD') {
            if (action.type === 'SET_PARAMETER' && action.parameterName) {
                if (action.value !== undefined && action.value !== null) {
                    // `setParameter` does not exist. An ON_LOAD SET_PARAMETER action threw
                    // here instead of applying, so a page that sets its own parameter on load
                    // rendered with the old value. This is the same call the drill-down and
                    // SET_PARAMETER action branches make.
                    postParameters({ [action.parameterName]: String(action.value ?? '') })
                        .then(m => { if (m) renderManifest(m); });
                }
            }
        }
    });
}

// PAGE OPTIONS reached the manifest but nothing ever read them, so every option below was
// parsed, serialized, asserted in a test, and then silently dropped before it reached a pixel.
function applyPageOptions(pageDiv: HTMLElement, contentDiv: HTMLElement, page: LayoutPage): void {
    const opts = page.options;
    if (!opts) return;

    const backgroundImage = getOption(opts, 'BACKGROUND_IMAGE');
    if (backgroundImage) {
        const raw = String(backgroundImage).trim();
        // Authors may write either a bare URL/path or the CSS url(...) form. Extract any url(...)
        // wrapper and validate the inner URL through safeImageSrc before emitting CSS.
        const urlMatch = /^url\(\s*(?:"([^"]*)"|'([^']*)'|([^)\s"'\\]+))\s*\)$/i.exec(raw);
        const candidate = urlMatch ? (urlMatch[1] ?? urlMatch[2] ?? urlMatch[3]) : /^url\(/i.test(raw) ? '' : raw;
        const safe = safeImageSrc(candidate);
        if (safe && safe !== '#') {
            const cssUrl = safe.replace(/["\\]/g, '\\$&').replace(/\r/g, '\\d ').replace(/\n/g, '\\a ').replace(/\f/g, '\\c ');
            pageDiv.style.backgroundImage = `url("${cssUrl}")`;
            pageDiv.style.backgroundRepeat = 'no-repeat';
            pageDiv.style.backgroundPosition = 'center';
            pageDiv.style.backgroundSize = (getOption(opts, 'BACKGROUND_SIZE') as string || 'cover').toLowerCase();
        }
    }

    const overflow = getOption(opts, 'OVERFLOW');
    if (overflow) pageDiv.style.overflow = String(overflow).toLowerCase();

    const maxWidth = toCssLength(getOption(opts, 'MAX_WIDTH'));
    if (maxWidth) contentDiv.style.maxWidth = maxWidth;

    if ((getOption(opts, 'ALIGN_CONTENT') as string || '').toUpperCase() === 'CENTER') {
        contentDiv.style.marginLeft = 'auto';
        contentDiv.style.marginRight = 'auto';
    }

    if (pageDiv.dataset) {
        const fitMinHeight = toPixels(getOption(opts, 'MIN_HEIGHT'));
        if (fitMinHeight > 0) pageDiv.dataset.fitMinHeight = String(fitMinHeight);
        else delete pageDiv.dataset.fitMinHeight;

        const rowWeights = getOption(opts, 'ROW_WEIGHTS');
        if (rowWeights != null && String(rowWeights).trim()) {
            pageDiv.dataset.fitRowWeights = String(rowWeights).trim();
        } else {
            delete pageDiv.dataset.fitRowWeights;
        }
    }

    applyPageFit(pageDiv, contentDiv, getOption(opts, 'FIT'));
}

// A fit page never grows taller than the viewport. Rows that hold short content (KPI strips,
// slicers) keep their natural height and the remaining rows share what is left, so charts and
// tables fill the screen and a long table scrolls inside its own tile.
const FIT_MIN_HEIGHT_PX = 520;
const FIT_COMPACT_ROW_PX = 260;
const fitPageDisposers = new Map<HTMLElement, () => void>();

export function disposePageFit(): void {
    for (const dispose of fitPageDisposers.values()) dispose();
    fitPageDisposers.clear();
}

export function normalizePageFit(value: unknown): 'SCREEN' | 'NONE' {
    return String(value ?? '').trim().toUpperCase() === 'SCREEN' ? 'SCREEN' : 'NONE';
}

function parseRowWeights(raw: string | undefined, expectedRows: number): string[] | null {
    if (!raw || expectedRows < 1) return null;
    const cleaned = raw.trim().replace(/^\(/, '').replace(/\)$/, '');
    const tokens = cleaned.split(/[\s,]+/).filter(Boolean);
    if (tokens.length !== expectedRows) return null;
    const tracks: string[] = [];
    for (const token of tokens) {
        const lower = token.toLowerCase();
        if (lower === 'auto') {
            tracks.push('auto');
            continue;
        }
        const num = Number.parseFloat(lower.replace(/fr$/, ''));
        if (!Number.isFinite(num) || num <= 0) return null;
        tracks.push(`minmax(0, ${num}fr)`);
    }
    return tracks;
}

export function syncGridCollapsedColumns(contentDiv: HTMLElement): void {
    const areaRows = (contentDiv.style.gridTemplateAreas.match(/"[^"]*"/g) || [])
        .map(row => row.replace(/"/g, '').trim().split(/\s+/));
    if (areaRows.length < 1) return;
    const maxCols = Math.max(...areaRows.map(r => r.length));
    if (maxCols < 1) return;

    const items = Array.from(contentDiv.children) as HTMLElement[];
    // Track how many columns each named area spans so a full-width header/table spanning all
    // columns does not prevent a single-column sidebar from collapsing horizontally.
    const areaColCounts = new Map<string, number>();
    for (const row of areaRows) {
        const seenInRow = new Map<string, number>();
        for (const name of row) {
            if (name && name !== '.') seenInRow.set(name, (seenInRow.get(name) || 0) + 1);
        }
        for (const [name, count] of seenInRow) {
            areaColCounts.set(name, Math.max(areaColCounts.get(name) || 0, count));
        }
    }

    const colTracks: string[] = [];
    let anyCollapsed = false;
    for (let c = 0; c < maxCols; c++) {
        const colAreas = new Set<string>();
        for (const row of areaRows) {
            const name = row[c];
            if (name && name !== '.') colAreas.add(name);
        }
        const allCells = items.filter(el => colAreas.has(el.style.gridArea));
        const localCells = allCells.filter(el => (areaColCounts.get(el.style.gridArea) || 1) === 1);
        const cells = localCells.length > 0 ? localCells : allCells;
        const colCollapsed = cells.length > 0 && cells.every(el =>
            Boolean(el.classList?.contains('visual-collapsed-horizontal')
                || el.querySelector('.visual-card.visual-collapsed-horizontal')));
        if (colCollapsed) anyCollapsed = true;
        colTracks.push(colCollapsed ? 'auto' : 'minmax(0, 1fr)');
    }

    const nextCols = anyCollapsed ? colTracks.join(' ') : `repeat(${maxCols}, 1fr)`;
    if (contentDiv.style.gridTemplateColumns !== nextCols) {
        contentDiv.style.gridTemplateColumns = nextCols;
        requestAnimationFrame(() => resizeChartsIn(contentDiv));
    }
}

export function updatePageFit(pageDiv: HTMLElement, contentDiv: HTMLElement): void {
    if (pageDiv.dataset.fit !== 'SCREEN') return;
    const phone = typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 768px)').matches;
    if (phone || !pageDiv.classList.contains('active') || pageDiv.style.display === 'none') {
        if (pageDiv.style.height) pageDiv.style.height = '';
        return;
    }

    const rows = (contentDiv.style.gridTemplateAreas.match(/"[^"]*"/g) || []).length;
    if (rows < 1) return;

    syncGridCollapsedColumns(contentDiv);

    const items = Array.from(contentDiv.children) as HTMLElement[];
    const areaRows = (contentDiv.style.gridTemplateAreas.match(/"[^"]*"/g) || [])
        .map(row => row.replace(/"/g, '').trim().split(/\s+/));
    // Track how many rows each named area spans so a multi-row sidebar/chart does not misclassify
    // an unrelated row that shares a column with it.
    const areaRowCounts = new Map<string, number>();
    for (const row of areaRows) {
        for (const name of new Set(row)) {
            if (name && name !== '.') areaRowCounts.set(name, (areaRowCounts.get(name) || 0) + 1);
        }
    }
    const rowKinds = areaRows.map(rowAreas => {
        const allCells = items.filter(el => rowAreas.includes(el.style.gridArea));
        const localCells = allCells.filter(el => (areaRowCounts.get(el.style.gridArea) || 1) === 1);
        const cells = localCells.length > 0 ? localCells : allCells;
        const isCollapsed = cells.length > 0 && cells.every(el =>
            Boolean((el.classList?.contains('visual-collapsed') && !el.classList?.contains('visual-collapsed-horizontal'))
                || el.querySelector('.visual-card.visual-collapsed:not(.visual-collapsed-horizontal)')));
        return {
            hasChart: cells.some(el => el.querySelector('.chart-wrapper, canvas')),
            hasTable: cells.some(el => el.querySelector('table, .tabulator')),
            isCollapsed,
        };
    });

    // Document offset, not viewport offset: the page may already be scrolled when this runs.
    const top = pageDiv.getBoundingClientRect().top + (window.scrollY || 0);
    const authoredMin = Number(pageDiv.dataset.fitMinHeight);
    let minHeight: number;
    if (authoredMin > 0) {
        minHeight = authoredMin;
    } else {
        const rowBudget = rowKinds.reduce((sum, kind) => {
            if (kind.isCollapsed) return sum + 40;
            if (kind.hasChart) return sum + 200;
            if (kind.hasTable) return sum + 190;
            return sum + 90;
        }, Math.max(0, rows - 1) * 12);
        minHeight = Math.max(FIT_MIN_HEIGHT_PX, rowBudget);
    }
    const available = Math.max(minHeight, Math.floor(window.innerHeight - top - 16));
    const height = `${available}px`;
    if (pageDiv.style.height !== height) pageDiv.style.height = height;

    const explicitTracks = parseRowWeights(pageDiv.dataset.fitRowWeights, rows);
    if (explicitTracks) {
        const tracks = explicitTracks.map((track, index) =>
            rowKinds[index]?.isCollapsed ? 'auto' : track
        ).join(' ');
        if (contentDiv.style.gridTemplateRows !== tracks) {
            contentDiv.style.gridTemplateRows = tracks;
            requestAnimationFrame(() => resizeChartsIn(pageDiv));
        }
        return;
    }

    // Measure natural row heights with every row on `auto`, then hand the flexible rows to fr.
    // `start` keeps `auto` tracks at content height; stretched tracks would all measure tall.
    contentDiv.style.alignContent = 'start';
    contentDiv.style.gridTemplateRows = `repeat(${rows}, auto)`;
    const heights = measureGridRows(contentDiv, rows);
    contentDiv.style.alignContent = '';
    // Charts take twice the share of a table row; short rows without a chart or table (KPI strips,
    // slicers, text) keep their natural height so their content is never clipped.
    const tracks = heights.map((h, index) => {
        const kind = rowKinds[index];
        if (kind?.isCollapsed) return 'auto';
        if (kind?.hasChart) return 'minmax(0, 2fr)';
        if (kind?.hasTable) return 'minmax(0, 1fr)';
        return h > 0 && h <= FIT_COMPACT_ROW_PX ? 'auto' : 'minmax(0, 1fr)';
    }).join(' ');
    if (contentDiv.style.gridTemplateRows !== tracks) {
        contentDiv.style.gridTemplateRows = tracks;
        // Charts size themselves at render; the tiles just changed size, so ask them to redraw.
        requestAnimationFrame(() => resizeChartsIn(pageDiv));
    }
}

function measureGridRows(contentDiv: HTMLElement, rows: number): number[] {
    const computed = getComputedStyle(contentDiv).gridTemplateRows.split(' ').map(parseFloat);
    return computed.length === rows ? computed.map(h => (Number.isFinite(h) ? h : 0)) : new Array(rows).fill(0);
}

function applyPageFit(pageDiv: HTMLElement, contentDiv: HTMLElement, value: unknown): void {
    const mode = normalizePageFit(value);
    if (mode === 'NONE') return;
    pageDiv.dataset.fit = mode;
    if (typeof MutationObserver === 'undefined') return;
    if (fitPageDisposers.has(pageDiv)) return;

    const refit = () => {
        const grid = (pageDiv.querySelector('.page-grid') as HTMLElement | null) || contentDiv;
        updatePageFit(pageDiv, grid);
    };
    // Activation toggles the `active` class; a page cannot be measured while it is display:none.
    // The runtime also toggles inline display, and it adds active while the page is still in a
    // detached fragment, so both are watched and the measurement waits for layout.
    let rafId = 0;
    let settleTimer: ReturnType<typeof setTimeout> | null = null;
    const schedule = () => {
        if (rafId) cancelAnimationFrame(rafId);
        rafId = requestAnimationFrame(() => {
            rafId = 0;
            refit();
        });
        if (settleTimer) clearTimeout(settleTimer);
        settleTimer = setTimeout(() => {
            settleTimer = null;
            refit();
        }, 350);
    };
    const activationObserver = new MutationObserver(schedule);
    activationObserver.observe(pageDiv, { attributes: true, attributeFilter: ['class', 'style'] });
    const sizeObserver = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(schedule);
    sizeObserver?.observe(pageDiv);
    pageDiv.addEventListener('etlsql:fit-reflow', schedule);
    window.addEventListener('resize', schedule);

    fitPageDisposers.set(pageDiv, () => {
        activationObserver.disconnect();
        sizeObserver?.disconnect();
        pageDiv.removeEventListener('etlsql:fit-reflow', schedule);
        window.removeEventListener('resize', schedule);
        if (rafId) cancelAnimationFrame(rafId);
        if (settleTimer !== null) clearTimeout(settleTimer);
    });
}

export function renderPage(manifest: LayoutManifest, page: LayoutPage, pageSections: Record<string, HTMLElement>, pageTheme: string | null): HTMLElement {
    const div = document.createElement('div');
    div.className = 'page';
    if (page.name) div.id = 'page-' + page.name.toLowerCase();
    div.dataset.pageName = page.name || '';
    div.dataset.pageMode = (page.mode || 'DASHBOARD').toUpperCase();
    applyDesignTokens(div, page, true, manifest);

    const content = document.createElement('div');
    content.className = 'page-grid';
    div.appendChild(content);
    applyPageOptions(div, content, page);

    pageSections[page.name] = div;

    if (page.mode === 'PAGINATED' && page.physicalPages && page.physicalPages.length > 0) {
        renderPhysicalPages(content, page, manifest, pageTheme);
    } else {
        renderResponsiveLayout(content, page, manifest, pageTheme);
    }

    return div;
}

// MOBILE_LAYOUT is an alternate structure, not a style: below the breakpoint the page is laid
// out from the mobile structure and slot map instead of the desktop pair. Crossing the
// breakpoint re-renders, because the two layouts place different visuals in different slots.
function renderResponsiveLayout(content: HTMLElement, page: LayoutPage, manifest: LayoutManifest, pageTheme: string | null): void {
    const mobile = page.mobileLayout;
    const breakpoint = mobile ? toPixels(mobile.breakpoint) : 0;
    if (!mobile || !mobile.structure || breakpoint <= 0) {
        renderLayout(content, page, manifest, pageTheme);
        return;
    }

    const query = window.matchMedia(`(max-width: ${breakpoint}px)`);
    const draw = () => {
        const layoutDef = query.matches
            ? { structure: mobile.structure, slotMap: mobile.slotMap || page.slotMap }
            : page;
        content.dataset.activeLayout = query.matches ? 'MOBILE' : 'DEFAULT';
        content.replaceChildren();
        content.removeAttribute('style');
        content.className = 'page-grid';
        applyPageOptions(content.parentElement!, content, page);
        renderLayout(content, layoutDef, manifest, pageTheme);
    };

    draw();
    const onChange = () => draw();
    if (typeof query.addEventListener === 'function') {
        query.addEventListener('change', onChange);
        _responsiveMediaCleanups.push(() => query.removeEventListener('change', onChange));
    } else if (typeof query.addListener === 'function') {
        query.addListener(onChange);
        _responsiveMediaCleanups.push(() => query.removeListener(onChange));
    }
}

const _responsiveMediaCleanups: Array<() => void> = [];

export function disposeResponsiveMediaListeners(): void {
    while (_responsiveMediaCleanups.length > 0) {
        const cleanup = _responsiveMediaCleanups.pop();
        cleanup?.();
    }
}

/**
 * The part of a TABLE that falls on one physical page, rows `start` to `end` inclusive. Every
 * row-indexed array is cut with the rows, and micro-chart row indexes are rebased onto the slice:
 * cutting only `rows` gave page 2 the first page's row colours, detail keys and sparklines.
 */
function sliceTableVisualRows(visual: LayoutVisual, start: number, end: number): LayoutVisual {
    const sliced = JSON.parse(JSON.stringify(visual)) as LayoutVisual;
    for (const key of ['rows', 'rowStyles', 'rowFontStyles', 'rowDetailKeys'] as const) {
        const values = sliced[key];
        if (Array.isArray(values)) sliced[key] = values.slice(start, end + 1);
    }
    if (Array.isArray(sliced.microCharts)) {
        sliced.microCharts = (sliced.microCharts as Array<{ rowIndex?: unknown }>)
            .filter(micro => typeof micro.rowIndex !== 'number' || (micro.rowIndex >= start && micro.rowIndex <= end))
            .map(micro => typeof micro.rowIndex === 'number' ? { ...micro, rowIndex: micro.rowIndex - start } : micro);
    }
    return sliced;
}

function renderPhysicalPages(container: HTMLElement, pageDef: LayoutPage, manifest: LayoutManifest, pageTheme: string | null): void {
    container.style.display = 'flex';
    container.style.flexDirection = 'column';
    container.style.alignItems = 'center';
    container.style.gap = '20px';
    container.style.padding = '20px';
    container.style.backgroundColor = '#f0f0f0';

    if (isInteractive) {
        const prompts = document.createElement('div');
        prompts.className = 'paginated-prompts';
        const names = new Set(Object.values(pageDef.slotMap || {}).filter(Boolean).map(name => name.toLowerCase()));
        for (const name of names) {
            const button = manifest.buttons?.find(item => item.name.toLowerCase() === name);
            const visual = manifest.visuals?.find(item => item.name.toLowerCase() === name);
            if (!button && !visual?.printLayout?.excludeFromPrint) continue;
            const wrapper = document.createElement('div');
            if (button) renderButton(wrapper, button);
            else if (visual) renderVisual(wrapper, visual, pageTheme, manifest);
            prompts.appendChild(wrapper);
        }
        if (prompts.childElementCount) container.appendChild(prompts);
    }

    pageDef.physicalPages!.forEach(pPage => {
        const sheet = document.createElement('div');
        sheet.className = 'physical-page-sheet';
        applyDesignTokens(sheet, pageDef, true, manifest);
        
        const layout = pPage.layout || {};
        const width = layout.customWidth || (layout.orientation === 'Landscape' ? 11.0 : 8.5);
        const height = layout.customHeight || (layout.orientation === 'Landscape' ? 8.5 : 11.0);
        const unit = layout.units || 'in';

        sheet.style.width = width + unit;
        sheet.style.height = height + unit;
        sheet.style.backgroundColor = 'white';
        sheet.style.boxShadow = '0 4px 8px rgba(0,0,0,0.1)';
        sheet.style.position = 'relative';
        sheet.style.overflow = 'hidden';

        const marginT = (layout.marginTop ?? 1.0) + unit;
        const marginR = (layout.marginRight ?? 1.0) + unit;
        const marginB = (layout.marginBottom ?? 1.0) + unit;
        const marginL = (layout.marginLeft ?? 1.0) + unit;

        const printArea = document.createElement('div');
        printArea.style.position = 'absolute';
        printArea.style.top = marginT;
        printArea.style.right = marginR;
        printArea.style.bottom = marginB;
        printArea.style.left = marginL;

        (pPage.visuals || []).forEach(pv => {
            const wrapper = document.createElement('div');
            wrapper.style.position = 'absolute';
            wrapper.style.top = pv.topOffset + unit;
            wrapper.style.left = '0';
            wrapper.style.right = '0';
            wrapper.style.height = pv.height + unit;
            
            if (pv.visual) {
                let visToRender = pv.visual;
                if (pv.startRowIndex !== undefined && pv.endRowIndex !== undefined && visToRender.visualType === 'TABLE') {
                    visToRender = sliceTableVisualRows(pv.visual, pv.startRowIndex, pv.endRowIndex);
                }
                renderVisual(wrapper, visToRender, pageTheme, manifest);
            }
            printArea.appendChild(wrapper);
        });

        sheet.appendChild(printArea);
        container.appendChild(sheet);
    });
}

export function renderContainer(container: HTMLElement, containerDef: LayoutContainer, manifest: LayoutManifest, pageTheme: string | null): void {
    const containerTypeName = (containerDef.containerType || '').toUpperCase();
    if (containerTypeName === 'MODAL') {
        return; // Modal dialogs are rendered on-demand via SHOW_MODAL
    }
    if (containerTypeName === 'TABS') {
        renderTabsContainer(container, containerDef, manifest, pageTheme);
        return;
    }
    if (containerTypeName === 'ACCORDION') {
        renderAccordionContainer(container, containerDef, manifest, pageTheme);
        return;
    }

    const div = document.createElement('div');
    const isScroll = containerTypeName === 'SCROLL';
    const isLayer  = containerTypeName === 'LAYER';
    div.className = isScroll ? 'container-scroll' : isLayer ? 'container-layer' : 'container-box';

    // LAYER: stack children as absolutely-positioned overlapping panels
    if (isLayer) {
        div.setAttribute('data-name', containerDef.name);
        applyDesignTokens(div, containerDef, false, manifest);
        const height = (containerDef.styles || {})['HEIGHT'] || (containerDef.styles || {})['height'];
        if (height) div.style.height = height as string;
        const slotMap = containerDef.slotMap || {};
        const uniqueItems = [...new Set(Object.values(slotMap))];
        uniqueItems.forEach((item, i) => {
            const wrapper = document.createElement('div');
            wrapper.className = 'layer-slot';
            wrapper.style.zIndex = String(i + 1);
            const visual = (manifest.visuals || []).find(v => v.name.toLowerCase() === item.toLowerCase());
            if (visual) {
                renderVisual(wrapper, visual, pageTheme, manifest);
            } else {
                const nested = (manifest.containers || []).find(c => c.name.toLowerCase() === item.toLowerCase());
                if (nested) renderContainer(wrapper, nested, manifest, pageTheme);
            }
            div.appendChild(wrapper);
        });
        container.appendChild(div);
        setTimeout(() => resizeChartsIn(div), 50);
        return;
    }
    div.setAttribute('data-name', containerDef.name);
    applyDesignTokens(div, containerDef, false, manifest);

    const tag = getOption(containerDef.options, 'TAG') || getStyle(containerDef.styles, 'TAG');
    if (tag) div.setAttribute('data-tag', tag as string);
    const styles = containerDef.styles || {};
    const opts = containerDef.options || {};
    const containerTheme = getStyle(styles, 'THEME') as string | null | undefined || pageTheme;

    const collapsibleOpt = getOption(opts, 'COLLAPSIBLE');
    const isCollapsible = containerDef.isCollapsible || isOn(collapsibleOpt);
    const defaultState = (getOption(opts, 'DEFAULT') as string || 'OPEN').toUpperCase();

    if (containerDef.refresh && containerDef.refresh > 0) {
        const rId = setInterval(() => {
            const visualNames: string[] = [];
            const slotMap = containerDef.slotMap || {};
            Object.values(slotMap).forEach(target => {
                const v = (manifest?.visuals || []).find(x => x.name.toLowerCase() === target.toLowerCase());
                if (v) visualNames.push(v.name);
            });
            if (visualNames.length > 0) {
                if (vscode) vscode.postMessage({ type: 'refreshVisuals', visuals: visualNames });
                else postRefreshVisuals(visualNames).then(m => { if (m) renderManifest(m); });
            }
        }, containerDef.refresh * 1000);
        getRefreshTimers().push(rId);
    }

    if (isScroll) {
        const height = getStyle(styles, 'HEIGHT') as string || '400px';
        div.style.maxHeight = height;
    }

    if (isCollapsible) {
        div.classList.add('collapsible-inline');
        const header = document.createElement('div');
        header.className = 'container-header';

        const title = document.createElement('span');
        title.className = 'container-title';
        const cTitleText = containerDef.title || containerDef.name;
        if (containerDef.titleIsMarkdown && containerDef.title) {
            title.innerHTML = renderInlineMarkdown(cTitleText);
        } else {
            title.textContent = cTitleText;
        }
        const cStyles = containerDef.styles || {};
        const ctColor = getStyle(cStyles, 'TITLE_COLOR');
        const ctSize = getStyle(cStyles, 'TITLE_SIZE') as string;
        const ctWeight = getStyle(cStyles, 'TITLE_WEIGHT');
        const ctFont = getStyle(cStyles, 'TITLE_FONT');
        const ctAlign = getStyle(cStyles, 'TITLE_ALIGN');
        if (ctColor) title.style.color = ctColor as string;
        if (ctSize) title.style.fontSize = ctSize.includes('px') || ctSize.includes('rem') || ctSize.includes('em') || ctSize.includes('%') ? ctSize : (ctSize + 'px');
        if (ctWeight) title.style.fontWeight = ctWeight as string;
        if (ctFont) title.style.fontFamily = ctFont as string;
        if (ctAlign) title.style.textAlign = (ctAlign as string).toLowerCase();
        header.appendChild(title);

        appendActiveCount(header, containerDef, manifest);

        const chevron = document.createElement('span');
        chevron.className = 'container-chevron';
        chevron.innerHTML = '&#x25B2;'; // UP
        header.appendChild(chevron);

        const name = containerDef.name;
        const persisted = _uiStates[name];
        const startCollapsed = (persisted && persisted.collapsed) || (!persisted && defaultState === 'CLOSED');
        if (startCollapsed) {
            div.classList.add('collapsed');
            chevron.innerHTML = '&#x25BC;'; // DOWN
        }

        header.onclick = () => {
            const isCollapsed = div.classList.toggle('collapsed');
            chevron.innerHTML = isCollapsed ? '&#x25BC;' : '&#x25B2;'; // DOWN : UP
            setTimeout(() => {
                resizeChartsIn(div);
                const grid = getPageContainer(div)?.querySelector('.page-grid');
                if (grid) resizeChartsIn(grid as HTMLElement);
            }, 350);
        };

        div.appendChild(header);

        const content = document.createElement('div');
        content.className = 'container-content';
        renderLayout(content, containerDef, manifest, containerTheme);
        div.appendChild(content);
    } else {
        renderLayout(div, containerDef, manifest, containerTheme);
    }

    container.appendChild(div);
}

function getPageContainer(el: HTMLElement | null): HTMLElement | null {
    while (el && el !== document.body && !el.classList.contains('page')) el = el.parentElement;
    return el;
}

function renderCollapsibleContainer(gridContainer: HTMLElement, containerDef: LayoutContainer, manifest: LayoutManifest, pageTheme: string | null, slotWrapper: HTMLElement | null): void {
    const page = getPageContainer(gridContainer);
    if (!page) {
        // Fallback: if no page found, render normally
        renderContainer(slotWrapper!, containerDef, manifest, pageTheme);
        return;
    }

    // 1. Create Rail if not exists
    let rail = page.querySelector('.drawer-rail-left');
    if (!rail) {
        rail = document.createElement('div');
        rail.className = 'drawer-rail-left';
        page.appendChild(rail);
    }

    // 2. Create Trigger
    const trigger = document.createElement('div');
    trigger.className = 'drawer-trigger';
    trigger.title = containerDef.title || containerDef.name;

    let iconHtml = '&#x2699;'; // Default GEAR
    if (containerDef.icon) {
        const icon = containerDef.icon.toUpperCase();
        if (icon === 'GEAR') iconHtml = '&#x2699;';
        else if (icon === 'FILTER') iconHtml = '&#x1F50D;';
        else if (icon === 'INFO') iconHtml = '&#x2139;';
        else if (containerDef.icon.includes('.') || containerDef.icon.includes('/')) {
            iconHtml = `<img src="${escHtml(safeUrl(containerDef.icon))}" style="width:24px;height:24px;">`;
        } else {
            iconHtml = escHtml(containerDef.icon);
        }
    }
    trigger.innerHTML = iconHtml;
    appendActiveCount(trigger, containerDef, manifest, true);
    rail.appendChild(trigger);

    // 3. Create Drawer
    const drawer = document.createElement('div');
    drawer.className = 'collapsible-drawer';
    drawer.setAttribute('data-name', containerDef.name);
    applyDesignTokens(drawer, containerDef, false, manifest);
    const tag = getOption(containerDef.options, 'TAG') || getStyle(containerDef.styles, 'TAG');
    if (tag) drawer.setAttribute('data-tag', tag as string);

    const styles = containerDef.styles || {};
    const containerTheme = getStyle(styles, 'THEME') as string | null | undefined || pageTheme;

    const header = document.createElement('div');
    header.className = 'drawer-header';

    const title = document.createElement('div');
    title.className = 'drawer-title';
    const dTitleText = containerDef.title || containerDef.name;
    if (containerDef.titleIsMarkdown && containerDef.title) {
        title.innerHTML = renderInlineMarkdown(dTitleText);
    } else {
        title.textContent = dTitleText;
    }
    const dtColor = getStyle(styles, 'TITLE_COLOR');
    const dtSize = getStyle(styles, 'TITLE_SIZE') as string;
    const dtWeight = getStyle(styles, 'TITLE_WEIGHT');
    const dtFont = getStyle(styles, 'TITLE_FONT');
    const dtAlign = getStyle(styles, 'TITLE_ALIGN');
    if (dtColor) title.style.color = dtColor as string;
    if (dtSize) title.style.fontSize = dtSize.includes('px') || dtSize.includes('rem') || dtSize.includes('em') || dtSize.includes('%') ? dtSize : (dtSize + 'px');
    if (dtWeight) title.style.fontWeight = dtWeight as string;
    if (dtFont) title.style.fontFamily = dtFont as string;
    if (dtAlign) title.style.textAlign = (dtAlign as string).toLowerCase();
    header.appendChild(title);
    appendActiveCount(header, containerDef, manifest);

    const actions = document.createElement('div');
    actions.className = 'drawer-actions';

    if (containerDef.isPinnable !== false) {
        const pinBtn = document.createElement('span');
        pinBtn.className = 'drawer-action-btn';
        pinBtn.innerHTML = '&#x1F4CC;'; // Pin
        pinBtn.title = 'Pin Panel';
        pinBtn.onclick = (e) => {
            e.stopPropagation();
            const isPinned = drawer.classList.toggle('pinned');
            pinBtn.classList.toggle('active');
            gridContainer.classList.toggle('has-pinned-left');
            if (isPinned) drawer.classList.add('open');
            setTimeout(() => resizeChartsIn(gridContainer), 350);
        };
        actions.appendChild(pinBtn);
    }

    const closeBtn = document.createElement('span');
    closeBtn.className = 'drawer-action-btn';
    closeBtn.innerHTML = '&times;';
    closeBtn.onclick = () => {
        drawer.classList.remove('open');
        if (drawer.classList.contains('pinned')) {
            drawer.classList.remove('pinned');
            const pinBtn = actions.querySelector('.drawer-action-btn');
            if (pinBtn) pinBtn.classList.remove('active');
            gridContainer.classList.remove('has-pinned-left');
            setTimeout(() => resizeChartsIn(gridContainer), 350);
        }
    };
    actions.appendChild(closeBtn);

    header.appendChild(actions);
    drawer.appendChild(header);

    const content = document.createElement('div');
    content.className = 'drawer-content';
    renderLayout(content, containerDef, manifest, containerTheme);
    drawer.appendChild(content);

    page.appendChild(drawer);

    const drawerDefault = (getOption(containerDef.options, 'DEFAULT') as string || 'CLOSED').toUpperCase();
    if (drawerDefault === 'OPEN') {
        drawer.classList.add('open');
    }

    trigger.onclick = () => {
        drawer.classList.toggle('open');
        if (!drawer.classList.contains('open') && drawer.classList.contains('pinned')) {
             // If closing while pinned, unpin
             closeBtn.click();
        }
    };

    if (slotWrapper) slotWrapper.classList.add('grid-slot-collapsed');
}


export function renderLayout(container: HTMLElement, layoutDef: Pick<LayoutPage, 'structure' | 'slotMap'>, manifest: LayoutManifest, pageTheme: string | null): void {
    if (layoutDef.structure) {
        container.style.display = 'grid';
        // CSS grid-template-areas needs each row quoted: "A A" "B C"
        const rows = layoutDef.structure.split('/')
            .map(r => r.trim().split(/\s+/).filter(s => s))
            .filter(r => r.length > 0);

        const maxCols = Math.max(...rows.map(r => r.length));
        const normalizedRows = rows.map(r => {
            while (r.length < maxCols) r.push('.');
            return r.join(' ');
        });

        container.style.gridTemplateAreas = normalizedRows.map(r => `"${r}"`).join(' ');

        if (rows.length > 0) {
            container.style.gridTemplateRows = `repeat(${rows.length}, auto)`;
            container.style.gridTemplateColumns = `repeat(${maxCols}, 1fr)`;
        }

        const slotMap = layoutDef.slotMap || {};
        Object.keys(slotMap).forEach(slotLetter => {
            const item = slotMap[slotLetter];
            if (!item) return;

            const wrapper = document.createElement('div');
            wrapper.style.gridArea = slotLetter;

            // Item could be a visual or another container
            const visual = (manifest.visuals || []).find(v => v.name.toLowerCase() === item.toLowerCase());
            if (visual) {
                renderVisual(wrapper, visual, pageTheme, manifest);
            } else {
                const nested = (manifest.containers || []).find(c => c.name.toLowerCase() === item.toLowerCase());
                if (nested) {
                    const mode = (getStyle(nested.styles, 'COLLAPSE_MODE') as string || 'DRAWER').toUpperCase();
                    if (nested.isCollapsible && mode === 'DRAWER') {
                        renderCollapsibleContainer(container, nested, manifest, pageTheme, wrapper);
                    } else {
                        renderContainer(wrapper, nested, manifest, pageTheme);
                    }
                } else {

                    const btn = (manifest.buttons || []).find(b => b.name.toLowerCase() === item.toLowerCase());
                    if (btn) renderButton(wrapper, btn);
                }
            }
            container.appendChild(wrapper);
        });
    } else {
        const slotMap = layoutDef.slotMap || {};
        const uniqueItems = [...new Set(Object.values(slotMap))];
        uniqueItems.forEach(item => {
            const visual = (manifest.visuals || []).find(v => v.name.toLowerCase() === item.toLowerCase());
            if (visual) {
                renderVisual(container, visual, pageTheme, manifest);
            } else {
                const nested = (manifest.containers || []).find(c => c.name.toLowerCase() === item.toLowerCase());
                if (nested) {
                    const mode = (getStyle(nested.styles, 'COLLAPSE_MODE') as string || 'DRAWER').toUpperCase();
                    if (nested.isCollapsible && mode === 'DRAWER') {
                        renderCollapsibleContainer(container, nested, manifest, pageTheme, null);
                    } else {
                        renderContainer(container, nested, manifest, pageTheme);
                    }
                } else {

                    const btn = (manifest.buttons || []).find(b => b.name.toLowerCase() === item.toLowerCase());
                    if (btn) renderButton(container, btn);
                }
            }
        });
    }
}

/** SHOW_ACTIVE_COUNT: how many filters in the container differ from the report's defaults. */
function appendActiveCount(host: HTMLElement, containerDef: LayoutContainer, manifest: LayoutManifest, compact = false): void {
    if (!isOn(getOption(containerDef.options, 'SHOW_ACTIVE_COUNT'))) return;
    const count = calculateContainerActiveCount(containerDef, manifest);
    if (count === 0) return;
    const badge = document.createElement('span');
    badge.className = compact ? 'drawer-trigger-active-count' : 'container-active-count-badge';
    badge.textContent = compact ? String(count) : `${count} active`;
    host.appendChild(badge);
}

function calculateContainerActiveCount(containerDef: LayoutContainer, manifest: LayoutManifest): number {
    if (!containerDef || !getBaselineManifest() || !getBaselineManifest().parameters) return 0;
    const slotMap = containerDef.slotMap || {};
    const items = Object.values(slotMap);
    let activeCount = 0;
    const countedParams = new Set();

    items.forEach(itemName => {
        const v = (manifest?.visuals || []).find(vis => vis.name.toLowerCase() === itemName.toLowerCase());
        if (v) {
            const changeActions: LayoutAction[] = actionsFor(v, 'ON_CHANGE').concat(actionsFor(v, 'ON_SUBMIT'))
                .filter((a: LayoutAction) => a.type === 'SET_PARAMETER');
            changeActions.forEach(a => {
                const p = a.parameterName;
                if (p && !countedParams.has(p.toLowerCase())) {
                    countedParams.add(p.toLowerCase());
                    const curVal = String(getParam(parameters, p) ?? '');
                    const baseVal = String(getParam(getBaselineManifest().parameters, p) ?? '');
                    if (curVal !== baseVal) {
                        activeCount++;
                    }
                }
            });
        }
    });
    return activeCount;
}

function renderTabsContainer(container: HTMLElement, containerDef: LayoutContainer, manifest: LayoutManifest, pageTheme: string | null): void {
    const div = document.createElement('div');
    div.setAttribute('data-name', containerDef.name);
    applyDesignTokens(div, containerDef, false, manifest);
    const styles = containerDef.styles || {};
    const opts = containerDef.options || {};
    const containerTheme = getStyle(styles, 'THEME') as string | null | undefined || pageTheme;

    const tabPosition = ((getOption(opts, 'TAB_POSITION') as string | null | undefined || getStyle(styles, 'TAB_POSITION') as string | null | undefined || 'TOP') as string).toUpperCase();
    div.className = `report-container container-tabs tabs-position-${tabPosition.toLowerCase()}`;

    const slotMap = containerDef.slotMap || {};
    const slotDetails = containerDef.slotDetails || {};
    const slotKeys = Object.keys(slotMap);
    if (slotKeys.length === 0) {
        container.appendChild(div);
        return;
    }

    const nav = document.createElement('div');
    nav.className = 'tabs-nav';

    const content = document.createElement('div');
    content.className = 'tabs-content';

    slotKeys.forEach((key, idx) => {
        const itemName = slotMap[key];
        const detail = slotDetails[key] || {};
        const tabBtn = document.createElement('div');
        tabBtn.className = 'tabs-tab' + (idx === 0 ? ' active' : '');
        tabBtn.setAttribute('data-slot', key);

        const iconVal = detail.icon;
        if (iconVal) {
            const iconEl = document.createElement('span');
            iconEl.className = 'tab-icon';
            if (iconVal.includes('.') || iconVal.includes('/')) {
                iconEl.innerHTML = `<img src="${escHtml(safeUrl(iconVal))}" style="width:16px;height:16px;vertical-align:middle;">`;
            } else {
                iconEl.textContent = iconVal;
            }
            tabBtn.appendChild(iconEl);
            tabBtn.appendChild(document.createTextNode(' '));
        }

        const labelSpan = document.createElement('span');
        labelSpan.className = 'tab-label';
        const targetVisual = (manifest?.visuals || []).find(v => v.name.toLowerCase() === itemName.toLowerCase());
        labelSpan.textContent = (targetVisual && targetVisual.title) ? targetVisual.title : itemName;
        tabBtn.appendChild(labelSpan);

        const badgeVal = detail.badge;
        if (badgeVal != null && badgeVal !== '') {
            const badgeEl = document.createElement('span');
            badgeEl.className = 'tab-badge';
            badgeEl.textContent = badgeVal;
            tabBtn.appendChild(badgeEl);
        }

        const panel = document.createElement('div');
        panel.className = 'tabs-panel' + (idx === 0 ? ' active' : '');
        panel.setAttribute('data-slot', key);

        if (targetVisual) {
            renderVisual(panel, targetVisual, containerTheme, manifest);
        } else {
            const nested = (manifest?.containers || []).find(c => c.name.toLowerCase() === itemName.toLowerCase());
            if (nested) renderContainer(panel, nested, manifest, containerTheme);
        }

        tabBtn.addEventListener('click', () => {
            nav.querySelectorAll('.tabs-tab').forEach(t => t.classList.remove('active'));
            content.querySelectorAll('.tabs-panel').forEach(p => p.classList.remove('active'));
            tabBtn.classList.add('active');
            panel.classList.add('active');
            setTimeout(() => resizeChartsIn(panel), 50);
        });

        nav.appendChild(tabBtn);
        content.appendChild(panel);
    });

    div.appendChild(nav);
    div.appendChild(content);
    container.appendChild(div);
    setTimeout(() => resizeChartsIn(content), 50);
}

function renderAccordionContainer(container: HTMLElement, containerDef: LayoutContainer, manifest: LayoutManifest, pageTheme: string | null): void {
    const div = document.createElement('div');
    div.setAttribute('data-name', containerDef.name);
    applyDesignTokens(div, containerDef, false, manifest);
    div.className = 'report-container container-accordion';

    const styles = containerDef.styles || {};
    const opts = containerDef.options || {};
    const containerTheme = getStyle(styles, 'THEME') as string | null | undefined || pageTheme;
    const defaultOpen = (getOption(opts, 'DEFAULT_OPEN') as string || '').toLowerCase();

    const slotMap = containerDef.slotMap || {};
    const slotKeys = Object.keys(slotMap);

    slotKeys.forEach(key => {
        const itemName = slotMap[key];
        const targetVisual = (manifest?.visuals || []).find(v => v.name.toLowerCase() === itemName.toLowerCase());
        const sectionTitle = (targetVisual && targetVisual.title) ? targetVisual.title : itemName;

        const itemEl = document.createElement('div');
        itemEl.className = 'accordion-item';
        const isOpen = defaultOpen && (key.toLowerCase() === defaultOpen || itemName.toLowerCase() === defaultOpen);
        if (isOpen) itemEl.classList.add('open');

        const headerEl = document.createElement('div');
        headerEl.className = 'accordion-header';
        headerEl.innerHTML = `<span>${escHtml(sectionTitle)}</span><span class="accordion-chevron">&#x25BC;</span>`;

        const contentEl = document.createElement('div');
        contentEl.className = 'accordion-content';

        if (targetVisual) {
            renderVisual(contentEl, targetVisual, containerTheme, manifest);
        } else {
            const nested = (manifest?.containers || []).find(c => c.name.toLowerCase() === itemName.toLowerCase());
            if (nested) renderContainer(contentEl, nested, manifest, containerTheme);
        }

        headerEl.addEventListener('click', () => {
            const opened = itemEl.classList.toggle('open');
            if (opened) setTimeout(() => resizeChartsIn(contentEl), 50);
        });

        itemEl.appendChild(headerEl);
        itemEl.appendChild(contentEl);
        div.appendChild(itemEl);
    });

    container.appendChild(div);
    setTimeout(() => resizeChartsIn(div), 50);
}
