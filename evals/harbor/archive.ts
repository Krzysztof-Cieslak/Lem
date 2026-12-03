#!/usr/bin/env bun
// Keeps Harbor trials of lem in one archive, for analysis later.
//
//   bun evals/harbor/archive.ts [<job or jobs dir>...] [--archive <dir>]
//
// Each trial ran lem with a data directory of its own (agent/lem-home, agent/fz-home before the
// rename). The archive merges them into one event store, `<archive>/state/events.db` with its
// blobs beside it, in lem's own format: `bun scripts/cells.ts --data <archive>` reads every
// benchmark session there as it reads dogfooding ones. A `trials` table in the same database says
// which session ran which task, with what result, cost and build, so queries can join the two. The
// rest of each trial (Harbor's result, the verifier's output, lem.json and lem.log) is copied to
// `<archive>/jobs/<job>/<trial>/`.
//
// Streams named by a session (session/<id>, context/<id>, journal/<id>, steps/<id>) keep their
// names: session ids are ULIDs, unique across trials. Host-wide streams every trial has
// (host/sessions, environments/host) are kept per trial as `trials/<job>/<trial>/<name>`.
//
// Importing is idempotent: a trial already in `trials` is skipped. Trials without a result (a run
// that was killed) or without a session (an --install-only run) are skipped and listed.
//
// The archive is `--archive`, else LEM_EVAL_ARCHIVE, else ~/.local/share/lem-evals. With no job
// given, every job under evals/harbor/jobs is imported.

import { Database } from "bun:sqlite";
import { cpSync, existsSync, mkdirSync, readdirSync, readFileSync, statSync } from "node:fs";
import { homedir } from "node:os";
import { basename, dirname, join, relative, resolve } from "node:path";

const ULID = /[0-9A-HJKMNP-TV-Z]{26}/;

const SCHEMA = `
CREATE TABLE IF NOT EXISTS streams (
    id INTEGER PRIMARY KEY,
    name TEXT NOT NULL UNIQUE,
    head INTEGER NOT NULL
) STRICT;
CREATE TABLE IF NOT EXISTS commits (
    stream INTEGER NOT NULL,
    first_seq INTEGER NOT NULL,
    count INTEGER NOT NULL,
    key TEXT NOT NULL,
    at INTEGER NOT NULL,
    principal TEXT NOT NULL,
    via TEXT NOT NULL,
    cause_stream TEXT,
    cause_seq INTEGER,
    PRIMARY KEY (stream, first_seq),
    UNIQUE (stream, key)
) STRICT, WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS events (
    position INTEGER PRIMARY KEY,
    stream INTEGER NOT NULL,
    seq INTEGER NOT NULL,
    commit_seq INTEGER NOT NULL,
    version INTEGER NOT NULL,
    data TEXT NOT NULL,
    UNIQUE (stream, seq)
) STRICT;
CREATE TABLE IF NOT EXISTS snapshots (
    stream TEXT NOT NULL,
    name TEXT NOT NULL,
    seq INTEGER NOT NULL,
    version INTEGER NOT NULL,
    state TEXT NOT NULL,
    PRIMARY KEY (stream, name)
) STRICT, WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS trials (
    key TEXT PRIMARY KEY,           -- <job>/<trial>
    job TEXT NOT NULL,
    trial TEXT NOT NULL,
    dataset TEXT,                   -- e.g. terminal-bench/terminal-bench-2
    task TEXT NOT NULL,             -- e.g. terminal-bench/overfull-hbox
    agent TEXT,                     -- Harbor's agent name (lem; fz before the rename)
    agent_version TEXT,             -- 0.0.0+<commit>[+dirty]
    model TEXT,
    session TEXT,                   -- lem's session id: session/<id>, context/<id>, ...
    profile TEXT,                   -- the profile id the session bound first
    reward REAL,                    -- the verifier's reward; NULL when it did not run
    exception TEXT,                 -- Harbor's exception type, if the trial failed
    lem_exit INTEGER,                -- lem run's exit code: 0 done, 3 needs input, 1 failed
    ending TEXT,                    -- the turn's ending kind (completed, failed, ...)
    ending_reason TEXT,
    calls INTEGER,                  -- model replies
    cost_usd REAL,                  -- lem's own prices
    input_tokens INTEGER,           -- the whole prompt, cache reads and writes included
    cache_read_tokens INTEGER,
    cache_write_tokens INTEGER,
    output_tokens INTEGER,
    agent_seconds REAL,
    started_at TEXT,
    finished_at TEXT,
    files TEXT NOT NULL,            -- the trial's copy, relative to the archive
    imported_at TEXT NOT NULL,
    result TEXT NOT NULL            -- Harbor's result.json
) STRICT;
`;

type Trial = { job: string; jobDir: string; name: string; dir: string };

function usage(code: number): never {
  console.error("usage: bun evals/harbor/archive.ts [<job or jobs dir>...] [--archive <dir>]");
  process.exit(code);
}

