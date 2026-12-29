import { test, describe, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import fsp from 'node:fs/promises';
import path from 'node:path';
import { createStager } from '../src/stager.js';
import { compareKey } from '../src/paths.js';
import { BASE, makeTree, sha256, tryLink } from './helpers.js';

const IS_WIN = process.platform === 'win32';

describe('file_info', () => {
  let t;
  let stager;
  const logs = [];

  before(() => {
    t = makeTree();
    stager = createStager({ baseUrl: BASE, allowedDirs: [t.allowed], log: (m) => logs.push(m) });
  });
  after(() => t.cleanup());

  function refused(r, pattern) {
    assert.equal(r.ok, false, `expected a refusal, got: ${r.text}`);
    assert.match(r.text, pattern);
  }

  test('reports name, size and SHA-256 of a file in the folder', async () => {
    const r = await stager.fileInfo(t.shotPath);
    assert.equal(r.ok, true, r.text);
    const info = JSON.parse(r.text);
    assert.equal(info.name, 'shot.png');
    assert.equal(info.sizeBytes, t.shot.length);
    assert.equal(info.sha256, sha256(t.shot));
  });

  test('takes a relative path from the allowed folder', async () => {
    const r = await stager.fileInfo('shot.png');
    assert.equal(r.ok, true, r.text);
    assert.equal(JSON.parse(r.text).sha256, sha256(t.shot));
  });

  test('refuses a relative path that climbs out with ..', async () => {
    refused(await stager.fileInfo(path.join('..', 'outside', 'secret.txt')), /not inside the allowed folder/);
  });

  test('refuses an absolute path that climbs out with ..', async () => {
    refused(await stager.fileInfo(`${t.allowed}${path.sep}..${path.sep}outside${path.sep}secret.txt`), /not inside the allowed folder/);
  });

  test('refuses an absolute path outside the folder', async () => {
    refused(await stager.fileInfo(path.join(t.outside, 'secret.txt')), /not inside the allowed folder/);
  });

  test('answers the same for a missing and an existing file outside the folder', async () => {
    const there = await stager.fileInfo(path.join(t.outside, 'secret.txt'));
    const missing = await stager.fileInfo(path.join(t.outside, 'no-such-file.txt'));
    refused(there, /not inside the allowed folder/);
    refused(missing, /not inside the allowed folder/);
    assert.doesNotMatch(missing.text, /There is no file/);
  });

  test('never hands a network path outside the folders to the filesystem', async () => {
    // realpath on \\host\share opens an SMB connection, which on Windows sends the user's
    // NTLM credentials to that host. The refusal has to come before any filesystem call.
    const touched = [];
    const realpath = fsp.realpath;
    const stat = fsp.stat;
    fsp.realpath = async (p, ...rest) => { touched.push(String(p)); return realpath(p, ...rest); };
    fsp.stat = async (p, ...rest) => { touched.push(String(p)); return stat(p, ...rest); };
    try {
      for (const p of ['\\\\evil.example\\s\\a.png', '//evil.example/s/a.png',
                       '\\\\?\\UNC\\evil.example\\s\\a.png', '\\\\evil.example@SSL\\s\\a.png']) {
        refused(await stager.fileInfo(p), /not inside the allowed folder|not a usable path|device path|colon/);
        refused(await stager.putFile(p, `${BASE}/files/stage/${'A'.repeat(43)}`), /./);
      }
    } finally {
      fsp.realpath = realpath;
      fsp.stat = stat;
    }
    assert.deepEqual(touched.filter((p) => /evil/i.test(p)), []);
  });

  test('refuses a sibling folder whose name merely starts with the allowed one', async () => {
    refused(await stager.fileInfo(path.join(t.sibling, 'secret.txt')), /not inside the allowed folder/);
  });

  test('refuses a symlink inside the folder that points outside it', async (ctx) => {
    const link = path.join(t.allowed, 'link-to-secret.txt');
    if (!tryLink(() => fs.symlinkSync(path.join(t.outside, 'secret.txt'), link, 'file'))) {
      ctx.skip('this OS user may not create symlinks (Windows needs Developer Mode or admin)');
      return;
    }
    refused(await stager.fileInfo(link), /not inside the allowed folder/);
  });

  test('accepts a symlink that stays inside the folder', async (ctx) => {
    const link = path.join(t.allowed, 'sub', 'link-to-shot.png');
    if (!tryLink(() => fs.symlinkSync(t.shotPath, link, 'file'))) {
      ctx.skip('this OS user may not create symlinks (Windows needs Developer Mode or admin)');
      return;
    }
    const r = await stager.fileInfo(link);
    assert.equal(r.ok, true, r.text);
    // Folded: a link's target can come back in a different case from the folder's own path.
    assert.equal(compareKey(JSON.parse(r.text).path), compareKey(t.shotPath));
  });

  test('refuses a path through a junction (Windows) or directory symlink that leads outside', async (ctx) => {
    const link = path.join(t.allowed, 'escape');
    // Junctions need no privilege on Windows; elsewhere a directory symlink is the equivalent.
    if (!tryLink(() => fs.symlinkSync(t.outside, link, IS_WIN ? 'junction' : 'dir'))) {
      ctx.skip('this OS user may not create a junction or directory symlink');
      return;
    }
    refused(await stager.fileInfo(path.join(link, 'secret.txt')), /not inside the allowed folder/);
  });

  test('refuses a hard link to a file outside the folder', async (ctx) => {
    const link = path.join(t.allowed, 'hardlinked.txt');
    const source = path.join(t.outside, 'hard-link-source.txt');
    fs.writeFileSync(source, 'reachable through a second name');
    if (!tryLink(() => fs.linkSync(source, link))) {
      ctx.skip('this file system does not allow hard links here');
      return;
    }
    refused(await stager.fileInfo(link), /more than one name on disk/);
  });

  test('refuses a folder', async () => {
    refused(await stager.fileInfo(path.join(t.allowed, 'sub')), /folder, not a file/);
  });

  test('refuses the allowed folder itself', async () => {
    refused(await stager.fileInfo(t.allowed), /not inside the allowed folder/);
  });

  test('refuses a file that does not exist', async () => {
    refused(await stager.fileInfo(path.join(t.allowed, 'nope.png')), /no file at/);
  });

  test('refuses an empty file', async () => {
    refused(await stager.fileInfo(path.join(t.allowed, 'empty.txt')), /empty/);
  });

  test('refuses a file over the size limit before reading it', async () => {
    const small = createStager({ baseUrl: BASE, allowedDirs: [t.allowed], maxBytes: 100 });
    refused(await small.fileInfo(t.shotPath), /over OutPost2's .* limit .* has not been read/);
  });

  test('refuses everything when no folder is configured', async () => {
    const none = createStager({ baseUrl: BASE, allowedDirs: [] });
    refused(await none.fileInfo(t.shotPath), /No allowed folder is set up/);
  });

  test('refuses everything when the configured folder no longer exists', async () => {
    const gone = createStager({ baseUrl: BASE, allowedDirs: [path.join(t.dir, 'vanished')] });
    refused(await gone.fileInfo(t.shotPath), /No allowed folder is set up/);
  });

  test('ignores an unsubstituted ${user_config...} placeholder rather than treating it as a folder', async () => {
    const ph = createStager({ baseUrl: BASE, allowedDirs: ['${user_config.allowed_directories}'] });
    refused(await ph.fileInfo(t.shotPath), /No allowed folder is set up/);
  });

  test('accepts a file in a second configured folder', async () => {
    const two = createStager({ baseUrl: BASE, allowedDirs: [t.allowed, t.outside] });
    const r = await two.fileInfo(path.join(t.outside, 'secret.txt'));
    assert.equal(r.ok, true, r.text);
  });

  describe('Windows path forms', { skip: !IS_WIN && 'Windows only' }, () => {
    test('matches the folder case-insensitively, and with a lower-case drive letter', async () => {
      const odd = t.shotPath.toUpperCase();
      const r = await stager.fileInfo(odd[0].toLowerCase() + odd.slice(1));
      assert.equal(r.ok, true, r.text);
    });

    test('accepts the \\\\?\\ long-path form of an allowed file', async () => {
      const r = await stager.fileInfo(`\\\\?\\${t.shotPath}`);
      assert.equal(r.ok, true, r.text);
    });

    test('refuses the \\\\?\\ form of a file outside, with ..', async () => {
      refused(await stager.fileInfo(`\\\\?\\${t.allowed}\\..\\outside\\secret.txt`), /not inside the allowed folder/);
    });

    test('accepts forward slashes', async () => {
      const r = await stager.fileInfo(t.shotPath.replace(/\\/g, '/'));
      assert.equal(r.ok, true, r.text);
    });

    test('refuses a \\\\.\\ device path', async () => {
      refused(await stager.fileInfo('\\\\.\\PhysicalDrive0'), /device path/);
    });

    test('refuses a \\\\?\\GLOBALROOT path', async () => {
      refused(await stager.fileInfo('\\\\?\\GLOBALROOT\\Device\\HarddiskVolume1\\x'), /device path/);
    });

    test('refuses an alternate data stream', async () => {
      refused(await stager.fileInfo(`${t.shotPath}:hidden`), /colon/);
    });

    test('refuses a drive-relative path', async () => {
      refused(await stager.fileInfo(`${t.shotPath[0]}:shot.png`), /colon/);
    });

    test('refuses a UNC path outside the folder', async () => {
      // The administrative share for the temp drive: a real UNC path to the same disk,
      // which must still be refused because it is outside the folder once resolved.
      const unc = `\\\\localhost\\${t.outside[0]}$${t.outside.slice(2)}\\secret.txt`;
      const r = await stager.fileInfo(unc);
      assert.equal(r.ok, false, r.text);
    });
  });

  test('never puts anything but sizes and hashes in its log', () => {
    for (const line of logs) assert.doesNotMatch(line, /https?:\/\//);
  });
});
