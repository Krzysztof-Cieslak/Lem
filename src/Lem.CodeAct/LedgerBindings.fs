namespace Lem.CodeAct

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Kernel
open Lem.Interpreters
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Ledger
open Lem.Ledger.Host

/// What a session's cells ask of the decision ledger (spec §12.6, T301e: `lem.ledger.*`). There is no
/// settle: only people settle, over the client protocol (`ledger/settle`) or the CLI.
[<RequireQualifiedAccess>]
type LedgerCall =
    /// The decisions relevant to a query (`LedgerIndex.relevant`: anchors, path prefixes, topics, words).
    | Relevant of LedgerQuery
    /// The settled decisions that answer a check (`LedgerIndex.check`: an exact key or code-span digest), and
    /// the conflicted ones (T302f), which have no answer until a person resolves them.
    | Check of CheckQuery
    /// Opens a decision for people (idempotent per scope and key); nothing is delivered to the session.
    | Open of OpenRequest
    /// Opens a decision for the session that asks (its origin) and opens the session's `ledger.decision`
    /// request for it (T301d's `Delivery.askOpen`), so the turn can end waiting for it. When the decision
    /// opened but the request could not for a transient reason, `LedgerError.AskPending` (T301j): the host
    /// opens it later; when the session refused it, `Unavailable`.
    | Ask of OpenRequest
    | Suggest of decision: DecisionId * answer: Answer * rationale: string
    | AddFinding of decision: DecisionId * finding: Finding
    /// Drafts why: the hands read the next generation (an existing draft's, when one has this text),
    /// and key the command `<caller's key>/<generation>`.
    | DraftWhy of decision: DecisionId * text: string

    override this.ToString() =
        match this with
        | Relevant _ -> "relevant"
        | Check q -> "check " + string q
        | Open request -> "open " + string request
        | Ask request -> "ask " + string request
        | Suggest(decision, answer, _) -> "suggest " + string answer + " for " + decision.Value
        | AddFinding(decision, finding) -> "add finding " + finding.Id.Value + " to " + decision.Value
        | DraftWhy(decision, _) -> "draft why for " + decision.Value

/// What the ledger answered a call.
[<RequireQualifiedAccess>]
type LedgerReply =
    | Decisions of DecisionList
    /// The decision as it is after the call.
    | Decision of DecisionRecord

    override this.ToString() =
        match this with
        | Decisions list -> string list
        | Decision record -> string record

/// Reads a file of the session's workspace now, by its repo-relative path: `Ok None` when there is none, an
/// error when it cannot be read (T301i: the lazy check of code spans).
type WorkspaceFiles<'R> = string -> Eff<'R, Result<string option, string>>

/// The decision ledger as a session's hands reach it (T301e): a capability of the hands, like their agents,
/// so a recording journals what it answered and replay answers from the journal without a ledger.
[<NoEquality; NoComparison>]
type LedgerHands<'K> =
    {
        /// Whether the host keeps a ledger: the `ledger` bindings are declared only then.
        Enabled: bool
        /// Sends a call to the ledger as `caller` (an agent, its principal and the call's key).
        Call: LedgerCaller -> LedgerCall -> Eff<'K, Result<LedgerReply, LedgerError>>
    }

    override this.ToString() =
        if this.Enabled then "ledger" else "no ledger"

