/**
 * Copyright 2026 Charles Clemens and ETL-SQL contributors
 * Licensed under the Apache License, Version 2.0.
 *
 * Client-side 1:1 GoG chart painter (Phase 1: BAR, HBAR, LINE, AREA, SCATTER, COMBO, PIE, DONUT;
 * Phase 2: WATERFALL, BOXPLOT, HEATMAP, FUNNEL).
 * Stateless coordinate mapper over the server-resolved ChartRenderPlan DTO.
 */

const SVG_NS = 'http://www.w3.org/2000/svg';

export interface ChartRenderTick {
    v: number;
    l: string;
}

export interface ChartRenderAxis {
    kind: 'band' | 'linear';
    min: number;
    max: number;
    ticks: ChartRenderTick[];
    cats?: string[];
    title?: string;
    rev?: boolean;
}

export interface ChartRenderPoint {
    r: number;
    x: number;
    y: number;
    c?: string;
    l?: string;
    xl?: string;
    yl?: string;
    sz?: number;
    sl?: string;
    g?: boolean;
}

export interface ChartRenderSizeStop {
    v: number;
    r: number;
    l: string;
}

export interface ChartRenderSizeScale {
    min: number;
    max: number;
    minR: number;
    maxR: number;
    title?: string;
    id?: boolean;
    stops?: ChartRenderSizeStop[];
}

export interface ChartRenderLayer {
    mark: 'rect' | 'line' | 'area' | 'point' | 'rule';
    pts: ChartRenderPoint[];
    series?: string;
    color?: string;
    dash?: string;
    smooth?: boolean;
    overlay?: boolean;
    y2?: boolean;
    label?: string;
    dlPos?: string;
    dlColor?: string;
    dlFs?: number;
}

export interface ChartRenderSlice {
    r: number;
    l: string;
    v: number;
    vl: string;
    pct: number;
    c: string;
}

export interface ChartRenderLegendItem {
    key: string;
    label: string;
    color: string;
}

export interface ChartRenderWaterfallBar {
    r: number;
    x: number;
    y0: number;
    y1: number;
    c: string;
    xl: string;
    yl: string;
}

export interface ChartRenderBox {
    r: number;
    x: number;
    xl: string;
    low: number;
    q1: number;
    med: number;
    q3: number;
    high: number;
    mean?: number;
    fill: string;
    stroke: string;
}

export interface ChartRenderHeatCell {
    r: number;
    x: number;
    y: number;
    c: string;
    xl: string;
    yl: string;
    vl?: string;
}

export interface ChartRenderPlan {
    v: number;
    kind: string;
    dark: boolean;
    summary: string;
    t?: boolean;
    x?: ChartRenderAxis;
    y?: ChartRenderAxis;
    y2?: ChartRenderAxis;
    layers?: ChartRenderLayer[];
    ir?: number;
    slices?: ChartRenderSlice[];
    legend?: ChartRenderLegendItem[];
    wfBars?: ChartRenderWaterfallBar[];
    wfConn?: boolean;
    wfConnColor?: string;
    boxes?: ChartRenderBox[];
    showMean?: boolean;
    meanColor?: string;
    cells?: ChartRenderHeatCell[];
    showLabels?: boolean;
    cellBorder?: boolean;
    cellBorderColor?: string;
    cellBorderW?: number;
    fShape?: 'funnel' | 'pyramid';
    showVal?: boolean;
    showPct?: boolean;
    lp?: 'right' | 'left' | 'top' | 'bottom' | 'none';
    gauge?: ChartRenderGauge;
    tree?: ChartRenderTreeNode[];
    tLabelMin?: number;
    tOverflow?: 'clip' | 'wrap' | 'hidden';
    axFs?: number;
    axTitleFs?: number;
    axColor?: string;
    sizeScale?: ChartRenderSizeScale;
    dlFs?: number;
}

export interface ChartRenderGaugeGoal {
    ratio: number;
    l: string;
    vt: string;
    s: boolean;
}

export interface ChartRenderGauge {
    style: 'progress' | 'semi' | 'needle' | 'ring' | 'bar';
    ratio: number;
    vt: string;
    c: string;
    min: string;
    max: string;
    lpos: string;
    label?: string;
    goals?: ChartRenderGaugeGoal[];
}

export interface ChartRenderTreeNode {
    r: number;
    id: string;
    p: number;
    w: number;
    c: string;
    d: number;
}

export interface PainterOptions {
    width: number;
    height: number;
    isDark: boolean;
}

function svgEl<K extends keyof SVGElementTagNameMap>(
    tag: K,
    attrs?: Record<string, string | number>
): SVGElementTagNameMap[K] {
    const el = document.createElementNS(SVG_NS, tag);
    if (attrs) {
        for (const [k, v] of Object.entries(attrs)) {
            el.setAttribute(k, String(v));
        }
    }
    return el;
}

function fmt(n: number): string {
    return Number.isFinite(n) ? (Math.round(n * 100) / 100).toString() : '0';
}

export function canPaintRenderPlan(plan: unknown): plan is ChartRenderPlan {
    if (typeof window !== 'undefined'
        && (window as unknown as Record<string, unknown>).__ETLSQL_DISABLE_1TO1_PAINTER__ === true) {
        return false;
    }
    return isPaintableRenderPlan(plan);
}

/**
 * Whether the plan is one this painter can draw, ignoring the diagnostic kill switch. Browser
 * delivery drops `nativeSvg` for painted charts, so a chart with no server SVG must still paint
 * when the switch is on; otherwise the switch would blank it instead of falling back.
 */
export function isPaintableRenderPlan(plan: unknown): plan is ChartRenderPlan {
    if (!plan || typeof plan !== 'object') return false;
    const candidate = plan as Partial<ChartRenderPlan>;
    if (candidate.v !== 1) return false;
    if (candidate.kind === 'polar') {
        return Array.isArray(candidate.slices) && candidate.slices.length > 0;
    }
    if (candidate.kind === 'cartesian') {
        return Boolean(candidate.x && candidate.y && Array.isArray(candidate.layers) && candidate.layers.length > 0);
    }
    if (candidate.kind === 'waterfall') {
        return Boolean(candidate.x && candidate.y && Array.isArray(candidate.wfBars) && candidate.wfBars.length > 0);
    }
    if (candidate.kind === 'boxplot') {
        return Boolean(candidate.x && candidate.y && Array.isArray(candidate.boxes) && candidate.boxes.length > 0);
    }
    if (candidate.kind === 'heatmap') {
        return Boolean(candidate.x && candidate.y && Array.isArray(candidate.cells) && candidate.cells.length > 0);
    }
    if (candidate.kind === 'funnel') {
        return Array.isArray(candidate.slices) && candidate.slices.length > 0;
    }
    if (candidate.kind === 'gauge') {
        return Boolean(candidate.gauge && Number.isFinite(candidate.gauge.ratio));
    }
    if (candidate.kind === 'treemap') {
        return Array.isArray(candidate.tree) && candidate.tree.length > 0;
    }
    return false;
}

/**
 * Paints a ChartRenderPlan 1:1 into an SVG sized to exact CSS pixels (width × height),
 * keeping typography crisp and eliminating viewBox letterboxing.
 */
export function paintCartesianChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    if (plan.kind === 'polar') {
        return paintPolarChart(plan, opts);
    }
    if (plan.kind === 'waterfall') {
        return paintWaterfallChart(plan, opts);
    }
    if (plan.kind === 'boxplot') {
        return paintBoxPlotChart(plan, opts);
    }
    if (plan.kind === 'heatmap') {
        return paintHeatMapChart(plan, opts);
    }
    if (plan.kind === 'funnel') {
        return paintFunnelChart(plan, opts);
    }
    if (plan.kind === 'gauge') {
        return paintGaugeChart(plan, opts);
    }
    if (plan.kind === 'treemap') {
        return paintTreemapChart(plan, opts);
    }
    if (plan.t) {
        return paintTransposedBarChart(plan, opts);
    }
    return paintStandardCartesian(plan, opts);
}

// Slate scale shared with the report runtime chrome, exposed via --etl-chart-* CSS tokens with static fallbacks.
function getPalette(dark: boolean) {
    return dark
        ? {
            text: 'var(--etl-chart-text, #cbd5e1)',
            muted: 'var(--etl-chart-muted, #94a3b8)',
            axis: 'var(--etl-chart-axis, #64748b)',
            grid: 'var(--etl-chart-grid, rgba(148, 163, 184, 0.16))',
            pointStroke: 'var(--etl-chart-surface, #0f172a)',
            arcBorder: 'var(--etl-chart-surface, #111a2e)',
        }
        : {
            text: 'var(--etl-chart-text, #334155)',
            muted: 'var(--etl-chart-muted, #64748b)',
            axis: 'var(--etl-chart-axis, #94a3b8)',
            grid: 'var(--etl-chart-grid, #e2e8f0)',
            pointStroke: 'var(--etl-chart-surface, #ffffff)',
            arcBorder: 'var(--etl-chart-surface, #ffffff)',
        };
}

// The live runtime resolves the report theme's font; a standalone exported SVG uses the fallback stack.
const CHART_FONT = "var(--etl-font-family, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif)";

function createRoot(width: number, height: number, label: string): SVGSVGElement {
    const svg = svgEl('svg', {
        width, height, viewBox: `0 0 ${width} ${height}`,
        role: 'img', 'aria-label': label, 'data-painter': '1to1',
    });
    svg.style.display = 'block';
    svg.style.width = '100%';
    svg.style.height = '100%';
    svg.style.fontFamily = CHART_FONT;
    svg.style.fontVariantNumeric = 'tabular-nums';
    return svg;
}

const PLAIN_NUMBER = /^-?\d+(\.\d+)?$/;
const compactNumber = typeof Intl !== 'undefined'
    ? new Intl.NumberFormat('en-US', { notation: 'compact', maximumSignificantDigits: 3 })
    : null;

/**
 * Quantitative ticks are guides, not values: an unformatted server tick such as `562834.05` reads as
 * `563K`. Only linear axes qualify — a category such as `202601` is a name, not a magnitude — and only
 * from 10,000 up, so years and small measures keep their own digits. Labels the server already
 * formatted (currency, percent, dates, grouped digits) are kept verbatim.
 */
function tickText(label: string, axis: ChartRenderAxis): string {
    if (axis.kind !== 'linear' || !compactNumber || !PLAIN_NUMBER.test(label)) return label;
    const value = Number(label);
    return Number.isFinite(value) && Math.abs(value) >= 10000 ? compactNumber.format(value) : label;
}

function truncate(text: string, maxPx: number, charPx: number): string {
    const maxChars = Math.floor(maxPx / charPx);
    if (text.length <= maxChars) return text;
    return maxChars <= 1 ? '' : `${text.slice(0, maxChars - 1)}…`;
}

