namespace Lem.Goals

open Lem.Contracts
open Lem.Runs

/// A check that verifies a goal (spec §8.2): the harness runs it after every iteration, never the
/// model. Each has a name, unique in its goal.
[<RequireQualifiedAccess>]
type Check =
    /// A command line run in the workspace; it passes when it exits with `expect`. The worker sees its
    /// output.
    | Command of name: string * run: string * expect: int
    /// A command the worker never sees: only that it passed or failed (anti-reward-hacking).
    | Hidden of name: string * run: string * expect: int
    /// An agent (a reviewer) that judges the change against a rubric; it passes when its verdict is
    /// `approve`.
    | Evaluator of name: string * agent: string * rubric: string
    /// A check an extension contributes (`goal-check`), with its settings.
    | Ext of name: string * check: string * settings: Json

    member this.Name =
        match this with
        | Command(name, _, _)
        | Hidden(name, _, _)
        | Evaluator(name, _, _)
        | Ext(name, _, _) -> name

    override this.ToString() =
        match this with
        | Command(name, run, _) -> $"command {name}: {run}"
        | Hidden(name, _, _) -> $"hidden {name}"
        | Evaluator(name, agent, _) -> $"evaluator {name}: {agent}"
        | Ext(name, check, _) -> $"check {name}: {check}"

/// What each iteration's worker starts from (spec §8.2).
[<RequireQualifiedAccess>]
type GoalContext =
    /// A fresh session per iteration, told the objective and the progress so far (the default: Ralph).
    | FreshHandoff
    /// One session for every iteration: each is a new prompt in it.
    | Continue

    override this.ToString() =
        match this with
        | FreshHandoff -> "freshHandoff"
        | Continue -> "continue"

/// When a goal stops without completing (spec §8.2: stop rules in code).
type StopRules =
    {
        /// It is stuck after this many iterations.
        MaxIterations: int
        /// It completes no earlier than this many iterations.
        MinIterations: int
        /// It is stuck when this many iterations in a row failed the same checks the same way.
        SameFailures: int
        /// It is stuck when this many iterations in a row changed no file.
        EmptyDiffs: int
    }

    static member Defaults =
        {
            MaxIterations = 10
            MinIterations = 1
            SameFailures = 3
            EmptyDiffs = 2
        }

    override this.ToString() =
        $"stop after {this.MaxIterations} iterations"

/// Where a goal's checkpoint commits go (spec §8.2): a branch of the user's repository that the goal owns,
/// never the user's current one.
[<RequireQualifiedAccess>]
type CommitTo =
    /// `lem/goals/<run id>`.
    | Default
    | Branch of name: string

    override this.ToString() =
        match this with
        | Default -> "the goal's own branch"
        | Branch name -> name

/// A goal (spec §8.2): an objective, the checks that verify it, what the worker must not touch, and
/// the budgets and rules it runs under. The model only proposes completion; the checks decide.
type GoalSpec =
    {
        Objective: string
        Verify: Check list
        /// Globs of workspace paths the worker must not change: changes to them are put back after each
        /// iteration, and the worker is told.
        Protect: string list
        /// Constraints the worker is told, in words.
        Notes: string list
        /// The agent that does each iteration's work (`implementer` by default).
        Agent: string
        Context: GoalContext
        Stop: StopRules
        /// The whole goal's budget (the run's).
        Budget: Budget
        /// What each iteration may spend at most (carved from what is left).
        Iteration: Budget
        /// A checkpoint commit per iteration in the user's repository, on a branch the goal owns; `None`:
        /// none.
        Commit: CommitTo option
    }

    override this.ToString() = $"goal: {this.Objective}"

/// How an iteration's work ended.
[<RequireQualifiedAccess>]
type WorkEnd =
    /// The worker finished its turn and says it is done (a proposal: the checks decide).
    | Proposed of summary: string
    /// The worker needs a person's answer.
    | Asked of questions: string list
    /// The work failed (the worker's run failed, or its turn ended otherwise).
    | Failed of reason: string

    override this.ToString() =
        match this with
        | Proposed _ -> "proposed"
        | Asked _ -> "asked"
        | Failed reason -> "failed: " + reason

/// The workspace after an iteration: a checkpoint (a snapshot), what changed since the one before, and
/// the protected paths whose changes were put back.
type Checkpoint =
    {
        /// The snapshot's commit and tree (envd's shadow repository); empty when snapshots are
        /// unavailable.
        Commit: string
        Tree: string
        Changed: string list
        Restored: string list
    }

    override this.ToString() =
        $"checkpoint {this.Commit} ({this.Changed.Length} changed)"

