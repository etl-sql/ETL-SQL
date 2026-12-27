const fs = require('fs');
const os = require('os');
const path = require('path');

const repoRoot = path.resolve(__dirname, '..');
const defaultOutput = path.join(repoRoot, 'THIRD-PARTY-INVENTORY.md');

const args = process.argv.slice(2);
const checkOnly = args.includes('--check');
const outputArgIndex = args.indexOf('--output');
const outputPath = outputArgIndex >= 0 && args[outputArgIndex + 1]
  ? path.resolve(repoRoot, args[outputArgIndex + 1])
  : defaultOutput;

const bundledAssets = [
  {
    component: 'Tabulator',
    files: 'src/ETL-SQL.ReportRuntime/Resources/Shared/tabulator.min.js; src/ETL-SQL.ReportRuntime/Resources/Shared/tabulator.min.css',
    license: 'MIT',
    project: 'https://tabulator.info/'
  },
  ...readCodeMirrorLockAssets()
];

// Every tool pinned in .config/dotnet-tools.json needs a reviewed license here (AGENTS.md section 11).
// An unknown tool fails generation instead of being inventoried without a license.
const dotnetToolLicenses = {
  'dotnet-reportgenerator-globaltool': { component: 'ReportGenerator', license: 'Apache-2.0', project: 'https://github.com/danielpalme/ReportGenerator' },
  'slopwatch.cmd': { component: 'Slopwatch', license: 'Apache-2.0', project: 'https://github.com/Aaronontheweb/dotnet-slopwatch' }
};

function readDotnetTools() {
  const manifestPath = path.join(repoRoot, '.config', 'dotnet-tools.json');
  if (!fs.existsSync(manifestPath)) return [];
  const tools = JSON.parse(fs.readFileSync(manifestPath, 'utf8')).tools || {};
  return Object.keys(tools).sort().map(id => {
    const known = dotnetToolLicenses[id];
    if (!known) {
      throw new Error(`.config/dotnet-tools.json pins '${id}', which has no reviewed license in scripts/generate-third-party-inventory.js.`);
    }
    return { ...known, version: tools[id].version };
  });
}

function readCodeMirrorLockAssets() {
  const bundleFile = 'src/ETL-SQL.ReportRuntime/Resources/Shared/designer/codemirror/codemirror-bundle.min.js';
  const manifestFiles = 'scripts/codemirror/package.json; scripts/codemirror/package-lock.json';
  const metadata = {
    '@codemirror/state': { component: 'CodeMirror @codemirror/state', files: bundleFile, project: 'https://codemirror.net/' },
    '@codemirror/view': { component: 'CodeMirror @codemirror/view', files: bundleFile, project: 'https://codemirror.net/' },
    '@codemirror/commands': { component: 'CodeMirror @codemirror/commands', files: bundleFile, project: 'https://codemirror.net/' },
    '@codemirror/language': { component: 'CodeMirror @codemirror/language', files: bundleFile, project: 'https://codemirror.net/' },
    '@codemirror/search': { component: 'CodeMirror @codemirror/search', files: bundleFile, project: 'https://codemirror.net/' },
    '@codemirror/autocomplete': { component: 'CodeMirror @codemirror/autocomplete', files: bundleFile, project: 'https://codemirror.net/' },
    '@codemirror/lint': { component: 'CodeMirror @codemirror/lint', files: bundleFile, project: 'https://codemirror.net/' },
    '@lezer/highlight': { component: 'Lezer @lezer/highlight', files: bundleFile, project: 'https://lezer.codemirror.net/' },
    'esbuild': { component: 'esbuild', files: manifestFiles, project: 'https://esbuild.github.io/' }
  };
  const lockPath = path.join(repoRoot, 'scripts', 'codemirror', 'package-lock.json');
  const lock = JSON.parse(fs.readFileSync(lockPath, 'utf8'));
  return Object.keys(lock.packages[''].dependencies || {})
    .filter(name => metadata[name])
    .map(name => {
      const pkg = lock.packages[`node_modules/${name}`];
      const meta = metadata[name];
      if (!pkg?.version) throw new Error(`Missing ${name} in CodeMirror package-lock.json`);
      if (typeof pkg.license !== 'string' || !pkg.license) throw new Error(`Missing locked license for ${name} in CodeMirror package-lock.json.`);
      return {
        component: `${meta.component} ${pkg.version}`,
        files: meta.files,
        license: pkg.license,
        project: meta.project
      };
    });
}

