import { createHash, randomBytes } from "node:crypto";
import type { EngineProject } from "../contracts/generated/api.js";
import { EngineError, type Engine } from "../engine.js";

/** What nami holds a project to, as the engine reported it at its start; the pages say it before anybody agrees. */
export interface HostedLimits {
  readonly records: number; readonly megabytes: number; readonly days: number; readonly requestBytes: number;
  /** Days without use after which a project is deleted, the same for one that was never used, and the most that sending alone keeps one. */
  readonly idleDays: number; readonly unusedDays: number; readonly sendingDays: number;
  /** Minutes between two rounds in which nami deletes what is over. */
  readonly roundMinutes: number;
}

/** Both keys of a new project. They exist here and on the page that shows them, once; the engine gets their hashes. */
export interface NewProject { readonly id: string; readonly readKey: string; readonly ingestKey: string }

/** Why the engine did not make a project: a limit of this copy, in words for the person who asked. */
export class NoProject extends Error {}

/** The SHA-256 of a key in hex, which is all that nami keeps of it (HostedProjects.Hash). */
export const keyHash = (key: string) => createHash("sha256").update(key).digest("hex");
/** A longer text than any key is not worth its hash (OtlpApiKeyValidator.LongestKey). */
const LONGEST_KEY = 256;

/** The projects of a hosted copy as the host sees them: every question goes to the engine, which alone keeps them. */
export class Projects {
  /** Most distinct uncached project-key lookups allowed in flight at once, keeping engine slots free for /mcp and /health. */
  private static readonly MAX_LOOKUPS = 8;
  /** The questions for a project that wait for their answer, by the hash of its key. */
  private readonly looking = new Map<string, Promise<EngineProject | undefined>>();
  constructor(private readonly engine: Engine, readonly limits: HostedLimits) {}

  /** The project a key opens, or undefined. */
  async find(key: string): Promise<EngineProject | undefined> {
    return key.length === 0 || key.length > LONGEST_KEY ? undefined : this.byHash(keyHash(key));
  }

  /**
   * The project of a key, by the key's hash. Every request asks this first, so requests with one key that wait at the same
   * time share one question and its answer. Each asked for itself until 2026-12-22: a burst of one project then took the
   * places in which the others' questions wait for the engine, before the limit on its calls (engine.ts) could count one.
   * Since 2026-12-25, distinct concurrent lookups are also capped at MAX_LOOKUPS so a flood of unknown keys cannot fill
   * the engine's max_pending (32) queue and starve /mcp or /health.
   */
  byHash(hash: string): Promise<EngineProject | undefined> {
    const waiting = this.looking.get(hash);
    if (waiting) return waiting;
    if (this.looking.size >= Projects.MAX_LOOKUPS)
      return Promise.reject(new EngineError("collector_unavailable", "Too many concurrent project key lookups; retry shortly."));
    const asked = this.ask({ method: "find_project", keyHash: hash })
      .finally(() => { if (this.looking.get(hash) === asked) this.looking.delete(hash); });
    this.looking.set(hash, asked);
    return asked;
  }

  /** Makes a project, somebody's own or the sample. Its keys say what they are for, so that a person can tell them apart, and carry 256 random bits. */
  async create(readKey = `nami_read_${randomBytes(32).toString("base64url")}`, ingestKey = `nami_send_${randomBytes(32).toString("base64url")}`, sample = false): Promise<NewProject> {
    const project = await this.ask({ method: "create_project", readKeyHash: keyHash(readKey), ingestKeyHash: keyHash(ingestKey), sample });
    return { id: project!.projectId, readKey, ingestKey };
  }

  /** Deletes the project of a read key with everything in it; false when no project has the key. */
  async remove(readKeyHash: string): Promise<boolean> {
    return await this.ask({ method: "delete_project", readKeyHash }) !== undefined;
  }

  /** Undefined means that there is no such project; an engine that cannot say so is an error, never that answer. */
  private async ask(ask: Parameters<Engine["project"]>[0]): Promise<EngineProject | undefined> {
    const reply = await this.engine.project(ask).catch((error: unknown) => {
      // An engine that ended while it was asked leaves its own error. For who asked it is the same as no room: come again.
      throw error instanceof EngineError ? error : new EngineError("collector_unavailable", "The engine is unavailable.");
    });
    // Whoever asks after a project was made or deleted does not get the answer to a question from before.
    if (ask.method !== "find_project") this.looking.clear();
    if (!reply.isError) return reply.project;
    if (reply.code === "not_found" && ask.method !== "create_project") return undefined;
    if (reply.code === "limit_reached") throw new NoProject(reply.message);
    throw new EngineError("collector_unavailable", reply.message);
  }
}
