import * as vscode from 'vscode';
import * as fs from 'fs';

function sameFile(a: string, b: string): boolean {
    return process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b;
}

/**
 * The script as the user sees it: the open editor buffer (including unsaved edits) when there is
 * one, otherwise the file on disk. Empty when neither exists yet.
 */
export function readScriptText(scriptPath: string): string {
    const open = vscode.workspace.textDocuments.find(document => sameFile(document.uri.fsPath, scriptPath));
    if (open) {
        return open.getText();
    }
    try {
        return fs.readFileSync(scriptPath, 'utf8');
    } catch {
        return '';
    }
}

/**
 * Replaces the script through the editor and saves it, so open buffers stay in step and the save
 * raises `onDidSaveTextDocument`, which is where the credential save policy runs. Writing the file
 * directly skipped both.
 */
export async function writeScriptThroughEditor(scriptPath: string, script: string): Promise<void> {
    const uri = vscode.Uri.file(scriptPath);
    if (!fs.existsSync(scriptPath)) {
        await vscode.workspace.fs.writeFile(uri, new Uint8Array());
    }

    const document = await vscode.workspace.openTextDocument(uri);
    const edit = new vscode.WorkspaceEdit();
    edit.replace(uri, new vscode.Range(document.positionAt(0), document.positionAt(document.getText().length)), script);
    if (!await vscode.workspace.applyEdit(edit)) {
        throw new Error('The editor refused the change.');
    }
    if (!await document.save()) {
        throw new Error('The report could not be saved.');
    }
}

/** The edits that turn the document into `sealed`: only the changed lines when no line was added or removed. */
export function sealedLineEdits(document: vscode.TextDocument, sealed: string): vscode.TextEdit[] {
    const before = document.getText().split(/\r?\n/);
    const after = sealed.split(/\r?\n/);
    if (before.length !== after.length) {
        const end = document.positionAt(document.getText().length);
        return [vscode.TextEdit.replace(new vscode.Range(document.positionAt(0), end), sealed)];
    }
    return after.flatMap((line, i) => line === before[i] ? [] : [vscode.TextEdit.replace(document.lineAt(i).range, line)]);
}

/**
 * Puts sealed text in place of a script that was already saved. The active editor's file is written
 * and reverted. Another open document is edited and saved, which leaves the active editor alone; a
 * closed one is written directly. False when the editor refused.
 */
export async function replaceWithSealedText(document: vscode.TextDocument, sealed: string): Promise<boolean> {
    const isFile = !document.isUntitled && document.uri.scheme === 'file';
    const active = vscode.window.activeTextEditor?.document === document;
    if (isFile && (active || document.isClosed)) {
        await vscode.workspace.fs.writeFile(document.uri, Buffer.from(sealed, 'utf8'));
        if (active) {
            await vscode.commands.executeCommand('workbench.action.files.revert');
        }
        return true;
    }

    const edit = new vscode.WorkspaceEdit();
    edit.set(document.uri, sealedLineEdits(document, sealed));
    return await vscode.workspace.applyEdit(edit) && await document.save();
}
