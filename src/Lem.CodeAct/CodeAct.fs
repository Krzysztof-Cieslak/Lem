namespace Lem.CodeAct

open System
open System.Collections.Concurrent
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Models
open Lem.Kernel
open Lem.Envd
open Lem.Interpreters
open Lem.Prompt
open Lem.Sdk
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Variants

/// What the CodeAct strategy needs from the host (spec §3: the host's agent runtime). The composition
/// root (T129) builds it from the host's stores, profiles, environments and model catalog.
[<NoEquality; NoComparison>]
type CodeActConfig<'R, 'K> =
    {
        /// The session events (`SessionLog.typed` over the host's event store).
        Sessions: EventLog<Event>
        /// The context events (`ContextLog.typed` over the same store), where turns record theirs.
        Contexts: EventLog<ContextEvent>
        /// The step journal (`StepJournal.typed` over the same store): calls before they run, their
        /// host calls and output, kernel launches and cells' values (crash recovery, `recall`).
        Steps: EventLog<StepEvent>
        /// The host's blob store, for cells' values too large to keep in the journal; without one only
        /// values up to `values.inlineMaxBytes` are kept.
        Blobs: Lem.Store.Blobs option
        /// The variants of a profile (a turn runs under the profile bound at its start).
        Profile: string -> Eff<'R, Variants>
        /// A session's hands: the environment its kernel runs in (`IEnvs.Open`) and its interpreter.
        Hands: TurnStart -> Eff<'R, Result<Hands<'K>, string>>
        /// A model's catalog entry, if known: its caching shapes the request's cache breakpoints.
        Catalog: ModelRef -> ModelInfo option
    }

    override _.ToString() = "CodeActConfig"

/// What a model call came to, after the retry and empty-reply policies.
[<RequireQualifiedAccess>]
type private Called =
    | Reply of ChatResponse
    | Failed of reason: string
    /// The request did not fit the model's context window (its limit, if the provider said).
    | Overflow of limit: int option * reason: string

/// Why the history was not compacted.
[<RequireQualifiedAccess>]
type private NotCompacted =
    /// No cut: nothing old enough to summarize yet (or nothing whose summary request would fit).
    | Nothing
    | Failed of reason: string

    override this.ToString() =
        match this with
        | Nothing -> "there is nothing old enough to summarize yet"
        | Failed reason -> reason

/// A summary the model wrote of the history up to a cut (compaction, spec §5).
type private Summary =
    {
        Cut: Cut
        Text: string
        /// The files the summary request quoted.
        Sources: ContentSource list
    }

    override this.ToString() =
        $"summary of {this.Cut} ({this.Text.Length} chars)"

/// A turn the host stopped during, going on after people decided what happened to its call in doubt.
type private Resumed =
    {
        Halted: Halted
        Card: OutcomeUnknown
        Decided: Decided
    }

    override this.ToString() =
        $"resumed {this.Halted} ({this.Decided})"

/// One turn's state as it runs.
type private TurnState(settings: CodeActSettings) =
    member val Step = 0 with get, set
    member val Outcome: Result<TurnResult, string> option = None with get, set
    member val Tokens = 0L with get, set
    member val Guard = LoopGuard.empty with get, set
    member val Cuts = 0 with get, set
    member val Nudged = false with get, set
    /// Notes for the next call's suffix.
    member val Notes: Block list = [] with get, set
    /// A summary prepared while the last step's actions ran, to record before the next call.
    member val Prepared: Summary option = None with get, set
    /// The window filled during the last reply: the next call compacts first.
    member val Force = false with get, set
    /// An automatic compaction failed in this turn: the threshold starts none again.
    member val AutoFailed = false with get, set
    /// The collapses this turn recorded (their keys).
    member val Collapses = 0 with get, set
    /// The last call's render configuration, live data and request template.
    member val Shape: (RenderConfig * Live * ChatRequest) option = None with get, set
    /// What the turn's start says about the session's jobs was taken in (T143).
    member val JobsTaken = false with get, set
    member _.Settings = settings

