/**
 * A refusal the model is meant to read: the message says what was refused and why, in
 * words that make sense without the code in front of you.
 *
 * Kept distinct from ordinary errors so the tool layer can tell "we said no, on purpose"
 * from "something broke", and phrase each accordingly.
 */
export class Refusal extends Error {
  constructor(message) {
    super(message);
    this.name = 'Refusal';
  }
}

/**
 * Removes a staging token, and any URL at all, from text before it goes to a log or back
 * to the model. The token is the only authority behind the upload, so it is treated like a
 * password even in error messages that were not written by us: a socket error can quote a
 * URL, possibly percent-encoded or re-serialised so that an exact match would miss it.
 */
export function redact(text, ...secrets) {
  return redactToken(text, ...secrets).replace(/\b[a-z][a-z0-9+.-]*:\/\/[^\s'"<>]+/gi, '<link>');
}

/** The exact-match half of redact, for messages we wrote ourselves and know hold no link. */
export function redactToken(text, ...secrets) {
  let out = String(text ?? '');
  for (const s of secrets) {
    if (typeof s === 'string' && s.length >= 8) out = out.split(s).join('<token>');
  }
  return out;
}
