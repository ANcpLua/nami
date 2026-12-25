/** What one reader has been told. It lies in the transcript, so it holds no word that a program sent. */
export interface Told {
  /** The service it is about, by the name its owner gave it: another one is another story. */
  readonly service: string;
  /** From when on nami is asked, in milliseconds since 1970. */
  readonly since: number;
  /** When nami was asked for the two counts below, in milliseconds since 1970. */
  readonly asked: number;
  /** How many of the errors since then have been told, and how many of the ERROR log records without an exception. */
  readonly errors: number;
  readonly logs: number;
  /** When the last error told was, in milliseconds since 1970. */
  readonly last: number;
  /** Whether the reader heard that nami knows no such service. */
  readonly isUnknown: boolean;
  /** Incremented whenever a nami restart is detected, so a dropped message from an earlier epoch never corrupts a newer one. */
  readonly epoch?: number;
  /** Whether this reader was already told that the current window's answer was truncated. */
  readonly isTruncated?: boolean;
  /** Numeric fingerprint of the latest `not_recorded` gap already told to this reader (0 when none). */
  readonly missedGap?: number;
  /** Number of `not_recorded` gaps already told to this reader (0 when none). */
  readonly missedCount?: number;
  /** Whether this reader was already told that telemetry in the current window is incomplete. */
  readonly isIncomplete?: boolean;
}

/** By reader: the conversation itself, and each subagent by its id. What one of them read, the others have not. */
export type Heard = Readonly<Record<string, Told>>;

declare module "claude-code" {
  interface PluginState {
    "nami-wave": { heard: Shaped<Heard | null> };
  }
}
