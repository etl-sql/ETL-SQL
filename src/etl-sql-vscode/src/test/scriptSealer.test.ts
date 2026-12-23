import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const state = vi.hoisted(() => ({
    password: undefined as string | undefined,
    prompts: 0,
    warnings: [] as string[],
    errors: [] as string[],
    replaced: [] as string[]
}));

vi.mock('vscode', () => ({
    TextDocumentSaveReason: { Manual: 1, AfterDelay: 2, FocusOut: 3 },
    Range: class { constructor(public start: unknown, public end: unknown) { } },
    TextEdit: { replace: (range: unknown, newText: string) => ({ range, newText }) },
    window: {
        showInputBox: vi.fn(async () => { state.prompts++; return state.password; }),
        showWarningMessage: vi.fn(async (m: string) => { state.warnings.push(m); return undefined; }),
        showErrorMessage: vi.fn(async (m: string) => { state.errors.push(m); return undefined; }),
        setStatusBarMessage: vi.fn()
    }
}));

vi.mock('../documentWriter', async importOriginal => ({
    ...await importOriginal<typeof import('../documentWriter')>(),
    replaceWithSealedText: vi.fn(async (document: { text: string }, sealed: string) => {
        state.replaced.push(sealed);
        document.text = sealed;
        return true;
    })
}));

import { ScriptSealer, BEFORE_SAVE_BUDGET_MS } from '../scriptSealer';
import { holdsUnsealedCredential } from '../savePolicy';

const MANUAL = 1, AUTO = 2;
const seal = async (text: string, password: string) =>
    text.replace(/USE PASSWORD = '[^']*'/g, 'USE PASSWORD PROMPT').replace(/'plain(\d*)'/g, `'ENC:${password}$1'`);

function doc(text: string, fsPath = 'C:/w/a.etlsql') {
    return {
        text, languageId: 'etlsql', uri: { fsPath, scheme: 'file', toString: () => fsPath },
        getText() { return this.text; },
        lineAt(i: number) { return { range: { line: i } }; }
    };
}
const as = (d: ReturnType<typeof doc>) => d as unknown as import('vscode').TextDocument;
const secret = (n = '') => `DECLARE @a${n} SECRET = 'plain${n}';`;

