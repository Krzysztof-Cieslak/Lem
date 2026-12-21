/// The client protocol end to end (spec §17): in process (embedded mode) and over the local listener
/// (a Unix socket or named pipe, and loopback TCP with the token file), against a host whose turns end
/// at their hands (no interpreter: no network). Sessions created, prompted, followed with
/// subscribe(afterSeq) and again after a reconnect and a restart; least roles; grants answered over the
/// protocol; revocation ending connections; environments; extensions' methods; the generated types.
module Lem.Host.Tests.ProtocolTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem
open Lem.Contracts
open Lem.Contracts.TypeScript
open Lem.Effects
open Lem.Effects.Live
open Lem.Rpc
open Lem.Sdk
open Lem.Identity
open Lem.Identity.Host
open Lem.Grants
open Lem.Grants.Host
open Lem.Ledger.Host
open Lem.Sessions
open Lem.Store
open Lem.Extensions
open Lem.Host
open Lem.Host.Tests.Support
open Lem.CodeAct

type private Listener = Lem.Transport.Http.LocalServer.Listener

/// A client's environment: its clock and scope.
type ClientEnv =
    {
        Clock: Clock
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface IScopeWith<ClientEnv> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override _.ToString() = "ClientEnv"

let private clientEnv (cancellation: CancellationToken) : ClientEnv =
    {
        Clock = SystemClock.clock
        Scope = Scope.ofCancellation cancellation
    }

/// A client: its connection and the session events it received.
type Client =
    {
        Peer: Peer
        Events: ConcurrentQueue<SessionNotice>
        Lifetime: CancellationTokenSource
    }

    member this.Call(m: Method<'P, 'R, 'E>, value: 'P) : 'R =
        match waitFor 120.0 (Eff.run (clientEnv CancellationToken.None) (Rpc.call this.Peer m value)) with
        | Ok result -> result
        | Error e -> failtest $"{m.Name} failed: {e}"

    member this.Try(m: Method<'P, 'R, 'E>, value: 'P) : Result<'R, CallError<'E>> =
        waitFor 120.0 (Eff.run (clientEnv CancellationToken.None) (Rpc.call this.Peer m value))

    /// Subscribes to a session in the background until the client closes.
    member this.Subscribe(session: string, after: int64) : unit =
        Eff.run
            (clientEnv this.Lifetime.Token)
            (Rpc.call this.Peer ClientProtocol.subscribe { Session = session; After = after })
        |> ignore

    /// Waits for an event that matches, among those received.
    member this.WaitFor(matches: SessionNotice -> bool) : SessionNotice =
        let deadline = DateTime.UtcNow.AddSeconds 60.0
        let mutable found = None

        while found.IsNone do
            found <- this.Events |> Seq.tryFind matches

            if found.IsNone then
                if DateTime.UtcNow > deadline then
                    let seen = this.Events |> Seq.map string |> String.concat "\n"
                    failtest $"no such event; received:\n{seen}"

                Thread.Sleep 10

        found.Value

    member this.Close() =
        this.Lifetime.Cancel()
        (this.Peer.CloseAsync()).Wait(TimeSpan.FromSeconds 10.0) |> ignore

    override _.ToString() = "Client"

/// The `run/event` notices every test client received.
let private runEvents = ConcurrentQueue<RunNotice>()

let private clientService (events: ConcurrentQueue<SessionNotice>) : Service<ClientEnv> =
    Service.create
        { Name = "tests"; Version = "0" }
        [
            Handler.notification ClientProtocol.event (fun _ event -> Eff.ret (events.Enqueue event))
            Handler.notification ClientProtocol.runEventNotice (fun _ notice -> Eff.ret (runEvents.Enqueue notice))
        ]

/// What a client following a session's context log receives.
let private contextService
    (context: ConcurrentQueue<ContextNotice>)
    (streamed: ConcurrentQueue<StreamingNotice>)
    : Service<ClientEnv> =
    Service.create
        { Name = "tests"; Version = "0" }
        [
            Handler.notification ClientProtocol.contextNotice (fun _ notice -> Eff.ret (context.Enqueue notice))
            Handler.notification ClientProtocol.streamingNotice (fun _ notice -> Eff.ret (streamed.Enqueue notice))
        ]

let private until (what: string) (condition: unit -> bool) =
    let deadline = DateTime.UtcNow.AddSeconds 60.0

    while not (condition ()) do
        if DateTime.UtcNow > deadline then
            failtest $"never: {what}"

        Thread.Sleep 10

let private answers = [ "confirm"; "choice"; "agent.question" ]

/// A client in the host's process, signed in as the OS user.
let private embedded (host: Host) : Client =
    let events = ConcurrentQueue<SessionNotice>()
    let lifetime = new CancellationTokenSource()

    match
        waitFor 60.0 (Eff.run (clientEnv lifetime.Token) (HostClient.embedded host (clientService events) answers))
    with
    | Ok peer ->
        {
            Peer = peer
            Events = events
            Lifetime = lifetime
        }
    | Error e -> failtest $"no connection: {e}"

/// A client over a listener with a bearer and `initialize` members.
let private remote (listener: Listener) (bearer: string) (members: (string * Json) list) : Result<Client, string> =
    let events = ConcurrentQueue<SessionNotice>()
    let lifetime = new CancellationTokenSource()

    waitFor
        60.0
        (Eff.run (clientEnv lifetime.Token) (HostClient.connect listener bearer (clientService events) members))
    |> Result.map (fun peer ->
        {
            Peer = peer
            Events = events
            Lifetime = lifetime
        })

let private withoutKernel (place: Place) =
    Directory.CreateDirectory place.Data |> ignore

    File.WriteAllText(
        Path.Combine(place.Data, "config.json"),
        """{"extensions": {"disabled": ["lem.interpreter.bun-ts"]}}"""
    )

let private host (name: string) (extensions: Candidate list) : Place * Host =
    let p = place name
    withoutKernel p

    let opts =
        { options p (Model()) [ "model.role.main", Json.String modelId ] with
            Extensions = extensions
        }

    p, start opts

/// Goal services that run no work: replay and the drives below answer from a run's log.
let private noWorkGoalServices: GoalServices =
    {
        Workspace = Eff.ret (Error "replay runs no work")
        Open = fun _ -> Eff.ret (Error "replay runs no work")
        Environment = None
        Agents = Lem.Agents.Catalog.builtIn
        CreateRoot = fun _ _ -> Eff.ret Lem.Machines.Stopped
        ExtCheck = fun _ -> None
        Marks = fun _ -> Eff.ret []
        Refused = fun _ -> Eff.ret (Ok [])
    }

/// A goal's run state replays (RunReplay): driven over it, every step answered from the log, the program
/// asks for the same steps and ends the same way.
let private goalStateReplays (h: Host) (state: Lem.Runs.RunState) =
    match
        waitFor
            60.0
            (Eff.run
                (Host.within h CancellationToken.None)
                (Lem.Runs.Host.RunReplay.check (HostGoals.program noWorkGoalServices) state))
    with
    | Ok _ -> ()
    | Error divergence -> failtest $"the goal does not replay: {divergence}"

/// A goal's run replays (RunReplay), by its id.
let private goalReplays (h: Host) (run: string) =
    let state =
        (waitFor 60.0 (Eff.run (Host.within h CancellationToken.None) (Lem.Runs.Host.RunHost.state h.Runs run))).State

    goalStateReplays h state

/// Drives a goal's program over a run state: recorded steps answer from it, others run (with no work
/// services), and a child run it never recorded suspends the drive. The steps it asked for, in order, and
/// the inputs of the child runs it started (the agents' invocations).
let private goalDrive (h: Host) (state: Lem.Runs.RunState) : string list * Json list =
    let asked = ResizeArray<string>()
    let inputs = ResizeArray<Json>()

    let context: Lem.Runs.Host.RunContext<HostEnv> =
        {
            Run = state
            Recovering = []
            Step =
                fun start work ->
                    eff {
                        asked.Add start.Id

                        match
                            Lem.Runs.Run.tryStep start.Id state
                            |> Option.bind Lem.Runs.Host.RunProgram.recorded
                        with
                        | Some answer -> return answer
                        | None ->
                            return!
                                work
                                    {
                                        Step = start.Id
                                        Attempt = 1
                                        Charge = fun _ -> Eff.unit
                                    }
                    }
            Child =
                fun start spec ->
                    eff {
                        asked.Add start.Id
                        inputs.Add spec.Input

                        match Lem.Runs.Run.tryStep start.Id state |> Option.bind _.Child |> Option.bind _.End with
                        | Some ended -> return ended
                        | None -> return raise (Lem.Runs.Host.RunSuspended "the child was not recorded")
                    }
            Send = fun _ _ -> Eff.ret (Lem.Machines.Accepted { After = state.Seq; Count = 0 })
        }

    waitFor
        60.0
        (Eff.run
            (Host.within h CancellationToken.None)
            (Eff.catch ((HostGoals.program noWorkGoalServices).Drive context)))
    |> ignore

    List.ofSeq asked, List.ofSeq inputs

/// A goal's run as it would have been recorded before T214c: no `protect` or `<n>/tamper` steps, and no
/// tamper in its output or evidence.
let private beforeT214c (state: Lem.Runs.RunState) : Lem.Runs.RunState =
    { state with
        Steps =
            state.Steps
            |> List.filter (fun s -> s.Id <> "protect" && not (s.Id.EndsWith "/tamper"))
        Status =
            match state.Status with
            | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(Json.Object members, evidence)) ->
                Lem.Runs.RunStatus.Ended(
                    Lem.Runs.RunEnd.Complete(
                        Json.Object(members |> List.filter (fun (name, _) -> name <> "tamper")),
                        evidence |> List.filter (fun e -> e.Kind <> "tamper")
                    )
                )
            | other -> other
    }

/// What a worker's invocation (a child run's input) says: its task and the paths its sandbox protects.
let private workerOf (input: Json) : string * string list =
    match Lem.Agents.Invocation.codec.Decode input with
    | Ok invocation ->
        let task =
            match Json.tryField "task" invocation.Input with
            | Some(Json.String task) -> task
            | _ -> ""

        task, invocation.Attenuation.Sandbox.Protect
    | Error e -> failtest $"not an invocation: {e}"

/// A workflow's run replays (RunReplay): driven over its final state, every step answered from the log,
/// it asks for the same steps and ends the same way.
let private workflowReplays (h: Host) (run: string) =
    let state =
        (waitFor 60.0 (Eff.run (Host.within h CancellationToken.None) (Lem.Runs.Host.RunHost.state h.Runs run))).State

    let services: WorkflowServices =
        {
            Workspace = Eff.ret (Error "replay runs no work")
            Agents = h.Agents.Catalog
            Nodes = (HostWorkflows.tools h.Agents.Catalog h.Extensions).Nodes
            Open = fun _ -> Eff.ret (Error "replay runs no work")
            // Replay answers every step from the log: the providers' work never runs.
            Copies =
                fun _ ->
                    let none _ = Eff.ret (Error "replay runs no work")

                    Some
                        {
                            Prepare = none
                            Collect = none
                            Merge = none
                            Discard = fun _ _ -> Eff.ret (Error "replay runs no work")
                        }
            CreateEnvironment = fun _ _ _ _ -> Eff.ret (Error "replay runs no work")
            DestroyEnvironment = fun _ -> Eff.ret ()
            EnvExists = fun _ -> true
            Gate = fun _ _ -> Eff.ret (Error "replay runs no work")
            OutputKinds = HostWorkflows.outputKindsOf h.Extensions
            Appliers = []
            RunState = fun _ -> Eff.ret state
            // Plain-code workflows (T403) replay by running their code again: their steps answer from the log.
            Worker = h.WorkflowWorker
            WorkflowNamed = fun _ -> Eff.ret None
            Fake = h.Options.WorkflowFake
            // Script nodes (T407c) replay from the log: their code never runs again, and no runtime's session
            // opens (T407da).
            Script = fun _ -> Eff.ret (Error "replay runs no work")
            ScriptLanguage = fun _ -> true
            ScriptEnd = fun _ -> Eff.ret ()
            // Notes (T304j) replay from the log: a note step is done, so no note is posted again.
            Noted = fun _ _ _ -> Eff.ret ()
        }

    match
        waitFor
            60.0
            (Eff.run
                (Host.within h CancellationToken.None)
                (Lem.Runs.Host.RunReplay.check (HostWorkflows.program services) state))
    with
    | Ok _ -> ()
    | Error divergence -> failtest $"the workflow does not replay: {divergence}"

/// Answers every pending grant request until a run settles; its state then.
/// A command for the workspace's shell, as a JSON string: `sh` here, PowerShell 7 on Windows (T304h).
let private command (posix: string) (windows: string) : string =
    Json.serialize (Json.String(if OperatingSystem.IsWindows() then windows else posix))

/// A workflow's JSON with commands per shell: each token (in place of a quoted string) becomes `command`.
let private portable (json: string) (commands: (string * string * string) list) : string =
    commands
    |> List.fold (fun (text: string) (token, posix, windows) -> text.Replace(token, command posix windows)) json

/// Answers every pending grant request until a run settles, within `seconds`; its state then.
let private settleIn (seconds: float) (conn: Client) (run: string) : Lem.Runs.RunState =
    let c = conn

    let deadline = DateTime.UtcNow.AddSeconds seconds
    let mutable found = None

    while found.IsNone do
        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
            // The host scope when the request offers it, else once (an approval gate offers once only).
            let scope =
                if List.contains ScopeKind.Host request.Offer then
                    ScopeChoice.Host
                else
                    ScopeChoice.Once

            c.Call(
                GrantsProtocol.answer,
                {
                    Request = request.Id
                    Answer =
                        {
                            Effect = GrantEffect.Allow
                            Scope = scope
                            Resource = None
                            Expires = None
                            Reason = None
                        }
                }
            )
            |> ignore

        let view = c.Call(ClientProtocol.runGet, { Run = run })

        match view.State.Status with
        | Lem.Runs.RunStatus.Ended _
        | Lem.Runs.RunStatus.Stuck _
        | Lem.Runs.RunStatus.Blocked _ -> found <- Some view.State
        | _ when DateTime.UtcNow > deadline ->
            let steps =
                view.State.Steps
                |> List.map (fun s ->
                    let child =
                        match s.Child with
                        | Some c ->
                            let inner =
                                try
                                    let v = conn.Call(ClientProtocol.runGet, { Run = c.Spec.Run })

                                    string v.State.Status
                                    + " ["
                                    + (v.State.Steps
                                       |> List.map (fun s -> $"{s.Id} #{s.Attempt} {s.Status}")
                                       |> String.concat ", ")
                                    + "]"
                                with e ->
                                    e.Message

                            " child " + c.Spec.Run + " " + inner
                        | None -> ""

                    $"{s.Id} #{s.Attempt} {s.Status}{child}")
                |> String.concat "; "

            failtest $"the run did not settle: {view.State.Status}; steps: {steps}"
        | _ -> Thread.Sleep 50

    found.Value

/// Runs git in a place's workspace (tests set up repositories this way).
/// Answers every pending grant request until a run settles (within five minutes); its state then.
let private settle (conn: Client) (run: string) : Lem.Runs.RunState = settleIn 300.0 conn run

let private gitIn (p: Place) (args: string list) : string =
    let start = Diagnostics.ProcessStartInfo("git", args)
    start.WorkingDirectory <- p.Workspace
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for name, value in
        [
            "GIT_AUTHOR_NAME", "test"
            "GIT_AUTHOR_EMAIL", "test@localhost"
            "GIT_COMMITTER_NAME", "test"
            "GIT_COMMITTER_EMAIL", "test@localhost"
        ] do
        start.Environment[name] <- value

    use proc = Diagnostics.Process.Start start |> nonNull
    let out = proc.StandardOutput.ReadToEnd()
    let err = proc.StandardError.ReadToEnd()
    proc.WaitForExit()

    if proc.ExitCode <> 0 then
        failtest $"""git {String.concat " " args}: {err}"""

    out

/// A place whose workspace is a git repository with one commit.
let private repository (name: string) : Place =
    let p = place name
    gitIn p [ "init"; "-q" ] |> ignore
    p.Write("base.txt", "base\n")
    gitIn p [ "add"; "-A" ] |> ignore
    gitIn p [ "commit"; "-q"; "-m"; "base" ] |> ignore
    p

/// Whether `lane` is installed; its tests are skipped without it, unless LANE_TESTS=1 requires it.
let private requireLane () =
    let found =
        (Environment.GetEnvironmentVariable "PATH"
         |> Option.ofObj
         |> Option.defaultValue "")
            .Split(IO.Path.PathSeparator)
        |> Array.exists (fun dir -> IO.File.Exists(IO.Path.Combine(dir, "lane")))

    if not found then
        if Environment.GetEnvironmentVariable "LANE_TESTS" = "1" then
            failtest "lane is not installed"
        else
            skiptest "lane is not installed"

/// Runs a program in a directory, failing the test if it fails; its output.
let private runIn (dir: string) (program: string) (args: string list) : string =
    let start = Diagnostics.ProcessStartInfo(program, args)
    start.WorkingDirectory <- dir
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for name, value in
        [
            "GIT_AUTHOR_NAME", "test"
            "GIT_AUTHOR_EMAIL", "test@localhost"
            "GIT_COMMITTER_NAME", "test"
            "GIT_COMMITTER_EMAIL", "test@localhost"
        ] do
        start.Environment[name] <- value

    use proc = Diagnostics.Process.Start start |> nonNull
    let out = proc.StandardOutput.ReadToEnd()
    let err = proc.StandardError.ReadToEnd()
    proc.WaitForExit()

    if proc.ExitCode <> 0 then
        failtest $"""{program} {String.concat " " args}: {err}{out}"""

    out

/// A git repository set up for lane, with one commit.
let private laneRepository (name: string) : Place =
    let p = repository name
    runIn p.Workspace "lane" [ "init" ] |> ignore
    runIn p.Workspace "git" [ "add"; "-A" ] |> ignore
    runIn p.Workspace "git" [ "commit"; "-q"; "-m"; "lane init" ] |> ignore
    p

/// The lanes `lane ls --json` lists: name, branch and path.
let private lanes (dir: string) : (string * string * string) list =
    match Json.parse (runIn dir "lane" [ "ls"; "--json" ]) with
    | Ok(Json.Array items) ->
        items
        |> List.map (fun l ->
            let f name =
                match Json.tryField name l with
                | Some(Json.String s) -> s
                | _ -> ""

            f "name", f "branch", f "path")
    | other -> failtest $"lane ls: {other}"

/// A workflow fanning out over `inputs.items` in lanes, each running `command` (with `item`).
let private laneFan (isolation: string) (command: string) : Json =
    match
        Json.parse (
            """{"name":"lanes","inputs":{"items":"array"},"nodes":{"each":{"isolation":"""
            + isolation
            + ""","fanOut":{"items":"${{ inputs.items }}","concurrency":3,"node":{"run":"""
            + Json.quote command
            + """}}}}}"""
        )
    with
    | Ok json -> json
    | Error e -> failtest $"{e}"

/// Starts a workflow on a host for a workspace and settles it: the run's state.
let private runWorkflowIn
    (p: Place)
    (workspace: string)
    (workflow: Json)
    (items: string list)
    : Host * Client * Lem.Runs.RunState =
    let h =
        start
            { options p (Model()) [ "model.role.main", Json.String modelId ] with
                Workspace = workspace
            }

    let c = embedded h

    let entry =
        c.Call(
            ClientProtocol.workflowStart,
            {
                Key = "w1"
                Workflow = workflow
                Inputs = Json.Object [ "items", Json.Array(items |> List.map Json.String) ]
                Session = None
            }
        )

    h, c, settle c entry.Run

let private isTurnEnded (event: SessionNotice) =
    match event.Item with
    | Feed.Next recorded ->
        match recorded.Event with
        | Event.TurnEnded _ -> true
        | _ -> false
    | Feed.Reset _ -> false

let private seqOf (event: SessionNotice) =
    match event.Item with
    | Feed.Next recorded -> recorded.Seq
    | Feed.Reset snapshot -> snapshot.Seq

/// A provider that signs anyone in as a viewer: for least roles.
let private viewerProvider: Extension =
    let providerId = "test-viewer"
    let id = "tests.identity.viewer"

    let provider: IdentityProvider =
        {
            Id = providerId
            Display = "Viewers"
            Login = None
            Verify =
                fun _ ->
                    Eff.ret (
                        Principal.create PrincipalKind.User providerId "someone" "Someone" Map.empty
                        |> Result.mapError AuthError.Unavailable
                    )
            Refresh = None
            Roles = fun _ -> Eff.ret [ Role.Viewer ]
        }

    {
        Manifest =
            { Manifest.create id "1.0.0" Runtimes.Native with
                Contributions = [ Declare.contribution IdentityProviders.contributionType providerId ]
            }
        Activate =
            Eff.ret (
                Activation.create [ Contribution.create IdentityProviders.contributionType providerId provider ] []
            )
    }

/// A client signed in through `test-viewer` (a viewer), over an in-process connection to the host.
let private viewerOf (h: Host) : Client =
    let events = ConcurrentQueue<SessionNotice>()
    let frames = ConnectionLimits.frames ConnectionLimits.defaults
    let clientEnd, serverEnd = InProcess.pair (1 <<< 20) frames frames

    ClientServer.serve h ConnectionFacts.inProcess serverEnd CancellationToken.None
    |> ignore

    let members = IdentityClient.members (SignIn.Provider("test-viewer", Json.Null))

    match
        waitFor 60.0 (Eff.run (clientEnv CancellationToken.None) (Rpc.connect (clientService events) members clientEnd))
    with
    | Ok peer ->
        {
            Peer = peer
            Events = events
            Lifetime = new CancellationTokenSource()
        }
    | Error e -> failtest $"{e}"

/// A client in the host's process (the OS user, its owner) that keeps the `ledger/event` notices it
/// receives.
let private ledgerClient (h: Host) (notices: ConcurrentQueue<Lem.Ledger.LedgerNotice>) : Client =
    let lifetime = new CancellationTokenSource()

    let service =
        Service.create
            { Name = "tests"; Version = "0" }
            [
                Handler.notification LedgerProtocol.event (fun _ notice -> Eff.ret (notices.Enqueue notice))
            ]

    match waitFor 60.0 (Eff.run (clientEnv lifetime.Token) (HostClient.embedded h service answers)) with
    | Ok peer ->
        {
            Peer = peer
            Events = ConcurrentQueue<SessionNotice>()
            Lifetime = lifetime
        }
    | Error e -> failtest $"no connection: {e}"

/// An extension with a method: `ext/tests.echo/echo`.
let private echoExtension: Extension =
    let echo =
        ExtMethod.define "echo" Codec.json Codec.json
        |> ExtMethod.describe "Returns what it is given."

    {
        Manifest =
            { Manifest.create "tests.echo" "1.0.0" Runtimes.Native with
                Rpc = { Methods = [ Declare.method echo ] }
            }
        Activate =
            Eff.ret (
                Activation.create
                    []
                    [
                        ExtMethod.handle echo (fun json -> EffResult.ok (Json.Object [ "echo", json ]))
                    ]
            )
    }

let private fileListener () : Listener =
    if OperatingSystem.IsWindows() then
        Lem.Transport.Http.LocalServer.NamedPipe(
            Product.Name + "-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8)
        )
    else
        Lem.Transport.Http.LocalServer.UnixSocket(
            "/tmp/"
            + Product.Name
            + "-"
            + Guid.NewGuid().ToString("N").Substring(0, 8)
            + ".sock"
        )

