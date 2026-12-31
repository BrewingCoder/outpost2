import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { z } from 'zod';
import { createStager, VERSION } from './stager.js';
import { parseArgs } from './args.js';

// stdout is the MCP channel, so anything said for a human goes to stderr, which Claude
// Desktop keeps in its extension log. Nothing passed here ever contains a token or link.
const log = (msg) => process.stderr.write(`[outpost2-stage] ${msg}\n`);

const { baseUrl, allowedDirs } = parseArgs(process.argv.slice(2));
const stager = createStager({ baseUrl, allowedDirs, log });

const server = new McpServer({ name: 'outpost2-stage', version: VERSION });

server.registerTool(
  'file_info',
  {
    title: 'File info for staging',
    description:
      'Step 1 of sending a local file to OutPost2. Give the path of a file in the allowed folder; ' +
      'returns its name, size in bytes and SHA-256. Pass the size to OutPost2\'s stage_file to get ' +
      'a one-use upload link, then call put_file with the same path and that link. Refuses ' +
      'anything outside the allowed folder (after resolving links and ".."), anything that is not ' +
      'a regular file, and anything over OutPost2\'s 150 MB limit.',
    inputSchema: {
      path: z.string().describe('Path of the file, absolute or relative to the allowed folder.'),
    },
    annotations: { readOnlyHint: true, openWorldHint: false },
  },
  async ({ path }) => toResult(await stager.fileInfo(path)),
);

server.registerTool(
  'put_file',
  {
    title: 'Upload a file to an OutPost2 staging link',
    description:
      'Step 3: PUTs the file to the one-use link that OutPost2\'s stage_file returned, and returns ' +
      'OutPost2\'s real HTTP status and response. Call file_info on the file first. Only ' +
      'https links to the OutPost2 server in this extension\'s settings, of the form ' +
      '<base>/files/stage/<token>, are accepted; redirects are never followed; a file that has ' +
      'changed since file_info is not sent. If the result does not say "Uploaded", the file was ' +
      'NOT uploaded — say so, and do not attach it.',
    inputSchema: {
      path: z.string().describe('The same path given to file_info.'),
      url: z.string().describe('The upload link from stage_file, exactly as returned.'),
    },
    annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false, openWorldHint: true },
  },
  async ({ path, url }) => toResult(await stager.putFile(path, url)),
);

function toResult({ ok, text }) {
  return { content: [{ type: 'text', text }], isError: !ok };
}

// No top-level await: the packed bundle is CommonJS.
server
  .connect(new StdioServerTransport())
  .then(() => log(`v${VERSION} ready; ${allowedDirs.length} allowed folder(s) configured`))
  .catch((e) => {
    log(`could not start: ${e?.message ?? e}`);
    process.exit(1);
  });