function readText(filePath) {
  return fs.readFileSync(filePath, 'utf8');
}

function writeText(filePath, text) {
  fs.writeFileSync(filePath, text, 'utf8');
}

function walk(dir, predicate, output = []) {
  if (!fs.existsSync(dir)) return output;
  let entries;
  try { entries = fs.readdirSync(dir, { withFileTypes: true }); }
  catch (error) { if (error?.code === 'EACCES' || error?.code === 'EPERM') return output; throw error; }
  for (const entry of entries) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (entry.name === 'bin'
        || entry.name === 'obj'
        || entry.name === 'node_modules'
        || entry.name === '.git'
        || entry.name === '.worktrees'
        || entry.name === '.vscode-test'
        // Claude Code checks out git worktrees under .claude/worktrees; scanning them
        // duplicates every project reference under a second, non-canonical path.
        || entry.name === '.claude') continue;
      walk(full, predicate, output);
    } else if (predicate(full)) {
      output.push(full);
    }
  }
  return output;
}

function xmlAttr(tag, name) {
  const match = tag.match(new RegExp(`${name}\\s*=\\s*"([^"]+)"`, 'i'));
  return match ? match[1] : '';
}

function parseDirectoryPackageVersions() {
  const file = path.join(repoRoot, 'Directory.Packages.props');
  const versions = new Map();
  if (!fs.existsSync(file)) return versions;

  const text = readText(file);
  const properties = parseMsBuildProperties(text);
  for (const match of text.matchAll(/<PackageVersion\b[^>]*>/gi)) {
    const tag = match[0];
    const name = xmlAttr(tag, 'Include');
    const version = resolveMsBuildProperties(xmlAttr(tag, 'Version'), properties);
    if (name) versions.set(name.toLowerCase(), version);
  }
  return versions;
}

function parseMsBuildProperties(text) {
  const properties = new Map();
  for (const match of text.matchAll(/<([A-Za-z_][A-Za-z0-9_.-]*)>([^<]+)<\/\1>/g)) {
    const name = match[1];
    if (name === 'PackageVersion' || name === 'PropertyGroup' || name === 'ItemGroup') continue;
    properties.set(name, match[2].trim());
  }
  return properties;
}

function resolveMsBuildProperties(value, properties) {
  if (!value) return value;
  return value.replace(/\$\(([^)]+)\)/g, (_, name) => properties.get(name) || `$(${name})`);
}

function classifyProject(filePath) {
  const rel = path.relative(repoRoot, filePath).replace(/\\/g, '/');
  if (rel.startsWith('tests/')) return 'test';
  if (rel.includes('.Benchmarks') || rel.startsWith('review/') || rel.startsWith('tools/')) return 'development';
  return 'runtime';
}

function parsePackageReferences() {
  const centralVersions = parseDirectoryPackageVersions();
  // Build/evidence trees can contain copied projects; inventory the source owners only.
  const projects = ['review', 'src', 'tests', 'tools'].flatMap(dir =>
    walk(path.join(repoRoot, dir), file => file.endsWith('.csproj')));
  const packages = new Map();

  for (const project of projects) {
    const text = readText(project);
    const relProject = path.relative(repoRoot, project).replace(/\\/g, '/');
    for (const match of text.matchAll(/<PackageReference\b[^>]*>/gi)) {
      const tag = match[0];
      const name = xmlAttr(tag, 'Include') || xmlAttr(tag, 'Update');
      if (!name) continue;

      const key = name.toLowerCase();
      const existing = packages.get(key) || {
        name,
        version: '',
        license: '',
        licenseType: '',
        projectUrl: '',
        licenseUrl: '',
        usage: new Set(),
        projects: []
      };

      existing.version = xmlAttr(tag, 'Version') || centralVersions.get(key) || existing.version;
      existing.usage.add(classifyProject(project));
      existing.projects.push(relProject);
      packages.set(key, existing);
    }
  }

  for (const pkg of packages.values()) {
    Object.assign(pkg, readNuGetMetadata(pkg.name, pkg.version));
  }

  return [...packages.values()].sort((a, b) => a.name.localeCompare(b.name));
}

