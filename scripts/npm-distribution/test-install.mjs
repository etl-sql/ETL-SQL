// Serve only the local tarballs on loopback. Exercise npm's optional platform selection.
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { once } from 'node:events';

const directory = path.resolve(process.argv[2]);
const target = (process.platform === 'win32' ? 'win' : process.platform) + '-' + process.arch;
const platform = '@etl-sql/cli-' + target;
const packages = new Map();
const tarballs = new Map();
const fetched = new Set();
for (const name of fs.readdirSync(directory).filter(file => file.endsWith('.tgz'))) {
    const file = path.join(directory, name);
    // A relative name: GNU tar on Windows reads the drive letter of an absolute path as a host.
    const manifest = JSON.parse(execFileSync('tar', ['-xOf', name, 'package/package.json'], { cwd: directory, encoding: 'utf8' }));
    const hash = createHash('sha512');
    for await (const chunk of fs.createReadStream(file)) hash.update(chunk);
    packages.set(manifest.name, { manifest, name, integrity: 'sha512-' + hash.digest('base64') });
    tarballs.set('/' + name, file);
}
assert.ok(packages.has(platform) && packages.has('etl-sql'));
const version = packages.get('etl-sql').manifest.version;
const server = http.createServer((request, response) => {
    const file = tarballs.get(request.url);
    if (file) {
        fetched.add(request.url);
        fs.createReadStream(file).pipe(response);
        return;
    }
    let requested;
    try { requested = decodeURIComponent(request.url.slice(1)); } catch { return response.writeHead(400).end(); }
    const entry = packages.get(requested);
    if (!entry) return response.writeHead(404).end();
    const { manifest, name, integrity } = entry;
    response.setHeader('Content-Type', 'application/json');
    response.end(JSON.stringify({
        name: manifest.name, 'dist-tags': { latest: manifest.version },
        versions: { [manifest.version]: { ...manifest, dist: { tarball: registry + name, integrity } } },
    }));
});
server.listen(0, '127.0.0.1');
await once(server, 'listening');
const registry = 'http://127.0.0.1:' + server.address().port + '/';
const cwd = fs.mkdtempSync(path.join(os.tmpdir(), 'etl npm smoke '));
const options = { cwd, timeout: 180000, windowsHide: true };
async function finish(child, input = '', expected = 0) {
    let output = '';
    for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => { output += chunk; });
    child.stdin.end(input);
    const [code] = await once(child, 'close');
    assert.equal(code, expected, output.slice(-900));
    return output;
}
try {
    const npm = process.platform === 'win32'
        ? path.join(path.dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js')
        : fs.realpathSync(path.join(path.dirname(process.execPath), 'npm'));
    await finish(spawn(process.execPath, [npm, 'install', '--global', '--prefix', cwd, '--registry', registry,
        '--cache', path.join(cwd, 'cache'), '--no-audit', '--no-fund', '--ignore-scripts', '--fetch-retries=0', 'etl-sql@' + version], options));
    assert.deepEqual(fetched, new Set(['/' + packages.get(platform).name, '/' + packages.get('etl-sql').name]));
    const bin = process.platform === 'win32' ? cwd : path.join(cwd, 'bin');
    // Only fixed names and arguments go through a shell; the paths of this machine never do.
    const launch = (name, args, input, expected) => finish(process.platform === 'win32'
        ? spawn('cmd.exe', ['/d', '/c', '.\\' + name + '.cmd', ...args], options)
        : spawn(path.join(bin, name), args, options), input, expected);
    const cli = await launch('etl-sql', ['--version']);
    assert.ok(cli.includes(version), cli.slice(-500));
    // The tools share one folder of libraries, so load the native ones too.
    fs.writeFileSync(path.join(cwd, 'smoke.etlsql'), `CREATE TABLE #t (Id INT, Name VARCHAR(20));
INSERT INTO #t VALUES (1, 'a');
INSERT INTO #t VALUES (2, 'b');
CREATE CONNECTION db AS SQLITE(DATABASE='smoke.db');
CREATE TABLE db.t (Id INT, Name VARCHAR(20));
INSERT INTO db.t SELECT Id, Name FROM #t;
CREATE CONNECTION pq AS PARQUET(PATH='smoke.parquet');
SELECT Id, Name INTO pq FROM #t;
SELECT 'sqlite-rows' AS k, COUNT(*) AS n FROM db.t;
SELECT 'parquet-rows' AS k, COUNT(*) AS n FROM pq;
`);
    const script = await launch('etl-sql', ['run', 'smoke.etlsql']);
    for (const source of ['sqlite', 'parquet']) assert.match(script, new RegExp(source + '-rows\\s*\\|\\s*2\\b'));
    const tui = await launch('etl-sql-tui', ['--repl'], '{"action":"exit"}\n');
    assert.match(tui, /"status"\s*:\s*"ready"/);
    const modules = path.join(bin, process.platform === 'win32' ? 'node_modules' : '../lib/node_modules');
    const installed = path.join(modules, 'etl-sql/node_modules', platform);
    fs.renameSync(installed, installed + '-hidden');
    assert.ok((await launch('etl-sql', ['--version'], '', 1)).includes('--include=optional'));
    console.log('Passed global install, platform selection, CLI version, a SQLite and Parquet script, TUI REPL and missing dependency for ' + target);
} finally {
    server.close();
    fs.rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
}
