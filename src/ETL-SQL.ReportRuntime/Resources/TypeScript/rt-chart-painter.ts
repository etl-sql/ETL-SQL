/**
 * Copyright 2026 Charles Clemens and ETL-SQL contributors
 * Licensed under the Apache License, Version 2.0.
 *
 * Client-side 1:1 GoG chart painter (pilot: Cartesian BAR and LINE).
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
    mark: 'rect' | 'line' | 'rule';
    pts: ChartRenderPoint[];
    series?: string;
    color?: string;
    dash?: string;
    smooth?: boolean;
    overlay?: boolean;
    label?: string;
    dlPos?: string;
    dlColor?: string;
}

export interface ChartRenderLegendItem {
    key: string;
    label: string;
    color: string;
}

export interface ChartRenderPlan {
    v: number;
    kind: string;
    dark: boolean;
    summary: string;
    x: ChartRenderAxis;
    y: ChartRenderAxis;
    layers: ChartRenderLayer[];
    legend?: ChartRenderLegendItem[];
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
    if (!plan || typeof plan !== 'object') return false;
    const candidate = plan as Partial<ChartRenderPlan>;
    if (candidate.v !== 1 || candidate.kind !== 'cartesian') return false;
    if (!candidate.x || !candidate.y || !Array.isArray(candidate.layers) || candidate.layers.length === 0) {
        return false;
    }
    if ((window as unknown as Record<string, unknown>).__ETLSQL_DISABLE_1TO1_PAINTER__ === true) {
        return false;
    }
    return true;
}

/**
 * Paints a ChartRenderPlan 1:1 into an SVG sized to exact CSS pixels (width × height),
 * keeping typography crisp and eliminating viewBox letterboxing.
 */
