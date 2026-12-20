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

                for path in [ "/work/project"; @"C:\work\project"; "~/project"; "work/project" ] do
                    Expect.equal
                        (decideError
                            (openState ())
                            (command (person alice) id (at 3) (LedgerOp.Promote { Repo = path; Path = None })))
                            .Code
                        "ledger.invalid"
                        $"a repository id is never a path: {path}"
            }

            test "a repository's ids: portable ids, path-shaped old ones, and aliases" {
                Expect.isTrue (LedgerRepo.isPortable "r-0123456789abcdef") "r- and 16 hex digits"

                for other in [ "r1"; "r-0123456789ABCDEF"; "r-0123456789abcde"; "x-0123456789abcdef" ] do
                    Expect.isFalse (LedgerRepo.isPortable other) other

                Expect.isTrue (LedgerRepo.isPathShaped "/work/project") "absolute"
                Expect.isTrue (LedgerRepo.isPathShaped @"C:\work") "a drive"
                Expect.isFalse (LedgerRepo.isPathShaped "r-0123456789abcdef") "portable"
                Expect.isFalse (LedgerRepo.isPathShaped "r1") "a name"

                let repo: LedgerRepo =
                    {
                        Id = Some "r-0123456789abcdef"
                        Aliases = [ "/work/project" ]
                    }

                Expect.isTrue (LedgerRepo.matches repo "r-0123456789abcdef") "its id"
                Expect.isTrue (LedgerRepo.matches repo "/work/project") "its alias"
                Expect.isFalse (LedgerRepo.matches repo "/work/other") "another"
                Expect.isFalse (LedgerRepo.matches LedgerRepo.none "/work/project") "no repository"
            }

            test "drafts: generations go up by one, the same draft again changes nothing, another text is refused" {
                let state = openState ()

                let draft (actor: Actor) (generation: int) (text: string) =
                    command actor id (at 3) (LedgerOp.DraftWhy(generation, text))

                let events, state = decideOk state (draft agent 1 "Backoff wins on cost.")
                Expect.equal events [ DecisionEvent.WhyDrafted(1, "Backoff wins on cost.") ] "the first draft"
                Expect.equal (fst (decideOk state (draft agent 1 "Backoff wins on cost."))) [] "the same again"

                Expect.equal
                    (decideError state (draft agent 1 "Something else."))
                    (LedgerError.DraftTaken 1)
                    "another text for a taken generation"

                Expect.equal (decideError state (draft agent 1 "Something else.")).Code "ledger.draft-taken" "code"
                Expect.equal (decideError state (draft agent 3 "Skips one.")).Code "ledger.invalid" "a gap"
                Expect.equal (decideError state (draft agent 0 "Zero.")).Code "ledger.invalid" "generation 0"
                Expect.equal (decideError state (draft agent 2 " ")).Code "ledger.invalid" "empty"

                Expect.equal
                    (decideError state (draft agent 2 (String.replicate (Decision.MaxBody + 1) "x"))).Code
                    "ledger.invalid"
                    "bounded"

                // People draft too; a person's actor must be the sender, and a user.
                let events, state = decideOk state (draft (person alice) 2 "Cheaper retries.")
                Expect.equal events [ DecisionEvent.WhyDrafted(2, "Cheaper retries.") ] "a person's draft"

                Expect.equal
                    (decideError state (draft (person (UserId "agent:x")) 3 "Not a person.")).Code
                    "ledger.not-a-person"
                    "not a user"

                let d = decision state
                Expect.equal (Decision.generation d) 2 "generation 2"

                Expect.equal
                    (d.Drafts |> List.map (fun w -> w.Generation, w.Text, w.By))
                    [ 1, "Backoff wins on cost.", alice.Value; 2, "Cheaper retries.", alice.Value ]
                    "drafts with their senders"

                // Drafting goes on after settling; not once discarded.
                let settled = through state [ settle alice (Answer.Choose(Key "a")) ]

                Expect.equal
                    (fst (decideOk settled (draft agent 3 "After the fact.")))
                    [ DecisionEvent.WhyDrafted(3, "After the fact.") ]
                    "settled"

                let discarded = through state [ command (person alice) id (at 6) LedgerOp.Discard ]
                Expect.equal (decideError discarded (draft agent 3 "Too late.")).Code "ledger.wrong-status" "discarded"
            }

            test "a settlement adopts only a draft that exists when it settles, even read from old events" {
                // Version 1 stored a settlement naming draft 2 with no draft yet; decide refuses that now.
                let opened = openState ()

                let settled =
                    Hash.chain
                        opened.Head
                        id
                        alice.Value
                        (at 5)
                        [
                            DecisionEvent.Settled(
                                {
                                    Answer = Answer.Choose(Key "a")
                                    By = alice
                                    Note = None
                                },
                                2
                            )
                        ]
                    |> List.fold Decision.evolve opened

                Expect.equal (decision settled).AdoptedDraft None "no draft 2 to adopt"
                Expect.isSome (DecisionRequest.invite (decision settled)) "invited to draft"

                let drafted =
                    through
                        settled
                        [
                            command agent id (at 6) (LedgerOp.DraftWhy(1, "First."))
                            command agent id (at 7) (LedgerOp.DraftWhy(2, "Second."))
                        ]

                Expect.equal (decision drafted).AdoptedDraft None "still none"

                Expect.equal
                    (Decision.why (decision drafted) |> Option.map _.Source)
                    (Some WhySource.Draft)
                    "a later draft is never adopted"
            }

            test "a delivered settlement invites a draft only when no why was adopted or written" {
                let draftedState =
                    through (openState ()) [ command agent id (at 2) (LedgerOp.DraftWhy(1, "Cheaper.")) ]

                let settleWith (revision: int) =
                    command (person alice) id (at 5) (LedgerOp.Settle(Answer.Choose(Key "a"), None, revision))

                let plain = decision (through draftedState [ settleWith 0 ])
                Expect.isSome (DecisionRequest.invite plain) "nothing adopted: invited"
                Expect.stringContains (DecisionRequest.invite plain).Value "ledger.draftWhy" "names the binding"
                Expect.isNone (DecisionRequest.invite (decision (through draftedState [ settleWith 1 ]))) "adopted"

                let written =
                    through draftedState [ settleWith 0; command (person alice) id (at 6) (LedgerOp.SetWhy "Mine.") ]

                Expect.isNone (DecisionRequest.invite (decision written)) "a person's why"
            }

            test "agents draft why but never write it" {
                let state = settledState ()

                Expect.equal
                    (decideError state (command agent id (at 6) (LedgerOp.SetWhy "because")))
                    (LedgerError.NotAPerson "agent build")
                    "set why"

                Expect.isOk
                    (Decision.handle state (command agent id (at 6) (LedgerOp.DraftWhy(1, "because"))))
                    "draft why"
            }

            test "a settlement adopts a draft of at most the latest generation" {
                let state =
                    through (openState ()) [ command agent id (at 2) (LedgerOp.DraftWhy(1, "Cheaper.")) ]

                let settleWith (revision: int) =
                    command (person alice) id (at 5) (LedgerOp.Settle(Answer.Choose(Key "a"), None, revision))

                Expect.equal (decideError state (settleWith 2)).Code "ledger.invalid" "above the latest generation"
                Expect.equal (decideError (openState ()) (settleWith 1)).Code "ledger.invalid" "no draft yet"

                let events, adopted = decideOk state (settleWith 1)

                match events with
                | [ DecisionEvent.Settled(_, 1) ] -> ()
                | other -> failtest (string other)

                Expect.equal (decision adopted).AdoptedDraft (Some 1) "adopted"
                Expect.equal (decision (snd (decideOk state (settleWith 0)))).AdoptedDraft None "none adopted"
            }

            test "the effective why: a person's, else the adopted draft, else the latest; a reopening keeps the drafts" {
                let why (state: DecisionState) = Decision.why (decision state)
                let state = openState ()
                Expect.isNone (why state) "none yet"

                let state =
                    through
                        state
                        [
                            command agent id (at 2) (LedgerOp.DraftWhy(1, "First."))
                            command agent id (at 3) (LedgerOp.DraftWhy(2, "Second."))
                        ]

                Expect.equal
                    (why state)
                    (Some
                        {
                            Text = "Second."
                            Source = WhySource.Draft
                            Generation = 2
                        })
                    "the latest draft, unreviewed"

                let settled =
                    through
                        state
                        [
                            command (person alice) id (at 5) (LedgerOp.Settle(Answer.Choose(Key "a"), None, 1))
                        ]

                Expect.equal
                    (why settled)
                    (Some
                        {
                            Text = "First."
                            Source = WhySource.Adopted
                            Generation = 1
                        })
                    "the adopted draft"

                let later =
                    through settled [ command agent id (at 6) (LedgerOp.DraftWhy(3, "Third.")) ]

                Expect.equal
                    (why later |> Option.map _.Source)
                    (Some WhySource.Adopted)
                    "a later draft does not replace the adopted one"

                let written =
                    through later [ command (person bob) id (at 7) (LedgerOp.SetWhy "Bob's.") ]

                Expect.equal
                    (why written)
                    (Some
                        {
                            Text = "Bob's."
                            Source = WhySource.Person
                            Generation = 0
                        })
                    "a person's why wins"

                let reopened =
                    through later [ command (person bob) id (at 8) (LedgerOp.Reopen None) ]

                let d = decision reopened
                Expect.equal d.AdoptedDraft None "the adoption is cleared"
                Expect.equal (d.Drafts |> List.map _.Generation) [ 1; 2; 3 ] "the drafts are kept"

                Expect.equal
                    (why reopened)
                    (Some
                        {
                            Text = "Third."
                            Source = WhySource.Draft
                            Generation = 3
                        })
                    "the latest draft again"
            }

            test "only a conflicted decision is resolved" {
                let state = settledState ()

                let op =
                    LedgerOp.ResolveConflict(EventHash("sha256:" + String.replicate 64 "0"), [])

                Expect.equal
                    (decideError state (command (person alice) id (at 9) op)).Code
                    "ledger.wrong-status"
                    (string op)
            }

            test
                "code spans move and are lost: only the anchoring reactor and people, idempotently, and settled + lost is stale" {
                let span =
                    Anchor.CodeSpan("src/billing/retry.fs", { Start = 10; End = 12 }, "sha256:aa")

                let moved = Anchors.moveTo { Start = 14; End = 16 } span

                let anchored =
                    { request with
                        Key = Key "anchored"
                        Anchors = request.Anchors @ [ span ]
                    }

                let aid = idOf anchored
                let reactor = Actor.Agent Decision.Anchorer
                let cmd actor n op = command actor aid (at n) op

                let opened =
                    through
                        Decision.initial
                        [
                            cmd agent 1 (LedgerOp.Open anchored)
                            cmd (person alice) 2 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                        ]

                // An agent from a cell may not move or lose anchors (D11).
                Expect.equal
                    (decideError opened (cmd agent 3 (LedgerOp.Reanchor [ moved ]))).Code
                    "ledger.invalid"
                    "an agent cannot reanchor"

                Expect.equal
                    (decideError opened (cmd agent 3 (LedgerOp.LoseAnchor span))).Code
                    "ledger.invalid"
                    "an agent cannot lose an anchor"

                // Not even the reactor adds anchors or changes digests.
                for other in
                    [
                        Anchor.CodeSpan("src/billing/retry.fs", { Start = 14; End = 16 }, "sha256:bb")
                        Anchor.CodeSpan("src/other.fs", { Start = 10; End = 12 }, "sha256:aa")
                        Anchor.Topic "new"
                    ] do
                    Expect.equal
                        (decideError opened (cmd reactor 3 (LedgerOp.Reanchor [ other ]))).Code
                        "ledger.invalid"
                        (string other)

                let events, reanchored =
                    decideOk opened (cmd reactor 3 (LedgerOp.Reanchor [ moved ]))

                Expect.equal events [ DecisionEvent.Reanchored [ moved ] ] "reanchored"
                let d = decision reanchored
                Expect.equal d.Anchors (request.Anchors @ [ moved ]) "moved in place"
                Expect.equal d.Opening.Anchors anchored.Anchors "the opening is frozen"
                Expect.isFalse d.Stale "moved is not stale"

                let again, _ = decideOk reanchored (cmd reactor 4 (LedgerOp.Reanchor [ moved ]))
                Expect.equal again [] "reanchoring again changes nothing"

                Expect.equal
                    (decideError reanchored (cmd reactor 4 (LedgerOp.LoseAnchor span))).Code
                    "ledger.invalid"
                    "the old span is no current anchor"

                let lostEvents, lost =
                    decideOk reanchored (cmd reactor 5 (LedgerOp.LoseAnchor moved))

                Expect.equal lostEvents [ DecisionEvent.AnchorLost moved ] "lost"
                Expect.equal (decision lost).Lost [ moved ] "recorded"
                Expect.isTrue (decision lost).Stale "settled and lost: stale"

                let twice, _ = decideOk lost (cmd (person bob) 6 (LedgerOp.LoseAnchor moved))
                Expect.equal twice [] "losing again changes nothing"

                Expect.equal
                    (decideError lost (cmd reactor 6 (LedgerOp.Reanchor [ span ]))).Code
                    "ledger.invalid"
                    "a lost span is not moved"

                let reopened = through lost [ cmd (person alice) 7 (LedgerOp.Reopen None) ]
                Expect.equal (decision reopened).Lost [ moved ] "kept on reopen"
                Expect.isFalse (decision reopened).Stale "open is not stale"

                let promoted =
                    through lost [ cmd (person alice) 7 (LedgerOp.Promote { Repo = "r1"; Path = None }) ]

                Expect.isTrue (decision promoted).Stale "kept on promote"

                // Replayed from the stored events, the same state.
                let _, stored, _ =
                    run
                        Decision.initial
                        [
                            cmd agent 1 (LedgerOp.Open anchored)
                            cmd (person alice) 2 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                            cmd reactor 3 (LedgerOp.Reanchor [ moved ])
                            cmd reactor 5 (LedgerOp.LoseAnchor moved)
                        ]

                Expect.equal (Decision.replay stored).Decision lost.Decision "replayed"
            }

            test "a person clears staleness: restoring a lost span, or settling again, which drops the lost spans" {
                let span =
                    Anchor.CodeSpan("src/billing/retry.fs", { Start = 10; End = 12 }, "sha256:aa")

                let anchored =
                    { request with
                        Key = Key "stale"
                        Anchors = [ Anchor.Topic "billing"; span ]
                    }

                let aid = idOf anchored
                let reactor = Actor.Agent Decision.Anchorer
                let cmd actor n op = command actor aid (at n) op

                let stale =
                    through
                        Decision.initial
                        [
                            cmd agent 1 (LedgerOp.Open anchored)
                            cmd (person alice) 2 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                            cmd reactor 3 (LedgerOp.LoseAnchor span)
                        ]

                Expect.isTrue (decision stale).Stale "stale"

                // The reactor never restores a lost span.
                let none, _ = decideOk stale (cmd reactor 4 (LedgerOp.Reanchor [ span ]))
                Expect.isEmpty none "the reactor: nothing"

                // A person who checked the lines restores it, where it was or at other lines.
                let elsewhere = Anchors.moveTo { Start = 20; End = 22 } span

                let events, restored =
                    decideOk stale (cmd (person bob) 4 (LedgerOp.Reanchor [ elsewhere ]))

                Expect.equal events [ DecisionEvent.Reanchored [ elsewhere ] ] "restored"
                Expect.equal (decision restored).Anchors [ Anchor.Topic "billing"; elsewhere ] "at its lines"
                Expect.isEmpty (decision restored).Lost "no longer lost"
                Expect.isFalse (decision restored).Stale "not stale"

                let inPlace = through stale [ cmd (person bob) 4 (LedgerOp.Reanchor [ span ]) ]
                Expect.isFalse (decision inPlace).Stale "restored in place"

                // Or a person reopens and settles again: the lost spans are no longer its anchors.
                let resettled =
                    through
                        stale
                        [
                            cmd (person alice) 4 (LedgerOp.Reopen None)
                            cmd (person alice) 5 (LedgerOp.Settle(Answer.Choose(Key "b"), None, 0))
                        ]

                Expect.isFalse (decision resettled).Stale "not stale"
                Expect.equal (decision resettled).Anchors [ Anchor.Topic "billing" ] "the lost span dropped"
                Expect.isEmpty (decision resettled).Lost "nothing lost"
                Expect.equal (decision resettled).Opening.Anchors anchored.Anchors "the opening is frozen"
            }

            test "a person's reanchor pairs with a lost span before a current one of the same path and digest" {
                let lostSpan = Anchor.CodeSpan("src/a.fs", { Start = 10; End = 12 }, "sha256:aa")
                let current = Anchors.moveTo { Start = 30; End = 32 } lostSpan
                let target = Anchors.moveTo { Start = 20; End = 22 } lostSpan

                let anchored =
                    { request with
                        Key = Key "copies"
                        Anchors = [ current; lostSpan ]
                    }

                let aid = idOf anchored
                let cmd actor n op = command actor aid (at n) op

                let state =
                    through
                        Decision.initial
                        [
                            cmd agent 1 (LedgerOp.Open anchored)
                            cmd (person alice) 2 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                            cmd (Actor.Agent Decision.Anchorer) 3 (LedgerOp.LoseAnchor lostSpan)
                            cmd (person bob) 4 (LedgerOp.Reanchor [ target ])
                        ]

                Expect.equal (decision state).Anchors [ current; target ] "the lost one moved, the current one stays"
                Expect.isEmpty (decision state).Lost "restored"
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
