namespace Lem.Runs

/// How a step looks in a timeline (spec §19.3).
[<RequireQualifiedAccess>]
type TimelineMark =
    | Done
    | Failed
    | Skipped
    | Running
    | Waiting
    | Cancelled
    | InDoubt

    override this.ToString() =
        match this with
        | Done -> "done"
        | Failed -> "failed"
        | Skipped -> "skipped"
        | Running -> "running"
        | Waiting -> "waiting"
        | Cancelled -> "cancelled"
        | InDoubt -> "in doubt"

/// A row of a run's timeline: a step, at its depth in the tree of steps (and of child runs shown), with
/// what people read of it.
type TimelineRow =
    {
        /// The run the step is in (a child run's, for the steps of an expanded child).
        Run: string
        Step: string
        Depth: int
        Mark: TimelineMark
        Kind: string
        Label: string
        /// Why it waits, failed or was skipped; empty when done or running.
        Detail: string
        Attempt: int
        Usd: decimal
        StartedAt: int64
        EndedAt: int64 option
        /// Its child run (an agent, a goal, a sub workflow), if it has one.
        Child: string option
        /// Whether its child run's steps are shown under it.
        Expanded: bool
    }

    /// What identifies the row: its run and step.
    member this.Key = this.Run + "/" + this.Step

    override this.ToString() = $"{this.Key} {this.Mark} {this.Label}"

/// A run's steps as a timeline (spec §19.3): pure, from runs' states, so every client draws the same.
[<RequireQualifiedAccess>]
module RunTimeline =
    let private firstLine (text: string) =
        let line =
            match text.IndexOf '\n' with
            | -1 -> text.Trim()
            | i -> text.Substring(0, i).Trim()


        if line.Length > 120 then
            line.Substring(0, 119) + "…"
        else
            line

    /// How a step's status looks.
    let mark (status: StepStatus) : TimelineMark =
        match status with
        | StepStatus.Running -> TimelineMark.Running
        | StepStatus.Waiting _ -> TimelineMark.Waiting
        | StepStatus.Ended(StepOutcome.Done _) -> TimelineMark.Done
        | StepStatus.Ended(StepOutcome.Failed _) -> TimelineMark.Failed
        | StepStatus.Ended(StepOutcome.Skipped _) -> TimelineMark.Skipped
        | StepStatus.Cancelled -> TimelineMark.Cancelled
        | StepStatus.InDoubt -> TimelineMark.InDoubt

    /// What people read of a step's status beyond its mark.
    let detail (step: Step) : string =
        match step.Status with
        | StepStatus.Waiting reason -> firstLine reason
        | StepStatus.Ended(StepOutcome.Failed reason) -> firstLine reason
        | StepStatus.Ended(StepOutcome.Skipped reason) -> "skipped: " + firstLine reason
        | StepStatus.InDoubt -> "in doubt: the host stopped while it ran"
        | StepStatus.Cancelled -> "cancelled"
        | StepStatus.Running
        | StepStatus.Ended(StepOutcome.Done _) -> ""

    /// The rows of a run's steps, in the order they first started, children under their parents; a
    /// step's child run is shown under it when its key is in `expanded` and `lookup` has its state.
    let rec rowsAt
        (lookup: string -> RunState option)
        (expanded: Set<string>)
        (depth: int)
        (state: RunState)
        : TimelineRow list =
        let ids = state.Steps |> List.map _.Id |> Set.ofList

        let isRoot (step: Step) =
            match step.Parent with
            | None -> true
            | Some parent -> not (ids.Contains parent)

        let rec walk (depth: int) (steps: Step list) : TimelineRow list =
            steps
            |> List.collect (fun step ->
                let child = step.Child |> Option.map _.Run
                let key = state.Id + "/" + step.Id
                let isExpanded = child.IsSome && expanded.Contains key

                // A workflow's skipped node is a done step of kind `skip`, its reason in its output.
                let skippedNode =
                    match step.Kind, step.Status with
                    | "skip", StepStatus.Ended(StepOutcome.Done output) ->
                        match output with
                        | Lem.Contracts.Json.Object fields ->
                            match fields |> List.tryFind (fun (k, _) -> k = "skipped") with
                            | Some(_, Lem.Contracts.Json.String reason) -> Some reason
                            | _ -> Some ""
                        | _ -> Some ""
                    | _ -> None

                let row =
                    {
                        Run = state.Id
                        Step = step.Id
                        Depth = depth
                        Mark =
                            match skippedNode with
                            | Some _ -> TimelineMark.Skipped
                            | None -> mark step.Status
                        Kind = step.Kind
                        Label = step.Label
                        Detail =
                            match skippedNode with
                            | Some reason -> "skipped: " + firstLine reason
                            | None -> detail step
                        Attempt = step.Attempt
                        Usd = step.Spent.Usd
                        StartedAt = step.StartedAt
                        EndedAt = step.EndedAt
                        Child = child
                        Expanded = isExpanded
                    }

                let ofChild =
                    match child with
                    | Some run when isExpanded ->
                        match lookup run with
                        | Some childState -> rowsAt lookup expanded (depth + 1) childState
                        | None -> []
                    | _ -> []

                let children = state.Steps |> List.filter (fun s -> s.Parent = Some step.Id)

                row :: ofChild @ walk (depth + 1) children)

        walk depth (state.Steps |> List.filter isRoot)

    /// The rows of a run's timeline.
    let rows (lookup: string -> RunState option) (expanded: Set<string>) (state: RunState) : TimelineRow list =
        rowsAt lookup expanded 0 state

    /// Whether a run has ended, and how, in a word: what a run list shows.
    let status (state: RunState) : string =
        match state.Status with
        | RunStatus.New -> "new"
        | RunStatus.Active when state.Steps |> List.exists (fun s -> s.Status = StepStatus.Running) -> "running"
        | RunStatus.Active when Run.isWaiting state -> "waiting"
        | RunStatus.Active -> "active"
        | RunStatus.Paused _ -> "paused"
        | RunStatus.Stuck _ -> "stuck"
        | RunStatus.Blocked _ -> "blocked"
        | RunStatus.BudgetLimited _ -> "budget limited"
        | RunStatus.Ended(RunEnd.Complete _) -> "complete"
        | RunStatus.Ended(RunEnd.Failed _) -> "failed"
        | RunStatus.Ended(RunEnd.Cancelled _) -> "cancelled"
        | RunStatus.Ended(RunEnd.Impossible _) -> "impossible"
