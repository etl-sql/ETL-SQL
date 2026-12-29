const fs = require('node:fs');
const path = require('node:path');
const { createHash } = require('node:crypto');

// Every project that we copy SQL logic tests from, with the number of its files and the folder that they come from there.
const collections = [
  { name: 'SQLite sqllogictest', manifest: 'PROVENANCE.json', files: 229, folder: 'test/' },
  { name: 'DuckDB', manifest: 'DUCKDB.json', files: 30, folder: 'test/sql/', paths: 'duckdb/' },
  { name: 'Apache DataFusion', manifest: 'DATAFUSION.json', files: 6, folder: 'datafusion/sqllogictest/test_files/', paths: 'datafusion/' },
];

function readManifests(repo) {
  const upstream = path.join(repo, 'tests/slt_data/upstream');
  return collections.map(collection => {
    const data = JSON.parse(fs.readFileSync(path.join(upstream, collection.manifest), 'utf8'));
    const valid = data.files.length === collection.files && /^[0-9a-f]{40}$/.test(data.revision) &&
      data.origin && data.mirror && data.license &&
      data.files.every(f => f.source.startsWith(collection.folder) && f.path.startsWith(collection.paths ?? '')) &&
      // Only data in the public domain needs no license text.
      (data.license === 'Public domain' || data.licenseFiles?.some(file => /LICENSE/.test(file))) &&
      (data.licenseFiles ?? []).every(file => fs.existsSync(path.join(upstream, file)));
    if (!valid) throw Error('Invalid SLT source metadata: ' + collection.name);
    return { ...data, name: collection.name, manifest: collection.manifest };
  });
}

function inspect(root, ...manifests) {
  const imported = new Map();
  const digest = /^[a-f0-9]{64}$/;
  const sources = new Set();
  for (const f of manifests.flatMap(manifest => manifest.files.map(file => ({ ...file, project: manifest.name })))) {
    const source = f.project + ' ' + f.source;
    if (imported.has(f.path) || sources.has(source) ||
        !digest.test(f.upstreamSha256) || !digest.test(f.sha256) ||
        (f.sha256 !== f.upstreamSha256) !== Boolean(f.adaptation)) {
      throw Error('Invalid SLT import: ' + f.path);
    }
    imported.set(f.path, f);
    sources.add(source);
  }

  const rows = [];
  // The listing says what each entry is, so links and folders are refused without a second lookup.
  const listed = new Map(fs.readdirSync(root, { recursive: true, withFileTypes: true })
    .map(item => [path.relative(root, path.join(item.parentPath, item.name)).replaceAll('\\', '/'), item])
    .filter(([name]) => /\.test$/i.test(name)));
  for (const name of [...listed.keys()].sort()) {
    const file = path.join(root, name);
    const entry = imported.get(name);
    if (!entry && name.includes('/')) throw Error('Unexpected SLT file: ' + name);
    if (!listed.get(name).isFile()) throw Error('Invalid SLT file: ' + name);
    const text = fs.readFileSync(file, 'utf8').replaceAll('\r\n', '\n');
    if (entry && createHash('sha256').update(text).digest('hex') !== entry.sha256) {
      throw Error('Changed SLT file: ' + name);
    }
    imported.delete(name);

    const statements = text.match(/^statement +/gim)?.length ?? 0;
    const queries = [...text.matchAll(/^query +([a-z]+)/gim)];
    const types = [...new Set(queries.flatMap(m => [...m[1]]))].sort().join('') || '—';
    const excluded = !text;
    const isSqlite = !entry?.project || entry.project === collections[0].name;
    const origin = !isSqlite ? entry.project + (entry.adaptation ? ', adapted' : '') : entry ? (entry.adaptation ? 'Adapted' : 'Mirror') :
      name === 'mini_select1.test' ? 'Local excerpt' : 'Local';
    const lane = excluded ? 'Excluded | —' : name.startsWith('index/') ? 'Memory (index lane) | —' : 'Memory and spill | Arrow and JSON eligible';
    rows.push('| ' + [name, statements, queries.length, types, lane, origin].join(' | ') + ' |');
  }
  if (imported.size) throw Error('Missing SLT file: ' + imported.keys().next().value);
  return rows.join('\n');
}

function validate(repo, update = false) {
  const root = path.join(repo, 'tests/slt_data');
  const manifests = readManifests(repo);
  const table = inspect(root, ...manifests);
  const doc = path.join(repo, 'docs/architecture/standards/slt-coverage.md');
  const marker = '<!-- generated suite rows -->\n';
  const content = fs.readFileSync(doc, 'utf8').replaceAll('\r\n', '\n');
  const parts = content.split(marker);
  if (parts.length !== 2) throw Error('Missing SLT inventory marker');
  if (update) fs.writeFileSync(doc, parts[0] + marker + table + '\n');
  else if (parts[1] !== table + '\n') throw Error('SLT inventory drift. Run node scripts/slt-provenance.js --update');
  return manifests;
}

module.exports = { inspect, readManifests, validate };
if (require.main === module) {
  for (const { name, files } of validate(path.resolve(__dirname, '..'), process.argv.includes('--update')))
    console.log('Verified %d files of %s, %d adapted.', files.length, name, files.filter(f => f.adaptation).length);
}
