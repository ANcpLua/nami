import type { Platform } from "../platform.js";
import { escaped, html } from "../sign-in/page.js";
import type { HostedLimits } from "./projects.js";

/** What the pages of a hosted copy say about it: its address, its limits, who runs it and where. */
export interface Site {
  readonly origin: string;
  readonly limits: HostedLimits;
  /** Who answers for the copy, and the email address at which they do. */
  readonly operator: string;
  readonly contact: string;
  /** Whose server it is; undefined when nami does not know the company. */
  readonly platform: Platform | undefined;
}

/** The day the text of the privacy page last changed. Whoever changes a sentence there changes this too. */
const PRIVACY_DATE = "23 December 2026";
const SOURCE = "https://github.com/ANcpLua/nami";

const number = (value: number) => value.toLocaleString("en-US");
const link = (address: string, text: string) => `<a href="${escaped(address)}" rel="noreferrer">${text}</a>`;
const mail = ({ contact }: Site) => `<a href="mailto:${escaped(contact)}">${escaped(contact)}</a>`;

/**
 * The regions of Railway (docs.railway.com/deployments/regions, read 2026-12-22) and the one of Fly.io's that nami is set up
 * for (fly.toml; docs.fly.io/reference/regions, read 2026-12-23). Any other is shown by its company's name for it.
 */
const PLACES: Readonly<Record<string, string>> = {
  "europe-west4-drams3a": "Amsterdam in the Netherlands, which is in the EU", "us-west2": "California, USA",
  "us-east4-eqdc4a": "Virginia, USA", "asia-southeast1-eqsg3a": "Singapore",
  fra: "Frankfurt in Germany, which is in the EU",
};

/** What the privacy page says about the company whose server nami runs on: three passages, each where the page needs it. */
interface HostText {
  /** Who it is, where it keeps nami's storage, and on whose behalf. */
  readonly who: string;
  /** What it records of requests by itself, where and for how long. */
  readonly records: string;
  /** Under which rule data may reach it in the USA; empty when nami does not know the company. */
  readonly transfer: string;
}

/**
 * Each sentence about a company comes from a page of its own: Railway's are in docs/specs/hosted.md, Fly.io's in
 * docs/deploy-fly.md, "What Fly.io's pages say", with the day they were read.
 */
function hostText(site: Site): HostText {
  const who = escaped(site.operator), region = site.platform?.region;
  if (site.platform === undefined || region === undefined)
    return {
      who: `<li><b>The company whose server nami runs on.</b> Ask ${mail(site)} which one it is.</li>`,
      records: "<p>The company that runs the server may record requests by itself, with your IP address in them.</p>",
      transfer: "",
    };
  if (site.platform.name === "fly")
    return {
      who: `<li><b>Fly.io</b>, the company whose server nami runs on. nami’s storage is in ${escaped(PLACES[region] ?? `Fly.io’s region ${region}`)}. Fly.io, Inc. is a company in the USA
and works on behalf of ${who}: ${link("https://fly.io/compliance/", "data processing agreement")}, ${link("https://fly.io/legal/privacy-policy/", "privacy statement")}, ${link("https://fly.io/legal/sub-processors/", "the companies it works with")}.</li>`,
      records: `<p>Fly.io takes your request at the point of its network closest to you and hands it on to nami. In general it does not store a record of each request, as ${link("https://community.fly.io/t/28598/2", "one of its employees wrote")} on
5 September 2026. When it cannot hand a request on, it may write a line about that into nami’s log. It keeps nami’s log for 7 days, in the USA.</p>`,
      transfer: `<li><b>The way to the USA.</b> Fly.io is certified under the EU-U.S. Data Privacy Framework, by its own statement in its privacy statement.</li>
`,
    };
  return {
    who: `<li><b>Railway</b>, the company whose server nami runs on. nami’s storage is in ${escaped(PLACES[region] ?? `Railway’s region ${region}`)}. Railway Corporation is a company in the USA
and works on behalf of ${who}: ${link("https://railway.com/legal/dpa", "data processing addendum")}, ${link("https://railway.com/legal/privacy", "privacy policy")}.</li>`,
    records: `<p>Railway records every request to nami by itself: the time, your IP address, the path, the method, the status, the size and duration, and the name your program gives itself (its user agent). It also records the network connections and name look-ups of the server. The fields its
documentation lists hold no key and no content of a request. Railway keeps these records for 7 to 30 days, depending on the plan ${who} pays for, and may keep them in the USA.</p>`,
    transfer: `<li><b>The way to the USA.</b> Railway is certified under the EU-U.S. Data Privacy Framework, by its own statement in its privacy policy.</li>
`,
  };
}

