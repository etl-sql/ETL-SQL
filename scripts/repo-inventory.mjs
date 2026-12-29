#!/usr/bin/env node
/**
 * Writes the repository hygiene ledger: every top-level folder, docs subtree, certification-results
 * folder, sample set and top-level script, with what references it, when it last changed and a
 * proposed action. The owner records a Decision per row; rerunning keeps those decisions.
 *
 * Usage:
 *   node scripts/repo-inventory.mjs            # rewrite the ledger
 *   node scripts/repo-inventory.mjs --stdout   # print it instead
 *
 * Strategy: docs/architecture/roadmaps/repository-hygiene-strategy.md
 */
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const ledgerPath = path.join(root, 'docs/architecture/roadmaps/repository-hygiene-ledger.md');
const staleDays = 60;

function git(args, { allowFailure = false } = {}) {
    const result = spawnSync('git', args, { cwd: root, encoding: 'utf8', maxBuffer: 1 << 30 });
    if (result.error) throw result.error;
    // git grep exits 1 when nothing matches.
    if (result.status !== 0 && !(allowFailure && result.status === 1))
        throw new Error(`git ${args.join(' ')} failed: ${result.stderr}`);
    return result.stdout;
}

const lines = text => text.split('\n').filter(Boolean);
const tracked = lines(git(['ls-files']));

// Committed sizes, keyed by path.
const sizes = new Map();
for (const line of lines(git(['ls-tree', '-r', '-l', 'HEAD']))) {
    const tab = line.indexOf('\t');
    const size = Number(line.slice(0, tab).trim().split(/\s+/)[3]);
    sizes.set(line.slice(tab + 1), Number.isFinite(size) ? size : 0);
}

// Most recent commit date per path, from one walk of history.
const lastChanged = new Map();
let current = '';
for (const line of git(['log', '--name-only', '--format=@%cs']).split('\n')) {
    if (line.startsWith('@')) current = line.slice(1);
    else if (line && !lastChanged.has(line)) lastChanged.set(line, current);
}

const under = prefix => tracked.filter(file => file.startsWith(prefix));
const sum = files => files.reduce((total, file) => total + (sizes.get(file) ?? 0), 0);
const latest = files => files.map(file => lastChanged.get(file) ?? '').sort().at(-1) || '—';
const today = new Date();
const ageDays = date => (date === '—' ? Infinity : (today - new Date(`${date}T00:00:00Z`)) / 86_400_000);

function bytes(value) {
    if (value >= 1 << 20) return `${(value / (1 << 20)).toFixed(1)} MB`;
    if (value >= 1 << 10) return `${Math.round(value / (1 << 10))} KB`;
    return `${value} B`;
}

// Reference classes, strongest first. A reference from inside the item itself does not count.
const classes = [
    ['CI', ['.github']],
    ['hook', ['scripts/pre-commit', 'scripts/pre-push']],
    ['code', ['src', 'tests', 'scripts', 'tools', 'deploy', 'samples', ':!scripts/checks', ':!*.md']],
    ['check', ['scripts/checks', ':!*.md']],
    ['docs', ['*.md']],
];

function referencedBy(needle, ownPrefix) {
    const found = [];
    for (const [name, pathspec] of classes) {
        const files = lines(git(['grep', '-l', '-F', needle, '--', ...pathspec], { allowFailure: true }))
            .filter(file => !(ownPrefix && (file === ownPrefix || file.startsWith(ownPrefix))));
        if (files.length) found.push(name);
    }
    return found;
}

// Scripts are searched in one batch per class: `-o` reports which basename matched.
function scriptReferences(scripts) {
    const patterns = path.join(root, 'artifacts', 'repo-inventory-patterns.txt');
    fs.mkdirSync(path.dirname(patterns), { recursive: true });
    fs.writeFileSync(patterns, scripts.map(file => path.posix.basename(file)).join('\n') + '\n');
    const result = new Map(scripts.map(file => [file, []]));
    const byName = new Map(scripts.map(file => [path.posix.basename(file), file]));
    try {
        for (const [name, pathspec] of classes) {
            const out = git(['grep', '-o', '-F', '-f', patterns, '--', ...pathspec], { allowFailure: true });
            const seen = new Set();
            for (const line of lines(out)) {
                const colon = line.indexOf(':');
                const file = line.slice(0, colon);
                const script = byName.get(line.slice(colon + 1));
                if (!script || file === script || seen.has(script)) continue;
                seen.add(script);
                result.get(script).push(name);
            }
        }
    } finally {
        fs.rmSync(patterns, { force: true });
    }
    return result;
}

