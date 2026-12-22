import { bearerAuthChallengeResponse, getOAuthProtectedResourceMetadataUrl, OAuthError, OAuthErrorCode, oauthMetadataResponse,
  verifyBearerToken, type AuthMetadataOptions, type OAuthMetadata } from "@modelcontextprotocol/server";
import { allowsRedirect, boundedText, ClientRefusal, Clients, DocumentUnavailable, redirectTarget, type Client } from "./clients.js";
import { caller, SHORTEST_KEY, Tries, typedKey } from "./key-check.js";
import { consentPage, refusalPage, type ConsentPage } from "./page.js";
import { SCOPE, SignIns, type ReadKey } from "./store.js";

/** nami's own authorization server for /mcp (docs/specs/sign-in.md, decision 0002). */
export interface SignIn {
  /** The answer to a request for one of the sign-in's own addresses; undefined for any other path. */
  answer(request: Request, url: URL, peer: string | undefined): Promise<Response | undefined>;
  /** The read key the request's access token stands for, or the 401 that tells Claude where to sign in. */
  access(request: Request): Promise<string | Response>;
}

/** What may have to be said to an operator who switches the sign-in on; undefined when nothing stands in its way. */
export function signInProblem(keys: readonly ReadKey[], secured: boolean, stdio: boolean): string | undefined {
  if (stdio) return "serves Streamable HTTP only: stdio has no address to sign in at. Leave out --stdio or the sign-in.";
  if (!secured) return "needs NAMI_OTLP_AUTH_MODE=ApiKey: a sign-in stands for a project's read key, and Unsecured has none.";
  if (keys.length === 0) return "needs a key with the role read in NAMI_OTLP_PROJECT_KEYS: it is what a person types to sign in.";
  const short = keys.find(key => key.key.length < SHORTEST_KEY);
  return short && `puts the read keys behind a page anyone can open, so each needs at least ${SHORTEST_KEY} characters; project '${short.project}' has a shorter one. "openssl rand -hex 32" makes one.`;
}

const FORM_BYTES = 32 * 1024, QUERY_CHARACTERS = 8 * 1024, REGISTRATION_BYTES = 4 * 1024, PAGE_LIFE = 10 * 60_000;
const NO_STORE = { "Cache-Control": "no-store" };

/** An error answer of the token, registration or revocation endpoint (RFC 6749, section 5.2; RFC 7591, section 3.2.2). */
class Refusal extends Error {
  constructor(readonly code: string, message: string, readonly status = 400) { super(message); }
}

/** A parameter that may be there once (RFC 6749, section 3.1). */
function one(parameters: URLSearchParams, name: string): string | null {
  const values = parameters.getAll(name);
  if (values.length > 1) throw new Refusal("invalid_request", `${name} is there more than once.`);
  return values[0] ?? null;
}
function required(parameters: URLSearchParams, name: string): string {
  const value = one(parameters, name);
  if (!value) throw new Refusal("invalid_request", `${name} is missing.`);
  return value;
}
async function form(request: Request): Promise<URLSearchParams> {
  const type = request.headers.get("content-type")?.split(";")[0]?.trim().toLowerCase();
  if (type !== "application/x-www-form-urlencoded") throw new Refusal("invalid_request", "Send application/x-www-form-urlencoded.");
  const text = await boundedText(request.body, FORM_BYTES);
  if (text === undefined) throw new Refusal("invalid_request", "The request is too long.", 413);
  return new URLSearchParams(text);
}
const only = (method: string) => new Response(null, { status: 405, headers: { Allow: method } });

/** The request the consent page was shown for, as the page's form carries it back under nami's seal. */
interface Asked { client: Pick<Client, "id" | "name" | "host">; redirectUri: string; state: string | null; challenge: string; until: number }

export interface SignInOptions {
  /** This copy's address: scheme, host and port. It is the issuer, and /mcp below it is what tokens are for. */
  readonly origin: string;
  /** The file that keeps the sign-ins. */
  readonly path: string;
  readonly keys: readonly ReadKey[];
  /** Whether Railway's proxy is in front, which names the caller in its own way (key-check.ts). */
  readonly onRailway: boolean;
  /** Takes one line for the operator; never a key or a token. */
  report(message: string): void;
}

