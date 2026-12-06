namespace Lem.Runs

// A run's commands, events, state and intents (spec §8.1, §19.3). Plain data shared with clients: they
// fold the same events with the same `Run.evolve` (Fable), so this file uses FSharp.Core, Lem.Machines
// and Lem.Contracts' `Json` only. Times are microseconds since the Unix epoch (`int64`), as in the event
// store's envelopes.

open Lem.Contracts
open Lem.Machines

/// A dimension of a run's budget.
[<RequireQualifiedAccess>]
type Dimension =
    /// US dollars spent on models and paid services.
    | Usd
    /// Model tokens, input and output.
    | Tokens
    /// Steps started.
    | Steps
    /// Wall-clock time since the run was created.
    | Wall

    override this.ToString() =
        match this with
        | Usd -> "usd"
        | Tokens -> "tokens"
        | Steps -> "steps"
        | Wall -> "wall"

/// A run's limits: at most this much, per dimension; `None` is no limit.
type Budget =
    {
        Usd: decimal option
        Tokens: int64 option
        Steps: int option
        /// Seconds of wall-clock time from the run's creation.
        WallSeconds: int64 option
    }

    override this.ToString() =
        let part (name: string) (value: string option) =
            match value with
            | Some value when name = "$" -> [ name + value ]
            | Some value -> [ name + " " + value ]
            | None -> []

        let parts =
            part "$" (this.Usd |> Option.map string)
            @ part "tokens" (this.Tokens |> Option.map string)
            @ part "steps" (this.Steps |> Option.map string)
            @ part "wall" (this.WallSeconds |> Option.map (fun seconds -> string seconds + "s"))

        match parts with
        | [] -> "unlimited"
        | parts -> String.concat ", " parts

/// What was spent or reserved: an amount per countable dimension (wall-clock time is counted from
/// times instead).
type Spend =
    {
        Usd: decimal
        Tokens: int64
        Steps: int
    }

    override this.ToString() =
        "$"
        + string this.Usd
        + ", "
        + string this.Tokens
        + " tokens, "
        + string this.Steps
        + " steps"

/// A run's budget as it stands: its limits, what it spent, and what running steps and child runs have
/// reserved and not spent yet. What is available is `limit - spent - reserved`.
type BudgetState =
    {
        Limits: Budget
        Spent: Spend
        Reserved: Spend
        /// When the wall-clock budget runs out (microseconds since the epoch), if it has one.
        Deadline: int64 option
    }

    override this.ToString() =
        string this.Limits
        + " (spent "
        + string this.Spent
        + ", reserved "
        + string this.Reserved
        + ")"

/// Amounts spent or reserved.
[<RequireQualifiedAccess>]
module Spend =
    let zero: Spend = { Usd = 0m; Tokens = 0L; Steps = 0 }

    /// One step and nothing else: what every step reserves.
    let step: Spend = { zero with Steps = 1 }

    let add (a: Spend) (b: Spend) : Spend =
        {
            Usd = a.Usd + b.Usd
            Tokens = a.Tokens + b.Tokens
            Steps = a.Steps + b.Steps
        }

    /// `a - b`, never below zero in any dimension: what is left of a reservation once `b` was spent.
    let less (a: Spend) (b: Spend) : Spend =
        {
            Usd = max 0m (a.Usd - b.Usd)
            Tokens = max 0L (a.Tokens - b.Tokens)
            Steps = max 0 (a.Steps - b.Steps)
        }

    /// Whether every amount is zero or more.
    let isValid (spend: Spend) =
        spend.Usd >= 0m && spend.Tokens >= 0L && spend.Steps >= 0

    let isZero (spend: Spend) = spend = zero

