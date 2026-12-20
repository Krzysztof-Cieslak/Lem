/// The host's exporter to the git store (`GitSync`, T302e) against a stand-in store (another working store):
/// what it exports, the index's `InGit` entries, and that events once in git are never exported again.
module Lem.Ledger.Host.Tests.GitSyncTests

open System
open System.Threading.Tasks
open Expecto
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Sdk
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private repo = "r-0123456789abcdef"

/// A decision of the repository (its portable id).
let private portable (key: string) : OpenRequest =
    { repoRequest key "Which queue should billing use?" None [] with
        Scope = Scope.Repo { Repo = repo; Path = None }
    }

let private chainOf (h: Harness) (decision: DecisionId) : StoredEvent list =
    h.Run(EventLog.readAll h.Store.Log (LedgerMachine.stream h.Store.Id decision) 0L)
    |> List.map _.Event

let private indexOf (h: Harness) : Recorded<IndexEntry> list =
    h.Run(EventLog.readAll h.Store.Index (LedgerIndex.stream h.Store.Id) 0L)

let private inGit (h: Harness) : Recorded<IndexEntry> list =
    indexOf h |> List.filter (fun r -> r.Event.Change = IndexChange.InGit)

let private export (h: Harness) (git: LedgerStore) (decision: DecisionId) : GitExport =
    h.Run(GitSync.exportDecision h.Service git decision)

let private choose (key: string) = Answer.Choose(Key key)

/// The trace events recorded so far, by message.
let private traced (h: Harness) (message: string) : (string * string) list list =
    h.Fakes.Traces.Records
    |> List.choose (fun record ->
        match record with
        | EventRecorded(_, _, m, attrs, _) when m = message -> Some(attrs |> List.map (fun a -> a.Key, string a.Value))
        | _ -> None)

let private until (what: string) (condition: unit -> bool) =
    let deadline = DateTime.UtcNow.AddSeconds 30.0

    while not (condition ()) do
        if DateTime.UtcNow > deadline then
            failtest $"never: {what}"

        Threading.Thread.Sleep 10

