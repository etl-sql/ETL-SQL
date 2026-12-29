// Tag Release (tag-release.yml) is the release button: it tags the certified commit from Actions.
// Tags are immutable, so every gate must pass before the tag exists, and a rerun must reuse a tag
// already on the candidate. The Marketplace publish must use the packaging vsce and be rerunnable.
// Static guarantees on the real workflows plus an execution of the real tag commands with mocks.
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import path from 'node:path';

const read = name => readFileSync(new URL(`../../${name}`, import.meta.url), 'utf8').replaceAll('\r\n', '\n');
function jobsOf(workflow) {
  return Object.fromEntries(workflow.split(/^jobs:\n/m)[1].split(/^(?=  [\w-]+:\n)/m)
    .filter(block => /^  [\w-]+:\n/.test(block)).map(block => [block.match(/^  ([\w-]+):/)[1], block]));
}
function stepOf(jobs, job, name) {
  const block = jobs[job]?.split(/^      - /m).find(candidate => candidate.split('\n')[0] === `name: ${name}`);
  assert.ok(block, `${job}: missing step ${name}`);
  return block;
}
const runOf = step => step.match(/^        run: \|\n((?:          [^\n]*\n|\n)+)/m)[1].replace(/^          /gm, '');

const workflow = read('.github/workflows/tag-release.yml');
const jobs = jobsOf(workflow);

// Only a person starts it, on a release branch, for one named commit that is that branch's HEAD.
assert.match(workflow, /^on:\n  workflow_dispatch:\n    inputs:\n      candidate_sha:\n/m);
assert.doesNotMatch(workflow, /^  (?:push|schedule|workflow_run|pull_request\w*):/m);
assert.match(workflow, /^permissions:\n  contents: read\n/m);
const identity = stepOf(jobs, 'verify-candidate', 'Verify candidate is the release branch HEAD');
assert.match(identity, /GITHUB_REF -notmatch '\^refs\/heads\/release\/v\\d\+\\\.\\d\+\\\.\\d\+\$'/);
assert.match(identity, /CANDIDATE_SHA -cne \$env:GITHUB_SHA/);

// Every gate the Release run checks after the tag runs here first, against the same commit.
for (const [job, name, script] of [
  ['verify-candidate', 'Require final release metadata', 'check-release-metadata.mjs'],
  ['verify-candidate', 'Require the version tag to be free or already on the candidate', 'check-release-tag.mjs'],
  ['verify-candidate', 'Require exact-candidate CI and CodeQL evidence', 'collect-hosted-release-evidence.mjs'],
  ['verify-candidate', 'Require certified pre-tag Windows packages', 'collect-certified-windows.mjs'],
  ['verify-release-evidence', 'Require a green Release Evidence run on the candidate', 'collect-release-evidence.mjs'],
]) {
  const step = stepOf(jobs, job, name);
  assert.match(step, new RegExp(`scripts/${script.replaceAll('.', '\\.')}`), name);
  assert.doesNotMatch(step, /continue-on-error|^        if:/m, `${name} can never be skipped`);
}
const release = read('.github/workflows/release.yml');
for (const script of ['check-release-metadata.mjs', 'collect-hosted-release-evidence.mjs', 'collect-certified-windows.mjs', 'collect-release-evidence.mjs']) {
  assert.ok(release.includes(`scripts/${script}`), `Release no longer runs ${script}; update Tag Release to match`);
}

// The owner's sign-off: the approve job runs in the release-approval environment (required
// reviewers) only after both verification jobs passed, and the tag job waits for it.
assert.match(jobs.approve, /^    needs: \[verify-candidate, verify-release-evidence\]$/m);
assert.match(jobs.approve, /^    environment: release-approval$/m);
assert.match(jobs.approve, /^    permissions: \{\}$/m);
// Only the tag job can write a ref or start a run, and only after the approval.
assert.match(jobs.tag, /^    needs: \[verify-candidate, approve\]$/m);
assert.match(jobs.tag, /^    permissions:\n      contents: write\n      actions: write\n/m);
for (const job of ['verify-candidate', 'verify-release-evidence', 'approve']) assert.doesNotMatch(jobs[job], /git (?:tag|push)|gh workflow run|actions: write/, job);
const start = runOf(stepOf(jobs, 'tag', 'Start Release on the tag'));
assert.match(start, /gh workflow run release\.yml --repo "\$GITHUB_REPOSITORY" --ref "\$TAG_NAME" -f tag="\$TAG_NAME"/);

