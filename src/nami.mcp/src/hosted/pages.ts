import { escaped, html } from "../sign-in/page.js";
import type { NewProject } from "./projects.js";
import type { Site } from "./site.js";

const number = (value: number) => value.toLocaleString("en-US");

/** What a person learns before they create a project: what it is for, what it costs, how long it lasts, what is kept. */
export function newcomerText({ origin, limits }: Site): string {
  return `<p>A project holds the telemetry your own programs send, so that Claude can answer questions about it. It is free and needs no
account and no email address: two keys are all there is. nami takes up to ${number(limits.records)} records or ${number(limits.megabytes)} MB a month and
refuses what is above that; it keeps them for ${limits.days} days. You can delete the project with everything in it at any time.</p>
<p>Telemetry can hold personal data and secrets. <a href="${escaped(origin)}/privacy" target="_blank">What nami keeps and for how long</a></p>`;
}

/** The only page that ever shows the two keys. `goOn` is the form that takes the person back to Claude. */
export function keysPage(site: Site, project: NewProject, goOn: string): Response {
  const settings = `{
  "env": {
    "CLAUDE_CODE_ENABLE_TELEMETRY": "1",
    "OTEL_LOGS_EXPORTER": "otlp",
    "OTEL_EXPORTER_OTLP_PROTOCOL": "http/protobuf",
    "OTEL_EXPORTER_OTLP_ENDPOINT": "${site.origin}",
    "OTEL_EXPORTER_OTLP_HEADERS": "x-otlp-api-key=${project.ingestKey}"
  }
}`;
  return html(200, "Your project is ready", `
<p role="alert">Save both keys now. nami keeps only their fingerprints and cannot show them again. A lost read key means a lost project.</p>
<h2>The key that reads and deletes</h2>
<p class="hint">Claude gets access with it. Whoever holds it can read everything in the project and delete it.</p>
<p class="key">${escaped(project.readKey)}</p>
<h2>The key that sends</h2>
<p class="hint">Your programs send telemetry with it. It cannot read anything.</p>
<p class="key">${escaped(project.ingestKey)}</p>
${goOn}
<h2>Send Claude Code’s telemetry</h2>
<p class="hint">Add this to ~/.claude/settings.json and start Claude Code again:</p>
<pre>${escaped(settings)}</pre>
<p class="hint">It sends no prompts and no commands. To see in nami which commands ran and failed, add "OTEL_LOG_TOOL_DETAILS": "1"; nami then stores them too.</p>
<h2>Send from any program with OpenTelemetry</h2>
<pre>${escaped(`OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=${site.origin}
OTEL_EXPORTER_OTLP_HEADERS=x-otlp-api-key=${project.ingestKey}`)}</pre>
<p class="hint">Project ${escaped(project.id)}. To delete it with everything in it, open ${escaped(site.origin)}/project and type the read key.</p>
`);
}

/** The page for people who come without Claude: create a project, or delete one. */
export function projectPage(site: Site, problem?: { status: number; text: string; wait?: number }): Response {
  return html(problem?.status ?? 200, "Your project", `
${problem ? `<p role="alert">${escaped(problem.text)}</p>` : ""}
<p>nami lets Claude read the telemetry of your programs. <a href="/">What it is and how to start</a>. Its address for Claude is <strong>${escaped(site.origin)}/mcp</strong></p>
<h2>Create a project</h2>
<form method="post" action="/project">${newcomerText(site)}<button name="answer" value="create">Create a project</button></form>
<h2>Delete a project</h2>
<form method="post" action="/project">
<p>Everything in the project is deleted at once and for good, and Claude loses its access.</p>
<label for="key">The project’s read key</label>
<input id="key" name="key" type="password" autocomplete="off" autocapitalize="off" spellcheck="false" required>
<button name="answer" value="delete">Delete the project and everything in it</button></form>
`, problem?.wait ? { "Retry-After": String(problem.wait) } : {});
}

export const deletedPage = (): Response => html(200, "The project is deleted", `
<p>Its telemetry, its keys and Claude’s access to it are gone. If a program still sends with the old key, nami refuses it.</p>
<p class="hint">In Claude, remove the connector if you do not need it any more.</p>`);
