import { spawnSync } from 'node:child_process';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { changedPaths, selectLanes } from './select-ci-lanes.mjs';

export const hostedPolicy = JSON.parse(readFileSync(new URL('./hosted-release-policy.json', import.meta.url), 'utf8'));

function ghApi(endpoint) {
  const result = spawnSync('gh', ['api', '--paginate', '--slurp', endpoint], {
    encoding: 'utf8', timeout: 60000, maxBuffer: 32 * 1024 * 1024, windowsHide: true,
  });
  if (result.error || result.status !== 0) throw new Error(`Cannot read hosted release evidence: ${endpoint}`);
  return JSON.parse(result.stdout);
}

function paged(pages, property) {
  if (!Array.isArray(pages) || !pages.length || pages.some(page => !Array.isArray(page[property]))) {
    throw new Error(`Invalid paginated ${property} response.`);
  }
  const records = pages.flatMap(page => page[property]);
  if (pages.some(page => page.total_count !== records.length) ||
      records.some(record => !Number.isSafeInteger(record.id) || record.id < 1) ||
      new Set(records.map(record => record.id)).size !== records.length) {
    throw new Error(`Incomplete or duplicate ${property} response.`);
  }
  return records;
}

function sameRepository(run, repository) {
  return run.repository?.full_name?.toLowerCase() === repository.toLowerCase() &&
    run.head_repository?.full_name?.toLowerCase() === repository.toLowerCase();
}

function missingCoverage(message, workflow) {
  return Object.assign(new Error(message), { code: 'INCOMPLETE_COVERAGE', workflow });
}

// After a failed-jobs rerun GitHub can list a passed job of an earlier attempt twice: as an exact copy, or
// as an entry that never got a runner. Only those extra entries are dropped; any other duplicate remains.
function withoutRelisted(jobs) {
  const kept = [];
  for (const job of jobs) {
    const passed = jobs.filter(other => other !== job && other.name === job.name && other.status === 'completed' && other.conclusion === 'success');
    const neverStarted = ['queued', 'pending', 'waiting'].includes(job.status) && !job.conclusion && !job.completed_at &&
      !job.runner_id && !job.steps?.length;
    const copyOfKept = job.status === 'completed' && job.conclusion === 'success' && job.started_at && job.completed_at && job.runner_id &&
      kept.some(other => passed.includes(other) && ['started_at', 'completed_at', 'runner_id'].every(field => other[field] === job[field]));
    if (!(passed.length && neverStarted) && !copyOfKept) kept.push(job);
  }
  return kept;
}