describe('ScriptSealer', () => {
    beforeEach(() => Object.assign(state, { password: undefined, prompts: 0, warnings: [], errors: [], replaced: [] }));
    afterEach(() => vi.useRealTimers());

    it('seals before the save when the script holds its password, touching only the changed lines', async () => {
        const edits = await new ScriptSealer(seal).beforeSave(as(doc(`USE PASSWORD = 'pw';\nSELECT 1;\n${secret()}`)), MANUAL);

        expect(edits.map(e => [(e.range as unknown as { line: number }).line, e.newText])).toEqual([
            [0, 'USE PASSWORD PROMPT;'], [2, `DECLARE @a SECRET = 'ENC:pw';`]
        ]);
        expect(state.prompts).toBe(0);
    });

    it('asks once after the first save, then seals later saves before they are written', async () => {
        const sealer = new ScriptSealer(seal);
        const d = doc(secret());
        state.password = 'pw';

        expect(await sealer.beforeSave(as(d), MANUAL)).toEqual([]);
        await sealer.afterSave(as(d));
        expect(state.replaced).toEqual([`DECLARE @a SECRET = 'ENC:pw';`]);

        d.text += `\n${secret('2')}`;
        expect(await sealer.beforeSave(as(d), MANUAL)).toHaveLength(1);
        expect(state.prompts).toBe(1);
    });

    it('forgets the password when the document closes', async () => {
        const sealer = new ScriptSealer(seal);
        const d = doc(secret());
        state.password = 'pw';
        await sealer.afterSave(as(d));
        sealer.forget(as(d));
        d.text = secret();
        expect(await sealer.beforeSave(as(d), MANUAL)).toEqual([]);
    });

    it('lets the save go on when sealing is slow or fails, and seals afterwards', async () => {
        vi.useFakeTimers();
        const never = new ScriptSealer(() => new Promise<string>(() => { })).beforeSave(as(doc(`USE PASSWORD = 'pw';`)), MANUAL);
        await vi.advanceTimersByTimeAsync(BEFORE_SAVE_BUDGET_MS);
        expect(await never).toEqual([]);

        const fails = new ScriptSealer(async () => { throw new Error('near synthetic-secret-01'); });
        expect(await fails.beforeSave(as(doc(`USE PASSWORD = 'pw';`)), MANUAL)).toEqual([]);
        await fails.afterSave(as(doc(`USE PASSWORD = 'pw';`)));
        expect(state.errors[0]).toContain('unencrypted');
        // An error's text can quote the script.
        expect(state.errors[0]).not.toContain('synthetic-secret-01');
    });

    it('says the credential is in the file after a cancel, and Auto Save does not ask again', async () => {
        const sealer = new ScriptSealer(seal);
        const d = doc(secret());
        for (let i = 0; i < 3; i++) {
            await sealer.beforeSave(as(d), AUTO);
            await sealer.afterSave(as(d));
        }
        expect(state.prompts).toBe(1);
        expect(state.warnings).toHaveLength(1);
        expect(state.warnings[0]).toContain('unencrypted');

        await sealer.beforeSave(as(d), MANUAL);
        await sealer.afterSave(as(d));
        expect(state.prompts).toBe(2);
    });

    it('keeps text typed while sealing was running', async () => {
        const d = doc(secret());
        state.password = 'pw';
        let first = true;
        const sealer = new ScriptSealer(async (text, password) => {
            if (first) { first = false; d.text += `\nSELECT 'typed';`; }
            return seal(text, password);
        });
        await sealer.afterSave(as(d));
        expect(state.replaced).toEqual([`DECLARE @a SECRET = 'ENC:pw';\nSELECT 'typed';`]);
    });

    it('drops the edits when the script changed while it was being sealed, and seals the newer text after the save', async () => {
        const d = doc(`USE PASSWORD = 'pw';\n${secret()}`);
        let first = true;
        const sealer = new ScriptSealer(async (text, password) => {
            if (first) { first = false; d.text += ' -- typed'; }
            return seal(text, password);
        });

        expect(await sealer.beforeSave(as(d), MANUAL)).toEqual([]);
        await sealer.afterSave(as(d));
        expect(d.text).toBe(`USE PASSWORD PROMPT;\nDECLARE @a SECRET = 'ENC:pw'; -- typed`);
    });

    it.each([
        ['nothing', async (text: string) => text],
        ['only some of it', async (text: string) => text.replace(`'plain'`, `'ENC:x'`)]
    ])('warns, without the value, when the server encrypted %s', async (_, partial) => {
        const sealer = new ScriptSealer(partial);
        const d = doc(`${secret()}\n${secret('2')}`);
        state.password = 'pw';
        for (let i = 0; i < 3; i++) {
            await sealer.beforeSave(as(d), AUTO);
            await sealer.afterSave(as(d));
        }
        expect(state.warnings).toHaveLength(1);
        expect(state.warnings[0]).toContain('unencrypted');
        expect(state.warnings[0]).not.toContain('plain');

        await sealer.beforeSave(as(d), MANUAL);
        await sealer.afterSave(as(d));
        expect(state.warnings).toHaveLength(2);
    });

    it.each([
        [`DECLARE @a SECRET = 'x';`, true],
        [`USE PASSWORD = 'x';`, true],
        [`SET ALLOW_PLAINTEXT_SECRETS ON;\nUSE PASSWORD = 'x';`, false],
        [`SET NO_SAVE_SENSITIVE ON;\nCREATE CONNECTION c AS POSTGRES('postgres://etl:<secret>@db:5432/app');`, false],
        [`SET NO_SAVE_CONNECTION ON;\nCREATE CONNECTION c AS MSSQL('<connection>', PASSWORD='<placeholder>');`, false],
        [`CREATE CONNECTION c AS MSSQL('<connection>', PASSWORD='x');`, true],
        [`SET CONNECTION_ENCRYPTION ON;\nCREATE CONNECTION c AS MSSQL('ENC:AQID');`, false]
    ])('knows whether %s still holds a credential', (text, expected) => {
        expect(holdsUnsealedCredential(text)).toBe(expected);
    });

    it('opens one password prompt when saves overlap', async () => {
        const sealer = new ScriptSealer(seal);
        const d = doc(secret());
        state.password = 'pw';
        await Promise.all([sealer.afterSave(as(d)), sealer.afterSave(as(d))]);
        expect(state.prompts).toBe(1);
    });

    describe('insertEncryptedValue', () => {
        const editorOn = (d: ReturnType<typeof doc>, start: number, end = start) => {
            const inserted: string[] = [];
            return {
                inserted,
                editor: {
                    document: { ...d, getText: (r?: { start: number; end: number }) => r ? d.text.slice(Math.max(0, r.start), r.end) : d.text, offsetAt: (n: number) => n, positionAt: (n: number) => n },
                    selection: { start, end },
                    edit: async (build: (b: { replace: (s: unknown, t: string) => void }) => void) => { build({ replace: (_s, t) => inserted.push(t) }); return true; }
                } as unknown as import('vscode').TextEditor
            };
        };
        const sealValue = async (text: string, password: string) => text.replace(/'(?:[^']|'')*'/, `'ENC:${password}'`);

        it('adds quotes only when the cursor is not already between them', async () => {
            state.password = 'pw';
            const bare = editorOn(doc('x = '), 4);
            await new ScriptSealer(sealValue).insertEncryptedValue(bare.editor);
            const quoted = editorOn(doc(`x = ''`), 5);
            await new ScriptSealer(sealValue).insertEncryptedValue(quoted.editor);
            expect([bare.inserted, quoted.inserted]).toEqual([[`'ENC:pw'`], ['ENC:pw']]);
        });

        it('inserts nothing when cancelled or when the value was not encrypted', async () => {
            const cancelled = editorOn(doc(''), 0);
            await new ScriptSealer(sealValue).insertEncryptedValue(cancelled.editor);
            state.password = 'pw';
            const unsealed = editorOn(doc(''), 0);
            await new ScriptSealer(async text => text).insertEncryptedValue(unsealed.editor);
            expect([cancelled.inserted, unsealed.inserted]).toEqual([[], []]);
            expect(state.errors).toHaveLength(1);
            expect(state.errors[0]).not.toContain('pw');
        });
    });
});
