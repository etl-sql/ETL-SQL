import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

function version(value, prefix) {
  const match = new RegExp(`^${prefix}(\\d+)\\.(\\d+)\\.(\\d+)$`).exec(value);
  return match?.slice(1).map(BigInt);
}
function compare(a, b) {
  for (let i = 0; i < 3; i++) if (a[i] !== b[i]) return a[i] > b[i] ? 1 : -1;
  return 0;
}
export function activeBranches(refs, releases) {
  const stable = releases.filter(r => !r.draft && !r.prerelease)
    .map(r => version(r.tag_name, 'v')).filter(Boolean).sort(compare).at(-1);
  if (!stable) throw new Error('No stable release baseline; refusing an unbounded nightly selection.');
  return refs.flatMap(ref => {
    const candidate = version(ref.ref, 'refs/heads/release/v');
    if (!candidate || compare(candidate, stable) <= 0) return [];
    if (!/^[0-9a-f]{40}$/.test(ref.object?.sha ?? '')) throw new Error('Invalid release branch SHA.');
    return [{ branch: ref.ref.slice('refs/heads/'.length), sha: ref.object.sha }];
  });
}
const github = args => {
  const result = spawnSync('gh', args, { encoding: 'utf8', windowsHide: true, timeout: 60000 });
  if (result.error || result.status !== 0) throw new Error(`gh failed: ${result.error?.message ?? result.stderr}`);
  return result.stdout;
};
export function candidateBranches(repository, gh = github) {
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository ?? '')) throw new Error('A repository owner/name is required.');
  const pages = endpoint => JSON.parse(gh(['api', '--paginate', '--slurp', `repos/${repository}/${endpoint}`])).flat();
  return activeBranches(pages('git/matching-refs/heads/release/'), pages('releases?per_page=100'));
}
// A second schedule of the same night comes within this time; the next night comes after it.
const oneNight = 18 * 3600000;
export function dispatch(repository, gh = github, now = Date.now()) {
  const candidates = candidateBranches(repository, gh);
  // Nightly Tests runs the lanes no push runs (performance, scale assessment, fuzz smoke). It is
  // dispatched beside the rehearsal so its result never decides whether a night is green, and only
  // once GitHub has registered it from the default branch.
  const registered = JSON.parse(gh(['api', `repos/${repository}/actions/workflows?per_page=100`])).workflows;
  if (!Array.isArray(registered)) throw new Error('Missing workflow inventory.');
  const nightlyTests = registered.some(workflow => workflow.path === '.github/workflows/nightly-tests.yml');
  if (!nightlyTests) console.log('Nightly Tests is not registered on the default branch yet; not requesting it.');
  const workflows = [
    { file: 'nightly-release.yml', label: 'nightly', fields: candidate => ['-f', `candidate_sha=${candidate.sha}`] },
    ...(nightlyTests ? [{ file: 'nightly-tests.yml', label: 'Nightly Tests', fields: () => [] }] : []),
  ];
  for (const candidate of candidates) {
    for (const workflow of workflows) {
      // A still-running run for this branch already supplies the coverage; do not queue copies.
      const runs = JSON.parse(gh(['api', `repos/${repository}/actions/workflows/${workflow.file}/runs?event=workflow_dispatch&branch=${encodeURIComponent(candidate.branch)}&per_page=100`])).workflow_runs;
      if (!Array.isArray(runs)) throw new Error(`Missing ${workflow.label} run inventory.`);
      if (runs.some(run => run.status !== 'completed')) {
        console.log(`${workflow.label} already active for ${candidate.branch}; leaving it running.`);
        continue;
      }
      const same = runs.filter(run => run.head_sha === candidate.sha);
      if (same.some(run => run.conclusion === 'success' || now - Date.parse(run.created_at) < oneNight)) {
        console.log(`${workflow.label} already checked ${candidate.branch} at ${candidate.sha}; nothing to do.`);
        continue;
      }
      gh(['workflow', 'run', workflow.file, '--repo', repository, '--ref', candidate.branch, ...workflow.fields(candidate)]);
      console.log(`Requested ${workflow.label} ${candidate.branch} at ${candidate.sha}.`);
    }
  }
  return candidates;
}
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  // --list: main and the unreleased release branches, for the daily library check.
  if (process.argv[2] === '--list') console.log(JSON.stringify(['main', ...candidateBranches(process.env.GITHUB_REPOSITORY).map(candidate => candidate.branch)]));
  else dispatch(process.env.GITHUB_REPOSITORY);
}
