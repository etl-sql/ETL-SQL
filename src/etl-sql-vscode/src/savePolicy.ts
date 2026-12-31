/**
 * Pure policy evaluation and sealing helpers for ETL-SQL VS Code scripts.
 * Kept independent of the vscode host module so save/run policy rules have direct unit coverage.
 */

export type SavePolicyDecision =
    | { action: 'none' }
    | { action: 'warn-plaintext' }
    | { action: 'auto-seal'; needsPassword: boolean; literalUsePassword?: string };

/**
 * Strips `--` line comments and block comments outside string literals so commented-out
 * directives or credentials do not trigger save/run policy actions.
 */
export function stripSqlComments(text: string): string {
    let out = '';
    let i = 0;
    const len = text.length;
    while (i < len) {
        const ch = text[i];
        const next = i + 1 < len ? text[i + 1] : '';

        if (ch === '\'' || ch === '"') {
            const quote = ch;
            out += ch;
            i++;
            while (i < len) {
                const cur = text[i];
                out += cur;
                i++;
                if (cur === quote) {
                    if (quote === '\'' && i < len && text[i] === '\'') {
                        out += text[i];
                        i++;
                        continue;
                    }
                    break;
                }
            }
            continue;
        }

        if (ch === '-' && next === '-') {
            while (i < len && text[i] !== '\n') {
                i++;
            }
            continue;
        }

        if (ch === '/' && next === '*') {
            i += 2;
            while (i < len && !(text[i] === '*' && i + 1 < len && text[i + 1] === '/')) {
                i++;
            }
            i += 2;
            out += ' ';
            continue;
        }

        out += ch;
        i++;
    }
    return out;
}

function lastOnOffSetting(text: string, settingName: string): boolean {
    const cleaned = stripSqlComments(text);
    const pattern = new RegExp(`\\bSET\\s+${settingName}\\s*(?:=\\s*)?(ON|OFF)\\b`, 'gi');
    let enabled = false;
    let match: RegExpExecArray | null;
    while ((match = pattern.exec(cleaned)) !== null) {
        enabled = match[1].toUpperCase() === 'ON';
    }
    return enabled;
}

export function extractLiteralUsePassword(text: string): string | undefined {
    const cleaned = stripSqlComments(text);
    const single = cleaned.match(/\bUSE\s+PASSWORD\s*=\s*'((?:''|[^'])*)'\s*;?/i);
    if (single) {
        return single[1].replace(/''/g, '\'');
    }
    const dbl = cleaned.match(/\bUSE\s+PASSWORD\s*=\s*"([^"]*)"\s*;?/i);
    return dbl ? dbl[1] : undefined;
}

export function hasUsePasswordPrompt(text: string): boolean {
    const cleaned = stripSqlComments(text);
    return /\bUSE\s+PASSWORD\s+PROMPT\b/i.test(cleaned);
}

/** Marks every character inside a quoted literal of comment-free text. */
function stringLiteralMask(text: string): boolean[] {
    const mask = new Array<boolean>(text.length).fill(false);
    let i = 0;
    while (i < text.length) {
        const quote = text[i];
        if (quote !== '\'' && quote !== '"') {
            i++;
            continue;
        }
        mask[i++] = true;
        while (i < text.length) {
            mask[i] = true;
            if (text[i] !== quote) {
                i++;
                continue;
            }
            if (i + 1 < text.length && text[i + 1] === quote) {
                mask[i + 1] = true;
                i += 2;
                continue;
            }
            i++;
            break;
        }
    }
    return mask;
}

/**
 * A DECLARE whose whole initial value is one string literal; group 2 holds the type and modifiers.
 * Mirrors `DeclareLiteralRegex` in the engine's SecurityService.cs: the cases in
 * tests/fixtures/protected-declaration-save-cases.json are checked against both.
 */
const DECLARE_LITERAL = /\bDECLARE\s+(@\w+)((?:\s+\w+(?:\s*\([^)]*\))?)*?)\s*=\s*('(?:[^']|'')*'|"(?:[^"]|"")*")(?=\s*(?:;|$|--|\/\*|[A-Za-z_]))/gim;
const PROTECTED_DECLARE_WORDS = new Set(['ENCRYPTED', 'SECRET', 'SENSITIVE', 'PASSWORD']);

function isProtectedDeclareWords(words: string): boolean {
    return words.split(/\s+/).some(raw => {
        const paren = raw.indexOf('(');
        const word = paren >= 0 ? raw.slice(0, paren) : raw;
        return PROTECTED_DECLARE_WORDS.has(word.toUpperCase());
    });
}

