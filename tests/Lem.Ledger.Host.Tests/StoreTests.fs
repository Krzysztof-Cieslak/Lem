module Lem.Ledger.Host.Tests.StoreTests

open Expecto
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Sdk
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

/// The index stream's entries, decoded.
let indexOf (log: InMemoryEventLog<Payload>) : IndexEntry list =
    log.Events(LedgerIndex.stream storeId)
    |> List.map (fun recorded ->
        match EventSchema.decode LedgerIndex.schema recorded.Event with
        | Ok entry -> entry
        | Error reason -> failtest reason)

[<Tests>]
let tests =
    testList
        "Working store"
        [
            LedgerStoreConformance.tests "working store in memory" (fun () ->
                let fakes = fakes ()

                WorkingStore.ledgerStore (
                    runIn fakes.Env (WorkingStore.start storeId (InMemoryEventLog<Payload>()).Log)
                ))

            test "decisions live on their own streams, and the index records openings and status changes" {
                let h = harness ()
                let decision = (h.Open request).Id

                ok (h.Run(LedgerService.suggest h.Service agent decision (Answer.Choose(Key "a")) "fast"))
                |> ignore

                h.Settle(decision, Answer.Choose(Key "a")) |> ignore

                ok (h.Run(LedgerService.promote h.Service alice decision { Repo = "r1"; Path = Some "src" }))
                |> ignore

                Expect.equal
                    h.Log.Streams
                    (List.sort [ LedgerMachine.stream storeId decision; LedgerIndex.stream storeId ])
                    "a decision stream and the index"

                Expect.equal
                    (indexOf h.Log |> List.map (fun e -> e.Change, e.Seq, e.Status, e.Scope))
                    [
                        IndexChange.Opened, 1L, DecisionStatus.Open, Scope.Session "s1"
                        IndexChange.Settled, 5L, DecisionStatus.Settled, Scope.Session "s1"
                        IndexChange.Promoted, 6L, DecisionStatus.Settled, Scope.Repo { Repo = "r1"; Path = Some "src" }
                    ]
                    "one entry per opening, status change and promotion"

                Expect.equal
                    (h.Log.Events(LedgerIndex.stream storeId) |> List.map (fun r -> r.Meta.Key.Value))
                    [
                        "ledger/host/" + decision.Value + "#1"
                        "ledger/host/" + decision.Value + "#5"
                        "ledger/host/" + decision.Value + "#6"
                    ]
                    "keyed by the event they record"
            }

            test "opening again restores a missing index entry, once" {
                let h = harness ()
                let fakes = h.Fakes
                // The opening reached the decision's stream, but the host stopped before its index entry.
                let decision = idOf request

                let stored =
                    Hash.chain
                        None
                        decision
                        "user:alice"
                        1L
                        [
                            DecisionEvent.Opened
                                {
                                    Key = request.Key
                                    Question = request.Question
                                    Context = request.Context
                                    Response = request.Response
                                    Scope = request.Scope
                                    Anchors = request.Anchors
                                    By = agent.Actor
                                    Origin = request.Origin
                                }
                        ]

                let log = InMemoryEventLog<Payload>()

                let meta: EventMeta =
                    {
                        At = fakes.Clock.Now
                        By = agent.By
                        Key = IdempotencyKey "crashed"
                        Cause = None
                    }

                wait (
                    log.Log.Append
                        (LedgerMachine.stream storeId decision)
                        0L
                        meta
                        (stored |> List.map (EventSchema.encode LedgerMachine.schema))
                        none
                )
                |> ignore

                ignore h
                let restarted = startOn fakes log
                Expect.isEmpty (LedgerService.query restarted.Service LedgerQuery.all).Decisions "not indexed"
                restarted.Open { request with Options = [] } |> ignore
                restarted.Open { request with Options = [] } |> ignore
                Expect.equal (indexOf log |> List.map _.Change) [ IndexChange.Opened ] "indexed once"

                Expect.equal
                    ((LedgerService.query restarted.Service LedgerQuery.all).Decisions
                     |> List.map _.Id)
                    [ decision ]
                    "found again"
            }

            test "a restart rebuilds the projection from the index and the decisions' streams" {
                let h = harness ()
                let first = (h.Open request).Id

                let second =
                    (h.Open(repoRequest "schema" "Which schema format?" (Some "src") [ Anchor.Topic "storage" ])).Id

                h.Settle(second, Answer.Choose(Key "b")) |> ignore
                let before = LedgerService.query h.Service LedgerQuery.all
                let restarted = restart h
                Expect.equal (LedgerService.query restarted.Service LedgerQuery.all) before "the same decisions"
                Expect.equal restarted.Store.Projection h.Store.Projection "the same projection"

                Expect.equal
                    ((LedgerService.query
                        restarted.Service
                        { LedgerQuery.all with
                            Topics = [ "storage" ]
                        })
                         .Decisions
                     |> List.map _.Id)
                    [ second ]
                    "the topic index"

                ignore first
            }

            test "appending through the LedgerStore indexes the decision" {
                let source = harness ()
                let decision = (source.Open request).Id
                source.Settle(decision, Answer.Choose(Key "a")) |> ignore
                let events = (ok (source.Run(LedgerService.get source.Service decision))).Seq

                let stored =
                    source.Log.Events(LedgerMachine.stream storeId decision)
                    |> List.map (fun r ->
                        match EventSchema.decode LedgerMachine.schema r.Event with
                        | Ok e -> e
                        | Error reason -> failtest reason)

                Expect.equal (int64 stored.Length) events "every event"

                let target = harness ()

                match wait ((WorkingStore.ledgerStore target.Store).Append stored none) with
                | Ok _ -> ()
                | Error e -> failtest (string e)

                Expect.equal
                    (LedgerService.query target.Service LedgerQuery.all)
                    (LedgerService.query source.Service LedgerQuery.all)
                    "the same decisions"

                Expect.equal
                    (indexOf target.Log |> List.map _.Change)
                    (indexOf source.Log |> List.map _.Change)
                    "indexed"

                Expect.equal
                    (target.Run(LedgerService.get target.Service decision))
                    (source.Run(LedgerService.get source.Service decision))
                    "the same state"
            }
        ]
