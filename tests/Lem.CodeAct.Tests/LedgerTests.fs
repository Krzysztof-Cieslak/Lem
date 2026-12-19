/// The decision ledger from cells (T301e: `lem.ledger`): each binding round-trips through a real ledger;
/// `ask` ends the turn waiting for the decision and a person's settlement arrives as the next turn's
/// input, once; a cell run again opens no second decision; there is no settle.
module Lem.CodeAct.Tests.LedgerTests

open System
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Sessions
open Lem.CodeAct
open Lem.CodeAct.Tests.Support
open Lem.Ledger
open Lem.Ledger.Host

let private person: Person =
    {
        User = UserId "user:alice"
        Via = "test"
        Key = None
    }

let private withLedger (name: string) (body: Fixture -> (unit -> LedgerService<HostEnv>) -> Task<unit>) : Task =
    task {
        let f, ledgerOf = createLedger name []
        use f = f

        let ledger () =
            match ledgerOf () with
            | Some service -> service
            | None -> failtest "the fixture has no ledger"

        do! (body f ledger).WaitAsync(TimeSpan.FromSeconds 120.0)
    }

let private withLedgerKinds
    (kinds: RequestKinds -> RequestKinds)
    (name: string)
    (selections: (string * Json) list)
    (body: Fixture -> (unit -> LedgerService<HostEnv>) -> Task<unit>)
    : Task =
    task {
        let f, ledgerOf = createLedgerWith kinds name selections
        use f = f

        let ledger () =
            match ledgerOf () with
            | Some service -> service
            | None -> failtest "the fixture has no ledger"

        do! (body f ledger).WaitAsync(TimeSpan.FromSeconds 120.0)
    }

let private withLedgerOn (name: string) (selections: (string * Json) list) body : Task =
    withLedgerKinds id name selections body

let private idOf (session: string) (key: string) : DecisionId =
    Hash.decisionId (Scope.Session session) (Key key)

let private opening (key: string) (response: string) =
    $"{{\"key\":\"{key}\",\"question\":\"Which database?\",\"response\":\"{response}\",\"options\":[{{\"key\":\"pg\",\"title\":\"Postgres\"}},{{\"key\":\"sqlite\",\"title\":\"SQLite\"}}]}}"

let private dbOpening = opening "db" "oneOf"

let private cacheOpening = opening "cache" "text"

let private stateOf (f: Fixture) (ledger: LedgerService<HostEnv>) (decision: DecisionId) : Task<DecisionRecord> =
    task {
        match! run f (LedgerService.get ledger decision) with
        | Ok { Decision = Some record } -> return record
        | other -> return failtest $"decision {decision}: {other}"
    }

let private openedEvents (ledger: LedgerService<HostEnv>) (f: Fixture) (decision: DecisionId) : Task<int> =
    task {
        let! events =
            run
                f
                (Lem.Machines.Host.EventLog.readAll ledger.Store.Log (LedgerMachine.stream ledger.Store.Id decision) 0L)

        return
            events
            |> List.filter (fun r ->
                match r.Event.Event with
                | DecisionEvent.Opened _ -> true
                | _ -> false)
            |> List.length
    }

let private anyCell: CellAwait =
    {
        Refusal = fun () -> None
        Await = fun _ -> true
    }

let private other: LedgerCaller =
    {
        Actor = Actor.Agent "other"
        By = Lem.Machines.Attribution.system "test"
        Key = None
    }

/// Opens and settles a decision directly (not from a cell), in `scope`, anchored to a code span whose
/// digest is `digest`.
let private seed
    (f: Fixture)
    (ledger: LedgerService<HostEnv>)
    (scope: Scope)
    (key: string)
    (question: string)
    (digest: string)
    : Task<DecisionId> =
    task {
        let request: OpenRequest =
            {
                Key = Key key
                Question = question
                Context = ""
                Response = Response.Text
                Scope = scope
                Anchors = [ Anchor.CodeSpan("src/db.fs", { Start = 1; End = 2 }, digest) ]
                Origin = Origin.Direct
                Options = []
                Criteria = []
            }

        match! run f (LedgerService.openDecision ledger other request) with
        | Error e -> return failtest $"open {key}: {e}"
        | Ok record ->
            match! run f (LedgerService.settle ledger person record.Id (Answer.Text "settled answer") None 0) with
            | Ok _ -> return record.Id
            | Error e -> return failtest $"settle {key}: {e}"
    }

