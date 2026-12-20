namespace Lem.Host

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Variants
open Lem.Models
open Lem.Sdk
open Lem.Extensions
open Lem.Components
open Lem.Environments
open Lem.Grants
open Lem.Grants.Host
open Lem.Identity
open Lem.Identity.Host
open Lem.Kernel
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Runs.Host
open Lem.Prompt
open Lem.CodeAct
open Lem.Replay
open Lem.Auth

/// Yolo approvals approve first installs of components too (docs/modules/codeact.md, "Approval
/// modes"): the host's `codeact.grants.mode = yolo`, a host grant of `approvals.yolo`, or one of the
/// sessions in the environment whose `Ensure` asks (a person's `/yolo`). Checked on `none`: the
/// installer is not confined. Otherwise the request goes to a person (`Approvals.viaGrants`).
[<RequireQualifiedAccess>]
module YoloInstalls =
    [<Literal>]
    let private EnvironmentHolder = "environment:"

    /// Why yolo approvals approve an install that `holder` asked for (`environment:<id>`: the sessions
    /// `sessionsOf` gives for the environment count too), if they do.
    let approval<'R when 'R :> IScope>
        (grants: Grants)
        (mode: GrantMode)
        (sessionsOf: string -> string list)
        (holder: string)
        : Eff<'R, string option> =
        eff {
            let sessions =
                if holder.StartsWith(EnvironmentHolder, StringComparison.Ordinal) then
                    sessionsOf (holder.Substring EnvironmentHolder.Length)
                else
                    []

            let contexts: GrantContext list =
                (None :: (sessions |> List.map Some))
                |> List.map (fun session ->
                    {
                        Session = session
                        Run = None
                        Repo = None
                    })

            let mutable approved = None

            for context in contexts do
                if approved.IsNone then
                    let! check =
                        fun (env: 'R) ->
                            grants.Check (YoloApprovals.query AutoApprovals.Unsandboxed context) env.Scope.Cancellation

                    match YoloApprovals.decide mode AutoApprovals.Unsandboxed check with
                    | AutoApprovals.On because -> approved <- Some because
                    | AutoApprovals.Off _ -> ()

            return approved
        }

    /// Approves an install on yolo approvals, or leaves it to `otherwise`.
    let approve<'R when 'R :> IScope>
        (grants: Grants)
        (mode: GrantMode)
        (sessionsOf: string -> string list)
        (otherwise: ApprovalRequest -> Eff<'R, ApprovalAnswer>)
        : ApprovalRequest -> Eff<'R, ApprovalAnswer> =
        fun request ->
            eff {
                match! approval grants mode sessionsOf request.Holder with
                | Some because -> return Approved("yolo approvals: " + because)
                | None -> return! otherwise request
            }

/// Installs an extension asks for in the bootstrap's components phase (holder `extension:<id>`) never
/// wait for a person: nobody is attached while the host starts. They are approved by yolo approvals (the
/// host's mode or a host grant of `approvals.yolo`) or by a grant of `component.install` that the
/// rules give without asking; otherwise they are refused, the extension fails with a warning that says
/// how to approve, and the next start tries again. An install already in the install root (a session's
/// kernel installed the same Bun) is found and asks nothing. Other holders go to `otherwise`.
[<RequireQualifiedAccess>]
module ExtensionInstalls =
    [<Literal>]
    let private ExtensionHolder = "extension:"

    /// Approves extensions' installs without asking anyone, or leaves other holders' to `otherwise`.
    let approve<'R when 'R :> IScope>
        (grants: Grants)
        (mode: GrantMode)
        (otherwise: ApprovalRequest -> Eff<'R, ApprovalAnswer>)
        : ApprovalRequest -> Eff<'R, ApprovalAnswer> =
        fun request ->
            if not (request.Holder.StartsWith(ExtensionHolder, StringComparison.Ordinal)) then
                otherwise request
            else
                eff {
                    match! YoloInstalls.approval grants mode (fun _ -> []) request.Holder with
                    | Some because -> return Approved("yolo approvals: " + because)
                    | None ->
                        let query =
                            Approvals.query
                                {
                                    Session = None
                                    Run = None
                                    Repo = None
                                }
                                request

                        let! check = fun (env: 'R) -> grants.Check query env.Scope.Cancellation
                        let spec = request.Spec
                        let extension = request.Holder.Substring ExtensionHolder.Length

                        match check with
                        | Ok(GrantCheck.Allowed grant) -> return Approved("grant " + grant.Value)
                        | Ok(GrantCheck.Denied reasons) -> return Rejected(String.concat "; " reasons)
                        | Ok(GrantCheck.MustAsk _) ->
                            return
                                Rejected(
                                    $"the first install of {spec.Id} {spec.Version} for {extension} needs a person's approval, and nobody can be asked here (while the host starts, or while a workflow format compiles): "
                                    + $"allow it beforehand with `{Product.binaryName} grants allow component.install {spec.Id}@*`, or approve it when a session's kernel installs it; the next try uses it"
                                )
                        | Error e -> return Rejected(string e)
                }

/// A running host (spec §3, the "brain"): its stores, the extensions in effect, the variant registry
/// and its resolution, the grants log, the decision ledger, service credentials, identity,
/// environments, model access and the session host with the CodeAct strategy. Built by `Host.start`,
/// released by `Host.stop`. One per data directory: the host holds its lock while it runs.
[<Sealed>]
type Host
    internal
    (
        options: HostOptions,
        config: HostConfig,
        env: HostEnv,
        extensions: Lem.Extensions.Host,
        registry: SlotRegistry,
        resolution: Lem.Variants.Resolution,
        stores: HostStores,
        grants: GrantsService<HostEnv>,
        ledger: Lem.Ledger.Host.LedgerService<HostEnv>,
        gitExporter: Lem.Ledger.Host.GitExporter option,
        gitImporter: Lem.Ledger.Host.GitImporter option,
        auth: AuthService,
        authenticator: Authenticator,
        environments: EnvsHost<HostEnv>,
        sessions: SessionHost<HostEnv>,
        profiles: ProfileBinder<HostEnv>,
        index: EventLog<IndexEvent>,
        entries: ConcurrentDictionary<string, SessionEntry>,
        runs: RunHost<HostEnv>,
        runIndex: EventLog<RunIndexEvent>,
        runEntries: ConcurrentDictionary<string, RunEntry>,
        agents: HostAgents,
        ensureEnvironment: Eff<HostEnv, Result<string, string>>,
        lockfile: Lockfile option,
        warnings: string list,
        streams: Streams,
        profileOf: string -> Eff<HostEnv, Variants>,
        workflowWorker: WorkerCall -> Eff<HostEnv, Result<Json, string>>,
        requireComponents: string -> ComponentRef list -> Eff<HostEnv, Result<FormatComponent list, string>>,
        hasKernel: string -> bool,
        stop: unit -> Task
    ) =
    /// The deterministic workflow worker (T403): runs plain-code workflows' code (replays use it too).
    member _.WorkflowWorker = workflowWorker

    /// Components a workflow format needs, installed for its extension (T407b).
    member _.RequireComponents = requireComponents

    /// Whether a session has a kernel now (an agent's stops when its run ends, T213c).
    member _.HasKernel(session: string) : bool = hasKernel session

    member _.Options = options
    member _.Config = config
    /// The host's environment, with the lifetime scope of the host.
    member _.Env = env
    member _.Extensions = extensions
    member _.Registry = registry
    /// The host's resolution: what new sessions' profiles start from.
    member _.Resolution = resolution
    member _.Stores = stores
    member _.Grants = grants
    /// The decision ledger (spec §12): decisions agents open and people settle (docs/plans/t301-ledger-core.md).
    member _.Ledger = ledger
    /// The exporter of settled decisions to the workspace's git store (T302e): `None` when the workspace
    /// has no portable repository id (`.lem/repo.json`) or did not opt in (`lem ledger init`).
    member _.GitExporter = gitExporter
    /// The importer from the workspace's git store (T302f), on the same conditions as `GitExporter`.
    member _.GitImporter = gitImporter

    /// Brings the ledger up to date with the workspace's git store (T302f: `GitSync.sync`); nothing without one.
    member _.SyncLedger: Eff<HostEnv, unit> =
        match gitImporter with
        | Some importer -> Lem.Ledger.Host.GitSync.sync importer
        | None -> Eff.ret ()

    /// Service credentials: what model requests authenticate with (`lem auth`, auth.md).
    member _.Auth = auth
    member _.Authenticator = authenticator
    member _.Environments = environments
    member _.Sessions = sessions
    member _.Profiles = profiles
    member _.Index = index
    member internal _.Entries = entries
    /// The runs (goals, workflows, ad-hoc runs) of the host: one actor per run (docs/modules/runs.md).
    member _.Runs = runs
    member _.RunIndex = runIndex
    member internal _.RunEntries = runEntries
    /// The agents sessions may invoke (spec §7, T213).
    member _.Agents = agents
    member internal _.EnsureEnvironment = ensureEnvironment
    /// The components planned for environments (`None` when planning failed: see `Warnings`).
    member _.Lockfile = lockfile
    /// What a person should know about this host's setup (an extension that failed to load, …).
    member _.Warnings = warnings
    /// What the model writes in running turns, as it writes it (for clients that follow a session).
    member _.Streams = streams
    /// The variants of a session's profile (by its id), as its turns read them.
    member internal _.ProfileOf(profile: string) : Eff<HostEnv, Variants> = profileOf profile
    member internal _.StopAll() = stop ()

    override _.ToString() = $"Host({options.Paths.Data})"

/// A host's start, and what sessions need from it.
[<RequireQualifiedAccess>]
module Host =
    /// The id of the host's environments stream and installer.
    [<Literal>]
    let Name = "host"

    /// What the host's own inputs are attributed to.
    let system = Attribution.system "host"

    /// How long a model request may wait for its response to start, and between pieces of it.
    let modelTimeouts: HttpTimeouts =
        {
            Response = Some(TimeSpan.FromMinutes 10.0)
            Idle = Some(TimeSpan.FromMinutes 5.0)
        }

    let rec private redactJson (redaction: Redaction) (json: Json) : Json =
        match json with
        | Json.String text -> Json.String(Redaction.text redaction text)
        | Json.Array items -> Json.Array(items |> List.map (redactJson redaction))
        | Json.Object members ->
            Json.Object(members |> List.map (fun (name, value) -> name, redactJson redaction value))
        | other -> other

    /// A model whose requests are cleaned of the credentials environments' commands got (T138: below
    /// the hands' redaction, a second line), before the egress hooks and any wire see them. Exact
    /// matches only: encoded copies are not found (T601).
    let redactingLlm (redaction: unit -> Redaction) (inner: Llm) : Llm =
        {
            Stream =
                fun request cancellation ->
                    let current = redaction ()

                    if current.IsEmpty then
                        inner.Stream request cancellation
                    else
                        let cleaned =
                            match
                                Codec.decode ChatRequest.codec (redactJson current (ChatRequest.codec.Encode request))
                            with
                            | Ok cleaned -> cleaned
                            | Error issues ->
                                invalidOp ("a redacted model request does not read: " + Issue.renderAtMost 3 issues)

                        inner.Stream cleaned cancellation
        }

    /// The environment a host creates for its project when config names none: `lem.env.local` on the
    /// workspace, envd in the host's process (embedded mode) when it can run there.
    let defaultSpec (embedded: bool) (workspace: string) : EnvSpec =
        { (EnvSpec.create "default" Lem.Ext.EnvLocal.EnvLocal.Kind
           |> EnvSpec.withWorkspace workspace) with
            Transport =
                Some(
                    if embedded then
                        TransportKind.InProcess
                    else
                        TransportKind.Piped
                )
        }

    /// The project's environment: the spec named `default` in host config (or, once trusted, project
    /// config), on the project's directory unless it names another; else `defaultSpec`.
    let workspaceSpec (options: HostOptions) (config: HostConfig) : EnvSpec =
        let configured =
            EnvSpecs.merge
                [
                    config.Host.Environments
                    match config.Project with
                    | Some project -> project.Environments
                    | None -> []
                ]
            |> List.tryFind (fun spec -> spec.Name = "default")

        match configured with
        | Some spec when spec.Workspace.Path.IsNone ->
            { spec with
                Workspace =
                    { spec.Workspace with
                        Path = Some options.Workspace
                    }
            }
        | Some spec -> spec
        | None -> defaultSpec options.Embed.IsSome options.Workspace

    /// The directories of the host's `PATH`, where components with a `system` method are looked for
    /// (spec §6.1).
    let systemPath (variables: (string * string) list) : string list =
        variables
        |> List.tryFind (fun (name, _) -> String.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun (_, value) ->
            value.Split(IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray)
        |> Option.defaultValue []

    /// A small, fixed environment for the installer's probes (runtimes.md): the variables a program
    /// needs to start, never the host's credentials or injection vectors.
    let probeEnvironment (variables: (string * string) list) : EnvVars =
        let keep =
            [
                "PATH"
                "HOME"
                "USERPROFILE"
                "SYSTEMROOT"
                "WINDIR"
                "TEMP"
                "TMP"
                "TMPDIR"
                "LANG"
            ]

        variables
        |> List.filter (fun (name, _) ->
            keep
            |> List.exists (fun k -> String.Equals(k, name, StringComparison.OrdinalIgnoreCase)))
        |> HostEnvironment.scrub
        |> Exactly

    /// The component definitions in effect (components are privileged: only the binary, host config
    /// and policy define them).
    let private definitions (extensions: Lem.Extensions.Host) : Component list =
        ExtensionHost.contributions ComponentDefinitions.contributionType extensions
        |> List.map _.Value

    /// What `by` (e.g. `extension <id>`) requires, planned for this machine from the definitions in
    /// effect: an extension's components, installed in the bootstrap's components phase.
    let planFor
        (target: TargetTriple)
        (extensions: Lem.Extensions.Host)
        (by: string)
        (requires: ComponentRef list)
        : Result<Lockfile, string> =
        Planner.plan
            PlanSettings.defaults
            (definitions extensions)
            (requires |> List.map (fun r -> { Ref = r; By = by }))
            [ target ]
        |> Result.mapError (fun errors -> errors |> List.map string |> String.concat "; ")

    /// The components environments get: planned for this machine from the definitions in effect
    /// (components are privileged: only the binary, host config and policy define them) and the
    /// requirements of every interpreter in effect.
    let plan (target: TargetTriple) (extensions: Lem.Extensions.Host) : Result<Lockfile, string> =
        let catalog = definitions extensions

        let requires =
            ExtensionHost.contributions InterpreterProviders.contributionType extensions
            |> List.collect (fun c ->
                c.Value.Requires
                |> List.map (fun r ->
                    {
                        Ref = r
                        By = "interpreter " + c.Value.Id
                    }))

        Planner.plan PlanSettings.defaults catalog requires [ target ]
        |> Result.mapError (fun errors -> errors |> List.map string |> String.concat "; ")

    /// The profile of a resolution: its values, the extensions in effect and the lockfile.
    let describe
        (extensions: Lem.Extensions.Host)
        (lockfile: Lockfile option)
        (resolution: Lem.Variants.Resolution)
        : Profile =
        let profile =
            extensions.Loaded
            |> Map.fold
                (fun profile id (loaded: Loaded) ->
                    Profile.withExtension
                        id
                        {
                            Version = loaded.Manifest.Version
                            Hash = Some(Manifest.hash loaded.Manifest)
                        }
                        profile)
                (Profile.ofResolution Product.Version resolution)

        match lockfile with
        | Some lockfile -> Profile.withLockfile (Lockfile.hash lockfile) profile
        | None -> profile

    /// A profile's selections as variants with today's registry: slots it does not know get their
    /// defaults, slots that no longer exist are left out.
    let variantsOfProfile (registry: SlotRegistry) (profile: Profile) : Result<Variants, string list> =
        let known =
            profile.Selections
            |> Map.toList
            |> List.filter (fun (slot, _) -> registry.Contains slot)
            |> List.map (fun (slot, value) -> slot.Value, value)

        let layer =
            Selections.create (Source.create Layer.Explicit $"profile {Profile.id profile}") known

        Resolution.resolve registry [] [ layer ]
        |> Result.map Variants.ofResolution
        |> Result.mapError (List.map string)

    let private machineIdLength = 16

    /// The host's stable machine id (identity.md): created once, random, in the data directory.
    let machineId (path: string) : Eff<HostEnv, Result<string, string>> =
        eff {
            let valid (text: string) =
                text.Length > 0
                && text.Length <= 64
                && text
                   |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '.' || c = '_' || c = '-')

            match! Fs.readText path with
            | Ok text when valid (text.Trim()) -> return Ok(text.Trim())
            | Ok _ -> return Error $"{path} does not hold a machine id; delete it to make a new one"
            | Error(FsError.NotFound _) ->
                let! bytes = Ids.randomBytes (machineIdLength / 2)
                let id = Convert.ToHexStringLower bytes

                match! InstallFiles.replaceFile path (Text.Encoding.ASCII.GetBytes(id + "\n")) with
                | Ok() -> return Ok id
                | Error e -> return Error $"the machine id could not be written: {e}"
            | Error e -> return Error $"the machine id could not be read: {e}"
        }

    /// The host's environment before its stores, model access and environments are up: what reading
    /// config and loading extensions need (`lem variants` runs on it alone).
    let environment (options: HostOptions) (scope: Scope) : HostEnv =
        let unavailable (name: string) : 'T =
            invalidOp $"{name} is not available before the host has started it"

        {
            Clock = options.Clock
            Ids = options.Ids
            Trace = options.Trace
            Variants = { Read = fun _ -> None }
            FsRead = options.FsRead
            Fs = options.Fs
            Shell = options.Shell
            Http = options.Http
            Fetch = options.Fetch
            InstallFiles = options.InstallFiles
            Blobs =
                {
                    Put = fun _ _ -> unavailable "the blob store"
                    Get = fun _ _ -> unavailable "the blob store"
                    Read = fun _ _ _ _ -> unavailable "the blob store"
                    Stat = fun _ _ -> unavailable "the blob store"
                    Create = fun _ -> unavailable "the blob store"
                }
            Llm =
                {
                    Stream = fun _ _ -> unavailable "model access"
                }
            Envs =
                {
                    Create = fun _ _ -> unavailable "environments"
                    Get = fun _ _ -> unavailable "environments"
                    List = fun _ -> unavailable "environments"
                    Open = fun _ _ -> unavailable "environments"
                    Suspend = fun _ _ -> unavailable "environments"
                    Resume = fun _ _ -> unavailable "environments"
                    Destroy = fun _ _ -> unavailable "environments"
                }
            Scope = scope
        }

    /// An expected failure of a start step, as the lines `start` reports.
    let private failing (what: string) (effect: Eff<HostEnv, Result<'T, 'E>>) : Eff<HostEnv, Result<'T, string list>> =
        effect |> EffResult.mapError (fun e -> [ $"{what}: {e}" ])

    /// Runs the starting steps; `cleanup` collects what to undo, last first.
    let private starting
        (options: HostOptions)
        (lifetime: CancellationToken)
        (cleanup: Collections.Generic.Stack<unit -> Task>)
        (release: unit -> Task)
        : Eff<HostEnv, Result<Host, string list>> =
        effResult {
            let paths = options.Paths
            let! env0 = Eff.ask<HostEnv>
            let hostScope = Scope.ofCancellation lifetime

            // The data directory and its lock: one host per data directory.
            do! failing $"the data directory {paths.Data} could not be created" (Fs.createDirectory paths.Data)

            let! held =
                failing $"the host's lock {paths.Lock} could not be taken" (InstallFiles.tryLock paths.Lock)

            let! held =
                match held with
                | Some held -> Ok held
                | None ->
                    Error
                        [
                            $"another host is running on {paths.Data}: stop it, or set {HostPaths.homeVariable} to another directory"
                        ]

            cleanup.Push(fun () -> held.Release() :> Task)

            let! config = Setup.readConfig options

            // Extensions, with what the host offers them (their own slots, the packages in effect,
            // grants), filled in below as each is made.
            let services = ExtensionServices Builtins.catalog

            // The bootstrap's first phase (in the binary); the variant registry, grants and the
            // components are made from what it loads, then the later phases run (below).
            let! inBinary = Setup.bootstrapWith options config services
            services.SetHost inBinary
            let loaded = ref inBinary
            cleanup.Push(fun () -> Eff.run env0 (ExtensionHost.stop loaded.Value) :> Task)
            let! registry = Setup.registry inBinary
            let! resolution = Setup.resolve registry config
            let variants = Variants.ofResolution resolution
            services.SetVariants(registry, resolution)
            let env1 = { env0 with Variants = variants }

            // Stores.
            do!
                failing
                    "the event store's directory could not be created"
                    (Fs.createDirectory (IO.Path.GetDirectoryName paths.Events |> nonNull))

            do! failing "the blob store's directory could not be created" (Fs.createDirectory paths.Blobs)

            let! stores =
                options.OpenStores paths (Setup.value HostSlots.durability variants)
                |> Result.mapError List.singleton

            cleanup.Push(fun () -> Task.Run stores.Close)
            let env2 = { env1 with Blobs = stores.Blobs }
            let warnings = ResizeArray<string>(Setup.problems inBinary)

            // The grants log, with the vocabulary and policy of the extensions in effect.
            let! actions =
                Actions.withContributed (
                    ExtensionHost.contributions GrantActions.contributionType inBinary
                    |> List.map _.Value
                )

            let! grants =
                Eff.provide
                    env2
                    (GrantsService.start
                        { GrantsSettings.create (GrantStoreLog.hostLocal stores.Log) with
                            Actions = actions
                            // A policy file that forbids auto approvals as the host's mode forbids
                            // them as a person's grant too.
                            Policy =
                                (ExtensionHost.contributions GrantPolicy.rules inBinary |> List.map _.Value)
                                @ AutoApprovals.policyRules config.Policies
                                @ YoloApprovals.policyRules config.Policies
                            Gates = ExtensionHost.contributions GrantPolicy.gates inBinary
                        })

            cleanup.Push(fun () -> Eff.run env2 (GrantsService.stop grants) :> Task)
            services.SetGrants(GrantsService.grants grants)

            // The decision ledger (spec §12): the working store on the host's event store (its projection
            // rebuilt from the index and the decisions' streams), one actor per decision.
            let! ledgerStore =
                Eff.provide env2 (Lem.Ledger.Host.WorkingStore.start Name stores.Log)

            // The session host, once it starts (below): decisions opened from a session are delivered there
            // (T301d: its `ledger.decision` request), and background jobs' ends are told to it.
            let sessionHost: SessionHost<HostEnv> option ref = ref None

            let! ledger =
                Eff.provide
                    env2
                    (Lem.Ledger.Host.LedgerService.start (
                        Lem.Ledger.Host.Delivery.settings ledgerStore (fun () -> sessionHost.Value)
                    ))

            cleanup.Push(fun () -> Eff.run env2 (Lem.Ledger.Host.LedgerService.stop ledger) :> Task)

            // The repository's ids in the ledger (T302a): `.lem/repo.json`'s portable id, read again at each
            // turn and promotion, and the workspace's path that older decisions carry (its alias, known to the
            // ledger's queries from now on when the file exists).
            let ledgerRepo = LedgerRepoFile.source ledger options.Workspace
            let! repoKnown = Eff.provide env2 ledgerRepo.Known

            // The git store (T302e): settled decisions of the repository are exported to the workspace's
            // `.lem/ledger` as files, never staged or committed, when the workspace has a portable id and
            // opted in (`lem ledger init`). Opened at start only, from the providers in the binary (the
            // first store that opens); stopped before the ledger.
            let! gitStores =
                match repoKnown.Id with
                | None -> Eff.ret []
                | Some id ->
                    Eff.provide
                        env2
                        (LedgerStoreProviders.openAll
                            {
                                Workspace = options.Workspace
                                Repo = id
                            }
                            (ExtensionHost.contributions LedgerStores.contributionType inBinary))

            for by, opened in gitStores do
                match opened with
                | Error e -> warnings.Add $"the ledger store {by} did not open ({e}): decisions are not exported there"
                | Ok _ -> ()

            let gitStore = gitStores |> List.tryPick (fun (_, opened) -> Result.toOption opened)

            // The import from the git store (T302f, D6): what a pull, a merge or a checkout brought into
            // `.lem/ledger` joins the working store now (before the exporter starts), at each turn's start and
            // before clients' reads, whenever the workspace's fingerprint (its HEAD and the store's listing)
            // changed. Forks with different answers make a decision conflicted until a person resolves it.
            let gitImporter =
                match repoKnown.Id, gitStore with
                | Some id, Some store ->
                    let fingerprint (cancellation: Threading.CancellationToken) =
                        Eff.run
                            { env2 with
                                Scope =
                                    { env2.Scope with
                                        Cancellation = cancellation
                                    }
                            }
                            (LedgerGitFiles.fingerprint options.Workspace)

                    // Where the history once in git is now (T302g): flagged at each import, never restored.
                    let locate (paths: string list) (cancellation: Threading.CancellationToken) =
                        Eff.run
                            { env2 with
                                Scope =
                                    { env2.Scope with
                                        Cancellation = cancellation
                                    }
                            }
                            (LedgerGitFiles.locate options.Workspace paths)

                    // Code spans follow the commits HEAD moves through (T302h), unless `ledger.anchors.git` is off.
                    let anchoring: Lem.Ledger.Host.GitAnchoring =
                        {
                            Tree = LedgerGitFiles.gitTree env2 options.Workspace
                            Workspace = LedgerGitFiles.workspaceKey options.Workspace
                            Mode = Setup.value HostSlots.anchorsGit variants
                        }

                    Some(Lem.Ledger.Host.GitSync.importer ledger store id locate (Some anchoring) fingerprint)
                | _ -> None

            match gitImporter with
            | Some importer -> do! Eff.provide env2 (Lem.Ledger.Host.GitSync.sync importer) |> Eff.map Ok
            | None -> ()

            let gitExporter =
                match repoKnown.Id, gitStore with
                | Some id, Some store -> Some(Lem.Ledger.Host.GitSync.start ledger store id)
                | _ -> None

            match gitExporter with
            | Some exporter -> cleanup.Push(fun () -> Lem.Ledger.Host.GitSync.stop exporter)
            | None -> ()

            // Sessions (read before components: yolo approvals of a session approve its environment's
            // first installs).
            let index = SessionIndex.typed stores.Log
            let! indexed = SessionIndex.entries index

            let entries =
                ConcurrentDictionary<string, SessionEntry>(
                    indexed |> List.map (fun e -> Collections.Generic.KeyValuePair(e.Session, e)),
                    StringComparer.Ordinal
                )

            // Components: planned for this machine, installed into the host's install root when an
            // environment on it needs them; the first install of each is a grant (spec §6.1, §13), which
            // yolo approvals give. Installs for extensions (the bootstrap's components phase, below)
            // never ask: nobody is attached while the host starts.
            let lockfile =
                match plan options.Target inBinary with
                | Ok lockfile -> Some lockfile
                | Error reason ->
                    warnings.Add $"components could not be planned ({reason}): kernels will not start"
                    None

            let newId () = string (options.Ids.NewId())

            // Install scripts run in the sandbox of the environment whose components need them.
            let scriptSandboxes = ScriptSandboxes()

            let! installer, approve =
                eff {
                    let! hostGrants = GrantSettings.ofVariants variants

                    let sessionsOf (environment: string) =
                        entries.Values
                        |> Seq.filter (fun entry -> entry.Environment = environment)
                        |> Seq.map _.Session
                        |> List.ofSeq

                    let approve =
                        Approvals.viaGrants
                            (GrantsService.grants grants)
                            {
                                Principal = "system"
                                Agent = None
                                Extension = None
                            }
                            {
                                Session = None
                                Run = None
                                Repo = None
                            }
                        |> YoloInstalls.approve (GrantsService.grants grants) hostGrants.Mode sessionsOf
                        |> ExtensionInstalls.approve (GrantsService.grants grants) hostGrants.Mode

                    let settings =
                        { InstallerSettings.create paths.Runtimes Name approve with
                            ProbeEnv = probeEnvironment options.Variables
                            SystemPath = systemPath options.Variables
                            Scripts = ScriptSandboxes.policy scriptSandboxes
                        }

                    let! installer =
                        Eff.provide env2 (ComponentInstaller.start settings (InMemoryEventLog<InstallerEvent>()).Log)

                    cleanup.Push(fun () -> Eff.run env2 (Actor.stop installer) :> Task)
                    return installer, approve
                }

            let components =
                match lockfile with
                | None -> EnvComponents.none
                | Some lockfile ->
                    let installs = ComponentInstaller.components installer lockfile options.Target newId

                    // Another machine (T216d): the same requirements, planned for its target, installed
                    // there by its envd; first installs are approved here, as the host's own are.
                    let planned = ConcurrentDictionary<TargetTriple, Result<Lockfile, string>>()

                    let approveTask (request: ApprovalRequest) (_: Threading.CancellationToken) =
                        Eff.run env2 (approve request)

                    let elsewhere (machine: EnvMachine) (client: Lem.Envd.EnvClient) : Components =
                        match planned.GetOrAdd(machine.Target, fun target -> plan target inBinary) with
                        | Error reason ->
                            {
                                Ensure =
                                    fun _ _ ->
                                        Task.FromResult(
                                            Error(
                                                NotLocked
                                                    $"components could not be planned for {machine.Target}: {reason}"
                                            )
                                        )
                            }
                        | Ok remote ->
                            RemoteComponents.over
                                client
                                (EnvLayout.join machine.Target.Os machine.DataDir InstallRoot.DirName)
                                machine.Target
                                remote
                                approveTask

                    {
                        Requires = lockfile.Requires
                        For =
                            fun machine client ->
                                if machine.SameHost then
                                    Some installs
                                else
                                    Some(elsewhere machine client)
                        Sandboxes = scriptSandboxes
                    }

            // Extensions, the later phases (spec §16.1): bundled packages' files written with hash
            // checks, the components each extension requires installed for it (planned from the
            // definitions in effect), extension processes (`lem.exthost.bun` on the installed Bun),
            // then extensions on contributed runtimes. What fails becomes a warning.
            let! unwritten =
                Eff.provide
                    env2
                    (eff {
                        let failures = ResizeArray<string>()

                        for package in Builtins.bundled paths.Extensions do
                            if not (List.contains package.Id config.Host.Disabled) then
                                match! Bundled.extract package with
                                | Ok() -> ()
                                | Error e -> failures.Add $"{package.Id}: its files could not be written ({e})"

                        return List.ofSeq failures
                    })

            warnings.AddRange unwritten

            let installFor (manifest: Manifest) : Eff<HostEnv, Result<InstalledComponent list, string>> =
                match planFor options.Target inBinary ("extension " + manifest.Id) manifest.Requires with
                | Error reason -> EffResult.error $"components could not be planned: {reason}"
                | Ok lockfile ->
                    Components.installWith
                        (ComponentInstaller.components installer lockfile options.Target newId)
                        manifest

            // Components a workflow format needs (T407b: the F# format's .NET SDK), held by its extension:
            // a first install is a grant nobody is asked for here (ExtensionInstalls says how to allow it).
            let requireComponents
                (extension: string)
                (requires: ComponentRef list)
                : Eff<HostEnv, Result<FormatComponent list, string>> =
                match planFor options.Target inBinary ("extension " + extension) requires with
                | Error reason -> EffResult.error $"components could not be planned: {reason}"
                | Ok lockfile ->
                    let components =
                        ComponentInstaller.components installer lockfile options.Target newId

                    fun (env: HostEnv) ->
                        task {
                            match!
                                components.Ensure
                                    {
                                        Holder = Components.extensionHolder extension
                                        Requires = requires
                                    }
                                    env.Scope.Cancellation
                            with
                            | Error e -> return Error(string e)
                            | Ok installed ->
                                return
                                    Ok(
                                        installed
                                        |> List.map (fun c ->
                                            {
                                                Id = c.Id
                                                Version = string c.Version
                                                Dir = c.Dir
                                                Bin = c.Bin
                                                Env = c.Env
                                            }
                                            : FormatComponent)
                                    )
                        }

            let! extensions =
                Eff.provide env2 (Setup.bootstrapRest options config services installFor inBinary)

            loaded.Value <- extensions
            services.SetHost extensions

            warnings.AddRange(
                Setup.problems
                    { extensions with
                        Report =
                            extensions.Report
                            |> List.skip inBinary.Report.Length
                            |> List.filter (fun entry -> not (Setup.unneeded (Setup.candidates options config) entry))
                    }
            )

            // Identity.
            let! machine = machineId paths.MachineId |> EffResult.mapError List.singleton

            let authenticator =
                Authenticator.create
                    (ExtensionHost.contributions IdentityProviders.contributionType extensions)
                    {
                        Machine = machine
                        Account = options.Account
                    }
                    (SessionTokens())

            // Service credentials: one store, chosen once (an error stops the host), and the methods
            // and sources of the extensions in effect (spec §11.3–11.5). Before environments: their
            // variables may name secrets (T138).
            let! auth =
                Eff.provide env2 (Setup.auth options extensions)
                |> EffResult.mapError (fun e -> [ $"service credentials: {e}" ])

            // The variables environments' commands get: the person's, the specs', consent and secrets.
            let variablesFor =
                EnvVariableConsent.resolver
                    {
                        Person = Setup.value VariableSlots.variables variants
                        Deny = Setup.value VariableSlots.deny variants
                        HostVariables = options.Variables
                        Secrets = auth.Secrets
                        Grants = GrantsService.grants grants
                        Repo = HostRepo.id options.Workspace
                        Config = config
                    }

            // Environments.
            let! environments =
                Eff.provide
                    env2
                    (EnvsHost.start
                        {
                            Stream = EnvsHost.stream Name
                            Providers = ExtensionHost.contributions EnvProviders.contributionType extensions
                            Sandboxes = ExtensionHost.contributions SandboxDrivers.contributionType extensions
                            FsRead = options.FsRead
                            Fs = options.Fs
                            Shell = options.Shell
                            HostInfo =
                                {
                                    Target = options.Target
                                    DataDir = paths.Data
                                    Home = options.Home
                                }
                            Binary = options.Binary
                            BinaryArgs = options.BinaryArgs
                            Envds =
                                EnvdBinaries.forHost
                                    {
                                        Target = options.Target
                                        DataDir = paths.Data
                                        Home = options.Home
                                    }
                                    options.Binary
                                    Product.StaticLinux
                            HostEnvironment = options.Variables
                            Embed = options.Embed
                            Components = components
                            StopTimeout = options.StopTimeout
                            Limits = Lem.Rpc.ConnectionLimits.defaults
                            Variables = variablesFor
                        }
                        (EnvLog.typed stores.Log))

            cleanup.Push(fun () -> EnvsHost.stop environments :> Task)


            // Models: every request through the egress hooks; credentials only here.
            let providers = Setup.providers extensions
            warnings.AddRange(AuthService.check auth providers)

            let access =
                { ModelAccess.create
                      (ExtensionHost.contributions ChatWires.contributionType extensions
                       |> List.map _.Value)
                      providers
                      options.Http
                      options.Clock with
                    Egress =
                        {
                            Transforms = ExtensionHost.contributions ModelEgress.transforms extensions
                            Gates = ExtensionHost.contributions ModelEgress.gates extensions
                        }
                    Auth = AuthService.modelAuth auth
                    Timeouts = modelTimeouts
                    Replay =
                        Replay.defaults
                        |> Lem.Ext.ModelAnthropic.Anthropic.withReplay
                        |> Lem.Ext.ModelOpenAI.OpenAI.withReplay
                    Trace = options.Trace
                }

            let env =
                { env2 with
                    Envs = EnvsHost.envs environments
                    Llm = redactingLlm (fun () -> EnvsHost.redaction environments) (ModelAccess.llm access)
                }

            // Sessions.
            let spec = workspaceSpec options config
            let environmentGate = new SemaphoreSlim(1, 1)

            let ensureEnvironment: Eff<HostEnv, Result<string, string>> =
                eff {
                    let! token = Eff.cancellation
                    do! Eff.ofTask (fun () -> task { do! environmentGate.WaitAsync token })

                    try
                        let! records = Envs.list

                        let same (record: EnvRecord) =
                            record.Spec.Name = spec.Name
                            && record.Spec.Provider = spec.Provider
                            && record.Spec.Workspace.Path = spec.Workspace.Path

                        match records |> List.tryFindBack (fun r -> same r && not r.Terminal) with
                        | Some record -> return Ok record.Id
                        | None ->
                            match! Envs.create spec with
                            | Ok record -> return Ok record.Id
                            | Error(EnvError.NotReady record) ->
                                // Nothing more happens to it: the next session tries afresh.
                                let! _ = Envs.destroy record.Id
                                return Error(string (EnvError.NotReady record))
                            | Error e -> return Error(string e)
                    finally
                        environmentGate.Release() |> ignore
                }

            let catalog (model: ModelRef) =
                providers
                |> List.tryPick (fun p -> p.Catalog.Models |> List.tryFind (fun m -> m.Ref = model))

            let profileVariants = ConcurrentDictionary<string, Variants>(StringComparer.Ordinal)

            let profileOf (id: string) : Eff<HostEnv, Variants> =
                eff {
                    match profileVariants.TryGetValue id with
                    | true, variants -> return variants
                    | _ ->
                        match ProfileId.tryParse id, BlobHash.tryParse id with
                        | Some profileId, Some hash ->
                            match! Blobs.get hash with
                            | Error e -> return invalidOp $"the profile {id} is not in the blob store: {e}"
                            | Ok bytes ->
                                match Profile.ofBytes profileId bytes with
                                | Error e -> return invalidOp $"the profile {id} does not read: {e}"
                                | Ok profile ->
                                    match variantsOfProfile registry profile with
                                    | Error issues ->
                                        return
                                            invalidOp (
                                                $"the profile {id} does not resolve: " + String.concat "; " issues
                                            )
                                    | Ok variants ->
                                        profileVariants[id] <- variants
                                        return variants
                        | _ -> return invalidOp $"not a profile id: {id}"
                }

            let launcher = HostEnvironment.scrub options.Variables

            let kernelPlan (variants: Variants) : Result<KernelPlan, string> =
                Setup.interpreter extensions (Setup.value HostSlots.interpreter variants)
                |> Result.map (fun (provider, runtime) ->
                    {
                        Provider = provider
                        Runtime = runtime
                        Options = Setup.kernelOptions
                        ProjectTrusted = config.ProjectTrusted
                        Launcher = launcher
                        // The grants log's checks come per turn (GrantGuard.attach, below).
                        Guard = fun _ -> EffResult.ok []
                        // The session's agent's overrides come with agents (T213).
                        Sandbox = SandboxOverrides.none
                    })

            let sessionLog = SessionLog.typed stores.Log
            let grantsCapability = GrantsService.grants grants

            // Background jobs (T143): the environments' processes started for sessions' cells. When one
            // ends on its own its session is told (a `NotifyJob` keyed by the job, so once); they die with
            // the host, and the next host reports them lost. (`sessionHost` is set once sessions start.)

            let notifyJob (notice: JobNotice) : Task<unit> =
                task {
                    match sessionHost.Value with
                    | Some host ->
                        let! _ =
                            Eff.run
                                env
                                (SessionHost.send
                                    host
                                    notice.Session
                                    (JobNotices.key notice.Job)
                                    JobNotices.by
                                    (JobNotices.command notice))

                        ()
                    | None -> ()
                }

            let liveJobs = LiveJobs<EnvHands>(notifyJob)

            // Each turn's hands ask the grants log before sensitive host calls (T127b), with the
            // settings of the turn's profile: kernels outlive turns, and use the running turn's guard.
            // Agents (T213): set once the session and run hosts are up; a session's hands ask it whom they
            // may invoke and what the session's own agent may use.
            let hostAgents: HostAgents option ref = ref None

            // The lazy check of decisions' code spans (T301i): files of a session's workspace as they are now, read
            // only by repo-relative path (`LedgerHands.checkSpans` reads no other).
            let workspaceFiles (handle: EnvHandle) : WorkspaceFiles<HostEnv> =
                fun path ->
                    fun env ->
                        task {
                            let file = EnvLayout.join handle.Layout.Os handle.Layout.Workspace path

                            match! handle.Client.FsRead.ReadFile file env.Scope.Cancellation with
                            | Ok bytes -> return Ok(Some(Text.UTF8Encoding(false).GetString bytes))
                            | Error(FsError.NotFound _) -> return Ok None
                            | Error e -> return Error(string e)
                        }

            // Anchors follow each turn's edits (T301i): the workspace snapshots of a session's environment.
            let sessionSnapshots (session: string) : Eff<HostEnv, Result<Lem.Envd.Snapshots, string>> =
                effResult {
                    let! environment =
                        match entries.TryGetValue session with
                        | true, entry -> EffResult.ok entry.Environment
                        | _ -> ensureEnvironment

                    let! handle = Envs.openEnv environment |> EffResult.mapError string
                    return handle.Client.Snapshots
                }

            // The turn's `ledger.anchors.follow` (its profile's variants).
            let followMode (context: TurnContext<HostEnv>) : Eff<HostEnv, Lem.Ledger.Host.FollowMode> =
                profileOf context.Turn.Profile |> Eff.map (Setup.value HostSlots.anchorsFollow)

            let followAnchors (context: TurnContext<HostEnv>) : Eff<HostEnv, unit> =
                eff {
                    let! repo = ledgerRepo.Known

                    return!
                        HostAnchors.afterTurn
                            ledger
                            sessionSnapshots
                            (fun session ->
                                StepJournal.load (StepJournal.typed stores.Log) session
                                |> Eff.map (List.map (fun recorded -> recorded.Event)))
                            repo
                            context.Turn
                }

            let hands (turn: TurnStart) : Eff<HostEnv, Result<Hands<EnvHands>, string>> =
                effResult {
                    let! variants = profileOf turn.Profile

                    let! environment =
                        match entries.TryGetValue turn.Session with
                        | true, entry -> EffResult.ok entry.Environment
                        | _ -> ensureEnvironment

                    let! plan = kernelPlan variants

                    // An agent's session runs in its agent's tighter sandbox (spec §7.1).
                    let plan =
                        match
                            hostAgents.Value
                            |> Option.bind (fun agents -> agents.AttenuationOf turn.Session)
                        with
                        | Some attenuation ->
                            { plan with
                                Sandbox = attenuation.Sandbox
                            }
                        | None -> plan

                    let! handle = Envs.openEnv environment |> EffResult.mapError string
                    let! grantSettings = GrantSettings.ofVariants variants
                    let! ledgerIds = ledgerRepo.Known |> Eff.map Ok

                    // Auto approvals are checked on the driver that confines the hands (`none` when
                    // nothing does), so policy can forbid them unsandboxed only.
                    // An agent's session asks as the session it acts for (T213c): the person attached to
                    // that session is asked, and its approvals apply.
                    let actingFor =
                        hostAgents.Value |> Option.bind (fun agents -> agents.ActingFor turn.Session)

                    let guarded =
                        { GrantSetup.create grantsCapability sessionLog turn grantSettings with
                            ActsFor = actingFor |> Option.map fst
                            Agent = actingFor |> Option.map snd |> Option.defaultValue "main"
                            Sandbox =
                                if handle.Sandbox.Info.Confines then
                                    handle.Sandbox.Info.Driver
                                else
                                    AutoApprovals.Unsandboxed
                        }

                    let hands =
                        { EnvHands.ofHandle options.Clock options.Ids hostScope plan turn.Session handle with
                            Jobs = liveJobs.Jobs
                            Agents =
                                match hostAgents.Value with
                                | Some agents -> agents.ForSession env turn.Session
                                | None -> Agents.none
                            // The decision ledger (T301e: `lem.ledger`); `ask` opens the session's request.
                            Ledger =
                                LedgerHands.ofService
                                    ledger
                                    (Some(workspaceFiles handle))
                                    (fun () -> sessionHost.Value)
                                    turn.Session
                                    ledgerIds
                        }

                    // A goal's worker: the writes its sandbox policy refuses its file bindings are recorded in
                    // its run, for the goal's tamper metrics (T214c). The hands' guard is the policy's alone
                    // here (the grants' comes after), so what it refuses the policy refused.
                    let hands =
                        match hostAgents.Value with
                        | Some agents when (agents.GoalOf turn.Session).IsSome ->
                            let policy = (EnvHandle.attenuate plan.Sandbox handle).Sandbox.Policy
                            let check = hands.Guard

                            { hands with
                                Guard =
                                    fun call ->
                                        eff {
                                            let! allowed = check call

                                            match allowed with
                                            | Error(HostCallError.Denied _) ->
                                                let paths = HostGoals.refusedPaths policy hands.Workspace hands.Os call

                                                if not paths.IsEmpty then
                                                    do! fun _ -> Eff.run env (agents.Refused turn.Session paths)
                                            | _ -> ()

                                            return allowed
                                        }
                            }
                        | _ -> hands

                    return GrantGuard.attach guarded hands
                }

            // Sessions are recorded (session.record) for exact replay (`lem replay`, spec §15): every
            // capability a turn reaches is journaled. A turn reaches the clock and the model of the host's
            // environment (above ModelAccess: requests and responses, never credentials), and its hands'
            // clock, files and shell (the sandboxed one); terminals are refused in recorded hands. The
            // guard (grants included), snapshots and kernel launches are journaled by the strategy.
            let wraps: Wraps<HostEnv, EnvHands> =
                {
                    Host =
                        fun taps env ->
                            { env with
                                Clock = taps.Clock env.Clock
                                Llm = taps.Llm env.Llm
                            }
                    Hands =
                        fun taps env ->
                            { env with
                                Clock = taps.Clock env.Clock
                                Ids = taps.Ids env.Ids
                                Client =
                                    { env.Client with
                                        FsRead = taps.FsRead env.Client.FsRead
                                        Fs = taps.Fs env.Client.Fs
                                        FsOps = taps.FsOps env.Client.FsOps
                                        Shell = taps.Shell env.Client.Shell
                                        Terminal = taps.Terminal env.Client.Terminal
                                    }
                            }
                }

            let codeact =
                Recording.codeact
                    (Recording.recorder stores.Log stores.Blobs options.Clock)
                    wraps
                    {
                        Sessions = sessionLog
                        Contexts = ContextLog.typed stores.Log
                        Steps = StepJournal.typed stores.Log
                        Blobs = Some stores.Blobs
                        Profile = profileOf
                        Hands = hands
                        Catalog = catalog
                    }

            // Kernels and jobs close before environments stop.
            cleanup.Push(fun () -> codeact.Close())
            cleanup.Push(fun () -> liveJobs.Close())

            let profiles =
                ProfileBinder.ofVariants registry config.Policies config.Layers (describe extensions lockfile)

            let settings =
                { SessionSettings.defaults with
                    Kinds = Lem.Ledger.Host.Delivery.register Questions.kinds
                    SnapshotEvery = int64 (Setup.value HostSlots.snapshotEvery variants)
                    MaxGap = int64 (Setup.value HostSlots.subscribeMaxGap variants)
                    ProfileAttempts = Setup.value HostSlots.profileAttempts variants
                }

            // Clients see replies as they are written; the log records them when complete.
            let streams = Streams()

            // Anchors are followed after each turn (T301i); the git store is imported before it (T302f).
            let turns =
                let anchoring =
                    Lem.Ledger.Host.Anchoring.runner followMode followAnchors codeact.Runner

                match gitImporter with
                | Some importer -> Lem.Ledger.Host.GitSync.runner importer anchoring
                | None -> anchoring

            let! sessions =
                Eff.provide
                    env
                    (SessionHost.create
                        (SessionLog.typed stores.Log)
                        stores.Snapshots
                        (Streams.runner streams turns)
                        settings)

            cleanup.Push(fun () -> Eff.run env (SessionHost.stop sessions) :> Task)
            sessionHost.Value <- Some sessions

            // Sessions with work in flight: starting their actors recovers them (spec §5). A session
            // that waits for jobs waits for none that runs: they died with the host before this one.
            for entry in indexed do
                let! snapshot = Eff.provide env (SessionHost.state sessions entry.Session)

                for notice in JobNotices.lostAll snapshot.State do
                    do! Eff.ofTask (fun () -> notifyJob notice)

            // Decisions sessions asked for (T301d): what the ledger delivered while no session host ran, or
            // missed when the host stopped, is delivered now (keyed by the ledger's events, so once).
            // Only sessions in the index: a decision from a session the host never created is skipped.
            let indexedSessions = indexed |> List.map _.Session |> Set.ofList

            do! Eff.provide env (Lem.Ledger.Host.Delivery.recover ledger sessions indexedSessions.Contains)

            // Runs (spec §8.1): programs come with goals and workflows (T214, T304); until then runs
            // are driven from outside. Runs with work in flight are woken: their actors recover.
            let runIndex = RunIndex.typed stores.Log
            let! indexedRuns = RunIndex.entries runIndex

            let runEntries =
                ConcurrentDictionary<string, RunEntry>(
                    indexedRuns |> List.map (fun e -> Collections.Generic.KeyValuePair(e.Run, e))
                )

            // Agents (spec §7, T213): the catalog, and the program of runs of kind `agent`, whose work is a
            // child session; invocations of root sessions are root runs, an agent's invocations its run's
            // children.
            let runsHolder: RunHost<HostEnv> option ref = ref None

            // Run notes (T304j): a run's progress note goes to the session the run acts for: up its parents
            // to the root run, the session that started it (an agent's session: the one it acts for).
            // Keyed by the run and the note's event, so the session is told once; it starts no turn there.
            let notifyRunNote (run: string) (seq: int64) (text: string) : Eff<HostEnv, unit> =
                eff {
                    match runsHolder.Value, sessionHost.Value with
                    | Some runs, Some sessions ->
                        let mutable root = run
                        let mutable hops = 0
                        let mutable found = false

                        while not found && hops < 64 do
                            let! snapshot = RunHost.state runs root

                            match snapshot.State.Parent with
                            | Some parent ->
                                root <- parent.Run
                                hops <- hops + 1
                            | None -> found <- true

                        let session =
                            match runEntries.TryGetValue root with
                            | true, entry -> entry.Session
                            | _ -> None
                            |> Option.map (fun session ->
                                match hostAgents.Value |> Option.bind (fun agents -> agents.ActingFor session) with
                                | Some(acting, _) -> acting
                                | None -> session)

                        match session with
                        | Some session ->
                            let! _ =
                                SessionHost.send
                                    sessions
                                    session
                                    (IdempotencyKey($"runs/{run}/noted/{seq}"))
                                    (Attribution.system "runs")
                                    (Lem.Sessions.Command.NotifyRun(run, text))

                            ()
                        | None -> ()
                    | _ -> ()
                }

            let! agentCatalog =
                Eff.provide
                    env
                    (AgentCatalog.load
                        (IO.Path.Combine(paths.Data, "agents"))
                        options.Workspace
                        config.ProjectTrusted
                        (ExtensionHost.contributions AgentContributions.contributionType extensions
                         |> List.map (fun c -> c.Extension, c.Value)))

            for issue in agentCatalog.Issues do
                warnings.Add $"agent {issue}"

            let agentServices: AgentServices =
                {
                    Catalog = agentCatalog
                    Sessions = sessions
                    Contexts = ContextLog.typed stores.Log
                    StartSession =
                        fun by session title given ->
                            effResult {
                                let! environment =
                                    match given with
                                    | Some environment -> EffResult.ok environment
                                    | None -> ensureEnvironment


                                let entry =
                                    {
                                        Session = session
                                        Workspace = options.Workspace
                                        Environment = environment
                                        Title = title
                                    }

                                do! SessionIndex.add index by entry |> Eff.map Ok
                                entries[session] <- entry
                                let! profile = profiles.Bind [] |> EffResult.mapError (String.concat "; ")

                                let! outcome =
                                    SessionHost.start
                                        sessions
                                        session
                                        (IdempotencyKey("start/" + session))
                                        by
                                        profile.Id
                                        title
                                    |> Eff.map Ok

                                match outcome with
                                | Lem.Machines.Accepted _ -> return ()
                                | Lem.Machines.Rejected rejection when rejection.Code = Lem.Sessions.Rejections.Started ->
                                    return ()
                                | Lem.Machines.Rejected rejection -> return! EffResult.error (string rejection)
                                | Lem.Machines.Stopped -> return! EffResult.error "the session host stopped"
                            }
                    SetOverrides =
                        fun session key changes ->
                            SessionHost.setOverrides
                                sessions
                                profiles
                                session
                                (IdempotencyKey key)
                                (Attribution.system "agents")
                                changes
                            |> Eff.map (fun result ->
                                match result with
                                | Ok(Lem.Machines.Accepted _) -> Ok()
                                | Ok other -> Error(string other)
                                | Error issues -> Error(String.concat "; " issues))
                    CreateRoot =
                        fun by session spec ->
                            eff {
                                let entry =
                                    {
                                        Run = spec.Id
                                        Kind = spec.Kind
                                        Title = spec.Title
                                        Workspace = Some options.Workspace
                                        Session = session
                                    }

                                do! RunIndex.add runIndex by entry
                                runEntries[spec.Id] <- entry

                                match runsHolder.Value with
                                | Some runs ->
                                    return! RunHost.createRun runs (IdempotencyKey("create/" + spec.Id)) by spec
                                | None -> return Lem.Machines.Stopped
                            }
                    Noted = notifyRunNote
                    Concurrency = 4
                    OutputKind = HostWorkflows.outputKindsOf extensions
                    Ended =
                        fun session _ ->
                            task {
                                do! codeact.Release session
                                return ()
                            }
                }

            let agents = HostAgents(agentServices)

            let workspaceHandle: Eff<HostEnv, Result<EnvHandle, string>> =
                effResult {
                    let! environment = ensureEnvironment
                    return! Envs.openEnv environment |> EffResult.mapError string
                }

            // Environments of isolated workflow nodes (T304d): by id, or the host's workspace.
            let openEnvironment (environment: string option) : Eff<HostEnv, Result<EnvHandle, string>> =
                match environment with
                | None -> workspaceHandle
                | Some id -> Envs.openEnv id |> EffResult.mapError string

            // Environment specs of config by name (T304f): host config's, then a trusted project's; one
            // without a directory works on the project's.
            let namedSpecs: EnvSpec list =
                EnvSpecs.merge
                    [
                        config.Host.Environments
                        match config.Project with
                        | Some project -> project.Environments
                        | None -> []
                    ]
                |> List.map (fun named ->
                    match named.Workspace.Path with
                    | None ->
                        { named with
                            Workspace =
                                { named.Workspace with
                                    Path = Some options.Workspace
                                }
                        }
                    | Some _ -> named)

            // An environment of a workflow node (T304d, T304f): the workspace's spec or a named one of config,
            // on a copy's directory if it has one, with the members a copy provider gives laid over it (a
            // sandbox, a network policy, a remote provider).
            let copyEnvironment
                (specName: string option)
                (name: string)
                (directory: string option)
                (overrides: Json option)
                : Eff<HostEnv, Result<string, string>> =
                eff {
                    let spec =
                        match specName with
                        | Some wanted ->
                            namedSpecs
                            |> List.tryFind (fun s -> s.Name = wanted)
                            |> Option.defaultValue spec
                        | None -> spec

                    let onDirectory =
                        match directory with
                        | Some path ->
                            { spec with
                                Name = name
                                Workspace = { spec.Workspace with Path = Some path }
                            }
                        | None -> { spec with Name = name }

                    let laid =
                        match overrides, EnvSpec.codec.Encode onDirectory with
                        | Some(Json.Object extra), Json.Object fields ->
                            let keys = extra |> List.map fst

                            Json.Object((fields |> List.filter (fun (k, _) -> not (List.contains k keys))) @ extra)
                            |> EnvSpec.codec.Decode
                            |> Result.mapError (fun issues -> "the copy's environment: " + Issue.render issues)
                        | Some other, _ ->
                            Error $"the copy's environment: an object of spec members, not {Json.describe other}"
                        | None, _ -> Ok onDirectory

                    match laid with
                    | Error e -> return Error e
                    | Ok copySpec ->
                        let! records = Envs.list

                        match
                            records
                            |> List.tryFindBack (fun r ->
                                r.Spec.Name = name
                                && r.Spec.Workspace.Path = copySpec.Workspace.Path
                                && not r.Terminal)
                        with
                        | Some record -> return Ok record.Id
                        | None ->
                            match! Envs.create copySpec with
                            | Ok record -> return Ok record.Id
                            | Error(EnvError.NotReady record) ->
                                let! _ = Envs.destroy record.Id
                                return Error(string (EnvError.NotReady record))
                            | Error e -> return Error(string e)
                }

            // Workspace-copy providers by name: the built-in `worktree`, and extensions' (`<id>` or
            // `<extension>/<id>`).
            let copyProviders: string -> CopyProvider option =
                let contributed =
                    ExtensionHost.contributions WorkspaceCopies.contributionType extensions

                fun name ->
                    contributed
                    |> List.tryFind (fun c -> c.Id = name || c.Extension + "/" + c.Id = name)
                    |> Option.map (WorkspaceCopy.ofContribution workspaceHandle)

            // The deterministic workflow worker (T403): plain-code workflows' code, in the workspace's environment.
            let workflowWorker (call: WorkerCall) : Eff<HostEnv, Result<Json, string>> =
                eff {
                    match kernelPlan variants with
                    | Error e -> return Error $"no interpreter for the workflow worker: {e}"
                    | Ok plan ->
                        match! workspaceHandle with
                        | Error e -> return Error $"the workspace is not available: {e}"
                        | Ok handle -> return! WorkflowWorker.run plan handle options.Clock options.Ids call
                }

            // Script nodes in other languages (T407da): the formats' runtimes, a session kept per run.
            let scriptSessions =
                ScriptSessions((HostWorkflows.tools agentCatalog extensions).Formats, requireComponents)

            let! runs =
                Eff.provide
                    env
                    (RunHost.create
                        (Lem.Runs.Host.RunLog.typed stores.Log)
                        stores.Snapshots
                        [
                            agents.Program
                            HostWorkflows.program
                                {
                                    Workspace = workspaceHandle
                                    Agents = agentCatalog
                                    Nodes =
                                        ((HostWorkflows.tools agentCatalog extensions
                                          |> HostWorkflows.withWorker workflowWorker
                                          |> HostWorkflows.withRequire requireComponents))
                                            .Nodes
                                    Open = openEnvironment
                                    Copies = copyProviders
                                    CreateEnvironment = copyEnvironment
                                    EnvExists = fun name -> namedSpecs |> List.exists (fun s -> s.Name = name)
                                    OutputKinds = HostWorkflows.outputKindsOf extensions
                                    Appliers =
                                        ExtensionHost.contributions SafeOutputAppliers.contributionType extensions
                                        |> List.map (SafeOutput.ofContribution workspaceHandle)
                                    Worker = workflowWorker
                                    Fake = options.WorkflowFake
                                    WorkflowNamed =
                                        fun name ->
                                            eff {
                                                let! workflows =
                                                    HostWorkflows.load
                                                        ((HostWorkflows.tools agentCatalog extensions
                                                          |> HostWorkflows.withWorker workflowWorker
                                                          |> HostWorkflows.withRequire requireComponents))
                                                        paths.Data
                                                        options.Workspace
                                                        config.ProjectTrusted

                                                return
                                                    match HostWorkflows.resolve workflows (Json.String name) with
                                                    | Ok ir -> Some ir
                                                    | Error _ -> None
                                            }
                                    RunState =
                                        fun run ->
                                            match runsHolder.Value with
                                            | Some runs -> RunHost.state runs run |> Eff.map _.State
                                            | None -> invalidOp "the run host is not ready"
                                    Gate = Gates.outcome grants
                                    DestroyEnvironment = fun id -> Envs.destroy id |> Eff.map ignore
                                    // Script nodes (T407c): TypeScript in the deterministic worker, a kernel of
                                    // each node's own (nodes of one wave run side by side), bounded in time;
                                    // other languages (T407da) in their format's runtime, a session per run.
                                    Script =
                                        fun call ->
                                            match call.Script.Language with
                                            | "typescript" ->
                                                workflowWorker
                                                    {
                                                        Run = call.Run
                                                        Code = call.Script.Code
                                                        Inputs = call.Input
                                                        Step = fun _ _ _ -> Eff.ret (Error "a script node has no steps")
                                                        Mode = WorkerMode.Node
                                                        Session = call.Run + "/" + call.Node
                                                        TimeoutMs = Some call.TimeoutMs
                                                    }
                                            | _ -> scriptSessions.Call call.Run call.Script call.Input call.TimeoutMs
                                    ScriptLanguage =
                                        fun language -> language = "typescript" || scriptSessions.Serves language
                                    ScriptEnd = scriptSessions.End
                                    Noted = notifyRunNote
                                }
                            HostGoals.program
                                {
                                    Workspace = workspaceHandle
                                    Open = openEnvironment
                                    Environment = None
                                    Agents = agentCatalog
                                    CreateRoot = fun by spec -> agentServices.CreateRoot by None spec
                                    Marks =
                                        fun run ->
                                            match runsHolder.Value with
                                            | Some runs ->
                                                Eff.catch (RunHost.state runs run)
                                                |> Eff.map (fun read ->
                                                    match read with
                                                    | Ok snapshot -> HostGoals.marksOf snapshot.State
                                                    | Error _ -> [])
                                            | None -> Eff.ret []
                                    Refused =
                                        fun run ->
                                            match runsHolder.Value with
                                            | Some runs ->
                                                Eff.catch (RunHost.state runs run)
                                                |> Eff.map (fun read ->
                                                    match read with
                                                    | Ok snapshot -> Ok(HostGoals.refusedOf snapshot.State)
                                                    | Error e ->
                                                        Error $"the worker's run {run} does not read: {e.Message}")
                                            | None -> Eff.ret (Error "the run host is not up")
                                    ExtCheck =
                                        let checks = ExtensionHost.contributions GoalChecks.contributionType extensions

                                        fun name ->
                                            checks
                                            |> List.tryFind (fun c -> c.Id = name || c.Extension + "/" + c.Id = name)
                                            |> Option.map (fun c workspace settings ->
                                                eff {
                                                    let input: GoalCheckInput =
                                                        {
                                                            Workspace =
                                                                if workspace = "" then options.Workspace else workspace
                                                            Settings = settings
                                                        }

                                                    match!
                                                        Eff.catch (
                                                            Eff.delay (fun () ->
                                                                ExtensionEnv.within c.Env (c.Value.Run input))
                                                        )
                                                    with
                                                    | Ok output -> return Ok(output.Passed, output.Summary)
                                                    | Error e ->
                                                        return Error $"the check {name} failed: {e.GetType().Name}"
                                                })
                                }
                        ]
                        RunSettings.defaults)

            runsHolder.Value <- Some runs
            // Script sessions close after the runs stop (T407da).
            cleanup.Push(fun () -> scriptSessions.CloseAll env)
            agents.Attach runs
            hostAgents.Value <- Some agents
            cleanup.Push(fun () -> Eff.run env (RunHost.stop runs) :> Task)

            for entry in indexedRuns do
                do! Eff.provide env (HostRunsWake.wake runs entry.Run)

            // Gates that were waiting when the host stopped (T306a) wait again, and end their steps when they
            // open; the programs wait for those steps in the log.
            for entry in indexedRuns do
                Eff.run env (Gates.resume runs grants entry.Run) |> ignore

            // Runs sessions' cells stopped waiting for (T304k): each session is told when its runs end,
            // also of those that ended while no host ran (once: keyed by the run).
            for entry in indexed do
                let! snapshot = Eff.provide env (SessionHost.state sessions entry.Session)

                for run in snapshot.State.WatchedRuns do
                    do! Eff.provide env (agents.Follow entry.Session run)

            return
                Host(
                    options,
                    config,
                    env,
                    extensions,
                    registry,
                    resolution,
                    stores,
                    grants,
                    ledger,
                    gitExporter,
                    gitImporter,
                    auth,
                    authenticator,
                    environments,
                    sessions,
                    profiles,
                    index,
                    entries,
                    runs,
                    runIndex,
                    runEntries,
                    agents,
                    ensureEnvironment,
                    lockfile,
                    List.ofSeq warnings,
                    streams,
                    profileOf,
                    workflowWorker,
                    requireComponents,
                    (fun session -> (codeact.Kernel session).IsSome),
                    release
                )
        }

    /// Starts a host: takes the data directory's lock, reads trust, config and policy, loads the
    /// built-ins, resolves the variants, opens the stores, then starts the grants log, the decision
    /// ledger, the component installer, service credentials, identity, environments, model access and
    /// the session host, and starts the sessions the index knows (so turns that were running are
    /// recovered through the step journal and timers armed again: spec §5). An `Error` lists what is
    /// wrong; nothing is left running.
    let start (options: HostOptions) : Task<Result<Host, string list>> =
        task {
            let lifetime = new CancellationTokenSource()
            let cleanup = Collections.Generic.Stack<unit -> Task>()

            let released = ref 0

            // Undoes what started, last first; once.
            let release () : Task =
                task {
                    if Interlocked.Exchange(&released.contents, 1) = 0 then
                        while cleanup.Count > 0 do
                            let step = cleanup.Pop()

                            try
                                do! (step ()).WaitAsync(TimeSpan.FromSeconds 60.0)
                            with _ ->
                                ()

                        lifetime.Cancel()
                        lifetime.Dispose()
                }

            let env0 = environment options (Scope.ofCancellation lifetime.Token)

            let! started = Eff.catch (starting options lifetime.Token cleanup release) env0

            match started with
            | Ok(Ok host) -> return Ok host
            | Ok(Error errors) ->
                do! release ()
                return Error errors
            | Error e ->
                do! release ()
                return raise (Exception("the host failed to start", e))
        }

    /// The host's environment with a caller's cancellation.
    let within (host: Host) (cancellation: CancellationToken) : HostEnv =
        { host.Env with
            Scope =
                { host.Env.Scope with
                    Cancellation = cancellation
                }
        }

    /// Stops a host: sessions (running turns are cancelled), kernels, environments (envds stop, leases
    /// stay), the installer, the ledger, the grants log, extensions, then closes the stores and releases
    /// the lock.
    let stop (host: Host) : Task = host.StopAll()
