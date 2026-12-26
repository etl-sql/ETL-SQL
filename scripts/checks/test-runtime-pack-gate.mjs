// Regression protection for the self-contained runtime-pack gate (#201).
//
// One policy (scripts/runtime-pack-policy.json), two evaluators: Assert-ReleaseRuntimePacks (PowerShell routes)
// and scripts/runtime-pack-gate.mjs (the VS Code packaging route, which has no PowerShell dependency).
// Layers, all committed and run offline:
//   1. Unit: the same case matrix runs through BOTH evaluators; verdicts and refusal reasons must agree.
//   2. Release-script: Restore-ReleasePublishInputs and Publish-TenantValidator.ps1 with a mocked `dotnet`.
//   3. VS Code route: publishVerifiedTools with a mocked `dotnet`, for the four tools and four platforms.
//   4. Mutation: each safety branch (policy, PowerShell, Node, orchestration) is disabled in a copy; the matching
//      case must then be ACCEPTED. A mutant that does not parse or load, or a harness that fails to run, fails the
//      test. It never counts as detection.
//   5. Route guard: every self-contained `dotnet publish` entry point is classified and gated or explained.
//   6. Servicing coupling: the recorded minimum equals the servicing packages' patch level.
// These do not certify a published artifact and do not run a real restore. That is native package certification.
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync, copyFileSync, existsSync, statSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { assertRuntimePacks, restoredAssetsPath } from '../runtime-pack-gate.mjs';
import { publishVerifiedTools, restoreArguments, publishArguments } from '../publish-verified-tools.mjs';
import { tools } from '../package-vsix.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const helperPath = path.join(root, 'scripts/ReleasePublish.Helpers.ps1');
const helperText = readFileSync(helperPath, 'utf8');
const policyPath = path.join(root, 'scripts/runtime-pack-policy.json');
const policyText = readFileSync(policyPath, 'utf8');
const gatePath = path.join(root, 'scripts/runtime-pack-gate.mjs');
const gateText = readFileSync(gatePath, 'utf8');
const orchestrationPath = path.join(root, 'scripts/publish-verified-tools.mjs');
const orchestrationText = readFileSync(orchestrationPath, 'utf8');
const work = realpathSync(mkdtempSync(path.join(os.tmpdir(), 'runtime-pack-gate-')));

function runPwsh(script, args, label) {
  const file = path.join(work, `${label}-${Math.random().toString(36).slice(2)}.ps1`);
  writeFileSync(file, script);
  const result = spawnSync('pwsh', ['-NoProfile', '-File', file, ...args], { encoding: 'utf8', timeout: 180000 });
  assert.equal(result.status, 0, `${label}: harness failed (${result.status})\n${result.stdout}\n${result.stderr}`);
  const marker = result.stdout.lastIndexOf('@@JSON@@');
  assert.ok(marker >= 0, `${label}: harness produced no result\n${result.stdout}\n${result.stderr}`);
  return JSON.parse(result.stdout.slice(marker + 8));
}

// ---------------------------------------------------------------- 1. unit cases, both evaluators
const pack = (name, version = '10.0.16') => ({ name, version: `[${version}, ${version}]` });
const rt = (family, rid) => `Microsoft.${family}.App.Runtime.${rid}`;
const assets = (refs, packs, extra = {}) => ({ project: { frameworks: { 'net10.0': { frameworkReferences: Object.fromEntries(refs.map(r => [r, {}])), downloadDependencies: packs, ...extra } } } });
const L = 'linux-x64', W = 'win-x64';
const both = (rid, v = '10.0.16') => [pack(rt('NETCore', rid), v), pack(rt('AspNetCore', rid), v)];
const NC = 'Microsoft.NETCore.App', AS = 'Microsoft.AspNetCore.App', WD = 'Microsoft.WindowsDesktop.App';
const prefix = rid => `Runtime pack check failed for case \\(${rid}\\): `;
const below = (id, rid, v = '10.0.16') => new RegExp(`${prefix(rid)}${id.replace(/\./g, '\\.')} ${v.replace(/\./g, '\\.')} is below the patched minimum 10\\.0\\.16\\.`);
const missing = (family, rid) => new RegExp(`${prefix(rid)}net10\\.0 restored no Microsoft\\.${family}\\.App\\.Runtime\\.${rid.replace(/\./g, '\\.')} pack\\.`);
const evaluated = detail => new RegExp(`${prefix(L)}restore assets could not be evaluated \\(${detail}\\)\\.`);
const clean = assets([NC, AS], both(L));
const vulnerable = assets([NC, AS], [pack(rt('NETCore', L), '10.0.15'), pack(rt('AspNetCore', L))]);

const accept = [
  ['ok-web-host', L, assets([NC, AS], both(L))],
  ['ok-console-host', L, assets([NC], [pack(rt('NETCore', L))])],
  ['ok-windows-desktop', W, assets([NC, AS, WD], [...both(W), pack(rt('WindowsDesktop', W))])],
  ['ok-higher-patch', L, assets([NC, AS], both(L, '10.0.17'))],
  ['ok-other-rid-patched', L, assets([NC, AS], [...both(L), ...both(W)])],
  ['ok-pack-name-case-insensitive', L, assets([NC], [pack('microsoft.netcore.app.runtime.linux-x64')])],
  ['ok-leading-zero-patch', L, assets([NC], [pack(rt('NETCore', L), '10.0.016')])],
  // Host, Crossgen2 and ILCompiler packs are in neither advisory's package list, so they are not gated.
  ['ok-unlisted-pack-ignored', L, assets([NC], [pack(rt('NETCore', L)), pack('Microsoft.NETCore.App.Host.linux-x64', '10.0.15')])],
  ['ok-artifacts-layout', L, clean, { layout: 'artifacts' }],
  ['ok-artifacts-layout-ignores-vulnerable-in-tree-decoy', L, clean, { layout: 'artifacts', decoy: vulnerable }],
  ['ok-in-tree-layout-ignores-vulnerable-artifacts-decoy', L, clean, { decoy: vulnerable }],
].map(([id, rid, a, extra = {}]) => ({ id, rid, assets: a, expect: 'accept', ...extra }));

