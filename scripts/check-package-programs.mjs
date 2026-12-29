// Starts every program of a package and expects a real answer from each (#326).
// The programs share one folder of libraries, so a missing file can break one of them and not the others.
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const script = `CREATE TABLE #t (id INT);
INSERT INTO #t VALUES (1), (2);
CREATE CONNECTION db AS SQLITE(DATABASE='check.db');
CREATE TABLE db.t (id INT);
INSERT INTO db.t SELECT id FROM #t;
SELECT 'sqlite-rows' AS k, COUNT(*) AS n FROM db.t;
`;
const report = `SET REPORT TITLE = 'Package check';
CREATE VISUAL t AS TABLE (SOURCE = (SELECT 'package-check' AS word), TITLE = 'Words');
CREATE PAGE Main AS PAGINATED (STRUCTURE = 'A', MAP ('A' = t));
`;
const request = body => `Content-Length: ${Buffer.byteLength(body)}\r\n\r\n${body}`;
const secret = bytes => randomBytes(bytes).toString('hex');

function freePort() {
    return new Promise((resolve, reject) => {
        const server = net.createServer().once('error', reject);
        server.listen(0, '127.0.0.1', () => { const { port } = server.address(); server.close(() => resolve(port)); });
    });
}

// Each entry says how to start a program and what to wait for: a text in its output or an address that answers.
const programs = {
    'ETL-SQL': () => ({ args: ['run', 'check.etlsql'], output: /sqlite-rows\s*\|\s*2\b/ }),
    'ETL-SQL-TUI': () => ({ args: ['--repl'], output: /"status"\s*:\s*"ready"/ }),
    'ETL-SQL-LSP': () => ({
        input: request(JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { processId: null, rootUri: null, capabilities: {} } })),
        output: /"id":1\b[^]*"capabilities"|"capabilities"[^]*"id":1\b/,
    }),
    'ETL-SQL-Report': () => ({ args: ['build', 'check.rptsql', '--output', 'check.md', '--run-page', 'Main'], file: 'check.md', output: /package-check/ }),
    'ETL-SQL-Player': port => ({ args: ['check.rptsql', '--no-browser', '--port', String(port)], url: '/', output: /Package check/ }),
    'ETL-SQL-Editor': port => ({ args: ['--port', String(port), '--token', 'package-check-token-0123456789abcdef'], url: '/?token=package-check-token-0123456789abcdef', output: /<html/i }),
    'ETL-SQL-Service': (port, state) => ({
        url: '/health', output: /healthy|ok/i,
        env: {
            ASPNETCORE_URLS: `http://127.0.0.1:${port}`, ASPNETCORE_ENVIRONMENT: 'Production',
            Orchestrator__ApiKey: secret(32), Orchestrator__IdentitySigningSecret: secret(32), Orchestrator__RequireFederatedIdentity: 'false',
            Orchestrator__DatabasePath: path.join(state, 'orchestrator.db'), Session__Root: path.join(state, 'sessions'),
        },
    }),
    'ETL-SQL-Portal': (port, state) => ({
        url: '/health', output: /healthy|ok/i,
        env: {
            ASPNETCORE_URLS: `http://127.0.0.1:${port}`, ASPNETCORE_ENVIRONMENT: 'Production',
            Portal__ScriptRootPath: state, Portal__DatabasePath: path.join(state, 'portal.db'),
            Portal__SnapshotDirectory: path.join(state, 'snapshots'), Portal__DatasetRootPath: path.join(state, 'datasets'),
            Portal__Storage__KeyRingPath: path.join(state, 'keys'), Session__Root: path.join(state, 'sessions'),
            Portal__Jwt__Secret: secret(48), Portal__Dataset__AtRestKey: randomBytes(32).toString('base64'),
            Portal__FirstRun__AdminUsername: 'admin', Portal__FirstRun__AdminPassword: `Init-${secret(12)}1!`,
        },
    }),
};
export const programNames = Object.freeze(Object.keys(programs));

async function check(bin, name, state, timeoutMs) {
    const executable = path.join(bin, name + (process.platform === 'win32' ? '.exe' : ''));
    if (!fs.existsSync(executable)) throw new Error('not found');
    fs.mkdirSync(state);
    fs.writeFileSync(path.join(state, 'check.etlsql'), script);
    fs.writeFileSync(path.join(state, 'check.rptsql'), report);
    const port = await freePort();
    const { args = [], input, output, url, file, env = {} } = programs[name](port, state);
    let text = '', ended;
    const child = spawn(executable, args, { cwd: state, env: { ...process.env, ...env }, windowsHide: true });
    const exited = new Promise(resolve => {
        child.once('error', error => { ended = error.message; resolve(); });
        child.once('close', (code, signal) => { ended ??= `ended with ${code ?? signal}`; resolve(); });
    });
    for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => { text = (text + chunk).slice(-200000); });
    child.stdin.on('error', () => { /* The program ended; the exit says so. */ });
    if (input) child.stdin.write(input);
    try {
        const deadline = Date.now() + timeoutMs;
        while (true) {
            // Read the state first: the output is complete when the program has ended.
            const last = ended;
            if (url) {
                try {
                    const response = await fetch(`http://127.0.0.1:${port}${url}`, { signal: AbortSignal.timeout(5000) });
                    if (response.ok && output.test(await response.text())) return;
                } catch { /* It does not listen yet. */ }
            } else if (file) {
                if (last === 'ended with 0' && fs.existsSync(path.join(state, file)) && output.test(fs.readFileSync(path.join(state, file), 'utf8'))) return;
            } else if (output.test(text)) return;
            if (last) throw new Error(`${last} without the expected answer: ${text.trim().slice(-600)}`);
            if (Date.now() > deadline) throw new Error(`no expected answer in ${timeoutMs / 1000} s: ${text.trim().slice(-600)}`);
            await new Promise(resolve => setTimeout(resolve, 250));
        }
    } finally {
        if (!ended) child.kill('SIGKILL');
        await exited;
    }
}

export async function checkPrograms(bin, { timeoutMs = 90000, report: say = () => {} } = {}) {
    const root = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'etl-sql-programs-'));
    const failures = [];
    try {
        // Four at a time: a hosted Mac has three cores.
        const waiting = [...programNames];
        await Promise.all(Array.from({ length: 4 }, async () => {
            for (let name = waiting.shift(); name; name = waiting.shift()) {
                const started = Date.now();
                try {
                    await check(path.resolve(bin), name, path.join(root, name), timeoutMs);
                    say(`${name} started and answered in ${((Date.now() - started) / 1000).toFixed(1)} s.`);
                } catch (error) { failures.push(`${name}: ${error.message}`); }
            }
        }));
    } finally {
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 });
    }
    if (failures.length) throw new Error(`Programs of the package failed:\n${failures.join('\n')}`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    try {
        if (process.argv.length !== 3) throw new Error('Usage: check-package-programs.mjs <bin-directory>');
        await checkPrograms(process.argv[2], { report: console.log });
        console.log(`All ${programNames.length} programs started.`);
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
