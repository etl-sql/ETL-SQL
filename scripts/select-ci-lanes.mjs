// Regular CI selection. Full release certification always selects every lane.
import { spawnSync } from 'node:child_process';
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
export const manifest = JSON.parse(readFileSync(new URL('./ci-impact.json', import.meta.url), 'utf8'));

export function validateManifest(policy) {
  if (policy.schemaVersion !== 1 || !Array.isArray(policy.lanes) || !policy.lanes.length ||
      new Set(policy.lanes).size !== policy.lanes.length ||
      policy.lanes.some(lane => !/^[a-z][a-z0-9-]*$/.test(lane)) ||
      !Array.isArray(policy.always) || !Array.isArray(policy.rules) || !policy.rules.length) {
    throw new Error('Invalid CI impact manifest.');
  }
  const validLanes = lanes => Array.isArray(lanes) && lanes.every(lane => policy.lanes.includes(lane));
  if (!validLanes(policy.always)) throw new Error('Unknown mandatory lane.');
  for (const rule of policy.rules) {
    if (!rule.name || typeof rule.pattern !== 'string' || !rule.pattern.startsWith('^') ||
        typeof rule.nativePackages !== 'boolean' ||
        (rule.lanes === '*' && !rule.nativePackages) ||
        (rule.lanes !== '*' && !validLanes(rule.lanes))) throw new Error('Invalid CI impact rule.');
    new RegExp(rule.pattern);
  }
  if (policy.testProjects !== undefined) {
    if (!Array.isArray(policy.testProjects) || !policy.testProjects.length ||
        new Set(policy.testProjects).size !== policy.testProjects.length ||
        policy.testProjects.some(project => typeof project !== 'string' || !/^[a-z0-9-]+$/.test(project))) {
      throw new Error('Invalid CI impact test projects.');
    }
  }
  if (policy.testProjectRules !== undefined) {
    if (!Array.isArray(policy.testProjects) || !Array.isArray(policy.testProjectRules) || !policy.testProjectRules.length) {
      throw new Error('Invalid CI impact test project rules.');
    }
    for (const rule of policy.testProjectRules) {
      if (!rule.name || typeof rule.pattern !== 'string' || !rule.pattern.startsWith('^') ||
          (rule.projects !== '*' && (!Array.isArray(rule.projects) || !rule.projects.length ||
            rule.projects.some(project => typeof project !== 'string' || !policy.testProjects.includes(project))))) {
        throw new Error('Invalid CI impact test project rule.');
      }
      new RegExp(rule.pattern);
    }
  }
  if (policy.push !== undefined) {
    const { areas, lanes } = policy.push;
    if (!areas || !lanes || Object.values(areas).some(pattern => typeof pattern !== 'string' || !pattern.startsWith('^')) ||
        Object.entries(lanes).some(([lane, names]) => !policy.lanes.includes(lane) || policy.always.includes(lane) ||
          !Array.isArray(names) || !names.length || names.some(name => !Object.hasOwn(areas, name)))) {
      throw new Error('Invalid CI impact push rules.');
    }
    Object.values(areas).forEach(pattern => new RegExp(pattern));
  }
}

function selectTestProjects(changedPaths, selectedLanes, { full, fallbackReason, lanes, policy }) {
  const declaredProjects = Array.isArray(policy.testProjects) ? policy.testProjects : ['engine', 'portal', 'language-server'];
  if (!selectedLanes.includes('build-and-test')) return [];
  if (full || fallbackReason || lanes !== undefined || !Array.isArray(policy.testProjectRules)) {
    return [...declaredProjects];
  }
  const selectedProjects = new Set();
  for (const changedPath of changedPaths) {
    const laneRule = policy.rules.find(r => new RegExp(r.pattern).test(changedPath));
    const ruleLanes = !laneRule || laneRule.lanes === '*' ? policy.lanes : laneRule.lanes;
    if (!ruleLanes.includes('build-and-test')) continue;
    const projectRule = policy.testProjectRules.find(r => new RegExp(r.pattern).test(changedPath));
    if (!projectRule || projectRule.projects === '*') {
      declaredProjects.forEach(project => selectedProjects.add(project));
    } else {
      projectRule.projects.forEach(project => selectedProjects.add(project));
    }
  }
  if (selectedProjects.size === 0) return [...declaredProjects];
  return declaredProjects.filter(project => selectedProjects.has(project));
}

