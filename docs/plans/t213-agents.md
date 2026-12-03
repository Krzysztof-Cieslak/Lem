# T213: agents

Spec §7 (with §6.6, §8.1, §9.1, §13). Agents are values: a definition (instructions, typed input and
output, capabilities, sandbox overrides, model, context policy, budget, checks) that a session invokes;
each invocation is a child session under a run of kind `agent`, with a budget carved from its parent.

## Decisions

1. **`src/Lem.Agents`** holds the pure part: `AgentDef` and its JSON, the frontmatter parser (a YAML
   subset: scalars, quoted strings, flow and block lists and maps), Markdown agents (`.lem/agents/*.md`),
   import from Claude Code (`.claude/agents/*.md`) and OpenCode (`.opencode/agent/*.md`), typed handoffs
   (named types with codecs: `TaskRequest`, `TaskResult`, `ReviewRequest`, `Review`, `QaRequest`, `QaReport`,
   `PlanRequest`, `Plan`, `ExploreRequest`, `Exploration`), capability attenuation, the five built-ins and
   the catalog (layers: built-in, host, extensions, imported, project; a later layer replaces an agent by
   name).
2. **Untyped agents** take a `string` (wrapped as `TaskRequest { task }`) and return `TaskResult`.
3. **Capabilities** are an open vocabulary of names (`fs.read`, `fs.write`, `shell`, `shell.test`, `repo`,
   `net`, `llm`, `agents`, `jobs`, `history`, `ledger.read`): attenuation maps them to the binding groups the
   child's kernel declares (types: a binding that is not declared cannot be called) and to sandbox
   overrides (no `fs.write`: a read-only workspace; no `net`: no network), and intersects them with the
   caller's, so an agent never gets more than the session that invokes it.
4. **Child sessions.** The run's program (kind `agent`) starts the child session with the agent's
   overrides (`codeact.bindings.groups`, `agent.sandbox`, the model role, the budget's steps and tokens), sends
   the rendered instructions and the input as its first prompt (independence: a fresh session sees only
   its declared input), waits for the turn's end, checks the output against the output type (the result's
   `output` evidence) and steers the session with the issues, at most twice, before failing. `shared`
   forks the caller's session; `{ resume: run }` prompts the session of an earlier invocation again.
5. **Budgets and limits.** Invoked from a session with no run, an agent's run is a root run with the agent's
   budget; invoked from an agent's session, it is a child run of that session's run (`StartChild`), so the
   budget is carved and the depth limited by the run machine. A session runs at most
   `agents.concurrency` (4) invocations at once.
6. **From cells:** `lem.agents.<name>(input, options?)` with the input and output types of the agent, and
   `lem.agents.list()`. The declarations (the agent list) are part of the bridge's declarations in the
   cached prefix. The result is data with a handle in it: `{ agent, summary, output, run }`, where `run`
   is an `AgentRun` handle (resume it, or pass it on).
7. **Handles inside data** (from T201b): an inline value may carry the paths of the references it holds
   (`{"kind": "inline", "value": …, "refs": [{"path": […], "value": {…}}]}`, `Value.Data`); the slots hold
   `null` in the JSON, so data that only looks like a reference never becomes one. The bun-ts kernel encodes
   and decodes them.
8. **Authoring in TypeScript:** `@lem/sdk`'s `agent({...})` builds the same definition (input and output
   types as codecs, so their schemas match); TypeScript extensions contribute agents as `agent` data
   contributions, which the catalog reads.
9. **Recording:** agent invocations are host calls the hands' `Agents` capability answers; the recording
   journals their answers and replay answers from the journal (no child session runs in replay).
