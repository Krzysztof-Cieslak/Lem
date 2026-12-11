module Lem.Ledger.Host.Tests.StoreTests

open Expecto
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Sdk
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

/// Appends stored events to a decision's stream directly, as an actor does before the service
/// refreshes the working store: what a host that stops at that moment leaves.
let private appendRaw (log: InMemoryEventLog<Payload>) (decision: DecisionId) (events: StoredEvent list) =
    let stream = LedgerMachine.stream storeId decision
    let head = wait (log.Log.Head stream none)

    let meta: EventMeta =
        {
            At = Instant.ofUnixMicroseconds (List.head events).At
            By = Attribution.create (List.head events).By "test"
            Key = IdempotencyKey("raw/" + (List.head events).Hash.Value)
            Cause = None
        }

    match
        wait (log.Log.Append stream head meta (events |> List.map (EventSchema.encode LedgerMachine.schema)) none)
    with
    | Ok _ -> ()
    | Error e -> failtest (string e)

let private openingOf (request: OpenRequest) : Opening =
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
                LedgerService.ledgerStore (harness ()).Service)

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

                match wait ((LedgerService.ledgerStore target.Service).Append stored none) with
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

            test "an import through the LedgerStore goes through the decision's running actor" {
                let h = harness ()
                let decision = (h.Open request).Id
                let state = ok (h.Run(LedgerService.get h.Service decision))

                let suggested =
                    Hash.chain
                        state.Head
                        decision
                        "user:bob"
                        h.Fakes.Clock.Now.UnixMicroseconds
                        [
                            DecisionEvent.Suggested
                                {
                                    Answer = Answer.Choose(Key "b")
                                    Rationale = "from another store"
                                    By = Actor.Agent "review"
                                }
                        ]

                match wait ((LedgerService.ledgerStore h.Service).Append suggested none) with
                | Ok hashes -> Expect.equal hashes (suggested |> List.map _.Hash) "imported"
                | Error e -> failtest (string e)

                // The actor knows the imported head: the service's next command follows it.
                let settled = h.Settle(decision, Answer.Choose(Key "b"))

                Expect.equal
                    (settled.Events |> List.map _.Parents)
                    [ [ suggested.Head.Hash ] ]
                    "chained after the import"

                let after = ok (h.Run(LedgerService.get h.Service decision))

                Expect.equal
                    (after.Decision.Value.Suggestions |> List.map _.Rationale)
                    [ "from another store" ]
                    "the suggestion"

                Expect.equal after.Decision.Value.Status DecisionStatus.Settled "settled"

                Expect.equal
                    (LedgerService.query h.Service LedgerQuery.all).Decisions.Head.Status
                    DecisionStatus.Settled
                    "the projection"
            }

            test "an opening is indexed before it is appended" {
                let inner = InMemoryEventLog<Payload>()
                let appended = ResizeArray<string>()

                let log =
                    { inner.Log with
                        Append =
                            fun stream expected meta events cancellation ->
                                lock appended (fun () -> appended.Add stream.Value)
                                inner.Log.Append stream expected meta events cancellation
                    }

                let fakes = fakes ()
                let store = runIn fakes.Env (WorkingStore.start storeId log)
                let service = runIn fakes.Env (LedgerService.start (LedgerSettings.create store))

                let decision =
                    (ok (runIn fakes.Env (LedgerService.openDecision service agent request))).Id

                Expect.equal
                    (List.ofSeq appended |> List.distinct)
                    [
                        (LedgerIndex.stream storeId).Value
                        (LedgerMachine.stream storeId decision).Value
                    ]
                    "the index first"

                Expect.equal (indexOf inner |> List.map _.Change) [ IndexChange.Opened ] "once"

                let refused =
                    runIn
                        fakes.Env
                        (LedgerService.openDecision
                            service
                            agent
                            { request with
                                Key = Key "empty"
                                Question = " "
                            })

                Expect.isError refused "an invalid opening"
                Expect.equal (indexOf inner).Length 1 "leaves no entry"
            }

            test "a decision whose opening was indexed is found after a stop before its refresh" {
                let h = harness ()
                let decision = idOf request

                let opened =
                    Hash.chain None decision "user:alice" 1L [ DecisionEvent.Opened(openingOf request) ]

                h.Run(WorkingStore.indexOpening h.Store decision request.Scope 1L "user:alice")
                appendRaw h.Log decision opened
                let restarted = restart h

                Expect.equal
                    ((LedgerService.query restarted.Service LedgerQuery.all).Decisions
                     |> List.map _.Id)
                    [ decision ]
                    "found"

                Expect.equal (indexOf h.Log |> List.map _.Change) [ IndexChange.Opened ] "indexed once"
            }

            test "a restart adds the index entries lost between an append and its refresh" {
                let h = harness ()
                let decision = (h.Open request).Id
                let state = ok (h.Run(LedgerService.get h.Service decision))

                let settled =
                    Hash.chain
                        state.Head
                        decision
                        "user:alice"
                        h.Fakes.Clock.Now.UnixMicroseconds
                        [
                            DecisionEvent.Settled(
                                {
                                    Answer = Answer.Choose(Key "a")
                                    By = UserId "user:alice"
                                    Note = None
                                },
                                0
                            )
                            DecisionEvent.Promoted(Scope.Repo { Repo = "r1"; Path = None })
                        ]

                appendRaw h.Log decision settled
                Expect.equal (indexOf h.Log |> List.map _.Change) [ IndexChange.Opened ] "lost"
                let restarted = restart h

                Expect.equal
                    (indexOf h.Log |> List.map (fun e -> e.Change, e.Seq))
                    [ IndexChange.Opened, 1L; IndexChange.Settled, 4L; IndexChange.Promoted, 5L ]
                    "added again"

                Expect.equal
                    ((LedgerService.query
                        restarted.Service
                        { LedgerQuery.all with
                            Statuses = [ DecisionStatus.Settled ]
                        })
                         .Decisions
                     |> List.map (fun d -> d.Id, d.Scope))
                    [ decision, Scope.Repo { Repo = "r1"; Path = None } ]
                    "settled and promoted in the projection"

                let again = restart restarted
                Expect.equal (indexOf again.Log).Length 3 "once"
            }

            test "a restart adds an index entry lost before a later one" {
                let h = harness ()
                let decision = (h.Open request).Id
                h.Settle(decision, Answer.Choose(Key "a")) |> ignore

                ok (h.Run(LedgerService.promote h.Service alice decision { Repo = "r1"; Path = None }))
                |> ignore

                h.Run(LedgerService.stop h.Service)
                // What a host leaves when the settle's refresh was lost but the promotion's was not.
                let copy = InMemoryEventLog<Payload>()
                let index = LedgerIndex.stream storeId

                for stream in h.Log.Streams |> List.filter (fun s -> s <> index) do
                    let all = h.Log.Events stream

                    wait (copy.Log.Append stream 0L (List.head all).Meta (all |> List.map _.Event) none)
                    |> ignore

                for recorded in h.Log.Events index do
                    match EventSchema.decode LedgerIndex.schema recorded.Event with
                    | Ok entry when entry.Change = IndexChange.Settled -> ()
                    | Ok _ ->
                        let head = wait (copy.Log.Head index none)

                        wait (copy.Log.Append index head recorded.Meta [ recorded.Event ] none)
                        |> ignore
                    | Error reason -> failtest reason

                Expect.equal (indexOf copy |> List.map _.Change) [ IndexChange.Opened; IndexChange.Promoted ] "a hole"
                startOn h.Fakes copy |> ignore

                Expect.equal
                    (indexOf copy |> List.map _.Change |> List.sort)
                    (List.sort [ IndexChange.Opened; IndexChange.Settled; IndexChange.Promoted ])
                    "filled"
            }

            test "a caller cancelled after its command was appended still leaves the working store up to date" {
                let inner = InMemoryEventLog<Payload>()
                let cancel = new System.Threading.CancellationTokenSource()
                let armed = ref false

                let log =
                    { inner.Log with
                        Append =
                            fun stream expected meta events cancellation ->
                                task {
                                    let! appended = inner.Log.Append stream expected meta events cancellation

                                    if armed.Value && stream.Value.StartsWith("ledger/host/d-") then
                                        cancel.Cancel()

                                    return appended
                                }
                    }

                let fakes = fakes ()
                let store = runIn fakes.Env (WorkingStore.start storeId log)
                let service = runIn fakes.Env (LedgerService.start (LedgerSettings.create store))

                let decision =
                    (ok (runIn fakes.Env (LedgerService.openDecision service agent request))).Id

                armed.Value <- true

                let cancelled =
                    { fakes.Env with
                        Scope = Scope.ofCancellation cancel.Token
                    }

                try
                    runIn cancelled (LedgerService.settle service alice decision (Answer.Choose(Key "a")) None 0)
                    |> ignore
                with :? System.OperationCanceledException ->
                    ()

                Expect.isTrue cancel.IsCancellationRequested "cancelled after the append"

                Expect.equal
                    ((LedgerService.query service LedgerQuery.all).Decisions |> List.map _.Status)
                    [ DecisionStatus.Settled ]
                    "the projection"

                Expect.equal
                    (indexOf inner |> List.map _.Change)
                    [ IndexChange.Opened; IndexChange.Settled ]
                    "the index"
            }

            test "a stopped ledger refuses imports with a typed error" {
                let h = harness ()
                let decision = idOf request

                let opened =
                    Hash.chain None decision "user:alice" 1L [ DecisionEvent.Opened(openingOf request) ]

                let ledger = LedgerService.ledgerStore h.Service
                h.Run(LedgerService.stop h.Service)

                match wait (ledger.Append opened none) with
                | Error(LedgerAppendError.Refused _) -> ()
                | other -> failtest ("expected refused, got " + string other)
            }

            test "imports work in a store whose id has a slash" {
                let fakes = fakes ()
                let log = InMemoryEventLog<Payload>()
                let store = runIn fakes.Env (WorkingStore.start "team/main" log.Log)
                let service = runIn fakes.Env (LedgerService.start (LedgerSettings.create store))
                let decision = idOf request

                let opened =
                    Hash.chain None decision "user:alice" 1L [ DecisionEvent.Opened(openingOf request) ]

                match wait ((LedgerService.ledgerStore service).Append opened none) with
                | Ok _ -> ()
                | Error e -> failtest (string e)

                Expect.equal
                    ((LedgerService.query service LedgerQuery.all).Decisions |> List.map _.Id)
                    [ decision ]
                    "imported"
            }
        ]
