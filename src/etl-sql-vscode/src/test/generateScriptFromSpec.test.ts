import { afterEach, beforeEach, describe, it, expect, vi } from 'vitest';
import { EventEmitter } from 'events';
import * as fs from 'fs';
import * as path from 'path';
import type { CancellationToken, ExtensionContext, Uri } from 'vscode';
import { isTextSpec, cleanJsonResponse, generateScriptFromSpec } from '../generateScriptFromSpec';

const mocks = vi.hoisted(() => ({
    tempRoot: '', selectChatModels: vi.fn(), withProgress: vi.fn(), showSaveDialog: vi.fn(),
    showErrorMessage: vi.fn(), showInformationMessage: vi.fn(), openTextDocument: vi.fn(),
    showTextDocument: vi.fn(), spawn: vi.fn(), log: vi.fn(),
}));

vi.mock('os', () => ({ tmpdir: () => mocks.tempRoot }));
vi.mock('child_process', () => ({ spawn: mocks.spawn }));
vi.mock('../logger', () => ({ log: mocks.log }));
vi.mock('vscode', () => ({
    lm: { selectChatModels: mocks.selectChatModels },
    LanguageModelChatMessage: { User: (content: string) => ({ content }) },
    ProgressLocation: { Notification: 15 },
    Uri: { file: (fsPath: string) => ({ fsPath }) },
    workspace: { getConfiguration: () => ({ get: () => '' }), openTextDocument: mocks.openTextDocument },
    window: mocks,
}));

describe('generateScriptFromSpec helpers', () => {
    describe('isTextSpec', () => {
        it('accepts the text formats a chat model can read', () => {
            for (const name of ['a.csv', 'a.tsv', 'a.json', 'a.xml', 'a.txt', 'a.md', 'A.CSV']) {
                expect(isTextSpec(name)).toBe(true);
            }
        });

        it('rejects binary specs and files without an extension', () => {
            for (const name of ['a.pdf', 'a.xlsx', 'a.xls', 'a.docx', 'a.doc', 'a', 'a.unknown']) {
                expect(isTextSpec(name)).toBe(false);
            }
        });
    });

    describe('cleanJsonResponse', () => {
        it('should clean raw json text blocks', () => {
            const raw = '{"a": 1}';
            expect(cleanJsonResponse(raw)).toBe('{"a": 1}');
        });

        it('should clean markdown json blocks', () => {
            const raw = '```json\n{"a": 1}\n```';
            expect(cleanJsonResponse(raw)).toBe('{"a": 1}');
        });

        it('should clean markdown blocks without language specifier', () => {
            const raw = '```\n{"a": 1}\n```';
            expect(cleanJsonResponse(raw)).toBe('{"a": 1}');
        });

        it('should trim surrounding whitespace', () => {
            const raw = '  \n```json\n{"a": 1}\n```  \n';
            expect(cleanJsonResponse(raw)).toBe('{"a": 1}');
        });
    });
});

