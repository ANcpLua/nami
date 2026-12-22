import { Tries } from "./key-check.js";
import type { SignIns } from "./store.js";

/** The program that asks for access. */
export interface Client {
  readonly id: string;
  readonly name: string;
  /** The site that vouches for the program: the host its document came from. Null when it only told us its name. */
  readonly host: string | null;
  readonly redirectUris: readonly string[];
}

/** Why a client is not accepted. */
export class ClientRefusal extends Error {}
/** Claude's own document could not be used just now; asking again may help. */
export class DocumentUnavailable extends ClientRefusal {}

/** Where Claude's hosted apps take the code (claude.com/docs/connectors/building/authentication, read 2026-12-22). */
const HOSTED_CALLBACK = "https://claude.ai/api/mcp/auth_callback";
/**
 * The client ID metadata documents nami reads, and the only addresses it ever asks on behalf of a stranger: Claude's
 * hosted apps and Claude Code (both read 2026-12-22). nami serves Claude only (decision 0004), and a fixed list
 * leaves nothing to point at an address of someone's choice.
 */
const DOCUMENTS: ReadonlySet<string> = new Set([
  "https://claude.ai/oauth/mcp-oauth-client-metadata", "https://claude.ai/oauth/claude-code-client-metadata"]);
const DOCUMENT_BYTES = 5 * 1024, DOCUMENT_WAIT_MS = 5000;
const MINUTE = 60_000, DAY = 24 * 60 * MINUTE;
const LOOPBACK: ReadonlySet<string> = new Set(["localhost", "127.0.0.1", "[::1]"]);

function loopbackUrl(text: string): URL | undefined {
  let url: URL;
  try { url = new URL(text); } catch { return undefined; }
  return url.protocol === "http:" && LOOPBACK.has(url.hostname) && !url.username && !url.password && !text.includes("#") ? url : undefined;
}

/** Where a redirect goes, as a person should read it. */
export function redirectTarget(redirectUri: string): string {
  const { host } = new URL(redirectUri);
  return loopbackUrl(redirectUri) ? `a program on this computer (${host})` : host;
}

/**
 * A redirect address is accepted as the client registered it, character by character. The exception is a program on
 * the person's own computer, which listens on another port each time (RFC 8252, section 7.3): the port may differ.
 */
export function allowsRedirect(client: Client, redirectUri: string): boolean {
  const asked = loopbackUrl(redirectUri);
  return client.redirectUris.some(registered => {
    if (registered === redirectUri) return true;
    const own = asked && loopbackUrl(registered);
    return own !== undefined && own.hostname === asked!.hostname && own.pathname === asked!.pathname && own.search === asked!.search;
  });
}

const texts = (value: unknown): value is string[] => Array.isArray(value) && value.every(item => typeof item === "string");
/** Where a program that registered itself may have its codes sent: Claude's callback or the person's own computer. */
const registrable = (uri: string) => uri === HOSTED_CALLBACK || loopbackUrl(uri) !== undefined;
/** A name is text for a person: no control or direction characters, and short. */
const readable = (name: string) => name.replace(/[\p{C}\p{Zl}\p{Zp}]/gu, "").trim().slice(0, 60);

/** The clients of one copy: Claude's two documents, and registrations that the client itself keeps. */
export class Clients {
  /** The last good answer for each document: fresh until `until`, and good for want of a newer one until `last`. */
  private readonly documents = new Map<string, { client: Client; until: number; last: number }>();
  private readonly reading = new Map<string, Promise<Client>>();
  /** Strangers can ask for a document at will, so while claude.ai has no good answer nami asks ten times a minute. */
  private readonly attempts: Tries;
  constructor(private readonly signIns: SignIns, private readonly now: () => number = Date.now) {
    this.attempts = new Tries(10, MINUTE, now);
  }

  /** The client of that id, or a ClientRefusal. */
  async find(id: string): Promise<Client> {
    if (DOCUMENTS.has(id)) return this.document(id);
    if (id.startsWith("https://")) throw new ClientRefusal("nami reads the client documents of Claude only.");
    const text = id.startsWith("nami_client_") ? this.signIns.unseal("client", id.slice("nami_client_".length)) : undefined;
    if (text === undefined) throw new ClientRefusal("This program is not registered with this nami.");
    const [name, redirectUris] = JSON.parse(text) as [string, string[]];
    // Asked again although the seal says nami wrote it: whoever once read the store could make that seal.
    return { id, name, host: null, redirectUris: redirectUris.filter(registrable) };
  }

  /** Whether an id is one this copy could have accepted, without reading a document. */
  knows(id: string): boolean {
    return DOCUMENTS.has(id) || (id.startsWith("nami_client_") && this.signIns.unseal("client", id.slice("nami_client_".length)) !== undefined);
  }

