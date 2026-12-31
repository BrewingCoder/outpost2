import { Refusal } from './refusal.js';

/**
 * The shape of an OutPost2 upload token.
 *
 * UploadTicketService mints 32 random bytes and encodes them as unpadded base64url, which
 * is always 43 characters. 32 bytes is 256 bits; 43 characters carry 258, so the final
 * character holds the last 4 bits followed by two zero bits — which leaves only 16 of the
 * 64 alphabet characters possible in that position. Checking that too means a string of
 * the right length that OutPost2 could never have produced is still refused.
 */
export const TOKEN_RE = /^[A-Za-z0-9_-]{42}[AEIMQUYcgkosw048]$/;

/** Where the staging endpoint sits below the configured base. */
export const STAGE_PATH = '/files/stage/';

/**
 * Parses the base URL from install config. This, not anything the model says, decides
 * where an upload may go.
 */
export function parseBase(raw) {
  if (typeof raw !== 'string' || raw.trim() === '' || raw.includes('${')) {
    throw new Refusal(
      'The OutPost2 base URL has not been set. Open this extension\'s settings in Claude ' +
        'Desktop and enter the address of your OutPost2 server, e.g. https://outpost.example.com.',
    );
  }

  let u;
  try {
    u = new URL(raw.trim());
  } catch {
    throw new Refusal('The OutPost2 base URL in this extension\'s settings is not a valid URL.');
  }

  if (u.protocol !== 'https:') {
    throw new Refusal(
      'The OutPost2 base URL in this extension\'s settings must start with https://. ' +
        'Files are never sent over plain http.',
    );
  }
  if (u.username || u.password) {
    throw new Refusal('The OutPost2 base URL in this extension\'s settings must not contain a user name or password.');
  }
  if (u.search || u.hash) {
    throw new Refusal('The OutPost2 base URL in this extension\'s settings must not have a query string or fragment.');
  }

  const pathPrefix = u.pathname.replace(/\/+$/, '');
  return { origin: u.origin, host: u.host, pathPrefix };
}

/**
 * Checks a link handed over by the model against the configured base and returns the
 * URL to actually use — rebuilt from the configuration and the token, so the only part
 * of the model's string that reaches the network is a token that has passed TOKEN_RE.
 */
export function checkDestination(raw, base) {
  if (typeof raw !== 'string' || raw.trim() === '') {
    throw new Refusal('Give the upload link that stage_file returned.');
  }
  if (raw.length > 2048) {
    throw new Refusal('That is too long to be an OutPost2 upload link.');
  }

  let u;
  try {
    u = new URL(raw.trim());
  } catch {
    throw new Refusal('That is not a URL. Give the upload link exactly as stage_file returned it.');
  }

  if (u.protocol !== 'https:') {
    throw new Refusal(
      `Refused: the link uses ${u.protocol.replace(/:$/, '')}, and this extension only uploads over https.`,
    );
  }
  if (u.username || u.password) {
    throw new Refusal('Refused: the link contains a user name or password, which an OutPost2 upload link never does.');
  }
  if (u.host !== base.host) {
    throw new Refusal(
      `Refused: the link points at ${u.host}, but this extension only uploads to the OutPost2 ` +
        `server in its settings (${base.host}). Ask OutPost2's stage_file for a link.`,
    );
  }
  if (u.search || u.hash) {
    throw new Refusal('Refused: the link has a query string or fragment, which an OutPost2 upload link never does.');
  }

  const prefix = base.pathPrefix + STAGE_PATH;
  if (!u.pathname.startsWith(prefix)) {
    throw new Refusal(
      `Refused: that is not an OutPost2 staging link. Only PUT ${base.origin}${prefix}<token> is allowed.`,
    );
  }

  const token = u.pathname.slice(prefix.length);
  if (!TOKEN_RE.test(token)) {
    throw new Refusal(
      'Refused: the token in that link is not one OutPost2 issues. Use the link from stage_file exactly as it was given.',
    );
  }

  return { token, url: `${base.origin}${prefix}${token}` };
}
