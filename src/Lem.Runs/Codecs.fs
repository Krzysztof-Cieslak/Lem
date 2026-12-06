namespace Lem.Runs

open Lem.Contracts
open Lem.Machines

/// The JSON of a run's commands, events, state and intents: what the event store keeps (the run's
/// event schema, version 1), what clients send and receive (`run/*`, spec §17), and the TypeScript
/// types generated for them. Events are kept forever: change their JSON only through a new schema
/// version with an upcaster (docs/modules/store.md).
[<RequireQualifiedAccess>]
module Codecs =
    let private time: Codec<int64> =
        Codec.int64 |> Codec.describe "Microseconds since the Unix epoch, UTC."

    let private text: Codec<string> = Codec.string |> Codec.nonEmpty

    let private count: Codec<int> = Codec.int |> Codec.atLeast 0

    /// The same JSON and schema as `Lem.Store.Codecs.attribution`: `{"principal", "via"}`.
    let attribution: Codec<Attribution> =
        Codec.record {
            let! principal =
                Codec.field "principal" (fun (a: Attribution) -> a.Principal) Codec.string

            and! via = Codec.field "via" (fun a -> a.Via) Codec.string
            return Attribution.create principal via
        }
        |> Codec.named "Attribution"
        |> Codec.describe "Who sent a command (the principal) and what delivered it."

    let dimension: Codec<Dimension> =
        Codec.enum
            [
                Dimension.Usd, "usd"
                Dimension.Tokens, "tokens"
                Dimension.Steps, "steps"
                Dimension.Wall, "wall"
            ]
        |> Codec.describe "A dimension of a run's budget."
        |> Codec.named "BudgetDimension"

    let budget: Codec<Budget> =
        Codec.record {
            let! usd = Codec.optionalField "usd" (fun (b: Budget) -> b.Usd) Codec.decimal
            and! tokens = Codec.optionalField "tokens" (fun b -> b.Tokens) Codec.int64
            and! steps = Codec.optionalField "steps" (fun b -> b.Steps) Codec.int
            and! wall = Codec.optionalField "wallSeconds" (fun b -> b.WallSeconds) Codec.int64

            return
                {
                    Usd = usd
                    Tokens = tokens
                    Steps = steps
                    WallSeconds = wall
                }
        }
        |> Codec.describe "Limits per dimension; an absent dimension has no limit."
        |> Codec.named "Budget"

    let spend: Codec<Spend> =
        Codec.record {
            let! usd = Codec.defaultField "usd" (fun (s: Spend) -> s.Usd) 0m Codec.decimal
            and! tokens = Codec.defaultField "tokens" (fun s -> s.Tokens) 0L Codec.int64
            and! steps = Codec.defaultField "steps" (fun s -> s.Steps) 0 Codec.int

            return
                {
                    Usd = usd
                    Tokens = tokens
                    Steps = steps
                }
        }
        |> Codec.describe "Amounts spent or reserved."
        |> Codec.named "Spend"

    let budgetState: Codec<BudgetState> =
        Codec.record {
            let! limits = Codec.field "limits" (fun (b: BudgetState) -> b.Limits) budget
            and! spent = Codec.field "spent" (fun b -> b.Spent) spend
            and! reserved = Codec.field "reserved" (fun b -> b.Reserved) spend
            and! deadline = Codec.optionalField "deadline" (fun b -> b.Deadline) time

            return
                {
                    Limits = limits
                    Spent = spent
                    Reserved = reserved
                    Deadline = deadline
                }
        }
        |> Codec.describe "A run's limits, what it spent and what is reserved."
        |> Codec.named "BudgetState"

    let evidence: Codec<Evidence> =
        Codec.record {
            let! kind = Codec.field "kind" (fun (e: Evidence) -> e.Kind) text
            and! summary = Codec.field "summary" (fun e -> e.Summary) Codec.string
            and! detail = Codec.defaultField "detail" (fun e -> e.Detail) Json.Null Codec.json

            return
                {
                    Kind = kind
                    Summary = summary
                    Detail = detail
                }
        }
        |> Codec.describe "Evidence for a result: what was checked and what it showed."
        |> Codec.named "Evidence"

    let runEnd: Codec<RunEnd> =
        Codec.union "kind" {
            let! complete =
                Codec.case2
                    "complete"
                    (fun output evidence -> RunEnd.Complete(output, evidence))
                    (Field.withDefault "output" Json.Null Codec.json)
                    (Field.withDefault "evidence" [] (Codec.list evidence))

            and! failed =
                Codec.case1 "failed" RunEnd.Failed (Field.required "reason" Codec.string)

            and! impossible =
                Codec.case1 "impossible" RunEnd.Impossible (Field.required "evidence" (Codec.list evidence))

            and! cancelled =
                Codec.case1 "cancelled" RunEnd.Cancelled (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | RunEnd.Complete(output, evidence) -> complete output evidence
                    | RunEnd.Failed reason -> failed reason
                    | RunEnd.Impossible evidence -> impossible evidence
                    | RunEnd.Cancelled reason -> cancelled reason
        }
        |> Codec.describe "How a run ended."
        |> Codec.named "RunEnd"

    let status: Codec<RunStatus> =
        Codec.union "kind" {
            let! fresh = Codec.case0 "new" RunStatus.New
            and! active = Codec.case0 "active" RunStatus.Active

            and! paused =
                Codec.case1 "paused" RunStatus.Paused (Field.required "reason" Codec.string)

            and! stuck = Codec.case1 "stuck" RunStatus.Stuck (Field.required "signal" text)

            and! blocked =
                Codec.case1
                    "blocked"
                    RunStatus.Blocked
                    (Field.required "decisions" (Codec.list text |> Codec.minItems 1))

            and! limited =
                Codec.case1
                    "budgetLimited"
                    RunStatus.BudgetLimited
                    (Field.required "dimensions" (Codec.list dimension |> Codec.minItems 1))

            and! over = Codec.case1 "ended" RunStatus.Ended (Field.required "end" runEnd)

            return
                fun value ->
                    match value with
                    | RunStatus.New -> fresh
                    | RunStatus.Active -> active
                    | RunStatus.Paused reason -> paused reason
                    | RunStatus.Stuck signal -> stuck signal
                    | RunStatus.Blocked decisions -> blocked decisions
                    | RunStatus.BudgetLimited dimensions -> limited dimensions
                    | RunStatus.Ended ended -> over ended
        }
        |> Codec.describe "Where a run is (spec §19.3)."
        |> Codec.named "RunStatus"

    let stepOutcome: Codec<StepOutcome> =
        Codec.union "kind" {
            let! fine =
                Codec.case1 "done" StepOutcome.Done (Field.withDefault "output" Json.Null Codec.json)

            and! failed =
                Codec.case1 "failed" StepOutcome.Failed (Field.required "reason" Codec.string)

            and! skipped =
                Codec.case1 "skipped" StepOutcome.Skipped (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | StepOutcome.Done output -> fine output
                    | StepOutcome.Failed reason -> failed reason
                    | StepOutcome.Skipped reason -> skipped reason
        }
        |> Codec.describe "How a step ended."
        |> Codec.named "StepOutcome"

    let stepStatus: Codec<StepStatus> =
        Codec.union "kind" {
            let! running = Codec.case0 "running" StepStatus.Running

            and! waiting =
                Codec.case1 "waiting" StepStatus.Waiting (Field.required "reason" Codec.string)

            and! ended =
                Codec.case1 "ended" StepStatus.Ended (Field.required "outcome" stepOutcome)

            and! cancelled = Codec.case0 "cancelled" StepStatus.Cancelled
            and! doubt = Codec.case0 "inDoubt" StepStatus.InDoubt

            return
                fun value ->
                    match value with
                    | StepStatus.Running -> running
                    | StepStatus.Waiting reason -> waiting reason
                    | StepStatus.Ended outcome -> ended outcome
                    | StepStatus.Cancelled -> cancelled
                    | StepStatus.InDoubt -> doubt
        }
        |> Codec.describe "Where a step is."
        |> Codec.named "StepStatus"

    let stepStart: Codec<StepStart> =
        Codec.record {
            let! id = Codec.field "id" (fun (s: StepStart) -> s.Id) text
            and! parent = Codec.optionalField "parent" (fun s -> s.Parent) text
            and! kind = Codec.field "kind" (fun s -> s.Kind) text
            and! label = Codec.defaultField "label" (fun s -> s.Label) "" Codec.string
            and! input = Codec.defaultField "input" (fun s -> s.Input) "" Codec.string
            and! reserve = Codec.defaultField "reserve" (fun s -> s.Reserve) Spend.zero spend

            return
                {
                    Id = id
                    Parent = parent
                    Kind = kind
                    Label = label
                    Input = input
                    Reserve = reserve
                }
        }
        |> Codec.describe "A step as the run's program starts it."
        |> Codec.named "StepStart"

    let childSpec: Codec<ChildSpec> =
        Codec.record {
            let! run = Codec.field "run" (fun (c: ChildSpec) -> c.Run) text
            and! kind = Codec.field "kind" (fun c -> c.Kind) text
            and! title = Codec.defaultField "title" (fun c -> c.Title) "" Codec.string
            and! input = Codec.defaultField "input" (fun c -> c.Input) Json.Null Codec.json
            and! budget = Codec.defaultField "budget" (fun c -> c.Budget) Budget.unlimited budget

            return
                {
                    Run = run
                    Kind = kind
                    Title = title
                    Input = input
                    Budget = budget
                }
        }
        |> Codec.describe "A child run as a step asks for it."
        |> Codec.named "ChildSpec"

    let childRun: Codec<ChildRun> =
        Codec.record {
            let! spec = Codec.field "spec" (fun (c: ChildRun) -> c.Spec) childSpec
            and! allotment = Codec.field "allotment" (fun c -> c.Allotment) budget
            and! ended = Codec.optionalField "end" (fun c -> c.End) runEnd

            return
                {
                    Spec = spec
                    Allotment = allotment
                    End = ended
                }
        }
        |> Codec.describe "A child run a step started, with the budget carved for it."
        |> Codec.named "ChildRun"

    let step: Codec<Step> =
        Codec.record {
            let! id = Codec.field "id" (fun (s: Step) -> s.Id) text
            and! parent = Codec.optionalField "parent" (fun s -> s.Parent) text
            and! kind = Codec.field "kind" (fun s -> s.Kind) text
            and! label = Codec.field "label" (fun s -> s.Label) Codec.string
            and! input = Codec.field "input" (fun s -> s.Input) Codec.string

            and! attempt =
                Codec.field "attempt" (fun s -> s.Attempt) (Codec.int |> Codec.atLeast 1)

            and! status = Codec.field "status" (fun s -> s.Status) stepStatus
            and! spent = Codec.field "spent" (fun s -> s.Spent) spend
            and! reserved = Codec.field "reserved" (fun s -> s.Reserved) spend
            and! child = Codec.optionalField "child" (fun s -> s.Child) childRun
            and! startedAt = Codec.field "startedAt" (fun s -> s.StartedAt) time
            and! endedAt = Codec.optionalField "endedAt" (fun s -> s.EndedAt) time
            and! seq = Codec.field "seq" (fun s -> s.Seq) (Codec.int64 |> Codec.atLeast 1L)
            and! note = Codec.optionalField "note" (fun s -> s.Note) text

            return
                {
                    Id = id
                    Parent = parent
                    Kind = kind
                    Label = label
                    Input = input
                    Attempt = attempt
                    Status = status
                    Spent = spent
                    Reserved = reserved
                    Child = child
                    StartedAt = startedAt
                    EndedAt = endedAt
                    Seq = seq
                    Note = note
                }
        }
        |> Codec.describe "A step of a run."
        |> Codec.named "RunStep"

    let parentRef: Codec<ParentRef> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: ParentRef) -> p.Run) text
            and! step = Codec.field "step" (fun p -> p.Step) text
            return { Run = run; Step = step }
        }
        |> Codec.describe "The step of another run that a child run does the work of."
        |> Codec.named "ParentRef"

    let origin: Codec<RunOrigin> =
        Codec.record {
            let! run = Codec.field "run" (fun (o: RunOrigin) -> o.Run) text
            and! step = Codec.optionalField "step" (fun o -> o.Step) text
            return { Run = run; Step = step }
        }
        |> Codec.describe "The run a run was relaunched from, or forked from at a step."
        |> Codec.named "RunOrigin"

    let spec: Codec<RunSpec> =
        Codec.record {
            let! id = Codec.field "id" (fun (s: RunSpec) -> s.Id) text
            and! kind = Codec.field "kind" (fun s -> s.Kind) text
            and! title = Codec.defaultField "title" (fun s -> s.Title) "" Codec.string
            and! input = Codec.defaultField "input" (fun s -> s.Input) Json.Null Codec.json
            and! budget = Codec.defaultField "budget" (fun s -> s.Budget) Budget.unlimited budget
            and! parent = Codec.optionalField "parent" (fun s -> s.Parent) parentRef
            and! depth = Codec.defaultField "depth" (fun s -> s.Depth) 0 count

            and! maxDepth =
                Codec.defaultField "maxDepth" (fun s -> s.MaxDepth) RunDefaults.MaxDepth count

            return
                {
                    Id = id
                    Kind = kind
                    Title = title
                    Input = input
                    Budget = budget
                    Parent = parent
                    Depth = depth
                    MaxDepth = maxDepth
                }
        }
        |> Codec.describe "A run as it is created."
        |> Codec.named "RunSpec"

    let command: Codec<Command> =
        Codec.union "kind" {
            let! create = Codec.case1 "create" Command.Create (Field.required "run" spec)

            and! createFrom =
                Codec.case3
                    "createFrom"
                    (fun run origin recorded -> Command.CreateFrom(run, origin, recorded))
                    (Field.required "run" spec)
                    (Field.required "origin" origin)
                    (Field.withDefault "recorded" [] (Codec.list step))

            and! startStep =
                Codec.case1 "startStep" Command.StartStep (Field.required "step" stepStart)

            and! startChild =
                Codec.case2
                    "startChild"
                    (fun step child -> Command.StartChild(step, child))
                    (Field.required "step" stepStart)
                    (Field.required "child" childSpec)

            and! charge =
                Codec.case2
                    "charge"
                    (fun step amount -> Command.Charge(step, amount))
                    (Field.required "step" text)
                    (Field.required "spend" spend)

            and! waitStep =
                Codec.case2
                    "waitStep"
                    (fun step reason -> Command.WaitStep(step, reason))
                    (Field.required "step" text)
                    (Field.required "reason" Codec.string)

            and! resumeStep =
                Codec.case1 "resumeStep" Command.ResumeStep (Field.required "step" text)

            and! endStep =
                Codec.case2
                    "endStep"
                    (fun step outcome -> Command.EndStep(step, outcome))
                    (Field.required "step" text)
                    (Field.required "outcome" stepOutcome)

            and! childEnded =
                Codec.case4
                    "childEnded"
                    (fun step run ended spent -> Command.ChildEnded(step, run, ended, spent))
                    (Field.required "step" text)
                    (Field.required "run" text)
                    (Field.required "end" runEnd)
                    (Field.withDefault "spent" Spend.zero spend)

            and! recover = Codec.case0 "recover" Command.Recover

            and! pause =
                Codec.case1 "pause" Command.Pause (Field.withDefault "reason" "" Codec.string)

            and! resume = Codec.case0 "resume" Command.Resume
            and! stick = Codec.case1 "stick" Command.Stick (Field.required "signal" Codec.string)

            and! block =
                Codec.case1 "block" Command.Block (Field.required "decisions" (Codec.list Codec.string))

            and! extend =
                Codec.case2
                    "extendBudget"
                    (fun increase grant -> Command.ExtendBudget(increase, grant))
                    (Field.required "increase" budget)
                    (Field.optional "grant" text)

            and! expireWall = Codec.case0 "expireWall" Command.ExpireWall

            and! complete =
                Codec.case2
                    "complete"
                    (fun output evidence -> Command.Complete(output, evidence))
                    (Field.withDefault "output" Json.Null Codec.json)
                    (Field.withDefault "evidence" [] (Codec.list evidence))

            and! fail = Codec.case1 "fail" Command.Fail (Field.required "reason" Codec.string)

            and! impossible =
                Codec.case1 "impossible" Command.Impossible (Field.required "evidence" (Codec.list evidence))

            and! cancel =
                Codec.case1 "cancel" Command.Cancel (Field.withDefault "reason" "" Codec.string)

            and! note =
                Codec.case2
                    "note"
                    (fun step text -> Command.Note(step, text))
                    (Field.optional "step" text)
                    (Field.required "text" text)

            return
                fun value ->
                    match value with
                    | Command.Create value -> create value
                    | Command.CreateFrom(run, origin, recorded) -> createFrom run origin recorded
                    | Command.StartStep value -> startStep value
                    | Command.StartChild(step, child) -> startChild step child
                    | Command.Charge(step, amount) -> charge step amount
                    | Command.WaitStep(step, reason) -> waitStep step reason
                    | Command.ResumeStep step -> resumeStep step
                    | Command.EndStep(step, outcome) -> endStep step outcome
                    | Command.ChildEnded(step, run, ended, spent) -> childEnded step run ended spent
                    | Command.Recover -> recover
                    | Command.Pause reason -> pause reason
                    | Command.Resume -> resume
                    | Command.Stick signal -> stick signal
                    | Command.Block decisions -> block decisions
                    | Command.ExtendBudget(increase, grant) -> extend increase grant
                    | Command.ExpireWall -> expireWall
                    | Command.Complete(output, evidence) -> complete output evidence
                    | Command.Fail reason -> fail reason
                    | Command.Impossible evidence -> impossible evidence
                    | Command.Cancel reason -> cancel reason
                    | Command.Note(step, text) -> note step text
        }
        |> Codec.describe "What one can tell a run."
        |> Codec.named "RunCommand"

    let event: Codec<Event> =
        Codec.union "kind" {
            let! created =
                Codec.case3
                    "created"
                    (fun run by at -> Event.Created(run, by, at))
                    (Field.required "run" spec)
                    (Field.required "by" attribution)
                    (Field.required "at" time)

            and! derived =
                Codec.case2
                    "derived"
                    (fun origin recorded -> Event.Derived(origin, recorded))
                    (Field.required "origin" origin)
                    (Field.withDefault "recorded" [] (Codec.list step))

            and! stepStarted =
                Codec.case3
                    "stepStarted"
                    (fun step attempt at -> Event.StepStarted(step, attempt, at))
                    (Field.required "step" stepStart)
                    (Field.required "attempt" (Codec.int |> Codec.atLeast 1))
                    (Field.required "at" time)

            and! childCarved =
                Codec.case3
                    "childCarved"
                    (fun step child allotment -> Event.ChildCarved(step, child, allotment))
                    (Field.required "step" text)
                    (Field.required "child" childSpec)
                    (Field.required "allotment" budget)

            and! charged =
                Codec.case2
                    "charged"
                    (fun step amount -> Event.Charged(step, amount))
                    (Field.required "step" text)
                    (Field.required "spend" spend)

            and! stepWaiting =
                Codec.case2
                    "stepWaiting"
                    (fun step reason -> Event.StepWaiting(step, reason))
                    (Field.required "step" text)
                    (Field.required "reason" Codec.string)

            and! stepResumed =
                Codec.case1 "stepResumed" Event.StepResumed (Field.required "step" text)

            and! stepEnded =
                Codec.case3
                    "stepEnded"
                    (fun step outcome at -> Event.StepEnded(step, outcome, at))
                    (Field.required "step" text)
                    (Field.required "outcome" stepOutcome)
                    (Field.required "at" time)

            and! childReported =
                Codec.case4
                    "childReported"
                    (fun step run ended spent -> Event.ChildReported(step, run, ended, spent))
                    (Field.required "step" text)
                    (Field.required "run" text)
                    (Field.required "end" runEnd)
                    (Field.required "spent" spend)

            and! inDoubt =
                Codec.case1 "stepInDoubt" Event.StepInDoubt (Field.required "step" text)

            and! stepCancelled =
                Codec.case1 "stepCancelled" Event.StepCancelled (Field.required "step" text)

            and! exhausted =
                Codec.case1
                    "budgetExhausted"
                    Event.BudgetExhausted
                    (Field.required "dimensions" (Codec.list dimension |> Codec.minItems 1))

            and! extended =
                Codec.case3
                    "budgetExtended"
                    (fun increase grant by -> Event.BudgetExtended(increase, grant, by))
                    (Field.required "increase" budget)
                    (Field.optional "grant" text)
                    (Field.required "by" attribution)

            and! paused =
                Codec.case2
                    "paused"
                    (fun reason by -> Event.Paused(reason, by))
                    (Field.required "reason" Codec.string)
                    (Field.required "by" attribution)

            and! resumed = Codec.case1 "resumed" Event.Resumed (Field.required "by" attribution)
            and! stuck = Codec.case1 "stuck" Event.Stuck (Field.required "signal" text)

            and! blocked =
                Codec.case1 "blocked" Event.Blocked (Field.required "decisions" (Codec.list text |> Codec.minItems 1))

            and! over =
                Codec.case3
                    "ended"
                    (fun ended by at -> Event.Ended(ended, by, at))
                    (Field.required "end" runEnd)
                    (Field.required "by" attribution)
                    (Field.required "at" time)

            and! noted =
                Codec.case3
                    "noted"
                    (fun step text at -> Event.Noted(step, text, at))
                    (Field.optional "step" text)
                    (Field.required "text" text)
                    (Field.required "at" time)

            return
                fun value ->
                    match value with
                    | Event.Created(run, by, at) -> created run by at
                    | Event.Derived(origin, recorded) -> derived origin recorded
                    | Event.StepStarted(step, attempt, at) -> stepStarted step attempt at
                    | Event.ChildCarved(step, child, allotment) -> childCarved step child allotment
                    | Event.Charged(step, amount) -> charged step amount
                    | Event.StepWaiting(step, reason) -> stepWaiting step reason
                    | Event.StepResumed step -> stepResumed step
                    | Event.StepEnded(step, outcome, at) -> stepEnded step outcome at
                    | Event.ChildReported(step, run, ended, spent) -> childReported step run ended spent
                    | Event.StepInDoubt step -> inDoubt step
                    | Event.StepCancelled step -> stepCancelled step
                    | Event.BudgetExhausted dimensions -> exhausted dimensions
                    | Event.BudgetExtended(increase, grant, by) -> extended increase grant by
                    | Event.Paused(reason, by) -> paused reason by
                    | Event.Resumed by -> resumed by
                    | Event.Stuck signal -> stuck signal
                    | Event.Blocked decisions -> blocked decisions
                    | Event.Ended(ended, by, at) -> over ended by at
                    | Event.Noted(step, text, at) -> noted step text at
        }
        |> Codec.describe "What happened to a run (version 1 of the run's event schema)."
        |> Codec.named "RunEvent"

    let state: Codec<RunState> =
        Codec.record {
            let! id = Codec.field "id" (fun (s: RunState) -> s.Id) Codec.string
            and! seq = Codec.field "seq" (fun s -> s.Seq) (Codec.int64 |> Codec.atLeast 0L)
            and! kind = Codec.field "kind" (fun s -> s.Kind) Codec.string
            and! title = Codec.field "title" (fun s -> s.Title) Codec.string
            and! input = Codec.defaultField "input" (fun s -> s.Input) Json.Null Codec.json
            and! status = Codec.field "status" (fun s -> s.Status) status
            and! budget = Codec.field "budget" (fun s -> s.Budget) budgetState
            and! parent = Codec.optionalField "parent" (fun s -> s.Parent) parentRef
            and! depth = Codec.field "depth" (fun s -> s.Depth) count
            and! maxDepth = Codec.field "maxDepth" (fun s -> s.MaxDepth) count
            and! steps = Codec.field "steps" (fun s -> s.Steps) (Codec.list step)
            and! createdAt = Codec.field "createdAt" (fun s -> s.CreatedAt) time
            and! endedAt = Codec.optionalField "endedAt" (fun s -> s.EndedAt) time
            and! origin = Codec.optionalField "origin" (fun s -> s.Origin) origin
            and! note = Codec.optionalField "note" (fun s -> s.Note) text

            return
                {
                    Id = id
                    Seq = seq
                    Kind = kind
                    Title = title
                    Input = input
                    Status = status
                    Budget = budget
                    Parent = parent
                    Depth = depth
                    MaxDepth = maxDepth
                    Steps = steps
                    CreatedAt = createdAt
                    EndedAt = endedAt
                    Origin = origin
                    Note = note
                }
        }
        |> Codec.describe "A run's state: the fold of its log."
        |> Codec.named "RunState"

    let drive: Codec<RunDrive> =
        Codec.record {
            let! run = Codec.field "run" (fun (d: RunDrive) -> d.Run) text

            and! recovering =
                Codec.defaultField "recovering" (fun d -> d.Recovering) [] (Codec.list text)

            return { Run = run; Recovering = recovering }
        }
        |> Codec.describe "What a run's program is told when it is started or woken."
        |> Codec.named "RunDrive"

    let childEnd: Codec<ChildEnd> =
        Codec.record {
            let! parent = Codec.field "parent" (fun (c: ChildEnd) -> c.Parent) parentRef
            and! run = Codec.field "run" (fun c -> c.Run) text
            and! ended = Codec.field "end" (fun c -> c.End) runEnd
            and! spent = Codec.field "spent" (fun c -> c.Spent) spend

            return
                {
                    Parent = parent
                    Run = run
                    End = ended
                    Spent = spent
                }
        }
        |> Codec.describe "What a run reports to its parent's step when it ends."
        |> Codec.named "ChildEnd"

    let intent: Codec<Intent> =
        Codec.union "kind" {
            let! driveIt = Codec.caseOf "drive" Intent.Drive drive
            and! armWall = Codec.case1 "armWall" Intent.ArmWall (Field.required "at" time)

            and! createChild =
                Codec.case1 "createChild" Intent.CreateChild (Field.required "run" spec)

            and! cancelWork = Codec.case0 "cancelWork" Intent.CancelWork

            and! cancelChild =
                Codec.case2
                    "cancelChild"
                    (fun run reason -> Intent.CancelChild(run, reason))
                    (Field.required "run" text)
                    (Field.required "reason" Codec.string)

            and! reportEnd = Codec.caseOf "reportEnd" Intent.ReportEnd childEnd

            return
                fun value ->
                    match value with
                    | Intent.Drive value -> driveIt value
                    | Intent.ArmWall at -> armWall at
                    | Intent.CreateChild value -> createChild value
                    | Intent.CancelWork -> cancelWork
                    | Intent.CancelChild(run, reason) -> cancelChild run reason
                    | Intent.ReportEnd value -> reportEnd value
        }
        |> Codec.describe "What a run asks its host to do."
        |> Codec.named "RunIntent"