function propose(refs, date, { evidence = false } = {}) {
    const runtime = refs.some(ref => ref === 'CI' || ref === 'hook' || ref === 'code');
    if (runtime) return evidence ? 'Keep what CI reads; summarize the rest' : 'Keep';
    if (refs.includes('check')) return 'Review: only a check refers to it';
    if (refs.includes('docs')) return ageDays(date) > staleDays ? 'Review: docs only, stale' : 'Review: docs only';
    return 'Delete candidate: nothing refers to it';
}

// Decisions already recorded by the owner, keyed by the item column.
// Read without checking first: a separate existence check is a time-of-check race (CodeQL
// js/file-system-race), and a missing ledger simply means no decisions yet.
const decisions = new Map();
let existingLedger = '';
try {
    existingLedger = fs.readFileSync(ledgerPath, 'utf8');
} catch (error) {
    if (error.code !== 'ENOENT') throw error;
}
for (const line of existingLedger.split('\n')) {
    const cells = line.split('|').map(cell => cell.trim());
    if (cells.length < 4 || !cells[1].startsWith('`')) continue;
    const decision = cells[cells.length - 2];
    if (decision) decisions.set(cells[1], decision);
}

function table(headers, rows) {
    const keyed = rows.map(row => [...row, decisions.get(row[0]) ?? '']);
    return [`| ${[...headers, 'Decision'].join(' | ')} |`, `| ${[...headers, 'Decision'].map(() => ':---').join(' | ')} |`,
        ...keyed.map(row => `| ${row.join(' | ')} |`)].join('\n');
}

const refText = refs => refs.length ? refs.join(', ') : 'nothing';
const topFolders = [...new Set(tracked.filter(file => file.includes('/')).map(file => file.split('/')[0]))].sort();

const folderRows = topFolders.map(folder => {
    const files = under(`${folder}/`);
    const refs = referencedBy(`${folder}/`, `${folder}/`);
    const date = latest(files);
    return [`\`${folder}/\``, files.length, bytes(sum(files)), date, refText(refs), propose(refs, date)];
});

// Ignored folders that exist only on this machine.
function diskSize(directory) {
    let total = 0;
    const stack = [directory];
    while (stack.length) {
        const next = stack.pop();
        let entries;
        try { entries = fs.readdirSync(next, { withFileTypes: true }); } catch { continue; }
        for (const entry of entries) {
            const full = path.join(next, entry.name);
            if (entry.isDirectory()) stack.push(full);
            else if (entry.isFile()) { try { total += fs.statSync(full).size; } catch { /* removed while walking */ } }
        }
    }
    return total;
}
const localOnly = lines(git(['ls-files', '--others', '--ignored', '--exclude-standard', '--directory']))
    .map(entry => entry.replace(/\/$/, ''))
    .filter(entry => !entry.includes('/') && fs.statSync(path.join(root, entry), { throwIfNoEntry: false })?.isDirectory())
    .sort()
    .map(folder => [`\`${folder}/\` (untracked)`, bytes(diskSize(path.join(root, folder))), 'Local only: `git clean -ndX` previews removal']);

const subtreeRows = (parent, options = {}) => [...new Set(under(`${parent}/`).map(file => file.split('/').slice(0, 2).join('/'))
    .filter(entry => under(`${entry}/`).length > 0))].sort().map(entry => {
    const files = under(`${entry}/`);
    const refs = referencedBy(`${entry}/`, `${entry}/`);
    const date = latest(files);
    return [`\`${entry}/\``, files.length, bytes(sum(files)), date, refText(refs), propose(refs, date, options)];
});

const largeFileBytes = 1 << 20;
const largestFiles = tracked.map(file => [file, sizes.get(file) ?? 0]).filter(([, size]) => size >= largeFileBytes)
    .sort((a, b) => b[1] - a[1]).slice(0, 25)
    .map(([file, size]) => [`\`${file}\``, bytes(size), lastChanged.get(file) ?? '—', 'Review: large tracked file']);

const topScripts = tracked.filter(file => /^scripts\/[^/]+\.(?:ps1|mjs|cjs|js|sh)$/.test(file) || /^scripts\/pre-(?:commit|push)$/.test(file));
const scriptRefs = scriptReferences(topScripts);
const scriptRows = topScripts.sort().map(file => {
    const refs = scriptRefs.get(file);
    const date = lastChanged.get(file) ?? '—';
    return [`\`${file}\``, date, refText(refs), propose(refs, date)];
});

