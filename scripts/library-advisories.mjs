// #645: known advisories in NuGet and npm packages. Reported daily, one issue each, and checked at a
// release. Builds and tests do not depend on them: a new advisory says nothing about our code.
//   audit <root> <report.json>              list the advisories of a restored checkout
//   gate <report.json> [accepted.json]      exit 1 for each advisory that is not accepted today
//   issues <owner/repo> <report.json>...    open an issue for each advisory that has none
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const scripts = path.dirname(fileURLToPath(import.meta.url));
export const label = 'library-advisory';
const advisoryId = /GHSA(?:-[0-9a-z]{4}){3}/i;
const packageName = entry => entry.split(' ')[0];

function advisory(url, ecosystem, severity, entry) {
  const id = advisoryId.exec(url ?? '')?.[0] ?? url;
  if (!id) throw new Error(`${entry} has no advisory address.`);
  return { id, ecosystem, severity: String(severity ?? 'unknown').toLowerCase(), url, packages: [entry] };
}

export function mergeAdvisories(lists) {
  const merged = new Map();
  for (const item of lists.flat()) {
    const known = merged.get(item.id);
    if (known) known.packages = [...new Set([...known.packages, ...item.packages])].sort();
    else merged.set(item.id, structuredClone(item));
  }
  return [...merged.values()].sort((a, b) => a.id.localeCompare(b.id));
}

export function nugetAdvisories(findings) {
  return mergeAdvisories(findings.map(finding => {
    const entry = `${finding.id} ${finding.resolvedVersion}`;
    const found = finding.vulnerabilities ?? [];
    if (!found.length) throw new Error(`${finding.id} has no advisory in the NuGet report.`);
    return found.map(item => advisory(item.advisoryurl, 'NuGet', item.severity, entry));
  }));
}

export function npmAdvisories(report, folder) {
  if (!report?.auditReportVersion || !report.vulnerabilities) throw new Error(`${folder}: npm audit gave no report.`);
  const packages = Object.values(report.vulnerabilities);
  for (const item of packages) for (const via of item.via)
    if (typeof via === 'string' && !report.vulnerabilities[via]) throw new Error(`${folder}: ${item.name} names no advisory.`);
  return mergeAdvisories(packages.flatMap(item => item.via.filter(via => typeof via !== 'string')
    .map(via => advisory(via.url, 'npm', via.severity, `${via.name} ${via.range} (${folder})`))));
}

const isDate = value => /^\d{4}-\d\d-\d\d$/.test(value ?? '') && !Number.isNaN(Date.parse(value)) &&
  new Date(value).toISOString().slice(0, 10) === value;

export function validateAccepted(list) {
  if (list?.schemaVersion !== 1 || !Array.isArray(list.accepted)) throw new Error('Invalid list of accepted advisories.');
  const seen = new Set();
  for (const item of list.accepted) {
    const fail = field => { throw new Error(`Accepted advisory ${item.id}: ${field}`); };
    if (!new RegExp(`^${advisoryId.source}$`, 'i').test(item.id ?? '')) fail('id must be a GHSA number.');
    if (seen.has(item.id)) fail('is listed twice.');
    seen.add(item.id);
    if (!Array.isArray(item.packages) || !item.packages.length) fail('packages is required.');
    for (const field of ['reason', 'acceptedBy']) if (!item[field]?.trim()) fail(`${field} is required.`);
    for (const field of ['accepted', 'until']) if (!isDate(item[field])) fail(`${field} must be a date (YYYY-MM-DD).`);
    if (item.until < item.accepted) fail('ends before it starts.');
  }
  return list;
}

// `until` is the last day (UTC) on which the advisory may ship.
export function gate(advisories, list, today) {
  validateAccepted(list);
  const blocking = [], allowed = [];
  for (const item of advisories) {
    const acceptance = list.accepted.find(entry => entry.id === item.id);
    const uncovered = acceptance && item.packages.map(packageName).filter(name => !acceptance.packages.includes(name));
    const reason = !acceptance ? 'not accepted'
      : acceptance.until < today ? `the acceptance ended on ${acceptance.until}`
      : uncovered.length ? `the acceptance does not cover ${[...new Set(uncovered)].join(', ')}` : null;
    if (reason) blocking.push({ ...item, reason });
    else allowed.push({ ...item, until: acceptance.until });
  }
  return { blocking, allowed };
}

function run(command, args, options = {}) {
  const result = spawnSync(command, args, { encoding: 'utf8', windowsHide: true, timeout: 600000, maxBuffer: 64 * 1024 * 1024, ...options });
  if (result.error) throw result.error;
  return result;
}

const github = (args, input) => {
  const result = run('gh', args, { input, timeout: 60000 });
  if (result.status !== 0) throw new Error(`gh failed: ${result.stderr}`);
  return result.stdout;
};

