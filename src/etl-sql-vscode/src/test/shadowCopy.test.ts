import { describe, it, expect, beforeEach, afterEach } from 'vitest';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { bundledBin, prepareSharedBin, releaseSharedBin, shadowCopyExecutable, cleanupShadowDirectory } from '../shadowCopy';

describe('shadowCopyExecutable', () => {
    let root: string;
    let storage: string;
    let source: string;

    beforeEach(() => {
        root = fs.mkdtempSync(path.join(os.tmpdir(), 'etlsql-shadow-test-'));
        storage = path.join(root, 'storage');
        source = path.join(root, 'bin', 'ETL-SQL-LSP');
        fs.mkdirSync(path.dirname(source), { recursive: true });
        fs.writeFileSync(source, 'real-binary');
    });

    afterEach(() => fs.rmSync(root, { recursive: true, force: true }));

    it('keeps a private runtime available while replacing the installed version', async () => {
        const bin = path.dirname(source);
        fs.writeFileSync(path.join(bin, 'ETL-SQL.runtimeconfig.json'), '{}');
        fs.writeFileSync(path.join(bin, 'runtime.dll'), 'old');
        await prepareSharedBin(root, storage);
        const copy = bundledBin(root);
        try {
            expect(copy).not.toBe(bin);
            fs.renameSync(bin, bin + '-old');
            fs.mkdirSync(bin);
            fs.writeFileSync(path.join(bin, 'runtime.dll'), 'new');
            expect(fs.readFileSync(path.join(copy, 'runtime.dll'), 'utf8')).toBe('old');
            expect(fs.readFileSync(path.join(copy, path.basename(source)), 'utf8')).toBe('real-binary');
        } finally {
            await releaseSharedBin();
        }
        expect(bundledBin(root)).toBe(bin);
        expect(fs.existsSync(copy)).toBe(false);
    });

    it.each(['', '.exe'])('keeps a shared host beside its runtime after a single-file install (%s)', suffix => {
        const host = source + suffix;
        fs.writeFileSync(host, 'old-host');
        const stale = shadowCopyExecutable(host, storage, '1.2.3');
        expect(stale).not.toBe(host);
        fs.writeFileSync(host, 'new-host');
        fs.writeFileSync(source + '.runtimeconfig.json', '{}');
        expect(shadowCopyExecutable(host, storage, '1.2.3')).toBe(host);
        expect(fs.readFileSync(stale, 'utf8')).toBe('old-host');
    });

    it('copies into the given per-user storage, never the shared temp folder', () => {
        const copy = shadowCopyExecutable(source, storage, '1.2.3');

        expect(copy).toBe(path.join(storage, 'shadow', '1.2.3', 'ETL-SQL-LSP'));
        expect(fs.readFileSync(copy, 'utf8')).toBe('real-binary');
    });

    it('replaces a same-size copy whose modification time differs', () => {
        const copy = shadowCopyExecutable(source, storage, '1.2.3');
        // A planted or stale binary of exactly the same length used to be trusted on size alone.
        fs.writeFileSync(copy, 'evil-binary');
        expect(fs.readFileSync(copy).length).toBe(fs.readFileSync(source).length);
        const past = new Date(Date.now() - 60_000);
        fs.utimesSync(copy, past, past);

        shadowCopyExecutable(source, storage, '1.2.3');

        expect(fs.readFileSync(copy, 'utf8')).toBe('real-binary');
    });

    it('reuses an up-to-date copy', () => {
        const copy = shadowCopyExecutable(source, storage, '1.2.3');
        const before = fs.statSync(copy).mtimeMs;

        shadowCopyExecutable(source, storage, '1.2.3');

        expect(fs.statSync(copy).mtimeMs).toBe(before);
    });

    it('falls back to the source path when the copy fails', () => {
        expect(shadowCopyExecutable(path.join(root, 'missing'), storage, '1.2.3')).toBe(path.join(root, 'missing'));
    });

    it('cleans up other versions only', async () => {
        shadowCopyExecutable(source, storage, '1.0.0');
        shadowCopyExecutable(source, storage, '1.2.3');

        await cleanupShadowDirectory(storage, '1.2.3');

        expect(fs.readdirSync(path.join(storage, 'shadow'))).toEqual(['1.2.3']);
    });
});
