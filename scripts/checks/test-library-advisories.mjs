// #645: an advisory is reported once and blocks a release, but never stops the build or the tests.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { fileIssues, gate, mergeAdvisories, npmAdvisories, nugetAdvisories, validateAccepted } from '../library-advisories.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const url = id => `https://github.com/advisories/${id}`;
const nuget = nugetAdvisories([
  { project: 'src/A.csproj', id: 'Bad.Package', resolvedVersion: '1.0.0', vulnerabilities: [{ severity: 'High', advisoryurl: url('GHSA-aaaa-bbbb-cccc') }] },
  { project: 'src/B.csproj', id: 'Bad.Package', resolvedVersion: '1.0.0', vulnerabilities: [{ severity: 'High', advisoryurl: url('GHSA-aaaa-bbbb-cccc') }] },
]);
assert.deepEqual(nuget, [{ id: 'GHSA-aaaa-bbbb-cccc', ecosystem: 'NuGet', severity: 'high', url: url('GHSA-aaaa-bbbb-cccc'), packages: ['Bad.Package 1.0.0'] }]);
assert.throws(() => nugetAdvisories([{ id: 'Bad.Package', resolvedVersion: '1.0.0' }]), /Bad\.Package has no advisory/);

const npm = npmAdvisories({ auditReportVersion: 2, vulnerabilities: {
  inner: { name: 'inner', via: [{ name: 'inner', title: 'Bad inner', url: url('GHSA-dddd-eeee-ffff'), severity: 'moderate', range: '<2.0.0' }] },
  outer: { name: 'outer', via: ['inner'] }, // only reached through inner: the same advisory
} }, 'scripts/lint');
assert.deepEqual(npm.map(a => [a.id, a.ecosystem, a.severity, a.packages]), [['GHSA-dddd-eeee-ffff', 'npm', 'moderate', ['inner <2.0.0 (scripts/lint)']]]);
assert.deepEqual(npmAdvisories({ auditReportVersion: 2, vulnerabilities: {} }, 'scripts/lint'), []);
// A registry error is not a clean result.
assert.throws(() => npmAdvisories({ error: { code: 'ENOTFOUND' } }, 'scripts/lint'), /scripts\/lint.*no report/);
assert.throws(() => npmAdvisories({ auditReportVersion: 2, vulnerabilities: { loop: { name: 'loop', via: ['gone'] } } }, 'scripts/lint'), /names no advisory/);
assert.deepEqual(mergeAdvisories([nuget, npm, nuget]).map(a => a.id), ['GHSA-aaaa-bbbb-cccc', 'GHSA-dddd-eeee-ffff']);

// Release gate: only a written acceptance with an end date lets an advisory through, until that date.
const entry = { id: 'GHSA-aaaa-bbbb-cccc', packages: ['Bad.Package'], reason: 'The affected method is not called.', acceptedBy: 'Product Owner', accepted: '2027-01-02', until: '2027-01-31' };
const accepted = { schemaVersion: 1, accepted: [entry] };
assert.deepEqual(gate(nuget, { schemaVersion: 1, accepted: [] }, '2027-01-10').blocking.map(a => a.id), [entry.id]);
assert.deepEqual(gate(nuget, accepted, '2027-01-31').blocking, []);
assert.deepEqual(gate(nuget, accepted, '2027-02-01').blocking.map(a => a.reason), ['the acceptance ended on 2027-01-31']);
assert.equal(gate([...nuget, ...npm], accepted, '2027-01-10').blocking.length, 1, 'another advisory still blocks');
const wider = [{ ...nuget[0], packages: ['Bad.Package 1.0.0', 'Other.Package 3.0.0'] }];
assert.equal(gate(wider, accepted, '2027-01-10').blocking[0].reason, 'the acceptance does not cover Other.Package');
for (const [change, pattern] of [
  [{ reason: ' ' }, /reason/], [{ acceptedBy: undefined }, /acceptedBy/], [{ until: undefined }, /until/],
  [{ until: '2027-02-30' }, /until/], [{ until: '2027-01-01' }, /ends before/], [{ id: 'CVE-1' }, /id/], [{ packages: [] }, /packages/],
]) assert.throws(() => validateAccepted({ schemaVersion: 1, accepted: [{ ...entry, ...change }] }), pattern);
assert.throws(() => validateAccepted({ schemaVersion: 1, accepted: [entry, entry] }), /twice/);
validateAccepted(JSON.parse(readFileSync(path.join(root, 'scripts/accepted-advisories.json'), 'utf8')));

