namespace Lem.Runs

open Lem.Contracts
open Lem.Machines

/// The codes of a run's rejections (`Rejection.Code`), for clients and programs to match on.
[<RequireQualifiedAccess>]
module Rejections =
    /// The run has not been created.
    [<Literal>]
    let New = "run.new"

    [<Literal>]
    let Created = "run.created"

    /// A command that is malformed whatever the state (an empty id, a negative amount, …).
    [<Literal>]
    let Invalid = "run.invalid"

    [<Literal>]
    let Ended = "run.ended"

    /// Paused by a person: resume it first.
    [<Literal>]
    let Paused = "run.paused"

    /// Stuck or blocked: it starts no steps until it is resumed.
    [<Literal>]
    let NotActive = "run.not-active"

    /// Budget-limited: raise its budget first.
    [<Literal>]
    let Budget = "run.budget"

    /// The child would nest deeper than the run's `maxDepth`.
    [<Literal>]
    let TooDeep = "run.too-deep"

    [<Literal>]
    let UnknownStep = "run.unknown-step"

    /// The step is done: its recorded output is its answer, it never runs again.
    [<Literal>]
    let StepDone = "run.step-done"

    /// The step is running (or waiting).
    [<Literal>]
    let StepRunning = "run.step-running"

    /// The step is not running (or waiting).
    [<Literal>]
    let StepNotRunning = "run.step-not-running"

    /// The step has no such child run, or its end was reported already.
    [<Literal>]
    let UnknownChild = "run.unknown-child"

    /// Steps are running or waiting: the run cannot complete yet.
    [<Literal>]
    let Busy = "run.busy"

    /// Only a paused, stuck or blocked run resumes.
    [<Literal>]
    let NotPaused = "run.not-paused"

