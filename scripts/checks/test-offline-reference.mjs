// The offline quick reference packed into release archives is built from the documentation in this
// repository, reads on its own, and links only to the same release online.
import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { buildOfflineReference } from '../build-offline-reference.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));
const text = buildOfflineReference(root, '9.8.7');

// Works without a network: how to run something, what the commands are, and how to look anything up.
assert.match(text, /^# ETL-SQL v9\.8\.7 Quick Reference/);
assert.match(text, /ETL-SQL run hello_pipeline\.etlsql/);
assert.match(text, /HELP SELECT;/);
assert.match(text, /`etl-sql run`/);
assert.match(text, /`etl-sql doctor`/);
assert.match(text, /## Exit Codes/);
assert.ok(!text.includes('`etl-sql admin group create`'), 'administration subcommands stay in the online reference');
assert.ok(text.length < 40_000, `kept concise: ${text.length} characters`);

// Examples are copied as written.
const quickstart = readFileSync(path.join(root, 'docs/guides/onboarding/QUICKSTART.md'), 'utf8').replace(/\r\n/g, '\n');
const samples = quickstart.match(/```sql\n[\s\S]*?```/g);
assert.ok(samples.length > 0);
for (const sample of samples) assert.ok(text.includes(sample), sample.slice(0, 80));

// Every link is absolute, pinned to the release, and names a file that exists in it.
const links = [...text.replace(/```[\s\S]*?```/g, '').matchAll(/\]\(([^)]+)\)/g)].map(match => match[1]);
assert.ok(links.length > 0);
for (const link of links) {
    assert.match(link, /^(https:\/\/|#)/, link);
    const repo = /^https:\/\/github\.com\/etl-sql\/ETL-SQL\/blob\/([^/]+)\/([^#]+)/.exec(link);
    if (!repo) continue;
    assert.equal(repo[1], 'v9.8.7', link);
    assert.ok(existsSync(path.join(root, repo[2])), link);
}

// A source page that lost the part used here stops the release instead of shipping a gap.
assert.throws(() => buildOfflineReference(root, '9.8.7', file => file.endsWith('cli/README.md') ? '# CLI Reference\n' : readFileSync(path.join(root, file), 'utf8')), /Exit Codes|Commands/);

// No comment is left, also when removing one joins the ends of another.
assert.ok(!text.includes('<!--'));
const joined = buildOfflineReference(root, '9.8.7', file => {
    const source = readFileSync(path.join(root, file), 'utf8');
    return file.endsWith('cli/README.md') ? source.replace(/^## Commands\r?\n/m, '## Commands\n<!<!-- a -->-- b -->') : source;
});
assert.equal(joined, text);

const quickstartOnly = body => () => buildOfflineReference(root, '9.8.7', file => file.endsWith('QUICKSTART.md') ? body : readFileSync(path.join(root, file), 'utf8'));
assert.throws(quickstartOnly('# Quickstart\n'), /QUICKSTART\.md has no example/);
assert.throws(quickstartOnly('# Quickstart\n\n## First script\n\nText only.\n'), /QUICKSTART\.md has no example/);

assert.match(readFileSync(path.join(root, 'scripts/publish-release.ps1'), 'utf8'), /build-offline-reference\.mjs/);
console.log('Offline quick reference: built from the documentation, self-contained, links pinned to the release.');
