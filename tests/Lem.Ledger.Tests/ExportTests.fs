/// What a git store gets of a decision (T302b): the longest chain prefix that ends at a trigger, unchanged.
module Lem.Ledger.Tests.ExportTests

open Expecto
open Lem.Ledger
open Lem.Ledger.Tests.Support

let private repo: RepoScope =
    {
        Repo = "r-0123456789abcdef"
        Path = None
    }

/// The shared request, opened in a repository with a portable id.
let private inRepo: OpenRequest =
    { request with
        Scope = Scope.Repo repo
        Origin = Origin.Direct
    }

let private chain (start: OpenRequest) (commands: (int -> DecisionId -> LedgerCommand) list) =
    let id = idOf start

    let opening = command (person alice) id (at 0) (LedgerOp.Open start)

    let _, events, outcomes =
        run Decision.initial (opening :: (commands |> List.mapi (fun i make -> make (i + 1) id)))

    for outcome in outcomes do
        Expect.isOk outcome $"accepted: {outcome}"

    events

let private by (actor: Actor) (op: LedgerOp) (i: int) (id: DecisionId) = command actor id (at i) op

let private settle =
    by (person alice) (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))

let private suggest =
    by agent (LedgerOp.Suggest(Answer.Choose(Key "a"), "seems best"))

let private draft (generation: int) =
    by agent (LedgerOp.DraftWhy(generation, "draft"))

let private exported (events: StoredEvent list) =
    match Export.exportable events with
    | Ok prefix -> prefix
    | Error reason -> failtest reason

/// The index after the last event of a kind.
let private through (events: StoredEvent list) (isIt: DecisionEvent -> bool) =
    List.take ((events |> List.findIndexBack (fun e -> isIt e.Event)) + 1) events

[<Tests>]
let tests =
    testList
        "Export"
        [
            test "an open decision exports nothing" {
                Expect.isEmpty (exported (chain inRepo [])) "opened"
                Expect.isEmpty (exported (chain inRepo [ suggest; draft 1 ])) "suggested and drafted"

                // A person's why on a decision never settled: not settled history.
                Expect.isEmpty (exported (chain inRepo [ by (person alice) (LedgerOp.SetWhy "Because.") ])) "why"
                Expect.isEmpty (exported []) "no events"
            }

            test "Opened..Settled exports that exact prefix, hashes and parents unchanged" {
                let events = chain inRepo [ suggest; draft 1; settle; draft 2 ]
                let prefix = exported events

                Expect.equal
                    prefix
                    (through events (function
                        | DecisionEvent.Settled _ -> true
                        | _ -> false))
                    "through the settlement"

                Expect.equal prefix.Length (events.Length - 1) "all but the last draft"

                Expect.isTrue
                    (match (List.last prefix).Event with
                     | DecisionEvent.Settled _ -> true
                     | _ -> false)
                    "ends settled"

                Expect.isTrue (prefix |> List.forall Hash.verify) "the hashes hold"

                Expect.equal
                    (prefix |> List.map _.Parents)
                    ([]
                     :: (prefix |> List.take (prefix.Length - 1) |> List.map (fun e -> [ e.Hash ])))
                    "a linear chain"
            }

            test "each trigger exports the next prefix" {
                let isWhy =
                    function
                    | DecisionEvent.WhySet _ -> true
                    | _ -> false

                let isReopened =
                    function
                    | DecisionEvent.Reopened _ -> true
                    | _ -> false

                let isDiscarded =
                    function
                    | DecisionEvent.Discarded _ -> true
                    | _ -> false

                let why =
                    chain inRepo [ settle; draft 1; by (person alice) (LedgerOp.SetWhy "Because."); draft 2 ]

                Expect.equal (exported why) (through why isWhy) "a person's why"

                let reopened =
                    chain inRepo [ settle; by (person alice) (LedgerOp.Reopen(Some "new data")); suggest ]

                Expect.equal (exported reopened) (through reopened isReopened) "reopened"

                let discarded =
                    chain
                        inRepo
                        [
                            settle
                            by (person alice) (LedgerOp.Reopen None)
                            by (person alice) LedgerOp.Discard
                        ]

                Expect.equal (exported discarded) discarded "discarded"

                let superseded =
                    chain
                        inRepo
                        [
                            settle
                            by (person alice) (LedgerOp.Supersede(DecisionId "d-0000000000000001"))
                        ]

                Expect.equal (exported superseded) superseded "superseded"

                // Discarded without ever being settled: nothing to share.
                Expect.isEmpty (exported (chain inRepo [ by (person alice) LedgerOp.Discard ])) "never settled"
                Expect.isFalse (List.isEmpty (through discarded isDiscarded)) "found"
            }

            test "a session decision exports nothing, and once promoted exports through the promotion" {
                let session = chain request [ suggest; settle; draft 1 ]
                Expect.isEmpty (exported session) "session"

                let promoted =
                    chain request [ suggest; settle; by (person alice) (LedgerOp.Promote repo); draft 1 ]

                Expect.equal
                    (exported promoted)
                    (through promoted (function
                        | DecisionEvent.Promoted _ -> true
                        | _ -> false))
                    "through the promotion"

                Expect.equal (exported promoted).Length (promoted.Length - 1) "all but the last draft"

                let promotedOpen = chain request [ by (person alice) (LedgerOp.Promote repo) ]
                Expect.isEmpty (exported promotedOpen) "promoted, never settled"
            }

            test "a path-shaped repository is refused, and an id that is not portable exports nothing" {
                let session = chain request [ settle ]
                let head = (List.last session).Hash
                let id = idOf request

                let promotedTo (repo: string) =
                    session
                    @ Hash.chain
                        (Some head)
                        id
                        alice.Value
                        (at 9)
                        [ DecisionEvent.Promoted(Scope.Repo { Repo = repo; Path = None }) ]

                for path in [ "/home/alice/repo"; @"C:\src\repo"; "~/repo" ] do
                    match Export.exportable (promotedTo path) with
                    | Ok events -> failtest $"{path}: exported {events.Length}"
                    | Error reason -> Expect.stringContains reason path "names the path"

                Expect.isEmpty (exported (promotedTo "r1")) "not portable"
                Expect.equal (exported (promotedTo repo.Repo)).Length (session.Length + 1) "portable"
            }

            test "events of two decisions are not one chain" {
                let a = chain inRepo [ settle ]
                let b = chain request [ settle ]
                Expect.isError (Export.exportable (a @ b)) "two decisions"
            }
        ]