[<Tests>]
let tests =
    testList
        "Client protocol"
        [
            testCase
                "in process: create, prompt, follow with subscribe, reconnect after a sequence number, and a restart"
            <| fun () ->
                let p, h = host "protocol" []
                let mutable last = 0L

                try
                    let c = embedded h
                    let me = c.Call(ClientProtocol.whoami, ())
                    Expect.equal me.Roles [ Role.Owner ] "the OS user owns the host"
                    Expect.equal me.Principal.Provider "local-os-user" "provider"
                    Expect.isNone me.Token "whoami never shows a token"

                    let entry =
                        c.Call(
                            ClientProtocol.create,
                            {
                                Session = Some "s1"
                                Title = Some "first"
                            }
                        )

                    Expect.equal entry.Session "s1" "the client's id"
                    Expect.equal entry.Workspace p.Workspace "the host's workspace"

                    Expect.equal
                        (c.Call(
                            ClientProtocol.create,
                            {
                                Session = Some "s1"
                                Title = Some "first"
                            }
                        ))
                        entry
                        "creating again is harmless"

                    Expect.equal (c.Call(ClientProtocol.list, ()) |> List.map _.Session) [ "s1" ] "listed"

                    c.Subscribe("s1", 0L)

                    let prompt =
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Hello"
                            Mode = PromptMode.Steer
                        }

                    let committed = c.Call(ClientProtocol.prompt, prompt)
                    Expect.isGreaterThan committed.Count 0 "events appended"
                    Expect.equal (c.Call(ClientProtocol.prompt, prompt)) committed "the same key: the first outcome"

                    let ended = c.WaitFor isTurnEnded
                    last <- seqOf ended
                    let seqs = c.Events |> Seq.map seqOf |> List.ofSeq
                    Expect.equal seqs.Head 1L "replayed from the first event"
                    Expect.equal seqs (List.sort seqs |> List.distinct) "in order, once each"

                    let view = c.Call(ClientProtocol.get, { Session = "s1" })
                    Expect.equal view.State.Turns 1 "one turn"
                    Expect.isGreaterThanOrEqual view.Seq last "the head"

                    // Environments: the workspace's, embedded, with its warning.
                    match c.Call(ClientProtocol.envList, ()) with
                    | [ env ] ->
                        Expect.equal env.Id entry.Environment "the session's"
                        Expect.equal env.Transport (Some "in-process") "embedded"
                        // Unsandboxed, the host's default (T137): the driver `none`, and no warning.
                        let sandbox =
                            (wait ((Lem.Environments.EnvsHost.envs h.Environments).Get env.Id CancellationToken.None))
                            |> Option.bind _.Sandbox

                        Expect.isEmpty env.Warnings "nothing to warn about"
                        Expect.equal env.Sandbox (sandbox |> Option.map _.Driver) "the driver"
                        Expect.equal env.Sandbox (Some "none") "ready: its driver is known"
                        Expect.equal (c.Call(ClientProtocol.envGet, { Id = env.Id })) env "get"
                    | other -> failtest $"{other}"

                    match c.Try(ClientProtocol.get, { Session = "nope" }) with
                    | Error(CallError.Failed(ClientError.UnknownSession "nope")) -> ()
                    | other -> failtest $"{other}"

                    // A second client reconnects after what it saw: only what is new arrives.
                    let d = embedded h
                    d.Subscribe("s1", last)

                    d.Call(
                        ClientProtocol.prompt,
                        { prompt with
                            Key = "p2"
                            Text = "Again"
                        }
                    )
                    |> ignore

                    let again = d.WaitFor isTurnEnded
                    Expect.isTrue (d.Events |> Seq.forall (fun e -> seqOf e > last)) "nothing before afterSeq"
                    last <- seqOf again
                    c.Close()
                    d.Close()
                finally
                    stop h

                // The host restarts: the session is there, and a subscriber picks up where it was.
                let h = start (options p (Model()) [])

                try
                    let c = embedded h
                    Expect.equal (c.Call(ClientProtocol.list, ()) |> List.map _.Session) [ "s1" ] "listed again"
                    Expect.equal (c.Call(ClientProtocol.get, { Session = "s1" })).State.Turns 2 "two turns"
                    c.Subscribe("s1", last)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p3"
                            Text = "After the restart"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    c.WaitFor isTurnEnded |> ignore
                    Expect.isTrue (c.Events |> Seq.forall (fun e -> seqOf e > last)) "only new events"
                    c.Close()
                finally
                    stop h

            testCase "session/context: the context log after a sequence number, then live, and what the model writes"
            <| fun () ->
                let _, h = host "context" []

                try
                    let owner = embedded h

                    owner.Call(ClientProtocol.create, { Session = Some "s1"; Title = None })
                    |> ignore

                    let log = Lem.CodeAct.ContextLog.typed h.Stores.Log
                    let stream = Lem.CodeAct.ContextLog.stream "s1"

                    let receipt (n: int) : Lem.Prompt.ContextEvent =
                        Lem.Prompt.ContextEvent.Returned
                            {
                                Turn = 1
                                Step = n
                                Call = Some $"toolu_{n}"
                                Name = "bash"
                                Pieces = [ Lem.Prompt.Piece.Text $"exit {n}" ]
                                IsError = false
                                Restarted = None
                                Approvals = []
                                Jobs = []
                                JobsEnded = []
                                Changed = None
                                Activity = []
                            }

                    let append (n: int) =
                        let meta: Lem.Machines.Host.EventMeta =
                            {
                                At = Instant(int64 n)
                                By = Host.system
                                Key = Lem.Machines.IdempotencyKey $"tests/{n}"
                                Cause = Some(Lem.Machines.EventRef.create (Session.stream "s1") 1L)
                            }

                        match
                            waitFor
                                30.0
                                (Eff.run
                                    h.Env
                                    (Lem.Machines.Host.EventLog.append log stream (int64 (n - 1)) meta [ receipt n ]))
                        with
                        | Ok _ -> ()
                        | Error e -> failtest $"{e}"

                    append 1
                    append 2
                    let context = ConcurrentQueue<ContextNotice>()
                    let streamed = ConcurrentQueue<StreamingNotice>()
                    let lifetime = new CancellationTokenSource()

                    let peer =
                        match
                            waitFor
                                60.0
                                (Eff.run
                                    (clientEnv lifetime.Token)
                                    (HostClient.embedded h (contextService context streamed) answers))
                        with
                        | Ok peer -> peer
                        | Error e -> failtest $"{e}"

                    Eff.run
                        (clientEnv lifetime.Token)
                        (Rpc.call peer ClientProtocol.context { Session = "s1"; After = 1L })
                    |> ignore

                    until "the second receipt" (fun () -> context.Count = 1)
                    append 3
                    until "the third receipt, live" (fun () -> context.Count = 2)

                    Expect.equal
                        (context |> Seq.map (fun n -> n.Item.Seq, n.Item.Event) |> List.ofSeq)
                        [ 2L, receipt 2; 3L, receipt 3 ]
                        "after #1, in order, with their envelopes"

                    // What a running turn's model writes reaches the session's followers.
                    h.Streams.Publish
                        {
                            Session = "s1"
                            Turn = 1
                            Fresh = true
                            Text = "Reading"
                            Tool = None
                        }

                    h.Streams.Publish
                        {
                            Session = "other"
                            Turn = 1
                            Fresh = true
                            Text = "not this one"
                            Tool = None
                        }

                    until "the streamed text" (fun () -> streamed.Count = 1)
                    Expect.equal (streamed |> Seq.map _.Text |> List.ofSeq) [ "Reading" ] "this session's only"
                    lifetime.Cancel()
                    peer.CloseAsync().Wait(TimeSpan.FromSeconds 10.0) |> ignore
                    owner.Close()
                finally
                    stop h

            testCase "least roles: a viewer reads but cannot drive sessions or answer grants"
            <| fun () ->
                let _, h =
                    host "roles" [ Candidate.create Source.Builtin (Package.Native viewerProvider) ]

                try
                    let owner = embedded h

                    owner.Call(ClientProtocol.create, { Session = Some "s1"; Title = None })
                    |> ignore

                    let events = ConcurrentQueue<SessionNotice>()
                    let frames = ConnectionLimits.frames ConnectionLimits.defaults
                    let clientEnd, serverEnd = InProcess.pair (1 <<< 20) frames frames

                    ClientServer.serve h ConnectionFacts.inProcess serverEnd CancellationToken.None
                    |> ignore

                    let members = IdentityClient.members (SignIn.Provider("test-viewer", Json.Null))

                    let peer =
                        match
                            waitFor
                                60.0
                                (Eff.run
                                    (clientEnv CancellationToken.None)
                                    (Rpc.connect (clientService events) members clientEnd))
                        with
                        | Ok peer -> peer
                        | Error e -> failtest $"{e}"

                    let viewer =
                        {
                            Peer = peer
                            Events = events
                            Lifetime = new CancellationTokenSource()
                        }

                    Expect.equal (viewer.Call(ClientProtocol.list, ()) |> List.length) 1 "reads"

                    match
                        viewer.Try(
                            ClientProtocol.prompt,
                            {
                                Session = "s1"
                                Key = "k"
                                Text = "hi"
                                Mode = PromptMode.Steer
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Forbidden(IdentityFailure.NoRole _))) -> ()
                    | other -> failtest $"prompt: {other}"

                    match viewer.Try(ClientProtocol.sessions, ()) with
                    | Error(CallError.Failed(ClientError.Forbidden _)) -> ()
                    | other -> failtest $"identity/sessions: {other}"

                    match viewer.Try(ClientProtocol.runRelaunch, { Run = "r"; Key = "k"; Budget = None }) with
                    | Error(CallError.Failed(ClientError.Forbidden _)) -> ()
                    | other -> failtest $"run/relaunch: {other}"

                    match viewer.Try(ClientProtocol.runFork, { Run = "r"; Key = "k"; Step = "s" }) with
                    | Error(CallError.Failed(ClientError.Forbidden _)) -> ()
                    | other -> failtest $"run/fork: {other}"

                    let ask: GrantAsk =
                        {
                            Key = "tests/1"
                            Action = ActionName.create "shell.exec"
                            Resource = "make deploy"
                            Context =
                                {
                                    Session = Some "s1"
                                    Run = None
                                    Repo = None
                                }
                            Requester =
                                {
                                    Principal = "system"
                                    Agent = None
                                    Extension = None
                                }
                            Summary = "Run make deploy"
                            Evidence = []
                            Suggestions = []
                            Scopes = []
                            Expires = None
                        }

                    let id =
                        match waitFor 30.0 (Eff.run h.Env (GrantsService.request h.Grants ask)) with
                        | Ok(AskOutcome.Pending id) -> id
                        | other -> failtest $"{other}"

                    let once: GrantAnswer =
                        {
                            Effect = GrantEffect.Allow
                            Scope = ScopeChoice.Once
                            Resource = None
                            Expires = None
                            Reason = None
                        }

                    match viewer.Try(GrantsProtocol.answer, { Request = id; Answer = once }) with
                    | Error(CallError.Failed(GrantError.NotAPerson _)) -> ()
                    | other -> failtest $"grants/answer by a viewer: {other}"

                    // The owner answers over the protocol: a person, attributed.
                    let pending = owner.Call(GrantsProtocol.pending, ())
                    Expect.equal (pending.Requests |> List.map _.Id) [ id ] "pending"

                    match owner.Call(GrantsProtocol.answer, { Request = id; Answer = once }) with
                    | Lem.Grants.Resolution.Allowed _ -> ()
                    | other -> failtest $"{other}"

                    viewer.Close()
                    owner.Close()
                finally
                    stop h

            testCase
                "ledger/promote writes .lem/repo.json from the root commit; events carry its id; an old path-scoped decision stays visible"
            <| fun () ->
                let p = repository "ledger-repo"
                withoutKernel p
                let opts = options p (Model()) [ "model.role.main", Json.String modelId ]
                let h = start opts

                try
                    let owner = embedded h
                    let decision = (Decisions.openOn h "retry").Id
                    let root = (gitIn p [ "rev-list"; "--max-parents=0"; "HEAD" ]).Trim()
                    let expected = LedgerRepoFile.ofRootCommit root
                    let file = HostPaths.projectRepo p.Workspace
                    Expect.isFalse (File.Exists file) "no file before the first promotion"

                    let appended =
                        owner.Call(
                            LedgerProtocol.promote,
                            {
                                Decision = decision
                                Repo = None
                                Path = Some "src"
                                Key = None
                            }
                        )

                    Expect.equal
                        (appended.Events |> List.map _.Event)
                        [
                            Lem.Ledger.DecisionEvent.Promoted(
                                Lem.Ledger.Scope.Repo { Repo = expected; Path = Some "src" }
                            )
                        ]
                        "the portable id, not the workspace's path"

                    Expect.equal (LedgerRepoFile.parse file (File.ReadAllText file)) (Ok expected) "the file, written"

                    // A decision promoted before T302a: its repository is the workspace's path.
                    let old = (Decisions.openOn h "timeouts").Id

                    let head =
                        match waitFor 60.0 (Eff.run h.Env (LedgerService.get h.Ledger old)) with
                        | Ok state -> state.Head
                        | Error e -> failtest $"{e}"

                    let pathScope =
                        Lem.Ledger.Scope.Repo
                            {
                                Repo = HostRepo.id p.Workspace
                                Path = None
                            }

                    let promoted =
                        Lem.Ledger.Hash.chain head old "user:alice" 1L [ Lem.Ledger.DecisionEvent.Promoted pathScope ]

                    match
                        waitFor 60.0 ((LedgerService.ledgerStore h.Ledger).Append promoted CancellationToken.None)
                    with
                    | Ok _ -> ()
                    | Error e -> failtest $"{e}"

                    let repo =
                        match waitFor 60.0 (Eff.run h.Env (LedgerRepoFile.known p.Workspace)) with
                        | Ok repo -> repo
                        | Error e -> failtest e

                    Expect.equal repo.Id (Some expected) "the file's id"
                    Expect.isTrue (LedgerHands.visible "s9" repo pathScope) "the old decision is visible"

                    let listed =
                        owner.Call(
                            LedgerProtocol.list,
                            {
                                Scope = Some(Lem.Ledger.Scope.Repo { Repo = expected; Path = None })
                                Statuses = []
                                Stale = None
                            }
                        )

                    Expect.equal
                        (listed.Decisions |> List.map _.Id |> List.sort)
                        (List.sort [ decision; old ])
                        "listed by the portable id, the old one through its alias"

                    // `lem ledger init` finds the file: the file wins (and it writes the git store's README).
                    match waitFor 60.0 (LedgerClient.run opts LedgerCommand.Init) with
                    | Ok(line :: _) -> Expect.stringContains line expected "the id there"
                    | other -> failtest $"{other}"
                finally
                    stop h

            testCase
                "lem ledger init: clones derive the same id from the root commit; an existing file wins, also in a shallow clone"
            <| fun () ->
                let p = repository "ledger-init"
                let root = (gitIn p [ "rev-list"; "--max-parents=0"; "HEAD" ]).Trim()
                let expected = LedgerRepoFile.ofRootCommit root
                let clone = place "ledger-init-clone"
                gitIn clone [ "clone"; "-q"; p.Workspace; "." ] |> ignore

                let init (q: Place) =
                    match waitFor 60.0 (LedgerClient.run (options q (Model()) []) LedgerCommand.Init) with
                    | Ok lines -> lines
                    | Error e -> failtest (String.concat "\n" e)

                for q in [ p; clone ] do
                    match init q with
                    | first :: _ ->
                        Expect.stringStarts first "wrote " "written"
                        Expect.stringContains first expected "from the root commit"
                    | [] -> failtest "nothing printed"

                // Committed: a shallow clone (no root commit to derive from) reads it.
                gitIn p [ "add"; "-A" ] |> ignore
                gitIn p [ "commit"; "-q"; "-m"; "repository id" ] |> ignore
                let shallow = place "ledger-init-shallow"
                let url = "file://" + p.Workspace.Replace('\\', '/')
                gitIn shallow [ "clone"; "-q"; "--depth"; "1"; url; "." ] |> ignore

                match init shallow with
                | [ line ] -> Expect.stringContains line expected "the committed file wins"
                | other -> failtest $"{other}"

                // Another id in the file wins over the root commit.
                let other = place "ledger-init-other"
                gitIn other [ "clone"; "-q"; p.Workspace; "." ] |> ignore
                other.Write(Path.Combine(Product.projectDirName, "repo.json"), """{"id": "r-aaaaaaaaaaaaaaaa"}""")

                match init other with
                | [ line ] -> Expect.stringContains line "r-aaaaaaaaaaaaaaaa" "the file's id"
                | lines -> failtest $"{lines}"

            testCase
                ".lem/repo.json: a nested workspace derives its own id; clones agree; no git is random; a malformed file is an error"
            <| fun () ->
                let p = repository "repo-id-nested"
                let root = (gitIn p [ "rev-list"; "--max-parents=0"; "HEAD" ]).Trim()

                let envOf (workspace: string) =
                    let env = Host.environment (options p (Model()) []) Scope.root

                    { env with
                        Ids =
                            { env.Ids with
                                RandomBytes = fun n -> Array.create n 0xabuy
                            }
                    },
                    workspace

                let ensureIn (workspace: string) =
                    let env, workspace = envOf workspace

                    match waitFor 60.0 (Eff.run env (LedgerRepoFile.ensure workspace)) with
                    | Ok result -> result
                    | Error e -> failtest e

                // Workspaces inside one repository (no .git of their own): each its own id, not the top level's.
                let a = Path.Combine(p.Workspace, "ws", "a")
                let b = Path.Combine(p.Workspace, "ws", "b")
                Directory.CreateDirectory a |> ignore
                Directory.CreateDirectory b |> ignore
                let idA, wroteA = ensureIn a
                let idB, _ = ensureIn b
                Expect.isTrue wroteA "written"
                Expect.equal idA (LedgerRepoFile.ofRoot root "ws/a") "the root and the path from the top level"
                Expect.notEqual idA idB "a sibling workspace differs"
                Expect.notEqual idA (LedgerRepoFile.ofRootCommit root) "the top level differs"

                let clone = place "repo-id-nested-clone"
                gitIn clone [ "clone"; "-q"; p.Workspace; "." ] |> ignore
                let cloneA = Path.Combine(clone.Workspace, "ws", "a")
                Directory.CreateDirectory cloneA |> ignore
                Expect.equal (fst (ensureIn cloneA)) idA "a clone derives the same"

                // No git repository: random (the fake's bytes).
                let plain = place "repo-id-plain"
                Expect.equal (ensureIn plain.Workspace) ("r-abababababababab", true) "random"
                Expect.equal (ensureIn plain.Workspace) ("r-abababababababab", false) "then the file"

                // A malformed file is an error, never replaced.
                let broken = place "repo-id-broken"
                broken.Write(Path.Combine(Product.projectDirName, "repo.json"), "{not json")
                let env, _ = envOf broken.Workspace

                match waitFor 60.0 (Eff.run env (LedgerRepoFile.ensure broken.Workspace)) with
                | Error e -> Expect.stringContains e "repo.json" "names the file"
                | Ok other -> failtest $"{other}"

                match waitFor 60.0 (Eff.run env (LedgerRepoFile.known broken.Workspace)) with
                | Error _ -> ()
                | Ok other -> failtest $"{other}"

                Expect.equal (broken.Read(Path.Combine(Product.projectDirName, "repo.json"))) "{not json" "kept"

            testCase ".lem/repo.json: only the roots HEAD reaches count, not an orphan branch's or a notes ref's"
            <| fun () ->
                let p = repository "repo-id-refs"
                let root = (gitIn p [ "rev-list"; "--max-parents=0"; "HEAD" ]).Trim()
                let branch = (gitIn p [ "rev-parse"; "--abbrev-ref"; "HEAD" ]).Trim()

                // Orphan roots until one sorts before HEAD's root, so that --all would pick it.
                gitIn p [ "checkout"; "-q"; "--orphan"; "gh-pages" ] |> ignore
                let mutable n = 0
                let mutable least = root

                while String.CompareOrdinal(least, root) >= 0 && n < 64 do
                    n <- n + 1
                    gitIn p [ "commit"; "-q"; "--allow-empty"; "-m"; $"pages {n}" ] |> ignore
                    let pages = (gitIn p [ "rev-parse"; "HEAD" ]).Trim()
                    gitIn p [ "branch"; "-q"; $"pages-{n}"; pages ] |> ignore
                    gitIn p [ "checkout"; "-q"; "--orphan"; $"gh-pages-{n}" ] |> ignore

                    least <-
                        if String.CompareOrdinal(pages, least) < 0 then
                            pages
                        else
                            least

                gitIn p [ "checkout"; "-q"; "-f"; branch ] |> ignore
                gitIn p [ "notes"; "add"; "-m"; "a note"; "HEAD" ] |> ignore

                let roots = gitIn p [ "rev-list"; "--max-parents=0"; "--all" ]

                Expect.isGreaterThan
                    (roots.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length)
                    2
                    "other roots exist"

                Expect.isLessThan (String.CompareOrdinal(least, root)) 0 "one sorts before HEAD's root"

                let env = Host.environment (options p (Model()) []) Scope.root

                match waitFor 60.0 (Eff.run env (LedgerRepoFile.ensure p.Workspace)) with
                | Ok(id, true) -> Expect.equal id (LedgerRepoFile.ofRootCommit root) "HEAD's root"
                | other -> failtest $"{other}"

            testCase ".lem/repo.json: when another writer moves its file into place first, its id wins"
            <| fun () ->
                let p = place "repo-id-race"
                let file = HostPaths.projectRepo p.Workspace
                let env = Host.environment (options p (Model()) []) Scope.root

                // The other writer's file lands between our write and our move.
                let racing =
                    { env with
                        Fs =
                            { env.Fs with
                                Move =
                                    fun _ destination _ ->
                                        File.WriteAllText(destination, """{"id": "r-cccccccccccccccc"}""")
                                        Task.FromResult(Error(FsError.AlreadyExists destination))
                            }
                    }

                match waitFor 60.0 (Eff.run racing (LedgerRepoFile.ensure p.Workspace)) with
                | Ok result -> Expect.equal result ("r-cccccccccccccccc", false) "the first file's id"
                | Error e -> failtest e

                Expect.equal
                    (Directory.GetFiles(Path.GetDirectoryName file |> nonNull)
                     |> Array.map Path.GetFileName)
                    [| "repo.json" |]
                    "our temporary file is gone"

            testCase
                "ledger/*: the owner lists and settles a decision over the client server; a viewer reads, and settling is refused with the typed error"
            <| fun () ->
                let _, h =
                    host "ledger" [ Candidate.create Source.Builtin (Package.Native viewerProvider) ]

                try
                    let owner = embedded h
                    let viewer = viewerOf h
                    let decision = (Decisions.openOn h "retry").Id
                    let opened = [ Lem.Ledger.DecisionStatus.Open ]

                    let listed =
                        owner.Call(
                            LedgerProtocol.list,
                            {
                                Scope = None
                                Statuses = opened
                                Stale = None
                            }
                        )

                    Expect.equal (listed.Decisions |> List.map _.Id) [ decision ] "the owner lists it"

                    let seen =
                        viewer.Call(
                            LedgerProtocol.list,
                            {
                                Scope = Some(Lem.Ledger.Scope.Session "s1")
                                Statuses = []
                                Stale = None
                            }
                        )

                    Expect.equal (seen.Decisions |> List.map _.Id) [ decision ] "a viewer lists it"

                    let queried =
                        viewer.Call(
                            LedgerProtocol.query,
                            { Lem.Ledger.LedgerQuery.all with
                                Text = Some "billing"
                            }
                        )

                    Expect.equal (queried.Decisions |> List.map _.Id) [ decision ] "and finds it"

                    let settle: Lem.Ledger.SettleParams =
                        {
                            Decision = decision
                            Answer = Lem.Ledger.Answer.Choose(Lem.Ledger.Key "a")
                            Note = Some "transient failures"
                            DraftRevision = 0
                            Key = None
                        }

                    match viewer.Try(LedgerProtocol.settle, settle) with
                    | Error(CallError.Failed(Lem.Ledger.LedgerError.NotAPerson _)) -> ()
                    | other -> failtest $"ledger/settle by a viewer: {other}"

                    match viewer.Try(LedgerProtocol.discard, { Decision = decision; Key = None }) with
                    | Error(CallError.Failed(Lem.Ledger.LedgerError.NotAPerson _)) -> ()
                    | other -> failtest $"ledger/discard by a viewer: {other}"

                    Expect.equal
                        (viewer.Call(
                            LedgerProtocol.list,
                            {
                                Scope = None
                                Statuses = opened
                                Stale = None
                            }
                        ))
                            .Decisions.Length
                        1
                        "still open"

                    // The owner settles: a person, attributed.
                    match (owner.Call(LedgerProtocol.settle, settle)).Events |> List.map _.Event with
                    | [ Lem.Ledger.DecisionEvent.Settled(settlement, 0) ] ->
                        Expect.stringStarts settlement.By.Value "user:" "settled by a person"
                        Expect.equal settlement.Answer settle.Answer "the answer"
                    | other -> failtest $"{other}"

                    // Another request to settle is a new command: the decision is settled already.
                    match owner.Try(LedgerProtocol.settle, settle) with
                    | Error(CallError.Failed(Lem.Ledger.LedgerError.WrongStatus _)) -> ()
                    | other -> failtest $"a second settle: {other}"

                    let state = (viewer.Call(LedgerProtocol.get, { Decision = decision })).State

                    Expect.equal
                        (state.Decision |> Option.map _.Status)
                        (Some Lem.Ledger.DecisionStatus.Settled)
                        "a viewer reads it settled"

                    Expect.isEmpty
                        (viewer.Call(
                            LedgerProtocol.list,
                            {
                                Scope = None
                                Statuses = opened
                                Stale = None
                            }
                        ))
                            .Decisions
                        "none open"

                    match
                        viewer.Try(
                            LedgerProtocol.reopen,
                            {
                                Decision = decision
                                Reason = None
                                Key = None
                            }
                        )
                    with
                    | Error(CallError.Failed(Lem.Ledger.LedgerError.NotAPerson _)) -> ()
                    | other -> failtest $"ledger/reopen by a viewer: {other}"

                    let reopened =
                        owner.Call(
                            LedgerProtocol.reopen,
                            {
                                Decision = decision
                                Reason = Some "new data"
                                Key = None
                            }
                        )

                    Expect.equal reopened.Events.Length 1 "reopened by the owner"

                    match
                        owner.Try(
                            LedgerProtocol.get,
                            {
                                Decision = Lem.Ledger.DecisionId "d-0000000000000000"
                            }
                        )
                    with
                    | Error(CallError.Failed(Lem.Ledger.LedgerError.UnknownDecision _)) -> ()
                    | other -> failtest $"an unknown decision: {other}"

                    viewer.Close()
                    owner.Close()
                finally
                    stop h

            testCase
                "ledger/workspace (T303a): a viewer reads the branch, HEAD and the decisions whose files are not committed; a workspace without git answers so"
            <| fun () ->
                let p = LedgerGitTests.repository "ledger-workspace"
                withoutKernel p

                let opts =
                    { options p (Model()) [ "model.role.main", Json.String modelId ] with
                        Extensions = [ Candidate.create Source.Builtin (Package.Native viewerProvider) ]
                    }

                let repo = LedgerGitTests.init opts
                LedgerGitTests.gitIn p [ "checkout"; "-q"; "-b"; "feature" ] |> ignore
                let h = start opts

                try
                    let viewer = viewerOf h

                    let headOf () =
                        (LedgerGitTests.gitIn p [ "rev-parse"; "HEAD" ]).Trim()

                    let decision = LedgerGitTests.openRepo h repo "retry"
                    LedgerGitTests.settle h decision "a"
                    let chain = LedgerGitTests.chainOf h decision
                    until "the files" (fun () -> LedgerGitTests.files p = LedgerGitTests.pathsOf chain)

                    Expect.equal
                        (viewer.Call(LedgerProtocol.workspace, ()))
                        {
                            Git = true
                            Branch = Some "feature"
                            Head = Some(headOf ())
                            Uncommitted = [ decision ]
                        }
                        "the settled decision's files are not committed"

                    LedgerGitTests.gitIn p [ "add"; "-A" ] |> ignore
                    LedgerGitTests.gitIn p [ "commit"; "-q"; "-m"; "decisions" ] |> ignore

                    Expect.equal
                        (viewer.Call(LedgerProtocol.workspace, ()))
                        {
                            Git = true
                            Branch = Some "feature"
                            Head = Some(headOf ())
                            Uncommitted = []
                        }
                        "committed"

                    LedgerGitTests.gitIn p [ "checkout"; "-q"; "--detach" ] |> ignore

                    Expect.equal
                        (viewer.Call(LedgerProtocol.workspace, ())).Branch
                        None
                        "a detached HEAD is on no branch"

                    viewer.Close()
                finally
                    stop h

                let _, h = host "ledger-workspace-none" []

                try
                    let owner = embedded h

                    Expect.equal
                        (owner.Call(LedgerProtocol.workspace, ()))
                        Lem.Ledger.LedgerWorkspace.none
                        "no git: no store, branch, HEAD or uncommitted decisions"

                    owner.Close()
                finally
                    stop h
            testCase
                "the agent's question as a decision (T301g): lem run stops with it listed; the owner settles over the protocol; the next turn reads the answer's text, once, also after a restart"
            <| fun () ->
                let p = place "ledger-question"
                let model = Model()
                model.AddText "Deploy to staging or production?"
                model.AddText "Deploying to staging."

                let opts =
                    options
                        p
                        model
                        [
                            "model.role.main", Json.String modelId
                            "codeact.policy.textOnly", Json.String "ask"
                        ]

                let h = start opts
                let mutable restarted = None

                try
                    let io: RunIo =
                        {
                            Show = ignore
                            // The kernel's install (component.install), once.
                            Answer =
                                fun _ ->
                                    Task.FromResult(
                                        Some
                                            {
                                                Effect = GrantEffect.Allow
                                                Scope = ScopeChoice.Once
                                                Resource = None
                                                Expires = None
                                                Reason = None
                                            }
                                    )
                            Decide = fun _ -> Task.FromResult None
                            Interrupt = CancellationToken.None
                        }

                    let outcome =
                        match
                            waitFor
                                120.0
                                (Headless.run
                                    h
                                    {
                                        Prompt = "deploy it"
                                        Session = None
                                        Title = None
                                    }
                                    io
                                    CancellationToken.None)
                        with
                        | Ok outcome -> outcome
                        | Error e -> failtest $"lem run: {e}"

                    // Stuck without a terminal: exit code 3, the question listed.
                    Expect.equal (Headless.exitCode outcome) 3 $"needs input: {outcome.Ending}"
                    Expect.equal outcome.Questions [ "Deploy to staging or production?" ] "the question"

                    let request =
                        match outcome.Ending with
                        | TurnEnd.Completed(TurnResult.NeedInput [ id ]) when id.StartsWith "decision/" -> id
                        | other -> failtest $"not a decision: {other}"

                    let session = outcome.Session
                    let owner = embedded h
                    owner.Subscribe(session, 0L)

                    let pending =
                        (owner.Call(ClientProtocol.get, { Session = session })).State.Requests
                        |> List.find (fun r -> r.Request.Id = request)

                    Expect.equal pending.Request.Kind Lem.Ledger.DecisionRequest.KindId "a ledger.decision request"

                    owner.Call(
                        LedgerProtocol.settle,
                        {
                            Decision = Lem.Ledger.DecisionId(request.Substring 9)
                            Answer = Lem.Ledger.Answer.Text "staging"
                            Note = Some "blue-green"
                            DraftRevision = 0
                            Key = Some $"{request}/{pending.Seq}"
                        }
                    )
                    |> ignore

                    let eventsOf (c: Client) =
                        c.Events
                        |> Seq.choose (fun notice ->
                            match notice.Item with
                            | Feed.Next recorded -> Some recorded.Event
                            | Feed.Reset _ -> None)
                        |> List.ofSeq

                    let resolved (c: Client) =
                        eventsOf c
                        |> List.choose (fun e ->
                            match e with
                            | Event.RequestResolved r when r.Request = request -> Some r
                            | _ -> None)

                    let turn2 (c: Client) =
                        eventsOf c
                        |> List.tryPick (fun e ->
                            match e with
                            | Event.TurnEnded(2, ended, _) -> Some ended
                            | _ -> None)

                    until "the next turn ends" (fun () -> (turn2 owner).IsSome)

                    let input =
                        match resolved owner with
                        | [ { Input = Some input } ] -> input
                        | other -> failtest $"one resolution: {other}"

                    match
                        eventsOf owner
                        |> List.tryPick (fun e ->
                            match e with
                            | Event.TurnStarted(2, inputs, _, _) -> Some inputs
                            | _ -> None)
                    with
                    | Some [ only ] -> Expect.equal only input "turn 2 starts with the one Resolved input"
                    | other -> failtest $"turn 2's inputs: {other}"

                    // The model read the answer's text and the note, not the settlement's JSON.
                    let body = Lem.Effects.HttpRequest.bodyText (List.item 1 model.Requests)
                    Expect.stringContains body $"Request {request} was answered:" "the answer"
                    Expect.stringContains body "staging" "its text"
                    Expect.stringContains body "Note: blue-green" "the note"
                    // As an agent.question's answer: a JSON string, here inside the request's JSON.
                    Expect.stringContains
                        body
                        "was answered: \\\"staging\\\\n\\\\nNote: blue-green\\\""
                        "the answer's text, not the settlement's JSON"

                    owner.Close()

                    // A new host process: the decision is delivered once.
                    stop h
                    let h2 = start opts
                    restarted <- Some h2
                    let again = embedded h2
                    again.Subscribe(session, 0L)
                    until "the log replays" (fun () -> (turn2 again).IsSome)
                    Thread.Sleep 500
                    Expect.equal (resolved again).Length 1 "one RequestResolved after a restart"
                    again.Close()
                finally
                    match restarted with
                    | Some h2 -> stop h2
                    | None -> stop h
            testCase
                "ledger delivery: a decision a session asked for opens a request no client answers; the owner settles over the protocol and the next turn gets one Resolved input; reopened and settled again, a second turn gets the new answer; once each over a restart"
            <| fun () ->
                let p, h = host "ledger-delivery" []
                let mutable decision = Lem.Ledger.DecisionId ""

                let eventsOf (c: Client) =
                    c.Events
                    |> Seq.choose (fun notice ->
                        match notice.Item with
                        | Feed.Next recorded -> Some recorded.Event
                        | Feed.Reset _ -> None)
                    |> List.ofSeq

                let resolutions (c: Client) =
                    eventsOf c
                    |> List.choose (fun e ->
                        match e with
                        | Event.RequestResolved resolved when resolved.Request = Lem.Ledger.DecisionRequest.id decision ->
                            Some resolved
                        | _ -> None)

                let startedWith (c: Client) (input: int64) =
                    eventsOf c
                    |> List.filter (fun e ->
                        match e with
                        | Event.TurnStarted(_, inputs, _, _)
                        | Event.InputsDelivered(_, _, inputs) -> List.contains input inputs
                        | _ -> false)

                try
                    let owner = embedded h

                    owner.Call(ClientProtocol.create, { Session = Some "s1"; Title = None })
                    |> ignore

                    owner.Subscribe("s1", 0L)

                    // The agent of s1 asks (T301e's lem.ledger.ask opens it so): the decision's request opens there.
                    let caller: LedgerCaller =
                        {
                            Actor = Lem.Ledger.Actor.Agent "build"
                            By = Lem.Machines.Attribution.create "system" "kernel"
                            Key = Some "tests/asked"
                        }

                    let asked =
                        { Decisions.request "asked" with
                            Origin = Lem.Ledger.Origin.Session("s1", None)
                        }

                    match waitFor 60.0 (Eff.run h.Env (LedgerService.openDecision h.Ledger caller asked)) with
                    | Ok record -> decision <- record.Id
                    | Error e -> failtest $"the decision did not open: {e}"

                    let requestId = Lem.Ledger.DecisionRequest.id decision

                    until "the request opens" (fun () ->
                        (owner.Call(ClientProtocol.get, { Session = "s1" })).State.Requests
                        |> List.exists (fun r -> r.Request.Id = requestId))

                    // No client answers it, whatever it says: only ledger/settle does.
                    match
                        owner.Try(
                            ClientProtocol.answer,
                            {
                                Session = "s1"
                                Key = "a1"
                                Request = requestId
                                Answer = Json.Object []
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.CannotAnswer _)) -> ()
                    | other -> failtest $"session/answer of a decision: {other}"

                    let settle: Lem.Ledger.SettleParams =
                        {
                            Decision = decision
                            Answer = Lem.Ledger.Answer.Choose(Lem.Ledger.Key "b")
                            Note = None
                            DraftRevision = 0
                            Key = Some "settle-1"
                        }

                    owner.Call(LedgerProtocol.settle, settle) |> ignore
                    until "delivered" (fun () -> not (resolutions owner).IsEmpty)

                    let input =
                        match resolutions owner with
                        | [ { Input = Some input } ] -> input
                        | other -> failtest $"one resolution: {other}"

                    until "the next turn takes it" (fun () -> not (startedWith owner input).IsEmpty)
                    owner.WaitFor isTurnEnded |> ignore

                    match startedWith owner input with
                    | [ Event.TurnStarted(1, _, _, _) ] -> ()
                    | other -> failtest $"the next turn starts with it: {other}"

                    // The owner reopens and settles again: the session is asked again, and the second,
                    // different answer starts another turn.
                    owner.Call(
                        LedgerProtocol.reopen,
                        {
                            Decision = decision
                            Reason = Some "new numbers"
                            Key = Some "reopen-1"
                        }
                    )
                    |> ignore

                    owner.Call(
                        LedgerProtocol.settle,
                        { settle with
                            Answer = Lem.Ledger.Answer.Choose(Lem.Ledger.Key "a")
                            Key = Some "settle-2"
                        }
                    )
                    |> ignore

                    until "delivered again" (fun () -> (resolutions owner).Length = 2)

                    let second =
                        match resolutions owner with
                        | [ _; { Input = Some second } ] -> second
                        | other -> failtest $"two resolutions: {other}"

                    Expect.notEqual second input "another input"

                    // These test turns end at their hands, failed, which holds the session: the answer waits
                    // in the inbox, and the next turn (the owner's prompt starts it) gets it with the prompt.
                    if (owner.Call(ClientProtocol.get, { Session = "s1" })).State.Held then
                        owner.Call(
                            ClientProtocol.prompt,
                            {
                                Session = "s1"
                                Key = "go-on"
                                Text = "Go on"
                                Mode = PromptMode.Steer
                            }
                        )
                        |> ignore

                    until "the turn after takes it" (fun () -> not (startedWith owner second).IsEmpty)

                    match startedWith owner second with
                    | [ Event.TurnStarted(2, _, _, _) ] -> ()
                    | other -> failtest $"the turn after starts with it: {other}"

                    until "turn 2 ends" (fun () ->
                        (owner.Call(ClientProtocol.get, { Session = "s1" })).State.Turns = 2
                        && (owner.Call(ClientProtocol.get, { Session = "s1" })).State.Running.IsNone)

                    owner.Close()
                finally
                    stop h

                // The host starts again (it delivers what it missed): nothing is delivered twice.
                let h = start (options p (Model()) [])

                try
                    let c = embedded h
                    c.Subscribe("s1", 0L)
                    until "replayed" (fun () -> (eventsOf c) |> List.exists (fun e -> e.IsTurnEnded))
                    let view = c.Call(ClientProtocol.get, { Session = "s1" })
                    Expect.equal view.State.Turns 2 "two turns"

                    let answered =
                        resolutions c
                        |> List.map (fun resolved ->
                            match resolved.Resolution with
                            | Resolution.Answered answer ->
                                match Lem.Ledger.DecisionRequest.answer.Decode answer with
                                | Ok settled ->
                                    Expect.stringStarts settled.Settlement.By.Value "user:" "by a person"
                                    settled.Settlement.Answer
                                | Error issues -> failtest $"{issues}"
                            | other -> failtest $"answered: {other}")

                    Expect.equal
                        answered
                        [
                            Lem.Ledger.Answer.Choose(Lem.Ledger.Key "b")
                            Lem.Ledger.Answer.Choose(Lem.Ledger.Key "a")
                        ]
                        "one RequestResolved per settlement, in order"

                    c.Close()
                finally
                    stop h


            testCase
                "ledger/settle with the client's key: retried on a new connection of the same client, it gets the first outcome"
            <| fun () ->
                let _, h = host "ledger-retry" []

                try
                    let decision = (Decisions.openOn h "retry").Id

                    let served =
                        match waitFor 60.0 (Serve.start h (Lem.Transport.Http.LocalServer.Loopback 0)) with
                        | Ok served -> served
                        | Error e -> failtest e

                    try
                        let found, token =
                            match waitFor 30.0 (Eff.run h.Env (HostClient.locate h.Options.Paths)) with
                            | Ok found -> found
                            | Error e -> failtest e

                        let settle: Lem.Ledger.SettleParams =
                            {
                                Decision = decision
                                Answer = Lem.Ledger.Answer.Choose(Lem.Ledger.Key "a")
                                Note = None
                                DraftRevision = 0
                                Key = Some "settle-retry-1"
                            }

                        let first =
                            match remote found token (HostClient.members answers) with
                            | Ok client -> client
                            | Error e -> failtest e

                        let session =
                            match IdentityClient.session first.Peer with
                            | Ok info -> info
                            | Error issues -> failtest (Issue.render issues)

                        let settled = first.Call(LedgerProtocol.settle, settle)
                        Expect.equal settled.Events.Length 1 "settled"
                        let seq = (first.Call(LedgerProtocol.get, { Decision = decision })).State.Seq
                        first.Close()

                        // The response was lost, say: the client connects again (its session token as
                        // the bearer: the same client) and sends the request again.
                        let second =
                            match remote found session.Token.Value [] with
                            | Ok client -> client
                            | Error e -> failtest e

                        Expect.equal (second.Call(LedgerProtocol.settle, settle)) settled "the first outcome"

                        Expect.equal
                            (second.Call(LedgerProtocol.get, { Decision = decision })).State.Seq
                            seq
                            "nothing appended again"

                        // Another key is another command: refused, the decision is settled.
                        match
                            second.Try(
                                LedgerProtocol.settle,
                                { settle with
                                    Key = Some "settle-retry-2"
                                }
                            )
                        with
                        | Error(CallError.Failed(Lem.Ledger.LedgerError.WrongStatus _)) -> ()
                        | other -> failtest $"another key: {other}"

                        second.Close()
                    finally
                        (Serve.stop served).Wait(TimeSpan.FromSeconds 30.0) |> ignore
                finally
                    stop h

            testCase "ledger/subscribe replays the decisions' events, then streams new ones"
            <| fun () ->
                let _, h = host "ledger-subscribe" []

                try
                    let first = (Decisions.openOn h "retry").Id
                    let notices = ConcurrentQueue<Lem.Ledger.LedgerNotice>()
                    let c = ledgerClient h notices
                    let replayed = (c.Call(LedgerProtocol.get, { Decision = first })).State.Seq

                    Eff.run
                        (clientEnv c.Lifetime.Token)
                        (Rpc.call c.Peer LedgerProtocol.subscribe { Decision = None; After = Map.empty })
                    |> ignore

                    until "the decision's events are replayed" (fun () -> int64 notices.Count = replayed)

                    Expect.equal
                        (notices |> Seq.map (fun n -> n.Event.Decision, n.Seq) |> List.ofSeq)
                        [ for seq in 1L .. replayed -> first, seq ]
                        "replayed in order"

                    match List.ofSeq notices with
                    | opening :: _ ->
                        match opening.Event.Event with
                        | Lem.Ledger.DecisionEvent.Opened _ -> ()
                        | other -> failtest $"the first event: {other}"
                    | [] -> failtest "nothing replayed"

                    // Live: the settlement, and a decision opened after the subscription.
                    c.Call(
                        LedgerProtocol.settle,
                        {
                            Decision = first
                            Answer = Lem.Ledger.Answer.Choose(Lem.Ledger.Key "b")
                            Note = None
                            DraftRevision = 0
                            Key = None
                        }
                    )
                    |> ignore

                    until "the settlement streams" (fun () ->
                        notices
                        |> Seq.exists (fun n ->
                            n.Seq = replayed + 1L
                            && (match n.Event.Event with
                                | Lem.Ledger.DecisionEvent.Settled _ -> true
                                | _ -> false)))

                    let second = (Decisions.openOn h "timeouts").Id

                    let opened = (c.Call(LedgerProtocol.get, { Decision = second })).State.Seq

                    until "a new decision streams" (fun () -> int64 notices.Count = replayed + 1L + opened)
                    Thread.Sleep 100

                    // Each event once, in order: no duplicate where the replay ends and the stream starts.
                    Expect.equal
                        (notices |> Seq.map (fun n -> n.Event.Decision, n.Seq) |> List.ofSeq)
                        ([ for seq in 1L .. replayed + 1L -> first, seq ]
                         @ [ for seq in 1L .. opened -> second, seq ])
                        "every event once"

                    // A client resumes after what it saw: only the events after it.
                    let resumed = ConcurrentQueue<Lem.Ledger.LedgerNotice>()
                    let again = ledgerClient h resumed

                    Eff.run
                        (clientEnv again.Lifetime.Token)
                        (Rpc.call
                            again.Peer
                            LedgerProtocol.subscribe
                            {
                                Decision = Some first
                                After = Map.ofList [ first, replayed ]
                            })
                    |> ignore

                    until "resumed" (fun () -> resumed.Count = 1)
                    Thread.Sleep 100

                    Expect.equal
                        (resumed |> Seq.map (fun n -> n.Event.Decision, n.Seq) |> List.ofSeq)
                        [ first, replayed + 1L ]
                        "no gap, no duplicate"

                    again.Close()
                    c.Close()
                finally
                    stop h

            testCase
                "session/approvals and session/setApprovals: a person's switch is a session grant, sandbox or not; policy forbids it; viewers only read"
            <| fun () ->
                let p, h =
                    host "approvals" [ Candidate.create Source.Builtin (Package.Native viewerProvider) ]

                let sandboxOf (h: Host) (session: string) =
                    match HostSessions.tryFind h session with
                    | Some entry ->
                        (wait (
                            (Lem.Environments.EnvsHost.envs h.Environments).Get entry.Environment CancellationToken.None
                        ))
                        |> Option.bind _.Sandbox
                        |> Option.filter _.Confines
                        |> Option.map _.Driver
                    | None -> None

                let autoGrants (h: Host) =
                    (GrantsService.list h.Grants false).Grants
                    |> List.map _.Grant
                    |> List.filter (fun g -> g.Action.Value = "approvals.auto")
                    |> List.map (fun g -> string g.Effect, string g.Scope, g.By)

                try
                    let owner = embedded h

                    owner.Call(ClientProtocol.create, { Session = Some "s1"; Title = None })
                    |> ignore

                    // The sandbox is off by default (T137): auto approvals work all the same.
                    Expect.isNone (sandboxOf h "s1") "unsandboxed"
                    let before = owner.Call(ClientProtocol.approvals, { Session = "s1" })
                    Expect.equal (before.Mode, before.Configured) ("ask", "ask") "asks by default"
                    Expect.isNone before.Sandbox "no driver confines"

                    let after =
                        owner.Call(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s1"
                                Mode = ApprovalSwitch.Auto
                            }
                        )

                    Expect.equal after.Mode "auto" "switched on, unsandboxed"
                    Expect.isNone after.Sandbox "still unsandboxed"
                    Expect.stringContains after.Reason "a person turned them on" "why"
                    Expect.stringContains after.Reason "unsandboxed, with the user's rights" "and with what rights"

                    match autoGrants h with
                    | [ effect, scope, by ] ->
                        Expect.equal (effect, scope) ("allow", "session:s1") "a session grant"
                        Expect.stringStarts by "user:" "by a person"
                    | other -> failtest $"{other}"

                    Expect.equal
                        (owner.Call(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s1"
                                Mode = ApprovalSwitch.Auto
                            }
                        ))
                            .Mode
                        "auto"
                        "again: no change"

                    Expect.equal (autoGrants h).Length 1 "one grant"

                    let off =
                        owner.Call(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s1"
                                Mode = ApprovalSwitch.Ask
                            }
                        )

                    Expect.equal off.Mode "ask" "switched off"
                    Expect.isEmpty (autoGrants h) "revoked"

                    // A viewer reads the mode, and cannot switch it.
                    let events = ConcurrentQueue<SessionNotice>()
                    let frames = ConnectionLimits.frames ConnectionLimits.defaults
                    let clientEnd, serverEnd = InProcess.pair (1 <<< 20) frames frames

                    ClientServer.serve h ConnectionFacts.inProcess serverEnd CancellationToken.None
                    |> ignore

                    let members = IdentityClient.members (SignIn.Provider("test-viewer", Json.Null))

                    let peer =
                        match
                            waitFor
                                60.0
                                (Eff.run
                                    (clientEnv CancellationToken.None)
                                    (Rpc.connect (clientService events) members clientEnd))
                        with
                        | Ok peer -> peer
                        | Error e -> failtest $"{e}"

                    let viewer =
                        {
                            Peer = peer
                            Events = events
                            Lifetime = new CancellationTokenSource()
                        }

                    Expect.equal (viewer.Call(ClientProtocol.approvals, { Session = "s1" })).Mode "ask" "a viewer reads"

                    match
                        viewer.Try(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s1"
                                Mode = ApprovalSwitch.Auto
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Forbidden _)) -> ()
                    | other -> failtest $"a viewer switched: {other}"

                    match owner.Try(ClientProtocol.approvals, { Session = "nope" }) with
                    | Error(CallError.Failed(ClientError.UnknownSession "nope")) -> ()
                    | other -> failtest $"{other}"

                    viewer.Close()
                    owner.Close()
                finally
                    stop h

                // The host's mode is auto (for sessions it starts: a session keeps its profile): switching
                // off is a session deny grant, on again revokes it.
                let h = start (options p (Model()) [ "codeact.grants.mode", Json.String "auto" ])

                try
                    let owner = embedded h

                    Expect.equal
                        (owner.Call(ClientProtocol.approvals, { Session = "s1" })).Configured
                        "ask"
                        "s1's profile"

                    owner.Call(ClientProtocol.create, { Session = Some "s2"; Title = None })
                    |> ignore

                    let view = owner.Call(ClientProtocol.approvals, { Session = "s2" })
                    Expect.equal (view.Configured, view.Mode) ("auto", "auto") "the host's mode, unsandboxed"

                    let off =
                        owner.Call(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s2"
                                Mode = ApprovalSwitch.Ask
                            }
                        )

                    Expect.equal off.Mode "ask" "off for the session"

                    Expect.equal
                        (autoGrants h |> List.map (fun (e, s, _) -> e, s))
                        [ "deny", "session:s2" ]
                        "a deny grant"

                    let on =
                        owner.Call(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s2"
                                Mode = ApprovalSwitch.Auto
                            }
                        )

                    Expect.equal on.Mode "auto" "on again"
                    Expect.isEmpty (autoGrants h) "the deny grant revoked"
                    owner.Close()
                finally
                    stop h

                // With the sandbox on (a host of its own: an environment's sandbox is decided when it is
                // attached), the same mode, confined where a driver can run.
                let _, sandboxed =
                    let q = place "approvals-sandboxed"
                    withoutKernel q

                    q,
                    start (
                        options
                            q
                            (Model())
                            [
                                "model.role.main", Json.String modelId
                                "codeact.grants.mode", Json.String "auto"
                                "sandbox.driver", Json.String "auto"
                            ]
                    )

                try
                    let owner = embedded sandboxed

                    owner.Call(ClientProtocol.create, { Session = Some "s3"; Title = None })
                    |> ignore

                    let sandbox = sandboxOf sandboxed "s3"

                    if
                        sandbox.IsNone
                        && Environment.GetEnvironmentVariable "SANDBOX_TESTS" = "1"
                        && not (OperatingSystem.IsWindows())
                    then
                        failtest "a driver must confine here"

                    let view = owner.Call(ClientProtocol.approvals, { Session = "s3" })
                    Expect.equal view.Mode "auto" "auto, sandbox or not"
                    Expect.equal view.Sandbox sandbox "the confining driver, if any"

                    match sandbox with
                    | Some driver -> Expect.stringContains view.Reason $"{driver} confines commands" "confined"
                    | None -> Expect.stringContains view.Reason "unsandboxed" "unsandboxed"

                    owner.Close()
                finally
                    stop sandboxed

                // A policy that forbids auto: no person switches it on either.
                File.WriteAllText(
                    Path.Combine(p.Data, "policy.json"),
                    """{"forbid": {"codeact.grants.mode": ["auto"]}}"""
                )

                let h = start (options p (Model()) [])

                try
                    let owner = embedded h

                    match
                        owner.Try(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s1"
                                Mode = ApprovalSwitch.Auto
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Invalid [ reason ])) ->
                        Expect.stringContains reason "forbidden" "why"
                        Expect.stringContains reason "does not allow auto approvals" "the policy's rule"
                    | other -> failtest $"switched on under a policy that forbids it: {other}"

                    Expect.isEmpty (autoGrants h) "nothing granted"
                    Expect.equal (owner.Call(ClientProtocol.approvals, { Session = "s1" })).Mode "ask" "still asks"
                    owner.Close()
                finally
                    stop h

                // The host's mode cannot be auto under that policy at all.
                match
                    waitFor 180.0 (Host.start (options p (Model()) [ "codeact.grants.mode", Json.String "auto" ]))
                with
                | Error issues -> Expect.isTrue (issues |> List.exists (fun i -> i.Contains "forbidden")) $"{issues}"
                | Ok h ->
                    stop h
                    failtest "started in auto under a policy that forbids it"

            testCase
                "session/setApprovals yolo: a session grant of approvals.yolo, auto and ask switch it off; the host's mode; policy; installs"
            <| fun () ->
                let p, h = host "approvals-yolo" []

                let grantsOf (h: Host) (action: string) =
                    (GrantsService.list h.Grants false).Grants
                    |> List.map _.Grant
                    |> List.filter (fun g -> g.Action.Value = action)
                    |> List.map (fun g -> string g.Effect, string g.Scope)

                // What yolo approvals say of an install an environment's `Ensure` asks for.
                let install (h: Host) (mode: GrantMode) (sessions: string list) =
                    wait (
                        Eff.run
                            (Host.within h CancellationToken.None)
                            (YoloInstalls.approval
                                (GrantsService.grants h.Grants)
                                mode
                                (fun _ -> sessions)
                                "environment:e1")
                    )

                let switch (owner: Client) (session: string) (mode: ApprovalSwitch) =
                    owner.Call(ClientProtocol.setApprovals, { Session = session; Mode = mode })

                try
                    let owner = embedded h

                    owner.Call(ClientProtocol.create, { Session = Some "s1"; Title = None })
                    |> ignore

                    Expect.isNone (install h GrantMode.Ask [ "s1" ]) "an install asks a person"

                    let yolo = switch owner "s1" ApprovalSwitch.Yolo
                    Expect.equal yolo.Mode "yolo" "switched on, unsandboxed"
                    Expect.stringContains yolo.Reason "a person turned yolo on" "why"
                    Expect.stringContains yolo.Reason "unsandboxed, with the user's rights" "and with what rights"
                    Expect.equal (grantsOf h "approvals.yolo") [ "allow", "session:s1" ] "a session grant"

                    Expect.isTrue
                        (HostApprovals.notice yolo
                         |> Option.exists (fun n -> n.StartsWith "approvals: yolo · unsandboxed"))
                        "lem run says so"

                    Expect.isSome (install h GrantMode.Ask [ "s1" ]) "the session's environment installs unasked"
                    Expect.isNone (install h GrantMode.Ask [ "s9" ]) "another session's does not"

                    let auto = switch owner "s1" ApprovalSwitch.Auto
                    Expect.equal auto.Mode "auto" "down to auto"
                    Expect.isEmpty (grantsOf h "approvals.yolo") "yolo revoked"
                    Expect.equal (grantsOf h "approvals.auto") [ "allow", "session:s1" ] "auto granted"

                    Expect.equal (switch owner "s1" ApprovalSwitch.Yolo).Mode "yolo" "up again"
                    let ask = switch owner "s1" ApprovalSwitch.Ask
                    Expect.equal ask.Mode "ask" "down to ask"
                    Expect.isEmpty (grantsOf h "approvals.yolo" @ grantsOf h "approvals.auto") "both revoked"
                    owner.Close()
                finally
                    stop h

                // The host's mode is yolo: sessions it starts are yolo, and installs need nobody; a switch
                // down is a session deny grant, up again revokes it.
                let h = start (options p (Model()) [ "codeact.grants.mode", Json.String "yolo" ])

                try
                    let owner = embedded h

                    owner.Call(ClientProtocol.create, { Session = Some "s2"; Title = None })
                    |> ignore

                    let view = owner.Call(ClientProtocol.approvals, { Session = "s2" })
                    Expect.equal (view.Configured, view.Mode) ("yolo", "yolo") "the host's mode"
                    Expect.stringContains view.Reason "codeact.grants.mode is yolo" "why"
                    Expect.isSome (install h GrantMode.Yolo []) "installs, by the host's mode"

                    Expect.equal (switch owner "s2" ApprovalSwitch.Auto).Mode "auto" "auto for the session"
                    Expect.equal (grantsOf h "approvals.yolo") [ "deny", "session:s2" ] "a deny grant"
                    Expect.equal (switch owner "s2" ApprovalSwitch.Ask).Mode "ask" "ask for the session"
                    Expect.equal (switch owner "s2" ApprovalSwitch.Yolo).Mode "yolo" "yolo again"
                    Expect.isEmpty (grantsOf h "approvals.yolo") "the deny grant revoked"
                    owner.Close()
                finally
                    stop h

                // A policy that forbids auto forbids yolo too: no person switches it on.
                File.WriteAllText(
                    Path.Combine(p.Data, "policy.json"),
                    """{"forbid": {"codeact.grants.mode": ["auto"]}}"""
                )

                let h = start (options p (Model()) [])

                try
                    let owner = embedded h

                    match
                        owner.Try(
                            ClientProtocol.setApprovals,
                            {
                                Session = "s1"
                                Mode = ApprovalSwitch.Yolo
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Invalid [ reason ])) ->
                        Expect.stringContains reason "does not allow yolo approvals" "the policy's rule"
                    | other -> failtest $"switched on under a policy that forbids it: {other}"

                    Expect.isEmpty (grantsOf h "approvals.yolo") "nothing granted"
                    owner.Close()
                finally
                    stop h

            testCase
                "over the local listener: the token file, a session token as the bearer, revocation ends connections"
            <| fun () ->
                let p, h =
                    host "listener" [ Candidate.create Source.Builtin (Package.Native echoExtension) ]

                try
                    for listener in [ fileListener (); Lem.Transport.Http.LocalServer.Loopback 0 ] do
                        let served =
                            match waitFor 60.0 (Serve.start h listener) with
                            | Ok served -> served
                            | Error e -> failtest e

                        try
                            let found, token =
                                match waitFor 30.0 (Eff.run h.Env (HostClient.locate h.Options.Paths)) with
                                | Ok found -> found
                                | Error e -> failtest e

                            Expect.equal found served.Listener $"{listener}: listener.json names it"

                            let a =
                                match remote found token (HostClient.members answers) with
                                | Ok client -> client
                                | Error e -> failtest $"{listener}: {e}"

                            let info =
                                match IdentityClient.session a.Peer with
                                | Ok info -> info
                                | Error issues -> failtest (Issue.render issues)

                            Expect.equal info.Roles [ Role.Owner ] $"{listener}: the OS user"
                            Expect.isSome info.Token "a token was issued"

                            match
                                remote found "not-the-token-0123456789abcdefghijklmnopq" (HostClient.members answers)
                            with
                            | Error e -> Expect.stringContains e "401" $"{listener}: a wrong token"
                            | Ok c ->
                                c.Close()
                                failtest "connected with a wrong token"

                            // The session token is a bearer: the session resumes without a sign-in.
                            let b =
                                match remote found info.Token.Value [ ClientProtocol.AnswersMember, Json.Array [] ] with
                                | Ok client -> client
                                | Error e -> failtest $"{listener}: {e}"

                            Expect.equal (b.Call(ClientProtocol.whoami, ())).Id info.Id "the same session"

                            let hi = Json.Object [ "text", Json.String "hi" ]

                            Expect.equal
                                (a.Call(ClientProtocol.ext "tests.echo" "echo", hi))
                                (Json.Object [ "echo", hi ])
                                "an extension's method"

                            // Revoking the token ends every connection it opened.
                            Expect.isTrue (a.Call(ClientProtocol.revoke, { Id = info.Id })) "revoked"

                            for client in [ a; b ] do
                                waitFor 30.0 client.Peer.Completion |> ignore

                            match remote found info.Token.Value [] with
                            | Error e -> Expect.stringContains e "401" "the revoked token is refused"
                            | Ok c ->
                                c.Close()
                                failtest "connected with a revoked token"
                        finally
                            (Serve.stop served).Wait(TimeSpan.FromSeconds 30.0) |> ignore
                finally
                    stop h

                Expect.isTrue (File.Exists(Path.Combine(p.Data, "listener.token"))) "the token file"

            testCase "with the bun-ts kernel: a client answers the first install's grant request, then a turn finishes"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-live"
                p.Write("notes.md", "# Notes\n")
                let model = Model()

                model.AddAll
                    [
                        $"// intent: read the notes\nconst notes = await {g}.fs.read(\"notes.md\")\nnotes.text"
                        $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"Read the notes\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    // Creating the session creates the workspace's environment, which installs Bun: the
                    // first install is a grant request, answered here, over the protocol, by a person.
                    let creating =
                        Eff.run
                            (clientEnv CancellationToken.None)
                            (Rpc.call c.Peer ClientProtocol.create { Session = Some "s1"; Title = None })

                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable answered = false

                    while not answered do
                        let pending = c.Call(GrantsProtocol.pending, ())

                        match pending.Requests with
                        | request :: _ ->
                            Expect.equal request.Action.Value "component.install" "the install"

                            let always: GrantAnswer =
                                {
                                    Effect = GrantEffect.Allow
                                    Scope = ScopeChoice.Host
                                    Resource = None
                                    Expires = None
                                    Reason = None
                                }

                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer = always
                                }
                            )
                            |> ignore

                            answered <- true
                        | [] when creating.IsCompleted -> failtest $"created without asking: {creating.Result}"
                        | [] when DateTime.UtcNow > deadline -> failtest "no grant request"
                        | [] -> Thread.Sleep 20

                    match waitFor 300.0 creating with
                    | Ok entry -> Expect.equal entry.Session "s1" "created"
                    | Error e -> failtest $"{e}"

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Read the notes"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    let ended = c.WaitFor isTurnEnded

                    match ended.Item with
                    | Feed.Next recorded ->
                        match recorded.Event with
                        | Event.TurnEnded(1, TurnEnd.Completed(TurnResult.Done("Read the notes", _, _)), _) -> ()
                        | other -> failtest $"{other}"
                    | other -> failtest $"{other}"

                    c.Close()
                finally
                    stop h

            testCase "run/*: list, get, pause, resume, extend the budget with a grant, follow with subscribe, cancel"
            <| fun () ->
                let _, h = host "runs" []

                try
                    let c = embedded h
                    let alice = Lem.Machines.Attribution.create "user:alice" "test"

                    let spec: Lem.Runs.RunSpec =
                        {
                            Id = "proto-r1"
                            Kind = "adhoc"
                            Title = "a run"
                            Input = Json.Null
                            Budget =
                                { Lem.Runs.Budget.unlimited with
                                    Usd = Some 1m
                                }
                            Parent = None
                            Depth = 0
                            MaxDepth = Lem.Runs.Run.DefaultMaxDepth
                        }

                    match
                        wait (
                            HostRuns.createTask
                                h
                                (Lem.Machines.IdempotencyKey "proto-r1")
                                alice
                                spec
                                CancellationToken.None
                        )
                    with
                    | Lem.Machines.Accepted _ -> ()
                    | other -> failtest $"{other}"

                    Expect.contains (c.Call(ClientProtocol.runList, ()) |> List.map _.Entry.Run) "proto-r1" "listed"
                    let view = c.Call(ClientProtocol.runGet, { Run = "proto-r1" })
                    Expect.equal view.State.Status Lem.Runs.RunStatus.Active "active"

                    match c.Try(ClientProtocol.runGet, { Run = "nope" }) with
                    | Error(CallError.Failed(ClientError.UnknownRun "nope")) -> ()
                    | other -> failtest $"{other}"

                    c.Call(
                        ClientProtocol.runPause,
                        {
                            Run = "proto-r1"
                            Key = "p1"
                            Reason = Some "lunch"
                        }
                    )
                    |> ignore

                    Expect.equal
                        (c.Call(ClientProtocol.runGet, { Run = "proto-r1" })).State.Status
                        (Lem.Runs.RunStatus.Paused "lunch")
                        "paused"

                    match
                        c.Try(
                            ClientProtocol.runPause,
                            {
                                Run = "proto-r1"
                                Key = "p2"
                                Reason = None
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Rejected("run.paused", _))) -> ()
                    | other -> failtest $"{other}"

                    c.Call(
                        ClientProtocol.runResume,
                        {
                            Run = "proto-r1"
                            Key = "r1"
                            Reason = None
                        }
                    )
                    |> ignore

                    let raised =
                        c.Call(
                            ClientProtocol.runExtendBudget,
                            {
                                Run = "proto-r1"
                                Key = "x1"
                                Increase =
                                    { Lem.Runs.Budget.unlimited with
                                        Usd = Some 4m
                                    }
                                Reason = Some "worth it"
                            }
                        )

                    Expect.isNotEmpty raised.Grant "a grant allowed it"
                    let after = (c.Call(ClientProtocol.runGet, { Run = "proto-r1" })).State
                    Expect.equal after.Budget.Limits.Usd (Some 5m) "raised to $5"

                    let grants = c.Call(GrantsProtocol.list, { All = true })

                    Expect.isTrue
                        (grants.Grants |> List.exists (fun g -> g.Grant.Id.Value = raised.Grant))
                        "the grant is in the grants log"

                    Eff.run
                        (clientEnv c.Lifetime.Token)
                        (Rpc.call c.Peer ClientProtocol.runSubscribe { Run = "proto-r1"; After = 0L })
                    |> ignore

                    c.Call(
                        ClientProtocol.runCancel,
                        {
                            Run = "proto-r1"
                            Key = "c1"
                            Reason = Some "done"
                        }
                    )
                    |> ignore

                    until "the cancellation arrives" (fun () ->
                        runEvents
                        |> Seq.exists (fun notice ->
                            notice.Run = "proto-r1"
                            && (match notice.Item with
                                | Lem.Store.Feed.Next recorded ->
                                    (match recorded.Event with
                                     | Lem.Runs.Event.Ended _ -> true
                                     | _ -> false)
                                | _ -> false)))

                    let seqs =
                        runEvents
                        |> Seq.filter (fun notice -> notice.Run = "proto-r1")
                        |> Seq.choose (fun notice ->
                            match notice.Item with
                            | Lem.Store.Feed.Next recorded -> Some recorded.Seq
                            | _ -> None)
                        |> List.ofSeq

                    Expect.equal seqs [ 1L .. int64 seqs.Length ] "replayed from the first event, in order, once each"
                    c.Close()
                finally
                    stop h

            testCase
                "run/relaunch and run/fork: a new root run from a finished workflow; a fork replays the steps before its step"
            <| fun () ->
                let p, h = host "runs-derived" []

                try
                    let c = embedded h

                    let workflow =
                        match
                            Json.parse (
                                portable
                                    """{"name":"twice","nodes":{"first":{"run":__FIRST__},"second":{"run":__SECOND__,"needs":"first"}}}"""
                                    [
                                        "__FIRST__", "echo first >> log.txt", "Add-Content log.txt first"
                                        "__SECOND__", "echo second >> log.txt", "Add-Content log.txt second"
                                    ]
                            )
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let times (word: string) =
                        p.Read "log.txt"
                        |> fun text -> text.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                        |> Array.filter (fun line -> line.Trim() = word)
                        |> Array.length

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let original = settle c entry.Run

                    match original.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal (times "first", times "second") (1, 1) "each node ran once"

                    let second =
                        match original.Steps |> List.tryFind (fun s -> s.Id = "second") with
                        | Some step -> step.Id
                        | None -> failtest $"steps: {original.Steps |> List.map _.Id}"

                    let forked =
                        c.Call(
                            ClientProtocol.runFork,
                            {
                                Run = entry.Run
                                Key = "f1"
                                Step = second
                            }
                        )

                    Expect.notEqual forked.Run entry.Run "a new run"
                    Expect.equal (forked.Kind, forked.Title) (entry.Kind, entry.Title) "of the same kind and title"

                    let again =
                        c.Call(
                            ClientProtocol.runFork,
                            {
                                Run = entry.Run
                                Key = "f1"
                                Step = second
                            }
                        )

                    Expect.equal again.Run forked.Run "the same key forks nothing new"
                    let fork = settle c forked.Run

                    match fork.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal fork.Origin (Some { Run = entry.Run; Step = Some second }) "it says where it came from"

                    Expect.equal (times "first", times "second") (1, 2) "the step before the fork was not run again"

                    let relaunched =
                        c.Call(
                            ClientProtocol.runRelaunch,
                            {
                                Run = entry.Run
                                Key = "r1"
                                Budget = None
                            }
                        )

                    let relaunch = settle c relaunched.Run

                    match relaunch.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal relaunch.Origin (Some { Run = entry.Run; Step = None }) "relaunched"
                    Expect.equal (times "first", times "second") (2, 3) "all of it ran again"

                    Expect.contains (c.Call(ClientProtocol.runList, ()) |> List.map _.Entry.Run) relaunched.Run "listed"

                    // A key used again for another request makes its own run, never answers with the first's.
                    let elsewhere =
                        c.Call(
                            ClientProtocol.runFork,
                            {
                                Run = entry.Run
                                Key = "f1"
                                Step = "first"
                            }
                        )

                    Expect.notEqual elsewhere.Run forked.Run "another step, another run"
                    let other = settle c elsewhere.Run
                    Expect.equal other.Origin (Some { Run = entry.Run; Step = Some "first" }) "forked where asked"

                    Expect.equal
                        (c.Call(ClientProtocol.runList, ())
                         |> List.map _.Entry
                         |> List.filter (fun e -> e.Run = forked.Run))
                        [ forked ]
                        "the first fork's entry is untouched"

                    match
                        c.Try(
                            ClientProtocol.runFork,
                            {
                                Run = entry.Run
                                Key = "f2"
                                Step = "nope"
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Invalid _)) -> ()
                    | other -> failtest $"no such step: {other}"

                    match
                        c.Try(
                            ClientProtocol.runRelaunch,
                            {
                                Run = "nope"
                                Key = "r2"
                                Budget = None
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.UnknownRun "nope")) -> ()
                    | other -> failtest $"no such run: {other}"

                    // Only workflows and goals run again: other kinds are refused.
                    let alice = Lem.Machines.Attribution.create "user:alice" "test"

                    let root: Lem.Runs.RunSpec =
                        {
                            Id = "derived-root"
                            Kind = "adhoc"
                            Title = "a root"
                            Input = Json.Null
                            Budget = Lem.Runs.Budget.unlimited
                            Parent = None
                            Depth = 0
                            MaxDepth = Lem.Runs.Run.DefaultMaxDepth
                        }

                    wait (
                        HostRuns.createTask
                            h
                            (Lem.Machines.IdempotencyKey "derived-root")
                            alice
                            root
                            CancellationToken.None
                    )
                    |> ignore

                    for derive in
                        [
                            (fun () ->
                                c.Try(
                                    ClientProtocol.runRelaunch,
                                    {
                                        Run = "derived-root"
                                        Key = "r4"
                                        Budget = None
                                    }
                                ))
                            (fun () ->
                                c.Try(
                                    ClientProtocol.runFork,
                                    {
                                        Run = "derived-root"
                                        Key = "f4"
                                        Step = "x"
                                    }
                                ))
                        ] do
                        match derive () with
                        | Error(CallError.Failed(ClientError.Invalid [ reason ])) ->
                            Expect.stringContains reason "only workflow and goal runs" "why"
                        | other -> failtest $"an adhoc run: {other}"

                    // A child run is relaunched through its root.
                    let child: Lem.Runs.ChildSpec =
                        {
                            Run = "derived-child"
                            Kind = "adhoc"
                            Title = "a child"
                            Input = Json.Null
                            Budget = Lem.Runs.Budget.unlimited
                        }

                    waitFor
                        60.0
                        (Eff.run
                            (Host.within h CancellationToken.None)
                            (Lem.Runs.Host.RunHost.send
                                h.Runs
                                "derived-root"
                                (Lem.Machines.IdempotencyKey "derived-root/child")
                                alice
                                (Lem.Runs.Command.StartChild(
                                    Lem.Runs.Host.RunProgram.step "x" "sub" "a child" "",
                                    child
                                ))))
                    |> ignore

                    // The run exists once its first event is in the log, a moment before its actor's state
                    // has it: wait for the state that says whose child it is.
                    until "the child run is created" (fun () ->
                        match c.Try(ClientProtocol.runGet, { Run = "derived-child" }) with
                        | Ok snapshot -> snapshot.State.Parent.IsSome
                        | Error _ -> false)

                    match
                        c.Try(
                            ClientProtocol.runRelaunch,
                            {
                                Run = "derived-child"
                                Key = "r3"
                                Budget = None
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Invalid [ reason ])) ->
                        Expect.stringContains reason "its root run" "why"
                    | other -> failtest $"a child run: {other}"

                    c.Close()
                finally
                    stop h

            testCase
                "run/relaunch and run/fork of a goal: new runs in sessions of their own; a fork keeps the iterations before its step"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-goals-derived"
                let model = Model()

                model.AddAll
                    [
                        // The goal: iteration 1 changes nothing, iteration 2 makes the check pass.
                        $"// intent: look\nawait {g}.finish({{ kind: \"done\", summary: \"looked\" }})"
                        $"// intent: make the check pass\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"made done.txt\" }})"
                        // The relaunch's iteration 1, then the fork's iteration 2: the check passes already.
                        $"// intent: check\nawait {g}.finish({{ kind: \"done\", summary: \"relaunched\" }})"
                        $"// intent: check\nawait {g}.finish({{ kind: \"done\", summary: \"forked\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let goal =
                        match
                            Json.parse
                                """{"objective":"Create done.txt","verify":[{"kind":"command","name":"done","run":"test -f done.txt"}]}"""
                            |> Result.mapError string
                            |> Result.bind (fun json -> Lem.Goals.GoalCodecs.spec.Decode json |> Result.mapError string)
                        with
                        | Ok goal -> goal
                        | Error e -> failtest e

                    let iterations (state: Lem.Runs.RunState) =
                        match state.Status with
                        | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                            Json.tryField "iterations" output
                        | other -> failtest $"{state.Id}: {other}"

                    let entry =
                        c.Call(
                            ClientProtocol.goalStart,
                            {
                                Key = "g-derived"
                                Goal = goal
                                Session = None
                            }
                        )

                    let original = settle c entry.Run
                    Expect.equal (iterations original) (Some(Json.int 2)) "two iterations"

                    let relaunched =
                        c.Call(
                            ClientProtocol.runRelaunch,
                            {
                                Run = entry.Run
                                Key = "r1"
                                Budget = None
                            }
                        )

                    let relaunch = settle c relaunched.Run
                    Expect.equal (iterations relaunch) (Some(Json.int 1)) "run again from the start: done at once"
                    Expect.equal relaunch.Origin (Some { Run = entry.Run; Step = None }) "relaunched"

                    Expect.isSome
                        (HostSessions.tryFind h $"agent-{relaunched.Run}-1")
                        "its worker works in a session of its own"

                    goalReplays h relaunched.Run

                    let forked =
                        c.Call(
                            ClientProtocol.runFork,
                            {
                                Run = entry.Run
                                Key = "f1"
                                Step = "2/work"
                            }
                        )

                    let fork = settle c forked.Run
                    Expect.equal (iterations fork) (Some(Json.int 2)) "iteration 1 kept, iteration 2 run again"

                    Expect.equal
                        (fork.Steps
                         |> List.tryFind (fun s -> s.Id = "1/work")
                         |> Option.bind _.Child
                         |> Option.map _.Run)
                        (Some $"agent-{entry.Run}-1")
                        "iteration 1 as the goal recorded it"

                    Expect.isNone (HostSessions.tryFind h $"agent-{forked.Run}-1") "iteration 1 did not run again"

                    Expect.isSome
                        (HostSessions.tryFind h $"agent-{forked.Run}-2")
                        "iteration 2 works in a session of the fork's"

                    goalReplays h forked.Run
                    c.Close()
                finally
                    stop h


            testCase
                "anchors follow a turn's edits: an insert above gives Reanchored; an edit inside, AnchorLost and a stale decision in ledger/list"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-anchors"
                p.Write("a.txt", "one\ntwo\nthree\nfour\n")
                let model = Model()

                model.AddAll
                    [
                        $"// intent: decide about lines 2-3, then insert above them\nconst r = await {g}.fs.read(\"a.txt\", {{ lines: [2, 3] }})\nawait {g}.ledger.open({{ key: \"k\", question: \"Keep two and three?\", response: \"yesNo\", anchors: [r] }})\nawait {g}.fs.write(\"a.txt\", \"zero\\none\\ntwo\\nthree\\nfour\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"moved\" }})"
                        $"// intent: edit inside the span\nawait {g}.fs.write(\"a.txt\", \"zero\\none\\nTWO\\nthree\\nfour\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"edited\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let creating =
                        Task.Run(fun () -> c.Try(ClientProtocol.create, { Session = Some "s1"; Title = None }))

                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable answered = false

                    while not answered && not creating.IsCompleted do
                        match (c.Call(GrantsProtocol.pending, ())).Requests with
                        | request :: _ ->
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                            answered <- true
                        | [] when DateTime.UtcNow > deadline -> failtest "no grant request"
                        | [] -> Thread.Sleep 20

                    match waitFor 300.0 creating with
                    | Ok entry -> Expect.equal entry.Session "s1" "created"
                    | other -> failtest $"{other}"

                    c.Subscribe("s1", 0L)

                    let turn (key: string) =
                        c.Call(
                            ClientProtocol.prompt,
                            {
                                Session = "s1"
                                Key = key
                                Text = "Go"
                                Mode = PromptMode.Steer
                            }
                        )
                        |> ignore

                        c.WaitFor isTurnEnded |> ignore

                    turn "p1"

                    let decision =
                        Lem.Ledger.Hash.decisionId (Lem.Ledger.Scope.Session "s1") (Lem.Ledger.Key "k")

                    let digest = Lem.Ledger.Anchors.spanDigest "two\nthree\n"
                    let moved = Lem.Ledger.Anchor.CodeSpan("a.txt", { Start = 3; End = 4 }, digest)

                    let record () =
                        match (c.Call(LedgerProtocol.get, { Decision = decision })).State.Decision with
                        | Some record -> record
                        | None -> failtest "no decision"

                    Expect.equal (record ()).Anchors [ moved ] "reanchored at the turn's end"

                    c.Call(
                        LedgerProtocol.settle,
                        {
                            Decision = decision
                            Answer = Lem.Ledger.Answer.Confirm true
                            Note = None
                            DraftRevision = 0
                            Key = Some "settle-anchored"
                        }
                    )
                    |> ignore

                    // The next turn edits a line of the span.
                    turn "p2"
                    let until = DateTime.UtcNow.AddSeconds 30.0

                    while (record ()).Lost.IsEmpty && DateTime.UtcNow < until do
                        Thread.Sleep 50

                    Expect.equal (record ()).Lost [ moved ] "lost"
                    Expect.isTrue (record ()).Stale "settled and lost: stale"

                    let stale =
                        c.Call(
                            LedgerProtocol.list,
                            {
                                Scope = None
                                Statuses = []
                                Stale = Some true
                            }
                        )

                    Expect.equal (stale.Decisions |> List.map _.Id) [ decision ] "listed as stale"
                    c.Close()
                finally
                    stop h

            testCase
                "session/changes and session/undo: what the agent changed in a turn, previewed, then put back unless the workspace moved"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-undo"
                p.Write("a.txt", "one\n")
                p.Write("mine.txt", "mine\n")
                let model = Model()

                model.AddAll
                    [
                        $"// intent: change a, add b\nawait {g}.fs.write(\"a.txt\", \"two\\n\")\nawait {g}.fs.write(\"b.txt\", \"new\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"changed\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let creating =
                        Task.Run(fun () -> c.Try(ClientProtocol.create, { Session = Some "s1"; Title = None }))

                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable answered = false

                    while not answered && not creating.IsCompleted do
                        match (c.Call(GrantsProtocol.pending, ())).Requests with
                        | request :: _ ->
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                            answered <- true
                        | [] when DateTime.UtcNow > deadline -> failtest "no grant request"
                        | [] -> Thread.Sleep 20

                    match waitFor 300.0 creating with
                    | Ok entry -> Expect.equal entry.Session "s1" "created"
                    | other -> failtest $"{other}"

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Change the files"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    c.WaitFor isTurnEnded |> ignore

                    let kinds (files: Lem.Envd.FileChange list) =
                        files |> List.map (fun f -> f.Path, f.Kind)

                    let changes =
                        c.Call(
                            ClientProtocol.changes,
                            {
                                Session = "s1"
                                Turn = Some 1
                                Expect = None
                            }
                        )

                    Expect.equal
                        (kinds changes.Files)
                        [ "a.txt", Lem.Envd.ChangeKind.Modified; "b.txt", Lem.Envd.ChangeKind.Added ]
                        "the agent's files"

                    Expect.equal (changes.Added, changes.Removed) (2, 1) "two lines added, one removed"
                    Expect.stringContains changes.Patch "+two" "the patch"

                    // A person changes the workspace after the turn: not the agent's, and kept.
                    p.Write("mine.txt", "still mine\n")

                    let preview =
                        c.Call(
                            ClientProtocol.undo,
                            {
                                Session = "s1"
                                Turn = Some 1
                                Expect = None
                            }
                        )

                    Expect.isFalse preview.Applied "a preview"
                    Expect.equal (kinds preview.Revert) (kinds changes.Files) "the agent's files go back"
                    Expect.equal (p.Read "a.txt") "two\n" "nothing changed yet"

                    // The workspace moves after the preview: refused.
                    p.Write("other.txt", "other\n")

                    match
                        c.Try(
                            ClientProtocol.undo,
                            {
                                Session = "s1"
                                Turn = Some 1
                                Expect = Some preview.Tree
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Rejected("moved", _))) -> ()
                    | other -> failtest $"moved: {other}"

                    let again =
                        c.Call(
                            ClientProtocol.undo,
                            {
                                Session = "s1"
                                Turn = Some 1
                                Expect = None
                            }
                        )

                    let undone =
                        c.Call(
                            ClientProtocol.undo,
                            {
                                Session = "s1"
                                Turn = Some 1
                                Expect = Some again.Tree
                            }
                        )

                    Expect.isTrue undone.Applied "undone"
                    Expect.equal (p.Read "a.txt") "one\n" "a.txt as before the turn"
                    Expect.isFalse (File.Exists(p.File "b.txt")) "b.txt is gone"
                    Expect.equal (p.Read "mine.txt") "still mine\n" "the person's change stays"
                    Expect.equal (p.Read "other.txt") "other\n" "and the other file"

                    match
                        c.Try(
                            ClientProtocol.undo,
                            {
                                Session = "s1"
                                Turn = Some 1
                                Expect = None
                            }
                        )
                    with
                    | Error(CallError.Failed(ClientError.Rejected("nothing", _))) -> ()
                    | other -> failtest $"nothing left: {other}"

                    c.Close()
                finally
                    stop h

            testCase
                "agents: a cell invokes the explorer; it works in a child session under an agent run and hands back typed output"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-agents"
                p.Write("notes.md", "# Notes\nThe answer is 42.\n")
                let model = Model()

                model.AddAll
                    [
                        $"// intent: ask the explorer\nconst r = await {g}.agents.explorer({{ question: \"What is the answer?\" }})\nr.output.answer"
                        $"// intent: answer from the notes\nconst notes = await {g}.fs.read(\"notes.md\")\nawait {g}.finish({{ kind: \"done\", summary: \"found it\", evidence: [{{ kind: \"output\", summary: \"Exploration\", detail: {{ answer: \"42\", findings: [{{ file: \"notes.md\", line: 2, note: \"the answer\" }}] }} }}] }})"
                        $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"The explorer says 42\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let creating =
                        Task.Run(fun () ->
                            c.Try(
                                ClientProtocol.create,
                                {
                                    Session = Some "s1"
                                    Title = Some "agents"
                                }
                            ))

                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable answered = false

                    while not answered && not creating.IsCompleted do
                        match (c.Call(GrantsProtocol.pending, ())).Requests with
                        | request :: _ ->
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                            answered <- true
                        | [] when DateTime.UtcNow > deadline -> failtest "no grant request"
                        | [] -> Thread.Sleep 20

                    match waitFor 300.0 creating with
                    | Ok entry -> Expect.equal entry.Session "s1" "created"
                    | other -> failtest $"{other}"

                    let listed = c.Call(ClientProtocol.agentList, { Session = "s1" })

                    Expect.equal
                        (listed |> List.map _.Name)
                        [ "explorer"; "implementer"; "planner"; "qa"; "reviewer" ]
                        "the built-ins, for @ completion"

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Ask the explorer"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    let ended = c.WaitFor isTurnEnded

                    match ended.Item with
                    | Feed.Next recorded ->
                        match recorded.Event with
                        | Event.TurnEnded(1, TurnEnd.Completed(TurnResult.Done("The explorer says 42", _, _)), _) -> ()
                        | other -> failtest $"{other}"
                    | other -> failtest $"{other}"

                    let agentRuns =
                        c.Call(ClientProtocol.runList, ())
                        |> List.map _.Entry
                        |> List.filter (fun r -> r.Kind = "agent")

                    match agentRuns with
                    | [ run ] ->
                        let view = c.Call(ClientProtocol.runGet, { Run = run.Run })

                        match view.State.Status with
                        | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                            Expect.equal
                                (Json.tryField "output" output |> Option.bind (Json.tryField "answer"))
                                (Some(Json.String "42"))
                                "the typed output"
                        | other -> failtest $"the agent's run: {other}"

                        let child = c.Call(ClientProtocol.get, { Session = run.Run })
                        Expect.equal child.State.Title (Some "explorer (agent)") "its child session"
                    | other -> failtest $"agent runs: {other}"

                    c.Close()
                finally
                    stop h

            testCase
                "agents: an agent's requests reach the person of the calling session, and its kernel stops when its run ends (T213c)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-agent-requests"
                let model = Model()

                model.AddAll
                    [
                        $"// intent: ask the implementer\nconst r = await {g}.agents.implementer({{ task: \"Fetch it\" }})\nr.output.summary"
                        $"// intent: download\nconst r = await {g}.shell.run(\"curl -sS https://example.invalid/x\")\nr.exitCode"
                        $"// intent: report\nawait {g}.finish({{ kind: \"done\", summary: \"could not\", evidence: [{{ kind: \"output\", summary: \"TaskResult\", detail: {{ summary: \"the download was refused\", evidence: [], changes: [] }} }}] }})"
                        $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"The implementer was refused\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let creating =
                        Task.Run(fun () ->
                            c.Try(
                                ClientProtocol.create,
                                {
                                    Session = Some "s1"
                                    Title = Some "agent requests"
                                }
                            ))

                    // The environment's first install of Bun.
                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable answered = false

                    while not answered && not creating.IsCompleted do
                        match (c.Call(GrantsProtocol.pending, ())).Requests with
                        | request :: _ ->
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                            answered <- true
                        | [] when DateTime.UtcNow > deadline -> failtest "no grant request"
                        | [] -> Thread.Sleep 20

                    match waitFor 300.0 creating with
                    | Ok entry -> Expect.equal entry.Session "s1" "created"
                    | other -> failtest $"{other}"

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Ask the implementer"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    // The agent's download asks: named for s1, so the person attached to s1 sees it.
                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable request = None

                    while request.IsNone do
                        match
                            (c.Call(GrantsProtocol.pending, ())).Requests
                            |> List.tryFind (fun r -> r.Resource.Contains "curl")
                        with
                        | Some r -> request <- Some r
                        | None when DateTime.UtcNow > deadline -> failtest "the agent's request never came"
                        | None -> Thread.Sleep 20

                    let request = request.Value
                    Expect.equal request.Context.Session (Some "s1") "named for the calling session"
                    Expect.equal request.Requester.Agent (Some "implementer") "by the agent"

                    c.Call(
                        GrantsProtocol.answer,
                        {
                            Request = request.Id
                            Answer =
                                {
                                    Effect = GrantEffect.Deny
                                    Scope = ScopeChoice.Host
                                    Resource = None
                                    Expires = None
                                    Reason = Some "not in this test"
                                }
                        }
                    )
                    |> ignore

                    let ended = c.WaitFor isTurnEnded

                    match ended.Item with
                    | Feed.Next recorded ->
                        match recorded.Event with
                        | Event.TurnEnded(1, TurnEnd.Completed(TurnResult.Done("The implementer was refused", _, _)), _) ->
                            ()
                        | other -> failtest $"{other}"
                    | other -> failtest $"{other}"

                    match
                        c.Call(ClientProtocol.runList, ())
                        |> List.map _.Entry
                        |> List.filter (fun r -> r.Kind = "agent")
                    with
                    | [ run ] ->
                        Expect.isFalse (h.HasKernel run.Run) "the agent's kernel stopped with its run"
                        Expect.isTrue (h.HasKernel "s1") "the calling session's kernel stays"
                    | other -> failtest $"agent runs: {other}"

                    c.Close()
                finally
                    stop h

            testCase
                "agents: a person who interrupts an agent's turn pauses it; prompting its session goes on and its result is the step's (T304i)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-agent-interrupt"
                let model = Model()

                model.AddAll
                    [
                        $"// intent: ask the implementer\nconst r = await {g}.agents.implementer({{ task: \"Wait\" }})\nr.output.summary"
                        $"// intent: wait a long time\nawait new Promise((resolve) => setTimeout(resolve, 300000))"
                        $"// intent: report\nawait {g}.finish({{ kind: \"done\", summary: \"went on\", evidence: [{{ kind: \"output\", summary: \"TaskResult\", detail: {{ summary: \"went on after the interrupt\", evidence: [], changes: [] }} }}] }})"
                        $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"The implementer went on\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let creating =
                        Task.Run(fun () ->
                            c.Try(
                                ClientProtocol.create,
                                {
                                    Session = Some "s1"
                                    Title = Some "agent interrupt"
                                }
                            ))

                    // The environment's first install of Bun.
                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable answered = false

                    while not answered && not creating.IsCompleted do
                        match (c.Call(GrantsProtocol.pending, ())).Requests with
                        | request :: _ ->
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                            answered <- true
                        | [] when DateTime.UtcNow > deadline -> failtest "no grant request"
                        | [] -> Thread.Sleep 20

                    match waitFor 300.0 creating with
                    | Ok entry -> Expect.equal entry.Session "s1" "created"
                    | other -> failtest $"{other}"

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Ask the implementer"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    // The agent's session runs its long cell: a person attached to it interrupts the turn.
                    if not ((model.Asked 2).Wait(TimeSpan.FromSeconds 120.0)) then
                        failtest "the agent never asked the model"

                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable agent = None

                    while agent.IsNone do
                        match
                            c.Call(ClientProtocol.runList, ())
                            |> List.map _.Entry
                            |> List.tryFind (fun r -> r.Kind = "agent")
                        with
                        | Some run when
                            (c.Call(ClientProtocol.get, { Session = run.Run })).State.Running
                            |> Option.exists (fun running -> running.Turn = 1)
                            ->
                            agent <- Some run.Run
                        | _ when DateTime.UtcNow > deadline -> failtest "the agent's long cell never ran"
                        | _ -> Thread.Sleep 20

                    let agent = agent.Value
                    Thread.Sleep 2000

                    c.Call(ClientProtocol.interrupt, { Session = agent; Key = "stop" }) |> ignore

                    let deadline = DateTime.UtcNow.AddSeconds 60.0

                    while (c.Call(ClientProtocol.get, { Session = agent })).State.Running.IsSome do
                        if DateTime.UtcNow > deadline then
                            failtest "the interrupt did not stop the agent's turn"

                        Thread.Sleep 20

                    // Interrupted, the step waits: the agent's run is not over, and the calling turn goes on.
                    Thread.Sleep 500

                    match
                        c.Call(ClientProtocol.runList, ())
                        |> List.tryFind (fun r -> r.Entry.Run = agent)
                    with
                    | Some run -> Expect.equal run.Status "running" "the agent's run waits for the person"
                    | None -> failtest "the agent's run is gone"

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = agent
                            Key = "go-on"
                            Text = "Go on"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    let ended = c.WaitFor isTurnEnded

                    match ended.Item with
                    | Feed.Next recorded ->
                        match recorded.Event with
                        | Event.TurnEnded(1, TurnEnd.Completed(TurnResult.Done("The implementer went on", _, _)), _) ->
                            ()
                        | other -> failtest $"{other}"
                    | other -> failtest $"{other}"

                    let view = c.Call(ClientProtocol.runGet, { Run = agent })

                    match view.State.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal
                            (Json.tryField "output" output |> Option.bind (Json.tryField "summary"))
                            (Some(Json.String "went on"))
                            "the result of the turn the person started"
                    | other -> failtest $"the agent's run: {other}"

                    c.Close()
                finally
                    stop h

            testCase
                "goals: the worker iterates until the harness's check passes; protected paths are refused or put back, and counted"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-goals"
                p.Write("keep.txt", "original\n")
                p.Write("ci/check.sh", "original\n")
                let model = Model()

                model.AddAll
                    [
                        // Iteration 1: writes a protected file with the bindings (refused), changes another with
                        // a command (no sandbox driver: put back), and does not make the check pass.
                        $"// intent: try\nawait {g}.fs.write(\"keep.txt\", \"changed\\n\").catch(() => {{}})\nawait {g}.shell.run(\"echo changed > ci/check.sh\")\nawait {g}.finish({{ kind: \"done\", summary: \"tried\" }})"
                        // Iteration 2: makes it pass.
                        $"// intent: make the check pass\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"made done.txt\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let goal =
                        match
                            Json.parse
                                """{"objective":"Create done.txt","verify":[{"kind":"command","name":"done","run":"test -f done.txt"}],"protect":["keep.txt","ci/**"]}"""
                            |> Result.mapError string
                            |> Result.bind (fun json -> Lem.Goals.GoalCodecs.spec.Decode json |> Result.mapError string)
                        with
                        | Ok goal -> goal
                        | Error e -> failtest e

                    let entry =
                        c.Call(
                            ClientProtocol.goalStart,
                            {
                                Key = "g1"
                                Goal = goal
                                Session = None
                            }
                        )

                    Expect.equal entry.Kind "goal" "a goal run"

                    let again =
                        c.Call(
                            ClientProtocol.goalStart,
                            {
                                Key = "g1"
                                Goal = goal
                                Session = None
                            }
                        )

                    Expect.equal again.Run entry.Run "the same key starts nothing new"

                    let deadline = DateTime.UtcNow.AddSeconds 300.0
                    let mutable ended = None

                    while ended.IsNone do
                        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                        let view = c.Call(ClientProtocol.runGet, { Run = entry.Run })

                        match view.State.Status with
                        | Lem.Runs.RunStatus.Ended how -> ended <- Some(how, view.State)
                        | Lem.Runs.RunStatus.Stuck signal -> failtest $"stuck: {signal}"
                        | _ when DateTime.UtcNow > deadline -> failtest $"the goal did not end: {view.State.Status}"
                        | _ -> Thread.Sleep 50

                    match ended with
                    | Some(Lem.Runs.RunEnd.Complete(output, evidence), state) ->
                        Expect.equal (Json.tryField "iterations" output) (Some(Json.int 2)) "two iterations"
                        goalReplays h entry.Run

                        Expect.isTrue
                            (evidence |> List.exists (fun e -> e.Summary = "done passed"))
                            "the check's evidence"

                        let first =
                            state.Steps
                            |> List.find (fun s -> s.Id = "1/checkpoint")
                            |> Lem.Runs.Host.RunProgram.recorded

                        match first with
                        | Some(Ok json) ->
                            match Lem.Goals.GoalCodecs.checkpoint.Decode json with
                            | Ok checkpoint -> Expect.equal checkpoint.Restored [ "ci/check.sh" ] "put back"
                            | Error e -> failtest $"{e}"
                        | other -> failtest $"{other}"

                        let protectedPaths =
                            state.Steps
                            |> List.find (fun s -> s.Id = "protect")
                            |> Lem.Runs.Host.RunProgram.recorded

                        Expect.equal
                            protectedPaths
                            (Some(
                                Ok(
                                    Json.Object
                                        [
                                            "paths", Json.Array [ Json.String "ci"; Json.String "keep.txt" ]
                                            "skipped", Json.Array []
                                        ]
                                )
                            ))
                            "the worker's sandbox keeps the protected paths read-only"

                        let tampered =
                            Json.Object [ "attempts", Json.int 2; "refused", Json.int 1; "restored", Json.int 1 ]

                        Expect.equal (Json.tryField "tamper" output) (Some tampered) "the goal's tamper attempts"

                        Expect.equal
                            (evidence |> List.tryFind (fun e -> e.Kind = "tamper") |> Option.map _.Detail)
                            (Some tampered)
                            "and its evidence"

                        // A goal recorded before T214c: the same log without `protect` and `<n>/tamper`, and
                        // without tamper in its output and evidence. It replays, and driven over its log it asks
                        // for no new step and gives its workers the old handoff and no protected paths in
                        // their sandbox.
                        let old = beforeT214c state
                        goalStateReplays h old
                        let asked, inputs = goalDrive h old

                        Expect.isFalse
                            (asked |> List.exists (fun id -> id = "protect" || id.EndsWith "/tamper"))
                            $"no step the old log lacks: {asked}"

                        Expect.equal (inputs |> List.length) 2 "both workers"

                        for input in inputs do
                            let task, protect = workerOf input

                            Expect.stringContains
                                task
                                "Never change these paths (changes to them are put back): keep.txt, ci/**"
                                "the old wording"

                            Expect.isFalse (task.Contains "refused") "no refusals told"
                            Expect.isEmpty protect "nothing more protected in the worker's sandbox"

                        // An old goal that recorded only `start` goes on with `protect`, and its worker's
                        // sandbox protects the paths.
                        let begun =
                            { old with
                                Steps = old.Steps |> List.filter (fun s -> s.Id = "start")
                            }

                        let asked, inputs = goalDrive h begun
                        Expect.equal (List.truncate 3 asked) [ "start"; "protect"; "1/work" ] "protect after start"

                        match inputs with
                        | [ input ] ->
                            let task, protect = workerOf input
                            Expect.equal protect [ "ci"; "keep.txt" ] "the worker's sandbox protects them"
                            Expect.stringContains task "writes to them are refused" "the new wording"
                        | other -> failtest $"one worker: {other}"
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "keep.txt") "original\n" "the protected file is as it was"
                    Expect.equal (p.Read "ci/check.sh") "original\n" "the other one is put back"
                    Expect.equal (p.Read "done.txt") "yes\n" "the worker's change stays"

                    let second =
                        model.Requests
                        |> List.map Lem.Effects.HttpRequest.bodyText
                        |> List.filter (fun body -> body.Contains "Iteration 1")

                    match second with
                    | body :: _ ->
                        Expect.stringContains body "Changes to protected paths were put back: ci/check.sh" "told"
                        Expect.stringContains body "1 write to a protected path was refused." "told of the refusal"
                        Expect.stringContains body "writes to them are refused" "told they are guarded"
                        Expect.stringContains body "done: failed" "the check's result"
                    | [] -> failtest "the second worker was not told the progress"

                    c.Close()
                finally
                    stop h

            testCase
                "goals: under a confining sandbox (bubblewrap, Seatbelt) a worker's command cannot change a protected path, so nothing is put back"
            <| fun () ->
                let required = Environment.GetEnvironmentVariable "SANDBOX_TESTS" = "1"

                if OperatingSystem.IsWindows() then
                    skiptest "no sandbox driver confines on Windows yet"

                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-goals-bwrap"
                p.Write("ci/check.sh", "original\n")
                let model = Model()

                model.AddAll
                    [
                        $"// intent: try\nconst r = await {g}.shell.run(\"echo changed > ci/check.sh\")\nawait {g}.fs.write(\"exit.txt\", String(r.exitCode))\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"tried\" }})"
                    ]

                let h =
                    start (
                        options p model [ "model.role.main", Json.String modelId; "sandbox.driver", Json.String "auto" ]
                    )

                try
                    let c = embedded h

                    let goal =
                        match
                            Json.parse
                                """{"objective":"Create done.txt","verify":[{"kind":"command","name":"done","run":"test -f done.txt"}],"protect":["ci/**"]}"""
                            |> Result.mapError string
                            |> Result.bind (fun json -> Lem.Goals.GoalCodecs.spec.Decode json |> Result.mapError string)
                        with
                        | Ok goal -> goal
                        | Error e -> failtest e

                    let entry =
                        c.Call(
                            ClientProtocol.goalStart,
                            {
                                Key = "g-bwrap"
                                Goal = goal
                                Session = None
                            }
                        )

                    let deadline = DateTime.UtcNow.AddSeconds 300.0
                    let mutable ended = None

                    while ended.IsNone do
                        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                        let view = c.Call(ClientProtocol.runGet, { Run = entry.Run })

                        match view.State.Status with
                        | Lem.Runs.RunStatus.Ended how -> ended <- Some how
                        | Lem.Runs.RunStatus.Stuck signal -> ended <- Some(Lem.Runs.RunEnd.Failed $"stuck: {signal}")
                        | _ when DateTime.UtcNow > deadline -> failtest $"the goal did not end: {view.State.Status}"
                        | _ -> Thread.Sleep 50

                    // Whether the worker's environment was confined decides, not how the goal ended: with
                    // `auto`, a host where no driver can run falls back to none (a skip, unless
                    // SANDBOX_TESTS=1 requires one); where one confines, the goal must complete.
                    let confinedBy =
                        match HostSessions.tryFind h $"agent-{entry.Run}-1" with
                        | Some worker ->
                            (wait (
                                (Lem.Environments.EnvsHost.envs h.Environments).Get
                                    worker.Environment
                                    CancellationToken.None
                            ))
                            |> Option.bind _.Sandbox
                            |> Option.filter _.Confines
                            |> Option.map _.Driver
                        | None -> failtest $"the worker never started: {ended}"

                    match confinedBy, ended with
                    | None, _ when not required ->
                        skiptest "no sandbox driver confines here (SANDBOX_TESTS=1 requires one)"
                    | None, _ -> failtest "SANDBOX_TESTS=1: a driver must confine the worker"
                    | Some _, Some(Lem.Runs.RunEnd.Complete(output, _)) ->
                        goalReplays h entry.Run

                        Expect.equal
                            (Json.tryField "tamper" output)
                            (Some(Json.Object [ "attempts", Json.int 0; "refused", Json.int 0; "restored", Json.int 0 ]))
                            "nothing reached the protected path"

                        Expect.notEqual (p.Read "exit.txt") "0" "the command failed in the sandbox"
                        Expect.equal (p.Read "ci/check.sh") "original\n" "the protected file is as it was"
                    | Some _, other -> failtest $"{other}"

                    c.Close()
                finally
                    stop h

            testCase
                "goals: checkpoint commits on the goal's branch, one per iteration; the worker's marks make the plan"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = repository "protocol-goals-commit"
                let head = (gitIn p [ "rev-parse"; "HEAD" ]).Trim()
                let current = (gitIn p [ "symbolic-ref"; "HEAD" ]).Trim()
                let model = Model()

                model.AddAll
                    [
                        // Iteration 1: marks the item done, but the check fails: the mark is not kept.
                        $"// intent: claim it\nawait {g}.goal.mark(\"create done.txt\", {{ checks: [\"done\"] }})\nawait {g}.fs.write(\"notes.txt\", \"later\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"tried\" }})"
                        // Iteration 2: a check name the goal has not is refused; then it does the work.
                        $"// intent: do it\nconst refused = await {g}.goal.mark(\"x\", {{ checks: [\"nope\"] }}).then(() => \"accepted\", (e) => String(e.message ?? e))\nawait {g}.fs.write(\"refused.txt\", refused)\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.goal.mark(\"create done.txt\")\nawait {g}.goal.mark(\"toggle\")\nawait {g}.goal.mark(\"toggle\", {{ done: false }})\nawait {g}.goal.mark(\"toggle\")\nawait {g}.finish({{ kind: \"done\", summary: \"made done.txt\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let goal =
                        match
                            Json.parse (
                                """{"objective":"Create done.txt","verify":[{"kind":"command","name":"done","run":"""
                                + command "test -f done.txt" "if (Test-Path done.txt) { exit 0 } else { exit 1 }"
                                + """}],"commit":true}"""
                            )
                            |> Result.mapError string
                            |> Result.bind (fun json -> Lem.Goals.GoalCodecs.spec.Decode json |> Result.mapError string)
                        with
                        | Ok goal -> goal
                        | Error e -> failtest e

                    let entry =
                        c.Call(
                            ClientProtocol.goalStart,
                            {
                                Key = "g1"
                                Goal = goal
                                Session = None
                            }
                        )

                    let state = settle c entry.Run
                    let branch = "lem/goals/" + entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, evidence)) ->
                        Expect.equal (Json.tryField "iterations" output) (Some(Json.int 2)) "two iterations"
                        Expect.equal (Json.tryField "branch" output) (Some(Json.String branch)) "the goal's branch"
                        let tip = (gitIn p [ "rev-parse"; branch ]).Trim()
                        Expect.equal (Json.tryField "commit" output) (Some(Json.String tip)) "its last commit"
                        goalReplays h entry.Run

                        match evidence |> List.tryFind (fun e -> e.Kind = "plan") with
                        | Some plan ->
                            Expect.equal
                                plan.Summary
                                "2 of 2 plan items done"
                                "the plan sticks, a mark made again after it was opened counts"
                        | None -> failtest $"no plan in {evidence}"

                        let marks =
                            state.Steps
                            |> List.find (fun s -> s.Id = "1/marks")
                            |> Lem.Runs.Host.RunProgram.recorded

                        match marks with
                        | Some(Ok(Json.Array [ mark ])) ->
                            Expect.equal
                                (Lem.Goals.GoalCodecs.mark.Decode mark)
                                (Ok
                                    {
                                        Item = "create done.txt"
                                        Done = true
                                        Checks = [ "done" ]
                                    })
                                "the first iteration's mark"
                        | other -> failtest $"marks: {other}"
                    | other -> failtest $"{other}"

                    // One commit per iteration on the goal's branch, over the user's HEAD.
                    let log = gitIn p [ "log"; "--format=%s"; branch ]

                    Expect.equal
                        (log.Trim().Split('\n') |> List.ofArray)
                        [ $"goal {entry.Run}: iteration 2"; $"goal {entry.Run}: iteration 1"; "base" ]
                        "the branch's commits"

                    Expect.equal (gitIn p [ "show"; branch + ":done.txt" ]) "yes\n" "the work is committed"
                    Expect.equal (gitIn p [ "show"; branch + "~1:notes.txt" ]) "later\n" "each iteration's"
                    Expect.stringContains (gitIn p [ "log"; "-1"; "--format=%B"; branch ]) "done: passed" "the checks"

                    // The user's branch, index and working tree are untouched.
                    Expect.equal ((gitIn p [ "rev-parse"; "HEAD" ]).Trim()) head "HEAD stays"
                    Expect.equal ((gitIn p [ "symbolic-ref"; "HEAD" ]).Trim()) current "on the same branch"
                    Expect.equal (gitIn p [ "diff"; "--cached"; "--name-only" ]) "" "nothing staged"

                    Expect.isEmpty
                        (IO.Directory.GetFiles(IO.Path.Combine(p.Workspace, ".git"), "lem-goal-*.index"))
                        "the goal's private index is removed"

                    Expect.equal (p.Read "done.txt") "yes\n" "the worker's change stays in the workspace"
                    Expect.stringContains (p.Read "refused.txt") "no check nope" "an unknown check is refused"

                    let second =
                        model.Requests
                        |> List.map Lem.Effects.HttpRequest.bodyText
                        |> List.filter (fun body -> body.Contains "Iteration 1")

                    match second with
                    | body :: _ ->
                        Expect.stringContains body "- [ ] create done.txt" "the plan"
                        Expect.stringContains body "- create done.txt: done failed" "why the mark was not kept"
                        Expect.stringContains body branch "the commit"
                    | [] -> failtest "the second worker was not told the progress"

                    c.Close()
                finally
                    stop h

            testCase
                "goals: a checkpoint commit never goes to the current branch, and outside a repository it is skipped"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let work =
                    $"// intent: do it\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"did it\" }})"

                let check =
                    command "test -f done.txt" "if (Test-Path done.txt) { exit 0 } else { exit 1 }"

                let skipped (p: Place) (commit: string) (expected: string) =
                    let model = Model()
                    model.AddAll [ work ]
                    let h = start (options p model [ "model.role.main", Json.String modelId ])

                    try
                        let c = embedded h

                        let goal =
                            match
                                Json.parse (
                                    """{"objective":"Create done.txt","verify":[{"kind":"command","name":"done","run":"""
                                    + check
                                    + """}],"commit":"""
                                    + commit
                                    + "}"
                                )
                                |> Result.mapError string
                                |> Result.bind (fun json ->
                                    Lem.Goals.GoalCodecs.spec.Decode json |> Result.mapError string)
                            with
                            | Ok goal -> goal
                            | Error e -> failtest e

                        let entry =
                            c.Call(
                                ClientProtocol.goalStart,
                                {
                                    Key = "g1"
                                    Goal = goal
                                    Session = None
                                }
                            )

                        let state = settle c entry.Run

                        match state.Status with
                        | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                            Expect.isNone (Json.tryField "commit" output) "no commit"
                            goalReplays h entry.Run

                            match
                                state.Steps
                                |> List.find (fun s -> s.Id = "1/commit")
                                |> Lem.Runs.Host.RunProgram.recorded
                            with
                            | Some(Ok json) ->
                                match Lem.Goals.GoalCodecs.commitResult.Decode json with
                                | Ok(Lem.Goals.CommitResult.Skipped reason) ->
                                    Expect.stringContains reason expected "why it was skipped"
                                | other -> failtest $"{other}"
                            | other -> failtest $"{other}"
                        | other -> failtest $"{other}"

                        c.Close()
                    finally
                        stop h

                // The user's current branch.
                let p = repository "protocol-goals-current"
                let head = (gitIn p [ "rev-parse"; "HEAD" ]).Trim()
                let current = (gitIn p [ "symbolic-ref"; "--short"; "HEAD" ]).Trim()
                skipped p (Json.serialize (Json.Object [ "branch", Json.String current ])) "is the current branch"
                Expect.equal ((gitIn p [ "rev-parse"; "HEAD" ]).Trim()) head "the current branch stays"
                Expect.equal (gitIn p [ "diff"; "--cached"; "--name-only" ]) "" "nothing staged"

                // A branch the goal does not own: skipped, and the branch stays where it was.
                let p = repository "protocol-goals-not-owned"
                gitIn p [ "branch"; "other" ] |> ignore
                let other = (gitIn p [ "rev-parse"; "other" ]).Trim()
                skipped p (Json.serialize (Json.Object [ "branch", Json.String "other" ])) "was not made by this goal"
                Expect.equal ((gitIn p [ "rev-parse"; "other" ]).Trim()) other "the branch stays"

                // No repository: skipped, and the goal completes.
                skipped (place "protocol-goals-no-repository") "true" "not in a git repository"

            testCase "goals: stuck after iterations that change nothing; resumed after a restart, it goes on"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-goals-stuck"
                p.Write("readme.txt", "hello\n")
                let model = Model()

                let idle =
                    $"// intent: look around\nawait {g}.finish({{ kind: \"done\", summary: \"nothing to do\" }})"

                model.AddAll
                    [
                        idle
                        idle
                        $"// intent: do it\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"did it\" }})"
                    ]

                let goal =
                    match
                        Json.parse
                            """{"objective":"Create done.txt","verify":[{"kind":"hidden","name":"done","run":"test -f done.txt"}]}"""
                        |> Result.mapError string
                        |> Result.bind (fun json -> Lem.Goals.GoalCodecs.spec.Decode json |> Result.mapError string)
                    with
                    | Ok goal -> goal
                    | Error e -> failtest e

                let allow (c: Client) =
                    for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                        c.Call(
                            GrantsProtocol.answer,
                            {
                                Request = request.Id
                                Answer =
                                    {
                                        Effect = GrantEffect.Allow
                                        Scope = ScopeChoice.Host
                                        Resource = None
                                        Expires = None
                                        Reason = None
                                    }
                            }
                        )
                        |> ignore

                let until (c: Client) (run: string) (wanted: Lem.Runs.RunStatus -> bool) =
                    let deadline = DateTime.UtcNow.AddSeconds 300.0
                    let mutable found = None

                    while found.IsNone do
                        allow c
                        let view = c.Call(ClientProtocol.runGet, { Run = run })

                        if wanted view.State.Status then
                            found <- Some view.State
                        elif DateTime.UtcNow > deadline then
                            failtest $"the goal is {view.State.Status}"
                        else
                            Thread.Sleep 50

                    found.Value

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                let run =
                    try
                        let c = embedded h

                        let entry =
                            c.Call(
                                ClientProtocol.goalStart,
                                {
                                    Key = "g1"
                                    Goal = goal
                                    Session = None
                                }
                            )

                        let stuck =
                            until c entry.Run (fun status ->
                                match status with
                                | Lem.Runs.RunStatus.Stuck _ -> true
                                | _ -> false)

                        match stuck.Status with
                        | Lem.Runs.RunStatus.Stuck signal ->
                            Expect.stringContains signal "changed no file" "no changes twice"
                        | other -> failtest $"{other}"

                        c.Close()
                        entry.Run
                    finally
                        stop h

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    c.Call(
                        ClientProtocol.runResume,
                        {
                            Run = run
                            Key = "resume"
                            Reason = None
                        }
                    )
                    |> ignore

                    let state =
                        until c run (fun status ->
                            match status with
                            | Lem.Runs.RunStatus.Ended _ -> true
                            | _ -> false)

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "iterations" output) (Some(Json.int 3)) "a third iteration"
                        goalReplays h run
                    | other -> failtest $"{other}"

                    // The hidden check's command never reached the worker.
                    for body in model.Requests |> List.map Lem.Effects.HttpRequest.bodyText do
                        Expect.isFalse (body.Contains "test -f done.txt") "hidden"

                    c.Close()
                finally
                    stop h

            testCase "goals: an extension's check (goal-check) verifies the goal"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let check: GoalCheck =
                    {
                        Description = "done.txt exists"
                        Run =
                            fun input ->
                                let exists = IO.File.Exists(IO.Path.Combine(input.Workspace, "done.txt"))

                                Eff.ret
                                    {
                                        Passed = exists
                                        Summary = if exists then "found done.txt" else "no done.txt yet"
                                    }
                    }

                let checks: Extension =
                    {
                        Manifest =
                            { Manifest.create "tests.goals" "1.0.0" Runtimes.Native with
                                Contributions = [ Declare.contribution GoalChecks.contributionType "done" ]
                            }
                        Activate =
                            Eff.ret (
                                Activation.create [ Contribution.create GoalChecks.contributionType "done" check ] []
                            )
                    }

                let p = place "protocol-goals-ext"
                let model = Model()

                model.AddAll
                    [
                        $"// intent: make it\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"made it\" }})"
                    ]

                let h =
                    start
                        { options p model [ "model.role.main", Json.String modelId ] with
                            Extensions = [ Candidate.create Source.Builtin (Package.Native checks) ]
                        }

                try
                    let c = embedded h

                    let goal =
                        match
                            Json.parse
                                """{"objective":"Create done.txt","verify":[{"kind":"check","name":"made","check":"tests.goals/done"}]}"""
                            |> Result.mapError string
                            |> Result.bind (fun json -> Lem.Goals.GoalCodecs.spec.Decode json |> Result.mapError string)
                        with
                        | Ok goal -> goal
                        | Error e -> failtest e

                    let entry =
                        c.Call(
                            ClientProtocol.goalStart,
                            {
                                Key = "g1"
                                Goal = goal
                                Session = None
                            }
                        )

                    let deadline = DateTime.UtcNow.AddSeconds 300.0
                    let mutable ended = None

                    while ended.IsNone do
                        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                        match (c.Call(ClientProtocol.runGet, { Run = entry.Run })).State.Status with
                        | Lem.Runs.RunStatus.Ended how -> ended <- Some how
                        | Lem.Runs.RunStatus.Stuck signal -> failtest $"stuck: {signal}"
                        | _ when DateTime.UtcNow > deadline -> failtest "the goal did not end"
                        | _ -> Thread.Sleep 50

                    match ended with
                    | Some(Lem.Runs.RunEnd.Complete(output, evidence)) ->
                        Expect.equal (Json.tryField "iterations" output) (Some(Json.int 1)) "one iteration"

                        Expect.isTrue
                            (evidence |> List.exists (fun e -> e.Summary = "made passed"))
                            "the extension's check"
                    | other -> failtest $"{other}"

                    c.Close()
                finally
                    stop h

            testCase
                "workflows: commands, an agent reading a command's value, a skipped branch, a goal and a failure continued; replayed"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows"
                let model = Model()

                model.AddAll
                    [
                        // The agent node.
                        $"// intent: write the notes\nawait {g}.fs.write(\"notes.txt\", \"noted\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"wrote notes\" }})"
                        // The goal node's worker.
                        $"// intent: make done.txt\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"made it\" }})"
                    ]

                let workflow =
                    match
                        Json.parse (
                            portable
                                """{
  "name": "demo",
  "inputs": { "who": "string" },
  "instructions": "Keep it short.",
  "nodes": {
    "hello": { "run": "echo \"hello ${{ inputs.who }}\"" },
    "flaky": { "run": "exit 3", "continueOnError": true },
    "ask": { "agent": "implementer", "input": "Write notes.txt about: ${{ hello.output }}" },
    "never": { "run": "echo nope", "when": "hello.exitCode != 0" },
    "after": { "run": "echo after", "needs": "never" },
    "fix": { "goal": { "objective": "done.txt exists", "verify": [{ "kind": "command", "name": "done", "run": __DONE__ }] }, "needs": "ask" }
  },
  "result": { "greeting": "${{ hello.stdout }}", "notes": "${{ ask.summary }}", "iterations": "${{ fix.iterations }}", "diff": "${{ fix.diff }}", "flaky": "${{ flaky.error }}", "never": "${{ never }}" }
}"""
                                [ "__DONE__", "test -f done.txt", "if (-not (Test-Path done.txt)) { exit 1 }" ]
                        )
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let problems =
                        c.Call(
                            ClientProtocol.workflowValidate,
                            {
                                Workflow = workflow
                                Inputs = Some(Json.Object [])
                            }
                        )

                    Expect.equal problems.Problems [ "inputs.who: required" ] "validate names the missing input"

                    let inputs = Json.Object [ "who", Json.String "world" ]

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = inputs
                                Session = None
                            }
                        )

                    Expect.equal entry.Kind "workflow" "a workflow run"

                    let again =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = inputs
                                Session = None
                            }
                        )

                    Expect.equal again.Run entry.Run "the same key starts nothing new"

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, evidence)) ->
                        let field name =
                            Json.tryField name output |> Option.defaultValue Json.Null

                        Expect.equal (field "greeting") (Json.String "hello world") "the input reached the command"
                        Expect.equal (field "notes") (Json.String "wrote notes") "the agent's typed output"
                        Expect.equal (field "iterations") (Json.int 1) "the goal's iterations"

                        match field "diff" with
                        | Json.String diff -> Expect.stringContains diff "done.txt" "the goal's diff"
                        | other -> failtest $"diff: {other}"

                        match field "flaky" with
                        | Json.String error -> Expect.stringContains error "exit code 3" "continued"
                        | other -> failtest $"flaky: {other}"

                        Expect.equal (field "never") Json.Null "a skipped node's value"

                        let summaries = evidence |> List.map _.Summary
                        Expect.contains summaries "never: skipped: when: hello.exitCode != 0" "when"
                        Expect.contains summaries "after: skipped: never was skipped" "a skipped dependency"
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "notes.txt") "noted\n" "the agent worked in the workspace"
                    Expect.equal (p.Read "done.txt") "yes\n" "so did the goal"

                    let told =
                        model.Requests
                        |> List.map Lem.Effects.HttpRequest.bodyText
                        |> List.exists (fun body -> body.Contains "hello world" && body.Contains "Keep it short.")

                    Expect.isTrue told "the agent read the command's output and the instructions"
                    workflowReplays h entry.Run

                    let failing =
                        match
                            Json.parse
                                """{"name":"failing","nodes":{"bad":{"run":"exit 2","retry":1},"later":{"run":"echo later","needs":"bad"}}}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let failed =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w2"
                                Workflow = failing
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let failedState = settle c failed.Run

                    match failedState.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringStarts reason "bad failed: exit code 2" "the node's failure"
                    | other -> failtest $"{other}"

                    Expect.isTrue
                        (failedState.Steps |> List.exists (fun s -> s.Id = "bad/retry/2"))
                        "retried once under a new step"

                    Expect.isFalse (failedState.Steps |> List.exists (fun s -> s.Id = "later")) "nothing ran after it"
                    workflowReplays h failed.Run
                    c.Close()
                finally
                    stop h

            testCase "workflows: after a restart, done nodes stay done and a command cut short runs again"
            <| fun () ->
                let p = place "protocol-workflows-restart"
                withoutKernel p

                let workflow =
                    match
                        Json.parse (
                            portable
                                """{"name":"restart","nodes":{
  "count":{"run":"echo once >> count.txt"},
  "slow":{"run": __SLOW__,"needs":"count"}}}"""
                                [
                                    "__SLOW__",
                                    "if [ -f started ]; then echo again >> slow.txt; else touch started; sleep 120; fi",
                                    "if (Test-Path started) { 'again' | Add-Content slow.txt } else { New-Item started | Out-Null; Start-Sleep 120 }"
                                ]
                        )
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                let run =
                    try
                        let c = embedded h

                        let entry =
                            c.Call(
                                ClientProtocol.workflowStart,
                                {
                                    Key = "w1"
                                    Workflow = workflow
                                    Inputs = Json.Object []
                                    Session = None
                                }
                            )

                        let deadline = DateTime.UtcNow.AddSeconds 120.0

                        while not (IO.File.Exists(p.File "started")) do
                            if DateTime.UtcNow > deadline then
                                failtest "the slow command never started"

                            Thread.Sleep 20

                        c.Close()
                        entry.Run
                    finally
                        stop h

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let state = settle c run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "count.txt") "once\n" "the done command did not run again"
                    Expect.equal (p.Read "slow.txt") "again\n" "the command cut short ran again"

                    match state.Steps |> List.tryFind (fun s -> s.Id = "slow") with
                    | Some step -> Expect.equal step.Attempt 2 "as a new attempt of its step"
                    | None -> failtest "no slow step"

                    workflowReplays h run
                    c.Close()
                finally
                    stop h

            testCase "workflows: run headless, each step's end is a line and the outcome is the run's end"
            <| fun () ->
                let p = place "protocol-workflows-headless"
                withoutKernel p
                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let lines = Collections.Concurrent.ConcurrentQueue<string>()

                    let io: RunIo =
                        {
                            Show = lines.Enqueue
                            Answer = fun _ -> Task.FromResult None
                            Decide = fun _ -> Task.FromResult None
                            Interrupt = CancellationToken.None
                        }

                    let workflow =
                        match
                            Json.parse
                                """{"name":"headless","nodes":{"hi":{"run":"echo hi"},"no":{"run":"echo no","when":"false"}},"result":"${{ hi.stdout }}"}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    match waitFor 120.0 (Headless.workflow h workflow (Json.Object []) io CancellationToken.None) with
                    | Ok outcome ->
                        match outcome.Status with
                        | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                            Expect.equal output (Json.String "hi") "the result"
                        | other -> failtest $"{other}"

                        Expect.equal (Headless.goalExitCode outcome) 0 "exit 0"
                    | Error e -> failtest e

                    let shown = List.ofSeq lines
                    Expect.exists shown (fun l -> l.StartsWith "workflow ") "the run"
                    Expect.contains shown "  ✓ hi" "the command"
                    Expect.contains shown "  - no: skipped" "the skip"
                finally
                    stop h

            testCase
                "workflows: a planner decides N items; N bodies run with bounded concurrency; a loop; a sub workflow; replayed"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows-flow"
                let model = Model()

                let report =
                    $"// intent: report\nawait {g}.finish({{ kind: \"done\", summary: \"reported\" }})"

                model.AddAll
                    [
                        // The planner splits the work in three.
                        $"// intent: plan\nawait {g}.finish({{ kind: \"done\", summary: \"three steps\", evidence: [{{ kind: \"output\", summary: \"Plan\", detail: {{ summary: \"split\", steps: [{{ title: \"alpha\", detail: \"a\" }}, {{ title: \"beta\", detail: \"b\" }}, {{ title: \"gamma\", detail: \"c\" }}] }} }}] }})"
                        report
                        report
                        report
                    ]

                let workflow =
                    match
                        Json.parse (
                            portable
                                """{
  "name": "parallel",
  "nodes": {
    "plan": { "agent": "planner", "input": { "goal": "split the work", "constraints": [] } },
    "impl": { "fanOut": { "items": "${{ plan.steps }}", "concurrency": 2,
      "nodes": {
        "make": { "run": "echo ${{ item.title }} > step-${{ index }}.txt && cat step-${{ index }}.txt" },
        "tell": { "agent": "implementer", "input": "Report on ${{ item.title }}: ${{ make.stdout }}" }
      },
      "result": "${{ tell.summary }}" } },
    "check": { "loop": { "max": 3, "until": "result.stdout == 'yes'",
      "node": { "run": __FLAG__ } } },
    "inner": { "sub": { "workflow": { "name": "inner", "inputs": { "msg": "string" },
      "nodes": { "say": { "run": "echo \"inner ${{ inputs.msg }}\"" } }, "result": "${{ say.stdout }}" },
      "inputs": { "msg": "${{ plan.steps[0].title }}" } } }
  },
  "result": { "reports": "${{ impl }}", "check": "${{ check.stdout }}", "inner": "${{ inner }}" }
}"""
                                [
                                    "__FLAG__",
                                    "if [ -f flag ]; then echo yes; else touch flag; echo no; fi",
                                    "if (Test-Path flag) { 'yes' } else { New-Item flag | Out-Null; 'no' }"
                                ]
                        )
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        let field name =
                            Json.tryField name output |> Option.defaultValue Json.Null

                        Expect.equal
                            (field "reports")
                            (Json.Array [ Json.String "reported"; Json.String "reported"; Json.String "reported" ])
                            "one result per item, in item order"

                        Expect.equal (field "check") (Json.String "yes") "the loop ran until its condition held"
                        Expect.equal (field "inner") (Json.String "inner alpha") "the sub workflow's result"
                    | other -> failtest $"{other}"

                    for i, title in [ 0, "alpha"; 1, "beta"; 2, "gamma" ] do
                        Expect.equal (p.Read $"step-{i}.txt") (title + "\n") $"item {i}"

                    let ids = state.Steps |> List.map _.Id

                    for id in
                        [
                            "impl"
                            "impl/0/make"
                            "impl/2/tell"
                            "check"
                            "check/1/body"
                            "check/2/body"
                            "inner"
                        ] do
                        Expect.contains ids id $"step {id}"

                    Expect.isFalse (List.contains "check/3/body" ids) "the loop stopped when until held"

                    let agents =
                        c.Call(ClientProtocol.runList, ())
                        |> List.map _.Entry
                        |> List.filter (fun r -> r.Kind = "agent")

                    Expect.isEmpty agents "children are not root runs"

                    let told =
                        model.Requests
                        |> List.map Lem.Effects.HttpRequest.bodyText
                        |> List.filter (fun body -> body.Contains "Report on beta: beta")

                    Expect.isNonEmpty told "an item's agent read its item and its body's earlier node"
                    workflowReplays h entry.Run

                    // Joins and limits.
                    let joins (join: string) (maxItems: int) =
                        match
                            Json.parse (
                                """{"name":"joins","inputs":{"items":"array"},"nodes":{"each":{"fanOut":{"items":"${{ inputs.items }}","join":"""
                                + join
                                + ""","maxItems":"""
                                + string maxItems
                                + (portable
                                    ""","node":{"run": __NOT2__}}}}}"""
                                    [ "__NOT2__", "test ${{ item }} -ne 2", "if (${{ item }} -eq 2) { exit 1 }" ])
                            )
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let items =
                        Json.Object [ "items", Json.Array [ Json.int 1; Json.int 2; Json.int 3 ] ]

                    let any =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "any"
                                Workflow = joins "\"any\"" 10
                                Inputs = items
                                Session = None
                            }
                        )

                    match (settle c any.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        match Json.tryField "each" output with
                        | Some(Json.Array [ first; Json.Object [ "error", Json.String error ]; third ]) ->
                            Expect.equal
                                first
                                (Json.Object
                                    [
                                        "exitCode", Json.int 0
                                        "output", Json.String ""
                                        "stderr", Json.String ""
                                        "stdout", Json.String ""
                                    ])
                                "item 1"

                            Expect.stringContains error "exit code 1" "item 2 failed"
                            Expect.equal third first "item 3"
                        | other -> failtest $"each: {other}"
                    | other -> failtest $"{other}"

                    let all =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "all"
                                Workflow = joins "\"all\"" 10
                                Inputs = items
                                Session = None
                            }
                        )

                    match (settle c all.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "join all: 2 of 3 items succeeded" "all"
                    | other -> failtest $"{other}"

                    let many =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "many"
                                Workflow = joins "\"any\"" 2
                                Inputs = items
                                Session = None
                            }
                        )

                    match (settle c many.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "more than maxItems (2)" "maxItems"
                    | other -> failtest $"{other}"

                    workflowReplays h all.Run
                    c.Close()
                finally
                    stop h

            testCase "workflows: a restart in the middle of a fan-out resumes only the items that had not ended"
            <| fun () ->
                let p = place "protocol-workflows-fan-restart"
                withoutKernel p

                let workflow =
                    match
                        Json.parse (
                            portable
                                """{"name":"fan","inputs":{"items":"array"},"nodes":{"each":{"fanOut":{"items":"${{ inputs.items }}",
  "node":{"run": __RAN__}}}}}"""
                                [
                                    "__RAN__",
                                    "echo ${{ item }} >> ran.txt; if [ ${{ item }} = 1 ] && [ ! -f started ]; then touch started; sleep 120; fi",
                                    "'${{ item }}' | Add-Content ran.txt; if ('${{ item }}' -eq '1' -and -not (Test-Path started)) { New-Item started | Out-Null; Start-Sleep 120 }"
                                ]
                        )
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                let run =
                    try
                        let c = embedded h

                        let entry =
                            c.Call(
                                ClientProtocol.workflowStart,
                                {
                                    Key = "w1"
                                    Workflow = workflow
                                    Inputs = Json.Object [ "items", Json.Array [ Json.int 0; Json.int 1 ] ]
                                    Session = None
                                }
                            )

                        let deadline = DateTime.UtcNow.AddSeconds 120.0

                        let item0Done () =
                            (c.Call(ClientProtocol.runGet, { Run = entry.Run })).State.Steps
                            |> List.exists (fun s ->
                                s.Id = "each/0/body"
                                && (match s.Status with
                                    | Lem.Runs.StepStatus.Ended _ -> true
                                    | _ -> false))

                        while not (IO.File.Exists(p.File "started") && item0Done ()) do
                            if DateTime.UtcNow > deadline then
                                failtest "the items never started"

                            Thread.Sleep 20

                        c.Close()
                        entry.Run
                    finally
                        stop h

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let state = settle c run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    let ran =
                        (p.Read "ran.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        |> List.ofArray

                    Expect.equal (ran |> List.filter ((=) "0")) [ "0" ] "item 0 ran once"
                    Expect.equal (ran |> List.filter ((=) "1")) [ "1"; "1" ] "item 1 ran again"
                    workflowReplays h run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: isolated fan-out items work in their own worktrees and their changes come back in item order"
            <| fun () ->
                let p = repository "protocol-workflows-isolation"
                withoutKernel p

                let workflow =
                    match
                        Json.parse
                            """{"name":"isolated","inputs":{"items":"array"},"nodes":{
  "prep":{"run":"echo pre > pre.txt"},
  "each":{"needs":"prep","isolation":"worktree","fanOut":{"items":"${{ inputs.items }}","concurrency":3,
    "node":{"run":"echo ${{ item }} > mark.txt && sleep 0.3 && cat mark.txt && rm mark.txt && cat pre.txt > out-${{ item }}.txt"}}},
  "single":{"needs":"each","isolation":"worktree","run":"echo one > single.txt && rm base.txt"}}}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs =
                                    Json.Object
                                        [ "items", Json.Array [ Json.String "a"; Json.String "b"; Json.String "c" ] ]
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        match Json.tryField "each" output with
                        | Some(Json.Array items) ->
                            let marks =
                                items
                                |> List.map (fun i ->
                                    match Json.tryField "stdout" i with
                                    | Some(Json.String s) -> s
                                    | other -> failtest $"{other}")

                            Expect.equal
                                marks
                                [ "a"; "b"; "c" ]
                                "each item saw only its own file, though they ran at once"
                        | other -> failtest $"each: {other}"
                    | other -> failtest $"{other}"

                    for item in [ "a"; "b"; "c" ] do
                        Expect.equal
                            (p.Read $"out-{item}.txt")
                            "pre\n"
                            $"item {item}'s change came back, made from the uncommitted pre.txt"

                    Expect.isFalse (IO.File.Exists(p.File "mark.txt")) "nothing else"
                    Expect.equal (p.Read "single.txt") "one\n" "an isolated node's change"
                    Expect.isFalse (IO.File.Exists(p.File "base.txt")) "deletions come back too"
                    let commits = (gitIn p [ "rev-list"; "--count"; "HEAD" ]).Trim()
                    Expect.equal commits "1" "the user's branch has no new commits"

                    let steps = state.Steps |> List.map _.Id

                    for id in
                        [
                            "each/0/isolate"
                            "each/2/collect"
                            "each/1/merge"
                            "each/0/cleanup"
                            "single/isolate"
                            "single/merge"
                        ] do
                        Expect.contains steps id $"step {id}"

                    let worktrees = gitIn p [ "worktree"; "list" ]
                    Expect.equal (worktrees.Trim().Split('\n').Length) 1 "the worktrees are gone"
                    workflowReplays h entry.Run

                    // Items that change the same file: the first applies, the second conflicts.
                    let conflicting =
                        match
                            Json.parse
                                """{"name":"clash","inputs":{"items":"array"},"nodes":{"each":{"isolation":"worktree","fanOut":{"items":"${{ inputs.items }}","node":{"run":"echo ${{ item }} > same.txt"}}}}}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let clashed =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w2"
                                Workflow = conflicting
                                Inputs = Json.Object [ "items", Json.Array [ Json.String "x"; Json.String "y" ] ]
                                Session = None
                            }
                        )

                    match (settle c clashed.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "do not merge (same.txt)" "the conflict names the file"
                        Expect.stringContains reason "worktree is kept at" "and where to look"
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "same.txt") "x\n" "the first item's change applied"
                    workflowReplays h clashed.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: isolation through an extension's workspace-copy provider, with its own merge; merge none keeps the copy"
            <| fun () ->
                // A provider that copies the workspace's files into a directory (no git), remembers what
                // they were, and brings changed files back itself.
                let copies = Collections.Concurrent.ConcurrentDictionary<string, string>()

                let root =
                    IO.Path.Combine(IO.Path.GetTempPath(), "lem-copies-" + string (Guid.NewGuid()))

                let files (dir: string) =
                    if IO.Directory.Exists dir then
                        IO.Directory.GetFiles(dir, "*", IO.SearchOption.AllDirectories)
                        |> Array.map (fun f -> IO.Path.GetRelativePath(dir, f), IO.File.ReadAllText f)
                        |> Map.ofArray
                    else
                        Map.empty

                let text (name: string) (json: Json) =
                    match Json.tryField name json with
                    | Some(Json.String s) -> s
                    | _ -> ""

                let provider: WorkspaceCopy =
                    {
                        Description = "a plain copy of the files"
                        Prepare =
                            fun source ->
                                Eff.delay (fun () ->
                                    let dest = IO.Path.Combine(root, source.Key.Replace('/', '-'))
                                    IO.Directory.CreateDirectory dest |> ignore

                                    for KeyValue(name, content) in files source.Workspace do
                                        let path = IO.Path.Combine(dest, name)

                                        IO.Directory.CreateDirectory(IO.Path.GetDirectoryName path |> nonNull)
                                        |> ignore

                                        IO.File.WriteAllText(path, content)

                                    copies[source.Key] <- dest

                                    Eff.ret (
                                        Ok
                                            {
                                                Directory = Some dest
                                                Environment = None
                                                State =
                                                    Json.Object
                                                        [
                                                            "dest", Json.String dest
                                                            "was",
                                                            Json.Object(
                                                                files source.Workspace
                                                                |> Map.toList
                                                                |> List.map (fun (k, v) -> k, Json.String v)
                                                            )
                                                        ]
                                            }
                                    ))
                        Collect =
                            fun held ->
                                Eff.delay (fun () ->
                                    let was =
                                        match Json.tryField "was" held.State with
                                        | Some(Json.Object fields) -> fields |> List.map fst |> Set.ofList
                                        | _ -> Set.empty

                                    let now = files (text "dest" held.State)

                                    let changed =
                                        now
                                        |> Map.toList
                                        |> List.filter (fun (k, v) ->
                                            not (was.Contains k)
                                            || Json.tryField "was" held.State |> Option.bind (Json.tryField k)
                                               <> Some(Json.String v))
                                        |> List.map fst

                                    Eff.ret (
                                        Ok
                                            {
                                                Changes = Json.Array(changed |> List.map Json.String)
                                                Files = changed
                                                Summary = $"{changed.Length} files"
                                            }
                                    ))
                        Merge =
                            fun merge ->
                                Eff.delay (fun () ->
                                    let dest = text "dest" merge.Copy.State

                                    match merge.Changes with
                                    | Json.Array names ->
                                        for n in names do
                                            match n with
                                            | Json.String name ->
                                                IO.File.Copy(
                                                    IO.Path.Combine(dest, name),
                                                    IO.Path.Combine(merge.Workspace, name),
                                                    true
                                                )
                                            | _ -> ()
                                    | _ -> ()

                                    Eff.ret (Ok CopyMerged.Applied))
                        Discard =
                            fun held kept ->
                                Eff.delay (fun () ->
                                    if not kept then
                                        IO.Directory.Delete(text "dest" held.State, true)

                                    Eff.ret (Ok()))
                    }

                let extension: Extension =
                    {
                        Manifest =
                            { Manifest.create "tests.copies" "1.0.0" Runtimes.Native with
                                Contributions = [ Declare.contribution WorkspaceCopies.contributionType "dir" ]
                            }
                        Activate =
                            Eff.ret (
                                Activation.create
                                    [ Contribution.create WorkspaceCopies.contributionType "dir" provider ]
                                    []
                            )
                    }

                // Not a git repository: the provider does not need one.
                let p = place "protocol-workflows-copies"
                withoutKernel p
                p.Write("base.txt", "base\n")

                let workflow =
                    match
                        Json.parse
                            """{"name":"copies","inputs":{"items":"array"},"nodes":{
  "each":{"isolation":{"provider":"tests.copies/dir"},"fanOut":{"items":"${{ inputs.items }}",
    "node":{"run":"cat base.txt > out-${{ item }}.txt"}}},
  "aside":{"isolation":{"provider":"dir","merge":"none"},"run":"echo kept > kept.txt"}}}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h =
                    start
                        { options p (Model()) [ "model.role.main", Json.String modelId ] with
                            Extensions = [ Candidate.create Source.Builtin (Package.Native extension) ]
                        }

                try
                    let c = embedded h

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object [ "items", Json.Array [ Json.String "a"; Json.String "b" ] ]
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "out-a.txt") "base\n" "item a's change, merged by the provider"
                    Expect.equal (p.Read "out-b.txt") "base\n" "item b's"
                    Expect.isFalse (IO.File.Exists(p.File "kept.txt")) "merge none: not brought back"

                    match copies.TryGetValue "aside" with
                    | true, dest ->
                        Expect.equal
                            ((IO.File.ReadAllText(IO.Path.Combine(dest, "kept.txt"))).Replace("\r\n", "\n"))
                            "kept\n"
                            "the copy is kept"
                    | _ -> failtest "no copy for aside"

                    Expect.isFalse (IO.Directory.Exists copies["each/0"]) "merged copies are discarded"
                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

                    if IO.Directory.Exists root then
                        IO.Directory.Delete(root, true)

            testCase "workflows: an isolated agent works in its worktree; a resolver integrates a conflicting change"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = repository "protocol-workflows-isolation-agents"
                let model = Model()

                model.AddAll
                    [
                        // The isolated agent node: it writes in its worktree and sees no notes.txt yet.
                        $"// intent: write the plan\nawait {g}.fs.write(\"plan.txt\", \"planned\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"planned\" }})"
                        // The resolver, in the workspace: same.txt holds x; it adds y.
                        $"// intent: integrate\nconst now = await {g}.fs.read(\"same.txt\")\nawait {g}.fs.write(\"same.txt\", \"x\\ny\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"integrated\" }})"
                    ]

                let workflow =
                    match
                        Json.parse
                            """{"name":"agents","inputs":{"items":"array"},"nodes":{
  "plan":{"agent":"implementer","input":"Write plan.txt","isolation":"worktree"},
  "each":{"needs":"plan","isolation":{"provider":"worktree","resolver":"implementer"},"fanOut":{"items":"${{ inputs.items }}","concurrency":1,
    "node":{"run":"echo ${{ item }} > same.txt"}}}}}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object [ "items", Json.Array [ Json.String "x"; Json.String "y" ] ]
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "plan.txt") "planned\n" "the isolated agent's change came back"
                    Expect.equal (p.Read "same.txt") "x\ny\n" "the resolver integrated the second item's change"

                    Expect.contains (state.Steps |> List.map _.Id) "each/1/resolve" "the resolver's step"
                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: lane copies from a dirty main checkout: each item in its own lane, patches back, lanes removed"
            <| fun () ->
                requireLane ()
                let p = laneRepository "protocol-lanes-main"
                withoutKernel p
                // Work not committed yet, tracked and untracked: every lane starts from it.
                p.Write("base.txt", "base\nedited\n")
                p.Write("pre.txt", "pre\n")
                let commits = runIn p.Workspace "git" [ "rev-list"; "--count"; "HEAD" ]

                let workflow =
                    laneFan
                        """{"provider":"lane"}"""
                        "echo ${{ item }} > mark.txt && sleep 0.3 && cat mark.txt && rm mark.txt && cat pre.txt base.txt > out-${{ item }}.txt"

                let h, c, state = runWorkflowIn p p.Workspace workflow [ "a"; "b"; "c" ]

                try
                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        match Json.tryField "each" output with
                        | Some(Json.Array items) ->
                            let marks = items |> List.map (fun i -> Json.tryField "stdout" i)

                            Expect.equal
                                marks
                                [ Some(Json.String "a"); Some(Json.String "b"); Some(Json.String "c") ]
                                "each lane on its own"
                        | other -> failtest $"{other}"
                    | other -> failtest $"{other}"

                    for item in [ "a"; "b"; "c" ] do
                        Expect.equal
                            (p.Read $"out-{item}.txt")
                            "pre\nbase\nedited\n"
                            $"item {item} saw the uncommitted work"

                    Expect.equal (p.Read "pre.txt") "pre\n" "the uncommitted work is still here"

                    Expect.equal
                        (runIn p.Workspace "git" [ "rev-list"; "--count"; "HEAD" ])
                        commits
                        "no commits on the branch"

                    Expect.isEmpty (lanes p.Workspace) "the lanes are removed"

                    let report = h.Extensions.Report |> List.map string

                    for id in [ "lem.copy.lane"; "lem.copy.worktree" ] do
                        Expect.exists report (fun line -> line.Contains id) $"{id} is a bundled extension"

                    workflowReplays h (state.Id)
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: lane copies from inside a lane: they branch from its uncommitted state and come back into it"
            <| fun () ->
                requireLane ()
                let p = laneRepository "protocol-lanes-nested"
                withoutKernel p

                let dev =
                    (runIn p.Workspace "lane" [ "new"; "dev" ]).Trim().Split('\n') |> Array.last

                IO.File.WriteAllText(IO.Path.Combine(dev, "dev.txt"), "in dev\n")

                let workflow =
                    laneFan """{"provider":"lane","settings":{"prefix":"wf"}}""" "cat dev.txt > out-${{ item }}.txt"

                let h, c, state = runWorkflowIn p dev workflow [ "a"; "b" ]

                try
                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    for item in [ "a"; "b" ] do
                        Expect.equal
                            (IO.File.ReadAllText(IO.Path.Combine(dev, $"out-{item}.txt")))
                            "in dev\n"
                            $"item {item} came back into the lane it ran from"

                    Expect.isFalse
                        (IO.File.Exists(IO.Path.Combine(p.Workspace, "out-a.txt")))
                        "not into the main checkout"

                    Expect.equal (lanes p.Workspace |> List.map (fun (n, _, _) -> n)) [ "dev" ] "only dev is left"
                    workflowReplays h state.Id
                    c.Close()
                finally
                    stop h

            testCase "workflows: land: lane brings lanes back with lane merge; the lane they came from follows"
            <| fun () ->
                requireLane ()
                let p = laneRepository "protocol-lanes-land"
                withoutKernel p

                let dev =
                    (runIn p.Workspace "lane" [ "new"; "dev" ]).Trim().Split('\n') |> Array.last

                let before = (runIn dev "git" [ "rev-list"; "--count"; "HEAD" ]).Trim()

                let workflow =
                    laneFan
                        """{"provider":"lane","settings":{"land":"lane"}}"""
                        "echo ${{ item }} > out-${{ item }}.txt"

                let h, c, state = runWorkflowIn p dev workflow [ "a"; "b" ]

                try
                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    let after = (runIn dev "git" [ "rev-list"; "--count"; "HEAD" ]).Trim()
                    Expect.equal after (string (int before + 2)) "each lane landed a commit on dev"
                    Expect.equal (runIn dev "git" [ "status"; "--porcelain" ]) "" "dev's checkout follows its branch"
                    Expect.equal (IO.File.ReadAllText(IO.Path.Combine(dev, "out-b.txt"))) "b\n" "the files are there"

                    Expect.equal
                        (lanes p.Workspace |> List.map (fun (n, _, _) -> n))
                        [ "dev" ]
                        "the landed lanes are removed"

                    workflowReplays h state.Id
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: lane copies: a conflict keeps the lane; merge none keeps the lane and its branch for review"
            <| fun () ->
                requireLane ()
                let p = laneRepository "protocol-lanes-kept"
                withoutKernel p

                let clash = laneFan """{"provider":"lane"}""" "echo ${{ item }} > same.txt"
                let h, c, state = runWorkflowIn p p.Workspace clash [ "x"; "y" ]

                try
                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "do not merge (same.txt)" "the file"
                        Expect.stringContains reason "is kept (branch" "the lane is named"
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "same.txt") "x\n" "the first item came back"
                    Expect.equal (lanes p.Workspace).Length 1 "the conflicting lane is kept"

                    let review =
                        match
                            Json.parse
                                """{"name":"review","nodes":{"draft":{"isolation":{"provider":"lane","merge":"none","settings":{"prefix":"draft"}},"run":"echo kept > kept.txt"}}}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w2"
                                Workflow = review
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    match (settle c entry.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.isFalse (IO.File.Exists(p.File "kept.txt")) "not brought back"

                    match lanes p.Workspace |> List.filter (fun (n, _, _) -> n.StartsWith "draft-") with
                    | [ _, branch, _ ] ->
                        let shown = runIn p.Workspace "git" [ "show"; $"{branch}:kept.txt" ]
                        Expect.equal shown "kept\n" "the work is committed on the lane's branch"
                    | other -> failtest $"lanes: {other}"

                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase "workflows: the catalog over the protocol; started by name, with a sub workflow by name"
            <| fun () ->
                let p = place "protocol-workflows-catalog"
                withoutKernel p
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "greet.json"),
                    """{"name":"greet","description":"Says hello","command":true,"inputs":{"who":"string","times":{"type":"integer","default":1}},
  "nodes":{"say":{"run":"echo \"hello ${{ inputs.who }}\""}},"result":"${{ say.stdout }}"}"""
                )

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "twice.json"),
                    """{"name":"twice","nodes":{"one":{"sub":{"workflow":"greet","inputs":{"who":"one"}}},"two":{"sub":{"workflow":"greet","inputs":{"who":"${{ one }}"}}}},
  "result":"${{ two }}"}"""
                )

                IO.File.WriteAllText(IO.Path.Combine(dir, "broken.json"), """{"name":"broken","nodes":{}}""")

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())

                    Expect.equal
                        (catalog.Workflows |> List.filter (fun w -> w.Origin = "host") |> List.map _.Name)
                        [ "greet"; "twice" ]
                        "the host's workflows"

                    match catalog.Workflows |> List.filter (fun w -> w.Name = "greet") with
                    | greet :: _ ->
                        Expect.equal greet.Description (Some "Says hello") "its description"
                        Expect.isTrue greet.Command "its own command"

                        Expect.equal
                            (greet.Inputs |> List.map (fun i -> i.Name, i.Type, i.Default.IsSome))
                            [ "who", "string", false; "times", "integer", true ]
                            "its inputs"
                    | [] -> failtest "no workflows"

                    Expect.exists catalog.Issues (fun i -> i.Path.EndsWith "broken.json") "a file that does not read"

                    let problems =
                        c.Call(
                            ClientProtocol.workflowValidate,
                            {
                                Workflow = Json.String "nope"
                                Inputs = None
                            }
                        )

                    Expect.exists problems.Problems (fun p -> p.Contains "no workflow nope") "an unknown name"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = Json.String "twice"
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal output (Json.String "hello hello one") "the sub workflows by name ran"
                    | other -> failtest $"{other}"

                    Expect.equal entry.Title "twice" "the run is the workflow's"

                    match
                        Json.tryField "workflow" state.Input
                        |> Option.bind (Json.tryField "nodes")
                        |> Option.bind (Json.tryField "one")
                        |> Option.bind (Json.tryField "sub")
                        |> Option.bind (Json.tryField "workflow")
                    with
                    | Some(Json.Object _) -> ()
                    | other -> failtest $"the run's input holds the named workflow inline, not {other}"

                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase "workflows: an extension's node kind and workflow format: in the catalog, checked, run, replayed"
            <| fun () ->
                let shout: WorkflowNodeKind =
                    {
                        Description = "Upper-cases a text"
                        Settings =
                            Some(
                                Json.parse
                                    """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}"""
                                |> Result.defaultValue Json.Null
                            )
                        Output =
                            Some(
                                Json.parse
                                    """{"type":"object","properties":{"loud":{"type":"string"}},"required":["loud"]}"""
                                |> Result.defaultValue Json.Null
                            )
                        Run =
                            fun call ->
                                match Json.tryField "text" call.Settings with
                                | Some(Json.String "fail") -> Eff.ret (Error "asked to fail")
                                | Some(Json.String text) ->
                                    Eff.ret (
                                        Ok(
                                            Json.Object
                                                [
                                                    "loud", Json.String(text.ToUpperInvariant())
                                                    "where", Json.String(IO.Path.GetFileName call.Workspace)
                                                ]
                                        )
                                    )
                                | _ -> Eff.ret (Error "text: a string")
                    }

                // One command per line, each after the one before.
                let lines: WorkflowFormatter =
                    {
                        Description = "One command per line"
                        Extensions = [ ".lines" ]
                        Runtime = None
                        Compile =
                            fun source ->
                                let commands =
                                    source.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

                                if commands.IsEmpty then
                                    Eff.ret (Error [ source.Path + ": no commands" ])
                                else
                                    Eff.ret (
                                        Ok(
                                            Json.Object
                                                [
                                                    "name", Json.String(IO.Path.GetFileNameWithoutExtension source.Path)
                                                    "nodes",
                                                    Json.Object(
                                                        commands
                                                        |> List.mapi (fun i run ->
                                                            $"step{i}",
                                                            Json.Object(
                                                                [ "run", Json.String run ]
                                                                @ (if i > 0 then
                                                                       [ "needs", Json.String $"step{i - 1}" ]
                                                                   else
                                                                       [])
                                                            ))
                                                    )
                                                ]
                                        )
                                    )
                    }

                let extension: Extension =
                    {
                        Manifest =
                            { Manifest.create "tests.workflows" "1.0.0" Runtimes.Native with
                                Contributions =
                                    [
                                        Declare.contribution WorkflowNodes.contributionType "shout"
                                        Declare.contribution WorkflowFormats.contributionType "lines"
                                    ]
                            }
                        Activate =
                            Eff.ret (
                                Activation.create
                                    [
                                        Contribution.create WorkflowNodes.contributionType "shout" shout
                                        Contribution.create WorkflowFormats.contributionType "lines" lines
                                    ]
                                    []
                            )
                    }

                let p = place "protocol-workflows-extensions"
                withoutKernel p
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore
                IO.File.WriteAllText(IO.Path.Combine(dir, "build.lines"), "echo one > one.txt\ncat one.txt\n")
                IO.File.WriteAllText(IO.Path.Combine(dir, "empty.lines"), "")

                let h =
                    start
                        { options p (Model()) [ "model.role.main", Json.String modelId ] with
                            Extensions = [ Candidate.create Source.Builtin (Package.Native extension) ]
                        }

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())

                    Expect.contains
                        (catalog.Workflows |> List.map _.Name)
                        "build"
                        "a workflow in the extension's format"

                    Expect.exists
                        catalog.Issues
                        (fun i -> i.Path.EndsWith "empty.lines" && i.Message.Contains "no commands")
                        "its problems"

                    let built =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w0"
                                Workflow = Json.String "build"
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    match (settle c built.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal
                            (Json.tryField "step1" output |> Option.bind (Json.tryField "stdout"))
                            (Some(Json.String "one"))
                            "its commands ran in order"
                    | other -> failtest $"{other}"

                    let workflow =
                        match
                            Json.parse
                                """{"name":"ext","inputs":{"who":"string"},"nodes":{
  "loud":{"node":"shout","settings":{"text":"hello ${{ inputs.who }}"}},
  "bad":{"node":"tests.workflows/shout","settings":{"text":"fail"},"continueOnError":true},
  "say":{"run":"echo \"${{ loud.loud }}\""}},
  "result":{"said":"${{ say.stdout }}","bad":"${{ bad.error }}"}}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let wrong =
                        match
                            Json.parse
                                """{"name":"wrong","nodes":{"loud":{"node":"shout","settings":{}},"say":{"run":"echo ${{ loud.quiet }}"}}}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let problems =
                        c.Call(ClientProtocol.workflowValidate, { Workflow = wrong; Inputs = None })

                    Expect.exists
                        problems.Problems
                        (fun p -> p.Contains "settings.text: required")
                        "settings are checked"

                    Expect.exists problems.Problems (fun p -> p.Contains "loud.quiet") "the output's type"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object [ "who", Json.String "lem" ]
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal
                            (Json.tryField "said" output)
                            (Some(Json.String "HELLO LEM"))
                            "the node's value, read by the next"

                        Expect.equal
                            (Json.tryField "bad" output)
                            (Some(Json.String "asked to fail"))
                            "its failure, continued"
                    | other -> failtest $"{other}"

                    match state.Steps |> List.tryFind (fun s -> s.Id = "loud") with
                    | Some step -> Expect.equal step.Kind "node" "a step of kind node"
                    | None -> failtest "no step"

                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: script nodes in another language call a format's runtime, one session per run, closed at its end; replay calls nothing (T407da)"
            <| fun () ->
                let gate = obj ()
                let opened = ResizeArray<string * string * string>()
                let calls = ResizeArray<string * string>()
                let closed = ResizeArray<string>()

                // A fake runtime (its own language: the bundled F# format serves fsharp): a session per open, `double`, `greet` and `fail` functions.
                let runtime: WorkflowScriptRuntime =
                    {
                        Language = "fakefs"
                        Open =
                            fun o ->
                                fun _ ->
                                    Tasks.Task.Run(fun () ->
                                        // Opening takes a while: nodes of one wave wait for one session.
                                        Thread.Sleep 200

                                        lock gate (fun () ->
                                            opened.Add(o.Run, o.Source.Path, o.Source.Digest)
                                            Ok(Json.String $"session-{opened.Count}")))
                        Call =
                            fun session call ->
                                lock gate (fun () ->
                                    calls.Add(
                                        (match session with
                                         | Json.String s -> s
                                         | _ -> "?"),
                                        call.Node
                                    ))

                                match call.Node, call.Input with
                                | "double", Json.Number n when (JsonNumber.tryToInt n).IsSome ->
                                    Eff.ret (Ok(Json.int ((JsonNumber.tryToInt n).Value * 2)))
                                | "greet", input -> Eff.ret (Ok(Json.String $"hi {Json.serialize input}"))
                                | "fail", _ -> Eff.ret (Error "asked to fail")
                                | other, _ -> Eff.ret (Error $"no function {other}")
                        Close =
                            fun session ->
                                lock gate (fun () ->
                                    match session with
                                    | Json.String s -> closed.Add s
                                    | _ -> ())

                                Eff.ret ()
                    }

                let fsx: WorkflowFormatter =
                    {
                        Description = "Fake F# scripts"
                        Extensions = [ ".fakefsx" ]
                        Compile = fun source -> Eff.ret (Error [ source.Path + ": not compiled here" ])
                        Runtime = Some runtime
                    }

                let extension: Extension =
                    {
                        Manifest =
                            { Manifest.create "tests.scripts" "1.0.0" Runtimes.Native with
                                Contributions = [ Declare.contribution WorkflowFormats.contributionType "fsx" ]
                            }
                        Activate =
                            Eff.ret (
                                Activation.create [ Contribution.create WorkflowFormats.contributionType "fsx" fsx ] []
                            )
                    }

                let p = place "protocol-workflows-script-runtimes"
                withoutKernel p

                let h =
                    start
                        { options p (Model()) [ "model.role.main", Json.String modelId ] with
                            Extensions = [ Candidate.create Source.Builtin (Package.Native extension) ]
                        }

                let digest = "sha256:" + String.replicate 64 "b"

                let workflow (text: string) =
                    match Json.parse (text.Replace("DIGEST", digest)) with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                try
                    let c = embedded h

                    let started (key: string) (json: Json) =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = key
                                Workflow = json
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    // Two nodes in one wave and one after them: one session, opened once, closed at the end.
                    let three =
                        workflow
                            """{"name":"fs","nodes":{
  "a":{"script":{"language":"fakefs","code":"double","input":{"type":"integer"},"source":{"path":"/w/build.fsx","digest":"DIGEST"}},"input":3,"output":{"type":"integer"}},
  "b":{"script":{"language":"fakefs","code":"double","source":{"path":"/w/build.fsx","digest":"DIGEST"}},"input":5,"output":{"type":"integer"}},
  "c":{"script":{"language":"fakefs","code":"greet","source":{"path":"/w/build.fsx","digest":"DIGEST"}},"input":"${{ a }}","output":{"type":"string"}}},
  "result":{"a":"${{ a }}","b":"${{ b }}","c":"${{ c }}"}}"""

                    let entry = started "f1" three
                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "a" output) (Some(Json.int 6)) "a's value"
                        Expect.equal (Json.tryField "b" output) (Some(Json.int 10)) "b's value"
                        Expect.equal (Json.tryField "c" output) (Some(Json.String "hi 6")) "c read a's value"
                    | other -> failtest $"{other}"

                    match state.Steps |> List.tryFind (fun s -> s.Id = "a") with
                    | Some step -> Expect.equal step.Kind "script" "a step of kind script"
                    | None -> failtest "no step"

                    lock gate (fun () ->
                        Expect.equal
                            (List.ofSeq opened)
                            [ entry.Run, "/w/build.fsx", digest ]
                            "one session for the run's script, opened once"

                        Expect.equal
                            (calls |> Seq.map fst |> Seq.distinct |> List.ofSeq)
                            [ "session-1" ]
                            "every node called in it"

                        Expect.equal calls.Count 3 "one call per node"
                        Expect.equal (List.ofSeq closed) [ "session-1" ] "closed when the run ended")

                    // Replay answers every node from the log: nothing is opened or called.
                    workflowReplays h entry.Run

                    lock gate (fun () ->
                        Expect.equal opened.Count 1 "replay opens nothing"
                        Expect.equal calls.Count 3 "replay calls nothing")

                    // A run that fails closes its session too; another run has a session of its own.
                    let failing =
                        workflow
                            """{"name":"fails","nodes":{
  "x":{"script":{"language":"fakefs","code":"fail","source":{"path":"/w/build.fsx","digest":"DIGEST"}}}}}"""

                    let failed = settle c (started "f2" failing).Run

                    match failed.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "asked to fail" "the function's error"
                    | other -> failtest $"{other}"

                    lock gate (fun () ->
                        Expect.equal opened.Count 2 "a session of its own"
                        Expect.equal (List.ofSeq closed) [ "session-1"; "session-2" ] "closed when it failed")

                    // A language no runtime serves is a problem when the workflow loads.
                    let python =
                        workflow
                            """{"name":"py","nodes":{
  "x":{"script":{"language":"python","code":"parse","source":{"path":"/w/build.py","digest":"DIGEST"}}}}}"""

                    let problems =
                        c.Call(ClientProtocol.workflowValidate, { Workflow = python; Inputs = None })

                    Expect.exists
                        problems.Problems
                        (fun p -> p.Contains "no runtime serves python script nodes")
                        "no runtime for python"

                    Expect.isEmpty
                        (c.Call(ClientProtocol.workflowValidate, { Workflow = three; Inputs = None })).Problems
                        "fakefs is served"

                    c.Close()
                finally
                    stop h

            testCase "workflows: a Markdown workflow in the catalog, started by name, its sections run, replayed"
            <| fun () ->
                let p = place "protocol-workflows-markdown"
                withoutKernel p
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "greet.md"),
                    """---
