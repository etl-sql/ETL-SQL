#!/usr/bin/env node
/**
 * HY10 repository hygiene gate.
 *
 * Fails when the repository:
 *   1. Contains a tracked top-level folder that nothing outside itself references.
 *   2. Contains a tracked top-level script under scripts/ that nothing outside itself references.
 *   3. Commits run output (TestResults/, *.trx, release-validation/, scratch/, or raw
 *      certification-results/ outside the allowlist).
 *   4. Tracks a file larger than 5 MiB without an entry in scripts/repo-hygiene-allowlist.json.
 *   5. Raises any dead-code analyzer or knip baseline count above the base ref (ratchet).
 *
 * Usage:
 *   node scripts/check-repo-hygiene.mjs
 *   node scripts/check-repo-hygiene.mjs --base <git-ref>
 */
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const defaultRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const SCRIPT_EXTENSIONS = new Set(['.mjs', '.js', '.ps1', '.sh', '.py']);
const BASELINE_FILES = [
  'build/analyzers/dead-code-baseline.json',
  'build/analyzers/inspectcode-baseline.json',
  'build/analyzers/knip-baseline.json',
];

function runGit(repoRoot, args, { allowFailure = false } = {}) {
  const result = spawnSync('git', args, {
    cwd: repoRoot,
    encoding: 'utf8',
    maxBuffer: 1 << 28,
    windowsHide: true,
  });
  if (result.error) throw result.error;
  if (result.status !== 0 && !(allowFailure && result.status === 1)) {
    throw new Error(`git ${args.join(' ')} failed: ${result.stderr}`);
  }
  return result.stdout;
}

const toLines = text => text.split(/\r?\n/).filter(Boolean);

function loadAllowlist(repoRoot) {
  const allowlistPath = path.join(repoRoot, 'scripts/repo-hygiene-allowlist.json');
  if (!fs.existsSync(allowlistPath)) {
    return { maxFileBytes: 5 * 1024 * 1024, largeFiles: new Set(), certificationResults: [] };
  }
  const raw = JSON.parse(fs.readFileSync(allowlistPath, 'utf8'));
  return {
    maxFileBytes: typeof raw.maxFileBytes === 'number' && raw.maxFileBytes > 0 ? raw.maxFileBytes : 5 * 1024 * 1024,
    largeFiles: new Set((raw.largeFiles ?? []).map(entry => (typeof entry === 'string' ? entry : entry.path))),
    certificationResults: raw.certificationResults ?? [],
  };
}

function isAllowedCertificationPath(file, allowedEntries) {
  for (const entry of allowedEntries) {
    if (entry.endsWith('/')) {
      if (file.startsWith(entry)) return true;
    } else if (file === entry) {
      return true;
    }
  }
  return false;
}

function trackedFileSize(repoRoot, file, treeSizes) {
  const fullPath = path.join(repoRoot, file);
  try {
    return fs.statSync(fullPath).size;
  } catch {
    return treeSizes.get(file) ?? 0;
  }
}

function parseBaselineCount(jsonText, fileLabel) {
  const parsed = JSON.parse(jsonText);
  if (typeof parsed.total !== 'number' || !Array.isArray(parsed.findings)) {
    throw new Error(`${fileLabel}: missing numeric 'total' or 'findings' array.`);
  }
  return Math.max(parsed.total, parsed.findings.length);
}

/**
 * Evaluates all repository hygiene rules against `repoRoot`.
 * Returns an array of human-readable violation strings (empty when clean).
 */