const refuse = [
  ['aspnet-10.0.15', L, assets([NC, AS], [pack(rt('NETCore', L)), pack(rt('AspNetCore', L), '10.0.15')]), below(rt('AspNetCore', L), L, '10.0.15')],
  ['netcore-10.0.15-only', L, vulnerable, below(rt('NETCore', L), L, '10.0.15')],
  ['netcore-10.0.11', L, assets([NC], [pack(rt('NETCore', L), '10.0.11')]), below(rt('NETCore', L), L, '10.0.11')],
  ['windesktop-10.0.15', W, assets([NC, AS, WD], [...both(W), pack(rt('WindowsDesktop', W), '10.0.15')]), below(rt('WindowsDesktop', W), W, '10.0.15')],
  ['aspnet-missing', L, assets([NC, AS], [pack(rt('NETCore', L))]), missing('AspNetCore', L)],
  ['netcore-missing', L, assets([NC, AS], [pack(rt('AspNetCore', L))]), missing('NETCore', L)],
  ['windesktop-missing', W, assets([NC, AS, WD], both(W)), missing('WindowsDesktop', W)],
  ['target-rid-pack-missing', L, assets([NC], [pack(rt('NETCore', W))]), missing('NETCore', L)],
  ['wrong-rid-variant', L, assets([NC], [pack(rt('NETCore', 'linux-musl-x64'))]), missing('NETCore', L)],
  ['downloads-null', L, assets([NC], null), missing('NETCore', L)],
  ['line-11.0.0', L, assets([NC], [pack(rt('NETCore', L), '11.0.0')]), new RegExp(`${prefix(L)}no patched minimum is recorded for runtime line 11\\.0`)],
  ['line-11.0.1-patched-upstream-but-unrecorded', L, assets([NC], [pack(rt('NETCore', L), '11.0.1')]), new RegExp(`${prefix(L)}no patched minimum is recorded for runtime line 11\\.0`)],
  ['range-open', L, assets([NC], [{ name: rt('NETCore', L), version: '[10.0.16, )' }]), new RegExp(`${prefix(L)}.* has no exact released version`)],
  ['range-nonexact', L, assets([NC], [{ name: rt('NETCore', L), version: '[10.0.16, 10.0.20]' }]), new RegExp(`${prefix(L)}.* has no exact released version`)],
  ['version-absent', L, assets([NC], [{ name: rt('NETCore', L) }]), new RegExp(`${prefix(L)}.* has no exact released version`)],
  ['prerelease', L, assets([NC], [pack(rt('NETCore', L), '10.0.17-rc.1')]), new RegExp(`${prefix(L)}.* has no exact released version`)],
  ['other-rid-vulnerable', L, assets([NC], [pack(rt('NETCore', L)), pack(rt('NETCore', W), '10.0.15')]), below(rt('NETCore', W), L, '10.0.15')],
  ['multi-tfm-second-vulnerable', L, { project: { frameworks: { 'net10.0': { frameworkReferences: { [NC]: {} }, downloadDependencies: [pack(rt('NETCore', L))] }, 'net10.0-x': { frameworkReferences: { [NC]: {} }, downloadDependencies: [pack(rt('NETCore', L), '10.0.15')] } } } }, below(rt('NETCore', L), L, '10.0.15')],
  ['no-frameworks', L, { project: { frameworks: {} } }, new RegExp(`${prefix(L)}restore recorded no target framework\\.`)],
  ['frameworks-null', L, { project: {} }, new RegExp(`${prefix(L)}restore recorded no target framework\\.`)],
  ['no-project-key', L, {}, new RegExp(`${prefix(L)}restore recorded no target framework\\.`)],
  ['framework-entry-not-object', L, { project: { frameworks: { 'net10.0': 5 } } }, evaluated("framework 'net10\\.0' is not an object")],
  ['references-not-object', L, assets([NC], [pack(rt('NETCore', L))], { frameworkReferences: [] }), evaluated("frameworkReferences of 'net10\\.0' is not an object")],
  ['downloads-not-array', L, assets([NC], { name: rt('NETCore', L) }), evaluated("downloadDependencies of 'net10\\.0' is not an array")],
  ['download-entry-null', L, assets([NC], [null]), evaluated("downloadDependencies of 'net10\\.0' has an entry that is not an object")],
  ['json-array', L, [], evaluated('the file is not a JSON object')],
  ['json-empty-file', L, '', evaluated('the file is empty')],
  ['json-malformed', L, '{ not json', evaluated('.*'), { parity: 'prefix' }],
  ['assets-missing', L, null, new RegExp(`${prefix(L)}restore wrote no project\\.assets\\.json\\.`)],
  // The reader must follow the layout the restore used. A clean record at the other location is a stale decoy.
  ['artifacts-layout-vulnerable-with-clean-in-tree-decoy', L, vulnerable, below(rt('NETCore', L), L, '10.0.15'), { layout: 'artifacts', decoy: clean }],
  ['artifacts-layout-missing-with-clean-in-tree-decoy', L, null, new RegExp(`${prefix(L)}restore wrote no project\\.assets\\.json\\.`), { layout: 'artifacts', decoy: clean }],
  ['in-tree-layout-vulnerable-with-clean-artifacts-decoy', L, vulnerable, below(rt('NETCore', L), L, '10.0.15'), { decoy: clean }],
].map(([id, rid, a, re, extra = {}]) => ({ id, rid, assets: a, expect: 'refuse', message: re.source, ...extra }));

const cases = [...accept, ...refuse];
const raw = value => value === null || value === undefined ? null : (typeof value === 'string' ? value : JSON.stringify(value));
const layoutOf = c => c.layout ?? 'in-tree';

const unitHarness = String.raw`
param($Helper, $CasesFile, $Work)
$ErrorActionPreference = 'Stop'
. $Helper
$out = @()
foreach ($case in (Get-Content -LiteralPath $CasesFile -Raw | ConvertFrom-Json)) {
    $dir = Join-Path $Work $case.id
    $project = Join-Path $dir 'src/case.csproj'
    $artifacts = Join-Path $dir 'artifacts'
    $inTree = Join-Path $dir 'src/obj/project.assets.json'
    $viaArtifacts = Join-Path $artifacts 'obj/case/project.assets.json'
    $target = if ($case.layout -eq 'artifacts') { $viaArtifacts } else { $inTree }
    $other = if ($case.layout -eq 'artifacts') { $inTree } else { $viaArtifacts }
    foreach ($pair in @(@($target, $case.assetsRaw), @($other, $case.decoyRaw))) {
        if ($null -ne $pair[1]) { $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $pair[0]); [IO.File]::WriteAllText($pair[0], [string]$pair[1]) }
    }
    $status = 'accepted'; $message = ''
    try {
        if ($case.layout -eq 'artifacts') { Assert-ReleaseRuntimePacks -Project $project -RuntimeIdentifier $case.rid -ArtifactsPath $artifacts *>$null }
        else { Assert-ReleaseRuntimePacks -Project $project -RuntimeIdentifier $case.rid *>$null }
    } catch { $status = 'refused'; $message = $_.Exception.Message }
    $out += [pscustomobject]@{ id = $case.id; status = $status; message = $message }
}
[Console]::Out.WriteLine('@@JSON@@' + (ConvertTo-Json -InputObject @($out) -Depth 4 -Compress))
`;

function runPowerShell(helper, subset, label) {
  const dir = path.join(work, `ps-${label}`);
  mkdirSync(dir, { recursive: true });
  const prepared = subset.map(c => ({ id: c.id, rid: c.rid, layout: layoutOf(c), assetsRaw: raw(c.assets), decoyRaw: raw(c.decoy) }));
  const casesFile = path.join(dir, 'cases.json');
  writeFileSync(casesFile, JSON.stringify(prepared));
  const results = runPwsh(unitHarness, [helper, casesFile, dir], `unit-${label}`);
  return new Map((Array.isArray(results) ? results : [results]).map(r => [r.id, r]));
}

