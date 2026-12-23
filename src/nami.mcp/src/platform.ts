import { CONFIG } from "./contracts/generated/manifest.js";

/** The company on whose server nami runs, for those that name themselves to what they run. */
export interface Platform {
  readonly name: "railway" | "fly";
  /** The company's own name for the place of the server. */
  readonly region: string | undefined;
}

/**
 * Railway sets RAILWAY_PUBLIC_DOMAIN and Fly.io FLY_APP_NAME (docs.fly.io/machines/runtime-environment, read 2026-12-23);
 * undefined on any other machine. FLY_REGION alone does not say that nami runs there: people set it for Fly.io's command line.
 */
export function platformOf(environment: NodeJS.ProcessEnv): Platform | undefined {
  const region = (name: string) => environment[name]?.trim() || undefined;
  if (environment[CONFIG.RailwayPublicDomain] !== undefined) return { name: "railway", region: region(CONFIG.RailwayReplicaRegion) };
  if (environment[CONFIG.FlyAppName] !== undefined) return { name: "fly", region: region(CONFIG.FlyRegion) };
  return undefined;
}
