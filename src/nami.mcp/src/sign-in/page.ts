import { createHash } from "node:crypto";

// One look for every page, by Neon (Gemini), 23 December 2026: calm paper, hairlines, and nami's wave as the only colour. Light and
// dark follow the system; nothing is fetched for it.
const STYLE = `:root{color-scheme:light dark;--bg:light-dark(#f8f9f7,#0c1015);--surface:light-dark(#fff,#131921);--surface-2:light-dark(#f2f4f0,#1a222d);--ink:light-dark(#11161b,#edf1f5);--muted:light-dark(#4b5562,#98a4b3);--line:light-dark(#e3e6e1,#1e2733);--line-strong:light-dark(#c8cec6,#324052);--accent:light-dark(#036094,#63c7fa);--button:light-dark(#11161b,#e7edf3);--on-button:light-dark(#fff,#0b1117);--alert:light-dark(#b91c1c,#f87171);--deep:light-dark(#e6f1f7,#0b1b29);--sea:light-dark(#036094,#7dd3fc);--foam:light-dark(#0a7ab8,#bae6fd);--mono:ui-monospace,SFMono-Regular,Menlo,monospace}
*,*::before,*::after{box-sizing:border-box}
body{position:relative;margin:0;min-height:100dvh;overflow-x:clip;background:linear-gradient(var(--bg) 35%,var(--deep)) var(--bg);color:var(--ink);font:16px/1.6 system-ui,-apple-system,"Segoe UI",sans-serif;-webkit-font-smoothing:antialiased}
.page{max-width:42rem;margin:0 auto;padding:clamp(1.75rem,6vh,3.75rem) clamp(1.15rem,5vw,2rem) 2.5rem}.narrow{max-width:31rem}
header{display:flex;align-items:center;justify-content:space-between;gap:1rem;margin-bottom:clamp(1.75rem,5vh,3.25rem)}.narrow header{margin-bottom:1.75rem}
.brand{display:inline-flex;align-items:center;gap:.65rem;margin:0;color:inherit;text-decoration:none;font-size:1.0625rem;font-weight:600;letter-spacing:-.015em}.brand img{display:block}
.pill{padding:.22rem .65rem;border:1px solid var(--line);border-radius:999px;background:var(--surface);font-size:.8125rem;font-weight:500;color:var(--muted)}
h1{margin:0;font-size:clamp(1.9rem,5vw,2.55rem);font-weight:600;line-height:1.13;letter-spacing:-.03em;text-wrap:balance}h1 span{display:block;text-wrap:balance}.narrow h1{font-size:clamp(1.55rem,5vw,1.9rem);line-height:1.18}
h2{margin:2.25rem 0 .5rem;font-size:1.125rem;font-weight:600;letter-spacing:-.01em}h3{margin:1.25rem 0 .25rem;font-size:1rem;font-weight:600}h3+p{margin-top:0}li{margin:.35rem 0}
.lead{margin:.95rem 0 0;max-width:34rem;font-size:1.0625rem;color:var(--muted);text-wrap:pretty}.narrow .lead{margin-top:.5rem;font-size:.96875rem}
a{color:var(--accent);text-underline-offset:.22em}a:hover{color:var(--ink)}
code{font-family:var(--mono);font-size:.9em;overflow-wrap:anywhere}
pre,.key{margin:.65rem 0;padding:.75rem .9rem;background:var(--surface-2);border:1px solid var(--line);border-radius:8px;font:.825rem/1.55 var(--mono);white-space:pre-wrap;overflow-wrap:anywhere;user-select:all}
button,.button{display:block;width:100%;padding:.82rem 1.1rem;border:1px solid var(--line-strong);border-radius:9px;background:var(--surface-2);color:var(--ink);font-family:inherit;font-size:.95rem;font-weight:600;line-height:1.25;text-align:center;text-decoration:none;cursor:pointer;transition:background-color .15s,border-color .15s}button:hover{border-color:var(--ink)}
.go{border-color:transparent;background:var(--button);color:var(--on-button)}.go:hover{border-color:transparent;background:var(--accent);color:var(--on-button)}
.button{display:inline-block;width:auto;padding:1rem 2.1rem;margin-top:1.85rem;font-size:1.05rem}
.center{text-align:center}.center header{justify-content:center;margin-bottom:clamp(2rem,7vh,4rem)}.center .brand{flex-direction:column;gap:.35rem}.center .brand img{width:88px;height:88px}.center nav{justify-content:center;position:absolute;left:0;right:0;bottom:1.5rem;margin:0}.center.page{padding-top:clamp(3rem,16vh,11rem);padding-bottom:12rem}
.dive{position:relative;display:inline-block;isolation:isolate}.dive .button{position:relative;overflow:hidden;isolation:isolate}.dive .button:hover{background:var(--button)}.dive .button:active{transform:scale(.97)}
.dive .water{position:absolute;z-index:-1;left:0;bottom:0;width:200%;height:118%;transform:translateY(104%);transition:transform .8s cubic-bezier(.2,.8,.2,1)}.dive .button:is(:hover,:focus-visible) .water{transform:none}.water path{animation:drift 2.4s linear infinite;fill:var(--sea)}.water path:first-child{animation-duration:3.7s;fill:var(--foam)}
.fin{position:absolute;z-index:-1;left:10%;bottom:calc(100% - 1.85rem - 2px);width:1.9rem;fill:var(--sea);transform:translateY(110%)}.dive:hover .fin{animation:swim 2.8s ease-in-out infinite}
.drops{position:absolute;z-index:-1;inset:0;width:100%;height:100%;overflow:visible;fill:var(--sea)}.drops circle{opacity:0}.dive:active .drops circle{animation:splash .5s ease-out}
.tide{position:absolute;z-index:-1;left:0;bottom:0;width:200%;height:8.5rem;fill:var(--sea);opacity:.08;pointer-events:none}.tide path{animation:drift 26s linear infinite}.tide path:first-child{animation-duration:38s;animation-direction:reverse}
@keyframes drift{to{transform:translateX(-25%)}}@keyframes swim{0%{transform:translate(0,110%)}22%{transform:translate(1.6rem,8%)}78%{transform:translate(6rem,8%)}100%{transform:translate(7.6rem,110%)}}@keyframes splash{0%{opacity:1;transform:translateY(0)}100%{opacity:0;transform:translateY(-2.6rem)}}
.quiet{width:auto;padding:.42rem .9rem;border-radius:8px;background:transparent;font-size:.84rem;font-weight:500}
summary{display:flex;align-items:center;gap:.6rem;list-style:none;cursor:pointer;font-weight:500;user-select:none}summary::-webkit-details-marker{display:none}
summary::after{content:"";flex:none;width:.42rem;height:.42rem;border:solid var(--muted);border-width:0 1.5px 1.5px 0;transform:translateY(-2px) rotate(45deg);transition:transform .15s}[open]>summary::after{transform:translateY(2px) rotate(225deg)}
.plain{margin-top:1.05rem}.plain>summary{display:inline-flex;font-size:.9rem;font-weight:400;color:var(--muted)}.plain>summary:hover{color:var(--ink)}
.box,.sheet{margin-top:.7rem;border:1px solid var(--line);border-radius:14px;background:var(--surface);overflow:hidden}.box{padding:1rem 1.15rem}.box p{margin:0 0 .65rem;font-size:.9rem;color:var(--muted)}.box pre{margin:0}
.sheet{margin-top:1.5rem}.sheet+.sheet{margin-top:.85rem}.sheet>*{padding:1.2rem 1.25rem;border-bottom:1px solid var(--line)}.sheet>:last-child{border-bottom:0}.sheet h2{margin:0 0 .5rem;font-size:1rem}
.sheet>details{padding:0}.sheet>details>summary{justify-content:space-between;padding:1rem 1.25rem;font-size:.9375rem}.sheet>details>summary:hover{background:var(--surface-2)}.sheet>details>div{padding:.15rem 1.25rem 1.25rem}.sheet summary span{margin-left:auto;font-size:.84rem;font-weight:400;color:var(--muted)}
.hint{margin:.65rem 0 0;font-size:.875rem;line-height:1.5;color:var(--muted);text-wrap:pretty}
.facts,.rows{margin:0}.facts{margin-top:clamp(2.25rem,5.5vh,3rem);border-top:1px solid var(--line)}.facts div,.rows div{display:grid;grid-template-columns:6.5rem 1fr;gap:.25rem 1.25rem;padding:.92rem 0;border-bottom:1px solid var(--line);align-items:baseline;font-size:.95rem}
.rows div{padding:.55rem 0;font-size:.84rem}.rows :last-child{border-bottom:0}dt{color:var(--muted);font-size:.875rem}.rows dt{font-size:inherit}dd{margin:0;overflow-wrap:anywhere;text-wrap:pretty}
label{display:block;margin:.25rem 0 .4rem;font-size:.875rem;font-weight:600}
input{display:block;width:100%;padding:.72rem .85rem;border:1px solid var(--line-strong);border-radius:9px;background:var(--bg);color:var(--ink);font:.9375rem/1.4 var(--mono)}[type=password]~button{margin-top:.9rem}
[role=alert]{margin:1.25rem 0 0;padding:.75rem 1rem;border:1px solid var(--alert);border-left-width:3px;border-radius:8px;background:var(--surface);font-size:.9rem}
footer{margin-top:1.4rem;font-size:.84rem;color:var(--muted)}footer form{display:flex;flex-wrap:wrap;align-items:center;justify-content:space-between;gap:.5rem .75rem;margin-top:.8rem;padding-top:.8rem;border-top:1px solid var(--line)}footer p{margin:0}
nav{display:flex;flex-wrap:wrap;gap:.55rem 1.45rem;margin-top:clamp(1.85rem,4.5vh,2.5rem);font-size:.875rem}nav a{color:var(--muted);text-decoration:none}nav a:hover{text-decoration:underline}
:focus-visible{outline:2px solid var(--accent);outline-offset:3px;border-radius:4px}.sheet summary:focus-visible{outline-offset:-2px}
@keyframes pass{0%,58%{transform:translate(0,110%)}68%{transform:translate(1.6rem,8%)}88%{transform:translate(6rem,8%)}96%,100%{transform:translate(7.6rem,110%)}}@keyframes swell{0%,58%,100%{transform:translateY(104%)}70%,88%{transform:translateY(62%)}}
@media (hover:none){.fin{animation:pass 7s ease-in-out 1.2s infinite}.dive .water{animation:swell 7s ease-in-out 1.2s infinite}.dive .button:active .water{animation:none;transform:none}}
@media (max-width:520px){.facts div{grid-template-columns:5.25rem 1fr;gap:.25rem .85rem}}
@media (prefers-reduced-motion:reduce){*,*::before,*::after{transition:none;animation:none!important}}`;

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

