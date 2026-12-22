// Restore, verify, then publish self-contained tools (#201). Used by scripts/package-vsix.mjs build mode.
//
// Restore selects the embedded runtime packs and `dotnet publish --no-restore` consumes exactly those. One
// property list feeds both commands and one --artifacts-path feeds both, so the packs verified after restore
// are the packs publish embeds. Verification is scripts/runtime-pack-gate.mjs, which evaluates the same policy
// as Assert-ReleaseRuntimePacks in scripts/ReleasePublish.Helpers.ps1.
import path from 'node:path';
import { assertRuntimePacks, restoredAssetsPath } from './runtime-pack-gate.mjs';

export const selfContainedPublishProperties = Object.freeze(['-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishReadyToRun=true']);

const properties = shared => shared
    ? ['-p:SharedVsix=true', '-p:PublishSingleFile=false', '-p:PublishReadyToRun=false']
    : selfContainedPublishProperties;

export const restoreArguments = (project, platform, artifactsPath, shared = false) => ['restore', project, '-r', platform, '-p:Configuration=Release', '-p:SelfContained=true',
    ...properties(shared), '--artifacts-path', artifactsPath, '--disable-build-servers', '--nologo'];

export const publishArguments = (project, platform, artifactsPath, output, shared = false) => ['publish', project, '-c', 'Release', '-r', platform, '--self-contained', 'true',
    ...properties(shared), '--no-restore', '--artifacts-path', artifactsPath, '-o', output, '--disable-build-servers', '--nologo'];

/**
 * Restores every tool and refuses vulnerable, missing or unrecognized runtime packs before publishing any.
 * The restore record is <artifactsPath>/obj/<project>/project.assets.json. A failed restore throws before the
 * record is read, so an older record is never consulted.
 */
export async function publishVerifiedTools({ run, root, tools, platform, artifactsPath, outputs, shared = false }) {
    const projectFile = project => path.join(root, `src/${project}/${project}.csproj`);
    for (const [name, project] of tools) {
        await run('dotnet', restoreArguments(projectFile(project), platform, artifactsPath, shared), { cwd: root, label: `restore tool ${name}` });
        assertRuntimePacks({ assetsPath: restoredAssetsPath(projectFile(project), artifactsPath), name: project, runtimeIdentifier: platform });
    }
    for (const [name, project] of tools)
        await run('dotnet', publishArguments(projectFile(project), platform, artifactsPath, outputs.get(name), shared), { cwd: root, label: `publish ${name}` });
}