function readNuGetMetadata(packageName, desiredVersion) {
  const cache = process.env.NUGET_PACKAGES || path.join(os.homedir(), '.nuget', 'packages');
  if (!path.isAbsolute(cache)) throw new Error('NUGET_PACKAGES must be an absolute path for inventory generation.');
  const packageDir = path.join(cache, packageName.toLowerCase());
  if (!fs.existsSync(packageDir)) return {};
  if (!desiredVersion || desiredVersion.includes('$(')) return {};
  // Another restored version cannot certify the version selected by these projects.
  const versionDir = path.join(packageDir, desiredVersion.toLowerCase());
  if (!fs.existsSync(versionDir)) return {};
  const nuspec = fs.readdirSync(versionDir).find(name => name.endsWith('.nuspec'));
  if (!nuspec) return {};

  const text = readText(path.join(versionDir, nuspec));
  const actualVersion = extractXmlText(text, 'version');
  if (actualVersion.toLowerCase() !== desiredVersion.toLowerCase())
    throw new Error(`NuGet metadata version mismatch for ${packageName}: expected ${desiredVersion}, found ${actualVersion}.`);
  return {
    version: desiredVersion,
    license: extractLicense(text),
    licenseType: extractXmlAttrFromElement(text, 'license', 'type'),
    projectUrl: extractXmlText(text, 'projectUrl'),
    licenseUrl: extractXmlText(text, 'licenseUrl')
  };
}

function extractXmlText(text, element) {
  const match = text.match(new RegExp(`<${element}[^>]*>([\\s\\S]*?)<\\/${element}>`, 'i'));
  return match ? decodeXml(match[1].trim()) : '';
}

function extractXmlAttrFromElement(text, element, attr) {
  const match = text.match(new RegExp(`<${element}\\b([^>]*)>`, 'i'));
  return match ? xmlAttr(match[1], attr) : '';
}

function extractLicense(text) {
  const license = extractXmlText(text, 'license');
  if (license) return license;
  return extractXmlText(text, 'licenseUrl');
}

function decodeXml(value) {
  // Decode &amp; LAST so an already-escaped entity such as "&amp;lt;" decodes to the
  // literal "&lt;" rather than being double-decoded into "<".
  return value
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&');
}

function parseNpmPackages() {
  const packageJsonFiles = [
    'src/etl-sql-vscode/package.json',
    'src/etl-sql-vscode/ui/package.json',
    // The browser type gate's pinned toolchain. Same TypeScript the extension uses, declared
    // separately because it is installed at a different place and could drift from it.
    'scripts/typecheck/package.json',
    'scripts/lint/package.json',
    'scripts/vsix/package.json'
  ].map(file => path.join(repoRoot, file)).filter(fs.existsSync);

  const packages = new Map();
  for (const file of packageJsonFiles) {
    const rel = path.relative(repoRoot, file).replace(/\\/g, '/');
    const json = JSON.parse(readText(file));
    const lockPath = path.join(path.dirname(file), 'package-lock.json');
    const lock = JSON.parse(readText(lockPath));
    addNpmDeps(packages, json.dependencies || {}, 'runtime', rel, lock);
    addNpmDeps(packages, json.devDependencies || {}, 'development', rel, lock);
  }

  for (const pkg of packages.values()) {
    pkg.license = [...pkg.licenses].sort().join('; ');
    pkg.projectUrl = `https://www.npmjs.com/package/${pkg.name}`;
  }

  return [...packages.values()].sort((a, b) => a.name.localeCompare(b.name));
}

function addNpmDeps(packages, deps, usage, source, lock) {
  for (const [name, version] of Object.entries(deps)) {
    const locked = lock.packages?.[`node_modules/${name}`];
    // This is ETL-SQL code, not Microsoft's proprietary package with the same import name.
    // Keep the exclusion exact so a new local dependency cannot hide from the license inventory.
    if (source === 'scripts/vsix/package.json' && name === '@vscode/vsce-sign' &&
        version === 'file:./unsigned-signing' && locked?.link === true && locked.resolved === 'unsigned-signing') {
      const replacement = lock.packages?.['unsigned-signing'];
      if (replacement?.name !== name || replacement.license !== 'Apache-2.0')
        throw new Error('Invalid repository-owned VSIX signing replacement in the lockfile.');
      continue;
    }
    if (typeof locked?.license !== 'string' || !locked.license) {
      throw new Error(`Missing locked license for ${name} in ${source.replace('package.json', 'package-lock.json')}.`);
    }
    const existing = packages.get(name) || {
      name,
      versions: new Set(),
      licenses: new Set(),
      license: '',
      projectUrl: '',
      usage: new Set(),
      sources: []
    };
    existing.versions.add(version);
    existing.licenses.add(locked.license);
    existing.usage.add(usage);
    existing.sources.push(source);
    packages.set(name, existing);
  }
}

