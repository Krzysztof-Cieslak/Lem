namespace Lem.Ledger

open Lem.Identity

/// The decision machine's functions (spec §12.2): one machine per decision, whose events are stored
/// events in a causal DAG (a chain until a fork is imported, T302c). Questions are frozen; options and criteria are append-only and idempotent
/// by key; only people settle, reopen, discard, supersede, promote and write why; agents open, suggest,
/// add findings and draft why.
[<RequireQualifiedAccess>]
module Decision =
    /// The longest question, title or rationale.
    let MaxText = 2000

    /// The longest Markdown body (a context, a preview, a note, a why).
    let MaxBody = 65536

    /// The most options, criteria, anchors or pieces of evidence of one kind.
    let MaxItems = 64

    let initial: DecisionState =
        {
            Decision = None
            Seq = 0L
            Head = None
            Heads = []
            History = History.empty
        }

    /// The name of a decision's stream in a store: `ledger/<store>/<decision-id>`.
    let streamName (store: string) (decision: DecisionId) : string =
        "ledger/" + store + "/" + decision.Value

    let private invalid (reason: string) : Result<'T, LedgerError> = Error(LedgerError.Invalid reason)

    let rec private all (checks: Result<unit, LedgerError> list) : Result<unit, LedgerError> =
        match checks with
        | [] -> Ok()
        | Ok() :: rest -> all rest
        | Error e :: _ -> Error e

    let private hasControl (value: string) : bool = value |> Seq.exists (fun c -> c < ' ')

    let private text (what: string) (max: int) (value: string) : Result<unit, LedgerError> =
        if value.Trim() = "" then
            invalid (what + " is empty")
        elif value.Length > max then
            invalid (what + " is longer than " + string max + " characters")
        else
            Ok()

    let private body (what: string) (value: string) : Result<unit, LedgerError> =
        if value.Length > MaxBody then
            invalid (what + " is longer than " + string MaxBody + " characters")
        else
            Ok()

    let private optionalBody (what: string) (value: string option) : Result<unit, LedgerError> =
        match value with
        | Some value -> body what value
        | None -> Ok()

    let private name (what: string) (value: string) : Result<unit, LedgerError> =
        if value = "" then
            invalid (what + " is empty")
        elif value.Length > Codecs.MaxId then
            invalid (what + " is longer than " + string Codecs.MaxId + " characters")
        elif hasControl value then
            invalid (what + " has control characters")
        else
            Ok()

    let private items (what: string) (list: 'T list) : Result<unit, LedgerError> =
        if List.length list > MaxItems then
            invalid ("more than " + string MaxItems + " " + what)
        else
            Ok()

    /// The parts of a text between separators (no String.Split: its options type is not Fable's).
    let private split (separator: char) (text: string) : string list =
        let rec parts (from: int) (acc: string list) =
            match text.IndexOf(separator, from) with
            | -1 -> List.rev (text.Substring from :: acc)
            | at -> parts (at + 1) (text.Substring(from, at - from) :: acc)

        parts 0 []

    /// Whether a repository scope's path prefix is valid: none (the whole repository), or repo-relative and
    /// `/`-separated, without a leading or trailing `/` or empty, `.` or `..` segments. Opening and promotion
    /// check it; the host checks it too before it writes the repository's id (T302a).
    let checkPathPrefix (path: string option) : Result<unit, LedgerError> =
        match path with
        | None -> Ok()
        | Some path ->
            let segments = split '/' path

            if path = "" || path[0] = '/' || path[path.Length - 1] = '/' then
                invalid "a path prefix is repo-relative, without a leading or trailing /"
            elif segments |> List.exists (fun s -> s = "" || s = "." || s = "..") then
                invalid "a path prefix has no empty, . or .. segments"
            else
                name "the path prefix" path

    let private validateRepo (repo: RepoScope) : Result<unit, LedgerError> =
        all
            [
                name "the repository" repo.Repo
                (if LedgerRepo.isPathShaped repo.Repo then
                     invalid "a repository id is portable, never a path (spec §12.3: .lem/repo.json's id)"
                 else
                     Ok())
                checkPathPrefix repo.Path
            ]

    let private validateScope (scope: Scope) : Result<unit, LedgerError> =
        match scope with
        | Scope.Session session -> name "the session" session
        | Scope.Repo repo -> validateRepo repo

    let private validateAnchor (anchor: Anchor) : Result<unit, LedgerError> =
        match anchor with
        | Anchor.CodeSpan(path, span, digest) ->
            all
                [
                    text "an anchor's path" MaxText path
                    name "an anchor's digest" digest
                    (if span.Start >= 1 && span.End >= span.Start then
                         Ok()
                     else
                         invalid "a span starts at line 1 or later and ends at or after its start")
                ]
        | Anchor.Symbol(lang, symbol) -> all [ name "an anchor's language" lang; text "a symbol" MaxText symbol ]
        | Anchor.PathGlob glob -> text "a glob" MaxText glob
        | Anchor.Commit sha -> name "a commit" sha
        | Anchor.SessionAt(session, seq) ->
            all
                [
                    name "an anchor's session" session
                    (if seq >= 1L then
                         Ok()
                     else
                         invalid "a sequence number starts at 1")
                ]
        | Anchor.RunStep(run, step) -> all [ name "an anchor's run" run; name "an anchor's step" step ]
        | Anchor.Related _ -> Ok()
        | Anchor.Topic topic -> text "a topic" MaxText topic

    let private validateOpt (opt: Opt) : Result<unit, LedgerError> =
        all
            [
                name "an option's key" opt.Key.Value
                text "an option's title" MaxText opt.Title
                optionalBody "an option's body" opt.Body
                optionalBody "an option's preview" opt.Preview
            ]

    let private validateCriterion (criterion: Criterion) : Result<unit, LedgerError> =
        all
            [
                name "a criterion's key" criterion.Key.Value
                text "a criterion's title" MaxText criterion.Title
                optionalBody "a criterion's body" criterion.Body
            ]

    let private validateOrigin (origin: Origin) : Result<unit, LedgerError> =
        match origin with
        | Origin.Session(session, turn) ->
            all
                [
                    name "the origin's session" session
                    (match turn with
                     | Some turn -> name "the origin's turn" turn
                     | None -> Ok())
                ]
        | Origin.RunStep(run, step) -> all [ name "the origin's run" run; name "the origin's step" step ]
        | Origin.Direct -> Ok()

    /// Who sent a command as a person: the actor must be a person, and the sender's principal theirs.
    /// Whether a principal id names a person (`user:…`): the kind is read from the id, as the grants
    /// log does, so a `Person` actor tag alone does not make an agent, a device or the host a person.
    let isPersonId (id: string) : bool = PrincipalId.isPerson id

    /// Who sent a command as a person: the actor must be a person, their id a `user:` principal, and
    /// the sender's principal theirs.
    let private person (command: LedgerCommand) : Result<UserId, LedgerError> =
        match command.Actor with
        | Actor.Person user when not (isPersonId user.Value) -> Error(LedgerError.NotAPerson user.Value)
        | Actor.Person user when user.Value = command.By -> Ok user
        | Actor.Person user -> invalid ("the person " + user.Value + " is not the sender " + command.By)
        | Actor.Agent agent -> Error(LedgerError.NotAPerson("agent " + agent))

    let private opened (state: DecisionState) (command: LedgerCommand) : Result<DecisionRecord, LedgerError> =
        match state.Decision with
        | None -> Error(LedgerError.UnknownDecision command.Decision)
        | Some decision when decision.Id <> command.Decision ->
            invalid ("the command is for " + command.Decision.Value + ", not " + decision.Id.Value)
        | Some decision -> Ok decision

    let private inStatus (statuses: DecisionStatus list) (decision: DecisionRecord) : Result<unit, LedgerError> =
        if List.contains decision.Status statuses then
            Ok()
        else
            Error(LedgerError.WrongStatus(decision.Id, decision.Status))

    let private isOpen = inStatus [ DecisionStatus.Open ]

    let private live = inStatus [ DecisionStatus.Open; DecisionStatus.Settled ]

    /// The latest drafted why's generation (0 before the first draft).
    let generation (decision: DecisionRecord) : int =
        match List.tryLast decision.Drafts with
        | Some draft -> draft.Generation
        | None -> 0

    /// A decision's effective why: a person's (`WhySet`), else the draft the settlement in force adopted,
    /// else the latest draft (unreviewed), marked with its source.
    let why (decision: DecisionRecord) : EffectiveWhy option =
        let ofDraft (source: WhySource) (draft: DraftedWhy) =
            {
                Text = draft.Text
                Source = source
                Generation = draft.Generation
            }

        match decision.Why with
        | Some why ->
            Some
                {
                    Text = why.Text
                    Source = WhySource.Person
                    Generation = 0
                }
        | None ->
            let adopted =
                decision.AdoptedDraft
                |> Option.bind (fun g -> decision.Drafts |> List.tryFind (fun d -> d.Generation = g))

            match adopted with
            | Some draft -> Some(ofDraft WhySource.Adopted draft)
            | None -> decision.Drafts |> List.tryLast |> Option.map (ofDraft WhySource.Draft)

    /// The agent id of the host's anchoring reactor (`Lem.Ledger.Host.Anchoring`): with people, the only
    /// sender of `Reanchor` and `LoseAnchor` (D11).
    let Anchorer = "ledger.anchors"

    /// Who may move or lose anchors: the host's anchoring reactor, or a person.
    let private anchorer (command: LedgerCommand) : Result<unit, LedgerError> =
        match command.Actor with
        | Actor.Agent agent when agent = Anchorer -> Ok()
        | Actor.Person _ -> person command |> Result.map ignore
        | Actor.Agent agent -> invalid ("only the host's anchoring and people move or lose anchors, not agent " + agent)

    let private validateCodeSpan (anchor: Anchor) : Result<unit, LedgerError> =
        match anchor with
        | Anchor.CodeSpan _ -> validateAnchor anchor
        | _ -> invalid "only code spans are reanchored or lost"

    let private sameCode (a: Anchor) (b: Anchor) : bool =
        match a, b with
        | Anchor.CodeSpan(path, _, digest), Anchor.CodeSpan(path', _, digest') -> path = path' && digest = digest'
        | _ -> false

    /// What `anchors` move: pairs of a current code span (not lost) and where it goes (the same path and
    /// digest at other lines), in order, each current span moved at most once; and the anchors that move
    /// none. Anchors that are current already are neither. A person (`byPerson`) also restores lost spans:
    /// a lost span at its lines, or moved to lines with its digest, pairs with that lost span.
    let private movesOf
        (byPerson: bool)
        (decision: DecisionRecord)
        (anchors: Anchor list)
        : (Anchor * Anchor) list * Anchor list =
        let lost (a: Anchor) = List.contains a decision.Lost

        let candidates =
            decision.Anchors
            |> List.filter (fun a -> (byPerson || not (lost a)) && not (List.contains a anchors))
            // A person's move pairs with a lost span before a current one of the same path and digest.
            |> List.sortBy (fun a -> not (lost a))

        anchors
        |> List.fold
            (fun (pairs: (Anchor * Anchor) list, unmatched: Anchor list) target ->
                if byPerson && lost target then
                    pairs @ [ target, target ], unmatched
                elif List.contains target decision.Anchors then
                    pairs, unmatched
                else
                    let taken = List.map fst pairs

                    match
                        candidates
                        |> List.tryFind (fun c -> sameCode c target && not (List.contains c taken))
                    with
                    | Some current -> pairs @ [ current, target ], unmatched
                    | None -> pairs, unmatched @ [ target ])
            ([], [])

    /// What a `Reanchor` moves; refused when an anchor is not a current code span's path and digest (an
    /// anchor is never added, nor a digest changed).
    let private moves
        (byPerson: bool)
        (decision: DecisionRecord)
        (anchors: Anchor list)
        : Result<(Anchor * Anchor) list, LedgerError> =
        match movesOf byPerson decision anchors with
        | pairs, [] -> Ok pairs
        | _, unmatched :: _ ->
            invalid (
                "the anchor "
                + string unmatched
                + " has the path and digest of no current code span of the decision"
            )

    /// The events that append the options among `opts` that `existing` lacks: the same key with the
    /// same content again changes nothing, with other content it is refused.
    let private appendOptions (existing: Opt list) (opts: Opt list) : Result<DecisionEvent list, LedgerError> =
        opts
        |> List.fold
            (fun result opt ->
                result
                |> Result.bind (fun (known: Opt list, events) ->
                    match known |> List.tryFind (fun o -> o.Key = opt.Key) with
                    | Some o when o = opt -> Ok(known, events)
                    | Some _ -> Error(LedgerError.KeyTaken opt.Key)
                    | None ->
                        validateOpt opt
                        |> Result.map (fun () -> known @ [ opt ], events @ [ DecisionEvent.OptionAppended opt ])))
            (Ok(existing, []))
        |> Result.bind (fun (known, events) -> items "options" known |> Result.map (fun () -> events))

    let private appendCriteria
        (existing: Criterion list)
        (criteria: Criterion list)
        : Result<DecisionEvent list, LedgerError> =
        criteria
        |> List.fold
            (fun result criterion ->
                result
                |> Result.bind (fun (known: Criterion list, events) ->
                    match known |> List.tryFind (fun c -> c.Key = criterion.Key) with
                    | Some c when c = criterion -> Ok(known, events)
                    | Some _ -> Error(LedgerError.KeyTaken criterion.Key)
                    | None ->
                        validateCriterion criterion
                        |> Result.map (fun () ->
                            known @ [ criterion ], events @ [ DecisionEvent.CriterionAppended criterion ])))
            (Ok(existing, []))
        |> Result.bind (fun (known, events) -> items "criteria" known |> Result.map (fun () -> events))

    let private knownOption (decision: DecisionRecord) (key: Key) : Result<unit, LedgerError> =
        if decision.Options |> List.exists (fun o -> o.Key = key) then
            Ok()
        else
            Error(LedgerError.UnknownOption key)

    /// Whether an answer fits a decision: the kind it asks for, and options it has.
    let fits (decision: DecisionRecord) (answer: Answer) : Result<unit, LedgerError> =
        match decision.Opening.Response, answer with
        | Response.OneOf, Answer.Choose key -> knownOption decision key
        | Response.ManyOf, Answer.ChooseMany [] -> Error(LedgerError.InvalidAnswer "choose at least one option")
        | Response.ManyOf, Answer.ChooseMany keys ->
            if List.distinct keys <> keys then
                Error(LedgerError.InvalidAnswer "an option is chosen twice")
            else
                keys |> List.map (knownOption decision) |> all
        | Response.Text, Answer.Text text when text.Trim() = "" -> Error(LedgerError.InvalidAnswer "the text is empty")
        | Response.Text, Answer.Text text when text.Length > MaxBody ->
            Error(LedgerError.InvalidAnswer("the text is longer than " + string MaxBody + " characters"))
        | Response.Text, Answer.Text _
        | Response.YesNo, Answer.Confirm _ -> Ok()
        | response, _ -> Error(LedgerError.InvalidAnswer("the decision asks for " + string response))

    let private validateOpen (request: OpenRequest) : Result<unit, LedgerError> =
        all
            [
                name "the key" request.Key.Value
                text "the question" MaxText request.Question
                body "the context" request.Context
                validateScope request.Scope
                items "anchors" request.Anchors
                request.Anchors |> List.map validateAnchor |> all
                validateOrigin request.Origin
            ]

    let private validateFinding (decision: DecisionRecord) (finding: Finding) : Result<unit, LedgerError> =
        all
            [
                name "a finding's id" finding.Id.Value
                text "a finding's text" MaxBody finding.Text
                items "pieces of evidence" finding.Evidence
                finding.Evidence
                |> List.map (fun e -> all [ text "evidence's label" MaxText e.Label; body "evidence" e.Text ])
                |> all
                (match finding.Option with
                 | Some key -> knownOption decision key
                 | None -> Ok())
                (match finding.Criterion with
                 | Some key when not (decision.Criteria |> List.exists (fun c -> c.Key = key)) ->
                     invalid ("no criterion has the key " + key.Value)
                 | _ -> Ok())
            ]

    /// The machine's `Handle`, before stamping: the events a command appends in a state, or why it is
    /// refused. Settling, reopening, discarding, superseding, promoting and writing why need a person.
    let decide (state: DecisionState) (command: LedgerCommand) : Result<DecisionEvent list, LedgerError> =
        match command.Op with
        | LedgerOp.Open request ->
            let id = Hash.decisionId request.Scope request.Key

            if id <> command.Decision then
                invalid (
                    "the id of this scope and key is "
                    + id.Value
                    + ", not "
                    + command.Decision.Value
                )
            else
                match state.Decision with
                | None ->
                    validateOpen request
                    |> Result.bind (fun () ->
                        let opening =
                            {
                                Key = request.Key
                                Question = request.Question
                                Context = request.Context
                                Response = request.Response
                                Scope = request.Scope
                                Anchors = request.Anchors
                                By = command.Actor
                                Origin = request.Origin
                            }

                        appendOptions [] request.Options
                        |> Result.bind (fun options ->
                            appendCriteria [] request.Criteria
                            |> Result.map (fun criteria -> DecisionEvent.Opened opening :: options @ criteria)))
                | Some decision ->
                    let o = decision.Opening

                    if
                        o.Key <> request.Key
                        || o.Question <> request.Question
                        || o.Context <> request.Context
                        || o.Response <> request.Response
                    then
                        Error(LedgerError.QuestionFrozen decision.Id)
                    else
                        // The same opening again: append the options and criteria it lacks.
                        appendOptions decision.Options request.Options
                        |> Result.bind (fun options ->
                            appendCriteria decision.Criteria request.Criteria
                            |> Result.map (fun criteria -> options @ criteria))
                        |> Result.bind (fun events ->
                            if List.isEmpty events then
                                Ok []
                            else
                                isOpen decision |> Result.map (fun () -> events))
        | LedgerOp.AppendOption opt ->
            opened state command
            |> Result.bind (fun decision ->
                appendOptions decision.Options [ opt ]
                |> Result.bind (fun events ->
                    if List.isEmpty events then
                        Ok []
                    else
                        isOpen decision |> Result.map (fun () -> events)))
        | LedgerOp.AppendCriterion criterion ->
            opened state command
            |> Result.bind (fun decision ->
                appendCriteria decision.Criteria [ criterion ]
                |> Result.bind (fun events ->
                    if List.isEmpty events then
                        Ok []
                    else
                        isOpen decision |> Result.map (fun () -> events)))
        | LedgerOp.Suggest(answer, rationale) ->
            opened state command
            |> Result.bind (fun decision ->
                all [ isOpen decision; fits decision answer; body "the rationale" rationale ]
                |> Result.map (fun () ->
                    [
                        DecisionEvent.Suggested
                            {
                                Answer = answer
                                Rationale = rationale
                                By = command.Actor
                            }
                    ]))
        | LedgerOp.AddFinding finding ->
            opened state command
            |> Result.bind (fun decision ->
                match decision.Findings |> List.tryFind (fun e -> e.Finding.Id = finding.Id) with
                | Some entry when entry.Finding = finding -> Ok []
                | Some _ -> Error(LedgerError.FindingTaken finding.Id)
                | None ->
                    all
                        [
                            isOpen decision
                            (if finding.By = command.Actor then
                                 Ok()
                             else
                                 invalid "a finding is by the command's actor")
                            validateFinding decision finding
                        ]
                    |> Result.map (fun () -> [ DecisionEvent.FindingAdded finding ]))
        | LedgerOp.SettleFinding(id, status) ->
            opened state command
            |> Result.bind (fun decision ->
                match decision.Findings |> List.tryFind (fun e -> e.Finding.Id = id) with
                | None -> Error(LedgerError.UnknownFinding id)
                | Some entry when entry.Status <> FindingStatus.Open -> Error(LedgerError.FindingNotOpen id)
                | Some _ when status = FindingStatus.Open ->
                    invalid "a finding settles as confirmed, refuted or withdrawn"
                | Some entry ->
                    // Confirming or refuting judges the evidence: people only. A finding is withdrawn by
                    // its author or by a person.
                    let allowed =
                        match status with
                        | FindingStatus.Withdrawn when entry.Finding.By = command.Actor -> Ok()
                        | _ -> person command |> Result.map ignore

                    all [ allowed; isOpen decision ]
                    |> Result.map (fun () -> [ DecisionEvent.FindingSettled(id, status) ]))
        | LedgerOp.Settle(answer, note, revision) ->
            person command
            |> Result.bind (fun user ->
                opened state command
                |> Result.bind (fun decision ->
                    all
                        [
                            isOpen decision
                            fits decision answer
                            optionalBody "the note" note
                            (if revision < 0 then
                                 invalid "a draft revision is 0 or more"
                             elif revision > generation decision then
                                 invalid (
                                     "draft revision "
                                     + string revision
                                     + " is above the latest draft's generation, "
                                     + string (generation decision)
                                 )
                             else
                                 Ok())
                        ]
                    |> Result.map (fun () ->
                        [
                            DecisionEvent.Settled(
                                {
                                    Answer = answer
                                    By = user
                                    Note = note
                                },
                                revision
                            )
                        ])))
        | LedgerOp.SetWhy why ->
            person command
            |> Result.bind (fun user ->
                opened state command
                |> Result.bind (fun decision ->
                    all [ live decision; text "why" MaxBody why ]
                    |> Result.map (fun () -> [ DecisionEvent.WhySet { Text = why; By = user } ])))
        | LedgerOp.Promote repo ->
            person command
            |> Result.bind (fun _ ->
                opened state command
                |> Result.bind (fun decision ->
                    match decision.Scope with
                    | Scope.Repo _ -> Error(LedgerError.NotPromotable "it is a repository decision already")
                    | Scope.Session _ ->
                        all [ live decision; validateRepo repo ]
                        |> Result.map (fun () -> [ DecisionEvent.Promoted(Scope.Repo repo) ])))
        | LedgerOp.Reopen reason ->
            person command
            |> Result.bind (fun user ->
                opened state command
                |> Result.bind (fun decision ->
                    all
                        [
                            inStatus [ DecisionStatus.Settled ] decision
                            optionalBody "the reason" reason
                        ]
                    |> Result.map (fun () -> [ DecisionEvent.Reopened(user, reason) ])))
        | LedgerOp.Supersede by ->
            person command
            |> Result.bind (fun _ ->
                opened state command
                |> Result.bind (fun decision ->
                    all
                        [
                            live decision
                            (if by = decision.Id then
                                 invalid "a decision does not supersede itself"
                             else
                                 Ok())
                        ]
                    |> Result.map (fun () -> [ DecisionEvent.Superseded by ])))
        | LedgerOp.Discard ->
            person command
            |> Result.bind (fun user ->
                opened state command
                |> Result.bind (fun decision ->
                    live decision |> Result.map (fun () -> [ DecisionEvent.Discarded user ])))
        | LedgerOp.DraftWhy(draft, why) ->
            opened state command
            |> Result.bind (fun decision ->
                match decision.Drafts |> List.tryFind (fun d -> d.Generation = draft) with
                | Some existing when existing.Text = why -> Ok []
                | Some _ -> Error(LedgerError.DraftTaken draft)
                | None ->
                    let next = generation decision + 1

                    all
                        [
                            (match command.Actor with
                             | Actor.Person _ -> person command |> Result.map ignore
                             | Actor.Agent _ -> Ok())
                            live decision
                            (if draft = next then
                                 Ok()
                             else
                                 invalid ("the next draft's generation is " + string next))
                            text "the drafted why" MaxBody why
                        ]
                    |> Result.map (fun () -> [ DecisionEvent.WhyDrafted(draft, why) ]))
        | LedgerOp.Reanchor anchors ->
            anchorer command
            |> Result.bind (fun () ->
                opened state command
                |> Result.bind (fun decision ->
                    all
                        [
                            live decision
                            items "anchors" anchors
                            all (List.map validateCodeSpan anchors)
                        ]
                    |> Result.bind (fun () ->
                        let byPerson =
                            match command.Actor with
                            | Actor.Person _ -> true
                            | Actor.Agent _ -> false

                        match moves byPerson decision anchors with
                        | Error e -> Error e
                        | Ok [] -> Ok []
                        | Ok moved -> Ok [ DecisionEvent.Reanchored(List.map snd moved) ])))
        | LedgerOp.LoseAnchor anchor ->
            anchorer command
            |> Result.bind (fun () ->
                opened state command
                |> Result.bind (fun decision ->
                    all [ live decision; validateCodeSpan anchor ]
                    |> Result.bind (fun () ->
                        if List.contains anchor decision.Lost then
                            Ok []
                        elif List.contains anchor decision.Anchors then
                            Ok [ DecisionEvent.AnchorLost anchor ]
                        else
                            invalid ("the anchor " + string anchor + " is not a current anchor of the decision"))))
        | LedgerOp.ResolveConflict(chosen, rejected) ->
            person command
            |> Result.bind (fun user ->
                opened state command
                |> Result.bind (fun decision ->
                    inStatus [ DecisionStatus.Conflicted ] decision
                    |> Result.bind (fun () ->
                        let candidates = decision.Conflict |> List.map _.Event
                        let named = chosen :: rejected

                        if List.distinct named <> named then
                            invalid "a candidate is named twice"
                        elif not (List.contains chosen candidates) then
                            invalid ("no candidate of the conflict is " + chosen.Value)
                        elif Set.ofList named <> Set.ofList candidates then
                            invalid "a resolution names every candidate: the chosen one, and the others as rejected"
                        else
                            Ok [ DecisionEvent.ConflictResolved(chosen, rejected, user) ])))

    /// The state after one event of a decision, sent by the principal `by`. Total: it accepts every
    /// event any version decided. `Reanchored` and `AnchorLost` change only code spans (version 1 could
    /// store others; they change nothing); `ConflictResolved` changes nothing here: `evolve` puts
    /// the chosen settlement in force (T302c), as it settles concurrent settlements from the history.
    let apply (decision: DecisionId) (by: string) (state: DecisionState) (event: DecisionEvent) : DecisionState =
        let state = { state with Seq = state.Seq + 1L }

        let update (change: DecisionRecord -> DecisionRecord) =
            { state with
                Decision = state.Decision |> Option.map change
            }

        match event with
        | DecisionEvent.Opened opening ->
            match state.Decision with
            | Some _ -> state
            | None ->
                { state with
                    Decision =
                        Some
                            {
                                Id = decision
                                Opening = opening
                                Scope = opening.Scope
                                Options = []
                                Criteria = []
                                Suggestions = []
                                Findings = []
                                Status = DecisionStatus.Open
                                Settlement = None
                                SettledSeq = None
                                Why = None
                                Drafts = []
                                AdoptedDraft = None
                                SupersededBy = None
                                Anchors = opening.Anchors
                                Lost = []
                                Conflict = []
                            }
                }
        | DecisionEvent.OptionAppended opt ->
            update (fun d ->
                if d.Options |> List.exists (fun o -> o.Key = opt.Key) then
                    d
                else
                    { d with Options = d.Options @ [ opt ] })
        | DecisionEvent.CriterionAppended criterion ->
            update (fun d ->
                if d.Criteria |> List.exists (fun c -> c.Key = criterion.Key) then
                    d
                else
                    { d with
                        Criteria = d.Criteria @ [ criterion ]
                    })
        | DecisionEvent.Suggested suggestion ->
            update (fun d ->
                { d with
                    Suggestions = d.Suggestions @ [ suggestion ]
                })
        | DecisionEvent.FindingAdded finding ->
            update (fun d ->
                if d.Findings |> List.exists (fun e -> e.Finding.Id = finding.Id) then
                    d
                else
                    { d with
                        Findings =
                            d.Findings
                            @ [
                                {
                                    Finding = finding
                                    Status = FindingStatus.Open
                                }
                            ]
                    })
        | DecisionEvent.FindingSettled(id, status) ->
            update (fun d ->
                { d with
                    Findings =
                        d.Findings
                        |> List.map (fun e -> if e.Finding.Id = id then { e with Status = status } else e)
                })
        | DecisionEvent.Settled(settlement, revision) ->
            update (fun d ->
                { d with
                    Status = DecisionStatus.Settled
                    Settlement = Some settlement
                    SettledSeq = Some state.Seq
                    // A person settling (again) reviewed the decision as the code is: the code spans lost by
                    // then are no longer its anchors, so it is not stale (T301i).
                    Anchors = d.Anchors |> List.filter (fun a -> not (List.contains a d.Lost))
                    Lost = []
                    // Only a draft that exists at this point of the fold is adopted: a settlement whose
                    // revision names no draft yet (v1 allowed it) never adopts one written after it.
                    AdoptedDraft =
                        if d.Drafts |> List.exists (fun draft -> draft.Generation = revision) then
                            Some revision
                        else
                            None
                })
        | DecisionEvent.WhySet why -> update (fun d -> { d with Why = Some why })
        | DecisionEvent.Promoted scope -> update (fun d -> { d with Scope = scope })
        | DecisionEvent.Reopened _ ->
            update (fun d ->
                { d with
                    Status = DecisionStatus.Open
                    Settlement = None
                    SettledSeq = None
                    AdoptedDraft = None
                })
        | DecisionEvent.Superseded by ->
            update (fun d ->
                { d with
                    Status = DecisionStatus.Superseded
                    SupersededBy = Some by
                })
        | DecisionEvent.Discarded _ ->
            update (fun d ->
                { d with
                    Status = DecisionStatus.Discarded
                })
        | DecisionEvent.WhyDrafted(generation, text) ->
            update (fun d ->
                if d.Drafts |> List.exists (fun draft -> draft.Generation = generation) then
                    d
                else
                    { d with
                        Drafts =
                            d.Drafts
                            @ [
                                {
                                    Generation = generation
                                    Text = text
                                    By = by
                                }
                            ]
                            |> List.sortBy _.Generation
                    })
        | DecisionEvent.Reanchored anchors ->
            update (fun d ->
                // A person's reanchoring also restores lost spans (`movesOf`); the reactor's never does.
                match movesOf (isPersonId by) d anchors with
                | [], _ -> d
                | moved, _ ->
                    { d with
                        Anchors =
                            d.Anchors
                            |> List.map (fun a ->
                                match moved |> List.tryFind (fun (from, _) -> from = a) with
                                | Some(_, target) -> target
                                | None -> a)
                        Lost =
                            d.Lost
                            |> List.filter (fun a -> not (List.exists (fun (from, _) -> from = a) moved))
                    })
        | DecisionEvent.AnchorLost anchor ->
            update (fun d ->
                match anchor with
                | Anchor.CodeSpan _ when List.contains anchor d.Anchors && not (List.contains anchor d.Lost) ->
                    { d with Lost = d.Lost @ [ anchor ] }
                | _ -> d)
        | DecisionEvent.ConflictResolved _ -> state

    /// The candidate a settled or resolved event stands for: its settlement, or the one the resolution chose.
    let private candidateOf (history: DecisionHistory) (hash: EventHash) : Candidate option =
        match history.Settlements.TryFind hash with
        | Some candidate -> Some candidate
        | None -> history.Resolutions.TryFind hash |> Option.bind history.Settlements.TryFind

    /// Where the settlements leave a decision after an event that changes them (`History.changesSettlement`),
    /// from the history (T302c, D9): the latest settled, reopened and resolved events are those no other of
    /// them follows. Without a settlement among them the decision is open; with settlements of one answer
    /// it is settled (a merge with the same answer keeps the settlement in force); with different answers,
    /// conflicted. An event concurrent with a discard or supersession leaves the decision ended. `before`
    /// is the record before the event, `after` the event's own fold (`apply`), `seq` the event's.
    let private settle
        (before: DecisionRecord)
        (after: DecisionRecord)
        (seq: int64)
        (history: DecisionHistory)
        (stored: StoredEvent)
        : DecisionRecord * DecisionHistory =
        let ancestors = History.ancestorsIn history.Parents stored.Hash

        let history =
            { history with
                Latest =
                    (history.Latest |> List.filter (fun h -> not (ancestors.Contains h)))
                    @ [ stored.Hash ]
            }

        // An event concurrent with a discard or supersession leaves the decision ended (its settlements are
        // still folded, so any order gives the same record).
        let ended =
            match history.Ended with
            | Some ended when not (ancestors.Contains ended) -> Some before.Status
            | _ -> None

        let record, history =
            let candidates =
                history.Latest |> List.choose (candidateOf history) |> List.distinctBy _.Event

            match candidates |> List.map _.Settlement.Answer |> List.distinct with
            | [] ->
                { after with
                    Status = DecisionStatus.Open
                    Settlement = None
                    SettledSeq = None
                    AdoptedDraft = None
                    Conflict = []
                },
                history
            | [ _ ] ->
                let inForce =
                    if before.Status = DecisionStatus.Settled then
                        candidates
                        |> List.tryFind (fun c ->
                            before.SettledSeq.IsSome && history.InForce.TryFind c.Event = before.SettledSeq)
                    else
                        None

                match inForce with
                | Some _ ->
                    { after with
                        Status = DecisionStatus.Settled
                        Settlement = before.Settlement
                        SettledSeq = before.SettledSeq
                        AdoptedDraft = before.AdoptedDraft
                        Conflict = []
                    },
                    history
                | None ->
                    let named =
                        match stored.Event with
                        | DecisionEvent.ConflictResolved(chosen, _, _) -> Some chosen
                        | DecisionEvent.Settled _ -> Some stored.Hash
                        | _ -> None

                    let chosen =
                        named
                        |> Option.bind (fun hash -> candidates |> List.tryFind (fun c -> c.Event = hash))
                        |> Option.defaultWith (fun () -> candidates |> List.maxBy _.Seq)

                    // A settlement is delivered where it is first put in force: at its own event, or at the
                    // resolution or reopening that put it in force (the state there has it).
                    let deliveredAt, history =
                        match history.InForce.TryFind chosen.Event with
                        | Some at -> at, history
                        | None ->
                            seq,
                            { history with
                                InForce = history.InForce.Add(chosen.Event, seq)
                            }

                    { after with
                        Status = DecisionStatus.Settled
                        Settlement = Some chosen.Settlement
                        SettledSeq = Some deliveredAt
                        AdoptedDraft =
                            if after.Drafts |> List.exists (fun d -> d.Generation = chosen.DraftRevision) then
                                Some chosen.DraftRevision
                            else
                                None
                        Conflict = []
                    },
                    history
            | _ ->
                { after with
                    Status = DecisionStatus.Conflicted
                    Settlement = None
                    SettledSeq = None
                    AdoptedDraft = None
                    Conflict = candidates |> List.sortBy _.Seq
                },
                history

        match ended with
        | Some status -> { record with Status = status }, history
        | None -> record, history

    // ---- The convergent anchor fold (T302h, G2) -----------------------------------------------------

    /// The slots of a record whose history is unknown (a state read from JSON): its anchors, the lost ones lost.
    let private slotsOf (record: DecisionRecord) : AnchorSlot list =
        record.Anchors
        |> List.map (fun a ->
            if List.contains a record.Lost then
                AnchorSlot.Lost(a, None)
            else
                AnchorSlot.Current(a, None))

    /// A record with the anchors slots leave: the current and lost ones, in the opening's order.
    let private withSlots (slots: AnchorSlot list) (record: DecisionRecord) : DecisionRecord =
        { record with
            Anchors =
                slots
                |> List.choose (fun slot ->
                    match slot with
                    | AnchorSlot.Current(a, _)
                    | AnchorSlot.Lost(a, _) -> Some a
                    | AnchorSlot.Dropped _ -> None)
            Lost =
                slots
                |> List.choose (fun slot ->
                    match slot with
                    | AnchorSlot.Lost(a, _) -> Some a
                    | _ -> None)
        }

    /// Whether the event `later` follows the event `earlier` (`None`: the opening, which every event follows).
    let private follows
        (parents: Map<EventHash, EventHash list>)
        (later: EventHash option)
        (earlier: EventHash option)
        : bool =
        match later, earlier with
        | None, _ -> false
        | Some _, None -> true
        | Some l, Some e -> l <> e && (History.ancestorsIn parents l).Contains e

    let private slotOrder (slot: AnchorSlot) =
        (slot.At |> Option.map _.Value |> Option.defaultValue ""), string slot

    /// One slot as branches leave it: the latest change of it, if one follows every other; of concurrent
    /// changes, a drop, else a loss, else a move, each the one of the lowest event hash. A span lost on any
    /// branch stays lost unless a change that follows the loss (a person's reanchoring) restored it.
    let private mergeSlot (parents: Map<EventHash, EventHash list>) (entries: AnchorSlot list) : AnchorSlot =
        let entries = List.distinct entries

        let latest =
            entries
            |> List.filter (fun e -> not (entries |> List.exists (fun o -> follows parents o.At e.At)))

        let first (slots: AnchorSlot list) = slots |> List.minBy slotOrder

        let dropped =
            latest
            |> List.filter (fun slot ->
                match slot with
                | AnchorSlot.Dropped _ -> true
                | _ -> false)

        let lost =
            latest
            |> List.filter (fun slot ->
                match slot with
                | AnchorSlot.Lost _ -> true
                | _ -> false)

        match latest with
        | [ one ] -> one
        | [] -> first entries
        | _ when not dropped.IsEmpty -> first dropped
        | _ when not lost.IsEmpty -> first lost
        | several -> first several

    /// The slots of several branches merged, slot by slot (`mergeSlot`).
    let private mergeSlots
        (parents: Map<EventHash, EventHash list>)
        (branches: AnchorSlot list list)
        : AnchorSlot list =
        match List.distinct branches with
        | [] -> []
        | [ one ] -> one
        | several ->
            let width = several |> List.map List.length |> List.min

            [
                for i in 0 .. width - 1 -> mergeSlot parents (several |> List.map (fun branch -> branch[i]))
            ]

    /// The slots after one event, from the slots its parents leave (`record`: the state before it, for its
    /// opening and for which spans a reanchoring moves): as `apply` changes `Anchors` and `Lost`.
    let private stepSlots (record: DecisionRecord option) (stored: StoredEvent) (slots: AnchorSlot list) =
        let at = Some stored.Hash

        match stored.Event, record with
        | DecisionEvent.Opened opening, None -> opening.Anchors |> List.map (fun a -> AnchorSlot.Current(a, None))
        | DecisionEvent.Settled _, Some _ ->
            slots
            |> List.map (fun slot ->
                match slot with
                | AnchorSlot.Lost _ -> AnchorSlot.Dropped at
                | _ -> slot)
        | DecisionEvent.Reanchored anchors, Some record ->
            let moved, _ = movesOf (isPersonId stored.By) (withSlots slots record) anchors

            slots
            |> List.map (fun slot ->
                match slot with
                | AnchorSlot.Current(a, _)
                | AnchorSlot.Lost(a, _) ->
                    match moved |> List.tryFind (fun (from, _) -> from = a) with
                    | Some(_, target) -> AnchorSlot.Current(target, at)
                    | None -> slot
                | AnchorSlot.Dropped _ -> slot)
        | DecisionEvent.AnchorLost(Anchor.CodeSpan _ as anchor), Some _ ->
            slots
            |> List.map (fun slot ->
                match slot with
                | AnchorSlot.Current(a, _) when a = anchor -> AnchorSlot.Lost(a, at)
                | _ -> slot)
        | _ -> slots

    /// The machine's `Evolve`: the event's fold (`apply`), its place in the history (its hash becomes the
    /// head, and replaces its parents among the heads), and where the settlements leave the decision when
    /// it changes them (`settle`): a concurrent `Settled` with another answer makes it `Conflicted`, and
    /// `ConflictResolved` puts the chosen settlement in force (T302c).
    let evolve (state: DecisionState) (stored: StoredEvent) : DecisionState =
        let next = apply stored.Decision stored.By state stored.Event
        let parents = stored.Parents

        let heads =
            stored.Hash
            :: (state.Heads |> List.filter (fun h -> not (List.contains h parents)))
            |> List.sortBy _.Value

        // The anchors' slots after the event, from those its parents leave (T302h, G2); a state read from
        // JSON does not know them, and its record stands for them.
        let graph = state.History.Parents.Add(stored.Hash, parents)

        let before =
            match parents |> List.choose state.History.Slots.TryFind with
            | found when found.Length = parents.Length -> mergeSlots graph found
            | _ -> state.Decision |> Option.map slotsOf |> Option.defaultValue []

        let forked =
            state.History.Forked
            || List.sortBy (fun (h: EventHash) -> h.Value) parents <> state.Heads

        let history =
            let history =
                { state.History with
                    Parents = graph
                    Slots = state.History.Slots.Add(stored.Hash, stepSlots state.Decision stored before)
                    Forked = forked
                }

            match stored.Event with
            | DecisionEvent.Settled(settlement, revision) ->
                { history with
                    Settlements =
                        history.Settlements.Add(
                            stored.Hash,
                            {
                                Event = stored.Hash
                                Seq = next.Seq
                                Settlement = settlement
                                DraftRevision = revision
                                At = stored.At
                            }
                        )
                }
            | DecisionEvent.ConflictResolved(chosen, _, _) ->
                { history with
                    Resolutions = history.Resolutions.Add(stored.Hash, chosen)
                }
            | DecisionEvent.Discarded _
            | DecisionEvent.Superseded _ ->
                { history with
                    Ended = Some stored.Hash
                }
            | _ -> history

        let folded =
            { next with
                Head = Some stored.Hash
                Heads = heads
                History = history
            }

        // Of two concurrent ends (a discard and a supersession on two branches), the one with the lower hash
        // stands, whichever is folded last; an end that follows another replaces it, as in a chain.
        let concurrentEnd =
            match stored.Event, state.History.Ended with
            | (DecisionEvent.Discarded _ | DecisionEvent.Superseded _), Some ended ->
                let ancestors = History.ancestorsIn history.Parents stored.Hash
                ended.Value < stored.Hash.Value && not (ancestors.Contains ended)
            | _ -> false

        let result =
            match state.Decision, next.Decision with
            | Some _, Some _ when concurrentEnd ->
                { folded with
                    Decision = state.Decision
                    History =
                        { history with
                            Ended = state.History.Ended
                        }
                }
            | Some before, Some after when History.changesSettlement stored.Event ->
                let record, history = settle before after next.Seq history stored

                { folded with
                    Decision = Some record
                    History = history
                }
            | _ -> folded

        // Once the history forked, the anchors are the merge of the heads' slots, whichever order the events
        // were folded in (T302h, G2); a chain folds as `apply` does, as in version 1.
        match result.Decision with
        | Some record when forked ->
            match heads |> List.choose result.History.Slots.TryFind with
            | found when found.Length = heads.Length ->
                { result with
                    Decision = Some(withSlots (mergeSlots result.History.Parents found) record)
                }
            | _ -> result
        | _ -> result

    /// What a command appends: `decide`'s events stored in a chain after the state's heads (all of them:
    /// the first event merges a fork, T302c), with the command's sender and time.
    let handle (state: DecisionState) (command: LedgerCommand) : Result<StoredEvent list, LedgerError> =
        decide state command
        |> Result.map (Hash.follow state.Heads command.Decision command.By command.At)

    let private deliver (stream: string) (decision: DecisionRecord) : LedgerIntent list =
        match decision.Opening.Origin, decision.SettledSeq with
        | Origin.Direct, _
        | _, None -> []
        | origin, Some seq -> [ LedgerIntent.Deliver(origin, { Stream = stream; Seq = seq }) ]

    /// The machine's `React` for a decision on the stream named `stream` (`state` is the state after the event,
    /// so its `Seq` is the event's): a settlement goes to where the decision came from when this event put it
    /// in force (a settlement, or a resolution or reopening that put one in force the origin never got); an
    /// opening or a reopening that leaves it open asks there, a discard or a supersession withdraws the
    /// question (T301d). Nothing while it is conflicted (T302c, D11), and nothing for decisions opened
    /// directly.
    let react (stream: string) (state: DecisionState) (stored: StoredEvent) : LedgerIntent list =
        let at: LedgerRef = { Stream = stream; Seq = state.Seq }

        match stored.Event, state.Decision with
        | _, Some { Opening = { Origin = Origin.Direct } } -> []
        | _, Some { Status = DecisionStatus.Conflicted } -> []
        | DecisionEvent.Settled _, Some decision
        | DecisionEvent.ConflictResolved _, Some decision
        | DecisionEvent.Reopened _, Some decision when
            decision.Status = DecisionStatus.Settled && decision.SettledSeq = Some state.Seq
            ->
            deliver stream decision
        | DecisionEvent.Opened _, Some decision -> [ LedgerIntent.Ask(decision.Opening.Origin, at) ]
        | DecisionEvent.Reopened _, Some decision when decision.Status = DecisionStatus.Open ->
            [ LedgerIntent.Ask(decision.Opening.Origin, at) ]
        | DecisionEvent.Discarded _, Some decision ->
            [ LedgerIntent.Withdraw(decision.Opening.Origin, at, "discarded") ]
        | DecisionEvent.Superseded by, Some decision ->
            [
                LedgerIntent.Withdraw(decision.Opening.Origin, at, "superseded by " + by.Value)
            ]
        | _ -> []

    /// The machine's `Recover`: the delivery of the settlement in force, again (delivery is keyed by
    /// the settled event, so it happens once).
    let recover (stream: string) (state: DecisionState) : LedgerIntent list =
        match state.Decision with
        | Some decision when decision.Status = DecisionStatus.Settled -> deliver stream decision
        | _ -> []

    /// The state of a decision: the fold of its stored events.
    let replay (events: StoredEvent list) : DecisionState = List.fold evolve initial events

    /// Whether an actor is a person: tagged so, with a `user:` principal id.
    let isPerson (actor: Actor) : bool =
        match actor with
        | Actor.Person user -> isPersonId user.Value
        | Actor.Agent _ -> false
