import { test, describe } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { TOKEN_RE, parseBase, checkDestination } from '../src/destination.js';
import { isInside, normaliseWindowsInput } from '../src/paths.js';
import { parseArgs } from '../src/args.js';
import { MAX_STAGE_BYTES } from '../src/files.js';
import { redact } from '../src/refusal.js';
import { contentTypeFor } from '../src/stager.js';

const here = path.dirname(fileURLToPath(import.meta.url));

describe('token shape', () => {
  test('accepts every token the server could mint (32 random bytes, base64url)', () => {
    for (let i = 0; i < 2000; i++) {
      const t = crypto.randomBytes(32).toString('base64url');
      assert.match(t, TOKEN_RE);
    }
  });

  test('matches how UploadTicketService encodes tokens', () => {
    // Guard against the server changing its encoding without this being updated.
    const cs = path.resolve(here, '../../../src/OutPost2.Infrastructure/Files/UploadTicketService.cs');
    if (!fs.existsSync(cs)) return;
    const src = fs.readFileSync(cs, 'utf8');
    assert.match(src, /Base64Url\(RandomNumberGenerator\.GetBytes\(32\)\)/);
    assert.match(src, /TrimEnd\('='\)\.Replace\('\+', '-'\)\.Replace\('\/', '_'\)/);
  });
});

describe('size limit', () => {
  test('is the server\'s MaxStageBytes', () => {
    const cs = path.resolve(here, '../../../src/OutPost2.Web/Mcp/FileAndJobTools.cs');
    if (!fs.existsSync(cs)) return;
    const m = fs.readFileSync(cs, 'utf8').match(/MaxStageBytes\s*=\s*(\d+)L?\s*\*\s*1024\s*\*\s*1024\s*;/);
    assert.ok(m, 'could not find MaxStageBytes in FileAndJobTools.cs');
    assert.equal(MAX_STAGE_BYTES, Number(m[1]) * 1024 * 1024);
  });
});

describe('destination', () => {
  const base = parseBase('https://Outpost.Example.Test/');
  const tok = crypto.randomBytes(32).toString('base64url');

  test('rebuilds the URL from config and the token only', () => {
    const d = checkDestination(`https://outpost.example.test/files/stage/${tok}`, base);
    assert.equal(d.url, `https://outpost.example.test/files/stage/${tok}`);
    assert.equal(d.token, tok);
  });

  test('treats the default port and host case as the same host', () => {
    assert.equal(checkDestination(`https://OUTPOST.example.test:443/files/stage/${tok}`, base).token, tok);
  });

  test('normalises dot segments before checking, and sends the normalised path', () => {
    const d = checkDestination(`https://outpost.example.test/x/../files/stage/${tok}`, base);
    assert.equal(d.url, `https://outpost.example.test/files/stage/${tok}`);
  });

  test('reads a backslash as a slash, as browsers do, so it cannot smuggle a host', () => {
    assert.throws(() => checkDestination(`https://outpost.example.test\\@attacker.example.net/files/stage/${tok}`, base), /staging link/);
  });

  test('refuses userinfo tricks that put another host after the @', () => {
    assert.throws(() => checkDestination(`https://outpost.example.test@attacker.example.net/files/stage/${tok}`, base), /user name or password|points at/);
  });
});

describe('containment', () => {
  test('is strict about the separator', () => {
    assert.equal(isInside('C:\\shots\\a.png', 'C:\\shots', 'win32'), true);
    assert.equal(isInside('C:\\shots-private\\a.png', 'C:\\shots', 'win32'), false);
    assert.equal(isInside('C:\\shots', 'C:\\shots', 'win32'), false);
    assert.equal(isInside('/Users/x/shots/a.png', '/Users/x/shots', 'darwin'), true);
    assert.equal(isInside('/Users/x/shotsx/a.png', '/Users/x/shots', 'darwin'), false);
  });

  test('folds case on Windows only', () => {
    assert.equal(isInside('c:\\SHOTS\\a.png', 'C:\\shots', 'win32'), true);
    assert.equal(isInside('/users/x/shots/a.png', '/Users/x/shots', 'darwin'), false);
  });

  test('handles a drive root and a UNC share as the folder', () => {
    assert.equal(isInside('D:\\a.png', 'D:\\', 'win32'), true);
    assert.equal(isInside('\\\\nas\\share\\shots\\a.png', '\\\\nas\\share\\shots', 'win32'), true);
    assert.equal(isInside('\\\\nas\\share\\other\\a.png', '\\\\nas\\share\\shots', 'win32'), false);
  });

  test('rewrites the \\\\?\\ forms and refuses device namespaces', () => {
    assert.equal(normaliseWindowsInput('\\\\?\\C:\\shots\\a.png'), 'C:\\shots\\a.png');
    assert.equal(normaliseWindowsInput('\\\\?\\UNC\\nas\\share\\a.png'), '\\\\nas\\share\\a.png');
    assert.equal(normaliseWindowsInput('//nas/share/a.png'), '\\\\nas\\share\\a.png');
    assert.throws(() => normaliseWindowsInput('\\\\.\\COM1'), /device path/);
    assert.throws(() => normaliseWindowsInput('\\??\\C:\\x'), /device path/);
    assert.throws(() => normaliseWindowsInput('\\\\?\\Volume{0000}\\x'), /device path/);
    assert.throws(() => normaliseWindowsInput('C:\\a.png:Zone.Identifier'), /colon/);
  });
});

describe('args', () => {
  test('reads the base URL and every folder after --', () => {
    assert.deepEqual(parseArgs(['--base-url', 'https://h', '--', 'C:\\a', '/b', '--weird']), {
      baseUrl: 'https://h',
      allowedDirs: ['C:\\a', '/b', '--weird'],
    });
  });

  test('copes with no folders and an empty base URL', () => {
    assert.deepEqual(parseArgs(['--base-url', '', '--']), { baseUrl: '', allowedDirs: [] });
  });
});

describe('redact', () => {
  test('removes the token and any URL', () => {
    const tok = crypto.randomBytes(32).toString('base64url');
    const out = redact(`failed at https://h/files/stage/${tok} (${tok})`, tok);
    assert.ok(!out.includes(tok));
    assert.doesNotMatch(out, /https:/);
  });
});

test('content types come from the extension', () => {
  assert.equal(contentTypeFor('a.PNG'), 'image/png');
  assert.equal(contentTypeFor('noext'), 'application/octet-stream');
});
