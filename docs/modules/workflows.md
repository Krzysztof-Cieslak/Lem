# Workflows (`Lem.Workflows`, `Lem.Host` HostWorkflows)

Spec: §8.3, §8.4 (with §8.1, §8.2, §7). Task: T304a. Plans: [t304-workflows.md](../plans/t304-workflows.md),
[workflows-and-goals.md](../plans/workflows-and-goals.md).

A workflow is a graph of nodes (commands, agents, goals) with inputs, a budget and a result. Every
authoring form compiles to one IR, JSON, which a run of kind `workflow` executes.

## Code map

| What | Where |
|---|---|
| `Workflow`, `Node`, `NodeKind`, `InputSpec`, `Plan`, `Catalogs` | `src/Lem.Workflows/Model.fs` |
| Expressions: `Expr.parse`, `eval`, `template`, `render`, `interpolate`, `condition` | `src/Lem.Workflows/Expr.fs` |
| `Ir.parse` (JSON → `Workflow`), `Ir.inputs` (inputs checked, defaults) | `src/Lem.Workflows/Ir.fs` |
| `Validate.workflow` / `json`: graph, expressions, typed edges, waves | `src/Lem.Workflows/Validate.fs` |
| The run program, `HostWorkflows.check`, `start` | `src/Lem.Host/HostWorkflows.fs` |
| `workflow/start`, `workflow/validate`, `lem workflow run|validate` | `ClientProtocol.fs`, `ClientServer.fs`, `Headless.fs`, `src/Lem.Cli` |

## The IR

```json
{
  "name": "fix-ci",
  "description": "Fix a failing CI run",
  "inputs": { "run_id": "string", "strict": { "type": "boolean", "default": false, "description": "…" } },
  "budget": { "usd": 15, "wallSeconds": 7200 },
  "instructions": "Keep changes minimal. Never weaken or delete tests.",
  "nodes": {
    "logs":   { "run": "gh run view ${{ inputs.run_id }} --log-failed" },
    "fix":    { "goal": { "objective": "CI passes", "verify": [{ "kind": "command", "name": "test", "run": "dotnet test" }],
                          "protect": ["tests/**"] }, "needs": "logs", "budget": { "usd": 5 } },
    "review": { "agent": "reviewer", "input": { "diff": "${{ fix.diff }}", "intent": "fix CI" } },
    "again":  { "agent": "implementer", "input": "Address: ${{ review.summary }}", "context": { "resume": "review" },
                "when": "review.verdict != 'approve'", "retry": 1 }
  },
  "result": { "verdict": "${{ review.verdict }}" }
}
```

- **Inputs**: a type name (`string`, `number`, `integer`, `boolean`, `object`, `array`, `any`) or
  `{type, description, default}`; an input without a default is required. `Ir.inputs` checks given
  inputs and fills defaults.
- **Nodes** are keyed by id (letters, digits, `_`, `-`; not `inputs`), in the order written. The key
  naming the kind decides it:

