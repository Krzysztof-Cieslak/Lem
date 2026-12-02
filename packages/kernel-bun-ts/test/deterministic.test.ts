// The deterministic mode (the workflow worker, T403): what would make a replay differ is not there.
import { describe, expect, test } from "bun:test";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { Kernel } from "../src/kernel.ts";
import { RpcPeer } from "../src/rpc.ts";

const setup = (deterministic: boolean) => ({
  versions: ["1"],
  global: "host",
  bindings: [],
  deterministic,
  limits: { outputChars: 1000, preview: { maxChars: 200, maxItems: 10, maxDepth: 3, maxStringChars: 100 }, inlineBytes: 65_536 },
});

async function run(deterministic: boolean, code: string) {
  const dir = mkdtempSync(join(tmpdir(), "deterministic-test-"));
  try {
    const kernel = new Kernel(new RpcPeer({ write: () => {} }), { checkDir: dir });
    const info = kernel.initialize(setup(deterministic));
    const result = await kernel.runCell({ cellId: "c1", code }, new AbortController().signal);
    return { info, outcome: result.outcome as { kind: string; message?: string; value?: { preview: { text: string } } } };
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

describe("a deterministic kernel", () => {
  test("says so in its caps", async () => {
    expect((await run(true, "1")).info.caps.deterministic).toBe(true);
    expect((await run(false, "1")).info.caps.deterministic).toBe(false);
  });

  const cases: [string, string][] = [
    ["Math.random()", "Math.random()"],
    ["Date.now()", "Date.now()"],
    ["new Date() without a time", "new Date()"],
    ["Date()", "Date()"],
  ];
  for (const [what, code] of cases) {
    test(`refuses ${what}`, async () => {
      const { outcome } = await run(true, code);
      expect(outcome.kind).toBe("runtimeError");
      expect(JSON.stringify(outcome)).toContain("is not available in a workflow");
    });
  }

  test("has no timers, fetch, performance or crypto", async () => {
    const { outcome } = await run(true, "[typeof setTimeout, typeof fetch, typeof performance, typeof crypto].join()");
    expect(outcome.value?.preview.text).toBe('"undefined,undefined,undefined,undefined"');
  });

  test("imports nothing", async () => {
    const { outcome } = await run(true, 'await import("node:fs")');
    expect(outcome.kind).toBe("runtimeError");
  });

  test("keeps dates of a given time and the rest of the language", async () => {
    const { outcome } = await run(true, "new Date(0).toISOString() + ' ' + JSON.stringify([1, 2].map((x) => x * 2))");
    expect(outcome.value?.preview.text).toBe('"1970-01-01T00:00:00.000Z [2,4]"');
  });

  test("a kernel that is not deterministic keeps them all", async () => {
    const { outcome } = await run(false, "[typeof Math.random(), typeof Date.now(), typeof setTimeout].join()");
    expect(outcome.value?.preview.text).toBe('"number,number,function"');
  });
});
