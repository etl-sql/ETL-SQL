import * as fs from 'fs';
import * as path from 'path';

let activeBin: { source: string, directory: string } | undefined;

export function bundledBin(extensionPath: string): string {
    const source = path.join(extensionPath, 'bin');
    return activeBin?.source === source ? activeBin.directory : source;
}

// Keep all split hosts together. Never reuse an earlier session's writable runtime.
export async function prepareSharedBin(extensionPath: string, storageRoot: string): Promise<void> {
    const source = path.join(extensionPath, 'bin');
    if (!fs.existsSync(path.join(source, 'ETL-SQL.runtimeconfig.json'))) {
        return;
    }
    const parent = path.join(storageRoot, 'shared-runtimes');
    await fs.promises.mkdir(parent, { recursive: true, mode: 0o700 });
    // Cleanup must leave other windows alone, even across extension versions.
    for (const entry of await fs.promises.readdir(parent, { withFileTypes: true })) {
        const match = /^runtime-(\d+)-[A-Za-z0-9]{6}$/.exec(entry.name);
        if (!entry.isDirectory() || !match) {
            continue;
        }
        try {
            process.kill(Number(match[1]), 0);
        } catch (error) {
            if ((error as NodeJS.ErrnoException).code === 'ESRCH') {
                await fs.promises.rm(path.join(parent, entry.name), { recursive: true, force: true }).catch(() => undefined);
            }
        }
    }
    const directory = await fs.promises.mkdtemp(path.join(parent, `runtime-${process.pid}-`));
    try {
        await fs.promises.cp(source, directory, {
            recursive: true,
            filter: async file => {
                const stat = await fs.promises.lstat(file);
                if (!stat.isFile() && !stat.isDirectory()) {
                    throw new Error('Unexpected shared runtime entry');
                }
                return true;
            }
        });
        activeBin = { source, directory };
    } catch (error) {
        await fs.promises.rm(directory, { recursive: true, force: true });
        throw error;
    }
}

export async function releaseSharedBin(): Promise<void> {
    const current = activeBin;
    activeBin = undefined;
    if (current) {
        await fs.promises.rm(current.directory, { recursive: true, force: true }).catch(() => {
            // A terminal can outlive the extension. The next activation will retry later.
        });
    }
}

/**
 * Copies a bundled executable to a per-user folder and returns the copy's path, so running it does
 * not lock the extension's own install folder.
 *
 * `storageRoot` must be private to the user (the extension's global storage). The shared temp
 * folder is not: on Linux and macOS anyone can create `/tmp/etl-sql-shadow/<version>` first and
 * plant a binary there that the extension would then run.
 *
 * The copy is reused only when its size and modification time both match the source. Size alone
 * let a stale or planted binary of the same length stand in for the real one.
 */
export function shadowCopyExecutable(
    srcPath: string,
    storageRoot: string,
    version: string,
    log: (message: string) => void = () => { }
): string {
    try {
        // A split apphost must stay beside its runtime and managed dependencies.
        if (fs.existsSync(srcPath.replace(/\.exe$/i, '') + '.runtimeconfig.json')) {
            return srcPath;
        }
        const shadowDir = path.join(storageRoot, 'shadow', version);
        const destPath = path.join(shadowDir, path.basename(srcPath));

        fs.mkdirSync(shadowDir, { recursive: true, mode: 0o700 });

        const srcStats = fs.statSync(srcPath);
        let needsCopy = true;

        if (fs.existsSync(destPath)) {
            const destStats = fs.statSync(destPath);
            if (srcStats.size === destStats.size && Math.trunc(srcStats.mtimeMs) === Math.trunc(destStats.mtimeMs)) {
                needsCopy = false;
            }
        }

        if (needsCopy) {
            log(`[Extension] Shadow copying executable to: ${destPath}`);
            fs.copyFileSync(srcPath, destPath);
            // Carry the source time across so the next activation can recognise an up-to-date copy.
            fs.utimesSync(destPath, srcStats.atime, srcStats.mtime);
            if (process.platform !== 'win32') {
                fs.chmodSync(destPath, 0o700);
            }
        }

        return destPath;
    } catch (err: unknown) {
        const message = err instanceof Error ? err.message : String(err);
        log(`[Extension] Failed to shadow copy executable: ${message}. Using source path.`);
        return srcPath;
    }
}

/** Removes shadow copies left by other extension versions. Best effort. */
export async function cleanupShadowDirectory(storageRoot: string, currentVersion: string, log: (message: string) => void = () => { }): Promise<void> {
    try {
        const parentDir = path.join(storageRoot, 'shadow');
        if (!fs.existsSync(parentDir)) {
            return;
        }

        const entries = await fs.promises.readdir(parentDir, { withFileTypes: true });
        for (const entry of entries) {
            if (entry.isDirectory() && entry.name !== currentVersion) {
                const oldDir = path.join(parentDir, entry.name);
                log(`[Extension] Cleaning up old shadow directory: ${oldDir}`);
                await fs.promises.rm(oldDir, { recursive: true, force: true });
            }
        }
    } catch {
        // Best-effort cleanup.
    }
}
