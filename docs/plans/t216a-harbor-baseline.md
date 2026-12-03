# T216a: a Harbor baseline before the eval harness

Spec: §15 (first suites: SWE-bench Verified, Terminal-Bench 2.0), §10.4 (eval runs use API keys
only). Tasks: T216a (this), ahead of T216 (benchmark environment provider), T217 (eval harness),
T218 (suites and baselines).

## Why now

Prompt and CodeAct changes (T139–T148, kernel-first prompting) have been judged on dogfooding
sessions: real, but few, on one repository, and not comparable with anyone else's numbers. The
planned path to standard numbers (T216 → T217 → T218) starts with T010, the spike that runs lem's
environment process inside a container, which nobody has started. Harbor already runs agents inside
benchmark containers and ships both suites, so lem can be measured there now, and the in-house
harness later checked against these numbers.

## How

- **Agent** (`evals/harbor/lem_agent.py`, a Harbor `BaseInstalledAgent`): uploads the published
  linux-x64 binary into the task's container (one static file; it needs glibc 2.34 or later), then
  runs `lem run -p <instruction> --json --model <model> --variant codeact.grants.mode=yolo` in the
  task's working directory, on the local environment. The container is the sandbox: lem's stays off
  (its default) and approvals are yolo, since nobody is at a terminal (host.md, "Running
  unattended"). Everything else is the current defaults. That includes reasoning: lem sends no
  `thinking` or `effort` (no variant slot sets them yet), so the model runs at the API's default,
  which for Claude Opus 5.5 is adaptive thinking at **medium** effort (most Claude models default to
  high). Published numbers to compare against are often at high effort (NOOA's Opus 4.6 runs).
- **Data directory** (`LEM_HOME`) lives in the trial's bind-mounted agent logs, so it survives an
  agent timeout and `scripts/cells.ts` reads it as a dogfooding session; runtimes and environments
  (Bun, 100 MB) are symlinked to `/tmp` in the container.
- **Metrics**: Harbor's reward (the verifier's verdict); tokens and cost summed from the session's
  `replied` events (`used`, lem's own prices); the turn's ending and exit code. The agent version
  names the commit the binary was published from.
- **Archive** (`evals/harbor/archive.ts`, run by `run.sh` after each job): every trial's session
  merged into one event store in lem's format (`~/.local/share/lem-evals/state/events.db`), with a
  `trials` table (task, reward, cost, session, profile, build) to join against, for analysis later.
- **Subsets** (`evals/harbor/subsets`): fixed and stratified by difficulty, so day-to-day runs
  compare: `pilot` (10 TB2 + 10 SWE-bench Verified), `dev-swe` (50).

## Steps

1. **Pilot** (about $50–150): 10 + 10 tasks, one attempt each. Exit: every trial ends with a reward or
   a failure we understand (no harness errors), and a measured cost per task for each suite.
2. **First baseline** of the current defaults on Claude Opus 5.5: Terminal-Bench 2.0 in full and
   SWE-bench Verified on `dev-swe` (or in full), with repeats (TB2's leaderboard uses 5; 3 for
   SWE-bench). Sizes and budget from the pilot's cost per task.
3. **Comparison**: the same model under other harnesses (Claude Code, Codex CLI, Terminus 2 on TB2;
   a bash-only agent on SWE-bench), from published numbers or runs of Harbor's own agents on the
   same subsets, so the score says what lem's harness adds.
4. **Then variants** (`--ak variants=…`): action surface, prompt style; a difference counts only
   beyond the spread of repeats.

## Estimates (before the pilot)

From lem's catalog prices for Opus 5.5 ($4 input, $20 output, $0.20 cache reads, $5 cache writes per
million tokens) and dogfooding (1,819 model calls for $187.80, about $0.10 a call): roughly $1.5–5 a
SWE-bench Verified task and $3–8 a TB2 task, so one full pass of SWE-bench Verified $1,000–2,500
and of TB2 $300–700. The pilot replaces these with measurements.

## Pilot (November 29, 2026)

lem at `6cd1fa0e`, current defaults, Claude Opus 5.5, one attempt per task, 2 trials at a time per
suite; jobs under `evals/harbor/jobs/` (git-ignored). About $5 in all.

| Suite (pilot subset) | Solved | Cost per task: mean / median / max | Agent time: median / max |
|---|---|---|---|
| SWE-bench Verified (10) | 10 / 10 | $0.23 / $0.18 / $0.61 | 1.0 / 7.6 min |
| Terminal-Bench 2.0 (10), pass 1 | 6 / 10 | $0.12 / $0.09 / $0.45 | 0.5 / 4.2 min |
| Terminal-Bench 2.0, pass 2 (9 of 10 finished) | 6 / 9 | $0.11 / $0.08 / $0.49 | 0.7 / 6.2 min |

Ten tasks say little about the score (10/10 is consistent with anything above about 70%); they do
measure cost, about ten times below the estimate: a full pass of SWE-bench Verified is about $115
and of TB2 about $10–30, so the full baseline with repeats (3 × SWE-bench, 5 × TB2) fits in
about $500.

What failed, and why:

- **overfull-hbox** (pass 1): a harness error. The image (`ubuntu:24.04`, `--no-install-recommends`)
  has no CA certificates, so Bun's download failed before the turn. The agent now installs them;
  pass 2 solved it.
- **protein-assembly** (both passes): the model refused (stop reason `refusal`, a biology task) on
  every call. lem retried and ended with "the model gave 3 empty replies in a row": it should say the
  model refused and not retry.
- **crack-7z-hash** (both passes): refusals that cut the reply inside a tool call. lem ran the cut
  cell (`SyntaxError: Unterminated string literal`) and an empty one (`Invalid arguments`), then
  ended as above. A reply that stops for a refusal should not run its partial calls.
- **sam-cell-seg** (both passes): a genuine miss after 15 cells.
- Seen in passing: `lem.repo.grep` with a file as `path` fails `notADirectory` (psf__requests-1142),
  which the model then worked around.

## First baseline, in part (November 29, 2026)

lem at `6cd1fa0e`, current defaults, Claude Opus 5.5, `batch.sh` (a batch of tasks per Harbor job,
images removed between batches). Both runs stopped part-way, so neither score compares with full-set
numbers: Terminal-Bench 2.0 covers its first 36 tasks in name order, SWE-bench Verified only astropy
and django.

| Suite | Tasks | Trials | Mean reward | Cost per trial | Agent time per trial |
|---|---|---|---|---|---|
| SWE-bench Verified (3 attempts) | 118 of 500 | 346 | 0.912 | $0.157 | 1.0 min, 10.8 model calls |
| Terminal-Bench 2.0 (5 attempts) | 36 of 89 | 180 | 0.689 | $0.206 | 3.8 min, 7.5 model calls |

- SWE-bench: 102 tasks pass every attempt, 8 none, 4 some; 4 harness errors (`CancelledError`,
  `DownloadVerifierDirError`). Cache reads are 97% of input.
- Terminal-Bench: 140 turns completed, 89% of them passed. 28 trials (all attempts of six tasks on
  cryptanalysis, XSS filters and DNA) ended on refusals, reported as "the model gave 3 empty
  replies in a row": without them the mean is 0.82. 12 ran out of time (all of caffe-cifar-10 and
  extract-moves-from-video): the model did not know the task's limit and let cells run to the
  600 s cell timeout. configure-git-webserver failed every attempt on the test's unstated login
  (`git@localhost`, password `password`).

