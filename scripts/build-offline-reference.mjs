// Builds the quick reference packed into release archives, for machines without network access. Every
// word below the introduction comes from the documentation, so there is no second copy to maintain.
// Usage: node scripts/build-offline-reference.mjs <version> <output file>
import { readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const QUICKSTART = 'docs/guides/onboarding/QUICKSTART.md';
const HELP = 'docs/reference/statements/session-control/help.md';
const CLI = 'docs/reference/cli/README.md';

/** One `##` section with its heading, without the rule and generator note that can follow it. */
function section(text, heading, file) {
    const body = text.split(/^(?=## )/m).find(part => part.startsWith(`## ${heading}\n`));
    if (!body) throw new Error(`${file} has no "${heading}" section, which the offline quick reference needs.`);
    let kept = body, before;
    // Again until nothing changes: removing one comment can join the ends of another.
    do {
        before = kept;
        kept = kept.replace(/<!--[\s\S]*?-->/g, '');
    } while (kept !== before);
    return kept.replace(/\n---\s*$/, '').trim();
}

/** Points relative links at the same release online; code blocks stay as written. */
function pinLinks(text, file, version) {
    return text.split(/(```[\s\S]*?```)/).map((part, i) => i % 2 ? part : part.replace(/\]\((?![a-z]+:|#)([^)]+)\)/g, (_, link) => {
        const [target, anchor] = link.split('#');
        const resolved = path.posix.join(path.posix.dirname(file), target);
        return `](https://github.com/etl-sql/ETL-SQL/blob/v${version}/${resolved}${anchor ? `#${anchor}` : ''})`;
    })).join('');
}

export function buildOfflineReference(root, version, read = file => readFileSync(path.join(root, file), 'utf8')) {
    const load = file => read(file).replace(/^\uFEFF/, '').replace(/\r\n/g, '\n');
    const help = load(HELP), cli = load(CLI);
    const quickstart = load(QUICKSTART).replace(/^# .*\n/, '').replace(/\n## Next Steps[\s\S]*$/, '\n').replace(/\n---\s*$/, '');
    if (!/^```sql\n/m.test(quickstart)) throw new Error(`${QUICKSTART} has no example, which the offline quick reference needs.`);
    // Administration subcommands alone are most of the list; --help shows them offline. A link on every
    // row would hide the table from someone reading the raw file.
    const commands = section(cli, 'Commands', CLI).split('\n').filter(line => !/^\| \[`etl-sql admin /.test(line)).join('\n')
        .replace(/^\| \[(`[^`]+`)\]\([^)]+\)/gm, '| $1');

    return `# ETL-SQL v${version} Quick Reference

This file works without a network connection. Links lead to the full documentation online.

**Everything else is built in.** The complete language reference ships inside the program: put
\`HELP;\` or \`HELP <topic>;\` in a script and run it. \`ETL-SQL --help\` and
\`ETL-SQL <command> --help\` describe the command line.

# Built-in Help

${pinLinks([section(help, 'Syntax', HELP), section(help, 'Examples', HELP)].join('\n\n'), HELP, version)}

# Quickstart

${pinLinks(quickstart.trim(), QUICKSTART, version)}

# Command Line

Run \`ETL-SQL admin --help\` for the administration commands. On Linux packages the program is \`etl-sql\`.

${pinLinks([commands, section(cli, 'Exit Codes', CLI)].join('\n\n'), CLI, version)}
`;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    const [version, output] = process.argv.slice(2);
    if (!version || !output) {
        console.error('Usage: node scripts/build-offline-reference.mjs <version> <output file>');
        process.exit(2);
    }
    writeFileSync(output, buildOfflineReference(fileURLToPath(new URL('../', import.meta.url)), version));
}
