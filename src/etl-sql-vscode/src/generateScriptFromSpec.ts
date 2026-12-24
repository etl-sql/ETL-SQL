import * as vscode from 'vscode';
import * as path from 'path';
import * as fs from 'fs';
import * as os from 'os';
import * as cp from 'child_process';
import { log } from './logger';
import { trackProcess } from './ownProcesses';

/**
 * Spec file extensions the command accepts. A VS Code chat model takes text only, so binary
 * specs (PDF, Excel, Word) go through the manual path in docs/spec-import/spec-driven-development.md.
 */
const TEXT_SPEC_EXTENSIONS = ['csv', 'tsv', 'json', 'xml', 'txt', 'md'];

/** True when the file is a text spec the command can send to a chat model. */
export function isTextSpec(filePath: string): boolean {
    return TEXT_SPEC_EXTENSIONS.includes(path.extname(filePath).slice(1).toLowerCase());
}

/**
 * Cleans markdown code block boundaries (like ```json ... ```) from LLM text responses.
 */
export function cleanJsonResponse(text: string): string {
    let cleaned = text.trim();
    if (cleaned.startsWith('```')) {
        cleaned = cleaned.replace(/^```[a-zA-Z]*\r?\n/, '');
        cleaned = cleaned.replace(/\r?\n```$/, '');
    }
    return cleaned.trim();
}

// Only messages defined here reach the UI or log. Provider and compiler errors may contain
// the specification or model reply.
class SpecCommandError extends Error {}

async function askChatModel(prompt: string, filePath: string, family: string, token: vscode.CancellationToken): Promise<string | undefined> {
    if (typeof vscode.lm === 'undefined') {
        throw new SpecCommandError('Upgrade VS Code to use the Language Model API for spec generation.');
    }
    const models = await vscode.lm.selectChatModels(family ? { family } : undefined);
    if (token.isCancellationRequested) {return undefined;}
    if (models.length === 0) {
        throw new SpecCommandError(family
            ? 'The configured chat model is unavailable. Check etlsql.ai.model or install a chat extension that provides it.'
            : 'No chat model is available. Install and sign in to a VS Code chat extension.');
    }

    const specText = await fs.promises.readFile(filePath, 'utf8');
    if (token.isCancellationRequested) {return undefined;}
    const response = await models[0].sendRequest(
        [vscode.LanguageModelChatMessage.User(prompt + '\n\n--- INPUT SPECIFICATION FILE CONTENT ---\n' + specText)],
        { justification: 'ETL-SQL sends the specification file to a chat model to draft a load script.' },
        token,
    );
    let responseText = '';
    for await (const chunk of response.text) {
        if (token.isCancellationRequested) {return undefined;}
        responseText += chunk;
    }
    return token.isCancellationRequested ? undefined : responseText;
}

async function compileSpec(exePath: string, json: string, outputPath: string, token: vscode.CancellationToken): Promise<boolean> {
    if (token.isCancellationRequested) {return false;}
    const tempDir = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'etlsql-spec-'));
    const input = path.join(tempDir, 'spec.json');
    try {
        await fs.promises.writeFile(input, json, { encoding: 'utf8', mode: 0o600 });
        if (token.isCancellationRequested) {return false;}
        const controller = new AbortController();
        const cancellation = token.onCancellationRequested(() => controller.abort());
        try {
            if (token.isCancellationRequested) {return false;}
            const code = await new Promise<number | null>((resolve) => {
                const child = trackProcess(cp.spawn(exePath, ['gen-script', '-s', input, '-o', outputPath], {
                    shell: false, stdio: 'ignore', windowsHide: true, signal: controller.signal,
                }));
                let launchFailed = false;
                child.on('error', () => { launchFailed = true; });
                // Wait for close so the compiler has released the JSON before cleanup.
                child.once('close', (exitCode) => resolve(launchFailed ? null : exitCode));
            });
            if (token.isCancellationRequested) {return false;}
            if (code === null) {
                throw new SpecCommandError('The ETL-SQL compiler could not run. Check your ETL-SQL installation.');
            }
            if (code !== 0) {
                throw new SpecCommandError('The ETL-SQL compiler failed (exit ' + code + '). Check the specification contract and output location.');
            }
            return true;
        } finally {
            cancellation.dispose();
        }
    } finally {
        try {
            await fs.promises.rm(input, { force: true });
            await fs.promises.rmdir(tempDir);
        } catch {
            const message = 'The temporary specification could not be removed. Check your system temporary directory for folders starting with etlsql-spec-.';
            log(message, 'error');
            void vscode.window.showWarningMessage(message);
        }
    }
}

