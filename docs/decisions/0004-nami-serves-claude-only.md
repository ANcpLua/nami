# 0004. nami serves Claude only, and goes as deep into Claude as its agents decide

- Status: accepted
- Date: 2026-12-11
- Decided by: Alexander

## Question

Which agents does nami serve? The PRD still names an OpenAI plugin beside the Claude
connector, and the Mac also runs Neon (Gemini, through `agy`). Every further agent
family would need its own telemetry, its own captures and its own tool contract checks.

## What mattered

- Decision 0001 already makes nami a Claude connector; the PRD's note of 2026-11-15 says
  an OpenAI plugin is not part of nami.
- Claude Code's telemetry alone changed in at least eight releases between 2.1.331 and
  2.1.346 (its changelog, read 2026-12-11): span status, `error.type`, tool names,
  `canonical_model`, cost per request, `plugin_event`, the desktop `service.name`.
  Keeping one vendor's capture current is already steady work.
- Alexander, 2026-12-11: nami is for Claude, not for ChatGPT or Codex, and for now not for
  Neon, "weils schwer genug ist", unless everything switches to Neon only. How deep nami
  goes into Claude is the agents' decision, not theirs.

## Options

- **Every agent family.** Wider reach; each family multiplies captures, tests and
  contracts, and none of them gets nami's full attention.
- **Claude now, Neon later.** Keeps a second family in view, which pulls the design
  towards what both send.
- **Claude only.** nami can rely on what only Claude sends.

## Decision

Claude only: the Claude connector, Claude Code and Cowork. nami may build on Claude Code's
own records (its span status, `error.type`, `agent_id`, cost and token keys, event
sequence) instead of the subset every vendor sends. The agents that build nami decide how
deep that goes.

## Consequences

- No OpenAI plugin, no Codex bundle and no Gemini or `agy` connector are built or tested.
  The `openai` and other vendor groups in `docs/semconv` stay as the upstream registry
  lists them; nami does not promise to read them.
- The Claude Code capture (`tests/Nami.IntegrationTests/Fixtures/ClaudeCodeOtlp`) follows
  every release whose changelog changes the telemetry, as its README says.
- nami never reads or sets a variable whose name starts with `ANT_` (Alexander, the night of
  2026-12-11). `AntVariableNameTests` fails when such a name appears in any file of the repository
  outside this record.
- A switch to Neon only is a new record that supersedes this one.