// One issue per advisory: not again the next night, for the second branch, or after it was closed.
const issues = [];
const gh = (args, input) => {
  if (args.includes('POST')) { issues.push({ ...JSON.parse(input), state: 'open' }); return '{}'; }
  assert.ok(args.at(-1).includes('state=all') && args.includes('--paginate'), args.join(' '));
  return JSON.stringify([issues]);
};
const reports = [{ branch: 'main', commit: 'a'.repeat(40), advisories: nuget }, { branch: 'release/v0.25.0', commit: 'b'.repeat(40), advisories: [...nuget, ...npm] }];
assert.equal(fileIssues('owner/repo', reports, gh).length, 2);
assert.match(issues[0].title, /Bad\.Package.*GHSA-aaaa-bbbb-cccc/);
assert.match(issues[0].body, /main[\s\S]*release\/v0\.25\.0/);
assert.equal(fileIssues('owner/repo', reports, gh).length, 0);
issues[0].state = 'closed';
assert.equal(fileIssues('owner/repo', reports, gh).length, 0);

// The real command line, as the release uses it.
const temporary = mkdtempSync(path.join(os.tmpdir(), 'library-advisories-'));
try {
  const report = path.join(temporary, 'report.json'), list = path.join(temporary, 'accepted.json');
  const run = advisories => {
    writeFileSync(report, JSON.stringify({ schemaVersion: 1, branch: 'main', commit: 'a'.repeat(40), advisories }));
    writeFileSync(list, JSON.stringify({ schemaVersion: 1, accepted: [] }));
    return spawnSync(process.execPath, [path.join(root, 'scripts/library-advisories.mjs'), 'gate', report, list], { encoding: 'utf8', windowsHide: true });
  };
  assert.equal(run([]).status, 0);
  const blocked = run(nuget);
  assert.equal(blocked.status, 1);
  assert.match(blocked.stderr, /GHSA-aaaa-bbbb-cccc/);
} finally { rmSync(temporary, { recursive: true, force: true }); }

// NU1901-NU1904 stay visible as warnings in every build, and nothing else is relaxed.
const props = readFileSync(path.join(root, 'Directory.Build.props'), 'utf8');
assert.match(props, /<TreatWarningsAsErrors>true<\/TreatWarningsAsErrors>/);
assert.match(props, /<WarningsNotAsErrors>\$\(WarningsNotAsErrors\);NU1901;NU1902;NU1903;NU1904<\/WarningsNotAsErrors>/);
assert.doesNotMatch(props, /<(?:NoWarn|NuGetAudit|NuGetAuditLevel)>/);
const workflow = name => readFileSync(path.join(root, '.github/workflows', name), 'utf8');
assert.doesNotMatch(workflow('ci.yml'), /npm audit|Test-VulnerablePackages/, 'a push does not wait for advisories');
assert.match(workflow('tag-release.yml'), /library-advisories\.mjs', 'gate'/);
assert.match(workflow('library-advisories.yml'), /schedule:/);
assert.doesNotMatch(workflow('nightly-tests.yml'), /schedule:/, 'the scheduler requests Nightly Tests on the active release branch');
console.log('Library advisories: one issue each, a release gate with end dates, and no effect on builds and tests passed.');
