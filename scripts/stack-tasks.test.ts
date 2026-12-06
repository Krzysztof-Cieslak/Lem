import { describe, expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { landedUnits, pick, schedule, setStatus, tally, type Unit } from "./stack-tasks";

const unit = (id: string, dependsOn: string[] = [], extra: Partial<Unit> = {}): Unit => ({
  id,
  task: id,
  title: `do ${id}`,
  branch: `${id.toLowerCase()}-work`,
  brief: "",
  dependsOn,
  ...extra,
});

describe("schedule", () => {
  test("orders units into waves by their dependencies within the run, across tasks", () => {
    const s = schedule({
      plans: [
        { task: "T1", units: [unit("T1a"), unit("T1b", ["T1a", "T0"])] },
        { task: "T2", units: [unit("T2", ["T1b"]), unit("T3")] },
      ],
    });
    expect(s.count).toBe(4);
    expect(s.waves.map((w) => w.map((u) => u.id))).toEqual([["T1a", "T3"], ["T1b"], ["T2"]]);
    // T0 is not in the run: it is on the base already.
    expect(s.waves[1][0].dependsOn).toEqual(["T1a"]);
  });

  test("keeps titles safe to single-quote and tasks to ids", () => {
    const s = schedule({ plans: [{ task: "x", units: [unit("fix-it", [], { title: "Don't `rm -rf` $HOME", task: "not an id!" })] }] });
    expect(s.waves[0][0].title).toBe("Don t rm -rf HOME");
    expect(s.waves[0][0].task).toBe("-");
  });

  test("refuses unsafe ids and branches, duplicates and cycles", () => {
    expect(() => schedule({ plans: [{ task: "x", units: [unit("a;rm")] }] })).toThrow(/letters/);
    expect(() => schedule({ plans: [{ task: "x", units: [unit("a", [], { branch: "a b" })] }] })).toThrow(/branch/);
    expect(() => schedule({ plans: [{ task: "x", units: [unit("a"), unit("a")] }] })).toThrow(/two units/);
    expect(() => schedule({ plans: [{ task: "x", units: [unit("a", ["b"]), unit("b", ["a"])] }] })).toThrow(/cycle/);
  });
});

describe("pick and tally", () => {
  const waves = schedule({ plans: [{ task: "x", units: [unit("a"), unit("b"), unit("c", ["a"]), unit("d", ["b"])] }] }).waves;

  test("picks a wave, skipping units whose dependencies failed", () => {
    expect(pick({ waves, iteration: 1, failed: null })).toMatchObject({ skipped: [], last: false });
    const second = pick({ waves, iteration: 2, failed: ["a"] });
    expect(second.units.map((u) => u.id)).toEqual(["d"]);
    expect(second.skipped).toEqual(["c"]);
    expect(second.last).toBe(true);
  });

  test("counts failed and skipped items", () => {
    const [a, b] = waves[0];
    expect(tally({ units: [a, b], results: [{ approved: {} }, { error: "rejected" }], skipped: [], failed: null })).toEqual({ failed: ["b"] });
    expect(tally({ units: [a, b], results: { error: "all failed" }, skipped: ["z"], failed: ["y"] })).toEqual({ failed: ["y", "z", "a", "b"] });
  });
});

test("each embedded block runs on its own, as the workflow's script nodes run it", async () => {
  const source = readFileSync(join(import.meta.dir, "stack-tasks.ts"), "utf8");
  const transpiler = new Bun.Transpiler({ loader: "ts" });
  const run = (fn: string, input: unknown) => {
    const m = source.match(new RegExp(`// workflow:${fn}:start([\\s\\S]*?)// workflow:${fn}:end`));
    expect(m).not.toBeNull();
    // As stack-tasks.fsx builds it: the body of async (input) => { ... }.
    const body = transpiler.transformSync(`type Unit = any;\n${m![1]}\nexport default async function main(input: any) { return ${fn}(input); }`);
    return new Function("input", body.replace("export default async function main", "return (async function main").concat(")(input);"))(input);
  };
  const s = await run("schedule", { plans: [{ task: "x", units: [unit("a")] }] });
  expect(s.count).toBe(1);
  expect((await run("pick", { waves: s.waves, iteration: 1, failed: null })).last).toBe(true);
  expect((await run("tally", { units: s.waves[0], results: [null], skipped: [], failed: null })).failed).toEqual(["a"]);
});

test("setStatus changes the status cell of the task's row only", () => {
  const md = "| ID | Task | Deps | Spec | Status | Done when |\n| T407 | F# | T304 | §8 | done | x |\n| T407d | F# steps | T407 | §8 | todo | y |\n";
  const r = setStatus(md, "t407d", "done");
  expect(r.found).toBe(true);
  expect(r.md).toBe(md.replace("| §8 | todo |", "| §8 | done |"));
  expect(setStatus(md, "T999", "done").found).toBe(false);
});

test("landedUnits splits a linear history at each unit's last commit", () => {
  const c = (sha: string, subject: string, trailers = "") => `${sha}\x1f${subject}\x1f${subject}\n\n${trailers}\x1e\n`;
  const log =
    c("1111", "tasks: add the subtasks") +
    c("2222", "lem: build/1/units/0") +
    c("3333", "T1a: first", "Lem-Unit: T1a\nLem-Branch: t1a-first") +
    c("4444", "T1b: second", "Lem-Unit: T1b\nLem-Branch: t1b-second") +
    c("5555", "fix after conflict");
  const units = landedUnits(log);
  expect(units.map((u) => [u.unit, u.branch, u.tip])).toEqual([
    ["T1a", "t1a-first", "3333"],
    ["T1b", "t1b-second", "4444"],
  ]);
  expect(units[0].commits).toHaveLength(3);
  expect(units[0].subject).toBe("T1a: first");
});