/// The run machine (spec §8.1; docs/modules/runs.md): pure, and shared with clients, which fold the
/// same events with `evolve`.
module Run =
    /// The kind of run streams: a run's stream is `run/<id>`.
    [<Literal>]
    let StreamKind = "run"

    /// How deep runs nest unless their creator says otherwise.
    [<Literal>]
    let DefaultMaxDepth = RunDefaults.MaxDepth

    /// How long a progress note may be (T304j), in characters, once trimmed.
    [<Literal>]
    let NoteMaxChars = 2000

    let stream (id: string) : StreamId = StreamId.create StreamKind id

    /// The state of an empty log.
    let initial: RunState =
        {
            Id = ""
            Seq = 0L
            Kind = ""
            Title = ""
            Input = Json.Null
            Status = RunStatus.New
            Budget = Budget.start 0L Budget.unlimited
            Parent = None
            Depth = 0
            MaxDepth = DefaultMaxDepth
            Steps = []
            CreatedAt = 0L
            EndedAt = None
            Origin = None
            Note = None
        }

    let tryStep (id: string) (state: RunState) : Step option =
        state.Steps |> List.tryFind (fun step -> step.Id = id)

    /// Whether a step's work is under way: running, or waiting for something outside the run.
    let isLive (step: Step) =
        match step.Status with
        | StepStatus.Running
        | StepStatus.Waiting _ -> true
        | _ -> false

    /// The recorded output of a step that is done: what answers it when the program runs again.
    let output (id: string) (state: RunState) : Json option =
        match tryStep id state with
        | Some {
                   Status = StepStatus.Ended(StepOutcome.Done output)
               } -> Some output
        | _ -> None

    /// The status clients show (spec §19.3): an active run whose live steps all wait is `waiting`.
    let isWaiting (state: RunState) =
        state.Status = RunStatus.Active
        && state.Steps |> List.exists isLive
        && state.Steps
           |> List.forall (fun step ->
               match step.Status with
               | StepStatus.Running -> false
               | _ -> true)

    let private updateStep (id: string) (update: Step -> Step) (state: RunState) : RunState =
        { state with
            Steps = state.Steps |> List.map (fun step -> if step.Id = id then update step else step)
        }

    let private withBudget (update: BudgetState -> BudgetState) (state: RunState) : RunState =
        { state with
            Budget = update state.Budget
        }

    /// Releases what a step still reserves, from the step and from the run.
    let private release (id: string) (state: RunState) : RunState =
        match tryStep id state with
        | Some step ->
            state
            |> withBudget (fun budget ->
                { budget with
                    Reserved = Spend.less budget.Reserved step.Reserved
                })
            |> updateStep id (fun step -> { step with Reserved = Spend.zero })
        | None -> state

    let private evolveStep (state: RunState) (event: Event) : RunState =
        match event with
        | Event.Created(spec, _, at) ->
            { state with
                Id = spec.Id
                Kind = spec.Kind
                Title = spec.Title
                Input = spec.Input
                Status = RunStatus.Active
                Budget = Budget.start at spec.Budget
                Parent = spec.Parent
                Depth = spec.Depth
                MaxDepth = spec.MaxDepth
                CreatedAt = at
            }
        | Event.Derived(origin, recorded) ->
            // Copied as recorded: they answer the program as they did there, and cost this run nothing.
            let copied =
                recorded
                |> List.map (fun step ->
                    { step with
                        Spent = Spend.zero
                        Reserved = Spend.zero
                        Seq = state.Seq + 1L
                    })

            { state with
                Origin = Some origin
                Steps = state.Steps @ copied
            }
        | Event.StepStarted(start, attempt, at) ->
            let started (spent: Spend) (note: string option) : Step =
                {
                    Id = start.Id
                    Parent = start.Parent
                    Kind = start.Kind
                    Label = start.Label
                    Input = start.Input
                    Attempt = attempt
                    Status = StepStatus.Running
                    Spent = Spend.add spent Spend.step
                    Reserved = start.Reserve
                    Child = None
                    StartedAt = at
                    EndedAt = None
                    Seq = state.Seq + 1L
                    Note = note
                }

            let steps =
                match tryStep start.Id state with
                | Some earlier ->
                    state.Steps
                    |> List.map (fun step ->
                        if step.Id = start.Id then
                            started earlier.Spent earlier.Note
                        else
                            step)
                | None -> state.Steps @ [ started Spend.zero None ]

            { state with Steps = steps }
            |> withBudget (fun budget ->
                { budget with
                    Spent = Spend.add budget.Spent Spend.step
                    Reserved = Spend.add budget.Reserved start.Reserve
                })
        | Event.ChildCarved(id, child, allotment) ->
            let reserved = Budget.reservation allotment

            state
            |> updateStep id (fun step ->
                { step with
                    Child =
                        Some
                            {
                                Spec = child
                                Allotment = allotment
                                End = None
                            }
                    Reserved = Spend.add step.Reserved reserved
                })
            |> withBudget (fun budget ->
                { budget with
                    Reserved = Spend.add budget.Reserved reserved
                })
        | Event.Charged(id, spend) ->
            match tryStep id state with
            | Some step ->
                let left = Spend.less step.Reserved spend
                let freed = Spend.less step.Reserved left

                state
                |> updateStep id (fun step ->
                    { step with
                        Spent = Spend.add step.Spent spend
                        Reserved = left
                    })
                |> withBudget (fun budget ->
                    { budget with
                        Spent = Spend.add budget.Spent spend
                        Reserved = Spend.less budget.Reserved freed
                    })
            | None -> state
        | Event.StepWaiting(id, reason) ->
            state
            |> updateStep id (fun step ->
                { step with
                    Status = StepStatus.Waiting reason
                })
        | Event.StepResumed id ->
            state
            |> updateStep id (fun step ->
                { step with
                    Status = StepStatus.Running
                })
        | Event.StepEnded(id, outcome, at) ->
            state
            |> release id
            |> updateStep id (fun step ->
                { step with
                    Status = StepStatus.Ended outcome
                    EndedAt = Some at
                })
        | Event.ChildReported(id, _, ended, _) ->
            state
            |> updateStep id (fun step ->
                { step with
                    Child = step.Child |> Option.map (fun child -> { child with End = Some ended })
                })
        | Event.StepInDoubt id ->
            state
            |> release id
            |> updateStep id (fun step ->
                { step with
                    Status = StepStatus.InDoubt
                })
        | Event.StepCancelled id ->
            state
            |> release id
            |> updateStep id (fun step ->
                { step with
                    Status = StepStatus.Cancelled
                })
        | Event.BudgetExhausted dimensions ->
            { state with
                Status = RunStatus.BudgetLimited dimensions
            }
        | Event.BudgetExtended(increase, _, _) ->
            state
            |> withBudget (fun budget ->
                { budget with
                    Limits = Budget.raise increase budget.Limits
                    Deadline =
                        match budget.Deadline, increase.WallSeconds with
                        | Some deadline, Some seconds -> Some(deadline + seconds * Budget.microsPerSecond)
                        | deadline, _ -> deadline
                })
        | Event.Paused(reason, _) ->
            { state with
                Status = RunStatus.Paused reason
            }
        | Event.Resumed _ -> { state with Status = RunStatus.Active }
        | Event.Stuck signal ->
            { state with
                Status = RunStatus.Stuck signal
            }
        | Event.Blocked decisions ->
            { state with
                Status = RunStatus.Blocked decisions
            }
        | Event.Ended(ended, _, at) ->
            { state with
                Status = RunStatus.Ended ended
                EndedAt = Some at
            }
        | Event.Noted(step, text, _) ->
            let noted = { state with Note = Some text }

            match step with
            | Some id -> noted |> updateStep id (fun step -> { step with Note = Some text })
            | None -> noted

    /// Applies one event (pure and total: it accepts every event `handle` ever decided).
    let evolve (state: RunState) (event: Event) : RunState =
        { evolveStep state event with
            Seq = state.Seq + 1L
        }

    /// The events decided so far (newest first) and the state after them.
    type private Draft =
        {
            State: RunState
            Events: Event list
        }

        override this.ToString() =
            "Draft(" + string this.Events.Length + " events)"

    let private emit (event: Event) (draft: Draft) : Draft =
        {
            State = evolve draft.State event
            Events = event :: draft.Events
        }

    let private finish (draft: Draft) : Result<Event list, Rejection> = Ok(List.rev draft.Events)

    let private reject (code: string) (message: string) : Result<Event list, Rejection> =
        Error(Rejection.create code message)

    let private blank (text: string) = text.Trim() = ""

    /// The dimensions a run cannot go on in at `at`: those that ran out, and the steps when none is left.
    let private outOf (at: int64) (budget: BudgetState) : Dimension list =
        let steps =
            match (Budget.available budget).Steps with
            | Some steps when steps <= 0 -> [ Dimension.Steps ]
            | _ -> []

        Budget.exhausted at budget @ steps

    /// After a charge: the run is budget-limited in every dimension that ran out, if one newly did.
    let private checkSpending (at: int64) (draft: Draft) : Draft =
        let ran = Budget.exhausted at draft.State.Budget

        match draft.State.Status with
        | RunStatus.Active when not ran.IsEmpty -> emit (Event.BudgetExhausted ran) draft
        | RunStatus.BudgetLimited limited ->
            let all =
                limited
                @ (ran |> List.filter (fun dimension -> not (List.contains dimension limited)))

            if all.Length > limited.Length then
                emit (Event.BudgetExhausted all) draft
            else
                draft
        | _ -> draft

    /// Whether a new step may start now: the run is active and the step is not live or done.
    let private canStart (state: RunState) (start: StepStart) : Result<int, Rejection> =
        let fail code message = Error(Rejection.create code message)

        if blank start.Id || blank start.Kind then
            fail Rejections.Invalid "A step needs an id and a kind."
        elif not (Spend.isValid start.Reserve) then
            fail Rejections.Invalid "A step cannot reserve a negative amount."
        else
            match start.Parent with
            | Some parent when (tryStep parent state).IsNone || parent = start.Id ->
                fail Rejections.UnknownStep ("The run has no step " + parent + " to start a step under.")
            | _ ->
                match state.Status with
                | RunStatus.Paused _ -> fail Rejections.Paused "The run is paused: resume it first."
                | RunStatus.BudgetLimited _ -> fail Rejections.Budget "The run used its budget: raise it first."
                | RunStatus.Stuck _
                | RunStatus.Blocked _ -> fail Rejections.NotActive ("The run is " + string state.Status + ".")
                | _ ->
                    match tryStep start.Id state with
                    | Some step when isLive step -> fail Rejections.StepRunning ("Step " + start.Id + " is running.")
                    | Some {
                               Status = StepStatus.Ended(StepOutcome.Done _)
                           }
                    | Some {
                               Status = StepStatus.Ended(StepOutcome.Skipped _)
                           } -> fail Rejections.StepDone ("Step " + start.Id + " is done: read its recorded output.")
                    | Some step -> Ok(step.Attempt + 1)
                    | None -> Ok 1

    /// The dimensions that cannot cover a step reserving `reserve` (and one step) at `at`.
    let private shortFor (at: int64) (reserve: Spend) (budget: BudgetState) : Dimension list =
        let short = Budget.short budget (Spend.add reserve Spend.step)

        let wall =
            match budget.Deadline with
            | Some deadline when at >= deadline -> [ Dimension.Wall ]
            | _ -> []

        short @ wall

    /// A child needs something left in every dimension the parent limits, after its step.
    let private emptyFor (budget: BudgetState) : Dimension list =
        let left = Budget.available budget

        [
            match left.Usd with
            | Some usd when usd <= 0m -> Dimension.Usd
            | _ -> ()
            match left.Tokens with
            | Some tokens when tokens <= 0L -> Dimension.Tokens
            | _ -> ()
            match left.Steps with
            | Some steps when steps <= 0 -> Dimension.Steps
            | _ -> ()
        ]

    let private liveStep (id: string) (state: RunState) : Result<Step, Rejection> =
        match tryStep id state with
        | None -> Error(Rejection.create Rejections.UnknownStep ("The run has no step " + id + "."))
        | Some step when isLive step -> Ok step
        | Some _ -> Error(Rejection.create Rejections.StepNotRunning ("Step " + id + " is not running."))

    /// Cancels every live step.
    let private cancelLive (draft: Draft) : Draft =
        draft.State.Steps
        |> List.filter isLive
        |> List.fold (fun draft step -> emit (Event.StepCancelled step.Id) draft) draft

    let private validEvidence (evidence: Evidence list) =
        evidence |> List.forall (fun item -> not (blank item.Kind))

    /// A child's end as the outcome of the step it did the work of.
    let private outcomeOf (ended: RunEnd) : StepOutcome =
        match ended with
        | RunEnd.Complete(output, _) -> StepOutcome.Done output
        | RunEnd.Failed reason -> StepOutcome.Failed reason
        | RunEnd.Impossible _ -> StepOutcome.Failed "impossible"
        | RunEnd.Cancelled reason -> StepOutcome.Failed("cancelled: " + reason)

    /// (A command that does not survive its JSON was not sent by a client, which only sends JSON.)
    let private canonical (command: Command) : Result<Command, Rejection> =
        match Lem.Runs.Codecs.command.Decode(Json.canonicalize (Lem.Runs.Codecs.command.Encode command)) with
        | Ok command -> Ok command
        | Error issues -> Error(Rejection.create Rejections.Invalid (Issue.renderAtMost 5 issues))

    let private decide (state: RunState) (sent: RunCommand) : Result<Event list, Rejection> =
        let by = sent.By
        let at = sent.At
        let draft = { State = state; Events = [] }

        let invalidSpec (spec: RunSpec) : string option =
            if blank spec.Id || blank spec.Kind then
                Some "A run needs an id and a kind."
            elif not (Budget.isValid spec.Budget) then
                Some "A budget cannot be negative."
            elif spec.Depth < 0 || spec.MaxDepth < spec.Depth then
                Some "A run's depth is between 0 and its max depth."
            elif (spec.Depth = 0) <> spec.Parent.IsNone then
                Some "A run has a parent exactly when its depth is more than 0."
            else
                None

        match state.Status, sent.Command with
        | RunStatus.New, Command.Create spec ->
            match invalidSpec spec with
            | Some problem -> reject Rejections.Invalid problem
            | None -> draft |> emit (Event.Created(spec, by, at)) |> finish
        | RunStatus.New, Command.CreateFrom(spec, origin, recorded) ->
            // A copied step is over: done or skipped, and its child run (if it has one) ended too.
            let over (step: Step) =
                step.Child |> Option.forall _.End.IsSome
                && match step.Status with
                   | StepStatus.Ended(StepOutcome.Done _)
                   | StepStatus.Ended(StepOutcome.Skipped _) -> true
                   | _ -> false

            match invalidSpec spec with
            | Some problem -> reject Rejections.Invalid problem
            | None when spec.Parent.IsSome -> reject Rejections.Invalid "Only a root run is made from another."
            | None when blank origin.Run || origin.Run = spec.Id ->
                reject Rejections.Invalid "A run is made from another run."
            | None when not (recorded |> List.forall over) ->
                reject Rejections.Invalid "Only steps that are done or skipped, and whose child runs ended, are copied."
            | None when (recorded |> List.map _.Id |> List.distinct).Length <> recorded.Length ->
                reject Rejections.Invalid "Copied steps have ids of their own."
            | None ->
                draft
                |> emit (Event.Created(spec, by, at))
                |> emit (Event.Derived(origin, recorded))
                |> finish
        | RunStatus.New, _ -> reject Rejections.New "The run has not been created."
        | _, Command.Create _
        | _, Command.CreateFrom _ -> reject Rejections.Created "The run has been created already."
        | _, Command.Charge(id, spend) ->
            if not (Spend.isValid spend) then
                reject Rejections.Invalid "A charge cannot be negative."
            elif (tryStep id state).IsNone then
                reject Rejections.UnknownStep ("The run has no step " + id + ".")
            else
                draft |> emit (Event.Charged(id, spend)) |> checkSpending at |> finish
        | _, Command.ChildEnded(id, run, ended, spent) ->
            match tryStep id state with
            | Some({ Child = Some child } as step) when child.Run = run && child.End.IsNone ->
                if not (Spend.isValid spent) then
                    reject Rejections.Invalid "A charge cannot be negative."
                else
                    draft
                    |> emit (Event.ChildReported(id, run, ended, spent))
                    |> emit (Event.Charged(id, spent))
                    |> fun draft ->
                        if isLive step then
                            emit (Event.StepEnded(id, outcomeOf ended, at)) draft
                        else
                            draft
                    |> checkSpending at
                    |> finish
            | _ -> reject Rejections.UnknownChild ("Step " + id + " has no child run " + run + " still going.")
        | RunStatus.Ended _, _ -> reject Rejections.Ended "The run has ended."
        | _, Command.Note(step, text) ->
            let text = text.Trim()

            if text = "" then
                reject Rejections.Invalid "A note says something."
            elif text.Length > NoteMaxChars then
                reject Rejections.Invalid ("A note is at most " + string NoteMaxChars + " characters.")
            else
                match step with
                | Some id when (tryStep id state).IsNone ->
                    reject Rejections.UnknownStep ("The run has no step " + id + ".")
                | _ -> draft |> emit (Event.Noted(step, text, at)) |> finish
        | _, Command.StartStep start ->
            match canStart state start with
            | Error rejection -> Error rejection
            | Ok attempt ->
                match shortFor at start.Reserve state.Budget with
                | [] -> draft |> emit (Event.StepStarted(start, attempt, at)) |> finish
                | short -> draft |> emit (Event.BudgetExhausted short) |> finish
        | _, Command.StartChild(start, child) ->
            if blank child.Run || child.Run = state.Id || blank child.Kind then
                reject Rejections.Invalid "A child run needs an id of its own and a kind."
            elif not (Budget.isValid child.Budget) then
                reject Rejections.Invalid "A budget cannot be negative."
            elif state.Depth + 1 > state.MaxDepth then
                reject
                    Rejections.TooDeep
                    ("Runs nest at most "
                     + string state.MaxDepth
                     + " deep; this one is at depth "
                     + string state.Depth
                     + ".")
            else
                match canStart state start with
                | Error rejection -> Error rejection
                | Ok attempt ->
                    match shortFor at start.Reserve state.Budget with
                    | [] ->
                        let started = draft |> emit (Event.StepStarted(start, attempt, at))

                        match emptyFor started.State.Budget with
                        | [] ->
                            let allotment = Budget.carve at child.Budget started.State.Budget
                            started |> emit (Event.ChildCarved(start.Id, child, allotment)) |> finish
                        | empty -> draft |> emit (Event.BudgetExhausted empty) |> finish
                    | short -> draft |> emit (Event.BudgetExhausted short) |> finish
        | _, Command.WaitStep(id, reason) ->
            match liveStep id state with
            | Error rejection -> Error rejection
            | Ok step when step.Status = StepStatus.Running -> draft |> emit (Event.StepWaiting(id, reason)) |> finish
            | Ok _ -> reject Rejections.StepNotRunning ("Step " + id + " waits already.")
        | _, Command.ResumeStep id ->
            match liveStep id state with
            | Error rejection -> Error rejection
            | Ok { Status = StepStatus.Waiting _ } -> draft |> emit (Event.StepResumed id) |> finish
            | Ok _ -> reject Rejections.StepRunning ("Step " + id + " is not waiting.")
        | _, Command.EndStep(id, outcome) ->
            match liveStep id state with
            | Error rejection -> Error rejection
            | Ok _ -> draft |> emit (Event.StepEnded(id, outcome, at)) |> finish
        | _, Command.Recover ->
            state.Steps
            |> List.filter (fun step -> step.Status = StepStatus.Running && step.Child.IsNone)
            |> List.fold (fun draft step -> emit (Event.StepInDoubt step.Id) draft) draft
            |> finish
        | RunStatus.Active, Command.Pause reason -> draft |> emit (Event.Paused(reason, by)) |> finish
        | RunStatus.Paused _, Command.Pause _ -> reject Rejections.Paused "The run is paused already."
        | _, Command.Pause _ -> reject Rejections.NotActive ("The run is " + string state.Status + ".")
        | (RunStatus.Paused _ | RunStatus.Stuck _ | RunStatus.Blocked _), Command.Resume ->
            draft |> emit (Event.Resumed by) |> finish
        | RunStatus.BudgetLimited _, Command.Resume ->
            reject Rejections.Budget "The run used its budget: raise it to go on."
        | _, Command.Resume -> reject Rejections.NotPaused "The run is not paused, stuck or blocked."
        | RunStatus.Active, Command.Stick signal ->
            if blank signal then
                reject Rejections.Invalid "A stuck run says which signal stopped it."
            else
                draft |> emit (Event.Stuck signal) |> finish
        | RunStatus.Active, Command.Block decisions ->
            if decisions.IsEmpty || decisions |> List.exists blank then
                reject Rejections.Invalid "A blocked run names the decisions it waits for."
            else
                draft |> emit (Event.Blocked decisions) |> finish
        | _, Command.Stick _
        | _, Command.Block _ -> reject Rejections.NotActive ("The run is " + string state.Status + ".")
        | _, Command.ExtendBudget(increase, grant) ->
            if not (Budget.isValid increase) || increase = Budget.unlimited then
                reject Rejections.Invalid "A raise names amounts of zero or more in some dimension."
            else
                let raised = draft |> emit (Event.BudgetExtended(increase, grant, by))

                match state.Status with
                | RunStatus.BudgetLimited _ ->
                    match outOf at raised.State.Budget with
                    | [] -> raised |> emit (Event.Resumed by) |> finish
                    | still -> raised |> emit (Event.BudgetExhausted still) |> finish
                | _ -> finish raised
        | _, Command.ExpireWall ->
            match state.Budget.Deadline, state.Status with
            | Some deadline, RunStatus.Active when at >= deadline ->
                draft |> emit (Event.BudgetExhausted [ Dimension.Wall ]) |> finish
            | Some deadline, RunStatus.BudgetLimited limited when
                at >= deadline && not (List.contains Dimension.Wall limited)
                ->
                draft |> emit (Event.BudgetExhausted(limited @ [ Dimension.Wall ])) |> finish
            | _ -> finish draft
        | _, Command.Complete(output, evidence) ->
            if not (validEvidence evidence) then
                reject Rejections.Invalid "Evidence needs a kind."
            elif state.Steps |> List.exists isLive then
                reject Rejections.Busy "Steps are still running or waiting."
            else
                draft |> emit (Event.Ended(RunEnd.Complete(output, evidence), by, at)) |> finish
        | _, Command.Fail reason ->
            draft
            |> cancelLive
            |> emit (Event.Ended(RunEnd.Failed reason, by, at))
            |> finish
        | _, Command.Impossible evidence ->
            if evidence.IsEmpty || not (validEvidence evidence) then
                reject Rejections.Invalid "An impossible run says why, with evidence."
            else
                draft
                |> cancelLive
                |> emit (Event.Ended(RunEnd.Impossible evidence, by, at))
                |> finish
        | _, Command.Cancel reason ->
            draft
            |> cancelLive
            |> emit (Event.Ended(RunEnd.Cancelled reason, by, at))
            |> finish

    /// Decides what a command means in a state (pure): the events to append, or a rejection.
    let handle (state: RunState) (sent: RunCommand) : Result<Event list, Rejection> =
        match canonical sent.Command with
        | Error rejection -> Error rejection
        | Ok command -> decide state { sent with Command = command }

    let private drive (state: RunState) (recovering: string list) : Intent =
        Intent.Drive
            {
                Run = state.Id
                Recovering = recovering
            }

    /// The children still going: their steps' child runs that have not reported an end.
    let private goingChildren (state: RunState) : (Step * ChildRun) list =
        state.Steps
        |> List.choose (fun step ->
            match step.Child with
            | Some child when child.End.IsNone -> Some(step, child)
            | _ -> None)

    let private childSpec (state: RunState) (step: string) (child: ChildSpec) (allotment: Budget) : RunSpec =
        {
            Id = child.Run
            Kind = child.Kind
            Title = child.Title
            Input = child.Input
            Budget = allotment
            Parent = Some { Run = state.Id; Step = step }
            Depth = state.Depth + 1
            MaxDepth = state.MaxDepth
        }

    let private ending (state: RunState) (ended: RunEnd) : Intent list =
        let cancel =
            match ended with
            | RunEnd.Complete _ -> []
            | _ ->
                Intent.CancelWork
                :: (goingChildren state
                    |> List.map (fun (_, child) ->
                        Intent.CancelChild(child.Run, "the parent run ended: " + string ended)))

        let report =
            match state.Parent with
            | Some parent ->
                [
                    Intent.ReportEnd
                        {
                            Parent = parent
                            Run = state.Id
                            End = ended
                            Spent = state.Budget.Spent
                        }
                ]
            | None -> []

        cancel @ report

    /// What should happen after an event, given the state after it.
    let react (state: RunState) (event: Event) : Intent list =
        match event with
        | Event.Created _ ->
            drive state []
            :: (state.Budget.Deadline |> Option.map Intent.ArmWall |> Option.toList)
        | Event.Resumed _ -> [ drive state [] ]
        | Event.BudgetExtended(increase, _, _) when increase.WallSeconds.IsSome ->
            state.Budget.Deadline |> Option.map Intent.ArmWall |> Option.toList
        | Event.ChildCarved(step, child, allotment) -> [ Intent.CreateChild(childSpec state step child allotment) ]
        | Event.Ended(ended, _, _) -> ending state ended
        | _ -> []

    /// What a run's actor picks up when it starts on a log: the program is driven again (it resumes by
    /// replay, with the steps that were running in doubt), the wall timer is armed again, children
    /// still being created are asked for again, and an end is reported again (keys make each harmless).
    let recover (state: RunState) : Intent list =
        match state.Status with
        | RunStatus.New -> []
        | RunStatus.Ended ended -> ending state ended
        | _ ->
            let recovering =
                state.Steps
                |> List.filter (fun step -> step.Status = StepStatus.Running && step.Child.IsNone)
                |> List.map _.Id

            let children =
                goingChildren state
                |> List.filter (fun (step, _) -> isLive step)
                |> List.map (fun (step, child) ->
                    Intent.CreateChild(childSpec state step.Id child.Spec child.Allotment))

            (drive state recovering
             :: (state.Budget.Deadline |> Option.map Intent.ArmWall |> Option.toList))
            @ children

    /// The run machine.
    let machine: Machine<RunCommand, Event, RunState, Intent> =
        {
            Initial = initial
            Evolve = evolve
            Handle = handle
            React = react
        }
