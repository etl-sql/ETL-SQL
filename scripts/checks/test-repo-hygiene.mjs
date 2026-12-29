// HY10: repository hygiene gate passes on this repository and fails on a fixture for every rule.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkRepoHygiene } from '../check-repo-hygiene.mjs';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');

function git(cwd, args) {
  const result = spawnSync('git', args, { cwd, encoding: 'utf8', windowsHide: true });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`git ${args.join(' ')} failed: ${result.stderr}`);
  return result.stdout.trim();
}

function writeFiles(root, files) {
  for (const [rel, content] of Object.entries(files)) {
    const full = path.join(root, rel);
    if (content === null) {
      fs.rmSync(full, { force: true });
      continue;
    }
    fs.mkdirSync(path.dirname(full), { recursive: true });
    fs.writeFileSync(full, content);
  }
}

function createFixtureRepo(extraFiles = {}) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'etlsql-hy10-'));
  git(root, ['init', '-q']);
  git(root, ['config', 'user.email', 'test@example.com']);
  git(root, ['config', 'user.name', 'Test']);

  const baseFiles = {
    'README.md': 'References src/, scripts/, build/, certification-results/ and scripts/used.mjs.\n',
    'src/app.cs': '// app\n',
    'scripts/used.mjs': 'console.log("ok");\n',
    'scripts/repo-hygiene-allowlist.json': JSON.stringify({
      schemaVersion: 1,
      maxFileBytes: 1024,
      largeFiles: [],
      certificationResults: ['certification-results/baseline-smoke.json'],
    }, null, 2) + '\n',
    'certification-results/baseline-smoke.json': '{}\n',
    'build/analyzers/dead-code-baseline.json': JSON.stringify({
      schemaVersion: 1,
      total: 2,
      counts: { IDE0051: 2 },
      findings: [
        { rule: 'IDE0051', file: 'src/a.cs', member: 'A' },
        { rule: 'IDE0051', file: 'src/b.cs', member: 'B' },
      ],
    }, null, 2) + '\n',
    'build/analyzers/knip-baseline.json': JSON.stringify({
      schemaVersion: 1,
      total: 1,
      counts: { exports: 1 },
      findings: [{ project: 'ext', kind: 'exports', file: 'src/a.ts', name: 'x' }],
    }, null, 2) + '\n',
    ...extraFiles,
  };

  writeFiles(root, baseFiles);
  git(root, ['add', '-A']);
  git(root, ['commit', '-q', '-m', 'base']);
  return root;
}

