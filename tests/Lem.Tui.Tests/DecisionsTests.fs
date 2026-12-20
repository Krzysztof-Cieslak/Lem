/// The decisions panel (T303a): what its keys send through `App.update`, what its filters leave, and its
/// detail's renders.
module Lem.Tui.Tests.DecisionsTests

open Expecto
open Lem.Ledger
open Lem.Tui
open Lem.Tui.Tests.Script

let private second = 1_000_000L

let private info: SessionInfo =
    {
        Id = Ledger.session
        Title = Some "billing"
        Environment = "env-1"
        Workspace = setup.Workspace
    }

/// A session started (as `owner` or a viewer), `/decisions` typed, and the list and the workspace answered.
let private listed (owner: bool) : Model * Cmd list =
    let model =
        App.init { setup with Owner = owner } 100 30 start
        |> fun model -> fst (play model [ Msg.Started info; Msg.Env env; Msg.Tick start ])

    let model, cmds = play model (typing "/decisions" @ [ key KeyCode.Enter ])

    let model, _ =
        play model [ Msg.Decisions(Ledger.summaries ()); Msg.LedgerWorkspace Ledger.workspace ]

    model, cmds

let private chars (keys: string list) : Msg list =
    keys |> List.map (fun k -> key (KeyCode.Char k))

/// The ids the list shows.
let private shown (model: Model) : DecisionId list =
    App.shownDecisions model |> List.map _.Id

/// Selects a decision and opens it: the commands sent, and the model once the host answered.
let private opening (model: Model) (git: GitStatus option) (id: DecisionId, events: StoredEvent list) =
    let index = shown model |> List.findIndex ((=) id)

    let model, cmds =
        play model (List.replicate index (key KeyCode.Down) @ [ key KeyCode.Enter ])

    let model, _ = play model (Ledger.opened git (id, events))
    model, cmds

let private decides (cmds: Cmd list) : DecisionCommand list =
    cmds
    |> List.choose (fun cmd ->
        match cmd with
        | Cmd.Decide command -> Some command
        | _ -> None)

/// A text's digest in idempotency keys.
let private digest (text: string) = (Sha256.ofText text).Substring(0, 16)

/// The digests of the notes the tests write.
let private audit = digest "after the audit"
let private later = digest "later"
let private noNote = digest ""

/// The state a decision's detail shows.
let private seqOf (events: StoredEvent list) = (Decision.replay events).Seq