const page = (title: string, body: string) => html(200, title, body, { "Cache-Control": "public, max-age=300" }, { narrow: false, home: true, footer: `
<nav aria-label="Pages"><a href="/docs">How it works</a><a href="/project">Your project</a><a href="/privacy">Privacy</a><a href="/support">Support</a>${link(SOURCE, "Source code")}</nav>` });

/** When nami deletes a project by itself: the rule of HostedRules.IsExpired in words, the same on every page. */
export const whenAProjectGoes = ({ idleDays, unusedDays, sendingDays }: HostedLimits) =>
  `nami deletes a project ${idleDays} days after the day it was last used. Asking with the read key is use, and so is sending with the other key, also when nami refuses what is sent.
But sending alone keeps a project for at most ${sendingDays} days after the day somebody last asked, or after its creation if nobody ever did. A project that was never used goes ${unusedDays} days after its creation. Only time in which nami itself was running counts: after an outage a project stays that much longer.`;

/** The three questions the sample project answers; the directory's form names the same (docs/directory-submission.md). */
export const QUESTIONS = [
  "Which errors did the shop have in the last 24 hours, and what caused them?",
  "The order page was slow in the last 24 hours. Where did the time go, and what changed before it began?",
  "What did the last Claude Code session do, what did it cost, and which commands failed?",
] as const;

/** The dialog in Claude that adds a connector, already filled in (claude.com/docs/connectors/building/directory-vs-custom, read 2026-12-22). */
const addToClaude = (address: string) =>
  `https://claude.ai/customize/connectors?${new URLSearchParams({ modal: "add-custom-connector", connectorName: "nami", connectorUrl: address })}`;

/** One wave, drawn four times in a row, so that moving it by a quarter shows no seam. */
const wave = (top: number, swing: number) => `<path d="M0 ${top}q50-${swing} 100 0t100 0 100 0 100 0 100 0 100 0 100 0 100 0V200H0z"/>`;
const sea = (name: string) => `<svg class="${name}" viewBox="0 0 800 200" preserveAspectRatio="none" aria-hidden="true">${wave(34, 34)}${wave(46, 26)}</svg>`;

/**
 * For somebody who has never heard of nami: its icon, two short sentences and one button. The first says what nami is, in the picture
 * that /docs begins with, and it holds on a day when nothing broke; the second says what to do. Everything else is on /docs.
 */
function start({ origin }: Site): Response {
  return html(200, "nami is your app’s diary.\nAsk Claude to open it.", `
<div class="dive"><svg class="fin" viewBox="0 0 28 20" aria-hidden="true"><path d="M27 20C21 9 14 3 5 0c4 7 4 13-2 20z"/></svg>
<svg class="drops" aria-hidden="true"><circle cx="18%" cy="45%" r="4"/><circle cx="38%" cy="42%" r="6"/><circle cx="55%" cy="46%" r="3"/><circle cx="70%" cy="42%" r="5"/><circle cx="86%" cy="46%" r="4"/></svg>
<a class="button go" href="${escaped(addToClaude(`${origin}/mcp`))}" rel="noreferrer">Add to Claude${sea("water")}</a></div>${sea("tide")}`,
    { "Cache-Control": "public, max-age=300" }, { narrow: false, center: true, footer: `
<nav aria-label="Pages"><a href="/docs">How it works</a><a href="/privacy">Privacy</a><a href="/support">Support</a></nav>` });
}

