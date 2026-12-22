// Bun imports a file `with { type: "text" }` as its text (skills.ts, icon.ts) and one `with { type: "file" }` as the path
// at which the compiled binary holds it. @types/bun declares neither for these endings.
declare module "*.md" {
  const text: string;
  export default text;
}
declare module "*.svg" {
  const text: string;
  export default text;
}
declare module "*.ico" {
  const path: string;
  export default path;
}