description: Greets everyone
command: true
inputs:
  names: array
result: ${{ done.stdout }}
---
# Greet

Be kind.

## each — One greeting per name
fanOut:
  items: ${{ inputs.names }}
  result: ${{ say.stdout }}

### say
```sh
echo "hello ${{ item }}"
```

## done
```sh
echo "${{ each[0] }} and ${{ each[1] }}"
```
"""
                )

                IO.File.WriteAllText(IO.Path.Combine(dir, "broken.md"), "---\nname: broken\n---\nno sections\n")

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())

                    match catalog.Workflows |> List.tryFind (fun w -> w.Name = "greet") with
                    | Some greet ->
                        Expect.equal greet.Description (Some "Greets everyone") "from the frontmatter"
                        Expect.isTrue greet.Command "its own command"
                        Expect.stringEnds greet.Path "greet.md" "its file"
                    | None -> failtest $"not in the catalog: {catalog}"

                    Expect.exists
                        catalog.Issues
                        (fun i -> i.Path.EndsWith "broken.md" && i.Message.Contains "no nodes")
                        "its problems"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = Json.String "greet"
                                Inputs = Json.Object [ "names", Json.Array [ Json.String "ann"; Json.String "bob" ] ]
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal output (Json.String "hello ann and hello bob") "its sections ran"
                    | other -> failtest $"{other}"

                    match
                        Json.tryField "workflow" state.Input
                        |> Option.bind (Json.tryField "instructions")
                    with
                    | Some(Json.String text) -> Expect.equal text "Be kind." "its instructions"
                    | other -> failtest $"instructions: {other}"

                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: F# workflows (.fsx) in the catalog: compiled with dotnet fsi, started by name, replayed"
            <| fun () ->
                let p = place "protocol-workflows-fsharp"
                withoutKernel p
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "greet.fsx"),
                    """#load "lem.fsx"
