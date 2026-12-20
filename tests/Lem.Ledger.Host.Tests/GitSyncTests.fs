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

/// A locator (`GitLocate`) that finds every file in the working tree.
let private here: GitLocate =
    fun paths _ -> Task.FromResult(paths |> List.map (fun path -> path, GitFile.Here) |> Map.ofList)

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

/// A harness whose working store counts the reads of each stream of its log.
let private counting () : Harness * Collections.Concurrent.ConcurrentDictionary<StreamId, int> =
    let fakes = fakes ()
    let log = InMemoryEventLog<Lem.Store.Payload>()
    let reads = Collections.Concurrent.ConcurrentDictionary<StreamId, int>()

    let counted: EventLog<Lem.Store.Payload> =
        { log.Log with
            Read =
                fun stream after max cancellation ->
                    reads.AddOrUpdate(stream, 1, (fun _ n -> n + 1)) |> ignore
                    log.Log.Read stream after max cancellation
        }

    let store = runIn fakes.Env (WorkingStore.start storeId counted)

    ({
        Fakes = fakes
        Log = log
        Store = store
        Service = runIn fakes.Env (LedgerService.start (LedgerSettings.create store))
    }
    : Harness),
    reads

/// Imports a stand-in git store into a harness's working store.
let private importInto (h: Harness) (git: LedgerStore) : GitImport =
    h.Run(GitSync.importFrom h.Service git repo)

let private reopen (h: Harness) (decision: DecisionId) (reason: string) =
    ok (h.Run(LedgerService.reopen h.Service alice decision (Some reason)))
    |> ignore

