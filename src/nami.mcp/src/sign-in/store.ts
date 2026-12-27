import { Database } from "bun:sqlite";
import { createCipheriv, createDecipheriv, createHash, createHmac, randomBytes, timingSafeEqual } from "node:crypto";
import { closeSync, openSync } from "node:fs";

/**
 * A read key: an entry of NAMI_OTLP_PROJECT_KEYS that has the role read, or the key of a project somebody created on a
 * hosted copy, of which nami has only the hash. The engine says whether that project still exists.
 */
export interface ReadKey { readonly project: string; readonly key: string; readonly hash?: string; readonly digest?: Uint8Array }

/** What a person agreed to on the consent page: which program reads which project, and where its code goes. */
export interface Consent {
  readonly key: ReadKey; readonly client: string; readonly redirectUri: string; readonly challenge: string;
  /** Sign-ins the project may have, for a project that many people share; MOST_OF_ONE when it is left out. */
  readonly most?: number;
}

/** The answer of the token endpoint (RFC 6749, section 5.1). */
export interface Tokens { access_token: string; token_type: "Bearer"; expires_in: number; refresh_token: string; scope: string }

export const SCOPE = "read";
const SECOND = 1000, MINUTE = 60 * SECOND, DAY = 24 * 60 * MINUTE;
/** Long enough to paste the address back into a terminal without a browser (`claude mcp login --no-browser`). */
const CODE_LIFE = 5 * MINUTE;
const ACCESS_LIFE = 60 * MINUTE;
/** A sign-in ends when it was not used for this long; every refresh starts the time again. */
const IDLE_LIFE = 30 * DAY;
/** How long a refresh that is asked again gets the answer it already got (see refresh). */
const REPEAT_LIFE = MINUTE;

/** How a hosted project's key stands in a row; the ids of the operator's keys have no colon. */
const HOSTED = "hosted:";
/** Sign-ins one hosted project may have. Strangers hold those keys, and each sign-in is a row for up to 30 days. */
const MOST_OF_ONE = 20;

type Kind = "code" | "access" | "refresh";
const TOKEN_PATTERN: Readonly<Record<Kind, RegExp>> = {
  code: /^(nami_code_([\w-]{22})\.[\w-]{43})\.([\w-]{43})$/,
  access: /^(nami_access_([\w-]{22})\.[\w-]{43})\.([\w-]{43})$/,
  refresh: /^(nami_refresh_([\w-]{22})\.[\w-]{43})\.([\w-]{43})$/,
};
interface Row {
  id: string; read_key: string; client: string; resource: string; redirect_uri: string;
  /** The PKCE challenge while the code is unused; null from its first use on. */
  challenge: string | null;
  code: Uint8Array; refresh: Uint8Array | null; access: Uint8Array | null; access_until: number;
  earlier_access: Uint8Array | null; earlier_access_until: number;
  /** The tokens of the last refresh, readable only with the refresh token that asked for them. */
  repeat: Uint8Array | null; repeat_until: number; until: number;
}

const digest = (text: string) => createHash("sha256").update(text).digest();
const same = (stored: Uint8Array | null, given: Uint8Array) =>
  stored !== null && stored.byteLength === given.byteLength && timingSafeEqual(stored, given);

/**
 * The sign-ins of this copy, in one SQLite file beside the telemetry store. A sign-in is one row of fixed size
 * from the consent to its end. A row is written only after somebody typed a project's read key or chose the sample
 * project, whose rows have a fixed number, so nobody without a key can make the file grow. It is bound to the program, to this copy's address and to one read key of
 * one project: a key that is removed or replaced, or a store that is opened under another address, ends the access
 * of every sign-in made with it. A write is on the disk when it returns, so the file needs no closing.
 */
export class SignIns {
  private readonly database: Database;
  private readonly secret: Uint8Array;
  private readonly keys = new Map<string, ReadKey>();

  constructor(path: string, private readonly resource: string, keys: readonly ReadKey[],
    private readonly report: (message: string) => void, private readonly now: () => number = Date.now) {
    // Made before SQLite opens it, so that the file is never readable for other users of the machine.
    closeSync(openSync(path, "a", 0o600));
    this.database = new Database(path, { strict: true });
    this.database.exec(`PRAGMA synchronous = FULL; PRAGMA secure_delete = ON;
      CREATE TABLE IF NOT EXISTS setting (name TEXT PRIMARY KEY, value BLOB NOT NULL) STRICT, WITHOUT ROWID;
      CREATE TABLE IF NOT EXISTS sign_in (id TEXT PRIMARY KEY, read_key TEXT NOT NULL, client TEXT NOT NULL,
        resource TEXT NOT NULL, redirect_uri TEXT NOT NULL, challenge TEXT, code BLOB NOT NULL, refresh BLOB,
        access BLOB, access_until INTEGER NOT NULL DEFAULT 0, earlier_access BLOB,
        earlier_access_until INTEGER NOT NULL DEFAULT 0, repeat BLOB, repeat_until INTEGER NOT NULL DEFAULT 0,
        until INTEGER NOT NULL) STRICT, WITHOUT ROWID;
      CREATE INDEX IF NOT EXISTS sign_in_key ON sign_in (read_key);`);
    this.database.query("INSERT OR IGNORE INTO setting VALUES ('secret', $value)").run({ value: randomBytes(32) });
    this.secret = (this.database.query("SELECT value FROM setting WHERE name = 'secret'").get() as { value: Uint8Array }).value;
    for (const key of keys) this.keys.set(this.keyId(key), key);
  }

