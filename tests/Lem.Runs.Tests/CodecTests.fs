/// The JSON of runs: a scenario that appends every kind of event, kept as version 1 wrote it (events
/// are facts kept forever: readers must read it in every later version), and its final state.
module Lem.Runs.Tests.CodecTests

open Expecto
open Lem.Contracts
open Lem.Machines
open Lem.Runs
open Lem.Runs.Tests.Support

/// A run that goes through every event at least once.
let everything: Drive =
    created (budget (Some 10m) (Some 1000L) None (Some 3600L))
    |> reserving "logs" (spend 0.5m 100L)
    |> charge "logs" 0.25m 80L
    |> finish "logs" (Json.Object [ "failing", Json.int 3 ])
    |> startChild "fix" "r2" (budget (Some 4m) None (Some 2) (Some 600L))
    |> send
        system
        (Command.ChildEnded(
            "fix",
            "r2",
            RunEnd.Complete(Json.String "fixed", []),
            { Usd = 3m; Tokens = 400L; Steps = 2 }
        ))
    |> start "approve"
    |> send system (Command.WaitStep("approve", "Open PR with this fix?"))
    |> send alice (Command.Pause "reviewing")
    |> send alice Command.Resume
    |> send system (Command.ResumeStep "approve")
    |> send system (Command.EndStep("approve", StepOutcome.Skipped "approved elsewhere"))
    |> start "probe"
    |> send system Command.Recover
    |> send system (Command.Stick "same failing checks")
    |> send bob Command.Resume
    |> send system (Command.Block [ "d1" ])
    |> send bob Command.Resume
    |> start "verify"
    |> charge "verify" 6.75m 300L
    |> send bob (Command.ExtendBudget(budget (Some 5m) (Some 500L) None None, Some "grant-1"))
    |> send system (Command.EndStep("verify", StepOutcome.Failed "2 failing"))
    |> startChild "retry" "r3" Budget.unlimited
    |> send bob (Command.Cancel "superseded")

/// A run forked from `everything` at `verify` (T215b): the steps done before it copied as recorded.
let forked: Drive =
    fresh
    |> send
        alice
        (Command.CreateFrom(
            spec "r4" (budget (Some 10m) None None None),
            { Run = "r1"; Step = Some "verify" },
            [
                stepOf "logs" everything
                stepOf "fix" everything
                stepOf "approve" everything
            ]
        ))

/// A run whose program posts progress notes (T304j): about a step, and about the run as a whole.
let noted: Drive =
    created Budget.unlimited
    |> start "fix"
    |> send system (Command.Note(Some "fix", "halfway"))
    |> send system (Command.Note(None, "the fix is in review"))

let private lines (events: Event list) : string =
    events
    |> List.map (fun event -> Json.serializeCanonical (Codecs.event.Encode event) + "\n")
    |> String.concat ""

let private tags (schema: Schema) : string list =
    let rec find (schema: Schema) =
        match schema.Kind with
        | SchemaKind.Named named -> find named.Body
        | SchemaKind.Union union -> union.Cases |> List.map _.Tag
        | _ -> []

    find schema

