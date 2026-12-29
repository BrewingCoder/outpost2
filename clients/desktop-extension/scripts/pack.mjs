// Produces out/outpost2-stage-<version>.mcpb.
//
//   npm run pack
//   npm run pack -- --base-url https://outpost.example.com
//
// The second form writes that address into the packed manifest as the default for the
// "OutPost2 address" setting, so whoever installs that build only has to pick a folder.
// It goes into the packed copy only: the manifest in the repo never names a deployment.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repoRoot = path.resolve(root, '..', '..');
const stage = path.join(root, 'build', 'mcpb');
const outDir = path.join(root, 'out');

let baseUrl = null;
const argv = process.argv.slice(2);
for (let i = 0; i < argv.length; i++) {
  if (argv[i] === '--base-url') baseUrl = argv[++i];
  else if (argv[i].startsWith('--base-url=')) baseUrl = argv[i].slice('--base-url='.length);
  else {
    console.error(`unknown argument: ${argv[i]}`);
    process.exit(2);
  }
}
if (baseUrl !== null) {
  let u;
  try {
    u = new URL(baseUrl);
  } catch {
    console.error('--base-url is not a URL');
    process.exit(2);
  }
  if (u.protocol !== 'https:' || u.username || u.password || u.search || u.hash) {
    console.error('--base-url must be a plain https:// address');
    process.exit(2);
  }
}

execFileSync(process.execPath, [path.join(root, 'scripts', 'build.mjs')], { stdio: 'inherit' });

fs.rmSync(stage, { recursive: true, force: true });
fs.mkdirSync(path.join(stage, 'server'), { recursive: true });

const manifest = JSON.parse(fs.readFileSync(path.join(root, 'manifest.json'), 'utf8'));
const pkg = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8'));
if (manifest.version !== pkg.version) {
  console.error(`manifest.json version ${manifest.version} does not match package.json ${pkg.version}`);
  process.exit(1);
}
if (baseUrl) manifest.user_config.base_url.default = baseUrl;
fs.writeFileSync(path.join(stage, 'manifest.json'), JSON.stringify(manifest, null, 2) + '\n');

fs.copyFileSync(path.join(root, 'dist', 'server', 'index.cjs'), path.join(stage, 'server', 'index.cjs'));
const legal = path.join(root, 'dist', 'server', 'THIRD_PARTY_LICENSES.txt');
if (fs.existsSync(legal)) fs.copyFileSync(legal, path.join(stage, 'server', 'THIRD_PARTY_LICENSES.txt'));
fs.copyFileSync(path.join(root, 'README.md'), path.join(stage, 'README.md'));
fs.copyFileSync(path.join(repoRoot, 'LICENSE'), path.join(stage, 'LICENSE'));

const mcpb = path.join(root, 'node_modules', '@anthropic-ai', 'mcpb', 'dist', 'cli', 'cli.js');
fs.mkdirSync(outDir, { recursive: true });
const out = path.join(outDir, `${manifest.name}-${manifest.version}.mcpb`);

execFileSync(process.execPath, [mcpb, 'validate', path.join(stage, 'manifest.json')], { stdio: 'inherit' });
execFileSync(process.execPath, [mcpb, 'pack', stage, out], { stdio: 'inherit' });

console.log(`\npacked ${path.relative(root, out)}${baseUrl ? ' (with a default OutPost2 address)' : ''}`);
