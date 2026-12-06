#!/usr/bin/env bun
// Helpers of the stack-tasks workflow (.lem/workflows/stack-tasks.fsx).
//
//   bun scripts/stack-tasks.ts prepare <base>                     check the workspace can hold a new stack
//   bun scripts/stack-tasks.ts finish <unit> <branch> <task|-> <title>  mark the task done, commit the unit
//   bun scripts/stack-tasks.ts stack <base>                       one branch per unit, linked as a new GitHub stack
//
// The workflow runs on the stack's working branch: a lane's, or, started on the base, a new branch prepare makes. Each unit (a task, or a subtask) is built in a
// lane of its own and lands on that branch with `lane merge`, so its history is linear: units one after
// another, each ending with a commit whose trailers name it (`Lem-Unit`, `Lem-Branch`). `stack` puts a
// branch at each unit's last commit and links them, bottom to top, with `gh stack link`.
//
// `schedule`, `pick` and `tally` are pure: the workflow embeds their source (between the `workflow:`
// markers) as script nodes, so keep them free of imports and of anything outside their bodies.

import { readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";

export type Unit = {
  id: string;
  task: string;
  title: string;
  branch: string;
  brief: string;
  dependsOn: string[];
};

// workflow:schedule:start
function schedule(input: { plans: { task: string; units: Unit[] }[] }): { waves: Unit[][]; count: number } {
  const safe = (s: string) => /^[A-Za-z0-9][A-Za-z0-9._-]{0,80}$/.test(s);
  const units: Unit[] = [];
  const seen = new Set<string>();
  for (const plan of input.plans ?? []) {
    for (const raw of plan.units ?? []) {
      const id = String(raw.id ?? "").trim();
      const branch = String(raw.branch ?? "").trim().toLowerCase();
      if (!safe(id)) throw new Error(`unit id ${JSON.stringify(id)}: letters, digits, '.', '_' and '-' only`);
      if (!safe(branch)) throw new Error(`unit ${id}: branch ${JSON.stringify(branch)}: letters, digits, '.', '_' and '-' only`);
      if (seen.has(id)) throw new Error(`two units have the id ${id}`);
      seen.add(id);
      const task = String(raw.task ?? "").trim();
      units.push({
        id,
        task: safe(task) ? task : "-",
        // Titles go into commands (single-quoted): keep them to characters that need no escaping.
        title: String(raw.title ?? id).replace(/[^A-Za-z0-9 ,.:;()#/+_-]/g, " ").replace(/\s+/g, " ").trim().slice(0, 100) || id,
        branch,
        brief: String(raw.brief ?? ""),
        dependsOn: (raw.dependsOn ?? []).map((d) => String(d).trim()),
      });
    }
  }
  const branches = new Set(units.map((u) => u.branch));
  if (branches.size !== units.length) throw new Error("two units have the same branch");
  // Dependencies outside this run are on the base already; only those among the units order them.
  for (const u of units) u.dependsOn = u.dependsOn.filter((d) => seen.has(d) && d !== u.id);
  const level = new Map<string, number>();
  const visiting = new Set<string>();
  const byId = new Map(units.map((u) => [u.id, u]));
  const levelOf = (id: string): number => {
    const known = level.get(id);
    if (known !== undefined) return known;
    if (visiting.has(id)) throw new Error(`units depend on each other in a cycle through ${id}`);
    visiting.add(id);
    const deps = byId.get(id)!.dependsOn;
    const l = deps.length ? Math.max(...deps.map(levelOf)) + 1 : 0;
    visiting.delete(id);
    level.set(id, l);
    return l;
  };
  const waves: Unit[][] = [];
  for (const u of units) {
    const l = levelOf(u.id);
    while (waves.length <= l) waves.push([]);
    waves[l].push(u);
  }
  return { waves, count: units.length };
}
// workflow:schedule:end

// workflow:pick:start
function pick(input: {
  waves: Unit[][];
  iteration: number;
  failed: string[] | null;
}): { units: Unit[]; skipped: string[]; last: boolean } {
  const failed = new Set(input.failed ?? []);
  const wave = input.waves[input.iteration - 1] ?? [];
  const units = wave.filter((u) => !u.dependsOn.some((d) => failed.has(d)));
  const skipped = wave.filter((u) => !units.includes(u)).map((u) => u.id);
  return { units, skipped, last: input.iteration >= input.waves.length };
}
// workflow:pick:end

// workflow:tally:start
function tally(input: {
  units: Unit[];
  results: unknown;
  skipped: string[];
  failed: string[] | null;
}): { failed: string[] } {
  const failed = [...(input.failed ?? []), ...input.skipped];
  const results = Array.isArray(input.results) ? input.results : null;
  input.units.forEach((u, i) => {
    const r = results?.[i] as Record<string, unknown> | null | undefined;
    // The whole fan-out failed, or this item did (`{error}`), or it was skipped (`null`).
    if (!results || r === null || r === undefined || (typeof r === "object" && "error" in r)) failed.push(u.id);
  });
  return { failed };
}
// workflow:tally:end

export { schedule, pick, tally };

/** Sets a task's status in the tables of tasks.md; false when there is no such task. */
export function setStatus(md: string, task: string, status: string): { md: string; found: boolean } {
  let found = false;
  const lines = md.split("\n").map((line) => {
    const cells = line.split("|");
    // | id | label | deps | spec | status | done when |
    if (cells.length >= 7 && cells[1].trim().toLowerCase() === task.toLowerCase()) {
      found = true;
      cells[5] = ` ${status} `;
      return cells.join("|");
    }
    return line;
  });
  return { md: lines.join("\n"), found };
}

export type Landed = { unit: string; branch: string; tip: string; subject: string; commits: string[] };

/**
 * The units in a linear history, bottom to top: each one's tip is the last commit naming it (`Lem-Unit`),
 * its commits those after the previous unit's tip. `log` is `git log --reverse --format=%H%x1f%s%x1f%B%x1e`.
 */
export function landedUnits(log: string): Landed[] {
  const commits = log
    .split("\x1e")
    .map((c) => c.replace(/^\n+/, ""))
    .filter((c) => c.trim())
    .map((c) => {
      const [sha, subject, body] = c.split("\x1f");
      const trailer = (key: string) => body?.match(new RegExp(`^${key}:\\s*(\\S+)\\s*$`, "m"))?.[1];
      return { sha: sha.trim(), subject, unit: trailer("Lem-Unit"), branch: trailer("Lem-Branch") };
    });
  const tipIndex = new Map<string, number>();
  commits.forEach((c, i) => c.unit && tipIndex.set(c.unit, i));
  const landed: Landed[] = [];
  let pending: string[] = [];
  commits.forEach((c, i) => {
    pending.push(`${c.sha.slice(0, 12)} ${c.subject}`);
    if (c.unit && tipIndex.get(c.unit) === i) {
      landed.push({ unit: c.unit, branch: c.branch ?? c.unit.toLowerCase(), tip: c.sha, subject: c.subject, commits: pending });
      pending = [];
    }
  });
  return landed;
}

const root = join(import.meta.dir, "..");

function sh(cmd: string[], opts: { stdin?: string; allowFail?: boolean } = {}): { code: number; out: string; err: string } {
  const p = Bun.spawnSync(cmd, { cwd: process.cwd(), stdin: opts.stdin === undefined ? "ignore" : new TextEncoder().encode(opts.stdin) });
  const r = { code: p.exitCode ?? 1, out: p.stdout.toString(), err: p.stderr.toString() };
  if (r.code !== 0 && !opts.allowFail) {
    throw new Error(`${cmd.join(" ")} failed (${r.code}): ${(r.err || r.out).trim()}`);
  }
  return r;
}

function fail(message: string): never {
  console.error(message);
  process.exit(1);
}

function prepare(base: string) {
  if (sh(["git", "status", "--porcelain"]).out.trim()) fail("The workspace has uncommitted changes: commit or stash them first.");
  const branch = sh(["git", "rev-parse", "--abbrev-ref", "HEAD"]).out.trim();
  if (branch === "HEAD") fail("The workspace is not on a branch: run the workflow in a lane (lane new <stack-name>).");
  sh(["git", "fetch", "--quiet", "origin", base]);
  if (branch === base) {
    // Started on the base: the stack gets a working branch of its own, at origin/<base>, so its work does not land on the base.
    const stamp = new Date().toISOString().replace(/\D/g, "").slice(0, 14);
    const name = `stack-${stamp}`;
    sh(["git", "switch", "--quiet", "--no-track", "-c", name, `origin/${base}`]);
    console.log(`The workspace was on ${base}: the stack works on a new branch, ${name}.`);
  } else {
    const ahead = Number(sh(["git", "rev-list", "--count", `origin/${base}..HEAD`]).out.trim());
    if (ahead > 0) fail(`${branch} has ${ahead} commits that are not on origin/${base}: a new stack starts from ${base}; start a fresh lane.`);
  }
  const current = sh(["git", "rev-parse", "--abbrev-ref", "HEAD"]).out.trim();
  console.log(`The stack starts on ${current} at ${sh(["git", "rev-parse", "--short", "HEAD"]).out.trim()} (origin/${base}).`);
}

function finish(unit: string, branch: string, task: string, title: string) {
  if (task !== "-") {
    const file = join(root, "tasks.md");
    const { md, found } = setStatus(readFileSync(file, "utf8"), task, "done");
    if (found) {
      writeFileSync(file, md);
      sh(["bun", join(root, "scripts", "tasks.ts")]);
    } else console.log(`${task} is not in tasks.md: no status to set.`);
  }
  sh(["git", "add", "-A"]);
  const message = `${unit}: ${title}\n\nLem-Unit: ${unit}\nLem-Branch: ${branch}\n`;
  sh(["git", "commit", "-q", "--no-verify", "--allow-empty", "-F", "-"], { stdin: message });
  console.log(`Committed ${unit} (${sh(["git", "rev-parse", "--short", "HEAD"]).out.trim()}).`);
}

function stack(base: string) {
  const check = sh(["lane", "check"], { allowFail: true });
  if (check.code !== 0) fail(`lane check found stale notes; resolve them (confirm, replace or retire), commit, then run: bun scripts/stack-tasks.ts stack ${base}\n${check.out}${check.err}`);
  const log = sh(["git", "log", "--reverse", "--format=%H%x1f%s%x1f%B%x1e", `origin/${base}..HEAD`]).out;
  const units = landedUnits(log);
  if (!units.length) fail(`No units landed on top of origin/${base}: there is nothing to stack.`);
  for (const u of units) {
    const exists = sh(["git", "ls-remote", "--exit-code", "--heads", "origin", u.branch], { allowFail: true });
    if (exists.code === 0) fail(`The branch ${u.branch} (unit ${u.unit}) exists on origin already: rename it, or delete it, and run: bun scripts/stack-tasks.ts stack ${base}`);
  }
  for (const u of units) sh(["git", "branch", "-f", u.branch, u.tip]);
  const link = sh(["gh", "stack", "link", "--base", base, "--open", ...units.map((u) => u.branch)]);
  console.log(link.out.trim());
  for (const u of units) {
    const body = [`Unit \`${u.unit}\` of a stack made by the \`stack-tasks\` workflow.`, "", "Commits:", "", ...u.commits.map((c) => `- ${c}`), ""].join("\n");
    sh(["gh", "pr", "edit", u.branch, "--title", u.subject, "--body-file", "-"], { stdin: body });
    const url = sh(["gh", "pr", "view", u.branch, "--json", "url", "--jq", ".url"]).out.trim();
    console.log(`${u.unit}\t${u.branch}\t${url}`);
  }
}

if (import.meta.main) {
  const [cmd, ...args] = process.argv.slice(2);
  try {
    if (cmd === "prepare" && args.length === 1) prepare(args[0]);
    else if (cmd === "finish" && args.length >= 4) finish(args[0], args[1], args[2], args.slice(3).join(" "));
    else if (cmd === "stack" && args.length === 1) stack(args[0]);
    else fail("Usage: bun scripts/stack-tasks.ts prepare <base> | finish <unit> <branch> <task|-> <title> | stack <base>");
  } catch (e) {
    fail((e as Error).message);
  }
}
