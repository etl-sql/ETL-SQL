// Build the npm tarballs: a small launcher, plus one package per platform in which the CLI and TUI
// share a single copy of the engine and the .NET runtime (#247). This command never publishes.
// Usage: node scripts/npm-distribution/pack.mjs --output <new directory> [--version-suffix rc.1] [--platforms win-x64,...]
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { stageSharedRuntime } from '../package-vsix.mjs';
import { publishVerifiedTools } from '../publish-verified-tools.mjs';

// npm refused 299 MB with 413 and hosts packages of 190 MB. It documents no limit.
const maximumBytes = 190_000_000;
const targets = { 'win-x64': ['win32', 'x64'], 'linux-x64': ['linux', 'x64'], 'osx-x64': ['darwin', 'x64'], 'osx-arm64': ['darwin', 'arm64'] };
const tools = [['ETL-SQL', 'ETL-SQL.App'], ['ETL-SQL-TUI', 'ETL-SQL.TUI']];
const notices = ['LICENSE.md', 'NOTICE.md', 'THIRD-PARTY-NOTICES.md'];
const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '../..');

const { values } = parseArgs({ options: { output: { type: 'string' }, 'version-suffix': { type: 'string', default: '' }, platforms: { type: 'string' } } });
assert.ok(values.output, '--output is required.');
const versionSuffix = values['version-suffix'];
assert.match(versionSuffix, /^(rc\.\d+)?$/, 'The version suffix must look like rc.1.');
const platforms = values.platforms ? values.platforms.split(',') : Object.keys(targets);
for (const platform of platforms) {
    assert.ok(Object.hasOwn(targets, platform), `Unsupported platform ${platform}.`);
    assert.ok(process.platform !== 'win32' || platform === 'win-x64', 'Build Unix packages on Linux or macOS: Windows cannot record executable permissions.');
}
const output = path.resolve(values.output);
assert.ok(!fs.existsSync(output), 'Choose a new output directory.');
const base = /<VersionPrefix>(\d+\.\d+\.\d+)<\/VersionPrefix>/.exec(fs.readFileSync(path.join(root, 'Directory.Build.props'), 'utf8'))[1];
const version = versionSuffix ? `${base}-${versionSuffix}` : base;
const packageName = platform => `@etl-sql/cli-${platform.replace('osx', 'darwin')}`;

function execute(command, args, options = {}) {
    const result = spawnSync(command, args, { cwd: root, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, ...options });
    if (result.error) throw result.error;
    assert.equal(result.status, 0, `${command} ${args[0]} failed:\n${(result.stdout + result.stderr).slice(-3000)}`);
    return result.stdout;
}
const npmCli = process.platform === 'win32'
    ? path.join(path.dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js')
    : fs.realpathSync(path.join(path.dirname(process.execPath), 'npm'));
const run = async (command, args, { label }) => { console.log(`  ${label}`); return execute(command, args); };
const sha256 = async file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const filesIn = directory => fs.readdirSync(directory, { recursive: true, withFileTypes: true })
    .filter(entry => entry.isFile()).map(entry => path.relative(directory, path.join(entry.parentPath, entry.name)).replaceAll('\\', '/')).sort();

function pack(directory, manifest) {
    for (const notice of notices) fs.copyFileSync(path.join(root, notice), path.join(directory, notice));
    fs.writeFileSync(path.join(directory, 'package.json'), JSON.stringify({
        name: manifest.name, version, license: 'Apache-2.0',
        repository: { type: 'git', url: 'git+https://github.com/etl-sql/ETL-SQL.git' },
        ...manifest, publishConfig: { access: 'public' },
    }, null, 2) + '\n');
    const packed = JSON.parse(execute(process.execPath, [npmCli, 'pack', '--ignore-scripts', '--json', '--pack-destination', output], { cwd: directory }))[0];
    assert.equal(`${packed.name}@${packed.version}`, `${manifest.name}@${version}`);
    assert.deepEqual(packed.files.map(file => file.path).sort(), filesIn(directory), `Unexpected npm contents for ${manifest.name}`);
    assert.ok(packed.size <= maximumBytes, `${packed.filename} is ${packed.size} bytes; the most we send npm is ${maximumBytes}.`);
    console.log(`${packed.filename} ${packed.size} bytes, ${packed.files.length} files`);
}

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'etl-npm-'));
try {
    fs.mkdirSync(output, { recursive: true });
    for (const platform of platforms) {
        console.log(`Building ${platform} ${version}`);
        const published = new Map(tools.map(([name]) => [name, path.join(work, platform, name)]));
        await publishVerifiedTools({ run, root, tools, platform, artifactsPath: path.join(work, platform, 'artifacts'), outputs: published, shared: 'ready-to-run', versionSuffix });
        const directory = path.join(work, platform, 'package');
        const bin = path.join(directory, 'bin');
        fs.mkdirSync(bin, { recursive: true });
        await stageSharedRuntime(published, bin, platform, version, sha256, new Map());
        for (const [name, source] of published) {
            const executable = name + (platform === 'win-x64' ? '.exe' : '');
            fs.copyFileSync(path.join(source, executable), path.join(bin, executable));
            fs.chmodSync(path.join(bin, executable), 0o755);
        }
        fs.copyFileSync(path.join(published.get('ETL-SQL'), 'appsettings.json'), path.join(bin, 'appsettings.json'));
        const [system, cpu] = targets[platform];
        pack(directory, { name: packageName(platform), description: `ETL-SQL command line tools for ${platform}. Install etl-sql instead.`, os: [system], cpu: [cpu] });
        fs.rmSync(path.join(work, platform), { recursive: true, force: true });
    }
    const launcher = path.join(work, 'launcher');
    fs.mkdirSync(launcher);
    fs.copyFileSync(path.join(here, 'launch.cjs'), path.join(launcher, 'launch.cjs'));
    const bin = {};
    for (const [name] of tools) {
        const entry = `${name.toLowerCase()}.cjs`;
        fs.writeFileSync(path.join(launcher, entry), `#!/usr/bin/env node\nrequire('./launch.cjs')('${name}');\n`);
        bin[name.toLowerCase()] = entry;
    }
    pack(launcher, { name: 'etl-sql', description: 'The ETL-SQL command line and terminal UI.', bin, engines: { node: '>=18' },
        optionalDependencies: Object.fromEntries(Object.keys(targets).map(platform => [packageName(platform), version])) });
} finally {
    fs.rmSync(work, { recursive: true, force: true, maxRetries: 3 });
}
