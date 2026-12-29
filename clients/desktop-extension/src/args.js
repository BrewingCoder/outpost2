/**
 * Reads the install config that Claude Desktop passes on the command line:
 *
 *   node server.cjs --base-url <url> -- <folder> [<folder> ...]
 *
 * The folders come last because a multi-select directory setting is expanded into one
 * argument per folder, and "--" keeps a folder whose name starts with "-" from being
 * read as a flag.
 */
export function parseArgs(argv) {
  let baseUrl = '';
  const allowedDirs = [];
  let i = 0;
  for (; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--') {
      i++;
      break;
    }
    if (a === '--base-url') {
      baseUrl = argv[++i] ?? '';
    } else if (a.startsWith('--base-url=')) {
      baseUrl = a.slice('--base-url='.length);
    }
  }
  for (; i < argv.length; i++) {
    if (argv[i]) allowedDirs.push(argv[i]);
  }
  return { baseUrl, allowedDirs };
}