/** How a page differs from the others: a column for a form or for reading, one thing in the middle, whether the brand leads to a start page, a word beside it, what stands below the content. */
export interface Layout { readonly narrow?: boolean; readonly center?: boolean; readonly home?: boolean; readonly mark?: string; readonly footer?: string }

export function html(status: number, title: string, body: string, headers: Record<string, string> = {}, { narrow = true, center = false, home = false, mark, footer }: Layout = {}): Response {
  return new Response(`<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>${escaped(title.replaceAll("\n", " "))}</title><link rel="icon" href="/favicon.ico" sizes="16x16 32x32 48x48"><link rel="icon" href="/favicon.svg" type="image/svg+xml"><style>${STYLE}</style></head>
<body><div class="page${narrow ? " narrow" : ""}${center ? " center" : ""}"><header><${home ? `a href="/"` : "p"} class="brand"><img src="/favicon.svg" alt="" width="30" height="30">nami</${home ? "a" : "p"}>${mark ? `<span class="pill">${escaped(mark)}</span>` : ""}</header>
<main><h1>${title.includes("\n") ? title.split("\n").map(line => `<span>${escaped(line)}</span>`).join(" ") : escaped(title)}</h1>
${body}</main>${footer ? `
<footer>${footer}</footer>` : ""}</div></body></html>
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

/**
 * The page on which a person lets a program read one project: on a hosted copy with one of two buttons, everywhere by typing the
 * project's read key. It is the first thing a stranger sees of nami, so it says what they need to decide and folds away the rest.
 * What tells a false program from a true one is never folded away: a name that nobody vouches for stands above everything else.
 */
export function consentPage(page: ConsentPage, problem?: { status: number; text: string; wait?: number }): Response {
  const { host, newcomer } = page, name = escaped(page.name), target = escaped(page.target), own = newcomer === undefined;
  const form = (body: string) => `<form method="post" action="/authorize"><input type="hidden" name="request" value="${escaped(page.request)}">${body}</form>`;
  const key = form(`
<label for="key">The project’s read key</label>
<input id="key" name="key" type="password" autocomplete="current-password" autocapitalize="off" spellcheck="false" required${own ? " autofocus" : ""}>
<p class="hint">${own ? "The key with the role “read” in NAMI_OTLP_PROJECT_KEYS. The Railway template keeps it in the variable NAMI_READ_KEY."
    : "It begins with <code>nami_read_</code>. nami showed it once, when the project was created."}</p>
<button class="go" name="answer" value="allow">Connect</button>`);
  return html(problem?.status ?? 200, host === null ? "Connect a program to nami" : `Connect ${page.name} to nami`, `
<p class="lead">It can only read. It cannot change, delete or send anything.</p>
${problem ? `<p role="alert">${escaped(problem.text)}</p>` : ""}
${host === null ? `<p role="alert">This program calls itself “${name}”, and nobody vouches for that. The answer goes to ${target}. Go on only if you started it yourself, a moment ago.</p>` : ""}
<div class="sheet">
${page.sample ? form(`<button class="go" name="answer" value="sample">Try it with sample data</button>
<p class="hint">A made-up web shop to ask about. Nothing to send.</p>`) : ""}
${own ? key : `${form(`<button name="answer" value="create">Create a project</button>
${newcomer}`)}
<details${problem?.status === 403 ? " open" : ""}><summary>I have a project</summary><div>${key}</div></details>`}
</div>
<div class="sheet"><details><summary>Who is asking <span>${name} · ${host === null ? "nobody vouches" : escaped(host)}</span></summary><div>
<dl class="rows"><div><dt>Program</dt><dd>${name}</dd></div>
<div><dt>Vouched for by</dt><dd>${host === null ? "nobody: the name above is the program’s own word" : escaped(host)}</dd></div>
<div><dt>Answer goes to</dt><dd>${target}</dd></div>
<div><dt>This nami</dt><dd>${escaped(page.origin)}</dd></div>
<div><dt>It may</dt><dd>read the traces, metrics, logs and sessions of the one project ${own ? "whose key you type" : "you choose here"}</dd></div>
<div><dt>Until</dt><dd>30 days pass without use, or the project ${own ? "gets another read key" : "is deleted"}</dd></div></dl></div></details></div>
`, problem?.wait ? { "Retry-After": String(problem.wait) } : {}, { mark: "Read-only", footer: `
${own ? "" : `<p>No cookies, no tracking, no ads. <a href="${escaped(page.origin)}/privacy" target="_blank">What nami keeps</a></p>`}
${form(`<span>Didn’t start this yourself?</span><button class="quiet" name="answer" value="deny">Cancel</button>`)}` });
}

/** A page for what cannot go back to the program, because nami does not know where that would send the person. */
export function refusalPage(status: number, text: string): Response {
  return html(status, "nami cannot sign you in", `<p>${escaped(text)}</p>
<p class="hint">Start again from Claude. If it says the same, remove the connector there and add it anew.</p>
`);
}
