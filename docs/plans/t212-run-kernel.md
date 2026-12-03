# T212: the run kernel

Spec §8.1: session turns, goal runs and workflow runs are machines on one event log, sharing
journaling and replay, budgets, checkpoints, triggers, environments, safe outputs and observability. A
goal is a workflow with one loop node, any node can be a goal, and runs nest with carved budgets and
depth limits. §17 names the `run/*` methods, §19.3 the run statuses clients show.

T212 is too big for one lane, so it is split in three, each its own PR:

| Part | What | Unblocks |
|---|---|---|
| T212a Run machine | `Lem.Runs`: the pure machine of a run (steps, statuses, atomic budgets, carving for children, depth), its JSON, Fable-safe | T212b |
| T212b Run host | `Lem.Runs.Host`: runs as actors on the event store, durable steps that resume by replay, child runs, recovery, the wall-clock timer, `IRuns` | T214, T304 |
| T212c `run/*` protocol | `run/get`, `list`, `subscribe`, `pause`, `resume`, `cancel`, `extendBudget` (a `budget.raise` grant) | T215 |

`answer` (gates, T306), `attach` (child sessions, T213), `fork` and `relaunch` come with their owners.

## T212a decisions

1. **A run is a stream `run/<id>`** with one machine, `Run.machine`, in a pure project `Lem.Runs`
   (FSharp.Core, Lem.Machines, Lem.Contracts: clients fold it, as they fold sessions). Commands carry
   their sender and time (`RunCommand = { Command; By; At }`), times are microseconds since the epoch.
2. **The kind is open**: `goal`, `workflow`, `adhoc`, or an extension's id. The machine never
   branches on it; goals (T214) and workflows (T304) are programs that drive a run, not new machines.
3. **Steps are a tree** addressed by ids the program derives from its structure (`fix`,
   `fix/iter-3`), so a program that runs again names the same steps. A step records its kind, label,
   the digest of its input, its attempt, what it spent and reserved, and its status: `running`,
   `waiting`, `done` (with its output), `failed`, `skipped`, `cancelled`, or `inDoubt` (it was
   running when the host stopped). A step that is done is never started again: its recorded output is
   the answer (T212b resumes by replay on this). A failed, cancelled or in-doubt step may be started
   again; its attempt counts up.
4. **Budgets are limits per dimension**: US dollars, tokens, steps and wall-clock seconds, each
   optional (no limit). The run keeps what it spent and what is reserved. **Atomic**: a step reserves
   before it spends (one step, plus whatever estimate the program gives), and the reservation is
   checked against `limit - spent - reserved` in the same `Handle` that appends it, so concurrent steps
   can never together reserve more than the run has. Spending is charged as it happens; a charge that
   crosses a limit is recorded anyway (it was spent) and the run becomes `budgetLimited`: no new step
   starts until the budget is raised. Ending a step releases what it reserved and did not spend.
5. **Wall clock** counts from the run's creation. Its deadline is a timer intent; the timer's
   command (`ExpireWall`) makes the run `budgetLimited` if the deadline has passed (a raised budget
   moves the deadline, so an old timer changes nothing).
6. **Nesting with carved budgets**: `StartChild` starts a step whose work is a child run. Its
   allotment is what it asks for in each dimension, capped by what the parent has available (all of
   it when it asks for no limit); the allotment is reserved in the parent at once, so carving is
   atomic too. The wall allotment is capped by the parent's time left. `depth` counts from 0 at the
   root and a run's `maxDepth` (default 4, inherited) refuses deeper children (`run.too-deep`). The
   child's end comes back to the parent as `ChildEnded` with what the child spent: the parent charges
   it and releases the rest of the allotment.
7. **Statuses** are §19.3's: `active`, `paused`, `stuck` (a stop rule's signal), `blocked` (on
   decisions), `budgetLimited` (which dimensions), and the ends `complete` (output and evidence),
   `failed`, `impossible` (evidence), `cancelled`. `waiting` is derived for views: active with
   steps waiting and none running. Pause, stuck, blocked and budget-limited refuse new steps; running
   steps go on (they stop at their next boundary, as turns do). Cancel cancels running steps and child
   runs. `Complete` is refused while steps run; an ended run refuses everything but late charges.
8. **Raising a budget is a grant** (spec §8.2): `ExtendBudget` records the increase and the grant
   that allowed it; checking the grant is the protocol's (T212c). A raise that leaves room makes a
   budget-limited run active again.
9. **Intents**: `Drive` (start or wake the run's program: on creation, on becoming active again, and
   on recovery with the steps that were running), `ArmWall`, `CreateChild`, `CancelWork`,
   `CancelChild`, and `ReportEnd` to the parent. Recovery re-arms the wall timer, re-asks for children
   still being created and re-reports an end to the parent (keys make that harmless).
10. **Rejections** have stable codes (`run.new`, `run.created`, `run.invalid`, `run.ended`,
    `run.paused`, `run.not-active`, `run.budget`, `run.too-deep`, `run.unknown-step`,
    `run.step-done`, `run.step-running`, `run.busy`, `run.not-limited`).
11. **JSON**: codecs for every type; the event JSON is version 1 of the run's event schema, kept in a
    golden file that is never regenerated.

## T212a done when

- `src/Lem.Runs` (Model, Codecs, Run) and `tests/Lem.Runs.Tests`: one test per rule, property tests
  (the state is the fold of the log through its JSON; reserved never negative; what was reserved and
  carved never exceeds a limit; a done step never starts again), the codecs' round trips, the golden
  events of version 1, the Fable architecture test.
- `docs/modules/runs.md`; spec §8.1 says how budgets are atomic and carved.