describe('Generate Script from Spec', () => {
    const sentinel = 'synthetic-private-spec-text';
    const response = JSON.stringify({ pipeline_name: sentinel });
    const context = { extensionPath: path.resolve(__dirname, '../..') } as ExtensionContext;
    let workspace: string;
    let input: Uri;

    function cancellation() {
        const event = new EventEmitter();
        let cancelled = false;
        const token: CancellationToken = {
            get isCancellationRequested() { return cancelled; },
            onCancellationRequested(listener) {
                event.on('cancel', listener);
                return { dispose: () => { event.off('cancel', listener); } };
            },
        };
        return { token, cancel: () => { cancelled = true; event.emit('cancel'); } };
    }

    function provider(reply: string) {
        mocks.selectChatModels.mockResolvedValue([{ sendRequest: vi.fn(async () => ({ text: [reply] })) }]);
    }

    async function assertClean() {
        expect(await fs.promises.readdir(mocks.tempRoot)).toEqual([]);
        expect(JSON.stringify(mocks.showErrorMessage.mock.calls)).not.toContain(sentinel);
        expect(JSON.stringify(mocks.log.mock.calls)).not.toContain(sentinel);
    }

    beforeEach(async () => {
        vi.resetAllMocks();
        const os = await vi.importActual<typeof import('os')>('os');
        workspace = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'spec-command-test-'));
        mocks.tempRoot = path.join(workspace, 'temp');
        await fs.promises.mkdir(mocks.tempRoot);
        input = { fsPath: path.join(workspace, 'source.txt') } as Uri;
        await fs.promises.writeFile(input.fsPath, sentinel);
        provider(response);
        mocks.showSaveDialog.mockResolvedValue({ fsPath: path.join(workspace, 'output.etlsql') });
        mocks.withProgress.mockImplementation((_options, run) => run({}, cancellation().token));
    });

    afterEach(async () => {
        await fs.promises.rm(workspace, { recursive: true, force: true });
    });

    it.each(['malformed ' + sentinel, 'null', '[]'])('rejects a non-contract response without logging its contents', async (reply) => {
        provider(reply);
        await generateScriptFromSpec(context, 'compiler', input);
        expect(mocks.showErrorMessage).toHaveBeenCalledTimes(1);
        expect(mocks.spawn).not.toHaveBeenCalled();
        await assertClean();
    });

    it('handles cancellation of a provider request without exposing the provider error', async () => {
        const request = cancellation();
        mocks.withProgress.mockImplementation((_options, run) => run({}, request.token));
        mocks.selectChatModels.mockResolvedValue([{ sendRequest: vi.fn(async () => {
            request.cancel();
            throw new Error(sentinel);
        }) }]);
        await generateScriptFromSpec(context, 'compiler', input);
        expect(mocks.showErrorMessage).not.toHaveBeenCalled();
        expect(mocks.showSaveDialog).not.toHaveBeenCalled();
        await assertClean();
    });

    it('reports a provider failure with a fixed diagnostic', async () => {
        mocks.selectChatModels.mockRejectedValue(new Error(sentinel));
        await generateScriptFromSpec(context, 'compiler', input);
        expect(mocks.showErrorMessage).toHaveBeenCalledWith(expect.stringContaining('selected chat provider'));
        await assertClean();
    });

    it('returns from the save picker without creating temporary data', async () => {
        mocks.showSaveDialog.mockResolvedValue(undefined);
        await generateScriptFromSpec(context, 'compiler', input);
        expect(mocks.spawn).not.toHaveBeenCalled();
        await assertClean();
    });

    it.each([0, 1, null])('cleans temporary input after compiler completion with exit %s', async (exitCode) => {
        mocks.spawn.mockImplementation((_exe, args, options) => {
            expect(options).toMatchObject({ shell: false, stdio: 'ignore' });
            expect(fs.readFileSync(args[2], 'utf8')).toBe(response);
            const child = new EventEmitter();
            queueMicrotask(() => {
                if (exitCode === null) child.emit('error', new Error(sentinel));
                child.emit('close', exitCode);
            });
            return child;
        });
        await generateScriptFromSpec(context, 'compiler', input);
        expect(mocks.openTextDocument).toHaveBeenCalledTimes(exitCode === 0 ? 1 : 0);
        expect(mocks.showErrorMessage).toHaveBeenCalledTimes(exitCode === 0 ? 0 : 1);
        expect(mocks.showSaveDialog.mock.calls[0][0].defaultUri.fsPath).toBe(path.join(workspace, 'load_script.etlsql'));
        await assertClean();
    });

    it('aborts the compiler and waits for close before removing its input', async () => {
        const compiler = cancellation();
        mocks.withProgress.mockImplementationOnce((_options, run) => run({}, cancellation().token));
        mocks.withProgress.mockImplementationOnce((_options, run) => run({}, compiler.token));
        mocks.spawn.mockImplementation((_exe, args, options) => {
            const child = new EventEmitter();
            options.signal.addEventListener('abort', () => {
                expect(fs.existsSync(args[2])).toBe(true);
                queueMicrotask(() => child.emit('close', null));
            });
            queueMicrotask(() => compiler.cancel());
            return child;
        });
        await generateScriptFromSpec(context, 'compiler', input);
        expect(mocks.openTextDocument).not.toHaveBeenCalled();
        expect(mocks.showErrorMessage).not.toHaveBeenCalled();
        await assertClean();
    });
});
