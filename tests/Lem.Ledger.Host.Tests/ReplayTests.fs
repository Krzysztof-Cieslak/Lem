/// Replay (spec §1 principle 4, AGENTS.md: machine changes need replay tests): the same inputs give the
/// same log, a restarted ledger is the fold of its log, and what version 1 wrote is read the same way
/// through the store's schemas.
module Lem.Ledger.Host.Tests.ReplayTests

open System
open System.IO
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private decoded (log: InMemoryEventLog<Payload>) (decision: DecisionId) : StoredEvent list =
    log.Events(LedgerMachine.stream storeId decision)
    |> List.map (fun recorded ->
        match EventSchema.decode LedgerMachine.schema recorded.Event with
        | Ok event -> event
        | Error reason -> failtest reason)

/// A decision's life, a second apart: opened, appended to, suggested, a finding, settled, reopened,
/// settled again with why, promoted; a second decision discarded, a third superseding it.
let private scenario (h: Harness) : DecisionId list =
    let step () =
        h.Fakes.Clock.Advance(TimeSpan.FromSeconds 1.0)

    let first = (h.Open request).Id
    step ()

    ok (
        h.Run(
            LedgerService.appendOption
                h.Service
                agent
                first
                { optionB with
                    Key = Key "c"
                    Title = "Queue and retry later"
                }
        )
    )
    |> ignore

    step ()

    ok (h.Run(LedgerService.suggest h.Service agent first (Answer.Choose(Key "a")) "bounded latency"))
    |> ignore

    step ()

    ok (
        h.Run(
            LedgerService.addFinding
                h.Service
                agent
                first
                {
                    Id = FindingId "f1"
                    Text = "Retries double the load at peak."
                    Evidence =
                        [
                            {
                                Label = "load test"
                                Text = "2x at p99"
                            }
                        ]
                    Option = Some(Key "a")
                    Criterion = None
                    By = agent.Actor
                }
        )
    )
    |> ignore

    step ()
    h.Settle(first, Answer.Choose(Key "a")) |> ignore
    step ()

    ok (h.Run(LedgerService.reopen h.Service bob first (Some "the load test")))
    |> ignore

    step ()

    ok (h.Run(LedgerService.settle h.Service bob first (Answer.Choose(Key "c")) (Some "queue it") 0))
    |> ignore

    ok (h.Run(LedgerService.setWhy h.Service bob first "Queueing keeps the peak flat."))
    |> ignore

    step ()

    ok (
        h.Run(
            LedgerService.promote
                h.Service
                alice
                first
                {
                    Repo = "r1"
                    Path = Some "src/billing"
                }
        )
    )
    |> ignore

    let second =
        (h.Open(repoRequest "schema" "Which schema format?" (Some "src") [])).Id

    let third =
        (h.Open(repoRequest "schema-v2" "Which schema format, now?" (Some "src") [])).Id

    step ()
    ok (h.Run(LedgerService.supersede h.Service alice second third)) |> ignore
    ok (h.Run(LedgerService.discard h.Service alice third)) |> ignore
    [ first; second; third ]

/// A fork (T302c): a repository decision settled here, a settlement another clone made after the same
/// opening imported (`LedgerStore.Append`), the conflict resolved by a person, and a why after it.
let private forkScenario (h: Harness) : DecisionId =
    let decision = (h.Open(repoRequest "schema" "Which schema format?" None [])).Id
    h.Fakes.Clock.Advance(TimeSpan.FromSeconds 1.0)
    h.Settle(decision, Answer.Choose(Key "a")) |> ignore
    let opening = decoded h.Log decision |> List.take 3
    let mine = decoded h.Log decision |> List.last

    let theirs =
        Hash.chain
            (Some (List.last opening).Hash)
            decision
            "user:bob"
            (h.Fakes.Clock.Now.UnixMicroseconds + 500_000L)
            [
                DecisionEvent.Settled(
                    {
                        Answer = Answer.Choose(Key "b")
                        By = bob.User
                        Note = None
                    },
                    0
                )
            ]

    match wait ((LedgerService.ledgerStore h.Service).Append theirs none) with
    | Ok _ -> ()
    | Error e -> failtest (string e)

    h.Fakes.Clock.Advance(TimeSpan.FromSeconds 1.0)

    ok (h.Run(LedgerService.resolveConflict h.Service alice decision (List.head theirs).Hash [ mine.Hash ]))
    |> ignore

    ok (h.Run(LedgerService.setWhy h.Service alice decision "Bob's schema is smaller."))
    |> ignore

    decision

/// Every stream of the log: each event's JSON and metadata.
let private lines (log: InMemoryEventLog<Payload>) : string list =
    log.Streams
    |> List.collect (fun stream ->
        log.Events stream
        |> List.map (fun recorded ->
            string recorded.Ref
            + " "
            + Json.serializeCanonical recorded.Event.Data
            + " "
            + string recorded.Meta))

let private golden =
    Path.Combine(root, "tests", "Lem.Ledger.Host.Tests", "golden", "index-events-v1.jsonl")

let private readLines (path: string) : Payload list =
    File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun line ->
        match Json.parse line with
        | Ok json -> { Version = 1; Data = json }
        | Error e -> failtest (string e))
    |> List.ofArray

