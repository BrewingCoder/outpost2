import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';

// Synthetic values only. Nothing here names a real deployment, and the token is random
// per run, shaped like one OutPost2 mints (32 bytes, unpadded base64url).
export const HOST = 'outpost.example.test';
export const BASE = `https://${HOST}`;

export function newToken() {
  return crypto.randomBytes(32).toString('base64url');
}

export function sha256(buf) {
  return crypto.createHash('sha256').update(buf).digest('hex');
}

/**
 * A scratch tree:
 *   allowed/shot.png, allowed/sub/, allowed/empty.txt
 *   allowed-private/secret.txt   (a sibling whose name starts with "allowed")
 *   outside/secret.txt
 */
export function makeTree() {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'op2-ext-')));
  const allowed = path.join(dir, 'allowed');
  const outside = path.join(dir, 'outside');
  const sibling = path.join(dir, 'allowed-private');
  fs.mkdirSync(path.join(allowed, 'sub'), { recursive: true });
  fs.mkdirSync(outside);
  fs.mkdirSync(sibling);

  const shot = crypto.randomBytes(4096);
  fs.writeFileSync(path.join(allowed, 'shot.png'), shot);
  fs.writeFileSync(path.join(allowed, 'empty.txt'), '');
  fs.writeFileSync(path.join(outside, 'secret.txt'), 'not for upload');
  fs.writeFileSync(path.join(sibling, 'secret.txt'), 'not for upload either');

  return {
    dir,
    allowed,
    outside,
    sibling,
    shot,
    shotPath: path.join(allowed, 'shot.png'),
    cleanup: () => fs.rmSync(dir, { recursive: true, force: true }),
  };
}

/**
 * A local HTTP server standing in for OutPost2, and a transport that routes requests for
 * https://outpost.example.test/... to it. The transport is the test-only seam: production
 * uses httpsTransport, which refuses anything but https. Validation of the URL (scheme,
 * host, path, token) happens before the transport is reached, so it is exercised as-is.
 */
export async function fakeOutpost(handler) {
  const requests = [];
  const server = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      const rec = { method: req.method, url: req.url, headers: req.headers, body: Buffer.concat(chunks) };
      requests.push(rec);
      handler(rec, res);
    });
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const { port } = server.address();

  const transport = (url, options) => {
    const u = new URL(url);
    if (u.protocol !== 'https:' || u.host !== HOST) {
      throw new Error(`test transport only routes ${BASE}, got ${u.protocol}//${u.host}`);
    }
    return http.request({ ...options, host: '127.0.0.1', port, path: u.pathname + u.search });
  };

  return {
    requests,
    transport,
    port,
    close: () =>
      new Promise((r) => {
        server.close(r);
        server.closeAllConnections();
      }),
  };
}

/**
 * A throwaway self-signed certificate, made with openssl if it can be found. Returns null
 * when it cannot, and the TLS tests skip — saying why.
 */
export function selfSignedCert(dir) {
  const candidates = ['openssl'];
  if (process.platform === 'win32') {
    candidates.push('C:\\Program Files\\Git\\mingw64\\bin\\openssl.exe', 'C:\\Program Files\\Git\\usr\\bin\\openssl.exe');
  }
  const key = path.join(dir, 'test-key.pem');
  const cert = path.join(dir, 'test-cert.pem');
  for (const bin of candidates) {
    try {
      execFileSync(
        bin,
        [
          'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
          '-keyout', key, '-out', cert,
          '-subj', `/CN=${HOST}`,
          '-addext', `subjectAltName=DNS:${HOST},IP:127.0.0.1`,
        ],
        { stdio: 'ignore' },
      );
      return { key: fs.readFileSync(key), cert: fs.readFileSync(cert) };
    } catch {
      // try the next one
    }
  }
  return null;
}

/** Tries to create a link; returns false when the OS will not let this user do it. */
export function tryLink(fn) {
  try {
    fn();
    return true;
  } catch (e) {
    if (e.code === 'EPERM' || e.code === 'EACCES' || e.code === 'ENOTSUP') return false;
    throw e;
  }
}
