namespace Lem.Host

open System
open System.Text
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Envd
open Lem.Environments
open Lem.Runs
open Lem.Runs.Host
open Lem.Agents
open Lem.Goals
open Lem.Workflows
open Lem.Sdk

/// What the worker runs a call's code as.
[<RequireQualifiedAccess>]
type WorkerMode =
    /// A plain-code workflow (T403): `export default async (lem, inputs) => ...`.
    | Code
    /// A builder workflow's IR (T403b): `graph(w)`, built instead of run.
    | Build
    /// A script node's code (T407c): the body of `async (input) => { ... }`, called with the input.
    | Node

    override this.ToString() =
        match this with
        | Code -> "code"
        | Build -> "build"
        | Node -> "node"


/// A plain-code workflow's code for the worker (T403): the run, the code, its inputs, and what each
/// `lem.*` call does (`Step kind spec options`: a node of its own, durable in the run).
[<NoEquality; NoComparison>]
type WorkerCall =
    {
        Run: string
        Code: string
        Inputs: Json
        Step: string -> Json -> Json -> Eff<HostEnv, Result<Json, string>>
        /// What the worker runs the code as.
        Mode: WorkerMode
        /// The worker's kernel session: its launch's directories are named after it, so calls that run side by
        /// side (script nodes of one wave) each get their own.
        Session: string
        /// The cell's time limit; `None`: none (a workflow's code waits on its steps).
        TimeoutMs: int option
    }

    override this.ToString() = $"worker call of {this.Run}"

/// A script node's call (T407c): its run, its node (the step id), its code and its input (interpolated
/// and checked against its input type).
type ScriptCall =
    {
        Run: string
        Node: string
        Script: ScriptNode
        Input: Json
        /// How long its code may run: the node's budget's `wallSeconds`, else `scriptTimeoutMs`.
        TimeoutMs: int
    }

    override this.ToString() =
        $"script node {this.Node} of {this.Run}"

/// What workflows use of the host beyond runs (T304c): the agents, and extensions' node kinds and
/// workflow formats.
[<NoEquality; NoComparison>]
type WorkflowTools =
    {
        Agents: Catalog
        /// Extensions' node kinds by name (`<id>` or `<extension>/<id>`).
        Nodes: string -> Contributed<WorkflowNodeKind> option
        /// Extensions' workflow formats.
        Formats: Contributed<WorkflowFormatter> list
        /// Extensions' safe-output kinds by name (T405).
        OutputKinds: string -> SafeOutputKind option
        /// The deterministic worker, where the host has one: builds TypeScript builder workflows (T403b).
        Worker: (WorkerCall -> Eff<HostEnv, Result<Json, string>>) option
        /// Components a format needs (T407b: the F# format's .NET SDK), for the extension that
        /// contributes it: planned and installed by the host.
        Require: string -> ComponentRef list -> Eff<HostEnv, Result<FormatComponent list, string>>
        /// Workflows extensions ship (T406), by extension id.
        Shipped: (string * WorkflowSource) list
    }

    override _.ToString() = "workflow tools"

/// Script runtimes' sessions (T407da): script nodes in a language other than TypeScript call the runtime
/// a workflow format contributes for it (`WorkflowFormatter.Runtime`), in a session opened once per run and
/// script (its path and digest) on the first new step that needs it, and kept until `End` (the run's
/// drive ended: it ended, failed, was cancelled or suspended) or `CloseAll` (the host stops). Steps that
/// replay from the log never get here, so they open nothing.
[<Sealed>]
type ScriptSessions
    (
        formats: Contributed<WorkflowFormatter> list,
        require: string -> ComponentRef list -> Eff<HostEnv, Result<FormatComponent list, string>>
    ) =
    let gate = obj ()

    // By (run, language, path, digest): the format and its session, opened (or opening) once.
    let sessions =
        Collections.Generic.Dictionary<
            string * string * string * string,
            Contributed<WorkflowFormatter> * WorkflowScriptRuntime * Threading.Tasks.Task<Result<Json, string>>
         >()

    /// The environment a format's code runs in: its extension's, with the host's files and shell (workflow
    /// files and their scripts are on the host).
    static member FormatEnv
        (require: string -> ComponentRef list -> Eff<HostEnv, Result<FormatComponent list, string>>)
        (c: Contributed<WorkflowFormatter>)
        (env: HostEnv)
        : FormatEnv =
        {
            Extension = c.Env
            FsRead = env.FsRead
            Fs = env.Fs
            Shell = env.Shell
            Require = fun requires _ -> require c.Extension requires env
        }

    /// The format whose runtime serves a language, and the runtime.
    member _.Runtime(language: string) =
        formats
        |> List.tryPick (fun c ->
            match c.Value.Runtime with
            | Some runtime when runtime.Language = language -> Some(c, runtime)
            | _ -> None)

    /// Whether a runtime serves script nodes of a language.
    member this.Serves(language: string) = (this.Runtime language).IsSome

    /// Calls a script node's function in its run's session, opening the session first if it has none.
    member this.Call
        (run: string)
        (script: ScriptNode)
        (input: Json)
        (timeoutMs: int)
        : Eff<HostEnv, Result<Json, string>> =
        fun env ->
            task {
                match this.Runtime script.Language, script.Source with
                | None, _ -> return Error $"no runtime for {script.Language} script nodes"
                | Some _, None -> return Error $"a {script.Language} script node names no source script"
                | Some(c, runtime), Some source ->
                    let key = run, script.Language, source.Path, source.Digest
                    let formatEnv = ScriptSessions.FormatEnv require c env

                    let opening = Threading.Tasks.TaskCompletionSource<Result<Json, string>>()

                    let session, opener =
                        lock gate (fun () ->
                            match sessions.TryGetValue key with
                            | true, (_, _, session) -> session, false
                            | _ ->
                                sessions[key] <- (c, runtime, opening.Task)
                                opening.Task, true)

                    if opener then
                        let! opened =
                            Eff.catch
                                (Eff.delay (fun () ->
                                    FormatEnv.within
                                        formatEnv
                                        (runtime.Open
                                            {
                                                Run = run
                                                Source =
                                                    {
                                                        Path = source.Path
                                                        Digest = source.Digest
                                                    }
                                            })))
                                env

                        let opened =
                            match opened with
                            | Ok result -> result
                            | Error e -> Error $"{c.Extension}/{c.Id} failed: {e.GetType().Name}"

                        // A session that did not open is forgotten: the next step tries again.
                        if Result.isError opened then
                            lock gate (fun () -> sessions.Remove key |> ignore)

                        opening.SetResult opened

                    match! session with
                    | Error reason -> return Error $"the {script.Language} runtime did not open {source.Path}: {reason}"
                    | Ok handle ->
                        use bounded =
                            Threading.CancellationTokenSource.CreateLinkedTokenSource env.Scope.Cancellation

                        bounded.CancelAfter timeoutMs

                        let callEnv =
                            { env with
                                Scope =
                                    { env.Scope with
                                        Cancellation = bounded.Token
                                    }
                            }

                        try
                            let call =
                                Eff.delay
                                    (fun () ->
                                        FormatEnv.within
                                            formatEnv
                                            (runtime.Call handle { Node = script.Code; Input = input }))
                                    callEnv

                            return! call.WaitAsync bounded.Token
                        with
                        | :? OperationCanceledException when not env.Scope.Cancellation.IsCancellationRequested ->
                            return Error $"{script.Language} function {script.Code} ran out of time ({timeoutMs} ms)"
                        | :? OperationCanceledException ->
                            return raise (OperationCanceledException env.Scope.Cancellation)
                        | e -> return Error $"{c.Extension}/{c.Id} failed: {e.GetType().Name}"
            }

    member private _.Close (env: HostEnv) (which: string * string * string * string -> bool) : Threading.Tasks.Task =
        task {
            let ending =
                lock gate (fun () ->
                    let keys = sessions.Keys |> Seq.filter which |> List.ofSeq
                    let ending = keys |> List.map (fun k -> sessions[k])

                    for k in keys do
                        sessions.Remove k |> ignore

                    ending)

            // Closing outlives a cancelled drive: the runtime's process ends either way.
            let closeEnv =
                { env with
                    Scope =
                        { env.Scope with
                            Cancellation = Threading.CancellationToken.None
                        }
                }

            for c, runtime, session in ending do
                try
                    match! session with
                    | Ok handle ->
                        do!
                            (Eff.delay
                                (fun () ->
                                    FormatEnv.within
                                        (ScriptSessions.FormatEnv require c closeEnv)
                                        (runtime.Close handle))
                                closeEnv)
                                .WaitAsync(TimeSpan.FromSeconds 30.0)
                    | Error _ -> ()
                with _ ->
                    ()
        }

    /// Closes a run's sessions (its drive ended).
    member this.End(run: string) : Eff<HostEnv, unit> =
        fun env -> task { do! this.Close env (fun (r, _, _, _) -> r = run) }

    /// Closes every session (the host stops).
    member this.CloseAll(env: HostEnv) : Threading.Tasks.Task = this.Close env (fun _ -> true)

    /// The sessions open now, by run.
    member _.Open: (string * string) list =
        lock gate (fun () -> sessions.Keys |> Seq.map (fun (r, _, p, _) -> r, p) |> List.ofSeq)

    override _.ToString() = "script sessions"

/// What the workflow program needs from the host.
[<NoEquality; NoComparison>]
type WorkflowServices =
    {
        /// The host's workspace environment: `run` nodes' commands, goal nodes' diffs.
        Workspace: Eff<HostEnv, Result<EnvHandle, string>>
        /// The agents' catalog: agent nodes, and the types validation checks paths against.
        Agents: Catalog
        /// Extensions' node kinds by name (`node`).
        Nodes: string -> Contributed<WorkflowNodeKind> option
        /// An environment by id (an isolated node's worktree); `None`: `Workspace`.
        Open: string option -> Eff<HostEnv, Result<EnvHandle, string>>
        /// Workspace-copy providers by name (`worktree`, extensions'): how isolated nodes get their copies.
        Copies: string -> CopyProvider option
        /// Creates (or finds) an environment: on a spec of config by name (T304f) or the workspace's
        /// (`None`), with its name, its directory (a copy's) and spec members laid over it; its id.
        CreateEnvironment:
            string option -> string -> string option -> Json option -> Eff<HostEnv, Result<string, string>>
        /// Whether config has an environment spec of this name (T304f).
        EnvExists: string -> bool
        /// Extensions' safe-output kinds (T405).
        OutputKinds: string -> SafeOutputKind option
        /// Extensions' safe-output appliers (T405).
        Appliers: OutputApplier list
        /// A run's state now (its recorded intents, T405).
        RunState: string -> Eff<HostEnv, Lem.Runs.RunState>
        /// Runs a plain-code workflow's code in the deterministic worker (T403); its value, or why it failed.
        Worker: WorkerCall -> Eff<HostEnv, Result<Json, string>>
        /// A workflow of the catalog by name, its subs inlined (a plain-code workflow's `lem.workflow(name)`).
        WorkflowNamed: string -> Eff<HostEnv, Json option>
        /// Workflow tests' fakes (T408): a node's value instead of its work.
        Fake: (FakeCall -> Result<Json, string> option) option
        /// Waits at a gate (T306a) of a run: a person's approval (a grant request) or a timer, as
        /// recorded (`gate`); its value.
        Gate: string -> Json -> Eff<HostEnv, Result<Json, string>>
        DestroyEnvironment: string -> Eff<HostEnv, unit>
        /// Runs a script node's code (T407c) in its language's runtime: its value, or why it failed.
        Script: ScriptCall -> Eff<HostEnv, Result<Json, string>>
        /// Whether a runtime serves script nodes of a language (T407da: `typescript`, or a format's).
        ScriptLanguage: string -> bool
        /// Ends a run's script sessions (T407da) when its drive ends.
        ScriptEnd: string -> Eff<HostEnv, unit>
        /// A run's progress note was recorded (T304j: the run, the `Noted` event's sequence number, the
        /// text): tells the session the run acts for, once.
        Noted: string -> int64 -> string -> Eff<HostEnv, unit>
    }

    override _.ToString() = "workflow services"

/// How a node ended, as the executor keeps it.
[<RequireQualifiedAccess>]
type NodeEnd =
    | Done of value: Json
    | Skipped of reason: string
    /// Failed with `continueOnError`: its value is `{error}`.
    | Continued of reason: string
    | Failed of reason: string

    override this.ToString() =
        match this with
        | Done _ -> "done"
        | Skipped reason -> "skipped: " + reason
        | Continued reason -> "failed (continued): " + reason
        | Failed reason -> "failed: " + reason

