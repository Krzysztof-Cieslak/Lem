namespace Lem.Ledger.Host

open System
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Sdk
open Lem.Ledger

/// A person the host verified (T301c: the client server's caller with the owner role): only people
/// settle, reopen, discard, supersede, promote and write why (spec §12.2). Never build one from what an
/// agent says.
type Person =
    {
        User: UserId
        /// What delivered the command: a client connection, the CLI.
        Via: string
        /// The key of the request that caused the command (T301c: the client's request), so a retried
        /// request gets the first outcome. Without one, the key is the decision's head and the command:
        /// a retry after the command took effect is a new command, refused if the state no longer allows
        /// it (a second settle is `WrongStatus`).
        Key: string option
    }

    override this.ToString() = this.User.Value + " via " + this.Via

/// Who sends a command that agents may send (open, append, suggest, add or settle a finding): the
/// actor, the principal it acts for and through what, and the command's idempotency key. Derive the key
/// from the event that caused the call (T301e: `<turn EventRef>/ledger/<op>/<key>`); without one, the
/// key is derived from the decision, the principal, the actor and the command, so the same command
/// again changes nothing (a trace event, `ledger.key-derived`, marks such calls).
type LedgerCaller =
    {
        Actor: Actor
        By: Attribution
        Key: string option
    }

    override this.ToString() =
        string this.Actor + " (" + string this.By + ")"

/// A decision that reached an end (settled, discarded or superseded): its state then, and the event
/// that brought it there (what keys a waiter's next commands, T301d).
type Awaited =
    {
        State: DecisionState
        Terminal: EventRef
    }

    override this.ToString() = string this.Terminal

/// What a ledger runs with.
[<NoEquality; NoComparison>]
type LedgerSettings<'R> =
    {
        /// The working store (`WorkingStore.start`).
        Store: WorkingStore
        /// Delivers a settlement to where its decision came from (T301d); keyed by the settled event, so
        /// running it again (after a restart, `Decision.recover`) delivers once.
        Deliver: LedgerIntent -> Eff<'R, unit>
    }

    override this.ToString() = "LedgerSettings(" + this.Store.Id + ")"

module LedgerSettings =
    /// A ledger on a working store that delivers nothing (until T301d).
    let create (store: WorkingStore) : LedgerSettings<'R> =
        {
            Store = store
            Deliver = fun _ -> Eff.ret ()
        }

/// The decision ledger of a host (spec §12): one actor per decision (`ActorRegistry`), the single
/// writer of its stream, on the working store, which keeps the index and the projection queries read.
/// Agents open, append, suggest and add findings (`LedgerCaller`); people settle, reopen, discard,
/// supersede and promote (`Person`, through the client protocol, T301c). Use the functions of
/// `LedgerService`.
[<Sealed>]
type LedgerService<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
    internal
    (
        env: 'R,
        settings: LedgerSettings<'R>,
        registry: ActorRegistry<LedgerInput, StoredEvent, DecisionState>,
        stopping: System.Threading.CancellationTokenSource
    ) =
    member _.Env = env
    /// Cancelled when the ledger stops: watches (`ledger/subscribe`) end then.
    member _.Stopping = stopping.Token
    member internal _.Stop() = stopping.Cancel()
    member _.Settings = settings
    member _.Store = settings.Store
    member _.Registry = registry

    override _.ToString() =
        "LedgerService(" + settings.Store.Id + ")"