  /** A keyed hash under this store's own secret; `purpose` keeps a value made for one use from passing in another. */
  mac(purpose: string, text: string): string {
    return createHmac("sha256", this.secret).update(JSON.stringify([purpose, text])).digest("base64url");
  }

  /** `text` in a form that only this store can have made: how state is carried through a browser or a client. */
  seal(purpose: string, text: string): string {
    return `${Buffer.from(text).toString("base64url")}.${this.mac(purpose, text)}`;
  }
  unseal(purpose: string, sealed: string): string | undefined {
    const [body, mac, ...rest] = sealed.split(".");
    if (body === undefined || mac === undefined || rest.length > 0) return undefined;
    const text = Buffer.from(body, "base64url").toString("utf8");
    return same(Buffer.from(this.mac(purpose, text)), Buffer.from(mac)) ? text : undefined;
  }

  /**
   * A token names its sign-in, carries 256 random bits and ends in this store's mark. The store keeps the SHA-256 of
   * the whole, never the token; the mark tells a token that was once good from an id somebody only read somewhere.
   */
  private issue(kind: Kind, id: string): string {
    const text = `nami_${kind}_${id}.${randomBytes(32).toString("base64url")}`;
    return `${text}.${this.mac("token", text)}`;
  }
  private signInOf(kind: Kind, token: string): string | undefined {
    const [, text, id, mark] = TOKEN_PATTERN[kind].exec(token) ?? [];
    return text !== undefined && same(Buffer.from(this.mac("token", text)), Buffer.from(mark!)) ? id : undefined;
  }

  private keyId(key: ReadKey): string { return key.hash !== undefined ? HOSTED + key.hash : this.mac("read key", JSON.stringify([key.project, key.key])); }

  /** A few words this copy has to know after a restart, kept beside the sign-ins because the file is there anyway. */
  recall(name: string): string | undefined {
    const row = this.database.query("SELECT value FROM setting WHERE name = $name").get({ name: `note ${name}` }) as { value: Uint8Array } | null;
    return row ? Buffer.from(row.value).toString("utf8") : undefined;
  }
  note(name: string, text: string): void {
    this.database.query("INSERT OR REPLACE INTO setting VALUES ($name, $value)").run({ name: `note ${name}`, value: Buffer.from(text) });
  }

  /** Removes the sign-ins whose time is over. */
  forget(): void { this.database.query("DELETE FROM sign_in WHERE until <= $now").run({ now: this.now() }); }

  /** Records the consent and returns the authorization code. */
  start(consent: Consent): string {
    this.forget();
    // The least recently used go. A code that was not redeemed yet counts as used when it was made, or the next consent
    // would take it from a program that is about to redeem it.
    if (consent.key.hash !== undefined) this.database.query(`DELETE FROM sign_in WHERE read_key = $key AND id NOT IN
      (SELECT id FROM sign_in WHERE read_key = $key ORDER BY CASE WHEN challenge IS NULL THEN until ELSE until + $longer END DESC LIMIT $most)`)
      .run({ key: this.keyId(consent.key), longer: IDLE_LIFE - CODE_LIFE, most: (consent.most ?? MOST_OF_ONE) - 1 });
    const id = randomBytes(16).toString("base64url");
    const code = this.issue("code", id);
    this.database.query(`INSERT INTO sign_in (id, read_key, client, resource, redirect_uri, challenge, code, until)
      VALUES ($id, $readKey, $client, $resource, $redirectUri, $challenge, $code, $until)`).run({
      id, readKey: this.keyId(consent.key), client: consent.client, resource: this.resource,
      redirectUri: consent.redirectUri, challenge: consent.challenge, code: digest(code), until: this.now() + CODE_LIFE });
    return code;
  }

  /**
   * Code for tokens, once. An attempt that fails uses the code up; a code that comes back after it was used ends
   * the sign-in it began, because two parties then hold it (RFC 6749, section 4.1.2). Under OAuth 2.1
   * (draft-ietf-oauth-v2-1-18, section 10.2), PKCE binds the code so pure 2.1 clients omit redirect_uri on /token;
   * when redirect_uri is sent, it must match the consent's redirect_uri.
   */
  exchange(code: string, client: string, redirectUri: string | null, verifier: string): Tokens | undefined {
    const row = this.row(this.signInOf("code", code));
    if (!row) return undefined;
    if (row.challenge === null) return this.replayed(row, "An authorization code came back after its use");
    if (!same(row.code, digest(code)) || row.client !== client
      || (redirectUri !== null && row.redirect_uri !== redirectUri)
      || digest(verifier).toString("base64url") !== row.challenge) {
      this.remove(row.id);
      return undefined;
    }
    return this.renew(row);
  }

