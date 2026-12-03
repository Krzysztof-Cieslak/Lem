# T155: a turn's time budget

Harbor runs (November 29): 12 of 180 Terminal-Bench 2.0 trials ended in Harbor's `AgentTimeoutError`
(caffe-cifar-10 five times out of five at 1200 s, extract-moves-from-video five out of five at 1800 s,
compile-compcert, filter-js-from-html). The model was never told the limit: it asked for 30-minute
command timeouts, cells ran to the 600-second cell timeout (one killed a dataset download two thirds
through, 921 s into a 1200 s task), and nothing ended the turn before Harbor killed lem. The verifier
ran anyway (reward 0), so a turn that ends in time with its work saved is worth having.

Decided by the person who owns lem ("Turn deadline in lem"): `lem run --time-limit <duration>` (and a
session input for clients) sets the turn's deadline; each step says how much time is left; a cell's
timeout is capped at what is left; the Harbor agent passes the task's timeout; recorded, so replay
agrees.

## Decisions

1. **A slot, `codeact.budget.seconds`** (whole seconds, at least 1; `null`, the default: no budget),
   beside `codeact.budget.steps` and `.tokens`, read once per turn (AGENTS.md: every budget is a
   `CodeActSlots` slot). Not privileged: a project may set it. `lem run --time-limit <duration>`
   (`90s`, `20m`, `1h30m`, or seconds) is that slot on the command line's explicit layer, parsed in
   `Cli.parse`; clients set it with `session/overrides` (the session layer), so no new protocol or UI.
2. **The deadline comes from the log**: the turn's start is its `TurnStarted` time, which the session
   recorded; no new event and no clock reading. A turn that only job notices started, right after a
   turn that ended `Waiting` on jobs, resumes that turn's work, so its time counts from the earlier
   turn's start (`TimeBudget.since`, pure, over the session's events): otherwise `lem run`, which goes
   on through such turns, would give each one the whole budget again. A turn that a prompt, a steer
   or an answer started gets the whole budget.
3. **The step's clock**: at each boundary the turn already reads its clock (journaled) for `Live.Now`;
   with a budget it reads it before the step's checks instead, and the time left is the deadline minus
   that reading. Without a budget the turn reads nothing new.
4. **What the model is told: a note in the step's suffix, at every step** (`Instructions.timeLeft`,
   `note:time`). Notes are recorded with the reply as `Shown`, so the prefix and the cache stay as they
   are. The model cannot read a clock otherwise, and each cell's choices depend on the time left, so
   every step gets one line (`[Time: 12 min left of this turn's 20 min.]`); the first step explains
   the budget and how to plan for it (long work as a background job, timeouts within the time left,
   finish before it runs out, saying what is left); when it is short (at most a tenth of the budget,
   between one and five minutes) the line says to finish now.
5. **Time up: the turn stops at the next boundary, as the other budgets do** (spec §4.5): a `budget`
   question, `The turn used its time budget (20 min). Reply to let the agent go on, or say what to do
   instead.`, and the turn ends `NeedInput`. `lem run` exits 3 and prints the question (`--json`: the
   `needInput` ending and the question). An answer starts a turn with the whole budget again.
6. **Cells are capped at what is left**: before a cell runs, the turn reads its clock (journaled) and
   the cell's `timeoutMs` is `codeact.cell.timeoutMs` or what is left, whichever is less, but at least
   5 seconds (`TimeBudget.MinCellMs`), so a finishing cell the model wrote after the deadline still
   runs. Its commands and waits share that timeout (T141), so they are capped too. Hybrid's `bash` gets
   the same cap on its `timeoutMs`. A cell stopped at a capped timeout says so in its receipt.
7. **What stays out**: interrupting a cell at the deadline (a race with the kernel that replay cannot
   take again; the cap does it instead), bounding the model call itself, and a run-level deadline for
   `lem run` beyond decision 2. A cell can still overrun by its own time (T141 counts it apart from its
   commands): at most twice what was left, as T141 bounds a cell at twice its timeout; plus the model
   call that began before the deadline. The Harbor agent leaves a margin for that.

## Code map

| Where | What |
|---|---|
| `src/Lem.CodeAct/Settings.fs` | `CodeActSlots.timeBudget` (`codeact.budget.seconds`), `CodeActSettings.TimeBudget` |
| `src/Lem.CodeAct/TimeBudget.fs` (new) | `since` (where a turn's time counts from), `cellTimeoutMs`, `isShort`, `describe`, the receipt line |
| `src/Lem.CodeAct/Instructions.fs` | `timeLeft`: the step's note |
| `src/Lem.CodeAct/CodeAct.fs` | the deadline at the turn's start; the step's check, question and note; cells and `bash` capped |
| `src/Lem.Cli/Cli.fs` | `lem run --time-limit` |
| `evals/harbor/lem_agent.py` (T216a) | `--time-limit` from the task's agent timeout, minus a margin |

## Tests

- Unit: `TimeBudget.since` over session events (a prompt's turn, a turn after `Waiting` started by job
  notices, one after `Waiting` started by a steer), `cellTimeoutMs`, `isShort`, `describe`, the notes.
- CodeAct turns (a clock the test moves forward): the budget told at the first step and the time left
  at the next; the short note; a cell's commands bounded by what is left (the step journal shows the
  bound); `bash` capped; a cell stopped at the floor once time is up, and the turn ending on the
  `budget` question; no notes without a budget; every turn renders again from its logs.
- Replay: a recorded session with a budget replays exactly (time up included); the golden recorded
  session is re-recorded, since every turn reads the new slot.
- CLI: `--time-limit` forms and refusals.

## Done when

The tests above pass on Linux, macOS and Windows; spec §4.5, §5 and §6.5, codeact.md, host.md and
AGENTS.md say what stays true; the Harbor agent passes the limit (or the report says what to change,
if T216a has not landed).

## Outcome

Built as planned in the lane. A cell's cap is read after the kernel is acquired (a first launch may
install Bun), so the time it took does not count against the cell. The `codeact-time-budget` scenario
covers the pure parts in the JIT-vs-native diff. The Harbor agent (`evals/harbor/lem_agent.py`,
T216a, landed meanwhile) passes `--time-limit <seconds>`: the task's `[agent] timeout_sec` from its
task.toml less a margin of `max(120, timeout / 10)` seconds (a model call that began before the limit
and a cell's own time can overrun it); no limit when the file cannot be read; `--ak time_limit=<seconds>`
overrides it.
