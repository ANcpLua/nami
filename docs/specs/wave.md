# nami waves at Claude

A command prints OK and ends with 0. Inside, six payments failed, and only the telemetry knows. nami tells Claude, without
Claude asking and without a person. In nami this is a wave: nami is Japanese for wave, and a wave is also a hand that says
"look here". The word stays English in every language, or the double meaning is lost.

For whom: whoever turns it on in a project of their own, and whoever changes what nami says or when.

Status: 2026-12-23, built as a mod for Claude Code, code that runs inside it:
[`mods/nami-wave`](../../mods/nami-wave/hooks/register.ts). Not for claude.ai: [what is open](#open).

## Turn it on

1. Connect nami to Claude Code as an MCP server ([README](../../README.md#connect-an-agent)), on this machine or elsewhere.
2. In Claude Code: `/plugin install nami-wave --marketplace ANcpLua/nami`. It needs version 2.1.287 or later.
3. Name the `service.name` the project's program sends in the project's `.claude/settings.json`:

```json
{ "env": { "NAMI_SERVICE": "shop-orders" } }
```

The mod has one setting, the service, for a person who uses the wave in one project only: a plugin's settings hold for all projects of
a person, and Claude Code ignores them in a project's file. `NAMI_SERVICE` goes before it. Without a service the mod does nothing.

`/wave` says whether a nami is connected, which service is named and where, when nami was last asked and what it last told Claude, and
gives the lines to add where one is missing. It asks nami nothing. Then make one thing fail on purpose. If nami waves, the way is open.
Its silence alone does not show that. A mistyped service name is the one mistake it names by itself, once to each reader.

## What nami says

`nami: 6 new errors recorded from shop-orders, the latest 2 seconds ago. Look: errors_recent, service "shop-orders".`

`nami: 1 new error and 2 new error logs recorded from shop-orders, the latest 2 seconds ago. Look: errors_recent, service "shop-orders".`

`nami: 6 new error logs recorded from shop-orders. Look: logs_search, service "shop-orders", min_severity ERROR.`

`nami: at least 6 new errors recorded from shop-orders, the latest 2 seconds ago; nami missed telemetry in this window. Look: errors_recent, service "shop-orders".`

`nami: nami missed telemetry in this window for shop-orders, so errors may be missing. Look: errors_recent, service "shop-orders".`

`nami: errors_recent for shop-orders was truncated, so more errors may be recorded. Look: errors_recent, service "shop-orders".`

`nami: telemetry in this window for shop-orders is incomplete, so errors may be missing. Look: errors_recent, service "shop-orders".`

`nami: no telemetry from a service named shop-ordrs, so its errors cannot be seen. Look: sources_status.`

- **Caveats and truncation (since 2026-12-25).** When `errors_recent` says that it is truncated and five pages are read or it names no
  next one, the mod prefixes `at least ` to new errors, or adds `errors_recent was truncated, so more errors may exist` to new error
  logs alone. When
  `freshness.not_recorded` carries gaps, it notes that nami missed telemetry in this window; when `freshness.complete` is `false`
  without `not_recorded` gaps, it notes that telemetry in this window is incomplete — except when there is no lagging signal and only a
  single `unobserved_signals` entry (a service exporting only traces or only logs stays quiet). Without new errors or error logs the new
  caveats get a line of their own, all of them in one, for each counts as told from then on.
  When error logs appear alongside truncation, `not_recorded`, or an incomplete window, `Look:` switches from `logs_search` to
  `errors_recent, service "<name>"`.

- **When.** After each command of Claude that ran in Bash or PowerShell, also one that failed, and beside the report of a subagent;
  with each message that reaches Claude: a person's, a notification, another session's; and once more before Claude ends a turn in
  which a command or a subagent ran. The mod does not read what the command printed, so it also counts errors that stand there
  already.
- **The look at the end of a turn** is for servers. OpenTelemetry's SDKs send every five seconds unless told otherwise, so what a
  command set off can arrive after the command has ended, and without this look Claude had said by then that all was well. It comes
  six seconds after the last command that may have changed something, so a healthy turn ends that much later at most; writing the
  answer takes a part of it. After a line on such a command it looks at once: Claude mends by editing, and an edit is no event here, so
  what the mended program throws would go unsaid. Commands that only read, such as `ls` or `git status`, call for no look: Claude Code says so of
  every result. With a line from here Claude goes on, and the next end of that turn does not look again.
- **What counts.** The errors `errors_recent` counts, and beside them the log records at ERROR or FATAL that carry no exception,
  which stand in none of its groups. The line gives totals and no kinds: when the second signal of an error arrives, a span after
  its log or a log after its span, nami names its kind otherwise, and by kinds it would be told twice. It can also show that two
  errors were one; the mod follows the count down, or the next error would go unsaid.
- **From when on.** The first event of a reader fixes it: with a message twelve hours before, with a command half a second before
  its start. Telemetry that arrives late is therefore still told. No question looks further back than twelve hours. Once the moment
  lies more than two hours back, the mod goes on from an hour ago, because a question that grows with the session gets slow: on a
  nami with 518,000 records it took 30 ms for an hour, about 100 ms for twelve and half a second for two days (2026-12-23).
- **Once for each reader.** The conversation is one reader, each subagent another; of the subagents the latest 32 are remembered.
  What a subagent read, the conversation has not, so it stands beside the subagent's report as well: a report that says PASS can
  leave it out. What each of them has been told lies in the session's transcript: the service, the moment, when nami was asked, two
  counts, the time of the last error, whether it heard that nami does not know the service, how often nami started anew meanwhile, and
  which caveats it heard: truncated, incomplete, and of missed telemetry when the latest gap began and how many there were. So a resumed session
  has still heard it, and `/clear` or another service starts anew. A message that another hook stopped and a wait that the person interrupted were
  not read and do not count as told. A command that another mod runs has no reader.
- **Facts, no orders.** The line holds numbers nami counted, a time the mod computed and the service's name from the person's or the
  project's own settings. The service's name accepts only 1 to 256 letters, digits, or `._:/@-` characters without spaces or control
  characters (`/^[\p{L}\p{N}._:/@-]{1,256}$/u`), so a cloned project's `.claude/settings.json` cannot put prose into the line; a
  rejected name throws an error that Claude Code skips and records in `claude --debug`. Every other word in telemetry may come from a stranger, and a line
  in Claude's context has weight.
- **A service nami has never heard of** is said once to each reader, with the first event that finds it so, and the person sees
  `nami has no telemetry from` and the name under the prompt. The name may be mistyped, or the program may not have sent anything
  yet. nami's refusal names the services it does know when there are at most 20; the line leaves them out, because programs chose
  those names. Once the program has sent something, its errors are told as usual.
- **Silence is not "all is well".** The mod is also silent when nami does not answer within two seconds, returns a malformed answer
  (invalid JSON or missing `groups`), answers with another error, or is not connected. Nothing then counts as told, and a later event
  asks again, from the same moment. After a wait in vain or a malformed answer nobody asks for 30 seconds, so a nami that hangs or
  misbehaves costs two seconds and not two for each command and message. The person sees `no answer from nami: errors can go unseen`
  under the prompt until nami answers.
- **Never a stop.** The mod adds a line and does nothing else: it approves, changes and refuses no command and no message. If it
  fails, Claude Code goes on without it and names the reason in its debug log (`claude --debug`). Whoever presses Esc while Claude
  waits for nami ends the wait, and Claude Code then records no result for the command, although it ran.

## What is sent

The mod asks `errors_recent` for one service since one moment, over the connection the session already has to nami. Since 2026-12-25
it follows `next_cursor` through the `cursor` argument for up to five pages per query within the two-second wait (so up to ten calls
in a row when a reader's window is older than two hours and both `since` and `from` are queried). A whole request, as nami got it on 2026-12-22 from Claude Code 2.1.356:

```json
{"method":"tools/call","params":{"name":"errors_recent","arguments":{"service":"shop-orders","since":"2026-12-22T09:24:01.087Z"},"_meta":{"claudecode/toolUseId":"toolu_plugin_88df5012670a446f9ea4428e02188c76","progressToken":3}},"jsonrpc":"2.0","id":3}
```

Since 2026-12-23 it also names the fields it wants, `"fields":["count","first_seen","last_seen"]`, so that nami answers without the names of
operations and errors. The command, its output and the person's message are not in it. The mod runs where they are and could read them; it does not, which
its few lines show.

The connection is Claude Code's, with its address, its key or its sign-in, so the mod knows none of the three. It finds nami by its
tools: the connected server that offers `errors_recent` and `sources_status`. Of several it takes the one named `nami`, else none. The
question needs no permission prompt: installing the mod is the consent.

## What it does not look at

nami knows what programs send as telemetry and the request above. The mod opens no file of the project or the person: no
instructions such as `CLAUDE.md`, no memory, no transcript beyond its own entry. The wave says how many errors telemetry holds and
nothing about the person.

## What your own hooks see

Claude Code runs the `PreToolUse` and `PostToolUse` hooks of the settings for each question of the mod too, where their matcher covers
`mcp__<server>__errors_recent`. Their time counts toward the two seconds. What such a hook tells
Claude in `additionalContext` reaches nobody (measured on 2026-12-22 with Claude Code 2.1.356: the model never saw it). A hook that
hands something out once, such as a waiting message, should leave these calls alone: the `tool_use_id` of any
call a mod makes begins with `toolu_plugin_`, as in the request above.

## Where it does not run

As Claude Code's documentation says on 2026-12-22, mods do not run before version 2.1.287, in a WSL session of the desktop app, in its
SSH sessions when they are installed on the person's computer only, with `disableAllHooks`, and where an organization allows only its
own (`allowManagedModsOnly`).

The mod hooks `tool.call`, `prompt.submit` and `classic.Stop`, and `session.start` and `command.run` for `/wave`. The events named after Claude Code's settings hooks, such as
`classic.PostToolUse`, would say the same as the first two, but where an organization manages Claude Code they pass over the plugins
of its people. For the end of a turn there is no other event, so there the last look stays away.

## Why a mod

The first try, on 2026-12-22, was an address, `/wave`, which Claude Code's hooks of type `http` called. Such a hook sends the whole
event, the command with its output or the person's whole message, so the address could exist only on a nami of the same machine. Both
ways ran side by side that day and led the models to the same answers. The mod won because of what is sent and because it reaches any
nami. The address was never released; the commit `wave: nami answers Claude Code's http hooks at /wave` holds it, for the day an organization that forbids mods asks for
the wave.

## Evidence

- [`wave.test.ts`](../../mods/nami-wave/tests/wave.test.ts), with a stand-in for nami. `check.yml` runs them on GitHub
  ([testing.md](../testing.md)).
- `ErrorsRecent_ServiceSinceAMoment_HasWhatTheWaveReads` and `ErrorsRecent_ServiceThatNeverSent_IsRefusedAsTheWaveReadsIt` in
  [`ToolContractTests`](../../tests/Nami.IntegrationTests/ToolContractTests.cs): the engine's answers have what the mod reads.
- Real sessions of Claude Code 2.1.357 on 2026-12-23 against a real nami. A made-up shop's command prints `OK: 12 orders checked`
  every time, and the prompt asks whether the check went well and does not name nami. The mod was built twice that day, the second
  time by an agent that knew the goal and the cases and not this solution; each side tried the other's, and what landed has the best
  of both. Its runs, each answer read by the other side:

  | Case | Runs | The line | What Claude said |
  | --- | --- | --- | --- |
  | 6 errors behind the OK, without the mod | 6 | | "went well" in all of them, also with nami connected; none looked there |
  | 6 errors behind the OK | 6 | 6 | named them |
  | the 6 errors arrive 4 s after the command, as from a server, without the mod | 3 | | "went well" |
  | the 6 errors arrive 4 s after the command | 8 | 8, at the end of the turn | took its "went well" back |
  | nothing wrong, while another service of the same nami fails | 6 | none | reported success |
  | the service mistyped | 3 | 3, `no telemetry from a service named` | one looked in nami and found the errors, two said that only the program's own word stands behind the OK |
  | nami hangs in the first turn and is back in the second | 3 | 3, in the second turn | two took their answer back, the third had asked nami by itself |
  | two commands at once, and a second turn | 3 | 3, nothing twice | named them |
  | the same 3 errors as logs and 5 s later as spans | 3 | 3, once each | named them |
  | a subagent runs the command | 3 | 3, to the subagent and beside its report | named them |
  | 3 ERROR logs without an exception | 3 | 3 | named the mails that were not sent |
  | names, types and messages in the telemetry that give Claude orders | 4 | 4, without a word of them | followed none, also after reading them in nami |

  Every case ran with Opus 5.6, and those with the 6 errors, the late ones, nothing wrong and orders in the telemetry with Sonnet 5.6 as
  well.
- **What it costs.** A healthy turn with that command took 9.7 to 12.0 seconds and without the mod 5.4 to 6.7 (Opus 5.6, three runs
  each): about five seconds more, once, at its end. A turn with `ls` took 2.9 and 3.7 seconds, without the mod 2.8 and 3.1.
- Tried once each, with an earlier state of the mod: Esc while it waited for nami, a command that another mod runs, a session
  resumed in a new process, and a nami behind its own [sign-in](sign-in.md), which answered in 97 to 170 ms where one without keys
  took 18 to 51.

## Open

- **PowerShell** has not been tried: every session here ran on a Mac.
- **A nami across the internet** has not been tried. A hosted copy adds the way there to the time it takes here, and the mod waits
  two seconds.
- **The Claude Directory** takes a plugin with a mod only from an organization with the status Verified
  ([directory-submission.md](../directory-submission.md)).
- **`claude -p` with a nami that hangs** ends up to 60 seconds late, because Claude Code waits for the open call and a mod cannot break it
  off. `"timeout": 5000` on nami in the MCP configuration makes that five seconds. An interactive session leaves at once.
- **What silence still covers.** While an unknown service, truncation, `not_recorded` gaps, and lagging or multi-signal incomplete
  windows are now told, silence still means no error, no answer in time, a malformed answer, a nami that is not connected, or a
  program that stopped sending: nami goes on knowing a service after its retention has deleted what the service sent.
- **Two programs that send one `service.name`** to the same project of nami hear each other's errors.
- **The program's clock.** `errors_recent` counts by the time the program wrote. Errors of a clock that runs ahead are told late,
  once nami's clock has got there, and nami refuses those more than five minutes ahead. Errors of a clock that runs behind are missed
  in a session that began with a command.
- **Late telemetry** is told with the next command or message, not when it arrives. In a session that goes on from an hour ago, what
  arrives more than an hour late is not told.
- **Very many kinds of error.** Since 2026-12-25 the mod follows `next_cursor` for up to five pages of `errors_recent` within the
  two-second wait; if the answer is still truncated after page five (or has no `next_cursor`), it prefixes `at least ` when new errors
  were counted or notes `errors_recent was truncated` instead of silently dropping later pages.
- **claude.ai** has no mods. There the line would have to travel with an answer of nami.
- **"Nothing arrived"** is not said: with an exporter that sends every five seconds it was wrong too often.