function usageText(set) {
  const order = ['runtime', 'development', 'test'];
  return order.filter(value => set.has(value)).join(', ');
}

function md(value) {
  const text = value == null || value === '' ? 'TBD' : String(value);
  // Escape the backslash escape character together with the pipe so a value containing
  // a literal backslash cannot defeat the table-cell escaping.
  return text.replace(/([\\|])/g, '\\$1').replace(/\r?\n/g, ' ');
}

function render() {
  const slt = require('./slt-provenance.js').validate(repoRoot);
  const nuget = parsePackageReferences();
  const npm = parseNpmPackages();
  return `# Third-Party Dependency Inventory

Generated by \`node scripts/generate-third-party-inventory.js\`.

This file is an inventory aid for release review. Use it to update
\`THIRD-PARTY-NOTICES.md\`, installer notices, container notices, and product
About screens. It is not legal advice.

## Build and Test Tools

| Component | Version | License | Project |
| --- | --- | --- | --- |
${[
  `| actionlint | ${JSON.parse(readText(path.join(repoRoot, "scripts/actionlint-lock.json"))).version} | MIT | https://github.com/rhysd/actionlint |`,
  ...readDotnetTools().map(tool => `| ${md(tool.component)} | ${md(tool.version)} | ${md(tool.license)} | ${md(tool.project)} |`)
].join('\n')}

Development tools only; none is redistributed with the application. actionlint is downloaded for
workflow validation with archive checksums pinned in scripts/actionlint-lock.json. The .NET tools are
pinned in .config/dotnet-tools.json and restored with \`dotnet tool restore\`.

## Bundled Browser Assets

| Component | Files | License | Project |
| :--- | :--- | :--- | :--- |
${bundledAssets.map(asset => `| ${md(asset.component)} | ${md(asset.files)} | ${md(asset.license)} | ${md(asset.project)} |`).join('\n')}

## Direct NuGet Packages

| Package | Version | Usage | License | License type | Project URL | Referenced by |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
${nuget.map(pkg => `| ${md(pkg.name)} | ${md(pkg.version)} | ${md(usageText(pkg.usage))} | ${md(pkg.license)} | ${md(pkg.licenseType)} | ${md(pkg.projectUrl || pkg.licenseUrl)} | ${md(pkg.projects.join('; '))} |`).join('\n')}

## Direct npm Packages

| Package | Version ranges | Usage | License | Project URL | Source manifests |
| :--- | :--- | :--- | :--- | :--- | :--- |
${npm.map(pkg => `| ${md(pkg.name)} | ${md([...pkg.versions].join('; '))} | ${md(usageText(pkg.usage))} | ${md(pkg.license)} | ${md(pkg.projectUrl)} | ${md(pkg.sources.join('; '))} |`).join('\n')}

## SQL logic test sources

Test data only. None of it is part of a release. The file hashes are in the last column.

| Project | License | Revision | Files | Changed by us | Source and hash of each file |
| :--- | :--- | :--- | ---: | ---: | :--- |
${slt.map(source => `| [${source.name}](${source.origin}) | ${[source.license, ...(source.licenseFiles ?? []).map((file, i) => `[text${i ? ' ' + (i + 1) : ''}](tests/slt_data/upstream/${file})`)].join(', ')} | [${source.revision.slice(0, 12)}](${source.mirror}/tree/${source.revision}) | ${source.files.length} | ${source.files.filter(f => f.adaptation).length} | [${source.manifest}](tests/slt_data/upstream/${source.manifest}) |`).join('\n')}

## Review Notes

- Treat packages with \`TBD\`, \`package license file\`, or license-file names as requiring manual review.
- Confirm whether test/development-only dependencies are redistributed in the artifact being shipped.
- Preserve license banners in bundled JavaScript and CSS files.
- Re-run this script after dependency upgrades and before publishing release artifacts.
`;
}

const output = render();

if (checkOnly) {
  if (!fs.existsSync(outputPath)) {
    console.error(`${path.relative(repoRoot, outputPath)} does not exist. Run the generator first.`);
    process.exit(1);
  }
  const current = readText(outputPath).replace(/\r\n/g, '\n');
  if (current !== output) {
    console.error(`${path.relative(repoRoot, outputPath)} is out of date. Run: node scripts/generate-third-party-inventory.js`);
    process.exit(1);
  }
  console.log(`${path.relative(repoRoot, outputPath)} is up to date.`);
} else {
  writeText(outputPath, output);
  console.log(`Wrote ${path.relative(repoRoot, outputPath)}`);
}
