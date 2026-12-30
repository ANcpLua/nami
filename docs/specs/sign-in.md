# Sign-in on `/mcp`

Status: built, 2026-12-22, off by default. It carries out
[decision 0002](../decisions/0002-sign-in-is-built-into-nami.md). The choices below were made by the agent that built it;
each names its reason, so that whoever changes one knows what it held up.

For whom: whoever runs a copy of nami that Claude should reach on the web or in the desktop app, and whoever changes
`src/nami.mcp/src/sign-in/`.

## What it does

`NAMI_SIGN_IN=on` makes `nami-mcp` the authorization server for its own `/mcp`. Claude finds it from the `401`, the
person types the read key of a project into nami's consent page, and Claude gets tokens that read this one project at this
one address. A request with a key in `x-otlp-api-key` is judged by its key as before, with the sign-in on or off. Off,
none of the addresses below exists.

nami starts with the sign-in on only if `NAMI_OTLP_AUTH_MODE` is `ApiKey`, it serves HTTP, there is a key with the role
`read`, and every such key has at least 32 characters. Otherwise it says in one line what is missing and stops.

| Address | What answers |
| --- | --- |
| `/mcp` without a good token | `401` with `WWW-Authenticate: Bearer … scope="read", resource_metadata="…"` |
| `/.well-known/oauth-protected-resource/mcp` | Protected-resource metadata (RFC 9728) |
| `/.well-known/oauth-authorization-server` | Authorization-server metadata (RFC 8414) |
| `/authorize` | The consent page, and the form it sends |
| `/token` | Code or refresh token for new tokens |
| `/register` | Dynamic client registration (RFC 7591) |
| `/revoke` | Revocation (RFC 7009) |

This copy's address is `NAMI_PUBLIC_URL`, or `https://` and Railway's `RAILWAY_PUBLIC_DOMAIN`, or, for a copy that listens
on loopback without either, `http://127.0.0.1:<port>` (or `[::1]` or `localhost`, when `NAMI_BIND_ADDRESS` says so). It is
the issuer, and with `/mcp` the resource. No document takes it from the request's `Host`, so Claude has to be given this
very address: a copy at `127.0.0.1` cannot be signed in to as `localhost`.

## What Claude needs, read again on 2026-12-22

