import path from 'node:path';
import { Refusal, redact, redactToken } from './refusal.js';
import { parseBase, checkDestination } from './destination.js';
import { resolveRoots, resolveInside } from './paths.js';
import { MAX_STAGE_BYTES, openChecked, hashHandle, readExact, sha256 } from './files.js';
import { putBytes, httpsTransport } from './uploader.js';

export const VERSION = '0.1.0';
const USER_AGENT = `outpost2-desktop-extension/${VERSION}`;

const TYPES = {
  '.png': 'image/png',
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.gif': 'image/gif',
  '.webp': 'image/webp',
  '.bmp': 'image/bmp',
  '.heic': 'image/heic',
  '.svg': 'image/svg+xml',
  '.pdf': 'application/pdf',
  '.txt': 'text/plain',
  '.md': 'text/markdown',
  '.csv': 'text/csv',
  '.json': 'application/json',
  '.xml': 'application/xml',
  '.html': 'text/html',
  '.zip': 'application/zip',
  '.docx': 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
  '.xlsx': 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
  '.pptx': 'application/vnd.openxmlformats-officedocument.presentationml.presentation',
  '.mp4': 'video/mp4',
  '.mov': 'video/quicktime',
  '.mp3': 'audio/mpeg',
  '.wav': 'audio/wav',
  '.log': 'text/plain',
};

export function contentTypeFor(name) {
  return TYPES[path.extname(name).toLowerCase()] ?? 'application/octet-stream';
}

/**
 * The two tools, independent of MCP so they can be tested directly.
 *
 * Every limit from OP2-308 is enforced here, in code, rather than described to the model
 * and left to it: a prompt-injected model holding "upload any file to any URL" could send
 * the disk anywhere, so the model only ever chooses WHICH file in the allowed folder, and
 * supplies the token. Where it goes is fixed by install config.
 *
 * Results are { ok, text }. `ok` is true for a file_info that worked and for a put_file
 * that OutPost2 answered with a 2xx — never otherwise.
 *
 * @param {object} o
 * @param {string} o.baseUrl        OutPost2 base URL, from install config
 * @param {string[]} o.allowedDirs  folders it may read, from install config
 * @param {number} [o.maxBytes]     size limit; tests lower it, production uses the server's
 * @param {Function} [o.transport]  request function; production is https-only. Tests only.
 * @param {Function} [o.log]        log sink (stderr in production). Never given a token.
 */
export function createStager({ baseUrl, allowedDirs, maxBytes = MAX_STAGE_BYTES, transport = httpsTransport, log = () => {} }) {
  // What file_info reported, by resolved path. put_file sends only a file that still
  // matches, so "the file the user agreed to" is the file that goes.
  const seen = new Map();

  async function fileInfo(p) {
    try {
      const roots = await resolveRoots(allowedDirs);
      const { real, key } = await resolveInside(p, roots);
      const { handle, size, mtimeMs } = await openChecked(real, maxBytes);
      let digest;
      try {
        digest = await hashHandle(handle);
      } finally {
        await handle.close().catch(() => {});
      }
      if (digest.bytes !== size) {
        throw new Refusal('Refused: the file changed size while it was being read. Try again once it has finished being written.');
      }

      const name = path.basename(real);
      seen.set(key, { size, sha256: digest.sha256, mtimeMs });
      log(`file_info: ${size} bytes, sha256 ${digest.sha256.slice(0, 12)}…`);

      return {
        ok: true,
        text: JSON.stringify({ name, path: real, sizeBytes: size, sha256: digest.sha256 }, null, 2),
      };
    } catch (e) {
      return failure('file_info', e);
    }
  }

  async function putFile(p, url) {
    let token;
    try {
      // The destination first: a link that is not allowed must not cause a file to be read.
      const base = parseBase(baseUrl);
      const dest = checkDestination(url, base);
      token = dest.token;

      const roots = await resolveRoots(allowedDirs);
      const { real, key } = await resolveInside(p, roots);

      const agreed = seen.get(key);
      if (!agreed) {
        throw new Refusal(
          'Refused: call file_info on this file first. put_file only sends a file whose size and ' +
            'SHA-256 were reported by file_info, so what is uploaded is what was described.',
        );
      }

      const { handle, size } = await openChecked(real, maxBytes);
      let body;
      try {
        if (size !== agreed.size) {
          throw changed(`it was ${agreed.size} bytes and is now ${size}`);
        }
        body = await readExact(handle, size);
      } finally {
        await handle.close().catch(() => {});
      }

      const digest = sha256(body);
      if (digest !== agreed.sha256) {
        throw changed('its SHA-256 is different');
      }

      const name = path.basename(real);
      log(`put_file: sending ${size} bytes`);

      let res;
      try {
        res = await putBytes({
          url: dest.url,
          body,
          sha256: digest,
          fileName: name,
          contentType: contentTypeFor(name),
          transport,
          userAgent: USER_AGENT,
        });
      } catch (e) {
        const why = redact(e?.message ?? String(e), token, url);
        log(`put_file: request failed: ${why}`);
        return {
          ok: false,
          text: `NOT uploaded: the request to OutPost2 failed before it answered (${why}). Do not say the file was uploaded.`,
        };
      }

      const response = redact(res.body, token, url) + (res.truncated ? '\n…(response truncated)' : '');
      log(`put_file: OutPost2 answered ${res.status}`);

      if (res.redirected) {
        return {
          ok: false,
          text:
            `NOT uploaded: OutPost2 answered HTTP ${res.status}, a redirect. This extension never follows ` +
            'redirects, so an upload cannot be moved somewhere else. Treat this as a failure; ' +
            'check the base URL in the extension\'s settings is the server\'s real address.\n' +
            `Response body:\n${response}`,
        };
      }

      if (res.status >= 200 && res.status < 300) {
        return {
          ok: true,
          text: `Uploaded: OutPost2 answered HTTP ${res.status}, ${size} bytes, sha256 ${digest}.\nResponse body:\n${response}`,
        };
      }

      return {
        ok: false,
        text:
          `NOT uploaded: OutPost2 answered HTTP ${res.status}. Do not say the file was uploaded or attached.\n` +
          `Response body:\n${response}`,
      };
    } catch (e) {
      return failure('put_file', e, token, url);
    }
  }

  function failure(tool, e, ...secrets) {
    if (e instanceof Refusal) {
      return { ok: false, text: redactToken(e.message, ...secrets) };
    }
    const why = redact(e?.message ?? String(e), ...secrets);
    log(`${tool}: unexpected error: ${why}`);
    return { ok: false, text: `${tool} failed: ${why}` };
  }

  return { fileInfo, putFile };
}

function changed(detail) {
  return new Refusal(
    `Refused: the file has changed since file_info described it (${detail}), so it was not sent. ` +
      'Call file_info again, and stage_file again if the size is different.',
  );
}