export function checkRepoHygiene(repoRoot = defaultRoot, { baseRef = null } = {}) {
  const problems = [];
  const allowlist = loadAllowlist(repoRoot);
  const tracked = toLines(runGit(repoRoot, ['ls-files']));

  // 1. Committed run output
  for (const file of tracked) {
    if (/(^|\/)TestResults\//i.test(file)) {
      problems.push(`[run-output] Tracked TestResults output is forbidden: ${file}`);
    } else if (/\.trx$/i.test(file)) {
      problems.push(`[run-output] Tracked .trx test result is forbidden: ${file}`);
    } else if (file.startsWith('release-validation/')) {
      problems.push(`[run-output] Tracked release-validation output is forbidden: ${file}`);
    } else if (file.startsWith('scratch/')) {
      problems.push(`[run-output] Tracked scratch output is forbidden: ${file}`);
    } else if (file.startsWith('certification-results/') && !isAllowedCertificationPath(file, allowlist.certificationResults)) {
      problems.push(`[run-output] Unlisted certification-results output (keep baselines/summaries only): ${file}`);
    }
  }

  // 2. Tracked files over 5 MiB without an allowlist entry
  const treeSizes = new Map();
  const treeOut = runGit(repoRoot, ['ls-tree', '-r', '-l', 'HEAD'], { allowFailure: true });
  for (const line of toLines(treeOut)) {
    const tab = line.indexOf('\t');
    if (tab < 0) continue;
    const size = Number(line.slice(0, tab).trim().split(/\s+/)[3]);
    treeSizes.set(line.slice(tab + 1), Number.isFinite(size) ? size : 0);
  }
  for (const file of tracked) {
    const size = trackedFileSize(repoRoot, file, treeSizes);
    if (size > allowlist.maxFileBytes && !allowlist.largeFiles.has(file)) {
      const mb = (size / (1024 * 1024)).toFixed(2);
      const limitMb = (allowlist.maxFileBytes / (1024 * 1024)).toFixed(1);
      problems.push(
        `[large-file] Tracked file exceeds ${limitMb} MiB without allowlist entry: ${file} (${mb} MiB). Add it to scripts/repo-hygiene-allowlist.json or generate it at test time.`);
    }
  }

  // 3. Unreferenced top-level folders
  const topFolders = [...new Set(tracked.filter(f => f.includes('/')).map(f => f.split('/')[0]))].sort();
  for (const folder of topFolders) {
    const matches = toLines(runGit(repoRoot, ['grep', '-l', '-F', `${folder}/`], { allowFailure: true }))
      .filter(f => !f.startsWith(`${folder}/`));
    if (matches.length === 0) {
      problems.push(
        `[unreferenced-folder] Top-level folder '${folder}/' is not referenced anywhere outside itself.`);
    }
  }

  // 4. Unreferenced top-level scripts under scripts/ (one batched git grep for speed)
  const topScripts = tracked.filter(f => {
    if (!f.startsWith('scripts/')) return false;
    const rest = f.slice('scripts/'.length);
    if (rest.includes('/')) return false;
    return SCRIPT_EXTENSIONS.has(path.extname(rest).toLowerCase());
  });
  if (topScripts.length > 0) {
    const byName = new Map(topScripts.map(f => [path.posix.basename(f), f]));
    const referenced = new Set();
    const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'etlsql-hygiene-grep-'));
    const patternsFile = path.join(tmpDir, 'scripts.txt');
    try {
      fs.writeFileSync(patternsFile, [...byName.keys()].join('\n') + '\n');
      const out = runGit(repoRoot, ['grep', '-o', '-F', '-f', patternsFile], { allowFailure: true });
      for (const line of toLines(out)) {
        const colon = line.indexOf(':');
        if (colon < 0) continue;
        const file = line.slice(0, colon);
        const matched = line.slice(colon + 1);
        const scriptFile = byName.get(matched);
        if (scriptFile && file !== scriptFile) referenced.add(scriptFile);
      }
    } finally {
      fs.rmSync(tmpDir, { recursive: true, force: true });
    }
    for (const scriptFile of topScripts) {
      if (!referenced.has(scriptFile)) {
        problems.push(
          `[unreferenced-script] Top-level script '${scriptFile}' is not referenced anywhere outside itself.`);
      }
    }
  }

  // 5. Analyzer and knip baseline ratchet (must never grow vs baseRef)
  if (baseRef) {
    for (const relPath of BASELINE_FILES) {
      const currentFull = path.join(repoRoot, relPath);
      if (!fs.existsSync(currentFull)) continue;
      // A baseline new in this change, or a base commit that is gone, has nothing to compare.
      const base = spawnSync('git', ['show', `${baseRef}:${relPath}`], {
        cwd: repoRoot, encoding: 'utf8', maxBuffer: 1 << 28, windowsHide: true,
      });
      if (base.error) throw base.error;
      const baseContent = base.status === 0 ? base.stdout : '';
      if (!baseContent.trim()) continue;
      const currentCount = parseBaselineCount(fs.readFileSync(currentFull, 'utf8'), relPath);
      const baseCount = parseBaselineCount(baseContent, `${baseRef}:${relPath}`);
      if (currentCount > baseCount) {
        problems.push(
          `[baseline-ratchet] ${relPath} grew from ${baseCount} to ${currentCount} findings (baselines may only shrink).`);
      }
    }
  }

  return problems;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2);
  let baseRef = null;
  for (let i = 0; i < args.length; i++) {
    if (args[i] === '--base' && i + 1 < args.length) {
      baseRef = args[++i];
    }
  }

  const problems = checkRepoHygiene(defaultRoot, { baseRef });
  if (problems.length > 0) {
    console.error(`Repository hygiene gate failed with ${problems.length} finding(s):`);
    for (const p of problems) console.error(`  - ${p}`);
    process.exit(1);
  }
  console.log('Repository hygiene gate passed.');
}
