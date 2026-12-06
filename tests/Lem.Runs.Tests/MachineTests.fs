/// The run machine's rules, one scenario each, without a host: what each command appends, what it is
/// refused with, and what the run asks its host to do.
module Lem.Runs.Tests.MachineTests

open Expecto
open Lem.Contracts
open Lem.Machines
open Lem.Runs
open Lem.Runs.Tests.Support

[<Tests>]
let tests =
    testList
        "Run machine"
        [
            test "a run is created once, and its program is driven with the wall timer armed" {
                Expect.equal (fresh |> start "a" |> rejected) Rejections.New "nothing before creation"
                Expect.equal bounded.State.Status RunStatus.Active "active"

                Expect.equal
                    bounded.LastIntents
                    [
                        Intent.Drive { Run = "r1"; Recovering = [] }
                        Intent.ArmWall(epoch + second + 3600L * second)
                    ]
                    "drive, and the deadline an hour after creation"

                Expect.equal
                    (bounded |> send alice (Command.Create(spec "r1" Budget.unlimited)) |> rejected)
                    Rejections.Created
                    "once"

                Expect.equal
                    (fresh
                     |> send
                         alice
                         (Command.Create
                             { spec "r1" Budget.unlimited with
                                 Kind = " "
                             })
                     |> rejected)
                    Rejections.Invalid
                    "a kind is required"

                Expect.equal
                    (fresh
                     |> send
                         alice
                         (Command.Create
                             { spec "r1" Budget.unlimited with
                                 Depth = 1
                             })
                     |> rejected)
                    Rejections.Invalid
                    "a child has a parent"

                Expect.equal
                    (fresh
                     |> send alice (Command.Create(spec "r1" (budget (Some -1m) None None None)))
                     |> rejected)
                    Rejections.Invalid
                    "no negative budgets"
            }

            test "a step's output is recorded; a done step never starts again, a failed one starts again" {
                let run = bounded |> start "logs" |> finish "logs" (Json.String "3 failing")

                Expect.equal (Run.output "logs" run.State) (Some(Json.String "3 failing")) "recorded"
                Expect.equal (run |> start "logs" |> rejected) Rejections.StepDone "never again"

                let failed =
                    run
                    |> start "fix"
                    |> send system (Command.EndStep("fix", StepOutcome.Failed "tests still fail"))
                    |> start "fix"

                Expect.equal (appended failed) [ "started fix (run) \"step fix\" #2" ] "attempt 2"
                Expect.equal (stepOf "fix" failed).Spent.Steps 2 "both attempts counted"
                Expect.equal (failed |> start "fix" |> rejected) Rejections.StepRunning "not twice at once"

                Expect.equal
                    (failed
                     |> send system (Command.StartStep { step "x" with Parent = Some "nope" })
                     |> rejected)
                    Rejections.UnknownStep
                    "a parent step must exist"

                let nested =
                    failed
                    |> send
                        system
                        (Command.StartStep
                            { step "fix/1" with
                                Parent = Some "fix"
                            })

                Expect.equal (stepOf "fix/1" nested).Parent (Some "fix") "steps form a tree"
            }

            test "notes are posted on a run that has not ended, trimmed and bounded (T304j)" {
                let noted =
                    bounded
                    |> start "fix"
                    |> send system (Command.Note(Some "fix", "  halfway there \n"))

                Expect.equal (appended noted) [ "noted fix: halfway there" ] "trimmed"
                Expect.equal noted.LastIntents [] "a note asks the host for nothing"
                Expect.equal (stepOf "fix" noted).Note (Some "halfway there") "the step's latest note"
                Expect.equal noted.State.Note (Some "halfway there") "the run's latest note"

                let later = noted |> send system (Command.Note(None, "almost done"))
                Expect.equal later.State.Note (Some "almost done") "the latest wins"
                Expect.equal (stepOf "fix" later).Note (Some "halfway there") "a run's note leaves the step's"

                let paused = later |> send alice (Command.Pause "lunch")

                Expect.equal
                    (paused |> send system (Command.Note(None, "still going")) |> appended)
                    [ "noted still going" ]
                    "a paused run's work may still report"

                Expect.equal
                    (noted |> send system (Command.Note(None, "   ")) |> rejected)
                    Rejections.Invalid
                    "not blank"

                Expect.equal (noted |> send system (Command.Note(None, "")) |> rejected) Rejections.Invalid "not empty"

                Expect.equal
                    (noted
                     |> send system (Command.Note(None, String.replicate (Run.NoteMaxChars + 1) "x"))
                     |> rejected)
                    Rejections.Invalid
                    "bounded"

                Expect.equal
                    (noted |> send system (Command.Note(Some "nope", "hi")) |> rejected)
                    Rejections.UnknownStep
                    "an unknown step"

                Expect.equal (fresh |> send system (Command.Note(None, "hi")) |> rejected) Rejections.New "not created"

                Expect.equal
                    (noted
                     |> send alice (Command.Cancel "enough")
                     |> send system (Command.Note(None, "late"))
                     |> rejected)
                    Rejections.Ended
                    "not once it ended"
            }

            test "steps wait and resume; the run shows waiting when every live step waits" {
                let waiting =
                    bounded
                    |> start "approve"
                    |> send system (Command.WaitStep("approve", "Open PR?"))

                Expect.equal (stepOf "approve" waiting).Status (StepStatus.Waiting "Open PR?") "waiting"
                Expect.isTrue (Run.isWaiting waiting.State) "the run waits"

                let resumed = waiting |> send system (Command.ResumeStep "approve")
                Expect.equal (stepOf "approve" resumed).Status StepStatus.Running "running again"
                Expect.isFalse (Run.isWaiting resumed.State) "no longer"

                Expect.equal
                    (resumed |> send system (Command.ResumeStep "approve") |> rejected)
                    Rejections.StepRunning
                    "not waiting"

                Expect.equal (bounded |> finish "none" Json.Null |> rejected) Rejections.UnknownStep "unknown"
            }

            test "reservations are checked with the append: steps never reserve more than is left" {
                let one = bounded |> reserving "a" (spend 6m 0L)
                Expect.equal one.State.Budget.Reserved (spend 6m 0L) "reserved"

                let two = one |> reserving "b" (spend 6m 0L)
                Expect.equal (appended two) [ "exhausted usd" ] "$12 > $10: no step, the run is limited"
                Expect.equal two.State.Status (RunStatus.BudgetLimited [ Dimension.Usd ]) "budget limited"
                Expect.isNone (Run.tryStep "b" two.State) "b did not start"

                Expect.equal
                    (two |> start "c" |> rejected)
                    Rejections.Budget
                    "nothing starts until the budget is raised"

                // The running step goes on, spends less than it reserved, and its end releases the rest.
                let spent = two |> charge "a" 2m 100L
                Expect.equal spent.State.Budget.Spent { Usd = 2m; Tokens = 100L; Steps = 1 } "spent"
                Expect.equal spent.State.Budget.Reserved (spend 4m 0L) "the charge draws on the reservation"
                let ended = spent |> finish "a" Json.Null
                Expect.equal ended.State.Budget.Reserved Spend.zero "released"
            }

            test "a charge that reaches a limit is recorded, and the run becomes budget-limited" {
                let run = bounded |> start "a" |> charge "a" 4m 600L |> charge "a" 1m 500L

                Expect.equal
                    (appended run)
                    [ "charged a $1, 500 tokens, 0 steps"; "exhausted tokens" ]
                    "recorded, then limited"

                Expect.equal run.State.Budget.Spent.Tokens 1100L "spent is what was spent"

                let more = run |> charge "a" 6m 0L
                Expect.equal more.State.Status (RunStatus.BudgetLimited [ Dimension.Tokens; Dimension.Usd ]) "both"
                Expect.equal (more |> charge "zzz" 1m 0L |> rejected) Rejections.UnknownStep "charges name a step"

                Expect.equal
                    (more |> send system (Command.Charge("a", spend -1m 0L)) |> rejected)
                    Rejections.Invalid
                    "no negative charges"
            }

            test "steps run out when one cannot start" {
                let run = created (budget None None (Some 2) None) |> start "a" |> start "b"
                Expect.equal run.State.Status RunStatus.Active "two steps fit"
                let third = run |> start "c"
                Expect.equal (appended third) [ "exhausted steps" ] "the third does not"
            }

            test "raising the budget is recorded with its grant and makes room again" {
                let limited = bounded |> start "a" |> charge "a" 10m 0L
                Expect.equal limited.State.Status (RunStatus.BudgetLimited [ Dimension.Usd ]) "limited"
                Expect.equal (limited |> send bob Command.Resume |> rejected) Rejections.Budget "resume is not a raise"

                let raised =
                    limited
                    |> send bob (Command.ExtendBudget(budget (Some 5m) None None None, Some "grant-7"))

                Expect.equal
                    (appended raised)
                    [ "extended by $5 by user:bob"; "resumed by user:bob" ]
                    "raised, and active again"

                Expect.equal raised.State.Budget.Limits.Usd (Some 15m) "$15"
                Expect.contains raised.LastIntents (Intent.Drive { Run = "r1"; Recovering = [] }) "the program is woken"

                let short =
                    bounded
                    |> start "a"
                    |> charge "a" 10m 1000L
                    |> send bob (Command.ExtendBudget(budget (Some 5m) None None None, None))

                Expect.equal short.State.Status (RunStatus.BudgetLimited [ Dimension.Tokens ]) "tokens still out"

                Expect.equal
                    (bounded |> send bob (Command.ExtendBudget(Budget.unlimited, None)) |> rejected)
                    Rejections.Invalid
                    "a raise raises something"

                let active =
                    bounded |> send bob (Command.ExtendBudget(budget None None (Some 1) None, None))

                Expect.equal active.State.Budget.Limits.Steps (Some 6) "a raise of an active run"
                Expect.equal active.State.Status RunStatus.Active "still active"

                let unlimited =
                    created Budget.unlimited
                    |> send bob (Command.ExtendBudget(budget (Some 5m) None None None, None))

                Expect.equal unlimited.State.Budget.Limits.Usd None "no limit stays no limit"
            }

            test "the wall clock: the timer limits the run once the deadline passed, a raise moves it" {
                let early = bounded |> send system Command.ExpireWall
                Expect.equal (appended early) [] "too early: an old timer changes nothing"

                let late = bounded |> wait 3600L |> send system Command.ExpireWall
                Expect.equal late.State.Status (RunStatus.BudgetLimited [ Dimension.Wall ]) "limited"
                Expect.equal (late |> send system Command.ExpireWall |> appended) [] "once"

                let raised =
                    late
                    |> send bob (Command.ExtendBudget(budget None None None (Some 600L), Some "g"))

                Expect.equal raised.State.Status RunStatus.Active "active again"

                Expect.contains
                    raised.LastIntents
                    (Intent.ArmWall(epoch + second + 4200L * second))
                    "the timer is armed for the new deadline"

                let pastStart = bounded |> wait 4000L |> start "a"
                Expect.equal (appended pastStart) [ "exhausted wall" ] "a step past the deadline does not start"
            }

            test "children get carved budgets, reserved in the parent until they report" {
                let parent = bounded |> start "a" |> charge "a" 4m 0L

                let carved =
                    parent |> startChild "fix" "r2" (budget (Some 100m) None (Some 2) (Some 60L))

                Expect.equal
                    (appended carved)
                    [
                        "started fix (sub) \"step fix\" #1"
                        "carved $6, tokens 1000, steps 2, wall 60s for r2 of fix"
                    ]
                    "what is left, capped by what it asked"

                Expect.equal
                    carved.LastIntents
                    [
                        Intent.CreateChild
                            {
                                Id = "r2"
                                Kind = "goal"
                                Title = "child r2"
                                Input = Json.Null
                                Budget = budget (Some 6m) (Some 1000L) (Some 2) (Some 60L)
                                Parent = Some { Run = "r1"; Step = "fix" }
                                Depth = 1
                                MaxDepth = Run.DefaultMaxDepth
                            }
                    ]
                    "the host creates the child"

                Expect.equal
                    carved.State.Budget.Reserved
                    { Usd = 6m; Tokens = 1000L; Steps = 2 }
                    "reserved in the parent"

                Expect.equal
                    (carved |> reserving "b" (spend 0.01m 0L) |> appended)
                    [ "exhausted usd" ]
                    "nothing left beside the child"

                let reported =
                    carved
                    |> send
                        system
                        (Command.ChildEnded(
                            "fix",
                            "r2",
                            RunEnd.Complete(Json.String "fixed", []),
                            { Usd = 1.5m; Tokens = 300L; Steps = 2 }
                        ))

                Expect.equal
                    (Run.output "fix" reported.State)
                    (Some(Json.String "fixed"))
                    "the child's output is the step's"

                Expect.equal reported.State.Budget.Reserved Spend.zero "the rest is released"

                Expect.equal
                    reported.State.Budget.Spent
                    { Usd = 5.5m; Tokens = 300L; Steps = 4 }
                    "what the child spent is charged"

                Expect.equal
                    (reported
                     |> send system (Command.ChildEnded("fix", "r2", RunEnd.Failed "x", Spend.zero))
                     |> rejected)
                    Rejections.UnknownChild
                    "reported once"
            }

            test "a child with nothing to carve is not started, and nesting is bounded" {
                let empty =
                    bounded |> start "a" |> charge "a" 9.5m 0L |> reserving "b" (spend 0.5m 0L)

                let refused = empty |> startChild "c" "r2" Budget.unlimited
                Expect.equal (appended refused) [ "exhausted usd" ] "no dollars left to carve"

                let deep =
                    fresh
                    |> send
                        system
                        (Command.Create
                            { spec "r9" Budget.unlimited with
                                Parent = Some { Run = "r8"; Step = "s" }
                                Depth = 2
                                MaxDepth = 2
                            })

                Expect.equal (deep |> startChild "c" "r10" Budget.unlimited |> rejected) Rejections.TooDeep "too deep"

                Expect.equal
                    (bounded |> startChild "c" "r1" Budget.unlimited |> rejected)
                    Rejections.Invalid
                    "not itself"

                let unlimited =
                    created Budget.unlimited
                    |> startChild "c" "r2" (budget (Some 1m) None None None)

                Expect.equal (stepOf "c" unlimited).Child.Value.Allotment (budget (Some 1m) None None None) "as asked"
            }

            test "pause, stuck and blocked refuse new steps; running steps go on; resume drives again" {
                let paused = bounded |> start "a" |> send bob (Command.Pause "lunch")
                Expect.equal paused.State.Status (RunStatus.Paused "lunch") "paused"
                Expect.equal (paused |> start "b" |> rejected) Rejections.Paused "no new steps"
                Expect.equal (paused |> finish "a" Json.Null |> appended).Length 1 "running steps go on"
                Expect.equal (paused |> send bob (Command.Pause "again") |> rejected) Rejections.Paused "once"
                let resumed = paused |> send alice Command.Resume
                Expect.equal resumed.LastIntents [ Intent.Drive { Run = "r1"; Recovering = [] } ] "driven again"
                Expect.equal (resumed |> send alice Command.Resume |> rejected) Rejections.NotPaused "active"

                let stuck = bounded |> send system (Command.Stick "same failing checks")
                Expect.equal (stuck |> start "b" |> rejected) Rejections.NotActive "stuck"

                Expect.equal
                    (stuck |> send system (Command.Block [ "d1" ]) |> rejected)
                    Rejections.NotActive
                    "one at a time"

                let blocked = bounded |> send system (Command.Block [ "d1"; "d2" ])
                Expect.equal blocked.State.Status (RunStatus.Blocked [ "d1"; "d2" ]) "blocked"

                Expect.equal
                    (bounded |> send system (Command.Block []) |> rejected)
                    Rejections.Invalid
                    "names decisions"

                Expect.equal (blocked |> send alice Command.Resume).State.Status RunStatus.Active "unblocked"
            }

            test "a run completes only when no step is live; cancel and fail cancel live steps and children" {
                let busy = bounded |> start "a"
                Expect.equal (busy |> send system (Command.Complete(Json.Null, [])) |> rejected) Rejections.Busy "busy"

                let complete =
                    busy
                    |> finish "a" Json.Null
                    |> send system (Command.Complete(Json.String "ok", []))

                Expect.equal complete.State.Status (RunStatus.Ended(RunEnd.Complete(Json.String "ok", []))) "complete"
                Expect.equal complete.LastIntents [] "a root run reports to nobody"
                Expect.equal (complete |> start "b" |> rejected) Rejections.Ended "ended"
                Expect.equal (complete |> charge "a" 1m 0L |> appended).Length 1 "late charges are still recorded"

                let cancelled =
                    bounded
                    |> start "a"
                    |> startChild "fix" "r2" Budget.unlimited
                    |> send bob (Command.Cancel "wrong branch")

                Expect.equal
                    (appended cancelled)
                    [ "a cancelled"; "fix cancelled"; "ended cancelled: wrong branch by user:bob" ]
                    "live steps cancelled, then the end"

                Expect.equal
                    cancelled.LastIntents
                    [
                        Intent.CancelWork
                        Intent.CancelChild("r2", "the parent run ended: cancelled: wrong branch")
                    ]
                    "work and children cancelled"

                Expect.equal cancelled.State.Budget.Reserved Spend.zero "nothing reserved"

                // The child still reports what it spent, which is charged.
                let charged =
                    cancelled
                    |> send system (Command.ChildEnded("fix", "r2", RunEnd.Cancelled "parent", spend 1m 10L))

                Expect.equal (appended charged).Length 2 "reported and charged"
                Expect.equal (stepOf "fix" charged).Status StepStatus.Cancelled "still cancelled"

                Expect.equal
                    (bounded |> send system (Command.Impossible []) |> rejected)
                    Rejections.Invalid
                    "impossible needs evidence"
            }

            test "a child reports its end to its parent's step" {
                let childRun =
                    fresh
                    |> send
                        system
                        (Command.Create
                            { spec "r2" (budget (Some 1m) None None None) with
                                Parent = Some { Run = "r1"; Step = "fix" }
                                Depth = 1
                            })
                    |> start "a"
                    |> charge "a" 0.25m 10L
                    |> finish "a" Json.Null
                    |> send system (Command.Fail "gave up")

                Expect.equal
                    childRun.LastIntents
                    [
                        Intent.CancelWork
                        Intent.ReportEnd
                            {
                                Parent = { Run = "r1"; Step = "fix" }
                                Run = "r2"
                                End = RunEnd.Failed "gave up"
                                Spent = { Usd = 0.25m; Tokens = 10L; Steps = 1 }
                            }
                    ]
                    "reported with what it spent"

                Expect.equal (Run.recover childRun.State) childRun.LastIntents "recovery reports it again"
            }

            test "recovery: running steps are in doubt, the program is driven again, children asked for again" {
                let run =
                    created (budget (Some 10m) (Some 1000L) None (Some 3600L))
                    |> start "a"
                    |> start "b"
                    |> finish "b" Json.Null
                    |> start "gate"
                    |> send system (Command.WaitStep("gate", "approval"))
                    |> startChild "fix" "r2" Budget.unlimited

                let intents = Run.recover run.State

                Expect.equal
                    (intents |> List.take 2)
                    [
                        Intent.Drive { Run = "r1"; Recovering = [ "a" ] }
                        Intent.ArmWall(epoch + second + 3600L * second)
                    ]
                    "only the plain running step is in doubt: gates and children are durable"

                match intents |> List.skip 2 with
                | [ Intent.CreateChild child ] ->
                    Expect.equal
                        (child.Id, child.Kind, child.Parent)
                        ("r2", "goal", Some { Run = "r1"; Step = "fix" })
                        "the child again, as asked for"
                | other -> failtest (string other)

                let recovered = run |> send system Command.Recover
                Expect.equal (appended recovered) [ "a in doubt" ] "marked in doubt"
                Expect.equal (stepOf "a" recovered).Reserved Spend.zero "its reservation is released"

                Expect.equal
                    (recovered |> start "a" |> appended)
                    [ "started a (run) \"step a\" #2" ]
                    "it may start again"

                Expect.equal (Run.recover Run.initial) [] "nothing for an empty log"
            }

            test "commands are read through their JSON first" {
                let odd = bounded |> send system (Command.Pause "")
                Expect.equal odd.State.Status (RunStatus.Paused "") "an empty reason is fine"

                Expect.equal
                    (bounded
                     |> send system (Command.StartStep { step "" with Kind = "x" })
                     |> rejected)
                    Rejections.Invalid
                    "an id"
            }
            test "a run made from another starts with the steps done there, recorded (T215b)" {
                let original =
                    bounded
                    |> start "plan"
                    |> charge "plan" 1m 10L
                    |> finish "plan" (Json.String "the plan")
                    |> startChild "fix" "r2" (budget (Some 1m) None None None)
                    |> send
                        system
                        (Command.ChildEnded("fix", "r2", RunEnd.Complete(Json.String "fixed", []), Spend.zero))
                    |> start "verify"

                let copied = [ stepOf "plan" original; stepOf "fix" original ]
                let origin = { Run = "r1"; Step = Some "verify" }

                let fork =
                    fresh
                    |> send
                        alice
                        (Command.CreateFrom(
                            { spec "r9" Budget.unlimited with
                                Title = "again"
                            },
                            origin,
                            copied
                        ))

                Expect.equal
                    (appended fork)
                    [
                        "created workflow r9 \"again\" by user:alice"
                        "forked from r1 at verify with 2 steps recorded"
                    ]
                    "created, then derived"

                Expect.equal fork.State.Origin (Some origin) "where it came from"
                Expect.equal (fork.State.Steps |> List.map _.Id) [ "plan"; "fix" ] "the steps, in order"
                Expect.equal (Run.output "plan" fork.State) (Some(Json.String "the plan")) "their outputs answer"

                Expect.equal
                    ((stepOf "fix" fork).Child |> Option.bind _.End)
                    (Some(RunEnd.Complete(Json.String "fixed", [])))
                    "a child's end too"

                Expect.equal fork.State.Budget.Spent Spend.zero "they cost it nothing"
                Expect.equal (stepOf "plan" fork).Spent Spend.zero "nor their steps"
                Expect.equal fork.LastIntents [ Intent.Drive { Run = "r9"; Recovering = [] } ] "its program is driven"
                Expect.equal (fork |> start "plan" |> rejected) Rejections.StepDone "a copied step never runs again"

                Expect.equal
                    (fork |> start "verify" |> appended)
                    [ "started verify (run) \"step verify\" #1" ]
                    "the fork's step runs"

                let relaunch =
                    fresh
                    |> send alice (Command.CreateFrom(spec "r8" Budget.unlimited, { Run = "r1"; Step = None }, []))

                Expect.equal relaunch.State.Origin (Some { Run = "r1"; Step = None }) "relaunched"
                Expect.isEmpty relaunch.State.Steps "from the start"
            }

            test "only root runs are made from others, of steps that are over" {
                let origin = { Run = "r1"; Step = None }
                let running = bounded |> start "a"

                let child =
                    { spec "r9" Budget.unlimited with
                        Parent = Some { Run = "r1"; Step = "x" }
                        Depth = 1
                    }

                Expect.equal
                    (fresh |> send alice (Command.CreateFrom(child, origin, [])) |> rejected)
                    Rejections.Invalid
                    "a child"

                Expect.equal
                    (fresh
                     |> send alice (Command.CreateFrom(spec "r9" Budget.unlimited, origin, [ stepOf "a" running ]))
                     |> rejected)
                    Rejections.Invalid
                    "a running step"

                // Marked done, but its child run still goes: not over.
                let liveChild =
                    { stepOf "fix" (bounded |> startChild "fix" "r2" Budget.unlimited) with
                        Status = StepStatus.Ended(StepOutcome.Done Json.Null)
                    }

                Expect.equal
                    (fresh
                     |> send alice (Command.CreateFrom(spec "r9" Budget.unlimited, origin, [ liveChild ]))
                     |> rejected)
                    Rejections.Invalid
                    "a step whose child run still goes"

                Expect.equal
                    (fresh
                     |> send alice (Command.CreateFrom(spec "r1" Budget.unlimited, origin, []))
                     |> rejected)
                    Rejections.Invalid
                    "from itself"

                Expect.equal
                    (bounded
                     |> send alice (Command.CreateFrom(spec "r1" Budget.unlimited, { Run = "r0"; Step = None }, []))
                     |> rejected)
                    Rejections.Created
                    "created already"
            }
        ]
