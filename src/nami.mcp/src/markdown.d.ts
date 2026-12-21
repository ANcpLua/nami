// Bun imports a file `with { type: "text" }` as its text (skills.ts). @types/bun declares that for .txt, not for .md.
declare module "*.md" {
  const text: string;
  export default text;
}
