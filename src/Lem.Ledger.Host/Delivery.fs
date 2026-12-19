namespace Lem.Ledger.Host

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Runs.Host
open Lem.Ledger

/// What a run step that waits on a decision gets (T306b wires the Choice gate to it): how the decision
/// ended, and the keys of the step's `ResumeStep` and `EndStep`, derived from the event that ended it
/// (`run/<run>/decision/<id>/<seq>/{resume,end}`), so a step that waits again after a restart resumes once.
type StepDecision =
    {
        Awaited: Awaited
        Resume: IdempotencyKey
        End: IdempotencyKey
    }

    override this.ToString() = string this.Awaited

/// Why `Delivery.askOpen` did not open a session's `ledger.decision` request (T301j).
[<RequireQualifiedAccess>]
type AskFailure =
    /// The session refused the command (or there was nothing to ask): a deterministic refusal, so the
    /// decision's `Ask` intent and `Delivery.recover` are refused too, and nothing will open the request.
    | Refused of reason: string
    /// The session stopped before it opened the request: the decision's `Ask` intent, or `Delivery.recover`
    /// at the host's next start, opens it.
    | Stopped of reason: string

    override this.ToString() =
        match this with
        | Refused reason -> "refused: " + reason
        | Stopped reason -> "stopped: " + reason