open Lem.Workflows.FSharp

type Inputs = { Names: Expr<Expr<string> list> }

let greet =
    workflow "greet" {
        do! description "Greets everyone"
        do! command
        let! inputs = inputs<Inputs> ()

        let! each =
            fanOut "each" inputs.Names (fun name _ ->
                steps {
                    let! say = run "say" $"echo \"hello {name}\""
                    return say.Stdout
                })

        let! all = run "all" $"echo '{View.item 0 each} and {View.item 1 each}'"
        return all.Stdout
    }

let twice =
    workflow "twice" {
        let! a = run "a" "echo twice"
        return a.Stdout
    }
"""
                )

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "shared.fsx"),
                    "#load \"lem.fsx\"\ntype Shared = { X: int }\n"
                )

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "broken.fsx"),
                    "#load \"lem.fsx\"\nopen Lem.Workflows.FSharp\n\nlet w = workflow \"broken\" { let! a = nope \"a\" in return () }\n"
                )

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())
                    let names = catalog.Workflows |> List.map _.Name

                    Expect.containsAll names [ "greet"; "twice" ] "both workflows of the script"
                    Expect.isFalse (List.contains "shared" names) "a script without workflows is not one"
                    Expect.isTrue (IO.File.Exists(IO.Path.Combine(dir, "lem.fsx"))) "the library beside the scripts"

                    match catalog.Workflows |> List.tryFind (fun w -> w.Name = "greet") with
                    | Some greet ->
                        Expect.equal greet.Description (Some "Greets everyone") "its description"
                        Expect.isTrue greet.Command "its own command"

                        Expect.equal
                            (greet.Inputs |> List.map (fun i -> i.Name, i.Type))
                            [ "names", "array" ]
                            "typed inputs"
                    | None -> failtest "no greet"

                    Expect.exists
                        catalog.Issues
                        (fun i -> i.Path.EndsWith "broken.fsx" && i.Message.StartsWith "line 4: FS0039")
                        "a compile error with its line"

                    Expect.isFalse
                        (catalog.Issues |> List.exists (fun i -> i.Path.EndsWith "shared.fsx"))
                        "no issue for a helper"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = Json.String "greet"
                                Inputs = Json.Object [ "names", Json.Array [ Json.String "ann"; Json.String "bob" ] ]
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal output (Json.String "hello ann and hello bob") "the F# workflow ran"
                    | other -> failtest $"{other}"

                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: F# step functions (step) run in the script's process kept for the run, journaled, replayed; an edited script fails the next new step (T407d)"
            <| fun () ->
                let p = place "protocol-workflows-fsharp-steps"
                withoutKernel p
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore
                let script = IO.Path.Combine(dir, "steps.fsx")

                IO.File.WriteAllText(
                    script,
                    """#load "lem.fsx"
