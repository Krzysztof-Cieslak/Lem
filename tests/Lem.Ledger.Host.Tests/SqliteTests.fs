/// The working store on the durable event store (SQLite): the store conformance suite, and a ledger
/// that survives the host stopping.
module Lem.Ledger.Host.Tests.SqliteTests

open System
open System.Collections.Concurrent
open System.IO
open Expecto
open Lem.Effects
open Lem.Store
open Lem.Store.Live
open Lem.Sdk
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private root =
    Path.Combine(Path.GetTempPath(), "ledger-tests-" + Guid.NewGuid().ToString("N"))

let private opened = ConcurrentStack<IDisposable>()

do
    AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
        let mutable store = Unchecked.defaultof<IDisposable>

        while opened.TryPop(&store) do
            try
                store.Dispose()
            with _ ->
                ()

        try
            Directory.Delete(root, true)
        with _ ->
            ())

let private openStore (path: string) : SqliteEventStore =
    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore

    match SqliteEventStore.openFile path EventStoreOptions.defaults with
    | Ok store -> store
    | Error e -> failtest (string e)

let private newPath () =
    Path.Combine(root, Guid.NewGuid().ToString("N") + ".db")

let private fresh () : LedgerStore =
    let store = openStore (newPath ())
    opened.Push store
    let fakes = fakes ()
    WorkingStore.ledgerStore (runIn fakes.Env (WorkingStore.start storeId store.Log))

let private serviceOn (fakes: Fakes) (store: SqliteEventStore) =
    let working = runIn fakes.Env (WorkingStore.start storeId store.Log)
    runIn fakes.Env (LedgerService.start (LedgerSettings.create working))

[<Tests>]
let tests =
    testList
        "Ledger on SQLite"
        [
            LedgerStoreConformance.tests "working store on SQLite" fresh

            test "decisions, the indexes and awaits survive the host stopping" {
                let path = newPath ()
                let fakes = fakes ()
                let first = openStore path
                let service = serviceOn fakes first
                let run effect = runIn fakes.Env effect
                let settledOne = (ok (run (LedgerService.openDecision service agent request))).Id

                let waiting =
                    (ok (
                        run (
                            LedgerService.openDecision
                                service
                                agent
                                (repoRequest "schema" "Which schema format?" (Some "src") [ Anchor.Topic "storage" ])
                        )
                    ))
                        .Id

                ok (run (LedgerService.settle service alice settledOne (Answer.Choose(Key "a")) None 0))
                |> ignore

                let before = LedgerService.query service LedgerQuery.all
                run (LedgerService.stop service)
                first.Dispose()

                let second = openStore path
                opened.Push second
                let restarted = serviceOn fakes second
                Expect.equal (LedgerService.query restarted LedgerQuery.all) before "the same decisions"

                Expect.equal
                    ((LedgerService.query
                        restarted
                        { LedgerQuery.all with
                            Topics = [ "storage" ]
                        })
                         .Decisions
                     |> List.map _.Id)
                    [ waiting ]
                    "the topic index was rebuilt"

                let settled = ok (run (LedgerService.await restarted settledOne))
                Expect.equal settled.Terminal.Seq 4L "settled before the restart"

                let awaiting = Eff.run fakes.Env (LedgerService.await restarted waiting)
                Expect.isFalse awaiting.IsCompleted "still open"

                ok (run (LedgerService.discard restarted bob waiting)) |> ignore

                let ended = ok (wait awaiting)
                Expect.equal (ended.State.Decision |> Option.map _.Status) (Some DecisionStatus.Discarded) "discarded"
            }
        ]
