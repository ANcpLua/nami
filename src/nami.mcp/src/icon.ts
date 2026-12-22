// nami's icon has one copy, which the Railway template shows as well. The .ico holds the same picture at 16, 32 and 48
// pixels for whoever reads no SVG (eng/scripts/favicon.py makes it).
import svg from "../../../docs/assets/nami-icon.svg" with { type: "text" };
import ico from "../../../docs/assets/nami-icon.ico" with { type: "file" };

const picture = (type: string, body: string | Blob) => new Response(body, { headers: {
  "Content-Type": type, "Cache-Control": "public, max-age=86400", "X-Content-Type-Options": "nosniff" } });

/** Claude and its directory show the icon of a connector's address; undefined for every other path. */
export function iconAnswer(path: string): Response | undefined {
  return path === "/favicon.svg" ? picture("image/svg+xml", svg) : path === "/favicon.ico" ? picture("image/x-icon", Bun.file(ico)) : undefined;
}