async function collectRequiredEvidence(repository, sha, {
  query = ghApi, now = Date.now(), policy = hostedPolicy, branch, partial = false,
} = {}) {
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository) || !/^[a-f0-9]{40}$/.test(sha)) {
    throw new Error('Supply a repository and exact lowercase candidate SHA.');
  }
  if (policy.schemaVersion !== 1 || !Number.isFinite(policy.maximumAgeHours) || policy.maximumAgeHours <= 0 ||
      !Array.isArray(policy.workflows) || !policy.workflows.length) throw new Error('Invalid hosted evidence policy.');
  const workflows = [];
  for (const configuredRequirement of policy.workflows) {
    const requirement = configuredRequirement;
    if (!/^[\w-]+\.yml$/.test(requirement.file) || !Array.isArray(requirement.jobs) || !requirement.jobs.length ||
        new Set(requirement.jobs).size !== requirement.jobs.length ||
        !Array.isArray(requirement.events) || !requirement.events.length) throw new Error('Invalid workflow requirement.');
    async function findRun(requirement) {
      const endpoint = `repos/${repository}/actions/workflows/${requirement.file}/runs?head_sha=${sha}&per_page=100`;
      const runs = paged(await query(endpoint), 'workflow_runs');
      const eligible = runs.filter(run => run.head_sha === sha && sameRepository(run, repository) &&
        (branch === undefined || run.head_branch === branch) &&
        run.path === `.github/workflows/${requirement.file}` && requirement.events.includes(run.event) &&
        ((!requirement.releaseBranchesOnly && run.head_branch === 'main') || /^release\/.+/.test(run.head_branch ?? '')));
      return eligible.sort((a, b) => b.id - a.id)[0];
    }
    const run = await findRun(requirement);
    if (!run) throw Object.assign(new Error(`Missing exact-candidate ${requirement.file} evidence on main or release/**.`), { code: 'MISSING_WORKFLOW_EVIDENCE' });
    // The latest candidate run owns the verdict. An older green run cannot conceal a newer failure.
    if (run.status !== 'completed' || run.conclusion !== 'success') {
      throw new Error(`${requirement.file} run ${run.id} is ${run.status}/${run.conclusion}. Inspect: gh run view ${run.id} --repo ${repository} --log-failed. Retry unchanged inputs: gh run rerun ${run.id} --repo ${repository} --failed`);
    }
    const created = Date.parse(run.created_at);
    if (!Number.isFinite(created) || created > now || now - created > policy.maximumAgeHours * 3600000 ||
        !Number.isSafeInteger(run.run_attempt) || run.run_attempt < 1) throw new Error(`Stale or invalid ${requirement.file} run.`);
    // Enumerate attempts explicitly. A failed-job retry need not include successful earlier
    // jobs, and the job API does not promise a run_attempt property on each job.
    const latestJobs = new Map();
    const history = [];
    for (let attempt = 1; attempt <= run.run_attempt; attempt++) {
      const attemptJobs = withoutRelisted(paged(await query(`repos/${repository}/actions/runs/${run.id}/attempts/${attempt}/jobs?per_page=100`), 'jobs'));
      if (new Set(attemptJobs.map(job => job.name)).size !== attemptJobs.length) throw new Error('Duplicate job names within an attempt.');
      for (const job of attemptJobs) {
        if (job.run_id !== run.id || job.head_sha !== sha) throw new Error('Job belongs to another candidate or run.');
        const previous = latestJobs.get(job.name);
        // Carried successes can receive new API IDs while retaining execution timestamps.
        const copiedExecution = previous && job.started_at && job.completed_at &&
          previous.started_at === job.started_at && previous.completed_at === job.completed_at &&
          previous.conclusion === job.conclusion;
        const originAttempt = previous && (previous.id === job.id || copiedExecution) ? previous.originAttempt : attempt;
        latestJobs.set(job.name, { ...job, originAttempt });
      }
      history.push({ attempt, jobs: attemptJobs.map(job => ({ id: job.id, name: job.name, conclusion: job.conclusion })) });
    }
    const jobs = [...latestJobs.values()];
    const retained = [];
    let omittedCoverage;
    for (const name of requirement.jobs) {
      const matches = jobs.filter(job => job.name === `${requirement.jobPrefix ?? ''}${name}`);
      if (matches.length === 0 || (matches.length === 1 && matches[0].conclusion === 'skipped')) {
        omittedCoverage ??= missingCoverage(`Required job did not run: ${requirement.file} / ${name}`, requirement.file);
        continue;
      }
      if (matches.length !== 1) throw new Error(`Required job must appear once: ${requirement.file} / ${name}`);
      const job = matches[0];
      const completed = Date.parse(job.completed_at);
      if (job.run_id !== run.id || job.head_sha !== sha || job.status !== 'completed' || job.conclusion !== 'success' ||
          !Number.isFinite(completed) || completed > now || completed < created) {
        throw new Error(`Missing, failed, skipped or invalid job evidence: ${requirement.file} / ${name}`);
      }
      retained.push({ id: job.id, name, attempt: job.originAttempt, conclusion: job.conclusion,
        completedAt: job.completed_at, url: job.html_url });
    }
    if (jobs.some(job => job.status !== 'completed' || !['success', 'skipped'].includes(job.conclusion))) {
      throw new Error(`${requirement.file} contains an unsuccessful job.`);
    }
    // Recheck after fetching jobs so a concurrent retry cannot mix run-attempt snapshots.
    const refreshedPages = await query(`repos/${repository}/actions/runs/${run.id}`);
    if (!Array.isArray(refreshedPages) || refreshedPages.length !== 1) throw new Error('Invalid run identity response.');
    const refreshed = refreshedPages[0];
    if (refreshed.id !== run.id || refreshed.head_sha !== sha || refreshed.run_attempt !== run.run_attempt ||
        refreshed.status !== 'completed' || refreshed.conclusion !== 'success' ||
        refreshed.path !== run.path || !sameRepository(refreshed, repository)) {
      throw new Error('Run changed during evidence collection; inspect and collect again.');
    }
    if (omittedCoverage && !partial) throw omittedCoverage;
    if (!partial && jobs.some(job => job.conclusion !== 'success')) throw new Error(`${requirement.file} contains a skipped job.`);
    workflows.push({ workflow: requirement.file, id: run.id, attempt: run.run_attempt, event: run.event,
      branch: run.head_branch, createdAt: run.created_at, url: run.html_url, jobs: retained, history });
  }
  return { schemaVersion: 1, scope: 'hosted-ci-and-codeql', fullReleaseCertification: false,
    repository, sourceSha: sha, collectedAt: new Date(now).toISOString(), workflows };
}

