/// What every ledger store must do (`LedgerStore`, spec §12.5): keep stored events byte for byte by
/// hash, in each decision's chain, and read and watch them by `ScopeQuery`. A function from a way to make
/// an empty store to a `Test`; the working store passes it in memory and on SQLite, and the git store
/// (`lem.ledger.git`, T302) runs it the same way.
module Lem.Ledger.Host.Tests.LedgerStoreConformance

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Sdk
open Lem.Ledger

let private none = CancellationToken.None

let private wait (task: Task<'T>) : 'T =
    if not (task.Wait(TimeSpan.FromSeconds 30.0)) then
        failtest "the store did not answer in 30 s"

    task.GetAwaiter().GetResult()

let private t0 = 1_800_000_000_000_000L

let private repo (path: string option) : Scope = Scope.Repo { Repo = "r1"; Path = path }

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

let private option (key: string) : Opt =
    {
        Key = Key key
        Title = "Option " + key
        Body = None
        Preview = None
    }

/// Events of a decision chained after a head, a second apart from `at`.
let private chain (decision: DecisionId) (head: EventHash option) (at: int) (events: DecisionEvent list) =
    Hash.chain head decision "user:alice" (t0 + int64 at * 1_000_000L) events

/// A decision opened in a scope with an option: its id and its two events.
let private opened (scope: Scope) (key: string) : DecisionId * StoredEvent list =
    let decision = Hash.decisionId scope (Key key)

    decision,
    chain
        decision
        None
        0
        [
            DecisionEvent.Opened(opening scope key)
            DecisionEvent.OptionAppended(option "a")
        ]

let private settled (decision: DecisionId) (head: StoredEvent list) (at: int) : StoredEvent list =
    chain
        decision
        (head |> List.tryLast |> Option.map _.Hash)
        at
        [
            DecisionEvent.Settled(
                {
                    Answer = Answer.Choose(Key "a")
                    By = UserId "user:alice"
                    Note = None
                },
                0
            )
        ]

/// The conformance suite, over a factory of empty stores.
let tests (name: string) (make: unit -> LedgerStore) : Test =
    let append (store: LedgerStore) (events: StoredEvent list) = wait (store.Append events none)

    let appended (store: LedgerStore) (events: StoredEvent list) =
        match append store events with
        | Ok hashes -> Expect.equal hashes (events |> List.map _.Hash) "the hashes of the events"
        | Error e -> failtest (string e)

    let read (store: LedgerStore) (query: ScopeQuery) =
        wait (store.Read query LedgerCursor.start 1000 none)

    let decisionsIn (store: LedgerStore) (query: ScopeQuery) =
        (read store query).Events
        |> List.map (fun n -> n.Event.Decision)
        |> List.distinct
        |> List.sort

    testList
        ("LedgerStore conformance: " + name)
        [
            test "an empty store reads nothing" {
                let store = make ()
                let page = read store ScopeQuery.all
                Expect.isEmpty page.Events "events"
                Expect.equal page.Cursor LedgerCursor.start "cursor"
            }

            test "events read back in chain order, with their positions" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                let second = settled decision first 1
                appended store first
                appended store second

                let page = read store ScopeQuery.all
                Expect.equal (page.Events |> List.map _.Seq) [ 1L; 2L; 3L ] "positions"
                Expect.equal (page.Events |> List.map _.Event) (first @ second) "the same stored events"
                Expect.equal (LedgerCursor.position decision page.Cursor) 3L "the cursor is past them"
                Expect.isEmpty (wait (store.Read ScopeQuery.all page.Cursor 10 none)).Events "nothing after the cursor"

                let firstPage = wait (store.Read ScopeQuery.all LedgerCursor.start 2 none)
                Expect.equal (firstPage.Events |> List.map _.Seq) [ 1L; 2L ] "a page"

                let rest = wait (store.Read ScopeQuery.all firstPage.Cursor 2 none)
                Expect.equal (rest.Events |> List.map _.Seq) [ 3L ] "the next page"
            }

            test "appending known events changes nothing" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                appended store first
                appended store first
                let second = settled decision first 1
                appended store (List.last first :: second)

                Expect.equal ((read store ScopeQuery.all).Events |> List.map _.Event) (first @ second) "each event once"
            }

            test "an event with an unknown parent is a conflict" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                appended store first

                let elsewhere = chain decision None 5 [ DecisionEvent.Discarded(UserId "user:bob") ]

                Expect.equal
                    (append store elsewhere)
                    (Error(LedgerAppendError.Conflict(decision, Some (List.last first).Hash)))
                    "another history"

                let missing =
                    chain
                        decision
                        (Some (List.last first).Hash)
                        5
                        [
                            DecisionEvent.WhyDrafted(1, "draft")
                            DecisionEvent.Discarded(UserId "user:bob")
                        ]

                Expect.equal
                    (append store (List.tail missing))
                    (Error(LedgerAppendError.Conflict(decision, Some (List.last first).Hash)))
                    "an unknown parent"

                Expect.equal (read store ScopeQuery.all).Events.Length 2 "nothing appended"
            }

            test "a fork with known parents is accepted, and so is its merge" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                let left = settled decision first 1
                appended store first
                appended store left

                // Another writer discarded after the opening alone: a fork of the chain.
                let right =
                    chain decision (Some first.Head.Hash) 2 [ DecisionEvent.Discarded(UserId "user:bob") ]

                appended store right

                let merge =
                    [
                        Hash.store
                            (List.sortBy _.Value [ (List.last left).Hash; (List.last right).Hash ])
                            decision
                            (DecisionEvent.WhySet
                                {
                                    Text = "Because."
                                    By = UserId "user:alice"
                                })
                            "user:alice"
                            (t0 + 3_000_000L)
                    ]

                appended store merge
                appended store (right @ merge)

                let page = read store ScopeQuery.all

                Expect.equal
                    (page.Events |> List.map _.Event)
                    (first @ left @ right @ merge)
                    "every event once, as appended"

                Expect.equal (page.Events |> List.map _.Seq) [ 1L .. 5L ] "positions"
            }

            test "malformed events are invalid" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                let _, other = opened (repo None) "k2"

                let invalid events =
                    match append store events with
                    | Error(LedgerAppendError.Invalid _) -> ()
                    | result -> failtest ("expected invalid, got " + string result)

                invalid []

                invalid
                    [
                        { first.Head with
                            At = first.Head.At + 1L
                        }
                    ]

                invalid [ first.Head; other.Head ]
                invalid [ first.Head; first.Head ]
                invalid [ { first.Head with SchemaVersion = 2 } ]
                ignore decision
                Expect.isEmpty (read store ScopeQuery.all).Events "nothing appended"
            }

            test "a new decision's chain starts with its opening" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                let headless = settled decision [] 1

                match append store headless with
                | Error(LedgerAppendError.Invalid _) -> ()
                | result -> failtest ("expected invalid, got " + string result)

                Expect.isEmpty (read store ScopeQuery.all).Events "nothing appended"
                appended store first
                Expect.equal (read store ScopeQuery.all).Events.Length 2 "the opening is still accepted"
            }

            test "reads select decisions by scope and by id" {
                let store = make ()
                let whole, a = opened (repo None) "whole"
                let src, b = opened (repo (Some "src")) "src"
                let billing, c = opened (repo (Some "src/billing")) "billing"
                let docs, d = opened (repo (Some "docs")) "docs"
                let session, e = opened (Scope.Session "s1") "session"
                let other, f = opened (Scope.Repo { Repo = "r2"; Path = None }) "other"

                for events in [ a; b; c; d; e; f ] do
                    appended store events

                Expect.equal
                    (decisionsIn store ScopeQuery.all)
                    (List.sort [ whole; src; billing; docs; session; other ])
                    "every decision"

                Expect.equal
                    (decisionsIn store (ScopeQuery.within (repo None)))
                    (List.sort [ whole; src; billing; docs ])
                    "the repository's"

                Expect.equal
                    (decisionsIn store (ScopeQuery.within (repo (Some "src"))))
                    (List.sort [ src; billing ])
                    "at a path prefix or below it"

                Expect.equal (decisionsIn store (ScopeQuery.within (Scope.Session "s1"))) [ session ] "the session's"
                Expect.equal (decisionsIn store (ScopeQuery.decision docs)) [ docs ] "one decision"

                Expect.isEmpty
                    (decisionsIn
                        store
                        {
                            Scope = Some(Scope.Session "s1")
                            Decision = Some docs
                        })
                    "one decision, not in the scope"
            }

            test "a promoted decision is read in its new scope" {
                let store = make ()
                let decision, first = opened (Scope.Session "s1") "k1"
                appended store first

                appended
                    store
                    (chain decision (Some (List.last first).Hash) 1 [ DecisionEvent.Promoted(repo (Some "src")) ])

                Expect.equal (decisionsIn store (ScopeQuery.within (repo None))) [ decision ] "in the repository"
                Expect.isEmpty (decisionsIn store (ScopeQuery.within (Scope.Session "s1"))) "no longer the session's"
            }

            test "a watch returns what is there, then waits for the next event" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                appended store first
                let replayed = wait (store.Watch ScopeQuery.all LedgerCursor.start 10 none)
                Expect.equal (replayed.Events |> List.map _.Event) first "replayed at once"

                let live = store.Watch ScopeQuery.all replayed.Cursor 10 none
                Expect.isFalse live.IsCompleted "waits at the head"
                let second = settled decision first 1
                appended store second
                let page = wait live
                Expect.equal (page.Events |> List.map _.Event) second "the new event"
                Expect.equal (page.Events |> List.map _.Seq) [ 3L ] "its position"
            }

            test "a watch wakes for a decision that opens or is promoted into its scope" {
                let store = make ()
                let query = ScopeQuery.within (repo (Some "src"))
                let watching = store.Watch query LedgerCursor.start 10 none
                let elsewhere, a = opened (Scope.Session "s1") "k1"
                appended store a
                Expect.isFalse watching.IsCompleted "not for another scope"
                let _, b = opened (repo (Some "src/billing")) "k2"
                appended store b
                Expect.equal ((wait watching).Events |> List.map _.Event) b "the decision that opened"

                let cursor = (wait watching).Cursor
                let promoted = store.Watch query cursor 10 none

                let promotion =
                    chain elsewhere (Some (List.last a).Hash) 1 [ DecisionEvent.Promoted(repo (Some "src")) ]

                appended store promotion
                let page = wait promoted
                Expect.equal (page.Events |> List.map _.Event) (a @ promotion) "the promoted decision, whole"
            }

            test "cancelling a watch ends it" {
                let store = make ()
                use cancel = new CancellationTokenSource()
                let watching = store.Watch ScopeQuery.all LedgerCursor.start 10 cancel.Token
                cancel.Cancel()

                try
                    wait watching |> ignore
                    failtest "the watch returned"
                with
                | :? OperationCanceledException -> ()
                | :? AggregateException as e when (e.InnerException :? OperationCanceledException) -> ()
            }

            test "every kind of event round-trips" {
                let store = make ()
                let decision, first = opened (repo None) "k1"
                let user = UserId "user:alice"

                let finding =
                    {
                        Id = FindingId "f1"
                        Text = "p99 is 120 ms"
                        Evidence = [ { Label = "bench"; Text = "120 ms" } ]
                        Option = Some(Key "a")
                        Criterion = None
                        By = Actor.Agent "build"
                    }

                let rest =
                    chain
                        decision
                        (Some (List.last first).Hash)
                        1
                        [
                            DecisionEvent.CriterionAppended
                                {
                                    Key = Key "latency"
                                    Title = "Latency"
                                    Body = None
                                }
                            DecisionEvent.Suggested
                                {
                                    Answer = Answer.ChooseMany [ Key "a" ]
                                    Rationale = "fast"
                                    By = Actor.Agent "build"
                                }
                            DecisionEvent.FindingAdded finding
                            DecisionEvent.FindingSettled(finding.Id, FindingStatus.Confirmed)
                            DecisionEvent.Settled(
                                {
                                    Answer = Answer.Text "backoff"
                                    By = user
                                    Note = Some "ok"
                                },
                                1
                            )
                            DecisionEvent.WhyDrafted(1, "draft")
                            DecisionEvent.WhySet { Text = "Because."; By = user }
                            DecisionEvent.Reanchored [ Anchor.Commit "abc123"; Anchor.Symbol("fsharp", "Retry") ]
                            DecisionEvent.AnchorLost(Anchor.SessionAt("s1", 4L))
                            DecisionEvent.Reopened(user, Some "new data")
                            DecisionEvent.ConflictResolved(first.Head.Hash, [], user)
                            DecisionEvent.Promoted(repo (Some "src"))
                            DecisionEvent.Superseded(DecisionId "d-0000000000000001")
                            DecisionEvent.Discarded user
                        ]

                appended store first
                appended store rest
                Expect.equal ((read store ScopeQuery.all).Events |> List.map _.Event) (first @ rest) "the same events"
            }
        ]
