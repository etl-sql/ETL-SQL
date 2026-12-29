import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { inspect, readManifests } from '../slt-provenance.js';

const repo = path.resolve(import.meta.dirname, '../..');

for (const scenario of ['modified', 'substituted', 'renamed', 'missing', 'unexpected', 'folder']) {
  test('SLT import rejects ' + scenario + ' data', t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'slt-import-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    fs.mkdirSync(path.join(root, 'corpus'));
    const file = path.join(root, 'corpus/a.test');
    const other = path.join(root, 'corpus/b.test');
    fs.writeFileSync(file, 'query I\r\n');
    const sha256 = createHash('sha256').update('query I\n').digest('hex');
    const data = { files: [{ path: 'corpus/a.test', source: 'test/a.test', sha256, upstreamSha256: sha256 }] };
    assert.match(inspect(root, data), /Mirror/);
    switch (scenario) {
      case 'modified': fs.appendFileSync(file, 'extra'); break;
      case 'substituted': fs.writeFileSync(file, 'query T\n'); break;
      case 'renamed': fs.renameSync(file, other); break;
      case 'missing': fs.unlinkSync(file); break;
      case 'unexpected': fs.copyFileSync(file, other); break;
      case 'folder': fs.unlinkSync(file); fs.mkdirSync(file); break;
    }
    assert.throws(() => inspect(root, data), /Changed|Missing|Unexpected|Invalid SLT file/);
  });
}

test('SLT imports name their project, license and changes', () => {
  const manifests = readManifests(repo);
  assert.deepEqual(manifests.map(m => [m.name, m.license, m.files.length]),
    [['SQLite sqllogictest', 'Public domain', 229], ['DuckDB', 'MIT', 30], ['Apache DataFusion', 'Apache-2.0', 6]]);
  const rows = inspect(path.join(repo, 'tests/slt_data'), ...manifests);
  assert.match(rows, /\| duckdb\/test_window_groups\.test \|.*\| DuckDB(, adapted)? \|/);
  assert.match(rows, /\| datafusion\/join\.test \|.*\| Apache DataFusion, adapted \|/);
  // Changed files must say so in the file too. The Apache license asks for it.
  for (const file of manifests.slice(1).flatMap(m => m.files).filter(f => f.adaptation)) {
    const text = fs.readFileSync(path.join(repo, 'tests/slt_data', file.path), 'utf8');
    assert.match(text, /^# Changed for ETL-SQL: /, file.path);
  }
});

for (const [scenario, change] of [
  ['license file', (root) => fs.unlinkSync(path.join(root, 'tests/slt_data/upstream/DUCKDB-LICENSE.txt'))],
  ['revision', (root) => edit(root, m => { m.revision = 'main'; })],
  ['file in the list', (root) => edit(root, m => { m.files.pop(); })],
  ['source of the project', (root) => edit(root, m => { m.files[0].source = 'elsewhere/a.test'; })],
]) {
  test('SLT import rejects a missing ' + scenario, t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'slt-import-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    fs.cpSync(path.join(repo, 'tests/slt_data/upstream'), path.join(root, 'tests/slt_data/upstream'), { recursive: true });
    readManifests(root);
    change(root);
    assert.throws(() => readManifests(root), /Invalid SLT source metadata: DuckDB/);
  });
}

function edit(root, change) {
  const file = path.join(root, 'tests/slt_data/upstream/DUCKDB.json');
  const manifest = JSON.parse(fs.readFileSync(file, 'utf8'));
  change(manifest);
  fs.writeFileSync(file, JSON.stringify(manifest));
}
