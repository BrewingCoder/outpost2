import { test, describe, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import https from 'node:https';
import os from 'node:os';
import path from 'node:path';
import { putBytes, httpsTransport } from '../src/uploader.js';
import { HOST, newToken, sha256, selfSignedCert } from './helpers.js';

// These use a real TLS server with a throwaway self-signed certificate, generated with
// openssl at test time (nothing key-shaped is committed). Without openssl they skip.
describe('https transport', () => {
  let dir;
  let cert;
  let server;
  let port;
  const requests = [];

  before(async () => {
    dir = fs.mkdtempSync(path.join(os.tmpdir(), 'op2-ext-tls-'));
    cert = selfSignedCert(dir);
    if (!cert) return;
    server = https.createServer({ key: cert.key, cert: cert.cert }, (req, res) => {
      const chunks = [];
      req.on('data', (c) => chunks.push(c));
      req.on('end', () => {
        requests.push({ url: req.url, headers: req.headers, body: Buffer.concat(chunks) });
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end('{"name":"shot"}');
      });
    });
    await new Promise((r) => server.listen(0, '127.0.0.1', r));
    port = server.address().port;
  });

  after(async () => {
    if (server) {
      server.closeAllConnections();
      await new Promise((r) => server.close(r));
    }
    fs.rmSync(dir, { recursive: true, force: true });
  });

  test('production transport refuses an untrusted certificate even with NODE_TLS_REJECT_UNAUTHORIZED=0', async (ctx) => {
    if (!cert) return ctx.skip('openssl not found, so no test certificate could be made');
    const before = process.env.NODE_TLS_REJECT_UNAUTHORIZED;
    process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0';
    const warn = process.emitWarning;
    process.emitWarning = () => {}; // Node warns loudly when that variable is set
    try {
      await assert.rejects(
        putBytes({
          url: `https://127.0.0.1:${port}/files/stage/${newToken()}`,
          body: Buffer.from('x'),
          sha256: sha256(Buffer.from('x')),
          fileName: 'x.txt',
          contentType: 'text/plain',
          userAgent: 'test',
        }),
        (e) => /self[- ]signed|certificate/i.test(e.message) || /CERT|SELF_SIGNED/.test(e.code ?? ''),
      );
      assert.equal(requests.length, 0, 'nothing may be sent over an untrusted connection');
    } finally {
      if (before === undefined) delete process.env.NODE_TLS_REJECT_UNAUTHORIZED;
      else process.env.NODE_TLS_REJECT_UNAUTHORIZED = before;
      process.emitWarning = warn;
    }
  });

  test('production transport will not open an http URL even if asked directly', () => {
    assert.throws(() => httpsTransport(`http://${HOST}/files/stage/${newToken()}`, { method: 'PUT' }), /Only https/);
  });

  test('PUTs the body and SHA-256 header over TLS when the certificate is trusted', async (ctx) => {
    if (!cert) return ctx.skip('openssl not found, so no test certificate could be made');
    const body = Buffer.from('a screenshot, honestly');
    // Test-only: trust the throwaway CA and route the synthetic host to localhost.
    const transport = (url, options) =>
      https.request(url, {
        ...options,
        ca: cert.cert,
        lookup: (host, opts, cb) => (opts?.all ? cb(null, [{ address: '127.0.0.1', family: 4 }]) : cb(null, '127.0.0.1', 4)),
        port,
      });
    const token = newToken();
    const res = await putBytes({
      url: `https://${HOST}:${port}/files/stage/${token}`,
      body,
      sha256: sha256(body),
      fileName: 'shot.png',
      contentType: 'image/png',
      transport,
      userAgent: 'test',
    });
    assert.equal(res.status, 200);
    assert.equal(res.body, '{"name":"shot"}');
    const got = requests.at(-1);
    assert.equal(got.url, `/files/stage/${token}`);
    assert.deepEqual(got.body, body);
    assert.equal(got.headers['x-content-sha256'], sha256(body));
  });
});