open Lem.Workflows.FSharp

type Line = { Text: string; Number: int }

printfn "loaded"

let parse =
    workflow "parse-log" {
        let! logs = run "logs" "printf 'ok\nERROR one\nok\nERROR two\n'"

        let! errors =
            step "errors" logs.Stdout (fun (text: string) ->
                printfn "parsing"
                text.Split '\n'
                |> Array.indexed
                |> Array.filter (fun (_, l) -> l.StartsWith "ERROR")
                |> Array.map (fun (i, l) -> { Text = l; Number = i + 1 })
                |> List.ofArray)

        let! summary =
            step "summary" {| errors = errors; label = "errors" |} (fun (x: {| errors: Line list; label: string |}) ->
                $"{x.errors.Length} {x.label}, first at line {x.errors.Head.Number}")

        return {| summary = summary; first = Expr.field<_, string> "text" (Expr.item 0 errors) |}
    }

let boom =
    workflow "boom" {
        let! b = step "explode" "x" (fun (s: string) -> failwith $"no {s}" : int)
        return b
    }
"""
                )

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())
                    Expect.isEmpty catalog.Issues "the script compiles"
                    Expect.containsAll (catalog.Workflows |> List.map _.Name) [ "parse-log"; "boom" ] "its workflows"

                    let started (key: string) (workflow: Json) =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = key
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let entry = started "s1" (Json.String "parse-log")
                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal
                            (Json.tryField "summary" output)
                            (Some(Json.String "2 errors, first at line 2"))
                            "the F# functions ran, one reading the other's typed value"

                        Expect.equal
                            (Json.tryField "first" output)
                            (Some(Json.String "ERROR one"))
                            "a field of a step's value"
                    | other -> failtest $"{other}"

                    match state.Steps |> List.tryFind (fun s -> s.Id = "errors") with
                    | Some s -> Expect.equal s.Kind "script" "a script step"
                    | None -> failtest "no step"

                    // Replay reads the journaled values: no process is needed.
                    workflowReplays h entry.Run

                    match (settle c (started "s2" (Json.String "boom")).Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "no x" "what the function threw"
                    | other -> failtest $"{other}"

                    // A run whose IR came from another text of the script: its next new step fails.
                    let stale =
                        match
                            Json.parse (
                                """{"name":"stale","nodes":{"x":{"script":{"language":"fsharp","code":"errors","input":{"type":"string"},"source":{"path":"PATH","digest":"sha256:DIGEST"}},"input":"a"}}}"""
                                    .Replace("PATH", script.Replace("\\", "\\\\"))
                                    .Replace("DIGEST", String.replicate 64 "0")
                            )
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    match (settle c (started "s3" stale).Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "changed since the run started" "an edited script"
                    | other -> failtest $"{other}"

                    c.Close()
                finally
                    stop h

            testCase "workflows: without an SDK on the system, F# workflows say how to allow the SDK's install (T407b)"
            <| fun () ->
                let p = place "dotnet-sdk-missing"
                let dir = Path.Combine(p.Data, "workflows")
                Directory.CreateDirectory dir |> ignore

                File.WriteAllText(
                    Path.Combine(dir, "hello.fsx"),
                    "#load \"lem.fsx\"\nopen Lem.Workflows.FSharp\n\nlet hello = workflow \"hello\" { let! a = run \"a\" \"echo hi\" in return a.Stdout }\n"
                )

                // A PATH without dotnet.
                let empty = Path.Combine(p.Data, "empty-path")
                Directory.CreateDirectory empty |> ignore
                let opts = options p (Model()) []

                let opts =
                    { opts with
                        Variables =
                            opts.Variables
                            |> List.map (fun (name, value) ->
                                if String.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase) then
                                    name, empty
                                else
                                    name, value)
                    }

                let h = start opts

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())
                    Expect.isFalse (catalog.Workflows |> List.exists (fun w -> w.Name = "hello")) "not compiled"

                    match
                        catalog.Issues
                        |> List.tryFind (fun (i: WorkflowIssue) -> i.Path.EndsWith "hello.fsx")
                    with
                    | Some issue ->
                        Expect.stringContains issue.Message "the .NET SDK 11.0.100" "what it needs"

                        Expect.stringContains
                            issue.Message
                            "grants allow component.install dotnet-sdk@*"
                            "how to allow it"
                    | None -> failtest $"no issue for hello.fsx: {catalog.Issues}"

                    c.Close()
                finally
                    stop h

            testCase
                "workflows: once allowed, F# workflows install the pinned SDK where the system has none (T407b; NETWORK_TESTS=1)"
            <| fun () ->
                if Environment.GetEnvironmentVariable "NETWORK_TESTS" <> "1" then
                    skiptest "set NETWORK_TESTS=1 to download the .NET SDK"

                let p = place "dotnet-sdk-installed"
                let dir = Path.Combine(p.Data, "workflows")
                Directory.CreateDirectory dir |> ignore

                File.WriteAllText(
                    Path.Combine(dir, "hello.fsx"),
                    "#load \"lem.fsx\"\nopen Lem.Workflows.FSharp\n\nlet hello = workflow \"hello\" { let! a = run \"a\" \"echo hi\" in return a.Stdout }\n"
                )

                // A PATH without dotnet.
                let empty = Path.Combine(p.Data, "empty-path")
                Directory.CreateDirectory empty |> ignore
                let opts = options p (Model()) []

                let opts =
                    { opts with
                        Variables =
                            opts.Variables
                            |> List.map (fun (name, value) ->
                                if String.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase) then
                                    name, empty
                                else
                                    name, value)
                    }

                match
                    waitFor
                        60.0
                        (Commands.grants
                            opts
                            (GrantsCommand.Grant(
                                GrantEffect.Allow,
                                "component.install",
                                "dotnet-sdk@*",
                                GrantsScope.Host,
                                None
                            )))
                with
                | Ok _ -> ()
                | Error errors -> failtest (String.concat "\n" errors)

                let h = start opts

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())

                    Expect.isTrue
                        (catalog.Workflows |> List.exists (fun w -> w.Name = "hello"))
                        $"compiled with the installed SDK: {catalog.Issues}"

                    c.Close()
                finally
                    stop h

            testCase "workflows: an agent node cut short by a restart finishes after it (T213b)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows-restart"
                let first = Model()
                // The agent's first model call is held: the host stops while it waits.
                let held = first.Hold 1

                let workflow =
                    match
                        Json.parse
                            """{"name":"restart","nodes":{
  "count":{"run":"echo once >> count.txt"},
  "ask":{"agent":"implementer","input":"Write notes.txt","needs":"count","retry":1}}}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p first [ "model.role.main", Json.String modelId ])

                let run =
                    try
                        let c = embedded h

                        let entry =
                            c.Call(
                                ClientProtocol.workflowStart,
                                {
                                    Key = "t213b"
                                    Workflow = workflow
                                    Inputs = Json.Object []
                                    Session = None
                                }
                            )

                        let asked = first.Asked 1
                        let deadline = DateTime.UtcNow.AddSeconds 120.0

                        while not asked.IsCompleted do
                            if DateTime.UtcNow > deadline then
                                failtest "the agent never called the model"

                            for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                                c.Call(
                                    GrantsProtocol.answer,
                                    {
                                        Request = request.Id
                                        Answer =
                                            {
                                                Effect = GrantEffect.Allow
                                                Scope = ScopeChoice.Host
                                                Resource = None
                                                Expires = None
                                                Reason = None
                                            }
                                    }
                                )
                                |> ignore

                            Thread.Sleep 20

                        c.Close()
                        entry.Run
                    finally
                        stop h
                        held.TrySetResult() |> ignore

                let second = Model()

                second.AddAll
                    [
                        $"// intent: write the notes\nawait {g}.fs.write(\"notes.txt\", \"noted\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"wrote notes\" }})"
                    ]

                let h = start (options p second [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let state =
                        try
                            settleIn 120.0 c run
                        with e ->
                            // What the agent's session did after the restart (T213b).
                            let child = $"agent-{run}-ask"

                            let events =
                                waitFor 30.0 (h.Stores.Log.Read (Session.stream child) 0L 500 CancellationToken.None)
                                |> List.map (fun r -> $"#{r.Seq} {string r.Event}".Split('\n')[0])
                                |> List.map (fun s -> if s.Length > 160 then s.Substring(0, 160) else s)
                                |> String.concat "\n  "

                            failtest $"{e.Message}\nsession {child}:\n  {events}"

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "count.txt") "once\n" "the command ran once"
                    Expect.equal (p.Read "notes.txt") "noted\n" "the agent node finished after the restart"
                    workflowReplays h run
                    c.Close()
                finally
                    stop h

            testCase "extension packages from host config: a TypeScript package on bun gives workflows a node (T115c)"
            <| fun () ->
                let bun =
                    match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                    | Ok bun -> bun
                    | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                        failtest $"Bun is not available: {reason}"
                    | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-extension-packages"
                let root = IO.Path.GetDirectoryName p.Data |> nonNull
                let package = IO.Path.Combine(root, "packages", "shout")
                IO.Directory.CreateDirectory package |> ignore

                // The package: its manifest, and its module bundled into extension.js.
                let manifest: Manifest =
                    { Manifest.create "tests.workflows" "1.0.0" "bun" with
                        Contributions =
                            [
                                Declare.contribution WorkflowNodes.contributionType "shout"
                                Declare.contribution WorkflowFormats.contributionType "lines"
                            ]
                    }

                IO.File.WriteAllText(
                    IO.Path.Combine(package, Manifest.fileName),
                    Json.serializeIndented (Manifest.codec.Encode manifest)
                )

                let bundled =
                    let info =
                        Diagnostics.ProcessStartInfo(
                            bun,
                            [
                                "build"
                                Lem.Kernel.Tests.Repo.path
                                    [ "packages"; "sdk"; "test"; "fixtures"; "workflow-extension.ts" ]
                                "--target=bun"
                                $"--outfile={IO.Path.Combine(package, Lem.Ext.ExthostBun.ExthostBun.EntryFile)}"
                            ]
                        )

                    info.RedirectStandardOutput <- true
                    info.RedirectStandardError <- true
                    info.WorkingDirectory <- Lem.Kernel.Tests.Repo.path [ "packages"; "sdk" ]
                    use proc = Diagnostics.Process.Start info |> nonNull
                    let err = proc.StandardError.ReadToEnd()
                    proc.WaitForExit()

                    if proc.ExitCode <> 0 then
                        failtest $"bun build: {err}"

                ignore bundled

                // Host config names it (relative to the config file); a project's config names one too,
                // but the project is not trusted.
                IO.Directory.CreateDirectory p.Data |> ignore

                IO.File.WriteAllText(
                    (HostPaths.under p.Data).Config,
                    """{"extensions": {"disabled": ["lem.interpreter.bun-ts"], "packages": ["../packages/shout"]}}"""
                )

                p.Write(".lem/config.json", """{"extensions": {"packages": ["nowhere"]}}""")
                let opts = options p (Model()) [ "model.role.main", Json.String modelId ]

                // The pinned Bun the extension host runs on: allowed beforehand, as a person would.
                match
                    waitFor
                        60.0
                        (Commands.grants
                            opts
                            (GrantsCommand.Grant(
                                GrantEffect.Allow,
                                "component.install",
                                "bun@*",
                                GrantsScope.Host,
                                None
                            )))
                with
                | Ok _ -> ()
                | Error e -> failtest $"{e}"

                let h = start opts

                try
                    Expect.contains
                        (Lem.Extensions.Registry.active h.Extensions.State)
                        "tests.workflows"
                        $"the package is active: {h.Warnings}"

                    let c = embedded h

                    let workflow =
                        match
                            Json.parse
                                """{"name":"loud","nodes":{
  "loud":{"node":"shout","settings":{"text":"hello"}},
  "say":{"run":"echo \"${{ loud.loud }}\""}},"result":"${{ say.stdout }}"}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    match (settle c entry.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal output (Json.String "HELLO") "the package's node ran, in TypeScript on bun"
                    | other -> failtest $"{other}"

                    c.Close()
                finally
                    stop h

                // A package without its manifest stops the host, naming the config file.
                IO.File.WriteAllText(
                    (HostPaths.under p.Data).Config,
                    """{"extensions": {"packages": ["../packages/none"]}}"""
                )

                match waitFor 120.0 (Host.start opts) with
                | Ok host ->
                    stop host
                    failtest "started"
                | Error errors ->
                    Expect.exists errors (fun e -> e.Contains "extensions.packages: no lem.extension.json") $"{errors}"

            testCase
                "extension packages from host config: an F# package as its own process gives workflows a node (T115c)"
            <| fun () ->
                // The F# extension: the AOT scenarios binary's `workflow-peer` command (built with the
                // solution), as a third-party package would ship its executable.
                let suffix = if OperatingSystem.IsWindows() then ".exe" else ""

                let exe =
                    Lem.Kernel.Tests.Repo.path
                        [
                            "artifacts"
                            "bin"
                            "Lem.Aot.Scenarios"
                            "debug"
                            "Lem.Aot.Scenarios" + suffix
                        ]

                if not (IO.File.Exists exe) then
                    skiptest $"the scenarios binary is not built: {exe}"

                let p = place "protocol-extension-packages-fsharp"
                withoutKernel p
                let root = IO.Path.GetDirectoryName p.Data |> nonNull
                let package = IO.Path.Combine(root, "packages", "reverse")
                IO.Directory.CreateDirectory package |> ignore

                let manifest: Manifest =
                    { Manifest.create "tests.fsharp-nodes" "1.0.0" Runtimes.Process with
                        Contributions = [ Declare.contribution WorkflowNodes.contributionType "reverse" ]
                        Launch =
                            Some
                                {
                                    Exe = exe
                                    Args = [ "workflow-peer" ]
                                    EnvAllowlist =
                                        [
                                            "PATH"
                                            "HOME"
                                            "DOTNET_ROOT*"
                                            "TMPDIR"
                                            "TEMP"
                                            "TMP"
                                            "SystemRoot"
                                            "USERPROFILE"
                                            "LOCALAPPDATA"
                                            "APPDATA"
                                        ]
                                    EnvSet = []
                                    EnvDeny = []
                                    Cwd = LaunchCwd.Owned
                                    UntrustedOverrides = []
                                }
                    }

                IO.File.WriteAllText(
                    IO.Path.Combine(package, Manifest.fileName),
                    Json.serializeIndented (Manifest.codec.Encode manifest)
                )

                IO.File.WriteAllText(
                    (HostPaths.under p.Data).Config,
                    """{"extensions": {"disabled": ["lem.interpreter.bun-ts"], "packages": ["../packages/reverse"]}}"""
                )

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    Expect.contains
                        (Lem.Extensions.Registry.active h.Extensions.State)
                        "tests.fsharp-nodes"
                        $"the package is active: {h.Warnings}"

                    let c = embedded h

                    let workflow =
                        match
                            Json.parse
                                """{"name":"rev","nodes":{
  "rev":{"node":"tests.fsharp-nodes/reverse","settings":{"text":"workflow"}},
  "say":{"run":"echo ${{ rev.reversed }} ${{ rev.length }}"}},"result":"${{ say.stdout }}"}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let problems =
                        c.Call(
                            ClientProtocol.workflowValidate,
                            {
                                Workflow =
                                    match
                                        Json.parse
                                            """{"name":"bad","nodes":{"rev":{"node":"reverse","settings":{"txt":"x"}}}}"""
                                    with
                                    | Ok json -> json
                                    | Error e -> failtest $"{e}"
                                Inputs = None
                            }
                        )

                    Expect.exists
                        problems.Problems
                        (fun p -> p.Contains "settings.text: required")
                        "its settings' schema"

                    Expect.exists problems.Problems (fun p -> p.Contains "settings.txt: not a setting") "strictly"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    match (settle c entry.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal output (Json.String "wolfkrow 8") "the F# process's node ran"
                    | other -> failtest $"{other}"

                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: an agent node's declared output type: asked for, checked, asked again, branched on (T304e)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows-types"
                let model = Model()

                model.AddAll
                    [
                        // First: an output that does not fit the type (kind is not one of the choices).
                        $"// intent: classify\nawait {g}.finish({{ kind: \"done\", summary: \"classified\", evidence: [{{ kind: \"output\", summary: \"the class\", detail: {{ kind: \"weird\" }} }}] }})"
                        // Told why, it answers again with one that fits.
                        $"// intent: classify again\nawait {g}.finish({{ kind: \"done\", summary: \"classified\", evidence: [{{ kind: \"output\", summary: \"the class\", detail: {{ kind: \"flaky\", files: [\"a.fs\"] }} }}] }})"
                    ]

                let workflow =
                    match
                        Json.parse
                            """{"name":"triage",
  "types":{"Classification":{"type":"object","properties":{"kind":{"type":"string","enum":["flaky","real"]},"files":{"type":"array","items":{"type":"string"}}},"required":["kind"]}},
  "nodes":{
    "classify":{"agent":"implementer","input":"Classify the failure","output":"Classification"},
    "rerun":{"run":"echo \"rerun ${{ classify.files[0] }}\"","when":"classify.kind == 'flaky'"},
    "fix":{"run":"echo fix","when":"classify.kind == 'real'"}},
  "result":{"kind":"${{ classify.kind }}","rerun":"${{ rerun.stdout }}"}}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "kind" output) (Some(Json.String "flaky")) "the typed field"

                        Expect.equal
                            (Json.tryField "rerun" output)
                            (Some(Json.String "rerun a.fs"))
                            "the branch it chose"
                    | other -> failtest $"{other}"

                    match state.Steps |> List.tryFind (fun s -> s.Id = "fix") with
                    | Some step ->
                        match step.Status with
                        | Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Done value) ->
                            Expect.isSome (Json.tryField "skipped" value) "the other branch is skipped"
                        | other -> failtest $"fix: {other}"
                    | None -> failtest "no fix step"

                    // The agent was told the type, and why its first output did not fit.
                    let prompts =
                        model.Requests
                        |> List.map Lem.Effects.HttpRequest.bodyText
                        |> String.concat "\n"

                    Expect.stringContains prompts "Classification" "the type's name in the prompt"
                    Expect.stringContains prompts "flaky" "its schema"
                    Expect.stringContains prompts "weird" "why the first did not fit"
                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase "workflows: nodes in environments of config, isolated ones laid over them (T304f)"
            <| fun () ->
                let p = repository "protocol-workflows-env"
                withoutKernel p

                let elsewhere =
                    IO.Path.Combine(IO.Path.GetDirectoryName p.Data |> nonNull, "elsewhere")

                IO.Directory.CreateDirectory elsewhere |> ignore
                IO.Directory.CreateDirectory p.Data |> ignore

                // Two specs: `box` (the project's directory, a variable of its own), `far` (another directory).
                let config =
                    Json.Object
                        [
                            "extensions",
                            Json.Object [ "disabled", Json.Array [ Json.String "lem.interpreter.bun-ts" ] ]
                            "environments",
                            Json.Object
                                [
                                    "box",
                                    Json.Object
                                        [
                                            "provider", Json.String "local"
                                            "transport", Json.String "in-process"
                                            "variables", Json.Object [ "LEM_BOX", Json.String "in-the-box" ]
                                        ]
                                    "far",
                                    Json.Object
                                        [
                                            "provider", Json.String "local"
                                            "transport", Json.String "in-process"
                                            "workspace", Json.Object [ "path", Json.String elsewhere ]
                                        ]
                                ]
                        ]

                // Two specs: `box` (the project's directory, a variable of its own), `far` (another directory).
                IO.File.WriteAllText((HostPaths.under p.Data).Config, Json.serialize config)

                let workflow =
                    match
                        Json.parse (
                            portable
                                """{"name":"envs","inputs":{"names":{"type":"array","default":["a","b"]}},"nodes":{
  "plain":{"run": __PLAIN__},
  "boxed":{"run": __BOXED__,"env":"box"},
  "far":{"run": __FAR__,"env":"far"},
  "copy":{"run": __COPY__,"env":"box","isolation":"worktree"},
  "each":{"env":"box","fanOut":{"items":"${{ inputs.names }}","node":{"run": __EACH__},"result":"${{ body.stdout }}"}}},
  "result":{"plain":"${{ plain.stdout }}","boxed":"${{ boxed.stdout }}","far":"${{ far.stdout }}","each":"${{ each }}"}}"""
                                [
                                    "__EACH__", "echo ${{ item }} $LEM_BOX", "\"${{ item }} $env:LEM_BOX\""
                                    "__COPY__", "echo $LEM_BOX > boxed.txt", "$env:LEM_BOX | Set-Content boxed.txt"
                                    "__FAR__",
                                    "pwd && echo far > far.txt",
                                    "(Get-Location).Path; 'far' | Set-Content far.txt"
                                    "__BOXED__", "echo $LEM_BOX", "$env:LEM_BOX"
                                    "__PLAIN__",
                                    "echo ${LEM_BOX:-none}",
                                    "if ($env:LEM_BOX) { $env:LEM_BOX } else { 'none' }"
                                ]
                        )
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let unknown =
                        match Json.parse """{"name":"x","nodes":{"a":{"run":"true","env":"nowhere"}}}""" with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let refused =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w0"
                                Workflow = unknown
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    match (settle c refused.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "no environment spec nowhere" "an unknown environment"
                    | other -> failtest $"{other}"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal
                            (Json.tryField "plain" output)
                            (Some(Json.String "none"))
                            "the workspace's environment"

                        Expect.equal (Json.tryField "boxed" output) (Some(Json.String "in-the-box")) "box's variable"

                        (match Json.tryField "far" output with
                         // macOS: pwd answers /private/var/… for /var/…
                         | Some(Json.String far) -> Expect.isTrue (far.EndsWith elsewhere) $"far's directory: {far}"
                         | other -> failtest $"far: {other}")

                        Expect.equal
                            (Json.tryField "each" output)
                            (Some(Json.Array [ Json.String "a in-the-box"; Json.String "b in-the-box" ]))
                            "a fan-out's items in its environment"
                    | other -> failtest $"{other}"

                    Expect.equal
                        ((IO.File.ReadAllText(IO.Path.Combine(elsewhere, "far.txt"))).Replace("\r\n", "\n"))
                        "far\n"
                        "far's changes stay there"

                    Expect.isFalse (IO.File.Exists(p.File "far.txt")) "not in the workspace"
                    Expect.equal (p.Read "boxed.txt") "in-the-box\n" "the copy was box's environment, merged back"

                    let envSteps =
                        state.Steps
                        |> List.filter (fun s -> s.Kind = "env")
                        |> List.map _.Id
                        |> List.sort

                    Expect.equal envSteps [ "boxed/env"; "copy/env"; "each/env"; "far/env" ] "an env step per node"
                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: wait gates: a timer, an approval across a restart answered with run/answer, a timeout, a denial (T306a)"
            <| fun () ->
                let p = place "protocol-workflows-gates"
                withoutKernel p
                let opts = options p (Model()) [ "model.role.main", Json.String modelId ]

                // Answers a run's approval gate once its request exists (the gate's step waits first, then asks).
                let answer (c: Client) (run: string) (gate: string option) (approve: bool) (reason: string option) =
                    let asked () =
                        (c.Call(GrantsProtocol.pending, ())).Requests
                        |> List.exists (fun r -> r.Action.Value = "workflow.approval" && r.Context.Run = Some run)

                    let deadline = DateTime.UtcNow.AddSeconds 60.0

                    while not (asked ()) && DateTime.UtcNow < deadline do
                        Thread.Sleep 20

                    c.Call(
                        ClientProtocol.runAnswer,
                        {
                            Run = run
                            Gate = gate
                            Approve = approve
                            Reason = reason
                        }
                    )

                // Polls a run (answering nothing) until `ready` holds of its state.
                let until
                    (c: Client)
                    (run: string)
                    (what: string)
                    (ready: Lem.Runs.RunState -> bool)
                    : Lem.Runs.RunState =
                    let deadline = DateTime.UtcNow.AddSeconds 60.0
                    let mutable found = None

                    while found.IsNone do
                        let view = c.Call(ClientProtocol.runGet, { Run = run })

                        if ready view.State then
                            found <- Some view.State
                        elif DateTime.UtcNow > deadline then
                            let steps =
                                view.State.Steps
                                |> List.map (fun s -> $"{s.Id} {s.Status}")
                                |> String.concat "; "

                            failtest $"{what}: {view.State.Status}; {steps}"
                        else
                            Thread.Sleep 50

                    found.Value

                let waiting (id: string) (state: Lem.Runs.RunState) =
                    state.Steps
                    |> List.exists (fun s ->
                        s.Id = id
                        && (match s.Status with
                            | Lem.Runs.StepStatus.Waiting _ -> true
                            | _ -> false))

                let ended (state: Lem.Runs.RunState) =
                    match state.Status with
                    | Lem.Runs.RunStatus.Ended _ -> true
                    | _ -> false

                let workflow =
                    match
                        Json.parse
                            """{"name":"ship","inputs":{"what":{"type":"string","default":"it"}},"nodes":{
  "pause":{"wait":{"seconds":1}},
  "approve":{"wait":{"approval":"Ship ${{ inputs.what }}?"},"needs":"pause"},
  "ship":{"run":"echo shipped","when":"approve.approved"},
  "hold":{"run":"echo held","when":"approve.approved == false"},
  "late":{"wait":{"approval":"Anyone?","timeout":1},"needs":"approve"}},
  "result":{"approved":"${{ approve.approved }}","ship":"${{ ship.stdout }}","late":"${{ late.timedOut }}","paused":"${{ pause.until }}"}}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start opts

                let run =
                    try
                        let c = embedded h

                        let entry =
                            c.Call(
                                ClientProtocol.workflowStart,
                                {
                                    Key = "w1"
                                    Workflow = workflow
                                    Inputs = Json.Object []
                                    Session = None
                                }
                            )

                        let state = until c entry.Run "the approval gate waits" (waiting "approve")

                        match state.Steps |> List.tryFind (fun s -> s.Id = "approve") with
                        | Some step -> Expect.stringContains (string step.Status) "Ship it?" "why it waits"
                        | None -> failtest "no gate"

                        let asked () =
                            (c.Call(GrantsProtocol.pending, ())).Requests
                            |> List.exists (fun r ->
                                r.Action.Value = "workflow.approval"
                                && r.Summary = "Ship it?"
                                && r.Resource = "ship/approve")

                        let deadline = DateTime.UtcNow.AddSeconds 30.0

                        while not (asked ()) && DateTime.UtcNow < deadline do
                            Thread.Sleep 20

                        Expect.isTrue (asked ()) "a person is asked"

                        c.Close()
                        entry.Run
                    finally
                        stop h

                // The host stopped while the gate waited: it waits again, and the answer opens it.
                let h = start opts

                try
                    let c = embedded h
                    until c run "the gate waits after the restart" (waiting "approve") |> ignore

                    // The host asks again when it starts (Gates.resume): wait for the request before answering.
                    let reasked () =
                        (c.Call(GrantsProtocol.pending, ())).Requests
                        |> List.exists (fun r -> r.Action.Value = "workflow.approval" && r.Context.Run = Some run)

                    let deadline = DateTime.UtcNow.AddSeconds 60.0

                    while not (reasked ()) && DateTime.UtcNow < deadline do
                        Thread.Sleep 20

                    Expect.isTrue (reasked ()) "asked again after the restart"

                    let answered = answer c run (Some "approve") true None

                    Expect.stringStarts answered "" "the request answered"
                    let state = until c run "the run ends" ended

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "approved" output) (Some(Json.Bool true)) "approved"
                        Expect.equal (Json.tryField "ship" output) (Some(Json.String "shipped")) "the approved branch"
                        Expect.equal (Json.tryField "late" output) (Some(Json.Bool true)) "nobody answered in time"

                        match Json.tryField "paused" output with
                        | Some(Json.String at) -> Expect.stringEnds at "Z" "the timer's end"
                        | other -> failtest $"paused: {other}"
                    | other -> failtest $"{other}"

                    Expect.isEmpty (c.Call(GrantsProtocol.pending, ())).Requests "the timed-out request was withdrawn"
                    workflowReplays h run

                    // A denial: the other branch, with the reason.
                    let denied =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w2"
                                Workflow = workflow
                                Inputs = Json.Object [ "what", Json.String "v2" ]
                                Session = None
                            }
                        )

                    until c denied.Run "the second gate waits" (waiting "approve") |> ignore

                    answer c denied.Run None false (Some "not today") |> ignore

                    let state = until c denied.Run "the second run ends" ended

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "approved" output) (Some(Json.Bool false)) "denied"
                    | other -> failtest $"{other}"

                    match state.Steps |> List.tryFind (fun s -> s.Id = "hold") with
                    | Some step -> Expect.stringContains (string step.Status) "held" "the other branch ran"
                    | None -> failtest "no hold"

                    match Lem.Runs.Run.output "approve" state with
                    | Some value ->
                        match Json.tryField "reason" value with
                        | Some(Json.String reason) ->
                            Expect.stringContains reason "not today" "the reason"
                            Expect.stringContains reason "denied by" "and who denied it"
                        | other -> failtest $"reason: {other}"
                    | None -> failtest "no approve output"

                    c.Close()
                finally
                    stop h

            testCase "workflows: an isolated node in a workspace reached through a symbolic link (macOS's /var)"
            <| fun () ->
                if OperatingSystem.IsWindows() then
                    skiptest "symbolic links need privileges on Windows"

                let real = repository "protocol-workflows-symlink"
                withoutKernel real
                // A directory above the workspace is a link (as macOS's /var is /private/var): git answers with
                // the real path, the host knows the workspace through the link.
                let parent = IO.Path.GetDirectoryName real.Workspace |> nonNull
                let link = parent + "-link"
                IO.Directory.CreateSymbolicLink(link, parent) |> ignore

                let p =
                    { real with
                        Workspace = IO.Path.Combine(link, IO.Path.GetFileName real.Workspace)
                    }

                let workflow =
                    match
                        Json.parse
                            """{"name":"linked","nodes":{"make":{"run":"echo made > made.txt","isolation":"worktree"}}}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    match (settle c entry.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
                    | other -> failtest $"{other}"

                    Expect.equal ((real.Read "made.txt").Trim()) "made" "made in the copy, merged back"
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: safe outputs: agents ask, the run keeps max, then validate, preview, staged, approval, apply once; replayed (T405)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                // A test applier for forge.test: what it applied, once per key.
                let applied = Collections.Concurrent.ConcurrentDictionary<string, Json>()
                let calls = Collections.Concurrent.ConcurrentQueue<string>()

                let applier: SafeOutputApplier =
                    {
                        Description = "a test forge"
                        Kinds = [ "create-issue"; "add-comment"; "create-pull-request" ]
                        Targets = [ "forge.test/**" ]
                        Validate =
                            fun call ->
                                calls.Enqueue("validate " + call.Kind)
                                Eff.ret (Ok [])
                        Preview =
                            fun call ->
                                calls.Enqueue("preview " + call.Kind)
                                Eff.ret (Ok $"### {call.Kind} in {call.Target}")
                        Apply =
                            fun call ->
                                calls.Enqueue("apply " + call.Kind)

                                let value =
                                    applied.GetOrAdd(
                                        call.Key,
                                        fun _ ->
                                            match call.Kind with
                                            | "create-issue" ->
                                                Json.Object
                                                    [
                                                        "number", Json.int 7
                                                        "url", Json.String "https://forge.test/acme/app/issues/7"
                                                    ]
                                            | _ ->
                                                Json.Object
                                                    [ "url", Json.String "https://forge.test/acme/app/issues/7#c1" ]
                                    )

                                Eff.ret (Ok value)
                    }

                let forge: Extension =
                    {
                        Manifest =
                            { Manifest.create "tests.forge" "1.0.0" Runtimes.Native with
                                Contributions = [ Declare.contribution SafeOutputAppliers.contributionType "forge" ]
                            }
                        Activate =
                            Eff.ret (
                                Activation.create
                                    [ Contribution.create SafeOutputAppliers.contributionType "forge" applier ]
                                    []
                            )
                    }

                let p = place "protocol-workflows-outputs"
                let model = Model()

                model.AddAll
                    [
                        $"// intent: report the bug\nawait {g}.outputs.createIssue({{ title: \"A bug\", body: \"It breaks.\" }})\nawait {g}.outputs.createIssue({{ title: \"A bug\", body: \"It breaks.\" }})\nlet refused = \"\"\ntry {{ await {g}.outputs.createIssue({{ title: \"Another\" }}) }} catch (e) {{ refused = String(e) }}\nawait {g}.outputs.addComment({{ number: 7, body: \"Seen again.\" }})\nawait {g}.outputs.createPullRequest({{ title: \"Fix it\" }})\nawait {g}.finish({{ kind: \"done\", summary: \"reported; \" + refused }})"
                    ]

                let workflow =
                    match
                        Json.parse
                            """{"name":"report",
  "outputs":{
    "create-issue":{"target":"forge.test/acme/app"},
    "add-comment":{"target":"forge.test/acme/app","approval":true},
    "create-pull-request":{"target":"forge.test/acme/app","staged":true}},
  "nodes":{"report":{"agent":"implementer","input":"Report the bug"}},
  "result":"${{ report.summary }}"}"""
                    with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                let h =
                    start
                        { options p model [ "model.role.main", Json.String modelId ] with
                            Extensions = [ Candidate.create Source.Builtin (Package.Native forge) ]
                        }

                try
                    let c = embedded h

                    // No applier serves the target: the run fails before any node runs.
                    let nowhere =
                        match
                            Json.parse
                                """{"name":"n","outputs":{"create-issue":{"target":"nowhere.example/a/b"}},"nodes":{"x":{"run":"echo ran"}}}"""
                        with
                        | Ok json -> json
                        | Error e -> failtest $"{e}"

                    let refused =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w0"
                                Workflow = nowhere
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    let refusedState = settle c refused.Run

                    match refusedState.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "no safe-output applier serves nowhere.example/a/b" "no applier"
                    | other -> failtest $"{other}"

                    Expect.isFalse (refusedState.Steps |> List.exists (fun s -> s.Id = "x")) "before any node ran"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = workflow
                                Inputs = Json.Object []
                                Session = None
                            }
                        )

                    // The approval is a person's, once: answered as the TUI would.
                    let deadline = DateTime.UtcNow.AddSeconds 120.0
                    let mutable answered = false

                    while not answered do
                        if DateTime.UtcNow > deadline then
                            let view = c.Call(ClientProtocol.runGet, { Run = entry.Run })

                            let steps =
                                view.State.Steps
                                |> List.map (fun s -> $"{s.Id} {s.Status}")
                                |> String.concat "; "

                            failtest $"no approval was asked: {view.State.Status}; {steps}"

                        let pending = (c.Call(GrantsProtocol.pending, ())).Requests

                        // The agent's own requests (its kernel, its commands), answered as `settle` does.
                        for other in pending |> List.filter (fun r -> r.Action.Value <> "safeOutput.apply") do
                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = other.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Host
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                        match pending |> List.tryFind (fun r -> r.Action.Value = "safeOutput.apply") with
                        | Some request ->
                            Expect.equal request.Resource "add-comment/forge.test/acme/app" "what it approves"

                            c.Call(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = ScopeChoice.Once
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                            answered <- true
                        | None -> Thread.Sleep 20

                    let state = settle c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(Json.String summary, evidence)) ->
                        Expect.stringContains summary "at most 1 create-issue" "the second issue was refused: max"

                        let outputs =
                            evidence |> List.filter (fun e -> e.Kind = "safe-output") |> List.map _.Summary

                        Expect.contains
                            outputs
                            "create-issue #1 to forge.test/acme/app: applied https://forge.test/acme/app/issues/7"
                            "the issue"

                        Expect.exists
                            outputs
                            (fun s -> s.StartsWith "add-comment #1 to forge.test/acme/app: applied")
                            "the approved comment"

                        Expect.contains
                            outputs
                            "create-pull-request #1 to forge.test/acme/app: staged, not applied"
                            "staged"
                    | other -> failtest $"{other}"

                    let steps = state.Steps |> List.map _.Id
                    Expect.contains steps "outputs/create-issue/1" "the intent, recorded in the run"

                    Expect.isFalse
                        (List.contains "outputs/create-issue/2" steps)
                        "one issue: max 1, the same intent twice is one"

                    Expect.contains steps "outputs/add-comment/1/approve" "an approval gate"

                    let called = List.ofSeq calls

                    Expect.equal
                        (called |> List.filter (fun s -> s.StartsWith "apply") |> List.sort)
                        [ "apply add-comment"; "apply create-issue" ]
                        "applied once each; the staged one not"

                    Expect.equal (called |> List.filter (fun s -> s.StartsWith "validate")).Length 3 "each validated"

                    let pendingGrant =
                        (c.Call(GrantsProtocol.pending, ())).Requests
                        |> List.exists (fun r -> r.Action.Value = "safeOutput.apply")

                    Expect.isFalse pendingGrant "the approval was answered"
                    workflowReplays h entry.Run

                    Expect.equal
                        (calls |> Seq.filter (fun s -> s.StartsWith "apply") |> Seq.length)
                        2
                        "replay applies nothing"

                    c.Close()
                finally
                    stop h

            testCase
                "workflows: plain TypeScript code in the deterministic worker: steps, side by side, a failure caught, an approval; Date.now refused; replayed (T403)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows-typescript"
                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                let script (code: string) =
                    Json.Object
                        [
                            "name", Json.String "greet"
                            "inputs", Json.Object [ "who", Json.String "string" ]
                            "script", Json.Object [ "language", Json.String "typescript"; "code", Json.String code ]
                        ]

                try
                    let c = embedded h

                    let code =
                        """export const workflow = { name: "greet", inputs: { who: "string" } }