/** White or slate label ink for a filled mark, whichever reads better on that fill. */
function inkOn(fill: string): string {
    const hex = /^#([0-9a-f]{6}|[0-9a-f]{3})$/i.exec(fill.trim());
    if (!hex) return '#ffffff';
    const h = hex[1].length === 3 ? hex[1].replace(/./g, c => c + c) : hex[1];
    const channel = (i: number) => {
        const c = parseInt(h.slice(i, i + 2), 16) / 255;
        return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
    };
    const luminance = 0.2126 * channel(0) + 0.7152 * channel(2) + 0.0722 * channel(4);
    return luminance > 0.42 ? '#1e293b' : '#ffffff';
}

interface AxisTypography {
    tickFs: number;
    titleFs: number;
    color: string;
    charW: number;
    tickBaselineOffset: number;
    xTickOffset: number;
    xBottomExtra: number;
    yTitleX: number;
    yTitlePad: number;
    minTickStepY: number;
}

function resolveAxisTypography(
    plan: ChartRenderPlan,
    mutedColor: string,
    hasXTitle: boolean,
    hasYTitle: boolean,
    yTitleBasePad = 28,
    yTitleNoPad = 12
): AxisTypography {
    const tickFs = plan.axFs ?? 11;
    const titleFs = plan.axTitleFs ?? 11;
    const xTickExtra = Math.max(0, tickFs - 11);
    const xTitleExtra = hasXTitle ? Math.max(0, titleFs - 11) : 0;
    return {
        tickFs,
        titleFs,
        color: plan.axColor || mutedColor,
        charW: tickFs * (6.5 / 11),
        tickBaselineOffset: tickFs * (3.5 / 11),
        xTickOffset: 15 + Math.round(xTickExtra * 0.85),
        xBottomExtra: xTickExtra + xTitleExtra,
        yTitleX: Math.max(12, Math.round(titleFs * 0.9)),
        yTitlePad: hasYTitle ? Math.max(yTitleBasePad, titleFs + yTitleBasePad - 11) : yTitleNoPad,
        minTickStepY: Math.max(28, tickFs * 1.4),
    };
}

