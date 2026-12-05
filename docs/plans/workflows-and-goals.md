# Workflows and goals

Spec §8 (with §5, §6.5, §12, §13). The effort that makes workflows a working feature, goals
included: a person writes `.lem/workflows/<name>.md` (or a TypeScript workflow, or asks for one from a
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
     `lem.workflow.run`) until then.
   - A goal's `NeedInput` makes it `Blocked` with a session-scoped question rather than a ledger
     decision; it moves to decisions with T301.
3. **T205 is split** so goals wait only for what they use: **T205a** step snapshots and per-cell diffs
   (a goal's checkpoints, the empty-diff stop rule, the files a step changed); **T205c** activity events
   and two-phase undo, with the TUI's diff/undo, later and off the path.
4. **Everything is an extension point, and the bundled implementations use only the public SDK.**
   GitHub safe outputs, the Markdown format, goal checks and node kinds are contributions of
   contribution types that a third-party extension (F# or TypeScript) can contribute to as well; each
   task proves it with a TypeScript test extension that passes the same tests as the bundled one
   (see Extension points).
5. One lane and one PR per task, in one GitHub stack (AGENTS.md), each with its own plan in
   `docs/plans/` written at the start of its lane.

## Order (the stack, bottom to top)

| # | Task | Waits for | What a person can do once it lands |
|---|---|---|---|
| 1 | T205a Step snapshots and per-cell diffs | — | See what each cell changed; diff a turn's steps |
| 2 | T214 Goals | T205a | `lem goal "…" --verify "bun test"`, `/goal`: loop until the checks pass, within a budget |
| 3 | T304a Workflow IR + executor | T214 | Workflows in the IR (JSON), `lem workflow run`, resume after a restart |
| 4 | T304b Control flow | T304a | `fanOut` over a list decided at run time (planner → N agents in parallel), `loop`, `sub` |
| 5 | T304d Isolation: worktrees and merge | T304b | Parallel coding agents in their own worktrees, merged back deterministically |
| 6 | T304c Extension points | T304a | Extension node kinds and workflow formats (F#, TypeScript) |
| 7 | T305 Markdown workflows | T304a, T304c | `.lem/workflows/*.md` as `/commands` |
| 8 | T306a Wait gates: approval and timer | T304a | `wait: { approval: … }` survives restarts, answered from the TUI |
| 9 | T405 Safe outputs | T304a | Workflows open PRs (`lem.outputs.github`) through a checked final stage |
| 10 | T304e Workflow types | T304a | Custom output types for agent nodes (`classify.kind == 'flaky'`) |
| 11 | T403 TS workflow worker | T304a | TypeScript workflows; `lem.workflow.run` from cells |
| 12 | T215 Runs panel (timeline) | — | Watch and control runs in the TUI |
| 13 | T307 Runs panel (graph) | T215, T304a | The workflow's graph in the TUI |
| 14 | T406 Templates | T214, T304b, T304d, T304e, T305, T306a, T403, T405 | Bundled `ralph`, `implement-review-qa`, `implement-parallel`, `spec`, `fix-ci` |

After the ledger: T306b, T404. Off the path, whenever: T205b, T214b, T214c.

## Extension points

Each is a contribution type (docs/modules/extensions.md): data or code, code served over the
extension protocol so TypeScript extensions can contribute it. The core owns the generic part
(recording, budgets, grants, replay); contributions own what is specific to a system.

### Safe outputs (T405)

Two types, so that *what* a workflow asks for is separate from *who* carries it out, and a workflow
written against GitHub runs unchanged against GitLab, Bitbucket, Gitea or Azure DevOps:

| Type | Kind | Privileged | Holds |
|---|---|---|---|
| `safe-output-kind` | data | no | A name (`create-pull-request`), a description, the intent's schema and the result's schema (`{ url, number }`), provider-neutral |
| `safe-output-applier` | code | **yes** (host config or policy only, spec §16.5) | The kinds it handles, the targets it matches (a git remote pattern such as `github.com/**`, or a named target from host config), and three operations |

An applier's operations:

- `validate(intent, target) -> issues`: no side effects; the provider's own rules (branch exists, labels
  allowed, body size).
- `preview(intent, target) -> markdown`: what staged mode shows and what the approval card says.
- `apply(intent, target, key) -> result`: **idempotent by `key`** (the run and the intent), since the
  apply step may run again after a crash (a step in doubt); credentials come from `ISecrets`/identity
  and network goes through egress, as for any extension.

The core does the rest, the same for every system: agents get `lem.outputs.<kind>(intent)` only for the
kinds their workflow declares (bindings typed from the kind's schema; nothing else reaches outside);
intents are run events checked against the schema and `max`; staged mode stops before applying; the
apply stage is a deterministic run step after policy checks and an optional `safeOutput.apply` grant
(resource `<kind>:<target>`); results are recorded, so replay never applies again. Which applier
serves an output is resolved when the workflow loads (kind + target, `origin`'s remote by default): a
workflow whose outputs have no applier fails validation, not halfway through.

Bundled: the kinds `create-pull-request`, `create-issue`, `add-comment`, `push-branch`; the applier
`lem.outputs.github` (on the public SDK only). Tests: a TypeScript test applier (an in-memory forge)
passes the same suite, so GitLab or Jira is an extension, not a change to lem.

#### Implementation design (T405, worked out before building)

- **SDK** (`Lem.Sdk/SafeOutputs.fs`, TypeScript mirror): `safe-output-kind` (data: description, intent and
  result JSON Schemas, checked with `JsonSchemaLite`); `safe-output-applier` (code, privileged; runs in an
  `IOutputEnv` = extension env + the host's shell, like `ICopyEnv`): `Kinds`, `Targets` (globs over
  `host/owner/repo`), `Validate`, `Preview`, `Apply {kind, intent, target, key, workspace}`.
- **IR**: top-level `outputs: {<kind>: true | {max (1), target?, staged?, approval?}}`;
  `Catalogs.OutputKind` checks kinds at load; a non-agent node's `output` is a plain error.
- **Run start**: a step `outputs/resolve` records each output's target (`target`, else `origin`'s remote
  normalized to `host/owner/repo`) and applier; no applier fails the run before any node runs.
- **Agents**: workflow agent invocations carry the workflow run (`Invocation.Workflow`); the session's
  hands get `Outputs` (declared kinds) and `Emit`, and the kernel `lem.outputs.<camelKind>(intent)` (typed
  from the intent schema). `Emit` checks the intent and records it as a step of the workflow run,
  `outputs/<kind>/<n>` (kind `intent`): `max` is enforced by the slots (a start of a taken slot is
  refused), an identical intent answers with its slot.
- **Apply stage** (after the graph): `outputs/collect` records the intents; per intent `/validate`,
  `/preview` (staged mode stops there), an approval gate when `approval` (the wait-gate mechanism with the
  `safeOutput.apply` action on `<kind>/<target>`: `Gates.outcome` takes the action from the gate), then
  `/apply` keyed `<run>/outputs/<kind>/<n>`; results are evidence of the run's end; replay never applies.
- **Bundled**: `lem.outputs` (the four kinds) and `lem.outputs.github` (the applier, through `gh` and git
  plumbing with a temporary index, so the person's checkout is untouched; idempotent by head branch for
  pull requests and by a `<!-- lem-output: key -->` marker for issues and comments).
- **Tests**: an applier conformance suite (validate, preview, apply idempotent by key) run against a
  TypeScript in-memory forge on bun and the GitHub applier over a fake `gh` (a wrapped shell) and a
  local bare remote; a host end-to-end with a test applier (staged, approval, max, replay).

No generic outputs: there is no bundled `webhook` or `http-request` kind that posts to a configured URL.
Every system gets a kind with a schema and an applier that validates it, so what a workflow can do
outside stays as narrow as its declared kinds.

### The other points

| Type | Task | What a contribution adds |
|---|---|---|
| `goal-check` | T214 | A goal's `Check.Ext`: runs against the workspace, answers pass/fail with evidence |
| `workflow-node` | T304 | `Node.Ext`: a node kind with its settings' schema, input and output schemas, run as a run step or a child run |
| `workflow-format` | T304, T305 | A file format compiled to the IR; Markdown (`.lem/workflows/*.md`) is the bundled one |
| `workflow` | T305, T406 | Workflows extensions ship (the bundled templates are ones) |
| `workflow-wait` | T306a | `Wait.Event`: a wait an extension answers (approval and timer are the core's) |
| `trigger` | T404 (after the ledger) | A trigger; its payload is untrusted data |


## T205a: what goals need from snapshots

- envd already takes, diffs, patches and restores snapshots in a shadow git repository
  (`src/Lem.Envd/Snapshots.fs`, `snapshot/*`), and CodeAct snapshotted the workspace before each step
  for crash recovery (`codeact.journal.snapshots`, on by default).
- T205a adds a snapshot after every action but `read`: each receipt keeps the files its action changed
  (`Receipt.Changed`) and ends with a line the model reads; excluded files are neither named nor
  counted; a call's `snapshot` in the step journal is the workspace before it. codeact.md "Changed
  files".
- Goals (T214) build on the same `Snapshots` capability: an iteration's checkpoint is a snapshot, and
  "empty diff" is two equal trees (`SnapshotRef.Tree`).
- Done in T205b: `lem.diff` for the model, retention (generations in the shadow repository), two-phase undo.

## Done when

Each task's row in `tasks.md`; the effort is done when the `fix-ci` template runs end to end with a
scripted model in the host's e2e tests (start, agent and goal nodes, an approval wait across a restart,
a staged PR output), and a person has run a real workflow with lem on lem.
