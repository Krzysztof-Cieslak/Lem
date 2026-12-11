namespace Lem.Host

open System
open System.Threading
open System.Threading.Tasks
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Rpc
open Lem.Sdk
open Lem.Environments
open Lem.Identity
open Lem.Identity.Host
open Lem.Grants
open Lem.Grants.Host
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Runs.Host

/// One client connection on the host: who signed in (`ClientConnection`, set by `initialize`) and the
/// request kinds it can answer (its `answers` member).
[<Sealed>]
type ClientState() =
    let gate = obj ()
    let mutable answers: string list = []
    let mutable opened = ""

    member val Connection = ClientConnection()

    /// A fresh id of this connection, made when it signs in: request ids restart with each connection,
    /// so keys made from them (`ledger/*`, a person's commands) name the connection too.
    member _.Opened: string = lock gate (fun () -> opened)

    member internal _.Open(id: string) = lock gate (fun () -> opened <- id)

    /// The capabilities the client offered in `initialize`.
    member _.Answers: string list = lock gate (fun () -> answers)

    member internal _.Offered(capabilities: string list) =
        lock gate (fun () -> answers <- capabilities)

    override this.ToString() = $"ClientState({this.Connection})"

/// The host's side of the client protocol (spec §17): the handlers of every method group over a
/// running host, and serving one connection (`serve`). Every handler asks who is calling with the
/// method's least role (`ClientProtocol.leastRole`, identity.md#roles); inputs are attributed to the
/// connection's principal and client.
[<RequireQualifiedAccess>]
module ClientServer =
    /// How the host introduces itself in `initialize`.
    let info: PeerInfo =
        {
            Name = Product.binaryName
            Version = Product.Version
        }

    let private caller (host: Host) (client: ClientState) (methodName: string) : Result<Attribution, ClientError> =
        IdentityServer.caller host.Authenticator (ClientProtocol.leastRole methodName) client.Connection
        |> Result.mapError ClientError.Forbidden

    /// A client's idempotency key, apart from the host's own keys and other clients': the client id
    /// (`Attribution.Via`, the same across reconnects with its token) and the key it sent.
    let clientKey (by: Attribution) (key: string) : IdempotencyKey =
        IdempotencyKey("client/" + by.Via + "/" + key)

    let private appended (outcome: Outcome) : Result<Committed, ClientError> =
        match outcome with
        | Accepted a -> Ok { After = a.After; Count = a.Count }
        | Rejected rejection -> Error(ClientError.Rejected(rejection.Code, rejection.Message))
        | Stopped -> Error(ClientError.Unavailable "the session's actor stopped: send it again")

    let private known (host: Host) (session: string) : Eff<HostEnv, Result<unit, ClientError>> =
        HostSessions.exists host session
        |> Eff.map (fun exists ->
            if exists then
                Ok()
            else
                Error(ClientError.UnknownSession session))

    /// Sends a client's command to a session, as `methodName` allows.
    let private send
        (host: Host)
        (client: ClientState)
        (methodName: string)
        (session: string)
        (key: string)
        (command: Command)
        : Eff<HostEnv, Result<Committed, ClientError>> =
        effResult {
            let! by = caller host client methodName
            do! known host session
            let! outcome = SessionHost.send host.Sessions session (clientKey by key) by command
            let! result = appended outcome
            return result
        }

    let private answerable (client: ClientState) (request: PendingRequest) : bool =
        request.Capabilities
        |> List.exists (fun capability -> List.contains capability client.Answers)

    let private sessionHandlers (host: Host) (client: ClientState) : Handler<HostEnv> list =
        [
            Handler.request ClientProtocol.create (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.create.Name
                    let! fresh = Ids.newId

                    let id = p.Session |> Option.defaultWith (fun () -> string fresh)

                    let! entry =
                        HostSessions.start host by id p.Title
                        |> EffResult.mapError ClientError.Unavailable

                    return entry
                })

            Handler.request ClientProtocol.list (fun _ () ->
                effResult {
                    let! _ = caller host client ClientProtocol.list.Name
                    return HostSessions.entries host
                })

            Handler.request ClientProtocol.get (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.get.Name
                    do! known host p.Session
                    let! snapshot = SessionHost.state host.Sessions p.Session

                    return
                        {
                            Seq = snapshot.Seq
                            State = snapshot.State
                        }
                })

            Handler.request ClientProtocol.prompt (fun _ p ->
                send host client ClientProtocol.prompt.Name p.Session p.Key (Command.Prompt(p.Text, p.Mode)))

            // The control path: SessionHost.send routes it past the queue.
            Handler.request ClientProtocol.interrupt (fun _ p ->
                send host client ClientProtocol.interrupt.Name p.Session p.Key Command.Interrupt)

            Handler.request ClientProtocol.answer (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.answer.Name
                    do! known host p.Session
                    let! snapshot = SessionHost.state host.Sessions p.Session

                    // Only clients that offered a capability of the request's kind answer it; a
                    // request that is not open is the session's to refuse (session.not-pending).
                    do!
                        match snapshot.State.Requests |> List.tryFind (fun r -> r.Request.Id = p.Request) with
                        | Some request when not (answerable client request) ->
                            Error(ClientError.CannotAnswer p.Request)
                        | _ -> Ok()

                    let! result =
                        send
                            host
                            client
                            ClientProtocol.answer.Name
                            p.Session
                            p.Key
                            (Command.Answer(p.Request, p.Answer))

                    return result
                })

            Handler.request ClientProtocol.fork (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.fork.Name
                    do! known host p.Session
                    let! fresh = Ids.newId
                    let child = p.Child |> Option.defaultWith (fun () -> string fresh)

                    // The child works where its parent does.
                    let index: Eff<HostEnv, unit> =
                        match HostSessions.tryFind host p.Session with
                        | Some parent ->
                            let entry =
                                { parent with
                                    Session = child
                                    Title = None
                                }

                            host.Entries[child] <- entry
                            SessionIndex.add host.Index by entry
                        | None -> Eff.unit

                    do! index

                    let! outcome =
                        SessionHost.send host.Sessions p.Session (clientKey by p.Key) by (Command.Fork(child, p.UpTo))

                    let! _ = appended outcome
                    return { Session = child }
                })

            Handler.request ClientProtocol.overrides (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.overrides.Name
                    do! known host p.Session

                    let changes =
                        (p.Set |> List.map (fun (slot, value) -> slot, Some value))
                        @ (p.Unset |> List.map (fun slot -> slot, None))

                    let! outcome =
                        SessionHost.setOverrides host.Sessions host.Profiles p.Session (clientKey by p.Key) by changes
                        |> EffResult.mapError ClientError.Invalid

                    let! result = appended outcome
                    return result
                })

            Handler.request ClientProtocol.approvals (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.approvals.Name
                    do! known host p.Session
                    let! view = HostApprovals.view host p.Session
                    return view
                })

            // A person's switch: a grant (or its revocation), so its least role is the owner's.
            Handler.request ClientProtocol.setApprovals (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.setApprovals.Name
                    do! known host p.Session

                    let! view =
                        HostApprovals.set host by p.Session p.Mode
                        |> EffResult.mapError ClientError.Invalid

                    return view
                })

            Handler.request ClientProtocol.close (fun _ p ->
                effResult {
                    let! result =
                        send host client ClientProtocol.close.Name p.Session p.Key Command.Close
                    // The session ended: its grants expire and its pending grant requests close.
                    do! GrantsService.endSession host.Grants p.Session |> Eff.map ignore
                    return result
                })

            Handler.request ClientProtocol.reopen (fun _ p ->
                send host client ClientProtocol.reopen.Name p.Session p.Key Command.Reopen)

            Handler.request ClientProtocol.offers (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.offers.Name
                    do! known host p.Session
                    let! offers = SessionHost.offers host.Sessions p.Session client.Answers
                    return offers
                })

            Handler.request ClientProtocol.subscribe (fun context p ->
                effResult {
                    let! _ = caller host client ClientProtocol.subscribe.Name
                    do! known host p.Session

                    let! last =
                        SessionHost.subscribe host.Sessions p.Session p.After (fun item ->
                            Rpc.notify context.Peer ClientProtocol.event { Session = p.Session; Item = item }
                            |> Eff.map Result.isOk)

                    return last
                })

            Handler.request ClientProtocol.changes (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.changes.Name
                    do! known host p.Session
                    return! HostChanges.changes host p.Session p.Turn
                })

            Handler.request ClientProtocol.undo (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.undo.Name
                    do! known host p.Session
                    return! HostChanges.undo host p.Session p.Turn p.Expect
                })

            Handler.request ClientProtocol.context (fun context p ->
                effResult {
                    let! _ = caller host client ClientProtocol.context.Name
                    do! known host p.Session

                    let recorded: Eff<HostEnv, int64> =
                        Lem.Machines.Host.EventLog.subscribe
                            (Lem.CodeAct.ContextLog.typed host.Stores.Log)
                            (Lem.CodeAct.ContextLog.stream p.Session)
                            p.After
                            (fun item ->
                                Rpc.notify
                                    context.Peer
                                    ClientProtocol.contextNotice
                                    { Session = p.Session; Item = item }
                                |> Eff.map Result.isOk)

                    // What the model writes, in the order it wrote it, until the subscription ends. Subscribed
                    // before the log is replayed: pieces are not durable, and one published while the replay
                    // runs (or before the race starts its branches, under load) would be lost (T129c).
                    let pieces = System.Threading.Channels.Channel.CreateUnbounded<StreamingNotice>()

                    use _ =
                        host.Streams.Subscribe(p.Session, fun notice -> pieces.Writer.TryWrite notice |> ignore)

                    let streamed: Eff<HostEnv, int64> =
                        eff {
                            let! token = Eff.cancellation

                            while true do
                                let! notice = Eff.ofTask (fun () -> pieces.Reader.ReadAsync(token).AsTask())
                                let! _ = Rpc.notify context.Peer ClientProtocol.streamingNotice notice
                                ()

                            return 0L
                        }

                    let! last = Eff.race [ recorded; streamed ]
                    return last
                })
        ]

    let private identityHandlers (host: Host) (client: ClientState) : Handler<HostEnv> list =
        let auth = host.Authenticator

        let current () =
            IdentityServer.session auth client.Connection
            |> Result.mapError ClientError.Forbidden

        [
            Handler.request ClientProtocol.whoami (fun _ () ->
                effResult {
                    let! _ = caller host client ClientProtocol.whoami.Name
                    let! session = current ()
                    return ClientSession.info None session
                })

            Handler.request ClientProtocol.sessions (fun _ () ->
                effResult {
                    let! _ = caller host client ClientProtocol.sessions.Name
                    let! active = SessionTokens.active auth.Tokens
                    return active |> List.map (ClientSession.info None)
                })

            Handler.request ClientProtocol.revoke (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.revoke.Name
                    let! revoked = SessionTokens.revoke auth.Tokens p.Id
                    return revoked
                })

            Handler.request ClientProtocol.signOut (fun _ () ->
                effResult {
                    let! _ = caller host client ClientProtocol.signOut.Name
                    let! session = current ()
                    let! revoked = SessionTokens.revoke auth.Tokens session.Id
                    return revoked
                })
        ]

    /// An environment as clients see it.
    let summary (record: EnvRecord) : EnvSummary =
        {
            Id = record.Id
            Name = record.Spec.Name
            Provider = record.Spec.Provider
            Phase = string record.Phase
            Transport = record.Transport |> Option.map string
            Workspace = record.Spec.Workspace.Path
            Reason = record.Reason
            Warnings = Envs.warnings record
            Sandbox = record.Sandbox |> Option.map _.Driver
            Branch = None
            Variables = Envs.variables record
        }

    let private envHandlers (host: Host) (client: ClientState) : Handler<HostEnv> list =
        [
            Handler.request ClientProtocol.envList (fun _ () ->
                effResult {
                    let! _ = caller host client ClientProtocol.envList.Name
                    let! records = Envs.list
                    return records |> List.map summary
                })

            Handler.request ClientProtocol.envGet (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.envGet.Name

                    match! Envs.get p.Id with
                    | Some record when record.Phase = Lem.Environments.Phase.Ready ->
                        // Its workspace's branch, read through its own files; nothing when that fails.
                        match! Envs.openEnv p.Id |> Eff.map Result.toOption with
                        | Some handle ->
                            let! branch =
                                GitHead.read
                                    handle.Client.FsRead
                                    (EnvLayout.join handle.Layout.Os)
                                    handle.Layout.Workspace

                            return { summary record with Branch = branch }
                        | None -> return summary record
                    | Some record -> return summary record
                    | None -> return! EffResult.error (ClientError.UnknownEnvironment p.Id)
                })

            Handler.request ClientProtocol.envDestroy (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.envDestroy.Name

                    let! record =
                        Envs.destroy p.Id
                        |> EffResult.mapError (fun e ->
                            match e with
                            | EnvError.UnknownEnvironment id -> ClientError.UnknownEnvironment id
                            | e -> ClientError.Unavailable(string e))

                    return summary record
                })
        ]

    /// `ext/<id>/<name>` for every method of the active extensions.
    let private extHandlers (host: Host) (client: ClientState) : Handler<HostEnv> list =
        [
            for id in Lem.Extensions.Registry.active host.Extensions.State do
                match host.Extensions.Loaded.TryFind id with
                | Some loaded ->
                    for m in loaded.Activation.Methods do
                        let name = ClientProtocol.extName id m.Name

                        if (Protocol.checkMethodName name).IsNone then
                            let definition = ClientProtocol.ext id m.Name

                            Handler.request definition (fun _ parameters ->
                                effResult {
                                    let! _ =
                                        IdentityServer.caller
                                            host.Authenticator
                                            (ClientProtocol.leastRole name)
                                            client.Connection
                                        |> Result.mapError ExtCallError.Forbidden

                                    let! result =
                                        Lem.Extensions.ExtensionHost.call host.Extensions id m.Name parameters
                                        |> EffResult.mapError ExtCallError.Failed

                                    return result
                                })
                | None -> ()
        ]

    let private knownRun (host: Host) (run: string) : Eff<HostEnv, Result<unit, ClientError>> =
        HostRuns.exists host run
        |> Eff.map (fun exists -> if exists then Ok() else Error(ClientError.UnknownRun run))

    let private runAppended (outcome: Outcome) : Result<Committed, ClientError> =
        match outcome with
        | Accepted a -> Ok { After = a.After; Count = a.Count }
        | Rejected rejection -> Error(ClientError.Rejected(rejection.Code, rejection.Message))
        | Stopped -> Error(ClientError.Unavailable "the run's actor stopped: send it again")

    /// Sends a client's command to a run, as `methodName` allows.
    let private sendRun
        (host: Host)
        (client: ClientState)
        (methodName: string)
        (run: string)
        (key: string)
        (command: Lem.Runs.Command)
        : Eff<HostEnv, Result<Committed, ClientError>> =
        effResult {
            let! by = caller host client methodName
            do! knownRun host run
            let! outcome = RunHost.send host.Runs run (clientKey by key) by command
            let! result = runAppended outcome
            return result
        }

    /// Describes a raise for the grant: `usd+5, wall+600s`.
    let private raiseText (increase: Lem.Runs.Budget) : string =
        [
            increase.Usd |> Option.map (fun usd -> "usd+" + string usd)
            increase.Tokens |> Option.map (fun tokens -> "tokens+" + string tokens)
            increase.Steps |> Option.map (fun steps -> "steps+" + string steps)
            increase.WallSeconds
            |> Option.map (fun seconds -> "wall+" + string seconds + "s")
        ]
        |> List.choose id
        |> String.concat ", "

    /// The grant a person makes for a raise (spec §8.2: raising a budget is a grant): a `budget.raise`
    /// request for `<run>/budget`, answered once by the same person.
    let private raiseGrant (host: Host) (by: Attribution) (p: ExtendRun) : Eff<HostEnv, Result<string, ClientError>> =
        let failed (e: GrantError) = ClientError.Rejected(e.Code, string e)

        effResult {
            let ask: GrantAsk =
                {
                    Key = "run/" + p.Run + "/raise/" + (clientKey by p.Key).Value
                    Action = ActionName "budget.raise"
                    Resource = p.Run + "/budget"
                    Context =
                        { GrantContext.none with
                            Run = Some p.Run
                        }
                    Requester =
                        {
                            Principal = by.Principal
                            Agent = None
                            Extension = None
                        }
                    Summary = "Raise the budget of run " + p.Run + " by " + raiseText p.Increase
                    Evidence = []
                    Suggestions = []
                    Scopes = [ ScopeKind.Once ]
                    Expires = None
                }

            let! asked = GrantsService.request host.Grants ask |> EffResult.mapError failed

            let! resolution =
                match asked with
                | AskOutcome.Settled resolution -> EffResult.ok resolution
                | AskOutcome.Pending request ->
                    GrantsService.answer
                        host.Grants
                        by
                        request
                        {
                            Effect = GrantEffect.Allow
                            Scope = ScopeChoice.Once
                            Resource = None
                            Expires = None
                            Reason = p.Reason
                        }
                    |> EffResult.mapError failed

            match resolution with
            | Resolution.Allowed grant -> return grant.Value
            | other -> return! EffResult.error (ClientError.Rejected("run.not-granted", string other))
        }

    /// Makes a root run from another (`run/relaunch`, `run/fork`, T215b): its kind, title and input, its
    /// limits as they stand unless a budget is given, and the steps a fork keeps. Only root runs of a kind
    /// that runs again (`RunTimeline.derivableKinds`: workflows and goals) are relaunched or forked. The new run's id
    /// follows from the client's key and the whole request (the method, the run, the step, the budget), so
    /// asking again with it makes nothing new, and a key reused for another request never answers with
    /// the run made for the first; a run already made under that id for another origin is refused.
    let private derive
        (host: Host)
        (client: ClientState)
        (methodName: string)
        (run: string)
        (key: string)
        (step: string option)
        (budget: Lem.Runs.Budget option)
        : Eff<HostEnv, Result<RunEntry, ClientError>> =
        effResult {
            let! by = caller host client methodName
            do! knownRun host run
            let! snapshot = RunHost.state host.Runs run |> Eff.map Ok
            let state = snapshot.State

            match state.Parent, state.Status with
            | Some parent, _ ->
                return!
                    EffResult.error (
                        ClientError.Invalid
                            [
                                $"run {run} is a child run of {parent.Run}: relaunch or fork its root run instead"
                            ]
                    )
            | None, Lem.Runs.RunStatus.New -> return! EffResult.error (ClientError.UnknownRun run)
            | None, _ when not (List.contains state.Kind Lem.Runs.RunTimeline.derivableKinds) ->
                let kinds = String.Join(" and ", Lem.Runs.RunTimeline.derivableKinds)

                return!
                    EffResult.error (
                        ClientError.Invalid
                            [
                                $"run {run} is a {state.Kind} run: only {kinds} runs are relaunched or forked"
                            ]
                    )
            | None, _ ->
                let! recorded =
                    match step with
                    | None -> Ok []
                    | Some id ->
                        match HostRuns.forkedSteps state id with
                        | Some steps -> Ok steps
                        | None -> Error(ClientError.Invalid [ $"run {run} has no step {id} to fork at" ])

                let key = clientKey by key

                let id =
                    let (IdempotencyKey text) = key

                    let hash =
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(
                                String.Join(
                                    "#",
                                    [
                                        text
                                        methodName
                                        run
                                        step |> Option.defaultValue ""
                                        budget
                                        |> Option.map (Lem.Runs.Codecs.budget.Encode >> Json.serializeCanonical)
                                        |> Option.defaultValue ""
                                    ]
                                )
                            )
                        )

                    state.Kind
                    + "-"
                    + (Convert.ToHexString hash).Substring(0, 20).ToLowerInvariant()

                let spec: Lem.Runs.RunSpec =
                    {
                        Id = id
                        Kind = state.Kind
                        Title = state.Title
                        Input = state.Input
                        Budget = budget |> Option.defaultValue state.Budget.Limits
                        Parent = None
                        Depth = 0
                        MaxDepth = state.MaxDepth
                    }

                let origin: Lem.Runs.RunOrigin = { Run = run; Step = step }
                let! existing = RunHost.state host.Runs id |> Eff.map Ok

                let made () : Eff<HostEnv, Result<RunEntry, ClientError>> =
                    match HostRuns.entries host |> List.tryFind (fun e -> e.Run = id) with
                    | Some entry -> Eff.ret (Ok entry)
                    | None -> EffResult.error (ClientError.UnknownRun id)

                // Asked again: the run made then, untouched; an id taken by a run of another origin is refused.
                match existing.State.Status with
                | Lem.Runs.RunStatus.New ->
                    let original = HostRuns.entries host |> List.tryFind (fun e -> e.Run = run)

                    let! outcome =
                        HostRuns.createFrom host original key by spec origin recorded |> Eff.map Ok

                    let! _ = runAppended outcome
                    return! made ()
                | _ when existing.State.Origin = Some origin -> return! made ()
                | _ ->
                    return!
                        EffResult.error (
                            ClientError.Invalid [ $"key {key.Value} was used for another request than {origin}" ]
                        )
        }

    let private runHandlers (host: Host) (client: ClientState) : Handler<HostEnv> list =
        [
            Handler.request ClientProtocol.agentList (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.agentList.Name
                    do! known host p.Session

                    return
                        host.Agents.Listed p.Session
                        |> List.map (fun agent ->
                            {
                                Name = agent.Name
                                Description = agent.Description
                                Input = agent.InputType
                                Output = agent.OutputType
                            }
                            : AgentEntry)
                })

            Handler.request ClientProtocol.runList (fun _ () ->
                effResult {
                    let! _ = caller host client ClientProtocol.runList.Name
                    let! listed = HostRuns.listed host |> Eff.map Ok
                    return listed
                })

            Handler.request ClientProtocol.runGet (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.runGet.Name
                    do! knownRun host p.Run
                    let! snapshot = RunHost.state host.Runs p.Run

                    return
                        {
                            Seq = snapshot.Seq
                            State = snapshot.State
                        }
                })

            Handler.request ClientProtocol.runSubscribe (fun context p ->
                effResult {
                    let! _ = caller host client ClientProtocol.runSubscribe.Name
                    do! knownRun host p.Run

                    let! last =
                        RunHost.subscribe host.Runs p.Run p.After (fun item ->
                            Rpc.notify context.Peer ClientProtocol.runEventNotice { Run = p.Run; Item = item }
                            |> Eff.map Result.isOk)

                    return last
                })

            Handler.request ClientProtocol.goalStart (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.goalStart.Name
                    let key = clientKey by p.Key

                    // The run's id follows from the client's key, so starting again with it starts nothing new.
                    let id =
                        let (IdempotencyKey text) = key

                        let hash =
                            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes text)

                        "goal-" + (Convert.ToHexString hash).Substring(0, 20).ToLowerInvariant()

                    // Linked to the session that starts it (T304j): its notes reach that session.
                    do!
                        match p.Session with
                        | Some session -> known host session
                        | None -> EffResult.ok ()

                    match!
                        HostGoals.start (HostRuns.createFor host p.Session key) by id p.Goal
                        |> Eff.map Ok
                    with
                    | Error reason -> return! EffResult.error (ClientError.Invalid [ reason ])
                    | Ok run ->
                        match HostRuns.entries host |> List.tryFind (fun e -> e.Run = run) with
                        | Some entry -> return entry
                        | None -> return! EffResult.error (ClientError.UnknownRun run)
                })

            Handler.request ClientProtocol.workflowStart (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.workflowStart.Name
                    let key = clientKey by p.Key

                    // The run's id follows from the client's key, so starting again with it starts nothing new.
                    let id =
                        let (IdempotencyKey text) = key

                        let hash =
                            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes text)

                        "workflow-" + (Convert.ToHexString hash).Substring(0, 20).ToLowerInvariant()

                    let! workflows =
                        HostWorkflows.load
                            ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                              |> HostWorkflows.withWorker host.WorkflowWorker
                              |> HostWorkflows.withRequire host.RequireComponents))
                            host.Options.Paths.Data
                            host.Options.Workspace
                            host.Config.ProjectTrusted
                        |> Eff.map Ok

                    // Linked to the session that starts it (T304j): its notes reach that session.
                    do!
                        match p.Session with
                        | Some session -> known host session
                        | None -> EffResult.ok ()

                    match!
                        HostWorkflows.start
                            ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                              |> HostWorkflows.withWorker host.WorkflowWorker
                              |> HostWorkflows.withRequire host.RequireComponents))
                            workflows
                            (HostRuns.createFor host p.Session key)
                            by
                            id
                            p.Workflow
                            p.Inputs
                        |> Eff.map Ok
                    with
                    | Error reason -> return! EffResult.error (ClientError.Invalid [ reason ])
                    | Ok run ->
                        match HostRuns.entries host |> List.tryFind (fun e -> e.Run = run) with
                        | Some entry -> return entry
                        | None -> return! EffResult.error (ClientError.UnknownRun run)
                })

            Handler.request ClientProtocol.workflowValidate (fun _ p ->
                effResult {
                    let! _ = caller host client ClientProtocol.workflowValidate.Name

                    let! workflows =
                        HostWorkflows.load
                            ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                              |> HostWorkflows.withWorker host.WorkflowWorker
                              |> HostWorkflows.withRequire host.RequireComponents))
                            host.Options.Paths.Data
                            host.Options.Workspace
                            host.Config.ProjectTrusted
                        |> Eff.map Ok

                    let problems =
                        match p.Inputs with
                        | Some inputs ->
                            match
                                HostWorkflows.check
                                    ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                                      |> HostWorkflows.withWorker host.WorkflowWorker
                                      |> HostWorkflows.withRequire host.RequireComponents))
                                    workflows
                                    p.Workflow
                                    inputs
                            with
                            | Ok _ -> []
                            | Error problems -> problems
                        | None ->
                            match
                                HostWorkflows.validate
                                    ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                                      |> HostWorkflows.withWorker host.WorkflowWorker
                                      |> HostWorkflows.withRequire host.RequireComponents))
                                    workflows
                                    p.Workflow
                            with
                            | Ok _ -> []
                            | Error problems -> problems

                    return { Problems = problems }
                })

            Handler.request ClientProtocol.workflowList (fun _ () ->
                effResult {
                    let! _ = caller host client ClientProtocol.workflowList.Name

                    let! workflows =
                        HostWorkflows.load
                            ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                              |> HostWorkflows.withWorker host.WorkflowWorker
                              |> HostWorkflows.withRequire host.RequireComponents))
                            host.Options.Paths.Data
                            host.Options.Workspace
                            host.Config.ProjectTrusted
                        |> Eff.map Ok

                    return
                        {
                            Workflows =
                                workflows.Entries
                                |> List.map (fun e ->
                                    {
                                        Name = e.Name
                                        Description = e.Description
                                        Inputs =
                                            e.Inputs
                                            |> List.map (fun i ->
                                                {
                                                    Name = i.Name
                                                    Type = string i.Type
                                                    Description = i.Description
                                                    Default = i.Default
                                                })
                                        Command = e.Command
                                        Origin = string e.Origin
                                        Path = e.Path
                                    }
                                    : WorkflowEntry)
                            Issues =
                                workflows.Issues
                                |> List.map (fun (path, message) -> { Path = path; Message = message })
                        }
                })

            Handler.request ClientProtocol.runPause (fun _ p ->
                sendRun
                    host
                    client
                    ClientProtocol.runPause.Name
                    p.Run
                    p.Key
                    (Lem.Runs.Command.Pause(defaultArg p.Reason "")))

            Handler.request ClientProtocol.runResume (fun _ p ->
                sendRun host client ClientProtocol.runResume.Name p.Run p.Key Lem.Runs.Command.Resume)

            // The control path: RunHost.send routes a cancel past the queue.
            Handler.request ClientProtocol.runCancel (fun _ p ->
                sendRun
                    host
                    client
                    ClientProtocol.runCancel.Name
                    p.Run
                    p.Key
                    (Lem.Runs.Command.Cancel(defaultArg p.Reason "")))

            // A person's answer at a run's approval gate (T306a): the gate's pending `workflow.approval`
            // request, answered once by them.
            Handler.request ClientProtocol.runAnswer (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.runAnswer.Name
                    do! knownRun host p.Run
                    let pending = GrantsService.pending host.Grants

                    let gates =
                        pending.Requests
                        |> List.filter (fun (r: GrantRequest) ->
                            r.Action.Value = "workflow.approval"
                            && r.Context.Run = Some p.Run
                            && (match p.Gate with
                                | Some gate -> r.Resource.EndsWith("/" + gate, StringComparison.Ordinal)
                                | None -> true))

                    match gates with
                    | [ request ] ->
                        let! _ =
                            GrantsService.answer
                                host.Grants
                                by
                                request.Id
                                {
                                    Effect = if p.Approve then GrantEffect.Allow else GrantEffect.Deny
                                    Scope = ScopeChoice.Once
                                    Resource = None
                                    Expires = None
                                    Reason = p.Reason
                                }
                            |> EffResult.mapError (fun e -> ClientError.Rejected(e.Code, string e))

                        return request.Id.Value
                    | [] -> return! EffResult.error (ClientError.Invalid [ $"no approval gate of {p.Run} is open" ])
                    | many ->
                        let names = many |> List.map (fun r -> r.Resource) |> String.concat ", "
                        return! EffResult.error (ClientError.Invalid [ $"several gates are open ({names}): name one" ])
                })

            Handler.request ClientProtocol.runExtendBudget (fun _ p ->
                effResult {
                    let! by = caller host client ClientProtocol.runExtendBudget.Name
                    do! knownRun host p.Run
                    let! grant = raiseGrant host by p

                    let! outcome =
                        RunHost.send
                            host.Runs
                            p.Run
                            (clientKey by p.Key)
                            by
                            (Lem.Runs.Command.ExtendBudget(p.Increase, Some grant))

                    let! committed = runAppended outcome

                    return
                        {
                            Grant = grant
                            After = committed.After
                            Count = committed.Count
                        }
                })
        ]

    /// `run/relaunch` and `run/fork` (T215b).
    let private deriveHandlers (host: Host) (client: ClientState) : Handler<HostEnv> list =
        [
            Handler.request ClientProtocol.runRelaunch (fun _ p ->
                derive host client ClientProtocol.runRelaunch.Name p.Run p.Key None p.Budget)

            Handler.request ClientProtocol.runFork (fun _ p ->
                derive host client ClientProtocol.runFork.Name p.Run p.Key (Some p.Step) None)
        ]

    /// Who calls a `ledger/*` method: the connection's principal if it has the method's least role (a
    /// viewer reads; only an owner, a person, settles, reopens, discards, supersedes and promotes),
    /// else `NotAPerson` with why.
    let private ledgerCaller
        (host: Host)
        (client: ClientState)
        (context: RequestContext)
        : Result<Attribution, Lem.Ledger.LedgerError> =
        IdentityServer.caller host.Authenticator (ClientProtocol.leastRole context.Method) client.Connection
        |> Result.mapError (fun failure -> Lem.Ledger.LedgerError.NotAPerson(string failure))

    /// A person's `ledger/*` command is keyed by its request (`Person.Key`), so the same request again
    /// gets the first outcome: `client/<client id>/<connection>/<request id>` (request ids restart with
    /// each connection).
    let private ledgerKey (client: ClientState) (context: RequestContext) (by: Attribution) : string option =
        context.Id
        |> Option.map (fun id -> (clientKey by (client.Opened + "/" + string id)).Value)

    /// Every handler of the protocol for one connection.
    let handlers (host: Host) (client: ClientState) : Handler<HostEnv> list =
        let person (_: RequestContext) : Result<Attribution, GrantError> =
            IdentityServer.caller host.Authenticator Role.Owner client.Connection
            |> Result.mapError (fun failure -> GrantError.NotAPerson(string failure))

        sessionHandlers host client
        @ identityHandlers host client
        @ envHandlers host client
        @ extHandlers host client
        @ runHandlers host client
        @ deriveHandlers host client
        @ GrantsProtocol.handlers host.Grants person
        @ Lem.Ledger.Host.LedgerProtocol.handlers host.Ledger (ledgerCaller host client) (ledgerKey client)

    /// The capabilities a client offered (`answers`), if it said.
    let answersOf (members: Json) : string list =
        match Json.tryField ClientProtocol.AnswersMember members with
        | Some(Json.Array items) ->
            items
            |> List.choose (fun item ->
                match item with
                | Json.String capability -> Some capability
                | _ -> None)
        | _ -> []

    /// The service of one connection: the client signs in in `initialize` (`IdentityServer`) with
    /// what the transport established (`facts`), and says what it can answer.
    let service (host: Host) (facts: ConnectionFacts) (client: ClientState) : Service<HostEnv> =
        let accept (remote: Lem.Rpc.Remote) : Eff<HostEnv, Result<(string * Json) list, RpcError>> =
            eff {
                match! IdentityServer.accept host.Authenticator facts client.Connection remote with
                | Error e -> return Error e
                | Ok members ->
                    let! opened = Ids.newId
                    client.Open(string opened)
                    client.Offered(answersOf remote.Members)
                    return Ok(members @ [ "clientProtocol", Json.String ClientProtocol.Version ])
            }

        Service.create info (handlers host client) |> Service.withAccept accept

    /// Serves one connection until it ends (or `cancellation`): `initialize` signs the client in, and
    /// revoking its session token ends the connection (identity.md).
    let serve (host: Host) (facts: ConnectionFacts) (transport: Transport) (cancellation: CancellationToken) : Task =
        task {
            let client = ClientState()

            match! Eff.run (Host.within host cancellation) (Rpc.accept (service host facts client) transport) with
            | Error _ -> ()
            | Ok peer ->
                let revocation =
                    match client.Connection.Session with
                    | Some session -> host.Authenticator.Tokens.Revocation session.Id
                    | None -> CancellationToken.None

                use _ = revocation.Register(fun () -> peer.CloseAsync() |> ignore)
                let! _ = peer.Completion
                ()
        }