// Ancestry that Git cannot prove (a shallow clone, a missing object) means no reuse.
export const gitHistory = {
  isAncestor: (ancestor, sha) => {
    const result = spawnSync('git', ['merge-base', '--is-ancestor', ancestor, sha], { windowsHide: true, timeout: 30000 });
    return !result.error && result.status === 0;
  },
  changedPaths: (base, head) => changedPaths({ base, head }),
};

// Evidence reuse (docs/architecture/roadmaps/evidence-reuse-design.md, signed off 2026-11-10).
// The candidate's own run must pass every job whose lane the changes since an earlier full run can
// affect. The rest comes from that earlier run: an ancestor on the same branch, inside the window,
// collected without reuse, so evidence never chains. Unknown paths select every lane.
async function collectReusedEvidence(repository, sha, configured, { query, now, policy, branch, history }) {
  const lanesByJob = configured.reuse?.lanes;
  if (!lanesByJob || configured.fallback?.file !== 'ci.yml') return null;
  for (const name of configured.jobs) {
    if (!(name in lanesByJob) || (lanesByJob[name] !== null && typeof lanesByJob[name] !== 'string')) throw new Error(`Invalid reuse lane for ${configured.file} / ${name}.`);
  }
  const primary = { ...configured, fallback: undefined, nightlyFallback: undefined, reuse: undefined };
  const own = { ...primary, ...configured.fallback };
  let candidate;
  try {
    candidate = (await collectRequiredEvidence(repository, sha, { query, now, branch, partial: true,
      policy: { ...policy, workflows: [own] } })).workflows[0];
  } catch (error) {
    if (error.code === 'MISSING_WORKFLOW_EVIDENCE') return null;
    throw error;
  }
  const since = new Date(now - policy.maximumAgeHours * 3600000).toISOString();
  const earlier = [];
  for (const source of [primary, own, ...(configured.nightlyFallback ? [{ ...primary, ...configured.nightlyFallback }] : [])]) {
    const endpoint = `repos/${repository}/actions/workflows/${source.file}/runs?branch=${encodeURIComponent(candidate.branch)}&status=success&created=%3E%3D${since}&per_page=100`;
    for (const run of paged(await query(endpoint), 'workflow_runs')) {
      if (/^[a-f0-9]{40}$/.test(run.head_sha) && run.head_sha !== sha && run.head_branch === candidate.branch &&
          sameRepository(run, repository) && !earlier.some(item => item.sha === run.head_sha)) earlier.push({ sha: run.head_sha, id: run.id });
    }
  }
  for (const { sha: ancestor } of earlier.sort((a, b) => b.id - a.id)) {
    if (!history.isAncestor(ancestor, sha)) continue;
    let base;
    try {
      base = await collectHostedEvidence(repository, ancestor, { query, now, branch: candidate.branch, history,
        policy: { ...policy, workflows: [{ ...configured, reuse: undefined }] } });
    } catch { continue; }
    const changes = history.changedPaths(ancestor, sha);
    const affected = selectLanes(changes.paths, { fallbackReason: changes.fallbackReason });
    const reused = [];
    for (const name of configured.jobs) {
      const lane = lanesByJob[name];
      if (lane !== null && !affected.lanes.includes(lane)) { reused.push(name); continue; }
      if (!candidate.jobs.some(job => job.name === name)) {
        throw missingCoverage(`Required job did not run: ${own.file} / ${name}; the changes since ${ancestor} affect lane ${lane ?? '(always)'}.`, own.file);
      }
    }
    const baseRun = base.workflows[0];
    return [
      { ...candidate, jobs: candidate.jobs.filter(job => !reused.includes(job.name)) },
      { ...baseRun, jobs: baseRun.jobs.filter(job => reused.includes(job.name)),
        reusedFor: { candidateSha: sha, sourceSha: ancestor, changedPaths: changes.paths, rules: affected.reasons, lanes: affected.lanes, jobs: reused } },
    ];
  }
  return null;
}

