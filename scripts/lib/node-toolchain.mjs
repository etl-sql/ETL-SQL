import { readFileSync } from 'node:fs';

// The Node.js release line that builds ETL-SQL, read from .node-version, the only place it is
// stated (RG06). scripts/check-node-version.mjs holds the `engines` pins, workflows and Dockerfile
// stages to it.
export const supportedNodeMajor = Number(readFileSync(new URL('../../.node-version', import.meta.url), 'utf8').trim());
if (!Number.isInteger(supportedNodeMajor) || supportedNodeMajor <= 0)
    throw new Error('.node-version must hold one Node.js major version, for example 26.');

// Every line a published release was built and certified on. Recorded evidence from before the
// move to Node.js 26 (v0.23.x and earlier used Node.js 22) must keep verifying; new builds are held
// to supportedNodeMajor by the workflows and by isSupportedNodeVersion.
const certifiedNodeMajors = [22, supportedNodeMajor];

const major = nodeVersion => /^v(\d+)\.\d+\.\d+$/.exec(nodeVersion ?? '')?.[1];

export const isSupportedNodeVersion = nodeVersion => Number(major(nodeVersion)) === supportedNodeMajor;
export const isCertifiedNodeVersion = nodeVersion => certifiedNodeMajors.includes(Number(major(nodeVersion)));
