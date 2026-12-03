# T304a: workflow IR and executor

Spec §8.3, §8.4 (with §8.1, §8.2, §7). Part of [workflows-and-goals.md](workflows-and-goals.md). T304 is split:
**T304a** (this: the IR, expressions, validation, the executor with `run`, `agent` and `goal` nodes, and
ways to start a workflow), T304b (control flow: `loop`, `fanOut`, `sub`), T304c (extension points:
`workflow-node`, `workflow-format`), T304d (per-node environments, isolation), T304e (custom output
types).

## Decisions

1. **The IR is JSON** (`src/Lem.Workflows`, pure): every authoring form compiles to it (Markdown in T305,
   TypeScript in T403, other formats through `workflow-format` in T304c), it is what `workflow/start`
   takes and what a run of kind `workflow` keeps as its input, and the frontmatter of a Markdown workflow
   is the same object. Node order is the order written.
2. **Nodes** are objects keyed by id (`[A-Za-z_][A-Za-z0-9_-]*`, not `inputs`); the key naming the
   kind (`run`, `agent`, `goal`) decides it. Common fields: `title`, `needs`, `when`, `budget`, `retry`
   (extra attempts), `continueOnError`. Kinds of later tasks (`wait`, `decide`, `script`, `sub`,
   `fanOut`, `loop`, `output`, `node`) are recognized and refused at load, naming the task.
3. **Values.** A node's value is what later nodes read: `run` → `{exitCode, stdout, stderr, output}`
   (`output`: both streams' tail); `agent` → the agent's typed output (`TaskResult` unless typed);
   `goal` → `{checkpoint, iterations, diff}`. A skipped node's value is `null`; a failed node with
   `continueOnError` has `{error}`.
4. **Expressions** (`${{ … }}` in any string of a node's settings, and `when`): paths from `inputs` or a
   node id (`logs.output`, `review.findings[0].file`), string, number, boolean and null literals, `==`
   `!=` `<` `<=` `>` `>=` `&&` `||` `!` and parentheses. A string that is one `${{ }}` is that value
   (any JSON); text around it makes a string (values rendered as JSON unless they are strings). No
   functions, no side effects: deterministic, so replay agrees.
5. **Edges** are `needs` plus every node an expression reads. Validation at load: unknown nodes,
   cycles, references to inputs not declared, and **typed edges**: a path into a node's value is checked
   against its schema (the kinds' fixed shapes; an agent's output type from the catalog), and a path
   into an input against its declared type.
6. **The executor** is the run program of kind `workflow` (`src/Lem.Host/HostWorkflows.fs`): it runs the
   nodes whose dependencies ended, in waves, the nodes of a wave at once (`Eff.all`). Each node is a
   durable step (`run`, and skips) or a step whose work is a child run (`agent`, `goal`, with the node's
   budget carved from the workflow's), so a workflow resumes by replay. `when` false, or a dependency
   skipped, skips a node; a failure fails the workflow unless `continueOnError`; `retry` runs a failed
   node again under a new step. The workflow's `instructions` are appended to agents' input context and
   goals' notes. The end is the evaluated `outputs`.
7. **Starting**: `workflow/start {key, workflow, inputs}` (client protocol; inputs checked against the
   declared types, defaults applied); `lem workflow run <file.json> [--input name=value]... [--json]` and
   `lem workflow validate <file.json>` (headless, following the run as `lem goal` does).

## Code map

| What | Where |
|---|---|
| IR, JSON, expressions, validation, waves | `src/Lem.Workflows` (`Model.fs`, `Expr.fs`, `Ir.fs`, `Validate.fs`) |
| The run program, `HostWorkflows.start` | `src/Lem.Host/HostWorkflows.fs` |
| `workflow/start`, `lem workflow` | `ClientProtocol.fs`, `ClientServer.fs`, `Headless.fs`, `src/Lem.Cli` |

## Tests

- `tests/Lem.Workflows.Tests`: parsing, every validation error, expressions and interpolation, waves.
- `tests/Lem.Host.Tests` (`workflows:`): a workflow with a command, an agent reading its output, a skipped
  branch and a goal, end to end with a scripted model, its outputs, replayed; a node that fails, with and
  without `continueOnError`; `workflow/start` twice with one key.
- `tests/Lem.Cli.Tests`: `lem workflow` arguments.

## Done when

The T304a row holds, the tests pass, docs/modules/workflows.md describes the IR and the executor, and
what is left is in T304b-e, T305, T306a, T403, T405.