export function fileIssues(repository, reports, gh = github) {
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository ?? '')) throw new Error('A repository owner/name is required.');
  const marker = id => `<!-- library-advisory:${id} -->`;
  // Closed issues count too: main keeps the old package until the next release.
  const known = JSON.parse(gh(['api', '--paginate', '--slurp', `repos/${repository}/issues?state=all&labels=${label}&per_page=100`])).flat();
  const found = mergeAdvisories(reports.map(report => report.advisories))
    .filter(item => !known.some(issue => issue.body?.includes(marker(item.id))));
  for (const item of found) {
    const where = reports.flatMap(report => report.advisories.filter(other => other.id === item.id)
      .map(other => `- \`${report.branch}\` at ${report.commit}: ${other.packages.join(', ')}`));
    const names = [...new Set(item.packages.map(packageName))];
    const body = [`${item.url} (${item.ecosystem}, ${item.severity})`, '', ...where, '',
      'Builds and tests continue. A release stops until the package is updated, or the advisory is accepted with a reason and an end date in `scripts/accepted-advisories.json`. The steps are in `SECURITY.md` section 14.1.',
      '', marker(item.id)].join('\n');
    gh(['api', '--method', 'POST', `repos/${repository}/issues`, '--input', '-'],
      JSON.stringify({ title: `Library advisory: ${names.join(', ')} (${item.id})`, body, labels: [label] }));
  }
  return found;
}

export function audit(root) {
  const temporary = mkdtempSync(path.join(os.tmpdir(), 'library-advisories-'));
  try {
    const output = path.join(temporary, 'nuget.json');
    const nuget = run('pwsh', ['-NoProfile', '-File', path.join(scripts, 'Test-VulnerablePackages.ps1'), '-Root', root, '-ReportPath', output], { timeout: 1200000 });
    if (nuget.status !== 0) throw new Error(`The NuGet check did not run: ${nuget.stdout}${nuget.stderr}`);
    const folders = run('git', ['-C', root, 'ls-files', '--', '*package-lock.json']).stdout.split('\n').filter(Boolean).map(file => path.posix.dirname(file));
    if (!folders.length) throw new Error('No npm lock files found.');
    const npm = folders.map(folder => {
      // npm is a .cmd file on Windows, which only a shell can start.
      const options = { cwd: path.join(root, folder), timeout: 120000, shell: true };
      const attempt = () => { try { return JSON.parse(run('npm audit --json --package-lock-only', [], options).stdout); } catch { return null; } };
      const report = attempt();
      return npmAdvisories(report?.auditReportVersion ? report : attempt(), folder);
    });
    const git = (...args) => run('git', ['-C', root, ...args]).stdout.trim();
    return { schemaVersion: 1, branch: process.env.ADVISORY_BRANCH || git('branch', '--show-current') || 'detached', commit: git('rev-parse', 'HEAD'),
      advisories: mergeAdvisories([nugetAdvisories(JSON.parse(readFileSync(output, 'utf8'))), ...npm]) };
  } finally { rmSync(temporary, { recursive: true, force: true }); }
}

const line = item => `${item.id} (${item.ecosystem}, ${item.severity}): ${item.packages.join(', ')}`;
const readReport = file => {
  const report = JSON.parse(readFileSync(file, 'utf8'));
  if (report.schemaVersion !== 1 || !Array.isArray(report.advisories)) throw new Error(`Invalid advisory report: ${file}`);
  return report;
};

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const [command, first, ...rest] = process.argv.slice(2);
  try {
    if (command === 'audit' && first && rest.length === 1) {
      const report = audit(path.resolve(first));
      mkdirSync(path.dirname(path.resolve(rest[0])), { recursive: true });
      writeFileSync(rest[0], JSON.stringify(report, null, 2) + '\n');
      console.log(`${report.branch} at ${report.commit}: ${report.advisories.length} known advisories.`);
      for (const item of report.advisories) console.log(`- ${line(item)}`);
    } else if (command === 'gate' && first && rest.length <= 1) {
      const list = JSON.parse(readFileSync(rest[0] ?? path.join(scripts, 'accepted-advisories.json'), 'utf8'));
      const result = gate(readReport(first).advisories, list, new Date().toISOString().slice(0, 10));
      for (const item of result.allowed) console.log(`Accepted until ${item.until}: ${line(item)}`);
      for (const item of result.blocking) console.error(`Blocks the release (${item.reason}): ${line(item)}`);
      if (result.blocking.length) process.exitCode = 1;
      else console.log('No advisory blocks this release.');
    } else if (command === 'issues' && first && rest.length) {
      const opened = fileIssues(first, rest.map(readReport));
      console.log(`${opened.length} new advisory issues.`);
      for (const item of opened) console.log(`- ${line(item)}`);
    } else throw new Error('Usage: library-advisories.mjs audit <root> <report.json> | gate <report.json> [accepted.json] | issues <owner/repo> <report.json>...');
  } catch (error) {
    console.error(error.message);
    process.exitCode = 2;
  }
}