const tempRoots = [];
try {
  // 0. Real repository passes the gate cleanly.
  const repoProblems = checkRepoHygiene(repository);
  assert.deepEqual(repoProblems, [], `Expected clean repository, got:\n${repoProblems.join('\n')}`);

  // 1. Clean fixture passes.
  const clean = createFixtureRepo();
  tempRoots.push(clean);
  assert.deepEqual(checkRepoHygiene(clean), []);

  // 2. Unreferenced top-level folder fails, and passes once referenced.
  const folderRepo = createFixtureRepo({ 'orphan-dir/note.txt': 'unreferenced\n' });
  tempRoots.push(folderRepo);
  const folderProblems = checkRepoHygiene(folderRepo);
  assert.equal(folderProblems.length, 1, folderProblems.join('\n'));
  assert.match(folderProblems[0], /\[unreferenced-folder\].*orphan-dir\//);
  writeFiles(folderRepo, {
    'README.md': 'References src/, scripts/, build/, certification-results/, orphan-dir/ and scripts/used.mjs.\n',
  });
  assert.deepEqual(checkRepoHygiene(folderRepo), []);

  // 3. Unreferenced top-level script fails, and passes once referenced.
  const scriptRepo = createFixtureRepo({ 'scripts/unused-helper.mjs': 'console.log(1);\n' });
  tempRoots.push(scriptRepo);
  const scriptProblems = checkRepoHygiene(scriptRepo);
  assert.equal(scriptProblems.length, 1, scriptProblems.join('\n'));
  assert.match(scriptProblems[0], /\[unreferenced-script\].*scripts\/unused-helper\.mjs/);
  writeFiles(scriptRepo, {
    'README.md': 'References src/, scripts/, build/, certification-results/, scripts/used.mjs and scripts/unused-helper.mjs.\n',
  });
  assert.deepEqual(checkRepoHygiene(scriptRepo), []);

  // 4. Committed run output fails for TestResults/, *.trx, release-validation/, scratch/, and raw certification-results/.
  for (const [badFile, expected] of [
    ['src/TestResults/out.xml', /TestResults/],
    ['src/run.trx', /\.trx/],
    ['release-validation/preflight.json', /release-validation/],
    ['scratch/debug.log', /scratch/],
    ['certification-results/2026-12-03-raw/log.txt', /certification-results/],
  ]) {
    const runRepo = createFixtureRepo({
      [badFile]: 'output\n',
      'README.md': 'References src/, scripts/, build/, certification-results/, release-validation/, scratch/ and scripts/used.mjs.\n',
    });
    tempRoots.push(runRepo);
    const problems = checkRepoHygiene(runRepo);
    assert.ok(problems.some(p => p.includes('[run-output]') && expected.test(p)),
      `Expected [run-output] for ${badFile}, got: ${problems.join('\n')}`);
  }

  // 5. Large tracked file over limit without allowlist fails, and passes once allowlisted.
  const largeRepo = createFixtureRepo({ 'src/big.bin': Buffer.alloc(2048, 0x41) });
  tempRoots.push(largeRepo);
  const largeProblems = checkRepoHygiene(largeRepo);
  assert.equal(largeProblems.length, 1, largeProblems.join('\n'));
  assert.match(largeProblems[0], /\[large-file\].*src\/big\.bin/);
  writeFiles(largeRepo, {
    'scripts/repo-hygiene-allowlist.json': JSON.stringify({
      schemaVersion: 1,
      maxFileBytes: 1024,
      largeFiles: [{ path: 'src/big.bin', reason: 'fixture test' }],
      certificationResults: ['certification-results/baseline-smoke.json'],
    }, null, 2) + '\n',
  });
  assert.deepEqual(checkRepoHygiene(largeRepo), []);

  // 6. Baseline ratchet: raising analyzer or knip baseline count fails; shrinking passes.
  const ratchetRepo = createFixtureRepo();
  tempRoots.push(ratchetRepo);
  const baseSha = git(ratchetRepo, ['rev-parse', 'HEAD']);
  writeFiles(ratchetRepo, {
    'build/analyzers/dead-code-baseline.json': JSON.stringify({
      schemaVersion: 1,
      total: 3,
      counts: { IDE0051: 3 },
      findings: [
        { rule: 'IDE0051', file: 'src/a.cs', member: 'A' },
        { rule: 'IDE0051', file: 'src/b.cs', member: 'B' },
        { rule: 'IDE0051', file: 'src/c.cs', member: 'C' },
      ],
    }, null, 2) + '\n',
    'build/analyzers/knip-baseline.json': JSON.stringify({
      schemaVersion: 1,
      total: 2,
      counts: { exports: 2 },
      findings: [
        { project: 'ext', kind: 'exports', file: 'src/a.ts', name: 'x' },
        { project: 'ext', kind: 'exports', file: 'src/b.ts', name: 'y' },
      ],
    }, null, 2) + '\n',
  });
  const ratchetProblems = checkRepoHygiene(ratchetRepo, { baseRef: baseSha });
  assert.equal(ratchetProblems.length, 2, ratchetProblems.join('\n'));
  assert.match(ratchetProblems[0], /\[baseline-ratchet\].*dead-code-baseline\.json grew from 2 to 3/);
  assert.match(ratchetProblems[1], /\[baseline-ratchet\].*knip-baseline\.json grew from 1 to 2/);

  // Shrinking baselines passes.
  writeFiles(ratchetRepo, {
    'build/analyzers/dead-code-baseline.json': JSON.stringify({
      schemaVersion: 1,
      total: 1,
      counts: { IDE0051: 1 },
      findings: [{ rule: 'IDE0051', file: 'src/a.cs', member: 'A' }],
    }, null, 2) + '\n',
    'build/analyzers/knip-baseline.json': JSON.stringify({
      schemaVersion: 1,
      total: 0,
      counts: {},
      findings: [],
    }, null, 2) + '\n',
  });
  assert.deepEqual(checkRepoHygiene(ratchetRepo, { baseRef: baseSha }), []);

  // A baseline that is new in this change has nothing to compare with, and a base commit that is
  // gone (a force-push's old head) can't be read: neither may crash the gate (HY10 review).
  writeFiles(ratchetRepo, {
    'build/analyzers/inspectcode-baseline.json': JSON.stringify({ total: 1, findings: [{ id: 'x' }] }),
  });
  assert.deepEqual(checkRepoHygiene(ratchetRepo, { baseRef: baseSha }), []);
  assert.deepEqual(checkRepoHygiene(ratchetRepo, { baseRef: '0123456789abcdef0123456789abcdef01234567' }), []);

  console.log('Repository hygiene gate: repository passes; all 6 rule fixture suites fail on violation and pass when compliant.');
} finally {
  for (const dir of tempRoots) {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}
