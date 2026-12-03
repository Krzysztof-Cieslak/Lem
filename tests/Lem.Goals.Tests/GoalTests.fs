/// Goals' pure part (spec §8.2): definitions and their JSON, the stop rules, the handoff a fresh worker
/// reads, how a worker's run becomes an iteration's work, and protected paths.
module Lem.Goals.Tests.GoalTests

open Expecto
open Lem.Contracts
open Lem.Runs
open Lem.Goals

let private ok (result: Result<'T, 'E>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest $"{e}"

let private spec (json: string) : GoalSpec =
    GoalCodecs.spec.Decode(Json.parse json |> ok) |> ok

let private basic =
    spec """{"objective":"tests pass","verify":[{"kind":"command","name":"tests","run":"dotnet test"}]}"""

let private result (name: string) (passed: bool) (exit: int) : CheckResult =
    {
        Name = name
        Passed = passed
        Exit = Some exit
        Summary = $"{name} exited {exit}"
        Hidden = false
    }

let private iteration (n: int) (changed: string list) (checks: CheckResult list) : Iteration =
    {
        Number = n
        Work = WorkEnd.Proposed $"did {n}"
        Checkpoint =
            {
                Commit = $"c{n}"
                Tree = $"t{n}"
                Changed = changed
                Restored = []
            }
        Checks = checks
    }

let private failing n =
    iteration n [ "a.fs" ] [ result "tests" false 1 ]

[<Tests>]
let tests =
    testList
        "goals"
        [
            test "a definition reads with its defaults and writes back the same" {
                Expect.equal basic.Agent "implementer" "the implementer works"
                Expect.equal basic.Context GoalContext.FreshHandoff "fresh handoffs by default"
                Expect.equal basic.Stop StopRules.Defaults "default stop rules"
                Expect.equal (GoalCodecs.spec.Decode(GoalCodecs.spec.Encode basic)) (Ok basic) "round trip"
                Expect.isEmpty (Goal.validate basic) "valid"
            }

            test "every kind of check reads" {
                let g =
                    spec
                        """{"objective":"x","verify":[
                          {"kind":"command","name":"a","run":"make","expect":2},
                          {"kind":"hidden","name":"b","run":"./secret.sh"},
                          {"kind":"evaluator","name":"c","rubric":"no hacks"},
                          {"kind":"check","name":"d","check":"acme/coverage","settings":{"min":80}}]}"""

                Expect.equal
                    g.Verify
                    [
                        Check.Command("a", "make", 2)
                        Check.Hidden("b", "./secret.sh", 0)
                        Check.Evaluator("c", "reviewer", "no hacks")
                        Check.Ext("d", "acme/coverage", Json.Object [ "min", Json.int 80 ])
                    ]
                    "checks"
            }

            test "validation: no checks, duplicate names, min above max" {
                let bad =
                    { basic with
                        Verify = []
                        Stop =
                            { basic.Stop with
                                MinIterations = 5
                                MaxIterations = 2
                            }
                    }

                Expect.equal (Goal.validate bad).Length 2 "two problems"

                let dup =
                    { basic with
                        Verify = [ Check.Command("t", "a", 0); Check.Hidden("t", "b", 0) ]
                    }

                Expect.equal (Goal.validate dup) [ "two checks are named t" ] "duplicate"
            }

            test "complete when every check passed, with evidence" {
                let its = [ failing 1; iteration 2 [ "a.fs" ] [ result "tests" true 0 ] ]

                match Goal.decide basic its with
                | Verdict.Complete evidence ->
                    Expect.equal (evidence |> List.map _.Kind) [ "check"; "iterations" ] "evidence"
                | other -> failtest $"{other}"
            }

            test "not complete before minIterations" {
                let g =
                    { basic with
                        Stop = { basic.Stop with MinIterations = 2 }
                    }

                Expect.equal (Goal.decide g [ iteration 1 [ "a" ] [ result "tests" true 0 ] ]) Verdict.Next "next"
            }

            test "stuck after the same failures, no changes, or the limit" {
                Expect.equal (Goal.decide basic [ failing 1; failing 2 ]) Verdict.Next "two is not three"

                match Goal.decide basic [ failing 1; failing 2; failing 3 ] with
                | Verdict.Stuck signal -> Expect.stringContains signal "same checks" "same"
                | other -> failtest $"{other}"

                let differently =
                    [ failing 1; iteration 2 [ "a" ] [ result "tests" false 2 ]; failing 3 ]

                Expect.equal (Goal.decide basic differently) Verdict.Next "failing differently is progress"

                let still n =
                    iteration n [] [ result "tests" false n ]

                match Goal.decide basic [ failing 1; still 2; still 3 ] with
                | Verdict.Stuck signal -> Expect.stringContains signal "changed no file" "empty"
                | other -> failtest $"{other}"

                let g =
                    { basic with
                        Stop = { basic.Stop with MaxIterations = 2 }
                    }

                match Goal.decide g [ failing 1; iteration 2 [ "b" ] [ result "tests" false 7 ] ] with
                | Verdict.Stuck signal -> Expect.stringContains signal "maxIterations" "limit"
                | other -> failtest $"{other}"
            }

            test "blocked when the worker asked" {
                let asked =
                    { failing 1 with
                        Work = WorkEnd.Asked [ "which database?" ]
                    }

                Expect.equal (Goal.decide basic [ asked ]) (Verdict.Blocked [ "which database?" ]) "blocked"
            }

            test "the handoff tells the objective, the checks and the progress; hidden output stays hidden" {
                let g =
                    { basic with
                        Verify = basic.Verify @ [ Check.Hidden("secret", "./s.sh", 0) ]
                        Protect = [ "tests/**" ]
                        Notes = [ "never weaken tests" ]
                    }

                let first = Goal.handoff g []
                Expect.stringContains first "Objective: tests pass" "objective"
                Expect.stringContains first "`dotnet test`" "the command"
                Expect.isFalse (first.Contains "./s.sh") "the hidden command is not shown"
                Expect.stringContains first "tests/**" "protected"
                Expect.stringContains first "never weaken tests" "notes"

                let hiddenFail =
                    {
                        Name = "secret"
                        Passed = false
                        Exit = Some 3
                        Summary = "the secret output"
                        Hidden = true
                    }

                let later =
                    Goal.handoff g [ iteration 1 [ "a.fs" ] [ result "tests" false 1; hiddenFail ] ]

                Expect.stringContains later "Iteration 1: the worker said: did 1; 1 file changed." "progress"
                Expect.stringContains later "tests exited 1" "the visible output"
                Expect.stringContains later "secret: failed" "the hidden verdict"
                Expect.isFalse (later.Contains "the secret output") "not its output"

                let continued =
                    Goal.handoff
                        { g with
                            Context = GoalContext.Continue
                        }
                        [ failing 1 ]

                Expect.isFalse (continued.Contains "Objective") "a continued session already knows"
                Expect.stringContains continued "did not all pass" "the checks"
            }

            test "a worker's run becomes the iteration's work" {
                Expect.equal
                    (Goal.workOf (RunEnd.Complete(Json.Object [ "summary", Json.String "done it" ], [])))
                    (WorkEnd.Proposed "done it")
                    "proposed"

                Expect.equal
                    (Goal.workOf (RunEnd.Failed "the agent needs input: which port?"))
                    (WorkEnd.Asked [ "which port?" ])
                    "asked"

                Expect.equal (Goal.workOf (RunEnd.Failed "boom")) (WorkEnd.Failed "boom") "failed"
            }

            test "protected paths" {
                let p = Goal.protects [ "tests/**"; "*.lock"; "docs/"; "src/*.fsproj" ]
                Expect.isTrue (p "tests/a/b.fs") "below tests"
                Expect.isTrue (p "tests") "tests itself"
                Expect.isTrue (p "bun.lock") "a lock file"
                Expect.isTrue (p "docs/x.md") "a trailing slash"
                Expect.isTrue (p "src/A.fsproj") "a segment glob"
                Expect.isFalse (p "src/a/A.fsproj") "not deeper"
                Expect.isFalse (p "src/test.fs") "not others"
            }

            test "step outputs round trip" {
                let it = failing 1
                Expect.equal (GoalCodecs.checks.Decode(GoalCodecs.checks.Encode it.Checks)) (Ok it.Checks) "checks"

                Expect.equal
                    (GoalCodecs.checkpoint.Decode(GoalCodecs.checkpoint.Encode it.Checkpoint))
                    (Ok it.Checkpoint)
                    "checkpoint"

                for work in [ WorkEnd.Proposed "s"; WorkEnd.Asked [ "q" ]; WorkEnd.Failed "r" ] do
                    Expect.equal (GoalCodecs.workEnd.Decode(GoalCodecs.workEnd.Encode work)) (Ok work) "work"
            }
        ]
