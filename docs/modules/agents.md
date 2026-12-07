# Agents (`Lem.Agents`)

Spec: §7 (with §6.6, §8.1, §9.1, §13, §17, §19.2). Task: T213; plan: [t213-agents.md](../plans/t213-agents.md).
Code: [`src/Lem.Agents`](../../src/Lem.Agents) (definitions, Markdown, imports, handoffs, attenuation, built-ins,
catalog, invocations), `src/Lem.CodeAct/Agents.fs` (the hands' agents and the `lem.agents` bindings),
`src/Lem.Host/HostAgents.fs` (the catalog a host loads, the run program, invocations), `packages/sdk/src/agent.ts`.
Tests: `tests/Lem.Agents.Tests`, `tests/Lem.CodeAct.Tests/AgentTests.fs`, the agents tests of
`tests/Lem.Host.Tests` and `tests/Lem.Tui.Tests`, `packages/sdk/test/agent.test.ts`, the `agents` scenario of the
JIT-vs-native diff.

An agent is a value: instructions, typed input and output, what it may use, its sandbox, its model, its
context policy, its budget and its checks. A session invokes one from a cell; the work happens in a child
session under a run of kind `agent`, whose budget comes out of the caller's run when the caller is an agent

An invocation may name the environment its session works in (`environment`, T304d): an isolated workflow
node's worktree. The session's hands are that environment's, and agents it invokes in turn inherit it.
itself.

## Definitions

`AgentDef`: `Name` (lowercase letters, digits, `-`), `Description`, `Input`/`Output` (handoff types by name;
none: `string` and `TaskResult`, spec §7.1), `Model` (`{ role }` or `{ model: <provider>/<model> }`; none: the
caller's), `Capabilities` (none: the caller's), `Sandbox` (`SandboxOverrides`: only ever less), `Context`
(`fresh`, the default; `shared`: a fork of the caller's session; `{ resume: key }`: one session per caller and
key), `Budget` (`usd`, `turns`, `tokens`, `wall`), `Ensure` (checks in words), `Instructions`.

| Form | Where | Read by |
|---|---|---|
| Markdown: frontmatter and body | `.lem/agents/*.md` (trusted projects), the host's `agents` directory | `Definition.ofMarkdown` (`Frontmatter`: the YAML subset agent files use) |
| TypeScript: `agent({...})` in `@lem/sdk` (types by name or as codecs) | an extension's `agent` data contributions | `Definition.ofJson` |
| F# | an extension's `agent` contributions (`AgentContributions.contributionType`) | `Definition.ofJson` |
| Claude Code subagents | `.claude/agents/*.md` | `Import.claudeCode`: tools to capabilities, model aliases kept as `anthropic/<alias>` |
| OpenCode agents | `.opencode/agent/*.md`, `.opencode/agents/*.md` | `Import.openCode`: `tools` switches and `permission: deny` take capabilities away |

What does not fit is an issue with its source (unknown members, capabilities, types, a name that is not one);
imports also note what they could not carry over (MCP tools, `temperature`, …). The host lists the catalog's
issues as warnings.

**Catalog.** Layers in order: built-in, host, extensions, imported, project; a later layer replaces an agent
of the same name. Agents are checked against the catalog's handoff types when added (spec §7.3: schemas checked
at load).

**Built-ins** (`BuiltIns`, written as Markdown agents): `implementer` (`TaskRequest -> TaskResult`), `reviewer`
(`ReviewRequest -> Review`, read-only), `qa` (`QaRequest -> QaReport`, no file writes), `planner` (`PlanRequest ->
Plan`, read-only), `explorer` (`ExploreRequest -> Exploration`, read-only).

## Typed handoffs

`HandoffType`: a name, a schema (what cells' declarations show) and `Read` (JSON into the type's canonical form,
with issues). `Handoffs.builtIn`: `string`, `json`, `TaskRequest`, `TaskResult`, `ReviewRequest`, `Review`,
`QaRequest`, `QaReport`, `PlanRequest`, `Plan`, `ExploreRequest`, `Exploration`. An invocation's input is read into
the agent's input type before anything starts; its output is read into the output type before it is handed back.

## Attenuation (spec §7.1: twice)

| Capability | Bindings | Sandbox when absent |
|---|---|---|
| `fs.read` | `fs.read`, `fs.list`, `fs.stat` | |
| `fs.write` | `fs.write`, `fs.patch`, `fs.edit`, `fs.editRange` | a read-only workspace |
| `repo` | `repo.*` | |
| `shell`, `shell.test` | `shell.*` | |
| `jobs` | `jobs.*` | |
| `net` | | no network |
| `history` | `history.*`, `context.*` | |
| `agents` | `agents.*` | |
| `llm`, `ledger.read`, `ledger.write` | (model calls; the ledger, T301) | |

