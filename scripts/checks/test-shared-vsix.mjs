import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { packagingReceipt, stageSharedRuntime } from '../package-vsix.mjs';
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
    // Open VSX refused v0.24.0: "Confluent.Kafka.dll": "<its checksum>" looks like a Confluent key to
    // its secret scanner (gitleaks), as could any product name followed by a long value (#246).
    const digest = '24a336ae261178a7af9b8837bc9305ec8163dd28912373dd6ac5b2e12ef380b4';
    const scanner = /[\w.-]{0,50}?confluent[ \t\w.-]{0,20}[\s'"]{0,3}(?:=|>|:|,)[`'"\s=]{0,5}[a-z0-9]{64}/i;
    assert.match(JSON.stringify({ 'Confluent.Kafka.dll': digest }, null, 2), scanner);
    const receipt = packagingReceipt({ platform: 'win-x64' }, { 'Confluent.Kafka.dll': digest, 'cs/a.dll': digest });
    assert.doesNotMatch(receipt, scanner);
    assert.deepEqual(JSON.parse(receipt), { schemaVersion: 3, platform: 'win-x64', layout: 'shared-runtime',
        files: [{ sha256: digest, path: 'Confluent.Kafka.dll' }, { sha256: digest, path: 'cs/a.dll' }] });
    for (const line of receipt.split('\n')) assert.ok(!(line.includes(digest) && line.includes('.dll')), line);
    assert.deepEqual(JSON.parse(packagingReceipt({ platform: 'win-x64' })), { schemaVersion: 1, platform: 'win-x64' });
    for (const args of [restoreArguments('project', 'linux-x64', root, true),
        publishArguments('project', 'linux-x64', root, bin, true)]) {
        assert.ok(args.includes('-p:SharedVsix=true'));
        assert.ok(args.includes('-p:PublishSingleFile=false'));
    }
} finally {
    fs.rmSync(root, { recursive: true, force: true });
}
