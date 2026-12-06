namespace Lem.Sdk

open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects

/// What an extension node is asked to do: its settings (templates filled in), and where it runs.
type WorkflowNodeCall =
    {
        /// The workflow run's id.
        Run: string
        /// The node's step id in the run (`review`, `impl/2/review`).
        Node: string
        /// The workspace the node works in (absolute; an isolated node's copy).
        Workspace: string
        Settings: Json
    }

    override this.ToString() = $"node {this.Node} of {this.Run}"

/// A node kind an extension contributes to workflows (`workflow-node`, T304c): `{node: "<id>",
/// settings: {...}}` in a workflow runs it as a durable step. Its settings and its output are described
/// in JSON Schema (a subset: types, properties, required, items, enum), so workflows are checked when
/// they load: settings against `Settings`, and paths into its value against `Output` (typed edges).
type WorkflowNodeKind =
    {
        Description: string
        Settings: Json option
        Output: Json option
        /// Its value, or why it failed (the workflow's retry and continueOnError apply).
        Run: WorkflowNodeCall -> Eff<IExtensionEnv, Result<Json, string>>
    }

    override this.ToString() = "workflow node: " + this.Description

/// A workflow file to compile.
type WorkflowSource =
    {
        /// Its path (absolute).
        Path: string
        Text: string
    }

    override this.ToString() = this.Path

/// A component made available to a format (`IFormatEnv.Require`): where it is, its programs by name, and
/// its environment variables.
type FormatComponent =
    {
        Id: string
        Version: string
        Dir: string
        Bin: (string * string) list
        Env: (string * string) list
    }

    override this.ToString() =
        $"{this.Id} {this.Version} in {this.Dir}"

/// The environment a workflow format compiles in: its extension's environment, and the host's files and
/// processes (workflow files are on the host; a format may run a compiler, as the F# format runs
/// `dotnet fsi`). Formats are privileged contributions.
type IFormatEnv =
    inherit IExtensionEnv
    inherit IFs
    inherit IShell
    /// Makes components available on the host (spec §6.1: planned from the definitions in effect,
    /// installed by the host's installer, a first install a grant nobody is asked for here) and says
    /// where they are; an error says why not, and how to allow it.
    abstract Require: ComponentRef list -> CancellationToken -> Task<Result<FormatComponent list, string>>

/// The environment a format compiles in, built by the host for one call.
type FormatEnv =
    {
        Extension: IExtensionEnv
        FsRead: FsRead
        Fs: Fs
        Shell: Shell
        Require: ComponentRef list -> CancellationToken -> Task<Result<FormatComponent list, string>>
    }

    interface IFormatEnv with
        member env.Require requires cancellation = env.Require requires cancellation

    interface IExtensionEnv with
        member env.Extension = env.Extension.Extension
        member env.Capabilities = env.Extension.Capabilities

    interface IClock with
        member env.Clock = env.Extension.Clock

    interface Lem.Variants.IVariants with
        member env.Variants = env.Extension.Variants

    interface IPackages with
        member env.Packages = env.Extension.Packages

    interface IGrants with
        member env.Grants = env.Extension.Grants

    interface IScopeWith<IExtensionEnv> with
        member env.Scope = env.Extension.Scope

        member env.WithScope scope =
            { env with
                Extension = env.Extension.WithScope scope
            }
            :> IExtensionEnv

    interface IFsRead with
        member env.FsRead = env.FsRead

    interface IFs with
        member env.Fs = env.Fs

    interface IShell with
        member env.Shell = env.Shell

    override env.ToString() = $"FormatEnv({env.Extension.Extension})"

