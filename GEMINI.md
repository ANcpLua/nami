# nami, for agy

nami is an OpenTelemetry collector with DuckDB storage and a read-only MCP server for AI agents (`README.md`).
Start at `docs/next.md`: the five goals, what works, what does not, and the next steps, written for the next
agent. When you finish a step, change that file in the same pull request.

agy (Neon, Helium) reads this file. As of 2026-12-21 nami has no `CLAUDE.md`; Claude Code works from the same
documents under `docs/`.

## Where to work

- Leave the clone `~/RiderProjects/nami` on a clean `main` and work in a worktree
  (`git worktree add ../nami-wt-<topic> -b <branch> origin/main`): several agents work in nami at the same
  time, and a branch switched in the clone moves the files under all of them.
- The TypeSpec contract under `contracts/` is the source of the generated C# and TypeScript. Load the
  `nami-typespec` skill before you write `.tsp`: its syntax notes are probes compiled against the pinned
  TypeSpec release.
- When a task adds or changes a test, read `~/.claude/skills/mstest/SKILL.md` first, before you search the code: it
  knows what the pinned MSTest version changed, such as how a data row keeps its test's name in a report, and the traps
  of its analyzers.
- `skills/nami-debug/SKILL.md` is the investigation playbook for nami's MCP tools; `.agents/skills/nami-debug`
  links to the folder `skills/nami-debug`, so agy loads it in this repository.

## Gate and landing

`docs/testing.md` owns both; this is its short form as of 2026-12-22.

- A change lands through a pull request that merges itself:
  `git push -u origin <branch>`, then `gh pr create --fill && gh pr merge --auto --rebase`. GitHub runs the
  gate (four code jobs) and the Lean `proofs` job and merges when both are green.
- On the Mac, compile and run the tests your change can affect, through `heavy <command>` (two slots shared by
  all agents; exit 75 means try again). The full local gate, `./eng/build.sh Check --Configuration Release`,
  repeats GitHub's four code jobs, not the `proofs` job; use it for what only macOS shows, such as paths,
  process handling and the published Mac binary.
- A change whose every path lies under `docs/` (except `docs/semconv/` and `docs/assets/`) or `.agents/`, or is
  `README.md`, `GEMINI.md` or another path on the list in `docs/testing.md`, skips the four code jobs. A change under
  `skills/` runs them: since 2026-12-21 `nami-mcp` compiles `skills/nami-debug/SKILL.md` into itself. Decision
  0004's name check runs on every pull request either way.
- After the merge, remove the worktree and the branch.

## Releases

As of 2026-12-21 nami has no versioned release: no `v0.1.0` tag, and `Nami.Instrumentation` is packed locally
but not published to nuget.org (`docs/next.md`, next step 2: open until decided). A versioned release happens
when a work order names it. The container image is another matter: `.github/workflows/container.yml`
publishes `ghcr.io/ancplua/nami:latest` and `:sha-<short>` by itself when a push to `main` changes the paths
it watches, and a `v*` tag would publish that tag too.
