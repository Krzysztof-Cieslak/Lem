# Goals (`Lem.Goals`, `Lem.Host` HostGoals)

Spec: §8.2 (goals), §8.1 (one run kernel), §7 (agents). Task: T214. Plan: [workflows-and-goals.md](../plans/workflows-and-goals.md).

A goal is an objective, the checks that verify it, and the rules it stops by. The model only proposes
completion: the harness runs the checks after every iteration and completes the goal only when they
all pass.

## Code map

| What | Where |
|---|---|
| `GoalSpec`, `Check`, `StopRules`, `GoalContext`, `Iteration`, `Checkpoint`, `CheckResult`, `Verdict` | `src/Lem.Goals/Model.fs` |
| Their JSON (`GoalCodecs`): a goal (a run's input, `goal/start`), and what its steps record | `src/Lem.Goals/Codecs.fs` |
| `Goal.validate`, `Goal.decide` (stop rules), `Goal.handoff` (what a worker reads), `Goal.workOf`, `Goal.protects`, `Goal.evidence` | `src/Lem.Goals/Goal.fs` |
| The run program of kind `goal`, `HostGoals.start` | `src/Lem.Host/HostGoals.fs` |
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
  "iteration": { "usd": 3 }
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
| `<n>/work` | `work` (a child run of kind `agent`) | the worker's run, with its budget carved from the goal's (`iteration`) |
| `<n>/checkpoint` | `checkpoint` | the workspace after the iteration: changed files since the last checkpoint; protected paths changed since `start` put back (`Restore`) and named |
| `<n>/check/<i>` | `check` or `evaluator` (child run) | each check's result (`<n>/check/<i>/diff`: the diff an evaluator reads) |
| `<n>/verdict` | `verdict` | what `Goal.decide` said |

- **Verdicts** (`Goal.decide`): complete when every check passed (and at least `minIterations` ran),
  with evidence (each check, the iterations and the last checkpoint); blocked when the worker asked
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

## Starting and following goals

- `goal/start {key, goal}` (collaborator) → the run's entry; the run id follows from the client's key.
- `lem goal <objective> --verify <cmd>... [--hidden <cmd>] [--review <rubric>] [--protect <glob>]
  [--note <text>] [--usd <n>] [--max-iterations <n>] [--continue] [--agent <name>]` follows the goal
  headless, putting its workers' grant requests to the person; exit 0 complete, 3 stuck, blocked or out
  of budget (`lem goal --resume <run>`), 1 failed, 130 interrupted.
- `/goal <objective> -- <check command>` in the TUI starts one; `/runs` shows it (T215).

## Testing

- `tests/Lem.Goals.Tests`: definitions and JSON, validation, every stop rule, the handoff (hidden output
  stays hidden), workers' ends, protected-path globs.
- `tests/Lem.Host.Tests` (`goals:`): end to end with a scripted model and the bun-ts kernel: iterating
  until a check passes with a protected file put back; stuck, restarted and resumed; an extension's
  check; each replayed.
- `packages/sdk/test/goal-check.test.ts`: a TypeScript goal check served over the extension protocol.

## Left for later

| What | Task |
|---|---|
| Blocked goals as ledger decisions, answered with `run/answer` | T301, T306b |
| `lem.goal.mark` (a plan whose items stick only when checks pass) and checkpoint commits in the user's repository | T214b |
| Protected paths enforced by the sandbox (read-only mounts) as well as put back | T214c |
| Goals as workflow nodes | T304 |
