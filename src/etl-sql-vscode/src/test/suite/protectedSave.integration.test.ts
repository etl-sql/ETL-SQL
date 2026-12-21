import * as assert from 'assert';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';

/**
 * PV01: saving a script in VS Code seals a protected DECLARE (ENCRYPTED, SECRET, SENSITIVE,
 * PASSWORD) through the language server, as the engine does. Runs a real editor save; needs the
 * language server (the repo workspace's build output, or ETL-SQL-LSP on PATH). Synthetic values only.
 */
suite('PV01 protected declaration save', function () {
    this.timeout(90000);
    let dir: string;

    suiteSetup(async () => {
        await vscode.extensions.getExtension('Octocolee.etl-sql-vscode')?.activate();
        dir = fs.mkdtempSync(path.join(os.tmpdir(), 'etlsql-pv01-save-'));
    });

    suiteTeardown(async () => {
        await vscode.commands.executeCommand('workbench.action.closeAllEditors');
        fs.rmSync(dir, { recursive: true, force: true });
    });

    const sleep = (ms: number) => new Promise(resolve => setTimeout(resolve, ms));

    /** Types `text` into an empty file, saves it in the editor and returns what reaches the disk. */
    async function saveInEditor(name: string, text: string, passwordAnswer: string | undefined, waitMs: number) {
        const file = path.join(dir, name);
        fs.writeFileSync(file, '');
        const document = await vscode.workspace.openTextDocument(file);
        await vscode.window.showTextDocument(document);

        const window = vscode.window as { showInputBox: typeof vscode.window.showInputBox };
        const original = window.showInputBox;
        let prompts = 0;
        window.showInputBox = async () => { prompts++; return passwordAnswer; };
        try {
            const edit = new vscode.WorkspaceEdit();
            edit.insert(document.uri, new vscode.Position(0, 0), text);
            assert.ok(await vscode.workspace.applyEdit(edit));
            assert.ok(await document.save());

            // The editor may write CRLF; compare line content only.
            const read = () => fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n');
            const deadline = Date.now() + waitMs;
            let disk = read();
            while (Date.now() < deadline && disk === text) {
                await sleep(250);
                disk = read();
            }
            return { disk, prompts };
        } finally {
            window.showInputBox = original;
        }
    }

    test('saving a protected declaration asks for the password and seals it on disk', async () => {
        const text = "DECLARE @tok ENCRYPTED = 'synthetic-vsc-save-01';\nSELECT 1 AS ok;\n";
        const { disk, prompts } = await saveInEditor('prompted.etlsql', text, 'synthetic-save-pass', 45000);

        assert.strictEqual(prompts, 1);
        assert.ok(!disk.includes('synthetic-vsc-save-01'), `plaintext stayed on disk:\n${disk}`);
        assert.match(disk, /DECLARE @tok ENCRYPTED = 'ENC:[A-Za-z0-9+/=]+';/);
    });

    test('a literal USE PASSWORD seals every protected form without prompting', async () => {
        const text = [
            "USE PASSWORD = 'synthetic-save-pass';",
            "DECLARE @a SECRET = 'synthetic-vsc-save-02';",
            "DECLARE @b SENSITIVE = 'synthetic-vsc-save-03';",
            "DECLARE @c VARCHAR(50) PASSWORD REQUIRED = 'synthetic-vsc-save-04';",
            ''
        ].join('\n');
        const { disk, prompts } = await saveInEditor('literal.etlsql', text, undefined, 45000);

        assert.strictEqual(prompts, 0);
        for (const value of ['synthetic-vsc-save-02', 'synthetic-vsc-save-03', 'synthetic-vsc-save-04', 'synthetic-save-pass']) {
            assert.ok(!disk.includes(value), `${value} stayed on disk:\n${disk}`);
        }
        assert.ok(disk.includes('USE PASSWORD PROMPT;'));
    });

    test('a commented-out declaration is not prompted for or rewritten', async () => {
        const text = "-- DECLARE @tok ENCRYPTED = 'synthetic-vsc-comment';\n/* DECLARE @k SECRET = 'synthetic-vsc-comment'; */\nSELECT 1 AS ok;\n";
        const { disk, prompts } = await saveInEditor('commented.etlsql', text, 'synthetic-save-pass', 5000);

        assert.strictEqual(prompts, 0);
        assert.strictEqual(disk, text);
    });
});
