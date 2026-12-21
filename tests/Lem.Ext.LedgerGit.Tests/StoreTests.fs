/// The git store's own behaviour besides the conformance suite.
module Lem.Ext.LedgerGit.Tests.StoreTests

open System
open System.IO
open System.Text
open System.Threading
open Expecto
open Lem.Ledger
open Lem.Sdk
open Lem.Ext.LedgerGit
open Lem.Ext.LedgerGit.Tests.Support
open Lem.Ledger.Host.Tests

let private t0 = 1_800_000_000_000_000L

let private repo: Scope = Scope.Repo { Repo = repoId; Path = None }

let private opening (scope: Scope) (key: string) : Opening =
    {
        Key = Key key
        Question = "Which way for " + key + "?"
        Context = "Some context."
        Response = Response.OneOf
        Scope = scope
        Anchors = [ Anchor.Topic key ]
        By = Actor.Agent "build"
        Origin = Origin.Direct
    }

let private settle: DecisionEvent =
    DecisionEvent.Settled(
        {
            Answer = Answer.Text "backoff"
            By = UserId "user:alice"
            Note = None
        },
        0
    )

/// A decision opened in a scope and settled: its id and events.
let private settled (scope: Scope) (key: string) : DecisionId * StoredEvent list =
    let decision = Hash.decisionId scope (Key key)
    decision, Hash.chain None decision "user:alice" t0 [ DecisionEvent.Opened(opening scope key); settle ]

let private fileOf (dir: string) (stored: StoredEvent) : string =
    Path.Combine(Array.append [| dir |] ((GitLayout.path stored.Decision stored.Hash).Split '/'))

let private read (store: LedgerStore) =
    wait (store.Read ScopeQuery.all LedgerCursor.start 1000 none)

let private appended (store: LedgerStore) (events: StoredEvent list) =
    match wait (store.Append events none) with
    | Ok _ -> ()
    | Error e -> failtest (string e)

let private refused (store: LedgerStore) (events: StoredEvent list) =
    match wait (store.Append events none) with
    | Error(LedgerAppendError.Refused _) -> ()
    | other -> failtest ("expected a refusal, got " + string other)

/// Every file under a directory, relative, `/`-separated, sorted.
let private files (dir: string) : string list =
    if Directory.Exists dir then
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        |> Array.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'))
        |> Array.sort
        |> List.ofArray
    else
        []

