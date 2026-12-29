#!/usr/bin/env node
// HY09 dead-code report for C#. Rebuilds the solution with ReportDeadCode=true, which loads
// build/analyzers/dead-code.globalconfig (IDE0051 unused private members, IDE0052 private members
// whose value is never read, CA1812 internal classes never instantiated) as warnings, and lists
// each finding once.
//
//   node scripts/Measure-DeadCode.mjs            print the findings and counts
//   node scripts/Measure-DeadCode.mjs --write    also rewrite build/analyzers/dead-code-baseline.json
//   node scripts/Measure-DeadCode.mjs --check    fail when a finding is not in the baseline
//   --log <file>                                 parse an existing build log instead of building
//
// Findings are keyed by rule, file and member, not line, so unrelated edits do not churn the
// baseline. CA1812 is counted for src/ only (see parse below). The build is --no-incremental: an up-to-date project would not report its warnings.
// Prepare browser assets first (node scripts/sync-assets.js), as for any build.
import { spawnSync } from 'node:child_process';
import { readFileSync, writeFileSync, existsSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const baselinePath = path.join(root, 'build/analyzers/dead-code-baseline.json');
const rules = ['IDE0051', 'IDE0052', 'CA1812'];
const args = process.argv.slice(2);
const write = args.includes('--write');
const check = args.includes('--check');
const logIndex = args.indexOf('--log');
const logFile = logIndex >= 0 ? args[logIndex + 1] : null;
if (logIndex >= 0 && !logFile) throw new Error('--log needs a file path.');

function build() {
  const result = spawnSync('dotnet', ['build', path.join(root, 'ETL-SQL.slnx'), '-c', 'Debug', '--no-incremental',
    '-p:ReportDeadCode=true', '-nologo', '-clp:NoSummary', '-v:q'], { cwd: root, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, windowsHide: true });
  if (result.error) throw result.error;
  const output = `${result.stdout}\n${result.stderr}`;
  if (result.status !== 0) {
    process.stderr.write(output.split(/\r?\n/).filter(line => / error /.test(line)).slice(0, 20).join('\n') + '\n');
    throw new Error(`dotnet build failed with exit code ${result.status}; the report needs a successful build.`);
  }
  return output;
}

const warning = new RegExp(String.raw`^(.+?)\(\d+,\d+\): warning (${rules.join('|')}): (.*?)(?: \(https?://[^)]*\))?(?: \[[^\]]*\])?$`);
function parse(output) {
  const findings = new Map();
  for (const line of output.split(/\r?\n/)) {
    const match = warning.exec(line.trim());
    if (!match) continue;
    const [, file, rule, message] = match;
    const relative = path.relative(root, path.resolve(root, file)).split(path.sep).join('/');
    const member = /'([^']+)'/.exec(message)?.[1] ?? message;
    // CA1812 cannot see a type created by JSON deserialization or dependency injection, which is
    // how test projects create almost all of their private types, so it is counted for src/ only.
    if (rule === 'CA1812' && !relative.startsWith('src/')) continue;
    const finding = { rule, file: relative, member };
    findings.set(`${rule}|${relative}|${member}`, finding);
  }
  return [...findings.values()].sort((a, b) => a.file.localeCompare(b.file) || a.rule.localeCompare(b.rule) || a.member.localeCompare(b.member));
}

const findings = parse(logFile ? readFileSync(logFile, 'utf8') : build());
const counts = Object.fromEntries(rules.map(rule => [rule, findings.filter(f => f.rule === rule).length]));
for (const f of findings) console.log(`${f.rule}  ${f.file}  ${f.member}`);
console.log(`\nDead-code findings: ${findings.length} (${rules.map(rule => `${rule} ${counts[rule]}`).join(', ')})`);

if (write) {
  writeFileSync(baselinePath, JSON.stringify({ schemaVersion: 1, total: findings.length, counts, findings }, null, 2) + '\n');
  console.log(`Wrote ${path.relative(root, baselinePath)}.`);
}
if (check) {
  if (!existsSync(baselinePath)) throw new Error('No baseline; run with --write first.');
  const baseline = JSON.parse(readFileSync(baselinePath, 'utf8'));
  const known = new Set(baseline.findings.map(f => `${f.rule}|${f.file}|${f.member}`));
  const added = findings.filter(f => !known.has(`${f.rule}|${f.file}|${f.member}`));
  if (added.length > 0) {
    console.error(`\n${added.length} new dead-code finding(s) not in the baseline:`);
    for (const f of added) console.error(`  ${f.rule}  ${f.file}  ${f.member}`);
    process.exit(1);
  }
  const fixed = baseline.findings.length - (findings.length - added.length);
  console.log(`No new findings.${fixed > 0 ? ` ${fixed} baseline finding(s) are gone; rerun with --write to shrink the baseline.` : ''}`);
}
