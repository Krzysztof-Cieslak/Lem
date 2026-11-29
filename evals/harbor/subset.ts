#!/usr/bin/env bun
// A fixed subset of a Harbor dataset, stratified by the tasks' difficulty, the same on every run.
//
//   bun evals/harbor/subset.ts <dataset dir> <n> [seed]
//
// <dataset dir> is what `harbor datasets download <dataset> -o <dir>` wrote (one directory per
// task, each with a task.toml). Each difficulty gets its share of n (largest remainder, at least
// one per difficulty while n allows); within a difficulty, tasks are taken in the order of
// sha256(seed + name). Prints the task names, one a line, sorted; the shares go to standard error.

import { createHash } from "node:crypto";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

// The default seed is the one the committed subsets were made with: keep it, or they change.
const [dir, count, seed = "fz-harbor-1"] = process.argv.slice(2);
if (!dir || !count) {
  console.error("usage: bun evals/harbor/subset.ts <dataset dir> <n> [seed]");
  process.exit(2);
}
const n = Number(count);

const groups = new Map<string, string[]>();
for (const entry of readdirSync(dir, { withFileTypes: true })) {
  const toml = join(dir, entry.name, "task.toml");
  if (!entry.isDirectory() || !existsSync(toml)) continue;
  const text = readFileSync(toml, "utf8");
  const difficulty = text.match(/^difficulty\s*=\s*"([^"]*)"/m)?.[1] ?? "unknown";
  const name = text.match(/^name\s*=\s*"([^"]*)"/m)?.[1] ?? entry.name;
  groups.set(difficulty, [...(groups.get(difficulty) ?? []), name]);
}
const total = [...groups.values()].reduce((sum, g) => sum + g.length, 0);
if (n > total) {
  console.error(`${n} asked, ${total} tasks`);
  process.exit(1);
}

const rank = (name: string) => createHash("sha256").update(seed + name).digest("hex");
const shares = [...groups.entries()].map(([difficulty, names]) => {
  const exact = (n * names.length) / total;
  return { difficulty, names: names.sort((a, b) => rank(a).localeCompare(rank(b))), take: Math.floor(exact), rest: exact % 1 };
});
let left = n - shares.reduce((sum, s) => sum + s.take, 0);
// Difficulties that would get none come first while n allows, then the largest remainders.
for (const s of [...shares].sort((a, b) => Number(a.take > 0) - Number(b.take > 0) || b.rest - a.rest)) {
  if (left === 0) break;
  if (s.take < s.names.length) {
    s.take++;
    left--;
  }
}

const chosen = shares.flatMap((s) => s.names.slice(0, s.take)).sort();
console.error(shares.map((s) => `${s.difficulty}: ${s.take} of ${s.names.length}`).join(", "));
console.log(chosen.join("\n"));