- Hosted Claude (web, desktop, mobile, Cowork) takes the code at `https://claude.ai/api/mcp/auth_callback`; Claude Code
  at `http://localhost:<port>/callback`, on another port each time
  ([Anthropic, connector authentication](https://claude.com/docs/connectors/building/authentication)).
- Claude uses its client ID metadata document when the server's metadata has `client_id_metadata_document_supported: true`
  and `none` among its token endpoint methods, and registers dynamically otherwise (same page). The page links Claude
  Code's document; the hosted apps' document is not named there. Both exist and were read:
  `https://claude.ai/oauth/claude-code-client-metadata` and `https://claude.ai/oauth/mcp-oauth-client-metadata`.
- Refresh tokens rotate for public clients, a dead one is answered `invalid_grant`, and Claude refreshes up to five
  minutes early (same page). What Claude does when two refreshes meet or an answer is lost is not said there.
- The MCP specification of 2026-07-28 asks for the audience check, `iss` in the answer (RFC 9207), S256, exact redirect
  addresses with the loopback port free, and calls dynamic registration deprecated
  ([authorization](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization)).
- `@modelcontextprotocol/server` 2.6.0 has the resource side: the bearer check, the `401` and the two documents. nami uses
  those. It has no authorization server; that part is nami's own.

## Choices

**The consent page asks for the project's read key.** The person who deployed the copy already holds it, it names exactly
one project, and it needs no second kind of account or secret. The token stands for that key: nami looks the key up at each
call and hands it to the engine, which checks its role again. Replace the key and every sign-in made with it stops; were
the old key configured again, those not older than 30 days would work again. Accounts, which decision 0003 needs for the
hosted service, would come on top.

**Read keys need 32 characters.** The page is open to the Internet, and `/mcp` itself has always told a right key from a
wrong one, so the key itself has to withstand guessing. 32 random characters do; 32 is what Railway's `${{secret(32)}}`
makes. nami checks the length, not whether they are random. Beside that, ten wrong keys from one caller close the page to
this caller until a quarter of an hour after the first of them. The count is per caller, not for all, because a stranger could otherwise lock the
owner out. Behind a proxy the caller is the last entry of `X-Forwarded-For`, on Railway `X-Real-IP` and on Fly.io `Fly-Client-IP`, believed only from
a private network address. Any other proxy therefore has to set `X-Forwarded-For` itself; in nginx that is
`proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;`. Behind one that does not, all callers count as one or name
themselves, and the length of the key is what is left.

**Only Claude's two documents are read.** nami serves Claude only
([decision 0004](../decisions/0004-nami-serves-claude-only.md)), so the list of documents is fixed in the code. A stranger can
then make nami ask for nothing else: not an address of their choice, not a third page of claude.ai. Redirects are not
followed, 5 KB and 5 seconds are the bounds, one request at a time serves everybody who waits, and there are ten a minute
at most for each document. A good answer is fresh for as long as it says (a minute to a day), and serves for a day longer
while claude.ai has no better one. The redirect addresses come from the document, so Claude may change its callback without
a new nami; a third document needs one.

**A registration is stored by the client, not by nami.** The `client_id` is the registration itself under nami's seal
(HMAC-SHA-256), so a flood of registrations leaves nothing behind and pushes nobody out. A registered program may
have its code sent to Claude's callback or to a program on the person's own computer, nowhere else, which nami checks again
at each use, and the page says that nobody vouches for its name.

**Nothing is written before a key was typed.** The request that the page was shown for travels in the page's form under the
same kind of seal, for ten minutes. A row in the store begins with a consent and keeps a fixed size until it ends.

**The form is taken from nami's own page.** The browser's `Origin` has to be this copy's address. No cookie is involved:
there is no session that a foreign page could use, because each consent carries the key. The page has no script, loads
nothing but nami's own icon and refuses to be framed. Its policy leaves out `form-action`, because Chrome applies that to every address the
answer is redirected to, and where Claude's callback goes next is not nami's to list.

**Tokens are random, and the store keeps their hashes.** Whoever reads the store finds no token, code or key in it. They do
find the secret of nami's seals, with which they could test guesses of a read key at their own speed (32 random characters
withstand that) and end sign-ins, but not make a token that opens `/mcp` or a program that has codes sent elsewhere. Signed
tokens would need no lookup, but could not be ended before their time.

**Everything that comes back twice ends the sign-in.** A code or a refresh token that is used again means that two parties
hold it. One case is excepted: the refresh that was just answered, asked again within a minute, gets the same answer
again. Without that, an answer lost on the way, in a redeploy for example, or two Claude processes refreshing at once would
sign the person out. The store keeps that answer encrypted with the refresh token that asked for it, which it does not have,
until the next refresh replaces it: somebody with that used token and the store file could read the tokens in it.
A thief who repeats a refresh within that minute gets the same tokens as the owner. From then on the sign-in ends as soon as
one of the two uses a refresh token more than a minute after the other did; one who keeps within the minute every time is not
noticed. A token ends in the store's seal, so an id read in a browser's history ends nothing.

**The sign-ins lie beside the telemetry store**, in `<NAMI_DATA_PATH>.sign-in`, one SQLite file for the owner's eyes
only (mode 0600), so the volume that keeps the telemetry keeps them too. The engine's lock on the store makes sure that one
nami writes it. Opened under another address, a cloned volume for example, none of its sign-ins works.

**One scope, `read`.** All eleven tools read, and a token covers one project; there is nothing smaller to ask for.

## How long things last

| Thing | Life | Reason |
| --- | --- | --- |
| Consent page | 10 minutes; 30 for the page of a hosted copy that shows new keys | Time to find the key, or to save the keys and copy the settings |
| Code | 5 minutes, one use | `claude mcp login --no-browser` has a person paste the address back |
| Access token | 60 minutes | Short, and Claude refreshes by itself; after a refresh the earlier one lasts out its hour, for calls under way |
| Refresh token | one use | Rotation, required for public clients |
| Sign-in | 30 days without a refresh | A connector nobody uses closes by itself |

A person ends a sign-in with `claude mcp logout` (it calls `/revoke`), or for all programs at once by replacing the read key.

## What proves it

- `tests/Nami.EndToEndTests/SignIn` runs the published `nami-mcp` and engine: the path once with the .NET MCP SDK's own
  OAuth client, by registration and by document, and each refusal step by step. claude.ai is played by a local TLS server
  that the binary reaches through `HTTPS_PROXY`; the product has no switch for tests.
- `SignInClockTests` covers what the published host cannot show: the lives above with a clock that is turned, claude.ai out
  of order for a day, whom a wrong key counts against, and what a reader of the store can forge.
- An independent reviewer in a fresh context attacked the first version, before the pull request (#114), on 2026-12-22 with running copies. It got at no
  telemetry without a key or a consent. It found eight weaknesses; seven are fixed and tested, the log line for an
  unreadable store at `/mcp` without a test of its own (a limiter that a
  forwarded header could bypass or turn on the owner, redirect addresses not checked again for a sealed registration,
  requests to claude.ai without end while it was out of order, sign-ins ended by an id alone, a lost refresh answer across a
  restart, silent or unreadable failures of the store, a name that blurred the page's warning), and the eighth, `localhost`
  against `127.0.0.1`, is stated above. Its re-check of the fixes found them good and named the two limits stated above: a
  proxy without `X-Forwarded-For`, and the encrypted answer that stays until the next refresh.
- Claude Code, for real: see "Tried by hand" below.

## Tried by hand

2026-12-22, macOS arm64, the AOT-compiled `nami-mcp` at `http://127.0.0.1:5177`, Claude Code 2.1.354, the consent page in a
headless Chrome: `claude mcp login` identified itself with the claude.ai document, sent `scope=read` and
`resource=http://127.0.0.1:5177/mcp`, and was signed in; `claude mcp list` said connected; `claude -p` called
`sources_status`. With the access token set to expired in the store, the next `claude mcp list` refreshed it and
connected. `claude mcp logout` removed the sign-in from the store.

## Open

- Claude on the web and in the desktop app have not been tried: they need a copy at a public HTTPS address.
- nami has no list of its sign-ins, so a person cannot end one that Claude no longer shows, except by replacing the read key.
- A stream that a client opened with `subscriptions/listen` stays open after its token has ended. The reviewer saw only
  keep-alives on it; nami's tools answer by request, and each request is checked.