function readJson(path: string): any {
  try {
    return JSON.parse(readFileSync(path, "utf8"));
  } catch {
    return undefined;
  }
}

function readText(path: string): string | undefined {
  try {
    return readFileSync(path, "utf8");
  } catch {
    return undefined;
  }
}

const isDir = (path: string) => existsSync(path) && statSync(path).isDirectory();

/** The trials of a job directory, or of every job in a directory of jobs. */
function trialsUnder(path: string): Trial[] {
  const dirs = (p: string) => readdirSync(p, { withFileTypes: true }).filter((e) => e.isDirectory()).map((e) => join(p, e.name));
  const isJob = (p: string) => existsSync(join(p, "config.json")) && dirs(p).some((d) => existsSync(join(d, "config.json")));
  const jobs = isJob(path) ? [path] : dirs(path).filter(isJob);
  return jobs.flatMap((jobDir) =>
    dirs(jobDir)
      .filter((d) => existsSync(join(d, "config.json")))
      .map((dir) => ({ job: basename(jobDir), jobDir, name: basename(dir), dir })),
  );
}

/** A trial's lem data directory. */
function homeOf(trial: Trial): string | undefined {
  for (const name of ["lem-home", "fz-home"]) {
    const home = join(trial.dir, "agent", name);
    if (existsSync(join(home, "state", "events.db"))) return home;
  }
  return undefined;
}

function agentFile(trial: Trial, file: string): string | undefined {
  return readText(join(trial.dir, "agent", `lem${file}`)) ?? readText(join(trial.dir, "agent", `fz${file}`));
}

function seconds(from?: string, to?: string): number | null {
  const a = from ? Date.parse(from) : NaN;
  const b = to ? Date.parse(to) : NaN;
  return Number.isFinite(a) && Number.isFinite(b) ? (b - a) / 1000 : null;
}

function copyBlobs(from: string, to: string): number {
  if (!isDir(from)) return 0;
  let copied = 0;
  for (const entry of readdirSync(from, { withFileTypes: true, recursive: true })) {
    if (!entry.isFile()) continue;
    const source = join(entry.parentPath, entry.name);
    const target = join(to, relative(from, source));
    if (existsSync(target)) continue;
    mkdirSync(dirname(target), { recursive: true });
    cpSync(source, target);
    copied++;
  }
  return copied;
}