export async function collectHostedEvidence(repository, sha, {
  query = ghApi, now = Date.now(), policy = hostedPolicy, branch, history = gitHistory,
} = {}) {
  if (policy.schemaVersion !== 1 || !Number.isFinite(policy.maximumAgeHours) || policy.maximumAgeHours <= 0 ||
      !Array.isArray(policy.workflows) || !policy.workflows.length) throw new Error('Invalid hosted evidence policy.');
  const workflows = [];
  for (const configured of policy.workflows) {
    const primary = { ...configured, fallback: undefined, nightlyFallback: undefined, reuse: undefined };
    const sources = [primary,
      ...(configured.fallback ? [{ ...primary, ...configured.fallback }] : []),
      ...(configured.nightlyFallback ? [{ ...primary, ...configured.nightlyFallback }] : [])];
    let selected;
    let missing;
    let incomplete;
    for (let index = 0; index < sources.length; index++) {
      const requirement = sources[index];
      try {
        selected = await collectRequiredEvidence(repository, sha, { query, now, branch, policy: { ...policy, workflows: [requirement] } });
        break;
      } catch (error) {
        if (error.code === 'MISSING_WORKFLOW_EVIDENCE') { missing = error; continue; }
        // A green targeted push may omit required lanes. Only that case may use nightly CI.
        // Existing explicit certification, API errors, failed runs and invalid evidence still stop.
        if (index === 1 && configured.fallback?.file === 'ci.yml' && error.code === 'INCOMPLETE_COVERAGE') {
          incomplete = error;
          continue;
        }
        throw error;
      }
    }
    if (!selected) {
      const reused = await collectReusedEvidence(repository, sha, configured, { query, now, policy, branch, history });
      if (!reused) throw incomplete ?? missing;
      workflows.push(...reused);
      continue;
    }
    workflows.push(...selected.workflows);
  }
  return { schemaVersion: 1, scope: 'hosted-ci-and-codeql', fullReleaseCertification: false,
    repository, sourceSha: sha, collectedAt: new Date(now).toISOString(), workflows };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    if (process.argv.length !== 5) throw new Error('Usage: node scripts/collect-hosted-release-evidence.mjs <owner/repo> <SHA> <output.json>');
    const manifest = await collectHostedEvidence(process.argv[2], process.argv[3]);
    const output = path.resolve(process.argv[4]);
    mkdirSync(path.dirname(output), { recursive: true });
    writeFileSync(output, JSON.stringify(manifest, null, 2) + '\n');
    console.log(`Hosted CI/CodeQL evidence verified for ${manifest.sourceSha}; saved ${output}. Other release certifications remain required.`);
  } catch (error) { console.error(error.message); process.exitCode = 1; }
}
