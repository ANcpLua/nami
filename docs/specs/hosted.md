# The hosted mode

Status: built, 2026-12-22, off by default. Since 2026-12-23 it is prepared for Fly.io ([deploy-fly.md](../deploy-fly.md)), not deployed. It carries out
[decision 0006](../decisions/0006-a-hosted-project-is-its-two-keys.md). The choices below were made by the agent that built
it; each names its reason.

For whom: whoever runs a copy of nami for strangers, whoever changes a sentence of its privacy page
([What nami keeps](#what-nami-keeps-about-a-person)), and whoever changes `src/nami.collector.storage/Hosted/`,
`src/nami/Hosting/Hosted*.cs` or `src/nami.mcp/src/hosted/`.

## What it does

`NAMI_HOSTED=on` lets people who hold no key use a copy of nami. Someone who adds the copy's address to Claude lands on
nami's consent page, presses "Create a project" and sees two keys, once: one reads the project and can delete it, one
sends telemetry to it. A button under the keys takes them back to Claude, which can then ask. No account, no email
address, no payment.

| Address | What answers |
| --- | --- |
| `/` | What nami is and one way to try it, for somebody who has never heard of telemetry |
| `/docs` | How to try it, how to use it for your own programs, what Claude can look up, the limits, and what an administrator asks; the documentation the directory links |
| `/privacy`, `/support` | [What nami keeps](#what-nami-keeps-about-a-person) in plain words, and where to ask |
| `/favicon.ico`, `/favicon.svg` | nami's icon, which Claude and its directory show for the address; on every copy with the sign-in |
| `/authorize` | The consent page of [the sign-in](sign-in.md), with "Try it with sample data" and "Create a project" beside the field for a read key |
| `/project` | The same without Claude in between: create a project, or delete one by typing its read key |
| `/v1/traces`, `/v1/logs`, `/v1/metrics` | OTLP over HTTP, protobuf or JSON, gzip or not, with the sending key in `x-otlp-api-key` |
| `/mcp` | As on every copy with the sign-in, or with the read key in `x-otlp-api-key` |

nami starts in this mode only with `NAMI_SIGN_IN=on`, `NAMI_OTLP_AUTH_MODE=ApiKey`, a retention above 0 days,
`NAMI_HOSTED_OPERATOR`, the name of who runs the copy, and `NAMI_HOSTED_CONTACT`, their email address. The privacy page
names both, and the consent page links it before anybody creates anything. The page is part of nami, so that what it says and
what nami does change together: its numbers are the settings of the copy, and on Railway and Fly.io, which tell
what they run where it runs, it names the company and the place of the server (`platform.ts`); on any other host it asks the reader to write to the operator. Its last section is about the law, is written for an operator in the EU and names Austria's authority as the
example; no code bears it out, and an operator elsewhere has to change it ([deploy-railway.md](../deploy-railway.md#a-copy-for-strangers)). `NAMI_OTLP_PROJECT_KEYS` may be empty; a project named there is the operator's own and has no monthly limit.
With the mode off none of this exists, and a copy that somebody runs for themselves is as it was.

## Sending to it

A host such as Railway maps one domain to one port
([target ports](https://docs.railway.com/networking/domains/working-with-domains), read 2026-12-22). A second domain
for OTLP would work, but one address is less to explain, so the MCP host takes OTLP on its own port and hands it to
the engine over loopback. The page that shows the keys has the settings filled in. For Claude Code they go into
`~/.claude/settings.json`:

```json
{
  "env": {
    "CLAUDE_CODE_ENABLE_TELEMETRY": "1",
    "OTEL_LOGS_EXPORTER": "otlp",
    "OTEL_EXPORTER_OTLP_PROTOCOL": "http/protobuf",
    "OTEL_EXPORTER_OTLP_ENDPOINT": "https://<address of the copy>",
    "OTEL_EXPORTER_OTLP_HEADERS": "x-otlp-api-key=<sending key>"
  }
}
```

Tried on 2026-12-22 with Claude Code 2.1.354 on macOS and a TLS front before a local copy: the block above, taken from
the page and passed with `--settings`, brought one prompt with one shell command as 20 log records, and `sessions_search`
listed the session with its model, tokens, cost and tool call. The same block in a project's own `.claude/settings.json`
sent nothing. Metrics are left out on purpose: nami's session tools read the logs.

## The sample project

The button "Try it with sample data" lets somebody ask before they send anything, a reviewer of the directory among them. It
opens a project that nami fills by itself, with the limits of any other but those on tool calls ([below](#limits)) and on sign-ins: a made-up web shop with four services
(`sample-shop-web`, `sample-shop-orders`, `sample-shop-payments`, `claude-code`). Every day of the shop is the same story, by UTC, so the last 24
hours always hold the whole of it:

| Time | What happens |
| --- | --- |
| 07:00 | A release of `sample-shop-orders` reads the lines of an order one by one: the order page takes 2.5 to 3.5 seconds |
| 10:39 | Somebody repairs it with Claude Code, in a session of about four and a half minutes with a failed test run, a run of every test, a commit and a failed push |
| 12:00 | That commit is released: under 0.1 seconds |
| 15:00 to 17:00 | The card gateway does not answer in time: most checkouts fail |
| Every 45 minutes | The price job of `sample-shop-web` gets no price for one product: an error that is always there, so that the last hour, the window of a tool when nobody names one, has one too |

**Claude is told that it is the sample.** A person who asks about "my last session" sees Claude's answer and not the project it came from. In
the night to 23 December 2026 none of eleven answers about the sample said that the data was made up. Since then it stands in three places
([what each did](../directory-submission.md#the-three-prompts-tried)):

- in every answer: the first member is `sample`, a short note (`SAMPLE_NOTE` in `sample.ts`), from every tool, also when it found nothing, refuses, or was asked
  for `fields` that name no service. The host adds it, 184 bytes on top of `max_bytes`;
- in the server's `instructions` for a connection to the sample, which begin with the same note and ask Claude to say so. The instructions are marked
  `cacheScope: private` for everybody, those of the sample with `ttlMs: 0` as well, so that no cache hands them to a connection with another access token
  ([caching](https://modelcontextprotocol.io/specification/2026-07-28/server/utilities/caching), read 2026-12-23), such as that of a person who goes on to a project of their own;
- in the names of the shop's services and of the sessions, which begin with `sample-`.

A connection to any other project gets none of the first two.

**It stays fresh by itself.** nami tells the story in pieces of 15 minutes, each once it is over, over the same way as every
export, so nothing outside nami has to run. A new sample begins with the three days before it, and a copy that was off fills its
gap up to three days back. Older telemetry goes after 14 days as everywhere. A day has 1,145 records, a month of 31 days with
those first three 38,930, below the 40,000 a project may send. nami counts fewer, because 48 of a day's are values of metrics ([limits](#limits)). A copy whose
`NAMI_HOSTED_PROJECT_RECORDS` is lower than what it counts has a sample that stops before the month ends. `changes_recent` dates a release by its arrival, so for
the first day, and after a copy was off, it names the moment nami filled the gap; the requests carry the right times.

Nobody is shown a key of the project, so nobody can delete it or send to it; nami derives both from the secret of the
sign-ins and makes the project again if it is gone. It looks for it once a minute with the read key, so the sample counts as
[used](#when-a-project-goes) on every day the copy runs. It may have 10,000 sign-ins at once, about 10 MB, the least recently used go first,
and one caller opens it 30 times a day. All who look at it share one half of what the copy can answer ([below](#limits)).

## Limits

Above a limit nami refuses and says which one it is. It never stores more and never costs more. Each has a setting; the
defaults come from [what was measured](#what-it-costs).

| Limit | Default | Setting | What a sender or Claude is told |
| --- | --- | --- | --- |
| Records a project sends in a calendar month (UTC); a metric stream is one record a month (below) | 40,000 | `NAMI_HOSTED_PROJECT_RECORDS` | `403`; gRPC `RESOURCE_EXHAUSTED` |
| What a project's records hold in a month: their texts, each with its resource and scope, and 8 bytes for every other column; a metric stream's row and value once a month, and after that what either grows by (below) | 100 MB | `NAMI_HOSTED_PROJECT_MB` | the same |
| How long telemetry is kept | 14 days | `NAMI_RETENTION_DAYS` | gone from every answer |
| Services of a project; characters of a `service.name` | 50; 200 | none | `403` |
| Exports of a project | 1,200 at once, then 2 a second; an export counts one more for each 64 KiB it unpacks to | none | `429` with `Retry-After`; gRPC `UNAVAILABLE` |
| Bytes of one export; what it comes to in the store | 4 MiB; 8 MiB | `NAMI_INGEST_MAX_REQUEST_BYTES`, `NAMI_INGEST_MAX_STORED_BYTES` | `413` |
| Tool calls of a project | 200 units at once, then 60 an hour; a call counts 0.2, a second of work 1, a megabyte sent 4 | none | `limit_reached`; the project then rests (below) |
| Tool calls of [the sample](#the-sample-project) | no units; it is answered while more than half is left of the copy's processor time and of its answers in a day, the last two rows | none | the same |
| Calls of a project that run or wait | 8, one runs; the host passes 12 on at once, so that the refusals of one project do not hold the places of all | none | `limit_reached`, `collector_unavailable`: wait for the earlier answers |
| Time of one call | 10 seconds | `NAMI_HOSTED_CALL_SECONDS` | `limit_reached`: ask for less |
| Projects one caller creates in a day | 5 | none | the page says so, `429` |
| Projects the copy creates in a day; holds in all | 100; 5,000 | `NAMI_HOSTED_PROJECTS_PER_DAY`, `NAMI_HOSTED_PROJECTS` | the page says so, `503` |
| A project nobody uses ([when it goes](#when-a-project-goes)) | deleted after 30 days; after 7 if it was never used; after 90 without the read key if a program still sends | `NAMI_HOSTED_IDLE_DAYS` (30; a value below 7 lowers the 7, one above 90 raises the 90) | its keys are unknown |
| The store of the copy | 4,000 MB in use, or less than 256 MiB free on the volume | `NAMI_HOSTED_STORE_MB` | `403`: the copy is full |
| Processor time of the copy | 15 % of one core on average, an hour saved up | `NAMI_HOSTED_CPU_PERCENT` | `429`, `limit_reached` |
| Tool answers of the copy in a day | 500 MB | `NAMI_HOSTED_ANSWER_MB_PER_DAY` | `limit_reached` |

**Of each metric stream nami keeps the newest value.** No tool returns a value: what the tools say of metrics (which service sent them and when last, scopes, names, attribute
keys) comes from the streams and from when something arrived. So a stream counts as one record, with the bytes of its row and its value, when nami holds nothing of it, or when the
value it holds is from an earlier month. However many values follow, only what the row or the value grows by counts, because otherwise a stream could begin small and fill the
store later. A value that comes late, or a second one of the same time, is not stored. A project in `NAMI_OTLP_PROJECT_KEYS` keeps every value.

Until 2026-12-23 each value was stored and counted. An idle .NET service sent 48 metric points a minute (measured that day; OpenTelemetry for .NET exports them once a minute unless told otherwise), so its month was over
after 13.9 hours, for its errors and traces as well.

**The engine holds them.** It counts a write inside the write's own transaction, so a count is never behind what is
stored, and an export that would pass a limit is refused whole. Over gRPC and over the engine's own OTLP port the limits
are the same; gRPC has no `Retry-After`. The MCP host only looks ahead, so that it reads no body that would be refused.

**A refusal is not silent afterwards.** Claude Code does not tell its user that an export was refused. So every answer
over a window in which nami refused telemetry of the project says `complete: false` and carries `not_recorded`, a list with the
time and the limit of each such gap, and the headline says it in words. Without that, "no errors" would mean "nothing arrived"
(goal 2 in [next.md](../next.md)).

- A gap belongs to one limit. It begins with the first refusal and ends with the next export nami takes. When the same limit refuses
  again less than a day after that, the gap goes on, so nami may have taken some exports within it. Two limits make two gaps, also at the
  same time, and a later gap does not replace an earlier one. When the clock was set back to before a gap, a new one begins.
- The refusal that begins a gap is answered after the store has the gap, so a stop does not turn it into silence. If that write fails, nami
  logs it, and the next round stores it, or the stop when it is a clean one.
- A gap that is over goes with a round, once its end is older than the telemetry nami keeps (`NAMI_RETENTION_DAYS`).
- **Downtime on a hosted copy** (since 2026-12-25): `running_time` records the last UTC timestamp (`last_utc_unix_nano`) every five
  minutes between rounds (when `NAMI_RETENTION_INTERVAL_MINUTES` is above 5), on each round, on startup when recording a gap over 60 seconds,
  and at a clean stop. When nami starts again more than 60 seconds after that timestamp (skipping backward clock jumps), it records one global
  gap in `refused_times` (`project_id = ""`, `reason = "nami was not running"`) from that timestamp to the restart time. Tool answers merge
  global downtime gaps whose end is after the project's creation time (operator projects not in `projects` see all retained global gaps),
  include gaps that overlap the requested window in `not_recorded` with `complete: false`, and say in the headline that nami was not running
  (or mention both refusal and downtime when both overlap the window). Non-hosted copies still do not record downtime in `not_recorded`.

Not in `not_recorded`: an export refused for its
size (`413`) or because its body did not arrive or found no room (`408`, `503`), a refusal whose wait is 60 seconds or
less (or downtime of 60 seconds or less), which an exporter outlasts, and what a full store refuses of a project in
`NAMI_OTLP_PROJECT_KEYS`. The other way round, the sending key used where the read key belongs, at `/mcp` or on
`/authorize`, begins a gap when an export would be refused at that moment, although none was sent.

**After its allowance a project rests.** When a tool call finds that something it needs is used up, nami answers no call of that project until ten minutes after
it is left again, for the sample more than half of it (`HostedLimits.Rest`); of several, the one that takes longest counts. Each refusal until then names the end, "nami answers this
project again in 11 minutes and refuses every call until then", with `retryable: false`. A question takes Claude 2 to 15 calls. Until 23 December 2026 nami let the next call in as soon as there was room for one, said
"Try again in 12 seconds" and `retryable: true`, and Claude did so at once: 38 refusals and 44 turns for one answer. Exports do not rest,
because an exporter waits and sends again by itself.

**The sample leaves the projects one half.** Everybody who tries nami shares it. With the units of one person's project it was used up after 34 visitors who
asked the three example questions, and came back for 10 an hour. Such a visitor costs 24 calls, 0.22 MB of answers and 0.15 seconds of a processor
(measured on 23 December 2026 on an M-series Mac, with three days of telemetry in the store), so the 0.2 units for each call used it up and not what the calls cost. It
therefore has no units. What is scarce are the 500 MB of a day. The sample may use them and the processor down to one half, which was enough for 1,114 visitors in a
row; from then on it is about 90 an hour while the projects ask little.

At worst somebody asks it without end. What nami answers them takes half of a day's answers (250 MB, some 2,500 of the largest pages) and half of the processor time that is
saved up, and after that whatever comes back of both and no project needs. The other half stays for the projects, as long as nobody [floods nami with requests it
refuses](#what-a-stranger-can-still-do). The limits that hold the [bill](#what-it-costs) are the same as before, but one stranger can now
reach two of its rows by the sample alone, 0.75 USD a month for answers and 3 USD for the processor, where 60 units an hour ended at about 0.36 USD.

**One project does not hold the places of the others.** 32 questions wait in front of the engine at once, for the whole copy: tool
calls, at most 24 of them; for each request with a project's key or a sign-in, whose it is; projects that are made or deleted; and
one question for `/health`. Requests with one key that wait at the same time share the question whose it is. Until 2026-12-22 each
asked for itself, and 24 questions of one project at once could hold the 24 places a call may take before any of them counted as
a call: another project's question was then refused, on a slow machine more often. When all 32 are taken, by many different keys, a
request to `/mcp` or `/v1/*` whose key the engine would have to look up gets `503` with `Retry-After: 1`, after which an exporter
sends again; a tool call past that point gets `collector_unavailable`.

**What one stranger can take from the others is bounded in time.** One question of all hosted projects runs at once, in
turn from project to project, because the largest take hundreds of megabytes; a body is read in full, within 15 seconds,
before the engine gives it its one place, and when there is no more room for bodies, those that have been arriving for more
than 2 seconds are given up first; and the engine's heap has a hard limit of 320 MiB
(`DOTNET_GCHeapHardLimit`, unless the environment sets another), at which the question that reached it is refused and nami
goes on.

**Expired spans go one by one.** On other copies an expired span stays while something below it is alive. Here it goes: what
is promised is that nothing is kept past its time, and a stranger could make a trace tens of thousands of spans deep.

**The operator sees a full copy in the log**, with the ids of the five projects that sent most, and deletes projects with
`NAMI_HOSTED_REMOVE=<ids>` at the next start. A project's id is on the page that shows its keys and opens nothing. The id of the sample
begins with `sample_`, so that it is known in that list; nami makes it anew when it is removed.

## When a project goes

Alexander's sentence of 2026-12-22: "nie etwas löschen das benutzt ist", never delete anything that is in use. A deleted project does
not come back, so the rule leans towards keeping. Its numbers are a proposal of the agents, 30 and 7 days from before that sentence and
90 days since; Alexander may still change them.

| Last use | nami deletes the project |
| --- | --- |
| Somebody came with the read key: a question, a sign-in, any other request to `/mcp` | 30 days after the end of that day (`NAMI_HOSTED_IDLE_DAYS`) |
| A program came with the sending key, whether nami took the export or refused it | 30 days after the end of that day as well, but at most 90 days after the end of the day on which the read key last came, or after the creation if it never did (`HostedLimits.SendingDays`) |
| None | 7 days after its creation (`HostedLimits.UnusedDays`) |

A day here is one of nami's own running time, as the next paragraph says, and the later of the first two counts. The key decides which it is, not the address: a program that sends with the read key by mistake is
refused, and counts as somebody who asks. So a project whose month is spent stays while its program goes on sending into the refusals, and a
forgotten program does not keep one for ever. With `NAMI_HOSTED_IDLE_DAYS` below 7 the 7 days become as short as it, and above 90 the 90
days as long.

**Only time in which nami was running counts.** A host that switches everything off when the month's budget is spent leaves nami away
for weeks, and nobody can use a project of a nami that is not there. So nami measures these days in the time it has been running, all its
runs together: that time stands still while nami is off, and it does not follow the date, so a system clock that jumps ahead or back
deletes no project. After an outage each project stays longer by as much as the outage took. nami notes the time with each round, ten seconds after a start and then every
hour (`NAMI_RETENTION_INTERVAL_MINUTES`), every five minutes between rounds, and at a stop. A hard stop forgets what has passed since the last note, which keeps the projects that much longer; a store
without a note begins at zero, which does the same. What nami cannot see still counts: time in which it ran and the network in front
of it did not, or in which the host froze it while the machine's clock went on. The month's limit and the 14 days of telemetry follow the date.

**Days, not seconds.** That time is divided into days of 24 hours. nami stores for each project the day on which each of its keys last
came, and counts from the end of that day. The first use of a day is written before it is answered; another one on that day changes
nothing. So a stop, also a hard one, does not forget a use, and each key costs a project one write a day, not one for each request. The
price is that a project stays up to a day longer than 30 times 24 hours. If that write fails, nami logs it, answers all the same, and
the next round stores it, or the stop when it is a clean one.

**A use and the round cannot both win.** Each takes the project's count and replaces it whole, and the slower of two decides again on what
the faster one left. The round decides about a project when its turn comes, not once for all at its start. After a use of the read
key it leaves the project alone; once the deletion has begun, both keys open nothing, and an export
that was let in before and waited meanwhile is refused. Deleting by the read key is not bound by any of this.

## What nami keeps about a person

This table is the whole list of data about a person or project; the privacy page (`src/nami.mcp/src/hosted/site.ts`) is written from it, and a change to the table changes the page and its date. "Kept" means on the volume unless it says otherwise.

| What | Why | Until |
| --- | --- | --- |
| **The telemetry a person's programs send**: log records, spans, the newest value of each metric stream with what describes it, and the resource that describes the sender, as sent. With Claude Code that includes an account id, an email address, the organization's id, session ids, models, tokens, cost and tool names, and prompts (`OTEL_LOG_USER_PROMPTS`) or commands and file names (`OTEL_LOG_TOOL_DETAILS`) if its user switched those on. Credentials nami recognizes are replaced before they are stored | To answer the person's questions through Claude | 14 days after the time it carries (`NAMI_RETENTION_DAYS`), a log record at the latest 14 days after it arrived; checked every hour. nami takes nothing that is dated more than 5 minutes ahead (`NAMI_INGEST_MAX_FUTURE_CLOCK_SKEW_SECONDS`), so with the defaults nothing stays longer than 14 days, 5 minutes and the hour. Or the project's deletion |
| The names of the services that sent, when each last did, and the last resource of each | To say what arrived and what did not | The project's deletion |
| For each question, a note of when it was asked and which services had sent by then; not the question and not the answer | So that later pages answer from the same state | 30 minutes, then with the next question or the hourly round |
| The project: an id made at random, the SHA-256 of its two keys, when it was created, by the date and in the time nami had been running, the days on which somebody last came with each key, counted in that time too, and records and bytes of the month | To open the project and to hold its limits | Its deletion: at once by its read key; by itself when nobody uses it any more ([when a project goes](#when-a-project-goes)), checked every hour; or by the operator at a start |
| The times in which nami refused the project's telemetry: start, end and limit of each | To say in an answer what is missing from it | 14 days after the end of each (`NAMI_RETENTION_DAYS`), checked every hour, or the project's deletion |
| Each connection of Claude, to the sample too: which project (by the key's hash), which program (Claude's document, or the name and return address a program registered), the return address, SHA-256 of its code and tokens, one answer encrypted with a token nami does not have, and when it ends | To let Claude in without the key | 30 days without use, `claude mcp logout`, or the project's deletion with its read key; at most 20 for a project, 10,000 for the sample. When nami or the operator deletes the project, its connections open nothing from then on, and their rows go when Claude next calls `/mcp`, or 30 days after it last renewed its tokens |
| **In memory only:** the caller's IP address (of IPv6 the first half), with a count, when somebody types a wrong key, creates a project or opens the sample | To stop guessing and bulk creation | 15 minutes after the first wrong key; 24 hours after the first project or look at the sample; removed within the hour after that, or with a restart |
| nami's own log: an export nami could not read or store, or that was too large, and a failed question, each by the type of the error and its place in the code (an export over a limit of the project is not logged); a sign-in ended because its code or token came twice; a full store with project ids; and faults of nami itself (the database, the hourly round, the store of the sign-ins, the sample, the engine, the transport) with the message of the error | To run the copy | The host's rule. nami writes no address, key, telemetry or question into it; the message of a fault comes from the database or the runtime |

Beside these stand two facts about the copy and nobody in it: how long nami has been running with its last UTC timestamp (`running_time`),
and the stretches in which nami itself was not running (`refused_times` with empty `project_id`), expired after `NAMI_RETENTION_DAYS`.

Not kept: the keys themselves, tokens, cookies (none are set), names, passwords, payment data, anything Claude does not
send in a tool call. nami records no telemetry about its own calls in this mode, loads nothing into its pages but its own icon, and asks one other
site, claude.ai, for Claude's two public client documents; that request says nothing about the person.

Where it goes: an answer goes to Claude, and so to Anthropic, for the person who asked. Nowhere else.

What deletion does not reach, and the policy should say so:

- DuckDB marks deleted blocks as free and writes over them later; until then a reader of the volume could find remains. The
  file of the sign-ins overwrites what it deletes.
- Backups of the volume. Fly.io makes one a day unless it is told not to, and [`fly.toml`](../../fly.toml) tells it. On Railway the operator would have to switch them on; it keeps daily ones 6 days, weekly 27 and monthly 89
  ([backups](https://docs.railway.com/volumes/backups), read 2026-12-22). Off, there is nothing to say.
- The host's own records. What Fly.io keeps is in [deploy-fly.md](../deploy-fly.md#what-flyios-pages-say). Railway logs for each request the time, source address, path, method, status, sizes, durations and
  user agent, and beside it the network connections and DNS lookups of the service
  ([fields](https://docs.railway.com/observability/railql/data-sources)). It keeps them 7 days on Hobby and 30 on Pro
  ([logs](https://docs.railway.com/observability/logs); both read 2026-12-22). Its list of fields names no query string, no
  header but the user agent, and no body.

## What Anthropic asks of it

Read on 2026-12-22. Where a page states a preference, nami is built to it.

| Anthropic's words | Page | nami |
| --- | --- | --- |
| "For servers expecting high traffic from the directory, prefer CIMD or `oauth_anthropic_creds` over DCR." | [Authentication](https://claude.com/docs/connectors/building/authentication) | Client documents first; registration works as well |
| "Rotate refresh tokens for public-client connections." | the same | Each works once |
| "Software must only collect data from the user's context that is necessary to perform their function." | [Software Directory Policy](https://support.claude.com/en/articles/13145358-anthropic-software-directory-policy), 1.E | Of a tool call nothing is kept but the note above |
| "must not collect extraneous conversation data, even for logging purposes" | the same, 1.E | Neither question nor answer is stored or logged |
| "must provide a clear, accessible privacy policy link explaining data collection, usage, and retention" | the same, 3.A | `/privacy`, linked on the consent page |
| "must provide verified contact information and support channels" | the same, 3.B | `/support` and `/privacy`; nami does not start in this mode without a contact |
| "must provide a standard testing account with sample data" | the same, 3.D | [The sample project](#the-sample-project), one button and no account |

The pages name no retention period and no rule about deletion on request. 14 days and deletion by the person themselves are
nami's choice.

## What it costs

Measured on 2026-12-22 on GitHub's runners (Linux, amd64) with the image in a container of 1 GB, by
[`hosted_cost.py`](../../eng/scripts/hosted_cost.py): projects with 40,000 log records each, of the kinds and about the size Claude
Code sends. Memory as the kernel counts it for the container, both processes together.

| | Memory held | Page cache beside it | Store | Processor time so far |
| --- | --- | --- | --- | --- |
| Started, empty | 63 MB | 0 | | 0.3 s |
| 1 project at its cap | 259 MB | 27 MB | 28 MB | 5 s |
| 10 projects | 318 MB | 226 MB | 227 MB | 55 s |
| 40 projects | 190 MB | 450 MB | 627 MB | 233 s |
| The same, a minute after the last question | 153 MB | 461 MB | 627 MB | 236 s |
| The same, restarted | 64 MB | 0 | 627 MB | 0.4 s |

So a full project costs about 16 MB of store and 6 seconds of processor time, and memory does not grow with the projects. The
page cache is memory the kernel gives up when it is needed; since then nami releases it as well, at most every 30 seconds
and only after it has allocated 24 MiB, because a host may count it. At rest the copy uses 1 % of a core. A tool answered a full project in 10 ms to 1 s; deleting one took half a second.

The worst that one project could be filled with (one session of everything, a session for each record, one trace 38,000 spans
deep, 64 new names on every record, text that always matches) took a question 0.04 to 2.6 s and the container to 660 MB. Five
of these questions were refused because they read more than nami holds in memory for one; none ended the engine.

In money, with Railway's prices of 2026-12-22 (10 USD for a GB of memory and month, 20 USD for a core, 0.15 USD for a GB of
volume, 0.05 USD for a GB sent; the Hobby plan costs 5 USD and includes 5 USD of usage):

| | Expected | The most the limits allow |
| --- | --- | --- |
| Memory | 1 to 2.50 USD (100 to 250 MB) | 10 USD (1 GB all month, the replica limit) |
| Processor | about 0.20 USD | 3 USD (15 % of a core) |
| Volume | 0.10 USD (40 full projects) | 0.60 USD (4,000 MB) |
| Answers sent | cents | 0.75 USD (500 MB a day) |
| Sum | 1.50 to 3 USD, inside what the plan includes | about 14.50 USD |

On Fly.io a machine has a fixed price. The smallest that holds nami, with 512 MB, costs 4.93 USD in a month of 31 days at its limits, and what it answers and refuses there was measured
on its own ([deploy-fly.md](../deploy-fly.md#the-size)).

Asleep (Serverless) it should cost the volume alone; Railway's pages do not say so outright. What the limits do not cover is
the traffic of requests nami refuses, below.

## What a stranger can still do

The limits hold the bill and keep projects apart. They do not make strangers behave, and these stay open:

- **Fill the copy.** Nobody is asked who they are, so somebody with enough addresses can make 100 projects a day and send 100 MB
  to each. The store is full within hours, and nami then refuses everybody's telemetry until records expire or the
  operator removes projects (`NAMI_HOSTED_REMOVE`). It costs the volume's 0.60 USD a month, not more.
- **Use up the day.** A few projects that ask for the largest answers take the 500 MB of a day, or the processor's share, from
  everybody else. nami says so, and it passes.
- **Cost traffic that is refused.** A request without a valid key costs nami about a millisecond and a few hundred bytes of
  answer. A thousand of them a second for a whole month would be about a terabyte sent, some 50 USD, before the processor's
  time; nothing in nami can prevent that. The host's hard limit ends it, and with it every other service of the
  workspace. A workspace of its own, a proxy in front that drops floods, or a host with a fixed price would. The processor's time for refusals counts against the share of the
  copy like any other: some 150 a second use up what comes back of it, and once the saved-up hour is gone nami refuses the exports and questions of everybody until the flood ends.
- **Close the sample.** Whoever asks it without end takes its half of the copy from the others who try it, a reviewer among them. It then opens every
  ten minutes, for what some 15 visitors ask; nami names the wait. A limit for each visitor would end that. There is none. Projects that together take more than comes back, 21 MB of
  answers an hour, close it as well, for as long as they do.
- **Lose their project.** Whoever loses the read key has lost it. Whoever finds one can read and delete the project.
- **Send what they should not.** nami replaces credentials it recognizes and nothing else; personal data in telemetry is stored
  as sent.

Not tried: the mode on Fly.io, Railway or any other host, Claude on the web or in the desktop app against it, and a deletion while
many calls of the same project run.

## What proves it

- `tests/Nami.EndToEndTests/Hosted` runs the published `nami-mcp` and engine: the whole way from "Create a project" to an answer
  and the deletion; a start without what the mode needs; the month's records over the public port, the engine's port and
  gRPC, with the note in the answers, also after a restart; what the intake refuses (path, method, key, role, origin, size, no JSON); creation
  by one caller and by all, also many at once; exports counted by what they unpack to; slow senders; the answers of a day;
  many questions at once, also while the engine stands still, and more unknown keys at once than there are places; concurrent wrong keys on `/authorize`; stopped-and-restarted downtime reported in `not_recorded` (`"nami was not running"`) for pre-outage projects only; two projects
  that ask for each other's traces, sessions and snapshots with every tool; and that neither store holds a key or a token.
- The same tests open the sample with one button, find the answers to the three example questions in it, see that every tool's answer from it
  begins by saying what it is, use up its half of a day's answers while a project goes on asking, start the copy again and go on
  with the same sign-in; and they read the pages: the settings of the copy in the policy, no script, nothing from elsewhere.
- `SampleShopTests` tells forty days of the sample: its records below the month's limit, the whole story in any 24 hours, and every
  piece told once, also after nami refused it or was off.
- `HostedRulesTests` holds each limit as the pure function it is in `HostedRules.cs`, without a store and without a clock: the last
  tick of a month, which refusal comes first, what a metric stream counts, when a gap begins and ends, that it names the limit that refused, that a later one leaves it known, the units of calls and exports, the rest after them,
  the half of the copy that the sample leaves, when a project expires, one second before and
  at each deadline, also when the date is 33 days or eleven years ahead of nami's running time, or behind it,
  that the first one holds when a use and a deletion of a project fall into each other, when the store is full, that a rest window does not
  slide forward on rejected calls, and that deleted-project tombstones expire and stay bounded. `Allowance` and `Turns` are tested there too.
- `HostedProjectsTests` turns the clock over a real store: a month in which nami was off, an outage of two hours right before a deadline, a
  hard stop, a date that jumps by 60 days in both directions, a store without a note of its time, a gap that a hard stop follows at once, two gaps
  days apart, one before and one after the clock was set back, a gap and a use that could not be written before a clean stop; downtime
  longer than the 60-second grace (reported for existing projects, not for projects created after restart, and skipped on backward clocks);
  duplicate metric series in one export counted once; creation-slot rollback on write failure; the month, unused projects, a project that is refused every day for a month, a
  forgotten program for 90 days, a use while the round deletes another project, a use right before a stop, the writes of a day, a deletion that
  a stop interrupted, one that fails while the round goes on, an export that waited during one, every table empty after a deletion, the month's bytes, a day of metrics from an idle service and its next month, a value that comes late, a stream that begins small and grows, one that retention takes, the tools' answers beside those of a project of the operator, the services, the ceiling of the store, the share of processor time.
- Without a test of their own: the 10 seconds of a call, the 8 MiB of an export in this mode (the bound itself is tested in
  `StoredSizeBoundTests`), and the limit of the heap, which `hosted_cost.py` met five times without the engine ending.
- `SignInClockTests` covers the 20 sign-ins of a project and that addresses are forgotten.
- `eng/scripts/hosted_cost.py` measures; it is no test ([testing.md](../testing.md#measurements-outside-the-gate)).
- An independent reader in a fresh context attacked a running copy before the merge, on 2026-12-22. It got at nothing of another
  project. It found three limits that did not hold and one cheap way to use up the processor's share, all fixed, the first three
  with a test: twenty projects at once from one caller, because the count came after the creation; exports that declare
  4 MB and never arrive, which kept everybody else out for 15 seconds at a time; exports counted by their compressed
  size; and `/health`, which asked the store each time. Run again after the fix, its script got five projects and every
  export of the honest sender beside it was taken. It read the isolation and the deletion in the code and did not try them;
  the tests above do.