/// The CodeAct strategy (spec §4.4–4.5, §6.9): a turn runner that, step by step, takes steers at the
/// boundary, renders the prompt from the log, calls the model, records its reply, runs the actions it
/// asked for (cells, and on the hybrid surface direct tools) and records their receipts, until a cell's
/// `finish` is accepted or a policy ends the turn. Keeps one kernel per session across turns.
[<Sealed>]
type CodeAct<'R, 'K
    when 'R :> IClock
    and 'R :> IScopeWith<'R>
    and 'R :> ILlm
    and 'K :> IShell
    and 'K :> IFs
    and 'K :> IFsOps
    and 'K :> Lem.Store.IBlobs
    and 'K :> IIds
    and 'K :> IClock
    and 'K :> IScopeWith<'K>>(config: CodeActConfig<'R, 'K>) =
    let kernels =
        ConcurrentDictionary<string, SessionKernel<'K>>(StringComparer.Ordinal)

    let envs = ConcurrentDictionary<string, 'K>(StringComparer.Ordinal)

    let writers = ConcurrentDictionary<string, JournalWriter>(StringComparer.Ordinal)

    let writerOf (session: string) : JournalWriter =
        writers.GetOrAdd(session, (fun id -> JournalWriter(config.Steps, id)))

    let asks = ConcurrentDictionary<string, HistoryAsks>(StringComparer.Ordinal)

    let jobs = ConcurrentDictionary<string, SessionJobs<'K>>(StringComparer.Ordinal)

    /// A session's background jobs as the strategy knows them (T143).
    let jobsOf (session: string) : SessionJobs<'K> =
        jobs.GetOrAdd(session, (fun id -> SessionJobs<'K>(id, writerOf id)))

    let agents = ConcurrentDictionary<string, SessionAgents<'K>>(StringComparer.Ordinal)

    /// A session's workspace snapshots as the hands of its turn give them (T205b: `lem.diff`).
    let snapshotsAt =
        ConcurrentDictionary<string, Snapshots option>(StringComparer.Ordinal)

    let snapshotsOf (session: string) () : Snapshots option =
        match snapshotsAt.TryGetValue session with
        | true, snapshots -> snapshots
        | _ -> None

    /// A session's agents as the hands of its turn give them (T213).
    let agentsOf (session: string) : SessionAgents<'K> =
        agents.GetOrAdd(session, (fun _ -> SessionAgents<'K>()))

    let runs = ConcurrentDictionary<string, HandleTable<string>>(StringComparer.Ordinal)

    let ledgers =
        ConcurrentDictionary<string, SessionLedger<'K>>(StringComparer.Ordinal)

    /// A session's ledger as the hands of its turn give it, and that turn (T301e: `lem.ledger`).
    let ledgerOf (session: string) : SessionLedger<'K> =
        ledgers.GetOrAdd(session, (fun _ -> SessionLedger<'K>()))

    /// The running cell's side of `lem.ledger.ask` in a session (`SessionKernel.AskRefusal`, `Await`).
    let cellOf (session: string) : CellAwait =
        {
            Refusal =
                fun () ->
                    match kernels.TryGetValue session with
                    | true, kernel -> kernel.AskRefusal()
                    | _ -> Some("notInCell", "ledger.ask ends the turn: call it from the running cell")
            Await =
                fun request ->
                    match kernels.TryGetValue session with
                    | true, kernel -> kernel.Await request
                    | _ -> false
        }

    let runsOf (session: string) =
        AgentBindings.runKind (runs.GetOrAdd(session, (fun _ -> HandleTable<string>())))

    let asksOf (session: string) : HistoryAsks =
        asks.GetOrAdd(session, (fun _ -> HistoryAsks()))

    let ranges =
        ConcurrentDictionary<string, HandleTable<string>>(StringComparer.Ordinal)

    let contexts = ConcurrentDictionary<string, ContextAsks>(StringComparer.Ordinal)

    /// What a session's cells asked to pin and unpin, for its turn to record (T201c).
    let contextOf (session: string) : ContextAsks =
        contexts.GetOrAdd(session, (fun _ -> ContextAsks()))

    let seenLines = ConcurrentDictionary<string, SeenLines>(StringComparer.Ordinal)

    /// What a session's model has seen, for the edit guard (T204b).
    let seenOf (session: string) : SeenLines =
        seenLines.GetOrAdd(session, (fun _ -> SeenLines()))

    /// A session's `HistoryRange` handles (T201b): one table per session, so they resolve only there.
    let rangesOf (session: string) : HandleKind<string> =
        HistoryBindings.rangeKind (ranges.GetOrAdd(session, (fun _ -> HandleTable<string>())))

    /// Whether a session's handle tables still have a handle: after the host restarted they are empty.
    let liveHandle (session: string) (id: HandleId) : bool =
        match ranges.TryGetValue session with
        | true, table -> (table.TryFind id).IsSome
        | _ -> false

    /// A session's transcript as its log holds it now: what `lem.history.*` reads collapsed ranges from.
    let transcriptOf (session: string) : Eff<'K, Transcript> =
        ContextLog.load config.Sessions config.Contexts session
        |> Eff.map (fun history -> Transcript.ofItems history.Items)

    let journalOf (session: string) : Eff<'E, Recorded<StepEvent> list> when 'E :> IScope =
        StepJournal.load config.Steps session

    /// A host call's arguments or result, as the journal keeps it.
    let shown (value: Value) : string =
        match value with
        | Value.Inline json -> Json.serialize json
        | other -> string other

    /// What the step journal sees of a session's kernel: the running action's host calls (not the
    /// reads) and output.
    let watchOf (writer: JournalWriter) : Watch<'K> =
        {
            Calling =
                fun call approved ->
                    match writer.Running with
                    | Some action when call.CellId.IsNone || call.CellId = action.Cell ->
                        // What no grant in force allowed goes on the action's receipt.
                        action.Approve approved

                        if List.contains call.Binding StepJournal.readOnly then
                            Eff.ret None
                        else
                            let token, index = writer.BeginHostCall action

                            let args =
                                Json.serialize (
                                    Json.Array(
                                        call.Args
                                        |> List.map (fun arg ->
                                            match arg with
                                            | Value.Inline json -> json
                                            | other -> Json.String(string other))
                                    )
                                )

                            writer.Append(
                                $"{action.Key}/host/{index}",
                                StepEvent.HostCallStarted
                                    {
                                        Call = action.Call
                                        Index = index
                                        Binding = call.Binding
                                        Args = StepJournal.bound StepJournal.ArgsChars args
                                        Approved = approved
                                    }
                            )
                            |> Eff.map (fun () -> Some token)
                    | _ -> Eff.ret None
            Called =
                fun token result ->
                    match writer.EndHostCall token with
                    | Some(action, index) ->
                        let failed, summary =
                            match result with
                            | Ok value -> false, shown value
                            | Error e -> true, string e

                        writer.Append(
                            $"{action.Key}/host/{index}/ended",
                            StepEvent.HostCallEnded
                                {
                                    Call = action.Call
                                    Index = index
                                    Failed = failed
                                    Summary = StepJournal.bound StepJournal.ArgsChars summary
                                }
                        )
                    | None -> Eff.unit
            Progress =
                fun token pid text ->
                    match writer.HostCallOf token with
                    | Some(action, index) ->
                        writer.Append(
                            $"{action.Key}/host/{index}/output/{action.NextReport index}",
                            StepEvent.CommandOutput
                                {
                                    Call = action.Call
                                    Index = index
                                    Pid = pid
                                    Text = text
                                }
                        )
                    | None -> Eff.unit
            Output =
                fun output ->
                    match writer.Running with
                    | Some action when not output.Late && (output.CellId.IsNone || output.CellId = action.Cell) ->
                        match action.NextPrinted output.Text.Length with
                        | Some(n, take) ->
                            let text =
                                if take >= output.Text.Length then
                                    output.Text
                                else
                                    StepJournal.bound (take + 1) output.Text

                            writer.Append(
                                $"{action.Key}/output/{n}",
                                StepEvent.Printed { Call = action.Call; Text = text }
                            )
                        | None -> Eff.unit
                    | _ -> Eff.unit
        }

    /// The kernel of a session, with its journal: launches numbered on from the journal's, the values
    /// kept for `recall` restored into new kernels, and the `recall` binding.
    let kernelOf (session: string) : SessionKernel<'K> =
        kernels.GetOrAdd(
            session,
            fun id ->
                let writer = writerOf id

                let journal: KernelJournal<'K> =
                    {
                        LastLaunch = journalOf id |> Eff.map StepJournal.lastKernel
                        Launching = fun launch -> writer.Append($"kernel/{launch}", StepEvent.KernelLaunched launch)
                        Ended = fun ended -> writer.Append($"kernel/{ended.Launch}/ended", StepEvent.KernelEnded ended)
                        Restore =
                            fun limit kernel ->
                                eff {
                                    let! journal = journalOf id
                                    return! Recall.restore config.Blobs (liveHandle id) limit journal kernel
                                }
                    }

                SessionKernel<'K>(
                    id,
                    watchOf writer,
                    journal,
                    HistoryBindings.groups
                    @ ContextBindings.groups
                    @ JobBindings.groups
                    @ AgentBindings.groups
                    @ LedgerBindings.groups,
                    fun settings ->
                        [
                            Recall.binding (journalOf id) config.Blobs
                            DiffBindings.diff (snapshotsOf id) (journalOf id) settings.Exclusions
                            HistoryBindings.compact (asksOf id)
                            HistoryBindings.list (transcriptOf id) settings.Exclusions
                            HistoryBindings.read
                                (transcriptOf id)
                                (rangesOf id)
                                settings.Exclusions
                                settings.OutputChars
                            HistoryBindings.openRange (transcriptOf id) (rangesOf id) settings.Exclusions
                            ContextBindings.pin (contextOf id) settings.OutputChars
                            ContextBindings.pinFile (contextOf id) settings
                            ContextBindings.unpin (contextOf id) (transcriptOf id)
                            ContextBindings.pins (contextOf id) (transcriptOf id) (fun path lines ->
                                ContextBindings.readPinned settings settings.OutputChars path lines
                                |> Eff.map (fun read ->
                                    match read with
                                    | Ok view -> Some view.Text.Length
                                    | Error _ -> None))
                        ]
                        @ JobBindings.all (jobsOf id) writer settings
                        @ AgentBindings.all id (agentsOf id) (runsOf id)
                        @ LedgerBindings.all id (ledgerOf id) (cellOf id)
                )
        )

    /// The cell id of a call's attempt in its kernel.
    let cellIdOf (call: CallRef) : string =
        if call.Attempt <= 1 then
            call.Name
        else
            $"{call.Name}-{call.Attempt}"

    let takeSnapshot
        (snapshots: Snapshots)
        (message: string)
        : Eff<'E, Result<SnapshotRef, SnapshotError>> when 'E :> IScope =
        fun env -> snapshots.Take message env.Scope.Cancellation

    let diffSnapshots
        (snapshots: Snapshots)
        (before: SnapshotRef)
        (after: SnapshotRef)
        : Eff<'E, Result<FileChange list, SnapshotError>> when 'E :> IScope =
        fun env -> snapshots.Diff before after env.Scope.Cancellation

    let withToken (env: 'K) (token: Threading.CancellationToken) : 'K =
        env.WithScope { env.Scope with Cancellation = token }

    let isEmpty (response: ChatResponse) =
        response.Parts
        |> List.forall (fun part ->
            match part with
            | Part.Text t -> String.IsNullOrWhiteSpace t.Text
            | Part.Reasoning _
            | Part.CacheBreakpoint _ -> true
            | _ -> false)

    let textOf (parts: Part list) =
        parts
        |> List.choose (fun part ->
            match part with
            | Part.Text t when not (String.IsNullOrWhiteSpace t.Text) -> Some(t.Text.Trim())
            | Part.Refusal text -> Some text
            | _ -> None)
        |> String.concat "\n\n"

    /// A reply the model refused or the provider filtered: asking again usually gets the same answer, so
    /// it is asked for again only `RefusalRetries` times, never as an empty reply, and its calls may be cut.
    let isRefused (response: ChatResponse) =
        match response.Stop with
        | StopReason.Refusal
        | StopReason.ContentFilter -> true
        | _ -> false

    /// Why a refused reply ends the turn, with what the model said, if anything.
    let refusedReason (response: ChatResponse) =
        let what =
            match response.Stop with
            | StopReason.ContentFilter -> "the provider's content filter stopped the model's reply"
            | _ -> "the model refused to answer"

        match textOf response.Parts with
        | "" -> what
        | text -> $"{what}: {text}"

    let callsOf (parts: Part list) =
        parts
        |> List.choose (fun part ->
            match part with
            | Part.ToolCall call -> Some call
            | _ -> None)

    let delay (settings: CodeActSettings) (attempt: int) (error: ChatError option) =
        match error |> Option.bind ChatError.retryAfter with
        | Some wait -> min wait (TimeSpan.FromMinutes 5.0)
        | None ->
            let factor = Math.Pow(2.0, float (max 0 (attempt - 1)))
            TimeSpan.FromMilliseconds(min 60000.0 (settings.RetryDelay.TotalMilliseconds * factor))

    /// Calls the model: retryable errors, empty replies and refused ones are tried again (with backoff,
    /// each up to its retries); the last refused reply is the caller's to end on; context overflow and
    /// other errors end the call with a reason.
    let call (settings: CodeActSettings) (request: ChatRequest) : Eff<'R, Called> =
        eff {
            let mutable result = None
            let mutable failures = 0
            let mutable empties = 0
            let mutable refusals = 0

            while result.IsNone do
                let! stream = Llm.stream request
                let! state = ChatStream.fold stream

                match ChatAggregate.result state with
                | Ok response when isRefused response && refusals < settings.RefusalRetries ->
                    refusals <- refusals + 1
                    do! Clock.sleep (delay settings refusals None)
                | Ok response when isEmpty response && not (isRefused response) ->
                    empties <- empties + 1

                    if empties > settings.EmptyRetries then
                        result <- Some(Called.Failed $"the model gave {empties} empty replies in a row")
                    else
                        do! Clock.sleep (delay settings empties None)
                | Ok response -> result <- Some(Called.Reply response)
                | Error failure when ChatError.needsCompaction failure.Error ->
                    let limit =
                        match failure.Error with
                        | ChatError.ContextOverflow overflow -> overflow.Limit
                        | _ -> None

                    result <-
                        Some(
                            Called.Overflow(
                                limit,
                                $"the conversation does not fit the model's context window ({failure.Error})"
                            )
                        )
                | Error failure when ChatError.isRetryable failure.Error && failures < settings.ModelRetries ->
                    failures <- failures + 1
                    do! Clock.sleep (delay settings failures (Some failure.Error))
                | Error failure -> result <- Some(Called.Failed $"the model call failed: {failure.Error}")

            return result.Value
        }

    /// Opens a question for the user and ends the turn waiting for its answer. With `codeact.questions =
    /// decision` and a ledger in the hands, a reply's question is a decision of the ledger (T301g), asked as
    /// `lem.ledger.ask` asks (through the hands, so recordings journal it): the turn ends waiting for its
    /// `decision/<id>` request, also when its request could not open yet (`LedgerError.AskPending`: the host
    /// opens it later). Otherwise, or when the ledger refuses, an `agent.question` request.
    let ask
        (context: TurnContext<'R>)
        (hands: Hands<'K>)
        (settings: CodeActSettings)
        (step: int)
        (reason: string)
        (text: string)
        : Eff<'R, Result<TurnResult, string>> =
        eff {
            let start = context.Turn
            let id = $"q-{start.Turn}-{step}"
            let question = if String.IsNullOrWhiteSpace text then "(no text)" else text
            let asked = { Question = question; Reason = reason }

            // The slot is read only when the question could be a decision (T301g), so recordings made before
            // it existed replay without the read.
            let! mode =
                if reason = "reply" && hands.Ledger.Enabled then
                    CodeActSettings.questions settings
                else
                    Eff.ret QuestionsMode.Request

            let! decided =
                match mode, reason with
                | QuestionsMode.Decision, "reply" when hands.Ledger.Enabled ->
                    let opening = Questions.decision start.Session start.Turn step asked
                    let caller = LedgerBindings.caller start "ask" opening.Key.Value

                    Eff.provide hands.Env (hands.Ledger.Call caller (LedgerCall.Ask opening))
                    |> Eff.map (fun reply ->
                        match reply with
                        // Only a decision this turn asked has its request open (`LedgerHands` opens it then):
                        // anything else (settled, or opened otherwise) falls back to a request.
                        | Ok(LedgerReply.Decision record) when
                            record.Status = Lem.Ledger.DecisionStatus.Open
                            && record.Opening.Origin = opening.Origin
                            ->
                            Some(Lem.Ledger.DecisionRequest.id record.Id)
                        // Open for this session, its request not yet: the host opens it later, so the turn
                        // waits for it and asks no other way, or the question would be asked twice (T301j).
                        | Error(Lem.Ledger.LedgerError.AskPending(decision, _)) ->
                            Some(Lem.Ledger.DecisionRequest.id decision)
                        | _ -> None)
                | _ -> Eff.ret None

            match decided with
            | Some request -> return Ok(TurnResult.NeedInput [ request ])
            | None ->
                match! context.Open(Questions.request id asked) with
                | Ok _ -> return Ok(TurnResult.NeedInput [ id ])
                | Error rejection -> return Error $"the agent's question could not be asked: {rejection.Message}"
        }

    /// Asks the model for a summary of the history up to a cut (compaction, spec §5). The request
    /// shares the conversation's cache (`Compaction.request`); only the reply's text counts.
    let summarize
        (settings: CodeActSettings)
        (cfg: RenderConfig)
        (template: ChatRequest)
        (rendered: Rendered)
        (cut: Cut)
        (focus: string option)
        : Eff<'R, Result<Summary, string>> =
        eff {
            let request =
                Compaction.request
                    cfg
                    { template with
                        MaxOutputTokens = Some settings.Compaction.SummaryTokens
                    }
                    rendered
                    cut
                    (Instructions.summarize focus)

            match! call settings request with
            // A summary still refused after its retries may be cut: none is better.
            | Called.Reply response when isRefused response -> return Error(refusedReason response)
            | Called.Reply response ->
                let text =
                    response.Parts
                    |> List.choose (fun part ->
                        match part with
                        | Part.Text t when not (String.IsNullOrWhiteSpace t.Text) -> Some(t.Text.Trim())
                        | _ -> None)
                    |> String.concat "\n\n"

                if text = "" then
                    return Error "the model wrote no summary"
                else
                    return
                        Ok
                            {
                                Cut = cut
                                Text = text
                                Sources = Compaction.sources request
                            }
            | Called.Failed reason
            | Called.Overflow(_, reason) -> return Error reason
        }

    /// `summarize` beside a step's actions: a defect in it fails the summary, never the actions (a
    /// failure in one branch would cancel the cell running in the other).
    let prepare
        (settings: CodeActSettings)
        (cfg: RenderConfig)
        (template: ChatRequest)
        (rendered: Rendered)
        (cut: Cut)
        : Eff<'R, Result<Summary, string>> =
        eff {
            try
                return! summarize settings cfg template rendered cut None
            with e when not (e :? OperationCanceledException) ->
                return Error $"the summary failed ({e.GetType().Name})"
        }

    /// The tokens a cut keeps as they are, and the most its summary request may have: shares of the
    /// model's window, or of the prompt's estimate when the window is not known.
    let budgetOf (settings: CodeActSettings) (window: int option) (estimate: int) : int * int option =
        let compaction = settings.Compaction

        match window with
        | Some window ->
            let reserve = min (compaction.SummaryTokens + 1024) (window / 2)
            int (int64 window * int64 compaction.Keep / 100L), Some(window - reserve)
        | None -> int (int64 estimate * int64 compaction.Keep / 100L), None

    /// Records a summary's collapse if it still applies to the history: the transcript after it.
    let collapse
        (record: string -> ContextEvent -> Eff<'R, unit>)
        (reload: Eff<'R, Transcript>)
        (state: TurnState)
        (transcript: Transcript)
        (summary: Summary)
        : Eff<'R, Transcript option> =
        eff {
            let event = Compaction.collapse summary.Cut summary.Text summary.Sources

            if Compaction.applies transcript event then
                state.Collapses <- state.Collapses + 1
                do! record $"collapse/{state.Collapses}" (ContextEvent.Collapsed event)
                let! after = reload
                return Some after
            else
                return None
        }

    /// Compacts the history now: the cut this render allows, its summary, its collapse; the
    /// transcript after it, or why not.
    let compactNow
        (record: string -> ContextEvent -> Eff<'R, unit>)
        (reload: Eff<'R, Transcript>)
        (state: TurnState)
        (window: int option)
        (cfg: RenderConfig)
        (template: ChatRequest)
        (transcript: Transcript, rendered: Rendered)
        (focus: string option)
        : Eff<'R, Result<Transcript, NotCompacted>> =
        eff {
            let settings = state.Settings
            let estimate = Tokens.ofRequest (Render.request cfg template rendered)
            let keep, fits = budgetOf settings window estimate

            match Compaction.choose keep fits (Compaction.cuts transcript rendered template.Tools) with
            | None -> return Error NotCompacted.Nothing
            | Some cut ->
                match! summarize settings cfg template rendered cut focus with
                | Error reason -> return Error(NotCompacted.Failed reason)
                | Ok summary ->
                    match! collapse record reload state transcript summary with
                    | Some after -> return Ok after
                    | None -> return Error(NotCompacted.Failed "the summary's range is no longer in the history")
        }

    /// Before a step's call (compaction, spec §5): a summary prepared during the last step is
    /// recorded; otherwise the history is compacted now if the model asked (`asked`: with what to keep
    /// in particular), if the window filled during the last reply, or if the prompt reached the
    /// threshold. The transcript to render and notes for the call, or why the turn cannot go on.
    let compactBefore
        (record: string -> ContextEvent -> Eff<'R, unit>)
        (reload: Eff<'R, Transcript>)
        (state: TurnState)
        (window: int option)
        (asked: string option option)
        (cfg: RenderConfig, live: Live, template: ChatRequest)
        (transcript: Transcript)
        : Eff<'R, Result<Transcript * Block list, string>> =
        eff {
            let compaction = state.Settings.Compaction
            let prepared = state.Prepared
            let forced = state.Force
            state.Prepared <- None
            state.Force <- false

            let! applied =
                match prepared with
                | Some summary -> collapse record reload state transcript summary
                | None -> Eff.ret None

            // Only the threshold needs the prompt's estimate.
            let measure =
                compaction.Mode = CompactionMode.Auto && not state.AutoFailed && window.IsSome

            match applied with
            | Some after -> return Ok(after, [])
            | None when
                compaction.Mode = CompactionMode.Off
                || (asked.IsNone && not forced && not measure)
                ->
                return Ok(transcript, [])
            | None ->
                let rendered = Render.render cfg transcript live
                let estimate = Tokens.ofRequest (Render.request cfg template rendered)

                let over =
                    compaction.Mode = CompactionMode.Auto
                    && not state.AutoFailed
                    && (window
                        |> Option.exists (fun w -> int64 estimate * 100L >= int64 w * int64 compaction.Threshold))

                if compaction.Mode = CompactionMode.Off || (asked.IsNone && not forced && not over) then
                    return Ok(transcript, [])
                else
                    match!
                        compactNow record reload state window cfg template (transcript, rendered) (Option.flatten asked)
                    with
                    | Ok after -> return Ok(after, [])
                    | Error reason when forced ->
                        return
                            Error
                                $"the context window filled up during the model's reply, and the conversation could not be compacted: {reason}"
                    | Error reason ->
                        // A summary that failed is not asked for again in this turn by the threshold;
                        // with nothing to cut yet, the next step may have something.
                        match reason with
                        | NotCompacted.Failed _ when over -> state.AutoFailed <- true
                        | _ -> ()

                        let notes =
                            match asked with
                            | Some _ -> [ Instructions.compactionFailed (string reason) ]
                            | None -> []

                        return Ok(transcript, notes)
        }

    /// Runs one action and gives its receipt, and the result `finish` accepted in it. A cell's value
    /// is kept in the journal for `recall`. A cell and `bash` run for at most what is left before the
    /// turn's `deadline` (T155).
    let execute
        (hands: Hands<'K>)
        (kernel: SessionKernel<'K>)
        (settings: CodeActSettings)
        (limits: KernelLimits)
        (deadline: Instant option)
        (journaled: RunningAction)
        (action: ToolAction)
        : Eff<'R, Executed * TurnResult option> =
        // What is left of the turn's time, on its clock, right before a cell or a command runs.
        let timeLeft: Eff<'R, TimeSpan option> =
            match deadline with
            | Some deadline -> Clock.now |> Eff.map (fun now -> Some(deadline - now))
            | None -> Eff.ret None

        eff {
            let cellId = cellIdOf journaled.Call
            let! token = Eff.cancellation
            let env = withToken hands.Env token
            kernel.Guard <- hands.Guard
            let guarded = kernel.Call(Permissions.attribute cellId hands.Guard)
            // The paths the direct tools' results showed relative to the working directory (T147).
            let shown = ref Map.empty

            let call (c: HostCall) =
                eff {
                    let here = kernel.WorkingDir
                    let! result = guarded c

                    match result with
                    | Ok(Value.Inline json)
                    | Error(HostCallError.Failed(_, _, Some json)) ->
                        shown.Value <-
                            Map.fold (fun acc k v -> Map.add k v acc) shown.Value (ShownIn.keys hands.Os here json)
                    | _ -> ()

                    return result
                }

            match action with
            | ToolAction.Read input ->
                let! executed =
                    Eff.provide
                        env
                        (Hybrid.read
                            call
                            {
                                MaxLines = settings.ReadLines
                                MaxChars = settings.ReadChars
                            }
                            input)

                return
                    { executed with
                        Pieces = ShownIn.apply shown.Value executed.Pieces
                    },
                    None
            | ToolAction.Edit input ->
                let! executed = Eff.provide env (Hybrid.edit call settings.ReadLines input)

                return
                    { executed with
                        Pieces = ShownIn.apply shown.Value executed.Pieces
                    },
                    None
            | ToolAction.Bash input ->
                // What the receipt cuts of a command's output is stored whole, its marker naming where
                // (T148: the result keeps far more than the receipt shows).
                let store (body: string) : Eff<'K, Overflow option> =
                    CoreBindings.storeOverflow
                        { CoreSettings.defaults hands.Workspace hands.Os with
                            BlobRoot = hands.BlobRoot
                        }
                        (Text.Encoding.UTF8.GetBytes body)
                    |> Eff.map Some

                let! left = timeLeft

                let input =
                    { input with
                        TimeoutMs = TimeBudget.commandTimeoutMs input.TimeoutMs left
                    }

                let! executed = Eff.provide env (Hybrid.bash call settings.ReceiptChars store input)
                return executed, None
            | ToolAction.Cell input ->
                let code = input.Code
                let intent = Cell.intent code

                let! acquired =
                    Eff.provide hands.Env (kernel.Acquire(hands, limits, settings.RecallRestore))

                // The cell's texts are bound before its code runs (T140), in this action: after its
                // start is journaled, and again when it runs again after a crash.
                let! bound =
                    match acquired with
                    | Ok(running, _) when not input.Texts.IsEmpty ->
                        Eff.provide env (CellTexts.bind running settings.ArgumentBytes input.Texts)
                    | _ -> Eff.ret (Ok())

                match acquired, bound with
                | Error reason, _ ->
                    return
                        {
                            Pieces = Receipts.failed $"The kernel did not start: {reason}"
                            IsError = true
                            Restarted = None
                            Approvals = []
                            Jobs = []
                            JobsEnded = []
                            Changed = None
                            Activity = []
                        },
                        None
                | Ok(_, note), Error reason ->
                    return
                        {
                            Pieces = Receipts.unbound note reason
                            IsError = true
                            Restarted = Receipts.restart note
                            Approvals = []
                            Jobs = []
                            JobsEnded = []
                            Changed = None
                            Activity = []
                        },
                        None
                | Ok(running, note), Ok() ->
                    let! left = timeLeft
                    // The cell's own time and its wall time (T304k): its `timeoutMs` argument, capped,
                    // sets the wall time and raises its own time when larger.
                    let asked = CellWall.asked settings.CellMaxTimeoutMs input.TimeoutMs
                    let ownSlot = max settings.CellTimeoutMs (defaultArg asked 0)
                    let timeoutMs = CellWall.ownMs settings.CellTimeoutMs asked left
                    let wallMs = CellWall.ms settings.CellWallMs asked left

                    let cell: CellRun =
                        {
                            CellId = cellId
                            Code = code
                            Intent = intent
                            TimeoutMs = Some timeoutMs
                            Check = settings.TypeCheck && Kernel.supports running "cell/check"
                        }

                    do! Eff.provide env hands.Agents.Begin
                    let! record = Eff.provide env (kernel.Run(running, cell, Some wallMs, token))

                    // Stopped at its wall time (T304k): the runs its host calls started go on, and the
                    // session watches them (recorded before the receipt, so the next step may wait on them).
                    // A wall time the turn's time cut short says so, as the cell's own time does: both stop
                    // the cell at the same moment then, and whichever comes first, the receipt is the same.
                    let! wallPieces =
                        match record.WallOut with
                        | Some ms ->
                            eff {
                                let! abandoned = Eff.provide env hands.Agents.Abandon
                                let runs = abandoned |> List.map string

                                let cut =
                                    TimeBudget.stopped
                                        (defaultArg asked settings.CellWallMs)
                                        ms
                                        (CellOutcome.TimedOut ms)

                                if not cut.IsEmpty && not record.WallInCalls && runs.IsEmpty then
                                    return cut
                                else
                                    let toldHere = abandoned |> List.forall (fun run -> run.ToldTo.IsNone)

                                    return cut @ [ Piece.Text(CellWall.stopped ms record.WallInCalls runs toldHere) ]
                            }
                        | None -> Eff.ret []

                    match record.Result with
                    | Ok result ->
                        let! value, keys =
                            match result.Outcome with
                            | CellOutcome.Completed(Some info) when record.Ended.IsNone ->
                                eff {
                                    let! kept, json =
                                        Eff.provide
                                            env
                                            (Recall.keep
                                                config.Blobs
                                                settings.InlineBytes
                                                settings.RecallMaxBytes
                                                running
                                                journaled.Call
                                                cellId
                                                info)

                                    do! (writerOf kernel.Session).Append($"{journaled.Key}/value", kept)

                                    match kept with
                                    | StepEvent.ValueKept {
                                                              Value = KeptJson.Handle(_, typeRef, preview)
                                                          } ->
                                        return Some(CellValue.Handle(typeRef, preview)), Map.empty
                                    | _ ->
                                        // A result the cell ended with shows paths relative to the
                                        // working directory of its call (T147).
                                        let keys =
                                            match json with
                                            | Some json ->
                                                match Returned.find json record.Returned with
                                                | Some r -> ShownIn.keys hands.Os r.Dir json
                                                | None -> Map.empty
                                            | None -> Map.empty

                                        return Some(CellValue.ofValue info json record.Returned), keys
                                }
                            | _ -> Eff.ret (None, Map.empty)

                        let cellLimits: CellLimits =
                            {
                                ReceiptChars = settings.ReceiptChars
                                OutputChars = settings.OutputChars
                                ReadLines = settings.ReadLines
                                ReadChars = settings.ReadChars
                            }

                        let overflowSettings =
                            { CoreSettings.defaults hands.Workspace hands.Os with
                                BlobRoot = hands.BlobRoot
                            }

                        // What the cell printed, when the kernel cut it and gave all of it back: stored
                        // in the environment's blob store, its marker naming where (T201a).
                        let! result =
                            match result.Output.Whole with
                            | Some whole when result.Output.Truncated ->
                                eff {
                                    let! overflow =
                                        Eff.provide
                                            env
                                            (CoreBindings.storeOverflow
                                                overflowSettings
                                                (Text.Encoding.UTF8.GetBytes whole))

                                    let text = Receipts.nameOverflow (CoreBindings.whereAll overflow) result.Output.Text

                                    return
                                        { result with
                                            Output =
                                                { result.Output with
                                                    Text = text
                                                    Whole = None
                                                }
                                        }
                                }
                            | _ ->
                                Eff.ret
                                    { result with
                                        Output = { result.Output with Whole = None }
                                    }

                        // A value the receipt cuts is stored whole in the environment's blob store,
                        // and the receipt says where (T201a).
                        let! stored =
                            match value |> Option.bind Receipts.valueBody with
                            | Some body when body.Length > settings.OutputChars ->
                                Eff.provide
                                    env
                                    (CoreBindings.storeOverflow overflowSettings (Text.Encoding.UTF8.GetBytes body)
                                     |> Eff.map Some)
                            | _ -> Eff.ret None

                        return
                            {
                                Pieces =
                                    (ShownIn.afterRestart (Receipts.restart note).IsSome kernel.DroppedWorkingDir
                                     |> Option.map Piece.Text
                                     |> Option.toList)
                                    @ (ShownIn.note kernel.WorkingDir |> Option.map Piece.Text |> Option.toList)
                                    @ ShownIn.apply
                                        keys
                                        (Receipts.cell
                                            cellLimits
                                            note
                                            intent
                                            record.Reads
                                            record.Waiting
                                            value
                                            stored
                                            result)
                                    @ (if wallPieces.IsEmpty then
                                           TimeBudget.stopped ownSlot timeoutMs result.Outcome
                                       else
                                           wallPieces)
                                IsError = Receipts.isError result.Outcome
                                Restarted = Receipts.restart note
                                Approvals = []
                                Jobs = []
                                JobsEnded = []
                                Changed = None
                                Activity = record.Activity
                            },
                            record.Finished
                    | Error failure ->
                        let ended = record.Ended |> Option.map (KernelEnds.describe hands.Os)

                        return
                            {
                                Pieces = Receipts.kernelFailed note failure ended @ wallPieces
                                IsError = true
                                Restarted = Receipts.restart note
                                Approvals = []
                                Jobs = []
                                JobsEnded = []
                                Changed = None
                                Activity = record.Activity
                            },
                            None
        }

    /// Journals a call's start (before anything it does), runs it as the session's running action, and
    /// gives its receipt and the result `finish` accepted in it. The receipt, recorded by the caller,
    /// is the call's end.
    let runAction
        (prefix: string)
        (hands: Hands<'K>)
        (kernel: SessionKernel<'K>)
        (settings: CodeActSettings)
        (limits: KernelLimits)
        (deadline: Instant option)
        (call: CallRef)
        (toolCall: ToolCall)
        (action: ToolAction)
        (snapshot: SnapshotRef option)
        : Eff<'R, Executed * TurnResult option> =
        eff {
            let writer = writerOf kernel.Session
            let key = $"{prefix}/step/{call.Step}/call/{call.Index}/attempt/{call.Attempt}"

            let cell, intent =
                match action with
                | ToolAction.Cell input -> Some(cellIdOf call), Cell.intent input.Code
                | _ -> None, None

            do!
                writer.Append(
                    key + "/started",
                    StepEvent.CallStarted
                        {
                            Call = call
                            Tool = toolCall.Name
                            Cell = cell
                            Intent = intent
                            Fingerprint = StepJournal.fingerprint toolCall.Name toolCall.Arguments
                            Snapshot = snapshot
                        }
                )

            let journaled = RunningAction(call, key, cell)
            writer.SetRunning(Some journaled)

            try
                let! executed, finished =
                    execute hands kernel settings limits deadline journaled action

                return
                    { executed with
                        Approvals = journaled.Approvals
                        Jobs = journaled.Jobs
                        JobsEnded = journaled.JobsEnded
                        Changed = None
                    },
                    finished
            finally
                writer.SetRunning None
        }

    /// The workspace before a step's actions, if the hands have snapshots and they are on.
    let snapshotOf (hands: Hands<'K>) (settings: CodeActSettings) (message: string) : Eff<'R, SnapshotRef option> =
        eff {
            match hands.Snapshots with
            | Some snapshots when settings.Snapshots ->
                match! takeSnapshot snapshots message with
                | Ok snapshot -> return Some snapshot
                | Error _ -> return None
            | _ -> return None
        }

    /// The workspace after an action, and the files it changed since the snapshot before it (T205a):
    /// a snapshot after every action but `read`, where the hands have snapshots and they are on. The
    /// snapshot after one action is the one before the next, so each receipt shows only its own changes.
    let changesAfter
        (hands: Hands<'K>)
        (settings: CodeActSettings)
        (exclusions: Exclusions)
        (action: ToolAction)
        (before: SnapshotRef option)
        (message: string)
        : Eff<'R, SnapshotRef option * Changed option> =
        eff {
            match action, before, hands.Snapshots with
            | ToolAction.Read _, _, _ -> return before, None
            | _, Some before, Some snapshots when settings.Snapshots ->
                match! takeSnapshot snapshots message with
                | Error _ -> return None, None
                | Ok after when after.Tree = before.Tree -> return Some after, None
                | Ok after ->
                    match! diffSnapshots snapshots before after with
                    | Ok changes -> return Some after, ChangedFiles.summarize exclusions changes
                    | Error _ -> return Some after, None
            | _ -> return before, None
        }

    /// Journals the workspace after a call that changed it (T205b), before the call's receipt: with
    /// the snapshot before it, what the agent changed, for diffs and undo.
    let journalChanged
        (kernel: SessionKernel<'K>)
        (prefix: string)
        (call: CallRef)
        (before: SnapshotRef option)
        (after: SnapshotRef option)
        : Eff<'R, unit> =
        eff {
            match before, after with
            | Some before, Some after when after.Tree <> before.Tree ->
                do!
                    (writerOf kernel.Session)
                        .Append(
                            $"{prefix}/step/{call.Step}/call/{call.Index}/attempt/{call.Attempt}/changed",
                            StepEvent.CallChanged { Call = call; Snapshot = after }
                        )
            | _ -> ()
        }

    let turn
        (context: TurnContext<'R>)
        (hands: Hands<'K>)
        (kernel: SessionKernel<'K>)
        (settings: CodeActSettings)
        (resume: Resumed option)
        =
        eff {
            let start = context.Turn
            let session = start.Session

            match ContentExclusions.compile settings.Exclusions, settings.Model |> Option.map ModelRef.tryParse with
            | Error issues, _ -> return Error("the content exclusions do not compile:\n" + Issue.renderAtMost 10 issues)
            | _, None -> return Error "no model is configured for the main role (model.role.main)"
            | _, Some(Error reason) -> return Error $"model.role.main is not a model: {reason}"
            | Ok exclusions, Some(Ok model) ->
                let core =
                    { CoreSettings.defaults hands.Workspace hands.Os with
                        CommandEnv = hands.CommandEnv
                        OutputChars = settings.OutputChars
                        KeepChars = settings.KeepChars
                        Exclusions = exclusions
                        Words = ShellSyntax.words (Workplace.create hands.Workspace hands.Os).Shell
                        Sandbox = hands.Sandbox
                        BlobRoot = hands.BlobRoot
                        EditGuard =
                            match settings.EditGuard with
                            | Lem.Variants.EditGuard.Off -> None
                            | Lem.Variants.EditGuard.Warn -> Some((seenOf session).Guard false)
                            | Lem.Variants.EditGuard.Require -> Some((seenOf session).Guard true)
                    }

                let limits: KernelLimits =
                    {
                        OutputChars = settings.OutputChars
                        Preview = settings.PreviewLimits
                        InlineBytes = settings.InlineBytes
                        ArgumentBytes = Some settings.ArgumentBytes
                        // All of a cut output comes back to be stored (T201a): at most a third of
                        // the argument bound in characters, so its JSON stays under it.
                        OverflowChars = Some(max 1 (settings.ArgumentBytes / 3))
                    }

                let caching =
                    config.Catalog model
                    |> Option.map (fun info -> info.Caps.Caching)
                    |> Option.defaultValue ModelCaps.minimal.Caching

                // The context window compaction keeps the prompt within.
                let window = config.Catalog model |> Option.map (fun info -> info.Limits.Context)

                // What earlier turns' cells asked of the history is theirs.
                let asks = asksOf session
                asks.Mode <- settings.Compaction.Mode
                asks.TakeCompact() |> ignore
                (contextOf session).Take() |> ignore
                (seenOf session).Take() |> ignore

                // The session's jobs: their numbers go on from the journal (T143).
                let sessionJobs = jobsOf session
                do! sessionJobs.Prepare()

                kernel.Begin(core, [ Ensure.summary ])

                let interpreter =
                    hands.Interpreter.Prompt settings.PromptStyle (kernel.Surface core)

                let started = EventRef.create (Session.stream session) start.Seq
                let state = TurnState settings

                // Typed: a generic local function (its environment left open) is a constrained generic
                // construct, and the turn would not compile to a state machine in Debug (FS3511).
                let record (what: string) (event: ContextEvent) : Eff<'R, unit> =
                    ContextLog.record
                        config.Sessions
                        config.Contexts
                        session
                        $"{started}/{what}"
                        (ContextEvent.withhold exclusions event)

                let reload: Eff<'R, Transcript> =
                    ContextLog.load config.Sessions config.Contexts session
                    |> Eff.map (fun history -> Transcript.ofItems history.Items)

                let prefix = string started

                // The turn's time budget (T155) counts from when its work began, as the session's log
                // says: the same in replay and after the host restarted.
                let! deadline =
                    match settings.TimeBudget with
                    | None -> Eff.ret None
                    | Some budget ->
                        eff {
                            let! history = ContextLog.load config.Sessions config.Contexts session

                            match TimeBudget.since session start.Turn history.Items with
                            | Some since -> return Some(since + budget)
                            | None ->
                                let! now = Clock.now
                                return Some(now + budget)
                        }

                // A turn the host stopped during goes on where it stopped: the call in doubt gets its
                // receipt from what people decided (or its new result, if they chose to run it again),
                // the calls after it are answered as not run, and the next step calls the model.
                match resume with
                | None -> ()
                | Some resumed ->
                    let halted = resumed.Halted
                    let call = halted.Started.Call
                    let! history = ContextLog.load config.Sessions config.Contexts session

                    let toolSet =
                        Instructions.recordedTools (Transcript.ofItems history.Items).Current
                        |> Option.defaultValue (Tools.current settings.Surface)

                    kernel.Begin(
                        core,
                        Ensure.all settings.Evidence history.State sessionJobs.Check
                        @ [ AgentBindings.ensure (agentsOf session) ]
                    )

                    let! executed, finished =
                        match resumed.Decided with
                        | Decided.Rerun _ ->
                            match Tools.decode toolSet.Surface halted.Call with
                            | Error message ->
                                Eff.ret (
                                    {
                                        Pieces = Recovery.rerun resumed.Decided :: Receipts.failed message
                                        IsError = true
                                        Restarted = None
                                        Approvals = []
                                        Jobs = []
                                        JobsEnded = []
                                        Changed = None
                                        Activity = []
                                    },
                                    None
                                )
                            | Ok action ->
                                eff {
                                    let again = { call with Attempt = call.Attempt + 1 }
                                    let! snapshot = snapshotOf hands settings $"{prefix} step {call.Step} again"

                                    let! executed, finished =
                                        runAction
                                            prefix
                                            hands
                                            kernel
                                            settings
                                            limits
                                            deadline
                                            again
                                            halted.Call
                                            action
                                            snapshot

                                    // The files the call changed this time (T205a).
                                    let! after, changed =
                                        changesAfter
                                            hands
                                            settings
                                            exclusions
                                            action
                                            snapshot
                                            $"{prefix} step {call.Step} again, after"

                                    do! journalChanged kernel prefix again snapshot after

                                    let executed = ChangedFiles.attach changed executed

                                    // A new kernel's note stays the receipt's first piece (`Receipt.Restarted`).
                                    let pieces =
                                        match executed.Restarted, executed.Pieces with
                                        | Some _, note :: rest -> note :: Recovery.rerun resumed.Decided :: rest
                                        | _, pieces -> Recovery.rerun resumed.Decided :: pieces

                                    // The retyped-text hint (T146b), from what the receipts before the
                                    // call's step showed.
                                    let hint =
                                        match action with
                                        | ToolAction.Cell input when settings.RetypedChars > 0 ->
                                            Retyped.shown
                                                exclusions
                                                (Transcript.ofItems history.Items)
                                                start.Turn
                                                halted.Step
                                            |> Retyped.afterRestart executed.Restarted executed.Pieces
                                            |> Retyped.hint settings.RetypedChars input
                                        | _ -> []

                                    return { executed with Pieces = pieces @ hint }, finished
                                }
                        | decided ->
                            let pieces, isError = Recovery.receipt settings.ReceiptChars resumed.Card decided

                            Eff.ret (
                                {
                                    Pieces = pieces
                                    IsError = isError
                                    Restarted = None
                                    Approvals = []
                                    Jobs = []
                                    JobsEnded = []
                                    Changed = None
                                    Activity = []
                                },
                                None
                            )

                    do!
                        record
                            $"step/{halted.Step}/receipt/{call.Index}"
                            (ContextEvent.Returned
                                {
                                    Turn = start.Turn
                                    Step = halted.Step
                                    Call = Some halted.Call.Id
                                    Name = halted.Call.Name
                                    Pieces = executed.Pieces
                                    IsError = executed.IsError
                                    Restarted = executed.Restarted
                                    Approvals = executed.Approvals
                                    Jobs = executed.Jobs
                                    JobsEnded = executed.JobsEnded
                                    Changed = executed.Changed
                                    Activity = executed.Activity
                                })

                    match finished with
                    | Some result -> state.Outcome <- Some(Ok result)
                    | None -> ()

                    for index, notRun in halted.NotRun do
                        do!
                            record
                                $"step/{halted.Step}/receipt/{index}"
                                (ContextEvent.Returned
                                    {
                                        Turn = start.Turn
                                        Step = halted.Step
                                        Call = Some notRun.Id
                                        Name = notRun.Name
                                        Pieces =
                                            if state.Outcome.IsSome then
                                                Receipts.skipped
                                            else
                                                Recovery.notRun
                                        IsError = true
                                        Restarted = None
                                        Approvals = []
                                        Jobs = []
                                        JobsEnded = []
                                        Changed = None
                                        Activity = []
                                    })

                    state.Step <- halted.Step

                while state.Outcome.IsNone do
                    state.Step <- state.Step + 1
                    let step = state.Step
                    let! delivered = context.Boundary step

                    // Agents the person asked for (`@name`, T213): the model is told to invoke each.
                    let sessionAgents = agentsOf context.Turn.Session

                    let asked =
                        (if step = 1 then context.Turn.Inputs else []) @ delivered
                        |> List.collect (fun input ->
                            match input.Content with
                            | InputContent.Text text -> AgentBindings.mentioned sessionAgents.Hands.List text
                            | _ -> [])
                        |> List.distinctBy _.Name
                        |> List.filter (fun agent -> not (List.contains agent.Name sessionAgents.Mentioned))

                    if not asked.IsEmpty then
                        sessionAgents.Mention(asked |> List.map _.Name)
                        state.Notes <- state.Notes @ [ AgentBindings.note asked ]

                    let! history = ContextLog.load config.Sessions config.Contexts session

                    // What the turn learns of the session's jobs (T143), from the log alone: jobs lost
                    // with an earlier host, and the notices of jobs that ended among its inputs.
                    if not state.JobsTaken then
                        state.JobsTaken <- true
                        let! lost = sessionJobs.Orphans history.Items
                        state.Notes <- state.Notes @ lost
                        do! sessionJobs.Delivered start.Inputs

                    do! sessionJobs.Delivered delivered
                    let transcript = Transcript.ofItems history.Items

                    let toolSet =
                        Instructions.recordedTools transcript.Current
                        |> Option.defaultValue (Tools.current settings.Surface)

                    let surface = toolSet.Surface

                    let sections =
                        Instructions.sections settings.PromptStyle toolSet interpreter hands.Sandbox hands.Variables

                    let! transcript =
                        match Transcript.reconcile sections transcript with
                        | None -> Eff.ret transcript
                        | Some event ->
                            eff {
                                do! record $"step/{step}/frame" event
                                let! history = ContextLog.load config.Sessions config.Contexts session
                                return Transcript.ofItems history.Items
                            }

                    kernel.Begin(
                        core,
                        Ensure.all settings.Evidence history.State sessionJobs.Check
                        @ [ AgentBindings.ensure (agentsOf session) ]
                    )

                    // What is left of the turn's time (T155): with a budget, the step's clock is read
                    // here rather than below.
                    let! stepNow =
                        match deadline with
                        | Some _ -> Clock.now |> Eff.map Some
                        | None -> Eff.ret None

                    let left =
                        match deadline, stepNow with
                        | Some deadline, Some now -> Some(deadline - now)
                        | _ -> None

                    let timeUp = left |> Option.exists (fun left -> left <= TimeSpan.Zero)

                    let overBudget =
                        timeUp
                        || step > settings.MaxSteps
                        || (settings.MaxTokens |> Option.exists (fun limit -> state.Tokens >= int64 limit))

                    if overBudget then
                        let used =
                            match settings.TimeBudget with
                            | Some budget when timeUp -> $"its time budget ({TimeBudget.describe budget})"
                            | _ when step > settings.MaxSteps -> $"its {settings.MaxSteps} steps"
                            | _ -> $"{state.Tokens} tokens"

                        let! asked =
                            ask
                                context
                                hands
                                settings
                                step
                                "budget"
                                $"The turn used {used}. Reply to let the agent go on, or say what to do instead."

                        state.Outcome <- Some asked
                    else
                        let cfg = PromptSettings.config settings.Prompt sections exclusions caching

                        let! now =
                            match stepNow with
                            | Some now -> Eff.ret now
                            | None -> Clock.now

                        // Live-pinned files as they are now, read through the hands (T201c).
                        let! files =
                            Eff.provide
                                hands.Env
                                (eff {
                                    let views = ResizeArray<FileView>()

                                    for path, lines in Views.pinnedFiles transcript do
                                        match! ContextBindings.readPinned core settings.OutputChars path lines with
                                        | Ok view -> views.Add view
                                        | Error _ -> ()

                                    return List.ofSeq views
                                })

                        // What is left of the turn's time, at every step (T155).
                        match settings.TimeBudget, left with
                        | Some budget, Some left ->
                            state.Notes <- state.Notes @ [ Instructions.timeLeft budget left (step = 1) ]
                        | _ -> ()

                        let live =
                            { Live.none with
                                Now = Some now.UnixMicroseconds
                                Files = files
                                Notes = state.Notes
                            }

                        state.Notes <- []

                        let template =
                            { ChatRequest.create model [] with
                                Tools = Tools.specs toolSet hands.Interpreter.Language
                                MaxOutputTokens = settings.MaxOutputTokens
                            }

                        state.Shape <- Some(cfg, live, template)

                        match!
                            compactBefore
                                record
                                reload
                                state
                                window
                                (asks.TakeCompact())
                                (cfg, live, template)
                                transcript
                        with
                        | Error reason -> state.Outcome <- Some(Error reason)
                        | Ok(compacted, notes) ->
                            let live = { live with Notes = live.Notes @ notes }

                            // The call; a request that overflows the window is compacted and sent again,
                            // once a step.
                            let mutable transcript = compacted
                            let mutable outcome = None
                            let mutable overflowed = false

                            while outcome.IsNone do
                                let rendered = Render.render cfg transcript live
                                // What the edit guard checks against while this step's actions run.
                                (seenOf session).Observe rendered.Seen
                                let request = Render.request cfg template rendered

                                match! call settings request with
                                | Called.Overflow(limit, reason) when
                                    not overflowed && settings.Compaction.Mode <> CompactionMode.Off
                                    ->
                                    overflowed <- true

                                    match!
                                        compactNow
                                            record
                                            reload
                                            state
                                            (limit |> Option.orElse window)
                                            cfg
                                            template
                                            (transcript, rendered)
                                            None
                                    with
                                    | Ok after -> transcript <- after
                                    | Error why ->
                                        outcome <-
                                            Some(
                                                Called.Failed $"{reason}, and it could not be compacted: {why}",
                                                transcript,
                                                rendered,
                                                request
                                            )
                                | Called.Overflow(_, reason) ->
                                    outcome <-
                                        Some(
                                            Called.Failed $"{reason}, and compaction is off",
                                            transcript,
                                            rendered,
                                            request
                                        )
                                | called -> outcome <- Some(called, transcript, rendered, request)

                            let called, transcript, rendered, request = outcome.Value

                            match called with
                            | Called.Failed reason
                            | Called.Overflow(_, reason) -> state.Outcome <- Some(Error reason)
                            | Called.Reply response ->
                                state.Tokens <- state.Tokens + int64 response.Usage.Input + int64 response.Usage.Output

                                do!
                                    record
                                        $"step/{step}/reply"
                                        (ContextEvent.Replied
                                            {
                                                Turn = start.Turn
                                                Step = step
                                                Shown = rendered.Prompt.Suffix
                                                Parts = response.Parts
                                                Used =
                                                    Some
                                                        {
                                                            Model = request.Model
                                                            Tokens = response.Usage
                                                            Context = window
                                                            Cost =
                                                                config.Catalog request.Model
                                                                |> Option.bind _.Cost
                                                                |> Option.map (fun prices ->
                                                                    Usage.cost prices response.Usage)
                                                        }
                                            })

                                let calls = callsOf response.Parts
                                let cut = response.Stop = StopReason.MaxTokens
                                // A reply still refused after its retries ends the turn at once; its calls, which
                                // may be cut, do not run.
                                let refused = isRefused response

                                if refused then
                                    state.Outcome <- Some(Error(refusedReason response))

                                // Every call of the reply, in order, each answered by its receipt; the loop
                                // guard's verdict.
                                let actions: Eff<'R, (string * int) option> =
                                    eff {
                                        let mutable stop = None
                                        let mutable snapshot = None
                                        // What the receipts this step's prompt showed hold (T146b), once
                                        // a cell needs it.
                                        let mutable shown = None

                                        for index, toolCall in List.indexed calls do
                                            let decoded =
                                                if state.Outcome.IsSome then
                                                    None
                                                else
                                                    Some(Tools.decode surface toolCall)

                                            // The workspace before the step's first action.
                                            match decoded, snapshot with
                                            | Some(Ok _), None ->
                                                let! before = snapshotOf hands settings $"{prefix} step {step}"
                                                snapshot <- Some before
                                            | _ -> ()

                                            let! executed, finished =
                                                match decoded with
                                                | None ->
                                                    Eff.ret (
                                                        {
                                                            Pieces =
                                                                if refused then Receipts.refused else Receipts.skipped
                                                            IsError = true
                                                            Restarted = None
                                                            Approvals = []
                                                            Jobs = []
                                                            JobsEnded = []
                                                            Changed = None
                                                            Activity = []
                                                        },
                                                        None
                                                    )
                                                | Some(Error message) ->
                                                    Eff.ret (
                                                        {
                                                            Pieces = Receipts.failed message
                                                            IsError = true
                                                            Restarted = None
                                                            Approvals = []
                                                            Jobs = []
                                                            JobsEnded = []
                                                            Changed = None
                                                            Activity = []
                                                        },
                                                        None
                                                    )
                                                | Some(Ok action) ->
                                                    let call: CallRef =
                                                        {
                                                            Turn = start.Turn
                                                            Step = step
                                                            Index = index + 1
                                                            Id = toolCall.Id
                                                            Attempt = 1
                                                        }

                                                    runAction
                                                        prefix
                                                        hands
                                                        kernel
                                                        settings
                                                        limits
                                                        deadline
                                                        call
                                                        toolCall
                                                        action
                                                        (snapshot |> Option.flatten)

                                            // The files the action changed (T205a): the snapshot after it
                                            // is the one before the next action.
                                            let! after, changed =
                                                match decoded with
                                                | Some(Ok action) ->
                                                    changesAfter
                                                        hands
                                                        settings
                                                        exclusions
                                                        action
                                                        (snapshot |> Option.flatten)
                                                        $"{prefix} step {step} call {index + 1}"
                                                | _ -> Eff.ret (snapshot |> Option.flatten, None)

                                            match decoded with
                                            | Some(Ok _) ->
                                                do!
                                                    journalChanged
                                                        kernel
                                                        prefix
                                                        {
                                                            Turn = start.Turn
                                                            Step = step
                                                            Index = index + 1
                                                            Id = toolCall.Id
                                                            Attempt = 1
                                                        }
                                                        (snapshot |> Option.flatten)
                                                        after
                                            | _ -> ()

                                            match decoded with
                                            | Some(Ok _) -> snapshot <- Some after
                                            | _ -> ()

                                            let executed = ChangedFiles.attach changed executed

                                            // A cell that retyped what an earlier receipt showed ends
                                            // its receipt with a hint naming where it is (T146b), from
                                            // the transcript this step rendered alone.
                                            let hint =
                                                match decoded with
                                                | Some(Ok(ToolAction.Cell input)) when settings.RetypedChars > 0 ->
                                                    let now =
                                                        shown
                                                        |> Option.defaultWith (fun () ->
                                                            Retyped.shown exclusions transcript start.Turn step)
                                                        |> Retyped.afterRestart executed.Restarted executed.Pieces

                                                    shown <- Some now
                                                    Retyped.hint settings.RetypedChars input now
                                                | _ -> []

                                            do!
                                                record
                                                    $"step/{step}/receipt/{index + 1}"
                                                    (ContextEvent.Returned
                                                        {
                                                            Turn = start.Turn
                                                            Step = step
                                                            Call = Some toolCall.Id
                                                            Name = toolCall.Name
                                                            // What the edit guard said and what
                                                            // edits changed (T204b), then the hint.
                                                            Pieces = executed.Pieces @ (seenOf session).Take() @ hint
                                                            IsError = executed.IsError
                                                            Restarted = executed.Restarted
                                                            Approvals = executed.Approvals
                                                            Jobs = executed.Jobs
                                                            JobsEnded = executed.JobsEnded
                                                            Changed = executed.Changed
                                                            Activity = executed.Activity
                                                        })

                                            // What the cell asked to pin or unpin, after its receipt (T201c).
                                            for i, event in List.indexed ((contextOf session).Take()) do
                                                do! record $"step/{step}/receipt/{index + 1}/context/{i + 1}" event

                                            match finished with
                                            | Some result -> state.Outcome <- Some(Ok result)
                                            | None ->
                                                let print =
                                                    LoopGuard.fingerprint
                                                        toolCall.Name
                                                        toolCall.Arguments
                                                        executed.Pieces

                                                let guard, verdict =
                                                    LoopGuard.observe settings.LoopRepeats print state.Guard

                                                state.Guard <- guard

                                                match verdict with
                                                | LoopVerdict.Stop count when stop.IsNone ->
                                                    stop <- Some(toolCall.Name, count)
                                                | LoopVerdict.Warn count ->
                                                    state.Notes <- state.Notes @ [ Instructions.loopWarning count ]
                                                | _ -> ()

                                        return stop
                                    }

                                // Compaction prepared in the background (spec §5): when the prompt reached
                                // the threshold, the model summarizes the oldest history while the actions
                                // run; the next call records it first.
                                let background =
                                    match settings.Compaction.Mode, window with
                                    | CompactionMode.Auto, Some w when not state.AutoFailed && not refused ->
                                        let used =
                                            if response.Usage.Input > 0 then
                                                int64 response.Usage.Input + int64 response.Usage.Output
                                            else
                                                int64 (Tokens.ofRequest request) + int64 response.Usage.Output

                                        if used * 100L >= int64 w * int64 settings.Compaction.Threshold then
                                            let keep, fits = budgetOf settings window (int (min used 2000000000L))

                                            Compaction.choose
                                                keep
                                                fits
                                                (Compaction.cuts transcript rendered template.Tools)
                                        else
                                            None
                                    | _ -> None

                                let! stop =
                                    match background with
                                    | None -> actions
                                    | Some cut ->
                                        eff {
                                            let! stop, prepared =
                                                Eff.both actions (prepare settings cfg template rendered cut)

                                            match prepared with
                                            | Ok summary -> state.Prepared <- Some summary
                                            | Error _ -> state.AutoFailed <- true

                                            return stop
                                        }

                                if state.Outcome.IsNone then
                                    if cut then
                                        if settings.LengthCut = LengthPolicy.Fail then
                                            state.Outcome <- Some(Error "the model's reply was cut at the output limit")
                                        else
                                            state.Cuts <- state.Cuts + 1

                                            if state.Cuts > settings.LengthRetries then
                                                state.Outcome <-
                                                    Some(
                                                        Error
                                                            $"the model's replies were cut at the output limit {state.Cuts} times in a row"
                                                    )
                                            else
                                                state.Notes <- state.Notes @ [ Instructions.lengthCut ]
                                    else
                                        state.Cuts <- 0

                                if state.Outcome.IsNone then
                                    match stop with
                                    | Some(tool, count) ->
                                        let! asked =
                                            ask
                                                context
                                                hands
                                                settings
                                                step
                                                "loop"
                                                $"The agent did the same thing ({tool}) {count} times with the same result and stopped. How should it go on?"

                                        state.Outcome <- Some asked
                                    | None ->
                                        match response.Stop with
                                        | StopReason.ContextWindow when settings.Compaction.Mode = CompactionMode.Off ->
                                            state.Outcome <-
                                                Some(
                                                    Error
                                                        "the context window filled up during the model's reply, and compaction is off"
                                                )
                                        | StopReason.ContextWindow -> state.Force <- true
                                        | StopReason.Pause when calls.IsEmpty -> ()
                                        | _ when calls.IsEmpty && not cut ->
                                            let text = textOf response.Parts

                                            match settings.TextOnly with
                                            | TextOnlyPolicy.Nudge when not state.Nudged ->
                                                state.Nudged <- true
                                                state.Notes <- state.Notes @ [ Instructions.nudge ]
                                            | TextOnlyPolicy.Done when
                                                (Ensure.all settings.Evidence history.State sessionJobs.Check
                                                 @ [ AgentBindings.ensure (agentsOf session) ]
                                                 |> List.collect (fun check -> check (TurnResult.Done(text, [], None))))
                                                    .IsEmpty
                                                ->
                                                state.Outcome <- Some(Ok(TurnResult.Done(text, [], None)))
                                            | _ ->
                                                let! asked = ask context hands settings step "reply" text
                                                state.Outcome <- Some asked
                                        | _ ->
                                            let left = settings.MaxSteps - step

                                            if left = 3 then
                                                state.Notes <- state.Notes @ [ Instructions.budgetWarning left ]

                // The turn ends: a summary prepared during its last step, or one its last cell asked for,
                // is recorded now, so the next turn starts compacted.
                let asked = asks.TakeCompact()

                if state.Prepared.IsSome || asked.IsSome then
                    let! transcript = reload

                    match state.Prepared, state.Shape with
                    | Some summary, _ ->
                        state.Prepared <- None
                        let! _ = collapse record reload state transcript summary
                        ()
                    | None, Some(cfg, live, template) when settings.Compaction.Mode <> CompactionMode.Off ->
                        let rendered = Render.render cfg transcript { live with Notes = [] }

                        let! _ =
                            compactNow
                                record
                                reload
                                state
                                window
                                cfg
                                template
                                (transcript, rendered)
                                (Option.flatten asked)

                        ()
                    | _ -> ()

                return state.Outcome.Value
        }

    let run (context: TurnContext<'R>) : Eff<'R, Result<TurnResult, string>> =
        eff {
            let start = context.Turn
            let! variants = config.Profile start.Profile
            let! settings = CodeActSettings.ofVariants variants

            match! config.Hands start with
            | Error reason -> return Error $"the session's environment is not available: {reason}"
            | Ok hands ->
                let kernel = kernelOf start.Session

                envs[start.Session] <- hands.Env
                (jobsOf start.Session).Hands <- hands.Jobs
                snapshotsAt[start.Session] <- hands.Snapshots
                (agentsOf start.Session).Hands <- hands.Agents
                (agentsOf start.Session).Begin()
                (ledgerOf start.Session).Hands <- hands.Ledger
                (ledgerOf start.Session).Turn <- Some start
                kernel.Allowed <- hands.Agents.Allowed
                let! held = kernel.Enter()
                use _ = held
                return! turn context hands kernel settings None
        }

    /// The workspace's changes since a snapshot, or why they are not known.
    let changesSince
        (hands: Result<Hands<'K>, string>)
        (before: SnapshotRef option)
        : Eff<'R, Result<FileChange list, string>> =
        eff {
            match hands, before with
            | Error reason, _ -> return Error $"the environment is not available: {reason}"
            | Ok hands, _ when hands.Snapshots.IsNone -> return Error "the environment has no workspace snapshots"
            | Ok _, None ->
                return Error "no snapshot of the workspace was recorded before the step (codeact.journal.snapshots)"
            | Ok hands, Some before ->
                match hands.Snapshots with
                | None -> return Error "the environment has no workspace snapshots"
                | Some snapshots ->
                    match! takeSnapshot snapshots "after the host stopped" with
                    | Error e -> return Error(string e)
                    | Ok after ->
                        match! diffSnapshots snapshots before after with
                        | Ok changes -> return Ok changes
                        | Error e -> return Error(string e)
        }

    /// A turn the host stopped during (spec §5, crash recovery): if a call started and has no receipt,
    /// the turn pauses on a decision with the evidence the logs and the workspace give, and goes on
    /// with what people decide; otherwise nothing is in doubt, and the session abandons it.
    let recover (context: TurnContext<'R>) : Eff<'R, Result<TurnResult, string> option> =
        eff {
            let start = context.Turn
            let session = start.Session
            let! journal = journalOf session
            let! history = ContextLog.load config.Sessions config.Contexts session

            match Recovery.find (ContextLog.stream session) start.Turn history.Items journal with
            | None -> return None
            | Some halted ->
                let! variants = config.Profile start.Profile
                let! settings = CodeActSettings.ofVariants variants
                let! hands = config.Hands start
                let! changes = changesSince hands halted.Started.Snapshot

                let card =
                    Recovery.card halted (Recovery.evidence halted.Started.Call journal changes)

                let request = Recovery.request halted card

                match! context.Open request with
                | Error rejection ->
                    return Some(Error $"the decision about the call in doubt could not be opened: {rejection.Message}")
                | Ok opened ->
                    let! resolution = context.Await request.Id opened

                    let resumed =
                        {
                            Halted = halted
                            Card = card
                            Decided = Recovery.decided resolution
                        }

                    match hands with
                    | Error reason -> return Some(Error $"the session's environment is not available: {reason}")
                    | Ok hands ->
                        let kernel = kernelOf session
                        envs[session] <- hands.Env
                        (jobsOf session).Hands <- hands.Jobs
                        snapshotsAt[session] <- hands.Snapshots
                        (agentsOf session).Hands <- hands.Agents
                        (agentsOf session).Begin()
                        (ledgerOf session).Hands <- hands.Ledger
                        (ledgerOf session).Turn <- Some start
                        kernel.Allowed <- hands.Agents.Allowed
                        let! held = kernel.Enter()
                        use _ = held
                        let! result = turn context hands kernel settings (Some resumed)
                        return Some result
        }

    /// The turn runner sessions run their turns with.
    member _.Runner: TurnRunner<'R> = { Run = run; Recover = recover }

    /// The kernel of a session, if it has one.
    member _.Kernel(session: string) : Kernel option =
        match kernels.TryGetValue session with
        | true, kernel -> kernel.Kernel
        | _ -> None

    /// Closes a session's kernel and forgets it (an agent's session whose run ended, T213c): a later
    /// turn of the session starts a new one.
    member _.Release(session: string) : Task =
        task {
            match kernels.TryRemove session with
            | true, kernel ->
                match envs.TryGetValue session with
                | true, env -> do! Eff.run env (kernel.Close())
                | _ -> ()
            | _ -> ()
        }

    /// Closes every session's kernel (the host stops).
    member _.Close() : Task =
        task {
            for entry in kernels do
                match envs.TryGetValue entry.Key with
                | true, env -> do! Eff.run env (entry.Value.Close())
                | _ -> ()
        }

    override _.ToString() = "CodeAct"

[<RequireQualifiedAccess>]
module CodeAct =
    /// The CodeAct strategy over a configuration.
    let create<'R, 'K
        when 'R :> IClock
        and 'R :> IScopeWith<'R>
        and 'R :> ILlm
        and 'K :> IShell
        and 'K :> IFs
        and 'K :> IFsOps
        and 'K :> Lem.Store.IBlobs
        and 'K :> IIds
        and 'K :> IClock
        and 'K :> IScopeWith<'K>>
        (config: CodeActConfig<'R, 'K>)
        : CodeAct<'R, 'K> =
        CodeAct config
