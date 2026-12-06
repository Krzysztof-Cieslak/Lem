# Runs (`Lem.Runs`)

Spec: §8.1 (with §8.2–8.3, §17 and §19.3). Tasks: T212a (this machine), T212b (the run host), T212c
(`run/*`); plan: [t212-run-kernel.md](../plans/t212-run-kernel.md). Builds on [machines.md](machines.md) and
[contracts.md](contracts.md).
Code: [`src/Lem.Runs`](../../src/Lem.Runs) (the machine and its JSON; shared with clients) and
[`src/Lem.Runs.Host`](../../src/Lem.Runs.Host) (actors, programs, `IRuns`, replay).
Tests: `tests/Lem.Runs.Tests`, `tests/Lem.Runs.Host.Tests`.

A run is a goal, a workflow or an ad-hoc run: a program that does its work in steps. The run machine
records the steps, what they produced and what they spent, and keeps the run within its budget. Goals
(T214) and workflows (T304) are programs that drive a run; they add no machine of their own, so every
run is shown, paused, resumed, cancelled and budgeted the same way.

| Piece | Where |
|---|---|
| Commands, events, state, intents; `Spend` and `Budget` arithmetic | `Model.fs` |
| JSON (version 1 of the run's event schema) | `Codecs.fs` |
| The machine | `Run.fs` (`Run.evolve`, `handle`, `react`, `recover`, `machine`, `output`, `isWaiting`; `Rejections`) |

## The machine

`Run.machine : Machine<RunCommand, Event, RunState, Intent>`. `Lem.Runs` references only FSharp.Core,
Lem.Machines and Lem.Contracts (Fable; `ArchitectureTests` reads the compiled metadata; `decimal` is
allowed for dollars).

- **A run is a stream** `run/<id>` (`Run.stream`). Commands carry their sender and time
  (`RunCommand = { Command; By; At }`); times are microseconds since the Unix epoch.
- **Commands are read through their codec first**, as sessions' are: what the codec refuses is refused
  `run.invalid`.
- **The kind is open** (`goal`, `workflow`, `adhoc`, an extension's); the machine never branches on it.
- `Create spec` is the first command: id, kind, title, input, budget, and for a child its parent step,
  depth and the max depth it inherits (`RunDefaults.MaxDepth`, 4).

### Steps

| Command | Events | Refused |
|---|---|---|
| `StartStep start` | `StepStarted(start, attempt, at)`, or `BudgetExhausted` when the budget cannot cover it | `run.paused`, `run.budget`, `run.not-active`, `run.step-running`, `run.step-done`, `run.unknown-step` (its parent) |
| `StartChild(start, child)` | `StepStarted`, `ChildCarved(step, child, allotment)` | as above, and `run.too-deep` |
| `Charge(step, spend)` | `Charged`, then `BudgetExhausted` if a limit was reached | `run.unknown-step` |
| `WaitStep`, `ResumeStep` | `StepWaiting`, `StepResumed` | `run.step-not-running`, `run.step-running` |
| `EndStep(step, outcome)` | `StepEnded` (`done` with an output, `failed`, `skipped`) | `run.step-not-running` |
| `ChildEnded(step, run, end, spent)` | `ChildReported`, `Charged`, and `StepEnded` if the step is live | `run.unknown-child` (reported already) |
| `Recover` | `StepInDoubt` for each step that was running (not waiting, no child) | |

- **Step ids are the program's**, derived from its structure (`fix`, `fix/iter-3`), so a program that
  runs again names the same steps; `parent` makes them a tree. `input` is a digest of the step's input.
- **A done step never runs again**: `Run.output id state` is its recorded output, the answer when the
  program runs again (T212b resumes by replay on it); starting it is refused `run.step-done`, and so is
  starting a skipped step. A failed, cancelled or in-doubt step may start again; its `attempt` counts up.
- **Waiting steps and steps with a child are durable**: recovery leaves them as they are. Only a plain
  running step is in doubt after a restart.

### Budgets: atomic, and carved for children

| Dimension | Counted |
|---|---|
| `usd`, `tokens` | charged as they are spent (`Charge`), reserved ahead (`StartStep`'s `reserve`) |
| `steps` | one per step started, when it starts |
| `wall` | seconds from the run's creation: a deadline (`Budget.Deadline`) |

- **Available** is `limit - spent - reserved` (`Budget.available`). A step reserves its estimate and one
  step **in the same `Handle` that appends it**, so concurrent steps can never together reserve more than
  the run has; a step that does not fit is not started and the run becomes `budgetLimited` in the
  dimensions it lacked. A charge draws on its step's reservation; the end of a step releases the rest.
- **A charge is never refused for the budget** (the money is spent): it is recorded, and a dollar or
  token limit reached makes the run `budgetLimited`. Late charges are recorded after the run ended too.
- **The wall clock**: creation (and a raise of `wallSeconds`) asks for `ArmWall deadline`; the timer's
  `ExpireWall` limits the run only if the deadline has passed and it is active or already limited, so an
  old timer changes nothing. A step past the deadline does not start.
- **Children get carved budgets**: `StartChild` carves what the child asks for, per dimension, capped by
  what the parent has available (all of it for a dimension it asks no limit in; time by the time left).
  The allotment is reserved in the parent at once (`Budget.reservation`), so carving is atomic too; a
  parent with nothing left in a dimension it limits starts no child. When the child ends, `ChildEnded`
  charges what it spent and releases the rest. Depth counts from 0 at the root; a child deeper than
  `maxDepth` is refused `run.too-deep`.
- **Raising a budget is a grant** (spec §8.2): `ExtendBudget(increase, grant)` records the grant that
  allowed it (checked by `run/extendBudget`, T212c). A dimension with no limit stays unlimited. A raise
  that leaves room in every dimension resumes a budget-limited run (`Resumed`); otherwise it stays
  limited in what still lacks.

### Statuses (spec §19.3)

| Status | Starts steps | Leaves it |
|---|---|---|
| `active` | yes | |
| `paused` (a person) | no | `Resume` |
| `stuck` (a stop rule's signal) | no | `Resume` |
| `blocked` (on decisions) | no | `Resume` |
| `budgetLimited` (dimensions) | no | `ExtendBudget` |
| `ended`: `complete`, `failed`, `impossible`, `cancelled` | no | never |

- Steps already running go on in every status; they stop at their own boundaries, as turns do.
- `waiting` is derived for views (`Run.isWaiting`): active, with live steps that all wait.
- `Complete` is refused `run.busy` while a step is live. `Fail`, `Impossible` (with evidence) and
  `Cancel` cancel the live steps (`StepCancelled`, releasing their reservations) and end the run.
- An ended run refuses everything but `Charge` and `ChildEnded` (`run.ended`).

### Intents

| Intent | After |
|---|---|
| `Drive { Run; Recovering }` | creation, `Resumed`, and recovery (with the steps in doubt): start or wake the run's program; the host keeps one program per run |
| `ArmWall at` | creation and a raise of `wallSeconds`, when there is a deadline; recovery |
| `CreateChild spec` | `ChildCarved`; recovery, for children of live steps that have not reported (a child that exists already refuses `run.created`, which the host takes as done) |
| `CancelWork`, `CancelChild(run, reason)` | an end other than `complete` |
| `ReportEnd { Parent; Run; End; Spent }` | any end of a child run; recovery of an ended child (keys make it harmless) |

## The host (`Lem.Runs.Host`)

```fsharp
let! host = RunHost.create (RunLog.typed store.Log) store.Snapshots [ goalProgram; workflowProgram ] RunSettings.defaults
let! outcome = RunHost.createRun host (IdempotencyKey "k1") alice spec
let! ended = RunHost.awaitEnd host spec.Id
```

| Piece | Where |
|---|---|
| Event and snapshot schemas, projection, feed JSON, `awaitEvent`, `awaitEnd` | `RunLog.fs` |
| The boundary to programs: `RunProgram`, `RunContext`, `StepHandle`, `ProgramEnd`, `RunSuspended` | `RunProgram.fs` |
| Actors and intents; `RunHost` (`create`, `send`, `createRun`, `state`, `awaitEnd`, `subscribe`, `capability`, `stop`); `IRuns` and `Runs` | `RunHost.fs` |
| Replaying a run from its log | `RunReplay.fs` (`RunReplay.check`) |

- **One actor per run stream** in an `ActorRegistry`, started from the latest snapshot, as sessions are.
  `Cancel` goes on the control path (`Actor.interrupt`): it cancels the program and its steps' work at once.
- **Programs by kind.** `RunProgram { Kind; Drive }`: goals (T214), workflows (T304) and extensions register
  theirs. A run of a kind with no program is driven from outside (its commands come from a session or a
  client). The host drives a run's program on `Drive` (creation, `Resumed`, recovery), **one drive at a
  time per run**: a `Drive` that comes while one is in progress makes it drive again once it ends.
- **Durable steps, resumed by replay** (`RunContext`):
  - `Step start work`: a step that is done answers with its recorded output (`Ok`), a skipped one with
    `Error`; a waiting step is waited for; otherwise the step starts (a new attempt of a failed, cancelled or
    in-doubt one), the work runs with a `StepHandle` (`Charge`), and the step ends with what it returned.
  - `Child start spec`: a step whose work is a child run; answers with how the child ended (recorded, or
    waited for in the log).
  - So a program driven again (after a restart, a pause, a raise) runs from the top and only the steps that
    are not done do work. Its path must depend only on its steps' outputs (see replay below).
  - When the run cannot start a step (paused, stuck, blocked, budget-limited, ended) the context raises
    `RunSuspended`; the host reports nothing and the program is driven again when the run resumes.
  - The program's end (`ProgramEnd`: `Complete`, `Fail`, `Impossible`, or `Suspend`) ends the run; a program
    that throws fails it with the exception's type, never its message.
- **Keys** derive from the run and what is asked, never from the clock: `run/<id>/step/<step>/<attempt>/start@<head>`
  (the head, so a start the budget refused can be asked again after a raise), `/charge/<n>`, `/end`, the
  run's end `run/<id>/end/<head>`, recovery `run/<id>#<head>/recover`, a child's creation
  `run/<parent>/child/<child>`, its cancellation `/cancel/<child>`, its report `run/<child>/report`.
- **Recovery.** Intents are not durable. An actor that starts on a log recovers (`Run.recover`): the drive
  first sends `Recover` (the steps that were running are in doubt), then drives the program with them in
  `Recovering`; a step in doubt runs again as a new attempt when the program asks for it, unless the
  program decides otherwise first. Waiting steps and children are durable and not in doubt. The wall timer
  is armed again, children not yet created are created (`run.created` means done), and an ended child
  reports again (the parent deduplicates by key).
- **The wall timer** sleeps on the clock until the deadline (looping, as delays run on the monotonic
  clock) and sends `ExpireWall`.
- **`IRuns`** (`Runs.send`, `create`, `state`, `awaitEnd`) is the capability strategies and agents use;
  `RunHost.capability host` gives one over a host.
- **Replay** (`RunReplay.check program state`): drives the program once over a run's final state, every step
  answered from the log and no work run, and checks each step it asks for (recorded, same kind and input
  digest, finished) and its end against the run's. The first `Divergence` names the step.

## The client protocol (`run/*`, spec §17)

Served by the host (`src/Lem.Host`: `ClientProtocol`, `ClientServer`); the host runs one `RunHost` over its event
store (`host.Runs`) and indexes the runs it creates in `host/runs` (`RunIndex`, `HostRuns.create`), waking
those with work in flight when it starts (children still going too).

| Method | Least role | What |
|---|---|---|
| `run/list` | viewer | the runs the host created (`RunEntry`: run, kind, title, workspace, the session that started it), with status, spend, what one waits on and its latest note (`RunListed`); children are in their parent's state |
| `run/get` | viewer | `{ seq, state }` |
| `run/subscribe` | viewer | the run's log after `after`, then live, as `run/event` (`{ run, item }`, `RunLog.feed`), until cancelled |
| `run/pause`, `run/resume` | collaborator | `Pause` (with the reason) and `Resume`, keyed by the client's key |
| `run/cancel` | collaborator | `Cancel` on the control path |
| `run/relaunch` | collaborator | a new root run with the same kind, title and input, and the run's limits as they stand (or `budget`). Only `workflow` and `goal` runs (`RunTimeline.derivableKinds`): their programs run again from their input in sessions named after the new run; an agent run's input names the session it works in, so other kinds are `invalid`. It answers the new run's `RunEntry`; the id derives from the client's key and the whole request (method, run, step, budget), so asking again makes nothing new and a key reused for another request makes another run, never answering with the first's (an id taken by a run of another origin is `invalid`). The index entry is written only for a new run. A child run is refused: relaunch its root |
| `run/fork` | collaborator | as `run/relaunch`, but at `step`. The steps done or skipped before it are copied as recorded: those that started earlier and are not steps it is part of, with any child already ended. The program replays them, and the step and what follows run again. Children are not copied: a copied step answers with its child's end. An unknown step is `invalid` |
| `run/extendBudget` | owner | the raise is a grant: a `budget.raise` request for `<run>/budget` (scope once) that the caller answers, then `ExtendBudget(increase, grant)`; answers `{ grant, after, count }` |

- A run that does not exist is `unknownRun`; a run's refusal is `rejected` with its code (`run.paused`, …).
- Keys are the client's (`client/<client>/<key>`), so a retried call gets its first outcome.
- Programs: the host registers none yet; goals (T214) and workflows (T304) bring theirs, and until then runs
  are driven from outside.

## Runs made from others and the shared timeline (T215b)

- `Command.CreateFrom(spec, origin, recorded)` creates a root run from another one. It appends `Created`, then `Derived(origin, recorded)`, in one decision, so the drive `Created` asks for already finds the copied steps. The machine copies only steps that are over: done or skipped, and their child run (if any) ended. The copied steps cost the new run nothing: their spent and reserved amounts are zero. `RunState.Origin` (`{ run, step? }`) says where the run came from; `step` is absent for a relaunch.
- `RunTimeline` (`Timeline.fs`) is the projection every client draws, the TUI now and the web UI later. It is pure and Fable-compatible. `rows` gives each step a `Session` when its work runs in a session: the `session` field of its child run's input (from the child's state if known, else the step's child spec), or of an agent run's own input. `controls state row` lists the `RunControl`s a client may offer now: `Pause`, `Resume`, `Cancel`, `ExtendBudget`, `Fork step`, `Relaunch`, `Attach session`, `Answer(run, gate)`. `Fork` and `Relaunch` apply only to root runs of `derivableKinds` (`workflow`, `goal`). `Answer` keys on the row's `Approval`, the question of the step's waiting reason (`approval: <question>`), not on the rendered `Detail`.

## Testing

`tests/Lem.Runs.Tests`: one test per rule (`MachineTests`); properties over random scripts (the state is
the fold of the log through its JSON, a restored state decides alike, reservations and spending add up
over the steps, nothing reserved outside live steps, what is reserved and spent never exceeds a limit
when a step starts or a child is carved, a done step stays done with its output, a child reports once);
version 1's events kept in `golden/events-v1.jsonl` (never regenerated) and the state's JSON; the Fable
architecture test. **Native AOT**: `runs-machine` runs the machine and the JSON of its events, intents and
state on the JIT and as a native binary on every target.

## Left for later

| What | Task |
|---|---|
| Runs started from sessions (`IRuns` in strategies) | later (agents: T213, goals: T214 and workflows: T304a are done: [goals.md](goals.md), [workflows.md](workflows.md)) |
| A status-line run summary; the graph layout | T307, later |
| Workflows' extension nodes, isolation and types (T304a's and T304b's nodes are done: [workflows.md](workflows.md)) | T304c-e |
| Spending a child reports beyond its allotment (it cannot, unless charges were late) is charged as is; whether a parent's raise flows to its children | when goals need it |
