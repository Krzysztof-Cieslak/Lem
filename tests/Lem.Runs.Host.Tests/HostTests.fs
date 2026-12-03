/// The run host, one scenario per guarantee: programs drive runs, steps are durable and resume by
/// replay after a restart, budgets suspend and raises resume, children get carved budgets and report
/// back, cancellation reaches work and children, the wall clock limits runs, and a run replays from its
/// log.
module Lem.Runs.Host.Tests.HostTests

open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Runs
open Lem.Runs.Host
open Lem.Runs.Host.Tests.Support

let private ended (fixture: Fixture) (run: string) =
    match (state fixture run).Status with
    | RunStatus.Ended ended -> ended
    | other -> failtest ("not ended: " + string other)

/// A parent whose one step is a child run of kind `child` with up to $4.
let private parent (counts: Counts) : RunProgram<Env> =
    RunProgram.create "parent" (fun context ->
        eff {
            let! child =
                context.Child
                    (RunProgram.step "fix" "sub" "fix it" "sha256:fix")
                    {
                        Run = context.Run.Id + "-fix"
                        Kind = "child"
                        Title = "fix it"
                        Input = Json.Null
                        Budget = budget (Some 4m) None None
                    }

            counts.Add(context.Run.Id + "/after")

            match child with
            | RunEnd.Complete(output, _) -> return ProgramEnd.Complete(output, [])
            | other -> return ProgramEnd.Fail(string other)
        })

