/// The decision machine: its lifecycle, who may do what, idempotent opening and appending, frozen
/// questions, and what it asks the host to deliver.
module Lem.Ledger.Tests.DecisionTests

open Expecto
open Lem.Ledger
open Lem.Ledger.Tests.Support

let private id = idOf request

let private openState () =
    snd (decideOk Decision.initial (command agent id (at 1) (LedgerOp.Open request)))

let private settle (user: UserId) (answer: Answer) =
    command (person user) id (at 5) (LedgerOp.Settle(answer, Some "ok", 0))

let private settledState () =
    through (openState ()) [ settle alice (Answer.Choose(Key "a")) ]

let private decision (state: DecisionState) =
    match state.Decision with
    | Some decision -> decision
    | None -> failtest "not opened"

let private stream = Decision.streamName "local" id

[<Tests>]
let tests =
    testList
        "Decision"
        [
            test "opening records the question, then its options and criteria" {
                let events, state =
                    decideOk Decision.initial (command agent id (at 1) (LedgerOp.Open request))

                match events with
                | [ DecisionEvent.Opened opening
                    DecisionEvent.OptionAppended a
                    DecisionEvent.OptionAppended b
                    DecisionEvent.CriterionAppended c ] ->
                    Expect.equal opening.Question request.Question "question"
                    Expect.equal opening.By agent "by the agent"
                    Expect.equal [ a; b ] [ optionA; optionB ] "options"
                    Expect.equal c latency "criterion"
                | other -> failtest (string other)

                let d = decision state
                Expect.equal d.Id id "id from scope and key"
                Expect.equal d.Status DecisionStatus.Open "open"
                Expect.equal state.Seq 4L "four events"
                Expect.isSome state.Head "a head"
            }

            test "the lifecycle: suggest, find, settle, why, promote, reopen, settle again, supersede" {
                let finding =
                    {
                        Id = FindingId "f1"
                        Text = "Backoff halves failed charges."
                        Evidence = [ { Label = "bench"; Text = "50% fewer" } ]
                        Option = Some(Key "a")
                        Criterion = Some(Key "latency")
                        By = agent
                    }

                let state =
                    through
                        (openState ())
                        [
                            command agent id (at 2) (LedgerOp.Suggest(Answer.Choose(Key "a"), "fewer failures"))
                            command agent id (at 3) (LedgerOp.AddFinding finding)
                            command
                                (person alice)
                                id
                                (at 4)
                                (LedgerOp.SettleFinding(FindingId "f1", FindingStatus.Confirmed))
                            settle alice (Answer.Choose(Key "a"))
                        ]

                let d = decision state
                Expect.equal d.Status DecisionStatus.Settled "settled"
                Expect.equal (d.Settlement |> Option.map _.By) (Some alice) "by alice"
                Expect.equal d.Suggestions.Length 1 "a suggestion"
                Expect.equal (d.Findings |> List.map _.Status) [ FindingStatus.Confirmed ] "finding confirmed"
                Expect.equal d.SettledSeq (Some state.Seq) "settled at the last event"

                let state =
                    through
                        state
                        [
                            command (person alice) id (at 6) (LedgerOp.SetWhy "Backoff wins on cost.")
                            command
                                (person alice)
                                id
                                (at 7)
                                (LedgerOp.Promote
                                    {
                                        Repo = "r1"
                                        Path = Some "src/billing"
                                    })
                            command (person bob) id (at 8) (LedgerOp.Reopen(Some "new numbers"))
                        ]

                let d = decision state
                Expect.equal d.Status DecisionStatus.Open "reopened"
                Expect.isNone d.Settlement "no settlement in force"

                Expect.equal
                    d.Scope
                    (Scope.Repo
                        {
                            Repo = "r1"
                            Path = Some "src/billing"
                        })
                    "promoted"

                Expect.equal d.Id id "the id is kept across promotion"
                Expect.equal (d.Why |> Option.map _.Text) (Some "Backoff wins on cost.") "why"

                let state =
                    through
                        state
                        [
                            settle bob (Answer.Choose(Key "b"))
                            command (person alice) id (at 9) (LedgerOp.Supersede(DecisionId "d-00000000000000ff"))
                        ]

                let d = decision state
                Expect.equal d.Status DecisionStatus.Superseded "superseded"
                Expect.equal d.SupersededBy (Some(DecisionId "d-00000000000000ff")) "by"

                Expect.equal
                    (decideError state (settle alice (Answer.Choose(Key "a"))))
                    (LedgerError.WrongStatus(id, DecisionStatus.Superseded))
                    "superseded is final"
            }

            test "discarding ends a decision" {
                let state =
                    through (openState ()) [ command (person alice) id (at 2) LedgerOp.Discard ]

                Expect.equal (decision state).Status DecisionStatus.Discarded "discarded"

                Expect.equal
                    (decideError state (command (person alice) id (at 3) LedgerOp.Discard))
                    (LedgerError.WrongStatus(id, DecisionStatus.Discarded))
                    "once"

                Expect.equal
                    (decideError state (command agent id (at 3) (LedgerOp.AppendOption { optionA with Key = Key "c" })))
                    (LedgerError.WrongStatus(id, DecisionStatus.Discarded))
                    "no more options"
            }

            test "agents may not settle, reopen, discard, supersede, promote or write why" {
                let opened = openState ()
                let settled = settledState ()

                let refused state op =
                    decideError state (command agent id (at 9) op)

                for state, op in
                    [
                        opened, LedgerOp.Settle(Answer.Choose(Key "a"), None, 0)
                        settled, LedgerOp.Reopen None
                        opened, LedgerOp.Discard
                        opened, LedgerOp.Supersede(DecisionId "d-00000000000000ff")
                        opened, LedgerOp.Promote { Repo = "r1"; Path = None }
                        settled, LedgerOp.SetWhy "because"
                    ] do
                    Expect.equal (refused state op) (LedgerError.NotAPerson "agent build") (string op)

                // A person's actor must be the sender.
                let forged =
                    { settle alice (Answer.Choose(Key "a")) with
                        By = bob.Value
                    }

                Expect.equal (decideError opened forged).Code "ledger.invalid" "forged"
            }

            test "a person is a user: principal, whatever the actor's tag" {
                let opened = openState ()

                for user in [ UserId "agent:x"; UserId "system"; UserId "device:device-pairing:k1" ] do
                    for op in
                        [
                            LedgerOp.Settle(Answer.Choose(Key "a"), None, 0)
                            LedgerOp.Discard
                            LedgerOp.Promote { Repo = "r1"; Path = None }
                            LedgerOp.SetWhy "because"
                        ] do
                        Expect.equal
                            (decideError opened (command (person user) id (at 9) op))
                            (LedgerError.NotAPerson user.Value)
                            (user.Value + ": " + string op)

                    Expect.isFalse (Decision.isPerson (person user)) user.Value

                Expect.isTrue (Decision.isPerson (person alice)) "a user"
                Expect.isFalse (Decision.isPerson agent) "an agent"
            }

            test "only people confirm or refute findings; a finding is withdrawn by its author or a person" {
                let finding (n: string) (by: Actor) =
                    command
                        by
                        id
                        (at 2)
                        (LedgerOp.AddFinding
                            {
                                Id = FindingId n
                                Text = "Finding " + n
                                Evidence = []
                                Option = None
                                Criterion = None
                                By = by
                            })

                let state =
                    through (openState ()) [ finding "f1" agent; finding "f2" agent; finding "f3" (person bob) ]

                let settleFinding by n status =
                    command by id (at 3) (LedgerOp.SettleFinding(FindingId n, status))

                for status in [ FindingStatus.Confirmed; FindingStatus.Refuted ] do
                    Expect.equal
                        (decideError state (settleFinding agent "f1" status))
                        (LedgerError.NotAPerson "agent build")
                        ("the author agent may not mark its own finding " + string status)

                    let events, _ = decideOk state (settleFinding (person alice) "f1" status)

                    Expect.equal
                        events
                        [ DecisionEvent.FindingSettled(FindingId "f1", status) ]
                        ("a person " + string status)

                Expect.equal
                    (decideError state (settleFinding (Actor.Agent "review") "f1" FindingStatus.Withdrawn))
                    (LedgerError.NotAPerson "agent review")
                    "another agent may not withdraw it"

                Expect.equal
                    (decideError state (settleFinding agent "f3" FindingStatus.Withdrawn))
                    (LedgerError.NotAPerson "agent build")
                    "nor a person's"

                let withdrawn, _ = decideOk state (settleFinding agent "f1" FindingStatus.Withdrawn)

                Expect.equal withdrawn.Length 1 "its author withdraws it"

                let withdrawn, _ =
                    decideOk state (settleFinding (person alice) "f2" FindingStatus.Withdrawn)

                Expect.equal withdrawn.Length 1 "a person withdraws it"
            }

            test "agents open, suggest and add findings" {
                let state =
                    through
                        (openState ())
                        [
                            command agent id (at 2) (LedgerOp.Suggest(Answer.Choose(Key "b"), "simpler"))
                            command
                                agent
                                id
                                (at 3)
                                (LedgerOp.AddFinding
                                    {
                                        Id = FindingId "f1"
                                        Text = "Fail fast surfaces errors sooner."
                                        Evidence = []
                                        Option = Some(Key "b")
                                        Criterion = None
                                        By = agent
                                    })
                        ]

                Expect.equal (decision state).Status DecisionStatus.Open "still open"
                Expect.equal (decision state).Findings.Length 1 "a finding"
            }

            test "opening is idempotent per scope and key, and the question is frozen" {
                let state = openState ()

                let again, _ = decideOk state (command agent id (at 2) (LedgerOp.Open request))

                Expect.isEmpty again "the same opening changes nothing"

                let more, more' =
                    decideOk
                        state
                        (command
                            agent
                            id
                            (at 2)
                            (LedgerOp.Open
                                { request with
                                    Options =
                                        request.Options
                                        @ [
                                            { optionB with
                                                Key = Key "c"
                                                Title = "Queue"
                                            }
                                        ]
                                }))

                Expect.equal (more |> List.length) 1 "only the new option"
                Expect.equal ((decision more').Options |> List.map _.Key.Value) [ "a"; "b"; "c" ] "appended"

                Expect.equal
                    (decideError
                        state
                        (command
                            agent
                            id
                            (at 2)
                            (LedgerOp.Open
                                { request with
                                    Question = "Should billing retry?"
                                })))
                    (LedgerError.QuestionFrozen id)
                    "another question"

                Expect.equal
                    (decideError
                        state
                        (command
                            agent
                            id
                            (at 2)
                            (LedgerOp.Open
                                { request with
                                    Response = Response.Text
                                })))
                    (LedgerError.QuestionFrozen id)
                    "another response"

                Expect.equal
                    (decideError
                        Decision.initial
                        (command agent (DecisionId "d-0000000000000000") (at 1) (LedgerOp.Open request)))
                        .Code
                    "ledger.invalid"
                    "an id that is not the scope's and key's"

                Expect.notEqual
                    (Hash.decisionId (Scope.Session "s2") request.Key)
                    id
                    "another scope is another decision"
            }

            test "options and criteria are append-only and idempotent by key" {
                let state = openState ()

                let same, _ =
                    decideOk state (command agent id (at 2) (LedgerOp.AppendOption optionA))

                Expect.isEmpty same "the same option again"

                Expect.equal
                    (decideError
                        state
                        (command agent id (at 2) (LedgerOp.AppendOption { optionA with Title = "Other" })))
                    (LedgerError.KeyTaken(Key "a"))
                    "another option with the key"

                Expect.equal
                    (decideError state (command agent id (at 2) (LedgerOp.AppendCriterion { latency with Body = None })))
                    (LedgerError.KeyTaken(Key "latency"))
                    "another criterion with the key"

                let added, _ =
                    decideOk
                        state
                        (command
                            agent
                            id
                            (at 2)
                            (LedgerOp.AppendCriterion
                                {
                                    Key = Key "cost"
                                    Title = "Cost"
                                    Body = None
                                }))

                Expect.equal added.Length 1 "a new criterion"
            }

            test "settling needs an open decision and an answer that fits" {
                let state = openState ()

                Expect.equal
                    (decideError state (settle alice (Answer.Choose(Key "z"))))
                    (LedgerError.UnknownOption(Key "z"))
                    "an unknown option"

                Expect.equal
                    (decideError state (settle alice (Answer.Text "whatever"))).Code
                    "ledger.invalid-answer"
                    "another kind of answer"

                let settled = settledState ()

                Expect.equal
                    (decideError settled (settle bob (Answer.Choose(Key "b"))))
                    (LedgerError.WrongStatus(id, DecisionStatus.Settled))
                    "settled already"

                Expect.equal
                    (decideError state (command (person alice) id (at 3) (LedgerOp.Reopen None)))
                    (LedgerError.WrongStatus(id, DecisionStatus.Open))
                    "reopening needs a settled decision"

                Expect.equal
                    (decideError Decision.initial (settle alice (Answer.Choose(Key "a"))))
                    (LedgerError.UnknownDecision id)
                    "not opened"
            }

            test "promotion goes only from a session to a repository" {
                let promoted =
                    through
                        (openState ())
                        [
                            command (person alice) id (at 2) (LedgerOp.Promote { Repo = "r1"; Path = None })
                        ]

                Expect.equal
                    (decideError
                        promoted
                        (command (person alice) id (at 3) (LedgerOp.Promote { Repo = "r2"; Path = None })))
                        .Code
                    "ledger.not-promotable"
                    "a repository decision already"

                Expect.equal
                    (decideError
                        (openState ())
                        (command (person alice) id (at 3) (LedgerOp.Promote { Repo = "r1"; Path = Some "../x" })))
                        .Code
                    "ledger.invalid"
                    "a path prefix inside the repository"
            }

            test "drafting why, anchors and conflicts are deferred" {
                let state = settledState ()

                for op in
                    [
                        LedgerOp.DraftWhy(1, "draft")
                        LedgerOp.Reanchor []
                        LedgerOp.LoseAnchor(Anchor.Topic "billing")
                        LedgerOp.ResolveConflict(EventHash("sha256:" + String.replicate 64 "0"), [])
                    ] do
                    Expect.equal
                        (decideError state (command (person alice) id (at 9) op)).Code
                        "ledger.deferred"
                        (string op)
            }

            test "a settlement is delivered to where the decision came from, and again on recovery" {
                match Decision.handle (openState ()) (settle alice (Answer.Choose(Key "a"))) with
                | Ok [ settled ] ->
                    let state = Decision.evolve (openState ()) settled
                    let intents = Decision.react stream state settled

                    Expect.equal
                        intents
                        [ LedgerIntent.Deliver(request.Origin, { Stream = stream; Seq = state.Seq }) ]
                        "deliver"

                    Expect.equal (Decision.recover stream state) intents "recovered"
                | other -> failtest (string other)

                let direct =
                    { request with
                        Origin = Origin.Direct
                        Key = Key "direct"
                    }

                let directId = idOf direct

                let state =
                    through
                        Decision.initial
                        [
                            command (person alice) directId (at 1) (LedgerOp.Open direct)
                            command (person alice) directId (at 2) (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                        ]

                Expect.isEmpty (Decision.recover (Decision.streamName "local" directId) state) "nothing to deliver"

                match Decision.handle (openState ()) (command agent id (at 2) LedgerOp.Discard) with
                | Error e -> Expect.equal e.Code "ledger.not-a-person" "the refusal's code"
                | Ok _ -> failtest "accepted"
            }

            test "an opening and a reopening ask where the decision came from; a discard or a supersession withdraws" {
                // Each command's events, evolved and reacted to one at a time, as the actor does.
                let intentsOf (state: DecisionState) (commands: LedgerCommand list) =
                    commands
                    |> List.fold
                        (fun (state: DecisionState, intents) command ->
                            match Decision.handle state command with
                            | Ok events ->
                                events
                                |> List.fold
                                    (fun (state, intents) stored ->
                                        let next = Decision.evolve state stored
                                        next, intents @ Decision.react stream next stored)
                                    (state, intents)
                            | Error e -> failtest (string e))
                        (state, [])

                let event seq : LedgerRef = { Stream = stream; Seq = seq }

                let state, intents =
                    intentsOf
                        Decision.initial
                        [
                            command agent id (at 1) (LedgerOp.Open request)
                            settle alice (Answer.Choose(Key "a"))
                            command (person bob) id (at 6) (LedgerOp.Reopen None)
                            command (person bob) id (at 7) LedgerOp.Discard
                        ]

                Expect.equal
                    intents
                    [
                        LedgerIntent.Ask(request.Origin, event 1L)
                        LedgerIntent.Deliver(request.Origin, event 5L)
                        LedgerIntent.Ask(request.Origin, event 6L)
                        LedgerIntent.Withdraw(request.Origin, event 7L, "discarded")
                    ]
                    "ask on opening (before its options), deliver, ask again on reopening, withdraw"

                Expect.isEmpty (Decision.recover stream state) "a discarded decision delivers nothing"

                let other = DecisionId "d-0000000000000000"

                let _, superseded =
                    intentsOf (openState ()) [ command (person bob) id (at 2) (LedgerOp.Supersede other) ]

                Expect.equal
                    superseded
                    [
                        LedgerIntent.Withdraw(request.Origin, event 5L, "superseded by " + other.Value)
                    ]
                    "withdrawn"

                let direct =
                    { request with
                        Origin = Origin.Direct
                        Key = Key "direct"
                    }

                let directId = idOf direct

                let _, none =
                    intentsOf
                        Decision.initial
                        [
                            command (person alice) directId (at 1) (LedgerOp.Open direct)
                            command (person alice) directId (at 2) LedgerOp.Discard
                        ]

                Expect.isEmpty none "nothing for a decision opened directly"
            }
        ]