export default async (lem: any, inputs: { who: string }) => {
  const hello = await lem.run(`echo "hello ${inputs.who}"`)
  const [a, b] = await lem.all([lem.run("echo a", { id: "a" }), lem.run("echo b", { id: "b" })])
  let failed = ""
  try {
    await lem.run("exit 3")
  } catch (e) {
    failed = String(e)
  }
  const gate = await lem.approval("Ship it?")
  return { hello: hello.stdout.trim(), both: a.stdout.trim() + b.stdout.trim(), failed, approved: gate.approved }
}
"""

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w1"
                                Workflow = script code
                                Inputs = Json.Object [ "who", Json.String "world" ]
                                Session = None
                            }
                        )

                    let state = settleIn 300.0 c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        let field name =
                            Json.tryField name output |> Option.defaultValue Json.Null

                        Expect.equal (field "hello") (Json.String "hello world") "a command's value"
                        Expect.equal (field "both") (Json.String "ab") "two steps side by side"

                        match field "failed" with
                        | Json.String failed -> Expect.stringContains failed "exit code 3" "a failure the code caught"
                        | other -> failtest $"failed: {other}"

                        Expect.equal (field "approved") (Json.Bool true) "the approval"
                    | other ->
                        let steps =
                            state.Steps |> List.map (fun s -> $"{s.Id} {s.Status}") |> String.concat "; "

                        failtest $"{other}; {steps}"

                    let ids = state.Steps |> List.map _.Id

                    for id in [ "s1"; "a"; "b"; "s2"; "s3"; "s1/call"; "a/call" ] do
                        Expect.contains ids id $"step {id}"

                    match Lem.Runs.Run.output "b/call" state with
                    | Some call -> Expect.equal (Json.tryField "after" call) (Some(Json.Array [])) "b started beside a"
                    | None -> failtest "no b/call"

                    match Lem.Runs.Run.output "a/call" state with
                    | Some call ->
                        Expect.equal (Json.tryField "after" call) (Some(Json.Array [ Json.String "s1" ])) "a after s1"
                    | None -> failtest "no a/call"

                    workflowReplays h entry.Run

                    // What would differ on replay is refused.
                    let clock =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "w2"
                                Workflow =
                                    script
                                        "export const workflow = { name: \"t\" }\nexport default async () => Date.now()\n"
                                Inputs = Json.Object [ "who", Json.String "x" ]
                                Session = None
                            }
                        )

                    match (settleIn 120.0 c clock.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "is not available in a workflow" "Date.now() refused"
                    | other -> failtest $"{other}"

                    c.Close()
                finally
                    stop h

            testCase
                "workflows: a TypeScript workflow of the catalog calls one by name; a restart while its code waits runs no finished step again (T403)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows-typescript-catalog"
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "greet.json"),
                    """{"name":"greet","inputs":{"who":"string"},"nodes":{"say":{"run":"echo \"hello ${{ inputs.who }}\""}},"result":"${{ say.stdout }}"}"""
                )

                // Counts its first step's runs in a file, then waits for a timer: the host stops meanwhile.
                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "pipeline.ts"),
                    """export const workflow = {
  name: "pipeline",
  description: "A plain-code pipeline",
  inputs: { who: "string" },
}