What the sessions showed of lem itself, and the tasks that fix it:

- `lem.repo.grep` with a file as `path` failed `notADirectory` in 360 cells of 280 of 526 sessions;
  `context` above 20 was refused; a 1.6 MB data file was too large for `fs.read` (T149).
- Refusals were retried unchanged and misreported (T150).
- With the sandbox off, `lem.fs.write` outside the workspace (`/tmp`) was refused, naming a sandbox,
  in 56 sessions, which then wrote through the shell (T151).
- The edit guard warned 553 times, mostly about lines the model had typed exactly as an edit's old
  text (T152).
- A line starting with `[` continued the line before it and lost a command's result (27 cells);
  `texts` sent as a JSON string (T153).
- 84 of 125 retyped-text hints were on edits' old texts, which must be retyped (T154).
- No time budget: the model could not plan for the task's limit (T155).

The archive (`~/.local/share/lem-evals`) keeps every trial. Once these land, the baseline is a fresh
full run of both suites on the new build (not a resumed one: one build per baseline).

## Closed (December 2, 2026)

T216a closes with the pilot and the partial baseline above, without the fresh full run. SWE-bench
Verified and Terminal-Bench 2.0 no longer give the model comparisons we need: other harnesses
publish numbers on newer suites. Later evals run Terminal-Bench 4 and 4.1 instead. What T216a
leaves stays in use: the Harbor agent and scripts in `evals/harbor`, the archive of every trial,
and the fixes the sessions led to (T149–T155).

## Known limits

- Images with a C library older than glibc 2.34, or musl, fail at install, a harness error rather
  than a task failure; none in the pilot. CA certificates are installed when an image lacks them.
- Bun is downloaded in each container on its first cell (tasks allow the internet); a task without
  it fails until Bun is uploaded with the binary.
- One turn per task: a turn that ends asking a question (exit code 3) is scored as it stands.
- Not T217: no profile matrices, replay or metrics as folds over logs. The kept data directories
  let T217's metrics run over these trials later.