/// Delivery of decisions to where they came from (T301d, docs/plans/t301-ledger-core.md):
/// - a session gets a request of kind `ledger.decision` (`decision/<decision-id>`, `Reply.AsInput`,
///   `Lifetime.Session`) when the decision opens or reopens (`LedgerIntent.Ask`), answered when a person
///   settles it (`Deliver`) and cancelled when it is discarded or superseded (`Withdraw`); each keyed by
///   the ledger event that caused it (`<ledger stream>#<seq>/{ask,deliver,withdraw}`), so the session's
///   key dedupe and its `session.not-open` refusal make each happen once. The answer reaches the turn as
///   an input (the inbox, `InputsDelivered`, or the next turn).
/// - a run step pulls: `awaitForStep` and `resumeStep`.
/// - at the host's start, `recover` delivers what a stopped host missed.
[<RequireQualifiedAccess>]
module Delivery =
    /// The `ledger.decision` request kind: no client capability answers it (`Capabilities` is empty, so
    /// `session/answer` refuses every client), only the ledger does, when a person settles the decision
    /// (`ledger/settle`).
    let kind: RequestKind<DecisionAsk, DecisionSettled> =
        {
            Id = DecisionRequest.KindId
            Description =
                "A decision in the ledger that the session asked for; answered by the ledger when a person settles it."
            Payload = DecisionRequest.payload
            Answer = DecisionRequest.answer
            Check = DecisionRequest.check
            Capabilities = []
        }

    /// The kinds, with `ledger.decision` added.
    let register (kinds: RequestKinds) : RequestKinds =
        RequestKinds.create ((kinds.Kinds |> Map.toList |> List.map snd) @ [ RequestKind.info kind ])

    /// The key of what the host does about a ledger event: `<stream>#<seq>/<what>`.
    let key (at: LedgerRef) (what: string) : IdempotencyKey = IdempotencyKey(string at + "/" + what)

    /// The most characters of a request's title (one line for people).
    [<Literal>]
    let private TitleChars = 200

    /// A request's title for a question: its first line that is not blank, at most `TitleChars` characters.
    let title (question: string) : string =
        let line =
            question.Split('\n')
            |> Array.map _.Trim()
            |> Array.tryFind (fun l -> l <> "")
            |> Option.defaultValue question

        if line.Length <= TitleChars then
            line
        else
            line.Substring(0, TitleChars - 1) + "…"

    /// A decision's state as of the event at `at`, and that event.
    let private readTo<'R when 'R :> IScope>
        (store: WorkingStore)
        (at: LedgerRef)
        : Eff<'R, DecisionState * StoredEvent option> =
        eff {
            let! events = EventLog.readAll store.Log (StreamId at.Stream) 0L
            let upTo = events |> List.filter (fun r -> r.Seq <= at.Seq)
            let state = upTo |> List.map _.Event |> Decision.replay

            let event = upTo |> List.tryFind (fun r -> r.Seq = at.Seq) |> Option.map _.Event

            return state, event
        }

    /// What a session command about a ledger event is attributed to: the principal who caused the event.
    let private byOf (stored: StoredEvent) : Attribution = Attribution.create stored.By "ledger"

    let private missing (at: LedgerRef) : Outcome =
        Rejected(Rejection.create "ledger.unknown-event" ("No ledger event at " + string at + "."))

    /// Opens the session's `ledger.decision` request for the decision that opened or reopened at `opened`,
    /// keyed `<opened>/ask`. T301e's `lem.ledger.ask` opens it this way before its turn ends, so the
    /// reactor's own attempt is a duplicate.
    let ask<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (sessions: SessionHost<'R>)
        (store: WorkingStore)
        (session: string)
        (opened: LedgerRef)
        : Eff<'R, Outcome> =
        eff {
            match! readTo store opened with
            | { Decision = Some decision }, Some stored ->
                let spec =
                    RequestKind.request
                        kind
                        (DecisionRequest.id decision.Id)
                        (title decision.Opening.Question)
                        (RequestOrigin.Stream(EventRef.create (StreamId opened.Stream) opened.Seq))
                        Reply.AsInput
                        Lifetime.Session
                        {
                            Decision = decision.Id
                            Question = decision.Opening.Question
                            Response = decision.Opening.Response
                            Context =
                                if decision.Opening.Context.Trim() = "" then
                                    None
                                else
                                    Some decision.Opening.Context
                            Options = decision.Options
                            Reason = DecisionRequest.reasonOf decision.Opening.Anchors
                        }

                return! SessionHost.send sessions session (key opened "ask") (byOf stored) (Command.OpenRequest spec)
            | _ -> return missing opened
        }

    /// Opens the session's request for a decision's current generation (its last `Opened` or `Reopened`),
    /// as `ask` does, keyed by that event: T301e's `lem.ledger.ask` calls it before its turn ends waiting for
    /// the request, so the session holds the request when it reads the turn's `NeedInput`. `Ok` once the
    /// request is open (now, or before: the reactor's own attempt, or a cell run again); else whether the
    /// session refused it (`AskFailure.Refused`) or stopped first (`AskFailure.Stopped`, T301j).
    let askOpen<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (sessions: SessionHost<'R>)
        (store: WorkingStore)
        (session: string)
        (decision: DecisionId)
        : Eff<'R, Result<unit, AskFailure>> =
        eff {
            let stream = LedgerMachine.stream store.Id decision
            let! events = EventLog.readAll store.Log stream 0L

            let opened =
                events
                |> List.filter (fun recorded ->
                    match recorded.Event.Event with
                    | DecisionEvent.Opened _
                    | DecisionEvent.Reopened _ -> true
                    | _ -> false)
                |> List.tryLast

            match opened with
            | None -> return Error(AskFailure.Refused("decision " + decision.Value + " has not opened"))
            | Some recorded ->
                match!
                    ask
                        sessions
                        store
                        session
                        {
                            Stream = stream.Value
                            Seq = recorded.Seq
                        }
                with
                | Accepted _ -> return Ok()
                | Rejected rejection when rejection.Code = Rejections.RequestExists -> return Ok()
                | Rejected rejection -> return Error(AskFailure.Refused(rejection.Code + ": " + rejection.Message))
                | Stopped -> return Error(AskFailure.Stopped "the session stopped before it opened the request")
        }

    /// Answers the session's request with the settlement at `settled`, keyed `<settled>/deliver`.
    let deliver<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (sessions: SessionHost<'R>)
        (store: WorkingStore)
        (session: string)
        (settled: LedgerRef)
        : Eff<'R, Outcome> =
        eff {
            match! readTo store settled with
            | {
                  Decision = Some({ Settlement = Some settlement } as decision)
              },
              Some stored ->
                let answer =
                    RequestKind.answer
                        kind
                        {
                            Decision = decision.Id
                            Settlement = settlement
                            Settled = settled
                            Invite = DecisionRequest.invite decision
                        }

                return!
                    SessionHost.send
                        sessions
                        session
                        (key settled "deliver")
                        (byOf stored)
                        (Command.Answer(DecisionRequest.id decision.Id, answer))
            | _ -> return missing settled
        }

    /// Cancels the session's request: the decision was discarded or superseded at `ended`, keyed
    /// `<ended>/withdraw`.
    let withdraw<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (sessions: SessionHost<'R>)
        (store: WorkingStore)
        (session: string)
        (ended: LedgerRef)
        (reason: string)
        : Eff<'R, Outcome> =
        eff {
            match! readTo store ended with
            | { Decision = Some decision }, Some stored ->
                return!
                    SessionHost.send
                        sessions
                        session
                        (key ended "withdraw")
                        (byOf stored)
                        (Command.CancelRequest(DecisionRequest.id decision.Id, "the decision was " + reason))
            | _ -> return missing ended
        }

    /// Traces what became of a delivery. Refusals that mean it happened before (`session.not-open`,
    /// `session.request-exists`) are expected after a restart.
    let private report<'R when 'R :> ITrace and 'R :> IScope>
        (intent: LedgerIntent)
        (outcome: Outcome)
        : Eff<'R, unit> =
        let about = Attr.text "intent" (string intent)

        match outcome with
        | Accepted appended -> Trace.debug "ledger.delivered" [ about; Attr.text "events" (string appended) ]
        | Rejected rejection when rejection.Code = Rejections.NotOpen || rejection.Code = Rejections.RequestExists ->
            Trace.debug "ledger.delivered-before" [ about; Attr.text "code" rejection.Code ]
        | Rejected rejection ->
            Trace.info
                "ledger.delivery-refused"
                [
                    about
                    Attr.text "code" rejection.Code
                    Attr.text "message" rejection.Message
                ]
        | Stopped -> Trace.info "ledger.delivery-stopped" [ about ]

    /// Runs a decision's intent against the sessions (`LedgerSettings.Deliver`). Run steps pull
    /// (`awaitForStep`), and decisions opened directly go nowhere: nothing to do for them.
    let interpret<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (sessions: SessionHost<'R>)
        (store: WorkingStore)
        (intent: LedgerIntent)
        : Eff<'R, unit> =
        eff {
            let! outcome =
                match intent with
                | LedgerIntent.Ask(Origin.Session(session, _), opened) ->
                    ask sessions store session opened |> Eff.map Some
                | LedgerIntent.Deliver(Origin.Session(session, _), settled) ->
                    deliver sessions store session settled |> Eff.map Some
                | LedgerIntent.Withdraw(Origin.Session(session, _), ended, reason) ->
                    withdraw sessions store session ended reason |> Eff.map Some
                | _ -> Eff.ret None

            match outcome with
            | Some outcome -> do! report intent outcome
            | None -> ()
        }

    /// A ledger's settings on a working store that delivers to the session host `sessions` gives: none
    /// before it starts (the host starts the ledger first), and what is missed then `recover` delivers.
    let settings<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (store: WorkingStore)
        (sessions: unit -> SessionHost<'R> option)
        : LedgerSettings<'R> =
        { LedgerSettings.create store with
            Deliver =
                fun intent ->
                    match sessions () with
                    | Some host -> interpret host store intent
                    | None -> Eff.ret ()
        }

    /// The key of the session command an intent makes (`ask`, `deliver`, `withdraw`), if it makes one.
    let private keyOf (intent: LedgerIntent) : IdempotencyKey option =
        match intent with
        | LedgerIntent.Ask(Origin.Session _, opened) -> Some(key opened "ask")
        | LedgerIntent.Deliver(Origin.Session _, settled) -> Some(key settled "deliver")
        | LedgerIntent.Withdraw(Origin.Session _, ended, _) -> Some(key ended "withdraw")
        | _ -> None

    /// A decision's intents, from its stream, in generations: each opening or reopening (`Ask`) with
    /// what followed it (its `Deliver` or `Withdraw`, if any).
    let private generations<'R when 'R :> IScope>
        (store: WorkingStore)
        (decision: DecisionId)
        : Eff<'R, LedgerIntent list list> =
        eff {
            let stream = Decision.streamName store.Id decision
            let! events = EventLog.readAll store.Log (StreamId stream) 0L

            let _, intents =
                events
                |> List.fold
                    (fun (state, intents) recorded ->
                        let next = Decision.evolve state recorded.Event
                        next, intents @ Decision.react stream next recorded.Event)
                    (Decision.initial, [])

            return
                intents
                |> List.fold
                    (fun (generations: LedgerIntent list list) intent ->
                        match intent, generations with
                        | LedgerIntent.Ask _, _ -> [ intent ] :: generations
                        | _, current :: rest -> (current @ [ intent ]) :: rest
                        | _, [] -> generations)
                    []
                |> List.rev
        }

    /// At the host's start, delivers what the ledger did not deliver (a host that stopped, or the CLI's
    /// own ledger, which delivers nothing), as `Gates.resume` waits again at gates. For every decision
    /// opened from a session the host knows (`known`, its session index) and in each generation of the
    /// decision (an opening or reopening and its settlement, discard or supersession), whether the
    /// session committed each keyed command is looked up in its log (`EventLog.findCommit`), without
    /// starting its actor:
    /// - a settled decision whose settlement the session committed is skipped at once (one key lookup);
    /// - a generation whose request was never opened is replayed whole (asked, then answered), unless what
    ///   followed was committed or it ended in a discard or supersession: then nothing is sent;
    /// - a generation's missing answer or withdrawal is sent if the request it opened (origin: its
    ///   `Ask`'s event) is still open, so every settlement is delivered, each to its own request.
    /// A request the session settled otherwise (a client cancelled it) stays settled. Sessions that are
    /// not open (closed, archived, never started) are skipped, as are unknown ones. Every command is keyed
    /// by its ledger event, so running this again changes nothing.
    let recover<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (ledger: LedgerService<'R>)
        (sessions: SessionHost<'R>)
        (known: string -> bool)
        : Eff<'R, unit> =
        eff {
            let store = ledger.Store

            let bySession =
                store.Projection.Decisions
                |> Map.toList
                |> List.choose (fun (_, entry) ->
                    match entry.Record.Opening.Origin with
                    | Origin.Session(session, _) -> Some(session, entry.Record)
                    | _ -> None)
                |> List.groupBy fst

            for session, decisions in bySession do
                if not (known session) then
                    do! Trace.debug "ledger.delivery-skipped" [ Attr.text "session" session; Attr.text "why" "unknown" ]
                else
                    let stream = Session.stream session
                    // Read once, and only when something is missing: reading starts the session's actor.
                    let mutable state: SessionState option = None

                    let current () =
                        eff {
                            match state with
                            | Some s -> return s
                            | None ->
                                let! snapshot = SessionHost.state sessions session
                                state <- Some snapshot.State
                                return snapshot.State
                        }

                    let committed (intent: LedgerIntent) =
                        eff {
                            match keyOf intent with
                            | Some k ->
                                let! found = EventLog.findCommit sessions.Log stream k
                                return found.IsSome
                            | None -> return true
                        }

                    for _, record in decisions do
                        // Cheap: a settlement the session committed needs nothing, and nothing before it
                        // does either (a later request opens only once the earlier one was settled).
                        let! delivered =
                            match record.Status, record.SettledSeq with
                            | DecisionStatus.Settled, Some seq ->
                                committed (
                                    LedgerIntent.Deliver(
                                        record.Opening.Origin,
                                        {
                                            Stream = Decision.streamName store.Id record.Id
                                            Seq = seq
                                        }
                                    )
                                )
                            | _ -> Eff.ret false

                        if not delivered then
                            let! all = generations store record.Id

                            for generation in all do
                                match generation with
                                | (LedgerIntent.Ask(_, opened) as ask) :: rest ->
                                    let! asked = committed ask
                                    let mutable missing = []

                                    for intent in rest do
                                        let! done' = committed intent

                                        if not done' then
                                            missing <- missing @ [ intent ]

                                    let isWithdraw (intent: LedgerIntent) =
                                        match intent with
                                        | LedgerIntent.Withdraw _ -> true
                                        | _ -> false

                                    let toSend =
                                        match asked, rest with
                                        | true, _ -> missing
                                        // Never asked, yet what followed reached the session (it answered an
                                        // earlier request): asking now would leave a request nothing answers.
                                        | false, _ :: _ when missing.IsEmpty -> []
                                        // Never asked and since discarded or superseded: nothing to withdraw, and
                                        // asking only to cancel would start a turn to say so.
                                        | false, _ when List.exists isWithdraw rest -> []
                                        | false, _ -> generation

                                    if not toSend.IsEmpty then
                                        let! s = current ()

                                        // The request this generation opened (not a later one with the same id).
                                        let origin =
                                            RequestOrigin.Stream(EventRef.create (StreamId opened.Stream) opened.Seq)

                                        let ownOpen =
                                            s.Requests
                                            |> List.exists (fun r ->
                                                r.Request.Id = DecisionRequest.id record.Id
                                                && r.Request.Origin = origin)

                                        if s.Status <> Status.Open then
                                            do!
                                                Trace.debug
                                                    "ledger.delivery-skipped"
                                                    [ Attr.text "session" session; Attr.text "why" (string s.Status) ]
                                        elif asked && not ownOpen then
                                            ()
                                        else
                                            for intent in toSend do
                                                do! interpret sessions store intent

                                            state <- None
                                | _ -> ()
        }

    // ---- Run steps ------------------------------------------------------------------------------

    /// The keys of a run step's commands after the decision it waits on ended at `terminal`:
    /// `run/<run>/decision/<id>/<seq>/resume` and `/end`.
    let stepKeys (run: string) (decision: DecisionId) (terminal: EventRef) : IdempotencyKey * IdempotencyKey =
        let prefix =
            "run/" + run + "/decision/" + decision.Value + "/" + string terminal.Seq + "/"

        IdempotencyKey(prefix + "resume"), IdempotencyKey(prefix + "end")

    /// Waits until a decision a run step asked ends (`LedgerService.await`: settled before, while waiting
    /// or before a restart alike), with the keys of the step's commands.
    let awaitForStep<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (ledger: LedgerService<'R>)
        (run: string)
        (decision: DecisionId)
        : Eff<'R, Result<StepDecision, LedgerError>> =
        eff {
            match! LedgerService.await ledger decision with
            | Error e -> return Error e
            | Ok awaited ->
                let resume, ended = stepKeys run decision awaited.Terminal

                return
                    Ok
                        {
                            Awaited = awaited
                            Resume = resume
                            End = ended
                        }
        }

    /// How a step that waited on a decision ends: done with the settlement (`DecisionRequest.answer`'s
    /// JSON), or failed when the decision was discarded or superseded.
    let stepOutcome (awaited: Awaited) : Lem.Runs.StepOutcome =
        match awaited.State.Decision with
        | Some({
                   Status = DecisionStatus.Settled
                   Settlement = Some settlement
               } as decision) ->
            Lem.Runs.StepOutcome.Done(
                DecisionRequest.answer.Encode
                    {
                        Decision = decision.Id
                        Settlement = settlement
                        Settled =
                            {
                                Stream = awaited.Terminal.Stream.Value
                                Seq = awaited.Terminal.Seq
                            }
                        Invite = None
                    }
            )
        | Some {
                   Status = DecisionStatus.Superseded
                   SupersededBy = Some by
               } -> Lem.Runs.StepOutcome.Failed("the decision was superseded by " + by.Value)
        | Some { Status = status } -> Lem.Runs.StepOutcome.Failed("the decision was " + string status)
        | None -> Lem.Runs.StepOutcome.Failed "the decision did not open"

    /// Waits for the decision a run's waiting step asked (opened with `Origin.RunStep(run, step)`), then
    /// resumes the step and ends it with `stepOutcome`, keyed by the event that ended the decision: once,
    /// however often it runs (a host that starts again runs it again and changes nothing).
    let resumeStep<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (runs: RunHost<'R>)
        (ledger: LedgerService<'R>)
        (run: string)
        (step: string)
        (decision: DecisionId)
        : Eff<'R, Result<Lem.Runs.StepOutcome, LedgerError>> =
        eff {
            match! awaitForStep ledger run decision with
            | Error e -> return Error e
            | Ok waited ->
                match waited.Awaited.State.Decision with
                | Some {
                           Opening = { Origin = Origin.RunStep(r, s) }
                       } when r = run && s = step ->
                    let by = Attribution.system "ledger"
                    let ended = stepOutcome waited.Awaited
                    let! _ = RunHost.send runs run waited.Resume by (Lem.Runs.Command.ResumeStep step)
                    let! _ = RunHost.send runs run waited.End by (Lem.Runs.Command.EndStep(step, ended))
                    return Ok ended
                | _ ->
                    return
                        Error(
                            LedgerError.Invalid(
                                "decision "
                                + decision.Value
                                + " was not asked by step "
                                + step
                                + " of run "
                                + run
                            )
                        )
        }
