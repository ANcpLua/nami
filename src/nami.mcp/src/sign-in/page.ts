import { createHash } from "node:crypto";

const STYLE = `:root{color-scheme:light dark;font:16px/1.5 system-ui,sans-serif}
body{max-width:36rem;margin:6vh auto;padding:0 1.25rem}
h1{font-size:1.4rem;line-height:1.3}h1 img{vertical-align:-.45rem;margin-right:.6rem}h2{font-size:1.1rem;margin:1.75rem 0 .5rem}h3{font-size:1rem;margin:1.25rem 0 .25rem}h3+p{margin-top:0}
li{margin:.35rem 0}code{font:.9em ui-monospace,monospace;overflow-wrap:anywhere}
nav{display:flex;flex-wrap:wrap;gap:.25rem 1.25rem;border-top:1px solid;margin-top:2.5rem;padding-top:.75rem}
pre,.key{font:.85rem/1.5 ui-monospace,monospace;overflow-wrap:anywhere;white-space:pre-wrap;user-select:all;border:1px solid;border-radius:.3rem;padding:.5rem .75rem;margin:.25rem 0 1rem}
dl{display:grid;grid-template-columns:auto 1fr;gap:.35rem 1rem;margin:1.25rem 0}
dt{opacity:.7}dd{margin:0;overflow-wrap:anywhere}
label{display:block;font-weight:600;margin-bottom:.25rem}
input{box-sizing:border-box;width:100%;font:inherit;padding:.5rem}
button{font:inherit;padding:.5rem 1.1rem;margin:1rem .5rem 0 0}
[role=alert]{border-left:.25rem solid #c62828;padding:.25rem .75rem}
.hint{opacity:.75;font-size:.9rem;margin:.25rem 0 0}`;

const HEADERS = {
  "Content-Type": "text/html; charset=utf-8",
  "Cache-Control": "no-store",
  // No script, no frame, nothing loaded but nami's own icon. form-action is left out on purpose: Chrome applies it to every address the
  // answer to the form redirects to, and where Claude's callback goes next is not nami's to list.
  "Content-Security-Policy": `default-src 'none'; img-src 'self'; style-src 'sha256-${createHash("sha256").update(STYLE).digest("base64")}'; base-uri 'none'; frame-ancestors 'none'`,
  "X-Frame-Options": "DENY",
  "X-Content-Type-Options": "nosniff",
  // Not "no-referrer": a browser then sends Origin "null" with the form, and nami takes the form from its own page only.
  // No Cross-Origin-Opener-Policy either: it would cut the window Claude opened from the one that waits for it.
  "Referrer-Policy": "same-origin",
};

export const escaped = (text: string) => text.replace(/[&<>"']/g, character => `&#${character.charCodeAt(0)};`);

export function html(status: number, title: string, body: string, headers: Record<string, string> = {}): Response {
  return new Response(`<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>${escaped(title)}</title><link rel="icon" href="/favicon.ico" sizes="16x16 32x32 48x48"><link rel="icon" href="/favicon.svg" type="image/svg+xml"><style>${STYLE}</style></head><body><main><h1><img src="/favicon.svg" alt="" width="32" height="32">${escaped(title)}</h1>
${body}</main></body></html>
`, { status, headers: { ...HEADERS, ...headers } });
}

export interface ConsentPage {
  /** This copy's address. */
  readonly origin: string;
  /** The program's name, and the site that vouches for it or null. */
  readonly name: string;
  readonly host: string | null;
  /** Where the browser takes the answer, in words. */
  readonly target: string;
  /** The sealed request the form carries back. */
  readonly request: string;
  /** On a hosted copy: what the page says to somebody who has no project yet, and whether there is a sample to look at. */
  readonly newcomer?: string;
  readonly sample?: boolean;
}

/** The page on which a person lets a program read one project, by typing that project's read key. */
export function consentPage(page: ConsentPage, problem?: { status: number; text: string; wait?: number }): Response {
  return html(problem?.status ?? 200, page.host === null ? "Let a program read this nami?" : `Let ${page.name} read this nami?`, `
${problem ? `<p role="alert">${escaped(problem.text)}</p>` : ""}
<dl><dt>Program</dt><dd>${escaped(page.name)}</dd>
<dt>Vouched for by</dt><dd>${page.host === null ? "nobody: the name above is the program’s own word" : escaped(page.host)}</dd>
<dt>Answer goes to</dt><dd>${escaped(page.target)}</dd>
<dt>This nami</dt><dd>${escaped(page.origin)}</dd>
<dt>It may</dt><dd>read the traces, metrics, logs and sessions of the one project ${page.newcomer === undefined ? "whose key you type" : "you choose here"}. The program cannot change, delete or send anything.</dd>
<dt>Until</dt><dd>30 days pass without use, or the project ${page.newcomer === undefined ? "gets another read key" : "is deleted"}.</dd></dl>
<p class="hint">Go on only if you started this yourself, in Claude, a moment ago.</p>
${page.sample ? `<h2>Only looking?</h2>
<form method="post" action="/authorize"><input type="hidden" name="request" value="${escaped(page.request)}">
<p>Ask about a made-up web shop first. nami writes its telemetry itself, and everybody who tries nami looks at the same shop. You send nothing.</p>
<button name="answer" value="sample">Try it with sample data</button></form>` : ""}
${page.newcomer === undefined ? "" : `<h2>For your own programs</h2>
<form method="post" action="/authorize"><input type="hidden" name="request" value="${escaped(page.request)}">
${page.newcomer}
<button name="answer" value="create">Create a project</button></form>
<h2>You have a project</h2>`}
<form method="post" action="/authorize">
<input type="hidden" name="request" value="${escaped(page.request)}">
<label for="key">The project’s read key</label>
<input id="key" name="key" type="password" autocomplete="current-password" autocapitalize="off" spellcheck="false" required${page.newcomer === undefined ? " autofocus" : ""}>
<p class="hint">${page.newcomer === undefined ? "The key with the role “read” in NAMI_OTLP_PROJECT_KEYS. The Railway template keeps it in the variable NAMI_READ_KEY."
    : "It begins with nami_read_. nami showed it once, when the project was created."}</p>
<button name="answer" value="allow">Connect</button><button name="answer" value="deny" formnovalidate>Cancel</button>
</form>
`, problem?.wait ? { "Retry-After": String(problem.wait) } : {});
}

/** A page for what cannot go back to the program, because nami does not know where that would send the person. */
export function refusalPage(status: number, text: string): Response {
  return html(status, "nami cannot sign you in", `<p>${escaped(text)}</p>
<p class="hint">Start again from Claude. If it says the same, remove the connector there and add it anew.</p>
`);
}