/** What somebody reads who sets nami up, or decides whether others may use it; the documentation the directory links. */
function documentation(site: Site): Response {
  const { origin, limits } = site, address = `${origin}/mcp`;
  return page("How nami works", `
<p>Programs can keep a diary while they run: what they did, how long each step took and what went wrong. The diary is called
telemetry. You send it to nami, and nami lets Claude look things up in it. Then you ask in your own words, and Claude answers from
what was recorded instead of guessing. (Nami is Japanese for wave.)</p>
<p>nami is free, and it asks for no account and no email address. Claude can only read with it: it cannot change, delete or send anything.</p>

<h2>Try it, without sending anything</h2>
<p>Did you find nami in Claude’s directory? Press <b>Connect</b> there and go on with step 2.</p>
<ol>
<li>In Claude, open <b>Customize</b>, then <b>Connectors</b>. Press <b>Add</b>, then <b>Add custom connector</b>, and enter this address:
<p class="key">${escaped(address)}</p></li>
<li>Connect. A page of nami opens. Press <b>Try it with sample data</b>.</li>
<li>Ask Claude, for example:
<ul>${QUESTIONS.map(question => `<li>${escaped(question)}</li>`).join("\n")}</ul></li>
</ol>
<p>The sample is a made-up web shop. nami writes its telemetry itself, all day long, so there is always something from the last hours.
Everybody who tries nami looks at the same shop. They do not see what you ask, and nami does not store it.</p>
<p class="hint">In Claude Code (Claude’s tool for programmers), type <code>claude mcp add --scope user --transport http nami ${escaped(address)}</code> in a terminal, start Claude Code, type <code>/mcp</code>
and choose nami to sign in.</p>

<h2 id="own">Use it for your own programs</h2>
<ol>
<li>Connect nami in Claude and press <b>Create a project</b>. (You tried the sample before? Disconnect nami first.) nami shows you two keys, once: one lets Claude
read, one lets your programs send. Save the first; the second stands in the settings you copy.</li>
<li>Let a program send. The page with the keys has the settings ready to copy, with your key in them. If you use Claude Code, begin with that: it
can send what it does, how long that takes and what it costs. Any other program, a web shop for example, can send if it uses OpenTelemetry, the open standard for telemetry.
Whoever built it knows whether it does, and can add it in most programming languages. Send them the settings.</li>
<li>Ask Claude “Which programs have sent something to nami?”, and then about them. If a program also says its version
(<code>OTEL_RESOURCE_ATTRIBUTES=service.version=1.2.0</code>), Claude can tell you what changed before something broke.</li>
</ol>

<h2>What Claude can look up</h2>
<ul>
<li>which of your programs sent something, and when last</li>
<li>errors, grouped by cause, with the step in which they happened</li>
<li>the slowest requests, and one request step by step</li>
<li>log lines by their text</li>
<li>what changed: a new version, commit or environment of a program</li>
<li>sessions of Claude Code and other AI agents, many at once: what they did, how long it took, what it cost, what failed</li>
<li>whether a program uses outdated names in its telemetry, and which of its parts send any</li>
</ul>

<h2>What to know before you rely on it</h2>
<ul>
<li>nami sees only what was sent. It can tell you that nothing arrived, not that nothing happened.</li>
<li>A project takes up to ${number(limits.records)} records or ${number(limits.megabytes)} MB a month. A record is one line of the diary: one step of a request or one log line. Each thing a program measures again and again, such as its memory, is one record a month, and nami keeps the newest value. One request to
a web shop often makes five or more, one task for Claude Code twenty or more. Above that nami refuses new records until the next month, and its answers
say what is missing. There is no paid plan.</li>
<li>Telemetry is deleted after ${limits.days} days.</li>
<li>What is in the diary was decided by whoever built the program. It can hold names or orders of your customers. Ask before you let it send.</li>
<li>A lost read key is a lost project. nami keeps no copy and does not know whose project it is.</li>
</ul>

<h2>For administrators</h2>
<ul>
<li>Address: ${escaped(address)}, a remote MCP server (Streamable HTTP over HTTPS).</li>
<li>Sign-in: OAuth with PKCE, on nami’s own page. Claude names itself by its client ID metadata document; dynamic client registration works too. There is one scope, <code>read</code>.</li>
<li>Access: eleven tools, all of them read-only, each limited to the one project the person chose: <code>sources_status</code>, <code>errors_recent</code>, <code>traces_slowest</code>, <code>traces_get</code>, <code>logs_search</code>,
<code>changes_recent</code>, <code>conventions_check</code>, <code>instrumentation_status</code>, <code>interfaces_status</code>, <code>sessions_search</code> and <code>sessions_get</code>. A connection ends after 30 days without use.</li>
<li>Text from outside: a log line can hold words a stranger typed into your program. Claude reads them with the rest, so treat an answer like one about any other text from outside.</li>
<li>Not offered here: a list of users, single sign-on, a log of who read what, a new key for an old project, encryption of the storage by nami itself, a data processing agreement, or a promise about availability. Whoever has the read key
has the project. With your own copy you choose the server, the keys and who gets them.</li>
<li>Data: <a href="/privacy">what is stored, where, for how long, and how to delete it</a>.</li>
<li>Your own copy: nami is open source (MIT licence). ${link(`${SOURCE}#readme`, "Run it yourself")} and the telemetry stays with you.</li>
</ul>`);
}

/** Written from "What nami keeps about a person" in docs/specs/hosted.md, which was checked against the code. */
function privacy(site: Site): Response {
  const { limits, operator } = site, who = escaped(operator), host = hostText(site);
  const kept = (what: string, text: string, why: string, until: string) => `<h3>${what}</h3><p>${text}</p><p class="hint"><b>Why:</b> ${why}<br><b>Until when:</b> ${until}</p>`;
  return page("Privacy", `
<p>This page is about nami at ${escaped(site.origin)}. Last changed on ${PRIVACY_DATE}.</p>
<p><strong>In short:</strong> nami stores the telemetry your programs send, so that Claude can answer your questions about it, and deletes it after ${limits.days} days.
The names of your programs stay until the project is deleted. There is no account, no cookie, no tracking and no advertising. You can delete everything yourself, at once.</p>

<h2>Who runs it</h2>
<p>${who} runs this nami and is responsible for the data on this page. Write to ${mail(site)}.</p>

<h2>What nami keeps</h2>
${kept("The telemetry your programs send", `Log records, traces, the newest value of each metric with its name and labels, and the description of the program that sent them, as they were sent. What is in them was decided by whoever built the program. The telemetry of Claude Code holds your account
ID, your email address, the ID of your organization, session IDs, models, tokens, cost and the names of the tools it used. It holds your prompts, or your commands and file names, only if you switched that on in Claude Code.`,
    "to answer your questions through Claude.", `${limits.days} days after the record’s own date, and nami takes nothing that is dated more than a few minutes ahead. It looks for expired records ${limits.roundMinutes === 60 ? "once an hour" : `every ${number(limits.roundMinutes)} minutes`}. Or until you delete the project.`)}
${kept("The names of your programs", "Which programs sent something, when each last did, and the last description each sent of itself.", "to tell you what arrived and what did not.", "you delete the project, or nami does.")}
${kept("The time of a question", "When Claude looked something up, and which programs had sent something by then. Not the question and not the answer.", "so that the next page of a long answer fits the first.",
    "30 minutes later. It is removed with the next question, or when nami looks for expired records.")}
${kept("Your project", "A random ID, a fingerprint (SHA-256) of each of its two keys, when it was created, the day somebody last asked about it and the day something was last sent to it, both counted in the time nami has been running, and how much it sent this month.", "to open the project for whoever has the key, to hold its limits, and to see when nobody uses it any more.",
    `you delete the project, or nobody uses it any more. ${whenAProjectGoes(limits)}`)}
${kept("When nami refused your telemetry", "From when to when, and why.", "to tell you what is missing from an answer.", `${limits.days} days after nami took your telemetry again, or until the project is deleted.`)}
${kept("Claude’s connection to your project", "Which project it may read, the name of the program and the address it is sent back to after the sign-in, fingerprints of its sign-in code and tokens, one encrypted answer that is given again if it got lost on the way, and when the connection ends.", "so that Claude does not have to ask you for the key each time.",
    `30 days without use, or until you sign out in Claude Code or delete the project. When nami or ${who} deletes the project, the connection opens nothing from then on, and what is left of it goes when Claude next calls nami, or 30 days after its last use.`)}
${kept("Your IP address, for a short time and only in memory", "nami remembers it when you create a project, open the sample or type a wrong key, and never writes it to disk. Of an IPv6 address it remembers the first half. The company that runs the server keeps records of its own, <a href='#server'>below</a>.", "to stop people who create projects in bulk or guess keys.",
    "24 hours after your first project or your first look at the sample; 15 minutes after the first wrong key. It is removed within an hour after that.")}

<h2>What nami does not keep</h2>
<p>Your keys: it shows them once and keeps the fingerprints. Your conversation with Claude: nami sees only the single look-ups Claude makes, and stores neither them nor its answers.
Your name, a password or payment data: it never asks for any. Cookies: it sets none. Its pages load nothing from other sites.</p>
<p>nami replaces passwords, tokens and other credentials in your telemetry before it stores it, and Austrian social security numbers, IBANs and the numbers of payment cards, <b>as far as it recognizes them</b>. It does not recognize all of them, and it does not look for other
personal data. Please do not send health data, or personal data of other people that you may not pass on.</p>

<h2>Where it is, and who sees it</h2>
<ul>
<li><b>You</b>, through Claude. An answer goes to Claude, and so to Anthropic, for whoever connected with your key. What Anthropic does with it is in ${link("https://www.anthropic.com/legal/privacy", "Anthropic’s privacy policy")}.</li>
<li><b>Whoever has your read key.</b> They can read the project and delete it. Treat the key like a password.</li>
<li><b>${who}</b>, as the person who runs the server, can technically open what is stored on it, and does so only to keep nami running, to repair it, or when you ask for it.</li>
${host.who}
</ul>
<p>Nobody else gets your telemetry, unless a law obliges ${who} to hand it over. It is not sold and not used for anything but your questions.</p>

<h2 id="server">Records of the server</h2>
${host.records}
<p>nami’s own log holds errors: the kind of an error and its place in the program, or the message of the database or of the runtime when nami itself fails. It also says that a connection was ended because its code or token came twice, without naming it, and
the IDs of projects when the storage is full. nami writes no key, no telemetry, no question and no IP address into it.</p>

<h2>How to delete</h2>
<ul>
<li><b>Everything at once:</b> open <a href="/project">Your project</a>, type the read key and press “Delete the project and everything in it”. The telemetry, the keys and Claude’s access are gone.</li>
<li><b>By waiting:</b> records go after ${limits.days} days, and a project that nobody uses goes by itself too (“Your project” above says when).</li>
<li><b>Only Claude’s access:</b> in Claude Code, sign out of nami (<code>claude mcp logout nami</code>). In the Claude app, remove the connector; nami forgets the connection at the latest 30 days after its last use.</li>
</ul>
<p>Two things a deletion does not reach at once. The database marks what was deleted as free space and writes over it later; until then somebody who has the disk itself could find remains.
And the records of the server stay until their time is over. There is no backup of nami’s storage, so nothing you deleted comes back from one.</p>

<h2>Your rights</h2>
<p>The General Data Protection Regulation of the EU (GDPR) protects you here. ${who} is the controller, which means: responsible for what this page describes.</p>
<ul>
<li><b>Why nami may use the data.</b> Your telemetry, your project and Claude’s connection: because the service you asked for cannot work without them (Article 6(1)(b)). Your IP address and the records of the server:
because a service on the open Internet has to be protected against abuse and repaired when it fails; that is the legitimate interest behind it (Article 6(1)(f)).</li>
<li><b>What you can ask for.</b> You have the right to see the data about you, to have it corrected or deleted, to have its use restricted, to receive it in a form a machine can read, and to object to what is based on a legitimate
interest (Articles 15 to 18, 20 and 21). With the read key you can see and delete everything in a project yourself. For the rest write to ${mail(site)}.</li>
<li><b>What to write.</b> nami does not know which project is whose (Article 11). Name the ID of your project, which is on the page that showed your keys. Never send a key.</li>
<li><b>You do not have to give any data.</b> Without telemetry there is nothing nami could answer from, and nothing else follows from it. nami makes no decisions about people by itself.</li>
${host.transfer}<li><b>Where to complain.</b> You can complain to a data protection authority, above all the one of the EU country in which you live or work (Article 77). In Austria that is the ${link("https://dsb.gv.at/", "Datenschutzbehörde")}.</li>
</ul>
<p class="hint">Earlier versions of this page are in ${link(`${SOURCE}/commits/main/src/nami.mcp/src/hosted/site.ts`, "the history of nami’s source code")}.</p>`);
}

function support(site: Site): Response {
  const { limits } = site;
  return page("Support", `
<p>nami is a small project. There is no fixed time in which you get an answer.</p>
<ul>
<li><b>A question, a mistake, a wish:</b> open ${link(`${SOURCE}/issues`, "an issue on GitHub")}. Everybody can read it, so leave out keys and telemetry.</li>
<li><b>A security hole, your data, anything private:</b> write to ${mail(site)}.</li>
</ul>
<p>Name the ID of your project if it is about one. It is on the page that showed your keys, and it opens nothing. Never send a key.</p>

<h2>Claude says that nothing arrived</h2>
<p>Ask Claude: “Which programs have sent telemetry to nami?” If yours is missing, it is one of these:</p>
<ul>
<li>The program was not started again after you added the settings.</li>
<li>For Claude Code, the settings belong into <code>~/.claude/settings.json</code>, in your home folder. In the settings of a single project they do nothing.</li>
<li>The program sends with the wrong key. The key that sends begins with <code>nami_send_</code>.</li>
<li>The address is wrong. Programs send to <code>${escaped(site.origin)}</code>, without <code>/mcp</code> at the end.</li>
<li>The program sends over gRPC. This address takes OTLP over HTTP: set <code>OTEL_EXPORTER_OTLP_PROTOCOL</code> to <code>http/protobuf</code>.</li>
</ul>

<h2>The commands of my Claude Code sessions are missing</h2>
<p>Claude Code leaves them out unless you ask for them. Add <code>"OTEL_LOG_TOOL_DETAILS": "1"</code> to the settings. nami then stores the commands and file names as well, for ${limits.days} days.</p>

<h2>nami says that a limit is reached</h2>
<p>A project takes ${number(limits.records)} records or ${number(limits.megabytes)} MB a month, and it can ask only so much in an hour. The message says when it goes on. If you need more, ${link(`${SOURCE}#readme`, "run your own copy")}: it is free and has none of these limits.</p>

<h2>I lost my read key</h2>
<p>Nobody can give it back, because nami does not have it. Create a new project and use its keys. The old one goes by itself, sooner if you stop the programs that send to it. ${whenAProjectGoes(limits)}</p>

<h2>Somebody else has my read key</h2>
<p>Open <a href="/project">Your project</a> and delete the project; that ends every access at once. Then create a new one. A project cannot get a new key.</p>

<h2>I want to see my own telemetry instead of the sample</h2>
<p>Disconnect nami in Claude, connect it again and choose “Create a project”, or type the read key of the one you have.</p>

<h2>Is nami running?</h2>
<p><a href="/health">${escaped(site.origin)}/health</a> says “healthy” when it is.</p>`);
}

/** The pages of a hosted copy that say what it is; undefined for every other path. */
export function siteAnswer(request: Request, path: string, site: Site): Response | undefined {
  const answer = { "/": () => start(site), "/docs": () => documentation(site), "/privacy": () => privacy(site), "/support": () => support(site) }[path];
  if (!answer) return undefined;
  return request.method === "GET" || request.method === "HEAD" ? answer() : new Response(null, { status: 405, headers: { Allow: "GET, HEAD" } });
}
