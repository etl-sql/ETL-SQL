#!/usr/bin/env node
// HY09 report of public members and types nothing in the solution uses, from JetBrains InspectCode.
// Only UnusedMember.Global and UnusedType.Global are kept: Measure-DeadCode.mjs covers private
// members.
//
//   node scripts/Measure-InspectCode.mjs                 build, inspect, print the findings
//   node scripts/Measure-InspectCode.mjs --write         also rewrite build/analyzers/inspectcode-baseline.json
//   node scripts/Measure-InspectCode.mjs --check         fail when a finding is not in the baseline
//   --sarif <file>                                       read an existing InspectCode SARIF report
//
// License (owner decision 2026-12-02, AGENTS.md section 11 exception): ReSharper Command Line Tools
// is proprietary JetBrains software, free to use but not to redistribute. It is approved for
// development use only and is never part of this repository or the product: it is not in
// .config/dotnet-tools.json, so dotnet tool restore never fetches it. This script installs the
// pinned version from NuGet into a per-user cache outside the repository, only when someone runs
// it. Running it means accepting the JetBrains license whose path it prints. Only the report's findings
// (our own analysis output) are committed.
//
// Treat findings as candidates. Members reached only by reflection, serialization, DI, Razor,
// test frameworks or the ETL-SQL.Infrastructure.* projects (outside ETL-SQL.slnx, so InspectCode
// reads them as compiled assemblies) are reported as unused. Inspection takes several minutes;
// do not edit sources while it runs, or it fails with "Declaration not found".
import { spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const toolVersion = '2026.3.0.2';
const root = fileURLToPath(new URL('../', import.meta.url));
const toolPath = path.join(os.homedir(), '.cache', 'etl-sql', 'resharper-clt', toolVersion);
// The license text ships inside the NuGet package; dotnet tool install unpacks it here.
const licenseFile = path.join(toolPath, '.store', 'jetbrains.resharper.globaltools', toolVersion,
  'jetbrains.resharper.globaltools', toolVersion, 'tools', 'net10.0', 'any', 'License', 'resharper_clt_license.md');
const baselinePath = path.join(root, 'build/analyzers/inspectcode-baseline.json');
const rules = ['UnusedMember.Global', 'UnusedType.Global'];
const args = process.argv.slice(2);
const write = args.includes('--write');
const check = args.includes('--check');
const sarifIndex = args.indexOf('--sarif');
let sarif = sarifIndex >= 0 ? args[sarifIndex + 1] : null;
if (sarifIndex >= 0 && !sarif) throw new Error('--sarif needs a file path.');

function run(command, commandArgs) {
  const result = spawnSync(command, commandArgs, { cwd: root, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, windowsHide: true });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`${path.basename(command)} ${commandArgs[0]} failed (exit ${result.status}):\n${(result.stdout + result.stderr).slice(-4000)}`);
}

function jb() {
  const executable = path.join(toolPath, process.platform === 'win32' ? 'jb.exe' : 'jb');
  if (!existsSync(executable)) {
    if (path.relative(root, toolPath).split(path.sep)[0] !== '..') throw new Error('The InspectCode cache must be outside the repository.');
    console.log(`Installing JetBrains ReSharper Command Line Tools ${toolVersion} into ${toolPath}.`);
    run('dotnet', ['tool', 'install', 'JetBrains.ReSharper.GlobalTools', '--version', toolVersion, '--tool-path', toolPath]);
  }
  return executable;
}

let temporary = null;
if (!sarif) {
  console.log('InspectCode is proprietary JetBrains software (ReSharper Command Line Tools), approved here for\n' +
    'development use only. Installing or running it means accepting its license, which ships in the\n' +
    'JetBrains.ReSharper.GlobalTools NuGet package. Do not copy the tool or its files into the repository.');
  const executable = jb();
  console.log(`License: ${existsSync(licenseFile) ? licenseFile : 'see the JetBrains.ReSharper.GlobalTools package'}\n`);
  temporary = mkdtempSync(path.join(os.tmpdir(), 'inspectcode-'));
  sarif = path.join(temporary, 'inspect.sarif');
  run('dotnet', ['build', 'ETL-SQL.slnx', '-c', 'Debug', '-nologo', '-v:q']);
  run(executable, ['inspectcode', 'ETL-SQL.slnx', '--no-build', '--swea', '--severity=SUGGESTION', '--format=Sarif',
    `--output=${sarif}`, '--verbosity=WARN']);
}

try {
  const report = JSON.parse(readFileSync(sarif, 'utf8'));
  const findings = new Map();
  for (const result of report.runs[0].results) {
    if (!rules.includes(result.ruleId)) continue;
    const file = result.locations[0].physicalLocation.artifactLocation.uri;
    const finding = { rule: result.ruleId, file, message: result.message.text };
    findings.set(`${finding.rule}|${file}|${finding.message}`, finding);
  }
  const sorted = [...findings.values()].sort((a, b) => a.file.localeCompare(b.file) || a.rule.localeCompare(b.rule) || a.message.localeCompare(b.message));
  const counts = Object.fromEntries(rules.map(rule => [rule, sorted.filter(f => f.rule === rule).length]));
  for (const f of sorted) console.log(`${f.rule.padEnd(21)}${f.file}  ${f.message}`);
  console.log(`\nInspectCode unused public code: ${sorted.length} (${rules.map(rule => `${rule} ${counts[rule]}`).join(', ')})`);

  if (write) {
    writeFileSync(baselinePath, JSON.stringify({ schemaVersion: 1, tool: `JetBrains ReSharper Command Line Tools ${toolVersion}`, total: sorted.length, counts, findings: sorted }, null, 2) + '\n');
    console.log(`Wrote ${path.relative(root, baselinePath)}.`);
  }
  if (check) {
    if (!existsSync(baselinePath)) throw new Error('No baseline; run with --write first.');
    const key = f => `${f.rule}|${f.file}|${f.message}`;
    const known = new Set(JSON.parse(readFileSync(baselinePath, 'utf8')).findings.map(key));
    const added = sorted.filter(f => !known.has(key(f)));
    if (added.length > 0) {
      console.error(`\n${added.length} new InspectCode finding(s) not in the baseline:`);
      for (const f of added) console.error(`  ${f.rule}  ${f.file}  ${f.message}`);
      process.exitCode = 1;
    } else {
      const gone = known.size - sorted.length;
      console.log(`No new findings.${gone > 0 ? ` ${gone} baseline finding(s) are gone; rerun with --write to shrink the baseline.` : ''}`);
    }
  }
} finally {
  if (temporary) rmSync(temporary, { recursive: true, force: true });
}