export function paintCartesianChart(plan: ChartRenderPlan, opts: PainterOptions): SVGSVGElement {
    const width = Math.max(120, Math.round(opts.width));
    const height = Math.max(48, Math.round(opts.height));
    const dark = opts.isDark;

    const palette = dark
        ? {
            text: '#cbd5e1',
            muted: '#94a3b8',
            axis: '#475569',
            grid: '#334155',
            labelBg: '#1e293b',
            pointStroke: '#0f172a',
        }
        : {
            text: '#444444',
            muted: '#666666',
            axis: '#bbbbbb',
            grid: '#e5e7eb',
            labelBg: '#ffffff',
            pointStroke: '#ffffff',
        };

    const tickFontSize = 11;
    const titleFontSize = 11;

    // Dynamic margins derived from actual tick label lengths and titles.
    const longestYLabel = plan.y.ticks.reduce((max, t) => Math.max(max, (t.l || '').length), 0);
    const hasYTitle = Boolean(plan.y.title);
    const hasXTitle = Boolean(plan.x.title);
    const hasOverlayLabels = plan.layers.some(l => l.overlay && Boolean(l.label));

    const marginLeft = Math.min(Math.round(width * 0.28), Math.max(44, longestYLabel * 6.5 + (hasYTitle ? 26 : 12)));
    const marginRight = hasOverlayLabels ? Math.min(110, Math.max(16, Math.round(width * 0.16))) : 16;
    const isShort = height < 115;
    const marginTop = isShort ? 8 : 14;
    const marginBottom = isShort ? (hasXTitle ? 28 : 18) : (hasXTitle ? 40 : 26);

    const plotLeft = marginLeft;
    const plotTop = marginTop;
    const plotWidth = Math.max(40, width - marginLeft - marginRight);
    const plotHeight = Math.max(20, height - marginTop - marginBottom);
    const plotRight = plotLeft + plotWidth;
    const plotBottom = plotTop + plotHeight;

    const svg = svgEl('svg', {
        width,
        height,
        viewBox: `0 0 ${width} ${height}`,
        role: 'img',
        'aria-label': plan.summary || 'Chart',
        'data-painter': '1to1',
    });
    svg.style.display = 'block';
    svg.style.width = '100%';
    svg.style.height = '100%';

    // Scale mappers
    const xCats = plan.x.cats || [];
    const bandCount = Math.max(1, xCats.length);
    const bandStep = plotWidth / bandCount;

    const mapX = (value: number): number => {
        if (plan.x.kind === 'band') {
            const idx = plan.x.rev ? (bandCount - 1 - value) : value;
            return plotLeft + (idx + 0.5) * bandStep;
        }
        const span = plan.x.max - plan.x.min || 1;
        const t = (value - plan.x.min) / span;
        const frac = plan.x.rev ? 1 - t : t;
        return plotLeft + frac * plotWidth;
    };

    const ySpan = plan.y.max - plan.y.min || 1;
    const mapY = (value: number): number => {
        const t = (value - plan.y.min) / ySpan;
        const frac = plan.y.rev ? t : 1 - t;
        return plotTop + frac * plotHeight;
    };

    const baselineY = mapY(Math.max(plan.y.min, Math.min(plan.y.max, 0)));

    // ── Gridlines & Y ticks ──────────────────────────────────────────────
    const gridGroup = svgEl('g', { class: 'plot-grid' });
    const yAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-y' });
    const maxYTicks = Math.max(2, Math.floor(plotHeight / 28));
    const yTicks = thinTicks(plan.y.ticks, maxYTicks);

    for (const tick of yTicks) {
        const py = mapY(tick.v);
        if (py < plotTop - 2 || py > plotBottom + 2) continue;
        gridGroup.appendChild(svgEl('line', {
            x1: fmt(plotLeft),
            y1: fmt(py),
            x2: fmt(plotRight),
            y2: fmt(py),
            stroke: palette.grid,
            'stroke-width': 1,
            'shape-rendering': 'crispEdges',
        }));
        const label = svgEl('text', {
            x: fmt(plotLeft - 6),
            y: fmt(py + 3.5),
            'text-anchor': 'end',
            fill: palette.muted,
            'font-size': tickFontSize,
            'font-family': 'system-ui, -apple-system, sans-serif',
        });
        label.textContent = tick.l;
        yAxisGroup.appendChild(label);
    }

    yAxisGroup.appendChild(svgEl('line', {
        x1: fmt(plotLeft),
        y1: fmt(plotTop),
        x2: fmt(plotLeft),
        y2: fmt(plotBottom),
        stroke: palette.axis,
        'stroke-width': 1,
        'shape-rendering': 'crispEdges',
    }));

    if (plan.y.title) {
        const yTitle = svgEl('text', {
            x: fmt(12),
            y: fmt(plotTop + plotHeight / 2),
            'text-anchor': 'middle',
            fill: palette.text,
            'font-size': titleFontSize,
            'font-weight': '600',
            'font-family': 'system-ui, -apple-system, sans-serif',
            transform: `rotate(-90 12 ${fmt(plotTop + plotHeight / 2)})`,
        });
        yTitle.textContent = plan.y.title;
        yAxisGroup.appendChild(yTitle);
    }

    svg.appendChild(gridGroup);
    svg.appendChild(yAxisGroup);

    // ── X axis & ticks ───────────────────────────────────────────────────
    const xAxisGroup = svgEl('g', { class: 'plot-axis plot-axis-x' });
    xAxisGroup.appendChild(svgEl('line', {
        x1: fmt(plotLeft),
        y1: fmt(plotBottom),
        x2: fmt(plotRight),
        y2: fmt(plotBottom),
        stroke: palette.axis,
        'stroke-width': 1,
        'shape-rendering': 'crispEdges',
    }));

    const avgXLabelWidth = Math.max(
        32,
        plan.x.ticks.reduce((sum, t) => sum + (t.l || '').length * 6.5 + 12, 0) / Math.max(1, plan.x.ticks.length)
    );
    const maxXTicks = Math.max(2, Math.floor(plotWidth / avgXLabelWidth));
    const xTicks = thinTicks(plan.x.ticks, maxXTicks);

    for (const tick of xTicks) {
        const px = mapX(tick.v);
        if (px < plotLeft - 2 || px > plotRight + 2) continue;
        const label = svgEl('text', {
            x: fmt(px),
            y: fmt(plotBottom + 15),
            'text-anchor': 'middle',
            fill: palette.muted,
            'font-size': tickFontSize,
            'font-family': 'system-ui, -apple-system, sans-serif',
        });
        label.textContent = tick.l;
        xAxisGroup.appendChild(label);
    }

    if (plan.x.title) {
        const xTitle = svgEl('text', {
            x: fmt(plotLeft + plotWidth / 2),
            y: fmt(height - 6),
            'text-anchor': 'middle',
            fill: palette.text,
            'font-size': titleFontSize,
            'font-weight': '600',
            'font-family': 'system-ui, -apple-system, sans-serif',
        });
        xTitle.textContent = plan.x.title;
        xAxisGroup.appendChild(xTitle);
    }

    svg.appendChild(xAxisGroup);

    // ── Marks (rect, line, rule) ─────────────────────────────────────────
    const marksGroup = svgEl('g', { class: 'plot-marks' });
    const overlayLabels: Array<{ y: number; text: string; color: string }> = [];

    const barLayers = plan.layers.filter(l => l.mark === 'rect' && !l.overlay);
    const barGroupCount = Math.max(1, barLayers.length);
    let barLayerIdx = 0;

    for (const layer of plan.layers) {
        if (layer.mark === 'rect') {
            const slotWidth = plan.x.kind === 'band' ? bandStep * 0.72 : Math.max(12, (plotWidth / Math.max(1, layer.pts.length)) * 0.65);
            const singleBarWidth = Math.max(6, slotWidth / barGroupCount);
            const offset = -slotWidth / 2 + barLayerIdx * singleBarWidth;
            barLayerIdx++;

            for (const pt of layer.pts) {
                if (pt.g) continue;
                const cx = mapX(pt.x);
                const py = mapY(pt.y);
                const top = Math.min(py, baselineY);
                const barH = Math.max(1, Math.abs(baselineY - py));
                const fill = pt.c || layer.color || '#6366f1';

                const rectAttrs: Record<string, string | number> = {
                    x: fmt(cx + offset),
                    y: fmt(top),
                    width: fmt(singleBarWidth),
                    height: fmt(barH),
                    rx: 3,
                    fill,
                    class: 'plot-mark plot-bar',
                    'data-row-index': pt.r,
                    'data-extent-axis': 'y',
                    'data-extent-anchor': 'end',
                    role: 'graphics-symbol',
                    tabindex: 0,
                    'aria-label': `${pt.xl ?? ''}: ${pt.yl ?? pt.y}`,
                };
                if (pt.xl) rectAttrs['data-label'] = pt.xl;
                if (layer.series) rectAttrs['data-series'] = layer.series;
                marksGroup.appendChild(svgEl('rect', rectAttrs));

                if (pt.l) {
                    const inside = layer.dlPos === 'INSIDE_TOP' && barH >= 20;
                    const labelY = inside ? top + 14 : Math.max(plotTop + 10, top - 5);
                    const dl = svgEl('text', {
                        x: fmt(cx + offset + singleBarWidth / 2),
                        y: fmt(labelY),
                        'text-anchor': 'middle',
                        fill: inside ? (layer.dlColor || '#ffffff') : palette.text,
                        'font-size': 11,
                        'font-weight': '600',
                        'font-family': 'system-ui, -apple-system, sans-serif',
                        'pointer-events': 'none',
                    });
                    dl.textContent = pt.l;
                    marksGroup.appendChild(dl);
                }
            }
        } else if (layer.mark === 'rule') {
            const first = layer.pts.find(p => !p.g);
            if (!first) continue;
            const py = mapY(first.y);
            const stroke = layer.color || '#ef4444';
            const lineAttrs: Record<string, string | number> = {
                x1: fmt(plotLeft),
                y1: fmt(py),
                x2: fmt(plotRight),
                y2: fmt(py),
                stroke,
                'stroke-width': 1.75,
                class: 'plot-overlay-rule',
            };
            if (layer.dash) lineAttrs['stroke-dasharray'] = layer.dash;
            marksGroup.appendChild(svgEl('line', lineAttrs));
            if (layer.label) {
                overlayLabels.push({ y: py, text: layer.label, color: stroke });
            }
        } else if (layer.mark === 'line') {
            const stroke = layer.color || '#6366f1';
            const segments: Array<Array<{ px: number; py: number; pt: ChartRenderPoint }>> = [];
            let current: Array<{ px: number; py: number; pt: ChartRenderPoint }> = [];
            for (const pt of layer.pts) {
                if (pt.g) {
                    if (current.length) { segments.push(current); current = []; }
                    continue;
                }
                current.push({ px: mapX(pt.x), py: mapY(pt.y), pt });
            }
            if (current.length) segments.push(current);

            for (const seg of segments) {
                if (seg.length >= 2) {
                    const d = layer.smooth ? buildSmoothPath(seg) : buildLinearPath(seg);
                    const pathAttrs: Record<string, string | number> = {
                        d,
                        fill: 'none',
                        stroke,
                        'stroke-width': layer.overlay ? 1.75 : 2.25,
                        'stroke-linejoin': 'round',
                        'stroke-linecap': 'round',
                        class: layer.overlay ? 'plot-overlay-line' : 'plot-mark plot-line',
                    };
                    if (layer.dash) pathAttrs['stroke-dasharray'] = layer.dash;
                    if (layer.series) pathAttrs['data-series'] = layer.series;
                    marksGroup.appendChild(svgEl('path', pathAttrs));
                }

                if (!layer.overlay) {
                    for (const item of seg) {
                        const circleAttrs: Record<string, string | number> = {
                            cx: fmt(item.px),
                            cy: fmt(item.py),
                            r: 4,
                            fill: stroke,
                            stroke: palette.pointStroke,
                            'stroke-width': 1.5,
                            class: 'plot-mark plot-point',
                            'data-row-index': item.pt.r,
                            role: 'graphics-symbol',
                            tabindex: 0,
                            'aria-label': `${item.pt.xl ?? ''}: ${item.pt.yl ?? item.pt.y}`,
                        };
                        if (item.pt.xl) circleAttrs['data-label'] = item.pt.xl;
                        if (layer.series) circleAttrs['data-series'] = layer.series;
                        marksGroup.appendChild(svgEl('circle', circleAttrs));
                    }
                }
            }

            if (layer.overlay && layer.label && segments.length > 0) {
                const lastSeg = segments[segments.length - 1];
                const lastPt = lastSeg[lastSeg.length - 1];
                overlayLabels.push({ y: lastPt.py, text: layer.label, color: stroke });
            }
        }
    }

    // De-overlap right-edge overlay callouts
    if (overlayLabels.length > 0) {
        overlayLabels.sort((a, b) => a.y - b.y);
        const minGap = 13;
        for (let i = 1; i < overlayLabels.length; i++) {
            if (overlayLabels[i].y - overlayLabels[i - 1].y < minGap) {
                overlayLabels[i].y = overlayLabels[i - 1].y + minGap;
            }
        }
        for (const callout of overlayLabels) {
            const clampedY = Math.max(plotTop + 10, Math.min(plotBottom - 4, callout.y));
            const label = svgEl('text', {
                x: fmt(plotRight + 6),
                y: fmt(clampedY + 3.5),
                fill: callout.color,
                'font-size': 10,
                'font-weight': '600',
                'font-family': 'system-ui, -apple-system, sans-serif',
            });
            label.textContent = callout.text;
            marksGroup.appendChild(label);
        }
    }

    svg.appendChild(marksGroup);
    return svg;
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