// With `push`, the slow lanes of `policy.push` run only if a path is in one of their areas; the nightly run has
// all of them (#646). Release evidence must not use it: it needs every lane that a change can affect.
export function selectLanes(paths, { full = false, fallbackReason = null, lanes, push = false, policy = manifest } = {}) {
  validateManifest(policy);
  if (!Array.isArray(paths) || paths.some(p => typeof p !== 'string' || !p ||
      p.includes('\\') || p.startsWith('/') || p.split('/').some(part => part === '..' || part === '.'))) {
    throw new Error('Expected repository-relative Git paths.');
  }
  const selected = new Set(policy.always);
  const reasons = [];
  let nativePackages = Boolean(full || fallbackReason);
  if (lanes !== undefined) {
    if (push) throw new Error('A diagnostic selection is not a push.');
    if (full || !Array.isArray(lanes) || !lanes.length || lanes.some(lane => !policy.lanes.includes(lane) || lane === 'msi-upgrade')) {
      throw new Error('Diagnostic selection requires known lane names and cannot request full certification.');
    }
    lanes.forEach(lane => selected.add(lane));
    const selectedLanes = policy.lanes.filter(lane => selected.has(lane));
    return { schemaVersion: 1, advisory: false, certification: false, selection: 'diagnostic', nativePackages: true,
      lanes: selectedLanes, testProjects: selectTestProjects([], selectedLanes, { full, fallbackReason, lanes, policy }),
      reasons: [{ path: null, rule: 'Explicit diagnostic selection', lanes }] };
  }
  if (full || fallbackReason) {
    policy.lanes.forEach(lane => selected.add(lane));
    reasons.push({ path: null, rule: fallbackReason ?? 'Explicit full selection', lanes: [...policy.lanes], nativePackages: true });
  }
  const uniquePaths = [...new Set(paths)].sort();
  for (const changedPath of uniquePaths) {
    const rule = policy.rules.find(r => new RegExp(r.pattern).test(changedPath));
    const lanes = !rule || rule.lanes === '*' ? policy.lanes : rule.lanes;
    const packages = rule?.nativePackages ?? true;
    nativePackages ||= packages;
    lanes.forEach(lane => selected.add(lane));
    reasons.push({ path: changedPath, rule: rule?.name ?? 'Unknown path: full selection', lanes, nativePackages: packages });
  }
  const deferred = new Set();
  if (push && policy.push && !full && !fallbackReason) {
    for (const [lane, areas] of Object.entries(policy.push.lanes)) {
      if (!selected.has(lane)) continue;
      const patterns = areas.map(area => new RegExp(policy.push.areas[area]));
      if (!reasons.some(reason => reason.lanes.includes(lane) && patterns.some(pattern => pattern.test(reason.path)))) { selected.delete(lane); deferred.add(lane); }
    }
  }
  const selectedLanes = policy.lanes.filter(lane => selected.has(lane));
  return {
    ...(push ? { deferredLanes: policy.lanes.filter(lane => deferred.has(lane)) } : {}),
    schemaVersion: 1, advisory: false, certification: false, nativePackages,
    selection: full || fallbackReason || selected.size === policy.lanes.length ? 'full' : 'targeted',
    lanes: selectedLanes, testProjects: selectTestProjects(uniquePaths, selectedLanes, { full, fallbackReason, lanes, policy }), reasons,
  };
}

function git(cwd, args) {
  const result = spawnSync('git', args, { cwd, encoding: 'utf8', windowsHide: true, timeout: 30000, maxBuffer: 16 * 1024 * 1024 });
  if (result.error || result.status !== 0) throw new Error('Git comparison unavailable; selecting all lanes.');
  return result.stdout;
}

export function changedPaths({ cwd = root, base, head = 'HEAD', comparison = 'direct', workingTree = false } = {}) {
  if (!['direct', 'merge-base'].includes(comparison)) throw new Error('Invalid comparison mode.');
  try {
    const resolve = ref => {
      if (!ref || ref.startsWith('-') || /^0+$/.test(ref)) throw new Error('Missing comparison revision; selecting all lanes.');
      return git(cwd, ['rev-parse', '--verify', '--end-of-options', `${ref}^{commit}`]).trim();
    };
    const headSha = resolve(head);
    let baseSha = resolve(base);
    if (comparison === 'merge-base') baseSha = git(cwd, ['merge-base', baseSha, headSha]).trim();
    // Disable rename detection: the old deletion and new addition both participate in selection.
    const paths = git(cwd, ['diff', '--name-only', '-z', '--no-renames', baseSha, headSha, '--']).split('\0').filter(Boolean);
    if (workingTree) {
      paths.push(...git(cwd, ['diff', '--name-only', '-z', '--no-renames', headSha, '--']).split('\0').filter(Boolean));
      paths.push(...git(cwd, ['ls-files', '--others', '--exclude-standard', '-z']).split('\0').filter(Boolean));
    }
    return { paths: [...new Set(paths)].sort(), baseSha, headSha, comparison, workingTree };
  } catch (error) {
    return { paths: [], baseSha: null, headSha: null, comparison, workingTree, fallbackReason: error.message };
  }
}

export function runSelection(options) {
  const browserShards = [1, 2, 3];
  if (options.browserShard !== undefined) {
    if (options.full || !options.lanes?.includes('portal-browser-journey') || !/^[123]$/.test(options.browserShard)) {
      throw new Error('A browser shard requires explicit diagnostic portal-browser-journey selection and an index from 1 to 3.');
    }
    browserShards.splice(0, browserShards.length, Number(options.browserShard));
  }
  const changes = changedPaths(options);
  return { ...selectLanes(changes.paths, { full: options.full, fallbackReason: changes.fallbackReason, lanes: options.lanes, push: options.push }), browserShards, comparison: changes };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    const options = {};
    let output;
    const args = process.argv.slice(2);
    while (args.length) {
      const arg = args.shift();
      if (arg === '--full') options.full = true;
      else if (arg === '--working-tree') options.workingTree = true;
      else if (arg === '--push') options.push = true;
      else if (['--base', '--head', '--comparison', '--output', '--lanes', '--browser-shard'].includes(arg)) {
        const value = args.shift();
        if (!value || value.startsWith('--')) throw new Error(`Missing value for ${arg}.`);
        if (arg === '--output') output = value;
        else if (arg === '--lanes') options.lanes = value.split(',');
        else if (arg === '--browser-shard') options.browserShard = value;
        else options[arg.slice(2)] = value;
      } else throw new Error(`Unknown option: ${arg}`);
    }
    const report = runSelection(options);
    if (output) {
      const destination = path.resolve(output);
      mkdirSync(path.dirname(destination), { recursive: true });
      writeFileSync(destination, JSON.stringify(report, null, 2) + '\n');
    }
    console.log(JSON.stringify(report, null, 2));
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
