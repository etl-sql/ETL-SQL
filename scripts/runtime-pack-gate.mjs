// Self-contained runtime-pack gate for Node-based publishing routes (#201).
//
// Evaluates the same policy (scripts/runtime-pack-policy.json) as Assert-ReleaseRuntimePacks in
// scripts/ReleasePublish.Helpers.ps1 and produces the same refusal messages. scripts/checks/
// test-runtime-pack-gate.mjs runs one case matrix through both implementations and fails if they
// disagree. Restore selects the embedded runtime packs, `dotnet publish --no-restore` consumes exactly
// those, so refusing here stops a vulnerable pack from being embedded.
//
// CLI: node scripts/runtime-pack-gate.mjs --assets <project.assets.json> --name <host> --rid <rid>
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const defaultPolicyPath = path.join(path.dirname(fileURLToPath(import.meta.url)), 'runtime-pack-policy.json');
const isObject = value => value !== null && typeof value === 'object' && !Array.isArray(value);

class Refusal extends Error {}

function loadPolicy(policyPath, context) {
    try {
        const policy = JSON.parse(fs.readFileSync(policyPath, 'utf8'));
        if (!isObject(policy) || policy.schemaVersion !== 1) throw new Error('unsupported schema');
        const minimums = new Map();
        for (const [line, value] of Object.entries(isObject(policy.minimums) ? policy.minimums : {})) {
            if (!/^\d+\.\d+$/.test(line) || !/^\d+\.\d+\.\d+$/.test(String(value))) throw new Error(`invalid minimum ${line}`);
            minimums.set(line, String(value).split('.').map(Number));
        }
        const text = key => { if (typeof policy[key] !== 'string' || !policy[key]) throw new Error(`${key} is missing`); return policy[key]; };
        const list = key => { if (!Array.isArray(policy[key]) || policy[key].some(item => typeof item !== 'string' || !item)) throw new Error(`${key} is invalid`); return policy[key]; };
        if (minimums.size === 0) throw new Error('minimums is empty');
        const alwaysRequired = list('alwaysRequired');
        if (alwaysRequired.length === 0) throw new Error('alwaysRequired is empty');
        return { minimums, packName: new RegExp(text('packNamePattern'), 'i'), exactVersion: new RegExp(text('exactVersionPattern'), 'i'),
            alwaysRequired, requiredWhenReferenced: list('requiredWhenReferenced') };
    } catch (error) {
        throw new Refusal(`${context}: runtime pack policy could not be read (${error.message}).`);
    }
}

/** Location of the restore record. `artifactsPath` is the --artifacts-path given to the restore, if any. */
export function restoredAssetsPath(project, artifactsPath) {
    const name = path.basename(project, path.extname(project));
    return artifactsPath ? path.join(artifactsPath, 'obj', name, 'project.assets.json') : path.join(path.dirname(project), 'obj', 'project.assets.json');
}

/**
 * Throws when restore did not select acceptable runtime packs. Returns the accepted `pack version` list.
 * Fails closed: anything unreadable, unexpected, missing, ranged, prerelease or unrecorded is refused.
 */
export function assertRuntimePacks({ assetsPath, name, runtimeIdentifier, policyPath = defaultPolicyPath }) {
    const context = `Runtime pack check failed for ${name} (${runtimeIdentifier})`;
    const policy = loadPolicy(policyPath, context);
    const resolved = [];
    try {
        let text;
        try {
            text = fs.readFileSync(assetsPath, 'utf8');
        } catch (error) {
            if (error.code === 'ENOENT' || error.code === 'EISDIR') throw new Refusal(`${context}: restore wrote no project.assets.json.`);
            throw error;
        }
        if (!text.trim()) throw new Error('the file is empty');
        const assets = JSON.parse(text);
        if (!isObject(assets)) throw new Error('the file is not a JSON object');
        const frameworks = isObject(assets.project) ? assets.project.frameworks : null;
        if (!isObject(frameworks) || Object.keys(frameworks).length === 0) throw new Refusal(`${context}: restore recorded no target framework.`);
        for (const [framework, entry] of Object.entries(frameworks)) {
            if (!isObject(entry)) throw new Error(`framework '${framework}' is not an object`);
            const references = entry.frameworkReferences;
            if (references !== undefined && references !== null && !isObject(references)) throw new Error(`frameworkReferences of '${framework}' is not an object`);
            const downloads = entry.downloadDependencies;
            if (downloads !== undefined && downloads !== null && !Array.isArray(downloads)) throw new Error(`downloadDependencies of '${framework}' is not an array`);
            const packs = [];
            for (const candidate of downloads ?? []) {
                if (!isObject(candidate)) throw new Error(`downloadDependencies of '${framework}' has an entry that is not an object`);
                if (policy.packName.test(String(candidate.name ?? ''))) packs.push(candidate);
            }
            const referenced = new Set(Object.keys(references ?? {}));
            const required = [...policy.alwaysRequired, ...policy.requiredWhenReferenced.filter(item => referenced.has(item))];
            for (const sharedFramework of required) {
                const expected = `${sharedFramework}.Runtime.${runtimeIdentifier}`.toLowerCase();
                if (!packs.some(pack => String(pack.name).toLowerCase() === expected))
                    throw new Refusal(`${context}: ${framework} restored no ${sharedFramework}.Runtime.${runtimeIdentifier} pack.`);
            }
            for (const pack of packs) {
                const text = pack.version === undefined || pack.version === null ? '' : String(pack.version);
                const match = policy.exactVersion.exec(text);
                if (!match || `${match[1]}.${match[2]}.${match[3]}` !== match[4])
                    throw new Refusal(`${context}: ${pack.name} has no exact released version (${text}).`);
                const version = match[4].split('.').map(Number);
                const minimum = policy.minimums.get(`${version[0]}.${version[1]}`);
                if (!minimum) throw new Refusal(`${context}: no patched minimum is recorded for runtime line ${version[0]}.${version[1]} (${pack.name} ${version.join('.')}).`);
                if (version[0] !== minimum[0] ? version[0] < minimum[0] : version[1] !== minimum[1] ? version[1] < minimum[1] : version[2] < minimum[2])
                    throw new Refusal(`${context}: ${pack.name} ${version.join('.')} is below the patched minimum ${minimum.join('.')}.`);
                resolved.push(`${pack.name} ${version.join('.')}`);
            }
        }
    } catch (error) {
        if (error instanceof Refusal) throw error;
        throw new Refusal(`${context}: restore assets could not be evaluated (${error.message}).`);
    }
    return resolved;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    const args = process.argv.slice(2);
    const option = key => { const at = args.indexOf(key); return at >= 0 ? args[at + 1] : undefined; };
    const [assetsPath, name, runtimeIdentifier] = [option('--assets'), option('--name'), option('--rid')];
    if (!assetsPath || !name || !runtimeIdentifier) {
        console.error('Usage: node scripts/runtime-pack-gate.mjs --assets <project.assets.json> --name <host> --rid <rid>');
        process.exit(2);
    }
    try {
        const resolved = assertRuntimePacks({ assetsPath: path.resolve(assetsPath), name, runtimeIdentifier });
        console.log(`Runtime packs for ${name} (${runtimeIdentifier}): ${resolved.join(', ')}`);
    } catch (error) {
        console.error(error.message);
        process.exit(1);
    }
}
