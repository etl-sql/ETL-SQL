import * as assert from 'assert';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';

/**
 * PV06 (#290): what each way of saving writes to disk at the moment of the save, before any later
 * rewrite. Needs the language server, as the PV01 suite does. Synthetic values only.
 */
suite('PV06 plaintext at the moment of saving', function () {
    this.timeout(90000);
    let dir: string;
    const sleep = (ms: number) => new Promise(resolve => setTimeout(resolve, ms));

    suiteSetup(async () => {
        await vscode.extensions.getExtension('Octocolee.etl-sql-vscode')?.activate();
        dir = fs.mkdtempSync(path.join(os.tmpdir(), 'etlsql-pv06-'));

        // A request waits for the language server to start, which can take longer than VS Code gives a
        // save. The file is then encrypted right after it; the tests below measure a started server.
        const { file, document } = await open('starting.etlsql');
        await append(document, "USE PASSWORD = 'synthetic-pv06-pass';\nDECLARE @a SECRET = 'synthetic-pv06-00';\n");
        const r = await observe(file, undefined, () => Promise.resolve(document.save()), d => d.includes('ENC:'));
        report('while the language server starts', 'synthetic-pv06-00', r);
        assert.ok(!r.final.includes('synthetic-pv06-00'), 'plaintext stayed in the file');
    });

    suiteTeardown(async () => {
        await vscode.workspace.getConfiguration('files').update('autoSave', undefined, vscode.ConfigurationTarget.Global);
        await vscode.commands.executeCommand('workbench.action.closeAllEditors');
        fs.rmSync(dir, { recursive: true, force: true });
    });

    /** Runs `act`, then waits until the file is sealed. Returns the content each save left on disk. */
    async function observe(file: string, password: string | undefined, act: () => Promise<unknown>, settled: (disk: string) => boolean, waitMs = 45000) {
        const written: string[] = [];
        const listener = vscode.workspace.onDidSaveTextDocument(saved => {
            if (saved.uri.fsPath.toLowerCase() === file.toLowerCase()) {
                written.push(fs.readFileSync(file, 'utf8'));
            }
        });
        const window = vscode.window as { showInputBox: typeof vscode.window.showInputBox };
        const original = window.showInputBox;
        let prompts = 0;
        window.showInputBox = async () => { prompts++; return password; };
        try {
            await act();
            const read = () => fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : '';
            const deadline = Date.now() + waitMs;
            while (Date.now() < deadline && !(written.length > 0 && settled(read()))) {
                await sleep(100);
            }
            return { written, final: read(), prompts };
        } finally {
            window.showInputBox = original;
            listener.dispose();
        }
    }

    async function open(name: string): Promise<{ file: string; document: vscode.TextDocument }> {
        const file = path.join(dir, name);
        fs.writeFileSync(file, '');
        const document = await vscode.workspace.openTextDocument(file);
        await vscode.window.showTextDocument(document);
        return { file, document };
    }

    async function append(document: vscode.TextDocument, text: string) {
        const edit = new vscode.WorkspaceEdit();
        edit.insert(document.uri, document.positionAt(document.getText().length), text);
        assert.ok(await vscode.workspace.applyEdit(edit));
    }

    const report = (path_: string, marker: string, r: { written: string[]; final: string; prompts: number }) =>
        console.log(`EXPOSURE ${path_}: saves=${r.written.length} plaintextAtSave=${r.written.filter(w => w.includes(marker)).length} plaintextAfter=${r.final.includes(marker)} prompts=${r.prompts}`);

    test('manual save with the password in the script', async () => {
        const { file, document } = await open('literal.etlsql');
        await append(document, "USE PASSWORD = 'synthetic-pv06-pass';\nDECLARE @a SECRET = 'synthetic-pv06-01';\n");
        const r = await observe(file, undefined, () => Promise.resolve(document.save()), d => d.includes('ENC:'));
        report('manual, literal password', 'synthetic-pv06-01', r);
        assert.ok(r.written.every(w => !w.includes('synthetic-pv06-01') && !w.includes('synthetic-pv06-pass')), 'plaintext was written');
    });

    test('second save after the password was given once', async () => {
        const { file, document } = await open('remembered.etlsql');
        await append(document, "DECLARE @a SECRET = 'synthetic-pv06-02';\n");
        const first = await observe(file, 'synthetic-pv06-pass', () => Promise.resolve(document.save()), d => d.includes('ENC:'));
        report('manual, first save', 'synthetic-pv06-02', first);
        await sleep(500);
        await append(document, "DECLARE @b SECRET = 'synthetic-pv06-03';\n");
        const second = await observe(file, 'synthetic-pv06-pass', () => Promise.resolve(document.save()), d => (d.match(/ENC:/g) ?? []).length === 2);
        report('manual, later save', 'synthetic-pv06-03', second);
        assert.strictEqual(second.prompts, 0);
        assert.ok(second.written.every(w => !w.includes('synthetic-pv06-03')), 'plaintext was written');
        await vscode.commands.executeCommand('undo');
        console.log(`EXPOSURE undo after sealing: buffer plaintext=${/synthetic-pv06-0[23]/.test(document.getText())}`);
    });

    test('Auto Save', async () => {
        const files = vscode.workspace.getConfiguration('files');
        const { file, document } = await open('auto.etlsql');
        await files.update('autoSaveDelay', 200, vscode.ConfigurationTarget.Global);
        await files.update('autoSave', 'afterDelay', vscode.ConfigurationTarget.Global);
        try {
            const r = await observe(file, undefined,
                () => append(document, "USE PASSWORD = 'synthetic-pv06-pass';\nDECLARE @a SECRET = 'synthetic-pv06-04';\n"),
                d => d.includes('ENC:'));
            report('Auto Save, literal password', 'synthetic-pv06-04', r);
            assert.ok(r.written.length > 0, 'Auto Save did not run');
            assert.ok(r.written.every(w => !w.includes('synthetic-pv06-04')), 'plaintext was written');
        } finally {
            await files.update('autoSave', undefined, vscode.ConfigurationTarget.Global);
            await files.update('autoSaveDelay', undefined, vscode.ConfigurationTarget.Global);
        }
    });

    test('many credentials at once', async () => {
        const { file, document } = await open('many.etlsql');
        const lines = Array.from({ length: 20 }, (_, i) => `DECLARE @v${i} SECRET = 'synthetic-pv06-20-${i}';`);
        await append(document, `USE PASSWORD = 'synthetic-pv06-pass';\n${lines.join('\n')}\n`);
        const started = Date.now();
        const r = await observe(file, undefined, () => Promise.resolve(document.save()), d => (d.match(/ENC:/g) ?? []).length === 20);
        report(`20 credentials, sealed after ${Date.now() - started} ms`, 'synthetic-pv06-20', r);
        assert.ok(!r.final.includes('synthetic-pv06-20'), 'plaintext stayed in the file');
    });

    test('scripts whose credentials are removed on save do not warn', async () => {
        const cases = JSON.parse(fs.readFileSync(path.resolve(__dirname, '../../../../../tests/fixtures/connection-credential-save-cases.json'), 'utf8'))
            .cases as { text: string; requiresPassword: boolean }[];
        const text = cases.filter(c => c.requiresPassword).map(c => c.text).join('\n');
        const window = vscode.window as { showWarningMessage: unknown };
        const original = window.showWarningMessage;
        const warnings: string[] = [];
        window.showWarningMessage = async (message: string) => { warnings.push(message); };
        try {
            for (const setting of ['NO_SAVE_SENSITIVE', 'NO_SAVE_CONNECTION']) {
                const { file, document } = await open(`${setting}.etlsql`);
                await append(document, `SET ${setting} ON;\n${text}\n`);
                const r = await observe(file, undefined, () => Promise.resolve(document.save()), d => /<secret>|<connection>/.test(d));
                await sleep(1000);
                assert.ok(!r.final.includes('synthetic-pv04-01'), setting);
                assert.deepStrictEqual([r.prompts, warnings], [0, []], setting);
            }
        } finally {
            window.showWarningMessage = original;
        }
    });

    test('first save of a new file', async () => {
        const file = path.join(dir, 'new-file.etlsql');
        const document = await vscode.workspace.openTextDocument(vscode.Uri.file(file).with({ scheme: 'untitled' }));
        await vscode.window.showTextDocument(document);
        await append(document, "USE PASSWORD = 'synthetic-pv06-pass';\nDECLARE @a SECRET = 'synthetic-pv06-05';\n");
        const r = await observe(file, undefined, () => Promise.resolve(document.save()), d => d.includes('ENC:'));
        report('new file, literal password', 'synthetic-pv06-05', r);
        assert.ok(r.written.every(w => !w.includes('synthetic-pv06-05')), 'plaintext was written');
    });

    test('CONNECTION_ENCRYPTION asks once and then leaves a sealed file alone', async () => {
        const { file, document } = await open('connection.etlsql');
        await append(document, "SET CONNECTION_ENCRYPTION ON;\nCREATE CONNECTION c AS MSSQL('Server=synthetic-pv06-07;Password=synthetic-pv06-08');\n");
        const first = await observe(file, 'synthetic-pv06-pass', () => Promise.resolve(document.save()), d => d.includes('ENC:'));
        report('manual, CONNECTION_ENCRYPTION', 'synthetic-pv06-08', first);
        await sleep(500);
        await append(document, 'SELECT 1;\n');
        const second = await observe(file, 'synthetic-pv06-pass', () => Promise.resolve(document.save()), d => d.includes('SELECT 1;'));
        await sleep(1500);
        assert.deepStrictEqual([first.prompts, second.prompts, second.written.length], [1, 0, 1]);
        assert.strictEqual(document.isDirty, false);
        assert.ok(!fs.readFileSync(file, 'utf8').includes('synthetic-pv06-08'));
    });

    test('an inserted encrypted value never puts plaintext in the document', async () => {
        const { document } = await open('inserted.etlsql');
        await append(document, "DECLARE @a SECRET = '';\n");
        const editor = vscode.window.activeTextEditor!;
        editor.selection = new vscode.Selection(0, 21, 0, 21);
        const seen: string[] = [];
        const listener = vscode.workspace.onDidChangeTextDocument(e => { seen.push(e.document.getText()); });
        const window = vscode.window as { showInputBox: typeof vscode.window.showInputBox };
        const original = window.showInputBox;
        const answers = ["synthetic-pv06-09'quoted", 'synthetic-pv06-pass'];
        window.showInputBox = async () => answers.shift();
        try {
            await vscode.commands.executeCommand('etlsql.insertEncryptedValue');
        } finally {
            window.showInputBox = original;
            listener.dispose();
        }
        assert.match(document.lineAt(0).text, /^DECLARE @a SECRET = 'ENC:[A-Za-z0-9+/=]+';$/);
        assert.ok(seen.every(text => !text.includes('synthetic-pv06-09')));
        assert.ok(await document.save());
    });
});
