#!/usr/bin/env node
// HY09 dead-code report for TypeScript and JavaScript. Runs the pinned knip
// (scripts/knip/package.json; install with npm ci --prefix scripts/knip) once per project with that
// project's config in scripts/knip/, and lists unused files, exports, types and dependencies.
//
//   node scripts/Measure-Knip.mjs            print the findings and counts
//   node scripts/Measure-Knip.mjs --write    also rewrite build/analyzers/knip-baseline.json
//   node scripts/Measure-Knip.mjs --check    fail when a finding is not in the baseline
//
// Scope: the VS Code extension and its results webview (ui/), the two packages with an ordinary
// import graph. The Portal and report-runtime browser sources are left out: they have no package,
// compile-browser.mjs resolves their imports through generated host copies that knip cannot
// follow, and many are loaded by <script> tags, so knip would report most of them as unused.
// tsconfig.browser-build.json's noUnusedLocals already covers unused code inside those files.
import { spawnSync } from 'node:child_process';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const knip = path.join(root, 'scripts/knip/node_modules/knip/bin/knip.js');
const baselinePath = path.join(root, 'build/analyzers/knip-baseline.json');
const projects = [
  { name: 'vscode-extension', directory: 'src/etl-sql-vscode', config: 'scripts/knip/vscode-extension.json' },
  { name: 'vscode-ui', directory: 'src/etl-sql-vscode/ui', config: 'scripts/knip/vscode-ui.json' },
];
const kinds = ['files', 'dependencies', 'devDependencies', 'unlisted', 'unresolved', 'exports', 'types', 'enumMembers', 'duplicates'];
const write = process.argv.includes('--write');
const check = process.argv.includes('--check');

if (!existsSync(knip)) throw new Error('knip is not installed. Run npm ci --prefix scripts/knip.');

const findings = [];
for (const project of projects) {
  const cwd = path.join(root, project.directory);
  const result = spawnSync(process.execPath, [knip, '--no-progress', '--reporter', 'json', '--no-exit-code',
    '--config', path.join(root, project.config)], { cwd, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, windowsHide: true });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`knip failed for ${project.name} (exit ${result.status}):\n${result.stderr}`);
  const { issues } = JSON.parse(result.stdout);
  for (const issue of issues) {
    const file = `${project.directory}/${issue.file}`;
    for (const kind of kinds) {
      for (const item of issue[kind] ?? []) {
        const name = Array.isArray(item) ? item.map(i => i.name).join(', ') : item.name;
        findings.push({ project: project.name, kind, file, name: kind === 'files' ? '' : name });
      }
    }
  }
}
findings.sort((a, b) => a.file.localeCompare(b.file) || a.kind.localeCompare(b.kind) || a.name.localeCompare(b.name));
const key = f => `${f.project}|${f.kind}|${f.file}|${f.name}`;
const counts = Object.fromEntries(kinds.map(kind => [kind, findings.filter(f => f.kind === kind).length]).filter(([, n]) => n > 0));

for (const f of findings) console.log(`${f.kind.padEnd(16)}${f.file}${f.name ? `  ${f.name}` : ''}`);
console.log(`\nknip findings: ${findings.length} (${Object.entries(counts).map(([k, n]) => `${k} ${n}`).join(', ') || 'none'})`);

if (write) {
  writeFileSync(baselinePath, JSON.stringify({ schemaVersion: 1, total: findings.length, counts, findings }, null, 2) + '\n');
  console.log(`Wrote ${path.relative(root, baselinePath)}.`);
}
if (check) {
  if (!existsSync(baselinePath)) throw new Error('No baseline; run with --write first.');
  const known = new Set(JSON.parse(readFileSync(baselinePath, 'utf8')).findings.map(key));
  const added = findings.filter(f => !known.has(key(f)));
  if (added.length > 0) {
    console.error(`\n${added.length} new knip finding(s) not in the baseline:`);
    for (const f of added) console.error(`  ${f.kind}  ${f.file}  ${f.name}`);
    process.exit(1);
  }
  const gone = known.size - (findings.length - added.length);
  console.log(`No new findings.${gone > 0 ? ` ${gone} baseline finding(s) are gone; rerun with --write to shrink the baseline.` : ''}`);
}
