import { createHash, randomBytes } from "node:crypto";
import type { EngineProject } from "../contracts/generated/api.js";
import { EngineError, type Engine } from "../engine.js";

/** What nami holds a project to, as the engine reported it at its start; the pages say it before anybody agrees. */
export interface HostedLimits {
  readonly records: number; readonly megabytes: number; readonly days: number; readonly requestBytes: number;
  /** Days without use after which a project is deleted, and the same for one that was never used. */
  readonly idleDays: number; readonly unusedDays: number;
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
  constructor(private readonly engine: Engine, readonly limits: HostedLimits) {}

  /** The project a key opens, or undefined. */
  async find(key: string): Promise<EngineProject | undefined> {
    return key.length === 0 || key.length > LONGEST_KEY ? undefined : this.byHash(keyHash(key));
  }

  async byHash(hash: string): Promise<EngineProject | undefined> {
    return this.ask({ method: "find_project", keyHash: hash });
  }

  /** Makes a project. Its keys say what they are for, so that a person can tell them apart, and carry 256 random bits. */
  async create(readKey = `nami_read_${randomBytes(32).toString("base64url")}`, ingestKey = `nami_send_${randomBytes(32).toString("base64url")}`): Promise<NewProject> {
    const project = await this.ask({ method: "create_project", readKeyHash: keyHash(readKey), ingestKeyHash: keyHash(ingestKey) });
    return { id: project!.projectId, readKey, ingestKey };
  }

  /** Deletes the project of a read key with everything in it; false when no project has the key. */
  async remove(readKeyHash: string): Promise<boolean> {
    return await this.ask({ method: "delete_project", readKeyHash }) !== undefined;
  }

  /** Undefined means that there is no such project; an engine that cannot say so is an error, never that answer. */
  private async ask(ask: Parameters<Engine["project"]>[0]): Promise<EngineProject | undefined> {
    const reply = await this.engine.project(ask);
    if (!reply.isError) return reply.project;
    if (reply.code === "not_found" && ask.method !== "create_project") return undefined;
    if (reply.code === "limit_reached") throw new NoProject(reply.message);
    throw new EngineError("collector_unavailable", reply.message);
  }
}