[<RequireQualifiedAccess>]
module LedgerService =
    /// Starts the ledger on its working store. Each decision's actor starts when it is first addressed,
    /// rebuilds its state from its stream and recovers (`Decision.recover`: the delivery of the
    /// settlement in force, again). Stop it with `stop`.
    let start<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (settings: LedgerSettings<'R>)
        : Eff<'R, LedgerService<'R>> =
        eff {
            let store = settings.Store

            let interpret (intent: LedgerIntent) : Eff<'R, LedgerInput list> =
                eff {
                    do! settings.Deliver intent
                    return []
                }

            let spec (stream: StreamId) =
                { ActorSpec.create stream (LedgerMachine.machine store.Id stream) store.Log interpret with
                    Recover = LedgerMachine.recover stream
                    // In order: a session's request opens (Ask) before a settlement answers it (Deliver).
                    Intents = IntentOrder.Sequential
                }

            let! registry = ActorRegistry.create spec
            let! env = Eff.ask
            return LedgerService(env, settings, registry, new System.Threading.CancellationTokenSource())
        }

    /// Ends the watches, then stops every decision's actor.
    let stop<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        : Eff<'R, unit> =
        eff {
            service.Stop()
            do! ActorRegistry.stop service.Registry
        }

    let private streamOf (service: LedgerService<'R>) (decision: DecisionId) : StreamId =
        LedgerMachine.stream service.Store.Id decision

    /// A decision's state as of its stream's head.
    let private current<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (decision: DecisionId)
        : Eff<'R, DecisionState> =
        EventLog.readAll service.Store.Log (streamOf service decision) 0L
        |> Eff.map (List.map _.Event >> Decision.replay)

    let private digest (json: Json) : string =
        (Sha256.ofText (Json.serializeCanonical json)).Substring(0, 32)

    /// The key of a command without one: its decision, and the digest of its principal, actor and op.
    let private keyOf (decision: DecisionId) (principal: string) (actor: Actor) (op: LedgerOp) : string =
        "ledger/"
        + decision.Value
        + "/"
        + digest (
            Json.Object
                [
                    "principal", Json.String principal
                    "actor", Codecs.actor.Encode actor
                    "op", Codecs.op.Encode op
                ]
        )

    /// Sends a command to a decision's actor and brings the working store up to date. A refusal is
    /// read again from the decision's state as a typed error; if the state now accepts the command, the
    /// refusal was a race (`Conflict`).
    let private send<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (by: Attribution)
        (actor: Actor)
        (key: string)
        (decision: DecisionId)
        (op: LedgerOp)
        : Eff<'R, Result<Appended, LedgerError>> =
        eff {
            let! now = Clock.now
            let stream = streamOf service decision

            let command =
                {
                    Decision = decision
                    Op = op
                    Actor = actor
                    By = by.Principal
                    At = now.UnixMicroseconds
                }

            let envelope = Envelope.create (IdempotencyKey key) by (LedgerInput.Command command)

            // Shielded from the caller's cancellation: once the command is sent, its outcome is awaited and
            // the working store refreshed, so a caller that gives up never leaves the projection stale.
            let! outcome =
                Eff.shield (
                    eff {
                        match! ActorRegistry.send service.Registry stream envelope with
                        | Accepted appended when appended.Count > 0 ->
                            let! _ = WorkingStore.refresh service.Store decision appended.After
                            return Accepted appended
                        | other -> return other
                    }
                )

            match outcome with
            | Accepted appended when appended.Count = 0 -> return Ok { Decision = decision; Events = [] }
            | Accepted appended ->
                let! events = EventLog.read service.Store.Log stream appended.After appended.Count

                return
                    Ok
                        {
                            Decision = decision
                            Events = events |> List.map _.Event
                        }
            | Stopped -> return Error(LedgerError.Unavailable "the ledger stopped")
            | Rejected rejection ->
                let! state = current service decision

                match Decision.decide state command with
                | Error e -> return Error e
                | Ok _ -> return Error(LedgerError.Conflict(rejection.Code, rejection.Message))
        }

    /// An agent's (or a person's) command, keyed by the caller's key or by its content.
    let private sendAs<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (op: LedgerOp)
        : Eff<'R, Result<Appended, LedgerError>> =
        eff {
            match caller.Key with
            | Some key -> return! send service caller.By caller.Actor key decision op
            | None ->
                let key = keyOf decision caller.By.Principal caller.Actor op

                do!
                    Trace.info
                        "ledger.key-derived"
                        [
                            Attr.text "decision" decision.Value
                            Attr.text "via" caller.By.Via
                            Attr.text "key" key
                        ]

                return! send service caller.By caller.Actor key decision op
        }

    /// A person's command, keyed by the request that caused it (`Person.Key`), else by the decision's
    /// head and its content: the same command on the same state deduplicates, and the same command after
    /// the decision changed (a settle after a reopen) is a new one.
    let private sendFor<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        (op: LedgerOp)
        : Eff<'R, Result<Appended, LedgerError>> =
        eff {
            let actor = Actor.Person person.User
            let! head = EventLog.head service.Store.Log (streamOf service decision)

            let key =
                person.Key
                |> Option.defaultWith (fun () ->
                    "ledger/"
                    + decision.Value
                    + "/"
                    + string head
                    + "/"
                    + digest (Json.Object [ "actor", Codecs.actor.Encode actor; "op", Codecs.op.Encode op ]))

            return! send service (Attribution.create person.User.Value person.Via) actor key decision op
        }

    // ---- Agents (and people) --------------------------------------------------------------------

    /// Opens a decision (spec §12.2), or gets it: its id is `Hash.decisionId scope key`, so opening the
    /// same scope and key again returns the existing decision (appending the options and criteria it
    /// lacks); another question, context or response for them is refused (`QuestionFrozen`).
    let openDecision<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (request: OpenRequest)
        : Eff<'R, Result<DecisionRecord, LedgerError>> =
        eff {
            let decision = Hash.decisionId request.Scope request.Key
            let! head = EventLog.head service.Store.Log (streamOf service decision)

            if head = 0L then
                // Index the opening first (a host that stops before the refresh still finds it), if it
                // would be accepted: a refused opening leaves no entry.
                let! now = Clock.now

                let command =
                    {
                        Decision = decision
                        Op = LedgerOp.Open request
                        Actor = caller.Actor
                        By = caller.By.Principal
                        At = now.UnixMicroseconds
                    }

                match Decision.decide Decision.initial command with
                | Ok _ -> do! WorkingStore.indexOpening service.Store decision request.Scope command.At command.By
                | Error _ -> ()

            match! sendAs service caller decision (LedgerOp.Open request) with
            | Error e -> return Error e
            | Ok appended ->
                // Opened before: index it again (keyed by its event, so once), in case the host stopped
                // between the opening and its index entry.
                let! state =
                    if appended.Events.IsEmpty then
                        WorkingStore.refresh service.Store decision 0L
                    else
                        current service decision

                match state.Decision with
                | Some record -> return Ok record
                | None -> return Error(LedgerError.UnknownDecision decision)
        }

    /// Appends an option to an open decision; the same option again changes nothing.
    let appendOption<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (opt: Opt)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.AppendOption opt)

    /// Appends a criterion to an open decision; the same criterion again changes nothing.
    let appendCriterion<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (criterion: Criterion)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.AppendCriterion criterion)

    /// Suggests an answer to an open decision, with a rationale.
    let suggest<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (answer: Answer)
        (rationale: string)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.Suggest(answer, rationale))

    /// Adds a finding to an open decision (by the caller's actor).
    let addFinding<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (finding: Finding)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.AddFinding finding)

    /// Settles a finding: its author withdraws it; a person confirms, refutes or withdraws it.
    let settleFinding<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (finding: FindingId)
        (status: FindingStatus)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.SettleFinding(finding, status))

    /// Drafts why a decision is (or will be) settled, while it is open or settled: `generation` is the
    /// latest draft's + 1 (`Decision.generation`); the same generation and text again changes nothing,
    /// another text is refused (`DraftTaken`). A person adopts a draft when settling (`draftRevision`)
    /// or writes their own (`setWhy`), which wins.
    let draftWhy<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (generation: int)
        (text: string)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.DraftWhy(generation, text))

    /// Moves current code spans to other lines (the same path and digest; `LedgerOp.Reanchor`): the host's
    /// anchoring reactor (`Anchoring`, `Actor.Agent Decision.Anchorer`) or a person; spans already there
    /// change nothing.
    let reanchor<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (anchors: Anchor list)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.Reanchor anchors)

    /// Marks a current code span lost (`LedgerOp.LoseAnchor`): the host's anchoring reactor or a person; a
    /// span lost already changes nothing.
    let loseAnchor<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (caller: LedgerCaller)
        (decision: DecisionId)
        (anchor: Anchor)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendAs service caller decision (LedgerOp.LoseAnchor anchor)

    /// A decision as the projection holds it (what lists summarise), if it opened.
    let recordOf<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (decision: DecisionId)
        : DecisionRecord option =
        service.Store.Projection.Decisions.TryFind decision |> Option.map _.Record

    /// The decisions with a code span (`LedgerIndex.anchored`).
    let anchored<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        : DecisionRecord list =
        LedgerIndex.anchored service.Store.Projection

    /// The decisions with a current code span in a repo-relative path (`LedgerIndex.anchoredAt`).
    let anchoredAt<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (path: string)
        : DecisionRecord list =
        LedgerIndex.anchoredAt service.Store.Projection path

    // ---- People ---------------------------------------------------------------------------------

    /// A person settles an open decision; a second settle is refused (`WrongStatus`) until it reopens.
    let settle<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        (answer: Answer)
        (note: string option)
        (draftRevision: int)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendFor service person decision (LedgerOp.Settle(answer, note, draftRevision))

    /// A person writes why a decision was settled.
    let setWhy<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        (why: string)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendFor service person decision (LedgerOp.SetWhy why)

    /// A person reopens a settled decision.
    let reopen<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        (reason: string option)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendFor service person decision (LedgerOp.Reopen reason)

    /// A person discards an open or settled decision.
    let discard<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendFor service person decision LedgerOp.Discard

    /// A person records that another decision supersedes this one.
    let supersede<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        (by: DecisionId)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendFor service person decision (LedgerOp.Supersede by)

    /// A person promotes a session decision to a repository (it keeps its id).
    let promote<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        (repo: RepoScope)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendFor service person decision (LedgerOp.Promote repo)

    /// A person resolves a conflicted decision (T302c): `chosen` (a candidate's `Settled` event) is put
    /// in force, and `rejected` names every other candidate. The resolution follows every head, so it
    /// merges the fork.
    let resolveConflict<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (decision: DecisionId)
        (chosen: EventHash)
        (rejected: EventHash list)
        : Eff<'R, Result<Appended, LedgerError>> =
        sendFor service person decision (LedgerOp.ResolveConflict(chosen, rejected))

    // ---- Reading --------------------------------------------------------------------------------

    /// A decision's state as of its stream's head.
    let get<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (decision: DecisionId)
        : Eff<'R, Result<DecisionState, LedgerError>> =
        eff {
            let! state = current service decision

            match state.Decision with
            | Some _ -> return Ok state
            | None -> return Error(LedgerError.UnknownDecision decision)
        }

    /// A decision's state as of its stream's head (`get`), and where its history in the git store is now
    /// (`Projection.Git`, T302g): `ledger/get`'s result.
    let view<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (decision: DecisionId)
        : Eff<'R, Result<DecisionView, LedgerError>> =
        get service decision
        |> EffResult.map (fun state ->
            {
                State = state
                Git = service.Store.Projection.Git.TryFind decision
            })

    /// The decisions a query selects (`LedgerIndex.query`), from the projection.
    let query<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (q: LedgerQuery)
        : DecisionList =
        LedgerIndex.query service.Store.Projection q

    /// The decisions relevant to a query, best first (`LedgerIndex.relevant`): anchors, path prefixes,
    /// topics and words, before judgments.
    let relevant<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (q: LedgerQuery)
        : DecisionList =
        LedgerIndex.relevant service.Store.Projection q

    /// The settled decisions that answer a check (`LedgerIndex.check`): an exact key or code-span digest; and
    /// the conflicted ones (T302f), with their candidates and no answer until a person resolves them.
    let check<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (q: CheckQuery)
        : DecisionList =
        LedgerIndex.check service.Store.Projection q

    /// Makes a repository's older ids aliases of its portable id (T302a): queries and checks in either
    /// find decisions in both (`LedgerIndex.alias`). Nothing is written; the host sets it after every start
    /// and when it writes the id.
    let alias<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (repo: LedgerRepo)
        : unit =
        match repo.Id with
        | Some id ->
            for old in repo.Aliases do
                WorkingStore.alias service.Store old id
        | None -> ()

    /// Follows the decisions a query selects after a cursor: replays what the store has, then goes live
    /// (decisions that open or are promoted into the scope included), until `handle` returns false or the
    /// ledger stops (`stop`): returns the cursor past the last event handled, to resume from. A cancelled
    /// scope ends it with `OperationCanceledException`. Clients fold each decision's
    /// events with `Decision.evolve`.
    let watch<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (query: ScopeQuery)
        (after: LedgerCursor)
        (handle: LedgerNotice -> Eff<'R, bool>)
        : Eff<'R, LedgerCursor> =
        eff {
            let mutable cursor = after
            let mutable following = true

            while following do
                let position = cursor

                let! page =
                    fun (env: 'R) ->
                        task {
                            use linked =
                                System.Threading.CancellationTokenSource.CreateLinkedTokenSource(
                                    env.Scope.Cancellation,
                                    service.Stopping
                                )

                            try
                                let! page =
                                    WorkingStore.watch service.Store query position EventLog.PageSize linked.Token

                                return page.Events
                            with :? OperationCanceledException when
                                service.Stopping.IsCancellationRequested
                                && not env.Scope.Cancellation.IsCancellationRequested ->
                                following <- false
                                return []
                        }

                let mutable rest = page

                while following && not rest.IsEmpty do
                    let notice = List.head rest
                    rest <- List.tail rest
                    let! more = handle notice
                    cursor <- LedgerCursor.advance notice.Event.Decision notice.Seq cursor
                    following <- more

            return cursor
        }

    let private ended (state: DecisionState) : bool =
        match state.Decision with
        | Some decision ->
            match decision.Status with
            | DecisionStatus.Settled
            | DecisionStatus.Discarded
            | DecisionStatus.Superseded -> true
            | DecisionStatus.Open
            | DecisionStatus.Conflicted -> false
        | None -> false

    let private statusOf (state: DecisionState) = state.Decision |> Option.map _.Status

    /// Waits until a decision is settled, discarded or superseded (at once if it is now), from its
    /// stream: a settlement made before the call, while waiting or before a restart is seen alike. The
    /// state then and the event that ended it. A decision that has not opened is `UnknownDecision`.
    let await<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (decision: DecisionId)
        : Eff<'R, Result<Awaited, LedgerError>> =
        eff {
            let log = service.Store.Log
            let stream = streamOf service decision
            let! events = EventLog.readAll log stream 0L
            let mutable state = Decision.initial
            let mutable terminal = None

            for recorded in events do
                let next = Decision.evolve state recorded.Event

                if ended next && statusOf next <> statusOf state then
                    terminal <- Some recorded.Ref

                state <- next

            match state.Decision, terminal with
            | None, _ -> return Error(LedgerError.UnknownDecision decision)
            | Some _, Some at when ended state -> return Ok { State = state; Terminal = at }
            | Some _, _ ->
                let folded = ref state
                let found = ref None

                let! _ =
                    EventLog.subscribe log stream state.Seq (fun recorded ->
                        let before = folded.Value
                        let next = Decision.evolve before recorded.Event
                        folded.Value <- next

                        if ended next && statusOf next <> statusOf before then
                            found.Value <-
                                Some
                                    {
                                        State = next
                                        Terminal = recorded.Ref
                                    }

                            Eff.ret false
                        else
                            Eff.ret true)

                match found.Value with
                | Some awaited -> return Ok awaited
                | None -> return Error(LedgerError.Unavailable "the wait ended")
        }

    /// Runs one of the service's effects in its environment, with the caller's cancellation.
    let within<'R, 'S, 'T when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R> and 'S :> IScope>
        (service: LedgerService<'R>)
        (effect: Eff<'R, 'T>)
        : Eff<'S, 'T> =
        fun caller ->
            let env = service.Env

            effect (
                env.WithScope
                    { env.Scope with
                        Cancellation = caller.Scope.Cancellation
                    }
            )

    // ---- The LedgerStore contract over the working store ----------------------------------------

    /// Imports another store's events of one decision through its actor (`LedgerInput.Import`): those the
    /// stream has change nothing; the rest must follow events it has, a fork included (T302c: it may make
    /// the decision `Conflicted`); an unknown parent is a `Conflict` with the stream's last event.
    let private importInto<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (events: StoredEvent list)
        : Eff<'R, Result<EventHash list, LedgerAppendError>> =
        eff {
            match LedgerMachine.check events with
            | Error reason -> return Error(LedgerAppendError.Invalid reason)
            | Ok decision ->
                let stream = streamOf service decision
                let hashes = events |> List.map _.Hash
                let! existing = EventLog.readAll service.Store.Log stream 0L
                let known = existing |> List.map _.Event.Hash |> Set.ofList
                let head = existing |> List.tryLast |> Option.map _.Event.Hash
                let fresh = events |> List.filter (fun e -> not (known.Contains e.Hash))

                match fresh with
                | [] -> return Ok hashes
                | first :: _ when existing.IsEmpty && not first.Parents.IsEmpty ->
                    return Error(LedgerAppendError.Conflict(decision, head))
                | _ when (LedgerMachine.unknownParent known fresh).IsSome ->
                    return Error(LedgerAppendError.Conflict(decision, head))
                | first :: _ ->
                    match first.Event, existing with
                    | DecisionEvent.Opened opening, [] ->
                        do! WorkingStore.indexOpening service.Store decision opening.Scope first.At first.By
                    | _ -> ()

                    let envelope =
                        Envelope.create
                            (IdempotencyKey("import/" + first.Hash.Value))
                            (Attribution.create first.By WorkingStore.Via)
                            (LedgerInput.Import fresh)

                    // Shielded as commands are (`send`): the import's outcome and the refresh after it.
                    let! outcome =
                        Eff.shield (
                            eff {
                                match! ActorRegistry.send service.Registry stream envelope with
                                | Accepted appended when appended.Count > 0 ->
                                    let! _ = WorkingStore.refresh service.Store decision appended.After
                                    return Accepted appended
                                | other -> return other
                            }
                        )

                    match outcome with
                    | Accepted _ -> return Ok hashes
                    | Rejected rejection when rejection.Code = LedgerMachine.ImportConflict ->
                        let! now = EventLog.readAll service.Store.Log stream 0L

                        return
                            Error(LedgerAppendError.Conflict(decision, now |> List.tryLast |> Option.map _.Event.Hash))
                    | Rejected rejection -> return Error(LedgerAppendError.Invalid rejection.Message)
                    | Stopped -> return Error(LedgerAppendError.Refused "the ledger stopped")
        }

    /// The working store as a `LedgerStore` (spec §12.5): appends go through each decision's actor (an
    /// import, so the actor stays its stream's single writer and later commands see the events), byte
    /// for byte by hash; reads and watches select decisions by their current scope, from the projection.
    let ledgerStore<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        : LedgerStore =
        {
            Id = service.Store.Id
            Append =
                fun events cancellation ->
                    Eff.run (service.Env.WithScope(Scope.ofCancellation cancellation)) (importInto service events)
            Read = WorkingStore.read service.Store
            Watch = WorkingStore.watch service.Store
        }