[<Tests>]
let tests =
    testList
        "Run codecs"
        [
            test "the scenario appends every kind of event, and its commands are accepted" {
                let seen =
                    everything.Events @ forked.Events @ noted.Events
                    |> List.map (fun event ->
                        match Codecs.event.Encode event with
                        | Json.Object(("kind", Json.String tag) :: _) -> tag
                        | other -> failtest (Json.serialize other))
                    |> List.distinct
                    |> List.sort

                Expect.equal seen (tags Codecs.event.Schema |> List.sort) "every case"
                Expect.equal everything.State.Status (RunStatus.Ended(RunEnd.Cancelled "superseded")) "to the end"
            }

            test "version 1's events are read as they were written, forever" {
                let kept = Golden.kept "events-v1.jsonl" (lines everything.Events)

                let read =
                    kept.Split('\n', System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        match Codec.decodeText Codecs.event line with
                        | Ok event -> event
                        | Error issues -> failtest (Issue.render issues))
                    |> List.ofArray

                Expect.equal read everything.Events "the same events"
                Expect.equal (lines read) kept "written back the same"
            }

            test "a forked run's events are read as they were written, forever (T215b)" {
                let kept = Golden.kept "events-v1-derived.jsonl" (lines forked.Events)

                let read =
                    kept.Split('\n', System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        match Codec.decodeText Codecs.event line with
                        | Ok event -> event
                        | Error issues -> failtest (Issue.render issues))
                    |> List.ofArray

                Expect.equal read forked.Events "the same events"
                Expect.equal (lines read) kept "written back the same"

                Expect.equal
                    (Codec.decodeText Codecs.state (Json.serialize (Codecs.state.Encode forked.State)))
                    (Ok forked.State)
                    "its state round-trips, with its origin"
            }

            test "a noted run's events are read as they were written, forever (T304j)" {
                let kept = Golden.kept "events-v1-noted.jsonl" (lines noted.Events)

                let read =
                    kept.Split('\n', System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun line ->
                        match Codec.decodeText Codecs.event line with
                        | Ok event -> event
                        | Error issues -> failtest (Issue.render issues))
                    |> List.ofArray

                Expect.equal read noted.Events "the same events"
                Expect.equal (lines read) kept "written back the same"

                Expect.equal
                    (Codec.decodeText Codecs.state (Json.serialize (Codecs.state.Encode noted.State)))
                    (Ok noted.State)
                    "its state round-trips, with its notes"

                Expect.equal
                    (Codec.decodeText Codecs.command """{"kind":"note","step":"fix","text":"halfway"}""")
                    (Ok(Command.Note(Some "fix", "halfway")))
                    "a note as clients write it"

                Expect.isError (Codec.decodeText Codecs.command """{"kind":"note","text":""}""") "a note says something"
            }

            test "the state's JSON" {
                Golden.expect "state.json" (Json.serializeIndented (Codecs.state.Encode everything.State) + "\n")

                Expect.equal
                    (Codec.decodeText Codecs.state (Json.serialize (Codecs.state.Encode everything.State)))
                    (Ok everything.State)
                    "round trip"
            }

            test "commands read as clients write them" {
                let read text =
                    Codec.decodeText Codecs.command text |> Result.mapError Issue.render

                Expect.equal (read """{"kind":"pause"}""") (Ok(Command.Pause "")) "a pause needs no reason"

                Expect.equal
                    (read """{"kind":"extendBudget","increase":{"usd":5,"wallSeconds":600},"grant":"g1"}""")
                    (Ok(Command.ExtendBudget(budget (Some 5m) None None (Some 600L), Some "g1")))
                    "a raise"

                Expect.equal
                    (read """{"kind":"startStep","step":{"id":"a","kind":"run"}}""")
                    (Ok(
                        Command.StartStep
                            {
                                Id = "a"
                                Parent = None
                                Kind = "run"
                                Label = ""
                                Input = ""
                                Reserve = Spend.zero
                            }
                    ))
                    "defaults"

                Expect.isError (read """{"kind":"startStep","step":{"id":"","kind":"run"}}""") "an id"

                Expect.equal
                    (read """{"kind":"create","run":{"id":"r1","kind":"goal"}}""")
                    (Ok(
                        Command.Create
                            {
                                Id = "r1"
                                Kind = "goal"
                                Title = ""
                                Input = Json.Null
                                Budget = Budget.unlimited
                                Parent = None
                                Depth = 0
                                MaxDepth = Run.DefaultMaxDepth
                            }
                    ))
                    "a root run, unlimited"

                Expect.equal
                    (read """{"kind":"createFrom","run":{"id":"r2","kind":"goal"},"origin":{"run":"r1"}}""")
                    (Ok(
                        Command.CreateFrom(
                            {
                                Id = "r2"
                                Kind = "goal"
                                Title = ""
                                Input = Json.Null
                                Budget = Budget.unlimited
                                Parent = None
                                Depth = 0
                                MaxDepth = Run.DefaultMaxDepth
                            },
                            { Run = "r1"; Step = None },
                            []
                        )
                    ))
                    "a relaunch copies nothing"
            }

            test "intents' JSON" {
                for intent in everything.Intents do
                    Expect.equal
                        (Codec.decodeText Codecs.intent (Codec.encodeText Codecs.intent intent))
                        (Ok intent)
                        (string intent)

                Expect.equal
                    (Json.serializeCanonical (Codecs.intent.Encode(Intent.Drive { Run = "r1"; Recovering = [ "a" ] })))
                    """{"kind":"drive","recovering":["a"],"run":"r1"}"""
                    "drive"
            }
        ]
