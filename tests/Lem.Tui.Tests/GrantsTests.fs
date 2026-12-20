/// The grants view (T303b): what its keys send through `App.update`, how the grants log's events keep it live, and
/// the suggestions a permission card's persistent answer may grant.
module Lem.Tui.Tests.GrantsTests

open Expecto
open Lem.Grants
open Lem.Tui
open Lem.Tui.Tests.Script

let private info: SessionInfo =
    {
        Id = Grants.session
        Title = Some "billing"
        Environment = "env-1"
        Workspace = setup.Workspace
    }

/// A session started (as the host's owner or a viewer).
let private started (owner: bool) : Model =
    App.init { setup with Owner = owner } 100 30 start
    |> fun model -> fst (play model [ Msg.Started info; Msg.Env env; Msg.Tick start ])

/// `/grants` typed, two requests arriving (the first suggesting broader patterns, the second the host's) and the
/// grants in force listed: the model, and what `/grants` sent.
let private listed (owner: bool) : Model * Cmd list =
    let model, cmds = play (started owner) (typing "/grants" @ [ key KeyCode.Enter ])

    let model, _ =
        play
            model
            [
                Grants.suggesting 7L "g-7"
                grantRequest 8L "g-8" None "Install Bun 1.4.5"
                Msg.GrantList(false, Grants.listed false)
            ]

    model, cmds

let private keys (codes: KeyCode list) : Msg list = codes |> List.map key

let private chars (keys: string list) : Msg list =
    keys |> List.map (fun k -> key (KeyCode.Char k))

/// The ids of the grants the view shows.
let private shown (model: Model) : string list =
    App.shownGrants model |> List.map _.Grant.Id.Value

let private answers (cmds: Cmd list) : (string * GrantAnswer) list =
    cmds
    |> List.choose (fun cmd ->
        match cmd with
        | Cmd.AnswerGrant(request, answer) -> Some(request.Value, answer)
        | _ -> None)

let private revokes (cmds: Cmd list) : RevokeParams list =
    cmds
    |> List.choose (fun cmd ->
        match cmd with
        | Cmd.RevokeGrant revoke -> Some revoke
        | _ -> None)

/// Selects the host-wide deny (`gr-2`: after the two requests and `gr-1`) and opens it.
let private openEtc =
    keys [ KeyCode.Down; KeyCode.Down; KeyCode.Down; KeyCode.Enter ]