/// What a check showed.
type CheckResult =
    {
        Name: string
        Passed: bool
        /// The command's exit code, for commands.
        Exit: int option
        /// What the worker may read: the output's tail, the evaluator's findings; for a hidden check,
        /// only that it passed or failed.
        Summary: string
        Hidden: bool
    }

    override this.ToString() =
        let verdict = if this.Passed then "passed" else "failed"
        $"{this.Name} {verdict}"

/// A plan item as the worker marked it during an iteration (`lem.goal.mark`): provisional until the checks
/// after the iteration ran.
type Mark =
    {
        /// The item, in the worker's words.
        Item: string
        /// Done (`true`), or open again (`false`).
        Done: bool
        /// The checks that show it is done; empty: all of the goal's.
        Checks: string list
    }

    override this.ToString() =
        let state = if this.Done then "done" else "open"
        $"{this.Item} ({state})"

/// An iteration's checkpoint commit in the user's repository: made on the goal's branch, or skipped (and
/// why: no repository, the branch is the current one, git failed).
[<RequireQualifiedAccess>]
type CommitResult =
    | Made of branch: string * commit: string
    | Skipped of reason: string

    override this.ToString() =
        match this with
        | Made(branch, commit) -> $"{commit} on {branch}"
        | Skipped reason -> "skipped: " + reason

/// An item of a goal's plan, folded from the iterations' marks (`Goal.plan`).
type PlanItem =
    {
        Item: string
        /// The iteration whose checks kept it done; `None`: open.
        DoneIn: int option
        /// The latest done mark that its checks did not keep: the iteration and the checks that failed
        /// (cleared when a later mark sticks or reopens it).
        NotKept: (int * string list) option
    }

    override this.ToString() =
        match this.DoneIn with
        | Some n -> $"[x] {this.Item} (iteration {n})"
        | None -> $"[ ] {this.Item}"

/// What an iteration's worker did to protected paths (tamper metrics, spec §8.2): changes the checkpoint
/// had to put back, and writes its file bindings refused. Commands a confining sandbox refused (EROFS,
/// EPERM) are not seen: they changed nothing.
type Tamper =
    {
        /// Protected paths the checkpoint put back.
        Restored: int
        /// Writes to protected paths the worker's file bindings refused.
        Refused: int
        /// The protected paths involved, sorted.
        Paths: string list
        /// Why the worker's refused writes could not be read (`Refused` counts none of them then).
        Unread: string option
    }

    member this.Attempts = this.Restored + this.Refused

    override this.ToString() =
        $"{this.Attempts} tamper attempt(s) ({this.Refused} refused, {this.Restored} put back)"

/// A `protect` glob left out of the workers' sandbox policy, and why: it stays put back only.
type SkippedGlob =
    {
        Glob: string
        Reason: string
    }

    override this.ToString() = $"{this.Glob}: {this.Reason}"

/// The concrete paths a goal's workers' sandbox keeps read-only (its `protect` step, T214c), and the globs
/// left out of it.
type Protection =
    {
        /// Relative to the workspace, with `/`, sorted.
        Paths: string list
        Skipped: SkippedGlob list
    }

    override this.ToString() =
        $"{this.Paths.Length} protected path(s), {this.Skipped.Length} glob(s) put back only"

/// An iteration as its steps recorded it.
type Iteration =
    {
        Number: int
        Work: WorkEnd
        Checkpoint: Checkpoint
        Checks: CheckResult list
        /// What the worker marked on the plan during it (`lem.goal.mark`), in order.
        Marks: Mark list
        /// Its checkpoint commit, when the goal makes them.
        Commit: CommitResult option
        /// Its attempts to change protected paths (T214c); `None` when the goal protects nothing or began
        /// before they were counted.
        Tamper: Tamper option
    }

    member this.Passed = not this.Checks.IsEmpty && this.Checks |> List.forall _.Passed

    override this.ToString() = $"iteration {this.Number}"

/// What a goal does after an iteration.
[<RequireQualifiedAccess>]
type Verdict =
    | Next
    | Complete of Evidence list
    | Stuck of signal: string
    | Blocked of questions: string list

    override this.ToString() =
        match this with
        | Next -> "next"
        | Complete _ -> "complete"
        | Stuck signal -> "stuck: " + signal
        | Blocked _ -> "blocked"
