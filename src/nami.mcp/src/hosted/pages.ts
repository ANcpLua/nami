import { escaped, html } from "../sign-in/page.js";
import type { NewProject } from "./projects.js";
import { whenAProjectGoes, type Site } from "./site.js";

const number = (value: number) => value.toLocaleString("en-US");

/** What a person learns before they create a project. How much one takes stands on the page after it and on /docs. */
export function newcomerText({ limits }: Site): string {
  return `<p class="hint">For your own programs. No account, no email address. What they send is deleted after ${limits.days} days.</p>`;
}

/** The only page that ever shows the two keys. `goOn` is the form that takes the person back to Claude, or how to get there. */
export function keysPage(site: Site, project: NewProject, goOn: string): Response {
  const claudeCode = `{
  "env": {
    "CLAUDE_CODE_ENABLE_TELEMETRY": "1",
    "OTEL_LOGS_EXPORTER": "otlp",
    "OTEL_EXPORTER_OTLP_PROTOCOL": "http/protobuf",
    "OTEL_EXPORTER_OTLP_ENDPOINT": "${site.origin}",
    "OTEL_EXPORTER_OTLP_HEADERS": "x-otlp-api-key=${project.ingestKey}"
  }
}`, program = `OTEL_SERVICE_NAME=my-program
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=${site.origin}
OTEL_EXPORTER_OTLP_HEADERS=x-otlp-api-key=${project.ingestKey}`;
  return html(200, "Your project is ready", `
<p class="lead">nami shows this page only once. It keeps no copy of your keys.</p>
<div class="sheet"><section><h2>1. Save this key</h2>
<p class="key">${escaped(project.readKey)}</p>
<p class="hint">It opens your project and can delete it. Keep it to yourself. Without it the project is lost.</p></section></div>
<div class="sheet"><section><h2>2. Let something send</h2>
<p class="hint">The key in these settings only sends. It cannot read anything.</p></section>
<details open><summary>Claude Code</summary><div>
<p class="hint">Add this to <code>~/.claude/settings.json</code> and start Claude Code again:</p>
<pre>${escaped(claudeCode)}</pre>
<p class="hint">It sends what Claude Code did, how long it took and what it cost, with your email address and account ID. Not your prompts and not your commands.
To see in nami which commands ran and failed, add <code>"OTEL_LOG_TOOL_DETAILS": "1"</code>; nami then stores commands and file names too.</p></div></details>
<details><summary>Another program</summary><div>
<p class="hint">If it uses OpenTelemetry, set these where it runs. Somebody else built it? Send them this block.</p>
<pre>${escaped(program)}</pre>
<p class="hint">Whoever built the program decided what it sends. That can be personal data, so ask before you let it send.</p></div></details></div>
<div class="sheet">${goOn}<section><p class="hint">Then ask Claude: “Which programs have sent something to nami?”</p></section></div>
<div class="sheet"><details><summary>Good to know</summary><div>
<p class="hint">The project’s ID is <code>${escaped(project.id)}</code>. It opens nothing. Name it when you ask for help.</p>
<p class="hint">A project takes up to ${number(site.limits.records)} records or ${number(site.limits.megabytes)} MB a month. A record is one log line or one step of a request. Above that nami refuses what is new until the next month, and its answers say so.</p>
<p class="hint">${whenAProjectGoes(site.limits)}</p>
<p class="hint">To delete it yourself, with everything in it, open ${escaped(site.origin)}/project and type the read key.</p></div></details></div>
`);
}

/** The page for people who come without Claude: create a project, or delete one. */
export function projectPage(site: Site, problem?: { status: number; text: string; wait?: number }): Response {
  return html(problem?.status ?? 200, "Your project", `
<p class="lead">nami lets Claude read the telemetry of your programs. <a href="/docs">How it works</a></p>
${problem ? `<p role="alert">${escaped(problem.text)}</p>` : ""}
<div class="sheet"><form method="post" action="/project"><button class="go" name="answer" value="create">Create a project</button>
${newcomerText(site)}</form>
<details${problem?.status === 403 ? " open" : ""}><summary>Delete a project</summary><div><form method="post" action="/project">
<p class="hint">Everything in it is deleted at once, nobody can bring it back, and Claude loses its access.</p>
<label for="key">The project’s read key</label>
<input id="key" name="key" type="password" autocomplete="off" autocapitalize="off" spellcheck="false" required>
<button name="answer" value="delete">Delete the project and everything in it</button></form></div></details></div>
`, problem?.wait ? { "Retry-After": String(problem.wait) } : {}, { home: true, footer: `
<p>No cookies, no tracking, no ads. <a href="/privacy">What nami keeps</a></p>` });
}

export const deletedPage = (): Response => html(200, "The project is deleted", `
<p>Its telemetry, its keys and Claude’s access to it are gone. If a program still sends with the old key, nami refuses it.</p>
<p class="hint">In Claude, remove the connector if you do not need it any more.</p>`);