[<RequireQualifiedAccess>]
module LedgerHands =
    /// Hands without a ledger: no `ledger` bindings.
    let none<'K> : LedgerHands<'K> =
        {
            Enabled = false
            Call = fun _ _ -> EffResult.error (LedgerError.Unavailable "this session's host keeps no ledger")
        }

    /// `LedgerError.AskPending` for a decision opened for `session` whose request could not open for a transient
    /// reason (T301j), traced as a warning: the decision's `Ask` intent or `Delivery.recover` opens it later.
    let private askPending<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (session: string)
        (decision: DecisionId)
        (reason: string)
        : Eff<'R, Result<LedgerReply, LedgerError>> =
        Trace.warning
            "ledger.ask-pending"
            [
                Attr.text "decision" decision.Value
                Attr.text "session" session
                Attr.text "reason" reason
            ]
        |> Eff.map (fun () -> Error(LedgerError.AskPending(decision, reason)))

    /// The decision as it is now, after an append.
    let private after<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (decision: DecisionId)
        (appended: Eff<'R, Result<Lem.Ledger.Appended, LedgerError>>)
        : Eff<'R, Result<LedgerReply, LedgerError>> =
        eff {
            match! appended with
            | Error e -> return Error e
            | Ok _ ->
                match! LedgerService.get service decision with
                | Ok { Decision = Some record } -> return Ok(LedgerReply.Decision record)
                | Ok _ -> return Error(LedgerError.UnknownDecision decision)
                | Error e -> return Error e
        }

    /// Whether a path is a plain repo-relative one (`/`-separated, no `..`, not absolute): the only ones the
    /// lazy check reads.
    let private plain (path: string) : bool =
        path <> ""
        && path[0] <> '/'
        && not (path.Contains '\\')
        && not (path.Contains ':')
        && path.Split('/') |> Array.forall (fun s -> s <> "" && s <> "..")

    /// What a lazy check of the workspace now finds for a decision's current code spans that are not lost
    /// (T301i, read-only): each fresh, moved or stale (`Anchors.followSpan` against the file now; a file
    /// that is gone is stale). Spans in files that cannot be read, or outside the workspace, are left out.
    let checkSpans<'R>
        (files: WorkspaceFiles<'R>)
        (cache: System.Collections.Generic.Dictionary<string, Result<string array option, string>>)
        (record: DecisionRecord)
        : Eff<'R, AnchorCheck list> =
        eff {
            let checks = ResizeArray<AnchorCheck>()

            for anchor in record.Anchors do
                match anchor with
                | Anchor.CodeSpan(path, span, digest) when plain path && not (List.contains anchor record.Lost) ->
                    let! now =
                        match cache.TryGetValue path with
                        | true, known -> Eff.ret known
                        | _ ->
                            files path
                            |> Eff.map (fun read ->
                                // Each file read and split once for all the spans in it.
                                let split = read |> Result.map (Option.map Anchors.lines)
                                cache[path] <- split
                                split)

                    match now with
                    | Error _ -> ()
                    | Ok split ->
                        let followed =
                            match split with
                            | None -> Followed.Lost
                            | Some now -> Anchors.followLines span digest None now

                        let freshness =
                            match followed with
                            | Followed.Unchanged -> Freshness.Fresh
                            | Followed.Moved moved -> Freshness.Moved moved
                            | Followed.Lost -> Freshness.Stale

                        checks.Add
                            {
                                Anchor = anchor
                                Freshness = freshness
                            }
                | _ -> ()

            return List.ofSeq checks
        }

    /// Summaries with their code spans checked against the workspace now (`checkSpans`); a settled decision
    /// with a stale span is stale. Nothing is written: the reactor persists only what turns change.
    let freshen<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (files: WorkspaceFiles<'R>)
        (list: DecisionList)
        : Eff<'R, DecisionList> =
        eff {
            let cache =
                System.Collections.Generic.Dictionary<string, Result<string array option, string>>()

            let summaries = ResizeArray<DecisionSummary>()

            for summary in list.Decisions do
                match LedgerService.recordOf service summary.Id with
                | None -> summaries.Add summary
                | Some record ->
                    let! checks = checkSpans files cache record

                    let stale =
                        summary.Stale
                        || (record.Status = DecisionStatus.Settled
                            && checks |> List.exists (fun c -> c.Freshness = Freshness.Stale))

                    summaries.Add
                        { summary with
                            Checks = checks
                            Stale = stale
                        }

            return { Decisions = List.ofSeq summaries }
        }

    /// Whether a session may see or touch a decision in `scope`: its own session's, or its repository's
    /// (any path prefix in it), by its portable id or an older id it aliases (T302a). Other sessions' and other
    /// repositories' decisions stay hidden.
    let visible (session: string) (repo: LedgerRepo) (scope: Scope) : bool =
        match scope with
        | Scope.Session s -> s = session
        | Scope.Repo r -> LedgerRepo.matches repo r.Repo

    /// `read` reads a decision's state (`LedgerService.get`; tests interleave other commands there). The host's ledger (`LedgerService`) as `session` reaches it, in the repository `repo` (the host's
    /// project's ids, `LedgerRepo`; `LedgerRepo.none`: only the session's own decisions), and its session host for `ask` (a
    /// getter: the host starts the ledger before its sessions). Lists keep only what the session may see;
    /// a call on a decision it may not see is refused as unknown (`UnknownDecision`), revealing nothing.
    let ofServiceWith<'R, 'K when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R> and 'K :> IScope>
        (read: DecisionId -> Eff<'R, Result<DecisionState, LedgerError>>)
        (service: LedgerService<'R>)
        (files: WorkspaceFiles<'R> option)
        (sessions: unit -> SessionHost<'R> option)
        (session: string)
        (repo: LedgerRepo)
        : LedgerHands<'K> =
        let visibleOnly (list: DecisionList) : DecisionList =
            {
                Decisions = list.Decisions |> List.filter (fun d -> visible session repo d.Scope)
            }

        let seen (list: DecisionList) : LedgerReply = LedgerReply.Decisions(visibleOnly list)

        // The decision, if the session may see it.
        let mine (decision: DecisionId) (then': Eff<'R, Result<LedgerReply, LedgerError>>) =
            eff {
                match! read decision with
                | Ok { Decision = Some record } when visible session repo record.Scope -> return! then'
                | _ -> return Error(LedgerError.UnknownDecision decision)
            }

        let opening (request: OpenRequest) (then': Eff<'R, Result<LedgerReply, LedgerError>>) =
            match request.Scope with
            | Scope.Session s when s = session -> then'
            | scope ->
                EffResult.error (LedgerError.Invalid $"a session opens decisions only in its own scope, not {scope}")

        let run (caller: LedgerCaller) (call: LedgerCall) : Eff<'R, Result<LedgerReply, LedgerError>> =
            match call with
            | LedgerCall.Relevant q ->
                match files with
                | None -> EffResult.ok (seen (LedgerService.relevant service q))
                | Some files ->
                    // The stale filter and ranking take the lazy check's findings too: an edit outside a
                    // turn makes a decision stale here before anything is written. With a stale filter,
                    // the index's cap is lifted (stale ones rank last, so the cap would cut them before
                    // the filter) and the limit applies after it.
                    let uncapped (q: LedgerQuery) =
                        match q.Stale with
                        | Some _ ->
                            { q with
                                Stale = None
                                Limit = Some System.Int32.MaxValue
                            }
                        | None -> { q with Stale = None }

                    eff {
                        let! checkedList =
                            freshen service files (visibleOnly (LedgerService.relevant service (uncapped q)))

                        let kept =
                            checkedList.Decisions
                            |> List.filter (fun d -> q.Stale |> Option.forall (fun wanted -> d.Stale = wanted))
                            |> List.sortBy _.Stale
                            |> List.truncate (Option.defaultValue LedgerIndex.DefaultRelevant q.Limit)

                        return Ok(LedgerReply.Decisions { Decisions = kept })
                    }
            | LedgerCall.Check q ->
                match files with
                | None -> EffResult.ok (seen (LedgerService.check service q))
                | Some files ->
                    freshen service files (visibleOnly (LedgerService.check service q))
                    |> Eff.map (LedgerReply.Decisions >> Ok)
            | LedgerCall.Open request ->
                opening
                    request
                    (LedgerService.openDecision service caller request
                     |> EffResult.map LedgerReply.Decision)
            | LedgerCall.Ask request ->
                opening
                    request
                    (eff {
                        match! LedgerService.openDecision service caller request with
                        | Error e -> return Error e
                        | Ok record ->
                            match record.Status, record.Opening.Origin with
                            | DecisionStatus.Open, Origin.Session(asked, _) when asked = session ->
                                // The decision is open for this session. When the request could not open for a
                                // transient reason (no host yet, the session stopped), its `Ask` intent or
                                // `Delivery.recover` at the next start opens it: `AskPending`, never a reason to
                                // ask another way (T301j). A session's refusal refuses those too, so nothing would
                                // ever show the question: `Unavailable`, and the asker asks another way.
                                let pending = askPending session record.Id

                                match sessions () with
                                | None -> return! pending "the host's sessions have not started"
                                | Some host ->
                                    match! Delivery.askOpen host service.Store session record.Id with
                                    | Ok() -> return Ok(LedgerReply.Decision record)
                                    | Error(AskFailure.Stopped reason) -> return! pending reason
                                    | Error(AskFailure.Refused reason) -> return Error(LedgerError.Unavailable reason)
                            | _ -> return Ok(LedgerReply.Decision record)
                    })
            | LedgerCall.Suggest(decision, answer, rationale) ->
                mine decision (after service decision (LedgerService.suggest service caller decision answer rationale))
            | LedgerCall.AddFinding(decision, finding) ->
                mine decision (after service decision (LedgerService.addFinding service caller decision finding))
            | LedgerCall.DraftWhy(decision, text) ->
                eff {
                    match! read decision with
                    | Ok { Decision = Some record } when visible session repo record.Scope ->
                        // A text drafted before (by anyone, at any generation) changes nothing: a cell run
                        // again drafts no second copy, even after other drafts.
                        let generation =
                            match record.Drafts |> List.tryFind (fun d -> d.Text = text) with
                            | Some drafted -> drafted.Generation
                            | None -> Decision.generation record + 1

                        let keyed =
                            { caller with
                                Key =
                                    caller.Key
                                    |> Option.map (fun key ->
                                        key + "/" + string generation + "/" + (Sha256.ofText text).Substring(0, 16))
                            }

                        return! after service decision (LedgerService.draftWhy service keyed decision generation text)
                    | _ -> return Error(LedgerError.UnknownDecision decision)
                }

        {
            Enabled = true
            Call = fun caller call -> LedgerService.within service (run caller call)
        }

    /// The host's ledger as `session` reaches it (`ofServiceWith`, reading decisions with `LedgerService.get`),
    /// its code spans checked lazily against the workspace's `files` when given.
    let ofService<'R, 'K when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R> and 'K :> IScope>
        (service: LedgerService<'R>)
        (files: WorkspaceFiles<'R> option)
        (sessions: unit -> SessionHost<'R> option)
        (session: string)
        (repo: LedgerRepo)
        : LedgerHands<'K> =
        ofServiceWith (LedgerService.get service) service files sessions session repo

/// The JSON of the ledger's calls and answers: what recording journals and replay answers from.
[<RequireQualifiedAccess>]
module LedgerCodecs =
    let check: Codec<CheckQuery> =
        Codec.union "kind" {
            let! byKey =
                Codec.case2
                    "key"
                    (fun scope key -> CheckQuery.Key(scope, key))
                    (Field.required "scope" Codecs.scope)
                    (Field.required "key" Codecs.key)

            and! byDigest =
                Codec.case1 "digest" CheckQuery.Digest (Field.required "digest" Codec.string)

            return
                fun value ->
                    match value with
                    | CheckQuery.Key(scope, key) -> byKey scope key
                    | CheckQuery.Digest digest -> byDigest digest
        }

    let call: Codec<LedgerCall> =
        Codec.union "op" {
            let! relevant =
                Codec.case1 "relevant" LedgerCall.Relevant (Field.required "query" ProtocolCodecs.query)

            and! checking = Codec.case1 "check" LedgerCall.Check (Field.required "check" check)

            and! opening =
                Codec.case1 "open" LedgerCall.Open (Field.required "request" Codecs.openRequest)

            and! asking =
                Codec.case1 "ask" LedgerCall.Ask (Field.required "request" Codecs.openRequest)

            and! suggest =
                Codec.case3
                    "suggest"
                    (fun decision answer rationale -> LedgerCall.Suggest(decision, answer, rationale))
                    (Field.required "decision" Codecs.decisionId)
                    (Field.required "answer" Codecs.answer)
                    (Field.required "rationale" Codec.string)

            and! addFinding =
                Codec.case2
                    "addFinding"
                    (fun decision finding -> LedgerCall.AddFinding(decision, finding))
                    (Field.required "decision" Codecs.decisionId)
                    (Field.required "finding" Codecs.finding)

            and! draftWhy =
                Codec.case2
                    "draftWhy"
                    (fun decision text -> LedgerCall.DraftWhy(decision, text))
                    (Field.required "decision" Codecs.decisionId)
                    (Field.required "text" Codec.string)

            return
                fun value ->
                    match value with
                    | LedgerCall.Relevant q -> relevant q
                    | LedgerCall.Check q -> checking q
                    | LedgerCall.Open request -> opening request
                    | LedgerCall.Ask request -> asking request
                    | LedgerCall.Suggest(decision, answer, rationale) -> suggest decision answer rationale
                    | LedgerCall.AddFinding(decision, finding) -> addFinding decision finding
                    | LedgerCall.DraftWhy(decision, text) -> draftWhy decision text
        }

    let caller: Codec<LedgerCaller> =
        Codec.record {
            let! actor = Codec.field "actor" (fun (c: LedgerCaller) -> c.Actor) Codecs.actor
            and! principal = Codec.field "principal" (fun c -> c.By.Principal) Codec.string
            and! via = Codec.field "via" (fun c -> c.By.Via) Codec.string
            and! key = Codec.optionalField "key" (fun c -> c.Key) Codec.string

            return
                {
                    Actor = actor
                    By = Attribution.create principal via
                    Key = key
                }
        }

    /// A call with its caller: the journal's input.
    let request: Codec<LedgerCaller * LedgerCall> =
        Codec.record {
            let! c = Codec.field "caller" fst caller
            and! l = Codec.field "call" snd call
            return c, l
        }

    let reply: Codec<LedgerReply> =
        Codec.union "kind" {
            let! decisions =
                Codec.case1 "decisions" LedgerReply.Decisions (Field.required "list" ProtocolCodecs.decisionList)

            and! decision =
                Codec.case1 "decision" LedgerReply.Decision (Field.required "decision" Codecs.record)

            return
                fun value ->
                    match value with
                    | LedgerReply.Decisions list -> decisions list
                    | LedgerReply.Decision record -> decision record
        }

    /// What a call came to: the reply, or the ledger's refusal.
    let outcome: Codec<Result<LedgerReply, LedgerError>> =
        Codec.union "result" {
            let! ok = Codec.case1 "ok" Ok (Field.required "reply" reply)
            and! error = Codec.case1 "error" Error (Field.required "error" Codecs.error)

            return
                fun value ->
                    match value with
                    | Ok r -> ok r
                    | Error e -> error e
        }

/// The running cell's side of `lem.ledger.ask` (`SessionKernel`): why a cell cannot end its turn waiting
/// for a request now (no cell runs, or it called `finish`), as an error code and reason; and ending it so.
[<NoEquality; NoComparison>]
type CellAwait =
    {
        Refusal: unit -> (string * string) option
        /// Ends the running cell's turn `NeedInput` on the request; false when no cell can.
        Await: string -> bool
    }

    override _.ToString() = "cell await"

/// A session's ledger as the strategy knows it: the hands' of the current turn, and that turn (the calls'
/// keys derive from the event that started it).
[<Sealed>]
type SessionLedger<'K>() =
    let gate = obj ()
    let mutable hands: LedgerHands<'K> = LedgerHands.none
    let mutable turn: TurnStart option = None

    member _.Hands
        with get () = lock gate (fun () -> hands)
        and set (value: LedgerHands<'K>) = lock gate (fun () -> hands <- value)

    member _.Turn
        with get () = lock gate (fun () -> turn)
        and set (value: TurnStart option) = lock gate (fun () -> turn <- value)

    override _.ToString() = "session ledger"

/// What a cell opens or asks: the decision's question, frozen once opened, and what it starts with.
type LedgerOpening =
    {
        Key: string
        Question: string
        Context: string
        Response: Response
        Anchors: Anchor list
        Options: Opt list
        Criteria: Criterion list
    }

    override this.ToString() = this.Key + ": " + this.Question

/// What a cell searches the ledger for (`ledger.relevant`).
type LedgerSearch =
    {
        Paths: string list
        Topics: string list
        Text: string option
        Statuses: DecisionStatus list
        Limit: int option
        Stale: bool option
    }

    override _.ToString() = "search"

/// A finding a cell adds (`ledger.addFinding`): by the session's agent.
type LedgerFindingInput =
    {
        Id: string
        Text: string
        Evidence: Evidence list
        Option: string option
        Criterion: string option
    }

    override this.ToString() = this.Id + ": " + this.Text

/// The `ledger` bindings of the host bridge (spec §12.6: `lem.ledger`, brokered by the host; T301e):
/// `relevant`, `check`, `open`, `ask`, `suggest`, `addFinding` and `draftWhy`. No settle: only people settle. Results
/// are plain JSON. Every command is keyed `<turn EventRef>/ledger/<op>/<key>`, so a cell run again in the
/// same turn changes nothing; opening is idempotent per scope and key besides. Cells open decisions in
/// their session's scope (promotion to a repository is a person's).
[<RequireQualifiedAccess>]
module LedgerBindings =
    let groups: (string * string) list =
        [
            "ledger",
            "The decision ledger (spec §12): choices among alternatives, with their rationale. Look up what was decided before choosing (relevant, check); open a decision for people, or ask one and wait for its answer; suggest an answer, add findings and draft why a decision was settled. Only people settle decisions, and a person's why wins over drafts."
        ]

    /// The most decisions `relevant` gives by default.
    [<Literal>]
    let DefaultLimit = 20

    let private text = Codec.string |> Codec.nonEmpty

    /// An anchor, or lines a cell read (a range of `fs.read` with lines, a match of `repo.grep`): a code span
    /// of the range's path and lines, with the digest of its text (`Anchors.spanDigest`, T301i).
    let anchorInput: Codec<Anchor> =
        let range = CoreBindings.Codecs.fileRange

        Codec.create
            (Schema.ofKind (SchemaKind.AnyOf [ Codecs.anchor.Schema; range.Schema ]))
            Codecs.anchor.Encode
            (fun json ->
                match json with
                | Json.Object fields when fields |> List.exists (fun (name, _) -> name = "kind") ->
                    Codecs.anchor.Decode json
                | _ ->
                    range.Decode json
                    |> Result.bind (fun r ->
                        if r.End >= r.Start && r.Start >= 1 then
                            Ok(Anchors.codeSpan r.Path { Start = r.Start; End = r.End } r.Text)
                        else
                            Error [ Issue.create "a range of no lines anchors nothing" ]))

    let opening: Codec<LedgerOpening> =
        Codec.record {
            let! key =
                Codec.field
                    "key"
                    (fun (o: LedgerOpening) -> o.Key)
                    (text
                     |> Codec.describe
                         "What makes opening idempotent: the same key again in this session gives the same decision.")

            and! question =
                Codec.field
                    "question"
                    (fun o -> o.Question)
                    (text |> Codec.describe "The question, frozen once opened.")

            and! context =
                Codec.defaultField
                    "context"
                    (fun o -> o.Context)
                    ""
                    (Codec.string |> Codec.describe "Markdown: what the person deciding should know.")

            and! response = Codec.field "response" (fun o -> o.Response) Codecs.response

            and! anchors =
                Codec.defaultField "anchors" (fun o -> o.Anchors) [] (Codec.list anchorInput)

            and! options =
                Codec.defaultField "options" (fun o -> o.Options) [] (Codec.list Codecs.opt)

            and! criteria =
                Codec.defaultField "criteria" (fun o -> o.Criteria) [] (Codec.list Codecs.criterion)

            return
                {
                    Key = key
                    Question = question
                    Context = context
                    Response = response
                    Anchors = anchors
                    Options = options
                    Criteria = criteria
                }
        }
        |> Codec.describe "A decision to open in this session: its question, what it is about and its options."
        |> Codec.named "LedgerOpening"

    let search: Codec<LedgerSearch> =
        Codec.record {
            let! paths =
                Codec.defaultField
                    "paths"
                    (fun (s: LedgerSearch) -> s.Paths)
                    []
                    (Codec.list Codec.string
                     |> Codec.describe
                         "Repo-relative paths: decisions anchored to them, or whose path prefix covers them.")

            and! topics =
                Codec.defaultField "topics" (fun s -> s.Topics) [] (Codec.list Codec.string)

            and! words =
                Codec.optionalField
                    "text"
                    (fun s -> s.Text)
                    (Codec.string
                     |> Codec.describe "Words matched against questions, options and why.")

            and! statuses =
                Codec.defaultField "statuses" (fun s -> s.Statuses) [] (Codec.list Codecs.status)

            and! limit =
                Codec.optionalField
                    "limit"
                    (fun s -> s.Limit)
                    (Codec.int
                     |> Codec.atLeast 1
                     |> Codec.describe $"At most this many decisions ({DefaultLimit} by default).")

            and! stale =
                Codec.optionalField
                    "stale"
                    (fun s -> s.Stale)
                    (Codec.bool
                     |> Codec.describe
                         "Only stale decisions (true: settled, and what they were anchored to changed), or only others (false).")

            return
                {
                    Paths = paths
                    Topics = topics
                    Text = words
                    Statuses = statuses
                    Limit = limit
                    Stale = stale
                }
        }
        |> Codec.describe "What to look for: decisions whose anchors, paths, topics or words match."
        |> Codec.named "LedgerSearch"

    let checking: Codec<string option * string option> =
        Codec.record {
            let! key =
                Codec.optionalField "key" fst (text |> Codec.describe "A decision's key in this session.")

            and! digest =
                Codec.optionalField
                    "digest"
                    snd
                    (text
                     |> Codec.describe "The digest of a code span a decision is anchored to (sha256:<hex>).")

            return key, digest
        }
        |> Codec.describe "What to check: a key, or a code span's digest (one of them)."
        |> Codec.named "LedgerCheck"

    let finding: Codec<LedgerFindingInput> =
        Codec.record {
            let! id =
                Codec.field
                    "id"
                    (fun (f: LedgerFindingInput) -> f.Id)
                    (text |> Codec.describe "The finding's id within its decision.")

            and! body = Codec.field "text" (fun f -> f.Text) text

            and! evidence =
                Codec.defaultField "evidence" (fun f -> f.Evidence) [] (Codec.list Codecs.evidence)

            and! option =
                Codec.optionalField "option" (fun f -> f.Option) (text |> Codec.describe "The option it is about.")

            and! criterion =
                Codec.optionalField
                    "criterion"
                    (fun f -> f.Criterion)
                    (text |> Codec.describe "The criterion it is about.")

            return
                {
                    Id = id
                    Text = body
                    Evidence = evidence
                    Option = option
                    Criterion = criterion
                }
        }
        |> Codec.describe "A fact about a decision's options or criteria, with evidence."
        |> Codec.named "LedgerFindingInput"

    let private failed (e: LedgerError) : HostCallError = HostBinding.failed Codecs.error e

    let private noTurn: HostCallError =
        HostCallError.Failed("noTurn", "no turn is running in this session", None)

    /// Who calls the ledger for a turn's agent, the call keyed `<turn EventRef>/ledger/<op>/<key>` (the cells'
    /// calls, and the strategy's own questions, T301g).
    let caller (turn: TurnStart) (op: string) (key: string) : LedgerCaller =
        let at = EventRef.create (Session.stream turn.Session) turn.Seq

        {
            Actor = Actor.Agent turn.Session
            By = Attribution.system "codeact"
            Key = Some $"{at}/ledger/{op}/{key}"
        }

    /// The turn running in the session and who calls for it, the call keyed `<turn EventRef>/ledger/<op>/<key>`.
    let private callerOf (ledger: SessionLedger<'K>) (op: string) (key: string) : (TurnStart * LedgerCaller) option =
        ledger.Turn |> Option.map (fun turn -> turn, caller turn op key)

    // The host's ledger keeps to what the session may see (`LedgerHands.visible`); this keeps the limit.
    let private decisions (limit: int) (reply: Result<LedgerReply, LedgerError>) =
        match reply with
        | Ok(LedgerReply.Decisions list) ->
            Ok
                { list with
                    Decisions = List.truncate limit list.Decisions
                }
        | Ok(LedgerReply.Decision record) -> Error(failed (LedgerError.Invalid $"unexpected answer {record}"))
        | Error e -> Error(failed e)

    let private decision (reply: Result<LedgerReply, LedgerError>) : Result<DecisionRecord, HostCallError> =
        match reply with
        | Ok(LedgerReply.Decision record) -> Ok record
        | Ok(LedgerReply.Decisions _) -> Error(failed (LedgerError.Invalid "unexpected answer: a list"))
        | Error e -> Error(failed e)

    /// Whether a key is the strategy's own: the agent's questions (`Questions.KeyPrefix`, T301g).
    let private reserved (key: string) : bool =
        key.StartsWith(Questions.KeyPrefix, System.StringComparison.Ordinal)

    let private reservedKey (key: string) : HostCallError =
        HostCallError.Failed(
            "reservedKey",
            $"the key {key} starts with {Questions.KeyPrefix}, which is kept for the agent's questions: use another key",
            None
        )

    let private requestOf (session: string) (origin: Origin) (o: LedgerOpening) : OpenRequest =
        {
            Key = Key o.Key
            Question = o.Question
            Context = o.Context
            Response = o.Response
            Scope = Scope.Session session
            Anchors = o.Anchors
            Origin = origin
            Options = o.Options
            Criteria = o.Criteria
        }

    /// `ledger.relevant(search?)`: decisions relevant to paths, topics or words (this repository's decisions and
    /// this session's), best first.
    let relevant<'K> (ledger: SessionLedger<'K>) : HostBinding<'K> =
        HostBinding.create1
            "ledger.relevant"
            "The decisions relevant to what you are about to do, best first: those anchored to the paths, under a path prefix that covers them, on the topics, or with the words. Read them before choosing, so you follow what was decided."
            (Arg.optional "search" "What to look for; every decision you may see by default." search)
            ProtocolCodecs.decisionList
            (fun s ->
                let s =
                    s
                    |> Option.defaultValue
                        {
                            Paths = []
                            Topics = []
                            Text = None
                            Statuses = []
                            Limit = None
                            Stale = None
                        }

                let query =
                    {
                        Scope = None
                        Paths = s.Paths
                        Topics = s.Topics
                        Text = s.Text
                        Statuses = s.Statuses
                        Limit = None
                        Stale = s.Stale
                    }

                match callerOf ledger "relevant" "" with
                | None -> EffResult.error noTurn
                | Some(_, caller) ->
                    ledger.Hands.Call caller (LedgerCall.Relevant query)
                    |> Eff.map (decisions (s.Limit |> Option.defaultValue DefaultLimit)))

    /// `ledger.check(check)`: the settled decisions that answer a key in this session, or a code span's digest,
    /// and the conflicted ones, which answer nothing until a person resolves them.
    let check<'K> (session: string) (ledger: SessionLedger<'K>) : HostBinding<'K> =
        HostBinding.create1
            "ledger.check"
            "The settled decisions that already answer this: a decision's key in this session, or the digest of a code span decisions are anchored to. Reuse their answers instead of asking again. A conflicted one (status conflicted, its conflict the candidate settlements) has no answer: a person must resolve it first, so do not pick a candidate yourself."
            (Arg.required "check" "A key or a digest." checking)
            ProtocolCodecs.decisionList
            (fun (key, digest) ->
                let query =
                    match key, digest with
                    | Some key, None -> Ok(CheckQuery.Key(Scope.Session session, Key key))
                    | None, Some digest -> Ok(CheckQuery.Digest digest)
                    | _ ->
                        Error(
                            HostCallError.InvalidArguments [ Issue.create "check: give a key or a digest, not both" ]
                        )

                match query, callerOf ledger "check" "" with
                | Error e, _ -> EffResult.error e
                | _, None -> EffResult.error noTurn
                | Ok query, Some(_, caller) ->
                    ledger.Hands.Call caller (LedgerCall.Check query)
                    |> Eff.map (decisions System.Int32.MaxValue))

    /// `ledger.open(opening)`: opens a decision for people in this session (the same key again gives the same
    /// decision). The turn goes on; its answer is not delivered (`ledger.ask` waits for one).
    let openDecision<'K> (session: string) (ledger: SessionLedger<'K>) : HostBinding<'K> =
        HostBinding.create1
            "ledger.open"
            "Opens a decision for people to settle, in this session: the same key again gives the same decision. Your turn goes on, and its answer is not sent to you: find it later with ledger.check or ledger.relevant, or use ledger.ask to wait for it."
            (Arg.required "opening" "The decision: key, question, response kind and options." opening)
            Codecs.record
            (fun o ->
                match callerOf ledger "open" o.Key with
                | _ when reserved o.Key -> EffResult.error (reservedKey o.Key)
                | None -> EffResult.error noTurn
                | Some(_, caller) ->
                    ledger.Hands.Call caller (LedgerCall.Open(requestOf session Origin.Direct o))
                    |> Eff.map decision)

    /// `ledger.ask(opening)`: opens the decision for this session and ends the turn waiting for it
    /// (`NeedInput` on its `decision/<id>` request): its settlement arrives as the next turn's input, once
    /// (T301d). A decision already settled is returned as it is, and the turn goes on. Refused before
    /// anything opens outside a running cell, or in a cell that already called `finish` (`finished`); a
    /// `finish` after it replaces its `NeedInput`, the request staying open (its answer then starts a turn).
    let ask<'K> (session: string) (ledger: SessionLedger<'K>) (cell: CellAwait) : HostBinding<'K> =
        HostBinding.create1
            "ledger.ask"
            "Asks people a decision and ends your turn when the cell ends, waiting for the answer: it arrives as your next input. The same key again gives the same decision; one already settled is returned with its answer, and your turn goes on. Do not call finish in the same cell."
            (Arg.required "opening" "The decision: key, question, response kind and options." opening)
            Codecs.record
            (fun o ->
                match cell.Refusal(), callerOf ledger "ask" o.Key with
                | _ when reserved o.Key -> EffResult.error (reservedKey o.Key)
                | Some(code, reason), _ -> EffResult.error (HostCallError.Failed(code, reason, None))
                | None, None -> EffResult.error noTurn
                | None, Some(turn, caller) ->
                    let request = requestOf session (Origin.Session(session, Some(string turn.Turn))) o

                    eff {
                        match! ledger.Hands.Call caller (LedgerCall.Ask request) with
                        | Error(LedgerError.AskPending(decision, _) as e) ->
                            // Open for this session, its request not yet: the host opens it later (T301j),
                            // so the turn still ends waiting for it, and the cell hears not to ask again.
                            cell.Await(DecisionRequest.id decision) |> ignore
                            return Error(failed e)
                        | Error e -> return Error(failed e)
                        | Ok reply ->
                            match decision (Ok reply) with
                            | Error e -> return Error e
                            | Ok record ->
                                match record.Status, record.Opening.Origin with
                                | DecisionStatus.Open, Origin.Session(asked, _) when asked = session ->
                                    // The request is open: the turn ends waiting for it (the cell was checked
                                    // above; if it ended meanwhile, its answer starts the next turn).
                                    cell.Await(DecisionRequest.id record.Id) |> ignore
                                    return Ok record
                                | DecisionStatus.Open, _ ->
                                    return
                                        Error(
                                            HostCallError.Failed(
                                                "notAsked",
                                                $"decision {record.Id} was opened without asking this session (ledger.open): its answer is not sent here; ask with another key, or check it later",
                                                None
                                            )
                                        )
                                | _ -> return Ok record
                    })

    /// `ledger.suggest(decision, answer, rationale)`: suggests an answer to an open decision.
    let suggest<'K> (ledger: SessionLedger<'K>) : HostBinding<'K> =
        HostBinding.create3
            "ledger.suggest"
            "Suggests an answer to an open decision, with why: people see it when they settle it."
            (Arg.required "decision" "" Codecs.decisionId,
             Arg.required "answer" "The answer you suggest, fitting the decision's response." Codecs.answer,
             Arg.required "rationale" "Why: Markdown." text)
            Codecs.record
            (fun (id, answer, rationale) ->
                let digest =
                    (Sha256.ofText (
                        Json.serializeCanonical (
                            Json.Object [ "answer", Codecs.answer.Encode answer; "rationale", Json.String rationale ]
                        )
                    ))
                        .Substring(0, 16)

                match callerOf ledger "suggest" $"{id.Value}/{digest}" with
                | None -> EffResult.error noTurn
                | Some(_, caller) ->
                    ledger.Hands.Call caller (LedgerCall.Suggest(id, answer, rationale))
                    |> Eff.map decision)

    /// `ledger.addFinding(decision, finding)`: adds a finding to an open decision, by the session's agent.
    let addFinding<'K> (ledger: SessionLedger<'K>) : HostBinding<'K> =
        HostBinding.create2
            "ledger.addFinding"
            "Adds a finding to an open decision: a fact about its options or criteria, with evidence."
            (Arg.required "decision" "" Codecs.decisionId,
             Arg.required "finding" "The finding: id, text, evidence, and the option or criterion it is about." finding)
            Codecs.record
            (fun (id, f) ->
                match callerOf ledger "addFinding" $"{id.Value}/{f.Id}" with
                | None -> EffResult.error noTurn
                | Some(_, caller) ->
                    let finding =
                        {
                            Id = FindingId f.Id
                            Text = f.Text
                            Evidence = f.Evidence
                            Option = f.Option |> Option.map Key
                            Criterion = f.Criterion |> Option.map Key
                            By = caller.Actor
                        }

                    ledger.Hands.Call caller (LedgerCall.AddFinding(id, finding))
                    |> Eff.map decision)

    /// `ledger.draftWhy(decision, text)`: drafts why a decision is (or was) settled, open or settled: the
    /// next generation of its drafts, which a person may adopt when settling; a person's own why wins. Keyed
    /// `<turn EventRef>/ledger/draftWhy/<decision>/<generation>/<text digest>`, the generation read in the hands: a text
    /// drafted before (any generation, by anyone) changes nothing, so a cell run again adds no draft.
    let draftWhy<'K> (ledger: SessionLedger<'K>) : HostBinding<'K> =
        HostBinding.create2
            "ledger.draftWhy"
            "Drafts why a decision is or was settled so (Markdown): people see the draft and may adopt it when they settle; a person's own why wins. Draft it when you know why, e.g. after a settlement you asked for arrives."
            (Arg.required "decision" "" Codecs.decisionId, Arg.required "text" "Why: Markdown." text)
            Codecs.record
            (fun (id, why) ->
                match callerOf ledger "draftWhy" id.Value with
                | None -> EffResult.error noTurn
                | Some(_, caller) -> ledger.Hands.Call caller (LedgerCall.DraftWhy(id, why)) |> Eff.map decision)

    /// `ledger.spanDigest(range)`: the digest of a range's lines (`Anchors.spanDigest`: LF-normalised), as code
    /// spans anchor them and `ledger.check({digest})` takes it.
    let spanDigest<'K> : HostBinding<'K> =
        HostBinding.create1
            "ledger.spanDigest"
            "The digest of the lines of a range (from fs.read with lines, or a match of repo.grep), as decisions anchored to them record it: give it to ledger.check to find settled decisions about these lines. A range can also be given as an anchor when opening a decision."
            (Arg.required "range" "Lines of a file." CoreBindings.Codecs.fileRange)
            (Codec.string |> Codec.describe "sha256:<hex>")
            (fun range -> EffResult.ok (Anchors.spanDigest range.Text))

    /// The `ledger` bindings of a session whose hands reach a ledger (none otherwise). `cell` is the running
    /// cell's side of `ask` (`SessionKernel.Asking`).
    let all<'K> (session: string) (ledger: SessionLedger<'K>) (cell: CellAwait) : HostBinding<'K> list =
        if ledger.Hands.Enabled then
            [
                relevant ledger
                check session ledger
                spanDigest
                openDecision session ledger
                ask session ledger cell
                suggest ledger
                addFinding ledger
                draftWhy ledger
            ]
        else
            []