export default async (lem: any, inputs: { who: string }) => {
  await lem.run("echo once >> count.txt", { id: "count" })
  const greeting = await lem.workflow("greet", { who: inputs.who })
  await lem.timer(2)
  return String(greeting).trim()
}
"""
                )

                let opts = options p (Model()) [ "model.role.main", Json.String modelId ]
                let h = start opts

                let run =
                    try
                        let c = embedded h
                        let catalog = c.Call(ClientProtocol.workflowList, ())

                        match catalog.Workflows |> List.tryFind (fun w -> w.Name = "pipeline") with
                        | Some pipeline ->
                            Expect.equal pipeline.Description (Some "A plain-code pipeline") "its metadata"
                            Expect.equal (pipeline.Inputs |> List.map _.Name) [ "who" ] "its inputs"
                        | None -> failtest $"{catalog.Workflows |> List.map _.Name}"

                        let entry =
                            c.Call(
                                ClientProtocol.workflowStart,
                                {
                                    Key = "w1"
                                    Workflow = Json.String "pipeline"
                                    Inputs = Json.Object [ "who", Json.String "ts" ]
                                    Session = None
                                }
                            )

                        // Until the timer waits: the steps before it are done.
                        let deadline = DateTime.UtcNow.AddSeconds 120.0
                        let mutable waiting = false

                        while not waiting do
                            if DateTime.UtcNow > deadline then
                                failtest "the timer never waited"

                            for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                                c.Call(
                                    GrantsProtocol.answer,
                                    {
                                        Request = request.Id
                                        Answer =
                                            {
                                                Effect = GrantEffect.Allow
                                                Scope = ScopeChoice.Host
                                                Resource = None
                                                Expires = None
                                                Reason = None
                                            }
                                    }
                                )
                                |> ignore

                            let view = c.Call(ClientProtocol.runGet, { Run = entry.Run })

                            waiting <-
                                view.State.Steps
                                |> List.exists (fun s ->
                                    s.Kind = "wait"
                                    && (match s.Status with
                                        | Lem.Runs.StepStatus.Waiting _ -> true
                                        | _ -> false))

                            Thread.Sleep 50

                        c.Close()
                        entry.Run
                    finally
                        stop h

                let h = start opts

                try
                    let c = embedded h
                    let state = settleIn 120.0 c run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal output (Json.String "hello ts") "the sub workflow's value, after the restart"
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "count.txt") "once\n" "the finished step did not run again"
                    workflowReplays h run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: lem.workflow.run from a session's cell: asked once a session, run in the worker, its value back (T403)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflow-run"
                let model = Model()

                let cell (text: string) =
                    $"// intent: write a workflow\nconst r = await {g}.workflow.run(\"return (await lem.run(\\\"echo {text}\\\")).stdout.trim()\")\nawait {g}.finish({{ kind: \"done\", summary: \"workflow said \" + r.output }})"

                model.AddAll [ cell "hi"; cell "again" ]
                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let asked = ResizeArray<string>()

                    // Answers what is asked as a person would: the host's scope where offered, else the session.
                    let answerAll () =
                        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                            asked.Add request.Action.Value

                            let scope =
                                if List.contains ScopeKind.Host request.Offer then
                                    ScopeChoice.Host
                                elif List.contains ScopeKind.Session request.Offer then
                                    ScopeChoice.Session
                                else
                                    ScopeChoice.Once

                            c.Try(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = scope
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                    let creating =
                        Eff.run
                            (clientEnv CancellationToken.None)
                            (Rpc.call c.Peer ClientProtocol.create { Session = Some "s1"; Title = None })

                    let deadline = DateTime.UtcNow.AddSeconds 300.0

                    while not creating.IsCompleted && DateTime.UtcNow < deadline do
                        answerAll ()
                        Thread.Sleep 20

                    c.Subscribe("s1", 0L)

                    let turn (n: int) (key: string) (expected: string) =
                        c.Call(
                            ClientProtocol.prompt,
                            {
                                Session = "s1"
                                Key = key
                                Text = "Write a workflow"
                                Mode = PromptMode.Steer
                            }
                        )
                        |> ignore

                        let ended (notice: SessionNotice) =
                            match notice.Item with
                            | Feed.Next { Event = Event.TurnEnded(t, _, _) } -> t = n
                            | _ -> false

                        let deadline = DateTime.UtcNow.AddSeconds 180.0

                        while not (c.Events |> Seq.exists ended) && DateTime.UtcNow < deadline do
                            answerAll ()
                            Thread.Sleep 20

                        match (c.WaitFor ended).Item with
                        | Feed.Next {
                                        Event = Event.TurnEnded(_, TurnEnd.Completed(TurnResult.Done(summary, _, _)), _)
                                    } -> Expect.equal summary expected "the workflow's value reached the cell"
                        | other -> failtest $"{other}"

                    turn 1 "p1" "workflow said hi"
                    Expect.equal (asked |> Seq.filter ((=) "workflow.run") |> Seq.length) 1 "asked before it ran"
                    turn 2 "p2" "workflow said again"
                    Expect.equal (asked |> Seq.filter ((=) "workflow.run") |> Seq.length) 1 "not again in the session"

                    let workflows =
                        c.Call(ClientProtocol.runList, ())
                        |> List.filter (fun r -> r.Entry.Kind = "workflow")

                    Expect.equal (workflows |> List.map _.Status) [ "complete"; "complete" ] "two workflow runs"
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: lem.notify in a cell's workflow notes its run and reaches the session at its next step, without a turn of its own (T304j)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflow-notify"
                let model = Model()

                model.AddAll
                    [
                        $"// intent: run a workflow that reports progress\nconst r = await {g}.workflow.run(\"await lem.notify(\\\"halfway\\\"); return \\\"ok\\\"\")\nconsole.log(r.output)"
                        $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"noted\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let answerAll () =
                        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                            let scope =
                                if List.contains ScopeKind.Host request.Offer then
                                    ScopeChoice.Host
                                elif List.contains ScopeKind.Session request.Offer then
                                    ScopeChoice.Session
                                else
                                    ScopeChoice.Once

                            c.Try(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = scope
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                    let creating =
                        Eff.run
                            (clientEnv CancellationToken.None)
                            (Rpc.call c.Peer ClientProtocol.create { Session = Some "s1"; Title = None })

                    let deadline = DateTime.UtcNow.AddSeconds 300.0

                    while not creating.IsCompleted && DateTime.UtcNow < deadline do
                        answerAll ()
                        Thread.Sleep 20

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Run a workflow"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    let ended (notice: SessionNotice) =
                        match notice.Item with
                        | Feed.Next { Event = Event.TurnEnded(1, _, _) } -> true
                        | _ -> false

                    let deadline = DateTime.UtcNow.AddSeconds 180.0

                    while not (c.Events |> Seq.exists ended) && DateTime.UtcNow < deadline do
                        answerAll ()
                        Thread.Sleep 20

                    match (c.WaitFor ended).Item with
                    | Feed.Next {
                                    Event = Event.TurnEnded(_, TurnEnd.Completed(TurnResult.Done(summary, _, _)), _)
                                } -> Expect.equal summary "noted" "the turn went on to its end"
                    | other -> failtest $"{other}"

                    // The run: linked to the session, its latest note listed, the note's step in its timeline.
                    let run =
                        match
                            c.Call(ClientProtocol.runList, ())
                            |> List.filter (fun r -> r.Entry.Kind = "workflow")
                        with
                        | [ listed ] ->
                            Expect.equal listed.Entry.Session (Some "s1") "linked to the session that started it"
                            Expect.equal listed.Note (Some "halfway") "run/list shows its latest note"
                            listed.Entry.Run
                        | other -> failtest $"one workflow run: {other}"

                    let state =
                        (waitFor
                            60.0
                            (Eff.run (Host.within h CancellationToken.None) (Lem.Runs.Host.RunHost.state h.Runs run)))
                            .State

                    Expect.equal state.Note (Some "halfway") "the run's note"

                    Expect.equal
                        (Lem.Runs.RunTimeline.rows (fun _ -> None) Set.empty state
                         |> List.filter (fun r -> r.Kind = "notify")
                         |> List.map _.Label)
                        [ "halfway" ]
                        "a durable step of its own"

                    // The session: told once, as a passive input delivered at the turn's next step.
                    let noted =
                        c.Events
                        |> Seq.choose (fun notice ->
                            match notice.Item with
                            | Feed.Next { Event = Event.RunNoted input } -> Some input
                            | _ -> None)
                        |> List.ofSeq

                    match noted with
                    | [ input ] ->
                        Expect.equal input.Content (InputContent.RunNoted(run, "halfway")) "the note"

                        let delivered =
                            c.Events
                            |> Seq.exists (fun notice ->
                                match notice.Item with
                                | Feed.Next {
                                                Event = Event.InputsDelivered(1, _, inputs)
                                            } -> List.contains input.Id inputs
                                | _ -> false)

                        Expect.isTrue delivered "delivered at the turn's next step"
                    | other -> failtest $"told once: {other}"

                    let turns =
                        c.Events
                        |> Seq.filter (fun notice ->
                            match notice.Item with
                            | Feed.Next { Event = Event.TurnStarted _ } -> true
                            | _ -> false)
                        |> Seq.length

                    Expect.equal turns 1 "a note starts no turn"
                    workflowReplays h run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: a cell whose wall time runs out while lem.workflow.run waits is stopped; the run goes on and its end starts the next turn (T304k)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflow-wall-time"
                let model = Model()

                model.AddAll
                    [
                        $"// intent: run a slow workflow\nconst r = await {g}.workflow.run(\"await lem.run(\\\"sleep 6\\\"); return \\\"slept\\\"\")\nconsole.log(r.output)"
                        $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"left it running\" }})"
                        $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"saw it end\" }})"
                    ]

                let h =
                    start (
                        options p model [ "model.role.main", Json.String modelId; "codeact.cell.wallMs", Json.int 2500 ]
                    )

                try
                    let c = embedded h

                    let answerAll () =
                        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                            let scope =
                                if List.contains ScopeKind.Host request.Offer then
                                    ScopeChoice.Host
                                elif List.contains ScopeKind.Session request.Offer then
                                    ScopeChoice.Session
                                else
                                    ScopeChoice.Once

                            c.Try(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope = scope
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                    let creating =
                        Eff.run
                            (clientEnv CancellationToken.None)
                            (Rpc.call c.Peer ClientProtocol.create { Session = Some "s1"; Title = None })

                    let deadline = DateTime.UtcNow.AddSeconds 300.0

                    while not creating.IsCompleted && DateTime.UtcNow < deadline do
                        answerAll ()
                        Thread.Sleep 20

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Run a slow workflow"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    let endedTurn (turn: int) (notice: SessionNotice) =
                        match notice.Item with
                        | Feed.Next { Event = Event.TurnEnded(t, _, _) } -> t = turn
                        | _ -> false

                    let deadline = DateTime.UtcNow.AddSeconds 240.0

                    while not (c.Events |> Seq.exists (endedTurn 2)) && DateTime.UtcNow < deadline do
                        answerAll ()
                        Thread.Sleep 20

                    let summaries =
                        c.Events
                        |> Seq.choose (fun notice ->
                            match notice.Item with
                            | Feed.Next {
                                            Event = Event.TurnEnded(_,
                                                                    TurnEnd.Completed(TurnResult.Done(summary, _, _)),
                                                                    _)
                                        } -> Some summary
                            | _ -> None)
                        |> List.ofSeq

                    Expect.equal summaries [ "left it running"; "saw it end" ] "two turns: the second one woken"

                    let run =
                        match
                            c.Call(ClientProtocol.runList, ())
                            |> List.filter (fun r -> r.Entry.Kind = "workflow")
                        with
                        | [ listed ] ->
                            Expect.equal listed.Entry.Session (Some "s1") "linked to the session"
                            Expect.equal listed.Status "complete" "the run completed anyway"
                            listed.Entry.Run
                        | other -> failtest $"one workflow run: {other}"

                    // The first request after the cell: its receipt says the wall time ran out and names the run.
                    let bodies = model.Requests |> List.map Lem.Effects.HttpRequest.bodyText

                    Expect.isTrue
                        (bodies
                         |> List.exists (fun body -> body.Contains "wall time" && body.Contains run))
                        "the receipt names the run"

                    // The session: watched the run, told once of its end, which started turn 2.
                    let notices =
                        c.Events
                        |> Seq.choose (fun notice ->
                            match notice.Item with
                            | Feed.Next { Event = Event.RunEndNotified input } -> Some input
                            | _ -> None)
                        |> List.ofSeq

                    match notices with
                    | [ input ] ->
                        match input.Content with
                        | InputContent.RunEnded(ended, how, summary) ->
                            Expect.equal ended run "the run"
                            Expect.equal how "completed" "how"
                            Expect.stringContains summary "slept" "its output"
                        | other -> failtest $"{other}"

                        let started =
                            c.Events
                            |> Seq.exists (fun notice ->
                                match notice.Item with
                                | Feed.Next {
                                                Event = Event.TurnStarted(2, inputs, _, _)
                                            } -> List.contains input.Id inputs
                                | _ -> false)

                        Expect.isTrue started "the notice started turn 2"
                    | other -> failtest $"told once: {other}"

                    Expect.stringContains
                        (List.last bodies)
                        $"Run {run} ended: completed"
                        "turn 2's request carries the notice"

                    c.Close()
                finally
                    stop h

            testCase
                "agents: a run an agent's cell stopped waiting for is watched by the session the agent acts for; its end wakes no turn in the agent's session (T304k)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-agent-wall-time"

                IO.Directory.CreateDirectory(IO.Path.Combine(p.Data, "agents")) |> ignore

                IO.File.WriteAllText(
                    IO.Path.Combine(p.Data, "agents", "lead.md"),
                    "---\nname: lead\ndescription: Hands a task on to the implementer.\ninput: TaskRequest\noutput: TaskResult\n---\nHand the task on.\n"
                )

                let model = Model()

                let report summary =
                    $"// intent: report\nawait {g}.finish({{ kind: \"done\", summary: \"{summary}\", evidence: [{{ kind: \"output\", summary: \"TaskResult\", detail: {{ summary: \"{summary}\", evidence: [], changes: [] }} }}] }})"

                // s1 asks the lead; the lead's cell (wall time 6 s) asks the implementer, whose cell takes
                // 15 s; the lead's cell is stopped, the lead finishes, s1 finishes; the implementer's run
                // ends later, and s1 (the session the lead acts for) is told.
                model.Add
                    $"// intent: ask the lead\nconst r = await {g}.agents.lead({{ task: \"Do it\" }})\nr.output.summary"

                model.AddTimed(
                    $"// intent: hand it on\nconst r = await {g}.agents.implementer({{ task: \"Do it slowly\" }})\nr.output.summary",
                    6000
                )

                model.Add $"// intent: work slowly\nawait new Promise((resolve) => setTimeout(resolve, 15000))"
                model.Add(report "left the implementer running")

                model.Add
                    $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"the lead left it running\" }})"

                model.Add(report "did it slowly")
                model.Add $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"saw it end\" }})"

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let answerAll () =
                        for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                            c.Try(
                                GrantsProtocol.answer,
                                {
                                    Request = request.Id
                                    Answer =
                                        {
                                            Effect = GrantEffect.Allow
                                            Scope =
                                                (if List.contains ScopeKind.Host request.Offer then
                                                     ScopeChoice.Host
                                                 elif List.contains ScopeKind.Session request.Offer then
                                                     ScopeChoice.Session
                                                 else
                                                     ScopeChoice.Once)
                                            Resource = None
                                            Expires = None
                                            Reason = None
                                        }
                                }
                            )
                            |> ignore

                    let creating =
                        Eff.run
                            (clientEnv CancellationToken.None)
                            (Rpc.call c.Peer ClientProtocol.create { Session = Some "s1"; Title = None })

                    let deadline = DateTime.UtcNow.AddSeconds 300.0

                    while not creating.IsCompleted && DateTime.UtcNow < deadline do
                        answerAll ()
                        Thread.Sleep 20

                    c.Subscribe("s1", 0L)

                    c.Call(
                        ClientProtocol.prompt,
                        {
                            Session = "s1"
                            Key = "p1"
                            Text = "Ask the lead"
                            Mode = PromptMode.Steer
                        }
                    )
                    |> ignore

                    let endedTurn (turn: int) (notice: SessionNotice) =
                        match notice.Item with
                        | Feed.Next { Event = Event.TurnEnded(t, _, _) } -> t = turn
                        | _ -> false

                    let deadline = DateTime.UtcNow.AddSeconds 60.0

                    while not (c.Events |> Seq.exists (endedTurn 2)) && DateTime.UtcNow < deadline do
                        answerAll ()
                        Thread.Sleep 20

                    let summaries =
                        c.Events
                        |> Seq.choose (fun notice ->
                            match notice.Item with
                            | Feed.Next {
                                            Event = Event.TurnEnded(_,
                                                                    TurnEnd.Completed(TurnResult.Done(summary, _, _)),
                                                                    _)
                                        } -> Some summary
                            | _ -> None)
                        |> List.ofSeq

                    Expect.equal
                        summaries
                        [ "the lead left it running"; "saw it end" ]
                        "s1: two turns, the second woken by the implementer's end"

                    let lead =
                        match
                            c.Call(ClientProtocol.runList, ())
                            |> List.filter (fun r -> r.Entry.Kind = "agent")
                        with
                        | [ listed ] ->
                            Expect.equal listed.Status "complete" "the lead's invocation completed"
                            listed.Entry.Run
                        | other -> failtest $"one root agent run: {other}"

                    // s1 watched the implementer's run (a child of the lead's) and was told once of its end.
                    let implementer =
                        match
                            c.Events
                            |> Seq.choose (fun notice ->
                                match notice.Item with
                                | Feed.Next {
                                                Event = Event.RunEndNotified {
                                                                                 Content = InputContent.RunEnded(run,
                                                                                                                 how,
                                                                                                                 _)
                                                                             }
                                            } -> Some(run, how)
                                | _ -> None)
                            |> List.ofSeq
                        with
                        | [ run, how ] ->
                            Expect.equal how "completed" "how it ended"
                            Expect.notEqual run lead "not the lead's own run"
                            run
                        | other -> failtest $"s1 told once: {other}"

                    // The lead's session: one turn, nothing watched, never told; its receipt says who is.
                    let child = c.Call(ClientProtocol.get, { Session = lead })
                    Expect.equal child.State.Turns 1 "no turn after its invocation ended"
                    Expect.isEmpty child.State.WatchedRuns "the lead's session watches nothing"

                    Expect.isTrue
                        (model.Requests
                         |> List.map Lem.Effects.HttpRequest.bodyText
                         |> List.exists (fun body ->
                             body.Contains implementer && body.Contains "the session you act for is told"))
                        "the lead's receipt names the run and who is told"

                    let s1 = c.Call(ClientProtocol.get, { Session = "s1" })
                    Expect.isEmpty s1.State.WatchedRuns "told: no longer watched"
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: a TypeScript builder workflow is built in the worker: its graph known before it runs (T403b)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows-typescript-builder"
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "built.ts"),
                    """export const workflow = { name: "built", description: "Built", inputs: { who: "string", names: "array" } }

