# Runs (`Fx.Runs`)

Spec: §8.1 (with §8.2–8.3, §17 and §19.3). Tasks: T212a (this machine), T212b (the run host), T212c
(`run/*`); plan: [t212-run-kernel.md](../plans/t212-run-kernel.md). Builds on [machines.md](machines.md) and
[contracts.md](contracts.md).
Code: [`src/Fx.Runs`](../../src/Fx.Runs) (the machine and its JSON; shared with clients).
Tests: `tests/Fx.Runs.Tests`.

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

`Run.machine : Machine<RunCommand, Event, RunState, Intent>`. `Fx.Runs` references only FSharp.Core,
Fx.Machines and Fx.Contracts (Fable; `ArchitectureTests` reads the compiled metadata; `decimal` is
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

## Testing

`tests/Fx.Runs.Tests`: one test per rule (`MachineTests`); properties over random scripts (the state is
the fold of the log through its JSON, a restored state decides alike, reservations and spending add up
over the steps, nothing reserved outside live steps, what is reserved and spent never exceeds a limit
when a step starts or a child is carved, a done step stays done with its output, a child reports once);
version 1's events kept in `golden/events-v1.jsonl` (never regenerated) and the state's JSON; the Fable
architecture test. **Native AOT**: `runs-machine` runs the machine and the JSON of its events, intents and
state on the JIT and as a native binary on every target.

## Left for later

| What | Task |
|---|---|
| Run actors on the event store, durable steps that resume by replay (`IRuns`), child runs, the timer, recovery | T212b |
| `run/*`: get, list, subscribe, pause, resume, cancel, extendBudget (a `budget.raise` grant) | T212c |
| `RunView` and the Runs panel | T215 |
| Goals' stop rules and checks, workflows' nodes | T214, T304 |
| Spending a child reports beyond its allotment (it cannot, unless charges were late) is charged as is; whether a parent's raise flows to its children | when goals need it |
