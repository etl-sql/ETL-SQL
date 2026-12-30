import { afterAll, describe, expect, it } from 'vitest';
import { spawnSync } from 'child_process';
import * as fs from 'fs';
import { minimatch } from 'minimatch';
import * as os from 'os';
import * as path from 'path';

const root = path.join(__dirname, '..', '..');

// The same selection the packager makes: a file ships unless a pattern matches it and no "!" pattern does.
function shippedFiles(files: string[]): string[] {
    const patterns = fs.readFileSync(path.join(root, '.vscodeignore'), 'utf8')
        .split(/\r?\n/).map(line => line.trim()).filter(line => line && !line.startsWith('#'));
    const matches = (file: string, pattern: string) => minimatch(file, pattern, { dot: true });
    const ignored = patterns.filter(p => !p.startsWith('!'));
    const kept = patterns.filter(p => p.startsWith('!')).map(p => p.slice(1));
    return files.filter(file => !ignored.some(p => matches(file, p)) || kept.some(p => matches(file, p)));
}

function runtimeDependencyFiles(): string[] {
    const lock = JSON.parse(fs.readFileSync(path.join(root, 'package-lock.json'), 'utf8'));
    return Object.entries<{ dev?: boolean }>(lock.packages)
        .filter(([name, entry]) => name.startsWith('node_modules/') && !entry.dev)
        .flatMap(([name]) => fs.readdirSync(path.join(root, name), { recursive: true, withFileTypes: true })
            .filter(entry => entry.isFile())
            .map(entry => path.relative(root, path.join(entry.parentPath, entry.name)).replace(/\\/g, '/')));
}

describe('packaged runtime dependencies', () => {
    const staged = fs.mkdtempSync(path.join(os.tmpdir(), 'etlsql-packaged-'));
    afterAll(() => fs.rmSync(staged, { recursive: true, force: true }));

    it('load from the files that ship', () => {
        const files = shippedFiles([...new Set(runtimeDependencyFiles())]);
        expect(files.length).toBeGreaterThan(0);
        for (const file of files) {
            fs.mkdirSync(path.dirname(path.join(staged, file)), { recursive: true });
            fs.copyFileSync(path.join(root, file), path.join(staged, file));
        }
        // VS Code supplies the 'vscode' module, so stand in for it; everything else must come from the package.
        fs.writeFileSync(path.join(staged, 'load.js'), `
            const Module = require('module');
            const any = new Proxy(class {}, { get: (t, name) => name === 'version' ? '1.151.0' : name in t ? t[name] : any });
            const load = Module._load;
            Module._load = (request, ...rest) => request === 'vscode' ? any : load(request, ...rest);
            const { LanguageClient } = require('vscode-languageclient/node');
            if (typeof LanguageClient !== 'function') throw new Error('LanguageClient is missing');
        `);
        const result = spawnSync(process.execPath, ['load.js'], { cwd: staged, encoding: 'utf8', timeout: 30_000 });
        expect(result.stderr).not.toContain('Cannot find module');
        expect(result.status, result.stderr).toBe(0);
    }, 60_000);
});
