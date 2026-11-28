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
    g?: boolean;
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

function paintStandardCartesian(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const xAxis = plan.x!;
    const yAxis = plan.y!;
    const y2Axis = plan.y2;
    const layers = plan.layers || [];

    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(48, Math.round(opts.height));
    const palette = getPalette(opts.isDark);

    const tickFontSize = 11;
    const titleFontSize = 11;

    const longestYLabel = yAxis.ticks.reduce((max, t) => Math.max(max, tickText(t.l || '', yAxis).length), 0);
    const longestY2Label = y2Axis ? y2Axis.ticks.reduce((max, t) => Math.max(max, tickText(t.l || '', y2Axis).length), 0) : 0;
    const hasYTitle = Boolean(yAxis.title);
    const hasY2Title = Boolean(y2Axis?.title);
    const hasXTitle = Boolean(xAxis.title);
    const longestOverlayLabel = layers.reduce((max, l) => (l.overlay && l.label ? Math.max(max, l.label.length) : max), 0);
    const hasLegend = Array.isArray(plan.legend) && plan.legend.length > 1 && height >= 120;

    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(36, longestYLabel * 6.5 + (hasYTitle ? 28 : 12)));
    const rightForY2 = y2Axis ? Math.max(36, longestY2Label * 6.5 + (hasY2Title ? 26 : 12)) : 0;
    // Overlay callouts sit in the right margin; size it to the longest callout, but never let it
    // take more than a quarter of the tile from the plot.
    const rightForOverlay = longestOverlayLabel > 0 && !y2Axis
        ? Math.min(Math.round(width * 0.25), longestOverlayLabel * 5.8 + 12)
        : 0;
    const marginRight = Math.max(16, rightForY2, rightForOverlay);
    const isShort = height < 115;
    const marginTop = (hasLegend ? 26 : 0) + (isShort ? 8 : 14);
    const marginBottom = isShort ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26);

    const plotLeft = marginLeft;
    const plotTop = marginTop;
    const plotWidth = Math.max(40, width - marginLeft - marginRight);
    const plotHeight = Math.max(20, height - marginTop - marginBottom);
    const plotRight = plotLeft + plotWidth;
    const plotBottom = plotTop + plotHeight;

    const svg = createRoot(width, height, plan.summary || 'Chart');

    if (hasLegend && plan.legend) {
        appendTopLegend(svg, plan.legend, plotLeft, 13, plotWidth, palette.text);
    }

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
    const maxYTicks = Math.max(2, Math.floor(plotHeight / 28));
    const yTicks = thinTicks(yAxis.ticks, maxYTicks);

    for (const tick of yTicks) {
        const py = mapY(tick.v);
        if (py < plotTop - 2 || py > plotBottom + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(py), x2: fmt(plotRight), y2: fmt(py),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + 3.5), 'text-anchor': 'end',
            fill: palette.muted, 'font-size': tickFontSize,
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
            x: fmt(12), y: fmt(plotTop + plotHeight / 2), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 12 ${fmt(plotTop + plotHeight / 2)})`,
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
                x: fmt(plotRight + 6), y: fmt(py + 3.5), 'text-anchor': 'start',
                fill: palette.muted, 'font-size': tickFontSize,
            });
            label.textContent = tickText(tick.l, y2Axis);
            y2Group.appendChild(label);
        }
        if (y2Axis.title) {
            const tx = width - 10;
            const ty = plotTop + plotHeight / 2;
            const y2Title = svgEl('text', {
                x: fmt(tx), y: fmt(ty), 'text-anchor': 'middle',
                fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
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
        xAxis.ticks.reduce((sum, t) => sum + tickText(t.l || '', xAxis).length * 6.5 + 12, 0) / Math.max(1, xAxis.ticks.length)
    );
    const maxXTicks = Math.max(2, Math.floor(plotWidth / avgXLabelWidth));
    for (const tick of thinTicks(xAxis.ticks, maxXTicks)) {
        const px = mapX(tick.v);
        if (px < plotLeft - 2 || px > plotRight + 2) continue;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + 15), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': tickFontSize,
        });
        label.textContent = tickText(tick.l, xAxis);
        xAxisGroup.appendChild(label);
    }

    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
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
                    const inside = layer.dlPos === 'INSIDE_TOP' && barH >= 20;
                    const labelY = inside ? top + 14 : Math.max(plotTop + 10, top - 5);
                    const dl = svgEl('text', {
                        x: fmt(cx + offset + singleBarWidth / 2), y: fmt(labelY), 'text-anchor': 'middle',
                        fill: inside ? (layer.dlColor || inkOn(fill)) : palette.text,
                        'font-size': 11, 'font-weight': '600',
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
                const circleAttrs: Record<string, string | number> = {
                    cx: fmt(px), cy: fmt(py), r: 4.5, fill, 'fill-opacity': 0.82,
                    stroke: palette.pointStroke, 'stroke-width': 1,
                    class: 'plot-mark plot-point', 'data-row-index': pt.r,
                    role: 'graphics-symbol', tabindex: 0,
                    'aria-label': `${pt.xl ?? pt.x}: ${pt.yl ?? pt.y}`,
                };
                if (pt.xl) circleAttrs['data-label'] = pt.xl;
                if (layer.series) circleAttrs['data-series'] = layer.series;
                marksGroup.appendChild(svgEl('circle', circleAttrs));
                if (pt.l) appendPointLabel(marksGroup, pt.l, px, py, plotTop, palette.text);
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
                        if (item.pt.l) appendPointLabel(marksGroup, item.pt.l, item.px, item.py, plotTop, palette.text);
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
    return svg;
}

function paintTransposedBarChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const catAxis = plan.x!;
    const valAxis = plan.y!;
    const layers = plan.layers || [];

    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(64, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const tickFontSize = 11;
    const titleFontSize = 11;

    const cats = catAxis.cats || [];
    const longestCat = cats.reduce((m, c) => Math.max(m, c.length), 0);
    const hasCatTitle = Boolean(catAxis.title);
    const hasValTitle = Boolean(valAxis.title);

    const marginLeft = Math.min(Math.round(width * 0.30), Math.max(54, longestCat * 6.5 + 6 + (hasCatTitle ? 26 : 8)));
    const marginRight = 24;
    const marginTop = 12;
    const marginBottom = hasValTitle ? 38 : 24;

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
    const maxXTicks = Math.max(2, Math.floor(plotWidth / 72));
    for (const tick of thinTicks(valAxis.ticks, maxXTicks)) {
        const px = mapValX(tick.v);
        if (px < plotLeft - 2 || px > plotRight + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(px), y1: fmt(plotTop), x2: fmt(px), y2: fmt(plotBottom),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + 15), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': tickFontSize,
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
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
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
    const catRoom = marginLeft - 6 - (hasCatTitle ? 22 : 4);
    const catStride = Math.max(1, Math.ceil(14 / Math.max(1, bandStep)));
    for (let i = 0; i < cats.length; i += catStride) {
        const cy = plotTop + (i + 0.5) * bandStep;
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(cy + 3.5), 'text-anchor': 'end',
            fill: palette.muted, 'font-size': tickFontSize,
        });
        const text = truncate(cats[i], catRoom, 6.5);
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
            x: fmt(12), y: fmt(ty), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 12 ${fmt(ty)})`,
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
                const inside = barW >= 54;
                const lx = inside ? left + barW - 8 : left + barW + 6;
                const dl = svgEl('text', {
                    x: fmt(lx), y: fmt(cy + 3.5), 'text-anchor': inside ? 'end' : 'start',
                    fill: inside ? (layer.dlColor || inkOn(fill)) : palette.text,
                    'font-size': 11, 'font-weight': '600',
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

    const longestLabel = slices.reduce((m, s) => Math.max(m, s.l.length + 7), 0);
    const legendWidth = width >= 300 ? Math.min(Math.round(width * 0.42), Math.max(110, longestLabel * 6.5 + 22)) : 0;
    const chartAreaW = width - legendWidth;
    const cx = chartAreaW / 2;
    const cy = height / 2;
    const outerR = Math.max(24, Math.min(chartAreaW, height) / 2 - 12);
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
            const pctLabel = svgEl('text', {
                x: fmt(lx), y: fmt(ly + 3.5), 'text-anchor': 'middle',
                fill: inkOn(slice.c), 'font-size': 11, 'font-weight': '600',
                'pointer-events': 'none',
            });
            pctLabel.textContent = `${Math.round(slice.pct)}%`;
            marksGroup.appendChild(pctLabel);
        }

        angle = nextAngle;
    }
    svg.appendChild(marksGroup);

    if (legendWidth > 0) {
        const legendGroup = svgEl('g', { class: 'plot-legend' });
        const rowH = 18;
        const startY = Math.max(16, (height - slices.length * rowH) / 2 + 10);
        const lx = chartAreaW + 8;
        slices.forEach((slice, idx) => {
            const ly = startY + idx * rowH;
            if (ly > height - 6) return;
            legendGroup.appendChild(svgEl('rect', {
                x: fmt(lx), y: fmt(ly - 9), width: 10, height: 10, rx: 2, fill: slice.c,
            }));
            const text = svgEl('text', {
                x: fmt(lx + 15), y: fmt(ly), fill: palette.text, 'font-size': 11,
            });
            const pct = ` (${Math.round(slice.pct)}%)`;
            text.textContent = truncate(slice.l, legendWidth - 23 - pct.length * 6.2, 6.2) + pct;
            legendGroup.appendChild(text);
        });
        svg.appendChild(legendGroup);
    }

    return svg;
}

function paintWaterfallChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const xAxis = plan.x!;
    const yAxis = plan.y!;
    const bars = plan.wfBars || [];
    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(64, Math.round(opts.height));
    const palette = getPalette(opts.isDark);
    const tickFontSize = 11;
    const titleFontSize = 11;

    const longestYLabel = yAxis.ticks.reduce((m, t) => Math.max(m, tickText(t.l || '', yAxis).length), 0);
    const hasYTitle = Boolean(yAxis.title);
    const hasXTitle = Boolean(xAxis.title);
    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(36, longestYLabel * 6.5 + (hasYTitle ? 28 : 12)));
    const marginRight = 16;
    const marginTop = height < 115 ? 8 : 14;
    const marginBottom = height < 115 ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26);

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
    const maxYTicks = Math.max(2, Math.floor(plotHeight / 28));
    for (const tick of thinTicks(yAxis.ticks, maxYTicks)) {
        const py = mapY(tick.v);
        if (py < plotTop - 2 || py > plotBottom + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(py), x2: fmt(plotRight), y2: fmt(py),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + 3.5), 'text-anchor': 'end',
            fill: palette.muted, 'font-size': tickFontSize,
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
            x: fmt(12), y: fmt(plotTop + plotHeight / 2), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 12 ${fmt(plotTop + plotHeight / 2)})`,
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
        xAxis.ticks.reduce((sum, t) => sum + (t.l || '').length * 6.5 + 12, 0) / Math.max(1, xAxis.ticks.length)
    );
    const maxXTicks = Math.max(2, Math.floor(plotWidth / avgXLabelWidth));
    for (const tick of thinTicks(xAxis.ticks, maxXTicks)) {
        const px = plotLeft + (tick.v + 0.5) * bandStep;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + 15), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': tickFontSize,
        });
        label.textContent = truncate(tick.l, Math.max(28, bandStep * 1.15), 6.2);
        xAxisGroup.appendChild(label);
    }
    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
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
    const tickFontSize = 11;
    const titleFontSize = 11;

    const longestYLabel = yAxis.ticks.reduce((m, t) => Math.max(m, tickText(t.l || '', yAxis).length), 0);
    const hasYTitle = Boolean(yAxis.title);
    const hasXTitle = Boolean(xAxis.title);
    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(36, longestYLabel * 6.5 + (hasYTitle ? 28 : 12)));
    const marginRight = 16;
    const marginTop = height < 115 ? 8 : 14;
    const marginBottom = height < 115 ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26);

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
    const maxYTicks = Math.max(2, Math.floor(plotHeight / 28));
    for (const tick of thinTicks(yAxis.ticks, maxYTicks)) {
        const py = mapY(tick.v);
        if (py < plotTop - 2 || py > plotBottom + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft), y1: fmt(py), x2: fmt(plotRight), y2: fmt(py),
            stroke: palette.grid, 'stroke-width': 1, 'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + 3.5), 'text-anchor': 'end',
            fill: palette.muted, 'font-size': tickFontSize,
        });
        label.textContent = tickText(tick.l, yAxis);
        yAxisGroup.appendChild(label);
    }
    if (yAxis.title) {
        const yTitle = svgEl('text', {
            x: fmt(12), y: fmt(plotTop + plotHeight / 2), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 12 ${fmt(plotTop + plotHeight / 2)})`,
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
        xAxis.ticks.reduce((sum, t) => sum + (t.l || '').length * 6.5 + 12, 0) / Math.max(1, xAxis.ticks.length)
    );
    const maxXTicks = Math.max(2, Math.floor(plotWidth / avgXLabelWidth));
    for (const tick of thinTicks(xAxis.ticks, maxXTicks)) {
        const px = plotLeft + (tick.v + 0.5) * bandStep;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + 15), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': tickFontSize,
        });
        label.textContent = truncate(tick.l, Math.max(28, bandStep * 1.15), 6.2);
        xAxisGroup.appendChild(label);
    }
    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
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
    const tickFontSize = 11;
    const titleFontSize = 11;

    const xCats = xAxis.cats || [];
    const yCats = yAxis.cats || [];
    const longestY = yCats.reduce((m, c) => Math.max(m, c.length), 0);
    const hasYTitle = Boolean(yAxis.title);
    const hasXTitle = Boolean(xAxis.title);

    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(44, longestY * 6.5 + 8 + (hasYTitle ? 24 : 6)));
    const marginRight = 12;
    const marginTop = 10;
    const marginBottom = height < 115 ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26);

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
            const text = svgEl('text', {
                x: fmt(cx + w / 2), y: fmt(cy + h / 2 + 3.5), 'text-anchor': 'middle',
                fill: inkOn(cell.c), 'font-size': cellH < 22 ? 9 : 10, 'font-weight': '600',
                'pointer-events': 'none',
            });
            text.textContent = truncate(cell.vl, w - 4, 5.8);
            marksGroup.appendChild(text);
        }
    }
    svg.appendChild(marksGroup);

    // X category labels
    const xAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-x' });
    const xStride = Math.max(1, Math.ceil(36 / Math.max(1, cellW)));
    for (let i = 0; i < xCats.length; i += xStride) {
        const px = plotLeft + (i + 0.5) * cellW;
        const label = svgEl('text', {
            x: fmt(px), y: fmt(plotBottom + 15), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': tickFontSize,
        });
        label.textContent = truncate(xCats[i], Math.max(24, cellW * xStride - 4), 6.2);
        xAxisGroup.appendChild(label);
    }
    if (xAxis.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2), y: fmt(height - 5), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
        });
        xTitle.textContent = xAxis.title;
        xAxisGroup.appendChild(xTitle);
    }
    svg.appendChild(xAxisGroup);

    // Y category labels
    const yAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-y' });
    const yRoom = marginLeft - 8 - (hasYTitle ? 20 : 4);
    const yStride = Math.max(1, Math.ceil(14 / Math.max(1, cellH)));
    for (let i = 0; i < yCats.length; i += yStride) {
        const py = plotTop + (i + 0.5) * cellH;
        const label = svgEl('text', {
            x: fmt(plotLeft - 6), y: fmt(py + 3.5), 'text-anchor': 'end',
            fill: palette.muted, 'font-size': tickFontSize,
        });
        label.textContent = truncate(yCats[i], yRoom, 6.2);
        yAxisGroup.appendChild(label);
    }
    if (yAxis.title) {
        const ty = plotTop + plotHeight / 2;
        const yTitle = svgEl('text', {
            x: fmt(12), y: fmt(ty), 'text-anchor': 'middle',
            fill: palette.muted, 'font-size': titleFontSize, 'font-weight': '500',
            transform: `rotate(-90 12 ${fmt(ty)})`,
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
            const inner = svgEl('text', {
                x: fmt(center), y: fmt((y1 + y2) / 2 + 3.5), 'text-anchor': 'middle',
                fill: inkOn(stage.c), 'font-size': 11, 'font-weight': '600',
                'pointer-events': 'none',
            });
            inner.textContent = truncate(innerText, Math.min(topW, botW) - 8, 6.2);
            if (inner.textContent) marksGroup.appendChild(inner);
        }

        if (labelGutter > 0) {
            const sideText = plan.showPct ? `${stage.l} (${pctStr})` : stage.l;
            const label = svgEl('text', {
                x: fmt(labelX), y: fmt((y1 + y2) / 2 + 3.5), 'text-anchor': 'start',
                fill: palette.text, 'font-size': 11,
            });
            label.textContent = truncate(sideText, labelGutter - 16, 6.2);
            marksGroup.appendChild(label);
        }
    }

    svg.appendChild(marksGroup);
    return svg;
}

function appendPointLabel(group: SVGGElement, text: string, px: number, py: number, plotTop: number, color: string): void {
    const label = svgEl('text', {
        x: fmt(px), y: fmt(Math.max(plotTop + 10, py - 9)), 'text-anchor': 'middle',
        fill: color, 'font-size': 10, 'font-weight': '600', 'pointer-events': 'none',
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
