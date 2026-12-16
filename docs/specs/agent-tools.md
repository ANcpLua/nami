# Agent tools

Status: Input for [docs/next.md](../next.md) step 1 ("Instrumentation an agent can ask for"), quotes recorded on 2026-12-16. Design is not yet drafted; a design proposal comes in a separate pull request and stays a proposal until Alexander confirms.

## Alexander's quotes

Pasted by Alexander in the nami session on 2026-12-16 20:27 Europe/Vienna (`2026-12-16T19:27:36Z`):

> What makes it work well for Claude? Claude doesn't love it, but it is built the way an LLM needs tools built, and that's rarer than it sounds. Most "wrap our REST API in MCP" servers are terrible for a model: hundreds of endpoints with near-identical names, and every call returns a wall of JSON that eats the context window. Datadog's design choices counter exactly those failure modes. The tools are grouped into toolsets you switch on per task (in Claude Code you run /ddtoolsets to enable or disable groups of product-specific tools, like apm or llmobs), so the model sees a small, relevant menu instead of the whole catalog. The tools let the model query and filter rather than dump, so it asks for the ten error logs it needs instead of receiving ten thousand lines. Everything in Datadog shares one tag vocabulary (service, env, version), so a service name pulled from a monitor is the same string that works in a log search or a trace query, which lets the model pivot between signals without translation. And the Claude Code plugin bundles skills, which are written instructions telling Claude how to run an investigation with those tools, not just what the tools are. That last part is underrated: a model with good tools and no playbook still flails.

> The Swiss army knife thing: close, but the blades don't use each other. It's one server exposing many small, single-purpose tools (search logs, get monitor, query metric, get trace). The orchestration happens in Claude: it decides the sequence, calls one tool, reads the result, decides the next one. The one real "tool that uses tools" element is MCP Apps, where a tool result carries a rendered UI card instead of plain text, and you can then ask follow-ups about what the card shows.

> Fusing them gives you a service whose SLO is "ingest 2M spans/s" and "answer a log search in 300ms" at the same time, with one auth model for two threat surfaces. Datadog separates these; so does every serious backend. The MCP server is a thin adapter over the query engine, nothing more.
