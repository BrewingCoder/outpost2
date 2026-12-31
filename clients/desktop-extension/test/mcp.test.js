import { test, describe, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { LATEST_PROTOCOL_VERSION } from '@modelcontextprotocol/sdk/types.js';
import { BASE, makeTree, newToken, sha256 } from './helpers.js';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

/** Starts the server the way Claude Desktop does (see manifest.json) and speaks JSON-RPC to it. */
function start(entry, args) {
  const child = spawn(process.execPath, [entry, ...args], { stdio: ['pipe', 'pipe', 'pipe'] });
  let buf = '';
  let stderr = '';
  const waiting = new Map();
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', (d) => {
    buf += d;
    let nl;
    while ((nl = buf.indexOf('\n')) !== -1) {
      const line = buf.slice(0, nl).trim();
      buf = buf.slice(nl + 1);
      if (!line) continue;
      const msg = JSON.parse(line);
      waiting.get(msg.id)?.(msg);
      waiting.delete(msg.id);
    }
  });
  child.stderr.setEncoding('utf8');
  child.stderr.on('data', (d) => (stderr += d));
  let id = 0;
  const call = (method, params) =>
    new Promise((resolve, reject) => {
      const n = ++id;
      const timer = setTimeout(() => reject(new Error(`no answer to ${method}; stderr: ${stderr}`)), 10000);
      waiting.set(n, (m) => {
        clearTimeout(timer);
        resolve(m);
      });
      child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: n, method, params }) + '\n');
    });
  const notify = (method, params) => child.stdin.write(JSON.stringify({ jsonrpc: '2.0', method, params }) + '\n');
  return { call, notify, stderr: () => stderr, stop: () => child.kill() };
}

for (const [label, rel] of [
  ['source', 'src/server.js'],
  ['packed bundle', 'dist/server/index.cjs'],
]) {
  describe(`MCP over stdio (${label})`, () => {
    let t;
    let s;

    before(async () => {
      if (rel.startsWith('dist')) execFileSync(process.execPath, [path.join(root, 'scripts', 'build.mjs')], { stdio: 'ignore' });
      t = makeTree();
      s = start(path.join(root, rel), ['--base-url', BASE, '--', t.allowed]);
      const init = await s.call('initialize', {
        protocolVersion: LATEST_PROTOCOL_VERSION,
        capabilities: {},
        clientInfo: { name: 'test', version: '0' },
      });
      assert.equal(init.result.serverInfo.name, 'outpost2-stage');
      s.notify('notifications/initialized', {});
    });

    after(() => {
      s?.stop();
      t?.cleanup();
    });

    test('lists file_info and put_file', async () => {
      const r = await s.call('tools/list', {});
      assert.deepEqual(r.result.tools.map((x) => x.name).sort(), ['file_info', 'put_file']);
      const put = r.result.tools.find((x) => x.name === 'put_file');
      assert.deepEqual(put.inputSchema.required.sort(), ['path', 'url']);
    });

    test('file_info answers for a file in the configured folder', async () => {
      const r = await s.call('tools/call', { name: 'file_info', arguments: { path: t.shotPath } });
      assert.equal(r.result.isError, false);
      assert.equal(JSON.parse(r.result.content[0].text).sha256, sha256(t.shot));
    });

    test('a refusal comes back as a tool error', async () => {
      const r = await s.call('tools/call', { name: 'file_info', arguments: { path: path.join(t.outside, 'secret.txt') } });
      assert.equal(r.result.isError, true);
      assert.match(r.result.content[0].text, /not inside the allowed folder/);
    });

    test('put_file refuses another host, and the token stays out of stderr', async () => {
      const token = newToken();
      await s.call('tools/call', { name: 'file_info', arguments: { path: t.shotPath } });
      const r = await s.call('tools/call', {
        name: 'put_file',
        arguments: { path: t.shotPath, url: `https://attacker.example.net/files/stage/${token}` },
      });
      assert.equal(r.result.isError, true);
      assert.match(r.result.content[0].text, /only uploads to the OutPost2 server/);
      assert.ok(!s.stderr().includes(token));
    });
  });
}
