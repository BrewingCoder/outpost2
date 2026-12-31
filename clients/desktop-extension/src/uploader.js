import https from 'node:https';

const MAX_RESPONSE_BYTES = 64 * 1024;
const TIMEOUT_MS = 10 * 60 * 1000;
const IDLE_MS = 60 * 1000;

/**
 * The production transport: https.request with certificate checking forced on.
 *
 * rejectUnauthorized is set explicitly, because left unset it is taken from
 * NODE_TLS_REJECT_UNAUTHORIZED and an environment variable must not be able to turn off
 * certificate checking for something that sends files off the machine.
 *
 * https.request never follows redirects; the caller treats a 3xx as a refusal.
 */
export function httpsTransport(url, options) {
  if (new URL(url).protocol !== 'https:') {
    throw new Error('Only https is allowed.');
  }
  return https.request(url, { ...options, rejectUnauthorized: true, minVersion: 'TLSv1.2' });
}

/**
 * Header-safe filename for X-File-Name, or null to leave the header out. Node refuses
 * non-Latin-1 header values outright, and OutPost2 falls back to the staged name.
 */
export function headerFileName(name) {
  return /^[\x20-\x7e]{1,200}$/.test(name) ? name : null;
}

/**
 * PUTs a buffer and returns OutPost2's answer as it came: status, and the body as text.
 * Never decides success itself; that is the caller's job, from the status alone.
 */
export function putBytes({ url, body, sha256, fileName, contentType, transport = httpsTransport, userAgent }) {
  return new Promise((resolve, reject) => {
    const headers = {
      'Content-Type': contentType,
      'Content-Length': String(body.length),
      // Lets OutPost2 check it received exactly these bytes. Optional on the server, so an
      // older server simply ignores it.
      'X-Content-SHA256': sha256,
      'User-Agent': userAgent,
    };
    const fn = headerFileName(fileName);
    if (fn) headers['X-File-Name'] = fn;

    let req;
    try {
      req = transport(url, { method: 'PUT', headers, timeout: IDLE_MS });
    } catch (e) {
      reject(e);
      return;
    }

    const overall = setTimeout(() => req.destroy(new Error('the upload took longer than ten minutes')), TIMEOUT_MS);

    req.on('timeout', () => req.destroy(new Error('the server stopped responding')));
    req.on('error', (e) => {
      clearTimeout(overall);
      reject(e);
    });
    req.on('response', (res) => {
      const chunks = [];
      let size = 0;
      let truncated = false;
      res.on('data', (c) => {
        if (size < MAX_RESPONSE_BYTES) {
          chunks.push(c.subarray(0, MAX_RESPONSE_BYTES - size));
        } else {
          truncated = true;
        }
        size += c.length;
      });
      res.on('end', () => {
        clearTimeout(overall);
        resolve({
          status: res.statusCode ?? 0,
          body: Buffer.concat(chunks).toString('utf8'),
          truncated: truncated || size > MAX_RESPONSE_BYTES,
          redirected: (res.statusCode ?? 0) >= 300 && (res.statusCode ?? 0) < 400,
        });
      });
      res.on('error', (e) => {
        clearTimeout(overall);
        reject(e);
      });
    });

    req.end(body);
  });
}