/// Workflows on a host (spec §8.3, T304a): runs of kind `workflow` whose input is the workflow's IR and
/// its inputs. The nodes run in waves (`Plan.Waves`), a wave's nodes at once; each node is a durable
/// step (`run`, a skip) or a step whose work is a child run (`agent`, `goal`), so a workflow resumes by
/// replay. See docs/modules/workflows.md.
[<RequireQualifiedAccess>]
module HostWorkflows =
    [<Literal>]
    let Kind = "workflow"

    /// The most characters of a command's streams a node's value keeps.
    [<Literal>]
    let StreamChars = 20000

    /// The most characters of a goal's diff a node's value keeps.
    [<Literal>]
    let DiffChars = 60000

    let private utf8 = UTF8Encoding(false)

    let private noLimits: Budget =
        {
            Usd = None
            Tokens = None
            Steps = None
            WallSeconds = None
        }

    /// The tools of a host: its agents, and its extensions' node kinds and formats.
    /// Extensions' safe-output kinds by name (`<id>` or `<extension>/<id>`).
    let outputKindsOf (extensions: Lem.Extensions.Host) : string -> SafeOutputKind option =
        let kinds =
            Lem.Extensions.ExtensionHost.contributions SafeOutputKinds.contributionType extensions

        fun name ->
            kinds
            |> List.tryFind (fun c -> c.Id = name || c.Extension + "/" + c.Id = name)
            |> Option.map _.Value

    /// Where the host installs no components for formats.
    let noComponents (_: string) (_: ComponentRef list) : Eff<HostEnv, Result<FormatComponent list, string>> =
        EffResult.error "this host installs no components for workflow formats"

    let tools (agents: Catalog) (extensions: Lem.Extensions.Host) : WorkflowTools =
        let nodes =
            Lem.Extensions.ExtensionHost.contributions WorkflowNodes.contributionType extensions

        {
            Agents = agents
            Nodes = fun name -> nodes |> List.tryFind (fun c -> c.Id = name || c.Extension + "/" + c.Id = name)
            Formats = Lem.Extensions.ExtensionHost.contributions WorkflowFormats.contributionType extensions
            OutputKinds = outputKindsOf extensions
            Worker = None
            Require = noComponents
            Shipped =
                Lem.Extensions.ExtensionHost.contributions Workflows.contributionType extensions
                |> List.map (fun c -> c.Extension, c.Value)
        }

    /// The tools with the host's component installs for formats (T407b).
    let withRequire
        (require: string -> ComponentRef list -> Eff<HostEnv, Result<FormatComponent list, string>>)
        (tools: WorkflowTools)
        : WorkflowTools =
        { tools with Require = require }

    /// The tools with the host's worker (T403b: TypeScript builder workflows are built in it).
    let withWorker (worker: WorkerCall -> Eff<HostEnv, Result<Json, string>>) (tools: WorkflowTools) : WorkflowTools =
        { tools with Worker = Some worker }

    /// What validation knows of the host: its agents and extension node kinds, and (in a run) its
    /// workspace-copy providers.
    let catalogsWith (tools: WorkflowTools) (copies: string -> bool) (envs: string -> bool) : Catalogs =
        {
            EnvExists = envs
            OutputKind = fun name -> tools.OutputKinds name |> Option.map _.Intent
            AgentExists = fun name -> (Catalog.tryFind name tools.Agents).IsSome
            CopyProviderExists = copies
            // A run's workflow has its subs by name inlined when it starts (`resolve`).
            WorkflowNamed = fun _ -> None
            AgentOutput =
                fun name ->
                    Catalog.tryFind name tools.Agents
                    |> Option.bind (Catalog.outputOf tools.Agents)
                    |> Option.map _.Schema
            ExtNode =
                fun name ->
                    tools.Nodes name
                    |> Option.map (fun c ->
                        {
                            Settings = c.Value.Settings
                            Output = c.Value.Output
                        })
            ScriptLanguage =
                fun language ->
                    language = "typescript"
                    || tools.Formats
                       |> List.exists (fun c -> c.Value.Runtime |> Option.exists (fun r -> r.Language = language))
        }

    /// What validation knows before a run: workspace-copy providers are checked when the run starts.
    let catalogs (tools: WorkflowTools) : Catalogs =
        catalogsWith tools (fun _ -> true) (fun _ -> true)

    /// A run's input: the workflow and its inputs (checked, defaults filled in).
    let input (workflow: Json) (inputs: Json) : Json =
        Json.Object [ "inputs", inputs; "workflow", workflow ]

    /// A child run's input with the environment it works in (T304d), when it is not the host's workspace.
    let private withEnvironment (environment: string option) (input: Json) : Json =
        match environment, input with
        | Some id, Json.Object fields ->
            Json.Object(
                (fields |> List.filter (fun (k, _) -> k <> "environment"))
                @ [ "environment", Json.String id ]
            )
        | _ -> input

    let private step (id: string) (kind: string) (label: string) (input: string) : StepStart =
        RunProgram.step id kind label input

    /// Runs a command line in the workspace: the node's value, or why it failed (exit code not 0).
    let private command (services: WorkflowServices) (line: string) : Eff<HostEnv, Result<Json, string>> =
        eff {
            match! services.Workspace with
            | Error reason -> return Error("the workspace is not available: " + reason)
            | Ok handle ->
                let! token = Eff.cancellation

                let spec: Lem.Effects.Command =
                    {
                        Spec =
                            {
                                Program = Program.Script line
                                Cwd = Some handle.Layout.Workspace
                                Env = Inherit []
                            }
                        Stdin = [||]
                    }

                match! Eff.ofTask (fun () -> handle.Client.Shell.Run spec token) with
                | Error e -> return Error(string e)
                | Ok output ->
                    let stdout = utf8.GetString output.Stdout
                    let stderr = utf8.GetString output.Stderr

                    if output.ExitCode <> 0 then
                        return Error($"exit code {output.ExitCode}\n" + Goal.tail Goal.SummaryChars (stdout + stderr))
                    else
                        // Canonical key order: the event store keeps JSON canonical (replay compares).
                        return
                            Ok(
                                Json.Object
                                    [
                                        "exitCode", Json.int output.ExitCode
                                        "output", Json.String(Goal.tail StreamChars (stdout + stderr))
                                        "stderr", Json.String(Goal.tail StreamChars stderr)
                                        "stdout", Json.String(Goal.tail StreamChars stdout)
                                    ]
                            )
        }

    /// A snapshot of the workspace (`{commit, tree}`), or `null` without snapshots.
    let private snapshot (services: WorkflowServices) (message: string) : Eff<HostEnv, Result<Json, string>> =
        eff {
            match! services.Workspace with
            | Error _ -> return Ok Json.Null
            | Ok handle ->
                let! token = Eff.cancellation

                match! Eff.ofTask (fun () -> handle.Client.Snapshots.Take message token) with
                | Ok taken ->
                    return Ok(Json.Object [ "commit", Json.String taken.Commit; "tree", Json.String taken.Tree ])
                | Error _ -> return Ok Json.Null
        }

    /// The diff from a snapshot (`{commit, tree}`) to the workspace now.
    let private diffSince
        (services: WorkflowServices)
        (before: Json)
        (message: string)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            match Json.tryField "commit" before, Json.tryField "tree" before with
            | Some(Json.String commit), Some(Json.String tree) ->
                match! services.Workspace with
                | Error _ -> return Ok(Json.String "")
                | Ok handle ->
                    let! token = Eff.cancellation
                    let snapshots = handle.Client.Snapshots

                    match! Eff.ofTask (fun () -> snapshots.Take message token) with
                    | Error _ -> return Ok(Json.String "")
                    | Ok now ->
                        let from = { Commit = commit; Tree = tree }

                        match! Eff.ofTask (fun () -> snapshots.Patch from now None token) with
                        | Ok patch ->
                            let patch =
                                if patch.Length > DiffChars then
                                    patch.Substring(0, DiffChars) + "\n… (cut)"
                                else
                                    patch

                            return Ok(Json.String patch)
                        | Error _ -> return Ok(Json.String "")
            | _ -> return Ok(Json.String "")
        }

    /// An agent's invocation by a workflow (no calling session): what the agent program reads.
    let private invocationTyped
        (outputs: OutputsLink option)
        (outputType: (string * Json) option)
        (agent: AgentDef)
        (environment: string option)
        (run: string)
        (session: string)
        (context: string)
        (input: Json)
        : Json =
        Invocation.codec.Encode
            {
                OutputType = outputType
                Outputs = outputs
                Goal = None
                Agent = agent.Name
                Caller = run
                Session = session
                Context = context
                Input = input
                Attenuation = Capabilities.attenuate Capabilities.all agent.Capabilities agent.Sandbox
                Environment = environment
            }

    /// The safe outputs a workflow's agents may ask for (T405), if it declares any.
    let private outputsLink (workflow: Workflow) (run: string) : OutputsLink option =
        match workflow.Outputs with
        | [] -> None
        | outputs ->
            Some
                {
                    Run = run
                    Kinds = outputs |> List.map (fun o -> o.Kind, o.Max)
                }

    /// An invocation with the agent's own output type.
    let private invocation agent environment run session context input =
        invocationTyped None None agent environment run session context input

    /// An agent node's input: interpolated; a string for a `TaskRequest` is its task; the workflow's
    /// instructions join a `TaskRequest`'s context; then read by the agent's input type.
    let private agentInput
        (catalog: Catalog)
        (agent: AgentDef)
        (instructions: string option)
        (value: Json)
        : Result<Json, string> =
        match Catalog.inputOf catalog agent with
        | None -> Error $"{agent.Name}'s input type is not in the catalog"
        | Some inputType ->
            // Untyped agents take a string (wrapped by the catalog's type); typed ones a TaskRequest.
            let isTask = inputType.Name = "TaskRequest"

            let value =
                match value with
                | Json.String task when isTask -> Json.Object [ "task", Json.String task ]
                | Json.Null when isTask -> Json.Object [ "task", Json.String "" ]
                | other -> other

            let value =
                match instructions, value with
                | Some text, Json.Object fields when isTask ->
                    let context =
                        match Json.tryField "context" value with
                        | Some(Json.String c) when c <> "" -> c + "\n\n" + text
                        | _ -> text

                    Json.Object(
                        (fields |> List.filter (fun (k, _) -> k <> "context"))
                        @ [ "context", Json.String context ]
                    )
                | _ -> value

            inputType.Read value
            |> Result.mapError (fun issues -> "input: " + Issue.render issues)

    /// A graph the executor runs: the workflow's, or a body's (a fan-out item, a loop iteration).
    type private Graph =
        {
            Nodes: Node list
            Dependencies: Map<string, string list>
            Waves: string list list
            /// What the graph gives (templates); `None`: its only node's value, or every node's by id.
            Result: Json option
        }

    let private graphOf (body: Body) : Graph =
        let deps, waves = Validate.body body

        {
            Nodes = body.Nodes
            Dependencies = deps
            Waves = waves
            Result = body.Result
        }

    /// Where a graph runs: step ids start with `Prefix`, child runs' ids with `Dashed`.
    type private Place =
        {
            Prefix: string
            Dashed: string
            /// The step whose work runs this graph (a fan-out's, a loop's), if any.
            Parent: string option
            /// The environment it works in (an isolated node's worktree); `None`: the host's workspace.
            Env: string option
            /// The spec of config its environment is made from (a node's `env`, T304f); `None`: the
            /// workspace's. Copies made here are laid over it.
            Spec: string option
        }

    let private top (environment: string option) =
        {
            Prefix = ""
            Dashed = ""
            Parent = None
            Env = environment
            Spec = None
        }

    let private inside (place: Place) (id: string) : Place =
        {
            Prefix = place.Prefix + id + "/"
            Dashed = place.Dashed + id.Replace('/', '-') + "-"
            Parent = place.Parent
            Env = place.Env
            Spec = place.Spec
        }

    /// What a graph ended with: each node's end, the values in scope after it, and the first failure.
    type private Ended =
        {
            Ends: Map<string, NodeEnd>
            Scope: Map<string, Json>
            Failed: string option
        }

    /// A graph's result, from the scope its nodes left.
    let private resultOf (graph: Graph) (ended: Ended) : Json =
        match graph.Result, graph.Nodes with
        | Some result, _ -> Expr.interpolate ended.Scope result
        | None, [ only ] -> ended.Scope.TryFind only.Id |> Option.defaultValue Json.Null
        | None, nodes ->
            Json.Object(
                nodes
                |> List.choose (fun n -> ended.Scope.TryFind n.Id |> Option.map (fun v -> n.Id, v))
            )

    let private label (place: Place) (node: Node) =
        match place.Prefix with
        | "" -> node.Label
        | prefix -> prefix.TrimEnd('/') + " " + node.Label

    /// An isolated piece of work (T304d): the provider's copy, and the environment made on it.
    type private Isolated =
        {
            /// The step-id prefix of its steps (`<key>/isolate`, `/collect`, `/merge`, `/cleanup`).
            Key: string
            Provider: string
            Settings: Json
            /// What the provider keeps of the copy (opaque).
            State: Json
            Directory: string option
            Environment: string
        }

    /// An isolated piece of work that ended, waiting for its changes to come back.
    type private Pending =
        {
            Isolated: Isolated
            Changes: Json
            Files: string list
            Isolation: Isolation
            Label: string
        }

    let private held (run: string) (iso: Isolated) : CopyHeld =
        {
            Key = iso.Key
            Run = run
            State = iso.State
            Settings = iso.Settings
            Directory = iso.Directory
        }

    /// The name of a copy in paths and environment names.
    let private flat (run: string) (key: string) =
        let hash =
            System.Security.Cryptography.SHA256.HashData(utf8.GetBytes(run + "/" + key))
            |> Convert.ToHexString

        "wt-" + hash.Substring(0, 16).ToLowerInvariant()

    let private providerOf (services: WorkflowServices) (name: string) : Result<CopyProvider, string> =
        match services.Copies name with
        | Some provider -> Ok provider
        | None -> Error $"no workspace-copy provider {name}"

    /// Makes a copy of the place's workspace (`<key>/isolate`), and an environment on it.
    let private isolate
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (place: Place)
        (key: string)
        (label: string)
        (isolation: Isolation)
        : Eff<HostEnv, Result<Isolated, string>> =
        eff {
            let run = context.Run.Id
            let name = flat run key

            let! recorded =
                context.Step
                    { step (key + "/isolate") "isolate" $"a copy ({isolation.Provider}) for {label}" key with
                        Parent = place.Parent
                    }
                    (fun _ ->
                        effResult {
                            let! provider = providerOf services isolation.Provider |> Eff.ret
                            let! handle = services.Open place.Env

                            let! made =
                                provider.Prepare
                                    {
                                        Key = key
                                        Label = label
                                        Run = run
                                        Workspace = handle.Layout.Workspace
                                        Settings = isolation.Settings
                                    }

                            let! environment =
                                services.CreateEnvironment place.Spec name made.Directory made.Environment

                            return
                                Json.Object
                                    [
                                        match made.Directory with
                                        | Some d -> "directory", Json.String d
                                        | None -> ()
                                        "environment", Json.String environment
                                        "state", made.State
                                    ]
                        })

            match recorded with
            | Error e -> return Error e
            | Ok json ->
                return
                    Ok
                        {
                            Key = key
                            Provider = isolation.Provider
                            Settings = isolation.Settings
                            State = Json.tryField "state" json |> Option.defaultValue Json.Null
                            Directory =
                                match Json.tryField "directory" json with
                                | Some(Json.String d) -> Some d
                                | _ -> None
                            Environment =
                                match Json.tryField "environment" json with
                                | Some(Json.String e) -> e
                                | _ -> ""
                        }
        }

    /// What the isolated work changed (`<key>/collect`), in the provider's terms.
    let private collect
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (place: Place)
        (iso: Isolated)
        : Eff<HostEnv, Result<CopyChanges, string>> =
        eff {
            let! recorded =
                context.Step
                    { step (iso.Key + "/collect") "collect" $"what {iso.Key} changed" iso.Key with
                        Parent = place.Parent
                    }
                    (fun _ ->
                        effResult {
                            let! provider = providerOf services iso.Provider |> Eff.ret
                            let! changes = provider.Collect(held context.Run.Id iso)
                            return WorkspaceCopies.changes.Encode changes
                        })

            return
                recorded
                |> Result.bind (fun json -> WorkspaceCopies.changes.Decode json |> Result.mapError Issue.render)
        }

    /// Removes a copy and its environment (`<key>/cleanup`); `kept`: its changes were not merged.
    let private cleanup
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (place: Place)
        (iso: Isolated)
        (kept: bool)
        : Eff<HostEnv, unit> =
        eff {
            let! _ =
                context.Step
                    { step (iso.Key + "/cleanup") "cleanup" $"remove the copy of {iso.Key}" iso.Key with
                        Parent = place.Parent
                    }
                    (fun _ ->
                        eff {
                            do! services.DestroyEnvironment iso.Environment

                            match providerOf services iso.Provider with
                            | Ok provider ->
                                let! _ = provider.Discard (held context.Run.Id iso) kept
                                ()
                            | Error _ -> ()

                            return Ok(Json.Object [ "kept", Json.Bool kept ])
                        })

            ()
        }

    /// Brings a pending copy's changes into the place's workspace (`<key>/merge`, through its provider);
    /// changes that do not merge go to the resolver agent, if there is one (`<key>/resolve`), else fail
    /// with what the provider said. With `merge: none` the copy stays, unmerged.
    let private merge
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (place: Place)
        (pending: Pending)
        : Eff<HostEnv, Result<unit, string>> =
        eff {
            let iso = pending.Isolated
            let files = String.concat ", " pending.Files

            if not pending.Isolation.Merge then
                do! cleanup services context place iso true
                return Ok()
            elif pending.Files.IsEmpty && pending.Changes = Json.Null then
                do! cleanup services context place iso false
                return Ok()
            else
                let! recorded =
                    context.Step
                        { step (iso.Key + "/merge") "merge" $"bring back what {pending.Label} changed" iso.Key with
                            Parent = place.Parent
                        }
                        (fun _ ->
                            effResult {
                                let! provider = providerOf services iso.Provider |> Eff.ret
                                let! handle = services.Open place.Env

                                let! merged =
                                    provider.Merge
                                        {
                                            Copy = held context.Run.Id iso
                                            Changes = pending.Changes
                                            Workspace = handle.Layout.Workspace
                                        }

                                return WorkspaceCopies.merged.Encode merged
                            })

                match
                    recorded
                    |> Result.bind (WorkspaceCopies.merged.Decode >> Result.mapError Issue.render)
                with
                | Error e -> return Error e
                | Ok CopyMerged.Applied ->
                    do! cleanup services context place iso false
                    return Ok()
                | Ok(CopyMerged.Conflict(message, conflictFiles, forResolver)) ->
                    let files =
                        if conflictFiles.IsEmpty then
                            files
                        else
                            String.concat ", " conflictFiles

                    match pending.Isolation.Resolver with
                    | None ->
                        do! cleanup services context place iso true
                        return Error $"the changes of {pending.Label} do not merge ({files}): {message}"
                    | Some resolver ->
                        match Catalog.tryFind resolver services.Agents with
                        | None -> return Error $"no agent {resolver}"
                        | Some agent ->
                            let task =
                                $"The changes of {pending.Label} were made in a separate copy of this workspace and do not merge cleanly here any more (other changes came back first). Integrate them into this workspace by hand: keep what is here, and add what they change, so both hold. Files: {files}.\n\nWhat the merge said:\n{message}\n\n{Goal.tail DiffChars forResolver}"

                            let child =
                                $"agent-{context.Run.Id}-{place.Dashed}{iso.Key.Replace('/', '-')}-resolve"

                            let input =
                                invocation
                                    agent
                                    place.Env
                                    context.Run.Id
                                    child
                                    "fresh"
                                    (Json.Object [ "task", Json.String task ])

                            let! ended =
                                context.Child
                                    { step
                                          (iso.Key + "/resolve")
                                          "agent"
                                          $"{resolver} integrates {pending.Label}"
                                          resolver with
                                        Parent = place.Parent
                                    }
                                    {
                                        Run = child
                                        Kind = "agent"
                                        Title = $"{resolver}: integrate {pending.Label}"
                                        Input = input
                                        Budget = noLimits
                                    }

                            match ended with
                            | RunEnd.Complete _ ->
                                do! cleanup services context place iso false
                                return Ok()
                            | other ->
                                do! cleanup services context place iso true

                                return
                                    Error
                                        $"the resolver did not integrate the changes of {pending.Label} ({files}): {other}"
        }

    /// Runs isolated work: a copy, the work in it, and what it changed (merged later, in order). Work that
    /// fails leaves nothing: its copy goes.
    let private isolated
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (place: Place)
        (key: string)
        (label: string)
        (isolation: Isolation)
        (work: Place -> Eff<HostEnv, Result<Json, string> * string option>)
        : Eff<HostEnv, Result<Json, string> * string option * Pending option> =
        eff {
            match! isolate services context place key label isolation with
            | Error e -> return Error e, None, None
            | Ok iso ->
                let! outcome, session =
                    work
                        { place with
                            Env = Some iso.Environment
                        }

                match outcome with
                | Error _ ->
                    do! cleanup services context place iso false
                    return outcome, session, None
                | Ok _ ->
                    match! collect services context place iso with
                    | Error e ->
                        do! cleanup services context place iso false
                        return Error e, session, None
                    | Ok changes ->
                        return
                            outcome,
                            session,
                            Some
                                {
                                    Isolated = iso
                                    Changes = changes.Changes
                                    Files = changes.Files
                                    Isolation = isolation
                                    Label = label
                                }
        }

    /// Runs one node (its attempts) once its dependencies ended.
    /// A test's fake for a node (T408): its kind, key and value, if the test fakes it. Fan-outs, loops and
    /// waits run (their bodies' nodes and gates are what tests script).
    let private fakeOf
        (services: WorkflowServices)
        (place: Place)
        (node: Node)
        (scope: Map<string, Json>)
        : (string * string * Result<Json, string>) option =
        match services.Fake with
        | None -> None
        | Some fake ->
            let call kind key input =
                fake
                    {
                        Path = place.Prefix + node.Id
                        Kind = kind
                        Key = key
                        Input = input
                    }
                |> Option.map (fun answer -> kind, key, answer)

            match node.Kind with
            | NodeKind.Run line ->
                let line =
                    match Expr.template line with
                    | Ok parts ->
                        match Expr.render scope parts with
                        | Json.String s -> s
                        | other -> Json.serialize other
                    | Error _ -> line

                call "run" line Json.Null
            | NodeKind.Agent(name, input, _) -> call "agent" name (Expr.interpolate scope input)
            | NodeKind.Goal goal -> call "goal" "goal" (Expr.interpolate scope goal)
            | NodeKind.Sub(workflow, inputs) ->
                let name =
                    match workflow with
                    | Json.String name -> name
                    | ir ->
                        match Json.tryField "name" ir with
                        | Some(Json.String name) -> name
                        | _ -> "workflow"

                call "sub" name (Expr.interpolate scope inputs)
            | NodeKind.Ext(kind, settings) -> call "node" kind (Expr.interpolate scope settings)
            | NodeKind.Script script -> call "script" node.Id (Expr.interpolate scope script.Input)
            | NodeKind.FanOut _
            | NodeKind.Loop _
            | NodeKind.Wait _ -> None

    /// How long a script node's code may run without a budget (`wallSeconds`) of its own (T407c): a minute.
    let scriptTimeoutMs = 60_000

    /// A script node's value (T407c, its fake's too): checked against its output type, canonical.
    let private scriptValue (node: Node) (value: Json) : Result<Json, string> =
        match node.Output with
        | Some(_, schema) ->
            match JsonSchemaLite.check "output" schema value with
            | [] -> Ok(Json.canonicalize value)
            | problems -> Error(String.concat "; " problems)
        | None -> Ok(Json.canonicalize value)

    /// An agent's fake answer (T408b): checked against the node's declared output type, else the
    /// agent's own; `$outputs` (`[{kind, intent}]`) split off and checked against the workflow's safe
    /// outputs and the kinds' intent schemas.
    let private fakeAgentAnswer
        (services: WorkflowServices)
        (workflow: Workflow)
        (node: Node)
        (agentName: string)
        (value: Json)
        : Result<Json, string> * (string * Json) list =
        let value, asked =
            match value with
            | Json.Object fields ->
                let outputs =
                    fields |> List.tryFind (fun (k, _) -> k = "$outputs") |> Option.map snd

                Json.Object(fields |> List.filter (fun (k, _) -> k <> "$outputs")), outputs
            | other -> other, None

        let typed =
            match node.Output with
            | Some(name, schema) ->
                match JsonSchemaLite.check "output" schema value with
                | [] -> Ok value
                | issues ->
                    let why = issues |> List.map string |> String.concat "; "
                    Error $"the fake for {agentName} does not fit {name}: {why}"
            | None ->
                match Catalog.tryFind agentName services.Agents with
                | None -> Ok value
                | Some agent ->
                    match Catalog.outputOf services.Agents agent with
                    | None -> Ok value
                    | Some handoff ->
                        match handoff.Read value with
                        | Ok _ -> Ok value
                        | Error issues ->
                            Error $"the fake for {agentName} does not fit {handoff.Name}: {Issue.render issues}"

        let intents =
            match asked with
            | Some(Json.Array items) ->
                items
                |> List.map (fun item ->
                    match Json.tryField "kind" item, Json.tryField "intent" item with
                    | Some(Json.String kind), Some intent ->
                        if not (workflow.Outputs |> List.exists (fun o -> o.Kind = kind)) then
                            Error $"the fake asks for {kind}, which the workflow does not declare (outputs)"
                        else
                            match services.OutputKinds kind with
                            | None -> Error $"no safe-output kind {kind}"
                            | Some outputKind ->
                                match JsonSchemaLite.check "intent" outputKind.Intent intent with
                                | [] -> Ok(kind, intent)
                                | issues ->
                                    let why = issues |> List.map string |> String.concat "; "
                                    Error $"the fake's {kind} intent does not fit: {why}"
                    | _ -> Error "$outputs: [{kind, intent}]")
            | Some _ -> [ Error "$outputs: [{kind, intent}]" ]
            | None -> []

        match
            typed,
            intents
            |> List.tryPick (fun r ->
                match r with
                | Error e -> Some e
                | Ok _ -> None)
        with
        | Error e, _ -> Error e, []
        | Ok _, Some e -> Error e, []
        | Ok value, None -> Ok value, intents |> List.choose Result.toOption

    let rec private runNode
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (workflow: Workflow)
        (place: Place)
        (graph: Graph)
        (scope: Map<string, Json>)
        (sessions: Map<string, string>)
        (ends: Map<string, NodeEnd>)
        (node: Node)
        : Eff<HostEnv, string * NodeEnd * string option * Pending option> =
        eff {
            let run = context.Run.Id
            let deps = graph.Dependencies[node.Id]
            let label = label place node

            let step id kind label input =
                { step id kind label input with
                    Parent = place.Parent
                }

            let skippedDep =
                deps
                |> List.tryFind (fun d ->
                    match ends.TryFind d with
                    | Some(NodeEnd.Skipped _) -> true
                    | _ -> false)

            let wanted =
                match node.When with
                | None -> true
                | Some w ->
                    match Expr.condition w with
                    | Ok e -> Expr.truthy (Expr.eval scope e)
                    | Error _ -> false

            let skip (reason: string) =
                eff {
                    let! _ =
                        context.Step (step (place.Prefix + node.Id) "skip" label node.Id) (fun _ ->
                            Eff.ret (Ok(Json.Object [ "skipped", Json.String reason ])))

                    return node.Id, NodeEnd.Skipped reason, None, None
                }

            match skippedDep with
            | Some d -> return! skip $"{d} was skipped"
            | None when not wanted -> return! skip $"when: {node.When.Value}"
            | None ->
                // One attempt: the value and, for agents, the session it worked in.
                let attemptReal (place: Place) (k: int) : Eff<HostEnv, Result<Json, string> * string option> =
                    // Its commands, goals' diffs and agents work where the place is (an isolated node's worktree).
                    let services =
                        { services with
                            Workspace = services.Open place.Env
                        }

                    let id = if k = 1 then node.Id else $"{node.Id}/retry/{k}"
                    let stepId = place.Prefix + id

                    let childId (kind: string) =
                        $"{kind}-{run}-{place.Dashed}{id.Replace('/', '-')}"

                    match node.Kind with
                    | NodeKind.Run line ->
                        let line =
                            match Expr.template line with
                            | Ok parts ->
                                match Expr.render scope parts with
                                | Json.String s -> s
                                | other -> Json.serialize other
                            | Error _ -> line

                        context.Step (step stepId "run" label line) (fun _ -> command services line)
                        |> Eff.map (fun r -> r, None)
                    | NodeKind.Agent(name, input, agentContext) ->
                        eff {
                            match Catalog.tryFind name services.Agents with
                            | None -> return Error $"no agent {name}", None
                            | Some agent ->
                                match
                                    agentInput
                                        services.Agents
                                        agent
                                        workflow.Instructions
                                        (Expr.interpolate scope input)
                                with
                                | Error e -> return Error e, None
                                | Ok input ->
                                    let child = childId "agent"

                                    let session, mode =
                                        match agentContext with
                                        | AgentContext.Resume other ->
                                            (sessions.TryFind other |> Option.defaultValue child), "resume"
                                        | AgentContext.Fresh -> child, "fresh"

                                    let! ended =
                                        context.Child
                                            (step stepId "agent" label name)
                                            {
                                                Run = child
                                                Kind = "agent"
                                                Title = $"{name}: {label}"
                                                Input =
                                                    invocationTyped
                                                        (outputsLink workflow run)
                                                        node.Output
                                                        agent
                                                        place.Env
                                                        run
                                                        session
                                                        mode
                                                        input
                                                Budget = node.Budget |> Option.defaultValue noLimits
                                            }

                                    match ended with
                                    | RunEnd.Complete(output, _) ->
                                        return
                                            Ok(Json.tryField "output" output |> Option.defaultValue Json.Null),
                                            Some session
                                    | RunEnd.Failed reason -> return Error reason, Some session
                                    | other -> return Error(string other), Some session
                        }
                    | NodeKind.Goal goal ->
                        eff {
                            match GoalCodecs.spec.Decode(Expr.interpolate scope goal) with
                            | Error issues -> return Error("goal: " + Issue.render issues), None
                            | Ok spec ->
                                let spec =
                                    match workflow.Instructions with
                                    | Some text ->
                                        { spec with
                                            Notes = spec.Notes @ [ text ]
                                        }
                                    | None -> spec

                                let! before =
                                    context.Step
                                        (step (stepId + "/before") "checkpoint" $"the workspace before {label}" "")
                                        (fun _ -> snapshot services $"workflow {run} before {stepId}")

                                let! ended =
                                    context.Child
                                        (step stepId "goal" label spec.Objective)
                                        {
                                            Run = childId "goal"
                                            Kind = HostGoals.Kind
                                            Title = spec.Objective
                                            Input = withEnvironment place.Env (GoalCodecs.spec.Encode spec)
                                            Budget = node.Budget |> Option.defaultValue spec.Budget
                                        }

                                match ended with
                                | RunEnd.Complete(output, _) ->
                                    let! diff =
                                        context.Step
                                            (step (stepId + "/diff") "diff" $"what {label} changed" "")
                                            (fun _ ->
                                                diffSince
                                                    services
                                                    (match before with
                                                     | Ok b -> b
                                                     | Error _ -> Json.Null)
                                                    $"workflow {run} after {stepId}")

                                    let field name =
                                        Json.tryField name output |> Option.defaultValue Json.Null

                                    return
                                        Ok(
                                            Json.Object
                                                [
                                                    "checkpoint", field "checkpoint"
                                                    "diff",
                                                    (match diff with
                                                     | Ok d -> d
                                                     | Error _ -> Json.String "")
                                                    "iterations", field "iterations"
                                                ]
                                        ),
                                        None
                                | RunEnd.Failed reason -> return Error("the goal failed: " + reason), None
                                | RunEnd.Impossible evidence ->
                                    return
                                        Error(
                                            "the goal is impossible: "
                                            + (evidence |> List.map _.Summary |> String.concat "; ")
                                        ),
                                        None
                                | RunEnd.Cancelled reason -> return Error("the goal was cancelled: " + reason), None
                        }
                    | NodeKind.FanOut fan ->
                        // The fan-out is a step whose work runs its items: done, it answers with their results;
                        // driven again before, the items that ended answer from the log and only the rest run.
                        context.Step (step stepId "fanOut" label fan.Items) (fun _ ->
                            eff {
                                match Expr.template fan.Items |> Result.map (Expr.render scope) with
                                | Error e -> return Error("items: " + e)
                                | Ok(Json.Array items) when items.Length > fan.MaxItems ->
                                    return Error $"items: {items.Length} items, more than maxItems ({fan.MaxItems})"
                                | Ok(Json.Array items) ->
                                    let body = graphOf fan.Body
                                    let gate = new Threading.SemaphoreSlim(fan.Concurrency)

                                    // The fan-out's place for its items' own steps (isolation, patches, merges).
                                    let fanPlace = { place with Parent = Some stepId }

                                    // One item's body in a place: its result, and whether every node was skipped.
                                    let runItem (index: int) (item: Json) (where: Place) =
                                        eff {
                                            let itemScope = scope.Add("item", item).Add("index", Json.int index)

                                            let! ended =
                                                runGraph
                                                    services
                                                    context
                                                    workflow
                                                    { inside (inside where id) (string index) with
                                                        Parent = Some stepId
                                                    }
                                                    body
                                                    itemScope

                                            match ended.Failed with
                                            | Some reason -> return Error reason, false
                                            | None ->
                                                let skippedOnly =
                                                    not ended.Ends.IsEmpty
                                                    && ended.Ends
                                                       |> Map.forall (fun _ e ->
                                                           match e with
                                                           | NodeEnd.Skipped _ -> true
                                                           | _ -> false)

                                                return Ok(resultOf body ended), skippedOnly
                                        }

                                    let one
                                        (index: int)
                                        (item: Json)
                                        : Eff<HostEnv, Result<Json, string> * bool * Pending option> =
                                        eff {
                                            let! token = Eff.cancellation
                                            do! Eff.ofTask (fun () -> task { do! gate.WaitAsync token })

                                            try
                                                match node.Isolation with
                                                | Some isolation ->
                                                    // Each item in its own worktree (T304d).
                                                    let skipped = ref false

                                                    let! outcome, _, pending =
                                                        isolated
                                                            services
                                                            context
                                                            fanPlace
                                                            $"{stepId}/{index}"
                                                            $"{label} item {index}"
                                                            isolation
                                                            (fun where ->
                                                                runItem index item where
                                                                |> Eff.map (fun (r, s) ->
                                                                    skipped.Value <- s
                                                                    r, None))

                                                    return outcome, skipped.Value, pending
                                                | None ->
                                                    let! outcome, skipped = runItem index item place
                                                    return outcome, skipped, None
                                            finally
                                                gate.Release() |> ignore
                                        }

                                    let! raw = items |> List.mapi one |> Eff.all

                                    // Isolated items' changes come back in item order; one that does not apply
                                    // counts as a failed item.
                                    let results = ResizeArray<Result<Json, string> * bool>()

                                    for outcome, skipped, pending in raw do
                                        match outcome, pending with
                                        | Ok _, Some pending ->
                                            match! merge services context fanPlace pending with
                                            | Ok() -> results.Add((outcome, skipped))
                                            | Error reason -> results.Add((Error reason, false))
                                        | _ -> results.Add((outcome, skipped))

                                    let results = List.ofSeq results

                                    let succeeded =
                                        results
                                        |> List.filter (fun (r, skipped) -> Result.isOk r && not skipped)
                                        |> List.length

                                    let failures =
                                        results
                                        |> List.choose (fun (r, _) ->
                                            match r with
                                            | Error e -> Some e
                                            | Ok _ -> None)

                                    let value =
                                        results
                                        |> List.map (fun (r, skipped) ->
                                            match r with
                                            | Ok _ when skipped -> Json.Null
                                            | Ok v -> v
                                            | Error e -> Json.Object [ "error", Json.String e ])
                                        |> Json.Array

                                    let held =
                                        match fan.Join with
                                        | Join.All -> failures.IsEmpty
                                        | Join.Any -> succeeded >= 1
                                        | Join.AtLeast n -> succeeded >= n

                                    if held then
                                        return Ok(Json.canonicalize value)
                                    else
                                        let first =
                                            failures
                                            |> List.tryHead
                                            |> Option.map (fun e -> "; first failure: " + e)
                                            |> Option.defaultValue ""

                                        return
                                            Error
                                                $"join {fan.Join}: {succeeded} of {items.Length} items succeeded{first}"
                                | Ok other -> return Error $"items: not a list but {Json.describe other}"
                            })
                        |> Eff.map (fun r -> r, None)
                    | NodeKind.Loop loop ->
                        context.Step (step stepId "loop" label loop.Until) (fun _ ->
                            eff {
                                let body = graphOf loop.Body
                                let mutable previous = Json.Null
                                let mutable outcome = None
                                let mutable iteration = 0

                                while outcome.IsNone do
                                    iteration <- iteration + 1

                                    let iterScope =
                                        scope.Add("iteration", Json.int iteration).Add("previous", previous)

                                    let! ended =
                                        runGraph
                                            services
                                            context
                                            workflow
                                            { inside (inside place id) (string iteration) with
                                                Parent = Some stepId
                                            }
                                            body
                                            iterScope

                                    match ended.Failed with
                                    | Some reason -> outcome <- Some(Error $"iteration {iteration}: {reason}")
                                    | None ->
                                        let result = resultOf body ended

                                        let holds =
                                            match Expr.condition loop.Until with
                                            | Ok e -> Expr.truthy (Expr.eval (ended.Scope.Add("result", result)) e)
                                            | Error _ -> false

                                        if holds then
                                            outcome <- Some(Ok(Json.canonicalize result))
                                        elif iteration >= loop.Max then
                                            outcome <-
                                                Some(
                                                    Error
                                                        $"until ({loop.Until.Trim()}) did not hold after {loop.Max} iterations"
                                                )
                                        else
                                            previous <- result

                                return outcome.Value
                            })
                        |> Eff.map (fun r -> r, None)
                    | NodeKind.Sub(inner, inputs) ->
                        eff {
                            match checkWith services inner (Expr.interpolate scope inputs) with
                            | Error problems -> return Error("sub: " + String.concat "; " problems), None
                            | Ok(plan, resolved) ->
                                let! ended =
                                    context.Child
                                        (step stepId "sub" label plan.Workflow.Name)
                                        {
                                            Run = childId "workflow"
                                            Kind = Kind
                                            Title = plan.Workflow.Name
                                            Input = withEnvironment place.Env (input inner resolved)
                                            Budget = node.Budget |> Option.defaultValue plan.Workflow.Budget
                                        }

                                match ended with
                                | RunEnd.Complete(output, _) -> return Ok output, None
                                | RunEnd.Failed reason -> return Error("the workflow failed: " + reason), None
                                | other -> return Error(string other), None
                        }
                    | NodeKind.Wait gate ->
                        eff {
                            // The gate as it is first met, recorded: its question, its request's key, and its
                            // deadline from the clock then, so a restart waits for the same.
                            let! recorded =
                                context.Step
                                    { step (stepId + "/gate") "gate" label stepId with
                                        Parent = place.Parent
                                    }
                                    (fun _ ->
                                        eff {
                                            let! now = Clock.now
                                            let at = now.UnixMicroseconds

                                            let deadline (seconds: int) =
                                                [ "deadline", Json.int64 (at + int64 seconds * 1_000_000L) ]

                                            match gate with
                                            | WaitGate.Approval(question, timeout) ->
                                                let question =
                                                    match Expr.interpolate scope (Json.String question) with
                                                    | Json.String text -> text
                                                    | other -> Json.serialize other

                                                return
                                                    Ok(
                                                        Json.Object(
                                                            [
                                                                "kind", Json.String "approval"
                                                                "question", Json.String question
                                                                "key", Json.String $"workflow/{run}/{stepId}"
                                                                "resource", Json.String $"{workflow.Name}/{stepId}"
                                                            ]
                                                            @ (timeout |> Option.map deadline |> Option.defaultValue [])
                                                        )
                                                    )
                                            | WaitGate.Timer(Some seconds, _) ->
                                                return
                                                    Ok(Json.Object([ "kind", Json.String "timer" ] @ deadline seconds))
                                            | WaitGate.Timer(None, Some until) ->
                                                let instant =
                                                    DateTimeOffset.Parse(
                                                        until,
                                                        Globalization.CultureInfo.InvariantCulture,
                                                        Globalization.DateTimeStyles.AssumeUniversal
                                                    )

                                                let micros =
                                                    (instant.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10L

                                                return
                                                    Ok(
                                                        Json.Object
                                                            [
                                                                "kind", Json.String "timer"
                                                                "deadline", Json.int64 micros
                                                            ]
                                                    )
                                            | WaitGate.Timer(None, None) -> return Error "a timer without a time"
                                        })

                            match recorded with
                            | Error e -> return Error e, None
                            | Ok gateJson ->
                                let reason =
                                    match Json.tryField "question" gateJson with
                                    | Some(Json.String question) -> "approval: " + question
                                    | _ -> "timer"

                                // The step waits (durably: a restart leaves it waiting, and the host finishes it
                                // when the gate opens: `Gates.resume`); here the same work finishes it.
                                let! waited =
                                    context.Step
                                        { step stepId "wait" label reason with
                                            Parent = place.Parent
                                        }
                                        (fun handle ->
                                            eff {
                                                let prefix = $"step/{stepId}/{handle.Attempt}"

                                                let! _ =
                                                    context.Send (prefix + "/wait") (Command.WaitStep(stepId, reason))

                                                let! outcome = services.Gate run gateJson
                                                let! _ = context.Send (prefix + "/resume") (Command.ResumeStep stepId)
                                                return outcome
                                            })

                                return waited, None
                        }
                    | NodeKind.Ext(kind, settings) ->
                        let settings = Expr.interpolate scope settings

                        context.Step (step stepId "node" label kind) (fun _ ->
                            eff {
                                match services.Nodes kind with
                                | None -> return Error $"no extension node kind {kind}"
                                | Some contributed ->
                                    let! workspace = services.Workspace

                                    let call: WorkflowNodeCall =
                                        {
                                            Run = run
                                            Node = stepId
                                            Workspace =
                                                match workspace with
                                                | Ok handle -> handle.Layout.Workspace
                                                | Error _ -> ""
                                            Settings = settings
                                        }

                                    match!
                                        Eff.catch (
                                            Eff.delay (fun () ->
                                                ExtensionEnv.within contributed.Env (contributed.Value.Run call))
                                        )
                                    with
                                    | Ok(Ok value) -> return Ok(Json.canonicalize value)
                                    | Ok(Error reason) -> return Error reason
                                    | Error e ->
                                        return
                                            Error
                                                $"{contributed.Extension}/{contributed.Id} failed: {e.GetType().Name}"
                            })
                        |> Eff.map (fun r -> r, None)
                    | NodeKind.Script script ->
                        // Code as a node (T407c): its input checked against its type, its value against the
                        // node's output type before it is recorded (a bad value fails the node, never journaled).
                        let input = Expr.interpolate scope script.Input

                        context.Step (step stepId "script" label script.Language) (fun _ ->
                            eff {
                                let problems =
                                    match script.InputType with
                                    | Some inputType -> JsonSchemaLite.check "input" inputType input
                                    | None -> []

                                if not problems.IsEmpty then
                                    return Error(String.concat "; " problems)
                                else
                                    match!
                                        services.Script
                                            {
                                                Run = run
                                                Node = stepId
                                                Script = script
                                                Input = input
                                                TimeoutMs =
                                                    node.Budget
                                                    |> Option.bind _.WallSeconds
                                                    |> Option.map (fun s -> int (min s 86_400L) * 1000)
                                                    |> Option.defaultValue scriptTimeoutMs
                                            }
                                    with
                                    | Ok value -> return scriptValue node value
                                    | Error reason -> return Error reason
                            })
                        |> Eff.map (fun r -> r, None)

                // An isolated node (not a fan-out: its items are) works in its own worktree; its patch is
                // merged by its graph, after its wave, in node order.
                // A node with an environment of its own (T304f) works there: an environment made from the
                // named spec of config (`<node>/env`, recorded, so replay finds it), the workspace's directory
                // unless the spec names another. Copies its work makes are laid over that spec.

                // A test's fake answers instead of the work (T408), recorded as the node's step.
                let attemptIn (place: Place) (k: int) : Eff<HostEnv, Result<Json, string> * string option> =
                    let id = if k = 1 then node.Id else $"{node.Id}/retry/{k}"
                    let stepId = place.Prefix + id

                    match fakeOf services place node scope with
                    | Some(kind, key, answer) ->
                        eff {
                            // An agent's fake fits its output's type, and may ask for safe outputs (`$outputs`).
                            let answer, intents =
                                match kind, answer with
                                | "agent", Ok value -> fakeAgentAnswer services workflow node key value
                                | "script", Ok value -> scriptValue node value, []
                                | _ -> answer, []

                            let! value =
                                context.Step (step stepId kind label ("fake: " + key)) (fun _ -> Eff.ret answer)

                            // Its intents, recorded in the run as an agent's are (`outputs/<kind>/...`).
                            for i, (outputKind, intent) in List.indexed intents do
                                let! _ =
                                    context.Step
                                        { RunProgram.step
                                              $"outputs/{outputKind}/{stepId}/{i + 1}"
                                              "intent"
                                              outputKind
                                              (Json.serializeCanonical intent) with
                                            Parent = None
                                        }
                                        (fun _ -> Eff.ret (Ok intent))

                                ()

                            return value, None
                        }
                    | None -> attemptReal place k

                let placed: Eff<HostEnv, Result<Place, string>> =
                    match node.Env with
                    | None -> Eff.ret (Ok place)
                    | Some specName ->
                        eff {
                            let! recorded =
                                context.Step
                                    { step
                                          (place.Prefix + node.Id + "/env")
                                          "env"
                                          $"the {specName} environment for {label}"
                                          (place.Prefix + node.Id) with
                                        Parent = place.Parent
                                    }
                                    (fun _ ->
                                        effResult {
                                            let! id = services.CreateEnvironment (Some specName) specName None None
                                            return Json.Object [ "environment", Json.String id ]
                                        })

                            match recorded with
                            | Ok json ->
                                match Json.tryField "environment" json with
                                | Some(Json.String id) ->
                                    return
                                        Ok
                                            { place with
                                                Env = Some id
                                                Spec = Some specName
                                            }
                                | _ -> return Error $"the {specName} environment gave no id"
                            | Error e -> return Error e
                        }

                // An isolated node (not a fan-out: its items are) works in its own worktree; its patch is
                // merged by its graph, after its wave, in node order.
                let attempt (k: int) : Eff<HostEnv, Result<Json, string> * string option * Pending option> =
                    eff {
                        match! placed with
                        | Error e -> return Error e, None, None
                        | Ok place ->
                            match node.Isolation, node.Kind with
                            | Some isolation, kind when kind.Name <> "fanOut" ->
                                let id = if k = 1 then node.Id else $"{node.Id}/retry/{k}"

                                return!
                                    isolated services context place (place.Prefix + id) label isolation (fun p ->
                                        attemptIn p k)
                            | _ ->
                                return! attemptIn place k |> Eff.map (fun (outcome, session) -> outcome, session, None)
                    }

                let mutable k = 1
                let mutable result = None

                while result.IsNone do
                    let! outcome, session, pending = attempt k

                    match outcome with
                    | Ok value -> result <- Some(NodeEnd.Done value, session, pending)
                    | Error _ when k <= node.Retry -> k <- k + 1
                    | Error reason when node.ContinueOnError -> result <- Some(NodeEnd.Continued reason, session, None)
                    | Error reason -> result <- Some(NodeEnd.Failed reason, session, None)

                let ended, session, pending = result.Value
                return node.Id, ended, session, pending
        }

    /// Runs a graph's waves in order, a wave's nodes at once; stops after a wave with a failure.
    and private runGraph
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (workflow: Workflow)
        (place: Place)
        (graph: Graph)
        (scope0: Map<string, Json>)
        : Eff<HostEnv, Ended> =
        eff {
            let byId = graph.Nodes |> List.map (fun n -> n.Id, n) |> Map.ofList
            let mutable scope = scope0
            let mutable sessions = Map.empty
            let mutable ends = Map.empty
            let mutable failed = None

            for wave in graph.Waves do
                if failed.IsNone then
                    let nodes = wave |> List.map (fun id -> byId[id])
                    let scopeNow, sessionsNow, endsNow = scope, sessions, ends

                    let! results =
                        nodes
                        |> List.map (runNode services context workflow place graph scopeNow sessionsNow endsNow)
                        |> Eff.all

                    // Isolated nodes' changes come back in the order the nodes are written; one that does not
                    // apply fails its node.
                    let merged = Collections.Generic.Dictionary<string, NodeEnd>()

                    for id, ended, _, pending in results do
                        match ended, pending with
                        | NodeEnd.Done _, Some pending ->
                            match! merge services context place pending with
                            | Ok() -> ()
                            | Error reason ->
                                merged[id] <-
                                    if byId[id].ContinueOnError then
                                        NodeEnd.Continued reason
                                    else
                                        NodeEnd.Failed reason
                        | _ -> ()

                    for id, ended, session, _ in results do
                        let ended =
                            match merged.TryGetValue id with
                            | true, replaced -> replaced
                            | _ -> ended

                        ends <- ends.Add(id, ended)

                        match session with
                        | Some s -> sessions <- sessions.Add(id, s)
                        | None -> ()

                        match ended with
                        | NodeEnd.Done value -> scope <- scope.Add(id, value)
                        | NodeEnd.Continued reason ->
                            scope <- scope.Add(id, Json.Object [ "error", Json.String reason ])
                        | NodeEnd.Skipped _ -> scope <- scope.Add(id, Json.Null)
                        | NodeEnd.Failed reason ->
                            if failed.IsNone then
                                failed <- Some $"{place.Prefix}{id} failed: {reason}"

            return
                {
                    Ends = ends
                    Scope = scope
                    Failed = failed
                }
        }

    /// Checks a workflow and its inputs (for `sub` nodes, before `check` below is defined).
    and private checkWith
        (services: WorkflowServices)
        (workflow: Json)
        (inputs: Json)
        : Result<Plan * Json, string list> =
        let tools =
            {
                Agents = services.Agents
                Nodes = services.Nodes
                Formats = []
                OutputKinds = services.OutputKinds
                Worker = Some services.Worker
                Require = noComponents

                Shipped = []
            }

        match Validate.json (catalogs tools) workflow with
        | Error problems -> Error problems
        | Ok plan -> Ir.inputs plan.Workflow inputs |> Result.map (fun inputs -> plan, inputs)

    /// The evidence of a workflow's end: how each node ended.
    let private evidence (plan: Plan) (ends: Map<string, NodeEnd>) : Evidence list =
        [
            for node in plan.Workflow.Nodes do
                match ends.TryFind node.Id with
                | Some ended ->
                    {
                        Kind = "node"
                        Summary = $"{node.Id}: {ended}"
                        Detail = Json.Null
                    }
                | None -> ()
        ]

    /// The workspace's `origin` remote, as a target (`host/owner/repo`).
    let private origin (services: WorkflowServices) : Eff<HostEnv, Result<string, string>> =
        eff {
            match! services.Workspace with
            | Error reason -> return Error("the workspace is not available: " + reason)
            | Ok handle ->
                let! token = Eff.cancellation

                let spec: Lem.Effects.Command =
                    {
                        Spec =
                            {
                                Program = Program.Exec("git", [ "remote"; "get-url"; "origin" ])
                                Cwd = Some handle.Layout.Workspace
                                Env = Inherit []
                            }
                        Stdin = [||]
                    }

                match! Eff.ofTask (fun () -> handle.Client.Shell.Run spec token) with
                | Error e -> return Error(string e)
                | Ok output when output.ExitCode = 0 ->
                    let url = (utf8.GetString output.Stdout).Trim()

                    match OutputTargets.ofRemote url with
                    | Some target -> return Ok target
                    | None -> return Error $"origin ({url}) is no host/owner/repo remote: set the output's target"
                | Ok _ -> return Error "the workspace has no origin remote: set the output's target"
        }

    /// Where each declared safe output goes and which applier carries it out (`outputs/resolve`, T405),
    /// recorded before any node runs: a workflow whose outputs have no applier fails then, not halfway.
    let private resolveOutputs
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (workflow: Workflow)
        : Eff<HostEnv, Result<Json, string>> =
        context.Step (step "outputs/resolve" "outputs" "where the safe outputs go" "") (fun _ ->
            eff {
                let problems = ResizeArray<string>()
                let resolved = ResizeArray<string * Json>()

                for decl in workflow.Outputs do
                    let! target =
                        match decl.Target with
                        | Some t -> Eff.ret (Ok t)
                        | None -> origin services

                    match target with
                    | Error e -> problems.Add $"{decl.Kind}: {e}"
                    | Ok target ->
                        match SafeOutput.find services.Appliers decl.Kind target with
                        | None -> problems.Add $"{decl.Kind}: no safe-output applier serves {target}"
                        | Some applier ->
                            resolved.Add(
                                decl.Kind,
                                Json.Object [ "applier", Json.String applier.Name; "target", Json.String target ]
                            )

                if problems.Count = 0 then
                    return Ok(Json.Object(List.ofSeq resolved))
                else
                    return Error(String.concat "; " problems)
            })

    /// Applies the safe outputs the workflow's agents asked for (T405), after its graph: the intents as
    /// recorded (`outputs/collect`), each validated (`<intent>/validate`; any problem fails the run before
    /// anything is applied), previewed (`/preview`; staged outputs stop there), approved by a person when
    /// the workflow asks (`/approve`, a `safeOutput.apply` gate on `<kind>/<target>`), and applied
    /// (`/apply`, keyed `<run>/outputs/<kind>/<n>`, idempotent). What happened is evidence of the run.
    let private applyOutputs
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (workflow: Workflow)
        (resolved: Json)
        : Eff<HostEnv, Result<Evidence list, string>> =
        eff {
            let run = context.Run.Id

            let! collected =
                context.Step (step "outputs/collect" "outputs" "the safe outputs asked for" "") (fun _ ->
                    eff {
                        let! state = services.RunState run

                        return
                            Ok(
                                Json.Array
                                    [
                                        for decl in workflow.Outputs do
                                            for n in 1 .. decl.Max do
                                                match Lem.Runs.Run.output $"outputs/{decl.Kind}/{n}" state with
                                                | Some intent ->
                                                    Json.Object
                                                        [
                                                            "intent", intent
                                                            "kind", Json.String decl.Kind
                                                            "slot", Json.int n
                                                        ]
                                                | None -> ()
                                    ]
                            )
                    })

            match collected with
            | Error e -> return Error e
            | Ok collected ->
                let intents =
                    match collected with
                    | Json.Array items ->
                        items
                        |> List.choose (fun item ->
                            match
                                Json.tryField "kind" item, Json.tryField "slot" item, Json.tryField "intent" item
                            with
                            | Some(Json.String kind), Some(Json.Number slot), Some intent ->
                                let decl = workflow.Outputs |> List.find (fun d -> d.Kind = kind)

                                let target, applierName =
                                    match Json.tryField kind resolved with
                                    | Some r ->
                                        (match Json.tryField "target" r with
                                         | Some(Json.String t) -> t
                                         | _ -> ""),
                                        (match Json.tryField "applier" r with
                                         | Some(Json.String a) -> a
                                         | _ -> "")
                                    | None -> "", ""

                                let n = JsonNumber.tryToInt slot |> Option.defaultValue 0

                                let call: SafeOutputCall =
                                    {
                                        Kind = kind
                                        Intent = intent
                                        Target = target
                                        Key = $"{run}/outputs/{kind}/{n}"
                                        // Filled in by the steps' work (`placed`): replay has no workspace.
                                        Workspace = ""
                                    }

                                Some(decl, n, applierName, call)
                            | _ -> None)
                    | _ -> []

                let applierOf (name: string) =
                    services.Appliers |> List.tryFind (fun a -> a.Name = name)

                // A call with the workspace's path, for an applier's work.
                let placed (call: SafeOutputCall) : Eff<HostEnv, Result<SafeOutputCall, string>> =
                    eff {
                        match! services.Workspace with
                        | Ok handle ->
                            return
                                Ok
                                    { call with
                                        Workspace = handle.Layout.Workspace
                                    }
                        | Error e -> return Error("the workspace is not available: " + e)
                    }

                let withPlaced (call: SafeOutputCall) (work: SafeOutputCall -> Eff<HostEnv, Result<'T, string>>) =
                    eff {
                        match! placed call with
                        | Error e -> return Error e
                        | Ok call -> return! work call
                    }

                // Every intent is validated before any is applied.
                let problems = ResizeArray<string>()

                for (_, n, applierName, call) in intents do
                    let prefix = $"outputs/{call.Kind}/{n}"

                    let! checkedOut =
                        context.Step (step (prefix + "/validate") "output" $"check {call.Kind} #{n}" prefix) (fun _ ->
                            match applierOf applierName with
                            | None -> Eff.ret (Error $"no applier {applierName}")
                            | Some applier ->
                                withPlaced call applier.Validate
                                |> Eff.map (Result.map (List.map Json.String >> Json.Array)))

                    match checkedOut with
                    | Error e -> problems.Add $"{prefix}: {e}"
                    | Ok(Json.Array []) -> ()
                    | Ok(Json.Array found) ->
                        for p in found do
                            match p with
                            | Json.String text -> problems.Add $"{prefix}: {text}"
                            | _ -> ()
                    | Ok _ -> ()

                if problems.Count > 0 then
                    return Error("they do not validate: " + String.concat "; " problems)
                else
                    let evidence = ResizeArray<Evidence>()
                    let mutable failure = None

                    for (decl, n, applierName, call) in intents do
                        if failure.IsNone then
                            let prefix = $"outputs/{call.Kind}/{n}"
                            let applier = applierOf applierName

                            // Canonical: the store keeps JSON canonical, and replay compares.
                            let detail (more: (string * Json) list) =
                                Json.canonicalize
                                <| Json.Object(
                                    [
                                        "key", Json.String call.Key
                                        "kind", Json.String call.Kind
                                        "slot", Json.int n
                                        "target", Json.String call.Target
                                    ]
                                    @ more
                                )

                            let! previewed =
                                context.Step
                                    (step (prefix + "/preview") "output" $"preview {call.Kind} #{n}" prefix)
                                    (fun _ ->
                                        match applier with
                                        | None -> Eff.ret (Error $"no applier {applierName}")
                                        | Some applier ->
                                            withPlaced call applier.Preview |> Eff.map (Result.map Json.String))

                            match previewed with
                            | Error e -> failure <- Some $"{prefix}: {e}"
                            | Ok preview when decl.Staged ->
                                evidence.Add
                                    {
                                        Kind = "safe-output"
                                        Summary = $"{call.Kind} #{n} to {call.Target}: staged, not applied"
                                        Detail = detail [ "preview", preview; "status", Json.String "staged" ]
                                    }
                            | Ok preview ->
                                // A person approves it first, when the workflow asks.
                                let! approved =
                                    if not decl.Approval then
                                        Eff.ret (Ok(true, ""))
                                    else
                                        eff {
                                            let gateId = prefix + "/approve"

                                            let firstLine =
                                                match preview with
                                                | Json.String text ->
                                                    text.Split('\n')
                                                    |> Array.map (fun l -> l.Trim().TrimStart('#').Trim())
                                                    |> Array.tryFind (fun l -> l <> "")
                                                    |> Option.defaultValue ""
                                                | _ -> ""

                                            let question =
                                                let line = $"Apply {call.Kind} to {call.Target}: {firstLine}"

                                                if line.Length > 200 then
                                                    line.Substring(0, 199) + "…"
                                                else
                                                    line

                                            let! gate =
                                                context.Step (step (gateId + "/gate") "gate" question gateId) (fun _ ->
                                                    Eff.ret (
                                                        Ok(
                                                            Json.Object
                                                                [
                                                                    "action", Json.String "safeOutput.apply"
                                                                    "key", Json.String $"workflow/{run}/{gateId}"
                                                                    "kind", Json.String "approval"
                                                                    "question", Json.String question
                                                                    "resource",
                                                                    Json.String $"{call.Kind}/{call.Target}"
                                                                ]
                                                        )
                                                    ))

                                            match gate with
                                            | Error e -> return Error e
                                            | Ok gateJson ->
                                                let! waited =
                                                    context.Step
                                                        (step gateId "wait" question ("approval: " + question))
                                                        (fun handle ->
                                                            eff {
                                                                let at = $"step/{gateId}/{handle.Attempt}"

                                                                let! _ =
                                                                    context.Send
                                                                        (at + "/wait")
                                                                        (Command.WaitStep(
                                                                            gateId,
                                                                            "approval: " + question
                                                                        ))

                                                                let! outcome = services.Gate run gateJson

                                                                let! _ =
                                                                    context.Send
                                                                        (at + "/resume")
                                                                        (Command.ResumeStep gateId)

                                                                return outcome
                                                            })

                                                match waited with
                                                | Error e -> return Error e
                                                | Ok value ->
                                                    let reason =
                                                        match Json.tryField "reason" value with
                                                        | Some(Json.String r) -> r
                                                        | _ -> "not approved"

                                                    return
                                                        Ok(
                                                            Json.tryField "approved" value = Some(Json.Bool true),
                                                            reason
                                                        )
                                        }

                                match approved with
                                | Error e -> failure <- Some $"{prefix}: {e}"
                                | Ok(false, reason) ->
                                    evidence.Add
                                        {
                                            Kind = "safe-output"
                                            Summary = $"{call.Kind} #{n} to {call.Target}: not approved ({reason})"
                                            Detail = detail [ "preview", preview; "status", Json.String "refused" ]
                                        }
                                | Ok(true, _) ->
                                    let! result =
                                        context.Step
                                            (step (prefix + "/apply") "output" $"apply {call.Kind} #{n}" call.Key)
                                            (fun _ ->
                                                match applier with
                                                | None -> Eff.ret (Error $"no applier {applierName}")
                                                | Some applier ->
                                                    withPlaced call applier.Apply
                                                    |> Eff.map (Result.map Json.canonicalize))

                                    match result with
                                    | Error e -> failure <- Some $"{prefix}: {e}"
                                    | Ok value ->
                                        let fits =
                                            match services.OutputKinds call.Kind with
                                            | Some kind -> JsonSchemaLite.check "result" kind.Result value
                                            | None -> []

                                        let url =
                                            match Json.tryField "url" value with
                                            | Some(Json.String u) -> " " + u
                                            | _ -> ""

                                        evidence.Add
                                            {
                                                Kind = "safe-output"
                                                Summary =
                                                    $"{call.Kind} #{n} to {call.Target}: applied{url}"
                                                    + (if fits.IsEmpty then
                                                           ""
                                                       else
                                                           " (its result does not fit the kind: "
                                                           + String.concat "; " fits
                                                           + ")")
                                                Detail = detail [ "result", value; "status", Json.String "applied" ]
                                            }

                    match failure with
                    | Some reason -> return Error reason
                    | None -> return Ok(List.ofSeq evidence)
        }

    /// A plain-code workflow's `lem.*` call as a node (T403): the call's kind and spec, with the node
    /// options it was given (`title`, `budget`, `retry`, `continueOnError`, `isolation`, `env`, `output`).
    let private scriptNode (kind: string) (spec: Json) (options: Json) : Result<Json, string> =
        let extra =
            match options with
            | Json.Object fields ->
                fields
                |> List.filter (fun (k, _) ->
                    List.contains
                        k
                        [
                            "title"
                            "budget"
                            "retry"
                            "continueOnError"
                            "isolation"
                            "env"
                            "output"
                            "context"
                        ])
            | _ -> []

        let field (name: string) =
            Json.tryField name spec |> Option.defaultValue Json.Null

        match kind with
        | "run"
        | "goal"
        | "sub"
        | "wait" -> Ok(Json.Object([ kind, spec ] @ extra))
        | "agent" -> Ok(Json.Object([ "agent", field "agent"; "input", field "input" ] @ extra))
        | "node" -> Ok(Json.Object([ "node", field "node"; "settings", field "settings" ] @ extra))
        | other -> Error $"lem.{other}: not a kind of step"

    /// Runs a plain-code workflow (T403) in the worker: each `lem.*` call of its code is a node of its own
    /// (`<id>`, by call order unless named), run as a one-node graph so budgets, isolation, environments,
    /// gates and agents' safe outputs work as in the IR; `<id>/call` records the calls that ended before it
    /// (the graph of what ran). A run driven again runs the code again from the top: its finished steps
    /// answer from the log, as the code is deterministic.
    let rec private runScript
        (services: WorkflowServices)
        (context: RunContext<HostEnv>)
        (workflow: Workflow)
        (place: Place)
        (inputs: Json)
        (script: WorkflowScript)
        : Eff<HostEnv, Result<Json, string>> =
        let types = Json.Object workflow.Types

        // `lem.notify(text)` (T304j): a durable step `<id>` (kind `notify`) whose work posts the note on the
        // run, keyed by the step: a run driven again answers from the step, and a work run again after a
        // restart sends the same command (a duplicate), so the note is recorded and told once.
        let notify (id: string) (text: string) : Eff<HostEnv, Result<Json, string>> =
            // A long note is cut to the run's limit rather than failing the workflow.
            let text =
                match text.Trim() with
                | long when long.Length > Lem.Runs.Run.NoteMaxChars ->
                    long.Substring(0, Lem.Runs.Run.NoteMaxChars - 1).TrimEnd() + "…"
                | text -> text

            let label =
                match text.IndexOf '\n' with
                | -1 -> text
                | i -> text.Substring(0, i).Trim()

            context.Step
                { RunProgram.step id "notify" label (Json.serializeCanonical (Json.String text)) with
                    Parent = place.Parent
                }
                (fun _ ->
                    eff {
                        if text = "" then
                            return Error "lem.notify: the note is empty"
                        else
                            match! context.Send ("note/" + id) (Lem.Runs.Command.Note(None, text)) with
                            | Accepted appended ->
                                if appended.Count > 0 then
                                    do! services.Noted context.Run.Id appended.First text

                                return Ok Json.Null
                            | Rejected rejection -> return Error $"lem.notify: {rejection.Message}"
                            | Stopped -> return Error "lem.notify: the run's actor stopped"
                    })

        let callStep (kind: string) (spec: Json) (options: Json) : Eff<HostEnv, Result<Json, string>> =
            eff {
                let id =
                    match Json.tryField "id" options with
                    | Some(Json.String id) -> id
                    | _ -> ""

                let after = Json.tryField "after" options |> Option.defaultValue (Json.Array [])

                // The call, recorded once: what ended before it, and a workflow of the catalog it names,
                // resolved then (so a replay, or the catalog changing, gives the same).
                let! recorded =
                    context.Step
                        { RunProgram.step (id + "/call") "call" kind (Json.serializeCanonical after) with
                            Parent = place.Parent
                        }
                        (fun _ ->
                            eff {
                                let! resolved =
                                    match kind, Json.tryField "workflow" spec with
                                    | "sub", Some(Json.String name) -> services.WorkflowNamed name
                                    | _ -> Eff.ret None

                                return
                                    Ok(
                                        Json.Object(
                                            [ "after", after; "kind", Json.String kind ]
                                            @ (resolved
                                               |> Option.map (fun ir -> [ "workflow", ir ])
                                               |> Option.defaultValue [])
                                        )
                                    )
                            })

                let spec =
                    match recorded |> Result.toOption |> Option.bind (Json.tryField "workflow"), spec with
                    | Some ir, Json.Object fields ->
                        Json.Object(fields |> List.map (fun (k, v) -> if k = "workflow" then k, ir else k, v))
                    | _ -> spec

                match scriptNode kind spec options with
                | Error e -> return Error e
                | Ok node ->
                    let ir =
                        Json.Object
                            [
                                "name", Json.String workflow.Name
                                "nodes", Json.Object [ id, node ]
                                if not workflow.Types.IsEmpty then
                                    "types", types
                            ]

                    let tools =
                        {
                            Agents = services.Agents
                            Nodes = services.Nodes
                            Formats = []
                            OutputKinds = services.OutputKinds
                            Worker = Some services.Worker
                            Require = noComponents

                            Shipped = []
                        }

                    match
                        Validate.json (catalogsWith tools (services.Copies >> Option.isSome) services.EnvExists) ir
                    with
                    | Error problems -> return Error($"step {id}: " + String.concat "; " problems)
                    | Ok one ->
                        let graph =
                            {
                                Nodes = one.Workflow.Nodes
                                Dependencies = one.Dependencies
                                Waves = one.Waves
                                Result = None
                            }

                        let! ended =
                            runGraph
                                services
                                context
                                { workflow with
                                    Nodes = one.Workflow.Nodes
                                }
                                place
                                graph
                                (Map.ofList [ "inputs", inputs ])

                        match ended.Failed with
                        | Some reason -> return Error reason
                        | None -> return Ok(ended.Scope.TryFind id |> Option.defaultValue Json.Null)
            }

        let step (kind: string) (spec: Json) (options: Json) : Eff<HostEnv, Result<Json, string>> =
            match kind, Json.tryField "id" options with
            | "notify", Some(Json.String id) ->
                match spec with
                | Json.String text -> notify id text
                | other -> notify id (Json.serialize other)
            | "notify", _ -> EffResult.error "lem.notify: a note needs a step id"
            | _ -> callStep kind spec options

        services.Worker
            {
                Run = context.Run.Id
                Code = script.Code
                Inputs = inputs
                Step = step
                Mode = WorkerMode.Code
                Session = context.Run.Id
                TimeoutMs = None
            }

    /// The program of runs of kind `workflow`.
    let private drive (services: WorkflowServices) (context: RunContext<HostEnv>) : Eff<HostEnv, ProgramEnd> =
        eff {
            let input = context.Run.Input

            // A sub workflow of an isolated node works in the node's worktree (T304d).
            let environment =
                match Json.tryField "environment" input with
                | Some(Json.String id) -> Some id
                | _ -> None

            let catalogs =
                catalogsWith
                    {
                        Agents = services.Agents
                        Nodes = services.Nodes
                        Formats = []
                        OutputKinds = services.OutputKinds
                        Worker = Some services.Worker
                        Require = noComponents

                        Shipped = []
                    }
                    (services.Copies >> Option.isSome)
                    services.EnvExists

            let parsed =
                match Json.tryField "workflow" input with
                | Some workflow ->
                    Validate.json
                        { catalogs with
                            ScriptLanguage = services.ScriptLanguage
                        }
                        workflow
                | None -> Error [ "the run's input has no workflow" ]

            match parsed with
            | Error problems -> return ProgramEnd.Fail("the workflow does not validate: " + String.concat "; " problems)
            | Ok plan ->
                match Ir.inputs plan.Workflow (Json.tryField "inputs" input |> Option.defaultValue Json.Null) with
                | Error problems -> return ProgramEnd.Fail("inputs: " + String.concat "; " problems)
                | Ok inputs ->
                    let graph =
                        {
                            Nodes = plan.Workflow.Nodes
                            Dependencies = plan.Dependencies
                            Waves = plan.Waves
                            Result = plan.Workflow.Result
                        }

                    // Safe outputs (T405): where they go and who applies them, before any node runs.
                    let! resolved =
                        match plan.Workflow.Outputs with
                        | [] -> Eff.ret (Ok Json.Null)
                        // Under a test's fakes (T408), outputs go nowhere.
                        | _ when services.Fake.IsSome -> Eff.ret (Ok Json.Null)
                        | _ -> resolveOutputs services context plan.Workflow

                    match resolved with
                    | Error reason -> return ProgramEnd.Fail("safe outputs: " + reason)
                    | Ok resolved ->

                        // A plain-code workflow (T403): its code runs in the worker, each `lem.*` call a node.
                        let! ended, scripted =
                            match plan.Workflow.Script with
                            | Some script ->
                                runScript services context plan.Workflow (top environment) inputs script
                                |> Eff.map (fun outcome ->
                                    match outcome with
                                    | Ok value ->
                                        {
                                            Ends = Map.empty
                                            Scope = Map.empty
                                            Failed = None
                                        },
                                        Some value
                                    | Error reason ->
                                        {
                                            Ends = Map.empty
                                            Scope = Map.empty
                                            Failed = Some reason
                                        },
                                        None)
                            | None ->
                                runGraph
                                    services
                                    context
                                    plan.Workflow
                                    (top environment)
                                    graph
                                    (Map.ofList [ "inputs", inputs ])
                                |> Eff.map (fun ended -> ended, None)

                        let! applied =
                            match ended.Failed, plan.Workflow.Outputs with
                            | Some _, _
                            | None, [] -> Eff.ret (Ok [])
                            | None, _ when services.Fake.IsSome -> Eff.ret (Ok [])
                            | None, _ -> applyOutputs services context plan.Workflow resolved

                        match ended.Failed, applied with
                        | Some reason, _ -> return ProgramEnd.Fail reason
                        | None, Error reason -> return ProgramEnd.Fail("safe outputs: " + reason)
                        | None, Ok outputEvidence ->
                            // Without a result, every node's value by id (a body's single node gives its own).
                            let output =
                                match scripted, plan.Workflow.Result with
                                | Some value, _ -> value
                                | None, Some _ -> resultOf graph ended
                                | None, None ->
                                    Json.Object(
                                        plan.Workflow.Nodes
                                        |> List.choose (fun n ->
                                            ended.Scope.TryFind n.Id |> Option.map (fun v -> n.Id, v))
                                    )

                            return
                                ProgramEnd.Complete(Json.canonicalize output, evidence plan ended.Ends @ outputEvidence)
        }

    /// The program of runs of kind `workflow`. When a drive ends (the run ended, failed, was cancelled or
    /// suspended), the run's script sessions (T407da) are closed; a later drive opens them again on its
    /// first new step that needs one.
    let program (services: WorkflowServices) : RunProgram<HostEnv> =
        RunProgram.create Kind (fun context ->
            eff {
                let! ended = Eff.catch (Eff.delay (fun () -> drive services context))
                do! services.ScriptEnd context.Run.Id

                match ended with
                | Ok ended -> return ended
                | Error e ->
                    Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw()
                    return ProgramEnd.Suspend
            })

    /// The built-in format: a file holding the IR as JSON.
    let formats: WorkflowFormat list =
        [ WorkflowCatalog.json; WorkflowCatalog.typescript ]

    /// How a file is read into the IR: the built-in JSON, or an extension's format by its file extension.
    let private readerOf
        (tools: WorkflowTools)
        (name: string)
        : (WorkflowFile -> Eff<HostEnv, Result<Json, string list>>) option =
        match WorkflowCatalog.formatOf formats name with
        // A TypeScript builder workflow (T403b): `graph(w)` built in the deterministic worker.
        | Some format when format.Extension = ".ts" && tools.Worker.IsSome ->
            Some(fun file ->
                if TypeScriptFile.isBuilder file.Text then
                    tools.Worker.Value
                        {
                            Run = "build/" + IO.Path.GetFileName file.Path
                            Code = file.Text
                            Inputs = Json.Null
                            Step = fun _ _ _ -> Eff.ret (Error "a builder workflow's graph has no steps to run")
                            Mode = WorkerMode.Build
                            Session = "build/" + IO.Path.GetFileName file.Path
                            TimeoutMs = None
                        }
                    |> Eff.map (Result.mapError (fun e -> [ $"{file.Path}: {e}" ]))
                else
                    Eff.ret (format.Read file.Text))
        | Some format -> Some(fun file -> Eff.ret (format.Read file.Text))
        | None ->
            tools.Formats
            |> List.tryFind (fun c ->
                c.Value.Extensions
                |> List.exists (fun ext -> name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            |> Option.map (fun c file ->
                eff {
                    let source: WorkflowSource = { Path = file.Path; Text = file.Text }

                    // Workflow files are on the host: a format reads and runs with the host's files and shell.
                    let! formatEnv =
                        fun (env: HostEnv) ->
                            Threading.Tasks.Task.FromResult(ScriptSessions.FormatEnv tools.Require c env)

                    match! Eff.catch (Eff.delay (fun () -> FormatEnv.within formatEnv (c.Value.Compile source))) with
                    | Ok result -> return result
                    | Error e -> return Error [ $"the format {c.Extension}/{c.Id} failed: {e.GetType().Name}" ]
                })

    /// A workflow file's IR, read by its format (JSON, or an extension's by its file extension).
    let readFile (tools: WorkflowTools) (path: string) (text: string) : Eff<HostEnv, Result<Json, string list>> =
        match readerOf tools (IO.Path.GetFileName path) with
        | Some read ->
            read
                {
                    Origin = WorkflowOrigin.Host
                    Path = path
                    Text = text
                }
        | None -> Eff.ret (Error [ $"no workflow format reads {IO.Path.GetFileName path}" ])

    /// The workflow files of a directory read into their IR (none when it does not exist).
    let private filesIn
        (tools: WorkflowTools)
        (origin: WorkflowOrigin)
        (dir: string)
        : Eff<HostEnv, (WorkflowFile * Result<Json, string list>) list> =
        eff {
            match! Fs.list dir with
            | Error _ -> return []
            | Ok entries ->
                let files =
                    entries
                    |> List.filter (fun e -> e.Kind = EntryKind.File)
                    |> List.choose (fun e -> readerOf tools e.Name |> Option.map (fun read -> e, read))
                    |> List.sortBy (fun (e, _) -> e.Name)

                let! read =
                    files
                    |> Eff.traverse (fun (e, reader) ->
                        eff {
                            match! Fs.readText e.Path with
                            | Error _ -> return None
                            | Ok text ->
                                let file =
                                    {
                                        Origin = origin
                                        Path = e.Path
                                        Text = text
                                    }

                                let! ir = reader file
                                return Some(file, ir)
                        })

                return read |> List.choose id
        }

    /// The catalog (T305a): the host's `<data>/workflows` and, in a trusted project, `.lem/workflows`, in
    /// any format the host reads (JSON, extensions' formats), read afresh each time.
    let load (tools: WorkflowTools) (data: string) (workspace: string) (trusted: bool) : Eff<HostEnv, WorkflowCatalog> =
        eff {
            // Extensions' first: the host's and a project's of the same name replace them.
            let! shipped =
                tools.Shipped
                |> Eff.traverse (fun (extension, source) ->
                    match readerOf tools (IO.Path.GetFileName source.Path) with
                    | None -> Eff.ret []
                    | Some read ->
                        let file =
                            {
                                Origin = WorkflowOrigin.Extension extension
                                Path = extension + "/" + source.Path
                                Text = source.Text
                            }

                        read file |> Eff.map (fun ir -> [ file, ir ]))
                |> Eff.map List.concat

            let! host = filesIn tools WorkflowOrigin.Host (IO.Path.Combine(data, "workflows"))

            let! project =
                if trusted then
                    filesIn tools WorkflowOrigin.Project (IO.Path.Combine(workspace, ".lem", "workflows"))
                else
                    Eff.ret []

            return WorkflowCatalog.ofRead (shipped @ host @ project)
        }

    /// A workflow given by name (a JSON string: the catalog's) or as its IR, with its `sub`s by name
    /// inlined: what a run's input holds.
    let resolve (workflows: WorkflowCatalog) (workflow: Json) : Result<Json, string list> =
        match workflow with
        | Json.String name ->
            match WorkflowCatalog.tryFind name workflows with
            | Some entry -> WorkflowCatalog.inlineSubs workflows entry.Workflow
            | None ->
                let known = workflows.Entries |> List.map _.Name |> String.concat ", "
                Error [ $"no workflow {name} in the catalog (known: {known})" ]
        | ir -> WorkflowCatalog.inlineSubs workflows ir

    /// What validation knows before a run, with the catalog's workflows by name.
    let catalogsFor (tools: WorkflowTools) (workflows: WorkflowCatalog) : Catalogs =
        { catalogs tools with
            WorkflowNamed = fun name -> WorkflowCatalog.tryFind name workflows |> Option.map _.Workflow
        }

    /// Checks a workflow (by name or IR, subs inlined) without inputs: its plan, or every problem.
    let validate
        (tools: WorkflowTools)
        (workflows: WorkflowCatalog)
        (workflow: Json)
        : Result<Plan * Json, string list> =
        resolve workflows workflow
        |> Result.bind (fun ir ->
            Validate.json (catalogsFor tools workflows) ir
            |> Result.map (fun plan -> plan, ir))

    /// Checks a workflow and its inputs: the plan, the inputs with defaults, and the IR to run.
    let check
        (tools: WorkflowTools)
        (workflows: WorkflowCatalog)
        (workflow: Json)
        (inputs: Json)
        : Result<Plan * Json * Json, string list> =
        validate tools workflows workflow
        |> Result.bind (fun (plan, ir) -> Ir.inputs plan.Workflow inputs |> Result.map (fun inputs -> plan, inputs, ir))

    /// Starts a workflow: checks it and its inputs and creates its run (a root run of kind `workflow`).
    let start
        (tools: WorkflowTools)
        (workflows: WorkflowCatalog)
        (create: Attribution -> RunSpec -> Eff<HostEnv, Outcome>)
        (by: Attribution)
        (id: string)
        (workflow: Json)
        (inputs: Json)
        : Eff<HostEnv, Result<string, string>> =
        eff {
            match check tools workflows workflow inputs with
            | Error problems -> return Error(String.concat "; " problems)
            | Ok(plan, inputs, workflow) ->
                let run: RunSpec =
                    {
                        Id = id
                        Kind = Kind
                        Title = plan.Workflow.Name
                        Input = input workflow inputs
                        Budget = plan.Workflow.Budget
                        Parent = None
                        Depth = 0
                        MaxDepth = RunDefaults.MaxDepth
                    }

                match! create by run with
                | Accepted _ -> return Ok id
                | Rejected rejection -> return Error(string rejection)
                | Stopped -> return Error "the run host stopped"
        }

/// Wait gates of workflows (T306a): a person's approval, a grant request of `workflow.approval` on
/// `<workflow>/<node>`, at most until a deadline; or a timer until a deadline. A gate's step waits
/// durably: when the host stops meanwhile, `resume` waits again when it starts, and ends the step when the
/// gate opens.
[<RequireQualifiedAccess>]
module Gates =
    open Lem.Grants
    open Lem.Grants.Host
    open Lem.Machines

    /// Sleeps until a wall-clock instant (Unix microseconds), in slices, as clocks may jump.
    let rec private until (deadline: int64) : Eff<HostEnv, unit> =
        eff {
            let! now = Clock.now
            let left = deadline - now.UnixMicroseconds

            if left > 0L then
                do! Clock.sleep (TimeSpan.FromMilliseconds(float (min left 3_600_000_000L) / 1000.0))
                return! until deadline
        }

    let private deadlineOf (gate: Json) : int64 option =
        match Json.tryField "deadline" gate with
        | Some(Json.Number n) -> JsonNumber.tryToInt64 n
        | _ -> None

    let private text (name: string) (gate: Json) : string =
        match Json.tryField name gate with
        | Some(Json.String s) -> s
        | _ -> ""

    [<Literal>]
    let private TimedOut = "timed out"

    /// What a gate gives when it opens: an approval's answer, or a timer's end.
    let outcome (grants: GrantsService<HostEnv>) (run: string) (gate: Json) : Eff<HostEnv, Result<Json, string>> =
        eff {
            match text "kind" gate with
            | "timer" ->
                let deadline = deadlineOf gate |> Option.defaultValue 0L
                do! until deadline
                return Ok(Json.Object [ "until", Json.String(string (Instant deadline)) ])
            | _ ->
                let ask: GrantAsk =
                    {
                        Key = text "key" gate
                        Action =
                            ActionName(
                                match text "action" gate with
                                | "" -> "workflow.approval"
                                | action -> action
                            )
                        Resource = text "resource" gate
                        Context =
                            { GrantContext.none with
                                Run = Some run
                            }
                        Requester =
                            {
                                Principal = "system"
                                Agent = None
                                Extension = None
                            }
                        Summary = text "question" gate
                        Evidence = []
                        Suggestions = []
                        Scopes = [ ScopeKind.Once ]
                        Expires = None
                    }

                match! GrantsService.request grants ask with
                | Error e -> return Error $"the approval could not be asked: {e}"
                | Ok asked ->
                    let! resolution =
                        match asked with
                        | AskOutcome.Settled resolution -> Eff.ret (Ok resolution)
                        | AskOutcome.Pending request ->
                            match deadlineOf gate with
                            | None -> GrantsService.await grants request
                            | Some deadline ->
                                Eff.race
                                    [
                                        GrantsService.await grants request
                                        eff {
                                            do! until deadline
                                            let! _ = GrantsService.withdraw grants request TimedOut
                                            return Ok(Resolution.Cancelled TimedOut)
                                        }
                                    ]

                    match resolution with
                    | Error e -> return Error $"the approval was not answered: {e}"
                    | Ok(Resolution.Allowed grant) ->
                        return
                            Ok(
                                Json.Object
                                    [
                                        "approved", Json.Bool true
                                        "timedOut", Json.Bool false
                                        "grant", Json.String grant.Value
                                    ]
                            )
                    | Ok(Resolution.Denied reasons) ->
                        return
                            Ok(
                                Json.Object
                                    [
                                        "approved", Json.Bool false
                                        "timedOut", Json.Bool false
                                        "reason", Json.String(String.concat "; " reasons)
                                    ]
                            )
                    | Ok(Resolution.Cancelled reason) when reason.Contains TimedOut ->
                        return
                            Ok(
                                Json.Object
                                    [
                                        "approved", Json.Bool false
                                        "timedOut", Json.Bool true
                                        "reason", Json.String reason
                                    ]
                            )
                    | Ok(Resolution.Cancelled reason) -> return Error $"the approval was cancelled: {reason}"
        }

    /// Waits again at the gates a run's steps (and its children's) were waiting at when the host stopped,
    /// and ends each step when its gate opens.
    let rec resume (runs: RunHost<HostEnv>) (grants: GrantsService<HostEnv>) (run: string) : Eff<HostEnv, unit> =
        eff {
            let! snapshot = RunHost.state runs run
            let state = snapshot.State

            for step in state.Steps do
                match step.Child with
                | Some child when child.End.IsNone && Run.isLive step -> do! resume runs grants child.Run
                | _ -> ()

            let waiting =
                state.Steps
                |> List.filter (fun s ->
                    s.Kind = "wait"
                    && (match s.Status with
                        | StepStatus.Waiting _ -> true
                        | _ -> false))

            if not waiting.IsEmpty && state.Status = RunStatus.Active then
                do!
                    waiting
                    |> List.map (fun step ->
                        eff {
                            match Run.output (step.Id + "/gate") state with
                            | Some gate ->
                                let! opened = outcome grants run gate
                                let by = Attribution.system "gates"

                                let key (what: string) =
                                    IdempotencyKey($"run/{run}/gate/{step.Id}/{step.Attempt}/{what}")

                                let! _ = RunHost.send runs run (key "resume") by (Command.ResumeStep step.Id)

                                let ended =
                                    match opened with
                                    | Ok value -> StepOutcome.Done value
                                    | Error reason -> StepOutcome.Failed reason

                                let! _ = RunHost.send runs run (key "end") by (Command.EndStep(step.Id, ended))
                                ()
                            | None -> ()
                        })
                    |> Eff.all
                    |> Eff.ignore
        }