  /**
   * Refresh token for new tokens. Each works once: an older one that comes back ends the sign-in, because a thief
   * or the owner holds a copy (OAuth 2.1, section 4.3.1). The one exception is the request that was just answered:
   * asked again within a minute it gets the same answer, not new tokens, so an answer lost on the way (a restart
   * included) or two Claude processes that refresh at once do not sign their owner out. Both then hold the same next
   * refresh token, and the second use of that one is caught like any other.
   */
  refresh(token: string, client: string): Tokens | undefined {
    const row = this.row(this.signInOf("refresh", token));
    if (!row || row.client !== client) return undefined;
    if (same(row.refresh, digest(token))) return this.renew(row, token);
    const answer = row.repeat_until > this.now() ? this.opened(row.repeat, token) : undefined;
    if (answer === undefined) return this.replayed(row, "A refresh token came back after its use");
    return { ...JSON.parse(answer) as Tokens, expires_in: Math.floor((row.access_until - this.now()) / SECOND) };
  }

  /** An answer locked with the refresh token that asked for it. That token is random and locks one answer only. */
  private locked(answer: string, token: string): Uint8Array {
    const cipher = createCipheriv("aes-256-gcm", Buffer.from(this.mac("repeat", token), "base64url"), Buffer.alloc(12));
    return Buffer.concat([cipher.update(answer, "utf8"), cipher.final(), cipher.getAuthTag()]);
  }
  private opened(locked: Uint8Array | null, token: string): string | undefined {
    if (locked === null) return undefined;
    const bytes = Buffer.from(locked), end = bytes.length - 16;
    const decipher = createDecipheriv("aes-256-gcm", Buffer.from(this.mac("repeat", token), "base64url"), Buffer.alloc(12), { authTagLength: 16 });
    decipher.setAuthTag(bytes.subarray(end));
    try { return Buffer.concat([decipher.update(bytes.subarray(0, end)), decipher.final()]).toString("utf8"); }
    catch { return undefined; /* another token than the one that locked it */ }
  }

  /** The read key an access token stands for, or undefined: unknown, expired, ended, or made for another address. */
  access(token: string): { key: ReadKey; client: string; until: number } | undefined {
    const row = this.row(this.signInOf("access", token));
    if (!row) return undefined;
    const given = digest(token);
    // The token before the last refresh stays good until its own time is over: calls under way still carry it.
    const until = same(row.access, given) ? row.access_until : same(row.earlier_access, given) ? row.earlier_access_until : 0;
    return until > this.now() ? { key: this.keyOf(row)!, client: row.client, until } : undefined;
  }

  /** Ends every sign-in made with a hosted project's read key. */
  endAllOf(hash: string): void {
    this.database.query("DELETE FROM sign_in WHERE read_key = $key").run({ key: HOSTED + hash });
  }

  private keyOf(row: Row): ReadKey | undefined {
    return row.read_key.startsWith(HOSTED) ? { project: "", key: "", hash: row.read_key.slice(HOSTED.length) } : this.keys.get(row.read_key);
  }

  /** Ends the sign-in that a token belongs to; whoever holds one of its tokens, also an old one, may do that (RFC 7009). */
  end(token: string): void {
    const id = this.signInOf("refresh", token) ?? this.signInOf("access", token);
    if (id !== undefined) this.remove(id);
  }

  /** The sign-in of that id while it is good: not over, made for this address, and its read key still configured. */
  private row(id: string | undefined): Row | undefined {
    if (id === undefined) return undefined;
    const row = this.database.query("SELECT * FROM sign_in WHERE id = $id").get({ id }) as Row | null;
    return row && row.until > this.now() && row.resource === this.resource && this.keyOf(row) ? row : undefined;
  }

  /** New tokens for a sign-in; `asked` is the refresh token they are for, none for the first ones. */
  private renew(row: Row, asked?: string): Tokens {
    const access = this.issue("access", row.id), refresh = this.issue("refresh", row.id);
    const tokens: Tokens = { access_token: access, token_type: "Bearer", expires_in: ACCESS_LIFE / SECOND, refresh_token: refresh, scope: SCOPE };
    const now = this.now();
    this.database.query(`UPDATE sign_in SET challenge = NULL, refresh = $refresh, earlier_access = access,
      earlier_access_until = access_until, access = $access, access_until = $accessUntil, repeat = $repeat,
      repeat_until = $repeatUntil, until = $until WHERE id = $id`).run({
      id: row.id, refresh: digest(refresh), access: digest(access), accessUntil: now + ACCESS_LIFE, until: now + IDLE_LIFE,
      repeat: asked === undefined ? null : this.locked(JSON.stringify(tokens), asked), repeatUntil: now + REPEAT_LIFE });
    return tokens;
  }

  private replayed(row: Row, what: string): undefined {
    this.remove(row.id);
    this.report(`Sign-in: ${what}, so that sign-in was ended. Whoever signed in has to do it again.`);
  }

  private remove(id: string): void {
    this.database.query("DELETE FROM sign_in WHERE id = $id").run({ id });
  }
}
