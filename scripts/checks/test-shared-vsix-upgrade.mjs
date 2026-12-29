// The consumer gate runs without a VSIX. Reject invalid inputs before loading extension code.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const tool = fileURLToPath(new URL('../qualify-shared-vsix-upgrade.mjs', import.meta.url));
// Preserve the original command for callers that supply a trusted extension directory.
if (process.argv.length > 2) {
    await import('../qualify-shared-vsix-upgrade.mjs');
} else {
    checkInputs();
}

function rejects(args, expected) {
    const result = spawnSync(process.execPath, [tool, ...args], { encoding: 'utf8', timeout: 10000 });
    assert.ifError(result.error);
    assert.equal(result.status, 1);
    assert.match(result.stderr, expected);
}

function checkInputs() {
    rejects([], /Usage: node scripts\/qualify-shared-vsix-upgrade/);
    const extension = fs.mkdtempSync(path.join(os.tmpdir(), 'vsix-receipt-'));
    try {
        const receipt = path.join(extension, 'packaging-receipt.json');
        fs.writeFileSync(receipt, JSON.stringify({ layout: 'single-file', platform: 'win-x64' }));
        rejects([extension], /Expected a shared-runtime package/);
        fs.writeFileSync(receipt, JSON.stringify({ layout: 'shared-runtime', platform: 'linux-x64' }));
        rejects([extension], /Expected a win-x64 package/);
    } finally {
        fs.rmSync(extension, { recursive: true, force: true });
    }
}
