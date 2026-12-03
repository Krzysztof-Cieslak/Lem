# lem on Harbor

Runs lem on standard benchmarks through [Harbor](https://harborframework.com), the harness
Terminal-Bench 2.0 runs on, which also packages SWE-bench Verified. Harbor builds each task's
container, hands the task's instruction to an agent, then runs the task's verifier. The agent here
(`lem_agent.py`) uploads a published Linux build of lem into the container and runs one turn headless
(`lem run -p … --json`) in the task's working directory. Plan and reasoning:
[docs/plans/t216a-harbor-baseline.md](../../docs/plans/t216a-harbor-baseline.md).

## Running

```sh
uv tool install harbor                                # once
dotnet publish src/Lem.Cli -c Release -r linux-x64      # the build under test
export ANTHROPIC_API_KEY=…                             # eval runs use API keys only

evals/harbor/run.sh tb2 pilot                          # 10 Terminal-Bench 2.0 tasks
evals/harbor/run.sh swe pilot                          # 10 SWE-bench Verified tasks
evals/harbor/run.sh swe dev -k 3                       # 50 tasks, 3 attempts each
evals/harbor/run.sh tb2 all -k 5                       # the whole dataset, 5 attempts
```

A whole suite at a time needs the disk for one task's images at a time: `evals/harbor/batch.sh
<tb2|swe> <all|subset> <tasks per batch> [harbor run options...]` runs it as a Harbor job per batch
(each archived when it ends) and removes the suite's images after each batch. It is resumable:
`LEM_EVAL_RUN=<bench>-<subset>-<start>` (printed when it starts) runs the batches not yet done.

Anything after the subset goes to `harbor run` (`-n` concurrency, `-k` attempts, `--ak
variants=agent.actionSurface=hybrid` for a variant, `--ak time_limit=<seconds>` for lem's time limit
when Harbor's agent timeout is not the task's; by default `lem run --time-limit` gets the task's
`[agent] timeout_sec` less max(120, a tenth), T155). `LEM_EVAL_MODEL` picks the model (default
`anthropic/claude-opus-5-5`), `LEM_EVAL_BINARY` another build, `LEM_EVAL_JOBS` where jobs go (default
`evals/harbor/jobs/`, git-ignored). `harbor view evals/harbor/jobs` browses the results.

## What a trial keeps

Under `<job>/<trial>/agent/`:

| File | What |
|---|---|
| `lem-home/` | lem's data directory; `bun scripts/cells.ts --data <it> --latest 1` reports on the session as on a dogfooding one |
| `lem.json` | how the turn ended (`{"session", "turn", "ending", "questions"}`) |
| `lem.log` | the run's activity (standard error) |
| `lem-exit-code` | 0 done, 3 needs input, 1 failed |
| `lem-profile.txt` | the variants in force (`lem variants explain`) |

The trial's `result.json` has the reward, and tokens and cost summed from the session's model
replies (lem's own prices). The agent's version is `0.0.0+<commit>` of the repo the binary was
published from (`+dirty` with uncommitted changes): publish from the commit you mean to measure.

## Archive

When a job ends, `run.sh` imports its trials into one archive (`bun evals/harbor/archive.ts
[<job>...]` does it by hand; it skips trials already there). The archive is `LEM_EVAL_ARCHIVE`,
by default `~/.local/share/lem-evals`, outside the repo so it outlives a checkout:

- `state/events.db` and `state/blobs/`: every trial's lem session merged into one event store in
  lem's own format. `bun scripts/cells.ts --data ~/.local/share/lem-evals` lists and reports on
  them like dogfooding sessions. Host-wide streams each trial has (`host/sessions`,
  `environments/host`) are kept per trial as `trials/<job>/<trial>/<name>`.
- A `trials` table in the same database: job, task, reward, exception, lem's exit code and
  ending, model calls, tokens and cost, agent time, session and profile ids, agent version (the
  commit), and Harbor's whole `result.json`. Join on `session` to reach the session's streams
  (`context/<session>`, `session/<session>`, `journal/<session>`).
- `jobs/<job>/<trial>/`: the rest of each trial (Harbor's result, the verifier's output,
  `lem.json`, `lem.log`).

```sh
sqlite3 ~/.local/share/lem-evals/state/events.db \
  "SELECT task, avg(reward), avg(cost_usd), count(*) FROM trials GROUP BY task ORDER BY 2"
```

## Subsets

`subsets/<name>-<bench>.txt` are fixed lists, stratified by the tasks' difficulty, so runs on
different days compare: `pilot` (10 each), `dev-swe` (50). Regenerate or add one with
`bun evals/harbor/subset.ts <dir> <n>` on a `harbor datasets download <dataset> -o <dir>`.

## Name

Harbor also has a built-in agent named `lem`: that is Vercel's lem, another product with the same
name. Ours is loaded by import path (`-a evals.harbor.lem_agent:Lem`); in results both show as `lem`,
and ours has the version `0.0.0+<commit>`. The pilot's jobs predate the rename and show as `lem`.
