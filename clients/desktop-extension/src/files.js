import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import { constants as C } from 'node:fs';
import { Refusal } from './refusal.js';
import { compareKey } from './paths.js';

/**
 * OutPost2's limit for one staged file: FileAndJobTools.MaxStageBytes on the server,
 * 150 MiB. stage_file refuses to issue a link for anything larger, so a bigger file can
 * never be uploaded anyway; checking here means it is never read either.
 * A test compares this with the C# constant so the two cannot drift apart silently.
 */
export const MAX_STAGE_BYTES = 150 * 1024 * 1024;

const CHUNK = 1024 * 1024;

// O_NOFOLLOW closes the gap between realpath and open for the last path component on
// macOS and Linux. Windows has no equivalent flag; the identity check below covers it.
const OPEN_FLAGS = C.O_RDONLY | (C.O_NOFOLLOW ?? 0);

function mb(n) {
  return `${(n / (1024 * 1024)).toFixed(n < 10 * 1024 * 1024 ? 1 : 0)} MB`;
}

/**
 * Opens a resolved path and proves it is a plain file that is still the thing realpath
 * found, then checks the size limit — all before a single byte is read.
 *
 * The identity check exists because realpath and open are two separate steps: something
 * that can write in the folder could swap a directory for a junction between them. After
 * opening, the path is resolved again and both must agree on the same file.
 */
export async function openChecked(real, maxBytes) {
  let handle;
  try {
    handle = await fs.open(real, OPEN_FLAGS);
  } catch (e) {
    if (e.code === 'ELOOP') throw new Refusal('Refused: that path changed into a link while it was being opened.');
    if (e.code === 'EISDIR') throw new Refusal('Refused: that is a folder, not a file.');
    throw new Refusal(`That file cannot be opened (${e.code ?? e.message}).`);
  }

  try {
    const st = await handle.stat({ bigint: true });
    if (!st.isFile()) {
      throw new Refusal(
        st.isDirectory()
          ? 'Refused: that is a folder, not a file.'
          : 'Refused: that is not a regular file (a device, pipe or socket), so it is not uploaded.',
      );
    }

    // A hard link inside the folder is the one way to reach a file elsewhere that realpath
    // cannot see through, because both names are equally real. Ordinary files have one.
    if (st.nlink > 1n) {
      throw new Refusal(
        'Refused: that file has more than one name on disk (a hard link), so it may really ' +
          'belong to a folder outside the allowed one. Copy it into the folder instead.',
      );
    }

    const again = await fs.realpath(real);
    const byPath = await fs.stat(again, { bigint: true });
    if (compareKey(again) !== compareKey(real) || byPath.ino !== st.ino || byPath.dev !== st.dev) {
      throw new Refusal('Refused: that file was moved or replaced while it was being opened.');
    }

    const size = Number(st.size);
    if (size > maxBytes) {
      throw new Refusal(
        `Refused: that file is ${mb(size)}, over OutPost2's ${mb(maxBytes)} limit for one upload. It has not been read.`,
      );
    }
    if (size === 0) {
      throw new Refusal('Refused: that file is empty. OutPost2 will not stage an empty file.');
    }

    return { handle, size, mtimeMs: Number(st.mtimeMs) };
  } catch (e) {
    await handle.close().catch(() => {});
    throw e;
  }
}

/** SHA-256 of an open file, streamed, with the byte count actually read. */
export async function hashHandle(handle) {
  const h = crypto.createHash('sha256');
  const buf = Buffer.allocUnsafe(CHUNK);
  let pos = 0;
  for (;;) {
    const { bytesRead } = await handle.read(buf, 0, CHUNK, pos);
    if (bytesRead === 0) break;
    h.update(buf.subarray(0, bytesRead));
    pos += bytesRead;
  }
  return { sha256: h.digest('hex'), bytes: pos };
}

/**
 * Reads exactly `size` bytes, and refuses if the file turns out shorter or longer.
 * The upload sends this buffer and its hash is taken from this buffer, so what is checked
 * and what is sent are the same bytes, not two reads of a file that might be changing.
 */
export async function readExact(handle, size) {
  const out = Buffer.allocUnsafe(size);
  let pos = 0;
  while (pos < size) {
    const { bytesRead } = await handle.read(out, pos, size - pos, pos);
    if (bytesRead === 0) {
      throw new Refusal('Refused: the file got shorter while it was being read, so it has changed. Nothing was sent.');
    }
    pos += bytesRead;
  }
  const probe = Buffer.allocUnsafe(1);
  const { bytesRead } = await handle.read(probe, 0, 1, size);
  if (bytesRead !== 0) {
    throw new Refusal('Refused: the file got longer while it was being read, so it has changed. Nothing was sent.');
  }
  return out;
}

export function sha256(buf) {
  return crypto.createHash('sha256').update(buf).digest('hex');
}