/** Opens the store and serves the sign-in; throws when the file is no store of sign-ins. */
export function openSignIn({ origin, path, keys, onRailway, report }: SignInOptions): SignIn {
  const resource = new URL("/mcp", origin);
  const signIns = new SignIns(path, resource.href, keys, report);
  const clients = new Clients(signIns);
  const wrongKeys = new Tries(10, 15 * 60_000);
  const metadata: OAuthMetadata = {
    issuer: origin,
    authorization_endpoint: `${origin}/authorize`,
    token_endpoint: `${origin}/token`,
    registration_endpoint: `${origin}/register`,
    revocation_endpoint: `${origin}/revoke`,
    response_types_supported: ["code"],
    response_modes_supported: ["query"],
    grant_types_supported: ["authorization_code", "refresh_token"],
    token_endpoint_auth_methods_supported: ["none"],
    revocation_endpoint_auth_methods_supported: ["none"],
    code_challenge_methods_supported: ["S256"],
    scopes_supported: [SCOPE],
    client_id_metadata_document_supported: true,
    authorization_response_iss_parameter_supported: true,
  };
  // Plain HTTP reaches here for loopback only: main.ts refuses any other public address without TLS.
  const documents: AuthMetadataOptions = { oauthMetadata: metadata, resourceServerUrl: resource, scopesSupported: [SCOPE],
    resourceName: "nami", dangerouslyAllowInsecureIssuerUrl: origin.startsWith("http:") };
  const challenge = { requiredScopes: [SCOPE], resourceMetadataUrl: getOAuthProtectedResourceMetadataUrl(resource) };

  /** A request that names a resource has to mean this copy (RFC 8707); one that names none gets this copy's token. */
  function checkResource(parameters: URLSearchParams): void {
    for (const named of parameters.getAll("resource"))
      if (!URL.canParse(named) || new URL(named).href.replace(/\/$/, "") !== resource.href)
        throw new Refusal("invalid_target", `This nami signs people in for ${resource.href} only.`);
  }

  /** Sends the browser back to the program, with this issuer named (RFC 9207). 303, so that the form is not sent on. */
  function back(asked: Pick<Asked, "redirectUri" | "state">, answer: Record<string, string>): Response {
    const target = new URL(asked.redirectUri);
    for (const [name, value] of Object.entries(answer)) target.searchParams.append(name, value);
    if (asked.state !== null) target.searchParams.append("state", asked.state);
    target.searchParams.append("iss", origin);
    return new Response(null, { status: 303, headers: { ...NO_STORE, Location: target.href, "Referrer-Policy": "no-referrer" } });
  }
  const pageOf = (asked: Asked, request: string): ConsentPage =>
    ({ origin, name: asked.client.name, host: asked.client.host, target: redirectTarget(asked.redirectUri), request });

  /** GET /authorize: checks what the program asks and shows the consent page. It writes nothing. */
  async function ask(url: URL): Promise<Response> {
    if (url.search.length > QUERY_CHARACTERS) return refusalPage(414, "The request is too long.");
    const query = url.searchParams;
    // Until the program and its redirect address are known, an error is told to the person and goes nowhere else.
    let client: Client, redirectUri: string;
    try {
      client = await clients.find(required(query, "client_id"));
      redirectUri = required(query, "redirect_uri");
    } catch (error) {
      if (error instanceof ClientRefusal) return refusalPage(error instanceof DocumentUnavailable ? 503 : 400, error.message);
      if (error instanceof Refusal) return refusalPage(400, error.message);
      throw error;
    }
    if (!allowsRedirect(client, redirectUri)) return refusalPage(400, "The program asks for the answer at an address it did not register.");
    const target = { redirectUri, state: query.get("state") };
    try {
      one(query, "state");
      if (required(query, "response_type") !== "code") throw new Refusal("unsupported_response_type", "Only response_type=code is offered.");
      if (one(query, "code_challenge_method") !== "S256") throw new Refusal("invalid_request", "PKCE with code_challenge_method=S256 is required.");
      const challenge = required(query, "code_challenge");
      if (!/^[\w-]{43}$/.test(challenge)) throw new Refusal("invalid_request", "code_challenge is no SHA-256 in base64url.");
      checkResource(query);
      const asked: Asked = { ...target, client: { id: client.id, name: client.name, host: client.host }, challenge, until: Date.now() + PAGE_LIFE };
      return consentPage(pageOf(asked, signIns.seal("consent", JSON.stringify(asked))));
    } catch (error) {
      if (error instanceof Refusal) return back(target, { error: error.code, error_description: error.message });
      throw error;
    }
  }

  /** POST /authorize: the person's answer. Only nami's own page may send it, and only a read key makes it a yes. */
  async function decide(request: Request, peer: string | undefined): Promise<Response> {
    if (request.headers.get("origin") !== origin) return refusalPage(403, `This form is taken from ${origin} only.`);
    let fields: URLSearchParams, sealed: string, answer: string;
    try {
      fields = await form(request);
      sealed = required(fields, "request");
      answer = required(fields, "answer");
    } catch (error) {
      if (error instanceof Refusal) return refusalPage(error.status, error.message);
      throw error;
    }
    const text = signIns.unseal("consent", sealed);
    const asked = text === undefined ? undefined : JSON.parse(text) as Asked;
    if (!asked || asked.until <= Date.now()) return refusalPage(400, "This page is too old, or it was not made by this nami.");
    if (answer !== "allow") return back(asked, { error: "access_denied", error_description: "The person said no." });
    const who = caller(peer, request.headers, onRailway);
    const wait = wrongKeys.wait(who);
    if (wait > 0) return consentPage(pageOf(asked, sealed), { status: 429, wait, text: `Too many wrong keys. Try again in ${Math.ceil(wait / 60)} minutes.` });
    const key = typedKey(keys, (fields.get("key") ?? "").trim());
    if (!key) {
      wrongKeys.count(who);
      return consentPage(pageOf(asked, sealed), { status: 403, text: "That is not a read key of this nami." });
    }
    return back(asked, { code: signIns.start({ key, client: asked.client.id, redirectUri: asked.redirectUri, challenge: asked.challenge }) });
  }

  /** POST /token: a code or a refresh token for new tokens. */
  async function token(request: Request): Promise<Response> {
    const fields = await form(request);
    const grant = required(fields, "grant_type"), client = required(fields, "client_id");
    if (grant !== "authorization_code" && grant !== "refresh_token") throw new Refusal("unsupported_grant_type", "authorization_code and refresh_token are offered.");
    if (!clients.knows(client)) throw new Refusal("invalid_client", "This program is not registered with this nami.", 401);
    checkResource(fields);
    let tokens;
    if (grant === "authorization_code") {
      const verifier = required(fields, "code_verifier");
      if (!/^[\w.~-]{43,128}$/.test(verifier)) throw new Refusal("invalid_request", "code_verifier has 43 to 128 characters of the unreserved set.");
      tokens = signIns.exchange(required(fields, "code"), client, one(fields, "redirect_uri"), verifier);
    } else {
      const scope = one(fields, "scope");
      if (scope && scope.split(" ").some(name => name !== SCOPE)) throw new Refusal("invalid_scope", `The sign-in covers the scope ${SCOPE}.`);
      tokens = signIns.refresh(required(fields, "refresh_token"), client);
    }
    if (!tokens) throw new Refusal("invalid_grant", "It is unknown, used, expired or ended. Sign in again.");
    return Response.json(tokens, { headers: { ...NO_STORE, Pragma: "no-cache" } });
  }

  /** POST /register: dynamic registration. Nothing is stored (Clients.register). */
  async function register(request: Request): Promise<Response> {
    const text = await boundedText(request.body, REGISTRATION_BYTES);
    if (text === undefined) throw new Refusal("invalid_client_metadata", "The registration is too long.", 413);
    let document: unknown;
    try { document = JSON.parse(text); } catch { throw new Refusal("invalid_client_metadata", "The registration is no JSON."); }
    let client: Client;
    try { client = clients.register(document); } catch (error) {
      if (error instanceof ClientRefusal) throw new Refusal("invalid_redirect_uri", error.message);
      throw error;
    }
    return Response.json({ client_id: client.id, client_id_issued_at: Math.floor(Date.now() / 1000), client_name: client.name,
      redirect_uris: client.redirectUris, grant_types: metadata.grant_types_supported, response_types: ["code"],
      token_endpoint_auth_method: "none", scope: SCOPE }, { status: 201, headers: NO_STORE });
  }

  async function endpoint(request: Request, handle: (request: Request) => Promise<Response>): Promise<Response> {
    if (request.method !== "POST") return only("POST");
    try { return await handle(request); } catch (error) {
      if (!(error instanceof Refusal)) throw error;
      return Response.json({ error: error.code, error_description: error.message }, { status: error.status, headers: NO_STORE });
    }
  }

  return {
    async answer(request, url, peer) {
      switch (url.pathname) {
        case "/authorize":
          return request.method === "GET" ? ask(url) : request.method === "POST" ? decide(request, peer) : only("GET, POST");
        case "/token": return endpoint(request, token);
        case "/register": return endpoint(request, register);
        case "/revoke": return endpoint(request, async sent => {
          signIns.end(required(await form(sent), "token"));
          return new Response(null, { status: 200, headers: NO_STORE });
        });
        default: return oauthMetadataResponse(request, documents);
      }
    },
    async access(request) {
      let key: string | undefined;
      try {
        await verifyBearerToken(request.headers.get("authorization"), { ...challenge, expectedResource: resource, verifier: {
          async verifyAccessToken(bearer) {
            const found = signIns.access(bearer);
            if (!found) throw new OAuthError(OAuthErrorCode.InvalidToken, "The token is unknown, expired or ended.");
            key = found.key.key;
            return { token: bearer, clientId: found.client, scopes: [SCOPE], expiresAt: found.until / 1000, resource };
          } } });
        return key!;
      } catch (error) {
        if (!(error instanceof OAuthError)) report(`Sign-in: ${error instanceof Error ? error.message : "a token could not be checked"}`);
        return bearerAuthChallengeResponse(error, challenge);
      }
    },
  };
}