export async function generateScriptFromSpec(context: vscode.ExtensionContext, exePath: string, fileUri?: vscode.Uri) {
    let failure = 'Could not open the specification picker.';
    try {
        const target = fileUri ?? (await vscode.window.showOpenDialog({
            canSelectFiles: true,
            canSelectFolders: false,
            canSelectMany: false,
            title: 'Select Specification File',
            filters: { 'Text Specifications': TEXT_SPEC_EXTENSIONS },
        }))?.[0];
        if (!target) {return;}
        if (!isTextSpec(target.fsPath)) {
            throw new SpecCommandError('The editor command accepts CSV, TSV, JSON, XML, TXT, and Markdown. Use the manual workflow for PDF, Excel, or Word.');
        }

        failure = 'Could not load the bundled specification instructions. Check the ETL-SQL Tools installation.';
        const prompt = await fs.promises.readFile(path.join(context.extensionPath, 'resources', 'data_spec_parser_instructions.md'), 'utf8');
        const model = vscode.workspace.getConfiguration('etlsql').get<string>('ai.model') || '';

        failure = 'Could not read the specification or complete the chat request. Check the file and selected chat provider.';
        const response = await vscode.window.withProgress({
            location: vscode.ProgressLocation.Notification,
            title: 'Sending spec to the VS Code chat model...',
            cancellable: true,
        }, async (_progress, token) => {
            try {
                return await askChatModel(prompt, target.fsPath, model, token);
            } catch (error) {
                if (token.isCancellationRequested) {return undefined;}
                throw error;
            }
        });
        if (response === undefined) {return;}
        if (!response.trim()) {throw new SpecCommandError('The chat model returned an empty response.');}

        const cleanedJson = cleanJsonResponse(response);
        let parsed: unknown;
        try {
            parsed = JSON.parse(cleanedJson) as unknown;
        } catch {
            throw new SpecCommandError('The chat model returned invalid JSON. Try again or prepare the contract manually.');
        }
        if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
            throw new SpecCommandError('The chat model must return a JSON object for the specification contract.');
        }

        failure = 'Could not open the output picker.';
        const outputFolder = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath ?? path.dirname(target.fsPath);
        const output = await vscode.window.showSaveDialog({
            defaultUri: vscode.Uri.file(path.join(outputFolder, 'load_script.etlsql')),
            filters: { 'ETL-SQL Scripts': ['etlsql'] },
            title: 'Save Generated ETL-SQL Script',
        });
        if (!output) {return;}

        failure = 'Could not compile the specification. Check access to the temporary and output directories.';
        const generated = await vscode.window.withProgress({
            location: vscode.ProgressLocation.Notification,
            title: 'Compiling specification to ETL-SQL script...',
            cancellable: true,
        }, (_progress, token) => compileSpec(exePath, cleanedJson, output.fsPath, token));
        if (!generated) {return;}

        failure = 'The script was generated. Open it from the selected output location to review it.';
        const doc = await vscode.workspace.openTextDocument(output);
        await vscode.window.showTextDocument(doc);
        vscode.window.showInformationMessage('Review the generated starter script against the source specification before running it.');
    } catch (error) {
        const message = error instanceof SpecCommandError ? error.message : failure;
        log('Failed to generate script: ' + message, 'error');
        vscode.window.showErrorMessage('ETL-SQL Script Generation Failed: ' + message);
    }
}
