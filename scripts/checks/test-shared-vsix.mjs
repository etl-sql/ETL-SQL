import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { stageSharedRuntime } from '../package-vsix.mjs';
import { restoreArguments, publishArguments } from '../publish-verified-tools.mjs';

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'shared-vsix-'));
const hash = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const target = '.NETCoreApp,Version=v10.0/linux-x64';
const published = new Map();
const bin = path.join(root, 'bin');
const stage = () => stageSharedRuntime(published, bin, 'linux-x64', '1.0.0', hash, new Map());
try {
    for (const name of ['cli', 'server']) {
        const directory = path.join(root, name);
        fs.mkdirSync(directory);
        published.set(name, directory);
        const write = (file, content) => fs.writeFileSync(path.join(directory, file), content);
        write(name + '.deps.json', JSON.stringify({
            runtimeTarget: { name: target },
            targets: { [target]: { [name + '/1.0.0']: { runtime: { [name + '.dll']: {} } } } },
        }));
        write(name + '.runtimeconfig.json', JSON.stringify({
            runtimeOptions: { includedFrameworks: [{ name: 'Microsoft.NETCore.App' }] },
        }));
        write(name + '.dll', name);
        write('common.dll', 'identical');
        write('debug.pdb', 'excluded');
    }
    await stage();
    assert.equal(fs.readdirSync(bin).length, 7);
    assert.equal(fs.readFileSync(path.join(bin, 'common.dll'), 'utf8'), 'identical');
    fs.writeFileSync(path.join(root, 'server/common.dll'), 'different');
    await assert.rejects(stage, /Shared runtime conflict/);
    fs.unlinkSync(path.join(root, 'server/server.dll'));
    await assert.rejects(stage, /Unexpected shared runtime identity/);
    for (const args of [restoreArguments('project', 'linux-x64', root, true),
        publishArguments('project', 'linux-x64', root, bin, true)]) {
        assert.ok(args.includes('-p:SharedVsix=true'));
        assert.ok(args.includes('-p:PublishSingleFile=false'));
    }
} finally {
    fs.rmSync(root, { recursive: true, force: true });
}