[<Tests>]
let tests =
    testList
        "Run host"
        [
            test "a program runs each step once, records its output and completes the run" {
                let counts = Counts()
                let fixture = create [ steps "pipeline" counts [ "a", 0.0, 0m; "b", 0.0, 1.5m ] ]

                Expect.isTrue
                    (createRun fixture (spec "r1" "pipeline" (budget (Some 10m) None None))
                     |> function
                         | Accepted _ -> true
                         | _ -> false)
                    "created"

                Expect.equal (ended fixture "r1") (RunEnd.Complete(Json.String "b", [])) "complete"

                Expect.equal
                    (lines fixture "r1")
                    [
                        "#1 created pipeline r1 \"r1\" by user:alice"
                        "#2 started a (run) \"a\" #1"
                        "#3 a done \"a\""
                        "#4 started b (run) \"b\" #1"
                        "#5 charged b $1.5, 0 tokens, 0 steps"
                        "#6 b done \"b\""
                        "#7 ended complete (0 evidence) by system"
                    ]
                    "the log"

                Expect.equal (counts.Of "r1/a", counts.Of "r1/b") (1, 1) "once each"
                Expect.equal (state fixture "r1").Budget.Spent.Usd 1.5m "charged"
            }

            test "after a restart, done steps answer from the log and the step in doubt runs again" {
                let counts = Counts()

                let program =
                    steps "pipeline" counts [ "a", 0.0, 0m; "slow", 10.0, 0m; "c", 0.0, 0m ]

                let fixture = create [ program ]
                createRun fixture (spec "r1" "pipeline" Budget.unlimited) |> ignore
                Expect.equal (Run.tryStep "slow" (state fixture "r1")).Value.Status StepStatus.Running "slow runs"

                let again = restart fixture
                let recovered = state again "r1"
                Expect.equal (Run.tryStep "slow" recovered).Value.Attempt 2 "in doubt, then started again"
                Expect.contains (lines again "r1") "#5 slow in doubt" "recorded in doubt"
                advance again (seconds 10.0)
                Expect.equal (ended again "r1") (RunEnd.Complete(Json.String "c", [])) "complete"
                Expect.equal (counts.Of "r1/a", counts.Of "r1/slow", counts.Of "r1/c") (1, 2, 1) "a ran once"
            }

            test "a run out of steps suspends its program; a raise resumes it where it was" {
                let counts = Counts()

                let fixture =
                    create [ steps "pipeline" counts [ "a", 0.0, 0m; "b", 0.0, 0m; "c", 0.0, 0m ] ]

                createRun fixture (spec "r1" "pipeline" (budget None (Some 2) None)) |> ignore
                Expect.equal (state fixture "r1").Status (RunStatus.BudgetLimited [ Dimension.Steps ]) "limited"

                send fixture "r1" "raise" bob (Command.ExtendBudget(budget None (Some 1) None, Some "grant-1"))
                |> ignore

                Expect.equal (ended fixture "r1") (RunEnd.Complete(Json.String "c", [])) "complete"
                Expect.equal (counts.Of "r1/a", counts.Of "r1/b", counts.Of "r1/c") (1, 1, 1) "each step once"
            }

            test "a pause stops new steps; a resume drives the program again" {
                let counts = Counts()
                let fixture = create [ steps "pipeline" counts [ "a", 10.0, 0m; "b", 0.0, 0m ] ]
                createRun fixture (spec "r1" "pipeline" Budget.unlimited) |> ignore
                send fixture "r1" "pause" bob (Command.Pause "lunch") |> ignore
                advance fixture (seconds 10.0)
                Expect.equal (state fixture "r1").Status (RunStatus.Paused "lunch") "paused"
                Expect.equal (Run.output "a" (state fixture "r1")) (Some(Json.String "a")) "the running step finished"
                Expect.isNone (Run.tryStep "b" (state fixture "r1")) "b did not start"
                send fixture "r1" "resume" bob Command.Resume |> ignore
                Expect.equal (ended fixture "r1") (RunEnd.Complete(Json.String "b", [])) "complete"
                Expect.equal (counts.Of "r1/a") 1 "a once"
            }

            test "a child run gets a carved budget, runs its program and reports to the parent's step" {
                let counts = Counts()
                let fixture = create [ parent counts; steps "child" counts [ "x", 0.0, 1.5m ] ]
                createRun fixture (spec "r1" "parent" (budget (Some 10m) None None)) |> ignore
                let child = state fixture "r1-fix"
                Expect.equal child.Budget.Limits.Usd (Some 4m) "carved"
                Expect.equal child.Parent (Some { Run = "r1"; Step = "fix" }) "its parent"

                Expect.equal
                    (ended fixture "r1")
                    (RunEnd.Complete(Json.String "x", []))
                    "the parent completes with the child's output"

                let parentState = state fixture "r1"
                Expect.equal parentState.Budget.Spent.Usd 1.5m "the child's spending is charged to the parent"
                Expect.equal parentState.Budget.Reserved Spend.zero "the rest released"
            }

            test "cancelling a run cancels its work and its children" {
                let counts = Counts()
                let fixture = create [ parent counts; steps "child" counts [ "x", 60.0, 0m ] ]
                createRun fixture (spec "r1" "parent" Budget.unlimited) |> ignore

                Expect.equal
                    (Run.tryStep "x" (state fixture "r1-fix")).Value.Status
                    StepStatus.Running
                    "the child works"

                send fixture "r1" "cancel" bob (Command.Cancel "wrong branch") |> ignore
                Expect.equal (ended fixture "r1") (RunEnd.Cancelled "wrong branch") "cancelled"

                match ended fixture "r1-fix" with
                | RunEnd.Cancelled _ -> ()
                | other -> failtest (string other)

                Expect.equal (Run.tryStep "x" (state fixture "r1-fix")).Value.Status StepStatus.Cancelled "its step too"
                advance fixture (seconds 60.0)
                Expect.equal (counts.Of "r1/after") 0 "the parent's program never went on"
                Expect.isTrue ((state fixture "r1").Steps.Head.Child.Value.End.IsSome) "the child reported its end"
            }

            test "the wall clock limits a run; the running step finishes, the next one waits for a raise" {
                let counts = Counts()
                let fixture = create [ steps "pipeline" counts [ "a", 120.0, 0m; "b", 0.0, 0m ] ]
                createRun fixture (spec "r1" "pipeline" (budget None None (Some 60L))) |> ignore
                advance fixture (seconds 60.0)
                Expect.equal (state fixture "r1").Status (RunStatus.BudgetLimited [ Dimension.Wall ]) "limited"
                advance fixture (seconds 60.0)
                Expect.equal (Run.output "a" (state fixture "r1")) (Some(Json.String "a")) "a finished"
                Expect.isNone (Run.tryStep "b" (state fixture "r1")) "b waits"

                send fixture "r1" "raise" bob (Command.ExtendBudget(budget None None (Some 600L), Some "g"))
                |> ignore

                Expect.equal (ended fixture "r1") (RunEnd.Complete(Json.String "b", [])) "complete"
            }

            test "a program that throws fails the run, naming the exception's type only" {
                let fixture =
                    create [ RunProgram.create "broken" (fun _ -> fun _ -> invalidOp "secret detail") ]

                createRun fixture (spec "r1" "broken" Budget.unlimited) |> ignore

                Expect.equal
                    (ended fixture "r1")
                    (RunEnd.Failed "the run's program failed: InvalidOperationException")
                    "failed"
            }

            test "runs of kinds without a program are driven from outside" {
                let fixture = create []
                createRun fixture (spec "r1" "adhoc" Budget.unlimited) |> ignore
                Expect.equal (state fixture "r1").Status RunStatus.Active "waits for its driver"
            }

            test "a run replays from its log: the same program matches, a changed one diverges" {
                let counts = Counts()
                let program = steps "pipeline" counts [ "a", 0.0, 0m; "b", 0.0, 0m ]
                let fixture = create [ program ]
                createRun fixture (spec "r1" "pipeline" Budget.unlimited) |> ignore
                let final = state fixture "r1"

                Expect.equal
                    (runIn fixture.Env (RunReplay.check program final))
                    (Ok(ProgramEnd.Complete(Json.String "b", [])))
                    "matches, without running any work"

                Expect.equal (counts.Of "r1/a") 1 "no work ran again"

                match
                    runIn fixture.Env (RunReplay.check (steps "pipeline" counts [ "a", 0.0, 0m; "z", 0.0, 0m ]) final)
                with
                | Error divergence -> Expect.equal divergence.Step (Some "z") "names the step"
                | other -> failtest (string other)
            }

            test "the runs capability creates runs and waits for their end" {
                let counts = Counts()
                let fixture = create [ steps "pipeline" counts [ "a", 5.0, 0m ] ]
                let runs = RunHost.capability fixture.Host

                let created =
                    runs.Send
                        "r1"
                        (IdempotencyKey "k")
                        alice
                        (Command.Create(spec "r1" "pipeline" Budget.unlimited))
                        System.Threading.CancellationToken.None

                Expect.isTrue
                    (match completed created with
                     | Accepted _ -> true
                     | _ -> false)
                    "created"

                let ending = runs.AwaitEnd "r1" System.Threading.CancellationToken.None
                Expect.isFalse ending.IsCompleted "still running"
                advance fixture (seconds 5.0)
                Expect.equal (completed ending) (RunEnd.Complete(Json.String "a", [])) "its end"
            }

            test "after a restart, a parent whose child ends completes" {
                let counts = Counts()

                let program =
                    RunProgram.create "p2" (fun context ->
                        eff {
                            let! _ =
                                context.Step
                                    (RunProgram.step "b" "run" "b" "sha256:b")
                                    (work counts context.Run.Id "b" 10.0 0m)

                            let! child =
                                context.Child
                                    (RunProgram.step "fix" "sub" "fix it" "sha256:fix")
                                    {
                                        Run = context.Run.Id + "-fix"
                                        Kind = "child"
                                        Title = "fix"
                                        Input = Json.Null
                                        Budget = budget (Some 2m) None None
                                    }

                            match child with
                            | RunEnd.Complete(output, _) -> return ProgramEnd.Complete(output, [])
                            | other -> return ProgramEnd.Fail(string other)
                        })

                let fixture = create [ program; steps "child" counts [ "x", 0.0, 0.5m ] ]
                createRun fixture (spec "r1" "p2" (budget (Some 10m) None None)) |> ignore
                let again = restart fixture
                state again "r1" |> ignore
                advance again (seconds 10.0)

                Expect.equal
                    (state again "r1").Status
                    (RunStatus.Ended(RunEnd.Complete(Json.String "x", [])))
                    (String.concat "\n" (lines again "r1"))
            }

            test "the same inputs give the same logs" {
                let once () =
                    let counts = Counts()

                    let fixture =
                        create [ parent counts; steps "child" counts [ "x", 3.0, 0.5m; "y", 0.0, 0m ] ]

                    createRun fixture (spec "r1" "parent" (budget (Some 10m) None None)) |> ignore
                    advance fixture (seconds 3.0)
                    lines fixture "r1" @ lines fixture "r1-fix"

                Expect.equal (once ()) (once ()) "identical"
            }
        ]