function importTrial(db: Database, archive: string, trial: Trial, home: string, result: any): { streams: number; events: number; blobs: number } {
  const key = `${trial.job}/${trial.name}`;
  const src = new Database(join(home, "state", "events.db"), { readonly: true });

  // Blobs first: a trial in `trials` has all of its blobs.
  const blobs = copyBlobs(join(home, "state", "blobs"), join(archive, "state", "blobs"));
  const files = join("jobs", trial.job, trial.name);
  cpSync(trial.dir, join(archive, files), {
    recursive: true,
    verbatimSymlinks: true,
    filter: (source) => !/[\\/]agent[\\/]f[xz]-home$/.test(source),
  });
  for (const file of ["config.json", "result.json", "job.log", "lock.json"]) {
    const source = join(trial.jobDir, file);
    if (existsSync(source)) cpSync(source, join(archive, "jobs", trial.job, file));
  }

  const rename = (name: string) => (ULID.test(name) ? name : `trials/${key}/${name}`);
  const streams = src.query("SELECT id, name, head FROM streams ORDER BY id").all() as { id: number; name: string; head: number }[];
  const ids = new Map<number, number>();
  const names = new Map<string, string>();
  let session: string | null = null;
  let profile: string | null = null;
  const spend = { calls: 0, cost: 0, input: 0, cacheRead: 0, cacheWrite: 0, output: 0 };
  let events = 0;

  db.transaction(() => {
    for (const s of streams) {
      const name = rename(s.name);
      names.set(s.name, name);
      const row = db.query("INSERT INTO streams (name, head) VALUES (?, ?) RETURNING id").get(name, s.head) as { id: number };
      ids.set(s.id, row.id);
    }
    const insertEvent = db.prepare("INSERT INTO events (stream, seq, commit_seq, version, data) VALUES (?, ?, ?, ?, ?)");
    for (const e of src.query("SELECT stream, seq, commit_seq, version, data FROM events ORDER BY position").iterate() as Iterable<any>) {
      insertEvent.run(ids.get(e.stream)!, e.seq, e.commit_seq, e.version, e.data);
      events++;
      const stream = streams.find((s) => s.id === e.stream)!.name;
      let data: any;
      try {
        data = JSON.parse(e.data);
      } catch {
        continue;
      }
      if (stream.startsWith("session/") && data?.kind === "started" && session === null) {
        session = data.session?.id ?? stream.slice("session/".length);
        profile = data.session?.profile ?? null;
      }
      if (stream.startsWith("context/") && data?.kind === "replied") {
        const used = data.used ?? {};
        const tokens = used.tokens ?? {};
        spend.calls++;
        spend.cost += Number(used.cost ?? 0);
        spend.input += tokens.input ?? 0;
        spend.cacheRead += tokens.cacheRead ?? 0;
        spend.cacheWrite += tokens.cacheWrite ?? 0;
        spend.output += tokens.output ?? 0;
      }
    }
    const insertCommit = db.prepare(
      "INSERT INTO commits (stream, first_seq, count, key, at, principal, via, cause_stream, cause_seq) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)",
    );
    for (const c of src.query("SELECT * FROM commits").iterate() as Iterable<any>) {
      const cause = c.cause_stream === null ? null : (names.get(c.cause_stream) ?? c.cause_stream);
      insertCommit.run(ids.get(c.stream)!, c.first_seq, c.count, c.key, c.at, c.principal, c.via, cause, c.cause_seq);
    }
    const insertSnapshot = db.prepare("INSERT INTO snapshots (stream, name, seq, version, state) VALUES (?, ?, ?, ?, ?)");
    for (const s of src.query("SELECT * FROM snapshots").iterate() as Iterable<any>) {
      insertSnapshot.run(names.get(s.stream) ?? rename(s.stream), s.name, s.seq, s.version, s.state);
    }

    const outcome = readJson(join(trial.dir, "agent", "lem.json")) ?? readJson(join(trial.dir, "agent", "fz.json"));
    const exit = agentFile(trial, "-exit-code")?.trim();
    const agentRun = result.agent_execution ?? {};
    db.query(
      `INSERT INTO trials (key, job, trial, dataset, task, agent, agent_version, model, session, profile, reward, exception,
         lem_exit, ending, ending_reason, calls, cost_usd, input_tokens, cache_read_tokens, cache_write_tokens, output_tokens,
         agent_seconds, started_at, finished_at, files, imported_at, result)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
    ).run(
      key,
      trial.job,
      trial.name,
      result.source ?? result.config?.task?.source ?? null,
      result.task_name,
      result.agent_info?.name ?? null,
      result.agent_info?.version ?? null,
      result.agent_info?.model_info ? `${result.agent_info.model_info.provider}/${result.agent_info.model_info.name}` : null,
      outcome?.session ?? session,
      profile,
      result.verifier_result?.rewards?.reward ?? null,
      result.exception_info?.exception_type ?? null,
      exit && /^\d+$/.test(exit) ? Number(exit) : null,
      outcome?.ending?.kind ?? null,
      outcome?.ending?.reason ?? null,
      spend.calls,
      spend.cost,
      spend.input,
      spend.cacheRead,
      spend.cacheWrite,
      spend.output,
      seconds(agentRun.started_at, agentRun.finished_at),
      result.started_at ?? null,
      result.finished_at ?? null,
      files,
      new Date().toISOString(),
      JSON.stringify(result),
    );
  })();
  src.close();
  return { streams: streams.length, events, blobs };
}

function main(argv: string[]) {
  let archive = process.env.LEM_EVAL_ARCHIVE || join(homedir(), ".local", "share", "lem-evals");
  const sources: string[] = [];
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i]!;
    if (a === "--archive") archive = argv[++i] ?? usage(2);
    else if (a === "-h" || a === "--help") usage(0);
    else if (a.startsWith("-")) usage(2);
    else sources.push(a);
  }
  if (sources.length === 0) sources.push(join(import.meta.dir, "jobs"));
  archive = resolve(archive);

  mkdirSync(join(archive, "state", "blobs"), { recursive: true });
  const db = new Database(join(archive, "state", "events.db"), { create: true });
  db.exec("PRAGMA journal_mode = WAL");
  db.exec(SCHEMA);
  const known = db.prepare("SELECT 1 FROM trials WHERE key = ?");

  const counts = { imported: 0, already: 0, events: 0, blobs: 0 };
  const skipped: string[] = [];
  for (const source of sources) {
    if (!isDir(source)) {
      skipped.push(`${source}: not a directory`);
      continue;
    }
    for (const trial of trialsUnder(resolve(source))) {
      const key = `${trial.job}/${trial.name}`;
      if (known.get(key)) {
        counts.already++;
        continue;
      }
      const result = readJson(join(trial.dir, "result.json"));
      const home = homeOf(trial);
      if (!result?.finished_at) {
        skipped.push(`${key}: no result (the run did not finish)`);
        continue;
      }
      if (!home) {
        skipped.push(`${key}: no lem session (an install-only run, or lem never started)`);
        continue;
      }
      const done = importTrial(db, archive, trial, home, result);
      counts.imported++;
      counts.events += done.events;
      counts.blobs += done.blobs;
    }
  }
  const total = db.query("SELECT count(*) AS n FROM trials").get() as { n: number };
  db.close();

  console.log(`${archive}: ${counts.imported} trials imported (${counts.events} events, ${counts.blobs} new blobs), ${counts.already} already there; ${total.n} in all`);
  for (const s of skipped) console.log(`  skipped ${s}`);
}

main(process.argv.slice(2));