async function runNode(module, subset, label) {
  const dir = path.join(work, `js-${label}`);
  const results = new Map();
  for (const c of subset) {
    const caseDir = path.join(dir, c.id);
    const project = path.join(caseDir, 'src/case.csproj');
    const artifacts = path.join(caseDir, 'artifacts');
    const viaArtifacts = module.restoredAssetsPath(project, artifacts);
    const inTree = module.restoredAssetsPath(project);
    const [target, other] = layoutOf(c) === 'artifacts' ? [viaArtifacts, inTree] : [inTree, viaArtifacts];
    for (const [file, content] of [[target, raw(c.assets)], [other, raw(c.decoy)]]) {
      if (content === null) continue;
      mkdirSync(path.dirname(file), { recursive: true });
      writeFileSync(file, content);
    }
    try {
      module.assertRuntimePacks({ assetsPath: target, name: 'case', runtimeIdentifier: c.rid });
      results.set(c.id, { id: c.id, status: 'accepted', message: '' });
    } catch (error) { results.set(c.id, { id: c.id, status: 'refused', message: error.message }); }
  }
  return results;
}

function assertCases(results, subset, label) {
  for (const c of subset) {
    const r = results.get(c.id);
    assert.ok(r, `${label}: no result for ${c.id}`);
    if (c.expect === 'accept') assert.equal(r.status, 'accepted', `${label}: ${c.id} must be accepted, got: ${r.message}`);
    else {
      assert.equal(r.status, 'refused', `${label}: ${c.id} must be refused but was accepted`);
      assert.match(r.message, new RegExp(c.message), `${label}: ${c.id} was refused for the wrong reason: ${r.message}`);
    }
  }
}

assert.equal(new Set(cases.map(c => c.id)).size, cases.length, 'duplicate case id');
const psBaseline = runPowerShell(helperPath, cases, 'baseline');
assertCases(psBaseline, cases, 'PowerShell baseline');
const nodeBaseline = await runNode({ assertRuntimePacks, restoredAssetsPath }, cases, 'baseline');
assertCases(nodeBaseline, cases, 'Node baseline');
// One policy, two evaluators: they must never disagree. Only a JSON parser's own wording may differ.
for (const c of cases) {
  const [a, b] = [psBaseline.get(c.id), nodeBaseline.get(c.id)];
  assert.equal(a.status, b.status, `evaluators disagree on ${c.id}`);
  const normalize = message => c.parity === 'prefix' ? message.replace(/\(.*\)\.$/s, '(...).') : message;
  assert.equal(normalize(a.message), normalize(b.message), `evaluators give different reasons for ${c.id}`);
}
console.log(`Runtime pack gate: ${accept.length} controls accepted and ${refuse.length} refusals, identical in the PowerShell and Node evaluators.`);