/// Limits, and what is available under them.
[<RequireQualifiedAccess>]
module Budget =
    let unlimited: Budget =
        {
            Usd = None
            Tokens = None
            Steps = None
            WallSeconds = None
        }

    let microsPerSecond = 1_000_000L

    /// Whether every limit is zero or more.
    let isValid (budget: Budget) =
        (budget.Usd |> Option.forall (fun usd -> usd >= 0m))
        && (budget.Tokens |> Option.forall (fun tokens -> tokens >= 0L))
        && (budget.Steps |> Option.forall (fun steps -> steps >= 0))
        && (budget.WallSeconds |> Option.forall (fun seconds -> seconds >= 0L))

    /// The limits raised by an increase; a dimension with no limit keeps none.
    let raise (increase: Budget) (limits: Budget) : Budget =
        let up (limit: 'T option) (more: 'T option) (plus: 'T -> 'T -> 'T) =
            match limit, more with
            | Some limit, Some more -> Some(plus limit more)
            | limit, _ -> limit

        {
            Usd = up limits.Usd increase.Usd (+)
            Tokens = up limits.Tokens increase.Tokens (+)
            Steps = up limits.Steps increase.Steps (+)
            WallSeconds = up limits.WallSeconds increase.WallSeconds (+)
        }

    /// A run's budget when it is created at `at`.
    let start (at: int64) (limits: Budget) : BudgetState =
        {
            Limits = limits
            Spent = Spend.zero
            Reserved = Spend.zero
            Deadline = limits.WallSeconds |> Option.map (fun seconds -> at + seconds * microsPerSecond)
        }

    /// What is available in each countable dimension: `limit - spent - reserved` (`None`: no limit).
    let available (state: BudgetState) : Budget =
        let left (limit: 'T option) (spent: 'T) (reserved: 'T) (minus: 'T -> 'T -> 'T) =
            limit |> Option.map (fun limit -> minus (minus limit spent) reserved)

        {
            Usd = left state.Limits.Usd state.Spent.Usd state.Reserved.Usd (-)
            Tokens = left state.Limits.Tokens state.Spent.Tokens state.Reserved.Tokens (-)
            Steps = left state.Limits.Steps state.Spent.Steps state.Reserved.Steps (-)
            WallSeconds = None
        }

    /// The seconds of wall-clock time left at `at` (`None`: no limit), never below zero.
    let timeLeft (at: int64) (state: BudgetState) : int64 option =
        state.Deadline
        |> Option.map (fun deadline -> max 0L ((deadline - at) / microsPerSecond))

    /// The countable dimensions in which reserving `amount` more would exceed a limit.
    let short (state: BudgetState) (amount: Spend) : Dimension list =
        let left = available state

        [
            match left.Usd with
            | Some usd when amount.Usd > usd -> Dimension.Usd
            | _ -> ()
            match left.Tokens with
            | Some tokens when amount.Tokens > tokens -> Dimension.Tokens
            | _ -> ()
            match left.Steps with
            | Some steps when amount.Steps > steps -> Dimension.Steps
            | _ -> ()
        ]

    /// The dimensions that ran out at `at`: dollars and tokens spent up to their limit, and the wall
    /// clock past its deadline. (Steps run out when one cannot start: `short`.)
    let exhausted (at: int64) (state: BudgetState) : Dimension list =
        [
            match state.Limits.Usd with
            | Some usd when state.Spent.Usd >= usd -> Dimension.Usd
            | _ -> ()
            match state.Limits.Tokens with
            | Some tokens when state.Spent.Tokens >= tokens -> Dimension.Tokens
            | _ -> ()
            match state.Deadline with
            | Some deadline when at >= deadline -> Dimension.Wall
            | _ -> ()
        ]

    let private capOf (asked: 'T option) (left: 'T option) (floor: 'T -> 'T) : 'T option =
        match asked, left with
        | Some asked, Some left -> Some(min asked (floor left))
        | None, Some left -> Some(floor left)
        | asked, None -> asked

    /// What a child that asks for `asked` gets out of a parent's budget at `at`: in each dimension, what
    /// it asks for capped by what the parent has available, or all of that when it asks for no limit. A
    /// dimension the parent does not limit stays as asked.
    let carve (at: int64) (asked: Budget) (parent: BudgetState) : Budget =
        let left = available parent

        {
            Usd = capOf asked.Usd left.Usd (max 0m)
            Tokens = capOf asked.Tokens left.Tokens (max 0L)
            Steps = capOf asked.Steps left.Steps (max 0)
            WallSeconds = capOf asked.WallSeconds (timeLeft at parent) (max 0L)
        }

    /// The amounts of an allotment that a parent reserves for it: its countable limits (none where it
    /// has no limit, since the parent then limits nothing there).
    let reservation (allotment: Budget) : Spend =
        {
            Usd = defaultArg allotment.Usd 0m
            Tokens = defaultArg allotment.Tokens 0L
            Steps = defaultArg allotment.Steps 0
        }

/// A piece of evidence a result points to (spec §4.1): what was checked and what it showed.
type Evidence =
    {
        Kind: string
        Summary: string
        /// Details for tools; `null` for none.
        Detail: Json
    }

    override this.ToString() = this.Kind + ": " + this.Summary

/// How a run ended.
[<RequireQualifiedAccess>]
type RunEnd =
    /// Its work is done and checked.
    | Complete of output: Json * evidence: Evidence list
    | Failed of reason: string
    /// It cannot be done, with the evidence that says why (spec §8.2).
    | Impossible of evidence: Evidence list
    | Cancelled of reason: string

    override this.ToString() =
        match this with
        | Complete(_, evidence) -> "complete (" + string evidence.Length + " evidence)"
        | Failed reason -> "failed: " + reason
        | Impossible evidence -> "impossible (" + string evidence.Length + " evidence)"
        | Cancelled reason -> "cancelled: " + reason

/// Where a run is (spec §19.3). Only an `Active` run starts steps.
[<RequireQualifiedAccess>]
type RunStatus =
    | New
    | Active
    /// A person paused it.
    | Paused of reason: string
    /// A stop rule fired (spec §8.2): the signal says which.
    | Stuck of signal: string
    /// It waits for these decisions.
    | Blocked of decisions: string list
    /// It used up these dimensions of its budget; raising the budget is a grant.
    | BudgetLimited of dimensions: Dimension list
    | Ended of RunEnd

    override this.ToString() =
        match this with
        | New -> "new"
        | Active -> "active"
        | Paused reason -> "paused: " + reason
        | Stuck signal -> "stuck: " + signal
        | Blocked decisions -> "blocked on " + String.concat ", " decisions
        | BudgetLimited dimensions -> "budget limited (" + (dimensions |> List.map string |> String.concat ", ") + ")"
        | Ended ended -> string ended

/// How a step ended.
[<RequireQualifiedAccess>]
type StepOutcome =
    /// It did its work: this output answers the step whenever the program runs again.
    | Done of output: Json
    | Failed of reason: string
    | Skipped of reason: string

    override this.ToString() =
        match this with
        | Done output -> "done " + Json.serialize output
        | Failed reason -> "failed: " + reason
        | Skipped reason -> "skipped: " + reason

[<RequireQualifiedAccess>]
type StepStatus =
    | Running
    /// It waits for something outside the run: a gate, an answer, a timer.
    | Waiting of reason: string
    | Ended of StepOutcome
    /// The run was cancelled while it ran.
    | Cancelled
    /// It was running when the host stopped: whether its work happened is not known.
    | InDoubt

    override this.ToString() =
        match this with
        | Running -> "running"
        | Waiting reason -> "waiting: " + reason
        | Ended outcome -> string outcome
        | Cancelled -> "cancelled"
        | InDoubt -> "in doubt"

/// A step as the program starts it.
type StepStart =
    {
        /// Unique in the run, derived from the program's structure (`fix`, `fix/iter-3`), so a program that
        /// runs again names the same steps.
        Id: string
        /// The step it is part of, if any: steps form a tree.
        Parent: string option
        /// What kind of step: `agent`, `loop`, `iteration`, `run`, `script`, `decide`, `wait`, `sub`,
        /// `fanOut`, or an extension's.
        Kind: string
        /// One line for people.
        Label: string
        /// A digest of the step's input, so a program that runs again with other inputs is told apart.
        Input: string
        /// What the step expects to spend at most, reserved before it starts (one step is always reserved).
        Reserve: Spend
    }

    override this.ToString() =
        this.Id + " (" + this.Kind + ") " + Json.quote this.Label

/// What a parent asks for when a step starts a child run.
type ChildSpec =
    {
        Run: string
        Kind: string
        Title: string
        Input: Json
        /// What it asks for, per dimension; capped by what the parent has available, and all of that for
        /// a dimension with no limit asked.
        Budget: Budget
    }

    override this.ToString() =
        this.Kind + " " + this.Run + " " + Json.quote this.Title

/// A child run a step started (spec §8.1: nesting with carved budgets).
type ChildRun =
    {
        /// What the step asked for when it started the child.
        Spec: ChildSpec
        /// What the parent carved for it: reserved in the parent until the child ends.
        Allotment: Budget
        /// Set once the child reported its end.
        End: RunEnd option
    }

    member this.Run = this.Spec.Run

    override this.ToString() =
        "run " + this.Spec.Run + " (" + string this.Allotment + ")"

type Step =
    {
        Id: string
        Parent: string option
        Kind: string
        Label: string
        Input: string
        /// 1 the first time it starts; a failed, cancelled or in-doubt step may start again.
        Attempt: int
        Status: StepStatus
        /// What it spent, over all its attempts.
        Spent: Spend
        /// What it has reserved and not spent yet; nothing once it is not running.
        Reserved: Spend
        Child: ChildRun option
        StartedAt: int64
        EndedAt: int64 option
        /// The sequence number of the event that started its latest attempt.
        Seq: int64
        /// The latest progress note posted for this step (T304j: `lem.notify`), if any.
        Note: string option
    }

    override this.ToString() =
        this.Id + " #" + string this.Attempt + " " + string this.Status

/// The step of another run that a child run does the work of.
type ParentRef =
    {
        Run: string
        Step: string
    }

    override this.ToString() = this.Run + "/" + this.Step

/// The run a run was made from (T215b): relaunched (`Step = None`: the same work again from the start),
/// or forked at a step (the steps done before it copied as recorded, that step and what follows run again).
type RunOrigin =
    {
        Run: string
        Step: string option
    }

    override this.ToString() =
        match this.Step with
        | Some step -> "forked from " + this.Run + " at " + step
        | None -> "relaunched from " + this.Run

/// A run as it is created.
type RunSpec =
    {
        Id: string
        /// `goal`, `workflow`, `adhoc`, or an extension's kind. The machine never branches on it.
        Kind: string
        Title: string
        /// The run's input, as its program reads it.
        Input: Json
        Budget: Budget
        Parent: ParentRef option
        /// 0 for a root run, the parent's plus one for a child.
        Depth: int
        /// How deep the runs under it may nest: a child at a deeper depth is refused.
        MaxDepth: int
    }

    override this.ToString() =
        this.Kind + " " + this.Id + " " + Json.quote this.Title

/// What one can tell a run.
[<RequireQualifiedAccess>]
type Command =
    | Create of RunSpec
    /// Creates a root run made from another (T215b): relaunched, or forked with the steps done before the
    /// fork's step recorded as they were (`Ended` done or skipped), so its program replays them.
    | CreateFrom of RunSpec * origin: RunOrigin * recorded: Step list
    | StartStep of StepStart
    /// Starts a step whose work is a child run, carving its budget out of this run's.
    | StartChild of StepStart * ChildSpec
    /// Records what a step spent (it was spent: a charge is never refused for the budget).
    | Charge of step: string * Spend
    | WaitStep of step: string * reason: string
    | ResumeStep of step: string
    | EndStep of step: string * StepOutcome
    /// A child run ended, having spent this much.
    | ChildEnded of step: string * run: string * RunEnd * spent: Spend
    /// The host stopped while these steps ran (recovery): they are in doubt.
    | Recover
    | Pause of reason: string
    | Resume
    | Stick of signal: string
    | Block of decisions: string list
    /// Raises limits by these amounts; `grant` is the grant that allowed it (spec §8.2).
    | ExtendBudget of increase: Budget * grant: string option
    /// The wall-clock timer fired.
    | ExpireWall
    | Complete of output: Json * evidence: Evidence list
    | Fail of reason: string
    | Impossible of evidence: Evidence list
    | Cancel of reason: string
    /// Posts a progress note on the run (T304j: `lem.notify`), about one of its steps or none: what
    /// people and the session the run acts for are told while it runs. Never changes what the run does.
    | Note of step: string option * text: string

    override this.ToString() =
        match this with
        | Create spec -> "create " + string spec
        | CreateFrom(spec, origin, _) -> "create " + string spec + " " + string origin
        | StartStep step -> "start " + string step
        | StartChild(step, child) -> "start " + string step + " as " + string child
        | Charge(step, spend) -> "charge " + step + " " + string spend
        | WaitStep(step, reason) -> "wait " + step + ": " + reason
        | ResumeStep step -> "resume " + step
        | EndStep(step, outcome) -> "end " + step + " " + string outcome
        | ChildEnded(step, run, ended, _) -> "child " + run + " of " + step + " " + string ended
        | Recover -> "recover"
        | Pause reason -> "pause: " + reason
        | Resume -> "resume"
        | Stick signal -> "stick: " + signal
        | Block decisions -> "block on " + String.concat ", " decisions
        | ExtendBudget(increase, _) -> "extend by " + string increase
        | ExpireWall -> "expire wall"
        | Complete _ -> "complete"
        | Fail reason -> "fail: " + reason
        | Impossible _ -> "impossible"
        | Cancel reason -> "cancel: " + reason
        | Note(step, text) ->
            "note "
            + (step |> Option.map (fun step -> step + ": ") |> Option.defaultValue "")
            + text

/// A command with who sent it and when the host handled it: `Handle` is pure, so the time arrives in
/// the command.
type RunCommand =
    {
        Command: Command
        By: Attribution
        At: int64
    }

    override this.ToString() =
        string this.Command + " by " + this.By.Principal

/// What happened to a run.
[<RequireQualifiedAccess>]
type Event =
    | Created of RunSpec * by: Attribution * at: int64
    /// Right after `Created` (T215b): the run was made from another, with these steps recorded as they were
    /// there (they cost this run nothing).
    | Derived of RunOrigin * recorded: Step list
    /// A step started (or started again): `attempt` counts from 1; `reserved` includes its one step.
    | StepStarted of StepStart * attempt: int * at: int64
    /// The step's work is a child run, with this allotment reserved for it.
    | ChildCarved of step: string * ChildSpec * allotment: Budget
    | Charged of step: string * Spend
    | StepWaiting of step: string * reason: string
    | StepResumed of step: string
    | StepEnded of step: string * StepOutcome * at: int64
    | ChildReported of step: string * run: string * RunEnd * spent: Spend
    | StepInDoubt of step: string
    | StepCancelled of step: string
    /// These dimensions ran out: the run is budget-limited.
    | BudgetExhausted of Dimension list
    | BudgetExtended of increase: Budget * grant: string option * by: Attribution
    | Paused of reason: string * by: Attribution
    | Resumed of by: Attribution
    | Stuck of signal: string
    | Blocked of decisions: string list
    | Ended of RunEnd * by: Attribution * at: int64
    /// A progress note was posted (T304j), about a step or the run as a whole: text trimmed, non-empty and
    /// at most `Run.NoteMaxChars` characters.
    | Noted of step: string option * text: string * at: int64

    override this.ToString() =
        match this with
        | Created(spec, by, _) -> "created " + string spec + " by " + by.Principal
        | Derived(origin, recorded) -> string origin + " with " + string recorded.Length + " steps recorded"
        | StepStarted(step, attempt, _) -> "started " + string step + " #" + string attempt
        | ChildCarved(step, child, allotment) -> "carved " + string allotment + " for " + child.Run + " of " + step
        | Charged(step, spend) -> "charged " + step + " " + string spend
        | StepWaiting(step, reason) -> step + " waiting: " + reason
        | StepResumed step -> step + " resumed"
        | StepEnded(step, outcome, _) -> step + " " + string outcome
        | ChildReported(step, run, ended, _) -> "child " + run + " of " + step + " " + string ended
        | StepInDoubt step -> step + " in doubt"
        | StepCancelled step -> step + " cancelled"
        | BudgetExhausted dimensions -> "exhausted " + (dimensions |> List.map string |> String.concat ", ")
        | BudgetExtended(increase, _, by) -> "extended by " + string increase + " by " + by.Principal
        | Paused(reason, by) -> "paused by " + by.Principal + ": " + reason
        | Resumed by -> "resumed by " + by.Principal
        | Stuck signal -> "stuck: " + signal
        | Blocked decisions -> "blocked on " + String.concat ", " decisions
        | Ended(ended, by, _) -> "ended " + string ended + " by " + by.Principal
        | Noted(step, text, _) ->
            "noted "
            + (step |> Option.map (fun step -> step + ": ") |> Option.defaultValue "")
            + text

/// A run's state: the fold of its log. Clients keep the same fold, so it is also their view of the run.
type RunState =
    {
        Id: string
        /// The sequence number of the last event folded in.
        Seq: int64
        Kind: string
        Title: string
        Input: Json
        Status: RunStatus
        Budget: BudgetState
        Parent: ParentRef option
        Depth: int
        MaxDepth: int
        /// Steps in the order they first started.
        Steps: Step list
        CreatedAt: int64
        EndedAt: int64 option
        /// The run it was relaunched or forked from, if it was (T215b).
        Origin: RunOrigin option
        /// The latest progress note posted on the run, for any of its steps or none (T304j).
        Note: string option
    }

    override this.ToString() =
        this.Kind
        + " "
        + this.Id
        + " "
        + string this.Status
        + " ("
        + string this.Steps.Length
        + " steps)"

/// What the program of a run is told when it is started or woken.
type RunDrive =
    {
        Run: string
        /// The steps that were running when the host stopped (recovery): in doubt until the program
        /// decides what to do with them.
        Recovering: string list
    }

    override this.ToString() =
        "drive "
        + this.Run
        + (if this.Recovering.IsEmpty then
               ""
           else
               " recovering " + String.concat ", " this.Recovering)

/// What a run reports to the step of its parent when it ends.
type ChildEnd =
    {
        Parent: ParentRef
        Run: string
        End: RunEnd
        Spent: Spend
    }

    override this.ToString() =
        this.Run + " " + string this.End + " to " + string this.Parent

/// Defaults of runs.
[<RequireQualifiedAccess>]
module RunDefaults =
    /// How deep runs nest unless their creator says otherwise.
    [<Literal>]
    let MaxDepth = 4

/// What a run asks its host to do.
[<RequireQualifiedAccess>]
type Intent =
    /// Start or wake the run's program.
    | Drive of RunDrive
    /// Send `ExpireWall` at this time (microseconds since the epoch).
    | ArmWall of at: int64
    /// Create this child run (its first command is `Create spec`).
    | CreateChild of RunSpec
    /// Cancel the effects of the running steps.
    | CancelWork
    /// Cancel this child run.
    | CancelChild of run: string * reason: string
    /// Tell the parent's step that this run ended.
    | ReportEnd of ChildEnd

    override this.ToString() =
        match this with
        | Drive drive -> string drive
        | ArmWall at -> "arm wall at " + string at
        | CreateChild spec -> "create child " + string spec
        | CancelWork -> "cancel work"
        | CancelChild(run, _) -> "cancel child " + run
        | ReportEnd ended -> "report " + string ended