Every agent keeps `blobs.*`, `cd`, `cwd` and `recall`. `Capabilities.attenuate caller declared sandbox` keeps only
what the caller may use (a session that is no agent's may use everything), so nested agents only ever narrow.
**Types:** the child's kernel declares only the allowed bindings (`Hands.Agents.Allowed`, `SessionKernel.Allowed`):
a binding it does not declare cannot be called. **Sandbox:** the host gives the child's kernel plan the tightened
overrides (`KernelPlan.Sandbox`), which the sandbox driver enforces when one confines, and `SandboxGuard` checks on
every host call otherwise.

## Invoking

From cells (CodeAct, `AgentBindings`):

```ts
const r = await lem.agents.reviewer({ diff, intent: "fix CI" })   // { agent, summary, output: Review, run }
const again = await lem.agents.reviewer({ diff: newDiff, intent }, { resume: r.run })
const all = await lem.agents.list()
```

- The declarations carry each agent's input and output types and description, so the agent list is in the
  bridge's declarations (the cached prefix).
- The result is data with a handle inside (`run`, an `AgentRun`): pass it as `{ resume: run }` to prompt the same
  session again. An input that holds references is refused: the child cannot use the caller's handles.
- `options.context`: `fresh` or `shared`, over the agent's own policy.
- The hands' `Agents` capability answers; a recording journals each invocation's answer (`Agents.Invoke`), and
  replay answers from the journal without starting a child session. The agents listed and the bindings allowed are
  in the hands' journaled info.

In the host (`HostAgents`): an invocation reads the input into its type, attenuates, and creates a run of kind
`agent` (`Invocation` is its input): a root run for a session that is no agent's, a child of the caller's run
(`StartChild`: budget carved, depth limited) for an agent's session. The run's program has one step, `session`:

1. The child session: started fresh (`agent-<id>`, titled `<name> (agent)`), forked from the caller (`shared`), or
   the earlier session (resume). Its overrides: an explicit model (`model.role.main`), the budget's turns, tokens
   and seconds (`codeact.budget.*`).
2. The first prompt (`Invocation.prompt`): who it is, the instructions, the input, the checks, and how to hand
   back: `TaskResult` agents finish `done` as usual; typed ones put the output in an evidence item of kind
   `output`.
3. The turn's result is read into the output type; one that does not fit is told why and asked again, at most
   twice (`Invocation.Retries`). What the session's replies cost is charged to the step.
4. The run completes with `{ summary, output, session }`; the binding answers with it.

**A person's interrupt pauses the invocation (T304i).** A person can attach to the agent's session (the runs
panel's `a`) and interrupt its turn. The turn ends `Interrupted`, and that is not a failure: the step keeps running
and waits for the session's next turn, which the person starts by prompting the session. That turn's result is read
as in 3. Other ends still fail the step: a model error, a stop, `needInput`, `waiting`. Cancelling the step or the
run still ends it. The step stays `running` and does not use the run's `waiting` status: a waiting step without a
child is not recovered after a host restart, and nothing would end it then. After a restart, the step in doubt
runs again, as below.

**Who is asked (T213c).** An agent's session asks as the session it acts for: the first caller up its chain
that is no agent's (`HostAgents.ActingFor`, `GrantSetup.ActsFor`). Its checks and grant requests name that
session, so the person attached to it (the TUI, a headless run) is asked, and that session's approval modes
(auto, yolo) and session grants apply to the agent; its attenuation and sandbox still bound it, and its
requests name the agent as requester and its own session and cell in their evidence. Before this, a
child session's requests named the child, which no client showed, and the run waited for an answer forever.

**Progress notes (T304j).** An agent's session (one that works for a run) has `lem.notify(text)`
(`AgentBindings.notify`, `HostAgents.Notify`): it posts `Note(None, text)` on the agent's run and the host
tells the session the run acts for (the root run's session, through `ActingFor`) with a passive `RunNoted`
input: it reads the note at its next step, and no turn starts for it. Sessions that work for no run do not
declare it (`Agents.Notifies`; called anyway, it answers that there is no run to notify). Invocations from
a session that is no agent's are root runs indexed with that session (`RunEntry.Session`). Journaled as
`Runs.Notify`, so replay posts nothing.

**Runs a stopped cell waited for (T304k).** `workflow.run` and `agents.*` wait for their run with the host call's cancellation (`HostAgents.awaitRun`). When the cell is stopped (its wall time, an interrupt, a dead kernel), the wait ends and the run goes on: the calling session watches it (`WatchRun`) and a watcher sends `NotifyRunEnded` when it ends; `Agents.Abandon` (journaled `Runs.Abandon`) names those runs in the stopped cell's receipt. Invocations from a top-level session are root runs, which nothing else stops. Under an agent's own session the runs its cells start are children of the agent's run. When the call stops waiting, the step of the agent's run that holds the child is ended (`failed`, "the call stopped waiting for its run"; `HostAgents.release`): a live step would keep the agent's run's `Complete` rejected (`busy`) and nothing would drive it again, so the invocation would never end. The child still reports its end to the parent. They go on while the agent's run does and are cancelled with it when it ends without completing (`Run` cancels a run's going children then; a completed run leaves them running). An agent's session is not told of their end: an invocation ends with its turn, and a run's end would start a turn in its session that no invocation awaits, no budget is charged for and nobody reads. The session the agent acts for (`HostAgents.ActingFor`, the first caller up its chain that is no agent's) watches them and is told instead, as the agent's notes go there (T304j); `AbandonedRun.ToldTo` names it, and the stopped cell's receipt says so. An agent that ends its turn `waiting` fails its invocation, as before. A cell whose run detached on an interrupt or a dead kernel names it in no later receipt (`Agents.Begin`, at each cell's start). A watcher that fails leaves no entry, so a later follow of the run watches again; a failure while a call waits is the call's error, not "the run goes on". **Gap:** if the host stops while a cell waits in `workflow.run` or `agents.*`, the turn is abandoned on restart and its run resumes, but no session watches it (`WatchRun` is sent only when the call stops waiting or `Abandon` runs): nobody is told when it ends. Its root run's index entry names the session (`RunEntry.Session`), but child runs of an agent's run are not indexed, and runs a person started from a TUI carry the session too, so following them all would tell sessions of runs they never waited for.

**Kernels.** When an invocation's work ends, its session's kernel stops (`AgentServices.Ended` ->
`CodeAct.Release`, marked in the session's journal as a host stop marks it); a resumed session starts a
new kernel (values kept by `recall` stay).

After a host restart the step runs again (it was in doubt) while the child session recovers the turn the host
stopped during. The harness prompts only once that turn has ended (`idleTurn`): a prompt sent earlier would wait
in the queue of a session held after the abandoned turn, and nothing auto-resumes (T213b).

A session runs at most four invocations at once. Model roles resolve with the model catalog's roles (T208): until
then an agent's `{ role }` keeps the session's model.

## Mentions: `@agent` in a prompt (spec §7.3)

- **The model is told.** At each step, prompts that mention an agent the session may invoke (`@name`, at the
  start or after a space) add a note to the step's suffix (`note:agents`): the agent, its types, and to invoke it
  before finishing. Other `@words` are text.
- **It must.** A turn cannot finish `done` (by `finish`, or a plain reply taken as done) until every mentioned
  agent was invoked and finished well in the turn (`AgentBindings.ensure`): the refusal says which.
- The mention stays in the prompt as typed: the session's log holds it, so clients and replay see the same.
- `agent/list` (viewer) gives a session's agents to clients. The TUI asks for them when a session starts; `@` in the
  prompt suggests them (name, types, description), `Tab` completes the name, mentions are drawn in the accent, and
  one the session does not have is a warning under the prompt before it is sent.

## Handles inside data (spec §6.6, from T201b)

`Value.Data(json, refs)`: data that holds references, each at its path (`Nested { Path; Value }`, a blob or a
handle), with `null` in the JSON where it is. On the wire it is `inline` with `refs`:

```json
{"kind":"inline","value":{"a":null,"look":{"kind":"handle"}},"refs":[{"path":["a"],"value":{"kind":"handle","handle":"h-…","type":"AgentRun","preview":{…}}}]}
```

The bun-ts kernel encodes references inside data with their paths and decodes them back into place; data that
only looks like a reference stays data (the conformance suite checks both). `Value.decode` refuses data with
references for a declared type (references never decode into data); bindings that take them read the `refs`.
Recall does not keep such values yet.

## Left for later

| What | Task |
|---|---|
| Model roles for agents (`model: { role }`) | T208 |
| An agent as a session's primary agent (`/agent`, spec §7.3) | no task yet |
| Workflow `agent:` nodes; goal evaluators | T304, T214 |
| Keeping data with references for `recall` | T501 |
| Instructions as functions of the input (TypeScript agents: extension code per invocation, journaled for replay) | no task yet: when an extension needs them |