// An unreadable policy refuses in both evaluators; there is no built-in fallback.
for (const [label, content] of [['absent', null], ['bad-schema', '{"schemaVersion":2}'], ['no-minimums', JSON.stringify({ ...JSON.parse(policyText), minimums: {} })],
  ['not-json', 'nope']]) {
  const dir = path.join(work, `policy-${label}`);
  mkdirSync(dir, { recursive: true });
  copyFileSync(helperPath, path.join(dir, 'ReleasePublish.Helpers.ps1'));
  copyFileSync(gatePath, path.join(dir, 'runtime-pack-gate.mjs'));
  if (content !== null) writeFileSync(path.join(dir, 'runtime-pack-policy.json'), content);
  const probe = { id: 'probe', rid: L, assets: clean };
  const ps = runPowerShell(path.join(dir, 'ReleasePublish.Helpers.ps1'), [probe], `policy-${label}`).get('probe');
  const js = (await runNode(await import(pathToFileURL(path.join(dir, 'runtime-pack-gate.mjs')).href + `?policy-${label}`), [probe], `policy-${label}`)).get('probe');
  for (const r of [ps, js]) {
    assert.equal(r.status, 'refused', `policy ${label}: an unreadable policy must refuse`);
    assert.match(r.message, /^Runtime pack check failed for case \(linux-x64\): runtime pack policy could not be read \(/);
  }
}
console.log('Runtime pack gate: a missing or invalid policy refuses in both evaluators.');

// ---------------------------------------------------------------- 2. release-script behavior with mocked dotnet
const mockPrelude = String.raw`
$global:Calls = [Collections.Generic.List[string]]::new()
$global:Scenario = @{ vulnerable = @{}; failRestore = @(); stale = @{} }
function dotnet {
    $verb = $args[0]
    $global:Calls.Add($verb + ':' + (($args | Select-Object -Skip 1) -join ' '))
    if ($verb -eq 'restore') {
        $project = $args[1]; $rid = $args[[Array]::IndexOf($args, '-r') + 1]
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        if ($global:Scenario.failRestore -contains $name) { $global:LASTEXITCODE = 19; return }
        $v = if ($global:Scenario.vulnerable.ContainsKey($name)) { $global:Scenario.vulnerable[$name] } else { @{ netcore = '10.0.16'; aspnet = '10.0.16' } }
        $obj = Join-Path (Split-Path -Parent $project) 'obj'
        $null = New-Item -ItemType Directory -Force -Path $obj
        $record = @{ project = @{ frameworks = @{ 'net10.0' = @{
            frameworkReferences = @{ 'Microsoft.NETCore.App' = @{}; 'Microsoft.AspNetCore.App' = @{} }
            downloadDependencies = @(@{ name = "Microsoft.NETCore.App.Runtime.$rid"; version = "[$($v.netcore), $($v.netcore)]" }, @{ name = "Microsoft.AspNetCore.App.Runtime.$rid"; version = "[$($v.aspnet), $($v.aspnet)]" }) } } } }
        $record | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $obj 'project.assets.json')
        $global:LASTEXITCODE = 0; return
    }
    $global:LASTEXITCODE = 0
}
function Invoke-Scenario($Name, [scriptblock]$Body) {
    $global:Calls.Clear()
    $problem = ''
    try { & $Body *>$null } catch { $problem = $_.Exception.Message }
    [pscustomobject]@{ name = $Name; problem = $problem; calls = @($global:Calls) }
}
`;

const restoreHarness = String.raw`
param($Helper, $Work)
$ErrorActionPreference = 'Stop'
. $Helper
${mockPrelude}
$hosts = 'ETL-SQL.App', 'ETL-SQL.Portal', 'ETL-SQL.Orchestrator.Service', 'ETL-SQL.WorkstationEditor'
$projects = @($hosts | ForEach-Object { $dir = Join-Path $Work $_; $null = New-Item -ItemType Directory -Force -Path $dir; Join-Path $dir "$_.csproj" })
$out = @()
foreach ($rid in 'win-x64', 'linux-x64', 'osx-x64', 'osx-arm64') {
    $global:Scenario = @{ vulnerable = @{}; failRestore = @(); stale = @{} }
    $out += Invoke-Scenario "clean|$rid" { Restore-ReleasePublishInputs -Projects $projects -RuntimeIdentifier $rid }
    for ($i = 0; $i -lt $hosts.Count; $i++) {
        $global:Scenario = @{ vulnerable = @{ $hosts[$i] = @{ netcore = '10.0.15'; aspnet = '10.0.16' } }; failRestore = @(); stale = @{} }
        $out += Invoke-Scenario "vulnerable|$rid|$i" { Restore-ReleasePublishInputs -Projects $projects -RuntimeIdentifier $rid }
        $global:Scenario = @{ vulnerable = @{ $hosts[$i] = @{ netcore = '10.0.16'; aspnet = '10.0.15' } }; failRestore = @(); stale = @{} }
        $out += Invoke-Scenario "vulnerable-aspnet|$rid|$i" { Restore-ReleasePublishInputs -Projects $projects -RuntimeIdentifier $rid }
    }
}
# A failed restore must stop at the restore error even when an older, clean assets file is on disk.
$global:Scenario = @{ vulnerable = @{}; failRestore = @(); stale = @{} }
Restore-ReleasePublishInputs -Projects @($projects[0]) -RuntimeIdentifier linux-x64 *>$null
$global:Scenario = @{ vulnerable = @{}; failRestore = @($hosts[0]); stale = @{} }
$out += Invoke-Scenario 'stale-clean-assets-restore-failed' { Restore-ReleasePublishInputs -Projects @($projects[0]) -RuntimeIdentifier linux-x64 }
# A stale vulnerable file is replaced by a successful restore, and a failed restore never reads it.
$global:Scenario = @{ vulnerable = @{ $hosts[0] = @{ netcore = '10.0.15'; aspnet = '10.0.15' } }; failRestore = @(); stale = @{} }
try { Restore-ReleasePublishInputs -Projects @($projects[0]) -RuntimeIdentifier linux-x64 *>$null } catch { }
$global:Scenario = @{ vulnerable = @{}; failRestore = @(); stale = @{} }
$out += Invoke-Scenario 'stale-vulnerable-assets-replaced' { Restore-ReleasePublishInputs -Projects @($projects[0]) -RuntimeIdentifier linux-x64 }
$global:Scenario = @{ vulnerable = @{ $hosts[1] = @{ netcore = '10.0.15'; aspnet = '10.0.15' } }; failRestore = @(); stale = @{} }
try { Restore-ReleasePublishInputs -Projects @($projects[1]) -RuntimeIdentifier linux-x64 *>$null } catch { }
$global:Scenario = @{ vulnerable = @{}; failRestore = @($hosts[1]); stale = @{} }
$out += Invoke-Scenario 'stale-vulnerable-assets-restore-failed' { Restore-ReleasePublishInputs -Projects @($projects[1]) -RuntimeIdentifier linux-x64 }
[Console]::Out.WriteLine('@@JSON@@' + (ConvertTo-Json -InputObject @($out) -Depth 5 -Compress))
`;
const restoreResults = runPwsh(restoreHarness, [helperPath, path.join(work, 'restore-fixture')], 'restore');
const byName = new Map(restoreResults.map(r => [r.name, r]));
const hostNames = ['ETL-SQL.App', 'ETL-SQL.Portal', 'ETL-SQL.Orchestrator.Service', 'ETL-SQL.WorkstationEditor'];
for (const rid of ['win-x64', 'linux-x64', 'osx-x64', 'osx-arm64']) {
  const clean = byName.get(`clean|${rid}`);
  assert.equal(clean.problem, '', `clean ${rid} refused: ${clean.problem}`);
  assert.equal(clean.calls.filter(c => c.startsWith('restore:')).length, hostNames.length);
  hostNames.forEach((host, i) => {
    for (const [kind, pk] of [['vulnerable', 'Microsoft.NETCore.App.Runtime'], ['vulnerable-aspnet', 'Microsoft.AspNetCore.App.Runtime']]) {
      const r = byName.get(`${kind}|${rid}|${i}`);
      assert.match(r.problem, new RegExp(`^Runtime pack check failed for ${host.replace(/\./g, '\\.')} \\(${rid}\\): ${pk.replace(/\./g, '\\.')}\\.${rid} 10\\.0\\.15 is below the patched minimum 10\\.0\\.16\\.$`), `${kind} ${rid} host ${i}: wrong refusal`);
      // Restore stops at the first refusal: hosts after the vulnerable one are not restored, and nothing is published.
      assert.equal(r.calls.filter(c => c.startsWith('restore:')).length, i + 1, `${kind} ${rid} host ${i}: restore did not stop at the refusal`);
      assert.equal(r.calls.some(c => c.startsWith('publish:')), false);
    }
  });
}
const staleClean = byName.get('stale-clean-assets-restore-failed');
assert.match(staleClean.problem, /^Publish input restore failed for ETL-SQL\.App \(linux-x64\), exit 19\./);
const staleReplaced = byName.get('stale-vulnerable-assets-replaced');
assert.equal(staleReplaced.problem, '', 'a successful restore must replace stale vulnerable assets');
const staleFailed = byName.get('stale-vulnerable-assets-restore-failed');
assert.match(staleFailed.problem, /^Publish input restore failed for ETL-SQL\.Portal \(linux-x64\), exit 19\./, 'a failed restore must not fall through to stale assets');
console.log('Runtime pack gate: restore-stage refusals verified for 4 RIDs x 4 hosts x 2 pack families, plus stale-assets controls.');

// Publish-TenantValidator.ps1 restores, verifies and publishes one RID at a time, with --no-restore.
const tenantFixture = path.join(work, 'tenant-fixture');
mkdirSync(path.join(tenantFixture, 'scripts'), { recursive: true });
mkdirSync(path.join(tenantFixture, 'src/ETL-SQL.TenantValidator'), { recursive: true });
for (const f of ['Publish-TenantValidator.ps1', 'ReleasePublish.Helpers.ps1', 'runtime-pack-policy.json']) copyFileSync(path.join(root, 'scripts', f), path.join(tenantFixture, 'scripts', f));
const tenantHarness = String.raw`
param($Fixture)
$ErrorActionPreference = 'Stop'
${mockPrelude}
$script = Join-Path $Fixture 'scripts/Publish-TenantValidator.ps1'
$out = @()
$global:Scenario = @{ vulnerable = @{}; failRestore = @(); stale = @{} }
$out += Invoke-Scenario 'clean' { & $script -OutputRoot (Join-Path $Fixture 'out-clean') }
$global:Scenario = @{ vulnerable = @{ 'ETL-SQL.TenantValidator' = @{ netcore = '10.0.15'; aspnet = '10.0.16' } }; failRestore = @(); stale = @{} }
$out += Invoke-Scenario 'vulnerable' { & $script -OutputRoot (Join-Path $Fixture 'out-vulnerable') }
[Console]::Out.WriteLine('@@JSON@@' + (ConvertTo-Json -InputObject @($out) -Depth 5 -Compress))
`;
const tenant = new Map(runPwsh(tenantHarness, [tenantFixture], 'tenant').map(r => [r.name, r]));
assert.equal(tenant.get('clean').problem, '');
assert.deepEqual(tenant.get('clean').calls.map(c => c.split(':')[0]), ['restore', 'publish', 'restore', 'publish', 'restore', 'publish']);
assert.ok(tenant.get('clean').calls.filter(c => c.startsWith('publish:')).every(c => c.includes('--no-restore')), 'tenant publish must use --no-restore');
assert.match(tenant.get('vulnerable').problem, /^Runtime pack check failed for ETL-SQL\.TenantValidator \(win-x64\): Microsoft\.NETCore\.App\.Runtime\.win-x64 10\.0\.15 is below the patched minimum 10\.0\.16\.$/);
assert.equal(tenant.get('vulnerable').calls.some(c => c.startsWith('publish:')), false, 'a vulnerable pack must stop the tenant validator before publish');
console.log('Runtime pack gate: tenant validator route verified (restore, verify, publish --no-restore per RID).');


// ---------------------------------------------------------------- 3. VS Code route: restore, verify, publish --no-restore
const platforms = ['win-x64', 'linux-x64', 'osx-x64', 'osx-arm64'];
assert.deepEqual(tools.map(([name]) => name), ['ETL-SQL', 'ETL-SQL-LSP', 'ETL-SQL-Report', 'ETL-SQL-Player'], 'the VSIX bundles four self-contained tools');
const recordFor = (platform, { netcore = '10.0.16', aspnet = '10.0.16' } = {}) =>
  assets([NC, AS], [pack(rt('NETCore', platform), netcore), pack(rt('AspNetCore', platform), aspnet)]);

// The restore and publish commands must agree on everything that selects runtime packs.
function assertEquivalent(restore, publish) {
  const props = args => args.filter(arg => arg.startsWith('-p:'));
  const value = (args, key) => args[args.indexOf(key) + 1];
  assert.equal(restore[0], 'restore');
  assert.equal(publish[0], 'publish');
  assert.equal(restore[1], publish[1], 'restore and publish must build the same project');
  assert.equal(value(restore, '-r'), value(publish, '-r'), 'restore and publish must use the same runtime identifier');
  assert.equal(value(restore, '--artifacts-path'), value(publish, '--artifacts-path'), 'restore and publish must share one artifacts path');
  assert.ok(restore.includes('-p:Configuration=Release') && value(publish, '-c') === 'Release', 'both must use the Release configuration');
  assert.ok(restore.includes('-p:SelfContained=true') && value(publish, '--self-contained') === 'true', 'both must be self-contained');
  for (const property of props(publish)) assert.ok(restore.includes(property), `restore is missing the publish property ${property}`);
  for (const property of props(restore)) assert.ok(['-p:Configuration=Release', '-p:SelfContained=true'].includes(property) || publish.includes(property), `restore carries ${property}, which publish does not`);
  assert.ok(publish.includes('--no-restore'), 'publish must consume the verified restore');
  assert.ok(!restore.includes('--no-restore'));
}

async function drive(api, { platform, plan = () => ({}), seed = () => {} }) {
  const dir = mkdtempSync(path.join(work, 'vsix-'));
  const repoRoot = path.join(dir, 'repo');
  const artifactsPath = path.join(dir, 'publish-dotnet');
  const calls = [];
  const projectOf = name => tools.find(([n]) => n === name)[1];
  const run = async (command, args, detail) => {
    calls.push({ command, args, label: detail.label });
    if (detail.label.startsWith('restore tool ')) {
      const name = detail.label.slice('restore tool '.length);
      const behavior = plan(name);
      if (behavior.failRestore) throw new Error('Injected restore failure.');
      const target = path.join(args[args.indexOf('--artifacts-path') + 1], 'obj', projectOf(name), 'project.assets.json');
      if (behavior.assets !== null) { mkdirSync(path.dirname(target), { recursive: true }); writeFileSync(target, raw(behavior.assets ?? recordFor(platform))); }
      if (behavior.decoy) {
        const inTree = path.join(repoRoot, 'src', projectOf(name), 'obj/project.assets.json');
        mkdirSync(path.dirname(inTree), { recursive: true });
        writeFileSync(inTree, raw(behavior.decoy));
      }
    }
    return { stdout: '' };
  };
  seed({ artifactsPath, repoRoot, projectOf });
  const outputs = new Map(tools.map(([name]) => [name, path.join(dir, 'out', name)]));
  let error;
  try { await api.publishVerifiedTools({ run, root: repoRoot, tools, platform, artifactsPath, outputs }); } catch (caught) { error = caught; }
  return { calls, error, publishes: calls.filter(c => c.label.startsWith('publish ')), restores: calls.filter(c => c.label.startsWith('restore tool ')), artifactsPath };
}
const seedAll = record => ({ artifactsPath }) => {
  for (const [, project] of tools) {
    const file = path.join(artifactsPath, 'obj', project, 'project.assets.json');
    mkdirSync(path.dirname(file), { recursive: true });
    writeFileSync(file, raw(record));
  }
};

const realApi = { publishVerifiedTools };
const vsixRefusal = (project, platform, tail) => new RegExp(`^Runtime pack check failed for ${project.replace(/\./g, '\\.')} \\(${platform}\\): ${tail}`);
let vsixScenarios = 0;
for (const platform of platforms) {
  const ok = await drive(realApi, { platform });
  assert.equal(ok.error, undefined, `clean ${platform}: ${ok.error?.message}`);
  assert.deepEqual(ok.calls.map(c => c.label), [...tools.map(([n]) => `restore tool ${n}`), ...tools.map(([n]) => `publish ${n}`)]);
  for (const [index, [, project]] of tools.entries()) {
    assertEquivalent(ok.restores[index].args, ok.publishes[index].args);
    assert.ok(ok.restores[index].args[1].endsWith(`${project}.csproj`));
    assert.equal(ok.publishes[index].args[ok.publishes[index].args.indexOf('-o') + 1], path.join(path.dirname(ok.artifactsPath), 'out', tools[index][0]));
  }
  vsixScenarios++;
  for (const [index, [name, project]] of tools.entries()) {
    for (const [family, versions] of [['NETCore', { netcore: '10.0.15' }], ['AspNetCore', { aspnet: '10.0.15' }]]) {
      const run = await drive(realApi, { platform, plan: n => n === name ? { assets: recordFor(platform, versions) } : {} });
      assert.match(run.error?.message ?? '', vsixRefusal(project, platform, `Microsoft\\.${family}\\.App\\.Runtime\\.${platform} 10\\.0\\.15 is below the patched minimum 10\\.0\\.16\\.$`), `${platform} ${name} ${family}`);
      assert.equal(run.publishes.length, 0, `${platform} ${name}: a refused tool must stop publishing`);
      assert.equal(run.restores.length, index + 1, `${platform} ${name}: restore must stop at the refusal`);
      vsixScenarios++;
    }
  }
  const target = tools[2];
  const refusals = [
    ['missing assets', { assets: null }, /restore wrote no project\.assets\.json\.$/],
    ['malformed assets', { assets: '{ not json' }, /restore assets could not be evaluated/],
    ['wrong framework shape', { assets: { project: { frameworks: { 'net10.0': 5 } } } }, /restore assets could not be evaluated \(framework 'net10\.0' is not an object\)/],
    ['no framework recorded', { assets: { project: {} } }, /restore recorded no target framework\.$/],
    ['wrong RID', { assets: recordFor(platform === 'osx-arm64' ? 'linux-x64' : 'osx-arm64') }, new RegExp(`restored no Microsoft\\.NETCore\\.App\\.Runtime\\.${platform} pack\\.$`)],
    ['unrecorded line', { assets: recordFor(platform, { netcore: '11.0.1', aspnet: '11.0.1' }) }, /no patched minimum is recorded for runtime line 11\.0/],
    ['prerelease pack', { assets: recordFor(platform, { netcore: '10.0.17-rc.1' }) }, /has no exact released version/],
    ['vulnerable record beside a clean in-tree decoy', { assets: recordFor(platform, { netcore: '10.0.15' }), decoy: recordFor(platform) }, /is below the patched minimum 10\.0\.16\.$/],
    ['no record beside a clean in-tree decoy', { assets: null, decoy: recordFor(platform) }, /restore wrote no project\.assets\.json\.$/],
  ];
  for (const [label, behavior, expected] of refusals) {
    const run = await drive(realApi, { platform, plan: n => n === target[0] ? behavior : {} });
    assert.match(run.error?.message ?? '', expected, `${platform} ${label}`);
    assert.match(run.error.message, new RegExp(`^Runtime pack check failed for ${target[1].replace(/\./g, '\\.')} \\(${platform}\\)`));
    assert.equal(run.publishes.length, 0, `${platform} ${label}: nothing may publish`);
    vsixScenarios++;
  }
  // A failed restore never reaches the verifier, so an older record (clean or vulnerable) is never consulted.
  for (const seeded of [recordFor(platform), recordFor(platform, { netcore: '10.0.15' })]) {
    const run = await drive(realApi, { platform, plan: n => n === target[0] ? { failRestore: true } : {}, seed: seedAll(seeded) });
    assert.equal(run.error?.message, 'Injected restore failure.', `${platform}: a failed restore must surface its own error`);
    assert.equal(run.publishes.length, 0);
    vsixScenarios++;
  }
  // A successful restore replaces a stale vulnerable record.
  const replaced = await drive(realApi, { platform, seed: seedAll(recordFor(platform, { netcore: '10.0.15' })) });
  assert.equal(replaced.error, undefined, `${platform}: ${replaced.error?.message}`);
  assert.equal(replaced.publishes.length, 4);
  vsixScenarios += 1;
}
// The checker must reject every restore/publish disagreement, including the ones that selected a different pack set.
{
  const project = path.join(root, 'src/ETL-SQL.App/ETL-SQL.App.csproj');
  const restore = restoreArguments(project, L, '/a'), publish = publishArguments(project, L, '/a', '/o');
  assertEquivalent(restore, publish);
  assertEquivalent(restoreArguments(project, L, '/a', true, 'rc.1'), publishArguments(project, L, '/a', '/o', true, 'rc.1'));
  const swap = (args, from, to) => args.map(arg => arg === from ? to : arg);
  for (const [label, r, p] of [
    ['different property', restore, swap(publish, '-p:PublishReadyToRun=true', '-p:PublishReadyToRun=false')],
    ['property missing from restore', restore.filter(arg => arg !== '-p:IncludeNativeLibrariesForSelfExtract=true'), publish],
    ['extra restore property', [...restore, '-p:SomethingElse=1'], publish],
    ['different runtime identifier', restore, swap(publish, L, 'win-x64')],
    ['different artifacts path', restore, swap(publish, '/a', '/b')],
    ['different configuration', restore, swap(publish, 'Release', 'Debug')],
    ['framework-dependent publish', restore, swap(publish, 'true', 'false')],
    ['publish restores again', restore, publish.filter(arg => arg !== '--no-restore')],
  ]) assert.throws(() => assertEquivalent(r, p), undefined, `property check missed: ${label}`);
}
console.log(`Runtime pack gate: VS Code route verified for 4 tools x 4 platforms (${vsixScenarios} scenarios: vulnerable, missing, malformed, wrong RID or framework, stale and decoy records, property equivalence).`);

// The Node gate also runs as a command.
{
  const dir = path.join(work, 'cli');
  mkdirSync(dir, { recursive: true });
  writeFileSync(path.join(dir, 'clean.json'), JSON.stringify(clean));
  writeFileSync(path.join(dir, 'bad.json'), JSON.stringify(vulnerable));
  const cli = (...args) => spawnSync(process.execPath, [gatePath, ...args], { encoding: 'utf8' });
  const ok = cli('--assets', path.join(dir, 'clean.json'), '--name', 'case', '--rid', L);
  assert.equal(ok.status, 0);
  assert.match(ok.stdout, /^Runtime packs for case \(linux-x64\): Microsoft\.NETCore\.App\.Runtime\.linux-x64 10\.0\.16, Microsoft\.AspNetCore\.App\.Runtime\.linux-x64 10\.0\.16/);
  const bad = cli('--assets', path.join(dir, 'bad.json'), '--name', 'case', '--rid', L);
  assert.equal(bad.status, 1);
  assert.match(bad.stderr, /below the patched minimum 10\.0\.16\./);
  assert.equal(cli('--assets', path.join(dir, 'absent.json'), '--name', 'case', '--rid', L).status, 1);
  assert.equal(cli().status, 2);
}

// ---------------------------------------------------------------- 4. mutation checks
// Each mutant disables one safety branch. The listed cases are refused by the real code and must be ACCEPTED here.
// Policy mutants change data both evaluators read; code mutants change one evaluator.
const caseById = new Map(cases.map(c => [c.id, c]));
const parseCheck = String.raw`
param($File)
$errors = $null; $tokens = $null
[void][Management.Automation.Language.Parser]::ParseFile($File, [ref]$tokens, [ref]$errors)
[Console]::Out.WriteLine('@@JSON@@' + (ConvertTo-Json -InputObject @{ errors = @($errors | ForEach-Object { $_.Message }) } -Compress))
`;
let mutantCounter = 0;
async function mutate({ label, helper = helperText, gate = gateText, policy = policyText, orchestration = orchestrationText }) {
  const dir = path.join(work, `mutant-${++mutantCounter}`);
  mkdirSync(dir, { recursive: true });
  writeFileSync(path.join(dir, 'ReleasePublish.Helpers.ps1'), helper);
  writeFileSync(path.join(dir, 'runtime-pack-gate.mjs'), gate);
  writeFileSync(path.join(dir, 'runtime-pack-policy.json'), policy);
  writeFileSync(path.join(dir, 'publish-verified-tools.mjs'), orchestration);
  const parse = runPwsh(parseCheck, [path.join(dir, 'ReleasePublish.Helpers.ps1')], 'parse');
  assert.deepEqual(parse.errors, [], `mutant "${label}": PowerShell does not parse; that would not be detection`);
  JSON.parse(readFileSync(path.join(dir, 'runtime-pack-policy.json'), 'utf8'));
  const api = await import(pathToFileURL(path.join(dir, 'publish-verified-tools.mjs')).href);
  const gateApi = await import(pathToFileURL(path.join(dir, 'runtime-pack-gate.mjs')).href);
  return { dir, api, gateApi, helper: path.join(dir, 'ReleasePublish.Helpers.ps1') };
}
const replaceOnce = (text, from, to, label) => {
  assert.equal(text.split(from).length - 1, 1, `mutant "${label}": anchor must occur exactly once (not a detection)`);
  return text.replace(from, () => to);
};
const withPolicy = change => { const policy = JSON.parse(policyText); change(policy); return JSON.stringify(policy, null, 2); };
const unitFlips = async (mutant, label, flips, engines = ['powershell', 'node']) => {
  const subset = flips.map(id => caseById.get(id));
  const results = [];
  if (engines.includes('powershell')) results.push(['PowerShell', runPowerShell(mutant.helper, subset, `m${mutantCounter}`)]);
  if (engines.includes('node')) results.push(['Node', await runNode(mutant.gateApi, subset, `m${mutantCounter}`)]);
  for (const [engine, result] of results) for (const id of flips)
    assert.equal(result.get(id)?.status, 'accepted', `mutant "${label}" (${engine}): ${id} should be accepted once the safety branch is disabled (got: ${result.get(id)?.message})`);
};

const policyMutants = [
  ['minimum lowered', p => { assert.equal(p.minimums['10.0'], '10.0.16'); p.minimums['10.0'] = '10.0.15'; },
    ['aspnet-10.0.15', 'netcore-10.0.15-only', 'windesktop-10.0.15', 'other-rid-vulnerable', 'multi-tfm-second-vulnerable', 'artifacts-layout-vulnerable-with-clean-in-tree-decoy', 'in-tree-layout-vulnerable-with-clean-artifacts-decoy']],
  ['NETCore no longer required', p => { p.alwaysRequired = ['Microsoft.AspNetCore.App']; }, ['netcore-missing']],
  ['WindowsDesktop no longer required', p => { p.requiredWhenReferenced = ['Microsoft.AspNetCore.App']; }, ['windesktop-missing']],
  ['prerelease tolerated', p => { p.exactVersionPattern = '^\\[(\\d+)\\.(\\d+)\\.(\\d+)[^,]*,\\s*(\\d+\\.\\d+\\.\\d+)[^\\]]*\\]$'; }, ['prerelease']],
];
for (const [label, change, flips] of policyMutants) {
  await unitFlips(await mutate({ label, policy: withPolicy(change) }), label, flips);
}

const psMutants = [
  ['required-pack check removed', 'if (-not ($packs | Where-Object {', 'if ($false -and -not ($packs | Where-Object {', ['aspnet-missing', 'netcore-missing', 'windesktop-missing', 'target-rid-pack-missing', 'wrong-rid-variant', 'downloads-null']],
  ['exact-version equality removed', '-or "$($Matches[1]).$($Matches[2]).$($Matches[3])" -ne $Matches[4]', '', ['range-nonexact']],
  ['unknown line tolerated', 'if (-not $minimum) { throw', 'if ($false -and -not $minimum) { throw', ['line-11.0.0', 'line-11.0.1-patched-upstream-but-unrecorded']],
  ['non-target RID packs ignored', 'foreach ($pack in $packs) {', 'foreach ($pack in @($packs | Where-Object { $_[\'name\'] -like "*.$RuntimeIdentifier" })) {', ['other-rid-vulnerable']],
  ['artifacts path ignored', '$assetsPath = if ($ArtifactsPath) {', '$assetsPath = if ($false) {', ['artifacts-layout-vulnerable-with-clean-in-tree-decoy', 'artifacts-layout-missing-with-clean-in-tree-decoy']],
];
for (const [label, from, to, flips] of psMutants) {
  await unitFlips(await mutate({ label: `PowerShell: ${label}`, helper: replaceOnce(helperText, from, to, label) }), `PowerShell: ${label}`, flips, ['powershell']);
}

const nodeMutants = [
  ['required-pack check removed', 'if (!packs.some(pack => String(pack.name).toLowerCase() === expected))', 'if (false && !packs.some(pack => String(pack.name).toLowerCase() === expected))', ['aspnet-missing', 'netcore-missing', 'windesktop-missing', 'target-rid-pack-missing', 'wrong-rid-variant', 'downloads-null']],
  ['exact-version equality removed', '!match || `${match[1]}.${match[2]}.${match[3]}` !== match[4])', '!match)', ['range-nonexact']],
  ['unknown line tolerated', 'const minimum = policy.minimums.get(`${version[0]}.${version[1]}`);', 'const minimum = policy.minimums.get(`${version[0]}.${version[1]}`) ?? [0, 0, 0];', ['line-11.0.0', 'line-11.0.1-patched-upstream-but-unrecorded']],
  ['non-target RID packs ignored', 'for (const pack of packs) {', "for (const pack of packs.filter(p => String(p.name).toLowerCase().endsWith('.' + runtimeIdentifier.toLowerCase()))) {", ['other-rid-vulnerable']],
  ['artifacts path ignored', "artifactsPath ? path.join(artifactsPath, 'obj', name, 'project.assets.json')", "false ? path.join(artifactsPath, 'obj', name, 'project.assets.json')", ['artifacts-layout-vulnerable-with-clean-in-tree-decoy', 'artifacts-layout-missing-with-clean-in-tree-decoy']],
];
for (const [label, from, to, flips] of nodeMutants) {
  await unitFlips(await mutate({ label: `Node: ${label}`, gate: replaceOnce(gateText, from, to, label) }), `Node: ${label}`, flips, ['node']);
}

// Orchestration mutants: the VS Code route itself.
let orchestrationMutants = 0;
{
  const target = tools[1];
  const bypass = await mutate({ label: 'validator bypass', orchestration: replaceOnce(orchestrationText, 'assertRuntimePacks({ assetsPath', 'Object.keys({ assetsPath', 'validator bypass') });
  const bypassed = await drive(bypass.api, { platform: L, plan: n => n === target[0] ? { assets: recordFor(L, { netcore: '10.0.15' }) } : {} });
  assert.equal(bypassed.error, undefined, 'mutant "validator bypass": a vulnerable record should publish once verification is removed');
  assert.equal(bypassed.publishes.length, 4, 'mutant "validator bypass": all four tools should publish');
  const wrongLocation = await mutate({ label: 'verifier reads in-tree record', orchestration: replaceOnce(orchestrationText, 'restoredAssetsPath(projectFile(project), artifactsPath)', 'restoredAssetsPath(projectFile(project))', 'verifier reads in-tree record') });
  const decoyed = await drive(wrongLocation.api, { platform: L, plan: n => n === target[0] ? { assets: recordFor(L, { netcore: '10.0.15' }), decoy: recordFor(L) } : { decoy: recordFor(L) } });
  assert.equal(decoyed.error, undefined, 'mutant "verifier reads in-tree record": the clean decoy should be accepted');
  assert.equal(decoyed.publishes.length, 4);
  orchestrationMutants += 2;
  const project = path.join(root, 'src/ETL-SQL.App/ETL-SQL.App.csproj');
  for (const [label, from, to] of [
    ['publish restores again', "'--no-restore', ", ''],
    ['publish uses another artifacts path', "'--artifacts-path', artifactsPath, '-o'", "'--artifacts-path', artifactsPath + '-other', '-o'"],
    ['restore drops the publish properties', "...properties(shared), ...suffix(versionSuffix), '--artifacts-path'", "...suffix(versionSuffix), '--artifacts-path'"],
    ['restore drops the version suffix', "...suffix(versionSuffix), '--artifacts-path'", "'--artifacts-path'"],
  ]) {
    const mutant = await mutate({ label, orchestration: replaceOnce(orchestrationText, from, to, label) });
    assert.throws(() => assertEquivalent(mutant.api.restoreArguments(project, L, '/a', true, 'rc.1'), mutant.api.publishArguments(project, L, '/a', '/o', true, 'rc.1')), undefined, `mutant "${label}" was not detected`);
    orchestrationMutants++;
  }
}
console.log(`Runtime pack gate: ${policyMutants.length} policy, ${psMutants.length} PowerShell, ${nodeMutants.length} Node and ${orchestrationMutants} orchestration mutants each flip a refusal or fail the equivalence check; the harness runs clean before and after.`);

// ---------------------------------------------------------------- 5. self-contained route guard
const supported = 'supported: restores through Restore-ReleasePublishInputs and publishes with --no-restore';
const routes = new Map([
  ['scripts/ReleasePublish.Helpers.ps1', supported],
  ['scripts/Publish-TenantValidator.ps1', supported],
  ['scripts/publish-verified-tools.mjs', 'supported-js-engine: restores through the VS Code route and verifies before publish --no-restore'],
  // Development-only routes need an explicit decision, so the reason is the record.
  ['scripts/Measure-LeanWorkerProfile.ps1', 'development-only: non-shipping lean-worker measurement; self-contained only with -TrimExperiment; output is never packaged'],
]);
function walk(dir, out = []) {
  for (const name of readdirSync(dir)) {
    if (['checks', 'fixtures', 'node_modules', 'typecheck'].includes(name)) continue;
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) walk(full, out);
    else if (/\.(ps1|sh|mjs|js)$/.test(name)) out.push(full);
  }
  return out;
}
for (const script of ['publish-release.ps1', 'Publish-WindowsPayload.ps1', 'build-msi.ps1']) {
  const caller = readFileSync(path.join(root, 'scripts', script), 'utf8');
  assert.match(caller, /^\s*Publish-ReleaseHosts -Projects /m, script);
  assert.doesNotMatch(caller, /\bdotnet publish\b/i, script);
}
const selfContained = /(--self-contained'?,?\s*'?(true|\$selfContained)|-p:SelfContained=true)/i;
const found = new Map();
for (const file of walk(path.join(root, 'scripts'))) {
  const text = readFileSync(file, 'utf8');
  if (/publish|restore/i.test(text) && selfContained.test(text)) found.set(path.relative(root, file).replace(/\\/g, '/'), text);
}
for (const file of found.keys()) assert.ok(routes.has(file), `${file} publishes self-contained output but is not classified. Gate it through the shared policy or record a reason in the route table.`);
for (const file of routes.keys()) assert.ok(found.has(file), `${file} is classified but no longer publishes self-contained output. Remove it from the route table.`);
for (const [file, kind] of routes) {
  if (!kind.startsWith('supported:')) continue;
  const text = found.get(file).replace(/\r/g, '').replace(/`\n\s*/g, ' ');
  const restoreAt = text.indexOf('Restore-ReleasePublishInputs -');
  assert.ok(restoreAt >= 0, `${file}: no Restore-ReleasePublishInputs call`);
  const publishes = [...text.matchAll(/^\s*(?:&\s*)?dotnet publish\b[^\n]*$/gim)];
  assert.ok(publishes.length > 0, `${file}: expected a dotnet publish`);
  for (const m of publishes) {
    assert.ok(m.index > restoreAt, `${file}: publish precedes the gated restore`);
    assert.match(m[0], /--no-restore/, `${file}: publish must not restore again: ${m[0].trim()}`);
  }
}
// The VS Code coordinator delegates to the engine and keeps no publish of its own.
{
  const coordinator = readFileSync(path.join(root, 'scripts/package-vsix.mjs'), 'utf8');
  assert.match(coordinator, /import \{ publishVerifiedTools \} from '\.\/publish-verified-tools\.mjs';/);
  assert.match(coordinator, /await publishVerifiedTools\(\{ run, root, tools, platform,/);
  assert.doesNotMatch(coordinator, /'dotnet', \[\s*'publish'|'publish', path\.join|'--self-contained'/, 'package-vsix.mjs must not publish self-contained tools itself');
  assert.ok(coordinator.includes("'scripts/runtime-pack-gate.mjs'") && coordinator.includes("'scripts/publish-verified-tools.mjs'") && coordinator.includes("'scripts/runtime-pack-policy.json'"), 'the packaging input signature must cover the gate and its policy');
  const engine = found.get('scripts/publish-verified-tools.mjs');
  assert.ok(engine.indexOf('assertRuntimePacks({') > engine.indexOf('restoreArguments(projectFile(project)') && engine.indexOf('assertRuntimePacks({') < engine.indexOf('publishArguments(projectFile(project)'), 'verify after restore and before publish');
  assert.ok(/'--no-restore'/.test(engine));
}
// Container builds are framework-dependent: the base image supplies the runtime, so the image digest is the control.
const dockerfiles = [];
(function find(dir) {
  for (const name of readdirSync(dir)) {
    if (['node_modules', '.git', 'bin', 'obj', 'artifacts'].includes(name)) continue;
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) find(full);
    else if (/^Dockerfile(\..+)?$/.test(name)) dockerfiles.push(full);
  }
})(path.join(root, 'src'));
dockerfiles.push(path.join(root, 'tools/lean-worker-experiment/Dockerfile'));
assert.ok(dockerfiles.length >= 4, 'expected the four Dockerfiles');
for (const file of dockerfiles) {
  if (!existsSync(file)) continue;
  const text = readFileSync(file, 'utf8').replace(/\\\r?\n\s*/g, ' ');
  for (const m of text.matchAll(/dotnet publish[^\n]*/g)) assert.match(m[0], /--self-contained false/, `${path.relative(root, file)}: container publish must stay framework-dependent`);
}
console.log(`Runtime pack gate: ${routes.size} self-contained routes classified (${[...routes.values()].filter(v => v.startsWith('supported')).length} supported and gated, including the VS Code route); ${dockerfiles.length} Dockerfiles framework-dependent.`);

// ---------------------------------------------------------------- 6. servicing coupling
const props = readFileSync(path.join(root, 'Directory.Packages.props'), 'utf8');
const minimum = JSON.parse(policyText).minimums['10.0'];
assert.ok(minimum, 'could not read the 10.0 minimum from the policy');
for (const property of ['MicrosoftExtensionsVersion', 'EFCoreVersion']) {
  const value = new RegExp(`<${property}>([^<]+)</${property}>`).exec(props)?.[1];
  assert.equal(value, minimum, `${property} (${value}) and the runtime-pack minimum (${minimum}) must move together; change both deliberately`);
}
const sdk = JSON.parse(readFileSync(path.join(root, 'global.json'), 'utf8')).sdk;
assert.ok(sdk.version && sdk.rollForward, 'global.json must pin an SDK floor with an explicit roll-forward policy');
console.log(`Runtime pack gate: minimum ${minimum} matches the servicing packages.`);

rmSync(work, { recursive: true, force: true });
