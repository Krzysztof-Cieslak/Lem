namespace Lem.Host

open System
open System.Collections.Concurrent
open System.Threading
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Sdk
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Prompt
open Lem.CodeAct
open Lem.Runs
open Lem.Runs.Host
open Lem.Agents

/// The agents a host offers (spec §7, T213): the catalog (built-ins, the host's `agents` directory,
/// extensions' `agent` contributions, and in a trusted project its `.lem/agents` and the agents imported from
/// `.claude/agents` and `.opencode/agent`), the run program that does an invocation's work in a child
/// session, and the hands' agents each session gets.
[<RequireQualifiedAccess>]
module AgentCatalog =
    let private markdown (dir: string) : Eff<HostEnv, (string * string) list> =
        eff {
            match! Fs.list dir with
            | Error _ -> return []
            | Ok entries ->
                let files =
                    entries
                    |> List.filter (fun e ->
                        e.Kind = EntryKind.File && e.Name.EndsWith(".md", StringComparison.Ordinal))
                    |> List.sortBy _.Name

                let! read =
                    files
                    |> Eff.traverse (fun e -> Fs.readText e.Path |> Eff.map (fun r -> e.Path, r))

                return
                    read
                    |> List.choose (fun (path, r) -> r |> Result.toOption |> Option.map (fun text -> path, text))
        }

    /// The catalog of a host: `hostDir` is the host's agents directory; project files only when trusted.
    let load
        (hostDir: string)
        (workspace: string)
        (trusted: bool)
        (contributions: (string * Json) list)
        : Eff<HostEnv, Catalog> =
        eff {
            let join (parts: string list) =
                IO.Path.Combine(Array.ofList (workspace :: parts))

            let mutable catalog = Catalog.builtIn

            let! host = markdown hostDir

            for path, text in host do
                catalog <- Catalog.addResult path (Definition.ofMarkdown (AgentSource.Host path) path text) catalog

            for extension, json in contributions do
                catalog <-
                    Catalog.addResult extension (Definition.ofJson (AgentSource.Extension extension) "" "" json) catalog

            if trusted then
                let! claude = markdown (join [ ".claude"; "agents" ])

                for path, text in claude do
                    catalog <- Catalog.addResult path (Import.claudeCode path text |> Result.map _.Agent) catalog

                for dir in [ "agent"; "agents" ] do
                    let! opencode = markdown (join [ ".opencode"; dir ])

                    for path, text in opencode do
                        catalog <- Catalog.addResult path (Import.openCode path text |> Result.map _.Agent) catalog

                let! project = markdown (join [ ".lem"; "agents" ])

                for path, text in project do
                    catalog <-
                        Catalog.addResult path (Definition.ofMarkdown (AgentSource.Project path) path text) catalog

            return catalog
        }

/// What the agent program and invocations need from the host.
[<NoEquality; NoComparison>]
type AgentServices =
    {
        Catalog: Catalog
        Sessions: SessionHost<HostEnv>
        Contexts: EventLog<ContextEvent>
        /// Indexes and starts a session: in the environment given, or the host's workspace.
        StartSession: Attribution -> string -> string option -> string option -> Eff<HostEnv, Result<unit, string>>
        /// Sets a session's variant overrides.
        SetOverrides: string -> string -> (string * Json option) list -> Eff<HostEnv, Result<unit, string>>
        /// Creates a root run (indexed), for the session that started it if one did (T304j: its notes reach
        /// that session).
        CreateRoot: Attribution -> string option -> RunSpec -> Eff<HostEnv, Outcome>
        /// A run's progress note was recorded (T304j: the run, the `Noted` event's sequence number, the
        /// text): tells the session the run acts for, once.
        Noted: string -> int64 -> string -> Eff<HostEnv, unit>
        /// How many invocations a session runs at once.
        Concurrency: int
        /// A safe-output kind by name (T405), as extensions contribute it.
        OutputKind: string -> SafeOutputKind option
        /// An invocation's session finished its work (T213c): its kernels stop, so an agent's kernels
        /// do not outlive its run (a resumed session starts new ones).
        Ended: string -> Eff<HostEnv, unit>
    }

    override _.ToString() = "agent services"

/// A run a session's host call started (T304k), as `HostAgents` follows it.
type internal TrackedRun =
    {
        Session: string
        /// The order runs were started in.
        Seq: int64
        Run: AbandonedRun
        /// The call that started it still waits for it.
        Waiting: bool
        /// A stopped cell's receipt named it (`Agents.Abandon`).
        Named: bool
        /// For a child run: its parent run and the step there that holds it.
        Held: (string * string) option
    }

/// How a run ended, as a session's notice says it (T304k): a word, and its summary or reason.
[<RequireQualifiedAccess>]
module RunEnds =
    /// The most characters of a run's output a notice carries.
    [<Literal>]
    let MaxChars = 2000

    let private cut (text: string) =
        if text.Length <= MaxChars then
            text
        else
            text.Substring(0, MaxChars) + " …"

    let describe (ended: RunEnd) : string * string =
        match ended with
        | RunEnd.Complete(output, _) ->
            let summary =
                match Json.tryField "summary" output with
                | Some(Json.String summary) -> summary
                | _ ->
                    match output with
                    | Json.Null -> ""
                    | Json.String text -> text
                    | json -> Json.serialize json

            "completed", cut summary
        | RunEnd.Failed reason -> "failed", cut reason
        | RunEnd.Impossible evidence -> "impossible", cut (evidence |> List.map _.Summary |> String.concat "; ")
        | RunEnd.Cancelled reason -> "cancelled", cut reason

