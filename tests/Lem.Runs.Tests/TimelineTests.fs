/// Runs' timelines (spec §19.3, T215): the rows every client draws, from runs' states.
module Lem.Runs.Tests.TimelineTests

open Expecto
open Lem.Contracts
open Lem.Runs
open Lem.Runs.Tests.Support

[<Tests>]
let tests =
    testList
        "timeline"
        [
            test "steps in start order, children under their parents, marks and details" {
                let drive =
                    created (budget (Some 10m) None None None)
                    |> start "logs"
                    |> finish "logs" (Json.String "ok")
                    |> send system (Command.StartStep { step "each" with Kind = "fanOut" })
                    |> send
                        system
                        (Command.StartStep
                            { step "each/0" with
                                Parent = Some "each"
                            })
                    |> send system (Command.EndStep("each/0", StepOutcome.Failed "exit code 1\nmore"))
                    |> send
                        system
                        (Command.StartStep
                            { step "each/1" with
                                Parent = Some "each"
                            })
                    |> start "gate"
                    |> send system (Command.WaitStep("gate", "approval: Ship it?"))
                    |> start "skip"
                    |> send system (Command.EndStep("skip", StepOutcome.Skipped "when: false"))

                let rows = RunTimeline.rows (fun _ -> None) Set.empty drive.State

                Expect.equal
                    (rows |> List.map (fun r -> r.Step, r.Depth, r.Mark))
                    [
                        "logs", 0, TimelineMark.Done
                        "each", 0, TimelineMark.Running
                        "each/0", 1, TimelineMark.Failed
                        "each/1", 1, TimelineMark.Running
                        "gate", 0, TimelineMark.Waiting
                        "skip", 0, TimelineMark.Skipped
                    ]
                    "the tree"

                let detailOf id =
                    (rows |> List.find (fun r -> r.Step = id)).Detail

                Expect.equal (detailOf "each/0") "exit code 1" "a failure's first line"
                Expect.equal (detailOf "gate") "approval: Ship it?" "why it waits"
                Expect.equal (detailOf "skip") "skipped: when: false" "why it was skipped"
                Expect.equal (RunTimeline.status drive.State) "running" "the run, in a word"
            }

            test "a step's latest note shows on its row, the run's on the run (T304j)" {
                let drive =
                    bounded
                    |> start "fix"
                    |> start "probe"
                    |> send system (Command.Note(Some "fix", "halfway\nsecond line"))
                    |> send system (Command.Note(None, "the run as a whole"))

                let rows = RunTimeline.rows (fun _ -> None) Set.empty drive.State

                Expect.equal
                    (rows |> List.map (fun r -> r.Step, r.Note))
                    [ "fix", Some "halfway"; "probe", None ]
                    "rows"

                Expect.equal (RunTimeline.note drive.State) (Some "the run as a whole") "the run's latest"
                Expect.equal (RunTimeline.note bounded.State) None "none yet"
            }

            test "a child run's steps show under its step once expanded and known" {
                let parent = bounded |> startChild "fix" "r2" (budget (Some 1m) None None None)

                let childState =
                    (created (budget None None None None)
                     |> fun d ->
                         { d with
                             State = { d.State with Id = "r2" }
                         }
                     |> start "iter-1")
                        .State

                let lookup run =
                    if run = "r2" then Some childState else None

                let folded = RunTimeline.rows lookup Set.empty parent.State
                Expect.equal (folded |> List.map _.Step) [ "fix" ] "collapsed"
                Expect.equal (folded.Head.Child) (Some "r2") "its child"

                let expanded = RunTimeline.rows lookup (Set.ofList [ "r1/fix" ]) parent.State

                Expect.equal
                    (expanded |> List.map (fun r -> r.Run, r.Step, r.Depth))
                    [ "r1", "fix", 0; "r2", "iter-1", 1 ]
                    "its steps under it"

                Expect.isTrue expanded.Head.Expanded "marked expanded"
            }
            test "a step's session: from its child run's input, known or as asked (T215b)" {
                let agentChild: ChildSpec =
                    { child "a1" Budget.unlimited with
                        Kind = "agent"
                        Input = Json.Object [ "agent", Json.String "reviewer"; "session", Json.String "agent-s1" ]
                    }

                let parent =
                    created Budget.unlimited
                    |> send system (Command.StartChild({ step "review" with Kind = "agent" }, agentChild))
                    |> start "plain"

                let rows = RunTimeline.rows (fun _ -> None) Set.empty parent.State
                Expect.equal (rows |> List.map _.Session) [ Some "agent-s1"; None ] "as the step asked"

                let childState =
                    { (created Budget.unlimited).State with
                        Id = "a1"
                        Kind = "agent"
                        Input = Json.Object [ "session", Json.String "agent-s2" ]
                        Steps = []
                    }

                let known =
                    RunTimeline.rows (fun run -> if run = "a1" then Some childState else None) Set.empty parent.State

                Expect.equal known.Head.Session (Some "agent-s2") "as the child run has it"

                let agentRun =
                    { (created Budget.unlimited
                       |> send system (Command.StartStep { step "session" with Kind = "agent" }))
                          .State with
                        Kind = "agent"
                        Input = Json.Object [ "session", Json.String "agent-s3" ]
                    }

                Expect.equal
                    (RunTimeline.rows (fun _ -> None) Set.empty agentRun |> List.map _.Session)
                    [ Some "agent-s3" ]
                    "an agent run's own step"
            }

            test "the controls a run offers, by its status and the row selected (T215b)" {
                let gated =
                    bounded
                    |> start "logs"
                    |> finish "logs" Json.Null
                    |> start "gate"
                    |> send system (Command.WaitStep("gate", "approval: Ship it?"))

                let rows = RunTimeline.rows (fun _ -> None) Set.empty gated.State

                let row id =
                    rows |> List.tryFind (fun r -> r.Step = id)

                Expect.equal
                    (RunTimeline.controls gated.State None)
                    [
                        RunControl.Pause
                        RunControl.Cancel
                        RunControl.ExtendBudget
                        RunControl.Relaunch
                    ]
                    "an active run"

                Expect.equal
                    (RunTimeline.controls gated.State (row "logs"))
                    [
                        RunControl.Pause
                        RunControl.Cancel
                        RunControl.ExtendBudget
                        RunControl.Fork "logs"
                        RunControl.Relaunch
                    ]
                    "a step to fork at"

                Expect.contains
                    (RunTimeline.controls gated.State (row "gate"))
                    (RunControl.Answer("r1", "gate"))
                    "a gate to answer"

                Expect.equal (row "gate" |> Option.bind _.Approval) (Some "Ship it?") "its question, from its reason"

                let timer =
                    gated
                    |> start "later"
                    |> send system (Command.WaitStep("later", "until tomorrow"))

                Expect.isFalse
                    (RunTimeline.controls
                        timer.State
                        (RunTimeline.rows (fun _ -> None) Set.empty timer.State
                         |> List.tryFind (fun r -> r.Step = "later"))
                     |> List.exists (function
                         | RunControl.Answer _ -> true
                         | _ -> false))
                    "a step that waits for something else is not answered"

                let paused = gated |> send alice (Command.Pause "lunch")

                Expect.equal
                    (RunTimeline.controls paused.State None)
                    [
                        RunControl.Resume
                        RunControl.Cancel
                        RunControl.ExtendBudget
                        RunControl.Relaunch
                    ]
                    "a paused run resumes"

                let over = gated |> send alice (Command.Cancel "no")

                Expect.equal
                    (RunTimeline.controls over.State (row "logs"))
                    [ RunControl.Fork "logs"; RunControl.Relaunch ]
                    "an ended run is forked or relaunched"

                let childRun =
                    { gated.State with
                        Parent = Some { Run = "r0"; Step = "x" }
                        Depth = 1
                    }

                Expect.equal
                    (RunTimeline.controls childRun (row "logs"))
                    [ RunControl.Pause; RunControl.Cancel; RunControl.ExtendBudget ]
                    "a child run is relaunched through its root"

                for kind in [ "agent"; "adhoc" ] do
                    Expect.equal
                        (RunTimeline.controls { over.State with Kind = kind } (row "logs"))
                        []
                        $"a root {kind} run is neither relaunched nor forked"

                Expect.equal (RunTimeline.controls Run.initial None) [] "nothing before it is created"
            }
        ]
