# Goals (`Lem.Goals`, `Lem.Host` HostGoals)

Spec: §8.2 (goals), §8.1 (one run kernel), §7 (agents). Tasks: T214, T214b (plan and commits), T214c (protected paths in the sandbox, tamper metrics). Plan: [workflows-and-goals.md](../plans/workflows-and-goals.md).

A goal is an objective, the checks that verify it, and the rules it stops by. The model only proposes
completion: the harness runs the checks after every iteration and completes the goal only when they
all pass.

## Code map

| What | Where |
|---|---|
| `GoalSpec`, `Check`, `StopRules`, `GoalContext`, `CommitTo`, `Iteration`, `Checkpoint`, `CheckResult`, `Mark`, `CommitResult`, `PlanItem`, `Tamper`, `Verdict` | `src/Lem.Goals/Model.fs` |
| Their JSON (`GoalCodecs`): a goal (a run's input, `goal/start`), and what its steps record | `src/Lem.Goals/Codecs.fs` |
| `Goal.validate`, `Goal.decide` (stop rules), `Goal.plan` (marks folded), `Goal.handoff` (what a worker reads), `Goal.workOf`, `Goal.protects`, `Goal.sandboxPaths` (globs to sandbox paths), `Goal.tamperOf`/`Goal.tamper` (tamper metrics), `Goal.evidence`, `Goal.branchProblem` | `src/Lem.Goals/Goal.fs` |
| `lem.goal.mark` (a worker's binding, `AgentBindings.mark`); recorded in the worker's run by `HostAgents.Mark`; the goal link on the invocation (`Invocation.Goal`) | `src/Lem.CodeAct/Agents.fs`, `src/Lem.Host/HostAgents.fs`, `src/Lem.Agents/Invocation.fs` |
| The run program of kind `goal`, `HostGoals.start` | `src/Lem.Host/HostGoals.fs` |
| Refused writes of a worker recorded in its run (`HostAgents.Refused`, from the hands' guard in `Host.fs`) | `src/Lem.Host/HostAgents.fs`, `src/Lem.Host/Host.fs` |
| `goal-check`: checks extensions contribute | `src/Lem.Sdk/Goals.fs`; TypeScript `GoalChecks` in `packages/sdk/src/extension.ts` |
| `goal/start` (client protocol), `lem goal` (headless), `/goal` (TUI) | `ClientProtocol.fs`, `ClientServer.fs`, `Headless.fs`, `src/Lem.Cli`, `src/Lem.Tui` |

## A goal

```json
{
  "objective": "The tests pass",
  "verify": [
    { "kind": "command", "name": "tests", "run": "dotnet test", "expect": 0 },
    { "kind": "hidden", "name": "secret", "run": "./ci/hidden.sh" },
    { "kind": "evaluator", "name": "review", "agent": "reviewer", "rubric": "No test was weakened" },
    { "kind": "check", "name": "coverage", "check": "acme.coverage/minimum", "settings": { "min": 80 } }
  ],
  "protect": ["tests/**"],
  "notes": ["Keep changes minimal"],
  "agent": "implementer",
  "context": "freshHandoff",
  "stop": { "maxIterations": 10, "minIterations": 1, "sameFailures": 3, "emptyDiffs": 2 },
  "budget": { "usd": 15 },
  "iteration": { "usd": 3 },
  "commit": { "branch": "lem/goal/tests" }
}
```

- **Checks**: `command` (passes with exit code `expect`; the worker reads its output's tail),
  `hidden` (the worker is told only pass or fail, never the command), `evaluator` (an agent run,
  `reviewer` by default, reads the diff since the goal began and the rubric; passes on `approve`),
  `check` (an extension's `goal-check`, by `<id>` or `<extension>/<id>`). A goal needs at least one,
  with unique names.
- **Context**: `freshHandoff` (default) gives each iteration a fresh session told the objective, the
  checks, the protected paths, the notes and the progress (`Goal.handoff`); `continue` prompts one
  session again with the last checks' results.

## The run program

Steps of a goal's run (each durable, so a goal resumes by replay):

| Step | Kind | Records |
|---|---|---|
| `start` | `checkpoint` | the workspace when the goal began (a snapshot) |
| `protect` | `protect` | with `protect`: `{paths, skipped}`, the concrete paths the workers' sandbox keeps read-only and the globs left out of it with why (`Goal.protection`) |
| `<n>/work` | `work` (a child run of kind `agent`) | the worker's run, with its budget carved from the goal's (`iteration`) |
| `<n>/marks` | `marks` | the marks the worker recorded on the plan during the iteration (`mark/<k>` steps of its run) |
| `<n>/checkpoint` | `checkpoint` | the workspace after the iteration: changed files since the last checkpoint; protected paths changed since `start` put back (`Restore`) and named |
| `<n>/tamper` | `tamper` | with `protect`: the iteration's attempts on protected paths `{error?, paths, refused, restored}` (`error`: why the worker's refused writes could not be read) |
| `<n>/check/<i>` | `check` or `evaluator` (child run) | each check's result (`<n>/check/<i>/diff`: the diff an evaluator reads) |
| `<n>/commit` | `commit` | with `commit`: the iteration's checkpoint commit `{branch, commit}` on the goal's branch, or `{skipped}` with why |
| `<n>/verdict` | `verdict` | what `Goal.decide` said |

- **Verdicts** (`Goal.decide`): complete when every check passed (and at least `minIterations` ran),
  with evidence (each check, the iterations and the last checkpoint and commit, the plan when there is one); blocked when the worker asked
  (`Command.Block` with its questions, until the ledger); stuck at `maxIterations`, after
  `sameFailures` iterations failing the same checks with the same exit codes, or after `emptyDiffs`
  iterations that changed no file (known only with snapshots) (`Command.Stick`); otherwise another
  iteration.
- **Resuming** (`run/resume`, `lem goal --resume`): a stuck or blocked goal is driven again; its
  `<n>/verdict` step was already recorded when it was driven, so it goes on with iteration `n + 1`.
- **Workers** are agent runs whose sessions are `agent-<goal>-<n>` (`agent-<goal>-session` with
  `continue`); `HostAgents` tracks the run each session works for, so their own invocations are its
  children. A worker that ends asking (`the agent needs input`) blocks the goal.
- **Replay**: `RunReplay.check (HostGoals.program …)` over a goal's final state asks the same steps and
  ends the same way (the host tests check it). Objects in outputs and evidence are written in canonical
  key order, as the event store keeps them.

## Protected paths and tamper metrics

- **Put back**: after each iteration the checkpoint puts back, as they were at `start`, the protected
  paths the iteration changed (`Goal.protects`: `*` within a segment, `**` across, a trailing `/` for a
  subtree), and the worker is told which.
- **In the sandbox** (T214c): the step `protect` makes the globs concrete once, so a resumed or replayed
  goal gives its workers the same policy: a glob without wildcards names its path (`ci/check.sh`,
  `tests/`), `dir/**` the directory, any other glob (`**/*.snap`) the workspace files that match it then
  (listed with envd's search, hidden files included and `.gitignore`d ones left out, as snapshots see
  them; listed only when such a glob is there); sorted, paths below another left out. A wildcard glob that
  matches more than `Goal.MaxExpanded` (1000) files is left out of the sandbox (every path is a mount and a
  stat before each process starts) and stays put back only: the step's `skipped` names it with the reason. The worker's
  invocation (not evaluators') adds them to its agent's `SandboxOverrides.Protect`: a confining driver
  (bubblewrap, Seatbelt) keeps them read-only for its commands, terminals and kernels, and its file
  bindings refuse writes there with or without a driver (`SandboxGuard`). The handoff says writes to them
  are refused, and changes put back.
- **Limits**: files created after the goal began that match a wildcard glob are not read-only, only put
  back; bubblewrap does not mount a protected path missing when a process starts (it would create it), so
  a worker can create it there, and the checkpoint puts it back.
- **Tamper metrics**: an attempt is a protected path the checkpoint put back, or a write to a protected
  path the worker's file bindings were refused. The hands' guard of a goal's worker records each refused
  write as a step `refused/<k>` (kind `refused`, `{paths}` relative to the workspace) of the worker's run
  (`HostAgents.Refused`), so it is durable; `<n>/tamper` reads them (those the goal's globs protect) with
  the checkpoint's put-back paths. The handoff tells the worker how many writes were refused; a completed
  goal's output and evidence (kind `tamper`) carry `tamper: {attempts, refused, restored}`. A command the
  OS sandbox refused (EROFS, EPERM) is seen only as its exit code: it changed nothing, so it is not
  counted. The metric is best effort: a refusal that could not be recorded in the worker's run is not
  counted, and when the worker's run cannot be read `<n>/tamper` records `error` and counts no refusals
  (the goal goes on).
- **Goals begun before T214c** (an iteration ran, no `protect` step) go on without `protect` and
  `<n>/tamper`, with the handoff as it was, so their replay asks the same steps and ends the same way.

## The plan (`lem.goal.mark`)

- A worker's session (and only a goal's worker: the invocation carries the goal's run and check names,
  `Invocation.Goal`) has `lem.goal.mark(item, { done?, checks? })`: `done` true by default (`false` opens the
  item again), `checks` the goal's checks that show the item (all of them by default; a name the goal does
  not have is refused with its checks named). The call returns a receipt saying the mark is provisional.
- Each call is a step `mark/<k>` (kind `mark`) of the worker's own agent run, done at once with the mark
  `{checks, done, item}`; a call made again whose mark is the run's latest answers with its step, while the
  same mark after other marks is recorded again (marks fold in order). It is journaled (`Goal.Mark`), and
  the hands' info keeps the goal, so a session replays with the same binding.
- After `<n>/work` the goal records `<n>/marks` from the worker's run, and `Goal.plan` folds the iterations
  oldest first: an item (matched by its trimmed text) appears open when first marked; a done mark sticks
  (done in iteration `n`) only if every check it names passed after that same iteration, else the item is
  open and the mark was not kept; `done: false` reopens it.
- Each handoff shows the plan (`[x]` done in iteration `k`, `[ ]` open) and the marks of the last iteration
  that were not kept, with the checks that failed; the first one says how to mark. A completed goal's
  evidence has the plan (kind `plan`).

## Checkpoint commits

- `"commit": true` (the branch `lem/goals/<run id>`) or `"commit": { "branch": "<name>" }` (`lem goal --commit
  [--branch <name>]`): after each iteration's checks, the step `<n>/commit` commits the workspace in the
  repository it is in, on a branch the goal owns. Absent: no commits. A branch name git would refuse is a
  problem of the goal (`Goal.branchProblem`).
- Git plumbing through the workspace environment's shell, never touching the user's index, HEAD or working
  tree: a private index (`rev-parse --git-path lem-goal-<run>.index`) seeded with `read-tree` of the parent
  (the branch's tip, else HEAD, so a workspace below the repository's top keeps the rest of the tree),
  `add -A -- .` from the workspace, `write-tree`, `commit-tree` as `lem` with the message `goal <run>:
  iteration <n>`, the objective's first line and each check's `passed`/`failed`, then `update-ref` from the old
  tip (or none).
- The branch is the goal's own: it is created from the goal's first commit (`update-ref` from none), and an
  existing branch is committed to only when its tip is one of this goal's commits (its subject starts with
  `goal <run>:`). The private index is removed once the tree is written (best effort).
- Skipped with the reason, never the goal's failure: the workspace is in no repository, the branch is the
  current branch, checked out in a worktree or exists without being the goal's, or git fails (e.g. a
  sandbox that keeps `.git` read-only).
- The handoff names each iteration's commit; a completed goal's output and its `iterations` evidence carry
  `branch` and `commit` when the last iteration made one.

## Starting and following goals

- `goal/start {key, goal}` (collaborator) → the run's entry; the run id follows from the client's key.
- `lem goal <objective> --verify <cmd>... [--hidden <cmd>] [--review <rubric>] [--protect <glob>]
  [--note <text>] [--usd <n>] [--max-iterations <n>] [--continue] [--commit [--branch <name>]] [--agent <name>]` follows the goal
  headless, putting its workers' grant requests to the person; exit 0 complete, 3 stuck, blocked or out
  of budget (`lem goal --resume <run>`), 1 failed, 130 interrupted.
- `/goal <objective> -- <check command>` in the TUI starts one; `/runs` shows it (T215).

## Testing

- `tests/Lem.Goals.Tests`: definitions and JSON, validation (commit branches too), every stop rule, the
  handoff (hidden output stays hidden; the plan, marks not kept, commits), workers' ends, protected-path globs,
  the plan's folding (marks that stick, that do not, reopened items) and its evidence.
- `tests/Lem.Goals.Tests`: also globs to sandbox paths (and a glob matching more than `MaxExpanded` files
  skipped), tamper attempts (per iteration, summed, their JSON with an `error`, and evidence) and the
  handoff's refusals.
- `tests/Lem.Host.Tests` (`goals:`): end to end with a scripted model and the bun-ts kernel: iterating
  until a check passes, a binding's write to a protected file refused and a command's change to another put
  back (tamper attempts 2: refused 1, restored 1), and the same log shaped as before T214c (no `protect`,
  no `<n>/tamper`, no tamper in the output) replays and gives its workers the old handoff and sandbox,
  while one with only `start` goes on with `protect`; under a confining driver (`auto`: bubblewrap,
  Seatbelt; skipped only where none confines the worker, unless `SANDBOX_TESTS=1`) a command cannot change
  a protected path and nothing is put back; stuck, restarted and resumed; an extension's
  check; checkpoint commits (one per iteration on the goal's branch, the user's branch and index untouched,
  the worker's marks making the plan, a mark made again after it was opened, an unknown check refused, the
  private index removed), the current branch and a branch the goal does not own refused, a workspace outside
  a repository skipped; each replayed.
- `packages/sdk/test/goal-check.test.ts`: a TypeScript goal check served over the extension protocol.

## Left for later

| What | Task |
|---|---|
| Blocked goals as ledger decisions, answered with `run/answer` | T301, T306b |
| Goals as workflow nodes | T304 |