[<Tests>]
let importTests =
    testList
        "Git import"
        [
            test "a git chain joins the working store with its hashes, recorded InGit; importing again changes nothing" {
                let git = harness ()
                let h = harness ()
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore
                let chain = chainOf git decision

                let imported = importInto h (LedgerService.ledgerStore git.Service)
                Expect.isTrue imported.Read "read"
                Expect.equal (imported.Imported |> Map.tryFind decision) (Some(chain |> List.map _.Hash)) "every event"
                Expect.equal (chainOf h decision) chain "byte for byte"

                Expect.equal
                    (h.Store.InGit |> Map.tryFind decision)
                    (Some(chain |> List.map _.Hash |> Set.ofList))
                    "InGit"

                Expect.equal (h.Store.Projection.Decisions[decision].Record.Status) DecisionStatus.Settled "settled"

                Expect.equal
                    (export h (LedgerService.ledgerStore git.Service) decision)
                    GitExport.Nothing
                    "never exported back"

                Expect.isNonEmpty (traced h "ledger.git.imported") "traced"

                let entries = (inGit h).Length
                let again = importInto h (LedgerService.ledgerStore git.Service)
                Expect.isEmpty again.Imported "nothing new"
                Expect.equal (chainOf h decision) chain "the same chain"
                Expect.equal (inGit h).Length entries "no new entries"

                let h = restart h
                let afterRestart = importInto h (LedgerService.ledgerStore git.Service)
                Expect.isEmpty afterRestart.Imported "nothing new after a restart"
                Expect.equal (inGit h).Length entries "still no new entries"
            }

            test "a fork with different answers is conflicted, not binding, until a person resolves it" {
                let git = harness ()
                let h = harness ()
                let store = LedgerService.ledgerStore git.Service
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore
                importInto h store |> ignore

                // Apart: the git side settles b, this side a again.
                reopen git decision "queues are cheaper"
                git.Settle(decision, choose "b") |> ignore
                reopen h decision "failing fast is simpler"
                h.Settle(decision, choose "a") |> ignore

                let imported = importInto h store

                Expect.equal
                    (imported.Imported |> Map.tryFind decision |> Option.map List.length)
                    (Some 2)
                    "the other branch"

                let record = h.Store.Projection.Decisions[decision].Record
                Expect.equal record.Status DecisionStatus.Conflicted "conflicted"
                Expect.equal record.Conflict.Length 2 "two candidates"
                Expect.isNonEmpty (traced h "ledger.git.conflict") "traced"

                // Agents: `check` gives it with its candidates and no answer; `relevant` too.
                match (LedgerService.check h.Service (CheckQuery.Key(record.Scope, record.Opening.Key))).Decisions with
                | [ summary ] ->
                    Expect.equal summary.Status DecisionStatus.Conflicted "check: conflicted"
                    Expect.equal summary.Conflict.Length 2 "check: the candidates"
                | other -> failtest $"{other}"

                match (LedgerService.relevant h.Service LedgerQuery.all).Decisions with
                | [ summary ] -> Expect.equal summary.Conflict.Length 2 "relevant: the candidates"
                | other -> failtest $"{other}"

                Expect.isEmpty (importInto h store).Imported "importing again changes nothing"

                Expect.equal
                    h.Store.Projection.Decisions[decision].Record.Status
                    DecisionStatus.Conflicted
                    "still conflicted"

                let chosen =
                    record.Conflict |> List.find (fun c -> c.Settlement.Answer = choose "b")

                let rejected =
                    record.Conflict |> List.map _.Event |> List.filter (fun e -> e <> chosen.Event)

                ok (h.Run(LedgerService.resolveConflict h.Service alice decision chosen.Event rejected))
                |> ignore

                let resolved = h.Store.Projection.Decisions[decision].Record
                Expect.equal resolved.Status DecisionStatus.Settled "settled"
                Expect.equal (resolved.Settlement |> Option.map _.Answer) (Some(choose "b")) "the chosen answer"

                // The resolution travels: the git side imports it from here and is settled the same.
                match export h store decision with
                | GitExport.Wrote _ -> ()
                | other -> failtest $"{other}"

                let back = git.Store.Projection.Decisions[decision].Record
                Expect.equal back.Status DecisionStatus.Settled "the other side is settled"
                Expect.equal (back.Settlement |> Option.map _.Answer) (Some(choose "b")) "with the same answer"
            }

            test "the same answer on both branches merges without a conflict" {
                let git = harness ()
                let h = harness ()
                let store = LedgerService.ledgerStore git.Service
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore
                importInto h store |> ignore
                reopen git decision "queues are cheaper"
                git.Settle(decision, choose "b") |> ignore
                reopen h decision "queues scale"
                h.Settle(decision, choose "b") |> ignore
                importInto h store |> ignore
                let record = h.Store.Projection.Decisions[decision].Record
                Expect.equal record.Status DecisionStatus.Settled "settled"
                Expect.isEmpty record.Conflict "no conflict"
            }

            test "a chain that names a path-shaped repository is refused and traced; other scopes are left alone" {
                let git = harness ()
                let h = harness ()
                let session = (git.Open request).Id
                git.Settle(session, choose "a") |> ignore
                let head = (chainOf git session |> List.last).Hash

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

                match wait ((LedgerService.ledgerStore git.Service).Append promoted none) with
                | Ok _ -> ()
                | Error e -> failtest $"{e}"

                // Another repository's decision: not this host's to import.
                let other =
                    (git.Open
                        { portable "other" with
                            Scope =
                                Scope.Repo
                                    {
                                        Repo = "r-fedcba9876543210"
                                        Path = None
                                    }
                        })
                        .Id

                git.Settle(other, choose "a") |> ignore

                let imported = importInto h (LedgerService.ledgerStore git.Service)

                match imported.Refused |> Map.tryFind session with
                | Some reason -> Expect.stringContains reason "/home/alice/billing" "the path"
                | None -> failtest $"{imported}"

                Expect.isNonEmpty (traced h "ledger.git.refused") "traced"
                Expect.isFalse (h.Store.Projection.Decisions.ContainsKey session) "never imported"
                Expect.isFalse (h.Store.Projection.Decisions.ContainsKey other) "another repository's"
                Expect.isEmpty (inGit h) "nothing in git"
            }

            test "an importer reads the store only when the fingerprint changed" {
                let git = harness ()
                let h = harness ()
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore
                let mutable fingerprint = "one"

                let importer =
                    GitSync.importer h.Service (LedgerService.ledgerStore git.Service) repo here None (fun _ ->
                        Task.FromResult fingerprint)

                let sync () = wait (importer.Sync none)
                Expect.isTrue (sync ()).Read "the first sync reads"
                Expect.isTrue (h.Store.Projection.Decisions.ContainsKey decision) "imported"
                Expect.isFalse (sync ()).Read "the same fingerprint: nothing read"
                fingerprint <- "two"
                Expect.isTrue (sync ()).Read "a new fingerprint"
                Expect.equal importer.Reads 2 "two reads"
            }

            test "an import skips a decision whose chain is InGit already without reading the working store" {
                let h, reads = counting ()
                let target = harness ()
                let git = LedgerService.ledgerStore target.Service
                let decision = (h.Open(portable "queue")).Id
                h.Settle(decision, choose "a") |> ignore
                let chain = chainOf h decision
                Expect.equal (export h git decision) (GitExport.Wrote(chain |> List.map _.Hash)) "exported"
                let stream = LedgerMachine.stream h.Store.Id decision
                reads.Clear()
                let entries = (inGit h).Length

                let imported = importInto h git
                Expect.isTrue imported.Read "read"
                Expect.isEmpty imported.Imported "nothing new"
                Expect.isFalse imported.Retry "nothing to retry"
                Expect.isFalse (reads.ContainsKey stream) "the host's own export: its stream is not read"
                Expect.equal (inGit h).Length entries "no new entries"

                // A new event on the git side: the decision is read and imported again.
                reopen target decision "another look"
                let imported = importInto h git
                Expect.isTrue (imported.Imported.ContainsKey decision) "the new event"
                Expect.equal (chainOf h decision) (chainOf target decision) "the same chain"
                Expect.isTrue (reads.ContainsKey stream) "read now"
            }

            test "another history of a decision fails as a conflict, not retried until the fingerprint changes" {
                let git = harness ()
                let h = harness ()
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore

                let apart =
                    h.Open
                        { portable "queue" with
                            Question = "Which queue, asked apart?"
                        }

                Expect.equal apart.Id decision "the same decision, opened apart"

                let importer =
                    GitSync.importer h.Service (LedgerService.ledgerStore git.Service) repo here None (fun _ ->
                        Task.FromResult "one")

                let first = wait (importer.Sync none)

                match first.Failed |> Map.tryFind decision with
                | Some reason -> Expect.stringContains reason "conflict" "a second history"
                | None -> failtest $"{first}"

                Expect.isFalse first.Retry "a conflict is not retried"
                Expect.isFalse (wait (importer.Sync none)).Read "the same fingerprint: nothing read"
                Expect.equal importer.Reads 1 "one read"
            }

            test "an invalid chain fails until the fingerprint changes; it is not retried at every sync" {
                let git = harness ()
                let h = harness ()
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore
                let store = LedgerService.ledgerStore git.Service
                let mutable broken = true
                let mutable fingerprint = "one"

                // While broken, the store gives an event twice (a malformed file): the working store's append
                // is invalid, which the files decide.
                let twice =
                    { store with
                        Read =
                            fun query cursor max cancellation ->
                                task {
                                    let! page = store.Read query cursor max cancellation

                                    if broken && not page.Events.IsEmpty then
                                        return
                                            { page with
                                                Events = page.Events @ [ List.last page.Events ]
                                            }
                                    else
                                        return page
                                }
                    }

                let importer =
                    GitSync.importer h.Service twice repo here None (fun _ -> Task.FromResult fingerprint)

                let first = wait (importer.Sync none)

                match first.Failed |> Map.tryFind decision with
                | Some reason -> Expect.stringContains reason "invalid" "an invalid chain"
                | None -> failtest $"{first}"

                Expect.isFalse first.Retry "not retried"
                Expect.isNonEmpty (traced h "ledger.git.failed") "traced"
                let failures = (traced h "ledger.git.failed").Length
                Expect.isFalse (h.Store.Projection.Decisions.ContainsKey decision) "not imported"
                Expect.isFalse (wait (importer.Sync none)).Read "the same fingerprint: nothing read"
                Expect.equal (traced h "ledger.git.failed").Length failures "not traced again"

                // The file is fixed: the listing, so the fingerprint, changes.
                broken <- false
                fingerprint <- "two"
                let fixedUp = wait (importer.Sync none)
                Expect.isTrue fixedUp.Read "a new fingerprint"
                Expect.isTrue (h.Store.Projection.Decisions.ContainsKey decision) "imported now"
                Expect.equal importer.Reads 2 "two reads"
            }

            test "an import into a stopping ledger keeps no fingerprint: the next sync imports again" {
                let git = harness ()
                let h = harness ()
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore

                let importer =
                    GitSync.importer h.Service (LedgerService.ledgerStore git.Service) repo here None (fun _ ->
                        Task.FromResult "one")

                h.Run(LedgerService.stop h.Service)
                let first = wait (importer.Sync none)

                match first.Failed |> Map.tryFind decision with
                | Some reason -> Expect.stringContains reason "stopped" "the ledger stopped"
                | None -> failtest $"{first}"

                Expect.isTrue first.Retry "retried"
                Expect.isNonEmpty (traced h "ledger.git.failed") "traced"
                Expect.isTrue (wait (importer.Sync none)).Read "the same fingerprint, read again"
                Expect.equal importer.Reads 2 "two reads"
            }

            test "an import that throws keeps no fingerprint: the next sync imports again" {
                let git = harness ()
                let h = harness ()
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore
                let store = LedgerService.ledgerStore git.Service
                let mutable failing = true

                let throwing =
                    { store with
                        Read =
                            fun query cursor max cancellation ->
                                if failing then
                                    raise (IO.IOException "the disk is gone")

                                store.Read query cursor max cancellation
                    }

                let importer =
                    GitSync.importer h.Service throwing repo here None (fun _ -> Task.FromResult "one")

                Expect.throws (fun () -> wait (importer.Sync none) |> ignore) "the import throws"
                Expect.isNonEmpty (traced h "ledger.git.failed") "traced"
                Expect.equal importer.Reads 0 "no read ran to its end"

                // \`sync\` (turn starts, client reads) never fails its caller.
                h.Run(GitSync.sync importer)
                Expect.equal importer.Reads 0 "still none"

                failing <- false
                let again = wait (importer.Sync none)
                Expect.isTrue again.Read "the same fingerprint, read again"
                Expect.isTrue (h.Store.Projection.Decisions.ContainsKey decision) "imported"
                Expect.isFalse (wait (importer.Sync none)).Read "kept now"
                Expect.equal importer.Reads 1 "one read"
            }

            test "a turn runner imports from the git store before the turn runs" {
                let git = harness ()
                let h = harness ()
                let decision = (git.Open(portable "queue")).Id
                git.Settle(decision, choose "a") |> ignore
                let mutable fingerprint = "one"

                let importer =
                    GitSync.importer h.Service (LedgerService.ledgerStore git.Service) repo here None (fun _ ->
                        Task.FromResult fingerprint)

                let mutable seen: bool list = []

                let inner =
                    Lem.Sessions.Host.TurnRunner.create (fun _ ->
                        eff {
                            seen <- seen @ [ h.Store.Projection.Decisions.ContainsKey decision ]
                            return Error "done"
                        })

                let runner = GitSync.runner importer inner

                let turn () =
                    h.Run(runner.Run Unchecked.defaultof<_>)

                Expect.equal (turn ()) (Error "done") "the inner runner's result"
                Expect.equal seen [ true ] "imported before the turn ran"
                Expect.equal importer.Reads 1 "one import"

                turn () |> ignore
                Expect.equal importer.Reads 1 "the same fingerprint: no import"

                fingerprint <- "two"
                turn () |> ignore
                Expect.equal importer.Reads 2 "a new fingerprint: imported at the turn's start"
                Expect.equal seen [ true; true; true ] "every turn ran"
            }
        ]

