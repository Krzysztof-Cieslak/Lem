namespace Fx.Host

open System
open System.Collections.Concurrent
open System.Threading
open Fx.Contracts
open Fx.Effects
open Fx.Machines
open Fx.Machines.Host
open Fx.Store
open Fx.Sdk
open Fx.Sessions
open Fx.Sessions.Host
open Fx.Prompt
open Fx.CodeAct
open Fx.Runs
open Fx.Runs.Host
open Fx.Agents

/// The agents a host offers (spec §7, T213): the catalog (built-ins, the host's `agents` directory,
/// extensions' `agent` contributions, and in a trusted project its `.fx/agents` and the agents imported from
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

                let! project = markdown (join [ ".fx"; "agents" ])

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
        /// Creates a root run (indexed).
        CreateRoot: Attribution -> RunSpec -> Eff<HostEnv, Outcome>
        /// How many invocations a session runs at once.
        Concurrency: int
    }

    override _.ToString() = "agent services"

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
                            | Fx.Sessions.Event.TurnEnded(t, _, _) when t >= running.Turn -> return false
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
                        | Fx.Sessions.Event.TurnEnded(t, how, _) when t >= turn ->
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
                                    (Fx.Sessions.Command.Fork(invocation.Session, None))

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
                                                | Fx.Sessions.Event.ForkReady child
                                                | Fx.Sessions.Event.ForkFailed(child, _) when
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

                    while result.IsNone do
                        let! turn, head = idleTurn invocation.Session

                        let! sent =
                            SessionHost.send
                                services.Sessions
                                invocation.Session
                                (IdempotencyKey($"run/{run}/{handle.Attempt}/prompt/{attempt}"))
                                by
                                (Fx.Sessions.Command.Prompt(text, PromptMode.Queue))

                        match sent with
                        | Rejected rejection -> result <- Some(Error(string rejection))
                        | Stopped -> result <- Some(Error "the agent's session stopped")
                        | Accepted _ ->
                            match! awaitTurn invocation.Session head turn with
                            | TurnEnd.Completed(TurnResult.Done(summary, evidence, _)) ->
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
                            | TurnEnd.Completed(TurnResult.NeedInput requests) ->
                                result <- Some(Error("the agent needs input: " + String.concat ", " requests))
                            | TurnEnd.Completed(TurnResult.Waiting(_, note)) ->
                                result <- Some(Error("the agent waits: " + note))
                            | other -> result <- Some(Error("the agent's turn ended: " + string other))

                    let! spent = spentSince invocation.Session firstTurn

                    if spent <> Spend.zero then
                        do! handle.Charge spent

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
    member this.Invoke(call: AgentCall) : Eff<HostEnv, Result<AgentAnswer, string>> =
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
                                    (Fx.Runs.Command.StartChild(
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
                            | None -> services.CreateRoot by spec

                        match created with
                        | Rejected rejection -> return Error(string rejection)
                        | Stopped -> return Error "the run host stopped"
                        | Accepted _ ->
                            match! RunHost.awaitEnd (runs ()) run with
                            | RunEnd.Complete(output, _) ->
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
                            | other -> return Error(string other)
                    finally
                        gate.Release() |> ignore
        }

    /// The hands' agents of a session's turn: whom it may invoke, and what its own agent may use.
    member this.ForSession (env: HostEnv) (session: string) : Agents<'K> =
        {
            List = this.Listed session
            Allowed = this.AttenuationOf session |> Option.map _.Bindings
            Invoke = fun call -> fun _ -> Eff.run env (this.Invoke call)
        }

    override _.ToString() = "host agents"