[<Tests>]
let tests =
    testList
        "Git export"
        [
            test "a settled repository decision exports its chain once, recorded InGit; a restart exports nothing again" {
                let h = harness ()
                let target = harness ()
                let git = LedgerService.ledgerStore target.Service
                let decision = (h.Open(portable "queue")).Id

                Expect.equal (export h git decision) GitExport.Nothing "an open decision exports nothing"

                h.Settle(decision, choose "a") |> ignore
                let chain = chainOf h decision
                Expect.equal (export h git decision) (GitExport.Wrote(chain |> List.map _.Hash)) "the chain"
                Expect.equal (chainOf target decision) chain "byte for byte: the same hashes and parents"
                Expect.equal (export h git decision) GitExport.Nothing "once"

                let entries = inGit h

                Expect.equal
                    (entries |> List.map (fun r -> r.Event.Hash))
                    (chain |> List.map (_.Hash >> Some))
                    "one InGit entry per event"

                let stream = LedgerMachine.stream h.Store.Id decision

                Expect.equal
                    (entries |> List.map (fun r -> r.Meta.Key))
                    (chain
                     |> List.mapi (fun i _ -> IdempotencyKey(string (EventRef.create stream (int64 i + 1L)) + "/git")))
                    "keyed <stream>#<seq>/git"

                Expect.equal
                    (entries |> List.map (fun r -> r.Event.Status) |> List.last)
                    DecisionStatus.Settled
                    "the status after the event"

                // A restart: the entries say what was in git; the index's own entries are not confused by them.
                let h = restart h

                Expect.equal
                    (h.Store.InGit |> Map.tryFind decision)
                    (Some(chain |> List.map _.Hash |> Set.ofList))
                    "read back"

                Expect.equal (export h git decision) GitExport.Nothing "never exported again"
                Expect.equal (inGit h).Length chain.Length "no new entries"

                Expect.equal
                    (indexOf h
                     |> List.filter (fun r -> r.Event.Change <> IndexChange.InGit)
                     |> List.map _.Event.Change)
                    [ IndexChange.Opened; IndexChange.Settled ]
                    "the decision's own entries, once"

                Expect.equal
                    (h.Store.Projection.Decisions[decision].Record.Status)
                    DecisionStatus.Settled
                    "the projection"
            }

            test "a person's why exports the next prefix only; a file that went away is not exported again" {
                let h = harness ()
                let target = harness ()
                let git = LedgerService.ledgerStore target.Service
                let decision = (h.Open(portable "queue")).Id
                h.Settle(decision, choose "b") |> ignore
                let first = chainOf h decision
                export h git decision |> ignore

                ok (h.Run(LedgerService.setWhy h.Service alice decision "Latency matters more."))
                |> ignore

                let next = chainOf h decision
                let added = next |> List.skip first.Length |> List.map _.Hash
                Expect.equal (export h git decision) (GitExport.Wrote added) "the why only"

                // Events once in git are not exported again even where the store lacks them (T302 D5): here a
                // fresh store, which then lacks their parents.
                let elsewhere = LedgerService.ledgerStore (harness ()).Service

                ok (h.Run(LedgerService.reopen h.Service alice decision (Some "new data")))
                |> ignore

                match export h elsewhere decision with
                | GitExport.Failed reason -> Expect.stringContains reason "conflict" "its parents are not there"
                | other -> failtest $"{other}"
            }

            test "session decisions export nothing; a chain that names a path-shaped repository is refused" {
                let h = harness ()
                let git = LedgerService.ledgerStore (harness ()).Service
                let session = (h.Open request).Id
                h.Settle(session, choose "a") |> ignore
                Expect.equal (export h git session) GitExport.Nothing "a session decision"

                // Promoted to the workspace's path (before T302a), then to the portable id.
                let head = (chainOf h session |> List.last).Hash

                let promoted =
                    Hash.chain
                        (Some head)
                        session
                        "user:alice"
                        1L
                        [
                            DecisionEvent.Promoted(
                                Scope.Repo
                                    {
                                        Repo = "/home/alice/billing"
                                        Path = None
                                    }
                            )
                            DecisionEvent.Promoted(Scope.Repo { Repo = repo; Path = None })
                        ]

                match wait ((LedgerService.ledgerStore h.Service).Append promoted none) with
                | Ok _ -> ()
                | Error e -> failtest $"{e}"

                match export h git session with
                | GitExport.Refused reason -> Expect.stringContains reason "/home/alice/billing" "the path"
                | other -> failtest $"{other}"

                Expect.isEmpty (inGit h) "nothing in git"
            }

            test "at a start the exporter reads each decision once, not once per trigger" {
                let h = harness ()
                let target = harness ()
                let decision = (h.Open(portable "queue")).Id
                h.Settle(decision, choose "a") |> ignore

                ok (h.Run(LedgerService.setWhy h.Service alice decision "Simplest.")) |> ignore

                ok (h.Run(LedgerService.reopen h.Service alice decision (Some "new data")))
                |> ignore

                let exporter =
                    GitSync.start h.Service (LedgerService.ledgerStore target.Service) repo

                try
                    let length = int64 (chainOf h decision).Length
                    until "caught up" (fun () -> LedgerCursor.position decision exporter.Seen >= length)
                    Expect.equal exporter.Exports 1 "three triggers, one read"
                    Expect.equal (chainOf target decision) (chainOf h decision) "the whole prefix"

                    // A new trigger is read again.
                    h.Settle(decision, choose "b") |> ignore
                    let length = int64 (chainOf h decision).Length
                    until "the settlement" (fun () -> LedgerCursor.position decision exporter.Seen >= length)
                    Expect.equal exporter.Exports 2 "one more"
                    Expect.equal (chainOf target decision) (chainOf h decision) "exported"
                finally
                    (GitSync.stop exporter).Wait(TimeSpan.FromSeconds 30.0) |> ignore
            }

            test "the exporter follows the repository's triggers; refusals and failures are traced, and it goes on" {
                let h = harness ()
                let target = harness ()
                let good = LedgerService.ledgerStore target.Service
                let mutable throwing = true

                let flaky: LedgerStore =
                    { good with
                        Append =
                            fun events cancellation ->
                                if throwing then
                                    raise (InvalidOperationException "the disk is gone")
                                else
                                    good.Append events cancellation
                    }

                let exporter = GitSync.start h.Service flaky repo

                try
                    let first = (h.Open(portable "queue")).Id
                    h.Settle(first, choose "a") |> ignore
                    let seq = (chainOf h first).Length
                    until "the settlement handled" (fun () -> LedgerCursor.position first exporter.Seen >= int64 seq)

                    match traced h "ledger.git.failed" with
                    | [ attrs ] ->
                        Expect.contains attrs ("decision", first.Value) "the decision"
                        Expect.exists attrs (fun (k, v) -> k = "reason" && v.Contains "the disk is gone") "why"
                    | other -> failtest $"{other}"

                    Expect.isEmpty (chainOf target first) "nothing written"

                    // The watch goes on: the next trigger exports the whole prefix.
                    throwing <- false

                    ok (h.Run(LedgerService.setWhy h.Service alice first "Simplest.")) |> ignore

                    until "exported" (fun () -> (chainOf target first).Length = seq + 1)
                    Expect.equal (chainOf target first) (chainOf h first) "the same chain"

                    // A session decision is never followed; one promoted into the repository is.
                    let session = (h.Open request).Id
                    h.Settle(session, choose "b") |> ignore

                    ok (h.Run(LedgerService.promote h.Service alice session { Repo = repo; Path = None }))
                    |> ignore

                    until "the promoted decision exported" (fun () ->
                        (chainOf target session).Length = (chainOf h session).Length)

                    Expect.isEmpty (traced h "ledger.git.refused") "nothing refused"
                finally
                    (GitSync.stop exporter).Wait(TimeSpan.FromSeconds 30.0) |> ignore
            }
        ]
