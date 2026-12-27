import { createHash, timingSafeEqual } from "node:crypto";
import { BlockList, isIP } from "node:net";
import type { Platform } from "../platform.js";
import type { ReadKey } from "./store.js";

/** The fewest characters of a read key that may be typed into a public page: what Railway's secret(32) makes. */
export const SHORTEST_KEY = 32;

const cachedDigests = new WeakMap<ReadKey, { readonly key: string; readonly digest: Buffer }>();

/** Fixed-length SHA-256 digest of a credential text for constant-time comparison. */
export const keyDigest = (text: string): Buffer => createHash("sha256").update(text).digest();

function digestOf(entry: ReadKey): Uint8Array {
  if (entry.digest !== undefined && entry.digest.byteLength === 32) return entry.digest;
  const cached = cachedDigests.get(entry);
  if (cached !== undefined && cached.key === entry.key) return cached.digest;
  const digest = keyDigest(entry.key);
  cachedDigests.set(entry, { key: entry.key, digest });
  return digest;
}

/** The read key that was typed, or undefined. Every key is compared over fixed-length SHA-256 digests, so neither key length nor position leaks. */
export function typedKey<T extends ReadKey>(keys: readonly T[], typed: string): T | undefined {
  const given = keyDigest(typed);
  let match: T | undefined;
  for (const key of keys) if (timingSafeEqual(digestOf(key), given)) match = key;
  return match;
}

// Addresses that are never a stranger's own on the Internet: a request from one came through a proxy or from here.
const near = new BlockList();
for (const [net, prefix] of [["10.0.0.0", 8], ["100.64.0.0", 10], ["127.0.0.0", 8], ["169.254.0.0", 16], ["172.16.0.0", 12], ["192.168.0.0", 16]] as const)
  near.addSubnet(net, prefix, "ipv4");
for (const [net, prefix] of [["::1", 128], ["fc00::", 7], ["fe80::", 10]] as const) near.addSubnet(net, prefix, "ipv6");

const plain = (address: string) => address.trim().replace(/^::ffff:(?=\d+\.)/i, "");

/**
 * Where a platform's proxy names the caller, whatever the caller wrote there: Railway in X-Real-IP (docs.railway.com, read
 * 2026-12-22), Fly.io in Fly-Client-IP (docs.fly.io/networking/request-headers; a forged one came back replaced, tried at
 * debug.fly.dev on 2026-12-23). The last entry of X-Forwarded-For is Fly.io's own address there, the same for everybody.
 */
const CALLER_HEADER: Readonly<Record<Platform["name"], string>> = { railway: "x-real-ip", fly: "fly-client-ip" };

/**
 * Who to count a wrong key against. A proxy adds the caller it saw as the last entry of X-Forwarded-For, and a platform's
 * has a header of its own, which another proxy may pass on as the caller wrote it, so it counts on that platform only.
 * Either is believed only from a connection out of a private network, because
 * a direct caller writes there what it likes. An IPv6 caller counts by its /64, the smallest network a customer gets.
 */
export function caller(peer: string | undefined, headers: Headers, platform: Platform["name"] | undefined): string {
  const own = plain(peer ?? "");
  const family = isIP(own);
  const told = plain((platform ? headers.get(CALLER_HEADER[platform]) : headers.get("x-forwarded-for")?.split(",").at(-1)) ?? "");
  const address = family !== 0 && near.check(own, family === 4 ? "ipv4" : "ipv6") && isIP(told) !== 0 ? told : own;
  if (isIP(address) !== 6) return address;
  const expandV4 = (parts: string[]) => {
    const tail = parts.at(-1);
    if (!tail || !tail.includes(".")) return parts;
    const octets = tail.split(".").map(Number);
    return [...parts.slice(0, -1), ((octets[0]! << 8) | octets[1]!).toString(16), ((octets[2]! << 8) | octets[3]!).toString(16)];
  };
  const [head = "", tail] = address.toLowerCase().split("::");
  const first = head === "" ? [] : expandV4(head.split(":"));
  const last = tail ? expandV4(tail.split(":")) : [];
  const all = tail === undefined ? first : [...first, ...Array<string>(Math.max(0, 8 - first.length - last.length)).fill("0"), ...last];
  const groups = all.map(group => Number.parseInt(group, 16));
  // An IPv4 address inside IPv6, written in hex or non-canonical mapped dotted form: counts as itself, not a shared /64.
  if (groups.slice(0, 5).every(group => group === 0) && groups[5] === 0xffff)
    return [groups[6]! >> 8, groups[6]! & 255, groups[7]! >> 8, groups[7]! & 255].join(".");
  return groups.slice(0, 4).map(group => group.toString(16)).join(":");
}

/** So many tries for each name in a window that starts with the first of them. */
export class Tries {
  private static readonly names = 10_000;
  private readonly seen = new Map<string, { count: number; until: number }>();
  constructor(private readonly most: number, private readonly window: number, private readonly now: () => number = Date.now) {}

  /** The seconds this name has to wait; 0 when it may try. */
  wait(who: string): number {
    const entry = this.seen.get(who);
    if (!entry) return 0;
    if (entry.until <= this.now()) { this.seen.delete(who); return 0; }
    return entry.count >= this.most ? Math.ceil((entry.until - this.now()) / 1000) : 0;
  }
  /** Takes back a try that was counted before its outcome was known; an address without a try left is not kept. */
  uncount(who: string): void {
    const entry = this.seen.get(who);
    if (entry && --entry.count <= 0) this.seen.delete(who);
  }
  /** Drops every name whose window is over, so that an address is not kept for longer than it is needed. */
  forget(): void {
    for (const [who, entry] of this.seen) if (entry.until <= this.now()) this.seen.delete(who);
  }
  get size(): number { return this.seen.size; }
  count(who: string): void {
    const entry = this.seen.get(who);
    if (entry && entry.until > this.now()) { entry.count++; return; }
    // The oldest entry makes room, so that names without number take a fixed amount of memory.
    if (this.seen.size >= Tries.names) this.seen.delete(this.seen.keys().next().value!);
    this.seen.delete(who);
    this.seen.set(who, { count: 1, until: this.now() + this.window });
  }
}
