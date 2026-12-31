# OutPost2 file staging — Claude Desktop extension

Claude in Claude Desktop can read files in a folder on your disk, but it cannot make HTTP
requests. That means a one-use link from OutPost2's `stage_file` is no use to it: nothing on
that side can PUT the file there. Sending the bytes through the model instead costs around
100,000 tokens for one screenshot.

This extension does the PUT. It is a Claude Desktop extension (`.mcpb`), written in Node so
it runs on the Node that ships with Claude Desktop, on Windows and macOS. There is nothing
else to install. (OP2-308)

Claude Code doesn't need it, because it can already `curl` the link.

## How Claude uses it

1. **`file_info(path)`** returns the file's name, size and SHA-256, after checking that the
   file is inside an allowed folder.
2. OutPost2's **`stage_file(name, sizeBytes)`** returns the one-use link. This step is on the
   OutPost2 MCP server, not in this extension.
3. **`put_file(path, url)`** PUTs the bytes to that link and returns OutPost2's real HTTP
   status and response body. Only a 2xx is reported as `Uploaded`. Anything else is reported
   as `NOT uploaded`, and the tool result is marked as an error.

The extension **holds no credentials** and never talks to OutPost2's MCP. The one-use token
in the link is the only authority it uses.

## Install

```
cd clients/desktop-extension
npm ci
npm run pack
```

This writes `out/outpost2-stage-<version>.mcpb`. Double-click it, or drag it onto Claude
Desktop's Settings → Extensions page. Claude Desktop then asks for two settings:

| Setting | What it is |
|---|---|
| **Folders it may upload from** | Pick one or more with the folder picker. Only files inside these can be uploaded. |
| **OutPost2 address** | Your server's base URL, e.g. `https://outpost.example.com`. Uploads go to this server and nowhere else. |

This repo is public, so it doesn't name any deployment, and the address field is empty by
default. To build a package for one deployment where users only have to pick a folder,
bake the address in as the default:

```
npm run pack -- --base-url https://outpost.example.com
```

That changes only the packed copy of the manifest. `manifest.json` in the repo stays
generic.

## What it refuses, and why

Without these limits, the extension would be a tool for leaking files. A prompt-injected
Claude that can "upload any local file to any URL" could send your disk anywhere. So every
limit is enforced in code (`src/`), not described to the model and left to it to follow.
The model chooses only *which* file in the allowed folder to send, and supplies the token.
Where the file goes is fixed by your settings.

| Refused | Why |
|---|---|
| Any link that isn't `https://<configured host>/<configured path>/files/stage/<token>` | The destination comes from install config, never from the model. The request is rebuilt from config plus the token, so nothing else from the model's string reaches the network. |
| A token that OutPost2 could not have minted | Real tokens are 32 random bytes in unpadded base64url: 43 characters, with the last one limited to 16 possible values. Anything else is refused. |
| `http:` and every other scheme, user names or passwords in the link, query strings, fragments | Uploads happen over https only. Certificate checking is forced on, even if `NODE_TLS_REJECT_UNAUTHORIZED=0` is set. |
| Redirects | They are never followed. A 3xx is reported as a failure, so a redirect can't move the upload somewhere else. |
| Paths outside the allowed folders | The path is fully resolved (`realpath`) **before** the containment check, so `..`, symlinks, Windows junctions, `\\?\` forms and UNC paths can't escape. After the file is opened, the path is resolved again and the result must still be the same file. On Windows the comparison ignores case. Device paths (`\\.\`, `\\?\GLOBALROOT`), alternate data streams (`file:stream`) and drive-relative paths (`C:file`) are refused outright. |
| Folders, devices, pipes and anything else that isn't a regular file | Only regular files can be uploaded. |
| Files with more than one hard link | A hard link is the one way to reach a file elsewhere that `realpath` can't see through. Copy the file into the folder instead. |
| A file that changed after `file_info` | `put_file` reads the file into memory once, hashes that buffer and sends that same buffer. If the size or SHA-256 differs from what `file_info` reported, nothing is sent. `put_file` also refuses any file that `file_info` hasn't described. |
| Files over 150 MB, and empty files | 150 MB is OutPost2's limit for one staged file (`FileAndJobTools.MaxStageBytes`; a test keeps the two in step). The size is checked before any byte is read. OutPost2 won't stage an empty file. |

`put_file` also sends **`X-Content-SHA256`**, the lowercase hex SHA-256 of the body.
OutPost2 uses it to check that it received exactly that file, and answers 400 on a mismatch.
The header is optional on the server, so `curl` from Claude Code works as before.

**Logs:** the extension writes to stderr, which Claude Desktop keeps in its extension log.
Log lines carry sizes, hash prefixes and HTTP status codes only. A token or link is never
logged. Any URL in an error message is removed before it is logged or returned.

Relative paths are resolved against the first allowed folder.

## Development

```
npm ci
npm test          # node --test, Node's built-in runner
npm run build     # bundle to dist/server/index.cjs
npm run pack      # build + mcpb validate + mcpb pack -> out/*.mcpb
```

- **Runtime dependency:** the MCP SDK (`@modelcontextprotocol/sdk`, plus `zod`). The build
  bundles it into a single CommonJS file with esbuild, so the `.mcpb` contains no
  `node_modules` and has no native dependencies. The licences of the bundled packages are
  collected into `server/THIRD_PARTY_LICENSES.txt`.
- **Tests:** they use a local HTTP server that stands in for OutPost2, plus a transport that
  exists only in the tests and routes the synthetic host `outpost.example.test` to it. URL
  validation runs before the transport, so it is tested exactly as it runs in production.
  The TLS tests generate a throwaway self-signed certificate with `openssl` at test time
  (nothing key-shaped is committed), and skip if `openssl` isn't found. Symlink, junction and
  hard-link tests skip if the OS won't let the current user create them. Windows needs
  Developer Mode or admin rights for file symlinks; junctions need neither.
- **Manifest:** targets MCPB **`manifest_version` 0.3**, which `MANIFEST.md` in
  [modelcontextprotocol/mcpb](https://github.com/modelcontextprotocol/mcpb) lists as current
  (checked 2026-12-28). It is validated by `@anthropic-ai/mcpb` 2.1.2 (`mcpb validate` runs
  as part of `npm run pack`). That CLI still defaults new manifests to 0.2. 0.3 differs from
  0.2 only in fields this manifest doesn't use (`icons`, `localization`, `_meta`), so if an
  older Claude Desktop ever rejects 0.3, changing the number to 0.2 is the whole fix.
- **Settings reach the server on the command line:** `--base-url <url> -- <folder>...`.
  Under MCPB's substitution rules, a multi-select directory setting expands into one argument
  per folder.
