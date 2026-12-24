const fs = require('node:fs');
const path = require('node:path');
const { createHash } = require('node:crypto');

function inspect(root, manifest) {
  const imported = new Map();
  const digest = /^[a-f0-9]{64}$/;
  const sources = new Set();
  for (const f of manifest.files) {
    if (imported.has(f.path) || sources.has(f.source) || !f.source.startsWith('test/') ||
        !digest.test(f.upstreamSha256) || !digest.test(f.sha256) ||
        (f.sha256 !== f.upstreamSha256) !== Boolean(f.adaptation)) {
      throw Error('Invalid SLT import: ' + f.path);
    }
    imported.set(f.path, f);
    sources.add(f.source);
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
    const excluded = !text ||
      ['slt_lang_aggfunc.test', 'select4_debug.test'].includes(path.basename(name));
    const origin = entry ? (entry.adaptation ? 'Adapted' : 'Mirror') :
      name === 'mini_select1.test' ? 'Local excerpt' : 'Local';
    const lane = excluded ? 'Excluded | —' : name.startsWith('index/') ? 'Memory (index lane) | —' : 'Memory and spill | Arrow and JSON eligible';
    rows.push('| ' + [name, statements, queries.length, types, lane, origin].join(' | ') + ' |');
  }
  if (imported.size) throw Error('Missing SLT file: ' + imported.keys().next().value);
  return rows.join('\n');
}

function validate(repo, update = false) {
  const root = path.join(repo, 'tests/slt_data');
  const data = JSON.parse(fs.readFileSync(path.join(root, 'upstream/PROVENANCE.json'), 'utf8'));
  if (data.files.length !== 229 || !/^[0-9a-f]{40}$/.test(data.revision) ||
      !data.origin || !data.mirror || !data.license) throw Error('Invalid SLT source metadata');
  const table = inspect(root, data);
  const doc = path.join(repo, 'docs/architecture/standards/slt-coverage.md');
  const marker = '<!-- generated suite rows -->\n';
  const content = fs.readFileSync(doc, 'utf8').replaceAll('\r\n', '\n');
  const parts = content.split(marker);
  if (parts.length !== 2) throw Error('Missing SLT inventory marker');
  if (update) fs.writeFileSync(doc, parts[0] + marker + table + '\n');
  else if (parts[1] !== table + '\n') throw Error('SLT inventory drift. Run node scripts/slt-provenance.js --update');
  return data;
}

module.exports = { inspect, validate };
if (require.main === module) {
  const data = validate(path.resolve(__dirname, '..'), process.argv.includes('--update'));
  console.log('Verified %d retained imports, %d adapted.', data.files.length, data.files.filter(f => f.adaptation).length);
}
