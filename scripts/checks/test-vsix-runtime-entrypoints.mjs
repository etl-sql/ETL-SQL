import assert from 'node:assert/strict';
import { dependencyEntryPointProblems } from '../lib/vsix-package.mjs';

const metadata = new Map([
    ['extension/node_modules/vscode-languageserver-types/package.json', JSON.stringify({ main: './lib/umd/main.js' })],
    ['extension/node_modules/@scope/tool/package.json', JSON.stringify({ main: 'lib' })],
    ['extension/node_modules/parent/node_modules/child/package.json', JSON.stringify({ main: './index' })],
    ['extension/node_modules/data/package.json', JSON.stringify({ name: 'data' })],
    ['extension/node_modules/root/package.json', JSON.stringify({ main: '.' })],
]);
const files = new Set([
    'extension/node_modules/vscode-languageserver-types/lib/umd/main.js',
    'extension/node_modules/@scope/tool/lib/index.js',
    'extension/node_modules/parent/node_modules/child/index.js',
    'extension/node_modules/root/index.js',
]);
assert.deepEqual(dependencyEntryPointProblems(metadata, files), []);
files.delete('extension/node_modules/vscode-languageserver-types/lib/umd/main.js');
assert.deepEqual(dependencyEntryPointProblems(metadata, files), [
    'Missing VSIX dependency entry point: extension/node_modules/vscode-languageserver-types/package.json -> ./lib/umd/main.js.',
]);
files.add('extension/node_modules/vscode-languageserver-types/lib/umd/Main.js');
assert.equal(dependencyEntryPointProblems(metadata, files).length, 1, 'Entry paths must match case on every platform.');
metadata.set('extension/node_modules/escape/package.json', JSON.stringify({ main: '../@scope/tool/lib/index.js' }));
assert.equal(dependencyEntryPointProblems(metadata, files).length, 2, 'An escaped entry must not certify another dependency.');

// Node 22 and later also follow "module-sync" for require(), before "require" when it is listed first (#730).
const exported = new Map([['extension/node_modules/glob/package.json', JSON.stringify({ main: './cjs/index.js', exports: {
    './package.json': './package.json',
    '.': { 'module-sync': { types: './esm/index.d.ts', default: './esm/index.js' }, import: './esm/import.js', require: './cjs/index.js' },
} })]]);
const exportedFiles = new Set(['extension/node_modules/glob/cjs/index.js']);
assert.deepEqual(dependencyEntryPointProblems(exported, exportedFiles), [
    'Missing VSIX dependency entry point: extension/node_modules/glob/package.json -> ./esm/index.js.',
]);
exportedFiles.add('extension/node_modules/glob/esm/index.js');
assert.deepEqual(dependencyEntryPointProblems(exported, exportedFiles), []);
for (const exports of ['./cjs/index.js', { require: './cjs/index.js' }, ['./cjs/index.js'], { './node': './node.js' }, { '.': { import: './esm/import.js' } }]) {
    exported.set('extension/node_modules/glob/package.json', JSON.stringify({ exports }));
    assert.deepEqual(dependencyEntryPointProblems(exported, exportedFiles), [], JSON.stringify(exports));
}
console.log('VSIX dependency entry points: missing UMD, scoped, nested, directory, case and conditional export checks passed.');
