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