[<Tests>]
let tests =
    testList
        "Ledger replay"
        [
            test "the same inputs give the same log" {
                let run () =
                    let h = harness ()
                    scenario h |> ignore
                    lines h.Log

                let first = run ()
                Expect.isGreaterThan first.Length 20 "a real log"
                Expect.equal (run ()) first "identical"
            }

            test "a restarted ledger is the fold of its log" {
                let h = harness ()
                let decisions = scenario h
                let before = decisions |> List.map (fun d -> h.Run(LedgerService.get h.Service d))
                let projection = h.Store.Projection
                let restarted = restart h

                for decision in decisions do
                    Expect.equal
                        (ok (restarted.Run(LedgerService.get restarted.Service decision)))
                        (Decision.replay (decoded h.Log decision))
                        "the fold of the decision's stream"

                Expect.equal
                    (decisions
                     |> List.map (fun d -> restarted.Run(LedgerService.get restarted.Service d)))
                    before
                    "the same states"

                Expect.equal restarted.Store.Projection projection "the same projection"

                Expect.isTrue
                    (decisions |> List.forall (fun d -> decoded h.Log d |> List.forall Hash.verify))
                    "every stored event's hash verifies"
            }

            test "a fork: the same inputs give the same log, and a restarted ledger is its fold" {
                let run () =
                    let h = harness ()
                    forkScenario h |> ignore
                    lines h.Log

                let first = run ()
                Expect.equal (run ()) first "identical"

                let h = harness ()
                let decision = forkScenario h
                let before = h.Run(LedgerService.get h.Service decision)
                let events = decoded h.Log decision
                Expect.equal (events |> List.map _.Parents.Length) [ 0; 1; 1; 1; 1; 2; 1 ] "a fork, merged once"

                Expect.equal
                    (before |> Result.map (fun s -> s.Decision.Value.Status))
                    (Ok DecisionStatus.Settled)
                    "resolved"

                let projection = h.Store.Projection
                let restarted = restart h
                let after = restarted.Run(LedgerService.get restarted.Service decision)
                Expect.equal after before "the same state"
                Expect.equal after (Ok(Decision.replay events)) "the fold of the stream"
                Expect.equal restarted.Store.Projection projection "the same projection"

                // The index records the conflict and its resolution (additive: a status and a change).
                let entries =
                    h.Log.Events(LedgerIndex.stream storeId)
                    |> List.map (fun recorded ->
                        match EventSchema.decode LedgerIndex.schema recorded.Event with
                        | Ok entry -> entry.Change, entry.Status
                        | Error reason -> failtest reason)

                Expect.equal
                    entries
                    [
                        IndexChange.Opened, DecisionStatus.Open
                        IndexChange.Settled, DecisionStatus.Settled
                        IndexChange.Settled, DecisionStatus.Conflicted
                        IndexChange.Resolved, DecisionStatus.Settled
                    ]
                    "the index entries"
            }

            test "the index stream's version 1, as kept" {
                let h = harness ()
                scenario h |> ignore

                let written =
                    h.Log.Events(LedgerIndex.stream storeId)
                    |> List.map (fun recorded -> Json.serializeCanonical recorded.Event.Data + "\n")
                    |> String.concat ""

                if Environment.GetEnvironmentVariable "UPDATE_GOLDEN" = "1" then
                    Directory.CreateDirectory(Path.GetDirectoryName golden |> nonNull) |> ignore
                    File.WriteAllText(golden, written)

                let kept = File.ReadAllText golden
                Expect.equal written kept "the scenario writes what version 1 wrote"

                for payload in readLines golden do
                    match EventSchema.decode LedgerIndex.schema payload with
                    | Ok entry ->
                        Expect.equal
                            (Json.serializeCanonical (LedgerIndex.entry.Encode entry))
                            (Json.serializeCanonical payload.Data)
                            "read and written back the same"
                    | Error reason -> failtest reason
            }

            test "version 1's stored events, as kept by the pure tests, read through the store's schema" {
                let path =
                    Path.Combine(root, "tests", "Lem.Ledger.Tests", "golden", "events-v1.jsonl")

                let payloads = readLines path

                let events =
                    payloads
                    |> List.map (fun payload ->
                        match EventSchema.decode LedgerMachine.schema payload with
                        | Ok event -> event
                        | Error reason -> failtest reason)

                let log = InMemoryEventLog<Payload>()
                let fakes = fakes ()

                let meta: EventMeta =
                    {
                        At = fakes.Clock.Now
                        By = Attribution.system "import"
                        Key = IdempotencyKey "import"
                        Cause = None
                    }

                let decisions = events |> List.map _.Decision |> List.distinct

                for decision in decisions do
                    let mine =
                        List.zip payloads events
                        |> List.filter (fun (_, e) -> e.Decision = decision)
                        |> List.map fst

                    match wait (log.Log.Append (LedgerMachine.stream storeId decision) 0L meta mine none) with
                    | Ok head -> Expect.equal head (int64 mine.Length) "appended"
                    | Error e -> failtest (string e)

                let h = startOn fakes log

                for decision in decisions do
                    let mine = events |> List.filter (fun e -> e.Decision = decision)

                    Expect.equal
                        (h.Run(LedgerService.get h.Service decision))
                        (match Decision.replay mine with
                         | { Decision = Some _ } as state -> Ok state
                         | _ -> Error(LedgerError.UnknownDecision decision))
                        "the service folds them"

                Expect.equal
                    (decisions
                     |> List.collect (decoded log)
                     |> List.map (fun e -> Json.serializeCanonical (Codecs.storedEvent.Encode e) + "\n")
                     |> String.concat "")
                    (payloads
                     |> List.map (fun p -> Json.serializeCanonical p.Data + "\n")
                     |> String.concat "")
                    "written back the same"
            }
        ]
