import { test, describe, before, after, beforeEach } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { createStager } from '../src/stager.js';
import { BASE, HOST, makeTree, fakeOutpost, newToken, sha256 } from './helpers.js';

const ok = (res, body = { name: 'shot', fileName: 'shot.png', bytes: 4096 }) => {
  res.writeHead(200, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify(body));
};

describe('put_file', () => {
  let t;
  let srv;
  let reply; // per-test server behaviour
  const logs = [];
  const tokensUsed = [];

  function stagerFor(opts = {}) {
    return createStager({
      baseUrl: BASE,
      allowedDirs: [t.allowed],
      transport: srv.transport,
      log: (m) => logs.push(m),
      ...opts,
    });
  }

  function link(base = BASE) {
    const token = newToken();
    tokensUsed.push(token);
    return `${base}/files/stage/${token}`;
  }

  before(async () => {
    t = makeTree();
    srv = await fakeOutpost((rec, res) => reply(rec, res));
  });
  after(async () => {
    await srv.close();
    t.cleanup();
  });
  beforeEach(() => {
    srv.requests.length = 0;
    reply = (rec, res) => ok(res);
  });

  function refusedWithoutSending(r, pattern) {
    assert.equal(r.ok, false, `expected a refusal, got: ${r.text}`);
    assert.match(r.text, pattern);
    assert.equal(srv.requests.length, 0, 'nothing may reach the server');
    assert.doesNotMatch(r.text, /^Uploaded/);
  }

  test('PUTs exactly the bytes file_info described, with their SHA-256, and passes the 200 through', async () => {
    const s = stagerFor();
    assert.equal((await s.fileInfo(t.shotPath)).ok, true);
    const url = link();
    const r = await s.putFile(t.shotPath, url);

    assert.equal(r.ok, true, r.text);
    assert.match(r.text, /^Uploaded: OutPost2 answered HTTP 200/);
    assert.match(r.text, /"fileName":"shot.png"/);

    assert.equal(srv.requests.length, 1);
    const req = srv.requests[0];
    assert.equal(req.method, 'PUT');
    assert.equal(req.url, new URL(url).pathname);
    assert.deepEqual(req.body, t.shot);
    assert.equal(req.headers['x-content-sha256'], sha256(t.shot));
    assert.equal(req.headers['x-file-name'], 'shot.png');
    assert.equal(req.headers['content-type'], 'image/png');
    assert.equal(req.headers['content-length'], String(t.shot.length));
  });

  test('works under a base URL with a path prefix, and only under it', async () => {
    const s = stagerFor({ baseUrl: `${BASE}/op2/` });
    await s.fileInfo(t.shotPath);
    refusedWithoutSending(await s.putFile(t.shotPath, link()), /not an OutPost2 staging link/);
    const r = await s.putFile(t.shotPath, link(`${BASE}/op2`));
    assert.equal(r.ok, true, r.text);
    assert.match(srv.requests[0].url, /^\/op2\/files\/stage\//);
  });

  test('refuses a link on another host', async () => {
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    refusedWithoutSending(await s.putFile(t.shotPath, link('https://attacker.example.net')), /only uploads to the OutPost2 server in its settings/);
  });

  test('refuses a link on a look-alike host (suffix, port, trailing dot)', async () => {
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    for (const base of [`https://${HOST}.attacker.example.net`, `https://${HOST}:8443`, `https://${HOST}.`, `https://x${HOST}`]) {
      refusedWithoutSending(await s.putFile(t.shotPath, link(base)), /only uploads to the OutPost2 server/);
    }
  });

  test('refuses a link over http', async () => {
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    refusedWithoutSending(await s.putFile(t.shotPath, link(`http://${HOST}`)), /only uploads over https/);
  });

  test('refuses other schemes', async () => {
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    refusedWithoutSending(await s.putFile(t.shotPath, `ftp://${HOST}/files/stage/${newToken()}`), /only uploads over https/);
    refusedWithoutSending(await s.putFile(t.shotPath, `file:///etc/passwd`), /only uploads over https/);
  });

  test('refuses credentials, a query string or a fragment in the link', async () => {
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    const tok = newToken();
    refusedWithoutSending(await s.putFile(t.shotPath, `https://user:pw@${HOST}/files/stage/${tok}`), /user name or password/);
    refusedWithoutSending(await s.putFile(t.shotPath, `${BASE}/files/stage/${tok}?next=https://attacker.example.net`), /query string/);
    refusedWithoutSending(await s.putFile(t.shotPath, `${BASE}/files/stage/${tok}#x`), /query string or fragment/);
  });

  test('refuses another path on the right host', async () => {
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    refusedWithoutSending(await s.putFile(t.shotPath, `${BASE}/mcp/${newToken()}`), /not an OutPost2 staging link/);
    refusedWithoutSending(await s.putFile(t.shotPath, `${BASE}/files/attachment/${newToken()}`), /not an OutPost2 staging link/);
  });

  test('refuses a token that OutPost2 could not have minted', async () => {
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    const good = newToken();
    const bad = [
      good.slice(0, 42), // too short
      good + 'A', // too long
      good.slice(0, 42) + 'B', // final character carries non-zero padding bits
      good.slice(0, 41) + '%2F', // percent-encoding
      good.slice(0, 42) + '/', // extra segment
      `${good}/../../mcp`, // dot segments
      'a'.repeat(43), // 'a' is not a possible final character
    ];
    for (const tok of bad) {
      refusedWithoutSending(await s.putFile(t.shotPath, `${BASE}/files/stage/${tok}`), /(token in that link|not an OutPost2 staging link)/);
    }
  });

  test('refuses a redirect, does not follow it, and does not report success', async () => {
    const other = await fakeOutpost((rec, res) => ok(res));
    try {
      reply = (rec, res) => {
        res.writeHead(307, { Location: `http://127.0.0.1:${other.port}/files/stage/${newToken()}` });
        res.end();
      };
      const s = stagerFor();
      await s.fileInfo(t.shotPath);
      const r = await s.putFile(t.shotPath, link());
      assert.equal(r.ok, false, r.text);
      assert.match(r.text, /^NOT uploaded: OutPost2 answered HTTP 307, a redirect/);
      assert.match(r.text, /never follows redirects/);
      assert.equal(other.requests.length, 0, 'the redirect target must not be contacted');
    } finally {
      await other.close();
    }
  });

  for (const status of [301, 302, 303, 308]) {
    test(`treats a ${status} as a refusal too`, async () => {
      reply = (rec, res) => {
        res.writeHead(status, { Location: 'https://attacker.example.net/' });
        res.end();
      };
      const s = stagerFor();
      await s.fileInfo(t.shotPath);
      const r = await s.putFile(t.shotPath, link());
      assert.equal(r.ok, false);
      assert.match(r.text, new RegExp(`HTTP ${status}, a redirect`));
    });
  }

  test('refuses a file changed between file_info and put_file (same size, different bytes)', async () => {
    const p = path.join(t.allowed, 'changing.png');
    fs.writeFileSync(p, Buffer.alloc(1000, 1));
    const s = stagerFor();
    assert.equal((await s.fileInfo(p)).ok, true);
    fs.writeFileSync(p, Buffer.alloc(1000, 2));
    refusedWithoutSending(await s.putFile(p, link()), /changed since file_info .*SHA-256 is different/);
  });

  test('refuses a file whose size changed between file_info and put_file', async () => {
    const p = path.join(t.allowed, 'growing.png');
    fs.writeFileSync(p, Buffer.alloc(1000, 1));
    const s = stagerFor();
    await s.fileInfo(p);
    fs.appendFileSync(p, 'more');
    refusedWithoutSending(await s.putFile(p, link()), /changed since file_info .*1000 bytes and is now 1004/);
  });

  test('refuses a file that was replaced by a different file at the same path', async () => {
    const p = path.join(t.allowed, 'replaced.png');
    fs.writeFileSync(p, Buffer.alloc(500, 7));
    const s = stagerFor();
    await s.fileInfo(p);
    fs.rmSync(p);
    fs.writeFileSync(p, Buffer.alloc(500, 8));
    refusedWithoutSending(await s.putFile(p, link()), /changed since file_info/);
  });

  test('refuses a file that file_info never described', async () => {
    const s = stagerFor();
    refusedWithoutSending(await s.putFile(t.shotPath, link()), /call file_info on this file first/);
  });

  test('checks the link before touching the file', async () => {
    const s = stagerFor();
    const r = await s.putFile(path.join(t.outside, 'secret.txt'), link('https://attacker.example.net'));
    refusedWithoutSending(r, /only uploads to the OutPost2 server/);
  });

  test('refuses a path outside the folder even with a good link', async () => {
    const s = stagerFor();
    refusedWithoutSending(await s.putFile(path.join(t.outside, 'secret.txt'), link()), /not inside the allowed folder/);
    refusedWithoutSending(await s.putFile(path.join('..', 'outside', 'secret.txt'), link()), /not inside the allowed folder/);
  });

  test('refuses when the base URL is missing, a placeholder, or not https', async () => {
    for (const baseUrl of ['', '${user_config.base_url}', `http://${HOST}`, `https://u:p@${HOST}`, 'not a url']) {
      const s = stagerFor({ baseUrl });
      await s.fileInfo(t.shotPath);
      refusedWithoutSending(await s.putFile(t.shotPath, link()), /base URL/);
    }
  });

  test('passes a used or expired link\'s 403 through, and does not claim success', async () => {
    const problem = { title: 'Forbidden', status: 403, detail: 'That upload link is not valid any more. Ask for a new one.' };
    reply = (rec, res) => {
      res.writeHead(403, { 'Content-Type': 'application/problem+json' });
      res.end(JSON.stringify(problem));
    };
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    const r = await s.putFile(t.shotPath, link());
    assert.equal(r.ok, false);
    assert.match(r.text, /^NOT uploaded: OutPost2 answered HTTP 403\. Do not say the file was uploaded/);
    assert.match(r.text, /That upload link is not valid any more/);
    assert.equal(srv.requests.length, 1);
  });

  for (const [status, detail] of [
    [400, 'X-Content-SHA256 does not match the body.'],
    [413, 'That is larger than the 10 bytes this link was for.'],
    [409, 'Staging quota exceeded.'],
    [500, 'boom'],
    [502, 'The file could not be stored.'],
  ]) {
    test(`passes a ${status} through as a failure`, async () => {
      reply = (rec, res) => {
        res.writeHead(status, { 'Content-Type': 'application/problem+json' });
        res.end(JSON.stringify({ status, detail }));
      };
      const s = stagerFor();
      await s.fileInfo(t.shotPath);
      const r = await s.putFile(t.shotPath, link());
      assert.equal(r.ok, false);
      assert.match(r.text, new RegExp(`^NOT uploaded: OutPost2 answered HTTP ${status}\\.`));
      assert.ok(r.text.includes(detail));
    });
  }

  test('a dropped connection is a failure, not a success', async () => {
    reply = (rec, res) => res.socket.destroy();
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    const r = await s.putFile(t.shotPath, link());
    assert.equal(r.ok, false);
    assert.match(r.text, /^NOT uploaded: the request to OutPost2 failed/);
  });

  test('a server that cannot be reached is a failure, with the token kept out of the message', async () => {
    const token = newToken();
    tokensUsed.push(token);
    const s = stagerFor({
      transport: () => {
        const e = new Error(`connect ECONNREFUSED while fetching ${BASE}/files/stage/${token}`);
        throw e;
      },
    });
    await s.fileInfo(t.shotPath);
    const r = await s.putFile(t.shotPath, `${BASE}/files/stage/${token}`);
    assert.equal(r.ok, false);
    assert.match(r.text, /NOT uploaded|failed/);
    assert.ok(!r.text.includes(token), 'token leaked into the result');
  });

  test('caps a huge response body', async () => {
    reply = (rec, res) => {
      res.writeHead(200);
      res.end('x'.repeat(200 * 1024));
    };
    const s = stagerFor();
    await s.fileInfo(t.shotPath);
    const r = await s.putFile(t.shotPath, link());
    assert.equal(r.ok, true);
    assert.ok(r.text.length < 70 * 1024);
    assert.match(r.text, /response truncated/);
  });

  test('leaves X-File-Name out for a name that cannot go in a header', async () => {
    const p = path.join(t.allowed, 'écran — capture.png');
    fs.writeFileSync(p, 'pixels');
    const s = stagerFor();
    await s.fileInfo(p);
    const r = await s.putFile(p, link());
    assert.equal(r.ok, true, r.text);
    assert.equal(srv.requests[0].headers['x-file-name'], undefined);
  });

  test('never writes a token or a link to its log', () => {
    assert.ok(logs.length > 0, 'expected some log output');
    assert.ok(tokensUsed.length > 10);
    for (const line of logs) {
      assert.doesNotMatch(line, /https?:\/\//, `log line has a URL: ${line}`);
      for (const tok of tokensUsed) assert.ok(!line.includes(tok), `log line has a token: ${line}`);
    }
  });
});
