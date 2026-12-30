// RG06: the repository's Node.js pins agree with .node-version, and each kind of mismatched pin fails.
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkNodeVersion, ENGINE_PACKAGES } from '../check-node-version.mjs';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
assert.deepEqual(checkNodeVersion(repository), []);

const temporary = mkdtempSync(path.join(os.tmpdir(), 'node-version-'));
const fixture = (changes = {}) => {
  const root = mkdtempSync(path.join(temporary, 'case-'));
  const files = {
    '.node-version': '26\n',
    'global.json': JSON.stringify({ sdk: { version: '10.0.405' } }),
    '.github/workflows/ci.yml': 'steps:\n  - uses: actions/setup-node@v7\n    with:\n      node-version-file: .node-version\n',
    '.github/workflows/bench.yml': 'steps:\n  - uses: actions/setup-node@v7\n    with:\n      node-version-file: candidate/.node-version\n',
    'src/App/Dockerfile': 'FROM node:26-bookworm-slim AS browser-assets\nFROM mcr.microsoft.com/dotnet/sdk:10.0\n',
    ...Object.fromEntries(ENGINE_PACKAGES.flatMap(directory => [
      [`${directory}/package.json`, JSON.stringify({ engines: { node: '26.x', npm: '11.x' } })],
      [`${directory}/package-lock.json`, JSON.stringify({ packages: { '': { engines: { node: '26.x', npm: '11.x' } } } })],
    ])),
    ...changes,
  };
  for (const [relative, content] of Object.entries(files)) {
    if (content === null) continue;
    mkdirSync(path.dirname(path.join(root, relative)), { recursive: true });
    writeFileSync(path.join(root, relative), content);
  }
  return checkNodeVersion(root);
};
const failsOn = (changes, pattern) => {
  const problems = fixture(changes);
  assert.equal(problems.length, 1, problems.join('\n'));
  assert.match(problems[0], pattern);
};

try {
  assert.deepEqual(fixture(), []);
  // Moving the toolchain: .node-version plus the engines pins and lock files, nothing else.
  assert.deepEqual(fixture({
    '.node-version': '28\n',
    'src/App/Dockerfile': 'FROM node:28-bookworm-slim AS browser-assets\n',
    ...Object.fromEntries(ENGINE_PACKAGES.flatMap(directory => [
      [`${directory}/package.json`, JSON.stringify({ engines: { node: '28.x' } })],
      [`${directory}/package-lock.json`, JSON.stringify({ packages: { '': { engines: { node: '28.x' } } } })],
    ])),
  }), []);

  failsOn({ 'src/App/Dockerfile': 'FROM node:27-bookworm-slim AS browser-assets\n' }, /src\/App\/Dockerfile:1 uses node:27/);
  failsOn({ 'src/App/Dockerfile': 'FROM --platform=linux/amd64 node:24.1.0 AS assets\n' }, /node:24\.1\.0/);
  // RG07: a Dependabot bump of a digest-pinned stage to another major fails; a digest refresh does not.
  const digest = `@sha256:${'a'.repeat(64)}`;
  failsOn({ 'src/App/Dockerfile': `FROM node:27-bookworm-slim${digest} AS browser-assets\n` }, /node:27-bookworm-slim;/);
  assert.deepEqual(fixture({ 'src/App/Dockerfile': `FROM node:26-bookworm-slim${digest} AS browser-assets\n` }), []);
  // Dependabot proposed .NET 11 images in #663, and every check was green.
  for (const image of ['sdk', 'aspnet', 'runtime', 'runtime-deps']) {
    failsOn({ 'src/App/Dockerfile': `FROM mcr.microsoft.com/dotnet/${image}:11.0${digest} AS build\n` }, /uses \.NET 11\.0; global\.json states 10/);
    assert.deepEqual(fixture({ 'src/App/Dockerfile': `FROM mcr.microsoft.com/dotnet/${image}:10.0${digest} AS build\n` }), []);
  }
  failsOn({ 'src/App/Dockerfile': 'FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/sdk:9.0-noble AS build\n' }, /uses \.NET 9\.0-noble/);
  failsOn({ 'global.json': null }, /global\.json is missing or states no SDK version/);
  failsOn({ 'scripts/vsix/package.json': JSON.stringify({ engines: { node: '25.x' } }) }, /scripts\/vsix\/package\.json engines\.node is '25\.x'/);
  failsOn({ 'scripts/typecheck/package-lock.json': JSON.stringify({ packages: { '': { engines: { node: '24.x' } } } }) }, /package-lock\.json/);
  failsOn({ '.github/workflows/ci.yml': 'with:\n  node-version: 26\n' }, /ci\.yml:2 sets node-version/);
  failsOn({ '.github/workflows/ci.yml': 'with:\n  node-version-file: .nvmrc\n' }, /reads \.nvmrc/);
  failsOn({ '.github/workflows/ci.yml': '- uses: actions/setup-node@v7\n  with: { node-version: 26 }\n' }, /ci\.yml:2 sets node-version/);
  failsOn({ '.github/workflows/ci.yml': '  with: { "node-version-file": .nvmrc }\n' }, /reads \.nvmrc/);
  // Only perf-ab may read an earlier release's own pin, and only from its baseline checkout.
  const baselinePin = 'with:\n  node-version-file: baseline/scripts/typecheck/package.json\n';
  assert.deepEqual(fixture({ '.github/workflows/perf-ab.yml': baselinePin }), []);
  failsOn({ '.github/workflows/ci.yml': baselinePin }, /ci\.yml:2 reads baseline/);
  failsOn({ '.github/workflows/perf-ab.yml': baselinePin.replace('baseline/', 'candidate/') }, /perf-ab\.yml:2 reads candidate/);
  assert.match(fixture({ '.node-version': 'lts/*\n' })[0], /one Node\.js major/);
  assert.match(fixture({ '.node-version': null })[0], /missing/);
  console.log('Node.js version pins: repository agrees with .node-version and global.json; every mismatch case fails.');
} finally {
  rmSync(temporary, { recursive: true, force: true });
}
