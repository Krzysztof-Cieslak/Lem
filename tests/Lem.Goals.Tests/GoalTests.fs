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
        Marks = []
        Commit = None
        Tamper = None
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

            test "marks and commits round trip; a goal's commit reads as true, a branch, or nothing" {
                let mark =
                    {
                        Item = "parse the config"
                        Done = true
                        Checks = [ "tests" ]
                    }

                Expect.equal (GoalCodecs.mark.Decode(GoalCodecs.mark.Encode mark)) (Ok mark) "mark"

                Expect.equal
                    (GoalCodecs.mark.Decode(Json.parse """{"item":"x"}""" |> ok))
                    (Ok { Item = "x"; Done = true; Checks = [] })
                    "done by default, every check"

                for c in
                    [
                        CommitResult.Made("lem/goals/g", "abc")
                        CommitResult.Skipped "no repository"
                    ] do
                    Expect.equal (GoalCodecs.commitResult.Decode(GoalCodecs.commitResult.Encode c)) (Ok c) "commit"

                Expect.equal basic.Commit None "no commits by default"

                let withCommit (value: string) =
                    spec (
                        "{\"objective\":\"x\",\"verify\":[{\"kind\":\"command\",\"name\":\"t\",\"run\":\"a\"}],\"commit\":"
                        + value
                        + "}"
                    )

                Expect.equal (withCommit "true").Commit (Some CommitTo.Default) "true"
                Expect.equal (withCommit "false").Commit None "false"
                Expect.equal (withCommit """{"branch":"wip/x"}""").Commit (Some(CommitTo.Branch "wip/x")) "a branch"

                for g in [ withCommit "true"; withCommit """{"branch":"wip/x"}""" ] do
                    Expect.equal (GoalCodecs.spec.Decode(GoalCodecs.spec.Encode g)) (Ok g) "round trip"

                Expect.isNone (Json.tryField "commit" (GoalCodecs.spec.Encode basic)) "absent when off"
            }

            test "a commit branch git would refuse is a problem; the default is the run's" {
                for name in [ "lem/goals/g1"; "wip"; "feature/a-b_c" ] do
                    Expect.isNone (Goal.branchProblem name) name

                for name in
                    [
                        ""
                        "a..b"
                        "-x"
                        "a/"
                        "/a"
                        "a b"
                        "a~1"
                        "a:b"
                        "x.lock"
                        ".hidden"
                        "a//b"
                        "a@{1"
                        "end."
                    ] do
                    Expect.isSome (Goal.branchProblem name) name

                let bad =
                    { basic with
                        Commit = Some(CommitTo.Branch "a..b")
                    }

                Expect.equal (Goal.validate bad).Length 1 "one problem"
                Expect.equal (Goal.branchOf CommitTo.Default "g1") "lem/goals/g1" "the default branch"
            }

            test "the plan: items appear when marked; a done mark sticks only when its checks passed" {
                let two =
                    { basic with
                        Verify = basic.Verify @ [ Check.Command("lint", "make lint", 0) ]
                    }

                let marked (n: int) (checks: CheckResult list) (marks: Mark list) =
                    { iteration n [ "a.fs" ] checks with
                        Marks = marks
                    }

                let m item isDone named =
                    {
                        Item = item
                        Done = isDone
                        Checks = named
                    }

                let its =
                    [
                        // Tests fail, lint passes: the item naming lint sticks, the one naming all does not.
                        marked
                            1
                            [ result "tests" false 1; result "lint" true 0 ]
                            [ m "lint clean" true [ "lint" ]; m "parser" true []; m "docs" false [] ]
                        // Everything passes; " parser " is the same item (trimmed).
                        marked 2 [ result "tests" true 0; result "lint" true 0 ] [ m " parser " true [ "tests" ] ]
                    ]

                let after1 = Goal.plan two [ its.Head ]

                Expect.equal
                    after1
                    [
                        {
                            Item = "lint clean"
                            DoneIn = Some 1
                            NotKept = None
                        }
                        {
                            Item = "parser"
                            DoneIn = None
                            NotKept = Some(1, [ "tests" ])
                        }
                        {
                            Item = "docs"
                            DoneIn = None
                            NotKept = None
                        }
                    ]
                    "after iteration 1"

                let after2 = Goal.plan two its

                Expect.equal
                    (after2 |> List.map (fun i -> i.Item, i.DoneIn))
                    [ "lint clean", Some 1; "parser", Some 2; "docs", None ]
                    "after iteration 2"

                // Opened again.
                let reopened =
                    Goal.plan two (its @ [ marked 3 [ result "tests" true 0 ] [ m "lint clean" false [] ] ])

                Expect.equal (reopened.Head.DoneIn) None "open again"

                // A done item whose next done mark fails is open again.
                let failedLater =
                    Goal.plan two (its @ [ marked 3 [ result "tests" false 1 ] [ m "parser" true [ "tests" ] ] ])

                Expect.equal (failedLater[1].DoneIn, failedLater[1].NotKept) (None, Some(3, [ "tests" ])) "not kept"
            }

            test "the handoff shows the plan, the marks not kept and how to mark; the evidence has the plan" {
                let first = Goal.handoff basic []
                Expect.stringContains first ".goal.mark(item, { checks })" "how to mark"
                Expect.isFalse (first.Contains "Plan (") "no plan yet"

                let its =
                    [
                        { failing 1 with
                            Marks =
                                [
                                    {
                                        Item = "parser"
                                        Done = true
                                        Checks = [ "tests" ]
                                    }
                                    {
                                        Item = "docs"
                                        Done = false
                                        Checks = []
                                    }
                                ]
                            Commit = Some(CommitResult.Made("lem/goals/g", "0123456789abcdef0123"))
                        }
                    ]

                let later = Goal.handoff basic its
                Expect.stringContains later "- [ ] parser" "open"
                Expect.stringContains later "- [ ] docs" "open too"
                Expect.stringContains later "Marks of iteration 1 not kept" "not kept"
                Expect.stringContains later "- parser: tests failed" "why"
                Expect.stringContains later "Committed as 0123456789ab on lem/goals/g." "the commit"

                let continued =
                    Goal.handoff
                        { basic with
                            Context = GoalContext.Continue
                        }
                        its

                Expect.stringContains continued "- [ ] parser" "the plan in a continued session"

                let passed =
                    { iteration 2 [ "a.fs" ] [ result "tests" true 0 ] with
                        Marks =
                            [
                                {
                                    Item = "parser"
                                    Done = true
                                    Checks = []
                                }
                            ]
                        Commit = Some(CommitResult.Made("lem/goals/g", "c2"))
                    }

                Expect.stringContains
                    (Goal.handoff basic (its @ [ passed ]))
                    "- [x] parser (done in iteration 2)"
                    "done"

                match Goal.decide basic (its @ [ passed ]) with
                | Verdict.Complete evidence ->
                    Expect.equal (evidence |> List.map _.Kind) [ "check"; "iterations"; "plan" ] "evidence"

                    let plan = evidence |> List.find (fun e -> e.Kind = "plan")
                    Expect.equal plan.Summary "1 of 2 plan items done" "summary"

                    Expect.equal
                        (Json.serializeCanonical plan.Detail)
                        (Json.serialize plan.Detail)
                        "canonical key order"

                    let iterations = evidence |> List.find (fun e -> e.Kind = "iterations")
                    Expect.equal (Json.tryField "commit" iterations.Detail) (Some(Json.String "c2")) "the commit"

                    Expect.equal
                        (Json.serializeCanonical iterations.Detail)
                        (Json.serialize iterations.Detail)
                        "canonical key order"
                | other -> failtest $"{other}"
            }

            test "protected globs become the worker's sandbox paths: named paths, directories, files matching now" {
                let files =
                    [
                        "a.snap"
                        "src/b.snap"
                        "src/b.fs"
                        "src/c.test.ts"
                        "src/d.ts"
                        "tests/x.fs"
                        "tests/y.snap"
                    ]

                Expect.equal
                    (Goal.sandboxPaths [ "ci/check.sh"; "tests/"; "docs/**"; "/lock.json" ] files)
                    [ "ci/check.sh"; "docs"; "lock.json"; "tests" ]
                    "globs without wildcards name their paths, a trailing /** or / its directory"

                Expect.equal
                    (Goal.sandboxPaths [ "**/*.snap"; "src/*.test.ts" ] files)
                    [ "a.snap"; "src/b.snap"; "src/c.test.ts"; "tests/y.snap" ]
                    "other globs expand to the files that match them now"

                Expect.equal
                    (Goal.sandboxPaths [ "**/*.snap"; "tests/**"; "tests/**"; "src/b.snap" ] files)
                    [ "a.snap"; "src/b.snap"; "tests" ]
                    "sorted, no duplicates, nothing below a protected directory"

                Expect.equal (Goal.sandboxPaths [ "../x"; "./y"; "" ] files) [] "no . or .. segments, nothing empty"
                Expect.equal (Goal.sandboxPaths [ "**/*.none" ] files) [] "a glob no file matches names nothing"
                Expect.isFalse (Goal.needsFiles [ "ci/check.sh"; "tests/**"; "docs/" ]) "named paths need no listing"
                Expect.isTrue (Goal.needsFiles [ "tests/**"; "**/*.snap" ]) "a wildcard needs the files"
            }

            test "a wildcard glob matching more than MaxExpanded files stays put back only, and says so" {
                let many = [ for i in 1 .. Goal.MaxExpanded + 1 -> $"snaps/s{i}.snap" ]
                let files = "src/a.test.ts" :: many

                let protection =
                    Goal.protection [ "**/*.snap"; "src/*.test.ts"; "ci/check.sh" ] files

                Expect.equal
                    protection.Paths
                    [ "ci/check.sh"; "src/a.test.ts" ]
                    "the other globs still give their paths"

                match protection.Skipped with
                | [ skipped ] ->
                    Expect.equal skipped.Glob "**/*.snap" "the glob"
                    Expect.stringContains skipped.Reason $"{Goal.MaxExpanded + 1} files match it" "why"
                | other -> failtest $"{other}"

                Expect.equal
                    (GoalCodecs.protection.Decode(GoalCodecs.protection.Encode protection))
                    (Ok protection)
                    "round trip"

                let atLimit = Goal.protection [ "**/*.snap" ] (List.truncate Goal.MaxExpanded many)
                Expect.equal atLimit.Paths.Length Goal.MaxExpanded "up to the limit, every file"
                Expect.isEmpty atLimit.Skipped "none skipped"

                let unread =
                    { Goal.tamperOf [ "tests/**" ] [ "tests/a.fs" ] [] with
                        Unread = Some "the worker's run does not read"
                    }

                Expect.equal
                    (GoalCodecs.tamper.Decode(GoalCodecs.tamper.Encode unread))
                    (Ok unread)
                    "an error round trips"

                Expect.equal
                    (Json.serialize (GoalCodecs.tamper.Encode unread))
                    """{"error":"the worker's run does not read","paths":["tests/a.fs"],"refused":0,"restored":1}"""
                    "recorded, keys in canonical order"
            }


            test "tamper attempts: put back and refused, counted per iteration and summed for the goal" {
                let protect = [ "tests/**"; "ci/check.sh" ]

                let first =
                    Goal.tamperOf protect [ "tests/a.fs" ] [ "ci/check.sh"; "src/free.fs"; "ci/check.sh" ]

                Expect.equal
                    first
                    {
                        Restored = 1
                        Refused = 2
                        Paths = [ "ci/check.sh"; "tests/a.fs" ]
                        Unread = None
                    }
                    "refusals of unprotected paths (the agent's own policy) are not the goal's"

                Expect.equal first.Attempts 3 "attempts"
                Expect.equal (GoalCodecs.tamper.Decode(GoalCodecs.tamper.Encode first)) (Ok first) "round trip"

                Expect.equal
                    (Json.serialize (GoalCodecs.tamper.Encode first))
                    """{"paths":["ci/check.sh","tests/a.fs"],"refused":2,"restored":1}"""
                    "its JSON"

                let counted (n: int) (tamper: Tamper option) = { failing n with Tamper = tamper }

                Expect.isNone (Goal.tamper [ failing 1; failing 2 ]) "not counted: none"

                let total =
                    Goal.tamper
                        [
                            counted 1 (Some first)
                            counted 2 (Some(Goal.tamperOf protect [ "tests/b.fs" ] []))
                        ]

                match total with
                | Some total ->
                    Expect.equal (total.Attempts, total.Refused, total.Restored) (4, 2, 2) "summed"

                    Expect.equal
                        (Json.serialize (Goal.tamperJson total))
                        """{"attempts":4,"refused":2,"restored":2}"""
                        "the totals, keys in canonical order"
                | None -> failtest "counted"

                let g =
                    spec
                        """{"objective":"tests pass","verify":[{"kind":"command","name":"tests","run":"dotnet test"}],"protect":["tests/**"]}"""

                let passed =
                    { iteration 2 [ "a.fs" ] [ result "tests" true 0 ] with
                        Tamper = Some(Goal.tamperOf protect [] [])
                    }

                match Goal.decide g [ counted 1 (Some first); passed ] with
                | Verdict.Complete evidence ->
                    let tamper = evidence |> List.find (fun e -> e.Kind = "tamper")

                    Expect.equal
                        tamper.Summary
                        "3 attempt(s) to change protected paths (2 refused, 1 put back)"
                        "summary"

                    Expect.equal (Json.serialize tamper.Detail) """{"attempts":3,"refused":2,"restored":1}""" "detail"
                | other -> failtest $"{other}"

                match
                    Goal.decide
                        basic
                        [
                            { failing 1 with
                                Checks = [ result "tests" true 0 ]
                            }
                        ]
                with
                | Verdict.Complete evidence ->
                    Expect.isFalse (evidence |> List.exists (fun e -> e.Kind = "tamper")) "none when not counted"
                | other -> failtest $"{other}"
            }

            test "the handoff says writes to protected paths are refused where they are guarded, and how many were" {
                let g =
                    spec
                        """{"objective":"tests pass","verify":[{"kind":"command","name":"tests","run":"dotnet test"}],"protect":["tests/**"]}"""

                Expect.stringContains
                    (Goal.handoffFor true g [])
                    "Never change these paths (writes to them are refused, and changes to them are put back): tests/**"
                    "guarded"

                Expect.stringContains
                    (Goal.handoff g [])
                    "Never change these paths (changes to them are put back): tests/**"
                    "as before for goals begun before"

                let refused =
                    { failing 1 with
                        Tamper = Some(Goal.tamperOf [ "tests/**" ] [] [ "tests/a.fs"; "tests/b.fs" ])
                    }

                Expect.stringContains
                    (Goal.handoffFor true g [ refused ])
                    "  2 writes to protected paths were refused."
                    "the progress names the refusals"

                let continued =
                    { g with
                        Context = GoalContext.Continue
                    }

                Expect.stringContains
                    (Goal.handoffFor
                        true
                        continued
                        [
                            { refused with
                                Tamper = Some(Goal.tamperOf [ "tests/**" ] [] [ "tests/a.fs" ])
                            }
                        ])
                    "1 write to a protected path was refused."
                    "a continued session too"

                Expect.isFalse ((Goal.handoffFor true g [ failing 1 ]).Contains "refused.") "nothing when none was"
            }
        ]
