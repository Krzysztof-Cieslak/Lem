// Lines the parser joins to the line before them (slips.ts), with the Bun that runs the tests (the
// pinned one in CI): cells from the Harbor runs of November 29 that had the slip, and code that must
// run as written.

import { describe, expect, test } from "bun:test";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { Kernel } from "../src/kernel.ts";
import { RpcPeer } from "../src/rpc.ts";
import { continuationSlips, slipsMessage } from "../src/slips.ts";

const transpiler = new Bun.Transpiler({ loader: "tsx", replMode: true, macro: false } as unknown as Bun.TranspilerOptions);
const transform = (code: string) => transpiler.transformSync(code);
/** Each slip as [line, the line it continues, the token that starts it]. */
const slips = (code: string) => continuationSlips(code, transform, transform(code)).map((s) => [s.line, s.previous, s.opener]);

describe("cells of the Harbor runs", () => {
  // Every cell of the archive (5,365) whose code has a line the parser joined to the one before: all
  // of them ran wrong (most failed with `TypeError: undefined is not an object`), and no other cell of
  // the archive is caught.
  const cells = JSON.parse(readFileSync(join(import.meta.dir, "slips-archive.json"), "utf8")) as { trial: string; code: string; slips: [number, number, string][] }[];

  test("all of them", () => {
    expect(cells.length).toBe(35);
  });

  for (const [i, cell] of cells.entries()) {
    test(`${i + 1}: ${cell.trial}`, () => {
      expect(slips(cell.code)).toEqual(cell.slips);
    });
  }
});

describe("slips", () => {
  const cases: [string, string, (number | string)[][]][] = [
    ["an array after a call", 'const r = await lem.shell.run("make test")\n[r.exitCode, r.stdout]', [[2, 1, "["]]],
    ["a parenthesis after a call", "const t = await lem.shell.run(\"ls\")\n(t.stdout + t.stderr).split(\"\\n\")", [[2, 1, "("]]],
    ["a template after a string", 'const name = "x"\n`hello ${name}`', [[2, 1, "`"]]],
    ["a comment in between", "const r = f()\n// the result\n/* both */\n[r.a]", [[4, 1, "["]]],
    ["in a function's body", "async function g() {\n  const r = await f()\n  [r.a]\n}", [[3, 2, "["]]],
    ["after an object literal", "const o = { a: 1 }\n(async () => {})()", [[2, 1, "("]]],
    ["after an arrow's expression body", 'const g = (s: string) => s.trim()\n[g(" a ")]', [[2, 1, "["]]],
    ["after a number", "const n = 5\n[1, 2].forEach(f)", [[2, 1, "["]]],
    ["after a template that spans lines", "const s = `a\nb`\n[s]", [[3, 2, "["]]],
    ["after a non-null assertion", "const r = f()!\n[r.a]", [[2, 1, "["]]],
    ["after a regular expression", "const re = /a/g\n[re]", [[2, 1, "["]]],
    ["with CRLF line ends", "const r = f()\r\n[r.a]\r\n", [[2, 1, "["]]],
    ["after a property named like a keyword", "const p = promise.catch\n(f)", [[2, 1, "("]]],
    ["two of them", "const a = f()\n[a.x]\nconst b = f()\n\n(b.y)", [[2, 1, "["], [5, 3, "("]]],
  ];
  for (const [name, code, expected] of cases) test(name, () => expect(slips(code)).toEqual(expected));

  test("the message names the line, the one it continues and the fix", () => {
    const found = continuationSlips("const r = f()\n[r.a]", transform, transform("const r = f()\n[r.a]"));
    expect(slipsMessage(found)).toBe('line 2 starts with "[", which JavaScript reads as continuing line 1 (no semicolon is inserted before "["); end line 1 with ";"');
    const two = "const a = f()\n[a.x]\nconst b = f()\n(b.y)";
    expect(slipsMessage(continuationSlips(two, transform, transform(two)))).toEndWith('. Also: line 4 continues line 3 (end those lines with ";" too)');
  });
});

