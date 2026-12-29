import fs from 'node:fs/promises';
import path from 'node:path';
import { Refusal } from './refusal.js';

const IS_WIN = process.platform === 'win32';

/**
 * The comparison key for a resolved path.
 *
 * Both realpath implementations used here hand back the on-disk spelling
 * (GetFinalPathNameByHandle on Windows, realpath(3) on macOS, which looks each component
 * up), so an exact comparison would already work. Windows is still folded, because its
 * file systems are case-insensitive and the cost of folding there is nothing.
 */
export function compareKey(p, platform = process.platform) {
  return platform === 'win32' ? p.toLowerCase() : p;
}

/**
 * True when `target` is strictly below `root`. Both must already be fully resolved.
 * A prefix test on its own would let C:\shots-private pass for C:\shots, so the root is
 * compared with its separator on the end.
 */
export function isInside(target, root, platform = process.platform) {
  const sep = platform === 'win32' ? '\\' : '/';
  const t = compareKey(target, platform);
  const r = compareKey(root, platform);
  const rootWithSep = r.endsWith(sep) ? r : r + sep;
  return t.length > rootWithSep.length && t.startsWith(rootWithSep);
}

/**
 * Rewrites the Win32 namespace prefixes that a caller might reasonably use into the
 * ordinary form, and refuses the ones that reach devices rather than files.
 *
 * \\?\ turns off path normalisation, so ".." would survive it; rewriting first means
 * path.resolve collapses it, and realpath remains the final word either way.
 */
export function normaliseWindowsInput(p) {
  let s = p.replace(/\//g, '\\');

  if (/^\\\\\?\\UNC\\/i.test(s)) s = '\\\\' + s.slice(8);
  else if (/^\\\\\?\\[A-Za-z]:\\/.test(s)) s = s.slice(4);
  else if (/^\\\\[.?]\\/.test(s) || /^\\\?\?\\/.test(s)) {
    throw new Refusal('Refused: that is a device path, not a file. Give an ordinary path to a file in the allowed folder.');
  }

  // A colon anywhere but straight after a drive letter is an alternate data stream or a
  // device name, and "C:report.png" is relative to a per-drive working directory that this
  // process does not have. None of those is a plain file in a folder.
  const colon = s.indexOf(':');
  if (colon !== -1) {
    const driveForm = colon === 1 && /^[A-Za-z]$/.test(s[0]) && s[2] === '\\';
    if (!driveForm || s.indexOf(':', 2) !== -1) {
      throw new Refusal('Refused: that path has a colon in it that is not a drive letter, so it is not a plain file.');
    }
  }
  return s;
}

/**
 * Resolves the configured folders. Done on every call rather than once at start-up, so a
 * folder that is renamed or recreated is picked up — and one that has vanished is refused
 * rather than remembered.
 */
export async function resolveRoots(dirs) {
  const roots = [];
  const problems = [];
  for (const d of dirs) {
    if (typeof d !== 'string' || d.trim() === '' || d.includes('${')) continue;
    const given = d.trim();
    if (!path.isAbsolute(given)) {
      problems.push(`"${given}" is not an absolute path`);
      continue;
    }
    try {
      const real = await fs.realpath(given);
      const st = await fs.stat(real);
      if (!st.isDirectory()) {
        problems.push(`"${given}" is not a folder`);
        continue;
      }
      roots.push({ given, real });
    } catch (e) {
      problems.push(`"${given}" cannot be opened (${e.code ?? e.message})`);
    }
  }
  if (roots.length === 0) {
    throw new Refusal(
      'No allowed folder is set up, so no file can be read. Open this extension\'s settings in ' +
        'Claude Desktop and pick the folder(s) it may upload from.' +
        (problems.length ? ` (${problems.join('; ')})` : ''),
    );
  }
  return roots;
}

/**
 * Turns whatever the model passed into the real path of something inside an allowed
 * folder, or refuses. Symlinks, junctions and ".." are all dealt with by realpath, which
 * runs BEFORE the containment check: checking the path as written and then opening it
 * would let any link inside the folder point outside it.
 *
 * Relative paths are taken from the first allowed folder.
 */
export async function resolveInside(input, roots) {
  if (typeof input !== 'string' || input.trim() === '') {
    throw new Refusal('Give the path of a file in the allowed folder.');
  }
  if (input.length > 4096 || input.includes('\0')) {
    throw new Refusal('Refused: that is not a usable path.');
  }

  let p = input.trim();
  if (IS_WIN) p = normaliseWindowsInput(p);

  const absolute = path.resolve(roots[0].real, p);
  const where = roots.map((r) => r.given).join(', ');
  const outside = () =>
    new Refusal(
      `Refused: ${input} is not inside the allowed folder (${where}) once links and ".." are ` +
        'resolved. This extension only uploads files from the folder(s) chosen in its settings.',
    );

  // Checked on the path as written BEFORE anything touches the filesystem. realpath on
  // \\host\share\x opens an SMB connection to that host, and on Windows that hands it the
  // user's NTLM credentials, so a UNC path chosen by the model must never reach it unless a
  // configured folder is itself on that share. It also means the answer for a path outside
  // the folders never depends on whether that path exists. realpath below stays the final
  // word, because a link inside the folder can still point out of it.
  if (!roots.some((r) => isInside(absolute, path.resolve(r.given)) || isInside(absolute, r.real))) {
    throw outside();
  }

  let real;
  try {
    real = await fs.realpath(absolute);
  } catch (e) {
    if (e.code === 'ENOENT' || e.code === 'ENOTDIR') {
      throw new Refusal(`There is no file at ${input}.`);
    }
    throw new Refusal(`Refused: ${input} cannot be resolved (${e.code ?? e.message}).`);
  }

  const root = roots.find((r) => isInside(real, r.real));
  if (!root) throw outside();
  return { real, root, key: compareKey(real) };
}
