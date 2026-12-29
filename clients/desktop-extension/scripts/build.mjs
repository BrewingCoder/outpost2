// Bundles the server and its runtime dependencies (the MCP SDK and what it imports) into
// a single CommonJS file, so the .mcpb carries no node_modules and runs on whatever Node
// Claude Desktop ships. The licences of everything bundled are collected next to it.
import { build } from 'esbuild';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const outDir = path.join(root, 'dist', 'server');

const result = await build({
  entryPoints: [path.join(root, 'src', 'server.js')],
  outfile: path.join(outDir, 'index.cjs'),
  bundle: true,
  platform: 'node',
  format: 'cjs',
  target: 'node18',
  legalComments: 'none',
  metafile: true,
  logLevel: 'warning',
});

// One entry per bundled package, found from the files esbuild actually pulled in.
const packages = new Map();
for (const input of Object.keys(result.metafile.inputs)) {
  const m = input.replace(/\\/g, '/').match(/^(.*node_modules\/(?:@[^/]+\/)?[^/]+)\//);
  if (!m) continue;
  const dir = path.join(root, m[1]);
  if (packages.has(dir)) continue;
  const pkg = JSON.parse(fs.readFileSync(path.join(dir, 'package.json'), 'utf8'));
  const licenceFile = fs.readdirSync(dir).find((f) => /^(licen[cs]e|copying)(\.|$)/i.test(f));
  packages.set(dir, {
    name: pkg.name,
    version: pkg.version,
    license: pkg.license ?? 'see below',
    text: licenceFile ? fs.readFileSync(path.join(dir, licenceFile), 'utf8').trim() : '(no licence file in package)',
  });
}

const notices = [...packages.values()]
  .sort((a, b) => a.name.localeCompare(b.name))
  .map((p) => `${p.name}@${p.version} (${p.license})\n\n${p.text}`)
  .join('\n\n' + '-'.repeat(72) + '\n\n');

fs.writeFileSync(
  path.join(outDir, 'THIRD_PARTY_LICENSES.txt'),
  `Third-party software bundled into server/index.cjs\n\n${notices}\n`,
);

console.log(`built dist/server/index.cjs (${packages.size} bundled packages)`);
