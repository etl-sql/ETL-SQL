// The launch check of a package must fail when a program is missing or is not the right one (#326).
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { checkPrograms, programNames } from '../check-package-programs.mjs';

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'package-programs-'));
const suffix = process.platform === 'win32' ? '.exe' : '';
try {
    // The release script publishes these programs, so the check has to know each of them.
    const release = fs.readFileSync(fileURLToPath(new URL('../publish-release.ps1', import.meta.url)), 'utf8');
    const published = [...release.matchAll(/"(ETL-SQL[\w-]*)\$suffix"/g)].map(match => match[1]);
    assert.deepEqual([...programNames].sort(), [...new Set(published)].sort());

    const empty = path.join(root, 'empty');
    fs.mkdirSync(empty);
    await assert.rejects(checkPrograms(empty, { timeoutMs: 2000 }), error => programNames.every(name => error.message.includes(`${name}: not found`)));

    // Node under the name of each program starts, but gives no right answer.
    const wrong = path.join(root, 'wrong');
    fs.mkdirSync(wrong);
    for (const name of programNames) {
        const target = path.join(wrong, name + suffix);
        try { fs.linkSync(process.execPath, target); } catch { fs.copyFileSync(process.execPath, target); }
        fs.chmodSync(target, 0o755);
    }
    await assert.rejects(checkPrograms(wrong, { timeoutMs: 5000 }), error => programNames.every(name => error.message.includes(`${name}: `)));

    const command = spawnSync(process.execPath, [fileURLToPath(new URL('../check-package-programs.mjs', import.meta.url)), empty], { encoding: 'utf8' });
    assert.equal(command.status, 1);
    assert.match(command.stderr, /ETL-SQL-Portal: not found/);
    console.log('The launch check refuses missing and wrong programs.');
} finally {
    fs.rmSync(root, { recursive: true, force: true, maxRetries: 5 });
}