[<Tests>]
let compareTests =
    testList
        "Git history"
        [
            test "compare flags history only on another branch and history lost; check leaves out what is elsewhere" {
                let h = harness ()
                let target = harness ()
                let git = LedgerService.ledgerStore target.Service
                let decision = (h.Open(portable "queue")).Id
                h.Settle(decision, choose "a") |> ignore
                let chain = chainOf h decision
                Expect.equal (export h git decision) (GitExport.Wrote(chain |> List.map _.Hash)) "exported"
                let record = h.Store.Projection.Decisions[decision].Record
                let mutable where: string -> GitFile option = fun _ -> Some GitFile.Here

                let locate: GitLocate =
                    fun paths _ ->
                        Task.FromResult(
                            paths
                            |> List.choose (fun p -> where p |> Option.map (fun w -> p, w))
                            |> Map.ofList
                        )

                let compareNow () = h.Run(GitSync.compare h.Store locate)

                let summary () =
                    (LedgerService.query h.Service LedgerQuery.all).Decisions |> List.exactlyOne

                let checkKey () =
                    (LedgerService.check h.Service (CheckQuery.Key(record.Scope, record.Opening.Key))).Decisions

                Expect.isNone (summary ()).Git "never compared: nothing to say"
                Expect.equal (compareNow ()) (Map.ofList [ decision, GitStatus.Present ]) "every file here"
                Expect.equal (summary ()).Git (Some GitStatus.Present) "the summary carries it"
                Expect.equal (checkKey ()).Length 1 "it binds"

                // A branch switch: the files are only in another branch's commits.
                where <- fun _ -> Some GitFile.Elsewhere
                Expect.equal (compareNow ()) (Map.ofList [ decision, GitStatus.Elsewhere ]) "elsewhere"
                Expect.equal (summary ()).Git (Some GitStatus.Elsewhere) "flagged"
                Expect.isEmpty (checkKey ()) "it does not bind here"
                Expect.isEmpty (traced h "ledger.git.history-missing") "not a loss"

                // Back: present again.
                where <- fun _ -> Some GitFile.Here
                compareNow () |> ignore
                Expect.equal (checkKey ()).Length 1 "binds again"

                // A rewrite dropped the last file (and the locator says nothing of another).
                let last = (List.last chain).Hash
                let first = (List.head chain).Hash

                where <-
                    fun path ->
                        if path = GitLayout.path decision last then
                            Some GitFile.Missing
                        elif path = GitLayout.path decision first then
                            None
                        else
                            Some GitFile.Here

                let lost = List.sort [ first; last ]

                Expect.equal
                    (compareNow ()
                     |> Map.tryFind decision
                     |> Option.map (fun s ->
                         match s with
                         | GitStatus.Missing hs -> GitStatus.Missing(List.sort hs)
                         | other -> other))
                    (Some(GitStatus.Missing lost))
                    "missing, with its events"

                Expect.equal
                    (ok (h.Run(LedgerService.view h.Service decision))).Git
                    (h.Store.Projection.Git.TryFind decision)
                    "the view carries it"

                Expect.equal (checkKey ()).Length 1 "a loss is flagged, not hidden: it still binds"

                match traced h "ledger.git.history-missing" with
                | [ attrs ] ->
                    Expect.contains attrs ("decision", decision.Value) "the decision"
                    Expect.contains attrs ("events", "2") "two events"
                | other -> failtest $"{other}"

                // Never restored: nothing is exported again.
                Expect.equal (export h git decision) GitExport.Nothing "not written back"
            }
        ]
