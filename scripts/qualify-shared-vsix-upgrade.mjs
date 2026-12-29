// Exercise a trusted, unpacked Windows VSIX without touching an installed extension.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { once } from 'node:events';

if (process.argv.length !== 3 || !process.argv[2].trim()) {
    throw new Error('Usage: node scripts/qualify-shared-vsix-upgrade.mjs <unpacked-extension-directory>');
}
const extension = path.resolve(process.argv[2]);
const receipt = JSON.parse(fs.readFileSync(path.join(extension, 'packaging-receipt.json'), 'utf8'));
assert.equal(receipt.layout, 'shared-runtime', 'Expected a shared-runtime package');
assert.equal(receipt.platform, 'win-x64', 'Expected a win-x64 package');
const { prepareSharedBin, bundledBin, releaseSharedBin } = await import(pathToFileURL(path.join(extension, 'out/shadowCopy.js')));
const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'vsix-upgrade-'));
const install = path.join(scratch, 'install');
const bin = path.join(install, 'bin');
const storage = path.join(scratch, 'storage');
const old = path.join(storage, 'shadow', receipt.identity.version);
const host = 'ETL-SQL-LSP.exe';
try {
    fs.mkdirSync(old, { recursive: true });
    fs.writeFileSync(path.join(old, host), 'stale single-file launcher');
    fs.cpSync(path.join(extension, 'bin'), bin, { recursive: true });
    await prepareSharedBin(install, storage);
    const runtime = bundledBin(install);
    assert.notEqual(runtime, bin);
    assert.notEqual(runtime, old);
    assert.ok(receipt.files.length > 0, 'Expected the shared files in the receipt');
    for (const { path: file, sha256: digest } of receipt.files) {
        assert.equal(createHash('sha256').update(fs.readFileSync(path.join(runtime, file))).digest('hex'), digest, file);
    }
    const server = spawn(path.join(runtime, host), [], { cwd: scratch, stdio: ['pipe', 'pipe', 'inherit'] });
    const exit = once(server, 'exit');
    const timer = setTimeout(() => server.kill(), 30000);
    function send(method, params, id) {
        const body = JSON.stringify({ jsonrpc: '2.0', id, method, params });
        server.stdin.write('Content-Length: ' + Buffer.byteLength(body) + '\r\n\r\n' + body);
    }
    let pending = Buffer.alloc(0);
    let replaced = false;
    let stopped = false;
    try {
        send('initialize', { processId: null, rootUri: null, capabilities: {} }, 1);
        for await (const chunk of server.stdout) {
            pending = Buffer.concat([pending, chunk]);
            while (pending.includes('\r\n\r\n')) {
                const start = pending.indexOf('\r\n\r\n') + 4;
                const length = Number(pending.subarray(0, start).toString().match(/Content-Length: *(\d+)/i)[1]);
                if (pending.length < start + length) break;
                const message = JSON.parse(pending.subarray(start, start + length));
                pending = pending.subarray(start + length);
                if (message.method) continue;
                if (message.id === 1) {
                    assert.ok(message.result?.capabilities);
                    send('initialized', {});
                    fs.renameSync(bin, path.join(scratch, 'previous'));
                    fs.mkdirSync(bin);
                    replaced = true;
                    send('shutdown', null, 2);
                } else if (message.id === 2) {
                    assert.ok(!message.error);
                    stopped = true;
                    send('exit');
                    server.stdin.end();
                }
            }
        }
        assert.equal((await exit)[0], 0);
        assert.ok(replaced && stopped);
    } finally {
        clearTimeout(timer);
        if (server.exitCode === null) server.kill();
        await exit;
    }
    console.log('Shared runtime hashes and live Windows language server upgrade passed.');
} finally {
    await releaseSharedBin();
    fs.rmSync(scratch, { recursive: true, force: true, maxRetries: 3 });
}
