// The Node.js release line that builds ETL-SQL. Keep it in step with the `engines` pins in
// scripts/typecheck and scripts/vsix, `node-version` in .github/, and the Dockerfile stages.
export const supportedNodeMajor = 26;

// Every line a published release was built and certified on. Recorded evidence from before the
// move to Node.js 26 (v0.23.x and earlier used Node.js 22) must keep verifying; new builds are held
// to supportedNodeMajor by the workflows and by isSupportedNodeVersion.
const certifiedNodeMajors = [22, supportedNodeMajor];

const major = nodeVersion => /^v(\d+)\.\d+\.\d+$/.exec(nodeVersion ?? '')?.[1];

export const isSupportedNodeVersion = nodeVersion => Number(major(nodeVersion)) === supportedNodeMajor;
export const isCertifiedNodeVersion = nodeVersion => certifiedNodeMajors.includes(Number(major(nodeVersion)));