[<Tests>]
let tests =
    testList
        "grants view"
        [
            test "/grants asks for the grants in force, and Esc closes it" {
                let model, cmds = listed true
                Expect.isSome model.GrantsPanel "open"
                Expect.equal cmds [ Cmd.ListGrants false ] "grants/list {all: false}"
                Expect.equal (App.pendingGrants model |> List.map _.Id.Value) [ "g-7"; "g-8" ] "pending, oldest first"
                Expect.equal (shown model) [ "gr-1"; "gr-2"; "gr-3" ] "in force, oldest first"
                let model, cmds = play model [ key KeyCode.Escape ]
                Expect.isNone model.GrantsPanel "closed"
                Expect.isEmpty cmds "nothing sent"
            }

            test "the palette opens it too, and a workflow started closes it" {
                let model, cmds =
                    play (started true) ([ ctrl 'p' ] @ typing "grants" @ [ key KeyCode.Enter ])

                Expect.isSome model.GrantsPanel "open"
                Expect.contains cmds (Cmd.ListGrants false) "listed"
                let model, _ = play model [ Msg.WorkflowStarted("run-1", "review") ]
                Expect.isNone model.GrantsPanel "the runs panel took its place"
                Expect.isSome model.RunsPanel "runs"
            }

            test "/grants closes the decisions panel, and /decisions the grants view" {
                let model, _ = play (started true) (typing "/decisions" @ [ key KeyCode.Enter ])
                Expect.isSome model.DecisionsPanel "decisions open"
                let model, _ = play model [ key KeyCode.Escape ]
                let model, _ = play model (typing "/grants" @ [ key KeyCode.Enter ])
                Expect.isSome model.GrantsPanel "grants open"
                Expect.isNone model.DecisionsPanel "one panel at a time"
            }

            test "a lists every grant, and again only those in force" {
                let model, _ = listed true
                let model, cmds = play model (chars [ "a" ])
                Expect.equal cmds [ Cmd.ListGrants true ] "grants/list {all: true}"
                Expect.isTrue model.GrantsPanel.Value.Loading "waiting"
                // The answer to the earlier list does not count for this one.
                let model, _ = play model [ Msg.GrantList(false, Grants.listed false) ]
                Expect.isTrue model.GrantsPanel.Value.Loading "still waiting"
                let model, _ = play model [ Msg.GrantList(true, Grants.listed true) ]
                Expect.equal (shown model) [ "gr-5"; "gr-4"; "gr-1"; "gr-2"; "gr-3" ] "also revoked and spent"
                let _, cmds = play model (chars [ "a" ])
                Expect.equal cmds [ Cmd.ListGrants false ] "back to those in force"
            }

            test "the grants log's events keep the list live, each once" {
                let model, _ = listed true
                // Already in the list (its sequence number is 20): nothing changes.
                let model, _ = play model [ Grants.revoked 15L Grants.npm ]
                Expect.equal (shown model) [ "gr-1"; "gr-2"; "gr-3" ] "an event the list had"
                let model, cmds = play model [ Grants.made 21L "gr-9" "make *" ]
                Expect.equal (shown model) [ "gr-1"; "gr-2"; "gr-3"; "gr-9" ] "made"
                Expect.isEmpty cmds "no polling"

                let model, _ =
                    play model [ Grants.revoked 22L Grants.npm; Grants.expired 23L Grants.etc ]

                Expect.equal (shown model) [ "gr-3"; "gr-9" ] "revoked and expired leave the grants in force"

                let status =
                    model.GrantsPanel.Value.Entries
                    |> List.map (fun e -> e.Grant.Id.Value, e.Status)
                    |> Map.ofList

                Expect.isTrue
                    (match status["gr-1"] with
                     | GrantStatus.Revoked r -> r.By = "user:local-os-user:bob"
                     | _ -> false)
                    "kept with its status, for All and the detail"

                Expect.equal status["gr-2"] (GrantStatus.Expired start) "expired"
            }

            test "a list older than the events folded here is asked for again" {
                let model, _ = play (started true) (typing "/grants" @ [ key KeyCode.Enter ])
                let model, _ = play model [ Grants.made 30L "gr-9" "make *" ]
                let model, cmds = play model [ Msg.GrantList(false, Grants.listed false) ]
                Expect.equal cmds [ Cmd.ListGrants false ] "listed again"
                Expect.isTrue model.GrantsPanel.Value.Loading "still waiting"
            }

            test "a request other than the first is answered from the view, with its card's keys" {
                let model, _ = listed true
                let model, _ = play model (keys [ KeyCode.Down; KeyCode.Enter ])
                Expect.equal (App.panelRequest model |> Option.map _.Id.Value) (Some "g-8") "the second request"
                // The host's request offers no session scope.
                let _, cmds = play model (chars [ "s" ])
                Expect.isEmpty cmds "not offered"
                let model, cmds = play model (chars [ "a" ])

                Expect.equal
                    (answers cmds)
                    [
                        "g-8",
                        {
                            Effect = GrantEffect.Allow
                            Scope = ScopeChoice.Host
                            Resource = None
                            Expires = None
                            Reason = None
                        }
                    ]
                    "grants/answer for that request"

                Expect.isNone model.GrantsPanel.Value.Request "back to the list"
                Expect.isTrue (model.Answering.Contains "grant/g-8") "sending"
                let _, again = play model (keys [ KeyCode.Down; KeyCode.Enter ] @ chars [ "a" ])
                Expect.isEmpty again "sent once"

                // Answered: the request leaves the list.
                let model, _ =
                    play
                        model
                        [
                            Grants.event
                                21L
                                (GrantEvent.Denied
                                    {
                                        Request = RequestId "g-8"
                                        By = "user:local-os-user:alice"
                                        At = start
                                        Reason = None
                                    })
                        ]

                Expect.equal (App.pendingGrants model |> List.map _.Id.Value) [ "g-7" ] "settled"
            }

            test "Tab on a card picks a suggestion, sent only with persistent answers" {
                let model, _ = play (started true) [ Grants.suggesting 7L "g-7" ]

                let sent (presses: Msg list) =
                    let _, cmds = play model presses

                    match answers cmds with
                    | [ _, answer ] -> answer.Scope, answer.Effect, answer.Resource
                    | other -> failwith $"{other}"

                Expect.equal (sent (chars [ "s" ])) (ScopeChoice.Session, GrantEffect.Allow, None) "exact by default"

                Expect.equal
                    (sent (keys [ KeyCode.Tab ] @ chars [ "s" ]))
                    (ScopeChoice.Session, GrantEffect.Allow, Some "npm run *")
                    "the first suggestion"

                Expect.equal
                    (sent (keys [ KeyCode.Tab; KeyCode.Tab ] @ chars [ "r" ]))
                    (ScopeChoice.Repo None, GrantEffect.Allow, Some "npm *")
                    "the second"

                Expect.equal
                    (sent (keys [ KeyCode.Tab; KeyCode.Tab; KeyCode.Tab ] @ chars [ "a" ]))
                    (ScopeChoice.Host, GrantEffect.Allow, None)
                    "and back to the exact resource"

                Expect.equal
                    (sent (keys [ KeyCode.Tab ] @ chars [ "y" ]))
                    (ScopeChoice.Once, GrantEffect.Allow, None)
                    "once is the resource asked for"

                Expect.equal
                    (sent (keys [ KeyCode.Tab ] @ chars [ "n" ]))
                    (ScopeChoice.Once, GrantEffect.Deny, None)
                    "so is deny"

                let shifted, _ =
                    play
                        model
                        [
                            Msg.Key
                                { Keys.key KeyCode.Tab with
                                    Shift = true
                                }
                        ]

                Expect.equal
                    (App.grantPattern shifted (App.pendingGrants shifted).Head)
                    (Some "npm *")
                    "Shift+Tab goes back"
            }

            test "Tab on a card without suggestions moves among its options, as before" {
                let model, _ =
                    play (started true) [ grantRequest 7L "g-1" (Some Grants.session) "Run make deploy" ]

                let model, _ = play model [ key KeyCode.Tab ]
                Expect.equal model.Selected 1 "next option"
                Expect.equal model.Broader Map.empty "no pattern picked"
            }

            test "Tab in the view picks a suggestion for the request answered there" {
                let model, _ = listed true
                let _, cmds = play model (keys [ KeyCode.Enter; KeyCode.Tab ] @ chars [ "s" ])

                Expect.equal
                    (answers cmds |> List.map (fun (id, a) -> id, a.Scope, a.Resource))
                    [ "g-7", ScopeChoice.Session, Some "npm run *" ]
                    "the suggestion"
            }

            test "R writes an optional reason and Enter revokes" {
                let model, _ = listed true
                let model, _ = play model openEtc
                Expect.equal (App.panelGrant model |> Option.map _.Grant.Id.Value) (Some "gr-2") "the deny"
                let model, _ = play model (chars [ "R" ])
                Expect.isSome model.GrantsPanel.Value.Revoking "writing the reason"
                let cancelled, _ = play model [ key KeyCode.Escape ]
                Expect.isNone cancelled.GrantsPanel.Value.Revoking "Esc cancels"
                Expect.isSome (App.panelGrant cancelled) "still on the grant"
                let model, cmds = play model (typing "too strict" @ [ key KeyCode.Enter ])

                Expect.equal
                    (revokes cmds)
                    [
                        {
                            Grant = GrantId "gr-2"
                            Reason = Some "too strict"
                        }
                    ]
                    "grants/revoke with the reason"

                let refused, _ =
                    play model [ Msg.GrantRevoked(GrantId "gr-2", Error "Grant gr-2 is not active.") ]

                Expect.equal
                    refused.GrantsPanel.Value.Line
                    (Some("Grant gr-2 is not active.", true))
                    "the host's refusal"

                let _, cmds = play cancelled (chars [ "R" ] @ [ key KeyCode.Enter ])

                Expect.equal
                    (revokes cmds)
                    [
                        {
                            Grant = GrantId "gr-2"
                            Reason = None
                        }
                    ]
                    "no reason"
            }

            test "auto approvals' grant is revoked like any other, and the approvals are asked for again" {
                let model, _ = listed true

                let model, cmds =
                    play model (keys [ KeyCode.Down; KeyCode.Down; KeyCode.Down; KeyCode.Down; KeyCode.Enter ])

                Expect.isEmpty cmds "opening sends nothing"
                let model, cmds = play model (chars [ "R" ] @ [ key KeyCode.Enter ])
                Expect.equal (revokes cmds |> List.map _.Grant) [ GrantId "gr-3" ] "approvals.auto"
                let model, cmds = play model [ Grants.revoked 21L Grants.auto ]
                Expect.contains cmds (Cmd.Approvals Grants.session) "the footer's mode asked again"
                Expect.isFalse (App.revocable model (App.panelGrant model).Value) "no longer in force"
            }

            test "viewers see the view without answer or revoke keys" {
                let model, _ = listed false
                Expect.equal (shown model) [ "gr-1"; "gr-2"; "gr-3" ] "the grants"
                let model, _ = play model [ key KeyCode.Enter ]
                Expect.isSome (App.panelRequest model) "the request shows"
                let model, cmds = play model (chars [ "y"; "s"; "n" ] @ [ key KeyCode.Tab ])
                Expect.isEmpty cmds "no answer"
                Expect.equal model.Broader Map.empty "no pattern"
                let model, _ = play model [ key KeyCode.Escape ]
                let model, _ = play model openEtc
                let model, cmds = play model (chars [ "R" ] @ [ key KeyCode.Enter ])
                Expect.isNone model.GrantsPanel.Value.Revoking "no revoke"
                Expect.isEmpty cmds "nothing sent"
            }

            test "a failed list stops loading and says why; events fold from then on" {
                let model, _ = play (started true) (typing "/grants" @ [ key KeyCode.Enter ])
                let model, _ = play model [ Msg.GrantListFailed(false, "the host is gone") ]
                let panel = model.GrantsPanel.Value
                Expect.isFalse panel.Loading "not loading"
                Expect.equal panel.Line (Some("grants/list: the host is gone", true)) "why, on the panel's line"
                let model, _ = play model [ Grants.made 21L "gr-9" "make *" ]
                Expect.equal (shown model) [ "gr-9" ] "events fold"
                let _, cmds = play model (chars [ "a" ])
                Expect.equal cmds [ Cmd.ListGrants true ] "and a lists again"
            }

            test "permission cards wait while the grants view is open" {
                let model, _ = listed true
                let text (model: Model) = Frame.text (View.view model)
                Expect.isFalse ((text model).Contains "[a] always on this host") "no card under the view"
                let model, _ = play model [ key KeyCode.Escape ]
                Expect.isTrue ((text model).Contains "[a] always on this host") "the card once it closed"
            }

            test "each request keeps its own suggestion, until it closes" {
                let model, _ =
                    play (started true) [ Grants.suggesting 7L "g-7"; Grants.suggesting 8L "g-6" ]
                // On the card (g-7), then in the view on the second request (g-6).
                let model, _ = play model [ key KeyCode.Tab ]

                let model, _ =
                    play model (typing "" @ [ ctrl 'p' ] @ typing "grants" @ [ key KeyCode.Enter ])

                let model, _ =
                    play model (keys [ KeyCode.Down; KeyCode.Enter; KeyCode.Tab; KeyCode.Tab ])

                let pattern (id: string) =
                    App.pendingGrants model
                    |> List.find (fun r -> r.Id = RequestId id)
                    |> App.grantPattern model

                Expect.equal (pattern "g-7") (Some "npm run *") "the card's choice stays"
                Expect.equal (pattern "g-6") (Some "npm *") "the view's"

                let model, _ =
                    play
                        model
                        [
                            Grants.event
                                9L
                                (GrantEvent.Closed
                                    {
                                        Request = RequestId "g-7"
                                        At = start
                                        Why = CloseReason.Withdrawn "turn ended"
                                    })
                        ]

                Expect.equal (model.Broader |> Map.keys |> List.ofSeq) [ RequestId "g-6" ] "a closed request's goes"
            }

            test "the revoke editor closes when its grant stops being in force" {
                let model, _ = listed true
                let model, _ = play model (openEtc @ chars [ "R" ] @ typing "too")
                Expect.isSome model.GrantsPanel.Value.Revoking "writing"
                let model, _ = play model [ Grants.revoked 21L Grants.etc ]
                Expect.isNone model.GrantsPanel.Value.Revoking "closed"
                Expect.equal model.GrantsPanel.Value.Line (Some("gr-2 is no longer in force", true)) "said so"
                Expect.isSome (App.panelGrant model) "still on the grant"
            }
        ]
