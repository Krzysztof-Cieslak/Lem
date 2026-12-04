namespace Lem.Goals

open Lem.Contracts
open Lem.Runs

/// The JSON of goals: a goal's definition (a run's input, `goal/start`), and what its steps record.
/// Step outputs are kept forever in run events: change their JSON only compatibly.
[<RequireQualifiedAccess>]
module GoalCodecs =
    let private text: Codec<string> = Codec.string |> Codec.nonEmpty

    let check: Codec<Check> =
        Codec.union "kind" {
            let! command =
                Codec.case3
                    "command"
                    (fun name run expect -> Check.Command(name, run, expect))
                    (Field.required "name" text)
                    (Field.required "run" text)
                    (Field.withDefault "expect" 0 Codec.int)

            and! hidden =
                Codec.case3
                    "hidden"
                    (fun name run expect -> Check.Hidden(name, run, expect))
                    (Field.required "name" text)
                    (Field.required "run" text)
                    (Field.withDefault "expect" 0 Codec.int)

            and! evaluator =
                Codec.case3
                    "evaluator"
                    (fun name agent rubric -> Check.Evaluator(name, agent, rubric))
                    (Field.required "name" text)
                    (Field.withDefault "agent" "reviewer" text)
                    (Field.required "rubric" text)

            and! ext =
                Codec.case3
                    "check"
                    (fun name check settings -> Check.Ext(name, check, settings))
                    (Field.required "name" text)
                    (Field.required "check" text)
                    (Field.withDefault "settings" Json.Null Codec.json)

            return
                fun value ->
                    match value with
                    | Check.Command(name, run, expect) -> command name run expect
                    | Check.Hidden(name, run, expect) -> hidden name run expect
                    | Check.Evaluator(name, agent, rubric) -> evaluator name agent rubric
                    | Check.Ext(name, check, settings) -> ext name check settings
        }
        |> Codec.describe
            "A check that verifies a goal: a command (`run`, passing with exit code `expect`), a hidden command the worker never sees, an evaluator agent with a rubric, or an extension's check."
        |> Codec.named "GoalCheck"

    let context: Codec<GoalContext> =
        Codec.enum [ GoalContext.FreshHandoff, "freshHandoff"; GoalContext.Continue, "continue" ]
        |> Codec.describe
            "What each iteration's worker starts from: a fresh session told the progress, or the same session."
        |> Codec.named "GoalContext"

    let stop: Codec<StopRules> =
        let d = StopRules.Defaults

        Codec.record {
            let! max =
                Codec.defaultField
                    "maxIterations"
                    (fun (s: StopRules) -> s.MaxIterations)
                    d.MaxIterations
                    (Codec.int |> Codec.atLeast 1)

            and! min =
                Codec.defaultField
                    "minIterations"
                    (fun s -> s.MinIterations)
                    d.MinIterations
                    (Codec.int |> Codec.atLeast 1)

            and! same =
                Codec.defaultField
                    "sameFailures"
                    (fun s -> s.SameFailures)
                    d.SameFailures
                    (Codec.int |> Codec.atLeast 1)

            and! empty =
                Codec.defaultField "emptyDiffs" (fun s -> s.EmptyDiffs) d.EmptyDiffs (Codec.int |> Codec.atLeast 1)

            return
                {
                    MaxIterations = max
                    MinIterations = min
                    SameFailures = same
                    EmptyDiffs = empty
                }
        }
        |> Codec.describe "When a goal stops without completing."
        |> Codec.named "GoalStopRules"

    /// Where checkpoint commits go: `true` (the goal's own branch, `lem/goals/<run id>`) or `{ branch }`.
    let commitTo: Codec<CommitTo> =
        let branch: Codec<string option> =
            Codec.record {
                let! name =
                    Codec.optionalField
                        "branch"
                        id
                        (text
                         |> Codec.describe
                             "The branch the goal owns (never the current one); `lem/goals/<run id>` by default.")

                return name
            }

        Codec.create
            (Schema.ofKind (SchemaKind.AnyOf [ Codec.bool.Schema; branch.Schema ]))
            (fun value ->
                match value with
                | CommitTo.Default -> Json.Bool true
                | CommitTo.Branch name -> branch.Encode(Some name))
            (fun json ->
                match json with
                | Json.Bool true -> Ok CommitTo.Default
                | Json.Object _ ->
                    branch.Decode json
                    |> Result.map (fun name ->
                        match name with
                        | Some name -> CommitTo.Branch name
                        | None -> CommitTo.Default)
                | other -> Error [ Issue.create $"expected true or {{ branch }}, got {Json.serialize other}" ])
        |> Codec.describe
            "A checkpoint commit per iteration in the user's git repository, on a branch the goal owns: true for `lem/goals/<run id>`, or { branch }."

    let private noLimits: Budget =
        {
            Usd = None
            Tokens = None
            Steps = None
            WallSeconds = None
        }

    let spec: Codec<GoalSpec> =
        Codec.record {
            let! objective = Codec.field "objective" (fun (g: GoalSpec) -> g.Objective) text
            and! verify = Codec.field "verify" (fun g -> g.Verify) (Codec.list check)
            and! protect = Codec.defaultField "protect" (fun g -> g.Protect) [] (Codec.list text)
            and! notes = Codec.defaultField "notes" (fun g -> g.Notes) [] (Codec.list text)
            and! agent = Codec.defaultField "agent" (fun g -> g.Agent) "implementer" text

            and! ctx =
                Codec.defaultField "context" (fun g -> g.Context) GoalContext.FreshHandoff context

            and! stopRules = Codec.defaultField "stop" (fun g -> g.Stop) StopRules.Defaults stop
            and! budget = Codec.defaultField "budget" (fun g -> g.Budget) noLimits Codecs.budget

            and! iteration =
                Codec.defaultField "iteration" (fun g -> g.Iteration) noLimits Codecs.budget

            // Added with checkpoint commits (T214b): absent (or `false`) for none.
            and! commit =
                Codec.fieldOf
                    { Field.optional "commit" commitTo with
                        Decode =
                            fun json ->
                                match json with
                                | None
                                | Some Json.Null
                                | Some(Json.Bool false) -> Ok None
                                | Some json -> commitTo.Decode json |> Result.map Some
                    }
                    (fun g -> g.Commit)

            return
                {
                    Objective = objective
                    Verify = verify
                    Protect = protect
                    Notes = notes
                    Agent = agent
                    Context = ctx
                    Stop = stopRules
                    Budget = budget
                    Iteration = iteration
                    Commit = commit
                }
        }
        |> Codec.describe
            "A goal: the objective, the checks that verify it, what the worker must not change, and its budgets and stop rules."
        |> Codec.named "GoalSpec"

    let workEnd: Codec<WorkEnd> =
        Codec.union "kind" {
            let! proposed =
                Codec.case1 "proposed" WorkEnd.Proposed (Field.withDefault "summary" "" Codec.string)

            and! asked =
                Codec.case1 "asked" WorkEnd.Asked (Field.required "questions" (Codec.list Codec.string))

            and! failed =
                Codec.case1 "failed" WorkEnd.Failed (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | WorkEnd.Proposed summary -> proposed summary
                    | WorkEnd.Asked questions -> asked questions
                    | WorkEnd.Failed reason -> failed reason
        }
        |> Codec.named "GoalWorkEnd"

    let checkpoint: Codec<Checkpoint> =
        Codec.record {
            let! commit =
                Codec.defaultField "commit" (fun (c: Checkpoint) -> c.Commit) "" Codec.string

            and! tree = Codec.defaultField "tree" (fun c -> c.Tree) "" Codec.string

            and! changed =
                Codec.defaultField "changed" (fun c -> c.Changed) [] (Codec.list Codec.string)

            and! restored =
                Codec.defaultField "restored" (fun c -> c.Restored) [] (Codec.list Codec.string)

            return
                {
                    Commit = commit
                    Tree = tree
                    Changed = changed
                    Restored = restored
                }
        }
        |> Codec.named "GoalCheckpoint"

    let checkResult: Codec<CheckResult> =
        Codec.record {
            let! name = Codec.field "name" (fun (r: CheckResult) -> r.Name) Codec.string
            and! passed = Codec.field "passed" (fun r -> r.Passed) Codec.bool
            and! exit = Codec.optionalField "exit" (fun r -> r.Exit) Codec.int
            and! summary = Codec.defaultField "summary" (fun r -> r.Summary) "" Codec.string
            and! hidden = Codec.defaultField "hidden" (fun r -> r.Hidden) false Codec.bool

            return
                {
                    Name = name
                    Passed = passed
                    Exit = exit
                    Summary = summary
                    Hidden = hidden
                }
        }
        |> Codec.named "GoalCheckResult"

    let checks: Codec<CheckResult list> = Codec.list checkResult

    /// A mark on the plan (`lem.goal.mark`), as the worker's run records it (`mark/<k>`).
    let mark: Codec<Mark> =
        Codec.record {
            let! checks =
                Codec.defaultField "checks" (fun (m: Mark) -> m.Checks) [] (Codec.list Codec.string)

            and! isDone = Codec.defaultField "done" (fun m -> m.Done) true Codec.bool
            and! item = Codec.field "item" (fun m -> m.Item) text

            return
                {
                    Item = item
                    Done = isDone
                    Checks = checks
                }
        }
        |> Codec.named "GoalMark"

    /// An iteration's checkpoint commit: `{ branch, commit }`, or `{ skipped }` with why.
    let commitResult: Codec<CommitResult> =
        let fields: Codec<string option * string option * string option> =
            Codec.record {
                let! branch = Codec.optionalField "branch" (fun (b, _, _) -> b) Codec.string
                and! commit = Codec.optionalField "commit" (fun (_, c, _) -> c) Codec.string
                and! skipped = Codec.optionalField "skipped" (fun (_, _, s) -> s) Codec.string
                return branch, commit, skipped
            }

        fields
        |> Codec.tryMap
            (fun value ->
                match value with
                | Some branch, Some commit, None -> Ok(CommitResult.Made(branch, commit))
                | None, None, Some reason -> Ok(CommitResult.Skipped reason)
                | _ -> Error "expected { branch, commit } or { skipped }")
            (fun value ->
                match value with
                | CommitResult.Made(branch, commit) -> Some branch, Some commit, None
                | CommitResult.Skipped reason -> None, None, Some reason)
        |> Codec.named "GoalCommit"

    /// An iteration's attempts on protected paths (`<n>/tamper`, T214c): `{error?, paths, refused, restored}`,
    /// `error` saying why the worker's refused writes could not be read.
    let tamper: Codec<Tamper> =
        Codec.record {
            let! unread = Codec.optionalField "error" (fun (t: Tamper) -> t.Unread) Codec.string

            and! paths =
                Codec.defaultField "paths" (fun t -> t.Paths) [] (Codec.list Codec.string)

            and! refused =
                Codec.defaultField "refused" (fun t -> t.Refused) 0 (Codec.int |> Codec.atLeast 0)

            and! restored =
                Codec.defaultField "restored" (fun t -> t.Restored) 0 (Codec.int |> Codec.atLeast 0)

            return
                {
                    Restored = restored
                    Refused = refused
                    Paths = paths
                    Unread = unread
                }
        }
        |> Codec.named "GoalTamper"

    /// The `protect` step's output (T214c): `{paths, skipped}`, `skipped` the globs put back only, each
    /// `{glob, reason}`.
    let protection: Codec<Protection> =
        let skipped: Codec<SkippedGlob> =
            Codec.record {
                let! glob = Codec.field "glob" (fun (s: SkippedGlob) -> s.Glob) Codec.string
                and! reason = Codec.field "reason" (fun s -> s.Reason) Codec.string
                return { Glob = glob; Reason = reason }
            }

        Codec.record {
            let! paths =
                Codec.defaultField "paths" (fun (p: Protection) -> p.Paths) [] (Codec.list Codec.string)

            and! skippedGlobs =
                Codec.defaultField "skipped" (fun p -> p.Skipped) [] (Codec.list skipped)

            return
                {
                    Paths = paths
                    Skipped = skippedGlobs
                }
        }
        |> Codec.named "GoalProtection"