| Kind | Settings | Its value |
|---|---|---|
| `run` | a command line (templates), run in the workspace; exit code not 0 fails it | `{exitCode, output, stderr, stdout}` (tails) |
| `agent` | `agent`, `input` (templates; a string is a `TaskRequest`'s task), `context`: `fresh` or `{resume: <agent node>}`, `output` (a type: below) | the agent's typed output (`TaskResult` for most built-ins), or the `output` type's |
| `goal` | a goal (docs/modules/goals.md; templates in its strings) | `{checkpoint, diff, iterations}` (`diff`: what the goal changed) |
| `fanOut` | `items` (an expression giving a list), a body (`node`, or `nodes` and `result`), `concurrency` (4), `maxItems` (50), `join` (`all`, `any`, `{atLeast: n}`) | the items' results in item order (`{error}` for a failed item, `null` for a skipped one) |
| `loop` | a body, `until` (an expression), `max` (3) | the last iteration's result |
| `wait` | `{approval: <question>, timeout?: <seconds>}` (templates in the question), `{seconds: n}` or `{until: <instant>}` (T306a) | an approval's `{approved, timedOut, reason?, grant?}`, a timer's `{until}` |
| `sub` | `workflow` (an inline IR; by name with T305), `inputs` (templates) | the workflow's result |
| `script` | `{language: "typescript", code, input?}` (`code`: the body of `async (input) => {...}`; `input`: its input's JSON Schema), the node's `input` (templates), `output` (a type, as an agent's) (T407c) | what the code returns, checked against `output` |

  Common: `title`, `needs` (an id or a list), `when` (an expression, bare or as `${{ }}`), `budget`
  (carved for agents and goals), `retry` (0-10 more attempts), `continueOnError` (the value is then
  `{error}`), `env` (below). The workflow's `instructions` join a `TaskRequest`'s `context` and every
  goal's notes.
- **Environments** (T304f): `env: "<name>"` runs a node in an environment made from the spec of that name
  in host or (trusted) project config (`environments`, docs/modules/environments.md): its commands, its
  agents' sessions and its goals work there, and a fan-out's or loop's body nodes too. A spec without a
  workspace path works on the project's directory (its own variables, sandbox, network, provider), one
  with a path on that directory, whose changes stay there. The environment is made (or found again) by a
  step `<node>/env`, so replay finds it, and is kept, as configured environments are. With `isolation`,
  the copy's environment is laid over the named spec instead of the workspace's: changes come back as an
  isolated node's do. Unknown names are problems when the run starts (`Catalogs.EnvExists`; before, at
  load, any name passes, as copy providers do).
- **Result**: `result` (templates) is the run's output; without it, every node's value by id.
- **Types** (T304e): `types: {Name: <JSON Schema>}` declares types (the subset extension nodes use:
  `type`, `properties`, `required`, `additionalProperties: false`, `items`, `enum`; `JsonSchemaLite`, now
  in `Lem.Contracts`), and an agent node's `output` asks the agent for one: a declared type's name, or a
  JSON Schema inline (its `title` names it). Paths into the node's value are checked against it at load
  (`classify.kind == 'flaky'`), names resolve in bodies too, and an unknown name is a problem. The
  invocation carries the type (`outputType: {name, schema}`): the agent is told it (its rendered schema)
  instead of its own output type, its output is checked against the schema, and an output that does not
  fit is told why and asked again (`Invocation.Retries`).
- **Bodies** (`fanOut`, `loop`): a body is a small graph run the same way as the workflow (waves, skips,
  retries). It sees the workflow's inputs and nodes (reading one makes the fan-out or loop depend on
  it), its own nodes, and `item` and `index` (from 0) in a fan-out, `iteration` (from 1) and `previous`
  (the last iteration's result, `null` first) in a loop; `until` also sees `result`. Its result is
  `result` (templates), else its only node's value, else every node's value by id. Body nodes cannot be
  named `inputs`, `item`, `index`, `iteration`, `previous`, `result`, `isolate`, `patch`, `merge`,
  `cleanup` or `resolve`; `node` gives the body one node
  named `body`.
- **Script nodes** (T407c): code as a node, its value what the code returns. TypeScript is inline:

  ```json
  "count": { "script": { "language": "typescript", "code": "return input.split('\n').length",
                         "input": { "type": "string" } },
             "input": "${{ logs.stdout }}", "output": { "type": "integer" } }
  ```

  `code` is the body of `async (input) => {...}`; `script.input` is the JSON Schema of its input, the
  node's `input` (templates) the value, `output` the value's type (a declared type's name, or a schema),
  so `${{ count }}` is an integer to the nodes that read it. It runs in the deterministic workflow worker
  (no clock, randomness, network or workspace writes) and its value is journaled: replay answers it from
  the log and runs no code. Each script node gets a kernel of its own (nodes of one wave run side by
  side), and its code a **time limit**: the node's `budget.wallSeconds`, else a minute
  (`HostWorkflows.scriptTimeoutMs`); code that runs longer fails the node. Script nodes take no
  `isolation` or `context`.
- **Script nodes in other languages** (T407da): `{"script": {"language": "fsharp", "code": "parse",
  "input"?: {...}, "source": {"path": "/w/build.fsx", "digest": "sha256:<hex>"}}}`: `code` names the
  function (the step id) the script at `source.path` defines, `source.digest` is the SHA-256 of its
  text. A workflow format serves the language with its **script runtime** (`WorkflowFormatter.Runtime`:
  `Open {run, source}` → a session handle, `Call session {node, input}`, `Close session`, in the
  format's environment; native formats only). The host (`ScriptSessions`) opens one session per run and
  script (path and digest) on the first new step that needs it (nodes of one wave wait for the same one),
  keeps it for the run, and closes it when the run's drive ends (it completed, failed, was cancelled or
  suspended: a later drive opens it again) or the host stops. Each call is the node's `script` step, so
  its value is journaled and replay reads it and opens no session. Input and output are typed as
  TypeScript script nodes'; the call is bounded by the same time limit. A language no runtime serves is a
  problem at load (`no runtime serves <language> script nodes`; `Catalogs.ScriptLanguage`).
- **Refused at load, naming the task**: `decide` (T402), `on`/`triggers` (T404); `output` on a node that is not an agent or a script node is a problem (safe outputs are the workflow's `outputs`).

## Extension points (T304c)

Extensions add node kinds and file formats, in F# (`Lem.Sdk.WorkflowNodes`, `WorkflowFormats`) or
TypeScript (`WorkflowNodes`, `WorkflowFormats` in `@lem/sdk`); both are code contributions.

- **`workflow-node`**: `{node: "<id>" | "<extension>/<id>", settings: {...}}` in a
  workflow. The kind declares its `settings` and `output` as JSON Schema (a subset: `type`,
  `properties`, `required`, `additionalProperties: false`, `items`, `enum`; `JsonSchemaLite`). At load,
  settings are checked against it (a string with `${{ }}` is checked when it runs) and paths into the
  node's value against its output (typed edges). It runs as a durable step of kind `node`: `Run {run,
  node, workspace, settings}` (templates filled in; `workspace` is the place's, an isolated node's copy)
  in the extension's environment gives `{value}` or `{error}` (retry and `continueOnError` apply). Its
  value is canonicalized.
- **`workflow-format`** (privileged since T407: a format may run what a file says): `{description,
  extensions: [".lines"]}` and `Compile {path, text}` giving `{workflow}` (the IR; an array for several)
  or `{problems}` (none: not a workflow). It compiles in a format environment (`IFormatEnv`: its
  extension's environment and the host's files and shell). The catalog reads files whose name ends with
  one of a format's extensions with it (`.json` is built in); `lem workflow run|validate <file>` too.
  Problems show as the catalog's issues.

## Markdown workflows (T305b)

`.md` files in the workflow folders are workflows, read by the bundled `lem.workflow.markdown`
(`extensions/Lem.Ext.WorkflowMarkdown`, a `workflow-format`):

~~~markdown
---
description: Fix a failing CI run
command: true
inputs:
  run_id: string
result: ${{ review.summary }}
---
# Fix CI

Keep changes minimal. Never weaken or delete tests.

## logs — Read the failing logs

```sh
gh run view ${{ inputs.run_id }} --log-failed
```

## fix
goal:
  verify: [{ kind: command, name: test, run: dotnet test }]
isolation: lane

Make CI pass. The failure: ${{ logs.output }}

## review
agent: reviewer

Review the change: ${{ fix.diff }}
~~~

- The **frontmatter** holds the IR's top-level members (`description`, `command`, `inputs`, `budget`,
  `result`, …); `name` defaults to the file's name.
- The text before the first `##` heading is the workflow's **instructions** (a leading `# Title` is not).
- Each **`## <id>` section** (optionally `— title`) is a node: its members as `key: value` lines at its
  start or a ```yaml fence; a ```sh (`bash`, `shell`) fence is a `run` node's command; its **text** is an
  agent node's `input` (a task) or a goal node's `objective`, and otherwise notes for people.
- **`###` sections** inside a `fanOut` or `loop` section are its body's nodes.
- Nodes may also be given in the frontmatter (`nodes:`), and `types:` declares output types there, which a
  section's `output: <Name>` asks its agent for. Headings inside fences are text.
- Problems name the file's lines (`line 12: ...`). A file with neither frontmatter nor sections (a
  README beside the workflows) is not a workflow and no problem.

## F# workflows (T407)

`.fsx` scripts in the workflow folders are workflows, written with a typed computation expression and
read by the bundled `lem.workflow.fsharp` (`extensions/Lem.Ext.WorkflowFSharp`, a `workflow-format`):

```fsharp
// .lem/workflows/fix-ci.fsx
#load "lem.fsx"
open Lem.Workflows.FSharp

type Inputs = { [<Doc "The failing run">] RunId: Expr<string>; [<Default false>] Strict: Expr<bool> }

let fixCi =
    workflow "fix-ci" {
        do! description "Fix a failing CI run"
        do! command
        let! inputs = inputs<Inputs> ()
        let! logs = run "logs" $"gh run view {inputs.RunId} --log-failed"
        let! fix = goal "fix" $"CI passes: {logs.Output}" [ Check.command "test" "dotnet test" ] |> isolated "lane"
        let! review = agent<Review> "review" "reviewer" {| diff = fix.Diff; intent = "fix CI" |}
        let! _ = run "report" $"echo {review.Verdict}" |> whenever (review.Verdict <>. lit "approve" ||. Expr.truthy inputs.Strict)
        return {| verdict = review.Verdict |}
    }
```

- **The library** is `src/Lem.Workflows.FSharp` (FSharp.Core and System only). lem carries its source
  (`Library.fs`, generated) and writes it beside the scripts as **`lem.fsx`** (again when lem's differs);
  scripts `#load "lem.fsx"`, so editors check them against the same types.
- **Typed views.** `let!` binds a node's value as an F# value: `RunValue`, `GoalValue`, an agent's
  output (`TaskResult`, `Review`, `Plan`, or a record of `Expr<_>`), an extension node's or a sub's
  (`node<'Out>`, `sub<'Out>`; `AnyValue` when untyped), inputs from a record of `Expr<_>`
  (`inputs<'V> ()`, `[<Default>]`, `[<Doc>]`). Fields are expressions: in an interpolated string, an
  input or a setting they write `${{ path }}` (fields in camelCase), which is also the edge. Conditions:
  `==.`, `<>.`, `<.`, `>.`, `<=.`, `>=.`, `&&.`, `||.`, `Expr.not`, `Expr.truthy`, `lit`.
- **Typed agent outputs** (T304e): `agent<'Out>` with your own record of `Expr<_>` asks the agent for
  it (its JSON Schema, derived from the record, is the node's `output`); the agents' own types
  (`TaskResult`, `Review`, `Plan`) ask for nothing.
- **Environments**: `inEnvironment "box"` (T304f).
- **Nodes**: `run`, `step` (an F# function, below), `agent<'Out>`, `goal` (with `Check.command`, `protect`), `node<'Out>`, `sub<'Out>`,
  `fanOut` (a body per item of an `Expr<'Item list>`, typed item and index; its value a list),
  `loop` (iteration, previous, `until` over the result); body nodes in `steps { }`. Modifiers:
  `titled`, `needs`, `whenever`, `retry`, `continueOnError`, `costing`, `isolated`, `isolatedWith`,
  `resuming`. Settings: `do! description`, `do! command`, `do! budget`, `do! instructions`.
- **Running scripts.** lem is Native AOT and carries no F# compiler: the format runs
  `dotnet fsi --quiet <script>` of the pinned .NET SDK (T407b, below) with `LEM_WORKFLOWS_EXPORT=1`, and
  the library prints `LEM-WORKFLOW <IR>` for each workflow defined. A script may define several
  workflows; one that defines none (shared types other scripts load) is not a workflow; compile errors
  are the catalog's issues with their lines (`line 4: FS0039: …`). The IR is cached by the script's
  path and text within a host (an edit compiles again; a file it `#load`s does not invalidate it).
- **The .NET SDK (T407b).** `lem.workflow.fsharp` contributes a component, `dotnet-sdk` 11.0.100: a
  `system` method first (`dotnet --version` on the host's `PATH` in `~11.0.100`: used as it is,
  nothing installed, no grant), then .NET's archive for the target from its release index
  (`release-metadata/11.0/releases.json`, `releases[*].sdks[version=…].files[rid=…]`, a zip on
  Windows and a tar.gz elsewhere, SHA-512 from the index). The format asks for it with
  `FormatEnv.require` (`IFormatEnv.Require`): the host plans it from the definitions in effect and
  installs it with its installer, held by the format's extension (`extension:lem.workflow.fsharp`).
  Nobody is asked while a catalog compiles: a first install not allowed beforehand is refused, and the
  script's catalog issue says how to allow it (`lem grants allow component.install dotnet-sdk@*`); the
  next read installs it. Scripts then run with the SDK's `dotnet` and its variables (no telemetry,
  no first-run banner).
- **What runs** is the IR, and the script's F# functions bound with `step` (T407d).
- **F# functions as nodes (T407d).** `step "parse" logs.Stdout (fun (text: string) -> ...)` binds a
  function as a node: its input is a value as an agent's is (references, literals, records of them),
  given to the function as its parameter's type once filled in; its value is the function's result,
  seen as `Expr<'Out>` (`Expr.field "name"`, `Expr.item 0`). Types are strings, numbers, booleans,
  options (`null` is `None`, a missing field too), lists, arrays, records (fields in camelCase) and
  `JsonValue`; their JSON Schemas are the node's `script.input` and `output`. It compiles to a script
  node `{"language": "fsharp", "code": "<step id>"}`; the format adds `source` (the script's path and
  digest) to each. Its runtime (`WorkflowFSharp.runtime`, T407da's `WorkflowScriptRuntime`) opens a
  session per run by starting `dotnet fsi --quiet --nologo --load:<script>` in the script's folder and
  giving it `Lem.Workflows.FSharp.Serve.run ();;`: the script's top level runs again (defining its
  workflows registers their functions by id), the library prints `LEM-READY`, then answers one request
  per line (`{"id", "node", "input"}`) with `LEM-STEP {"id", "value" | "error"}`; what the functions
  print goes to standard error, and lines that are not answers are kept to say why a process ended.
  Calls of a session are one at a time; a call cut short (the node's time limit) kills the process,
  and the next call starts it again. Each value is the node's journaled `script` step, so replay
  starts nothing. Before opening and before each call the runtime checks the script's digest: an
  edited script fails the run's next new step (`<path> changed since the run started`). Two steps
  with one id in a script are an error when called; a function that throws fails its node with the
  exception's message.

## Wait gates (T306a)

- **`wait: {approval: "Ship ${{ inputs.what }}?", timeout?: 3600}`** asks people: a grant request of
  `workflow.approval` on `<workflow>/<node>` (the run in its context, `Once` only), shown with the
  other pending requests (the TUI's cards, `lem workflow run`'s prompts, `grants/pending`) and answered
  there, or with **`run/answer {run, gate?, approve, reason?}`** (owner; `gate` names the node when more
  than one is open). Its value: `{approved, timedOut, reason?, grant?}` — a denial is a value, so
  `when: approve.approved` branches on it; the reason says who denied it. A `timeout` withdraws the
  request when it passes (`timedOut: true`). A request cancelled another way fails the node.
- **`wait: {seconds: n}`** (1 s to a year) or **`{until: <RFC 3339 instant>}`**: a timer; its value
  `{until}`.
- **Durable.** The gate is recorded first (`<node>/gate`: its question, its request's key
  `workflow/<run>/<node>`, its deadline from the clock when first met), then the node's step waits
  (`WaitStep`, the reason `approval: …` or `timer`, shown in run views). Waiting steps are not in doubt
  after a restart: when the host starts, `Gates.resume` waits again at each gate that was waiting (asking
  again with the same key gets the same request, or its answer) and ends the step when it opens
  (`ResumeStep`, `EndStep`); the program waits for the step in the log. Without a restart the node's own
  work does the same.
- In F#: `approval "ok" "Ship?" (Some 3600)`, `timer "pause" 60`, `timerUntil "at" "…Z"`; in Markdown, a
  section with `wait:` members.

## Safe outputs (T405)

Workflow agents get no direct write access to systems outside (spec §8.5). A workflow declares the
outputs its agents may ask for; they are applied after its graph, by an applier, with checks first:

```json
"outputs": {
  "create-pull-request": { "max": 1, "approval": true },
  "add-comment": true,
  "create-issue": { "target": "github.com/acme/app", "staged": true }
}
```

- **Kinds** (`safe-output-kind`, data): an intent schema and a result schema, provider-neutral. Bundled:
  `lem.outputs` (`create-pull-request`, `create-issue`, `add-comment`, `push-branch`). An unknown kind is a
  load problem.
- **Appliers** (`safe-output-applier`, code, privileged: the binary, host config or policy): the kinds
  they handle, the targets they serve (globs over `host/owner/repo`), and `validate` (problems),
  `preview` (Markdown) and `apply` (idempotent by key), running with the workspace's shell
  (`IOutputEnv`). Bundled: `lem.outputs.github` (`github.com/**`, through `gh` and git; see its README). A
  TypeScript in-memory forge passes the same conformance suite (tests/Lem.Extensions.Tests/SafeOutputs.fs),
  so another forge or tracker is an extension. There is no generic (webhook) kind.
- **Where they go** (`outputs/resolve`, recorded before any node runs): `target`, else the workspace's
  `origin` remote as `host/owner/repo`; the applier is the first that handles the kind and serves the
  target. None: the run fails at once.
- **Agents ask**: an agent node of such a workflow gets `lem.outputs.<kind>(intent)` (camelCase; typed by
  the intent schema; its session's allowed bindings gain `outputs.*`). The intent is checked against the
  schema and recorded in the workflow's run as a step `outputs/<kind>/<n>` (kind `intent`): `n` up to
  `max` (default 1), so the run keeps the limit, and the same intent again answers with its slot. Nothing
  outside changes then. Sessions journal the call (`Outputs.Emit`), so replay answers it.
- **After the graph**: `outputs/collect` records the intents; each is validated (`/validate`; any problem
  fails the run before anything is applied), previewed (`/preview`; `staged` stops there), approved by a
  person when `approval` (a `safeOutput.apply` request on `<kind>/<target>`, `Once`, a durable gate as wait
  gates are: `/approve`), and applied (`/apply`, key `<run>/outputs/<kind>/<n>`). A refusal is evidence
  (`not approved`), not a failure; an applier's error fails the run. Every output is evidence of the run's
  end (kind `safe-output`: status, target, preview or result); replay applies nothing.
- In F#: `do! outputs [ "create-pull-request", box true; "add-comment", box {| max = 3 |} ]`; in Markdown,
  `outputs:` in the frontmatter.

## TypeScript workflows (T403)

A workflow can be plain code: TypeScript run by the **deterministic workflow worker** (spec §8.4).

```ts
// .lem/workflows/fix-ci.ts
export const workflow = { name: "fix-ci", inputs: { runId: "string" }, budget: { usd: 15 } }

export default async (lem, inputs) => {
  const logs = await lem.run(`gh run view ${inputs.runId} --log-failed`)
  const kind = await lem.agent("explorer", { logs: logs.stdout }, { output: "FailureKind" })
  if (kind.kind === "flaky") return lem.run(`gh run rerun ${inputs.runId} --failed`)
  const [fix, review] = await lem.all([lem.goal({ objective: "CI passes", verify: ["dotnet test"] }), lem.agent("reviewer", {})])
  await lem.approval("Open the PR?")
}
```

- **The IR**: `script: {language: "typescript", code, path?}` instead of `nodes` (not both). The metadata
  (`name`, `description`, `inputs`, `budget`, `instructions`, `command`, `types`, `outputs`) is the IR's,
  so the catalog, `/workflow`, `lem workflow run|validate`, inputs, budgets and safe outputs work as for
  any workflow.
- **Files**: `.ts` files of the catalog (`TypeScriptFile.read`): `export const workflow = { ... }` is an
  object literal (no expressions: the catalog reads it without running the file), and `export default` the
  function the worker runs (`async (lem, inputs) => ...`).
- **The worker** (`WorkflowWorker`): the bun-ts kernel in its deterministic mode (kernel-protocol.md:
  no timers, `fetch`, `performance`, `crypto`; `Date.now()`, `new Date()`, `Math.random()` throw;
  `import()` rejects), started for the run in the workspace's environment with the workspace read-only
  and no network (`WorkflowWorker.overrides`). The code is one cell: a prelude (the `lem` API), the code
  with its `export`s removed, and the run; its value comes back through `done`.
- **Each `lem.*` call is a node of the run**: `run(command)`, `agent(name, input)`, `goal(spec)`,
  `workflow(name | IR, inputs)` (a sub workflow; one of the catalog by name is resolved once and recorded),
  `approval(question, {timeout})`, `timer(seconds)`, `until(instant)`, `node(kind, settings)`; options
  take the node members `title`, `budget`, `retry`, `continueOnError`, `isolation`, `env`, `output` and
  `id`. Each runs as a one-node graph (so isolation, environments, gates, agents' typed outputs and safe
  outputs behave as in the IR) under its id: `s1`, `s2`, … by call order, or the `id` given (two calls
  with one id fail). A failed node throws in the code (catch it, or the run fails with it); `lem.all` and
  `lem.race` are `Promise.all` and `race`.
- **Progress notes** (T304j): `lem.notify(text, {id?})` is a durable step of its own (`notify`, ids `n1`,
  `n2`, … so the other steps keep theirs; no `<id>/call` and no step depends on it) whose work sends the run
  `Note(None, text)` keyed by the step: a run driven again answers from the step, and work run again after
  a restart sends a duplicate, so the note is recorded once. The run keeps its latest note (`RunState.Note`,
  `run/list`'s `note`, the timeline), and the session the run acts for gets it as a passive `RunNoted`
  input (sessions.md). F# workflows and the IR have no note node.
- **The graph of what ran**: each call's step `<id>/call` records `{kind, after}`, `after` the steps that
  ended since the call before (sorted): calls side by side share them. T307 draws it; the full graph
  before a run starts is the builder's (below).
- **Durable, replayed**: a run driven again (a restart, a wait that ended) starts a fresh worker and runs
  the code from the top; finished steps answer from the log, which is why the code must be
  deterministic. `RunReplay.check` replays the same way (`Worker` in the replay services). Exceptions a
  step throws (a replay's divergence, a run that cannot go on) leave the worker as they are, not as
  errors the code could catch.
- **Model-written workflows**: `lem.workflow.run(code, inputs?)` in a session's cell runs TypeScript (the
  body of `async (lem, inputs) => { ... }`, or a file with `export const workflow`) as a workflow and
  waits for its end: `{ run, output }`. It needs the `workflow.run` grant (once or for the session, as
  the person answers); the run is a child of the session's run when the session is an agent's (its
  budget carved from the agent's), else a root run indexed with the session that started it (T304j:
  `RunEntry.Session`, so its notes reach that session and the TUI follows it); sessions journal the call
  (`Workflows.Run`). The cell waits for the end; what the workflow says meanwhile comes as notes.

## TypeScript builder workflows (T403b)

A `.ts` file whose `export function graph(w)` (or `export const graph`) describes nodes is a builder
workflow: its graph is known before it runs (the format's checks, typed edges, the runs panel's graph),
as the F# library's and Markdown's are.

```ts
export const workflow = { name: "fix-ci", inputs: { runId: "string" } }

export function graph(w) {
  const logs = w.run("logs", `gh run view ${w.inputs.runId} --log-failed`)
  const kind = w.agent("classify", "explorer", { logs: logs.output }, { output: "FailureKind" })
  w.run("rerun", `gh run rerun ${w.inputs.runId} --failed`, { when: kind.kind.eq("flaky") })
  const fix = w.goal("fix", { objective: "CI passes", verify: ["dotnet test"] }, { when: kind.kind.eq("real") })
  w.fanOut("notify", w.inputs.people, (b, person) => b.run("say", `echo ${person}`), { concurrency: 2 })
  return { iterations: fix.iterations }
}
```

- **Built in the worker** (`WorkflowWorker.buildCell`): when the catalog reads the file
  (`WorkflowTools.Worker`: tools made with a host have it, `HostWorkflows.withWorker`), `graph` runs once in
  the deterministic worker and gives the IR (the metadata, `nodes`, `result`), which is then checked like
  any workflow's. A builder that throws is a catalog issue. Without a worker the file is a problem
  (`TypeScriptFile.isBuilder`).
- **References**: `w.inputs`, a node's value (what `w.run` and the others return), `item` and `index`
  in a fan-out's body and `result` in a loop's `until` are references: in strings and JSON they are
  templates (`${{ logs.output }}`), and `.eq`, `.ne`, `.lt`, `.le`, `.gt`, `.ge`, `.and`, `.or`, `.not` make
  conditions (`(kind.kind == 'flaky')`) for `when` and `until`.
- **Nodes**: `run`, `agent`, `goal`, `workflow` (a sub workflow), `approval`, `timer`, `until`, `node`
  (an extension's kind), `fanOut(id, items, (b, item, index) => ...)` and `loop(id, {max, until: (r) =>
  ...}, (b) => ...)` (bodies are builders; one node without a result is the body's `node`). Options:
  `title`, `needs` (nodes or ids), `when`, `budget`, `retry`, `continueOnError`, `isolation`, `env`,
  `context`, `output`; a fan-out's `concurrency`, `maxItems` and `join`.
- **Script nodes** (T407c): `w.script(id, input, fn, options?)` is a script node whose code calls `fn`
  with the input (`return (<fn's text>)(input);`); references in the input are templates, so
  `w.script("count", logs.stdout, (s) => s.split("\n").length, { output: { type: "integer" } })` counts a
  command's lines. `fn`'s text is copied into the workflow, so it must not close over outer variables
  (only its argument); a built-in (`[native code]`) is refused.

## Templates (T406, spec §8.6)

lem ships workflows in the catalog (`lem.workflow.templates`, Markdown workflows through the **`workflow`
contribution type**: an extension's workflow files, `{path, text}`, read by the format of their
extension). A host's or a trusted project's workflow of the same name replaces one: copy a template to
`.lem/workflows/` to adapt it.

| Template | Inputs | What it does |
|---|---|---|
| `ralph` | `task`, `check` | A goal: the task until `check` passes, each iteration fresh with a handoff (10 at most) |
| `implement-review-qa` | `task` | A loop (3 rounds at most): `implementer`, the diff (`git status --short; git diff`), `reviewer`, until it approves; then `qa` |
| `implement-parallel` | `task` | `planner`; a fan-out of `implementer`s over its steps, each in a worktree (`implementer` resolves conflicts); `reviewer` on the whole |
| `spec` | `name`, `request`, `check?` | `docs/specs/<name>/` requirements, design and tasks, each behind an approval gate; a goal implements them until `check` passes (the specs protected); `reviewer` |
| `fix-ci` | `run_id`, `check?` | `gh run view --log-failed`; `explorer` classifies it (`FailureKind`); flaky: `gh run rerun --failed`; real: a goal fixes it and an `implementer` proposes a pull request (`create-pull-request`, approved first) |

Catalog entries from extensions have the origin `extension <id>`; `WorkflowTools.Shipped` holds them.
Tests: the host suite checks every template validates against the built-in agents and runs
`implement-review-qa`, `ralph` and `spec` end to end with a scripted model; each template has `lem test`
files (`extensions/Lem.Ext.WorkflowTemplates/tests`, run by the host suite). `implement-review-qa` fails
when the reviewer has not approved after three rounds (its loop's `until` does not hold).

## Workflow tests: `lem test` (T408, spec §15)

`lem test [<file.test.json | directory>...] [--json]` runs workflow tests (default: `.lem/tests`), each in a
host of its own: a fresh workspace (a git repository with the project's `.lem` and the test's `files`), a
fresh data directory (the host's `workflows` and `agents`; installed components shared), and the test's
**fakes** instead of the work. Deterministic and offline: nothing needs a model, and nothing the test does
not fake runs (but sub workflows, fan-outs, loops, gates and script nodes, which are what is tested; a
script node is faked by id in `nodes` like any node).

```json
{
  "name": "fix-ci: a flaky failure is rerun",
  "workflow": "fix-ci",
  "inputs": { "run_id": "42" },
  "files": { "src/app.fs": "..." },
  "fakes": {
    "commands": { "gh run view 42 --log-failed": { "stdout": "connection reset" }, "gh run rerun 42 *": {} },
    "agents": { "explorer": { "kind": "flaky", "reason": "the network" },
                "reviewer": [ { "verdict": "changes" }, { "verdict": "approve" } ] },
    "goals": { "iterations": 1, "diff": "", "checkpoint": null },
    "nodes": { "fix": { "error": "stuck" } }
  },
  "approve": true,
  "expect": { "status": "complete", "result": { "kind": "flaky" }, "ran": ["rerun"], "skipped": ["fix"],
              "notRan": [], "approvals": 0 }
}
```

- A file holds one test or a list. `workflow` is a name of the catalog (the project's, the host's, the
  templates) or an IR.
- **Fakes** (`HostOptions.WorkflowFake`, `WorkflowTesting.fakes`): a node's value instead of its work,
  recorded as its step, so the run replays. By node path (`rounds/2/review`) or id first (`nodes`: any
  kind; `{"error": "..."}` fails it); then commands by glob (`*` any text; `{stdout, stderr, exitCode}`,
  an exit code other than 0 fails the node), agents by name (one answer for every call, or a list in
  order), and every goal (`goals`). A command, agent, goal or extension node without a fake fails with
  what to add (`realCommands: true` runs commands for real). Under fakes, safe outputs are neither
  resolved nor applied.
- **Approvals** are approved, or refused with `"approve": false`.
- **Expectations**: `status` (`RunTimeline.status`), `failure` (text the reason holds), `result` (the
  members it holds, recursively), `ran` / `skipped` / `notRan` (a node's id or path; a step ending in
  `/<name>` counts), `approvals` (how many were asked). A failure the test does not expect is reported
  with its reason.
- Output: `✓`/`✗` per test with what did not hold, then `n passed, m failed`; exit code 1 when one
  failed; `--json` for CI.
- **Agents' fakes are checked** (T408b): against the node's declared `output` type, else the agent's
  own output type (`TaskResult`, `Review`, …): a fake that does not fit fails its node, saying why.
- **Safe outputs from fakes** (T408b): an agent's fake may ask for outputs, `"$outputs": [{"kind":
  "create-pull-request", "intent": {...}}]`: the kind must be one the workflow declares and the intent fit
  the kind's schema; they are recorded as the agent's are (steps of kind `intent`), never applied.
  `expect.outputs` checks them by kind: a count, or a list of what each holds; more than the workflow's
  `max` fails the test.
- **Agent tests** (T408b): `{"agent": "implementer", "input": {...}, "files": {...}, "model": ["<cell>",
  {"text": "..."}], "outputs": {...}, "expect": {...}}` runs the agent itself (the one node of a workflow,
  not faked) on a **scripted model** (`ScriptedModel`: the Claude API's Messages stream, each request the
  next reply; no key leaves) in the test's workspace: its cells run in the kernel for real.
  `expect.output` (what its output holds), `expect.files` (`{path: text | null}`, the workspace after),
  `expect.outputs` (its `lem.outputs` intents when the test declares `outputs`).
- The templates' tests are `extensions/Lem.Ext.WorkflowTemplates/tests/*.test.json` (`fix-ci` proposes its
  pull request through `$outputs`); the host suite runs them.

## Expressions

`${{ … }}` in any string of a node's settings or the result, and `when`: paths from `inputs` or a
node's id (`logs.output`, `review.findings[0].file`, `x["odd-name"]`), string (`'…'`, `"…"`), number,
`true`, `false` and `null` literals, `== != < <= > >=`, `&& || !` and parentheses. A path that leads
nowhere is `null`; `false`, `null`, `0` and `""` are false. A string that is one `${{ }}` is that value
(any JSON); with text around it the result is a string (strings as they are, `null` as nothing, other
values as JSON). No functions and no side effects: evaluation is deterministic, so replay agrees.

## Validation (load time)

`Validate.workflow` reports every problem with where it is (`nodes.review.input: …`):

- the IR's shape (above), unknown nodes in `needs`, unknown names in expressions, inputs not declared;
- **edges** are `needs` plus every node an expression reads (and a resumed node): a node cannot read
  itself, and **cycles** are reported with their nodes;
- **typed edges**: every path into a node's value is checked against its schema: the kinds' fixed
  shapes, an agent's output type from the catalog (e.g. `review.kind` → `Review has no field kind (its
  fields: verdict, summary, findings)`), and `{error}` for `continueOnError` nodes; paths into an input
  against its declared type;
- agents exist; a goal node's goal reads and passes `Goal.validate`;
- a script node's input fits its input type (`script.input`): a literal one's value, and the type of what
  one whole template (`${{ logs.exitCode }}`) reads where it is known (an integer passes for a number);
  other templates are checked when it runs. Paths into its value are checked against its `output` type
  (T407c).

A valid workflow has a `Plan`: each node's dependencies, and **waves**: a node's wave is one more than
its latest dependency's, nodes in a wave in the order written.

## The executor (runs of kind `workflow`)

The run's input is `{inputs, workflow}` (`HostWorkflows.input`); its budget the workflow's. The
program validates again, then runs the waves in order, a wave's nodes at once (`Eff.all`):

| Step id | Kind | What |
|---|---|---|
| `<node>` | `run` | the command; output its value |
| `<node>` | `agent` (a child run of kind `agent`, `agent-<run>-<node>`) | the agent's work in a fresh (or resumed) session |
| `<node>/before`, `<node>`, `<node>/diff` | `checkpoint`, `goal` (a child run `goal-<run>-<node>`), `diff` | a snapshot, the goal, and the patch since the snapshot |
| `<node>` | `skip` | `{skipped: reason}`: `when` was false, or a dependency was skipped |
| `<node>/retry/<k>` | as above | attempt `k` after a failure (child runs `…-<k>`) |
| `<node>`, then `<node>/<index>/<body node>` | `fanOut`, then the body's kinds | the fan-out's step does its items' work: each item's body runs under its prefix, at most `concurrency` at once; the join decides its end |
| `<node>`, then `<node>/<iteration>/<body node>` | `loop`, then the body's kinds | iterations until `until` holds; reaching `max` fails it |
| `<node>` | `sub` (a child run of kind `workflow`, `workflow-<run>-<node>`) | the workflow, its inputs checked, its budget carved |
| `<node>` | `script` | the code's value: its input checked against its type, the code run (`WorkflowServices.Script`), the value checked against `output` before it is recorded; the cell bounded by `budget.wallSeconds` or a minute (T407c) |

- A node whose dependency was skipped is skipped; one whose dependency failed with
  `continueOnError` runs. A failure (after retries) without `continueOnError` fails the workflow
  (`<node> failed: <reason>`) once its wave ends; no later wave runs.
- The end is `Complete(result, evidence)`: the result canonicalized (the event store keeps JSON
  canonical, and replay compares it), and one `node` evidence per node (`fix: done`,
  `never: skipped: when: …`).
- **Isolation** (`isolation: "<provider>"`, or `{ provider, settings, resolver, merge: "apply" | "none" }`;
  T304d): the node's work (each item's, on a fan-out) happens in its own **copy of the workspace**, made
  by a **workspace-copy provider** (`workspace-copy`, an extension point in F# and TypeScript:
  `Lem.Sdk.WorkspaceCopies`, `WorkspaceCopies` in `@lem/sdk`). A provider:
  - **prepares** a copy from the enclosing workspace (`CopySource`: key, run, workspace directory, the
    workflow's `settings`): a local `directory`, and/or `environment` spec members laid over the
    workspace's spec (a sandbox driver, a network policy, another provider: a remote machine), and
    `state` it wants back. The host makes an environment of it, so commands, agents' sessions (and
    the agents they invoke), and goals' workers and checks all work in the copy;
  - **collects** what the work changed, in its own terms (`changes`: a patch, a branch, a file list),
    with the `files` and a summary;
  - **merges** them into a workspace its own way: `applied`, or a `conflict` with a message, the files
    and what to tell a resolver;
  - **discards** the copy (`kept`: its changes did not come back, so it may keep it for people).

  The host keeps what holds whatever the provider: each call is a durable step (`<key>/isolate`
  (`{directory, environment, state}`), `/collect`, `/merge`, `/resolve`, `/cleanup`, the key being the
  node's step id or an item's `<node>/<index>`; bodies' nodes cannot take those names); merges happen
  in a **fixed order** (an isolated node's after its wave, in the order nodes are written; a fan-out's
  items' in item order before its join decides; a failed item's changes are dropped); a conflict fails
  the node (an item, in a fan-out) naming the files, or goes to the `resolver`, an agent run in the
  enclosing workspace (`<key>/resolve`); `merge: "none"` leaves the changes in the copy (a lane's branch
  to review) and keeps it.

  Providers are extensions' contributions; two are bundled (`extensions/`), and like any built-in they
  can be turned off in host config (`extensions.disabled`).

  **`worktree`** (the bundled `lem.copy.worktree`): a git worktree detached at a commit of the workspace's current
  state (uncommitted and untracked files included, made through an index of its own: the user's index
  and branch stay as they are) under the host's data directory (`worktrees/<run>/`); changes come back
  as a binary patch applied with `git apply` (`--check` first; a conflict keeps the worktree). Settings:
  `sandbox` (a driver: the copy's environment is confined) and `network` (a policy). It needs a git
  repository in a local directory. Extensions' providers are named `<id>` or `<extension>/<id>`; a node's
  `env` lays the copy's environment over that spec (T304f); copies on another machine are a provider's
  work there (T501, T509).

  **`lane`** (the bundled `lem.copy.lane`, T304g) makes each copy a lane (`lane new`, so `lane ls` shows them
  and the repository's lane notes travel with the work), commits its work on the lane's branch
  (`lem: <key>`), and brings it back by `land`:
  - **`patch`** (the default): the lane branches from a commit of the workspace's current state, made
    as the worktree provider makes it, so uncommitted and untracked work is in every lane, also when
    the workflow runs inside a lane (`lane new --dirty` reads the main checkout's state, not the current
    lane's); its changes come back with `git apply` into the workspace, dirty or not, main checkout or
    lane; the branch it ran from gets no commits.
  - **`lane`**: the lane branches from the workspace's branch, which must be clean and on a branch, and
    comes back with `lane merge` (rebased onto it, the branch fast-forwarded: the lanes' commits stay
    on it). When that branch is checked out in a lane, `lane merge` moves it without updating that
    checkout; the provider then brings the checkout's index and files from the old commit to the new
    one (`git read-tree -m -u`). A rebase that conflicts is aborted and the lane kept.

  Settings: `land`, `prefix` (lanes' names: `<prefix>-<key>-<hash>`, `lem` by default). A lane whose
  changes did not come back (a conflict, `merge: "none"`) is kept, its branch ready to review, push or
  merge by hand; the others are removed (`lane rm`). It needs `lane` installed and set up in the
  repository (`lane init`). It runs one lane operation at a time (`lane new` writes the
  repository's config, `lane ls` refreshes every lane's index): lanes are made and merged one by one,
  their work runs at once.

- **Nested steps**: a fan-out's or a loop's step does its body's steps inside its work, so they are its
  children in the step tree; done, it answers from the log; driven again before (a restart), its body's
  steps that ended answer from the log and only the rest run.
- **Resume by replay**: every node is a durable step, so a workflow driven again (a host restart, a
  resume) answers done nodes from the log and runs only the rest; a command cut short runs again as a
  new attempt of its step, and an agent or goal node waits for its child run, which recovers on its own
  (an agent run cut short by a restart prompts its session again once the session has recovered the
  cut turn: T213b). A goal node whose goal is stuck or blocked
  waits for the goal (resume the goal's run). `RunReplay.check (HostWorkflows.program …)` over a
  workflow's final state asks the same steps and ends the same way (the host tests check it).

## The catalog (T305a)

Workflows by name: the host's `<data>/workflows` and, in a trusted project, `.lem/workflows` (the
project's replaces the host's of the same name; two of one name in one place is an issue). Each file is
read by the format its extension names (`.json`, built in, or an extension's `workflow-format`:
`.md`, the bundled `lem.workflow.markdown`) into the IR; its `name` is its name in the catalog. Files that do not read
are listed as issues. The catalog is read afresh when asked (`HostWorkflows.load`), so a new file shows
without a restart.

- `workflow/list` (viewer): `{workflows: [{name, description?, inputs: [{name, type, description?,
  default?}], command, origin, path}], issues: [{path, message}]}`.
- A workflow can be given by **name** wherever it is given: `workflow/start` and `workflow/validate`
  (`workflow` a JSON string), `lem workflow run|validate <name>`, and `sub: {workflow: "<name>"}`.
- `sub`s by name are **inlined** when a run starts (`WorkflowCatalog.inlineSubs`, recursively; unknown
  names and cycles are problems), so a run's input holds all it runs and replays without the catalog.
- `command: true` (a top-level member) offers the workflow as a TUI command of its own, `/<name>`,
  unless a command of the TUI has that name.

## Starting workflows

- `workflow/start {key, workflow, inputs}` (collaborator; `workflow` is the IR or a catalog name) checks the workflow and its inputs and
  creates a root run (its id from the client's key: starting again with the key starts nothing new);
  `workflow/validate {workflow, inputs?}` (viewer) answers `{problems}`.
- `lem workflow run <file.json> [--input name=value]... [--json]` runs one headless (a model is needed
  only when the workflow has agents: agent and goal nodes, resolvers) (values are JSON,
  else text), putting its agents' grant requests to the person, printing each step's end and the
  result; exit 0 complete, 3 stuck, blocked or out of budget, 1 failed, 130 interrupted.
  `lem workflow validate <file.json>` checks one.
- In the TUI: `/workflow` (a picker of the catalog), `/workflow <name> key=value…`, and `/<name>` for
  workflows with `command: true`; a workflow picked without inputs written opens a form for them (one
  field per input, typed by the catalog's `type`, defaults filled in, checked as typed: T305c, tui.md);
  the run opens in the runs panel, its timeline and controls (T215; the graph is T307). Markdown workflows are T305b.

## Testing

- `tests/Lem.Workflows.Tests`: expressions and templates, parsing, waves, typed edges, graph problems,
  refused kinds, inputs, script nodes (their shape, typed input and value, mistakes).
- `tests/Lem.Host.Tests` (`workflows:`): commands, an agent reading a command's value and the
  instructions, a skipped branch, a goal and its diff, a failure continued, the result, replay; a failing
  node retried and failing the workflow; `workflow/start` twice with one key; `workflow/validate`; a
  host restart mid-workflow: done nodes stay done, the command cut short runs again; `lem workflow run`'s
  path (`Headless.workflow`); script nodes (T407c): a value counted from a command's output and read by
  the next node, replayed with services that run no code, a value of the wrong type (failing, or
  `{error}` with `continueOnError`), two in one wave, an interpolated input of the wrong type, the time
  limit, a builder's `w.script`, `Date.now()` refused; `lem test` faking one by id (read downstream), a
  fake of the wrong type, an unfaked one running.
- `tests/Lem.Cli.Tests`: `lem workflow` arguments.

## Left for later

| What | Task |
|---|---|
| Copies of the workspace on another machine (an SSH or cloud environment): a copy provider's work there | T501, T509 |
| Per-node environments, isolation (worktrees) | T304d |
| Markdown workflows, `/commands` | T305 |
| TypeScript workflows, `lem.workflow.run` | T403 |
| Safe outputs (`output` nodes) | T405 |
| Triggers | T404 |