  /**
   * Dynamic registration (RFC 7591). The id is the registration itself under nami's seal, so nami stores nothing and
   * a flood of registrations leaves nothing behind. Codes go to Claude's callback or to the person's own computer.
   */
  register(document: unknown): Client {
    const { redirect_uris: redirectUris, client_name: name } = (typeof document === "object" && document !== null ? document : {}) as Record<string, unknown>;
    if (!texts(redirectUris) || redirectUris.length < 1 || redirectUris.length > 5)
      throw new ClientRefusal("redirect_uris must be a list of one to five addresses.");
    if (!redirectUris.every(uri => uri.length <= 200 && registrable(uri)))
      throw new ClientRefusal(`A redirect address must be ${HOSTED_CALLBACK} or http on localhost, 127.0.0.1 or [::1].`);
    const shown = (typeof name === "string" ? readable(name) : "") || "a program without a name";
    return { id: `nami_client_${this.signIns.seal("client", JSON.stringify([shown, redirectUris]))}`, name: shown, host: null, redirectUris };
  }

  private async document(id: string): Promise<Client> {
    const kept = this.documents.get(id), now = this.now();
    if (kept && kept.until > now) return kept.client;
    // Everybody who asks while the document is being read shares the one request. Whoever finds the last answer at
    // hand gets that and does not wait, so claude.ai may be slow or out of order for a day without anybody noticing.
    let reading = this.reading.get(id);
    if (!reading && this.attempts.wait(id) === 0) {
      reading = this.read(id).finally(() => this.reading.delete(id));
      this.reading.set(id, reading);
    }
    if (kept && kept.last > now) {
      reading?.catch(() => { /* the kept answer serves; the next request tries again */ });
      return kept.client;
    }
    if (!reading) throw new DocumentUnavailable(`nami asked for ${id} several times without a good answer. Try again in a minute.`);
    return reading;
  }

  private async read(id: string): Promise<Client> {
    this.attempts.count(id);
    const refuse = (why: string) => new DocumentUnavailable(`The client document ${id} ${why}.`);
    let response: Response, text: string | undefined;
    try {
      // A redirect is an answer like any other that is not 200: nami asks the address on its list and no further one.
      response = await fetch(id, { redirect: "manual", credentials: "omit", headers: { accept: "application/json" }, signal: AbortSignal.timeout(DOCUMENT_WAIT_MS) });
      text = await boundedText(response.body, DOCUMENT_BYTES);
    } catch { throw refuse("could not be read"); }
    if (response.status !== 200) throw refuse(`was answered with status ${response.status}`);
    if (text === undefined) throw refuse("is too long");
    let value: unknown;
    try { value = JSON.parse(text); } catch { throw refuse("is not JSON"); }
    const document = (typeof value === "object" && value !== null ? value : {}) as Record<string, unknown>;
    const { client_id: own, client_name: name, redirect_uris: redirectUris } = document;
    if (own !== id) throw refuse("names another client_id");
    if (typeof name !== "string" || readable(name) === "" || !texts(redirectUris) || redirectUris.length === 0)
      throw refuse("lacks client_name or redirect_uris");
    // A client that proves itself with a key pair would be taken here without that proof.
    const method = document.token_endpoint_auth_method, methods = document.token_endpoint_auth_methods_supported;
    if ("client_secret" in document || (method !== undefined && method !== "none" && !(texts(methods) && methods.includes("none"))))
      throw refuse("asks for a client authentication nami does not have");
    const client: Client = { id, name: readable(name), host: new URL(id).host,
      redirectUris: redirectUris.filter(uri => loopbackUrl(uri) !== undefined || (URL.canParse(uri) && new URL(uri).protocol === "https:")) };
    const age = Number(/(?:^|[\s,])max-age=(\d{1,9})/i.exec(response.headers.get("cache-control") ?? "")?.[1] ?? 0) * 1000;
    const now = this.now();
    const until = now + Math.min(Math.max(age, MINUTE), DAY);
    this.documents.set(id, { client, until, last: until + DAY });
    return client;
  }
}

/** The text of a body, or undefined once it is longer than `limit` bytes; the rest is not read. */
export async function boundedText(body: ReadableStream<Uint8Array> | null, limit: number): Promise<string | undefined> {
  const chunks: Uint8Array[] = [];
  let size = 0;
  if (body) for await (const chunk of body as unknown as AsyncIterable<Uint8Array>) {
    size += chunk.byteLength;
    if (size > limit) return undefined;
    chunks.push(chunk);
  }
  return Buffer.concat(chunks).toString("utf8");
}
