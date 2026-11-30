namespace Fx.Host

open System
open System.Text
open Fx.Contracts
open Fx.Effects
open Fx.Machines
open Fx.Envd
open Fx.Environments
open Fx.Runs
open Fx.Runs.Host
open Fx.Agents
open Fx.Goals
open Fx.Workflows
open Fx.Sdk

/// What the workflow program needs from the host.
[<NoEquality; NoComparison>]
type WorkflowServices =
    {
        /// The host's workspace environment: `run` nodes' commands, goal nodes' diffs.
        Workspace: Eff<HostEnv, Result<EnvHandle, string>>
        /// The agents' catalog: agent nodes, and the types validation checks paths against.
        Agents: Catalog
        /// An environment by id (an isolated node's worktree); `None`: `Workspace`.
        Open: string option -> Eff<HostEnv, Result<EnvHandle, string>>
        /// Workspace-copy providers by name (`worktree`, extensions'): how isolated nodes get their copies.
        Copies: string -> CopyProvider option
        /// Creates (or finds) the environment of a copy: its name, its directory (on the workspace's spec),
        /// and spec members laid over it; its id.
        CreateEnvironment: string -> string option -> Json option -> Eff<HostEnv, Result<string, string>>
        DestroyEnvironment: string -> Eff<HostEnv, unit>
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

    /// What validation knows of the host's agents.
    /// What validation knows of the host: its agents, and (in a run) its workspace-copy providers.
    let catalogsWith (agents: Catalog) (copies: string -> bool) : Catalogs =
        {
            AgentExists = fun name -> (Catalog.tryFind name agents).IsSome
            CopyProviderExists = copies
            // A run's workflow has its subs by name inlined when it starts (`resolve`).
            WorkflowNamed = fun _ -> None
            AgentOutput =
                fun name ->
                    Catalog.tryFind name agents
                    |> Option.bind (Catalog.outputOf agents)
                    |> Option.map _.Schema
        }

    /// What validation knows before a run: workspace-copy providers are checked when the run starts.
    let catalogs (agents: Catalog) : Catalogs = catalogsWith agents (fun _ -> true)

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

                let spec: Fx.Effects.Command =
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
    let private invocation
        (agent: AgentDef)
        (environment: string option)
        (run: string)
        (session: string)
        (context: string)
        (input: Json)
        : Json =
        Invocation.codec.Encode
            {
                Agent = agent.Name
                Caller = run
                Session = session
                Context = context
                Input = input
                Attenuation = Capabilities.attenuate Capabilities.all agent.Capabilities agent.Sandbox
                Environment = environment
            }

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
        }

    let private top (environment: string option) =
        {
            Prefix = ""
            Dashed = ""
            Parent = None
            Env = environment
        }

    let private inside (place: Place) (id: string) : Place =
        {
            Prefix = place.Prefix + id + "/"
            Dashed = place.Dashed + id.Replace('/', '-') + "-"
            Parent = place.Parent
            Env = place.Env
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

                            let! environment = services.CreateEnvironment name made.Directory made.Environment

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
                let attemptIn (place: Place) (k: int) : Eff<HostEnv, Result<Json, string> * string option> =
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
                                                Input = invocation agent place.Env run session mode input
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
                            match checkWith services.Agents inner (Expr.interpolate scope inputs) with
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

                // An isolated node (not a fan-out: its items are) works in its own worktree; its patch is
                // merged by its graph, after its wave, in node order.
                let attempt (k: int) : Eff<HostEnv, Result<Json, string> * string option * Pending option> =
                    match node.Isolation, node.Kind with
                    | Some isolation, kind when kind.Name <> "fanOut" ->
                        let id = if k = 1 then node.Id else $"{node.Id}/retry/{k}"

                        isolated services context place (place.Prefix + id) label isolation (fun p -> attemptIn p k)
                    | _ -> attemptIn place k |> Eff.map (fun (outcome, session) -> outcome, session, None)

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
    and private checkWith (agents: Catalog) (workflow: Json) (inputs: Json) : Result<Plan * Json, string list> =
        match Validate.json (catalogs agents) workflow with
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

    /// The program of runs of kind `workflow`.
    let program (services: WorkflowServices) : RunProgram<HostEnv> =
        RunProgram.create Kind (fun context ->
            eff {
                let input = context.Run.Input

                // A sub workflow of an isolated node works in the node's worktree (T304d).
                let environment =
                    match Json.tryField "environment" input with
                    | Some(Json.String id) -> Some id
                    | _ -> None

                let parsed =
                    match Json.tryField "workflow" input with
                    | Some workflow ->
                        Validate.json (catalogsWith services.Agents (services.Copies >> Option.isSome)) workflow
                    | None -> Error [ "the run's input has no workflow" ]

                match parsed with
                | Error problems ->
                    return ProgramEnd.Fail("the workflow does not validate: " + String.concat "; " problems)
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

                        let! ended =
                            runGraph
                                services
                                context
                                plan.Workflow
                                (top environment)
                                graph
                                (Map.ofList [ "inputs", inputs ])

                        match ended.Failed with
                        | Some reason -> return ProgramEnd.Fail reason
                        | None ->
                            // Without a result, every node's value by id (a body's single node gives its own).
                            let output =
                                match plan.Workflow.Result with
                                | Some _ -> resultOf graph ended
                                | None ->
                                    Json.Object(
                                        plan.Workflow.Nodes
                                        |> List.choose (fun n ->
                                            ended.Scope.TryFind n.Id |> Option.map (fun v -> n.Id, v))
                                    )

                            return ProgramEnd.Complete(Json.canonicalize output, evidence plan ended.Ends)
            })

    /// The formats the catalog reads (JSON; T304c: extensions' formats, T305b: Markdown).
    let formats: WorkflowFormat list = [ WorkflowCatalog.json ]

    /// The workflow files of a directory, with their texts (none when it does not exist).
    let private filesIn (origin: WorkflowOrigin) (dir: string) : Eff<HostEnv, WorkflowFile list> =
        eff {
            match! Fs.list dir with
            | Error _ -> return []
            | Ok entries ->
                let files =
                    entries
                    |> List.filter (fun e ->
                        e.Kind = EntryKind.File && (WorkflowCatalog.formatOf formats e.Name).IsSome)
                    |> List.sortBy _.Name

                let! read =
                    files
                    |> Eff.traverse (fun e ->
                        Fs.readText e.Path
                        |> Eff.map (fun r ->
                            r
                            |> Result.toOption
                            |> Option.map (fun text ->
                                {
                                    Origin = origin
                                    Path = e.Path
                                    Text = text
                                })))

                return read |> List.choose id
        }

    /// The catalog (T305a): the host's `<data>/workflows` and, in a trusted project, `.fx/workflows`,
    /// read afresh each time (a new file shows without a restart).
    let load (data: string) (workspace: string) (trusted: bool) : Eff<HostEnv, WorkflowCatalog> =
        eff {
            let! host = filesIn WorkflowOrigin.Host (IO.Path.Combine(data, "workflows"))

            let! project =
                if trusted then
                    filesIn WorkflowOrigin.Project (IO.Path.Combine(workspace, ".fx", "workflows"))
                else
                    Eff.ret []

            return WorkflowCatalog.build formats (host @ project)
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
    let catalogsFor (agents: Catalog) (workflows: WorkflowCatalog) : Catalogs =
        { catalogs agents with
            WorkflowNamed = fun name -> WorkflowCatalog.tryFind name workflows |> Option.map _.Workflow
        }

    /// Checks a workflow (by name or IR, subs inlined) without inputs: its plan, or every problem.
    let validate (agents: Catalog) (workflows: WorkflowCatalog) (workflow: Json) : Result<Plan * Json, string list> =
        resolve workflows workflow
        |> Result.bind (fun ir ->
            Validate.json (catalogsFor agents workflows) ir
            |> Result.map (fun plan -> plan, ir))

    /// Checks a workflow and its inputs: the plan, the inputs with defaults, and the IR to run.
    let check
        (agents: Catalog)
        (workflows: WorkflowCatalog)
        (workflow: Json)
        (inputs: Json)
        : Result<Plan * Json * Json, string list> =
        validate agents workflows workflow
        |> Result.bind (fun (plan, ir) -> Ir.inputs plan.Workflow inputs |> Result.map (fun inputs -> plan, inputs, ir))

    /// Starts a workflow: checks it and its inputs and creates its run (a root run of kind `workflow`).
    let start
        (agents: Catalog)
        (workflows: WorkflowCatalog)
        (create: Attribution -> RunSpec -> Eff<HostEnv, Outcome>)
        (by: Attribution)
        (id: string)
        (workflow: Json)
        (inputs: Json)
        : Eff<HostEnv, Result<string, string>> =
        eff {
            match check agents workflows workflow inputs with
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
