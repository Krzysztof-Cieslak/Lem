# Workflows and goals

Spec §8 (with §5, §6.5, §12, §13). The effort that makes workflows a working feature, goals
included: a person writes `.fx/workflows/<name>.md` (or a TypeScript workflow, or asks for one from a
cell), runs it as a `/command`, and it runs its nodes (agents, commands, goals, loops, fan-outs, approval
waits) as one run that survives restarts, under one budget, with its external writes going through safe
outputs.

## Decisions

1. **Goals are in this effort** (T214), and so are workflows' goal nodes: a goal node is a child run of
   kind `goal`, so T304 depends on T214.
2. **No ledger yet** (T301). So:
   - T306 is split: **T306a** approval (a grant request) and timer waits; **T306b** choice waits, which
     need the ledger, come later.
   - Triggers (T404) wait for the ledger; workflows start manually (`/command`, `run/*`,
     `fx.workflow.run`) until then.
   - A goal's `NeedInput` makes it `Blocked` with a session-scoped question rather than a ledger
     decision; it moves to decisions with T301.
3. **T205 is split** so goals wait only for what they use: **T205a** step snapshots and per-cell diffs
   (a goal's checkpoints, the empty-diff stop rule, the files a step changed); **T205b** activity events
   and two-phase undo, with the TUI's diff/undo, later and off the path.
4. One lane and one PR per task, in one GitHub stack (AGENTS.md), each with its own plan in
   `docs/plans/` written at the start of its lane.

## Order (the stack, bottom to top)

| # | Task | Waits for | What a person can do once it lands |
|---|---|---|---|
| 1 | T205a Step snapshots and per-cell diffs | — | See what each cell changed; diff a turn's steps |
| 2 | T214 Goals | T205a | `/goal "…" --verify "bun test"`: loop until the checks pass, within a budget |
| 3 | T304 Workflow IR + executor | T214 | Workflows in the IR (F# and JSON), run with `run/*`, resume after a restart |
| 4 | T305 Markdown workflows | T304 | `.fx/workflows/*.md` as `/commands` |
| 5 | T306a Wait gates: approval and timer | T304 | `wait: { approval: … }` survives restarts, answered from the TUI |
| 6 | T405 Safe outputs | T304 | Workflows open PRs (`fx.outputs.github`) through a checked final stage |
| 7 | T403 TS workflow worker | T304 | TypeScript workflows; `fx.workflow.run` from cells |
| 8 | T215 Runs panel (timeline) | — | Watch and control runs in the TUI |
| 9 | T307 Runs panel (graph) | T215, T304 | The workflow's graph in the TUI |
| 10 | T406 Templates | T214, T305, T306a, T403, T405 | Bundled `ralph`, `implement-review-qa`, `spec`, `fix-ci` |

After the ledger: T306b, T404, T205b whenever.

## T205a: what goals need from snapshots

- envd already takes, diffs, patches and restores snapshots in a shadow git repository
  (`src/Fx.Envd/Snapshots.fs`, `snapshot/*`); nothing in the session or run layers uses them yet.
- A snapshot after each cell that may write (its `SnapshotRef` in the cell's receipt), so a cell's diff is
  the diff from the previous one; the receipt says which files changed (excluded files skipped, as
  egress.md says), and the model sees that list, not the patch.
- `fx.diff(from?, to?)` and a step's diff for runs: a goal iteration's checkpoint is its last snapshot;
  "empty diff" is two equal snapshots.
- Retention: snapshots of a session are kept while the session is; old ones pruned by count (decided in
  the lane's plan).

## Done when

Each task's row in `tasks.md`; the effort is done when the `fix-ci` template runs end to end with a
scripted model in the host's e2e tests (start, agent and goal nodes, an approval wait across a restart,
a staged PR output), and a person has run a real workflow with fx on fx.
