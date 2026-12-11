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

let private idOf (session: string) (key: string) : DecisionId =
    Hash.decisionId (Scope.Session session) (Key key)

let private opening (key: string) (response: string) =
    $"{{\"key\":\"{key}\",\"question\":\"Which database?\",\"response\":\"{response}\",\"options\":[{{\"key\":\"pg\",\"title\":\"Postgres\"}},{{\"key\":\"sqlite\",\"title\":\"SQLite\"}}]}}"

let private dbOpening = opening "db" "oneOf"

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

[<Tests>]
let tests =
    testList
        "Ledger"
        [
            test "the ledger bindings are relevant, check, open, ask, suggest and addFinding: no settle" {
                let ledger = SessionLedger<HandsEnv>()
                Expect.isEmpty (LedgerBindings.all "s1" ledger (fun _ -> true)) "no ledger, no bindings"

                ledger.Hands <- { LedgerHands.none with Enabled = true }

                let paths = LedgerBindings.all "s1" ledger (fun _ -> true) |> List.map _.Decl.Path

                Expect.equal
                    paths
                    [
                        "ledger.relevant"
                        "ledger.check"
                        "ledger.open"
                        "ledger.ask"
                        "ledger.suggest"
                        "ledger.addFinding"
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
        ]