/** Plaintext that sealing would encrypt: not empty, sealed, a reference, a template or a placeholder. */
function isUnsealedLiteral(literal: string): boolean {
    const quote = literal[0];
    const value = literal.slice(1, -1).split(quote + quote).join(quote);
    return value.length > 0
        && !/^(?:ENC|SECRET|SHARED):/i.test(value)
        && !value.includes('${')
        && value !== '<secret>';
}

/**
 * True when the script declares a protected variable (`ENCRYPTED`, its aliases `SECRET` and
 * `SENSITIVE`, or the `PASSWORD` modifier) with a plaintext literal that saving must seal.
 * Comments and DECLAREs inside string literals (dynamic SQL) do not count.
 */
export function hasUnsealedProtectedDeclaration(text: string): boolean {
    const cleaned = stripSqlComments(text);
    const mask = stringLiteralMask(cleaned);
    const pattern = new RegExp(DECLARE_LITERAL.source, DECLARE_LITERAL.flags);
    let match: RegExpExecArray | null;
    while ((match = pattern.exec(cleaned)) !== null) {
        if (mask[match.index]) {
            pattern.lastIndex = match.index + 1;
            continue;
        }
        if (isProtectedDeclareWords(match[2]) && isUnsealedLiteral(match[3])) {
            return true;
        }
    }
    return false;
}

/** One of the placeholders that a save writes for a connection. There is nothing left to protect in it. */
function isConnectionPlaceholder(value: string): boolean {
    return value === '<secret>' || value === '<connection>' || value === '<placeholder>';
}

/**
 * Mirrors `ConnRegex` (as a header and a scan), `FilePathConnectorTypes`, and `SecretResolvableFields.CredentialKeys` in
 * the engine's SecurityService.cs: tests/fixtures/connection-credential-save-cases.json is checked
 * against both so the engine and VS Code cannot drift.
 */