// Execute the real tag commands with git and node mocked: a new tag is created on the candidate and
// pushed by its full ref; a tag already on the candidate is reused, never recreated or moved.
const tagCommands = runOf(stepOf(jobs, 'tag', 'Create and push the release tag'));
const bash = process.platform === 'win32' && existsSync('C:/Program Files/Git/bin/bash.exe') ? 'C:/Program Files/Git/bin/bash.exe' : 'bash';
const root = mkdtempSync(path.join(tmpdir(), 'release-tag-workflow-'));
function execute({ remoteTag, tagCheck = 0 }) {
  const log = path.join(root, 'calls.log').replaceAll('\\', '/');
  rmSync(log, { force: true });
  const mock = `node() { printf 'node %s\\n' "$*" >> "${log}"; return ${tagCheck}; }
git() {
  printf 'git %s\\n' "$*" >> "${log}"
  if [ "$1" = ls-remote ]; then [ "$REMOTE_TAG" = true ]; return; fi
}
`;
  const result = spawnSync(bash, ['-c', mock + tagCommands], { cwd: root, encoding: 'utf8', windowsHide: true, timeout: 15000,
    env: { ...process.env, TAG_NAME: 'v1.2.3', CANDIDATE_SHA: 'a'.repeat(40), REMOTE_TAG: String(remoteTag) } });
  assert.equal(result.error, undefined);
  return { status: result.status, calls: existsSync(log) ? readFileSync(log, 'utf8').trim().split('\n') : [], output: result.stdout + result.stderr };
}
try {
  let run = execute({ remoteTag: false });
  assert.equal(run.status, 0, run.output);
  assert.equal(run.calls[0], `node scripts/check-release-tag.mjs v1.2.3 ${'a'.repeat(40)} origin`);
  assert.ok(run.calls.includes(`git tag -a v1.2.3 -m ETL-SQL v1.2.3 ${'a'.repeat(40)}`), run.calls.join('\n'));
  assert.equal(run.calls.at(-1), 'git push origin refs/tags/v1.2.3');

  run = execute({ remoteTag: true });
  assert.equal(run.status, 0, run.output);
  assert.ok(!run.calls.some(call => /^git (?:tag|push)/.test(call)), 'An existing tag on the candidate is reused.');

  run = execute({ remoteTag: false, tagCheck: 1 });
  assert.notEqual(run.status, 0, 'A tag elsewhere stops the run.');
  assert.ok(!run.calls.some(call => /^git (?:tag|push)/.test(call)));
} finally {
  rmSync(root, { recursive: true, force: true });
}

// Marketplace: the vsce that packaged the VSIXs publishes them, and a rerun skips what is published.
const vsce = JSON.parse(read('scripts/vsix/package.json')).devDependencies?.['@vscode/vsce']
  ?? JSON.parse(read('scripts/vsix/package.json')).dependencies?.['@vscode/vsce'];
assert.match(vsce, /^\d+\.\d+\.\d+$/, 'scripts/vsix pins an exact vsce');
// Release delegates to publish-marketplace.yml, the one publisher (also dispatchable to retry).
const marketplaceCall = jobsOf(release)['publish-marketplace'];
assert.match(marketplaceCall, /^    uses: \.\/\.github\/workflows\/publish-marketplace\.yml$/m);
assert.match(marketplaceCall, /^    needs: \[publish-release\]$/m);
assert.match(marketplaceCall, /^      tag: \$\{\{ inputs\.tag \|\| github\.ref_name \}\}$/m);
assert.match(marketplaceCall, /^    permissions:\n      contents: read\n      attestations: read\n      id-token: write\n/m);
assert.ok(!/@vscode\/vsce@/.test(release), 'Release must not publish with its own vsce');
const marketplace = read('.github/workflows/publish-marketplace.yml');
assert.match(marketplace, /^  workflow_call:\n    inputs:\n      tag:\n/m);
// Checkout empties the workspace: after the download it deleted v0.24.0's VSIX files before the upload.
assert.ok(marketplace.indexOf('actions/checkout@') < marketplace.indexOf('gh release download'), 'Marketplace publish checks out before it downloads the VSIX files');
assert.match(marketplace, /--signer-workflow "\$GITHUB_REPOSITORY\/\.github\/workflows\/release\.yml" --source-ref "refs\/tags\/\$TAG_NAME"/);
const publishes = marketplace.match(/@vscode\/vsce@\S+ publish[^\n]*/g);
assert.deepEqual(publishes, [`@vscode/vsce@${vsce} publish --oidc --skip-duplicate --packagePath "$vsix"`]);
// "Published" from vsce is only an accepted upload: v0.22.0 went green with 3 of 4 targets never listed.
// Each target must show as validated in the public gallery before the next upload.
assert.match(marketplace, /until listed "\$version" "\$target"; do/, 'Marketplace publish waits for each target to validate');
assert.match(marketplace, /--connect-timeout 10 --max-time 30/, 'Gallery probes cannot hang past the polling budget');
assert.match(marketplace, /if \(\( deadline > publish_deadline \)\); then deadline=\$publish_deadline; fi/, 'Per-target waits share the overall step budget');
assert.match(marketplace, /timeout 5m npx/, 'An upload cannot consume an unbounded part of the step budget');
assert.match(marketplace, /if listed "\$version" "\$target"; then\n\s+echo .*already live; skipping/, 'Marketplace publish skips targets already live');