[<Tests>]
let tests =
    testList
        "Git store"
        [
            LedgerStoreConformance.tests "git" make

            test "a workspace without .lem/ledger has not opted in" {
                let dir = workspace ()

                match openAt dir repoId with
                | Ok None -> ()
                | other -> failtest ("expected not opted in, got " + string other)

                Expect.isFalse (Directory.Exists(Path.Combine(dir, ".lem"))) "nothing created"
            }

            test "a store opens only for a portable repository id, on a directory" {
                let dir = optedIn ()

                for repo in [ "/home/alice/project"; "r1"; "" ] do
                    match openAt dir repo with
                    | Error _ -> ()
                    | other -> failtest (repo + ": " + string other)

                let file = workspace ()
                Directory.CreateDirectory(Path.Combine(file, ".lem")) |> ignore
                File.WriteAllText(LedgerGit.directoryIn file, "")

                match openAt file repoId with
                | Error e -> Expect.stringContains e "not a directory" "why"
                | other -> failtest (string other)
            }

            test "events are written as their rendered files, and nothing else is left" {
                let dir = optedIn ()
                let store = storeAt dir
                let _, events = settled repo "k1"
                appended store events

                Expect.equal
                    (files (LedgerGit.directoryIn dir))
                    (GitLayout.IgnoreFile
                     :: (events
                         |> List.map (fun e ->
                             (GitLayout.path e.Decision e.Hash).Substring(GitLayout.Directory.Length + 1)))
                     |> List.sort)
                    "one file per event and the .gitignore, no temporary file"

                for e in events do
                    Expect.equal (File.ReadAllText(fileOf dir e)) (GitLayout.render e) "the rendered event"

                Expect.equal ((read (storeAt dir)).Events |> List.map _.Event) events "another store reads them"
            }

            test "an append writes the .gitignore when it is missing and keeps one a person changed" {
                let dir = optedIn ()
                let ignore = Path.Combine(LedgerGit.directoryIn dir, GitLayout.IgnoreFile)
                let store = storeAt dir
                Expect.isFalse (File.Exists ignore) "opening writes nothing"
                let _, events = settled repo "k1"
                appended store events
                Expect.equal (File.ReadAllText ignore) GitLayout.ignoreText "written before the first append"

                File.WriteAllText(ignore, "*.tmp\n# mine\n")
                let _, more = settled repo "k2"
                appended store more
                Expect.equal (File.ReadAllText ignore) "*.tmp\n# mine\n" "never overwritten"

                Expect.equal ((read (storeAt dir)).Skipped) [] "not a file the store reads"
            }

            test "path-shaped repository ids and ids that are not file names are refused" {
                let dir = optedIn ()
                let store = storeAt dir

                let path: Scope =
                    Scope.Repo
                        {
                            Repo = "/home/alice/project"
                            Path = None
                        }

                let _, opened = settled path "k1"
                refused store opened

                let _, inRepo = settled (Scope.Session "s1") "k2"

                let promoted =
                    inRepo
                    @ Hash.chain
                        (Some (List.last inRepo).Hash)
                        (List.head inRepo).Decision
                        "user:alice"
                        (t0 + 1L)
                        [ DecisionEvent.Promoted(Scope.Repo { Repo = "C:\\work"; Path = None }) ]

                refused store promoted

                let escaping =
                    Hash.chain
                        None
                        (DecisionId "../../escape")
                        "user:alice"
                        t0
                        [ DecisionEvent.Opened(opening repo "k3") ]

                refused store escaping
                Expect.isEmpty (files dir) "no file anywhere"
            }

            test "files are never rewritten" {
                let dir = optedIn ()
                let store = storeAt dir
                let decision, events = settled repo "k1"
                appended store [ List.head events ]
                let first = fileOf dir (List.head events)
                let written = File.GetLastWriteTimeUtc first
                File.SetLastWriteTimeUtc(first, written.AddHours -1.0)
                appended store events
                Expect.equal (File.GetLastWriteTimeUtc first) (written.AddHours -1.0) "a known event's file stays"

                // A file in the way of a new event: kept as it is, and the append refused.
                let more =
                    Hash.chain
                        (Some (List.last events).Hash)
                        decision
                        "user:alice"
                        (t0 + 5L)
                        [ DecisionEvent.Discarded(UserId "user:alice") ]

                let blocking = fileOf dir (List.head more)
                File.WriteAllText(blocking, "not an event")
                refused store more
                Expect.equal (File.ReadAllText blocking) "not an event" "the file in the way stays"
                Expect.equal (files (Path.GetDirectoryName blocking |> nonNull)).Length 3 "no temporary file is left"

                // The same event already there (another writer's) is fine.
                File.WriteAllText(blocking, GitLayout.render (List.head more))
                appended store more
            }

            test "corrupt and later-version files are skipped and reported; the rest reads" {
                let dir = optedIn ()
                let store = storeAt dir
                let decision, events = settled repo "k1"
                appended store [ List.head events ]
                let second = List.item 1 events
                let corrupt = fileOf dir second
                File.WriteAllText(corrupt, "{ not json")

                let later =
                    Hash.chain
                        (Some second.Hash)
                        decision
                        "user:alice"
                        (t0 + 5L)
                        [ DecisionEvent.Discarded(UserId "user:alice") ]
                    |> List.head

                let v2 =
                    (GitLayout.render later).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2")

                Expect.notEqual v2 (GitLayout.render later) "the version changed"
                File.WriteAllText(fileOf dir later, v2)
                // Not files of events: ignored, not reported.
                File.WriteAllText(Path.Combine(LedgerGit.directoryIn dir, "README.md"), "# The ledger")
                File.WriteAllText(Path.Combine(Path.GetDirectoryName corrupt |> nonNull, ".pending.tmp"), "")

                let page = read store
                Expect.equal (page.Events |> List.map _.Event) [ List.head events ] "the sound event"
                Expect.equal page.Skipped.Length 2 "two files skipped"

                for path in
                    [
                        GitLayout.path second.Decision second.Hash
                        GitLayout.path later.Decision later.Hash
                    ] do
                    Expect.exists page.Skipped (fun s -> s.StartsWith(path, StringComparison.Ordinal)) path
            }

            test "files with CRLF line breaks and a byte order mark read" {
                let dir = optedIn ()
                let _, events = settled repo "k1"

                for e in events do
                    let path = fileOf dir e
                    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                    File.WriteAllText(path, (GitLayout.render e).Replace("\n", "\r\n"), UTF8Encoding(true))

                let page = read (storeAt dir)
                Expect.equal (page.Events |> List.map _.Event) events "the events"
                Expect.isEmpty page.Skipped "nothing skipped"
            }

            test "a watch wakes for files another writer brought" {
                let dir = optedIn ()
                let store = storeAt dir
                let _, events = settled repo "k1"
                use cancel = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
                let watching = store.Watch ScopeQuery.all LedgerCursor.start 10 cancel.Token
                Expect.isFalse watching.IsCompleted "waits"

                // As a checkout or a pull would: whole files, in no particular order.
                for e in List.rev events do
                    let path = fileOf dir e
                    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                    File.WriteAllText(path, GitLayout.render e)

                let page = wait watching
                Expect.isNonEmpty page.Events "the new events"
                Expect.equal (page.Events |> List.map _.Event) (List.take page.Events.Length events) "in order"
            }

            test "positions stay when events arrive after a fork" {
                let decision, events = settled repo "k1"
                let opened = List.head events

                // A concurrent event that sorts before the settlement (earlier `At`), read after it.
                let fork =
                    Hash.chain
                        (Some opened.Hash)
                        decision
                        "user:bob"
                        (t0 - 10L)
                        [ DecisionEvent.Discarded(UserId "user:bob") ]

                let all = events @ fork

                Expect.equal
                    (History.topological all)
                    (opened :: fork @ List.tail events)
                    "topologically, the fork first"

                Expect.equal
                    (LedgerGit.order (events |> List.map _.Hash) all)
                    (all, [])
                    "the order readers saw, the new event after it"

                Expect.equal
                    (LedgerGit.order [ (List.last events).Hash; opened.Hash ] all)
                    (History.topological all, [])
                    "an order that is not causal is dropped"
            }

            test "an event whose parent's file is missing waits for it, and no position moves back" {
                let decision, events = settled repo "k1"
                let opened = List.head events
                let settledEvent = List.item 1 events

                let last =
                    Hash.chain
                        (Some settledEvent.Hash)
                        decision
                        "user:alice"
                        (t0 + 5L)
                        [ DecisionEvent.Discarded(UserId "user:alice") ]
                    |> List.head

                Expect.equal
                    (LedgerGit.order [] [ opened; last ])
                    ([ opened ], [ last ])
                    "held back while its parent is missing"

                // A pull seen half-way: the opening and the last event, not the one between them.
                let dir = optedIn ()
                let store = storeAt dir

                let plant (e: StoredEvent) =
                    let path = fileOf dir e
                    Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull) |> ignore
                    File.WriteAllText(path, GitLayout.render e)

                plant opened
                plant last
                let first = read store
                Expect.equal (first.Events |> List.map _.Event) [ opened ] "only the opening"

                Expect.exists
                    first.Skipped
                    (fun s -> s.StartsWith(GitLayout.path last.Decision last.Hash, StringComparison.Ordinal))
                    "the waiting event is reported"

                plant settledEvent
                let rest = wait (store.Read ScopeQuery.all first.Cursor 1000 none)
                Expect.equal (rest.Events |> List.map _.Event) [ settledEvent; last ] "the parent, then its child"
                Expect.equal (rest.Events |> List.map _.Seq) [ 2L; 3L ] "positions after the cursor"
                Expect.isEmpty rest.Skipped "nothing waits"
            }

            test "a file removed from a decision's directory is no longer read" {
                let dir = optedIn ()
                let store = storeAt dir
                let _, events = settled repo "k1"
                appended store events
                File.Delete(fileOf dir (List.item 1 events))
                Expect.equal ((read store).Events |> List.map _.Event) [ List.head events ] "the file that is left"
            }


            test
                "a merge's files (two branches and a two-parent resolution, as git brings them) read each after its parents" {
                let dir = optedIn ()
                let decision, base' = settled repo "k1"
                let head = (List.last base').Hash

                let branch (at: int64) (answer: string) =
                    Hash.chain
                        (Some head)
                        decision
                        "user:alice"
                        at
                        [
                            DecisionEvent.Reopened(UserId "user:alice", Some answer)
                            DecisionEvent.Settled(
                                {
                                    Answer = Answer.Text answer
                                    By = UserId "user:alice"
                                    Note = None
                                },
                                0
                            )
                        ]

                let ours = branch (t0 + 1L) "queue"
                let theirs = branch (t0 + 2L) "retry"
                let chosen = (List.last theirs).Hash

                let resolution =
                    Hash.store
                        [ (List.last ours).Hash; chosen ]
                        decision
                        (DecisionEvent.ConflictResolved(chosen, [ (List.last ours).Hash ], UserId "user:alice"))
                        "user:alice"
                        (t0 + 3L)

                // Written as a checkout writes them: in no particular order, by another hand than the store's.
                for e in resolution :: (theirs @ ours @ base') do
                    let file = fileOf dir e
                    Directory.CreateDirectory(Path.GetDirectoryName file |> nonNull) |> ignore
                    File.WriteAllText(file, GitLayout.render e)

                let page = read (storeAt dir)
                Expect.isEmpty page.Skipped "every file read"
                let events = page.Events |> List.map _.Event

                Expect.equal
                    (events |> List.map _.Hash |> Set.ofList)
                    (base' @ ours @ theirs @ [ resolution ] |> List.map _.Hash |> Set.ofList)
                    "every event"

                events
                |> List.iteri (fun i e ->
                    let before = events |> List.take i |> List.map _.Hash |> Set.ofList
                    Expect.all e.Parents before.Contains $"{e.Hash} after its parents")

                Expect.equal (List.last events) resolution "the resolution last"

                match (Decision.replay events).Decision with
                | Some record ->
                    Expect.equal record.Status DecisionStatus.Settled "settled by the resolution"

                    Expect.equal
                        (record.Settlement |> Option.map _.Answer)
                        (Some(Answer.Text "retry"))
                        "the chosen answer"
                | None -> failtest "no decision"

                // Without the resolution: both settlements are candidates.
                match (Decision.replay (events |> List.filter (fun e -> e <> resolution))).Decision with
                | Some record -> Expect.equal record.Status DecisionStatus.Conflicted "conflicted"
                | None -> failtest "no decision"
            }
        ]