/// Invocations of agents on a host: each is a run of kind `agent` whose program does the work in a child
/// session (spec §7.4).
[<Sealed>]
type HostAgents(services: AgentServices) =
    let by = Attribution.system "agents"
    let runsRef: RunHost<HostEnv> option ref = ref None
    // The child sessions of invocations, by session: what they may use (rebuilt as runs are driven).
    let invocations = ConcurrentDictionary<string, Invocation>(StringComparer.Ordinal)
    let gates = ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal)
    // The run each invocation's session works for, by session (its nested invocations are its children).
    let runOfSession = ConcurrentDictionary<string, string>(StringComparer.Ordinal)

    let runs () =
        match runsRef.Value with
        | Some runs -> runs
        | None -> invalidOp "the run host is not ready"

    // Runs sessions' host calls started (`workflow.run`, `agents.*`, T304k), by run, until they end or
    // their call gets the result: whose, in which order, whether the call still waits, and whether a
    // receipt named it.
    let tracked =
        Collections.Generic.Dictionary<string, TrackedRun>(StringComparer.Ordinal)

    let mutable trackedSeq = 0L
    // The runs whose end sessions wait to hear of, by run: one watcher each.
    let watchers =
        ConcurrentDictionary<string, Threading.Tasks.Task>(StringComparer.Ordinal)

    let runsBy = Attribution.system "runs"

    /// For an agent's session: the session it acts for, the first caller up its chain that is no agent's
    /// (T213c).
    let actingFor (session: string) : string option =
        match invocations.TryGetValue session with
        | true, invocation ->
            let mutable root = invocation.Caller
            let mutable hops = 0

            while hops < 64 && invocations.ContainsKey root do
                root <- invocations[root].Caller
                hops <- hops + 1

            Some root
        | _ -> None

    /// The session watches a run its cell stopped waiting for: told when it ends (T304k).
    let watchRun (session: string) (run: string) : Eff<HostEnv, unit> =
        SessionHost.send
            services.Sessions
            session
            (IdempotencyKey($"runs/{run}/watched"))
            runsBy
            (Lem.Sessions.Command.WatchRun run)
        |> Eff.ignore

    /// Waits, in the run host's environment (not a call's), for the run's end and tells the session,
    /// once (keyed by the run): one watcher per run at a time. A watcher that fails leaves no entry, so a
    /// later follow of the run (another stopped cell's, a restart's) watches it again.
    let follow (session: string) (run: string) : Eff<HostEnv, unit> =
        fun _ ->
            let host = runs ()
            // Whether this watcher is the run's: it starts only once it is in `watchers`.
            let mine =
                Threading.Tasks.TaskCompletionSource<bool>(
                    Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                )

            let watcher: Eff<HostEnv, unit> =
                fun env ->
                    task {
                        let! go = mine.Task

                        if go then
                            try
                                let! ended = RunHost.awaitEnd host run env
                                let how, summary = RunEnds.describe ended

                                let! _ =
                                    SessionHost.send
                                        services.Sessions
                                        session
                                        (IdempotencyKey($"runs/{run}/ended"))
                                        runsBy
                                        (Lem.Sessions.Command.NotifyRunEnded(run, how, summary))
                                        env

                                lock tracked (fun () -> tracked.Remove run |> ignore)
                            finally
                                watchers.TryRemove run |> ignore
                    }

            let candidate = lazy (Eff.run host.Env watcher :> Threading.Tasks.Task)
            let stored = watchers.GetOrAdd(run, (fun _ -> candidate.Force()))

            if candidate.IsValueCreated then
                mine.TrySetResult(obj.ReferenceEquals(stored, candidate.Value)) |> ignore

            Threading.Tasks.Task.FromResult()

    /// Ends the step of the parent run that holds a child run its call stopped waiting for (T304k): the
    /// child goes on and still reports its end to the parent, but the parent no longer waits for it, so an
    /// agent's run completes once its session finished, with the runs it left going (a live step keeps
    /// the parent's `Complete` rejected, and nothing drives the parent again). A step that ended
    /// meanwhile, the child's end first, is left as it is.
    let release (held: (string * string) option) : Eff<HostEnv, unit> =
        match held with
        | None -> Eff.ret ()
        | Some(parent, step) ->
            RunHost.send
                (runs ())
                parent
                (IdempotencyKey($"run/{parent}/{step}/released"))
                by
                (Lem.Runs.Command.EndStep(
                    step,
                    Lem.Runs.StepOutcome.Failed "the call stopped waiting for its run; the run goes on"
                ))
            |> Eff.ignore

    /// Waits for the end of a run a session's host call started (T304k), while the call waits: if the
    /// call is cancelled (its cell was stopped or interrupted, or its kernel died), the run goes on, and
    /// a session watches it and is told when it ends: the calling one, or for an agent's session the
    /// session the agent acts for (`ToldTo`), as its notes go there (T304j): an invocation ends with its
    /// turn, and nothing would supervise a turn a run's end started in its own session then. `None` then.
    /// A failure while it waits is the call's: it does not read as the run going on. `held` is the parent
    /// run and step that hold a child run, released then.
    let awaitRun
        (session: string)
        (run: AbandonedRun)
        (held: (string * string) option)
        (call: CancellationToken)
        : Eff<HostEnv, RunEnd option> =
        eff {
            let run = { run with ToldTo = actingFor session }
            let told = defaultArg run.ToldTo session

            lock tracked (fun () ->
                trackedSeq <- trackedSeq + 1L

                tracked[run.Run] <-
                    {
                        Session = session
                        Seq = trackedSeq
                        Run = run
                        Waiting = true
                        Named = false
                        Held = held
                    })

            let! outcome =
                Eff.catch (
                    Eff.withScope (fun scope -> { scope with Cancellation = call }) (RunHost.awaitEnd (runs ()) run.Run)
                )

            let untrack () =
                lock tracked (fun () ->
                    match tracked.TryGetValue run.Run with
                    | true, t when t.Waiting -> tracked.Remove run.Run |> ignore
                    | _ -> ())

            match outcome with
            | Ok ended ->
                // The call gets it, unless its cell was stopped meanwhile (then the watcher tells).
                untrack ()
                return Some ended
            | Error e when not call.IsCancellationRequested ->
                untrack ()
                return raise (exn ($"waiting for run {run.Run} failed: {e.Message}", e))
            | Error _ ->
                let detach =
                    lock tracked (fun () ->
                        match tracked.TryGetValue run.Run with
                        | true, t when t.Waiting ->
                            tracked[run.Run] <- { t with Waiting = false }
                            true
                        | _ -> false)

                if detach then
                    do! Eff.shield (watchRun told run.Run)
                    do! follow told run.Run
                    do! Eff.shield (release held)

                return None
        }

    let typeOf (name: string) =
        Handoffs.tryFind services.Catalog.Types name

    /// The turn the session runs next (its turns so far, plus one).
    let nextTurn (session: string) : Eff<HostEnv, int * int64> =
        SessionHost.state services.Sessions session
        |> Eff.map (fun snapshot -> snapshot.State.Turns + 1, snapshot.Seq)

    /// The turn the next prompt starts, once the session runs no turn. After a host restart the session may
    /// still be recovering a turn the host stopped during: a prompt sent then would wait in the queue, and
    /// the session, held after the recovered turn is abandoned, would never start it (spec §5: nothing
    /// auto-resumes; T213b). So wait for that turn to end first: a prompt to a held session starts a turn.
    let rec idleTurn (session: string) : Eff<HostEnv, int * int64> =
        eff {
            let! snapshot = SessionHost.state services.Sessions session

            match snapshot.State.Running with
            | None -> return snapshot.State.Turns + 1, snapshot.Seq
            | Some running ->
                let! _ =
                    EventLog.subscribe services.Sessions.Log (Session.stream session) snapshot.Seq (fun recorded ->
                        eff {
                            match recorded.Event with
                            | Lem.Sessions.Event.TurnEnded(t, _, _) when t >= running.Turn -> return false
                            | _ -> return true
                        })

                return! idleTurn session
        }

    let awaitTurn (session: string) (after: int64) (turn: int) : Eff<HostEnv, TurnEnd> =
        eff {
            let ended = ref None

            let! _ =
                EventLog.subscribe services.Sessions.Log (Session.stream session) after (fun recorded ->
                    eff {
                        match recorded.Event with
                        | Lem.Sessions.Event.TurnEnded(t, how, _) when t >= turn ->
                            ended.Value <- Some how
                            return false
                        | _ -> return true
                    })

            return ended.Value |> Option.defaultValue (TurnEnd.Abandoned "the session's log ended")
        }

    /// What the session's replies of turns from `fromTurn` on cost.
    let spentSince (session: string) (fromTurn: int) : Eff<HostEnv, Spend> =
        eff {
            let! events = EventLog.readAll services.Contexts (ContextLog.stream session) 0L

            return
                events
                |> List.fold
                    (fun (spend: Spend) recorded ->
                        match recorded.Event with
                        | ContextEvent.Replied reply when reply.Turn >= fromTurn ->
                            match reply.Used with
                            | Some used ->
                                {
                                    Usd = spend.Usd + defaultArg used.Cost 0m
                                    Tokens = spend.Tokens + int64 (used.Tokens.Input + used.Tokens.Output)
                                    Steps = spend.Steps
                                }
                            | None -> spend
                        | _ -> spend)
                    Spend.zero
        }

    let overridesOf (agent: AgentDef) : (string * Json option) list =
        [
            match agent.Model with
            | Some(ModelChoice.Ref model) -> "model.role.main", Some(Json.String model)
            | _ -> ()
            match agent.Budget.Turns with
            | Some turns -> "codeact.budget.steps", Some(Json.int turns)
            | None -> ()
            match agent.Budget.Tokens with
            | Some tokens -> "codeact.budget.tokens", Some(Json.int64 tokens)
            | None -> ()
            match agent.Budget.Wall with
            | Some wall -> "codeact.budget.seconds", Some(Json.int64 wall)
            | None -> ()
        ]

    /// Starts the invocation's session: fresh, a fork of the caller's, or the session already there.
    let ensureSession (run: string) (invocation: Invocation) (agent: AgentDef) : Eff<HostEnv, Result<unit, string>> =
        eff {
            let! head = EventLog.head services.Sessions.Log (Session.stream invocation.Session)

            if head > 0L then
                return Ok()
            else
                let! started =
                    match invocation.Context with
                    | "shared" ->
                        eff {
                            let! forked =
                                SessionHost.send
                                    services.Sessions
                                    invocation.Caller
                                    (IdempotencyKey("run/" + run + "/fork"))
                                    by
                                    (Lem.Sessions.Command.Fork(invocation.Session, None))

                            match forked with
                            | Accepted _ ->
                                let! _ =
                                    EventLog.subscribe
                                        services.Sessions.Log
                                        (Session.stream invocation.Caller)
                                        0L
                                        (fun recorded ->
                                            eff {
                                                match recorded.Event with
                                                | Lem.Sessions.Event.ForkReady child
                                                | Lem.Sessions.Event.ForkFailed(child, _) when
                                                    child = invocation.Session
                                                    ->
                                                    return false
                                                | _ -> return true
                                            })

                                let! childHead =
                                    EventLog.head services.Sessions.Log (Session.stream invocation.Session)

                                return
                                    if childHead > 0L then
                                        Ok()
                                    else
                                        Error "the caller's session could not be forked"
                            | Rejected rejection -> return Error(string rejection)
                            | Stopped -> return Error "the caller's session stopped"
                        }
                    | _ ->
                        services.StartSession
                            by
                            invocation.Session
                            (Some(agent.Name + " (agent)"))
                            invocation.Environment

                match started with
                | Error e -> return Error e
                | Ok() ->
                    match overridesOf agent with
                    | [] -> return Ok()
                    | changes -> return! services.SetOverrides invocation.Session ("run/" + run + "/overrides") changes
        }

    /// The work of the invocation's one step: prompt the child session, wait for its turn, read the output
    /// (asking again, at most `Invocation.Retries` times, when it does not fit its type), charge what it
    /// cost.
    let work
        (run: string)
        (invocation: Invocation)
        (agent: AgentDef)
        (handle: StepHandle<HostEnv>)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            let outputType =
                match invocation.OutputType with
                | Some(name, schema) -> Some(Handoffs.ofJsonSchema name schema)
                | None -> typeOf (defaultArg agent.Output Handoffs.DefaultOutput)

            match typeOf (defaultArg agent.Input Handoffs.DefaultInput), outputType with
            | None, _
            | _, None -> return Error $"{agent.Name}'s types are not in the catalog"
            | Some inputType, Some outputType ->
                match! ensureSession run invocation agent with
                | Error e -> return Error e
                | Ok() ->
                    let! firstTurn, _ = nextTurn invocation.Session
                    let mutable attempt = 0
                    let mutable result = None

                    let mutable text =
                        Invocation.prompt agent inputType.Name outputType.Name outputType.Schema invocation.Input

                    // A person who interrupts the agent's turn (attached to it from the runs panel) pauses the
                    // invocation, not fails it: it waits for the session's next turn, which they start by
                    // prompting it, and that turn's result is the step's (T304i). Cancelling the step or the
                    // run still ends it.
                    let mutable interrupted = false

                    while result.IsNone do
                        let! turn, head = idleTurn invocation.Session
                        let key = IdempotencyKey($"run/{run}/{handle.Attempt}/prompt/{attempt}")
                        let prompt = text

                        let! ended =
                            if interrupted then
                                awaitTurn invocation.Session head turn |> Eff.map Ok
                            else
                                eff {
                                    let! sent =
                                        SessionHost.send
                                            services.Sessions
                                            invocation.Session
                                            key
                                            by
                                            (Lem.Sessions.Command.Prompt(prompt, PromptMode.Queue))

                                    match sent with
                                    | Rejected rejection -> return Error(string rejection)
                                    | Stopped -> return Error "the agent's session stopped"
                                    | Accepted _ ->
                                        let! ended = awaitTurn invocation.Session head turn
                                        return Ok ended
                                }

                        interrupted <- false

                        match ended with
                        | Error problem -> result <- Some(Error problem)
                        | Ok(TurnEnd.Completed(TurnResult.Done(summary, evidence, _))) ->
                            let items = evidence |> List.map (fun e -> e.Kind, e.Summary, e.Detail)

                            match Invocation.output outputType summary items with
                            | Ok output ->
                                result <-
                                    Some(
                                        Ok(
                                            Json.Object
                                                [
                                                    "summary", Json.String summary
                                                    "output", output
                                                    "session", Json.String invocation.Session
                                                ]
                                        )
                                    )
                            | Error problem when attempt < Invocation.Retries ->
                                attempt <- attempt + 1
                                text <- Invocation.retry outputType.Name problem
                            | Error problem -> result <- Some(Error problem)
                        | Ok(TurnEnd.Completed(TurnResult.NeedInput requests)) ->
                            result <- Some(Error("the agent needs input: " + String.concat ", " requests))
                        | Ok(TurnEnd.Completed(TurnResult.Waiting(_, _, note))) ->
                            result <- Some(Error("the agent waits: " + note))
                        | Ok TurnEnd.Interrupted -> interrupted <- true
                        | Ok other -> result <- Some(Error("the agent's turn ended: " + string other))

                    let! spent = spentSince invocation.Session firstTurn

                    if spent <> Spend.zero then
                        do! handle.Charge spent

                    do! services.Ended invocation.Session
                    return result.Value
        }

    /// The program of runs of kind `agent`.
    member _.Program: RunProgram<HostEnv> =
        RunProgram.create "agent" (fun context ->
            eff {
                match Invocation.codec.Decode context.Run.Input with
                | Error issues -> return ProgramEnd.Fail("not an invocation: " + Issue.render issues)
                | Ok invocation ->
                    invocations[invocation.Session] <- invocation
                    runOfSession[invocation.Session] <- context.Run.Id

                    match Catalog.tryFind invocation.Agent services.Catalog with
                    | None -> return ProgramEnd.Fail $"no agent {invocation.Agent}"
                    | Some agent ->
                        let step = RunProgram.step "session" "agent" agent.Name invocation.Session

                        match! context.Step step (work context.Run.Id invocation agent) with
                        | Ok output -> return ProgramEnd.Complete(output, [])
                        | Error reason -> return ProgramEnd.Fail reason
            })

    member _.Attach(runs: RunHost<HostEnv>) = runsRef.Value <- Some runs

    member _.Catalog = services.Catalog

    /// What a session may use: its agent's capabilities, or everything for a session that is no agent's.
    member _.CapabilitiesOf(session: string) : string list =
        match invocations.TryGetValue session with
        | true, invocation -> invocation.Attenuation.Capabilities
        | _ -> Capabilities.all

    /// The attenuation of an agent's session, if it is one.
    member _.AttenuationOf(session: string) : Attenuation option =
        match invocations.TryGetValue session with
        | true, invocation -> Some invocation.Attenuation
        | _ -> None

    /// For an agent's session: the session it acts for (the first caller up its chain that is no
    /// agent's, T213c) and its agent's name.
    member _.ActingFor(session: string) : (string * string) option =
        match invocations.TryGetValue session, actingFor session with
        | (true, invocation), Some root -> Some(root, invocation.Agent)
        | _ -> None

    /// The run of an agent's session, if it is one (its runs carve its invocations' budgets).
    member private _.RunOf(session: string) : string option =
        match runOfSession.TryGetValue session with
        | true, run -> Some run
        | _ -> None

    /// The agents a session may invoke, as its cells see them.
    member this.Listed(session: string) : AgentInfo list =
        if not (List.contains "agents" (this.CapabilitiesOf session)) then
            []
        else
            services.Catalog.Agents
            |> List.choose (fun agent ->
                match Catalog.inputOf services.Catalog agent, Catalog.outputOf services.Catalog agent with
                | Some input, Some output ->
                    Some
                        {
                            Name = agent.Name
                            Binding = Definition.bindingName agent.Name
                            Description = agent.Description
                            InputType = input.Name
                            Input = input.Schema
                            OutputType = output.Name
                            Output = output.Schema
                        }
                | _ -> None)

    /// Invokes an agent for a session and waits for its end.
    /// `waiting` is the calling host call's cancellation (T304k): when it is cancelled, the invocation
    /// stops waiting, and its run goes on (`awaitRun`).
    member this.Invoke(call: AgentCall, waiting: CancellationToken) : Eff<HostEnv, Result<AgentAnswer, string>> =
        eff {
            match Catalog.tryFind call.Agent services.Catalog with
            | None -> return Error $"no agent {call.Agent}"
            | Some agent ->
                let inputType = typeOf (defaultArg agent.Input Handoffs.DefaultInput)

                match inputType |> Option.map (fun t -> t.Read call.Input) with
                | None -> return Error $"{agent.Name}'s input type is not in the catalog"
                | Some(Error issues) -> return Error("input: " + Issue.render issues)
                | Some(Ok input) ->
                    let gate =
                        gates.GetOrAdd(call.Session, (fun _ -> new SemaphoreSlim(services.Concurrency)))

                    let! cancellation = Eff.cancellation
                    do! Eff.ofTask (fun () -> gate.WaitAsync(cancellation) |> fun t -> task { do! t })

                    try
                        let! id = Ids.newId
                        let run = "agent-" + string id

                        let context, session =
                            match call.Context, agent.Context with
                            | AgentContext.Resume earlier, _ ->
                                "resume",
                                (match invocations.TryGetValue earlier with
                                 | true, previous -> previous.Session
                                 | _ -> earlier)
                            | AgentContext.Shared, _
                            | AgentContext.Default, ContextPolicy.Shared -> "shared", run
                            | AgentContext.Default, ContextPolicy.Resume key ->
                                "resume", "agent-" + call.Session + "-" + call.Agent + "-" + key
                            | _ -> "fresh", run

                        let invocation: Invocation =
                            {
                                Goal = None
                                Outputs = None
                                OutputType = None
                                Agent = agent.Name
                                Caller = call.Session
                                Session = session
                                Context = context
                                Input = input
                                Attenuation =
                                    Capabilities.attenuate
                                        (this.CapabilitiesOf call.Session)
                                        agent.Capabilities
                                        agent.Sandbox
                                // An agent invoked from an isolated session works in the same worktree.
                                Environment =
                                    match invocations.TryGetValue call.Session with
                                    | true, caller -> caller.Environment
                                    | _ -> None
                            }

                        invocations[session] <- invocation

                        let spec: RunSpec =
                            {
                                Id = run
                                Kind = "agent"
                                Title = agent.Name + " for " + call.Session
                                Input = Invocation.codec.Encode invocation
                                Budget = AgentBudget.toRun agent.Budget
                                Parent = None
                                Depth = 0
                                MaxDepth = RunDefaults.MaxDepth
                            }

                        let! created =
                            match this.RunOf call.Session with
                            | Some parent ->
                                RunHost.send
                                    (runs ())
                                    parent
                                    (IdempotencyKey("run/" + parent + "/invoke/" + run))
                                    by
                                    (Lem.Runs.Command.StartChild(
                                        {
                                            Id = "invoke/" + run
                                            Parent = None
                                            Kind = "agent"
                                            Label = agent.Name
                                            Input = run
                                            Reserve = Spend.zero
                                        },
                                        {
                                            Run = run
                                            Kind = "agent"
                                            Title = spec.Title
                                            Input = spec.Input
                                            Budget = spec.Budget
                                        }
                                    ))
                            | None -> services.CreateRoot by (Some call.Session) spec

                        match created with
                        | Rejected rejection -> return Error(string rejection)
                        | Stopped -> return Error "the run host stopped"
                        | Accepted _ ->
                            let started =
                                {
                                    Run = run
                                    Kind = "agent"
                                    Label = agent.Name
                                    ToldTo = None
                                }

                            let held =
                                this.RunOf call.Session |> Option.map (fun parent -> parent, "invoke/" + run)

                            match! awaitRun call.Session started held waiting with
                            | None ->
                                return
                                    Error
                                        $"the call stopped waiting for the agent's run {run}; it goes on, and the session is told when it ends"
                            | Some(RunEnd.Complete(output, _)) ->
                                let field name =
                                    Json.tryField name output |> Option.defaultValue Json.Null

                                return
                                    Ok
                                        {
                                            Agent = agent.Name
                                            Run = run
                                            Summary =
                                                (match field "summary" with
                                                 | Json.String s -> s
                                                 | _ -> "")
                                            Output = field "output"
                                        }
                            | Some other -> return Error(string other)
                    finally
                        gate.Release() |> ignore
        }

    /// The safe outputs a session may ask for (T405): its invocation's workflow's, the kinds installed.
    member _.OutputsOf(session: string) : OutputInfo list =
        match invocations.TryGetValue session with
        | true, { Outputs = Some link } ->
            link.Kinds
            |> List.choose (fun (kind, max) ->
                services.OutputKind kind
                |> Option.map (fun k ->
                    {
                        Kind = kind
                        Binding = Definition.bindingName kind
                        Description = k.Description
                        Intent = JsonSchemaLite.read k.Intent
                        Max = max
                    }))
        | _ -> []

    /// Records a safe output's intent (T405) in the workflow's run, as a step `outputs/<kind>/<n>` (kind
    /// `intent`) that is done at once with the intent: the slots are the most the workflow allows, so the
    /// run itself keeps `max` (two agents cannot both take a slot), and an intent already recorded answers
    /// with its slot (an agent's call made again after a restart records nothing new). The workflow
    /// applies them after its graph.
    member _.Emit (session: string) (kind: string) (intent: Json) : Eff<HostEnv, Result<Json, string>> =
        eff {
            match invocations.TryGetValue session with
            | true, { Outputs = Some link } ->
                match link.Kinds |> List.tryFind (fun (k, _) -> k = kind), services.OutputKind kind with
                | None, _ -> return Error $"{kind} is not a safe output of this workflow"
                | _, None -> return Error $"no safe-output kind {kind} is installed"
                | Some(_, max), Some declared ->
                    match JsonSchemaLite.check "intent" declared.Intent intent with
                    | _ :: _ as problems -> return Error($"the intent is not a {kind}: " + String.concat "; " problems)
                    | [] ->
                        let intent = Json.canonicalize intent

                        let digest =
                            Security.Cryptography.SHA256.HashData(
                                Text.Encoding.UTF8.GetBytes(Json.serializeCanonical intent)
                            )
                            |> Convert.ToHexString
                            |> fun h -> h.Substring(0, 16).ToLowerInvariant()

                        let recorded (n: int) =
                            Ok(
                                Json.Object
                                    [
                                        "kind", Json.String kind
                                        "slot", Json.int n
                                        "note", Json.String "recorded: applied after the workflow ends"
                                    ]
                            )

                        let run = link.Run
                        let mutable n = 1
                        let mutable result = None

                        while result.IsNone do
                            if n > max then
                                result <-
                                    Some(
                                        Error
                                            $"at most {max} {kind} in this workflow (outputs.{kind}.max): all are taken"
                                    )
                            else
                                let id = $"outputs/{kind}/{n}"
                                let! snapshot = RunHost.state (runs ()) run

                                match Lem.Runs.Run.tryStep id snapshot.State with
                                | Some step when step.Input = digest ->
                                    match Lem.Runs.Run.output id snapshot.State with
                                    | Some _ -> result <- Some(recorded n)
                                    | None ->
                                        // Started by an earlier call that did not end it.
                                        let! _ =
                                            RunHost.send
                                                (runs ())
                                                run
                                                (IdempotencyKey($"run/{run}/{id}/end/{digest}"))
                                                by
                                                (Lem.Runs.Command.EndStep(id, Lem.Runs.StepOutcome.Done intent))

                                        result <- Some(recorded n)
                                | Some _ -> n <- n + 1
                                | None ->
                                    let start: StepStart =
                                        {
                                            Id = id
                                            Parent = None
                                            Kind = "intent"
                                            Label = kind
                                            Input = digest
                                            Reserve = Spend.zero
                                        }

                                    match!
                                        RunHost.send
                                            (runs ())
                                            run
                                            (IdempotencyKey($"run/{run}/{id}/start/{digest}"))
                                            by
                                            (Lem.Runs.Command.StartStep start)
                                    with
                                    | Accepted _ ->
                                        let! after = RunHost.state (runs ()) run

                                        match Lem.Runs.Run.tryStep id after.State with
                                        | Some step when step.Input = digest ->
                                            let! _ =
                                                RunHost.send
                                                    (runs ())
                                                    run
                                                    (IdempotencyKey($"run/{run}/{id}/end/{digest}"))
                                                    by
                                                    (Lem.Runs.Command.EndStep(id, Lem.Runs.StepOutcome.Done intent))

                                            result <- Some(recorded n)
                                        | _ -> n <- n + 1
                                    | Rejected rejection when
                                        rejection.Code = Lem.Runs.Rejections.StepRunning
                                        || rejection.Code = Lem.Runs.Rejections.StepDone
                                        ->
                                        n <- n + 1
                                    | Rejected rejection ->
                                        result <- Some(Error $"the intent was not recorded: {rejection}")
                                    | Stopped -> result <- Some(Error "the workflow's run stopped")

                        return result.Value
            | _ -> return Error $"this session may ask for no safe outputs ({kind})"
        }

    /// The goal a session works for (a goal's worker, T214b), if it is one.
    member _.GoalOf(session: string) : GoalInfo option =
        match invocations.TryGetValue session with
        | true, { Goal = Some link } -> Some { Run = link.Run; Checks = link.Checks }
        | _ -> None

    /// Records a mark on a goal's plan (T214b) in the run the worker's session works for, as a step
    /// `mark/<k>` (kind `mark`) that is done at once with the mark (`{checks, done, item}`): the goal reads
    /// them after the iteration, and keeps a done item only if its checks pass. A mark already recorded
    /// as the run's latest answers with its step, so a call made again after a restart records nothing new;
    /// the same mark after other marks is recorded again (marks fold in order).
    member _.Mark (session: string) (mark: Json) : Eff<HostEnv, Result<Json, string>> =
        eff {
            match invocations.TryGetValue session, runOfSession.TryGetValue session with
            | (true, { Goal = Some link }), (true, run) ->
                let checks =
                    match Json.tryField "checks" mark with
                    | Some(Json.Array items) ->
                        items
                        |> List.choose (fun item ->
                            match item with
                            | Json.String name -> Some name
                            | _ -> None)
                    | _ -> []

                match checks |> List.filter (fun c -> not (List.contains c link.Checks)) with
                | _ :: _ as unknown ->
                    let names = String.concat ", " unknown
                    let known = String.concat ", " link.Checks
                    return Error $"no check {names} in the goal {link.Run}; its checks: {known}"
                | [] ->
                    let mark = Json.canonicalize mark

                    let digest =
                        Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(Json.serializeCanonical mark))
                        |> Convert.ToHexString
                        |> fun h -> h.Substring(0, 16).ToLowerInvariant()

                    let label =
                        match Json.tryField "item" mark with
                        | Some(Json.String item) -> item
                        | _ -> "mark"

                    let named = String.concat ", " (if checks.IsEmpty then link.Checks else checks)

                    let receipt (k: int) =
                        Ok(
                            Json.String
                                $"marked (mark {k} of this iteration); provisional: it sticks only if {named} pass after this iteration"
                        )

                    let mutable k = 1
                    let mutable result = None

                    while result.IsNone do
                        let id = $"mark/{k}"
                        let! snapshot = RunHost.state (runs ()) run

                        match Lem.Runs.Run.tryStep id snapshot.State with
                        // Only the latest mark answers a call made again: marks fold in order, so the same mark
                        // after others (done, open, done again) is a new one.
                        | Some step when
                            step.Input = digest
                            && (Lem.Runs.Run.tryStep $"mark/{k + 1}" snapshot.State).IsNone
                            ->
                            match Lem.Runs.Run.output id snapshot.State with
                            | Some _ -> result <- Some(receipt k)
                            | None ->
                                // Started by an earlier call that did not end it.
                                let! _ =
                                    RunHost.send
                                        (runs ())
                                        run
                                        (IdempotencyKey($"run/{run}/{id}/end/{digest}"))
                                        by
                                        (Lem.Runs.Command.EndStep(id, Lem.Runs.StepOutcome.Done mark))

                                result <- Some(receipt k)
                        | Some _ -> k <- k + 1
                        | None ->
                            let start: StepStart =
                                {
                                    Id = id
                                    Parent = None
                                    Kind = "mark"
                                    Label = label
                                    Input = digest
                                    Reserve = Spend.zero
                                }

                            match!
                                RunHost.send
                                    (runs ())
                                    run
                                    (IdempotencyKey($"run/{run}/{id}/start/{digest}"))
                                    by
                                    (Lem.Runs.Command.StartStep start)
                            with
                            | Accepted _ ->
                                let! after = RunHost.state (runs ()) run

                                match Lem.Runs.Run.tryStep id after.State with
                                | Some step when step.Input = digest ->
                                    let! _ =
                                        RunHost.send
                                            (runs ())
                                            run
                                            (IdempotencyKey($"run/{run}/{id}/end/{digest}"))
                                            by
                                            (Lem.Runs.Command.EndStep(id, Lem.Runs.StepOutcome.Done mark))

                                    result <- Some(receipt k)
                                | _ -> k <- k + 1
                            | Rejected rejection when
                                rejection.Code = Lem.Runs.Rejections.StepRunning
                                || rejection.Code = Lem.Runs.Rejections.StepDone
                                ->
                                k <- k + 1
                            | Rejected rejection -> result <- Some(Error $"the mark was not recorded: {rejection}")
                            | Stopped -> result <- Some(Error "the worker's run stopped")

                    return result.Value
            | (true, { Goal = Some _ }), _ -> return Error "the worker's run is not known yet"
            | _ -> return Error "this session works for no goal"
        }

    /// Records writes a goal's worker was refused by its sandbox policy (T214c) in the run its session works
    /// for, as a step `refused/<k>` (kind `refused`) done at once with `{paths}` (relative to the workspace):
    /// the goal counts those its globs protect as tamper attempts. Nothing for a session that works for no
    /// goal; best effort (a refusal that cannot be recorded is not counted).
    member _.Refused (session: string) (paths: string list) : Eff<HostEnv, unit> =
        eff {
            match invocations.TryGetValue session, runOfSession.TryGetValue session with
            | (true, { Goal = Some _ }), (true, run) when not paths.IsEmpty ->
                let! nonce = Ids.newId
                let nonce = string nonce

                let output = Json.Object [ "paths", Json.Array(paths |> List.map Json.String) ]

                let mutable k = 1
                let mutable finished = false

                while not finished do
                    let id = $"refused/{k}"
                    let! snapshot = RunHost.state (runs ()) run

                    match Lem.Runs.Run.tryStep id snapshot.State with
                    | Some _ -> k <- k + 1
                    | None ->
                        let start: StepStart =
                            {
                                Id = id
                                Parent = None
                                Kind = "refused"
                                Label = String.concat ", " paths
                                Input = nonce
                                Reserve = Spend.zero
                            }

                        match!
                            RunHost.send
                                (runs ())
                                run
                                (IdempotencyKey($"run/{run}/{id}/start/{nonce}"))
                                by
                                (Lem.Runs.Command.StartStep start)
                        with
                        | Accepted _ ->
                            let! _ =
                                RunHost.send
                                    (runs ())
                                    run
                                    (IdempotencyKey($"run/{run}/{id}/end/{nonce}"))
                                    by
                                    (Lem.Runs.Command.EndStep(id, Lem.Runs.StepOutcome.Done output))

                            finished <- true
                        | Rejected rejection when
                            rejection.Code = Lem.Runs.Rejections.StepRunning
                            || rejection.Code = Lem.Runs.Rejections.StepDone
                            ->
                            k <- k + 1
                        | _ -> finished <- true
            | _ -> ()
        }

    /// Runs a workflow a session's model wrote (`lem.workflow.run`, T403) and waits for its end: a run of
    /// kind `workflow` whose IR is the code (`script`); a child of the session's run when it is an agent's
    /// (its budget carved from the agent's), else a root run. Its inputs are declared from those given.
    /// `waiting` is the calling host call's cancellation (T304k): when it is cancelled, the call stops
    /// waiting, and the run goes on (`awaitRun`).
    member _.RunWorkflow
        (session: string)
        (request: Json)
        (waiting: CancellationToken)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            let code =
                match Json.tryField "code" request with
                | Some(Json.String code) -> code
                | _ -> ""

            let inputs = Json.tryField "inputs" request |> Option.defaultValue (Json.Object [])

            let! id = Ids.newId
            let run = "workflow-" + string id

            // A file (metadata and `export default`) as the catalog reads it; else the body of a function.
            let ir =
                if code.Contains "export const workflow" then
                    Lem.Workflows.TypeScriptFile.read code
                else
                    Ok(
                        Json.Object
                            [
                                "name", Json.String("adhoc-" + run.Substring(max 0 (run.Length - 8)))
                                "inputs",
                                Json.Object(
                                    match inputs with
                                    | Json.Object fields -> fields |> List.map (fun (k, _) -> k, Json.String "any")
                                    | _ -> []
                                )
                                "script", Json.Object [ "language", Json.String "typescript"; "code", Json.String code ]
                            ]
                    )

            match ir with
            | Error problems -> return Error(String.concat "; " problems)
            | Ok ir ->
                let input = Json.Object [ "workflow", ir; "inputs", inputs ]

                let title =
                    match Json.tryField "name" ir with
                    | Some(Json.String name) -> name
                    | _ -> "workflow"

                let! created =
                    match runOfSession.TryGetValue session with
                    | true, parent ->
                        RunHost.send
                            (runs ())
                            parent
                            (IdempotencyKey("run/" + parent + "/workflow/" + run))
                            by
                            (Lem.Runs.Command.StartChild(
                                {
                                    Id = "workflow/" + run
                                    Parent = None
                                    Kind = "workflow"
                                    Label = title
                                    Input = run
                                    Reserve = Spend.zero
                                },
                                {
                                    Run = run
                                    Kind = "workflow"
                                    Title = title
                                    Input = input
                                    Budget = Budget.unlimited
                                }
                            ))
                    | _ ->
                        services.CreateRoot
                            by
                            (Some session)
                            {
                                Id = run
                                Kind = "workflow"
                                Title = title
                                Input = input
                                Budget = Budget.unlimited
                                Parent = None
                                Depth = 0
                                MaxDepth = RunDefaults.MaxDepth
                            }

                match created with
                | Rejected rejection -> return Error(string rejection)
                | Stopped -> return Error "the run host stopped"
                | Accepted _ ->
                    let started =
                        {
                            Run = run
                            Kind = "workflow"
                            Label = title
                            ToldTo = None
                        }

                    let held =
                        match runOfSession.TryGetValue session with
                        | true, parent -> Some(parent, "workflow/" + run)
                        | _ -> None

                    match! awaitRun session started held waiting with
                    | None ->
                        return
                            Error
                                $"the call stopped waiting for the workflow {run}; it goes on, and the session is told when it ends"
                    | Some(RunEnd.Complete(output, _)) ->
                        return Ok(Json.Object [ "output", output; "run", Json.String run ])
                    | Some other -> return Error $"the workflow {run} ended {other}"
        }

    /// Posts a progress note (`lem.notify`, T304j) on the run an agent's session works for, and tells the
    /// session the run acts for (at its next step: a note starts no turn). What was recorded, or why not.
    member _.Notify (session: string) (text: string) : Eff<HostEnv, Result<Json, string>> =
        eff {
            match runOfSession.TryGetValue session with
            | true, run ->
                let! nonce = Ids.newId

                match!
                    RunHost.send
                        (runs ())
                        run
                        (IdempotencyKey($"run/{run}/note/{nonce}"))
                        by
                        (Lem.Runs.Command.Note(None, text))
                with
                | Accepted appended ->
                    if appended.Count > 0 then
                        do! services.Noted run appended.First text

                    return Ok(Json.Object [ "run", Json.String run ])
                | Rejected rejection -> return Error $"the note was not recorded: {rejection.Message}"
                | Stopped -> return Error "the run's actor stopped"
            | _ -> return Error "this session works for no run: there is no run to notify"
        }

    /// The runs a session's host calls started that no stopped cell's receipt named yet (T304k): those
    /// its calls still wait for are abandoned now (the session watches them, recorded before this
    /// answers: the session it acts for, for an agent's session), and all are named, in the order they
    /// started.
    member _.Abandon(session: string) : Eff<HostEnv, AbandonedRun list> =
        eff {
            let taken =
                lock tracked (fun () ->
                    let mine =
                        tracked.Values
                        |> Seq.filter (fun t -> t.Session = session && not t.Named)
                        |> Seq.sortBy _.Seq
                        |> List.ofSeq

                    for t in mine do
                        tracked[t.Run.Run] <- { t with Waiting = false; Named = true }

                    mine)

            for t in taken do
                if t.Waiting then
                    let told = defaultArg t.Run.ToldTo session
                    do! watchRun told t.Run.Run
                    do! follow told t.Run.Run
                    do! release t.Held

            return taken |> List.map _.Run
        }

    /// Tells a session when a run it watches ends (T304k): after the host restarts, for the runs the
    /// sessions' states watch (a run that ended meanwhile is told at once).
    member _.Follow (session: string) (run: string) : Eff<HostEnv, unit> = follow session run

    /// A cell of the session starts (T304k): the runs earlier cells stopped waiting for without a wall
    /// stop (an interrupt, a kernel that died) were theirs, and no later cell's receipt names them.
    member _.Begin(session: string) : Eff<HostEnv, unit> =
        fun _ ->
            lock tracked (fun () ->
                let detached =
                    tracked.Values
                    |> Seq.filter (fun t -> t.Session = session && not t.Waiting && not t.Named)
                    |> List.ofSeq

                for t in detached do
                    tracked[t.Run.Run] <- { t with Named = true })

            Threading.Tasks.Task.FromResult()

    /// The hands' agents of a session's turn: whom it may invoke, what its own agent may use, the safe
    /// outputs its workflow lets it ask for, the goal whose plan it may mark, and whether it may post notes
    /// on the run it works for.
    member this.ForSession<'K when 'K :> IScope> (env: HostEnv) (session: string) : Agents<'K> =
        let outputs = this.OutputsOf session
        let goal = this.GoalOf session
        let notifies = runOfSession.ContainsKey session

        {
            List = this.Listed session
            Allowed =
                this.AttenuationOf session
                |> Option.map (fun a ->
                    a.Bindings
                    @ (if outputs.IsEmpty then [] else [ "outputs.*" ])
                    @ (if goal.IsSome then [ "goal.*" ] else [])
                    @ (if notifies then [ "notify" ] else []))
            Invoke = fun call -> fun hands -> Eff.run env (this.Invoke(call, hands.Scope.Cancellation))
            Outputs = outputs
            Emit = fun kind intent -> fun _ -> Eff.run env (this.Emit session kind intent)
            RunWorkflow =
                fun request -> fun hands -> Eff.run env (this.RunWorkflow session request hands.Scope.Cancellation)
            Workflows = true
            Goal = goal
            Mark = fun mark -> fun _ -> Eff.run env (this.Mark session mark)
            Notifies = notifies
            Notify = fun text -> fun _ -> Eff.run env (this.Notify session text)
            Abandon = fun _ -> Eff.run env (this.Abandon session)
            Begin = fun _ -> Eff.run env (this.Begin session)
        }

    override _.ToString() = "host agents"
