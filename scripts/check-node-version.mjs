// RG06: .node-version is the only place the Node.js major is stated. This check fails when an
// `engines` pin, a workflow or a Dockerfile `node:` stage disagrees with it, so moving the toolchain
// is a change to .node-version plus the `engines` pins and lock files, and nothing else.
// The .NET images in a Dockerfile must have the major version of global.json in the same way.
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// Packages whose `engines.node` pin the version guards in scripts/lib read.
export const ENGINE_PACKAGES = ['scripts/typecheck', 'scripts/vsix', 'scripts/openvsx'];
// perf-ab builds an earlier release next to this one. That release states its own Node.js version, and
// releases up to v0.23.1 have no .node-version, so its `engines` pin is read instead.
const BASELINE_PIN = { workflow: '.github/workflows/perf-ab.yml', file: 'baseline/scripts/typecheck/package.json' };
const SKIP = new Set(['.git', 'node_modules', 'artifacts', 'release-validation', 'scratch', 'bin', 'obj']);

function walk(root, relative, keep, found = []) {
  for (const entry of readdirSync(path.join(root, relative), { withFileTypes: true })) {
    const child = relative ? `${relative}/${entry.name}` : entry.name;
    if (entry.isDirectory()) { if (!SKIP.has(entry.name)) walk(root, child, keep, found); }
    else if (keep(child)) found.push(child);
  }
  return found;
}

function dockerfiles(root) {
  try {
    const listed = execFileSync('git', ['-C', root, 'ls-files', '--', '*Dockerfile*'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
    if (existsSync(path.join(root, '.git'))) return listed.split('\n').filter(Boolean);
  } catch { /* not a checkout (fixture trees): walk instead */ }
  return walk(root, '', file => /(^|\/)Dockerfile[^/]*$/.test(file));
}

export function checkNodeVersion(root) {
  const problems = [];
  const read = relative => readFileSync(path.join(root, relative), 'utf8');
  let stated;
  try { stated = read('.node-version').trim(); }
  catch { return ['.node-version is missing.']; }
  if (!/^\d+$/.test(stated)) return [`.node-version must hold one Node.js major version, found '${stated}'.`];

  for (const directory of ENGINE_PACKAGES) {
    for (const [file, engines] of [
      [`${directory}/package.json`, json => json.engines],
      [`${directory}/package-lock.json`, json => json.packages?.['']?.engines],
    ]) {
      let pinned;
      try { pinned = engines(JSON.parse(read(file)))?.node; }
      catch { problems.push(`${file} is missing or invalid.`); continue; }
      if (pinned !== `${stated}.x`) problems.push(`${file} engines.node is '${pinned}', expected '${stated}.x' from .node-version.`);
    }
  }

  if (existsSync(path.join(root, '.github'))) {
    for (const file of walk(root, '.github', name => /\.ya?ml$/.test(name))) {
      read(file).split(/\r?\n/).forEach((line, index) => {
        // Block and flow (`with: { node-version: 26 }`) mappings alike. Only the basename is held to
        // .node-version, because a job may check the repository out under a path (perf-ab: candidate/).
        if (/(^|[\s{,])['"]?node-version['"]?\s*:/.test(line))
          problems.push(`${file}:${index + 1} sets node-version; use node-version-file: .node-version.`);
        const pinFile = /(?:^|[\s{,])['"]?node-version-file['"]?\s*:\s*['"]?([^'"\s#,}]+)/.exec(line)?.[1];
        const baselinePin = file === BASELINE_PIN.workflow && pinFile === BASELINE_PIN.file;
        if (pinFile && !baselinePin && path.posix.basename(pinFile) !== '.node-version')
          problems.push(`${file}:${index + 1} reads ${pinFile}; use .node-version.`);
      });
    }
  }

  let sdk;
  try { sdk = /^(\d+)\./.exec(JSON.parse(read('global.json')).sdk.version)?.[1]; } catch { /* reported below */ }
  if (!sdk) problems.push('global.json is missing or states no SDK version.');

  for (const file of dockerfiles(root)) {
    read(file).split(/\r?\n/).forEach((line, index) => {
      const tag = /^\s*FROM\s+(?:--platform=\S+\s+)?(?:docker\.io\/)?(?:library\/)?node:([^\s@]+)/i.exec(line)?.[1];
      if (tag && tag.split(/[.-]/)[0] !== stated)
        problems.push(`${file}:${index + 1} uses node:${tag}; .node-version states ${stated}.`);
      const dotnet = /^\s*FROM\s+(?:--platform=\S+\s+)?mcr\.microsoft\.com\/dotnet\/[^\s:@]+:([^\s@]+)/i.exec(line)?.[1];
      if (sdk && dotnet && dotnet.split(/[.-]/)[0] !== sdk)
        problems.push(`${file}:${index + 1} uses .NET ${dotnet}; global.json states ${sdk}.`);
    });
  }
  return problems;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = path.resolve(process.argv[2] ?? path.join(path.dirname(fileURLToPath(import.meta.url)), '..'));
  const problems = checkNodeVersion(root);
  if (problems.length) {
    console.error(`Node.js version pins disagree with .node-version:\n- ${problems.join('\n- ')}`);
    process.exit(1);
  }
  console.log(`Node.js pins agree with .node-version (${readFileSync(path.join(root, '.node-version'), 'utf8').trim()}).`);
}