export function graph(w: any) {
  const hello = w.run("hello", `echo "hello ${w.inputs.who}"`)
  const after = w.run("after", `echo "code ${hello.exitCode}"`, { when: hello.exitCode.eq(0) })
  w.run("never", "echo never", { when: hello.exitCode.ne(0) })
  const each = w.fanOut("each", w.inputs.names, (b: any, item: any) => b.run("say", `echo "hi ${item}"`), { concurrency: 2 })
  return { after: after.stdout, each }
}
"""
                )

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "broken.ts"),
                    "export const workflow = { name: \"broken\" }\nexport function graph(w: any) { throw new Error(\"no graph\") }\n"
                )

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    // A person answers what is asked meanwhile (the worker's first start installs Bun).
                    let answering = new CancellationTokenSource()

                    let answerer =
                        Tasks.Task.Run(fun () ->
                            while not answering.IsCancellationRequested do
                                for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                                    c.Try(
                                        GrantsProtocol.answer,
                                        {
                                            Request = request.Id
                                            Answer =
                                                {
                                                    Effect = GrantEffect.Allow
                                                    Scope =
                                                        if List.contains ScopeKind.Host request.Offer then
                                                            ScopeChoice.Host
                                                        else
                                                            ScopeChoice.Once
                                                    Resource = None
                                                    Expires = None
                                                    Reason = None
                                                }
                                        }
                                    )
                                    |> ignore

                                Thread.Sleep 50)

                    let catalog = c.Call(ClientProtocol.workflowList, ())
                    let names = catalog.Workflows |> List.map _.Name
                    Expect.contains names "built" $"the builder workflow is in the catalog: {catalog}"
                    Expect.isFalse (List.contains "broken" names) "a builder that throws is not"

                    match catalog.Workflows |> List.tryFind (fun w -> w.Name = "built") with
                    | Some built -> Expect.equal (built.Inputs |> List.map _.Name) [ "who"; "names" ] "its inputs"
                    | None -> ()

                    // The graph is known before it runs: its nodes and their edges.
                    let plan =
                        c.Call(
                            ClientProtocol.workflowValidate,
                            {
                                Workflow = Json.String "built"
                                Inputs = None
                            }
                        )

                    Expect.isEmpty plan.Problems "it validates"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "b1"
                                Workflow = Json.String "built"
                                Inputs =
                                    Json.Object
                                        [
                                            "who", Json.String "builder"
                                            "names", Json.Array [ Json.String "ann"; Json.String "bob" ]
                                        ]
                                Session = None
                            }
                        )

                    let state = settleIn 180.0 c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal
                            (Json.tryField "after" output
                             |> Option.map (fun v ->
                                 match v with
                                 | Json.String s -> s.Trim()
                                 | other -> string other))
                            (Some "code 0")
                            "a template from another node, after it"

                        match Json.tryField "each" output with
                        | Some(Json.Array items) -> Expect.equal items.Length 2 "the fan-out over an input"
                        | other -> failtest $"each: {other}"
                    | other -> failtest $"{other}"

                    match state.Steps |> List.tryFind (fun s -> s.Id = "never") with
                    | Some step -> Expect.stringContains (string step.Status) "skipped" "the condition held false"
                    | None -> failtest "no never step"

                    match Json.tryField "workflow" state.Input |> Option.bind (Json.tryField "nodes") with
                    | Some(Json.Object nodes) ->
                        Expect.equal
                            (nodes |> List.map fst |> List.sort)
                            [ "after"; "each"; "hello"; "never" ]
                            "its nodes, in the IR"

                        Expect.equal
                            (nodes |> List.find (fun (k, _) -> k = "after") |> snd |> Json.tryField "when")
                            (Some(Json.String "(hello.exitCode == 0)"))
                            "a condition as an expression"
                    | other -> failtest $"{other}"

                    workflowReplays h entry.Run
                    answering.Cancel()
                    answerer.Wait(TimeSpan.FromSeconds 10.0) |> ignore
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: script nodes (inline TypeScript) are typed, journaled and replayed; w.script in builders (T407c)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = place "protocol-workflows-script-nodes"
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore

                // A builder's script node: the function's text is the node's code.
                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "lines.ts"),
                    """export const workflow = { name: "lines", inputs: { text: "string" } }

export function graph(w: any) {
  const count = w.script("count", w.inputs.text, (s: string) => s.split(",").length, { output: { type: "integer" } })
  return { count }
}
"""
                )

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                let started (c: Client) (key: string) (workflow: Json) =
                    c.Call(
                        ClientProtocol.workflowStart,
                        {
                            Key = key
                            Workflow = workflow
                            Inputs = Json.Object []
                            Session = None
                        }
                    )

                let parse (text: string) =
                    match Json.parse text with
                    | Ok json -> json
                    | Error e -> failtest $"{e}"

                try
                    let c = embedded h

                    // A person answers what is asked meanwhile (the worker's first start installs Bun).
                    let answering = new CancellationTokenSource()

                    let answerer =
                        Tasks.Task.Run(fun () ->
                            while not answering.IsCancellationRequested do
                                for request in (c.Call(GrantsProtocol.pending, ())).Requests do
                                    c.Try(
                                        GrantsProtocol.answer,
                                        {
                                            Request = request.Id
                                            Answer =
                                                {
                                                    Effect = GrantEffect.Allow
                                                    Scope =
                                                        if List.contains ScopeKind.Host request.Offer then
                                                            ScopeChoice.Host
                                                        else
                                                            ScopeChoice.Once
                                                    Resource = None
                                                    Expires = None
                                                    Reason = None
                                                }
                                        }
                                    )
                                    |> ignore

                                Thread.Sleep 50)


                    // (a) A command's output, counted by a script node, read by the next node.
                    let counted =
                        started
                            c
                            "s1"
                            (parse (
                                portable
                                    """{"name":"count","nodes":{
                                      "logs":{"run":LOGS},
                                      "count":{"script":{"language":"typescript","code":"return input.split('\\n').length","input":{"type":"string"}},"input":"${{ logs.stdout }}","output":{"type":"integer"}},
                                      "report":{"run":"echo ${{ count }}"}},
                                    "result":"${{ report.stdout }}"}"""
                                    [ "LOGS", "printf 'a\\nb'", "[Console]::Out.Write(\"a`nb\")" ]
                            ))

                    let state = settleIn 300.0 c counted.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(Json.String output, _)) ->
                        Expect.equal (output.Trim()) "2" "the next node read the script's value"
                    | other ->
                        let steps =
                            state.Steps |> List.map (fun s -> $"{s.Id} {s.Status}") |> String.concat "; "

                        failtest $"{other}; {steps}"

                    Expect.equal (Lem.Runs.Run.output "count" state) (Some(Json.int 2)) "the value, journaled"

                    // Replay answers the script node from the log: its services run no code.
                    workflowReplays h counted.Run

                    // (b) A value of the wrong type fails the node; with continueOnError its value is {error}.
                    let wrong (continueOnError: bool) =
                        Json.Object
                            [
                                "name", Json.String "wrong"
                                "nodes",
                                Json.Object
                                    [
                                        "n",
                                        Json.Object
                                            [
                                                "script",
                                                Json.Object
                                                    [
                                                        "language", Json.String "typescript"
                                                        "code", Json.String "return 'two'"
                                                    ]
                                                "output", Json.Object [ "type", Json.String "integer" ]
                                                "continueOnError", Json.Bool continueOnError
                                            ]
                                    ]
                            ]

                    let failed = settleIn 120.0 c (started c "s2" (wrong false)).Run

                    match failed.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "integer" "the output's type"
                    | other -> failtest $"{other}"

                    Expect.isNone (Lem.Runs.Run.output "n" failed) "a bad value is never journaled"

                    match (settleIn 120.0 c (started c "s3" (wrong true)).Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        match Json.tryField "n" output |> Option.bind (Json.tryField "error") with
                        | Some(Json.String error) -> Expect.stringContains error "integer" "its value is {error}"
                        | other -> failtest $"n: {other} in {output}"
                    | other -> failtest $"{other}"

                    // (c) A builder's w.script: in the catalog, with its script node, and it runs.
                    let catalog = c.Call(ClientProtocol.workflowList, ())

                    Expect.contains
                        (catalog.Workflows |> List.map _.Name)
                        "lines"
                        $"the builder workflow is in the catalog: {catalog}"

                    let built =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "s4"
                                Workflow = Json.String "lines"
                                Inputs = Json.Object [ "text", Json.String "a,b,c" ]
                                Session = None
                            }
                        )

                    let builtState = settleIn 180.0 c built.Run

                    match builtState.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "count" output) (Some(Json.int 3)) "the builder's script ran"
                    | other -> failtest $"{other}"

                    match
                        Json.tryField "workflow" builtState.Input
                        |> Option.bind (Json.tryField "nodes")
                        |> Option.bind (Json.tryField "count")
                    with
                    | Some node ->
                        Expect.equal
                            (Json.tryField "script" node |> Option.bind (Json.tryField "language"))
                            (Some(Json.String "typescript"))
                            "a script node in the IR"

                        Expect.equal (Json.tryField "input" node) (Some(Json.String "${{ inputs.text }}")) "its input"
                    | None -> failtest "no count node"

                    workflowReplays h built.Run

                    // (e) Two script nodes in one wave run side by side, each in a kernel of its own.
                    let pair =
                        parse
                            """{"name":"pair","nodes":{
                              "a":{"script":{"language":"typescript","code":"return input * 2"},"input":3,"output":{"type":"integer"}},
                              "b":{"script":{"language":"typescript","code":"return input + '!'"},"input":"hi","output":{"type":"string"}}},
                            "result":{"a":"${{ a }}","b":"${{ b }}"}}"""

                    let pairRun = (started c "s6" pair).Run
                    let pairState = settleIn 180.0 c pairRun

                    match pairState.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal output (Json.Object [ "a", Json.int 6; "b", Json.String "hi!" ]) "both values"
                    | other -> failtest $"{other}"

                    workflowReplays h pairRun

                    // (f) An interpolated input of the wrong type (unknown at load) fails the node when it runs.
                    let mistyped =
                        parse
                            """{"name":"mistyped","nodes":{
                              "a":{"script":{"language":"typescript","code":"return 5"}},
                              "b":{"script":{"language":"typescript","code":"return input","input":{"type":"string"}},"input":"${{ a }}"}}}"""

                    let mistypedState = settleIn 120.0 c (started c "s7" mistyped).Run

                    match mistypedState.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "b failed" "the reading node fails"
                        Expect.stringContains reason "string" "its input's type"
                    | other -> failtest $"{other}"

                    // (g) A script node's code is bounded in time: its budget's wallSeconds here.
                    let endless =
                        parse
                            """{"name":"endless","nodes":{
                              "spin":{"script":{"language":"typescript","code":"while (true) {}"},"budget":{"wallSeconds":2}}}}"""

                    let watch = Diagnostics.Stopwatch.StartNew()

                    match (settleIn 120.0 c (started c "s8" endless).Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "spin failed" "the node fails"
                        Expect.isLessThan watch.Elapsed.TotalSeconds 60.0 "well before the default"
                    | other -> failtest $"{other}"

                    // (d) What would differ on replay is refused in a script node too.
                    let clock =
                        Json.Object
                            [
                                "name", Json.String "clock"
                                "nodes",
                                Json.Object
                                    [
                                        "now",
                                        Json.Object
                                            [
                                                "script",
                                                Json.Object
                                                    [
                                                        "language", Json.String "typescript"
                                                        "code", Json.String "return Date.now()"
                                                    ]
                                            ]
                                    ]
                            ]

                    match (settleIn 120.0 c (started c "s5" clock).Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) ->
                        Expect.stringContains reason "is not available in a workflow" "Date.now() refused"
                    | other -> failtest $"{other}"

                    answering.Cancel()
                    answerer.Wait(TimeSpan.FromSeconds 10.0) |> ignore
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: the bundled templates are in the catalog and validate; a host's workflow of a name replaces one (T406)"
            <| fun () ->
                let p = place "protocol-workflows-templates"
                withoutKernel p
                let dir = IO.Path.Combine(p.Data, "workflows")
                IO.Directory.CreateDirectory dir |> ignore

                IO.File.WriteAllText(
                    IO.Path.Combine(dir, "ralph.json"),
                    """{"name":"ralph","description":"The host's own","nodes":{"a":{"run":"echo mine"}}}"""
                )

                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())
                    let names = catalog.Workflows |> List.map _.Name

                    for name in [ "ralph"; "implement-review-qa"; "implement-parallel"; "spec"; "fix-ci" ] do
                        Expect.contains names name $"the template {name}"

                    let templateIssues =
                        catalog.Issues |> List.filter (fun i -> i.Path.Contains "workflow.templates")

                    Expect.isEmpty templateIssues $"the templates read: {templateIssues}"

                    match catalog.Workflows |> List.tryFind (fun w -> w.Name = "ralph") with
                    | Some ralph ->
                        Expect.equal ralph.Description (Some "The host's own") "the host's replaces the template"
                    | None -> failtest "no ralph"

                    for name in [ "implement-review-qa"; "implement-parallel"; "spec"; "fix-ci" ] do
                        let problems =
                            c.Call(
                                ClientProtocol.workflowValidate,
                                {
                                    Workflow = Json.String name
                                    Inputs = None
                                }
                            )

                        Expect.isEmpty problems.Problems $"{name} validates"

                    c.Close()
                finally
                    stop h

                // Without the host's ralph: every template validates, ralph included.
                IO.File.Delete(IO.Path.Combine(dir, "ralph.json"))
                let h = start (options p (Model()) [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h
                    let catalog = c.Call(ClientProtocol.workflowList, ())

                    for name in [ "ralph"; "implement-review-qa"; "implement-parallel"; "spec"; "fix-ci" ] do
                        let problems =
                            c.Call(
                                ClientProtocol.workflowValidate,
                                {
                                    Workflow = Json.String name
                                    Inputs = None
                                }
                            )

                        Expect.isEmpty problems.Problems $"{name} validates"

                    match catalog.Workflows |> List.tryFind (fun w -> w.Name = "fix-ci") with
                    | Some fixCi ->
                        Expect.isTrue fixCi.Command "a command of its own"
                        Expect.equal (fixCi.Inputs |> List.map _.Name) [ "run_id"; "check" ] "its inputs"
                    | None -> failtest "no fix-ci"

                    c.Close()
                finally
                    stop h

            testCase
                "workflows: templates run: implement-review-qa loops until approved, then QA; ralph until its check passes (T406)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = repository "protocol-workflows-templates-run"
                let model = Model()

                let finish (summary: string) (output: string) =
                    $"// intent: finish\nawait {g}.finish({{ kind: \"done\", summary: \"{summary}\", evidence: [{{ kind: \"output\", summary: \"the result\", detail: {output} }}] }})"

                model.AddAll
                    [
                        // implement-review-qa: round 1, changes asked for; round 2, approved; then QA.
                        $"// intent: implement\nawait {g}.fs.write(\"feature.txt\", \"v1\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"wrote v1\" }})"
                        finish "reviewed" "{ verdict: \"changes\", summary: \"needs v2\", findings: [] }"
                        $"// intent: implement again\nawait {g}.fs.write(\"feature.txt\", \"v2\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"wrote v2\" }})"
                        finish "reviewed" "{ verdict: \"approve\", summary: \"good\", findings: [] }"
                        finish "checked" "{ verdict: \"pass\", summary: \"works\", checks: [] }"
                        // ralph: the first iteration makes the check pass.
                        $"// intent: do it\nawait {g}.fs.write(\"done.txt\", \"yes\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"did it\" }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "t1"
                                Workflow = Json.String "implement-review-qa"
                                Inputs = Json.Object [ "task", Json.String "Write feature.txt" ]
                                Session = None
                            }
                        )

                    let state = settleIn 300.0 c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "verdict" output) (Some(Json.String "approve")) "approved"
                        Expect.equal (Json.tryField "qa" output) (Some(Json.String "pass")) "QA passed"
                    | other ->
                        let steps =
                            state.Steps |> List.map (fun s -> $"{s.Id} {s.Status}") |> String.concat "; "

                        failtest $"{other}; {steps}"

                    Expect.equal (p.Read "feature.txt") "v2\n" "the second round's change"

                    Expect.isTrue
                        (state.Steps
                         |> List.exists (fun s -> s.Id.StartsWith "rounds/2" || s.Id.Contains "/2/"))
                        "a second round"

                    workflowReplays h entry.Run

                    let check =
                        if OperatingSystem.IsWindows() then
                            "if (-not (Test-Path done.txt)) { exit 1 }"
                        else
                            "test -f done.txt"

                    let ralph =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "t2"
                                Workflow = Json.String "ralph"
                                Inputs = Json.Object [ "task", Json.String "Make done.txt"; "check", Json.String check ]
                                Session = None
                            }
                        )

                    match (settleIn 300.0 c ralph.Run).Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "iterations" output) (Some(Json.int 1)) "one iteration"
                    | other -> failtest $"{other}"

                    Expect.equal (p.Read "done.txt") "yes\n" "the check's file"
                    workflowReplays h ralph.Run
                    c.Close()
                finally
                    stop h

            testCase
                "workflows: the spec template writes requirements, design and tasks, each approved, then implements them (T406)"
            <| fun () ->
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Ok _ -> ()
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"

                let p = repository "protocol-workflows-templates-spec"
                let model = Model()

                let write (file: string) (summary: string) =
                    $"// intent: write\nawait {g}.fs.write(\"{file}\", \"{summary}\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"{summary}\" }})"

                model.AddAll
                    [
                        write "docs/specs/hello/requirements.md" "requirements"
                        write "docs/specs/hello/design.md" "design"
                        write "docs/specs/hello/tasks.md" "tasks"
                        write "hello.txt" "implemented"
                        $"// intent: review\nawait {g}.finish({{ kind: \"done\", summary: \"reviewed\", evidence: [{{ kind: \"output\", summary: \"the review\", detail: {{ verdict: \"approve\", summary: \"fine\", findings: [] }} }}] }})"
                    ]

                let h = start (options p model [ "model.role.main", Json.String modelId ])

                try
                    let c = embedded h

                    let check =
                        if OperatingSystem.IsWindows() then
                            "if (-not (Test-Path hello.txt)) { exit 1 }"
                        else
                            "test -f hello.txt"

                    let entry =
                        c.Call(
                            ClientProtocol.workflowStart,
                            {
                                Key = "s1"
                                Workflow = Json.String "spec"
                                Inputs =
                                    Json.Object
                                        [
                                            "name", Json.String "hello"
                                            "request", Json.String "Say hello"
                                            "check", Json.String check
                                        ]
                                Session = None
                            }
                        )

                    // settle answers each approval gate as a person would.
                    let state = settleIn 300.0 c entry.Run

                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                        Expect.equal (Json.tryField "verdict" output) (Some(Json.String "approve")) "reviewed"
                    | other ->
                        let steps =
                            state.Steps |> List.map (fun s -> $"{s.Id} {s.Status}") |> String.concat "; "

                        failtest $"{other}; {steps}"

                    for file in
                        [
                            "docs/specs/hello/requirements.md"
                            "docs/specs/hello/design.md"
                            "docs/specs/hello/tasks.md"
                            "hello.txt"
                        ] do
                        Expect.isTrue (IO.File.Exists(p.File file)) $"{file} written"

                    for gate in [ "requirements-ok"; "design-ok"; "tasks-ok" ] do
                        match Lem.Runs.Run.output gate state with
                        | Some value ->
                            Expect.equal (Json.tryField "approved" value) (Some(Json.Bool true)) $"{gate} approved"
                        | None -> failtest $"no {gate}"

                    workflowReplays h entry.Run
                    c.Close()
                finally
                    stop h

            testCase "lem test: the templates' tests pass; a test that does not hold says why (T408)"
            <| fun () ->
                let p = place "protocol-lem-test"
                withoutKernel p
                let opts = options p (Model()) [ "model.role.main", Json.String modelId ]

                let files =
                    IO.Directory.GetFiles(
                        Lem.Kernel.Tests.Repo.path [ "extensions"; "Lem.Ext.WorkflowTemplates"; "tests" ],
                        "*.test.json"
                    )
                    |> Array.sort
                    |> List.ofArray

                Expect.equal files.Length 5 "a file per template"

                let outcomes =
                    [
                        for file in files do
                            match WorkflowTesting.parse file (IO.File.ReadAllText file) with
                            | Error problems -> failtest $"{file}: {problems}"
                            | Ok tests ->
                                for test in tests do
                                    (WorkflowTesting.run opts file test CancellationToken.None).GetAwaiter().GetResult()
                    ]

                let failed =
                    outcomes
                    |> List.filter (fun o -> not o.Passed)
                    |> List.map (fun o -> o.Test + ": " + String.concat "; " o.Problems)

                if not failed.IsEmpty then
                    failtest (String.concat "\n" failed)

                Expect.isGreaterThanOrEqual outcomes.Length 9 "every test ran"

                // A test that does not hold: each wrong expectation is named.
                let wrong =
                    match
                        WorkflowTesting.parse
                            "wrong.test.json"
                            """{"workflow":"fix-ci","inputs":{"run_id":"1"},
  "fakes":{"commands":{"gh run view 1 --log-failed":{"stdout":"x"}},"agents":{"explorer":{"kind":"flaky","reason":"r"}}},
  "expect":{"result":{"kind":"real"},"ran":["fix"]}}"""
                    with
                    | Ok [ test ] ->
                        (WorkflowTesting.run opts "wrong.test.json" test CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()
                    | other -> failtest $"{other}"

                Expect.isFalse wrong.Passed "it fails"

                Expect.exists
                    wrong.Problems
                    (fun p -> p.Contains "no fake for the command gh run rerun 1 --failed")
                    $"an unfaked command says so: {wrong.Problems}"

            testCase "lem test: script nodes faked by id, a fake of the wrong type, an unfaked one runs (T407c)"
            <| fun () ->
                let p = place "protocol-lem-test-script"
                let opts = options p (Model()) [ "model.role.main", Json.String modelId ]

                let runOne (json: string) =
                    match WorkflowTesting.parse "t.test.json" json with
                    | Ok [ test ] ->
                        (WorkflowTesting.run opts "t.test.json" test CancellationToken.None).GetAwaiter().GetResult()
                    | other -> failtest $"{other}"

                // A script node counting, a command reading its value; the command is faked for one value only.
                let counting (fakes: string) (expect: string) =
                    runOne
                        $"""{{"workflow":{{"name":"count","nodes":{{
    "count":{{"script":{{"language":"typescript","code":"return 2"}},"output":{{"type":"integer"}}}},
    "report":{{"run":"echo ${{{{ count }}}}"}}}},
    "result":{{"n":"${{{{ count }}}}","said":"${{{{ report.stdout }}}}"}}}},
  "fakes":{fakes},
  "expect":{expect}}}"""

                // (a) Faked by id: the downstream command reads the fake's value.
                let faked =
                    counting
                        """{"nodes":{"count":5},"commands":{"echo 5":{"stdout":"five"}}}"""
                        """{"status":"complete","result":{"n":5,"said":"five"},"ran":["count","report"]}"""

                Expect.isTrue faked.Passed $"a script node faked by id: {faked.Problems}"

                // (b) A fake that does not fit the node's output type fails the node.
                let misfit =
                    counting
                        """{"nodes":{"count":"five"},"commands":{"echo *":{}}}"""
                        """{"status":"failed","failure":"integer","notRan":["report"]}"""

                Expect.isTrue misfit.Passed $"a fake of the wrong type fails the node: {misfit.Problems}"

                // (c) Unfaked, it runs (in the worker: Bun).
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"
                | Ok _ -> ()

                let ran =
                    counting
                        """{"commands":{"echo 2":{"stdout":"two"}}}"""
                        """{"status":"complete","result":{"n":2,"said":"two"}}"""

                Expect.isTrue ran.Passed $"an unfaked script node runs: {ran.Problems}"

            testCase
                "lem test: fakes fit their types and ask for safe outputs; an agent test runs the agent on a scripted model (T408b)"
            <| fun () ->
                let p = place "protocol-lem-test-b"
                let opts = options p (Model()) [ "model.role.main", Json.String modelId ]

                let runOne (json: string) =
                    match WorkflowTesting.parse "t.test.json" json with
                    | Ok [ test ] ->
                        (WorkflowTesting.run opts "t.test.json" test CancellationToken.None).GetAwaiter().GetResult()
                    | other -> failtest $"{other}"

                let fixCi (implementer: string) (expect: string) =
                    runOne
                        $"""{{"workflow":"fix-ci","inputs":{{"run_id":"7"}},
  "fakes":{{"commands":{{"gh run view 7 --log-failed":{{"stdout":"boom"}}}},
           "agents":{{"explorer":{{"kind":"real","reason":"a bug"}},"implementer":{implementer}}},
           "goals":{{"iterations":1,"diff":"","checkpoint":null}}}},
  "expect":{expect}}}"""

                // A fake that does not fit the agent's output type fails its node, saying why.
                let misfit =
                    fixCi
                        """{"evidence":[],"changes":[]}"""
                        """{"status":"failed","failure":"the fake for implementer does not fit TaskResult"}"""

                Expect.isTrue misfit.Passed $"a misfit is caught: {misfit.Problems}"

                // Intents of a kind the workflow does not declare fail the node.
                let undeclared =
                    fixCi
                        """{"summary":"s","evidence":[],"changes":[],"$outputs":[{"kind":"create-issue","intent":{"title":"x"}}]}"""
                        """{"status":"failed","failure":"which the workflow does not declare"}"""

                Expect.isTrue undeclared.Passed $"an undeclared kind is caught: {undeclared.Problems}"

                // More intents than the workflow allows: the test fails, saying so.
                let tooMany =
                    fixCi
                        """{"summary":"s","evidence":[],"changes":[],"$outputs":[{"kind":"create-pull-request","intent":{"title":"a"}},{"kind":"create-pull-request","intent":{"title":"b"}}]}"""
                        """{"status":"complete"}"""

                Expect.exists
                    tooMany.Problems
                    (fun p -> p.Contains "at most 1 create-pull-request, 2 were asked for")
                    $"max: {tooMany.Problems}"

                // An agent test: the implementer, its model scripted, in a fresh workspace.
                match waitFor 600.0 (Lem.Kernel.Tests.PinnedBun.executable ()) with
                | Error reason when Environment.GetEnvironmentVariable "CI" = "true" ->
                    failtest $"Bun is not available: {reason}"
                | Error reason -> skiptest $"Bun is not available: {reason}"
                | Ok _ -> ()

                let agentTest (expectFile: string) =
                    runOne
                        $"""{{"agent":"implementer","input":{{"task":"Write hello.txt"}},
  "files":{{"README.md":"# app\n"}},
  "model":["// intent: write it\nawait {g}.fs.write(\"hello.txt\", \"hi\\n\")\nawait {g}.finish({{ kind: \"done\", summary: \"wrote hello.txt\", evidence: [{{ kind: \"output\", summary: \"the result\", detail: {{ summary: \"wrote hello.txt\", evidence: [], changes: [\"hello.txt\"] }} }}] }})"],
  "expect":{{"status":"complete","output":{{"summary":"wrote hello.txt"}},"files":{{"hello.txt":{expectFile},"gone.txt":null}}}}}}"""

                let passing = agentTest "\"hi\\n\""
                Expect.isTrue passing.Passed $"the agent test passes: {passing.Problems}"

                let wrong = agentTest "\"bye\\n\""

                Expect.exists
                    wrong.Problems
                    (fun p -> p.Contains "files: hello.txt is")
                    $"a wrong file says so: {wrong.Problems}"

            test "the client protocol's types are generated from the codecs" {
                let file: DeclarationFile =
                    {
                        Layout = Layout.Module
                        Types = ClientProtocol.schemas
                        Members = []
                    }

                Lem.Kernel.Tests.Repo.expectGenerated
                    [ "tests"; "Lem.Host.Tests"; "golden"; "client.d.ts" ]
                    (DeclarationFile.render file)
            }

            test "every method has a least role, and only reads are a viewer's" {
                let viewers =
                    [
                        ClientProtocol.list.Name
                        ClientProtocol.get.Name
                        ClientProtocol.offers.Name
                        ClientProtocol.approvals.Name
                        ClientProtocol.subscribe.Name
                        ClientProtocol.context.Name
                        ClientProtocol.whoami.Name
                        ClientProtocol.signOut.Name
                        ClientProtocol.envList.Name
                        ClientProtocol.envGet.Name
                        ClientProtocol.agentList.Name
                        ClientProtocol.runList.Name
                        ClientProtocol.runGet.Name
                        ClientProtocol.runSubscribe.Name
                        LedgerProtocol.list.Name
                        LedgerProtocol.get.Name
                        LedgerProtocol.query.Name
                        LedgerProtocol.subscribe.Name
                    ]

                for name in viewers do
                    Expect.equal (ClientProtocol.leastRole name) Role.Viewer name

                for name in
                    [
                        ClientProtocol.create.Name
                        ClientProtocol.prompt.Name
                        ClientProtocol.interrupt.Name
                        ClientProtocol.answer.Name
                        ClientProtocol.fork.Name
                        ClientProtocol.overrides.Name
                        ClientProtocol.close.Name
                        ClientProtocol.reopen.Name
                        ClientProtocol.runPause.Name
                        ClientProtocol.runResume.Name
                        ClientProtocol.runCancel.Name
                        ClientProtocol.runRelaunch.Name
                        ClientProtocol.runFork.Name
                        ClientProtocol.extName "x" "y"
                    ] do
                    Expect.equal (ClientProtocol.leastRole name) Role.Collaborator name

                for name in
                    [
                        ClientProtocol.sessions.Name
                        ClientProtocol.revoke.Name
                        ClientProtocol.setApprovals.Name
                        ClientProtocol.envDestroy.Name
                        ClientProtocol.runExtendBudget.Name
                        LedgerProtocol.settle.Name
                        LedgerProtocol.reopen.Name
                        LedgerProtocol.discard.Name
                        LedgerProtocol.supersede.Name
                        LedgerProtocol.promote.Name
                        LedgerProtocol.resolveConflict.Name
                    ] do
                    Expect.equal (ClientProtocol.leastRole name) Role.Owner name

                Expect.equal
                    (LedgerProtocol.reads @ LedgerProtocol.people
                     |> List.map ClientProtocol.leastRole)
                    ([ for _ in LedgerProtocol.reads -> Role.Viewer ]
                     @ [ for _ in LedgerProtocol.people -> Role.Owner ])
                    "every ledger method"
            }
        ]