// npm: only a maintainer releases. The workflow stages, from main, on request, after every install test.
const npmSource = read('.github/workflows/publish-npm.yml'), npmJobs = jobsOf(npmSource);
assert.ok(!/publish-npm\.yml/.test(release), 'npm trusts the workflow that was started, so Release cannot call this one');
assert.ok(!/workflow_call:|NODE_AUTH_TOKEN|NPM_TOKEN|secrets\./.test(npmSource), 'npm publishing uses OIDC, never a stored token');
assert.deepEqual(npmSource.match(/npm (?:stage )?publish[^\n]*/g), ['npm stage publish "./$package" --access public --tag "$tag"']);
assert.match(npmJobs.stage, /^    if: github\.event_name == 'workflow_dispatch' && inputs\.stage && github\.ref == 'refs\/heads\/main'$/m);
assert.match(npmJobs.stage, /^    needs: smoke$/m);
assert.match(npmJobs.smoke, /^    needs: pack$/m);
assert.match(npmJobs.pack, /--source-ref "refs\/tags\/\$TAG_NAME" --source-digest "\$sha"/, 'npm builds only the commit Release signed');
assert.match(npmJobs.pack, /^          ref: \$\{\{ steps\.release\.outputs\.sha \|\| github\.sha \}\}$/m);
assert.match(npmSource, /\*-rc\.\* \]\]; then tag=rehearsal; fi/, 'a release candidate never takes the latest tag');
for (const os of ['windows-latest', 'ubuntu-latest', 'macos-15-intel', 'macos-15']) assert.ok(npmJobs.smoke.includes(`os: ${os} }`), `npm install test covers ${os}`);
assert.deepEqual(Object.keys(npmJobs).filter(job => /id-token: write/.test(npmJobs[job])), ['stage']);

// Open VSX: started by hand, checks by default, and publishes only verified files from main after approval.
const openVsx = read('.github/workflows/publish-openvsx.yml'), openVsxJobs = jobsOf(openVsx);
assert.ok(!/publish-openvsx\.yml/.test(release), 'Open VSX trusts the workflow that was started, so Release cannot call this one');
assert.match(openVsx, /^on:\n  workflow_dispatch:\n/m);
assert.ok(!/^  (?:push|schedule|workflow_call|workflow_run|pull_request\w*):/m.test(openVsx), 'only a person starts an Open VSX publish');
assert.match(openVsx, /^      publish:\n(?:        [^\n]*\n)*?        default: false\n/m);
assert.ok(!/OVSX_PAT|--pat\b|secrets\./.test(openVsx), 'Open VSX publishing uses OIDC, never a stored token');
assert.match(openVsxJobs.verify, /--signer-workflow "\$GITHUB_REPOSITORY\/\.github\/workflows\/release\.yml" --source-ref "refs\/tags\/\$TAG_NAME" \\\n\s+--deny-self-hosted-runners$/m);
assert.match(openVsxJobs.publish, /^    needs: verify\n    if: inputs\.publish && github\.ref == 'refs\/heads\/main'$/m);
assert.match(openVsxJobs.publish, /^    environment: open-vsx$/m);
assert.ok(!/\bnpx\b/.test(openVsx), 'the job that can publish runs only the locked publisher');
assert.match(openVsxJobs.publish, /npm ci --ignore-scripts --prefix scripts\/openvsx$/m);
assert.match(JSON.parse(read('scripts/openvsx/package.json')).devDependencies.ovsx, /^\d+\.\d+\.\d+$/);
assert.deepEqual(openVsx.match(/ovsx publish[^\n]*/g), ['ovsx publish --trusted-publishing --skip-duplicate --packagePath "$vsix"']);
assert.match(openVsxJobs.publish, /^          OVSX_TIMEOUT: 480000 /m, 'waits longer than the 30 seconds ovsx allows for an answer');
assert.match(openVsxJobs.publish, /sha256sum --check --strict <<< "\$VERIFIED"\n\s+for vsix/, 'uploads only the files the verify job checked');
assert.deepEqual(Object.keys(openVsxJobs).filter(job => /id-token: write/.test(openVsxJobs[job])), ['publish']);

console.log('Tag Release: dispatch-only on a release-branch HEAD, every Release gate before the tag, tag reused never moved, Release started on the tag; Marketplace publish pinned and rerunnable.');