[<Tests>]
let tests =
    testList
        "Ledger"
        [
            test "the ledger bindings are relevant, check, open, ask, suggest, addFinding and draftWhy: no settle" {
                let ledger = SessionLedger<HandsEnv>()
                Expect.isEmpty (LedgerBindings.all "s1" ledger anyCell) "no ledger, no bindings"

                ledger.Hands <- { LedgerHands.none with Enabled = true }

                let paths = LedgerBindings.all "s1" ledger anyCell |> List.map _.Decl.Path

                Expect.equal
                    paths
                    [
                        "ledger.relevant"
                        "ledger.check"
                        "ledger.spanDigest"
                        "ledger.open"
                        "ledger.ask"
                        "ledger.suggest"
                        "ledger.addFinding"
                        "ledger.draftWhy"
                    ]
                    "the kernel API"

                for path in paths do
                    for word in [ "settle"; "reopen"; "discard"; "supersede"; "promote" ] do
                        Expect.isFalse (path.Contains word) $"{path}: nothing only people do"
            }

            testTask "each binding round-trips through the ledger, and a cell run again opens no second decision" {
                do!
                    withLedger "ledger-bindings" (fun f ledger ->
                        task {
                            let id = idOf "s1" "db"

                            let cell =
                                String.concat
                                    "\n"
                                    [
                                        "// intent: record a decision for people"
                                        $"call o = ledger.open [{dbOpening}]"
                                        $"call again = ledger.open [{dbOpening}]"
                                        $"call s = ledger.suggest [\"{id}\", {{\"kind\":\"choose\",\"option\":\"pg\"}}, \"It scales.\"]"
                                        $"call a = ledger.addFinding [\"{id}\", {{\"id\":\"f1\",\"text\":\"SQLite has no server\",\"option\":\"sqlite\"}}]"
                                        "call r = ledger.relevant [{\"text\":\"database\"}]"
                                        "call c = ledger.check [{\"key\":\"db\"}]"
                                        "r"
                                    ]

                            f.Model.AddAll
                                [
                                    Say.cell cell
                                    // The same cell again: the same keys, so nothing changes.
                                    Say.cell cell
                                    Say.finish "Recorded"
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Record the database choice"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (TurnResult.Done("Recorded", [], None)) "done"

                            match receipts f "s1" with
                            | first :: second :: _ ->
                                Expect.isFalse first.IsError (text first)
                                Expect.stringContains (text first) id.Value "relevant finds it"
                                Expect.isFalse second.IsError (text second)
                            | other -> failtest $"receipts: {other}"

                            let! record = stateOf f (ledger ()) id
                            Expect.equal record.Status DecisionStatus.Open "open"
                            Expect.equal record.Scope (Scope.Session "s1") "in the session's scope"
                            Expect.equal record.Opening.Origin Origin.Direct "open delivers nothing"
                            Expect.equal record.Opening.By (Actor.Agent "s1") "by the session's agent"
                            Expect.equal (record.Options |> List.map _.Key.Value) [ "pg"; "sqlite" ] "its options"
                            Expect.equal record.Suggestions.Length 1 "one suggestion, though the cell ran twice"
                            Expect.equal record.Findings.Length 1 "one finding"
                            Expect.equal record.Findings.Head.Finding.By (Actor.Agent "s1") "by the agent"
                            let! opened = openedEvents (ledger ()) f id
                            Expect.equal opened 1 "one decision opened"

                            // Settled by a person: check finds it in the next turn.
                            match!
                                run f (LedgerService.settle (ledger ()) person id (Answer.Choose(Key "pg")) None 0)
                            with
                            | Ok _ -> ()
                            | Error e -> failtest $"settle: {e}"

                            f.Model.AddAll
                                [
                                    Say.cell "// intent: reuse\ncall c = ledger.check [{\"key\":\"db\"}]\nc"
                                    Say.finish "Checked"
                                ]

                            do! prompt f "s1" "p2" "Check it"
                            let! ending = ended f "s1" 2
                            Expect.equal (completed ending) (TurnResult.Done("Checked", [], None)) "done"

                            match receipts f "s1" |> List.rev with
                            | _ :: last :: _ ->
                                Expect.isFalse last.IsError (text last)
                                Expect.stringContains (text last) id.Value "check finds the settled decision"
                                Expect.stringContains (text last) "settled" "settled"
                            | other -> failtest $"receipts: {other}"
                        })
            }

            testTask
                "draftWhy round-trips: a cell run again drafts once, another text drafts the next generation, and the session replays" {
                do!
                    withLedger "ledger-draft-why" (fun f ledger ->
                        task {
                            let id = idOf "s1" "db"

                            let cell =
                                String.concat
                                    "\n"
                                    [
                                        "// intent: record the decision and why"
                                        $"call o = ledger.open [{dbOpening}]"
                                        $"call w = ledger.draftWhy [\"{id}\", \"Postgres scales past one writer.\"]"
                                        "w"
                                    ]

                            f.Model.AddAll
                                [
                                    Say.cell cell
                                    // The same cell again: the same draft, so nothing changes.
                                    Say.cell cell
                                    Say.cell
                                        $"// intent: a better why\ncall w = ledger.draftWhy [\"{id}\", \"Postgres: many writers.\"]\nw"
                                    Say.finish "Drafted"
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Record the database choice and why"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (TurnResult.Done("Drafted", [], None)) "done"

                            for receipt in receipts f "s1" do
                                Expect.isFalse receipt.IsError (text receipt)

                            let! record = stateOf f (ledger ()) id

                            Expect.equal
                                (record.Drafts |> List.map (fun d -> d.Generation, d.Text))
                                [ 1, "Postgres scales past one writer."; 2, "Postgres: many writers." ]
                                "two drafts, though the first cell ran twice"

                            Expect.equal
                                (Decision.why record |> Option.map (fun w -> w.Source, w.Generation))
                                (Some(WhySource.Draft, 2))
                                "the latest draft, unreviewed"

                            // A person adopts the first draft when settling.
                            match!
                                run f (LedgerService.settle (ledger ()) person id (Answer.Choose(Key "pg")) None 1)
                            with
                            | Ok _ -> ()
                            | Error e -> failtest $"settle: {e}"

                            let! settled = stateOf f (ledger ()) id

                            Expect.equal
                                (Decision.why settled |> Option.map (fun w -> w.Source, w.Generation))
                                (Some(WhySource.Adopted, 1))
                                "adopted"

                            do! expectReplays f "s1"
                        })
            }

            testTask "draftWhy in a cell run again adds no draft, whatever was drafted after it" {
                do!
                    withLedger "ledger-draft-why-again" (fun f ledger ->
                        task {
                            let id = idOf "s1" "db"

                            let cell =
                                String.concat
                                    "\n"
                                    [
                                        "// intent: two drafts"
                                        $"call o = ledger.open [{dbOpening}]"
                                        $"call x = ledger.draftWhy [\"{id}\", \"Postgres scales.\"]"
                                        $"call y = ledger.draftWhy [\"{id}\", \"Postgres has many writers.\"]"
                                        "y"
                                    ]

                            f.Model.AddAll [ Say.cell cell; Say.cell cell; Say.finish "Drafted" ]
                            do! start f "s1"
                            do! prompt f "s1" "p1" "Record why"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (TurnResult.Done("Drafted", [], None)) "done"

                            for receipt in receipts f "s1" do
                                Expect.isFalse receipt.IsError (text receipt)

                            let! record = stateOf f (ledger ()) id

                            Expect.equal
                                (record.Drafts |> List.map (fun d -> d.Generation, d.Text))
                                [ 1, "Postgres scales."; 2, "Postgres has many writers." ]
                                "two drafts, though the cell ran twice and its first draft was no longer the latest"

                            do! expectReplays f "s1"
                        })
            }

            testTask "relevant({stale: true}) finds written-stale decisions past the first 20 matches" {
                do!
                    withLedger "ledger-stale-many" (fun f ledger ->
                        task {
                            f.Write("src/db.fs", "let a = 1\nlet b = 2\n")
                            let digest = Anchors.spanDigest "let a = 1\nlet b = 2\n"
                            let anchor = Anchor.CodeSpan("src/db.fs", { Start = 1; End = 2 }, digest)
                            let service = ledger ()

                            let! ids =
                                [ 1..25 ]
                                |> List.map (fun n ->
                                    seed f service (Scope.Session "s1") $"many-{n}" "Which values?" digest)
                                |> Task.WhenAll

                            // Three are stale as written (the reactor lost their span); the file is as anchored.
                            let stale = ids |> Array.sort |> Array.take 3

                            for id in stale do
                                match!
                                    run f (LedgerService.loseAnchor service (Anchoring.caller $"lose/{id}") id anchor)
                                with
                                | Ok _ -> ()
                                | Error e -> failtest $"lose: {e}"

                            let files: WorkspaceFiles<HostEnv> = fun path -> Eff.ret (Ok(Some(f.Read path)))

                            let hands: LedgerHands<HostEnv> =
                                LedgerHands.ofService service (Some files) (fun () -> None) "s1" LedgerRepo.none

                            let caller: LedgerCaller =
                                {
                                    Actor = Actor.Agent "s1"
                                    By = Lem.Machines.Attribution.system "test"
                                    Key = None
                                }

                            let relevant (q: LedgerQuery) =
                                task {
                                    match! run f (hands.Call caller (LedgerCall.Relevant q)) with
                                    | Ok(LedgerReply.Decisions list) -> return list.Decisions
                                    | other -> return failtest $"relevant: {other}"
                                }

                            let! found =
                                relevant
                                    { LedgerQuery.all with
                                        Text = Some "values"
                                        Stale = Some true
                                    }

                            Expect.equal
                                (found |> List.map _.Id |> List.sort)
                                (List.ofArray stale)
                                "all three stale ones"

                            let! fresh =
                                relevant
                                    { LedgerQuery.all with
                                        Text = Some "values"
                                        Stale = Some false
                                    }

                            Expect.equal fresh.Length LedgerIndex.DefaultRelevant "the limit applies after the filter"
                            Expect.isFalse (fresh |> List.exists _.Stale) "none stale"

                            let! all =
                                relevant
                                    { LedgerQuery.all with
                                        Text = Some "values"
                                    }

                            Expect.equal all.Length LedgerIndex.DefaultRelevant "capped without a filter"
                        })
            }

            testTask
                "relevant and check report a span edited outside a turn as stale, and one moved as moved, writing nothing; the session replays" {
                do!
                    withLedger "ledger-lazy-anchors" (fun f ledger ->
                        task {
                            f.Write("src/db.fs", "let a = 1\nlet b = 2\nlet c = 3\n")
                            let digest = Anchors.spanDigest "let a = 1\nlet b = 2\n"
                            let! id = seed f (ledger ()) (Scope.Session "s1") "anchored" "Which values?" digest

                            let cell =
                                String.concat
                                    "\n"
                                    [
                                        "// intent: what was decided about these lines"
                                        $"call c = ledger.check [{{\"digest\":\"{digest}\"}}]"
                                        "call r = ledger.relevant [{\"paths\":[\"src/db.fs\"]}]"
                                        "c"
                                    ]

                            // Moved: a line inserted above, outside any turn.
                            f.Write("src/db.fs", "// header\nlet a = 1\nlet b = 2\nlet c = 3\n")
                            f.Model.AddAll [ Say.cell cell; Say.finish "Checked" ]
                            do! start f "s1"
                            do! prompt f "s1" "p1" "Check"
                            let! _ = ended f "s1" 1

                            match receipts f "s1" with
                            | first :: _ ->
                                Expect.isFalse first.IsError (text first)
                                Expect.stringContains (text first) id.Value "check finds it by its digest"
                                Expect.stringContains (text first) "\"checks\"" "its spans were checked"
                                Expect.isFalse ((text first).Contains "\"stale\": true") "moved is not stale"
                            | other -> failtest $"receipts: {other}"

                            // What the hands found: the span moved one line down.
                            let files: WorkspaceFiles<HostEnv> = fun path -> Eff.ret (Ok(Some(f.Read path)))

                            let freshness () =
                                task {
                                    let! record = stateOf f (ledger ()) id

                                    let! checks =
                                        run
                                            f
                                            (LedgerHands.checkSpans
                                                files
                                                (System.Collections.Generic.Dictionary())
                                                record)

                                    return checks |> List.map _.Freshness
                                }

                            let! moved = freshness ()
                            Expect.equal moved [ Freshness.Moved { Start = 2; End = 3 } ] "moved to lines 2-3"

                            // Edited inside the span, outside any turn: stale, and nothing is written.
                            f.Write("src/db.fs", "// header\nlet a = 10\nlet b = 2\nlet c = 3\n")
                            f.Model.AddAll [ Say.cell cell; Say.finish "Checked" ]
                            do! prompt f "s1" "p2" "Check again"
                            let! _ = ended f "s1" 2

                            match receipts f "s1" |> List.rev with
                            | _ :: last :: _ ->
                                Expect.isFalse last.IsError (text last)
                                Expect.stringContains (text last) "\"stale\": true" "stale"
                            | other -> failtest $"receipts: {other}"

                            let! edited = freshness ()
                            Expect.equal edited [ Freshness.Stale ] "the span is stale"

                            let! record = stateOf f (ledger ()) id
                            Expect.isEmpty record.Lost "the lazy check writes nothing"
                            Expect.equal record.Anchors record.Opening.Anchors "nor moves anything"

                            do! expectReplays f "s1"
                        })
            }

            testTask
                "draftWhy racing another session's draft gets ledger.draft-taken; a retry drafts the next generation" {
                do!
                    withLedger "ledger-draft-why-race" (fun f ledger ->
                        task {
                            let service = ledger ()

                            let! id =
                                seed
                                    f
                                    service
                                    (Scope.Session "s1")
                                    "race"
                                    "Why race?"
                                    ("sha256:" + String.replicate 64 "b")

                            let interleave = ref true

                            // Another session's agent drafts after the hands read the decision, before they send.
                            let read (decision: DecisionId) : Eff<HostEnv, Result<DecisionState, LedgerError>> =
                                eff {
                                    let! state = LedgerService.get service decision

                                    let! _ =
                                        if interleave.Value then
                                            interleave.Value <- false
                                            LedgerService.draftWhy service other decision 1 "Theirs."
                                        else
                                            EffResult.ok { Decision = decision; Events = [] }

                                    return state
                                }

                            let hands: LedgerHands<HostEnv> =
                                LedgerHands.ofServiceWith read service None (fun () -> None) "s1" LedgerRepo.none

                            let caller: LedgerCaller =
                                {
                                    Actor = Actor.Agent "s1"
                                    By = Lem.Machines.Attribution.system "codeact"
                                    Key = Some $"sessions/s1#1/ledger/draftWhy/{id}"
                                }

                            let! raced = run f (hands.Call caller (LedgerCall.DraftWhy(id, "Ours.")))

                            match raced with
                            | Error e -> Expect.equal e.Code "ledger.draft-taken" "the generation was taken meanwhile"
                            | Ok reply -> failtest $"drafted: {reply}"

                            let! retried = run f (hands.Call caller (LedgerCall.DraftWhy(id, "Ours.")))

                            match retried with
                            | Ok(LedgerReply.Decision record) ->
                                Expect.equal
                                    (record.Drafts |> List.map (fun d -> d.Generation, d.Text))
                                    [ 1, "Theirs."; 2, "Ours." ]
                                    "the retry drafts the next generation"
                            | other -> failtest $"retry: {other}"

                            // Their text again, from this session: no new draft.
                            let! again = run f (hands.Call caller (LedgerCall.DraftWhy(id, "Theirs.")))

                            match again with
                            | Ok(LedgerReply.Decision record) -> Expect.equal record.Drafts.Length 2 "no copy"
                            | other -> failtest $"again: {other}"
                        })
            }

            testTask "ask ends the turn waiting for the decision; the settlement arrives once as the next turn's input" {
                do!
                    withLedger "ledger-ask" (fun f ledger ->
                        task {
                            let id = idOf "s1" "db"
                            let request = DecisionRequest.id id
                            let ask = $"// intent: ask people\ncall d = ledger.ask [{dbOpening}]\nd"

                            f.Model.AddAll
                                [
                                    Say.cell ask
                                    // The next turn asks again (the cell run again): the decision is settled.
                                    Say.cell ask
                                    Say.finish "Using Postgres"
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Pick a database"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (TurnResult.NeedInput [ request ]) "waits for the decision"

                            let! record = stateOf f (ledger ()) id
                            Expect.equal record.Opening.Origin (Origin.Session("s1", Some "1")) "asked by turn 1"

                            match!
                                run f (LedgerService.settle (ledger ()) person id (Answer.Choose(Key "pg")) None 0)
                            with
                            | Ok _ -> ()
                            | Error e -> failtest $"settle: {e}"

                            let! ending = ended f "s1" 2
                            Expect.equal (completed ending) (TurnResult.Done("Using Postgres", [], None)) "done"

                            let events = events f "s1" |> List.map _.Event

                            let opened =
                                events
                                |> List.filter (fun e ->
                                    match e with
                                    | Event.RequestOpened r -> r.Request.Id = request
                                    | _ -> false)

                            let resolved =
                                events
                                |> List.choose (fun e ->
                                    match e with
                                    | Event.RequestResolved r when r.Request = request -> Some r
                                    | _ -> None)

                            Expect.equal opened.Length 1 "one request"
                            Expect.equal resolved.Length 1 "one answer"

                            let inputs =
                                events
                                |> List.tryPick (fun e ->
                                    match e with
                                    | Event.TurnStarted(2, inputs, _, _) -> Some inputs
                                    | _ -> None)

                            Expect.equal inputs (Some [ resolved.Head.Input.Value ]) "turn 2 starts with the answer"

                            match receipts f "s1" |> List.rev with
                            | _ :: again :: _ ->
                                Expect.isFalse again.IsError (text again)
                                Expect.stringContains (text again) "settled" "asked again: the settled decision"
                            | other -> failtest $"receipts: {other}"

                            let! opened = openedEvents (ledger ()) f id
                            Expect.equal opened 1 "one decision"

                            Expect.equal
                                (LedgerService.query (ledger ()) LedgerQuery.all).Decisions.Length
                                1
                                "one in all"
                        })
            }
            testTask "a text-only reply's question opens one Text decision and the turn ends waiting for it (T301g)" {
                do!
                    withLedgerOn "ledger-question" [ "codeact.policy.textOnly", Json.String "ask" ] (fun f ledger ->
                        task {
                            f.Model.AddAll [ Say.text "Deploy to staging or production?"; Say.finish "Deployed" ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "deploy it"
                            let! ending = ended f "s1" 1

                            let request =
                                match completed ending with
                                | TurnResult.NeedInput [ request ] when request.StartsWith "decision/" -> request
                                | other -> failtest $"not a decision: {other}"

                            let decisions = (LedgerService.query (ledger ()) LedgerQuery.all).Decisions
                            Expect.equal decisions.Length 1 "one decision"
                            let id = decisions.Head.Id
                            Expect.equal request (DecisionRequest.id id) "its request"
                            let! record = stateOf f (ledger ()) id
                            Expect.equal record.Opening.Response Response.Text "answered with text"
                            Expect.equal record.Opening.Scope (Scope.Session "s1") "the session's"
                            Expect.equal record.Opening.Origin (Origin.Session("s1", Some "1")) "asked by turn 1"
                            Expect.stringStarts record.Opening.Key.Value "question/1/" "keyed by turn and step"

                            Expect.equal
                                record.Opening.Context
                                "Deploy to staging or production?"
                                "the question in full"

                            Expect.equal
                                (DecisionRequest.reasonOf record.Opening.Anchors)
                                (Some "reply")
                                "an agent's question, from a reply"

                            let! s = state f "s1"

                            match s.Requests |> List.tryFind (fun r -> r.Request.Id = request) with
                            | Some r -> Expect.equal r.Request.Kind DecisionRequest.KindId "a ledger.decision request"
                            | None -> failtest "the request is not open"

                            // A restart (the host's recovery asks again) opens no second decision or request.
                            do! restart f
                            let! _ = state f "s1"
                            let! opened = openedEvents (ledger ()) f id
                            Expect.equal opened 1 "one decision after a restart"

                            // The turn's ask run again (as a turn the host stopped before its end runs again):
                            // the same caller key and opening give the same decision, and no second request.
                            let started =
                                events f "s1"
                                |> List.pick (fun r ->
                                    match r.Event with
                                    | Event.TurnStarted(1, _, _, _) -> Some r.Seq
                                    | _ -> None)

                            let start: TurnStart =
                                {
                                    Session = "s1"
                                    Turn = 1
                                    Profile = "default"
                                    Inputs = []
                                    Seq = started
                                }

                            let step = int (record.Opening.Key.Value.Split('/')[2])

                            let opening =
                                Questions.decision
                                    "s1"
                                    1
                                    step
                                    {
                                        Question = "Deploy to staging or production?"
                                        Reason = "reply"
                                    }

                            let hands: LedgerHands<HostEnv> =
                                LedgerHands.ofService (ledger ()) None (fun () -> Some f.Host) "s1" LedgerRepo.none

                            match!
                                run
                                    f
                                    (hands.Call
                                        (LedgerBindings.caller start "ask" opening.Key.Value)
                                        (LedgerCall.Ask opening))
                            with
                            | Ok(LedgerReply.Decision again) -> Expect.equal again.Id id "the same decision"
                            | other -> failtest $"asked again: {other}"

                            let! opened = openedEvents (ledger ()) f id
                            Expect.equal opened 1 "one decision when the ask runs again"

                            Expect.equal
                                (events f "s1"
                                 |> List.filter (fun r ->
                                     match r.Event with
                                     | Event.RequestOpened o -> o.Request.Id = request
                                     | _ -> false)
                                 |> List.length)
                                1
                                "one request when the ask runs again"

                            match!
                                run
                                    f
                                    (LedgerService.settle
                                        (ledger ())
                                        person
                                        id
                                        (Answer.Text "staging")
                                        (Some "blue-green")
                                        0)
                            with
                            | Ok _ -> ()
                            | Error e -> failtest $"settle: {e}"

                            let! ending = ended f "s1" 2
                            Expect.equal (completed ending) (TurnResult.Done("Deployed", [], None)) "done"

                            let events = events f "s1" |> List.map _.Event

                            let count p = events |> List.filter p |> List.length

                            Expect.equal
                                (count (fun e ->
                                    match e with
                                    | Event.RequestOpened r -> r.Request.Id = request
                                    | _ -> false))
                                1
                                "one request"

                            Expect.equal
                                (count (fun e ->
                                    match e with
                                    | Event.RequestResolved r -> r.Request = request
                                    | _ -> false))
                                1
                                "one answer"

                            // The next turn reads the answer's text and the note, as an agent.question's.
                            let texts =
                                f.Model.Requests
                                |> List.last
                                |> fun r -> r.Messages
                                |> List.collect _.Parts
                                |> List.choose (fun part ->
                                    match part with
                                    | Lem.Models.Part.Text t -> Some t.Text
                                    | _ -> None)
                                |> String.concat "\n"

                            Expect.stringContains
                                texts
                                $"Request {request} was answered: \"staging\\n\\nNote: blue-green\""
                                "the answer's text"

                            Expect.isFalse (texts.Contains "\"settlement\"") "not the settlement's JSON"
                        })
            }

            testTask
                "a decision under a question's key that this turn did not ask leaves the question an agent.question" {
                do!
                    withLedgerOn
                        "ledger-question-taken"
                        [ "codeact.policy.textOnly", Json.String "ask" ]
                        (fun f ledger ->
                            task {
                                // Opened directly (no session asked), under every key the turn could use.
                                for step in 0..4 do
                                    let request =
                                        { Questions.decision
                                              "s1"
                                              1
                                              step
                                              {
                                                  Question = "Which one?"
                                                  Reason = "reply"
                                              } with
                                            Origin = Origin.Direct
                                        }

                                    match! run f (LedgerService.openDecision (ledger ()) other request) with
                                    | Ok _ -> ()
                                    | Error e -> failtest $"seed: {e}"

                                f.Model.AddAll [ Say.text "Which one?" ]
                                do! start f "s1"
                                do! prompt f "s1" "p1" "pick"
                                let! ending = ended f "s1" 1

                                match completed ending with
                                | TurnResult.NeedInput [ id ] ->
                                    let! s = state f "s1"
                                    let r = s.Requests |> List.find (fun r -> r.Request.Id = id)

                                    Expect.equal
                                        r.Request.Kind
                                        Questions.KindId
                                        "an agent.question, not a request never opened"
                                | other -> failtest $"{other}"
                            })
            }

            testTask
                "a reply's question whose request cannot open now (the session stopped) ends on its decision, never an agent.question; the host opens the request once and its settlement starts the next turn (T301j)" {
                do!
                    withLedgerOn
                        "ledger-question-pending"
                        [ "codeact.policy.textOnly", Json.String "ask" ]
                        (fun f ledger ->
                            task {
                                // The hands ask through a host process that stopped: `Delivery.askOpen` gets
                                // `Stopped`. The running process's ledger still asks (its `Ask` intent).
                                let stale = f.Host
                                do! restart f
                                f.AskThrough.Value <- fun _ -> Some stale

                                f.Model.AddAll [ Say.text "Deploy to staging or production?"; Say.finish "Deployed" ]
                                do! start f "s1"
                                do! prompt f "s1" "p1" "deploy it"
                                let! ending = ended f "s1" 1

                                let request =
                                    match completed ending with
                                    | TurnResult.NeedInput [ request ] when request.StartsWith "decision/" -> request
                                    | other -> failtest $"not a decision: {other}"

                                let decisions = (LedgerService.query (ledger ()) LedgerQuery.all).Decisions
                                Expect.equal decisions.Length 1 "one decision"
                                let id = decisions.Head.Id
                                Expect.equal request (DecisionRequest.id id) "its request"

                                let openedRequests () =
                                    events f "s1"
                                    |> List.choose (fun r ->
                                        match r.Event with
                                        | Event.RequestOpened o -> Some o.Request
                                        | _ -> None)

                                do!
                                    until "the ledger opens the request" (fun () ->
                                        openedRequests () |> List.exists (fun r -> r.Id = request))

                                match!
                                    run f (LedgerService.settle (ledger ()) person id (Answer.Text "staging") None 0)
                                with
                                | Ok _ -> ()
                                | Error e -> failtest $"settle: {e}"

                                let! ending = ended f "s1" 2
                                Expect.equal (completed ending) (TurnResult.Done("Deployed", [], None)) "done"

                                // A restart (the host's recovery) asks nothing again.
                                do! restart f
                                let! s = state f "s1"
                                Expect.equal s.Turns 2 "no other turn"

                                Expect.equal
                                    (openedRequests () |> List.map (fun r -> r.Id, r.Kind))
                                    [ request, DecisionRequest.KindId ]
                                    "one request: the decision's, no agent.question"

                                let! opened = openedEvents (ledger ()) f id
                                Expect.equal opened 1 "one decision"

                                Expect.equal
                                    (events f "s1"
                                     |> List.filter (fun r ->
                                         match r.Event with
                                         | Event.RequestResolved resolved -> resolved.Request = request
                                         | _ -> false)
                                     |> List.length)
                                    1
                                    "answered once"
                            })
            }

            testTask
                "a reply's question whose request the session refuses (a deterministic refusal) falls back to an agent.question: one request in all, also after a restart (T301j)" {
                // The sessions know no `ledger.decision` kind: they refuse its requests (`session.unknown-kind`),
                // from the hands, the ledger's `Ask` intent and `Delivery.recover` alike.
                do!
                    withLedgerKinds
                        (fun _ -> Questions.kinds)
                        "ledger-question-rejected"
                        [ "codeact.policy.textOnly", Json.String "ask" ]
                        (fun f ledger ->
                            task {
                                f.Model.AddAll [ Say.text "Deploy to staging or production?" ]
                                do! start f "s1"
                                do! prompt f "s1" "p1" "deploy it"
                                let! ending = ended f "s1" 1

                                let id =
                                    match completed ending with
                                    | TurnResult.NeedInput [ id ] -> id
                                    | other -> failtest $"{other}"

                                let openedRequests () =
                                    events f "s1"
                                    |> List.choose (fun r ->
                                        match r.Event with
                                        | Event.RequestOpened o -> Some(o.Request.Id, o.Request.Kind)
                                        | _ -> None)

                                Expect.equal (openedRequests ()) [ id, Questions.KindId ] "only an agent.question"

                                let decisions = (LedgerService.query (ledger ()) LedgerQuery.all).Decisions
                                Expect.equal decisions.Length 1 "the decision opened"

                                // The host's recovery is refused too: still one request.
                                do! restart f
                                let! _ = state f "s1"
                                Expect.equal (openedRequests ()) [ id, Questions.KindId ] "one request after a restart"
                            })
            }

            testTask "a reply's question whose decision does not open falls back to an agent.question (T301j)" {
                do!
                    withLedgerOn
                        "ledger-question-refused"
                        [ "codeact.policy.textOnly", Json.String "ask" ]
                        (fun f ledger ->
                            task {
                                // Every key the turn could use holds another question: the open is refused
                                // (`questionFrozen`), so nothing opened and nothing will ask.
                                for step in 0..4 do
                                    let request =
                                        { Questions.decision
                                              "s1"
                                              1
                                              step
                                              {
                                                  Question = "Another question?"
                                                  Reason = "reply"
                                              } with
                                            Origin = Origin.Direct
                                        }

                                    match! run f (LedgerService.openDecision (ledger ()) other request) with
                                    | Ok _ -> ()
                                    | Error e -> failtest $"seed: {e}"

                                f.Model.AddAll [ Say.text "Which one?" ]
                                do! start f "s1"
                                do! prompt f "s1" "p1" "pick"
                                let! ending = ended f "s1" 1

                                match completed ending with
                                | TurnResult.NeedInput [ id ] ->
                                    let! s = state f "s1"

                                    Expect.equal
                                        (s.Requests |> List.map (fun r -> r.Request.Id, r.Request.Kind))
                                        [ id, Questions.KindId ]
                                        "only an agent.question"
                                | other -> failtest $"{other}"
                            })
            }

            testTask
                "ledger.ask whose request cannot open now fails askPending, and the turn still ends waiting for the decision (T301j)" {
                do!
                    withLedger "ledger-ask-pending" (fun f ledger ->
                        task {
                            let stale = f.Host
                            do! restart f
                            f.AskThrough.Value <- fun _ -> Some stale

                            let id = idOf "s1" "db"
                            let request = DecisionRequest.id id

                            f.Model.AddAll [ Say.cell $"// intent: ask people\ncall d = ledger.ask [{dbOpening}]\nd" ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Pick a database"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (TurnResult.NeedInput [ request ]) "waits for the decision"

                            match receipts f "s1" with
                            | [ receipt ] ->
                                Expect.isTrue receipt.IsError (text receipt)
                                Expect.stringContains (text receipt) "askPending" "the code"
                                Expect.stringContains (text receipt) "do not ask again" "what to do"
                            | other -> failtest $"receipts: {other}"

                            do!
                                until "the ledger opens the request" (fun () ->
                                    events f "s1"
                                    |> List.exists (fun r ->
                                        match r.Event with
                                        | Event.RequestOpened o -> o.Request.Id = request
                                        | _ -> false))

                            let! opened = openedEvents (ledger ()) f id
                            Expect.equal opened 1 "one decision"
                        })
            }

            testTask "cells may not open or ask under the agent's questions' keys" {
                do!
                    withLedger "ledger-reserved" (fun f _ ->
                        task {
                            let openIt = opening "question/1/2" "text"

                            f.Model.AddAll
                                [
                                    Say.cell $"// intent: open\ncall o = ledger.open [{openIt}]\no"
                                    Say.cell $"// intent: ask\ncall d = ledger.ask [{openIt}]\nd"
                                    Say.finish "Tried"
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Try the reserved key"
                            let! _ = ended f "s1" 1

                            match receipts f "s1" with
                            | first :: second :: _ ->
                                for receipt in [ first; second ] do
                                    Expect.isTrue receipt.IsError (text receipt)
                                    Expect.stringContains (text receipt) "reservedKey" "refused"
                            | other -> failtest $"receipts: {other}"
                        })
            }

            testTask "with codeact.questions = request, or without a ledger, the question is an agent.question" {
                let check (f: Fixture) =
                    task {
                        f.Model.AddAll [ Say.text "Which one?" ]
                        do! start f "s1"
                        do! prompt f "s1" "p1" "pick"
                        let! ending = ended f "s1" 1

                        match completed ending with
                        | TurnResult.NeedInput [ id ] ->
                            let! s = state f "s1"
                            let r = s.Requests |> List.find (fun r -> r.Request.Id = id)
                            Expect.equal r.Request.Kind Questions.KindId "an agent.question"
                        | other -> failtest $"{other}"
                    }

                do!
                    withLedgerOn
                        "ledger-question-request"
                        [
                            "codeact.policy.textOnly", Json.String "ask"
                            "codeact.questions", Json.String "request"
                        ]
                        (fun f _ -> check f)

                do! within "question-no-ledger" [ "codeact.policy.textOnly", Json.String "ask" ] check ()
            }

            test "the ledger group's declarations and the prompt's section of them (golden)" {
                let ledger = SessionLedger<HandsEnv>()

                ledger.Hands <- { LedgerHands.none with Enabled = true }

                let surface =
                    Lem.Interpreters.Bridge.create (
                        Lem.Interpreters.Finishing.create Lem.Sessions.Codecs.turnResult [] (fun _ -> Eff.unit)
                    )
                    |> Lem.Interpreters.Bridge.add LedgerBindings.groups (LedgerBindings.all "s1" ledger anyCell)
                    |> Lem.Interpreters.Bridge.surface

                Golden.expect "ledger.d.ts" (Lem.Ext.InterpreterBunTs.BunTs.declarations surface)
                Golden.expect "ledger-prompt.md" (Lem.Ext.InterpreterBunTs.BunTs.bindings surface).Declarations
            }

            test "ask is refused outside a running cell" {
                let kernel = SessionKernel<HandsEnv>("s1")
                Expect.equal (kernel.AskRefusal() |> Option.map fst) (Some "notInCell") "no cell runs"
                Expect.isFalse (kernel.Await "decision/d-1") "nothing to end"
            }

            testTask "a cell sees and touches only its session's decisions and its repository's" {
                do!
                    withLedger "ledger-scopes" (fun f ledger ->
                        task {
                            let digest = "sha256:" + String('a', 64)

                            let! theirs =
                                seed f (ledger ()) (Scope.Session "s2") "db" "Secret database question" digest

                            let! ours =
                                seed
                                    f
                                    (ledger ())
                                    (Scope.Repo { Repo = "repo-a"; Path = None })
                                    "db"
                                    "Repo A database choice"
                                    digest

                            let! elsewhere =
                                seed
                                    f
                                    (ledger ())
                                    (Scope.Repo { Repo = "repo-b"; Path = Some "src" })
                                    "db"
                                    "Repo B database choice"
                                    digest

                            f.Model.AddAll
                                [
                                    Say.cell
                                        $"// intent: suggest on another session's decision\ncall s = ledger.suggest [\"{theirs}\", {{\"kind\":\"text\",\"text\":\"x\"}}, \"why\"]\ns"
                                    Say.cell
                                        $"// intent: add a finding to it\ncall a = ledger.addFinding [\"{theirs}\", {{\"id\":\"f1\",\"text\":\"t\"}}]\na"
                                    Say.cell
                                        "// intent: look\ncall r = ledger.relevant [{\"text\":\"database\",\"paths\":[\"src/db.fs\"]}]\nr"
                                    Say.cell
                                        $"// intent: reuse\ncall c = ledger.check [{{\"digest\":\"{digest}\"}}]\nc"
                                    Say.finish "Looked"
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Look around"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (TurnResult.Done("Looked", [], None)) "done"

                            match receipts f "s1" with
                            | suggested :: added :: relevant :: checkedBy :: _ ->
                                for refused in [ suggested; added ] do
                                    Expect.isTrue refused.IsError (text refused)
                                    Expect.stringContains (text refused) "unknownDecision" "refused as unknown"
                                    Expect.isFalse ((text refused).Contains "Secret") "nothing of it shown"

                                for listed in [ relevant; checkedBy ] do
                                    Expect.isFalse listed.IsError (text listed)
                                    Expect.stringContains (text listed) ours.Value "the repository's decision"
                                    Expect.isFalse ((text listed).Contains theirs.Value) "not another session's"
                                    Expect.isFalse ((text listed).Contains elsewhere.Value) "not another repository's"
                            | other -> failtest $"receipts: {other}"

                            let! record = stateOf f (ledger ()) theirs
                            Expect.isEmpty record.Suggestions "no suggestion reached it"
                            Expect.isEmpty record.Findings "no finding reached it"
                        })
            }

            testTask "ask on a decision opened with open is refused (notAsked), and ask after finish opens nothing" {
                do!
                    withLedger "ledger-not-asked" (fun f ledger ->
                        task {
                            f.Model.AddAll
                                [
                                    Say.cell $"// intent: open\ncall o = ledger.open [{dbOpening}]\no"
                                    Say.cell $"// intent: then ask\ncall d = ledger.ask [{dbOpening}]\nd"
                                    Say.cell (
                                        "// intent: finish, then ask\nfinish {\"kind\":\"done\",\"summary\":\"Done first\"}\n"
                                        + $"call d = ledger.ask [{cacheOpening}]\nd"
                                    )
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Decide"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (TurnResult.Done("Done first", [], None)) "finish stands"

                            match receipts f "s1" with
                            | _ :: asked :: late :: _ ->
                                Expect.isTrue asked.IsError (text asked)
                                Expect.stringContains (text asked) "notAsked" "opened without asking"
                                Expect.isTrue late.IsError (text late)
                                Expect.stringContains (text late) "finished" "ask after finish is refused"
                            | other -> failtest $"receipts: {other}"

                            let requests =
                                events f "s1"
                                |> List.filter (fun r ->
                                    match r.Event with
                                    | Event.RequestOpened _ -> true
                                    | _ -> false)

                            Expect.isEmpty requests "no request opened"

                            match! run f (LedgerService.get (ledger ()) (idOf "s1" "cache")) with
                            | Error(LedgerError.UnknownDecision _) -> ()
                            | other -> failtest $"the late ask opened a decision: {other}"
                        })
            }
        ]