const CONN_HEADER_REGEX = /CREATE\s+(?:OR\s+ALTER\s+)?CONNECTION\s+\w+\s+AS\s+(\w+)\s*\(/gi;
const NEXT_CONN_REGEX = /\bCREATE\s+(?:OR\s+ALTER\s+)?CONNECTION\b/iy;
const CONN_TOKEN_REGEX = /'(?:[^']|'')*'(?!')|"[^"]*"|\[[^\]'",]*\]|[\s\S]/y;
const ENCRYPT_OFF_REGEX = /\bENCRYPT\s*=\s*OFF\b/i;
const URL_WITH_PASSWORD_REGEX = /^[a-z][a-z0-9+.-]*:\/\/[^/@\s]+:[^/@\s]*@/i;
const STRING_OPTION_REGEX = /\b([A-Z_][A-Z0-9_]*)\s*=\s*(['"])((?:(?!\2)[\s\S]|\2\2)*)\2(?!\2)/gi;
const FILE_PATH_CONNECTOR_TYPES = new Set([
    'FLATFILE', 'CSV', 'EXCEL', 'JSON', 'XML', 'PARQUET', 'AVRO', 'DIRECTORY'
]);
const CREDENTIAL_OPTION_KEYS = new Set([
    'PASSWORD',
    'PWD',
    'API_KEY',
    'APIKEY',
    'TOKEN',
    'ACCESS_TOKEN',
    'REFRESH_TOKEN',
    'CLIENT_SECRET',
    'CLIENTSECRET',
    'SECRET',
    'SECRET_KEY',
    'SECRETKEY',
    'ACCESS_KEY',
    'ACCESSKEY',
    'SAS_TOKEN',
    'ACCOUNT_KEY',
    'ACCOUNTKEY',
    'PASSPHRASE',
    'PRIVATE_KEY_PASSPHRASE',
    'PRIVATE_KEY_PWD',
    'PRIVATE_KEY',
    'SASL_PASSWORD',
    'SIGNING_PASSWORD',
    'SASL_JAAS_CONFIG'
]);

function isSealedOrIndirectCredential(value: string): boolean {
    return /^(?:ENC|SECRET|SHARED):/i.test(value);
}

function isWholeTemplateValue(value: string): boolean {
    return value.startsWith('${') && value.endsWith('}') && value.indexOf('}') === value.length - 1;
}

function hasFileExtension(value: string): boolean {
    const lastSlash = Math.max(value.lastIndexOf('/'), value.lastIndexOf('\\'));
    const fileName = lastSlash >= 0 ? value.slice(lastSlash + 1) : value;
    const dot = fileName.lastIndexOf('.');
    return dot >= 0 && dot < fileName.length - 1;
}

const CREDENTIAL_KEY_FRAGMENTS = [
    'password', 'pwd', 'key', 'secret', 'token', 'signature', 'credential', 'passphrase'
];

function isCredentialKey(key: string): boolean {
    const trimmed = key.trim().toLowerCase();
    return trimmed === 'sas' || CREDENTIAL_KEY_FRAGMENTS.some(f => trimmed.includes(f));
}

function carriesCredential(value: string): boolean {
    if (URL_WITH_PASSWORD_REGEX.test(value)) {
        return true;
    }
    if (!value.includes('=')) {
        return false;
    }
    for (const part of value.split(';')) {
        const eq = part.indexOf('=');
        if (eq <= 0) {
            continue;
        }
        const key = part.slice(0, eq).trim();
        const val = part.slice(eq + 1).trim();
        if (isCredentialKey(key) && isUnsealedCredentialOptionValue(val)) {
            return true;
        }
    }
    return false;
}

function extractFirstQuotedString(content: string): { inner: string; endExclusive: number } | null {
    let i = 0;
    while (i < content.length && /\s/.test(content[i])) {
        i++;
    }
    if (i >= content.length || (content[i] !== '\'' && content[i] !== '"')) {
        return null;
    }
    const quote = content[i];
    let end = i + 1;
    while (end < content.length) {
        if (content[end] === quote) {
            if (end + 1 < content.length && content[end + 1] === quote) {
                end += 2;
                continue;
            }
            const raw = content.slice(i + 1, end);
            const inner = raw.split(quote + quote).join(quote);
            return { inner, endExclusive: end + 1 };
        }
        end++;
    }
    return null;
}

function isUnsealedPositionalTarget(connectorType: string, inner: string): boolean {
    if (!inner || isSealedOrIndirectCredential(inner) || isConnectionPlaceholder(inner) || isWholeTemplateValue(inner)) {
        return false;
    }
    const isFilePathConnector = FILE_PATH_CONNECTOR_TYPES.has(connectorType.toUpperCase());
    if (carriesCredential(inner)) {
        return true;
    }
    if (inner.includes('=')) {
        return false;
    }
    return !isFilePathConnector && !hasFileExtension(inner);
}

function isUnsealedCredentialOptionValue(value: string): boolean {
    return value.length > 0
        && !isSealedOrIndirectCredential(value)
        && !value.includes('${')
        && !isConnectionPlaceholder(value);
}

interface ConnectionStatement { connectorType: string; content: string }

/**
 * The content is read as the lexer does and ends at the closing parenthesis of the statement, not at one in a value or a
 * list. A statement without an end stops at ';', at the next connection or at a quote that nothing closes, so it
 * counts as well.
 */
function connectionStatementsOutsideStrings(cleaned: string): ConnectionStatement[] {
    const mask = stringLiteralMask(cleaned);
    const header = new RegExp(CONN_HEADER_REGEX.source, CONN_HEADER_REGEX.flags);
    const token = new RegExp(CONN_TOKEN_REGEX.source, CONN_TOKEN_REGEX.flags);
    const nextConnection = new RegExp(NEXT_CONN_REGEX.source, NEXT_CONN_REGEX.flags);
    const found: ConnectionStatement[] = [];
    let match: RegExpExecArray | null;
    while ((match = header.exec(cleaned)) !== null) {
        if (mask[match.index]) {
            header.lastIndex = match.index + 1;
            continue;
        }
        const start = header.lastIndex;
        let end = start;
        let depth = 0;
        while (end < cleaned.length) {
            nextConnection.lastIndex = end;
            if (nextConnection.test(cleaned)) {
                break;
            }
            token.lastIndex = end;
            const text = token.exec(cleaned)![0];
            if (text === ';' || text === '\'' || text === '"' || (text === ')' && depth === 0)) {
                break;
            }
            if (text === '(') {
                depth++;
            } else if (text === ')') {
                depth--;
            }
            end += text.length;
        }
        found.push({ connectorType: match[1], content: cleaned.slice(start, end) });
        header.lastIndex = end;
    }
    return found;
}

/**
 * True when the script contains a CREATE [OR ALTER] CONNECTION with a plaintext positional target
 * (connection string, URL with userinfo password, or opaque non-file-path token) or a plaintext
 * credential-named option, respecting per-connection ENCRYPT=OFF and sealed/indirect/runtime values.
 */
function hasUnsealedConnectionCredential(text: string): boolean {
    const cleaned = stripSqlComments(text);
    for (const { connectorType, content: parenContent } of connectionStatementsOutsideStrings(cleaned)) {
        if (ENCRYPT_OFF_REGEX.test(parenContent)) {
            continue;
        }
        let optionsStart = 0;
        const firstQuoted = extractFirstQuotedString(parenContent);
        if (firstQuoted !== null) {
            if (isUnsealedPositionalTarget(connectorType, firstQuoted.inner)) {
                return true;
            }
            optionsStart = firstQuoted.endExclusive;
        }
        const optPattern = new RegExp(STRING_OPTION_REGEX.source, STRING_OPTION_REGEX.flags);
        const optionsPart = parenContent.slice(optionsStart);
        let optMatch: RegExpExecArray | null;
        while ((optMatch = optPattern.exec(optionsPart)) !== null) {
            const key = optMatch[1];
            const val = optMatch[3];
            if (CREDENTIAL_OPTION_KEYS.has(key.toUpperCase()) && isUnsealedCredentialOptionValue(val)) {
                return true;
            }
        }
    }
    return false;
}

export interface SealPasswordRequirement {
    needsPassword: boolean;
    literalUsePassword?: string;
}

/**
 * Computes whether sealing `text` needs a password and extracts any literal `USE PASSWORD`.
 */
function inspectScriptSaveState(text: string) {
    const cleaned = stripSqlComments(text);
    const allowPlaintextSecrets = lastOnOffSetting(cleaned, 'ALLOW_PLAINTEXT_SECRETS');
    const noSaveSensitive = lastOnOffSetting(cleaned, 'NO_SAVE_SENSITIVE');
    const noSaveConnection = lastOnOffSetting(cleaned, 'NO_SAVE_CONNECTION');
    const connectionEncryption = lastOnOffSetting(cleaned, 'CONNECTION_ENCRYPTION');

    const hasPlainTextCreds =
        hasUnsealedProtectedDeclaration(cleaned) ||
        hasUnsealedConnectionCredential(cleaned);
    const literalUsePassword = extractLiteralUsePassword(cleaned);
    const hasLiteralUsePassword = literalUsePassword !== undefined;
    const hasConnection = connectionStatementsOutsideStrings(cleaned).length > 0;
    const needsPassword = !noSaveConnection && ((connectionEncryption && hasConnection) || (!noSaveSensitive && hasPlainTextCreds));
    const hasSaveWork = hasPlainTextCreds || hasLiteralUsePassword || noSaveSensitive || noSaveConnection || (connectionEncryption && hasConnection);

    return {
        allowPlaintextSecrets,
        noSaveSensitive,
        noSaveConnection,
        connectionEncryption,
        hasPlainTextCreds,
        literalUsePassword,
        hasLiteralUsePassword,
        needsPassword,
        hasSaveWork,
    };
}

/**
 * Computes whether sealing `text` needs a password and extracts any literal `USE PASSWORD`.
 */
export function getSealPasswordRequirement(text: string): SealPasswordRequirement {
    const { needsPassword, literalUsePassword } = inspectScriptSaveState(text);
    return { needsPassword, literalUsePassword };
}

/**
 * Whether text that has been through sealing still holds a credential in plaintext, apart from what
 * the script allows. The markers that `NO_SAVE_SENSITIVE` and `NO_SAVE_CONNECTION` leave do not count.
 */
export function holdsUnsealedCredential(text: string): boolean {
    const state = inspectScriptSaveState(
        text.replace(/(['"])(?:<connection>|<placeholder>|[^'"=]*:<secret>@[^'"=]*)\1/g, '$1<secret>$1'));
    return state.hasPlainTextCreds || (state.hasLiteralUsePassword && !state.allowPlaintextSecrets);
}

export function analyzeSavePolicy(text: string): SavePolicyDecision {
    const state = inspectScriptSaveState(text);
    if (!state.hasSaveWork) {
        return { action: 'none' };
    }

    if (
        state.allowPlaintextSecrets &&
        !state.noSaveSensitive &&
        !state.noSaveConnection &&
        !state.connectionEncryption &&
        !state.hasPlainTextCreds &&
        state.hasLiteralUsePassword
    ) {
        return { action: 'warn-plaintext' };
    }

    return {
        action: 'auto-seal',
        needsPassword: state.needsPassword,
        literalUsePassword: state.literalUsePassword,
    };
}

/**
 * Determines whether executing a script from VS Code requires prompting for a master password.
 * Scripts with literal `USE PASSWORD = '...'` supply their password inline (first-run sealing uses
 * that password automatically), whereas `USE PASSWORD PROMPT` or `ENC:` values require an interactive prompt.
 */
export function requiresRunPasswordPrompt(scriptText: string): boolean {
    if (extractLiteralUsePassword(scriptText) !== undefined) {
        return false;
    }
    return hasUsePasswordPrompt(scriptText) || /ENC:/i.test(scriptText);
}
