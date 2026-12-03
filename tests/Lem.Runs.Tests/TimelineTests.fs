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
        ]
