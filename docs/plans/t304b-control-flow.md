# T304b: workflow control flow

Spec §8.3 (`FanOut`, `Loop`, `Sub`). Part of [workflows-and-goals.md](workflows-and-goals.md); builds on
[t304-workflows.md](t304-workflows.md) (T304a).

The case that drives it: a planner decides the work splits into N tasks, and N coding agents run at once,
one per task. N is known only at run time.

## Decisions

1. **`fanOut`** runs a body once per item of a list computed at run time:

   ```json
   "impl": {
     "fanOut": {
       "items": "${{ plan.steps }}",
       "concurrency": 4,
       "join": "all",
       "node": { "agent": "implementer", "input": "Step ${{ index }}: ${{ item.description }}" }
     }
   }
   ```

   - `items`: an expression giving a list; at load, when it is a path, its type must be a list, and
     `item` is checked against the list's item type (typed edges reach into the body).
   - The body is one node (`node`) or a small graph (`nodes` and `result`), with `item` and `index` (from
     0) in scope besides the enclosing workflow's nodes and inputs (reading an outer node makes the
     fan-out depend on it).
   - `concurrency` (default 4) bounds how many items run at once; `maxItems` (default 50) refuses a list
     longer than that (a planner gone wrong must not start 500 agents).
   - `join`: `all` (default: every item must succeed), `any` (at least one), or `{atLeast: k}`.
   - The value is the list of the items' results (`{error}` for an item that failed, `null` for one
     skipped), in item order.
   - Each item's steps are `<node>/<index>/<body node>`, its child runs `agent-<run>-<node>-<index>-<body
     node>`: durable, so a restart resumes only the items that had not ended.
2. **`loop`** runs a body until `until` holds, at most `max` times (default 3): `iteration` (from 1) and
   `previous` (the last iteration's result, `null` first) are in scope in the body; `until` also sees
   `result` (this iteration's) and the body's nodes. The value is the last result; reaching `max` with
   `until` false fails the node (`continueOnError` keeps going). Steps `<node>/<iteration>/<body node>`.
3. **`sub`** runs a workflow as a child run of kind `workflow`: `{workflow: <IR>, inputs: {…}}` (inline;
   workflows by name come with T305's catalog). Its budget is carved from the parent's; its value is the
   child's result. Checked at load like any workflow.
4. **One executor for graphs**: the top level, a fan-out item's body and a loop iteration's body are
   graphs run the same way (waves, skips, retries), with a step-id prefix and a scope; validation is one
   function for graphs nested in graphs.
5. **Parallel coding agents need isolation** (T304d, next): without it, N agents in one working directory
   write over each other. Until T304d, fan-outs of agents that write are allowed but the docs say so.

## Tests

- `tests/Lem.Workflows.Tests`: fan-out, loop and sub parsing and validation (item types, outer reads as
  edges, nested names, join, limits).
- `tests/Lem.Host.Tests` (`workflows:`): a planner-like command produces N items, N agents run with
  `concurrency` 2, a join over their results, replayed; a loop until a command's output says done; a sub
  workflow; a fan-out item failing with `join: any`; a restart in the middle of a fan-out resumes only
  the unfinished items.