const compat = new Map();
for (const line of lines(git(['grep', '-h', '-o', '-E', 'COMPAT_BREAK: [0-9]+\\.[0-9]+', '--', 'src', 'scripts', 'tests'], { allowFailure: true }))) {
    const version = line.replace('COMPAT_BREAK: ', '');
    compat.set(version, (compat.get(version) ?? 0) + 1);
}
const compatRows = [...compat].sort(([a], [b]) => a.localeCompare(b, undefined, { numeric: true }))
    .map(([version, count]) => [`\`COMPAT_BREAK: ${version}\``, count,
        Number(version.split('.')[1]) <= 19 ? 'Review: older than v0.20, likely no remaining users' : 'Keep for now']);

const scriptSummary = scriptRows.reduce((counts, row) => {
    const key = row[3].split(':')[0];
    counts[key] = (counts[key] ?? 0) + 1;
    return counts;
}, {});

// HY09 dead-code baselines (build/analyzers/); each may only shrink.
const analyzerBaselines = [
    ['Roslyn dead code', 'dead-code-baseline.json'],
    ['InspectCode unused public code', 'inspectcode-baseline.json'],
    ['knip', 'knip-baseline.json'],
].map(([label, file]) => {
    const fullPath = path.join(root, 'build/analyzers', file);
    if (!fs.existsSync(fullPath)) return `${label}: no baseline`;
    const { total, counts } = JSON.parse(fs.readFileSync(fullPath, 'utf8'));
    const parts = Object.entries(counts).map(([rule, count]) => `${rule} ${count}`);
    return parts.length ? `${label} ${total} (${parts.join(', ')})` : `${label} ${total}`;
}).join('; ');

const ledger = `# Repository Hygiene Ledger

Generated by \`node scripts/repo-inventory.mjs\` on ${today.toISOString().slice(0, 10)}. Do not edit the
generated columns. Record your call in **Decision** (\`Keep\`, \`Summarize\`, \`Delete\` or a short note);
rerunning the generator keeps it. The [repository hygiene strategy](repository-hygiene-strategy.md)
explains the columns and how the ledger is used each release.

**Referenced by** is a text search, strongest first: \`CI\` (\`.github/\`), \`hook\` (git hooks), \`code\`
(\`src/\`, \`tests/\`, \`scripts/\`, \`tools/\`, \`deploy/\`, \`samples/\`), \`check\` (only \`scripts/checks/\`) and
\`docs\` (Markdown only). A mention in a comment counts as a reference, so \`Keep\` is a lower bound
for review, not proof of use. Folders that a runner walks as a whole (for example the sample runner over
\`samples/\`) show only their literal mentions, so confirm a sample set's \`Review\` or \`Delete\` against
the runner before acting. "Stale" means no commit in ${staleDays} days.

## Summary

- ${tracked.length} tracked files. ${topFolders.length} top-level folders, ${localOnly.length} untracked local folders.
- ${topScripts.length} top-level scripts: ${Object.entries(scriptSummary).map(([key, count]) => `${count} ${key}`).join(', ')}.
- ${[...compat.values()].reduce((a, b) => a + b, 0)} \`COMPAT_BREAK\` markers across ${compat.size} versions.
- Dead-code baselines: ${analyzerBaselines}.

## Top-level folders

${table(['Item', 'Files', 'Size', 'Last change', 'Referenced by', 'Proposed'], folderRows)}

## Local-only folders

${table(['Item', 'Size on disk', 'Proposed'], localOnly)}

## Docs subtrees

${table(['Item', 'Files', 'Size', 'Last change', 'Referenced by', 'Proposed'], subtreeRows('docs'))}

## Largest tracked files

The 25 largest tracked files of 1 MB or more.

${table(['Item', 'Size', 'Last change', 'Proposed'], largestFiles)}

## Certification results

${table(['Item', 'Files', 'Size', 'Last change', 'Referenced by', 'Proposed'], subtreeRows('certification-results', { evidence: true }))}

## Sample sets

${table(['Item', 'Files', 'Size', 'Last change', 'Referenced by', 'Proposed'], subtreeRows('samples'))}

## Top-level scripts

${table(['Item', 'Last change', 'Referenced by', 'Proposed'], scriptRows)}

## Compatibility markers

${table(['Item', 'Count', 'Proposed'], compatRows)}
`;

if (process.argv.includes('--stdout')) process.stdout.write(ledger);
else {
    fs.writeFileSync(ledgerPath, ledger);
    console.log(`Wrote ${path.relative(root, ledgerPath)} (${decisions.size} decisions kept).`);
}
