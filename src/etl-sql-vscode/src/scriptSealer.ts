import * as vscode from 'vscode';
import { replaceWithSealedText, sealedLineEdits } from './documentWriter';
import { analyzeSavePolicy, getSealPasswordRequirement, holdsUnsealedCredential } from './savePolicy';

/** Encrypts a script's credentials with a password; the language server does the work. */
export type SealScript = (text: string, password: string) => Promise<string>;

/** VS Code gives a listener 1.5 seconds before it saves without its edits. */
export const BEFORE_SAVE_BUDGET_MS = 1200;

const MAX_ATTEMPTS = 3;

/**
 * Keeps credentials out of saved scripts. When the password is known, the text is sealed before VS
 * Code writes it. VS Code neither waits for a prompt nor lets an extension stop a save, so otherwise
 * the file is written first and sealed right after. A password lives in memory until its document closes.
 */
export class ScriptSealer {
    private readonly passwords = new Map<string, string>();
    private readonly declined = new Set<string>();
    private readonly warned = new Set<string>();
    private readonly sealing = new Set<string>();

    constructor(private readonly seal: SealScript) { }

    /** The edits that seal the document, or none when it cannot be done in time without asking. */
    async beforeSave(document: vscode.TextDocument, reason: vscode.TextDocumentSaveReason): Promise<vscode.TextEdit[]> {
        const key = keyOf(document);
        if (reason === vscode.TextDocumentSaveReason.Manual) {
            this.declined.delete(key);
            this.warned.delete(key);
        }
        const text = document.getText();
        if (analyzeSavePolicy(text).action !== 'auto-seal') {
            return [];
        }
        const password = this.knownPassword(key, text);
        if (password === undefined) {
            return [];
        }

        let timer: ReturnType<typeof setTimeout> | undefined;
        try {
            const sealed = await Promise.race([
                this.seal(text, password),
                new Promise<undefined>(resolve => { timer = setTimeout(() => resolve(undefined), BEFORE_SAVE_BUDGET_MS); })
            ]);
            // Edits made from text that has since changed would undo the typing; afterSave seals the newer text.
            return sealed === undefined || document.getText() !== text ? [] : sealedLineEdits(document, sealed);
        } catch {
            // The save goes ahead; afterSave tries again and reports a failure.
            return [];
        } finally {
            clearTimeout(timer);
        }
    }

    /** Seals what the save could not, asking for the password when it is not known. */
    async afterSave(document: vscode.TextDocument): Promise<void> {
        const key = keyOf(document);
        // One pass at a time: it re-reads the document, and its own save arrives here too.
        if (this.sealing.has(key)) {
            return;
        }
        this.sealing.add(key);
        try {
            await this.sealSaved(document, key);
        } catch {
            // Without the error's text: it could quote the script.
            void vscode.window.showErrorMessage(
                'ETL-SQL: Could not encrypt the credentials in this script, so the saved file still holds them unencrypted. Save it again, and do not commit it until that works.');
        } finally {
            this.sealing.delete(key);
        }
    }

    /**
     * Asks for a value and inserts only its encrypted form. Text typed into an editor also reaches VS
     * Code's backup of unsaved files, which no extension can prevent; this keeps a credential out of it.
     */
    async insertEncryptedValue(editor: vscode.TextEditor): Promise<void> {
        const { document, selection } = editor;
        const value = await vscode.window.showInputBox({ password: true, ignoreFocusOut: true, prompt: 'Value to encrypt and insert' });
        if (!value) {
            return;
        }
        const key = keyOf(document);
        const password = this.passwords.get(key) ?? await vscode.window.showInputBox({
            password: true,
            ignoreFocusOut: true,
            prompt: 'Master password for this script (the same one for every encrypted value in it)'
        });
        if (!password) {
            return;
        }

        let sealed: string | undefined;
        try {
            const text = await this.seal(`DECLARE @value ENCRYPTED = '${value.replace(/'/g, "''")}';`, password);
            sealed = /'(ENC:[^']+)'/.exec(text)?.[1];
        } catch {
            // Reported below, without the error's text: it could quote the value.
        }
        if (!sealed) {
            void vscode.window.showErrorMessage('ETL-SQL: The value could not be encrypted, so nothing was inserted.');
            return;
        }
        this.passwords.set(key, password);

        const charAt = (offset: number) => offset < 0 ? '' : document.getText(new vscode.Range(document.positionAt(offset), document.positionAt(offset + 1)));
        const before = charAt(document.offsetAt(selection.start) - 1);
        const quoted = (before === "'" || before === '"') && charAt(document.offsetAt(selection.end)) === before;
        await editor.edit(edit => edit.replace(selection, quoted ? sealed : `'${sealed}'`));
    }

    forget(document: vscode.TextDocument): void {
        const key = keyOf(document);
        this.passwords.delete(key);
        this.declined.delete(key);
        this.warned.delete(key);
    }

    private async sealSaved(document: vscode.TextDocument, key: string): Promise<void> {
        for (let attempt = 0; attempt < MAX_ATTEMPTS; attempt++) {
            const decision = analyzeSavePolicy(document.getText());
            if (decision.action === 'warn-plaintext') {
                void vscode.window.showWarningMessage(
                    'ALLOW_PLAINTEXT_SECRETS is ON. Plaintext secrets may remain in this file and should not be committed.');
                return;
            }
            if (decision.action === 'none') {
                return;
            }

            const password = this.knownPassword(key, document.getText()) ?? await this.askPassword(key);
            if (password === undefined) {
                return;
            }
            const text = document.getText();
            const sealed = await this.seal(text, password);
            if (document.getText() !== text) {
                continue; // Typed meanwhile: seal the newer text rather than lose it.
            }
            if (sealed !== text && !await replaceWithSealedText(document, sealed)) {
                throw new Error('The editor refused the change.');
            }
            if (holdsUnsealedCredential(sealed)) {
                if (!this.warned.has(key)) {
                    this.warned.add(key);
                    void vscode.window.showWarningMessage(
                        'ETL-SQL: The saved file still holds an unencrypted credential that could not be encrypted. Do not commit it.');
                }
                return;
            }
            if (sealed === text) {
                return;
            }
            vscode.window.setStatusBarMessage('ETL-SQL: Script credentials encrypted.', 5000);
            return;
        }
        throw new Error('The script kept changing. Save it again.');
    }

    private knownPassword(key: string, text: string): string | undefined {
        const { needsPassword, literalUsePassword } = getSealPasswordRequirement(text);
        if (!needsPassword) {
            return '';
        }
        if (literalUsePassword) {
            // Sealing removes it from the script, and the next save needs it.
            this.passwords.set(key, literalUsePassword);
        }
        return this.passwords.get(key);
    }

    private async askPassword(key: string): Promise<string | undefined> {
        if (this.declined.has(key)) {
            return undefined;
        }
        const password = await vscode.window.showInputBox({
            password: true,
            prompt: 'Enter the master password to encrypt the credentials in this script',
            placeHolder: 'Password'
        });
        if (password) {
            this.passwords.set(key, password);
            return password;
        }
        this.declined.add(key);
        void vscode.window.showWarningMessage(
            'ETL-SQL: No password was given, so the saved file holds an unencrypted credential. Save it again to encrypt it, and do not commit it.');
        return undefined;
    }
}

/** An untitled document that already has a path shares its key with the file it becomes. */
function keyOf(document: vscode.TextDocument): string {
    const path = document.uri.fsPath || document.uri.toString();
    return process.platform === 'win32' ? path.toLowerCase() : path;
}