function paintStandardCartesian(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const xAxis = plan.x!;
    const yAxis = plan.y!;
    const y2Axis = plan.y2;
    const layers = plan.layers || [];

    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(48, Math.round(opts.height));
    const palette = getPalette(opts.isDark);

    const longestYLabel = yAxis.ticks.reduce((max, t) => Math.max(max, tickText(t.l || '', yAxis).length), 0);
    const longestY2Label = y2Axis ? y2Axis.ticks.reduce((max, t) => Math.max(max, tickText(t.l || '', y2Axis).length), 0) : 0;
    const hasYTitle = Boolean(yAxis.title);
    const hasY2Title = Boolean(y2Axis?.title);
    const hasXTitle = Boolean(xAxis.title);
    const ax = resolveAxisTypography(plan, palette.muted, hasXTitle, hasYTitle);
    const tickFontSize = ax.tickFs;
    const titleFontSize = ax.titleFs;
    const axisColor = ax.color;
    const longestOverlayLabel = layers.reduce((max, l) => (l.overlay && l.label ? Math.max(max, l.label.length) : max), 0);
    const hasLegend = Array.isArray(plan.legend) && plan.legend.length > 1 && height >= 120;
    const hasSizeLegend = Array.isArray(plan.sizeScale?.stops) && plan.sizeScale.stops.length > 0 && height >= 120 && width >= 200;

    const y2TitlePad = hasY2Title ? Math.max(26, titleFontSize + 15) : 12;
    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(36, longestYLabel * ax.charW + ax.yTitlePad));
    const rightForY2 = y2Axis ? Math.max(36, longestY2Label * ax.charW + y2TitlePad) : 0;
    // Overlay callouts sit in the right margin; size it to the longest callout, but never let it
    // take more than a quarter of the tile from the plot.
    const rightForOverlay = longestOverlayLabel > 0 && !y2Axis
        ? Math.min(Math.round(width * 0.25), longestOverlayLabel * 5.8 + 12)
        : 0;
    const marginRight = Math.max(16, rightForY2, rightForOverlay);
    const isShort = height < 115;
    const marginTop = (hasLegend ? 26 : 0) + (hasSizeLegend ? 26 : 0) + (isShort ? 8 : 14);
    const marginBottom = (isShort ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26)) + ax.xBottomExtra;

    const plotLeft = marginLeft;
    const plotTop = marginTop;
    const plotWidth = Math.max(40, width - marginLeft - marginRight);
    const plotHeight = Math.max(20, height - marginTop - marginBottom);
    const plotRight = plotLeft + plotWidth;
    const plotBottom = plotTop + plotHeight;

    const svg = createRoot(width, height, plan.summary || 'Chart');

    const xCats = xAxis.cats || [];
    const bandCount = Math.max(1, xCats.length);
    const bandStep = plotWidth / bandCount;

    const mapX = (value: number): number => {
        if (xAxis.kind === 'band') {
            const idx = xAxis.rev ? (bandCount - 1 - value) : value;
            return plotLeft + (idx + 0.5) * bandStep;
        }
        const span = xAxis.max - xAxis.min || 1;
        const t = (value - xAxis.min) / span;
        const frac = xAxis.rev ? 1 - t : t;
        return plotLeft + frac * plotWidth;
    };

    const mapAxisY = (axis: ChartRenderAxis, value: number): number => {
        const span = axis.max - axis.min || 1;
        const t = (value - axis.min) / span;
        const frac = axis.rev ? t : 1 - t;
        return plotTop + frac * plotHeight;
    };

    const mapY = (value: number): number => mapAxisY(yAxis, value);
    const mapYForLayer = (layer: ChartRenderLayer, value: number): number =>
        layer.y2 && y2Axis ? mapAxisY(y2Axis, value) : mapY(value);

    // ── Gridlines & Y axis ───────────────────────────────────────────────
    const gridGroup = svgEl('g', { class: 'plot-grid' });
    const yAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-y' });
    const maxYTicks = Math.max(2, Math.floor(plotHeight / ax.minTickStepY));
    const yTicks = thinTicks(yAxis.ticks, maxYTicks);

    for (const tick of yTicks) {
        const py = mapY(tick.v);
        if (py < plotTop - 2 || py > plotBottom + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(py), x2: fmt(plotRight), y2: fmt(py),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + ax.tickBaselineOffset), 'text-anchor': 'end',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = tickText(tick.l, yAxis);
        yAxisGroup.appendChild(label);
    }

    // No Y spine: the gridlines already carry the scale. A zero line inside the domain is the one
    // horizontal rule that means something, so it gets axis ink.
    if (yAxis.min < 0 && yAxis.max > 0) {
        const zeroY = mapY(0);
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(zeroY), x2: fmt(plotRight), y2: fmt(zeroY),
            stroke: palette.axis, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
    }

    if (yAxis.title) {
        const yTitle = svgEl('text', {
            x: fmt(ax.yTitleX), y: fmt(plotTop + plotHeight / 2), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 ${fmt(ax.yTitleX)} ${fmt(plotTop + plotHeight / 2)})`,
        });
        yTitle.textContent = yAxis.title;
        yAxisGroup.appendChild(yTitle);
    }

    svg.appendChild(gridGroup);
    svg.appendChild(yAxisGroup);

    // ── Optional secondary Y2 axis (COMBO) ───────────────────────────────
    if (y2Axis) {
        const y2Group = svgEl('g', { class: 'plot-axis plot-axis-y2' });
        for (const tick of thinTicks(y2Axis.ticks, maxYTicks)) {
            const py = mapAxisY(y2Axis, tick.v);
            if (py < plotTop - 2 || py > plotBottom + 2) continue;
            const label = svgEl('text', {
                x: fmt(plotRight + 6), y: fmt(py + ax.tickBaselineOffset), 'text-anchor': 'start',
                fill: axisColor, 'font-size': tickFontSize,
            });
            label.textContent = tickText(tick.l, y2Axis);
            y2Group.appendChild(label);
        }
        if (y2Axis.title) {
            const tx = width - Math.max(10, Math.round(titleFontSize * 0.85));
            const ty = plotTop + plotHeight / 2;
            const y2Title = svgEl('text', {
                x: fmt(tx), y: fmt(ty), 'text-anchor': 'middle',
                fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
                transform: `rotate(90 ${fmt(tx)} ${fmt(ty)})`,
            });
            y2Title.textContent = y2Axis.title;
            y2Group.appendChild(y2Title);
        }
        svg.appendChild(y2Group);
    }

    // ── X axis & ticks ───────────────────────────────────────────────────
    const xAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-x' });
    xAxisGroup.appendChild(svgEl('line', {
        x1: fmt(plotLeft), y1: fmt(plotBottom), x2: fmt(plotRight), y2: fmt(plotBottom),
        stroke: palette.axis, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
    }));

    const avgXLabelWidth = Math.max(
        32,
        xAxis.ticks.reduce((sum, t) => sum + tickText(t.l || '', xAxis).length * ax.charW + 12, 0) / Math.max(1, xAxis.ticks.length)
    );
    const maxXTicks = Math.max(2, Math.floor(plotWidth / avgXLabelWidth));
    for (const tick of thinTicks(xAxis.ticks, maxXTicks)) {
        const px = mapX(tick.v);
        if (px < plotLeft - 2 || px > plotRight + 2) continue;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + ax.xTickOffset), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = tickText(tick.l, xAxis);
        xAxisGroup.appendChild(label);
    }

    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
        });
        xTitle.textContent = xAxis.title;
        xAxisGroup.appendChild(xTitle);
    }
    svg.appendChild(xAxisGroup);

    // ── Marks (rect, area, line, point, rule) ────────────────────────────
    const marksGroup = svgEl('g', { class: 'plot-marks' });
    const overlayLabels: Array<{ y: number; text: string; color: string }> = [];

    const barLayers = layers.filter(l => l.mark === 'rect' && !l.overlay);
    const barGroupCount = Math.max(1, barLayers.length);
    let barLayerIdx = 0;

    for (const layer of layers) {
        const layerAxis = layer.y2 && y2Axis ? y2Axis : yAxis;
        const baselineY = mapAxisY(layerAxis, Math.max(layerAxis.min, Math.min(layerAxis.max, 0)));

        if (layer.mark === 'rect') {
            const slotWidth = xAxis.kind === 'band'
                ? bandStep * 0.72
                : Math.max(12, (plotWidth / Math.max(1, layer.pts.length)) * 0.65);
            const singleBarWidth = Math.max(6, slotWidth / barGroupCount);
            const offset = -slotWidth / 2 + barLayerIdx * singleBarWidth;
            barLayerIdx++;

            for (const pt of layer.pts) {
                if (pt.g) continue;
                const cx = mapX(pt.x);
                const py = mapYForLayer(layer, pt.y);
                const top = Math.min(py, baselineY);
                const barH = Math.max(1, Math.abs(baselineY - py));
                const fill = pt.c || layer.color || '#6366f1';

                const rectAttrs: Record<string, string | number> = {
                    x: fmt(cx + offset), y: fmt(top), width: fmt(singleBarWidth), height: fmt(barH),
                    rx: 2, fill, class: 'plot-mark plot-bar',
                    'data-row-index': pt.r, 'data-extent-axis': 'y', 'data-extent-anchor': 'end',
                    role: 'graphics-symbol', tabindex: 0,
                    'aria-label': `${pt.xl ?? ''}: ${pt.yl ?? pt.y}`,
                };
                if (pt.xl) rectAttrs['data-label'] = pt.xl;
                if (layer.series) rectAttrs['data-series'] = layer.series;
                marksGroup.appendChild(svgEl('rect', rectAttrs));

                if (pt.l) {
                    const dlFontSize = layer.dlFs ?? 11;
                    const inside = layer.dlPos === 'INSIDE_TOP' && barH >= dlFontSize + 9;
                    const labelY = inside
                        ? top + 14 + Math.round((dlFontSize - 11) * 0.9)
                        : Math.max(plotTop + Math.max(10, dlFontSize - 1), top - 5);
                    const dl = svgEl('text', {
                        x: fmt(cx + offset + singleBarWidth / 2), y: fmt(labelY), 'text-anchor': 'middle',
                        fill: inside ? (layer.dlColor || inkOn(fill)) : palette.text,
                        'font-size': dlFontSize, 'font-weight': '600',
                        'pointer-events': 'none',
                    });
                    dl.textContent = pt.l;
                    marksGroup.appendChild(dl);
                }
            }
        } else if (layer.mark === 'rule') {
            const first = layer.pts.find(p => !p.g);
            if (!first) continue;
            const py = mapYForLayer(layer, first.y);
            const stroke = layer.color || '#ef4444';
            const lineAttrs: Record<string, string | number> = {
                x1: fmt(plotLeft), y1: fmt(py), x2: fmt(plotRight), y2: fmt(py),
                stroke, 'stroke-width': 1.75, class: 'plot-overlay-rule',
            };
            if (layer.dash) lineAttrs['stroke-dasharray'] = layer.dash;
            marksGroup.appendChild(svgEl('line', lineAttrs));
            if (layer.label) overlayLabels.push({ y: py, text: layer.label, color: stroke });
        } else if (layer.mark === 'point') {
            for (const pt of layer.pts) {
                if (pt.g) continue;
                const px = mapX(pt.x);
                const py = mapYForLayer(layer, pt.y);
                const fill = pt.c || layer.color || '#6366f1';
                const radius = pt.sz ?? 4.5;
                const hasSizedRadius = pt.sz !== undefined;
                const aria = pt.sl ? `${pt.xl ?? pt.x}: ${pt.yl ?? pt.y} (${pt.sl})` : `${pt.xl ?? pt.x}: ${pt.yl ?? pt.y}`;
                const circleAttrs: Record<string, string | number> = {
                    cx: fmt(px), cy: fmt(py), r: fmt(radius), fill, 'fill-opacity': hasSizedRadius ? 0.72 : 0.82,
                    stroke: palette.pointStroke, 'stroke-width': hasSizedRadius ? 1.25 : 1,
                    class: 'plot-mark plot-point', 'data-row-index': pt.r,
                    role: 'graphics-symbol', tabindex: 0,
                    'aria-label': aria,
                };
                if (pt.xl) circleAttrs['data-label'] = pt.xl;
                if (layer.series) circleAttrs['data-series'] = layer.series;
                marksGroup.appendChild(svgEl('circle', circleAttrs));
                if (pt.l) appendPointLabel(marksGroup, pt.l, px, py, plotTop, palette.text, layer.dlFs ?? 10);
            }
        } else if (layer.mark === 'line' || layer.mark === 'area') {
            const stroke = layer.color || '#6366f1';
            const segments: Array<Array<{ px: number; py: number; pt: ChartRenderPoint }>> = [];
            let current: Array<{ px: number; py: number; pt: ChartRenderPoint }> = [];
            for (const pt of layer.pts) {
                if (pt.g) {
                    if (current.length) { segments.push(current); current = []; }
                    continue;
                }
                current.push({ px: mapX(pt.x), py: mapYForLayer(layer, pt.y), pt });
            }
            if (current.length) segments.push(current);

            for (const seg of segments) {
                if (seg.length >= 2) {
                    const d = layer.smooth ? buildSmoothPath(seg) : buildLinearPath(seg);
                    if (layer.mark === 'area') {
                        const first = seg[0];
                        const last = seg[seg.length - 1];
                        const areaD = `${d} L${fmt(last.px)},${fmt(baselineY)} L${fmt(first.px)},${fmt(baselineY)} Z`;
                        marksGroup.appendChild(svgEl('path', {
                            d: areaD, fill: stroke, 'fill-opacity': 0.22,
                            stroke: 'none', class: 'plot-area',
                        }));
                    }
                    const pathAttrs: Record<string, string | number> = {
                        d, fill: 'none', stroke, 'stroke-width': layer.overlay ? 1.75 : 2.25,
                        'stroke-linejoin': 'round', 'stroke-linecap': 'round',
                        class: layer.overlay ? 'plot-overlay-line' : 'plot-mark plot-line',
                    };
                    if (layer.dash) pathAttrs['stroke-dasharray'] = layer.dash;
                    if (layer.series) pathAttrs['data-series'] = layer.series;
                    marksGroup.appendChild(svgEl('path', pathAttrs));
                }

                if (!layer.overlay) {
                    for (const item of seg) {
                        const circleAttrs: Record<string, string | number> = {
                            cx: fmt(item.px), cy: fmt(item.py), r: 4, fill: stroke,
                            stroke: palette.pointStroke, 'stroke-width': 1.5,
                            class: 'plot-mark plot-point', 'data-row-index': item.pt.r,
                            role: 'graphics-symbol', tabindex: 0,
                            'aria-label': `${item.pt.xl ?? ''}: ${item.pt.yl ?? item.pt.y}`,
                        };
                        if (item.pt.xl) circleAttrs['data-label'] = item.pt.xl;
                        if (layer.series) circleAttrs['data-series'] = layer.series;
                        marksGroup.appendChild(svgEl('circle', circleAttrs));
                        if (item.pt.l) appendPointLabel(marksGroup, item.pt.l, item.px, item.py, plotTop, palette.text, layer.dlFs ?? 10);
                    }
                }
            }

            if (layer.overlay && layer.label && segments.length > 0) {
                const lastSeg = segments[segments.length - 1];
                overlayLabels.push({ y: lastSeg[lastSeg.length - 1].py, text: layer.label, color: stroke });
            }
        }
    }

    if (overlayLabels.length > 0 && !y2Axis) {
        overlayLabels.sort((a, b) => a.y - b.y);
        for (let i = 1; i < overlayLabels.length; i++) {
            if (overlayLabels[i].y - overlayLabels[i - 1].y < 13) {
                overlayLabels[i].y = overlayLabels[i - 1].y + 13;
            }
        }
        const calloutRoom = width - plotRight - 8;
        for (const callout of overlayLabels) {
            const text = truncate(callout.text, calloutRoom, 5.8);
            if (!text) continue;
            const clampedY = Math.max(plotTop + 10, Math.min(plotBottom - 4, callout.y));
            const label = svgEl('text', {
                x: fmt(plotRight + 6), y: fmt(clampedY + 3.5), fill: callout.color,
                'font-size': 10, 'font-weight': '600',
            });
            label.textContent = text;
            if (text !== callout.text) {
                const full = svgEl('title');
                full.textContent = callout.text;
                label.appendChild(full);
            }
            marksGroup.appendChild(label);
        }
    }

    svg.appendChild(marksGroup);
    if (hasLegend && plan.legend) {
        appendTopLegend(svg, plan.legend, plotLeft, 13, plotWidth, palette.text);
    }
    if (hasSizeLegend && plan.sizeScale) {
        appendSizeLegend(svg, plan.sizeScale, plotLeft, (hasLegend ? 26 : 0) + 14, plotWidth, axisColor);
    }
    return svg;
}

function paintTransposedBarChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const catAxis = plan.x!;
    const valAxis = plan.y!;
    const layers = plan.layers || [];

    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(64, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const cats = catAxis.cats || [];
    const longestCat = cats.reduce((m, c) => Math.max(m, c.length), 0);
    const hasCatTitle = Boolean(catAxis.title);
    const hasValTitle = Boolean(valAxis.title);
    const ax = resolveAxisTypography(plan, palette.muted, hasValTitle, hasCatTitle, 26, 8);
    const tickFontSize = ax.tickFs;
    const titleFontSize = ax.titleFs;
    const axisColor = ax.color;

    const marginLeft = Math.min(Math.round(width * 0.30), Math.max(54, longestCat * ax.charW + 6 + ax.yTitlePad));
    const marginRight = 24;
    const marginTop = 12;
    const marginBottom = (hasValTitle ? 38 : 24) + ax.xBottomExtra;

    const plotLeft = marginLeft;
    const plotTop = marginTop;
    const plotWidth = Math.max(40, width - marginLeft - marginRight);
    const plotHeight = Math.max(24, height - marginTop - marginBottom);
    const plotRight = plotLeft + plotWidth;
    const plotBottom = plotTop + plotHeight;

    const svg = createRoot(width, height, plan.summary || 'Horizontal bar chart');

    const bandCount = Math.max(1, cats.length);
    const bandStep = plotHeight / bandCount;
    const valSpan = valAxis.max - valAxis.min || 1;
    const mapValX = (v: number): number => plotLeft + ((v - valAxis.min) / valSpan) * plotWidth;
    const baselineX = mapValX(Math.max(valAxis.min, Math.min(valAxis.max, 0)));

    // Vertical gridlines & X ticks (quantitative value axis)
    const gridGroup = svgEl('g', { class: 'plot-grid' });
    const xAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-x' });
    const maxXTicks = Math.max(2, Math.floor(plotWidth / Math.max(72, tickFontSize * 6.5)));
    for (const tick of thinTicks(valAxis.ticks, maxXTicks)) {
        const px = mapValX(tick.v);
        if (px < plotLeft - 2 || px > plotRight + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(px), y1: fmt(plotTop), x2: fmt(px), y2: fmt(plotBottom),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + ax.xTickOffset), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = tickText(tick.l, valAxis);
        xAxisGroup.appendChild(label);
    }
    xAxisGroup.appendChild(svgEl('line', {
        x1: fmt(plotLeft), y1: fmt(plotBottom), x2: fmt(plotRight), y2: fmt(plotBottom),
        stroke: palette.axis, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
    }));
    if (valAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
        });
        xTitle.textContent = valAxis.title;
        xAxisGroup.appendChild(xTitle);
    }
    svg.appendChild(gridGroup);
    svg.appendChild(xAxisGroup);

    // Y axis (categories)
    const yAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-y' });
    yAxisGroup.appendChild(svgEl('line', {
        x1: fmt(plotLeft), y1: fmt(plotTop), x2: fmt(plotLeft), y2: fmt(plotBottom),
        stroke: palette.axis, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
    }));
    const catRoom = marginLeft - 6 - (hasCatTitle ? Math.max(22, titleFontSize + 11) : 4);
    const catStride = Math.max(1, Math.ceil(Math.max(14, tickFontSize * 1.3) / Math.max(1, bandStep)));
    for (let i = 0; i < cats.length; i += catStride) {
        const cy = plotTop + (i + 0.5) * bandStep;
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(cy + ax.tickBaselineOffset), 'text-anchor': 'end',
            fill: axisColor, 'font-size': tickFontSize,
        });
        const text = truncate(cats[i], catRoom, ax.charW);
        label.textContent = text;
        if (text !== cats[i]) {
            const full = svgEl('title');
            full.textContent = cats[i];
            label.appendChild(full);
        }
        yAxisGroup.appendChild(label);
    }
    if (catAxis.title) {
        const ty = plotTop + plotHeight / 2;
        const catTitle = svgEl('text', {
            x: fmt(ax.yTitleX), y: fmt(ty), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 ${fmt(ax.yTitleX)} ${fmt(ty)})`,
        });
        catTitle.textContent = catAxis.title;
        yAxisGroup.appendChild(catTitle);
    }
    svg.appendChild(yAxisGroup);

    // Horizontal bars
    const marksGroup = svgEl('g', { class: 'plot-marks' });
    const barH = Math.max(8, bandStep * 0.68);
    for (const layer of layers) {
        if (layer.mark !== 'rect') continue;
        for (const pt of layer.pts) {
            if (pt.g) continue;
            const cy = plotTop + (pt.x + 0.5) * bandStep;
            const vx = mapValX(pt.y);
            const left = Math.min(baselineX, vx);
            const barW = Math.max(2, Math.abs(vx - baselineX));
            const fill = pt.c || layer.color || '#6366f1';

            const rectAttrs: Record<string, string | number> = {
                x: fmt(left), y: fmt(cy - barH / 2), width: fmt(barW), height: fmt(barH),
                rx: 2, fill, class: 'plot-mark plot-bar',
                'data-row-index': pt.r, 'data-extent-axis': 'x', 'data-extent-anchor': 'start',
                role: 'graphics-symbol', tabindex: 0,
                'aria-label': `${pt.xl ?? ''}: ${pt.yl ?? pt.y}`,
            };
            if (pt.xl) rectAttrs['data-label'] = pt.xl;
            marksGroup.appendChild(svgEl('rect', rectAttrs));

            if (pt.l) {
                const dlFontSize = layer.dlFs ?? 11;
                const inside = barW >= Math.max(54, dlFontSize * 4.5);
                const lx = inside ? left + barW - 8 : left + barW + 6;
                const dl = svgEl('text', {
                    x: fmt(lx), y: fmt(cy + dlFontSize * (3.5 / 11)), 'text-anchor': inside ? 'end' : 'start',
                    fill: inside ? (layer.dlColor || inkOn(fill)) : palette.text,
                    'font-size': dlFontSize, 'font-weight': '600',
                    'pointer-events': 'none',
                });
                dl.textContent = pt.l;
                marksGroup.appendChild(dl);
            }
        }
    }
    svg.appendChild(marksGroup);
    return svg;
}

function paintPolarChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const slices = plan.slices || [];
    const width = Math.max(140, Math.round(opts.width));
    const height = Math.max(100, Math.round(opts.height));
    const palette = getPalette(opts.isDark);

    const svg = createRoot(width, height, plan.summary || 'Pie chart');

    // The pie and its legend are laid out as one centered group, so a wide tile does not strand
    // the legend at the far edge with an empty band between it and the pie.
    const pad = 8;
    const rowH = 18;
    const gap = 24;
    const entry = (slice: ChartRenderSlice) => `${slice.l} (${Math.round(slice.pct)}%)`;
    const entryWidth = (slice: ChartRenderSlice) => Math.min(220, entry(slice).length * 6.4 + 22);
    const columnW = Math.min(Math.round(width * 0.42), Math.max(60, ...slices.map(entryWidth)));

    let side = plan.lp ?? (width >= height * 1.25 ? 'right' : 'bottom');
    if ((side === 'right' || side === 'left') && width - columnW - gap < 120) side = height >= 180 ? 'bottom' : 'none';

    let rows: ChartRenderSlice[][] = [];
    if (side === 'top' || side === 'bottom') {
        let current: ChartRenderSlice[] = [];
        let used = 0;
        for (const slice of slices) {
            const w = entryWidth(slice) + 14;
            if (current.length > 0 && used + w > width - pad * 2) {
                rows.push(current);
                current = [];
                used = 0;
            }
            current.push(slice);
            used += w;
        }
        if (current.length) rows.push(current);
        if (height - rows.length * rowH - pad * 2 - 10 < 80) {
            rows = [];
            side = width - columnW - gap >= 120 ? 'right' : 'none';
        }
    }

    let cx: number;
    let cy: number;
    let diameter: number;
    let legendX = 0;
    let legendY = 0;
    if (side === 'right' || side === 'left') {
        diameter = Math.max(48, Math.min(height - pad * 2, width - columnW - gap - pad * 2));
        const groupW = diameter + gap + columnW;
        const startX = Math.max(pad, (width - groupW) / 2);
        cx = side === 'right' ? startX + diameter / 2 : startX + columnW + gap + diameter / 2;
        cy = height / 2;
        const blockH = Math.min(slices.length * rowH, height - pad * 2);
        legendX = side === 'right' ? startX + diameter + gap : startX;
        legendY = (height - blockH) / 2 + 12;
    } else if (side === 'top' || side === 'bottom') {
        const legendH = rows.length * rowH;
        diameter = Math.max(48, Math.min(width - pad * 2, height - pad * 2 - legendH - 10));
        const groupTop = Math.max(pad, (height - diameter - 10 - legendH) / 2);
        cx = width / 2;
        if (side === 'top') {
            legendY = groupTop + 12;
            cy = groupTop + legendH + 10 + diameter / 2;
        } else {
            cy = groupTop + diameter / 2;
            legendY = groupTop + diameter + 10 + 12;
        }
    } else {
        diameter = Math.max(48, Math.min(width, height) - pad * 2);
        cx = width / 2;
        cy = height / 2;
    }

    const outerR = Math.max(24, diameter / 2 - 2);
    const innerR = (plan.ir || 0) * outerR;

    const marksGroup = svgEl('g', { class: 'plot-marks' });
    const total = slices.reduce((sum, s) => sum + s.v, 0) || 1;
    let angle = -Math.PI / 2;

    for (const slice of slices) {
        const sweep = (slice.v / total) * Math.PI * 2;
        const nextAngle = angle + sweep;
        const d = buildArcPath(cx, cy, outerR, innerR, angle, nextAngle);

        marksGroup.appendChild(svgEl('path', {
            d, fill: slice.c, stroke: palette.arcBorder, 'stroke-width': 1.5,
            class: 'plot-mark plot-arc', 'data-row-index': slice.r, 'data-label': slice.l,
            role: 'graphics-symbol', tabindex: 0,
            'aria-label': `${slice.l}: ${slice.vl} (${slice.pct}%)`,
        }));

        if (slice.pct >= 7 && outerR >= 44) {
            const mid = angle + sweep / 2;
            const labelR = innerR > 0 ? (innerR + outerR) / 2 : outerR * 0.65;
            const lx = cx + Math.cos(mid) * labelR;
            const ly = cy + Math.sin(mid) * labelR;
            const pctFontSize = plan.dlFs ?? (outerR >= 110 ? 13 : 11);
            const pctLabel = svgEl('text', {
                x: fmt(lx), y: fmt(ly + pctFontSize * 0.35), 'text-anchor': 'middle',
                fill: inkOn(slice.c), 'font-size': pctFontSize, 'font-weight': '600',
                'pointer-events': 'none',
            });
            pctLabel.textContent = `${Math.round(slice.pct)}%`;
            marksGroup.appendChild(pctLabel);
        }

        angle = nextAngle;
    }
    svg.appendChild(marksGroup);

    const legendGroup = svgEl('g', { class: 'plot-legend' });
    const appendEntry = (slice: ChartRenderSlice, x: number, y: number, maxW: number) => {
        legendGroup.appendChild(svgEl('rect', { x: fmt(x), y: fmt(y - 9), width: 10, height: 10, rx: 2, fill: slice.c }));
        const text = svgEl('text', { x: fmt(x + 15), y: fmt(y), fill: palette.text, 'font-size': 11 });
        const pct = ` (${Math.round(slice.pct)}%)`;
        text.textContent = truncate(slice.l, maxW - 23 - pct.length * 6.2, 6.2) + pct;
        legendGroup.appendChild(text);
    };
    if (side === 'right' || side === 'left') {
        slices.forEach((slice, idx) => {
            const y = legendY + idx * rowH;
            if (y <= height - 6) appendEntry(slice, legendX, y, columnW);
        });
    } else if (rows.length) {
        rows.forEach((row, rowIdx) => {
            const rowW = row.reduce((sum, slice) => sum + entryWidth(slice) + 14, -14);
            let x = Math.max(pad, (width - rowW) / 2);
            for (const slice of row) {
                appendEntry(slice, x, legendY + rowIdx * rowH, entryWidth(slice));
                x += entryWidth(slice) + 14;
            }
        });
    }
    if (legendGroup.childNodes.length) svg.appendChild(legendGroup);

    return svg;
}

/**
 * Gauges are sized to the tile: arc radius, stroke and text all scale with the space, instead of
 * a fixed 24px stroke and 18px value drawn on a 600x350 canvas and shrunk to fit.
 */
function paintGaugeChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const g = plan.gauge!;
    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(80, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const svg = createRoot(width, height, plan.summary || 'Gauge');
    const track = opts.isDark ? 'rgba(148, 163, 184, 0.22)' : '#e2e8f0';
    const ratio = Math.min(1, Math.max(0, g.ratio));
    const pad = 10;
    const marks = svgEl('g', { class: 'plot-marks plot-gauge', 'data-gauge-style': g.style.toUpperCase() });
    svg.appendChild(marks);
    const tip = `${g.label ? g.label + ': ' : ''}${g.vt}`;

    const text = (x: number, y: number, content: string, size: number, fill: string, weight = '400', anchor = 'middle') => {
        const el = svgEl('text', { x: fmt(x), y: fmt(y), 'text-anchor': anchor, fill, 'font-size': fmt(size), 'font-weight': weight });
        el.textContent = content;
        marks.appendChild(el);
        return el;
    };
    const goalTitle = (el: SVGElement, goal: ChartRenderGaugeGoal) => {
        const t = svgEl('title');
        t.textContent = `${goal.l}: ${goal.vt}`;
        el.appendChild(t);
    };
    const goalInk = (goal: ChartRenderGaugeGoal) => (goal.s ? '#dc2626' : palette.text);

    if (g.style === 'bar') {
        const barH = Math.min(28, Math.max(12, height * 0.14));
        const valueSize = Math.min(36, Math.max(14, height * 0.17));
        const x = pad + 6;
        const w = width - x * 2;
        const y = Math.max(pad + valueSize + 8, (height - barH) / 2);
        marks.appendChild(svgEl('rect', { x: fmt(x), y: fmt(y), width: fmt(w), height: fmt(barH), rx: fmt(barH / 2), fill: track }));
        const fill = svgEl('rect', {
            class: 'plot-gauge-value', x: fmt(x), y: fmt(y), width: fmt(Math.max(barH, w * ratio)), height: fmt(barH),
            rx: fmt(barH / 2), fill: g.c, role: 'img', 'aria-label': tip,
        });
        if (ratio <= 0) fill.setAttribute('width', '0');
        marks.appendChild(fill);
        for (const goal of g.goals || []) {
            const gx = x + w * goal.ratio;
            const line = svgEl('line', {
                class: 'plot-gauge-goal', x1: fmt(gx), y1: fmt(y - 6), x2: fmt(gx), y2: fmt(y + barH + 6),
                stroke: goalInk(goal), 'stroke-width': 2.5, ...(goal.s ? { 'stroke-dasharray': '4 2' } : {}),
            });
            goalTitle(line, goal);
            marks.appendChild(line);
        }
        const valueY = g.lpos === 'bottom' ? y + barH + valueSize + 6 : g.lpos === 'inside' ? y + barH / 2 + 5 : y - 10;
        const valueEl = text(width / 2, valueY, g.vt, g.lpos === 'inside' ? Math.min(valueSize, barH * 0.75) : valueSize,
            g.lpos === 'inside' ? inkOn(g.c) : palette.text, '700');
        valueEl.setAttribute('class', 'plot-gauge-value-label');
        const minMaxY = y + barH + 14;
        text(x, minMaxY, g.min, 10, palette.muted, '400', 'start');
        text(x + w, minMaxY, g.max, 10, palette.muted, '400', 'end');
        if (g.label && g.lpos !== 'bottom') text(width / 2, minMaxY + 4, truncate(g.label, w - 80, 6.4), 11, palette.muted);
        return svg;
    }

    if (g.style === 'ring') {
        const r0 = Math.min(width, height) / 2 - pad;
        const stroke = Math.min(26, Math.max(8, r0 * 0.17));
        const r = Math.max(16, r0 - stroke / 2);
        const cx = width / 2;
        const cy = height / 2;
        const circumference = 2 * Math.PI * r;
        marks.appendChild(svgEl('circle', { cx: fmt(cx), cy: fmt(cy), r: fmt(r), fill: 'none', stroke: track, 'stroke-width': fmt(stroke) }));
        marks.appendChild(svgEl('circle', {
            class: 'plot-gauge-value', cx: fmt(cx), cy: fmt(cy), r: fmt(r), fill: 'none', stroke: g.c,
            'stroke-width': fmt(stroke), 'stroke-linecap': 'round',
            'stroke-dasharray': `${fmt(circumference * ratio)} ${fmt(circumference)}`,
            transform: `rotate(-90 ${fmt(cx)} ${fmt(cy)})`, role: 'img', 'aria-label': tip,
        }));
        for (const goal of g.goals || []) {
            const a = -Math.PI / 2 + Math.PI * 2 * goal.ratio;
            const dot = svgEl('circle', {
                class: 'plot-gauge-goal', cx: fmt(cx + Math.cos(a) * r), cy: fmt(cy + Math.sin(a) * r),
                r: fmt(Math.max(3, stroke * 0.22)), fill: goalInk(goal),
            });
            goalTitle(dot, goal);
            marks.appendChild(dot);
        }
        appendGaugeCenter(g, cx, cy, r - stroke / 2, text, palette);
        return svg;
    }

    // Arc styles: PROGRESS sweeps 270° open at the bottom; SEMI_CIRCLE and NEEDLE sweep the top half.
    const semi = g.style === 'semi' || g.style === 'needle';
    const start = semi ? Math.PI : Math.PI * 0.75;
    const end = semi ? Math.PI * 2 : Math.PI * 2.25;
    const needle = g.style === 'needle';
    // A needle covers the dome, so its value and caption sit under the hub instead.
    const readoutRoom = needle ? (g.label ? 50 : 34) : 0;
    const minMaxRoom = semi ? 18 + readoutRoom : 0;
    // Width needs 2R plus the stroke; height needs R above the center plus, for 270°, R·sin45° below.
    const below = semi ? 0 : Math.SQRT1_2;
    const strokeShare = 0.16;
    const rByWidth = (width - pad * 2) / (2 + strokeShare);
    const rByHeight = (height - pad * 2 - minMaxRoom) / (1 + below + strokeShare);
    const r = Math.max(18, Math.min(rByWidth, rByHeight));
    const stroke = Math.min(28, Math.max(8, r * strokeShare));
    const cx = width / 2;
    const arcTop = r + stroke / 2;
    const arcBottom = (semi ? stroke / 2 : r * below + stroke / 2) + minMaxRoom;
    const cy = (height - arcTop - arcBottom) / 2 + arcTop;
    const valueEnd = start + (end - start) * ratio;
    const arc = (a0: number, a1: number) => {
        const x0 = cx + Math.cos(a0) * r;
        const y0 = cy + Math.sin(a0) * r;
        const x1 = cx + Math.cos(a1) * r;
        const y1 = cy + Math.sin(a1) * r;
        return `M${fmt(x0)},${fmt(y0)} A${fmt(r)},${fmt(r)} 0 ${a1 - a0 > Math.PI ? 1 : 0} 1 ${fmt(x1)},${fmt(y1)}`;
    };
    marks.appendChild(svgEl('path', { d: arc(start, end), fill: 'none', stroke: track, 'stroke-width': fmt(stroke), 'stroke-linecap': 'round' }));
    if (ratio > 0) {
        marks.appendChild(svgEl('path', {
            class: 'plot-gauge-value', d: arc(start, Math.max(start + 0.001, valueEnd)), fill: 'none', stroke: g.c,
            'stroke-width': fmt(stroke), 'stroke-linecap': 'round', role: 'img', 'aria-label': tip,
        }));
    }
    for (const goal of g.goals || []) {
        const a = start + (end - start) * goal.ratio;
        const inner = r - stroke * 0.8;
        const outer = r + stroke * 0.8;
        const line = svgEl('line', {
            class: 'plot-gauge-goal',
            x1: fmt(cx + Math.cos(a) * inner), y1: fmt(cy + Math.sin(a) * inner),
            x2: fmt(cx + Math.cos(a) * outer), y2: fmt(cy + Math.sin(a) * outer),
            stroke: goalInk(goal), 'stroke-width': 2.5, ...(goal.s ? { 'stroke-dasharray': '4 2' } : {}),
        });
        goalTitle(line, goal);
        marks.appendChild(line);
    }
    if (needle) {
        const tipR = r - stroke * 0.9;
        marks.appendChild(svgEl('line', {
            class: 'plot-gauge-needle', x1: fmt(cx), y1: fmt(cy),
            x2: fmt(cx + Math.cos(valueEnd) * tipR), y2: fmt(cy + Math.sin(valueEnd) * tipR),
            stroke: palette.text, 'stroke-width': fmt(Math.max(2, stroke * 0.16)), 'stroke-linecap': 'round',
        }));
        marks.appendChild(svgEl('circle', { cx: fmt(cx), cy: fmt(cy), r: fmt(Math.max(4, stroke * 0.3)), fill: palette.text }));
    }
    if (semi) {
        const y = cy + stroke / 2 + 13;
        text(cx - r, y, g.min, 10, palette.muted);
        text(cx + r, y, g.max, 10, palette.muted);
        if (needle) {
            const size = Math.min(26, Math.max(14, (r * 1.6) / Math.max(3, g.vt.length * 0.6)));
            const valueY = y + size * 0.55 + 6;
            const valueEl = text(cx, valueY, g.vt, size, palette.text, '700');
            valueEl.setAttribute('class', 'plot-gauge-value-label');
            if (g.label) text(cx, valueY + 16, truncate(g.label, r * 2, 6.2), 11, palette.muted);
        } else {
            appendGaugeCenter(g, cx, cy - r * 0.3, r - stroke / 2, text, palette);
        }
    } else {
        appendGaugeCenter(g, cx, cy, r - stroke / 2, text, palette);
    }
    return svg;
}

/** Value and caption centered on (cx, cy), sized to the room inside the arc. */
function appendGaugeCenter(
    g: ChartRenderGauge, cx: number, cy: number, innerR: number,
    text: (x: number, y: number, content: string, size: number, fill: string, weight?: string) => SVGTextElement,
    palette: ReturnType<typeof getPalette>,
): void {
    const valueSize = Math.min(44, Math.max(14, innerR * 0.42, 0));
    const fitted = Math.min(valueSize, (innerR * 1.8) / Math.max(3, g.vt.length * 0.6));
    const size = Math.max(13, fitted);
    const captionSize = Math.min(14, Math.max(10, innerR * 0.14));
    const hasCaption = Boolean(g.label);
    const valueY = cy + size * 0.35 - (hasCaption ? captionSize * 0.6 : 0);
    const valueEl = text(cx, valueY, g.vt, size, palette.text, '700');
    valueEl.setAttribute('class', 'plot-gauge-value-label');
    if (hasCaption) {
        text(cx, valueY + captionSize + 6, truncate(g.label!, innerR * 1.8, captionSize * 0.56), captionSize, palette.muted);
    }
}

interface TreemapBox { x: number; y: number; w: number; h: number; }

/**
 * Squarified treemap painted at the tile's pixel size, so tiles fill the card. Same algorithm,
 * ordering and nesting insets as the server's SpecializedNativeSvgRenderer.Squarify.
 */
function paintTreemapChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const nodes = plan.tree || [];
    const width = Math.max(80, Math.round(opts.width));
    const height = Math.max(60, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const svg = createRoot(width, height, plan.summary || 'Treemap');
    const labelMin = plan.tLabelMin ?? 42;
    const overflow = plan.tOverflow || 'clip';
    const children = new Map<number, number[]>();
    nodes.forEach((node, idx) => {
        const list = children.get(node.p) || [];
        list.push(idx);
        children.set(node.p, list);
    });
    const marks = svgEl('g', { class: 'plot-marks plot-treemap' });
    svg.appendChild(marks);

    const worst = (areas: number[], side: number): number => {
        if (!areas.length || side <= 0) return Infinity;
        const sum = areas.reduce((a, b) => a + b, 0);
        const max = Math.max(...areas);
        const min = Math.min(...areas);
        if (sum <= 0 || min <= 0) return Infinity;
        const s2 = side * side;
        return Math.max((s2 * max) / (sum * sum), (sum * sum) / (s2 * min));
    };

    const layout = (siblings: number[], box: TreemapBox, depth: number): void => {
        if (!siblings.length || box.w <= 1 || box.h <= 1) return;
        const ordered = [...siblings].sort((a, b) => nodes[b].w - nodes[a].w || nodes[a].r - nodes[b].r);
        let weights = ordered.map(idx => Math.max(0, nodes[idx].w));
        let total = weights.reduce((a, b) => a + b, 0);
        if (total <= 0) {
            weights = ordered.map(() => 1);
            total = ordered.length;
        }
        const remaining = ordered.map((idx, i) => ({ idx, area: (weights[i] / total) * box.w * box.h, share: weights[i] / total }));
        let bounds = { ...box };
        const placed: Array<{ idx: number; share: number; b: TreemapBox }> = [];
        while (remaining.length) {
            const row = [remaining.shift()!];
            const side = () => Math.min(bounds.w, bounds.h);
            while (remaining.length && worst([...row, remaining[0]].map(i => i.area), side()) <= worst(row.map(i => i.area), side())) {
                row.push(remaining.shift()!);
            }
            const area = row.reduce((sum, item) => sum + item.area, 0);
            if (bounds.w >= bounds.h) {
                const colW = bounds.h <= 0 ? 0 : area / bounds.h;
                let cursor = bounds.y;
                row.forEach((item, i) => {
                    let h = colW <= 0 ? 0 : item.area / colW;
                    if (i === row.length - 1) h = bounds.y + bounds.h - cursor;
                    placed.push({ idx: item.idx, share: item.share, b: { x: bounds.x, y: cursor, w: colW, h } });
                    cursor += h;
                });
                bounds = { x: bounds.x + colW, y: bounds.y, w: Math.max(0, bounds.w - colW), h: bounds.h };
            } else {
                const rowH = bounds.w <= 0 ? 0 : area / bounds.w;
                let cursor = bounds.x;
                row.forEach((item, i) => {
                    let w = rowH <= 0 ? 0 : item.area / rowH;
                    if (i === row.length - 1) w = bounds.x + bounds.w - cursor;
                    placed.push({ idx: item.idx, share: item.share, b: { x: cursor, y: bounds.y, w, h: rowH } });
                    cursor += w;
                });
                bounds = { x: bounds.x, y: bounds.y + rowH, w: bounds.w, h: Math.max(0, bounds.h - rowH) };
            }
        }

        for (const { idx, share, b } of placed) {
            const node = nodes[idx];
            const pct = `${Math.round(share * 1000) / 10}%`;
            const group = svgEl('g', {
                class: 'plot-mark plot-treemap-tile', 'data-row-index': node.r, 'data-label': node.id,
                role: 'graphics-symbol', tabindex: 0, 'aria-label': `${node.id}: ${pct}`,
            });
            group.appendChild(svgEl('rect', {
                class: 'treemap-tile', x: fmt(b.x), y: fmt(b.y), width: fmt(Math.max(0, b.w)), height: fmt(Math.max(0, b.h)),
                fill: node.c, 'fill-opacity': fmt(Math.max(0.55, 0.9 - depth * 0.1)),
                stroke: palette.arcBorder, 'stroke-width': 2,
            }));
            const tip = svgEl('title');
            tip.textContent = `${node.id}: ${node.w.toLocaleString('en-US', { maximumFractionDigits: 2 })} (${pct})`;
            group.appendChild(tip);

            if (b.w >= labelMin && b.h >= labelMin * 0.4) {
                const ink = inkOn(node.c);
                const nameSize = depth === 0 ? 12 : 11;
                const maxPx = b.w - 14;
                const name = svgEl('text', {
                    class: 'treemap-label', x: fmt(b.x + 8), y: fmt(b.y + 18), fill: ink,
                    'font-size': nameSize, 'font-weight': depth === 0 ? '600' : '400', 'pointer-events': 'none',
                    'data-overflow': overflow,
                });
                let lines = 1;
                if (overflow === 'wrap' && node.id.length * 6.8 > maxPx && b.h >= 40) {
                    const maxChars = Math.max(3, Math.floor(maxPx / 6.8));
                    const split = node.id.lastIndexOf(' ', Math.min(node.id.length - 1, maxChars));
                    if (split > 0) {
                        for (const [i, part] of [node.id.slice(0, split), node.id.slice(split + 1)].entries()) {
                            const tspan = svgEl('tspan', { x: fmt(b.x + 8), ...(i ? { dy: 14 } : {}) });
                            tspan.textContent = truncate(part, maxPx, 6.8);
                            name.appendChild(tspan);
                        }
                        lines = 2;
                    } else {
                        name.textContent = truncate(node.id, maxPx, 6.8);
                    }
                } else if (overflow === 'hidden' && node.id.length * 6.8 > maxPx) {
                    name.textContent = '';
                } else {
                    name.textContent = truncate(node.id, maxPx, 6.8);
                }
                if (name.textContent) group.appendChild(name);
                // The share is what makes the area readable; without it a row of tiles reads as bars.
                const hasChildren = (children.get(idx) || []).length > 0;
                if (!hasChildren && name.textContent && b.h >= 18 + lines * 14 + 14) {
                    const share = svgEl('text', {
                        x: fmt(b.x + 8), y: fmt(b.y + 18 + lines * 14 + 2), fill: ink, 'fill-opacity': 0.85,
                        'font-size': 11, 'pointer-events': 'none',
                    });
                    share.textContent = pct;
                    group.appendChild(share);
                }
            }
            marks.appendChild(group);

            const kids = children.get(idx) || [];
            if (kids.length) {
                layout(kids, { x: b.x + 4, y: b.y + 21, w: Math.max(0, b.w - 8), h: Math.max(0, b.h - 25) }, depth + 1);
            }
        }
    };

    layout(children.get(-1) || [], { x: 1, y: 1, w: width - 2, h: height - 2 }, 0);
    return svg;
}

function paintWaterfallChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const xAxis = plan.x!;
    const yAxis = plan.y!;
    const bars = plan.wfBars || [];
    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(64, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const longestYLabel = yAxis.ticks.reduce((m, t) => Math.max(m, tickText(t.l || '', yAxis).length), 0);
    const hasYTitle = Boolean(yAxis.title);
    const hasXTitle = Boolean(xAxis.title);
    const ax = resolveAxisTypography(plan, palette.muted, hasXTitle, hasYTitle);
    const tickFontSize = ax.tickFs;
    const titleFontSize = ax.titleFs;
    const axisColor = ax.color;
    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(36, longestYLabel * ax.charW + ax.yTitlePad));
    const marginRight = 16;
    const marginTop = height < 115 ? 8 : 14;
    const marginBottom = (height < 115 ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26)) + ax.xBottomExtra;

    const plotLeft = marginLeft;
    const plotTop = marginTop;
    const plotWidth = Math.max(40, width - marginLeft - marginRight);
    const plotHeight = Math.max(20, height - marginTop - marginBottom);
    const plotRight = plotLeft + plotWidth;
    const plotBottom = plotTop + plotHeight;

    const svg = createRoot(width, height, plan.summary || 'Waterfall chart');
    const cats = xAxis.cats || [];
    const bandCount = Math.max(1, cats.length, bars.length);
    const bandStep = plotWidth / bandCount;
    const ySpan = yAxis.max - yAxis.min || 1;
    const mapY = (v: number): number => {
        const t = (v - yAxis.min) / ySpan;
        return plotTop + (yAxis.rev ? t : 1 - t) * plotHeight;
    };

    const gridGroup = svgEl('g', { class: 'plot-grid' });
    const yAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-y' });
    const maxYTicks = Math.max(2, Math.floor(plotHeight / ax.minTickStepY));
    for (const tick of thinTicks(yAxis.ticks, maxYTicks)) {
        const py = mapY(tick.v);
        if (py < plotTop - 2 || py > plotBottom + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(py), x2: fmt(plotRight), y2: fmt(py),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + ax.tickBaselineOffset), 'text-anchor': 'end',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = tickText(tick.l, yAxis);
        yAxisGroup.appendChild(label);
    }
    if (yAxis.min < 0 && yAxis.max > 0) {
        const zeroY = mapY(0);
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(zeroY), x2: fmt(plotRight), y2: fmt(zeroY),
            stroke: palette.axis, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
    }
    if (yAxis.title) {
        const yTitle = svgEl('text', {
            x: fmt(ax.yTitleX), y: fmt(plotTop + plotHeight / 2), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 ${fmt(ax.yTitleX)} ${fmt(plotTop + plotHeight / 2)})`,
        });
        yTitle.textContent = yAxis.title;
        yAxisGroup.appendChild(yTitle);
    }
    svg.appendChild(gridGroup);
    svg.appendChild(yAxisGroup);

    const xAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-x' });
    xAxisGroup.appendChild(svgEl('line', {
        x1: fmt(plotLeft), y1: fmt(plotBottom), x2: fmt(plotRight), y2: fmt(plotBottom),
        stroke: palette.axis, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
    }));
    const avgXLabelWidth = Math.max(
        32,
        xAxis.ticks.reduce((sum, t) => sum + (t.l || '').length * ax.charW + 12, 0) / Math.max(1, xAxis.ticks.length)
    );
    const maxXTicks = Math.max(2, Math.floor(plotWidth / avgXLabelWidth));
    for (const tick of thinTicks(xAxis.ticks, maxXTicks)) {
        const px = plotLeft + (tick.v + 0.5) * bandStep;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + ax.xTickOffset), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = truncate(tick.l, Math.max(28, bandStep * 1.15), tickFontSize * (6.2 / 11));
        xAxisGroup.appendChild(label);
    }
    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
        });
        xTitle.textContent = xAxis.title;
        xAxisGroup.appendChild(xTitle);
    }
    svg.appendChild(xAxisGroup);

    const marksGroup = svgEl('g', { class: 'plot-marks' });
    const barW = Math.max(6, bandStep * 0.68);
    const connColor = plan.wfConnColor || palette.axis;
    let prevEndY: number | null = null;
    let prevRightX = 0;

    for (const bar of bars) {
        const cx = plotLeft + (bar.x + 0.5) * bandStep;
        const left = cx - barW / 2;
        const y0 = mapY(bar.y0);
        const y1 = mapY(bar.y1);
        const top = Math.min(y0, y1);
        const h = Math.max(2, Math.abs(y1 - y0));

        if (plan.wfConn && prevEndY !== null) {
            marksGroup.appendChild(svgEl('line', {
                x1: fmt(prevRightX), y1: fmt(prevEndY), x2: fmt(left), y2: fmt(prevEndY),
                stroke: connColor, 'stroke-width': 1, 'stroke-dasharray': '3,2',
                class: 'plot-waterfall-connector',
            }));
        }

        const rect = svgEl('rect', {
            x: fmt(left), y: fmt(top), width: fmt(barW), height: fmt(h),
            rx: 2, fill: bar.c, class: 'plot-mark plot-bar plot-waterfall-bar',
            'data-row-index': bar.r, 'data-label': bar.xl,
            role: 'graphics-symbol', tabindex: 0,
            'aria-label': `${bar.xl}: ${bar.yl}`,
        });
        const tip = svgEl('title');
        tip.textContent = `${bar.xl}: ${bar.yl}`;
        rect.appendChild(tip);
        marksGroup.appendChild(rect);

        prevEndY = y1;
        prevRightX = left + barW;
    }

    svg.appendChild(marksGroup);
    return svg;
}

function paintBoxPlotChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const xAxis = plan.x!;
    const yAxis = plan.y!;
    const boxes = plan.boxes || [];
    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(64, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const longestYLabel = yAxis.ticks.reduce((m, t) => Math.max(m, tickText(t.l || '', yAxis).length), 0);
    const hasYTitle = Boolean(yAxis.title);
    const hasXTitle = Boolean(xAxis.title);
    const ax = resolveAxisTypography(plan, palette.muted, hasXTitle, hasYTitle);
    const tickFontSize = ax.tickFs;
    const titleFontSize = ax.titleFs;
    const axisColor = ax.color;
    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(36, longestYLabel * ax.charW + ax.yTitlePad));
    const marginRight = 16;
    const marginTop = height < 115 ? 8 : 14;
    const marginBottom = (height < 115 ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26)) + ax.xBottomExtra;

    const plotLeft = marginLeft;
    const plotTop = marginTop;
    const plotWidth = Math.max(40, width - marginLeft - marginRight);
    const plotHeight = Math.max(20, height - marginTop - marginBottom);
    const plotRight = plotLeft + plotWidth;
    const plotBottom = plotTop + plotHeight;

    const svg = createRoot(width, height, plan.summary || 'Box plot');
    const cats = xAxis.cats || [];
    const bandCount = Math.max(1, cats.length, boxes.length);
    const bandStep = plotWidth / bandCount;
    const ySpan = yAxis.max - yAxis.min || 1;
    const mapY = (v: number): number => {
        const t = (v - yAxis.min) / ySpan;
        return plotTop + (yAxis.rev ? t : 1 - t) * plotHeight;
    };

    const gridGroup = svgEl('g', { class: 'plot-grid' });
    const yAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-y' });
    const maxYTicks = Math.max(2, Math.floor(plotHeight / ax.minTickStepY));
    for (const tick of thinTicks(yAxis.ticks, maxYTicks)) {
        const py = mapY(tick.v);
        if (py < plotTop - 2 || py > plotBottom + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(py), x2: fmt(plotRight), y2: fmt(py),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + ax.tickBaselineOffset), 'text-anchor': 'end',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = tickText(tick.l, yAxis);
        yAxisGroup.appendChild(label);
    }
    if (yAxis.title) {
        const yTitle = svgEl('text', {
            x: fmt(ax.yTitleX), y: fmt(plotTop + plotHeight / 2), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 ${fmt(ax.yTitleX)} ${fmt(plotTop + plotHeight / 2)})`,
        });
        yTitle.textContent = yAxis.title;
        yAxisGroup.appendChild(yTitle);
    }
    svg.appendChild(gridGroup);
    svg.appendChild(yAxisGroup);

    const xAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-x' });
    xAxisGroup.appendChild(svgEl('line', {
        x1: fmt(plotLeft), y1: fmt(plotBottom), x2: fmt(plotRight), y2: fmt(plotBottom),
        stroke: palette.axis, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
    }));
    const avgXLabelWidth = Math.max(
        32,
        xAxis.ticks.reduce((sum, t) => sum + (t.l || '').length * ax.charW + 12, 0) / Math.max(1, xAxis.ticks.length)
    );
    const maxXTicks = Math.max(2, Math.floor(plotWidth / avgXLabelWidth));
    for (const tick of thinTicks(xAxis.ticks, maxXTicks)) {
        const px = plotLeft + (tick.v + 0.5) * bandStep;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + ax.xTickOffset), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = truncate(tick.l, Math.max(28, bandStep * 1.15), tickFontSize * (6.2 / 11));
        xAxisGroup.appendChild(label);
    }
    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
        });
        xTitle.textContent = xAxis.title;
        xAxisGroup.appendChild(xTitle);
    }
    svg.appendChild(xAxisGroup);

    const marksGroup = svgEl('g', { class: 'plot-marks' });
    const boxW = Math.max(10, Math.min(64, bandStep * 0.48));
    const capW = boxW * 0.5;
    const meanColor = plan.meanColor || '#dc2626';

    for (const box of boxes) {
        const cx = plotLeft + (box.x + 0.5) * bandStep;
        const lowY = mapY(box.low);
        const q1Y = mapY(box.q1);
        const medY = mapY(box.med);
        const q3Y = mapY(box.q3);
        const highY = mapY(box.high);
        const top = Math.min(q1Y, q3Y);
        const boxH = Math.max(2, Math.abs(q1Y - q3Y));

        const g = svgEl('g', {
            class: 'plot-mark plot-box',
            'data-row-index': box.r, 'data-label': box.xl,
            role: 'graphics-symbol', tabindex: 0,
            'aria-label': `${box.xl}: min ${box.low}, Q1 ${box.q1}, median ${box.med}, Q3 ${box.q3}, max ${box.high}`,
        });
        const tip = svgEl('title');
        tip.textContent = `${box.xl}: ${box.low}, ${box.q1}, ${box.med}, ${box.q3}, ${box.high}`;
        g.appendChild(tip);

        // Whisker stem & caps
        g.appendChild(svgEl('line', {
            x1: fmt(cx), y1: fmt(lowY), x2: fmt(cx), y2: fmt(highY),
            stroke: palette.axis, 'stroke-width': 1.25,
        }));
        g.appendChild(svgEl('line', {
            x1: fmt(cx - capW / 2), y1: fmt(highY), x2: fmt(cx + capW / 2), y2: fmt(highY),
            stroke: palette.axis, 'stroke-width': 1.25,
        }));
        g.appendChild(svgEl('line', {
            x1: fmt(cx - capW / 2), y1: fmt(lowY), x2: fmt(cx + capW / 2), y2: fmt(lowY),
            stroke: palette.axis, 'stroke-width': 1.25,
        }));

        // IQR box
        g.appendChild(svgEl('rect', {
            x: fmt(cx - boxW / 2), y: fmt(top), width: fmt(boxW), height: fmt(boxH),
            rx: 2, fill: box.fill, 'fill-opacity': 0.78, stroke: box.stroke, 'stroke-width': 1.5,
        }));

        // Median line
        g.appendChild(svgEl('line', {
            x1: fmt(cx - boxW / 2), y1: fmt(medY), x2: fmt(cx + boxW / 2), y2: fmt(medY),
            stroke: box.stroke, 'stroke-width': 2.25,
        }));

        if (plan.showMean && typeof box.mean === 'number') {
            const meanY = mapY(box.mean);
            const r = 4;
            g.appendChild(svgEl('polygon', {
                points: `${fmt(cx)},${fmt(meanY - r)} ${fmt(cx + r)},${fmt(meanY)} ${fmt(cx)},${fmt(meanY + r)} ${fmt(cx - r)},${fmt(meanY)}`,
                fill: meanColor, class: 'plot-box-mean',
            }));
        }

        marksGroup.appendChild(g);
    }

    svg.appendChild(marksGroup);
    return svg;
}

function paintHeatMapChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const xAxis = plan.x!;
    const yAxis = plan.y!;
    const cells = plan.cells || [];
    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(64, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const xCats = xAxis.cats || [];
    const yCats = yAxis.cats || [];
    const longestY = yCats.reduce((m, c) => Math.max(m, c.length), 0);
    const hasYTitle = Boolean(yAxis.title);
    const hasXTitle = Boolean(xAxis.title);
    const ax = resolveAxisTypography(plan, palette.muted, hasXTitle, hasYTitle, 24, 6);
    const tickFontSize = ax.tickFs;
    const titleFontSize = ax.titleFs;
    const axisColor = ax.color;

    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(44, longestY * ax.charW + 8 + ax.yTitlePad));
    const marginRight = 12;
    const marginTop = 10;
    const marginBottom = (height < 115 ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26)) + ax.xBottomExtra;

    const plotLeft = marginLeft;
    const plotTop = marginTop;
    const plotWidth = Math.max(40, width - marginLeft - marginRight);
    const plotHeight = Math.max(20, height - marginTop - marginBottom);
    const plotBottom = plotTop + plotHeight;

    const svg = createRoot(width, height, plan.summary || 'Heatmap');
    const colCount = Math.max(1, xCats.length);
    const rowCount = Math.max(1, yCats.length);
    const cellW = plotWidth / colCount;
    const cellH = plotHeight / rowCount;
    // Cells shrink by the border width, as in the server SVG, so the grid gap matches CELL_BORDER_WIDTH.
    const gap = plan.cellBorder ? Math.max(0, plan.cellBorderW ?? 1) : 0;

    const marksGroup = svgEl('g', { class: 'plot-marks' });
    for (const cell of cells) {
        const cx = plotLeft + cell.x * cellW;
        const cy = plotTop + cell.y * cellH;
        const w = Math.max(1, cellW - gap);
        const h = Math.max(1, cellH - gap);
        const attrs: Record<string, string | number> = {
            x: fmt(cx), y: fmt(cy), width: fmt(w), height: fmt(h),
            rx: cellW >= 18 && cellH >= 14 ? 2 : 0,
            fill: cell.c, class: 'plot-mark plot-cell',
        };
        if (plan.cellBorder && plan.cellBorderColor) {
            attrs.stroke = plan.cellBorderColor;
            attrs['stroke-width'] = Math.max(0, plan.cellBorderW ?? 1);
        }
        if (cell.r >= 0) {
            attrs['data-row-index'] = cell.r;
            attrs['data-label'] = `${cell.xl} / ${cell.yl}`;
            attrs.role = 'graphics-symbol';
            attrs.tabindex = 0;
            attrs['aria-label'] = cell.vl ? `${cell.xl}, ${cell.yl}: ${cell.vl}` : `${cell.xl}, ${cell.yl}`;
        }
        const rect = svgEl('rect', attrs);
        const tip = svgEl('title');
        tip.textContent = cell.vl ? `${cell.xl} / ${cell.yl}: ${cell.vl}` : `${cell.xl} / ${cell.yl}`;
        rect.appendChild(tip);
        marksGroup.appendChild(rect);

        if (plan.showLabels && cell.vl && cellW >= 26 && cellH >= 15) {
            const dlFontSize = plan.dlFs ?? (cellH < 22 ? 9 : 10);
            const text = svgEl('text', {
                x: fmt(cx + w / 2), y: fmt(cy + h / 2 + dlFontSize * 0.35), 'text-anchor': 'middle',
                fill: inkOn(cell.c), 'font-size': dlFontSize, 'font-weight': '600',
                'pointer-events': 'none',
            });
            text.textContent = truncate(cell.vl, w - 4, dlFontSize * 0.58);
            marksGroup.appendChild(text);
        }
    }
    svg.appendChild(marksGroup);

    // X category labels
    const xAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-x' });
    const xStride = Math.max(1, Math.ceil(Math.max(36, tickFontSize * 3.2) / Math.max(1, cellW)));
    for (let i = 0; i < xCats.length; i += xStride) {
        const px = plotLeft + (i + 0.5) * cellW;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + ax.xTickOffset), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = truncate(xCats[i], Math.max(24, cellW * xStride - 4), tickFontSize * (6.2 / 11));
        xAxisGroup.appendChild(label);
    }
    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
        });
        xTitle.textContent = xAxis.title;
        xAxisGroup.appendChild(xTitle);
    }
    svg.appendChild(xAxisGroup);

    // Y category labels
    const yAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-y' });
    const yRoom = marginLeft - 8 - (hasYTitle ? Math.max(20, titleFontSize + 9) : 4);
    const yStride = Math.max(1, Math.ceil(Math.max(14, tickFontSize * 1.3) / Math.max(1, cellH)));
    for (let i = 0; i < yCats.length; i += yStride) {
        const py = plotTop + (i + 0.5) * cellH;
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + ax.tickBaselineOffset), 'text-anchor': 'end',
            fill: axisColor, 'font-size': tickFontSize,
        });
        label.textContent = truncate(yCats[i], yRoom, tickFontSize * (6.2 / 11));
        yAxisGroup.appendChild(label);
    }
    if (yAxis.title) {
        const ty = plotTop + plotHeight / 2;
        const yTitle = svgEl('text', {
            x: fmt(ax.yTitleX), y: fmt(ty), 'text-anchor': 'middle',
            fill: axisColor, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 ${fmt(ax.yTitleX)} ${fmt(ty)})`,
        });
        yTitle.textContent = yAxis.title;
        yAxisGroup.appendChild(yTitle);
    }
    svg.appendChild(yAxisGroup);

    return svg;
}

function paintFunnelChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const stages = plan.slices || [];
    const width = Math.max(140, Math.round(opts.width));
    const height = Math.max(80, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const isPyramid = plan.fShape === 'pyramid';

    const svg = createRoot(width, height, plan.summary || 'Funnel chart');
    const padX = 12;
    const padY = 10;
    const longestLabel = stages.reduce((m, s) => Math.max(m, s.l.length + (plan.showPct ? 8 : 2)), 0);
    const labelGutter = width >= 260
        ? Math.min(Math.round(width * 0.40), Math.max(90, longestLabel * 6.2 + 16))
        : 0;
    const availW = Math.max(60, width - padX * 2 - labelGutter);
    const center = padX + availW / 2;
    const labelX = padX + availW + 12;
    const availH = Math.max(30, height - padY * 2);
    const rowH = availH / Math.max(1, stages.length);
    const maxVal = stages.reduce((m, s) => Math.max(m, s.v), 0) || 1;

    const marksGroup = svgEl('g', {
        class: 'plot-marks plot-funnel',
        'data-shape': isPyramid ? 'pyramid' : 'funnel',
    });

    for (let i = 0; i < stages.length; i++) {
        const stage = stages[i];
        const currentW = Math.max(12, availW * (stage.v / maxVal));
        let topW: number;
        let botW: number;
        if (isPyramid) {
            topW = i > 0 ? Math.max(12, availW * (stages[i - 1].v / maxVal)) : currentW * 0.28;
            botW = currentW;
        } else {
            topW = currentW;
            botW = i + 1 < stages.length ? Math.max(12, availW * (stages[i + 1].v / maxVal)) : currentW * 0.72;
        }

        const y1 = padY + i * rowH;
        const y2 = y1 + Math.max(4, rowH - 2);
        const pts = `${fmt(center - topW / 2)},${fmt(y1)} ${fmt(center + topW / 2)},${fmt(y1)} `
            + `${fmt(center + botW / 2)},${fmt(y2)} ${fmt(center - botW / 2)},${fmt(y2)}`;

        const pctStr = `${Math.round(stage.pct * 10) / 10}%`;
        const aria = plan.showPct ? `${stage.l}: ${stage.vl} (${pctStr})` : `${stage.l}: ${stage.vl}`;

        const poly = svgEl('polygon', {
            points: pts, fill: stage.c, class: 'plot-mark plot-funnel-stage',
            'data-row-index': stage.r, 'data-label': stage.l, 'data-percent': stage.pct,
            role: 'graphics-symbol', tabindex: 0, 'aria-label': aria,
        });
        const tip = svgEl('title');
        tip.textContent = aria;
        poly.appendChild(tip);
        marksGroup.appendChild(poly);

        if ((plan.showVal || labelGutter === 0) && rowH >= 16) {
            const innerText = plan.showVal
                ? (plan.showPct ? `${stage.vl} (${pctStr})` : stage.vl)
                : stage.l;
            const dlFontSize = plan.dlFs ?? 11;
            const inner = svgEl('text', {
                x: fmt(center), y: fmt((y1 + y2) / 2 + dlFontSize * (3.5 / 11)), 'text-anchor': 'middle',
                fill: inkOn(stage.c), 'font-size': dlFontSize, 'font-weight': '600',
                'pointer-events': 'none',
            });
            inner.textContent = truncate(innerText, Math.min(topW, botW) - 8, dlFontSize * (6.2 / 11));
            if (inner.textContent) marksGroup.appendChild(inner);
        }

        if (labelGutter > 0) {
            const sideText = plan.showPct ? `${stage.l} (${pctStr})` : stage.l;
            const sideFontSize = plan.dlFs ?? 11;
            const label = svgEl('text', {
                x: fmt(labelX), y: fmt((y1 + y2) / 2 + sideFontSize * (3.5 / 11)), 'text-anchor': 'start',
                fill: palette.text, 'font-size': sideFontSize,
            });
            label.textContent = truncate(sideText, labelGutter - 16, sideFontSize * (6.2 / 11));
            marksGroup.appendChild(label);
        }
    }

    svg.appendChild(marksGroup);
    return svg;
}

function appendPointLabel(group: SVGGElement, text: string, px: number, py: number, plotTop: number, color: string, fontSize = 10): void {
    const label = svgEl('text', {
        x: fmt(px), y: fmt(Math.max(plotTop + fontSize, py - 9)), 'text-anchor': 'middle',
        fill: color, 'font-size': fontSize, 'font-weight': '600', 'pointer-events': 'none',
    });
    label.textContent = text;
    group.appendChild(label);
}

function appendTopLegend(
    svg: SVGSVGElement,
    items: ChartRenderLegendItem[],
    startX: number,
    y: number,
    maxWidth: number,
    textColor: string
): void {
    const group = svgEl('g', { class: 'plot-legend' });
    let x = startX;
    for (const item of items) {
        const itemWidth = item.label.length * 6.5 + 24;
        if (x + itemWidth > startX + maxWidth && x > startX) break;
        group.appendChild(svgEl('rect', {
            x: fmt(x), y: fmt(y - 8), width: 10, height: 10, rx: 2, fill: item.color,
        }));
        const label = svgEl('text', {
            x: fmt(x + 14), y: fmt(y + 1), fill: textColor, 'font-size': 11,
        });
        label.textContent = item.label;
        group.appendChild(label);
        x += itemWidth + 8;
    }
    svg.appendChild(group);
}

function appendSizeLegend(
    svg: SVGSVGElement,
    sizeScale: ChartRenderSizeScale,
    startX: number,
    y: number,
    maxWidth: number,
    textColor: string
): void {
    const stops = sizeScale.stops;
    if (!stops || stops.length === 0) return;
    const group = svgEl('g', { class: 'plot-size-legend', 'aria-label': sizeScale.title ? `Size: ${sizeScale.title}` : 'Size legend' });
    const maxR = stops.reduce((m, s) => Math.max(m, s.r), 0);
    const legScale = maxR > 10 ? 10 / maxR : 1;
    let x = startX;

    if (sizeScale.title) {
        const titleEl = svgEl('text', {
            x: fmt(x), y: fmt(y + 3.5), fill: textColor, 'font-size': 10, 'font-weight': '600',
        });
        titleEl.textContent = `${sizeScale.title}:`;
        group.appendChild(titleEl);
        x += sizeScale.title.length * 6 + 12;
    }

    for (const stop of stops) {
        const lr = Math.max(2.5, stop.r * legScale);
        const itemWidth = lr * 2 + stop.l.length * 6 + 14;
        if (x + itemWidth > startX + maxWidth && x > startX) break;
        group.appendChild(svgEl('circle', {
            cx: fmt(x + lr), cy: fmt(y), r: fmt(lr),
            fill: textColor, 'fill-opacity': 0.18,
            stroke: textColor, 'stroke-width': 1.25,
        }));
        const label = svgEl('text', {
            x: fmt(x + lr * 2 + 5), y: fmt(y + 3.5), fill: textColor, 'font-size': 10,
        });
        label.textContent = stop.l;
        group.appendChild(label);
        x += itemWidth + 4;
    }
    svg.appendChild(group);
}

function buildArcPath(cx: number, cy: number, outerR: number, innerR: number, start: number, end: number): string {
    const sweep = Math.min(end - start, Math.PI * 1.9999);
    const e = start + sweep;
    const largeArc = sweep > Math.PI ? 1 : 0;
    const ox1 = cx + Math.cos(start) * outerR;
    const oy1 = cy + Math.sin(start) * outerR;
    const ox2 = cx + Math.cos(e) * outerR;
    const oy2 = cy + Math.sin(e) * outerR;
    if (innerR <= 0.5) {
        return `M${fmt(cx)},${fmt(cy)} L${fmt(ox1)},${fmt(oy1)} A${fmt(outerR)},${fmt(outerR)} 0 ${largeArc} 1 ${fmt(ox2)},${fmt(oy2)} Z`;
    }
    const ix1 = cx + Math.cos(e) * innerR;
    const iy1 = cy + Math.sin(e) * innerR;
    const ix2 = cx + Math.cos(start) * innerR;
    const iy2 = cy + Math.sin(start) * innerR;
    return `M${fmt(ox1)},${fmt(oy1)} A${fmt(outerR)},${fmt(outerR)} 0 ${largeArc} 1 ${fmt(ox2)},${fmt(oy2)} `
        + `L${fmt(ix1)},${fmt(iy1)} A${fmt(innerR)},${fmt(innerR)} 0 ${largeArc} 0 ${fmt(ix2)},${fmt(iy2)} Z`;
}

function thinTicks(ticks: ChartRenderTick[], maxCount: number): ChartRenderTick[] {
    if (ticks.length <= maxCount) return ticks;
    const step = Math.ceil(ticks.length / maxCount);
    const kept: ChartRenderTick[] = [];
    for (let i = 0; i < ticks.length; i += step) kept.push(ticks[i]);
    if (kept[kept.length - 1] !== ticks[ticks.length - 1]) {
        kept.push(ticks[ticks.length - 1]);
    }
    return kept;
}

function buildLinearPath(points: Array<{ px: number; py: number }>): string {
    return points.map((p, i) => `${i === 0 ? 'M' : 'L'}${fmt(p.px)},${fmt(p.py)}`).join(' ');
}

function buildSmoothPath(points: Array<{ px: number; py: number }>): string {
    if (points.length < 3) return buildLinearPath(points);
    const parts: string[] = [`M${fmt(points[0].px)},${fmt(points[0].py)}`];
    for (let i = 0; i < points.length - 1; i++) {
        const p0 = points[Math.max(0, i - 1)];
        const p1 = points[i];
        const p2 = points[i + 1];
        const p3 = points[Math.min(points.length - 1, i + 2)];
        const cp1x = p1.px + (p2.px - p0.px) / 6;
        const cp1y = p1.py + (p2.py - p0.py) / 6;
        const cp2x = p2.px - (p3.px - p1.px) / 6;
        const cp2y = p2.py - (p3.py - p1.py) / 6;
        parts.push(`C${fmt(cp1x)},${fmt(cp1y)} ${fmt(cp2x)},${fmt(cp2y)} ${fmt(p2.px)},${fmt(p2.py)}`);
    }
    return parts.join(' ');
}
