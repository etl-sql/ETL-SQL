import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, writeFileSync, renameSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { runInNewContext } from 'node:vm';
import { fileURLToPath } from 'node:url';
import { manifest, selectLanes, changedPaths, runSelection, validateManifest } from '../select-ci-lanes.mjs';
import { runPrepushCases } from './fixtures/parallel-prepush-cases.mjs';

const all = manifest.lanes;
const msiOnlyPaths = ['src/ETL-SQL.Installer/Installer.wxs', 'scripts/Test-InstallerSources.ps1',
  'scripts/checks/test-installer-sources.mjs', 'scripts/Test-MsiUpgrade.ps1', 'scripts/Test-MsiPortalUpgrade.ps1',
  'scripts/checks/Test-MsiCheckpoint.ps1', 'scripts/checks/Test-MsiBackupEvidence.ps1',
  'scripts/checks/test-msi-candidate.mjs', 'scripts/checks/test-msi-build-watchdog.mjs'];
for (const file of msiOnlyPaths) {
  const result = selectLanes([file, 'TODO.md']);
  assert.deepEqual(result.lanes, ['source-preflight', 'msi-upgrade'], file);
  assert.equal(result.nativePackages, false, file);
  assert.equal(result.certification, false, file);
  assert.deepEqual(selectLanes([file], { full: true }).lanes, all);
  assert.equal(selectLanes([file], { full: true }).nativePackages, true);
  assert.deepEqual(selectLanes([file], { fallbackReason: 'Missing comparison base' }).lanes, all);
  assert.equal(selectLanes([file], { fallbackReason: 'Missing comparison base' }).nativePackages, true);
  assert.deepEqual(selectLanes([file, 'src/ETL-SQL.Portal/Program.cs']).lanes, all);
}
for (const file of ['scripts/MsiUpgrade.Helpers.ps1', 'scripts/MsiImpact.Helpers.ps1',
  'scripts/build-msi.ps1', 'scripts/Test-MsiNewCheck.ps1', 'scripts/checks/Test-MsiBackupEvidence.ps1.extra']) {
  assert.deepEqual(selectLanes([file]).lanes, all, file);
  assert.equal(selectLanes([file]).nativePackages, true, file);
}
for (const file of ['src/ETL-SQL.Installer/Installer.wxs.extra', 'src/ETL-SQL.Installer/Other.wxs',
  'src/ETL-SQL.Installer/installer-actions.js', 'src/ETL-SQL.Installer/configure-portal-jwt.ps1']) {
  assert.deepEqual(selectLanes([file]).lanes, all, file);
  assert.equal(selectLanes([file]).nativePackages, true, file);
}
assert.ok(process.argv.length === 2 || (process.argv.length === 4 && ['--legacy-prepush', '--legacy-mixed-prepush'].includes(process.argv[2]) && /^[a-f0-9]{7,40}$/.test(process.argv[3])));
const legacyPrePush = process.argv[2] === '--legacy-prepush' ? process.argv[3] : null;
const legacyMixedPrePush = process.argv[2] === '--legacy-mixed-prepush' ? process.argv[3] : null;
assert.equal(selectLanes(['TODO.md']).nativePackages, false);
assert.equal(selectLanes(['tests/ETL-SQL.Portal.BrowserTests/Journey.cs']).nativePackages, false);
assert.equal(selectLanes(['TODO.md', 'tests/ETL-SQL.Portal.BrowserTests/Journey.cs']).nativePackages, false);
assert.equal(selectLanes(['src/etl-sql-vscode/src/extension.ts']).nativePackages, true);
assert.equal(selectLanes(['TODO.md'], { full: true }).nativePackages, true);
assert.equal(selectLanes([], { fallbackReason: 'missing base' }).nativePackages, true);
assert.equal(selectLanes([], { lanes: ['build-vscode'] }).nativePackages, true);
assert.throws(() => validateManifest({ ...manifest, rules: manifest.rules.map((rule, index) => index ? rule : { ...rule, nativePackages: undefined }) }), /Invalid CI impact rule/);
assert.throws(() => validateManifest({ ...manifest, rules: manifest.rules.map(rule => rule.lanes === '*' ? { ...rule, nativePackages: false } : rule) }), /Invalid CI impact rule/);
assert.deepEqual(selectLanes(['TODO.md']).lanes, ['source-preflight']);
const dockerfiles = [
  'src/ETL-SQL.Portal/Dockerfile',
  'src/ETL-SQL.Orchestrator.Service/Dockerfile',
  'src/ETL-SQL.App/Dockerfile.sandbox',
  'tools/lean-worker-experiment/Dockerfile',
];
// #293: tooling that no product lane uses starts no product lane.
for (const file of ['changelog.d/645.md', 'scripts/README.md', '.github/dependabot.yml', '.github/workflows/tag-release.yml',
  '.github/workflows/library-advisories.yml', 'scripts/candidate-supervisor.mjs', 'scripts/hosted-release-policy.json',
  'scripts/lib/candidate-failure-signatures.mjs', 'scripts/knip/package-lock.json', 'scripts/run-ha-soak-certification.mjs',
  'scripts/Test-ScalePairedTiming.ps1']) {
  const result = selectLanes([file]);
  assert.deepEqual(result.lanes, ['source-preflight'], file);
  assert.equal(result.nativePackages, false, file);
}
assert.deepEqual(selectLanes(['scripts/checks/test-publish-npm.mjs']).lanes, ['source-preflight', 'browser-consumer-contracts']);
for (const file of ['.github/workflows/ci.yml', '.github/workflows/native-packages.yml', '.github/workflows/msi-upgrade.yml',
  '.github/workflows/deb-upgrade.yml', '.github/workflows/release-certification.yml', '.github/actions/build-release/action.yml',
  'scripts/test-lane.ps1', 'scripts/select-ci-lanes.mjs', 'scripts/collect-windows-payload.mjs', 'scripts/a-new-script.mjs', 'scripts/lib/a-new-helper.mjs', 'src/new/file.cs']) {
  assert.equal(selectLanes([file]).lanes.length, manifest.lanes.length, `${file} selects every lane`);
}
{
  // Follow every script name from what the product lanes and package builds run: CI outside the preflight,
  // the package workflows, the product, its tests and tools. A script found this way must not match a rule that selects no lane for scripts.
  const root = fileURLToPath(new URL('../..', import.meta.url));
  const tracked = spawnSync('git', ['-C', root, 'ls-files'], { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 }).stdout.split('\n').filter(Boolean);
  const scripts = tracked.filter(file => file.startsWith('scripts/') && !file.startsWith('scripts/checks/') && !/(?:package(?:-lock)?\.json|README\.md)$/.test(file));
  const byName = Map.groupBy(scripts, file => path.basename(file));
  const read = file => { try { return readFileSync(path.join(root, file), 'utf8'); } catch { return ''; } };
  // Comments may name a script without running it.
  assert.doesNotMatch(tracked.filter(file => file.startsWith('.github/')).map(read).join('\n'), /Test-PreRelease\.ps1|test-pre-release\.sh/);
  const code = text => text.replace(/<!--[\s\S]*?-->|<#[\s\S]*?#>/g, '').replace(/^\s*(?:#|\/\/|\*).*$/gm, '');
  const mentioned = text => [...new Set(code(text).match(/[\w.-]+\.(?:mjs|cjs|js|ps1|sh|json|py|cs|csproj)\b/g) ?? [])].flatMap(name => byName.get(name) ?? []);
  const ci = read('.github/workflows/ci.yml').replaceAll('\r\n', '\n');
  const jobs = ci.replace(/^  source-preflight:\n[\s\S]*?(?=^  [\w-]+:\n)/m, '');
  assert.ok(jobs.length < ci.length && jobs.includes('build-verification:'));
  const starts = tracked.filter(file => /^(?:src|tests|tools|\.github\/actions)\/.*\.(?:cs|csproj|ps1|sh|mjs|ts|yml|props|targets)$|(?:^|\/)Dockerfile[^/]*$|^src\/etl-sql-vscode\/(?:ui\/)?package\.json$|^Directory\.Build\.(?:props|targets)$/.test(file));
  const packages = ['native-packages', 'msi-upgrade', 'deb-upgrade'].map(name => read(`.github/workflows/${name}.yml`)).join('\n');
  const queue = [...mentioned(jobs), ...mentioned(packages), ...starts.flatMap(file => mentioned(read(file)))], used = new Set();
  while (queue.length) {
    const file = queue.pop();
    // The preflight job runs the TypeScript check on every push, whatever lanes are selected.
    if (used.has(file) || file === 'scripts/Measure-Knip.mjs') continue;
    used.add(file);
    // The preflight always runs. Test-PreRelease is an optional tool for a workstation; no workflow runs it.
    if (!/\/(?:release-preflight\.mjs|Test-PreRelease\.ps1|test-pre-release\.sh)$/.test(file)) queue.push(...mentioned(read(file)));
  }
  assert.ok(used.has('scripts/test-lane.ps1') && used.has('scripts/sync-assets.js') && used.size > 60, `${used.size} scripts in use`);
  assert.deepEqual([...used].filter(file => selectLanes([file]).lanes.length === 1), [], 'a product lane uses these scripts, so they need its lanes');
}
for (const file of dockerfiles) {
  const result = selectLanes([file]);
  // docker-images builds only the first stage. #663 proposed .NET 11 images, and nothing built or ran them.
  assert.deepEqual(result.lanes, ['source-preflight', 'docker-integration-tests', 'docker-images'], file);
  assert.equal(result.nativePackages, false, file);
  assert.deepEqual(result.testProjects, [], file);
}
for (const file of ['scripts/typecheck/package.json', 'scripts/sync-assets.js', 'scripts/lib/asset-manifest.mjs']) {
  assert.ok(selectLanes([file]).lanes.includes('docker-images'), file);
}
assert.deepEqual(selectLanes(['src/etl-sql-vscode/src/extension.ts']).lanes, ['source-preflight', 'build-vscode']);
const mixedLanes = ['source-preflight', 'build-vscode', 'portal-browser-journey', 'studio-performance-budgets'];
assert.deepEqual(selectLanes(['src/etl-sql-vscode/src/extension.ts', 'tests/ETL-SQL.Portal.BrowserTests/Journey.cs', 'TODO.md']).lanes, mixedLanes);
const uiLanes = ['source-preflight', 'browser-consumer-contracts', 'build-vscode', 'portal-browser-journey', 'studio-performance-budgets'];
for (const file of ['src/etl-sql-vscode/ui/src/App.tsx', 'src/etl-sql-vscode/ui/src/components/Results.test.tsx',
  'src/etl-sql-vscode/ui/src/styles.css', 'src/etl-sql-vscode/ui/src/assets/icon.svg']) {
  assert.deepEqual(selectLanes([file]).lanes, uiLanes);
  assert.equal(selectLanes([file]).nativePackages, true);
  assert.equal(selectLanes([file]).certification, false);
}
assert.deepEqual(selectLanes(['TODO.md', 'src/etl-sql-vscode/ui/src/App.tsx']).lanes, uiLanes);
assert.deepEqual(selectLanes(['src/etl-sql-vscode/src/extension.ts', 'src/etl-sql-vscode/ui/src/App.tsx']).lanes, uiLanes);
assert.deepEqual(selectLanes(['src/etl-sql-vscode/ui/src/App.tsx'], { full: true }).lanes, all);
assert.deepEqual(selectLanes(['src/etl-sql-vscode/ui/src/App.tsx', 'Directory.Build.props']).lanes, all);
assert.deepEqual(selectLanes(['tests/ETL-SQL.Portal.BrowserTests/Journey.cs']).lanes,
  ['source-preflight', 'portal-browser-journey', 'studio-performance-budgets']);
assert.deepEqual(selectLanes(['tests/ETL-SQL.Portal.BrowserTests/Journey.cs', 'src/ETL-SQL.Core/Ast.cs']).lanes, all);
for (const file of [
  'src/ETL-SQL.Core/Ast.cs', 'src/ETL-SQL.Portal/BrowserSources/editor.ts',
  'src/ETL-SQL.ReportRuntime/Resources/TypeScript/runtime.ts',
  'src/etl-sql-vscode/ui/package.json', 'src/etl-sql-vscode/ui/package-lock.json',
  'src/etl-sql-vscode/ui/vite.config.ts', 'src/etl-sql-vscode/ui/tsconfig.json',
  'src/etl-sql-vscode/ui/index.html', 'src/etl-sql-vscode/ui/public/icon.svg',
  'Directory.Build.props', 'Directory.Packages.props', '.github/workflows/ci.yml',
  'scripts/ci-impact.json', 'docs/reference/functions/new.md', 'new-component/file.cs',
  'tests/ETL-SQL.Portal.BrowserTests/ETL-SQL.Portal.BrowserTests.csproj',
]) {
  assert.deepEqual(selectLanes([file]).lanes, all, file);
  assert.equal(selectLanes([file]).nativePackages, true, file);
}
assert.deepEqual(selectLanes(['TODO.md'], { full: true }).lanes, all);
assert.deepEqual(selectLanes([], { fallbackReason: 'missing base' }).lanes, all);
assert.equal(selectLanes(['TODO.md']).certification, false);
assert.equal(selectLanes([], { full: true }).certification, false);
assert.deepEqual(selectLanes([], { lanes: ['build-vscode'] }).lanes, ['source-preflight', 'build-vscode']);
assert.deepEqual(selectLanes([], { lanes: ['browser-consumer-contracts'] }).lanes, ['source-preflight', 'browser-consumer-contracts']);
const diagnosticLanes = all.filter(lane => lane !== 'msi-upgrade');
assert.equal(selectLanes([], { lanes: diagnosticLanes }).selection, 'diagnostic');
assert.equal(selectLanes([], { lanes: diagnosticLanes }).certification, false);
assert.throws(() => selectLanes([], { lanes: ['msi-upgrade'] }), /known lane/);
assert.throws(() => selectLanes([], { lanes: ['typo'] }), /known lane/);
assert.throws(() => selectLanes([], { full: true, lanes: all }), /known lane/);
assert.deepEqual(selectLanes(['TODO.md', 'TODO.md']).reasons.length, 1);
assert.throws(() => selectLanes(['../outside']), /relative/);
assert.throws(() => validateManifest({ ...manifest, always: ['misspelled-lane'] }), /Unknown/);
const noFallback = { ...manifest, rules: manifest.rules.slice(0, -1) };
assert.deepEqual(selectLanes(['unmapped.file'], { policy: noFallback }).lanes, all);
assert.equal(selectLanes(['unmapped.file'], { policy: noFallback }).nativePackages, true);

assert.deepEqual(manifest.testProjects, ['engine', 'portal', 'language-server']);
for (const file of ['TODO.md', 'src/etl-sql-vscode/src/extension.ts', 'tests/ETL-SQL.Portal.BrowserTests/Journey.cs', ...msiOnlyPaths]) {
  assert.deepEqual(selectLanes([file]).testProjects, [], file);
}
const lsTestResult = selectLanes(['tests/ETL-SQL.LanguageServer.Tests/HoverTests.cs']);
assert.deepEqual(lsTestResult.lanes, ['source-preflight', 'build-and-test']);
assert.equal(lsTestResult.nativePackages, false);
assert.deepEqual(lsTestResult.testProjects, ['language-server']);
const lsSrcResult = selectLanes(['src/ETL-SQL.LanguageServer/Program.cs']);
assert.deepEqual(lsSrcResult.lanes, all);
assert.deepEqual(lsSrcResult.testProjects, ['language-server']);

const portalTestResult = selectLanes(['tests/ETL-SQL.Portal.Tests/CatalogTests.cs']);
assert.deepEqual(portalTestResult.lanes, ['source-preflight', 'build-and-test', 'enterprise-certification', 'docker-integration-tests']);
assert.equal(portalTestResult.nativePackages, false);
assert.deepEqual(portalTestResult.testProjects, ['portal']);
const portalSrcResult = selectLanes(['src/ETL-SQL.Portal/Controllers/ReportsController.cs']);
assert.deepEqual(portalSrcResult.lanes, all);
assert.deepEqual(portalSrcResult.testProjects, ['portal']);
assert.deepEqual(selectLanes(['src/ETL-SQL.Portal/BrowserSources/editor.ts']).testProjects, ['engine', 'portal', 'language-server']);

const engineTestResult = selectLanes(['tests/ETL-SQL.Tests/Core/ParserTests.cs']);
assert.deepEqual(engineTestResult.lanes, ['source-preflight', 'build-and-test', 'enterprise-certification', 'docker-integration-tests', 'engine-certification', 'spill-certification']);
assert.equal(engineTestResult.nativePackages, false);
assert.deepEqual(engineTestResult.testProjects, ['engine']);
assert.deepEqual(selectLanes(['src/ETL-SQL.Core/Ast.cs']).testProjects, ['engine', 'portal', 'language-server']);
assert.deepEqual(selectLanes(['TODO.md'], { full: true }).testProjects, ['engine', 'portal', 'language-server']);
assert.deepEqual(selectLanes([], { lanes: ['build-and-test'] }).testProjects, ['engine', 'portal', 'language-server']);
assert.deepEqual(selectLanes([], { lanes: ['build-vscode'] }).testProjects, []);
assert.throws(() => validateManifest({ ...manifest, testProjects: ['Engine'] }), /Invalid CI impact test projects/);
assert.throws(() => validateManifest({ ...manifest, testProjectRules: [{ name: 'bad', pattern: '^', projects: ['unknown'] }] }), /Invalid CI impact test project rule/);

// #646: a push to a release branch leaves a slow lane to the nightly run, unless the push changes what that lane is for.
{
  const slow = ['browser-consumer-contracts', 'sample-scripts', 'portal-browser-journey', 'studio-performance-budgets',
    'docker-integration-tests', 'spill-certification'];
  assert.deepEqual(Object.keys(manifest.push.lanes).sort(), [...slow].sort());
  const onPush = (...files) => selectLanes(files, { push: true });
  // Every push with product code keeps these, also for a shared file or one that no rule knows.
  const kept = ['source-preflight', 'build-and-test', 'build-vscode', 'enterprise-certification', 'docker-images', 'engine-certification', 'msi-upgrade'];
  for (const file of ['src/ETL-SQL.Core/Ast.cs', 'src/ETL-SQL.Engine/Engines/JoinEngine.cs', 'docs/reference/functions/new.md',
    'BREAKING_CHANGES.md', '.gitignore', 'new-component/file.cs', 'src/new/file.cs']) {
    const result = onPush(file);
    assert.deepEqual(result.lanes, kept, file);
    assert.deepEqual(result.deferredLanes, all.filter(lane => !kept.includes(lane)), file);
    assert.deepEqual(result.testProjects, ['engine', 'portal', 'language-server'], file);
    assert.equal(result.selection, 'targeted', file);
  }
  // A slow lane still runs for its own area, for security and for code that could lose data.
  for (const [file, expected] of [
    ['samples/01_Basics/first.etlsql', ['sample-scripts']],
    ['src/ETL-SQL.Portal/BrowserSources/editor.ts', ['browser-consumer-contracts', 'portal-browser-journey', 'studio-performance-budgets']],
    ['src/ETL-SQL.ReportRuntime/Resources/TypeScript/runtime.ts', ['browser-consumer-contracts', 'portal-browser-journey', 'studio-performance-budgets']],
    ['src/ETL-SQL.Portal/Controllers/AuthController.cs', ['browser-consumer-contracts', 'portal-browser-journey', 'docker-integration-tests']],
    ['src/ETL-SQL.Portal/Controllers/ReportsController.cs', ['browser-consumer-contracts']],
    ['src/ETL-SQL.Core/SecurityService.cs', ['docker-integration-tests']],
    ['src/ETL-SQL.Core/Common/CryptoUtils.cs', ['docker-integration-tests']],
    ['src/ETL-SQL.Orchestrator/Execution/SandboxLauncher.cs', ['docker-integration-tests']],
    ['src/ETL-SQL.Engine/Spill/SpillWriter.cs', ['docker-integration-tests', 'spill-certification']],
    ['src/ETL-SQL.Engine/Engines/ExternalJoinEngine.cs', ['docker-integration-tests', 'spill-certification']],
    ['src/ETL-SQL.Portal.Data/Migrations/One.cs', ['docker-integration-tests', 'spill-certification']],
    ['src/ETL-SQL.Core/Data/WriteContract.cs', ['docker-integration-tests', 'spill-certification']],
    ['src/ETL-SQL.Connectors.Databases/MySql/MySqlDialect.cs', ['docker-integration-tests']],
    ['src/ETL-SQL.Engine/Services/QueryCompiler.cs', ['docker-integration-tests']],
    ['src/ETL-SQL.Orchestrator/Storage/SQLiteJobHistoryStore.cs', ['docker-integration-tests']],
    ['tests/ETL-SQL.Tests/Integration/ConnectorContractTests.cs', ['docker-integration-tests']],
    ['src/ETL-SQL.Portal/Dockerfile', ['docker-integration-tests']],
    ['src/ETL-SQL.Reporting/AuthoringModel.cs', []],
  ]) assert.deepEqual(onPush(file).lanes.filter(lane => slow.includes(lane)), all.filter(lane => expected.includes(lane)), file);
  // The build itself, its packages and the selection run everything.
  for (const file of ['.github/workflows/ci.yml', '.github/actions/prepare-test-project/action.yml', 'Directory.Packages.props', 'global.json',
    'scripts/test-lane.ps1', 'scripts/select-ci-lanes.mjs', 'scripts/ci-impact.json', 'scripts/verify-merge-gate.mjs']) {
    assert.deepEqual(onPush(file).lanes, all, file);
    assert.deepEqual(onPush(file).deferredLanes, [], file);
  }
  // One file decides for its lane only, and a push never adds a lane.
  assert.deepEqual(onPush('src/ETL-SQL.Core/Ast.cs', 'samples/a.etlsql').lanes, all.filter(lane => kept.includes(lane) || lane === 'sample-scripts'));
  for (const file of ['TODO.md', 'src/etl-sql-vscode/src/extension.ts', 'tests/ETL-SQL.Portal.BrowserTests/Journey.cs', 'scripts/checks/test-merge-gate.mjs', ...msiOnlyPaths]) {
    assert.deepEqual(onPush(file).lanes, selectLanes([file]).lanes, file);
  }
  // A full run and a missing comparison are never reduced. Neither is a selection that isn't for a push:
  // the release evidence reuses earlier results by it, so it has to name every lane that a change can affect.
  assert.deepEqual(selectLanes(['src/ETL-SQL.Core/Ast.cs'], { full: true, push: true }).lanes, all);
  assert.deepEqual(selectLanes(['src/ETL-SQL.Core/Ast.cs'], { fallbackReason: 'missing base', push: true }).lanes, all);
  assert.deepEqual(selectLanes(['src/ETL-SQL.Core/Ast.cs']).lanes, all);
  assert.equal(selectLanes(['src/ETL-SQL.Core/Ast.cs']).deferredLanes, undefined);
  assert.throws(() => selectLanes([], { lanes: ['build-vscode'], push: true }), /push/);
  assert.doesNotMatch(readFileSync(new URL('../collect-hosted-release-evidence.mjs', import.meta.url), 'utf8'), /push: true/);
  assert.throws(() => validateManifest({ ...manifest, push: { areas: {}, lanes: { 'sample-scripts': ['unknown'] } } }), /push/);
  assert.throws(() => validateManifest({ ...manifest, push: { ...manifest.push, lanes: { typo: ['build'] } } }), /push/);
  assert.throws(() => validateManifest({ ...manifest, push: { ...manifest.push, lanes: { 'source-preflight': ['build'] } } }), /push/);
}

// Bind path selection to the actual job conditions, including the independent consumer lane.
const ciSource = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');
const browserJob = ciSource.split(/^  portal-browser-journey:\r?\n/m)[1].split(/^  [\w-]+:\r?\n/m)[0];
const browserGate = ciSource.split(/^  portal-browser-gate:\r?\n/m)[1].split(/^  [\w-]+:\r?\n/m)[0];
const matrixExpression = browserJob.match(/^        shard: \$\{\{(.+)\}\}/m)[1].replaceAll('needs.source-preflight', 'needs.source');
const gateExpression = browserGate.match(/^    if: (.+)$/m)[1].replaceAll('needs.source-preflight', 'needs.source');
for (const browserShard of [undefined, '1', '2', '3']) {
  const result = runSelection({ base: 'HEAD', head: 'HEAD', lanes: ['portal-browser-journey'], browserShard });
  assert.deepEqual(result.browserShards, browserShard ? [Number(browserShard)] : [1, 2, 3]);
  assert.equal(result.selection, 'diagnostic');
  assert.equal(result.certification, false);
  const context = { needs: { source: { result: 'success', outputs: { lanes: JSON.stringify(result.lanes), browser_shards: JSON.stringify(result.browserShards) } } },
    fromJSON: JSON.parse, contains: (items, item) => items.includes(item), always: () => true };
  assert.deepEqual(Array.from(runInNewContext(matrixExpression, context)), result.browserShards);
  assert.equal(runInNewContext(gateExpression, context), !browserShard, 'Partial diagnostics must not run the full-coverage gate.');
  context.needs.source.result = 'failure';
  assert.equal(runInNewContext(gateExpression, context), false);
}
assert.deepEqual(runSelection({ base: 'HEAD', full: true }).browserShards, [1, 2, 3]);
for (const options of [
  { browserShard: '1' }, { browserShard: '2', lanes: ['build-vscode'] },
  { browserShard: '1', lanes: ['portal-browser-journey'], full: true },
  ...['0', '4', '1,2', '01', '', '1; echo bad'].map(browserShard => ({ browserShard, lanes: ['portal-browser-journey'] })),
]) assert.throws(() => runSelection(options), /browser shard requires/);
for (const selection of [selectLanes(msiOnlyPaths), selectLanes(['src/etl-sql-vscode/ui/src/App.tsx']), selectLanes(['TODO.md']),
  selectLanes(['src/etl-sql-vscode/src/extension.ts']), selectLanes([], { full: true })]) {
  for (const event of ['push', 'pull_request', 'workflow_dispatch']) {
    for (const lane of manifest.lanes.filter(lane => !['source-preflight', 'msi-upgrade'].includes(lane))) {
      const job = ciSource.split(new RegExp(`^  ${lane}:\\r?\\n`, 'm'))[1]?.split(/^  [\w-]+:\r?\n/m)[0];
      assert.ok(job, `Missing workflow job for ${lane}`);
      const expression = job.match(/^    if: (.+)$/m)[1].replaceAll('needs.source-preflight', 'needs.source');
      const selected = runInNewContext(expression, { needs: { source: { result: 'success', outputs: { lanes: JSON.stringify(selection.lanes) } } },
        github: { event_name: event }, always: () => true, fromJSON: JSON.parse, contains: (items, value) => items.includes(value) }, { timeout: 1000 });
      const excludedOnPr = event === 'pull_request' && ['enterprise-certification', 'docker-integration-tests', 'spill-certification'].includes(lane);
      assert.equal(selected, selection.lanes.includes(lane) && !excludedOnPr, `${lane}/${event}`);
    }
  }
}

const buildJob = ciSource.split(/^  build-verification:\r?\n/m)[1].split(/^  [\w-]+:\r?\n/m)[0];
const engineCoverageJob = ciSource.split(/^  engine-coverage:\r?\n/m)[1].split(/^  [\w-]+:\r?\n/m)[0];
const portalRegressionJob = ciSource.split(/^  portal-regression:\r?\n/m)[1].split(/^  [\w-]+:\r?\n/m)[0];
const jobIf = jobBlock => jobBlock.match(/^    if: (.+)$/m)[1].replaceAll('needs.source-preflight', 'needs.source');
const stepIf = (jobBlock, stepName) => {
  const stepBlock = jobBlock.split(`      - name: ${stepName}`)[1]?.split(/^      - /m)[0];
  assert.ok(stepBlock, `Missing workflow step: ${stepName}`);
  const match = stepBlock.match(/^        if: (.+)$/m);
  assert.ok(match, `Missing condition on workflow step: ${stepName}`);
  return match[1].replaceAll('needs.source-preflight', 'needs.source');
};
// Portal regression and Engine Coverage are jobs with their own workers, so their condition is the
// job's. A push always runs every engine shard; a pull request only when the engine is selected.
const regressionSteps = [
  [jobIf(engineCoverageJob), 'engine', ['pull_request', 'push', 'workflow_dispatch'], ['push', 'workflow_dispatch']],
  [stepIf(buildJob, 'Run language server tests'), 'language-server', ['pull_request', 'push', 'workflow_dispatch']],
  [jobIf(portalRegressionJob), 'portal', ['pull_request', 'push', 'workflow_dispatch']],
];
for (const [expression, project, events, always = []] of regressionSteps) {
  for (const event of ['pull_request', 'push', 'workflow_dispatch']) {
    for (const selectedProjects of ['', '[]', '["language-server"]', '["portal"]', '["engine"]', '["engine","portal","language-server"]']) {
      const actual = runInNewContext(expression, {
        needs: { source: { outputs: { lanes: '["build-and-test"]', test_projects: selectedProjects } } },
        github: { event_name: event },
        fromJSON: JSON.parse,
        contains: (items, value) => items.includes(value),
      }, { timeout: 1000 });
      const expectedProjects = selectedProjects ? JSON.parse(selectedProjects) : [project];
      assert.equal(actual, always.includes(event) || events.includes(event) && expectedProjects.includes(project), `${project}/${event}/${selectedProjects}`);
    }
  }
}

const fixture = mkdtempSync(path.join(os.tmpdir(), 'ci-impact-'));
const routingCases = [];
const queueRouting = (env, verify) => routingCases.push({ env, verify });
function git(...args) {
  const result = spawnSync('git', args, { cwd: fixture, encoding: 'utf8', windowsHide: true });
  assert.equal(result.status, 0, result.stderr);
  return result.stdout.trim();
}
function file(name, content = name) {
  const destination = path.join(fixture, name);
  mkdirSync(path.dirname(destination), { recursive: true });
  writeFileSync(destination, content);
}
function commit(message) {
  git('add', '-A');
  git('-c', 'user.name=CI fixture', '-c', 'user.email=fixture@example.invalid',
    '-c', 'core.hooksPath=/dev/null', '-c', 'commit.gpgsign=false', 'commit', '-m', message);
  return git('rev-parse', 'HEAD');
}
try {
  const packagePaths = ['TODO.md', 'docs/releases/v0.22.0.md', 'docs/reference/functions/test.md',
    'tests/ETL-SQL.Portal.BrowserTests/Journey.cs', 'tests/ETL-SQL.Portal.BrowserTests/Fixtures/Portal.cs',
    'tests/ETL-SQL.Portal.BrowserTests/project.csproj', 'src/etl-sql-vscode/ui/src/App.tsx',
    'src/etl-sql-vscode/src/extension.ts', 'src/ETL-SQL.Orchestrator.Service/Program.cs',
    'Directory.Build.props', '.github/workflows/msi-upgrade.yml', 'unknown/file', 'TODO.MD', ...msiOnlyPaths];
  file('package-paths.json', JSON.stringify(packagePaths));
  file('package-parity.ps1', `
$ErrorActionPreference = 'Stop'
. (Join-Path $env:PACKAGE_SCRIPTS 'MsiImpact.Helpers.ps1')
$paths = Get-Content package-paths.json -Raw | ConvertFrom-Json
$results = foreach ($path in $paths) { @{ path = $path; shouldRun = (Get-MsiUpgradeImpact -ChangedPaths @($path)).ShouldRun } }
ConvertTo-Json -InputObject @($results)
`);
  const parity = spawnSync('pwsh', ['-NoProfile', '-File', path.join(fixture, 'package-parity.ps1')], {
    cwd: fixture, encoding: 'utf8', windowsHide: true, timeout: 10000,
    env: { ...process.env, PACKAGE_SCRIPTS: path.resolve('scripts') },
  });
  assert.equal(parity.status, 0, parity.stdout + parity.stderr);
  const packageResults = JSON.parse(parity.stdout);
  assert.equal(packageResults.length, packagePaths.length);
  for (const result of packageResults) {
    const selected = selectLanes([result.path]);
    assert.equal(result.shouldRun, selected.nativePackages || selected.lanes.includes('msi-upgrade'), result.path);
  }
  rmSync(path.join(fixture, 'package-paths.json'));
  rmSync(path.join(fixture, 'package-parity.ps1'));
  git('init');
  file('TODO.md', 'first');
  const base = commit('base');
  file('src/etl-sql-vscode/src/extension.ts', 'extension');
  const extension = commit('extension');
  assert.deepEqual(runSelection({ cwd: fixture, base, head: extension }).lanes, ['source-preflight', 'build-vscode']);
  file('src/etl-sql-vscode/ui/src/App.tsx', 'UI source');
  const ui = commit('UI source');
  assert.deepEqual(runSelection({ cwd: fixture, base: extension, head: ui }).lanes, uiLanes);
  mkdirSync(path.join(fixture, 'docs/releases'), { recursive: true });
  renameSync(path.join(fixture, 'src/etl-sql-vscode/ui/src/App.tsx'), path.join(fixture, 'docs/releases/ui.md'));
  const movedUi = commit('UI moved to documentation');
  assert.deepEqual(runSelection({ cwd: fixture, base: ui, head: movedUi }).lanes, uiLanes);
  assert.equal(runSelection({ cwd: fixture, base: ui, head: movedUi }).nativePackages, true);
  git('checkout', '-b', 'other', base);
  file('Directory.Build.props', 'shared');
  const other = commit('other branch');
  // PR selection uses the merge base, not unrelated changes on the target branch.
  assert.deepEqual(changedPaths({ cwd: fixture, base: other, head: extension, comparison: 'merge-base' }).paths,
    ['src/etl-sql-vscode/src/extension.ts']);
  assert.deepEqual(runSelection({ cwd: fixture, base: other, head: extension }).lanes, all);
  git('checkout', '--detach', extension);
  renameSync(path.join(fixture, 'src/etl-sql-vscode/src/extension.ts'), path.join(fixture, 'TODO.md'));
  const renamed = commit('rename');
  const changes = changedPaths({ cwd: fixture, base: extension, head: renamed });
  assert.deepEqual(changes.paths, ['TODO.md', 'src/etl-sql-vscode/src/extension.ts']);
  assert.deepEqual(runSelection({ cwd: fixture, base: extension, head: renamed }).lanes, ['source-preflight', 'build-vscode']);
  assert.equal(runSelection({ cwd: fixture, base: extension, head: renamed }).nativePackages, true);
  file('new untracked.cs');
  file('TODO.md', 'unstaged');
  file('ROADMAP.md', 'staged');
  git('add', 'ROADMAP.md');
  const local = runSelection({ cwd: fixture, base: renamed, workingTree: true });
  assert.deepEqual(local.comparison.paths, ['ROADMAP.md', 'TODO.md', 'new untracked.cs']);
  assert.deepEqual(local.lanes, all);
  for (const missing of [undefined, '0'.repeat(40), 'not-a-ref']) {
    const fallback = runSelection({ cwd: fixture, base: missing });
    assert.equal(fallback.selection, 'full');
    assert.ok(fallback.comparison.fallbackReason);
    assert.equal(fallback.nativePackages, true);
  }
  const script = path.resolve('scripts/select-ci-lanes.mjs');
  const bad = spawnSync(process.execPath, [script, '--typo'], { cwd: fixture });
  assert.equal(bad.status, 1);
  file('scripts/select-ci-lanes.mjs', readFileSync(script, 'utf8'));
  file('scripts/ci-impact.json', JSON.stringify(manifest));
  const impactStep = ciSource.split('      - name: Select affected lanes or full certification')[1].split('      - name:')[0];
  const impactCommands = impactStep.split('        run: |')[1].replace(/^          /gm, '');
  file('workflow-impact.ps1', `$ErrorActionPreference = 'Stop'\n${impactCommands}`);
  for (const [event, full, lanes, shard, expected] of [
    ['push', 'false', '', '', 0],
    ['workflow_dispatch', 'false', 'portal-browser-journey', 'all', 0],
    ['workflow_dispatch', 'false', 'portal-browser-journey', '2', 0],
    ['workflow_dispatch', 'false', '', '2', 1],
    ['workflow_dispatch', 'false', 'portal-browser-journey', '4', 1],
    ['push', 'false', 'portal-browser-journey', '2', 1],
    ['workflow_dispatch', 'true', '', '', 0],
    ['workflow_dispatch', 'true', '', '2', 1],
  ]) {
    const output = path.join(fixture, 'workflow-output.txt');
    writeFileSync(output, '');
    const result = spawnSync('pwsh', ['-NoProfile', '-File', path.join(fixture, 'workflow-impact.ps1')], {
      cwd: fixture, encoding: 'utf8', windowsHide: true, timeout: 10000,
      env: { ...process.env, GITHUB_SHA: renamed, CANDIDATE_SHA: renamed, IMPACT_BASE: renamed, IMPACT_COMPARISON: 'direct',
        PUSH_TO_RELEASE: event === 'push' ? 'true' : 'false', FULL_CERTIFICATION: full, DIAGNOSTIC_LANES: lanes, DIAGNOSTIC_BROWSER_SHARD: shard, GITHUB_EVENT_NAME: event, GITHUB_OUTPUT: output, GITHUB_STEP_SUMMARY: path.join(fixture, 'summary.txt') },
    });
    assert.equal(result.error, undefined);
    assert.equal(result.status, expected, `${event}/${full}/${lanes}/${shard}: ${result.stdout} ${result.stderr}`);
    if (expected) assert.equal(readFileSync(output, 'utf8'), '');
    else {
      const values = Object.fromEntries(readFileSync(output, 'utf8').trim().split(/\r?\n/).map(line => line.split('=')));
      assert.deepEqual(JSON.parse(values.browser_shards), shard === '2' ? [2] : [1, 2, 3]);
      if (full === 'true') assert.deepEqual(JSON.parse(values.lanes), all);
      const selectedLanes = JSON.parse(values.lanes);
      assert.deepEqual(JSON.parse(values.test_projects),
        selectedLanes.includes('build-and-test') ? ['engine', 'portal', 'language-server'] : []);
    }
  }
  const historicalPrePush = legacyPrePush ?? legacyMixedPrePush;
  const old = historicalPrePush ? spawnSync('git', ['show', `${historicalPrePush}:scripts/Test-PrePush.ps1`],
    { cwd: fileURLToPath(new URL('../../', import.meta.url)), encoding: 'utf8', windowsHide: true }) : null;
  if (old) assert.equal(old.status, 0, old.stderr);
  file('scripts/Test-PrePush.ps1', old?.stdout ?? readFileSync(new URL('../Test-PrePush.ps1', import.meta.url), 'utf8'));
  file('prepush-fixture.ps1', `
$ErrorActionPreference = 'Stop'
$global:ImpactAssetChecks = 0
function node {
    if (($env:IMPACT_EXTENSION -eq '1' -or $env:IMPACT_BROWSER -eq '1') -and $args[0].EndsWith('sync-assets.js')) {
        $key = 'prepare-assets'
        if ($args -contains '-Check') { $global:ImpactAssetChecks++; $key = "assets-$global:ImpactAssetChecks" }
        if ($env:IMPACT_UI -eq '1') { $key | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt') }
        $global:LASTEXITCODE = if (($env:IMPACT_FAIL_TASK -eq 'assets' -and $args -contains '-Check') -or
            $env:IMPACT_FAIL_TASK -eq $key) { 1 } else { 0 }
        return
    }
    if ($env:IMPACT_UI -eq '1') {
        $checks = @{ 'browser-asset-ownership.mjs' = 'ownership'; 'typecheck-browser.mjs' = 'types';
            'lint-browser.mjs' = 'browser-lint'; 'check-consumer-contracts.mjs' = 'consumers' }
        $key = $checks[[IO.Path]::GetFileName($args[0])]
        if ($key) {
            if ($key -eq 'ownership' -and $args -notcontains '--check') { throw 'MISSING_OWNERSHIP_CHECK' }
            if ($key -eq 'consumers' -and $args -notcontains '--exclude-preflight') { throw 'REPEATED_PREFLIGHT' }
            $key | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt')
            $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -eq $key) { 1 } else { 0 }
            return
        }
    }
    if ($args[0].EndsWith('select-ci-lanes.mjs')) {
        $output = Join-Path $env:IMPACT_FIXTURE_ROOT 'release-validation/preflight/local-ci-impact.json'
        New-Item -ItemType Directory -Force (Split-Path -Parent $output) | Out-Null
        $selection = @{ lanes = @($env:IMPACT_FIXTURE_LANES -split ',') }
        if ($env:IMPACT_FIXTURE_PACKAGES -eq 'false') { $selection.nativePackages = $false }
        elseif ($env:IMPACT_FIXTURE_PACKAGES -eq 'true') { $selection.nativePackages = $true }
        elseif ($env:IMPACT_FIXTURE_PACKAGES -eq 'text') { $selection.nativePackages = 'false' }
        $selection | ConvertTo-Json | Set-Content $output
    } elseif ($args[0].EndsWith('release-preflight.mjs') -or $args[0].EndsWith('setup-actionlint.mjs') -or $args[0].EndsWith('Measure-Knip.mjs')) {
        $key = if ($args[0].EndsWith('release-preflight.mjs')) { 'preflight' } elseif ($args[0].EndsWith('Measure-Knip.mjs')) { 'knip' } else { 'checker' }
        $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -eq $key) { 1 } else { 0 }
        return
    } else {
        throw 'EXPENSIVE_VALIDATION_REACHED'
    }
    $global:LASTEXITCODE = 0
}
function dotnet {
    if ($env:IMPACT_UI -eq '1' -and $args[0] -eq 'format' -and $args[1].EndsWith('ETL-SQL.slnx')) {
        if ($env:IMPACT_EXPECT_BROAD -eq '1') { throw 'BROAD_VALIDATION_REACHED' }
        'solution-format' | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt')
        if ($args -notcontains '--no-restore' -or $args -notcontains '--verify-no-changes') { throw 'WRONG_SOLUTION_FORMAT_FLAGS' }
        $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -eq 'solution-format') { 1 } else { 0 }
        return
    }
    if ($env:IMPACT_UI -eq '1' -and $args[0] -eq 'test') {
        $key = if ($args[1].EndsWith('ETL-SQL.Portal.Tests.csproj')) { 'generated-contracts' } elseif ($args[1].EndsWith('ETL-SQL.Tests.csproj')) { 'smoke' } else { throw 'UNEXPECTED_TEST_PROJECT' }
        $filter = $args[[Array]::IndexOf($args, '--filter') + 1]
        $expectedFilter = if ($key -eq 'generated-contracts') { 'FullyQualifiedName~BrowserContractsGeneratorTests|Category=Smoke.Portal' } else { 'Category=Architecture|Category=Docs|Category=Smoke.Core|Category=Smoke.Reporting|Category=Smoke.Security' }
        if ($filter -cne $expectedFilter -or $args -notcontains '--no-restore' -or $args -notcontains 'Release') { throw 'WRONG_SMOKE_ARGS' }
        $key | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt')
        $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -eq $key) { 1 } else { 0 }
        return
    }
    if ($env:IMPACT_BROWSER -eq '1' -and $args[1].EndsWith('ETL-SQL.Portal.BrowserTests.csproj') -and $args[0] -in @('build', 'format')) {
        "browser-$($args[0])" | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt')
        if ($args[0] -eq 'build' -and ($args -notcontains '--configuration' -or $args -notcontains 'Release')) { throw 'WRONG_BROWSER_CONFIGURATION' }
        if ($args[0] -eq 'format' -and ($args -notcontains '--no-restore' -or $args -notcontains '--verify-no-changes')) { throw 'WRONG_FORMAT_FLAGS' }
        $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -in @($args[0], "browser-$($args[0])")) { 1 } else { 0 }
        return
    }
    if ($env:IMPACT_EXTENSION -ne '1' -or $args[0] -ne 'build' -or -not $args[1].EndsWith('ETL-SQL.App.csproj')) { throw 'UNEXPECTED_DOTNET' }
    if ($args -notcontains '--configuration' -or $args -notcontains 'Debug') { throw 'WRONG_EXTENSION_CONFIGURATION' }
    'engine' | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt')
    $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -eq 'engine-build') { 1 } else { 0 }
}
function pwsh {
    if ($env:IMPACT_BROWSER -ne '1' -or $args -notcontains '-NoBuild' -or $args -notcontains '-File' -or $args -notcontains '-EvidenceDirectory') { throw 'UNEXPECTED_CHILD' }
    $file = $args[[Array]::IndexOf($args, '-File') + 1]
    if (-not $file.EndsWith('Test-BrowserShard.ps1')) { throw 'WRONG_CHILD' }
    foreach ($option in @('-Shard', '-ShardCount')) {
        if ($args[[Array]::IndexOf($args, $option) + 1] -ne 1) { throw 'BROWSER_NOT_FULL_INVENTORY' }
    }
    'browser-tests' | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt')
    $evidence = $args[[Array]::IndexOf($args, '-EvidenceDirectory') + 1]
    if ((Test-Path (Join-Path $evidence 'studio-performance.json')) -or $env:ETLSQL_STUDIO_PERF_OUTPUT -ne (Join-Path $evidence 'studio-performance.json')) { throw 'STALE_OR_WRONG_PERFORMANCE_PATH' }
    $method = if ($env:IMPACT_FAIL_TASK -eq 'missing-method') { 'Other.Test' } else { 'ETL_SQL.Portal.BrowserTests.StudioPerformanceBudgetTests.CanonicalStudioFixture_StaysWithinPlatformBudgets' }
    @{ shardCount = 1; shards = @(@{ methods = @($method) }) } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $evidence 'manifest.json')
    if ($env:IMPACT_FAIL_TASK -ne 'missing-performance') {
        $schema = if ($env:IMPACT_FAIL_TASK -eq 'invalid-performance') { 2 } else { 1 }
        $platform = if ($env:IMPACT_FAIL_TASK -eq 'wrong-platform') { 'unknown' } elseif ($IsWindows) { 'windows' } elseif ($IsLinux) { 'linux' } else { 'macos' }
        @{ SchemaVersion = $schema; Platform = $platform } | ConvertTo-Json | Set-Content $env:ETLSQL_STUDIO_PERF_OUTPUT
    }
    $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -eq 'tests') { 1 } else { 0 }
}
function npm {
    "$($args[1]) / $($args[3])" | Add-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'commands.txt')
    $prefix = if ([IO.Path]::GetFileName($args[1]) -eq 'ui') { 'ui' } else { 'extension' }
    $global:LASTEXITCODE = if ($env:IMPACT_FAIL_TASK -in @($args[3], "$prefix-$($args[3])")) { 1 } else { 0 }
}
try { & (Join-Path $env:IMPACT_FIXTURE_ROOT 'scripts/Test-PrePush.ps1') }
finally { $env:ETLSQL_STUDIO_PERF_OUTPUT | Set-Content (Join-Path $env:IMPACT_FIXTURE_ROOT 'restored-performance-output.txt') }
`);
  for (const [lanes, expected] of [['source-preflight', 0], ['source-preflight,build-and-test', 1],
    [uiLanes.join(','), 1]]) {
    queueRouting({ IMPACT_FIXTURE_LANES: lanes }, local => {
      assert.ifError(local.error);
      assert.equal(local.status, expected, local.stdout + local.stderr);
      if (expected) assert.match(local.stderr, /EXPENSIVE_VALIDATION_REACHED/);
    });
  }
  for (const failure of ['', 'build', 'format', 'tests', 'missing-performance', 'invalid-performance', 'wrong-platform', 'missing-method', 'assets']) {
    queueRouting({ IMPACT_FIXTURE_LANES: 'source-preflight,portal-browser-journey,studio-performance-budgets',
      IMPACT_BROWSER: '1', IMPACT_FAIL_TASK: failure, ETLSQL_STUDIO_PERF_OUTPUT: 'original-performance-output' }, local => {
      assert.ifError(local.error);
      assert.equal(local.status, failure ? 1 : 0, local.stdout + local.stderr);
      const commands = local.commands.trim().split(/\r?\n/);
      assert.deepEqual(commands, failure === 'build' ? ['browser-build'] : failure === 'format' ?
        ['browser-build', 'browser-format'] : ['browser-build', 'browser-format', 'browser-tests']);
      assert.equal(local.restoredPerformance.trim(), 'original-performance-output');
      if (failure) assert.ok(!(local.stdout + local.stderr).includes('Browser pre-push passed'));
      else assert.match(local.stdout, /Browser pre-push passed/);
    });
  }
  for (const failure of ['', 'compile', 'test:unit']) {
    queueRouting({ IMPACT_FIXTURE_LANES: 'source-preflight,build-vscode', IMPACT_EXTENSION: '1', IMPACT_FAIL_TASK: failure }, local => {
      assert.ifError(local.error);
      assert.equal(local.status, failure ? 1 : 0, local.stdout + local.stderr);
      if (failure) assert.match(local.stderr, /Extension validation failed/);
      else {
        const commands = local.commands.trim().split(/\r?\n/);
        assert.equal(commands[0], 'engine');
        assert.deepEqual(commands.slice(1).map(line => line.split(' / ')[1]),
          ['compile', 'lint', 'test:unit', 'lint', 'build', 'test:unit']);
        assert.match(commands[4], /etl-sql-vscode[/\\]ui/);
      }
    });
  }
  const uiCommands = ['prepare-assets', 'engine', 'extension-compile', 'extension-lint', 'extension-test:unit',
    'ui-lint', 'ui-build', 'ui-test:unit', 'assets-1', 'solution-format', 'assets-2', 'ownership', 'types', 'browser-lint',
    'consumers', 'assets-3', 'generated-contracts', 'smoke', 'browser-build', 'browser-format', 'browser-tests', 'assets-4'];
  const mixedCommands = ['prepare-assets', 'engine', 'extension-compile', 'extension-lint', 'extension-test:unit',
    'ui-lint', 'ui-build', 'ui-test:unit', 'assets-1', 'browser-build', 'browser-format', 'browser-tests', 'assets-2'];
  const mixedFailures = ['', 'prepare-assets', 'engine-build', 'extension-compile', 'extension-lint', 'extension-test:unit',
    'ui-lint', 'ui-build', 'ui-test:unit', 'assets-1', 'browser-build', 'browser-format', 'tests', 'missing-performance',
    'invalid-performance', 'wrong-platform', 'missing-method', 'assets-2'];
  if (!legacyPrePush) for (const failure of legacyMixedPrePush ? [''] : mixedFailures) {
    queueRouting({ IMPACT_FIXTURE_LANES: (failure ? mixedLanes : mixedLanes.toReversed()).join(','),
        IMPACT_EXTENSION: '1', IMPACT_BROWSER: '1', IMPACT_UI: '1', IMPACT_FAIL_TASK: failure,
        ETLSQL_STUDIO_PERF_OUTPUT: 'original-performance-output' }, local => {
      assert.ifError(local.error);
      assert.equal(local.status, failure ? 1 : 0, local.stdout + local.stderr);
      const commands = local.commands.trim().split(/\r?\n/).filter(Boolean).map(line => {
        if (!line.includes(' / ')) return line;
        const [packagePath, task] = line.split(' / ');
        return `${/[/\\]ui$/.test(packagePath) ? 'ui' : 'extension'}-${task}`;
      });
      if (legacyMixedPrePush) {
        assert.deepEqual(commands, ['prepare-assets', 'solution-format', 'assets-1', 'ownership', 'types', 'browser-lint',
          'consumers', 'assets-2', 'generated-contracts', 'smoke']);
        assert.match(local.stdout, /PRE-PUSH VALIDATION SUCCEEDED/);
        console.log('Reproduced mixed extension/browser pre-push success without either selected test suite.');
        return;
      }
      const stop = !failure ? mixedCommands.length : mixedCommands.indexOf(failure === 'engine-build' ? 'engine' :
        ['tests', 'missing-performance', 'invalid-performance', 'wrong-platform', 'missing-method'].includes(failure) ? 'browser-tests' : failure) + 1;
      assert.ok(stop > 0);
      assert.deepEqual(commands, mixedCommands.slice(0, stop), failure);
      assert.equal(local.restoredPerformance.trim(), 'original-performance-output');
      assert.equal(local.stdout.includes('Extension and browser pre-push passed'), !failure);
    });
  }
  const uiFailures = ['', 'prepare-assets', 'engine-build', 'extension-compile', 'extension-lint', 'extension-test:unit',
    'ui-lint', 'ui-build', 'ui-test:unit', 'assets-1', 'solution-format', 'assets-2', 'ownership', 'types', 'browser-lint',
    'consumers', 'assets-3', 'generated-contracts', 'smoke', 'browser-build', 'browser-format', 'tests', 'missing-performance', 'invalid-performance',
    'wrong-platform', 'missing-method', 'assets-4'];
  for (const failure of legacyPrePush ? [''] : uiFailures) {
    queueRouting({ IMPACT_FIXTURE_LANES: (failure ? uiLanes : uiLanes.toReversed()).join(','),
        IMPACT_EXTENSION: '1', IMPACT_BROWSER: '1', IMPACT_UI: '1', IMPACT_FAIL_TASK: failure,
        ETLSQL_STUDIO_PERF_OUTPUT: 'original-performance-output' }, local => {
      assert.ifError(local.error);
      const commands = local.commands.trim().split(/\r?\n/).filter(Boolean).map(line => {
        if (!line.includes(' / ')) return line;
        const [packagePath, task] = line.split(' / ');
        return `${/[/\\]ui$/.test(packagePath) ? 'ui' : 'extension'}-${task}`;
      });
      if (legacyPrePush) {
        assert.equal(local.status, 0, local.stdout + local.stderr);
        assert.deepEqual(commands, ['prepare-assets', 'solution-format', 'assets-1', 'ownership', 'types', 'browser-lint',
          'consumers', 'assets-2', 'generated-contracts', 'smoke']);
        assert.match(local.stdout, /PRE-PUSH VALIDATION SUCCEEDED/);
        console.log('Reproduced UI pre-push success without selected extension/browser validation.');
        return;
      }
      assert.equal(local.status, failure ? 1 : 0, local.stdout + local.stderr);
      const stop = !failure ? uiCommands.length : uiCommands.indexOf(failure === 'engine-build' ? 'engine' :
        ['tests', 'missing-performance', 'invalid-performance', 'wrong-platform', 'missing-method'].includes(failure) ? 'browser-tests' : failure) + 1;
      assert.ok(stop > 0);
      assert.deepEqual(commands, uiCommands.slice(0, stop), failure);
      assert.equal(local.restoredPerformance.trim(), 'original-performance-output');
      assert.equal(local.stdout.includes('UI pre-push passed'), !failure);
    });
  }
  for (const lanes of [all, [...uiLanes, 'enterprise-certification'], mixedLanes.filter(lane => lane !== 'studio-performance-budgets'),
    [...mixedLanes, 'unrecognized-lane']]) {
    queueRouting({ IMPACT_FIXTURE_LANES: lanes.join(','), IMPACT_EXTENSION: '1', IMPACT_BROWSER: '1',
      IMPACT_UI: '1', IMPACT_EXPECT_BROAD: '1', IMPACT_FAIL_TASK: '' }, local => {
      assert.ifError(local.error);
      assert.equal(local.status, 1, local.stdout + local.stderr);
      assert.match(local.stderr, /BROAD_VALIDATION_REACHED/);
      assert.deepEqual(local.commands.trim().split(/\r?\n/), ['prepare-assets']);
      assert.ok(!local.stdout.includes('UI pre-push passed'));
    });
  }
  if (!legacyPrePush && !legacyMixedPrePush) {
    for (const lanes of ['msi-upgrade,source-preflight', 'source-preflight,msi-upgrade']) {
      queueRouting({ IMPACT_FIXTURE_LANES: lanes, IMPACT_FIXTURE_PACKAGES: 'false' }, local => {
        assert.ifError(local.error);
        assert.equal(local.status, 0, local.stdout + local.stderr);
        assert.match(local.stdout, /MSI source pre-push passed/);
        assert.ok(!local.stdout.includes('Preparing browser assets'));
      });
    }
    for (const packages of ['', 'true', 'text']) {
      queueRouting({ IMPACT_FIXTURE_LANES: 'source-preflight,msi-upgrade', IMPACT_FIXTURE_PACKAGES: packages }, local => {
        assert.ifError(local.error);
        assert.equal(local.status, 1, local.stdout + local.stderr);
        assert.match(local.stderr, /EXPENSIVE_VALIDATION_REACHED/);
        assert.ok(!local.stdout.includes('MSI source pre-push passed'));
      });
    }
    for (const lanes of ['source-preflight,msi-upgrade,portal-browser-journey,studio-performance-budgets',
      'source-preflight,msi-upgrade,unknown-lane']) {
      queueRouting({ IMPACT_FIXTURE_LANES: lanes, IMPACT_FIXTURE_PACKAGES: 'false' }, local => {
        assert.ifError(local.error);
        assert.equal(local.status, 1, local.stdout + local.stderr);
        assert.match(local.stderr, /EXPENSIVE_VALIDATION_REACHED/);
        assert.ok(!local.stdout.includes('MSI source pre-push passed'));
      });
    }
    for (const failure of ['checker', 'preflight', 'knip']) {
      queueRouting({ IMPACT_FIXTURE_LANES: 'source-preflight,msi-upgrade', IMPACT_FIXTURE_PACKAGES: 'false', IMPACT_FAIL_TASK: failure }, local => {
        assert.ifError(local.error);
        assert.equal(local.status, 1, local.stdout + local.stderr);
        assert.match(local.stderr, { checker: /Workflow checker setup failed/, preflight: /Source preflight failed/, knip: /Unused or unlisted TypeScript code/ }[failure]);
        assert.ok(!local.stdout.includes('MSI source pre-push passed'));
      });
    }
  }
  assert.equal(routingCases.length, legacyPrePush ? 20 : legacyMixedPrePush ? 47 : 73, 'Every original routing case must remain selected.');
  const routingResults = await runPrepushCases(fixture, routingCases.map(test => test.env));
  for (const [index, result] of routingResults.entries()) routingCases[index].verify(result);
  if (!legacyPrePush && !legacyMixedPrePush) console.log('MSI-only pre-push: source checks run first; typed selection, both lane orders, mixed/unknown fallback and checker/preflight failures verified.');
  console.log(`UI pre-push: ${legacyPrePush ? 'legacy gap reproduced' : 'all selected consumers, retained broad checks and 26 failure paths verified'}.`);
  if (!legacyPrePush) console.log(`Mixed extension/browser pre-push: ${legacyMixedPrePush ? 'legacy gap reproduced' : 'both selected suites, no broad detour and 17 failure paths verified'}.`);
  console.log('CI impact: narrow changes, shared consumers, unknown paths, full override, real Git comparisons, renames, local changes and missing bases passed.');
} finally {
  // Only the private fixture created by mkdtemp is removed.
  rmSync(fixture, { recursive: true, force: true });
}