[<Tests>]
let tests =
    testList
        "decisions panel"
        [
            test "/decisions asks for the decisions and the workspace, and Esc closes it" {
                let model, cmds = listed true
                Expect.isSome model.DecisionsPanel "open"
                Expect.contains cmds Cmd.ListDecisions "ledger/list"
                Expect.contains cmds Cmd.LedgerWorkspace "ledger/workspace"
                let model, cmds = play model [ key KeyCode.Escape ]
                Expect.isNone model.DecisionsPanel "closed"
                Expect.isEmpty cmds "nothing to end in the list"
            }

            test "the decisions are asked for again every 20 s, only while the panel is open" {
                let model, _ = listed true
                let later (model: Model) (seconds: int64) = Msg.Tick(model.Now + seconds * second)
                let model, cmds = play model [ later model 5L ]
                Expect.isFalse (List.contains Cmd.ListDecisions cmds) "not yet"
                let model, cmds = play model [ later model 21L ]
                Expect.contains cmds Cmd.ListDecisions "again after 20 s"
                Expect.contains cmds Cmd.LedgerWorkspace "the workspace too"
                let model, _ = play model [ key KeyCode.Escape ]
                let _, cmds = play model [ later model 60L ]
                Expect.isFalse (List.contains Cmd.ListDecisions cmds) "not once it closed"
            }

            test "the filters: status, scope and branch, on the summaries listed" {
                let model, _ = listed true
                let id = fst

                let set (ids: DecisionId list) = Set.ofList ids

                Expect.equal
                    (set (shown model))
                    (set [ id Ledger.retry; id Ledger.queue; id Ledger.naming ])
                    "what needs a person: open and conflicted"

                Expect.equal (shown model |> List.head) (id Ledger.queue) "conflicted first"

                let statuses =
                    [ "s" ]
                    |> List.replicate 5
                    |> List.scan (fun m keys -> fst (play m (chars keys))) model

                Expect.equal
                    (statuses |> List.map (fun m -> m.DecisionsPanel.Value.Status))
                    [
                        StatusFilter.Pending
                        StatusFilter.Open
                        StatusFilter.Settled
                        StatusFilter.Conflicted
                        StatusFilter.All
                        StatusFilter.Pending
                    ]
                    "s cycles the status"

                Expect.equal (set (shown statuses[1])) (set [ id Ledger.retry; id Ledger.naming ]) "open"
                Expect.equal (set (shown statuses[2])) (set [ id Ledger.cache; id Ledger.timeouts ]) "settled"
                Expect.equal (shown statuses[3]) [ id Ledger.queue ] "conflicted"
                Expect.equal (shown statuses[4]).Length 6 "all"

                let session = fst (play model (chars [ "c" ]))
                Expect.equal (shown session) [ id Ledger.retry ] "this session"
                let repo = fst (play session (chars [ "c" ]))
                Expect.equal (set (shown repo)) (set [ id Ledger.queue; id Ledger.naming ]) "this repo"

                let here = fst (play model (chars [ "b" ]))

                Expect.equal
                    (set (shown here))
                    (set [ id Ledger.retry; id Ledger.queue ])
                    "this branch (or never in git)"

                let elsewhere = fst (play here (chars [ "b" ]))
                Expect.equal (shown elsewhere) [ id Ledger.naming ] "other branches"
                let missing = fst (play elsewhere (chars [ "b"; "s"; "s"; "s"; "s" ]))
                Expect.equal (shown missing) [ id Ledger.timeouts ] "history missing, every status"
            }

            test "Enter gets the decision and follows it; its events fold in once; Esc ends the subscription" {
                let model, _ = listed true
                let id, events = Ledger.retry
                let index = shown model |> List.findIndex ((=) id)

                let model, cmds =
                    play model (List.replicate index (key KeyCode.Down) @ [ key KeyCode.Enter ])

                Expect.equal cmds [ Cmd.GetDecision id; Cmd.FollowDecision id ] "ledger/get, then ledger/subscribe"

                let model, _ = play model (Ledger.opened None (id, events))
                // A replay sent again (a subscription started anew) changes nothing.
                let model, _ = play model (Ledger.opened None (id, events) |> List.tail)
                let detail = model.DecisionsPanel.Value.Detail.Value
                Expect.equal detail.Events events "the history, each event once"

                // A settlement made elsewhere arrives live.
                let _, settled =
                    Ledger.handle
                        id
                        (Decision.replay events)
                        [
                            Actor.Person Ledger.alice, 9, LedgerOp.Settle(Answer.Choose(Key "b"), None, 0)
                        ]

                let model, _ =
                    play
                        model
                        (settled
                         |> List.mapi (fun i e ->
                             Msg.DecisionEvent
                                 {
                                     Seq = int64 (events.Length + i + 1)
                                     Event = e
                                 }))

                let record = (DecisionDetail.record model.DecisionsPanel.Value.Detail.Value).Value
                Expect.equal record.Status DecisionStatus.Settled "settled, live"

                let model, cmds = play model [ key KeyCode.Escape ]
                Expect.equal cmds [ Cmd.UnfollowDecision id ] "the subscription is cancelled"
                Expect.isNone model.DecisionsPanel.Value.Detail "back to the list"
            }

            test "settling one of: the card's keys, a note and the drafted why adopted, keyed by the state seen" {
                let model, _ = listed true
                let id, events = Ledger.retry
                let model, _ = opening model None Ledger.retry
                Expect.equal (App.detailChoices model |> List.map (fun (k, _, _) -> k)) [ "1"; "2" ] "the options"

                let model, cmds =
                    play
                        model
                        (chars [ "N" ]
                         @ typing "after the audit"
                         @ [ key KeyCode.Enter ]
                         @ chars [ "a"; "1" ])

                let answer = Answer.Choose(Key "a")

                Expect.equal
                    (decides cmds)
                    [
                        DecisionCommand.Settle
                            {
                                Decision = id
                                Answer = answer
                                Note = Some "after the audit"
                                DraftRevision = 1
                                Key = Some $"{id.Value}/{seqOf events}/settle/{App.answerDigest answer}/{audit}/1"
                            }
                    ]
                    "ledger/settle"

                // Taken: the decision, the list and the workspace are asked for again.
                let command = (decides cmds).Head
                let model, cmds = play model [ Msg.Decided(command, Ok()) ]
                Expect.equal cmds [ Cmd.GetDecision id; Cmd.ListDecisions; Cmd.LedgerWorkspace ] "refreshed"
                Expect.equal model.DecisionsPanel.Value.Line (Some("settled", false)) "said"
                // Refused: the host's reason, on the panel's line.
                let model, _ = play model [ Msg.Decided(command, Error "Decision x is settled.") ]
                Expect.equal model.DecisionsPanel.Value.Line (Some("Decision x is settled.", true)) "the reason"
            }

            test "settling yes or no, and text" {
                let model, _ = listed true
                let naming, namingEvents = Ledger.naming
                let opened, _ = opening model (Some GitStatus.Elsewhere) Ledger.naming
                let _, cmds = play opened (chars [ "y" ])

                Expect.equal
                    (decides cmds |> List.map (fun c -> c.Decision, c.Key))
                    [
                        naming,
                        Some
                            $"{naming.Value}/{seqOf namingEvents}/settle/{App.answerDigest (Answer.Confirm true)}/{noNote}/0"
                    ]
                    "yes"

                let text =
                    Ledger.decision
                        (Ledger.request "limit" "What limit?" (Lem.Ledger.Scope.Session Ledger.session) Response.Text [])
                        []

                let model, _ =
                    play model [ Msg.Decisions(Ledger.summary None (snd text) :: Ledger.summaries ()) ]

                let model, _ = opening model None text

                let _, cmds =
                    play model (chars [ "t" ] @ typing "100 a day" @ [ key KeyCode.Enter ])

                match decides cmds with
                | [ DecisionCommand.Settle settle ] ->
                    Expect.equal settle.Answer (Answer.Text "100 a day") "the text"
                    Expect.equal settle.Decision (fst text) "its decision"
                | other -> failtest $"{other}"
            }

            test "many of: numbers mark, s settles with those marked" {
                let many =
                    Ledger.decision
                        (Ledger.request
                            "regions"
                            "Which regions?"
                            (Lem.Ledger.Scope.Session Ledger.session)
                            Response.ManyOf
                            [
                                {
                                    Key = Key "eu"
                                    Title = "EU"
                                    Body = None
                                    Preview = None
                                }
                                {
                                    Key = Key "us"
                                    Title = "US"
                                    Body = None
                                    Preview = None
                                }
                            ])
                        []

                let model, _ = listed true
                let model, _ = play model [ Msg.Decisions [ Ledger.summary None (snd many) ] ]
                let model, _ = opening model None many
                let model, cmds = play model (chars [ "2"; "1"; "2" ])
                Expect.isEmpty cmds "marking sends nothing"
                let _, cmds = play model (chars [ "s" ])

                Expect.equal
                    (decides cmds
                     |> List.choose (fun c ->
                         match c with
                         | DecisionCommand.Settle s -> Some s.Answer
                         | _ -> None))
                    [ Answer.ChooseMany [ Key "eu" ] ]
                    "those marked"
            }

            test "why, reopen and discard (twice) on a settled decision; promote is not offered on a repo's" {
                let model, _ = listed true
                let model, _ = play model (chars [ "s"; "s" ])
                let id, events = Ledger.cache
                let model, _ = opening model (Some GitStatus.Present) Ledger.cache

                let keyed action =
                    Some $"{id.Value}/{seqOf events}/{action}"

                Expect.equal
                    (App.decisionControls model)
                    [ DecisionControl.Why; DecisionControl.Reopen; DecisionControl.Discard ]
                    "a settled repo decision's controls"

                let _, cmds =
                    play model (chars [ "w" ] @ typing "Rates are stable." @ [ key KeyCode.Enter ])

                match decides cmds with
                | [ DecisionCommand.SetWhy why ] ->
                    Expect.equal why.Text "Rates are stable." "the text"
                    Expect.stringStarts why.Key.Value $"{id.Value}/{seqOf events}/why/" "keyed"
                | other -> failtest $"{other}"

                let _, cmds = play model (chars [ "o" ])

                Expect.equal
                    (decides cmds)
                    [
                        DecisionCommand.Reopen
                            {
                                Decision = id
                                Reason = None
                                Key = keyed "reopen"
                            }
                    ]
                    "ledger/reopen"

                let armed, cmds = play model (chars [ "x" ])
                Expect.isEmpty cmds "the first x only asks"
                let _, cmds = play armed (chars [ "x" ])

                Expect.equal
                    (decides cmds)
                    [ DecisionCommand.Discard { Decision = id; Key = keyed "discard" } ]
                    "ledger/discard"

                let disarmed, _ = play armed [ key KeyCode.Down ]
                let _, cmds = play disarmed (chars [ "x" ])
                Expect.isEmpty cmds "another key in between takes it back"
                let _, cmds = play model (chars [ "P" ] @ [ key KeyCode.Enter ])
                Expect.isEmpty cmds "no promotion of a repo decision"
            }

            test "promote: a session decision to the host's repository, with the path prefix written" {
                let model, _ = listed true
                let id, events = Ledger.retry
                let model, _ = opening model None Ledger.retry

                let _, cmds =
                    play model (chars [ "P" ] @ typing "src/billing/" @ [ key KeyCode.Enter ])

                match decides cmds with
                | [ DecisionCommand.Promote promote ] ->
                    Expect.equal promote.Decision id "the decision"
                    Expect.equal promote.Repo None "the host's repository"
                    Expect.equal promote.Path (Some "src/billing") "the path prefix"
                    Expect.stringStarts promote.Key.Value $"{id.Value}/{seqOf events}/promote/" "keyed"
                | other -> failtest $"{other}"

                let _, cmds = play model (chars [ "P" ] @ [ key KeyCode.Enter ])

                match decides cmds with
                | [ DecisionCommand.Promote promote ] -> Expect.equal promote.Path None "the whole repository"
                | other -> failtest $"{other}"
            }

            test "resolve: a candidate's number puts it in force and rejects every other one" {
                let model, _ = listed true
                let id, events = Ledger.queue
                let model, _ = opening model (Some GitStatus.Present) Ledger.queue
                let candidates = (Decision.replay events).Decision.Value.Conflict
                Expect.equal candidates.Length 2 "two candidates"
                Expect.equal (App.decisionControls model) [ DecisionControl.Resolve ] "only resolve"
                let _, cmds = play model (chars [ "2" ])

                Expect.equal
                    (decides cmds)
                    [
                        DecisionCommand.Resolve
                            {
                                Decision = id
                                Chosen = candidates[1].Event
                                Rejected = [ candidates[0].Event ]
                                Key = Some $"{id.Value}/{seqOf events}/resolve/{candidates[1].Event.Value}"
                            }
                    ]
                    "ledger/resolveConflict"

                let _, cmds = play model (chars [ "3" ])
                Expect.isEmpty cmds "no third candidate"
            }

            test "a settle's key holds the note and the drafted why adopted: a corrected settle is a command of its own" {
                let model, _ = listed true
                let model, _ = opening model None Ledger.retry

                let keyOf (cmds: Cmd list) =
                    match decides cmds with
                    | [ DecisionCommand.Settle settle ] -> settle.Key.Value
                    | other -> failtest $"{other}"

                let plain = keyOf (snd (play model (chars [ "1" ])))

                let noted =
                    keyOf (snd (play model (chars [ "N" ] @ typing "later" @ [ key KeyCode.Enter ] @ chars [ "1" ])))

                let adopted = keyOf (snd (play model (chars [ "a"; "1" ])))
                Expect.notEqual plain noted "the note counts"
                Expect.notEqual plain adopted "the adoption counts"
                Expect.stringEnds noted $"/{later}/0" "the note's digest, no draft"
                Expect.stringEnds adopted $"/{noNote}/1" "no note, draft 1"
            }

            test "the counts are listed again when a card's or the panel's command is taken, once they are known" {
                let model, _ = listed true
                let id, events = Ledger.retry
                let opened, _ = opening model None Ledger.retry
                let _, cmds = play opened (chars [ "1" ])
                let command = (decides cmds).Head
                let closed, _ = play opened [ key KeyCode.Escape; key KeyCode.Escape ]
                Expect.isNone closed.DecisionsPanel "closed"
                let _, cmds = play closed [ Msg.Decided(command, Ok()) ]
                Expect.contains cmds Cmd.ListDecisions "a panel command taken after it closed"
                let _, cmds = play closed [ Msg.Decided(command, Error "no") ]
                Expect.isEmpty cmds "not when refused"
                let _, cmds = play closed [ Msg.CardDecided "ledger.decision/x" ]
                Expect.contains cmds Cmd.ListDecisions "a card's settle or discard"
                let fresh = App.init setup 100 30 start
                let _, cmds = play fresh [ Msg.CardDecided "ledger.decision/x" ]
                Expect.isEmpty cmds "no counts known: nothing to keep fresh"
                ignore (id, events)
            }

            test "the subscription's git status wins over a ledger/get answered later" {
                let model, _ = listed true
                let id, events = Ledger.naming
                let model, _ = opening model None Ledger.naming

                let model, _ =
                    play model [ Msg.DecisionsGit(Map.ofList [ id, GitStatus.Elsewhere ]) ]

                let model, _ =
                    play
                        model
                        [
                            Msg.DecisionView(
                                id,
                                {
                                    State = Decision.replay events
                                    Git = Some GitStatus.Present
                                }
                            )
                        ]

                Expect.equal model.DecisionsPanel.Value.Detail.Value.Git (Some GitStatus.Elsewhere) "the newer status"
            }

            test "a viewer gets no actions" {
                let model, _ = listed false
                let model, cmds = opening model None Ledger.retry
                Expect.contains cmds (Cmd.GetDecision(fst Ledger.retry)) "viewers read"
                Expect.isEmpty (App.decisionControls model) "no controls"
                Expect.isEmpty (App.detailChoices model) "no choices"
                let _, cmds = play model (chars [ "1"; "y"; "w"; "x"; "x"; "P"; "o"; "N"; "a" ])
                Expect.isEmpty (decides cmds) "nothing sent"
            }

            test "controls by status" {
                let record (events: StoredEvent list) = (Decision.replay events).Decision.Value
                let controls = snd >> record >> App.decisionControlsOf

                Expect.equal
                    (controls Ledger.retry)
                    [
                        DecisionControl.Settle
                        DecisionControl.Why
                        DecisionControl.Discard
                        DecisionControl.Promote
                    ]
                    "open, of a session"

                Expect.equal
                    (controls Ledger.naming)
                    [ DecisionControl.Settle; DecisionControl.Why; DecisionControl.Discard ]
                    "open, of the repo"

                Expect.equal (controls Ledger.queue) [ DecisionControl.Resolve ] "conflicted"
                Expect.isEmpty (controls Ledger.dropped) "discarded"
            }

            test "a workflow started here closes the panel, ending its decision's subscription" {
                let model, _ = listed true
                let model, _ = opening model None Ledger.retry
                let closed, cmds = play model [ Msg.WorkflowStarted("wf-1", "fix-ci") ]
                Expect.isNone closed.DecisionsPanel "closed"
                Expect.contains cmds (Cmd.UnfollowDecision(fst Ledger.retry)) "unfollowed"
            }

            test "the detail scrolls no further than its rows" {
                let model, _ = listed true
                let model, _ = opening model None Ledger.retry
                let model, _ = play model (List.replicate 200 (key KeyCode.Down))
                let settled = View.settle model
                let scroll = settled.DecisionsPanel.Value.Detail.Value.Scroll
                Expect.isLessThan scroll 200 "clamped"
                let up, _ = play settled [ key KeyCode.Up ]
                Expect.equal up.DecisionsPanel.Value.Detail.Value.Scroll (scroll - 1) "Up scrolls at once"
            }

            test "a settled decision in detail, tall: why, findings, criteria, anchors and history" {
                let model = Screens.decisionSettled 80 60
                Golden.expect "decision-settled-80x60.txt" (Screens.render model)
            }
        ]