describe("code that runs as written", () => {
  const cases: [string, string][] = [
    ["a statement that ends with a semicolon", "const r = f();\n[r.a]"],
    ["a line that starts with a semicolon", "const r = f()\n;[r.a]"],
    ["an array over lines", "const xs = [\n  [1, 2],\n  [3, 4],\n]"],
    ["a call over lines", 'const r = await lem.shell.run(\n  "ls",\n  { timeoutMs: 1 },\n)\nr.stdout'],
    ["a method chain", 'const lines = r.stdout\n  .split("\\n")\n  .filter((l) => l)'],
    ["a template's text", "const s = `a\n[b]\n(c)\n`\nconsole.log(s)"],
    ["a template's text after a substitution with braces and a regular expression", 'const s = `x ${a.replace(/}/g, "")} ${{ a: 1 }.a}\n[b]\n`'],
    ["a string continued on the next line", 'const s = "a\\\n[b]"'],
    ["comments", "const a = f() // [x]\n// [y]\n/*\n[z]\n(w)\n*/\nconst b = 1"],
    ["a regular expression with a backtick and brackets", "const re = /[`(]/g\nconst s = `\n[t]\n`"],
    ["a division", "const a = b / c\nconst d = `\n[e]\n`"],
    ["after return", "function f() {\n  return\n  [1]\n}"],
    ["after a block", "if (x) {\n  y()\n}\n[1, 2].forEach(g)"],
    ["the body of an if", "if (ok)\n  (globalThis as any).z = 1"],
    ["the body of a for", "for (const x of xs)\n  [x].forEach(g)"],
    ["the body of a for await", "for await (const x of xs)\n  [x].forEach(g)"],
    ["the body of an else", "if (a) b()\nelse\n  [1].forEach(g)"],
    ["after a do-while", "do x()\nwhile (y)\n[1].forEach(g)"],
    ["after an arrow's block body", "const f = () => {}\n[1, 2].forEach(f)"],
    ["after a type annotation", "let n: number\n[1].forEach(g)"],
    ["after a cast to an object type", 'const r = await lem.recall("t1-s1-1") as { rows: number }\n[r.rows]'],
    ["after a type alias", "type X = { a: string }\n[1].forEach(g)"],
    ["after as const", "const xs = [1] as const\n[2].forEach(g)"],
    ["after a postfix increment", "let i = 0\ni++\n[i].forEach(g)"],
    ["a missing comma in arguments", "f(\n  a\n  [1]\n)"],
    ["class members", "class A {\n  m() {}\n  [Symbol.iterator]() {}\n}"],
    ["a class member's modifier on a line of its own", "class A {\n  static\n  [Symbol.iterator]() {}\n}"],
    ["JSX text", "const e = <div>{x}\n[y]</div>"],
    ["a destructuring declaration", "const\n  [a, b] = xs"],
    ["the first line", "[1, 2].forEach(g)"],
  ];
  for (const [name, code] of cases) test(name, () => expect(slips(code)).toEqual([]));
});

describe("the kernel", () => {
  const setup = {
    versions: ["1"],
    global: "host",
    bindings: ["shell.run"],
    limits: { outputChars: 1000, preview: { maxChars: 200, maxItems: 10, maxDepth: 3, maxStringChars: 100 }, inlineBytes: 65_536 },
  };

  test("refuses a cell with a slip before anything runs, as a syntax error; cell/check reports it", async () => {
    const dir = mkdtempSync(join(tmpdir(), "slips-test-"));
    try {
      const kernel = new Kernel(new RpcPeer({ write: () => {} }), { checkDir: dir });
      kernel.initialize(setup);
      const code = "// intent: run\nglobalThis.ran = true\nconst r = 1\n[r]";
      const refused = await kernel.runCell({ cellId: "c1", code }, new AbortController().signal);
      expect(refused.outcome).toEqual({
        kind: "syntaxError",
        message: 'line 4 starts with "[", which JavaScript reads as continuing line 3 (no semicolon is inserted before "["); end line 3 with ";"',
        line: 4,
        column: 1,
        lineText: "[r]",
      });
      expect(refused.declared).toEqual([]);
      const after = await kernel.runCell({ cellId: "c2", code: "[typeof ran, typeof r]" }, new AbortController().signal);
      expect(after.outcome).toMatchObject({ kind: "completed", value: { preview: { text: '["undefined", "undefined"]' } } });
      const checked = await kernel.checkCell({ cellId: "c3", code });
      expect(checked.diagnostics.map((d) => [d.line, d.column, d.code])).toEqual([[4, 1, "syntax"]]);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