[<RequireQualifiedAccess>]
module FormatEnv =
    /// Runs format code in its environment with the caller's scope.
    let within (formatEnv: FormatEnv) (effect: Eff<IFormatEnv, 'T>) : Eff<#IScope, 'T> =
        fun caller ->
            effect
                { formatEnv with
                    Extension = formatEnv.Extension.WithScope caller.Scope
                }

    /// The components a format needs (e.g. a compiler), made available on the host.
    let require (requires: ComponentRef list) : Eff<IFormatEnv, Result<FormatComponent list, string>> =
        fun (env: IFormatEnv) -> env.Require requires env.Scope.Cancellation

/// The script a script node's function is defined in (T407da): its path and the SHA-256 of its text
/// (`sha256:<hex>`), as the workflow's IR names it.
type WorkflowScriptSource =
    {
        Path: string
        Digest: string
    }

    override this.ToString() = $"{this.Path} ({this.Digest})"

/// A script runtime's session to open (T407da): one per run and script, kept for the run.
type WorkflowScriptOpen =
    {
        /// The workflow run's id.
        Run: string
        Source: WorkflowScriptSource
    }

    override this.ToString() = $"{this.Source} for {this.Run}"

/// A script node's call in a session (T407da): the function (the node's `code`, the step id the script
/// defines) and its input (templates filled in, checked against its input type).
type WorkflowScriptCall =
    {
        Node: string
        Input: Json
    }

    override this.ToString() = $"script function {this.Node}"

/// A runtime of script nodes in a language other than TypeScript (T407da), contributed by a workflow format
/// (the F# format's `fsharp`): the host opens a session per run and script on the first new step that
/// needs it, calls it once per step (each result journaled, so replay calls nothing), and closes it when
/// the run ends or the host stops. It runs in the format's environment (the host's files and processes).
type WorkflowScriptRuntime =
    {
        /// The language it serves (a script node's `script.language`).
        Language: string
        /// A session for a run's script: a handle the runtime chooses, or why it cannot.
        Open: WorkflowScriptOpen -> Eff<IFormatEnv, Result<Json, string>>
        /// Calls a function in a session: its value, or why it failed.
        Call: Json -> WorkflowScriptCall -> Eff<IFormatEnv, Result<Json, string>>
        /// Ends a session (its process, if any).
        Close: Json -> Eff<IFormatEnv, unit>
    }

    override this.ToString() = $"script runtime {this.Language}"

/// A format of workflow files an extension contributes (`workflow-format`, T304c): files whose name ends
/// with one of `Extensions` (`.md`, `.yaml`) are compiled to the workflow IR (JSON) and join the catalog.
type WorkflowFormatter =
    {
        Description: string
        /// File extensions with their dot, e.g. `.md`.
        Extensions: string list
        /// The workflow's IR, or the problems that stop it (each saying where).
        Compile: WorkflowSource -> Eff<IFormatEnv, Result<Json, string list>>
        /// The runtime of its script nodes in another language (T407da), if it has one: native formats
        /// only (a format an extension process serves has none).
        Runtime: WorkflowScriptRuntime option
    }

    override this.ToString() =
        "workflow format " + String.concat ", " this.Extensions

/// Results as extension processes send them: `{value}` or `{error}`.
[<RequireQualifiedAccess>]
module private Outcomes =
    let value: Codec<Result<Json, string>> =
        Codec.record {
            let! value =
                Codec.optionalField
                    "value"
                    (fun (r: Result<Json, string>) ->
                        match r with
                        | Ok v -> Some v
                        | Error _ -> None)
                    Codec.json

            and! error =
                Codec.optionalField
                    "error"
                    (fun (r: Result<Json, string>) ->
                        match r with
                        | Error e -> Some e
                        | Ok _ -> None)
                    Codec.string

            return
                match error, value with
                | Some e, _ -> Error e
                | None, Some v -> Ok v
                | None, None -> Ok Json.Null
        }

    let workflow: Codec<Result<Json, string list>> =
        Codec.record {
            let! workflow =
                Codec.optionalField
                    "workflow"
                    (fun (r: Result<Json, string list>) ->
                        match r with
                        | Ok v -> Some v
                        | Error _ -> None)
                    Codec.json

            and! problems =
                Codec.defaultField
                    "problems"
                    (fun (r: Result<Json, string list>) ->
                        match r with
                        | Error e -> e
                        | Ok _ -> [])
                    []
                    (Codec.list Codec.string)

            return
                match workflow, problems with
                | Some w, [] -> Ok w
                | _, [] -> Error [ "the format gave no workflow" ]
                | _, problems -> Error problems
        }

/// The `workflow-node` contribution type: code, served by extension processes as JSON.
[<RequireQualifiedAccess>]
module WorkflowNodes =
    let call: Codec<WorkflowNodeCall> =
        Codec.record {
            let! run = Codec.field "run" (fun (c: WorkflowNodeCall) -> c.Run) Codec.string
            and! node = Codec.field "node" (fun c -> c.Node) Codec.string
            and! workspace = Codec.field "workspace" (fun c -> c.Workspace) Codec.string

            and! settings =
                Codec.defaultField "settings" (fun c -> c.Settings) (Json.Object []) Codec.json

            return
                {
                    Run = run
                    Node = node
                    Workspace = workspace
                    Settings = settings
                }
        }
        |> Codec.named "WorkflowNodeCall"

    /// What the manifest's contribution says: its description and schemas.
    let private info: Codec<string * Json option * Json option> =
        Codec.record {
            let! description =
                Codec.defaultField "description" (fun (d, _, _) -> d) "" Codec.string

            and! settings = Codec.optionalField "settings" (fun (_, s, _) -> s) Codec.json
            and! output = Codec.optionalField "output" (fun (_, _, o) -> o) Codec.json
            return description, settings, output
        }

    let contributionType: ContributionType<WorkflowNodeKind> =
        let name = "workflow-node"

        {
            Name = name
            Description = "A node kind workflows can use (`node: <id>`): settings in, a typed value out."
            Kind = ContributionKind.Code
            Privileged = false
            Schema = Some info.Schema
            ToJson = fun kind -> Some(info.Encode(kind.Description, kind.Settings, kind.Output))
            OfJson =
                fun json remote ->
                    match remote with
                    | None -> ContributionType.needsCode name
                    | Some remote ->
                        info.Decode(json |> Option.defaultValue (Json.Object []))
                        |> Result.map (fun (description, settings, output) ->
                            {
                                Description = description
                                Settings = settings
                                Output = output
                                Run =
                                    fun c ->
                                        Remote.invoke remote (call.Encode c)
                                        |> Eff.map (Remote.decodeOutput remote Outcomes.value)
                            })
            Serve =
                Some(fun kind json ->
                    match call.Decode json with
                    | Error issues -> Eff.ret (Error issues)
                    | Ok c -> kind.Run c |> Eff.map (Outcomes.value.Encode >> Ok))
        }

/// The `workflow-format` contribution type: code, served by extension processes as JSON.
[<RequireQualifiedAccess>]
module WorkflowFormats =
    let source: Codec<WorkflowSource> =
        Codec.record {
            let! path = Codec.field "path" (fun (s: WorkflowSource) -> s.Path) Codec.string
            and! text = Codec.field "text" (fun s -> s.Text) Codec.string
            return { Path = path; Text = text }
        }
        |> Codec.named "WorkflowSource"

    let private info: Codec<string * string list> =
        Codec.record {
            let! description = Codec.defaultField "description" fst "" Codec.string
            and! extensions = Codec.field "extensions" snd (Codec.list Codec.string)
            return description, extensions
        }

    let contributionType: ContributionType<WorkflowFormatter> =
        let name = "workflow-format"

        {
            Name = name
            Description = "A format of workflow files (by file extension), compiled to the workflow IR."
            Kind = ContributionKind.Code
            // Formats may run what a file says (an F# script) with the user's rights, at the files and
            // processes of the host: from the binary, host config or policy only.
            Privileged = true
            Schema = Some info.Schema
            ToJson = fun format -> Some(info.Encode(format.Description, format.Extensions))
            OfJson =
                fun json remote ->
                    match remote with
                    | None -> ContributionType.needsCode name
                    | Some remote ->
                        info.Decode(json |> Option.defaultValue (Json.Object []))
                        |> Result.map (fun (description, extensions) ->
                            {
                                Description = description
                                Extensions = extensions
                                Compile =
                                    fun s (env: IFormatEnv) ->
                                        (Remote.invoke remote (source.Encode s)
                                         |> Eff.map (Remote.decodeOutput remote Outcomes.workflow)) (
                                            env :> IExtensionEnv
                                        )
                                // Script runtimes (T407da) are native formats' only.
                                Runtime = None
                            })
            Serve =
                Some(fun format json ->
                    match source.Decode json with
                    | Error issues -> Eff.ret (Error issues)
                    | Ok s ->
                        fun env ->
                            match box env with
                            | :? IFormatEnv as formatEnv ->
                                (format.Compile s |> Eff.map (Outcomes.workflow.Encode >> Ok)) formatEnv
                            | _ ->
                                System.Threading.Tasks.Task.FromResult(
                                    Error [ Issue.create "a workflow format runs in a format environment" ]
                                ))
        }

/// The `workflow` contribution type (T406): workflows an extension ships, as files of a format the host
/// reads (`.md`, `.json`, `.ts`, an extension's): data. The catalog lists them below the host's and a
/// trusted project's, which replace one of the same name.
[<RequireQualifiedAccess>]
module Workflows =
    let contributionType: ContributionType<WorkflowSource> =
        ContributionType.data
            "workflow"
            "A workflow the extension ships: a file's name (its extension says its format) and its text."
            WorkflowFormats.source
