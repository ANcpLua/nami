import { memorySkillFiles, SkillsExtension } from "@modelcontextprotocol/server/ext/skills";
// The playbook's one copy is skills/nami-debug/SKILL.md; agy reads the same file through .agents/skills/nami-debug.
// Bun compiles its text into nami-mcp, so a host serves the playbook of its own build and reads no folder at run time:
// the container and the published binary have none.
import namiDebug from "../../../skills/nami-debug/SKILL.md" with { type: "text" };

/// The MCP Skills extension (io.modelcontextprotocol/skills, SEP-2640) with one skill, nami-debug, served at
/// skill://nami-debug/SKILL.md to every client of every transport, also a remote connector that installs no plugin.
/// Strict: a SKILL.md that the extension would drop (its name, description or frontmatter) stops the host at its start,
/// so a build never serves the tools without their playbook. Its cache hint is the one tools/list has (server.ts): the
/// skill is the same for every caller and changes only with the binary.
export const skills = await SkillsExtension.load(memorySkillFiles({ "nami-debug/SKILL.md": namiDebug }),
  { strict: true, cacheHint: { ttlMs: 3600000, cacheScope: "public" } });
