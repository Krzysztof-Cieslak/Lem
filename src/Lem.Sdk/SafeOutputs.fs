namespace Lem.Sdk

open System
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects

/// A kind of safe output (`safe-output-kind`, T405, spec §8.5): what a workflow may ask a system outside to
/// do (`create-pull-request`), provider-neutral. Its intent and its result are described in JSON Schema
/// (the `JsonSchemaLite` subset): agents' intents are checked against `Intent` before they are recorded,
/// and appliers' results against `Result`.
type SafeOutputKind =
    {
        Description: string
        Intent: Json
        Result: Json
    }

    override this.ToString() =
        $"safe output kind ({this.Description})"

/// One recorded intent, as an applier is asked about it.
type SafeOutputCall =
    {
        /// The kind (`create-pull-request`).
        Kind: string
        /// The intent, checked against the kind's schema.
        Intent: Json
        /// Where it goes: `host/owner/repo` (a git remote, normalized) or a named target of config.
        Target: string
        /// The intent's key (`<run>/outputs/<kind>/<n>`): applying again with the same key does nothing new.
        Key: string
        /// The workspace the workflow worked in (absolute): what a pull request or a pushed branch carries.
        Workspace: string
    }

    override this.ToString() =
        $"{this.Kind} to {this.Target} ({this.Key})"

/// The environment an applier runs in: its extension's, and the workspace's shell (git, the provider's
/// command line).
type IOutputEnv =
    inherit ICopyEnv

/// The environment an applier runs in, built by the host for one call: its extension's, and the shell of
/// the workspace the outputs come from.
type OutputEnv =
    {
        Extension: IExtensionEnv
        Shell: Shell
    }

    interface IOutputEnv
    interface ICopyEnv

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

    interface IShell with
        member env.Shell = env.Shell

    override env.ToString() = $"OutputEnv({env.Extension.Extension})"

[<RequireQualifiedAccess>]
module OutputEnv =
    /// Runs applier code in its environment with the caller's scope.
    let within (outputEnv: OutputEnv) (effect: Eff<IOutputEnv, 'T>) : Eff<#IScope, 'T> =
        fun caller ->
            effect
                { outputEnv with
                    Extension = outputEnv.Extension.WithScope caller.Scope
                }

/// What carries out safe outputs for a system (`safe-output-applier`, T405): the kinds it handles, the
/// targets it serves (globs over `host/owner/repo`, e.g. `github.com/**`), and three operations. A
/// privileged contribution (host config, policy or the binary): it acts with the user's credentials.
type SafeOutputApplier =
    {
        Description: string
        Kinds: string list
        Targets: string list
        /// The provider's own rules (a branch exists, a body is not too long): problems, none when it may
        /// be applied. No side effects.
        Validate: SafeOutputCall -> Eff<IOutputEnv, Result<string list, string>>
        /// What applying it would do, in Markdown: what staged mode shows and the approval asks about.
        Preview: SafeOutputCall -> Eff<IOutputEnv, Result<string, string>>
        /// Applies it, idempotent by `Key` (the step may run again after a crash): the result, checked
        /// against the kind's `Result` schema.
        Apply: SafeOutputCall -> Eff<IOutputEnv, Result<Json, string>>
    }

    override this.ToString() =
        $"safe output applier ({this.Description})"

/// Matching targets: `*` within a segment (between `/`), `**` across segments.
[<RequireQualifiedAccess>]
module OutputTargets =
    let rec private matchSegments (pattern: string list) (target: string list) : bool =
        let segment (p: string) (t: string) =
            let rec go (pi: int) (ti: int) =
                if pi = p.Length then
                    ti = t.Length
                elif p[pi] = '*' then
                    go (pi + 1) ti || (ti < t.Length && go pi (ti + 1))
                else
                    ti < t.Length
                    && Char.ToLowerInvariant p[pi] = Char.ToLowerInvariant t[ti]
                    && go (pi + 1) (ti + 1)

            go 0 0

        match pattern, target with
        | [], [] -> true
        | "**" :: rest, _ ->
            matchSegments rest target
            || (not target.IsEmpty && matchSegments pattern target.Tail)
        | p :: prest, t :: trest -> segment p t && matchSegments prest trest
        | _ -> false

    /// Whether a target (`github.com/acme/app`) matches a pattern (`github.com/**`).
    let matches (pattern: string) (target: string) : bool =
        let split (s: string) =
            s.Split('/', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

        matchSegments (split pattern) (split target)

    /// A git remote's URL as a target: `host/owner/repo` (`git@github.com:acme/app.git`,
    /// `https://github.com/acme/app`, `ssh://git@host:22/acme/app.git`); `None` for a local path.
    let ofRemote (url: string) : string option =
        let url = url.Trim()

        let strip (path: string) =
            let path = path.Trim('/')

            if path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) then
                path.Substring(0, path.Length - 4)
            else
                path

        let hostOf (authority: string) =
            let authority =
                match authority.LastIndexOf '@' with
                | -1 -> authority
                | i -> authority.Substring(i + 1)

            match authority.IndexOf ':' with
            | -1 -> authority
            | i -> authority.Substring(0, i)

        match url.IndexOf "://" with
        | i when i > 0 ->
            let rest = url.Substring(i + 3)

            match rest.IndexOf '/' with
            | j when j > 0 && url.Substring(0, i) <> "file" ->
                Some(
                    (hostOf (rest.Substring(0, j))).ToLowerInvariant()
                    + "/"
                    + strip (rest.Substring j)
                )
            | _ -> None
        | _ ->
            // scp-like: [user@]host:owner/repo
            match url.IndexOf ':' with
            | i when
                i > 1
                && not (url.Substring(0, i).Contains '/')
                && not (url.Substring(0, i).Contains '\\')
                ->
                Some(
                    (hostOf (url.Substring(0, i))).ToLowerInvariant()
                    + "/"
                    + strip (url.Substring(i + 1))
                )
            | _ -> None

/// Codecs of safe outputs, shared by the contribution types and process extensions.
[<RequireQualifiedAccess>]
module SafeOutputCodecs =
    let kind: Codec<SafeOutputKind> =
        Codec.record {
            let! description =
                Codec.defaultField "description" (fun (k: SafeOutputKind) -> k.Description) "" Codec.string

            and! intent = Codec.field "intent" (fun k -> k.Intent) Codec.json
            and! result = Codec.field "result" (fun k -> k.Result) Codec.json

            return
                {
                    Description = description
                    Intent = intent
                    Result = result
                }
        }
        |> Codec.named "SafeOutputKind"

    let call: Codec<SafeOutputCall> =
        Codec.record {
            let! kind = Codec.field "kind" (fun (c: SafeOutputCall) -> c.Kind) Codec.string
            and! intent = Codec.field "intent" (fun c -> c.Intent) Codec.json
            and! target = Codec.field "target" (fun c -> c.Target) Codec.string
            and! key = Codec.field "key" (fun c -> c.Key) Codec.string
            and! workspace = Codec.field "workspace" (fun c -> c.Workspace) Codec.string

            return
                {
                    Kind = kind
                    Intent = intent
                    Target = target
                    Key = key
                    Workspace = workspace
                }
        }
        |> Codec.named "SafeOutputCall"

    /// What the manifest says of an applier: its description, kinds and targets.
    let applierInfo: Codec<string * string list * string list> =
        Codec.record {
            let! description =
                Codec.defaultField "description" (fun (d, _, _) -> d) "" Codec.string

            and! kinds = Codec.field "kinds" (fun (_, k, _) -> k) (Codec.list Codec.string)
            and! targets = Codec.field "targets" (fun (_, _, t) -> t) (Codec.list Codec.string)
            return description, kinds, targets
        }

    /// What a remote applier is sent: `{op: "validate" | "preview" | "apply", input: <call>}`; it answers
    /// `{value}` (problems, Markdown, the result) or `{error}`.
    let request (op: string) (c: SafeOutputCall) : Json =
        Json.Object [ "op", Json.String op; "input", call.Encode c ]

/// The `safe-output-kind` contribution type: data (a manifest can declare kinds).
[<RequireQualifiedAccess>]
module SafeOutputKinds =
    let contributionType: ContributionType<SafeOutputKind> =
        ContributionType.data
            "safe-output-kind"
            "A kind of safe output workflows may declare (`outputs: {<id>: ...}`): its intent and result schemas, provider-neutral."
            SafeOutputCodecs.kind

/// The `safe-output-applier` contribution type: code, privileged, served by extension processes as JSON.
[<RequireQualifiedAccess>]
module SafeOutputAppliers =
    let private value = Outcomes.value

    let contributionType: ContributionType<SafeOutputApplier> =
        let name = "safe-output-applier"

        {
            Name = name
            Description =
                "Carries out safe outputs of some kinds for some targets: validate, preview, apply (idempotent)."
            Kind = ContributionKind.Code
            // Appliers act on systems outside with the user's credentials: from the binary, host config or
            // policy only.
            Privileged = true
            Schema = Some SafeOutputCodecs.applierInfo.Schema
            ToJson = fun a -> Some(SafeOutputCodecs.applierInfo.Encode(a.Description, a.Kinds, a.Targets))
            OfJson =
                fun json remote ->
                    match remote with
                    | None -> ContributionType.needsCode name
                    | Some remote ->
                        SafeOutputCodecs.applierInfo.Decode(json |> Option.defaultValue (Json.Object []))
                        |> Result.map (fun (description, kinds, targets) ->
                            let invoke (op: string) (c: SafeOutputCall) (env: IOutputEnv) =
                                (Remote.invoke remote (SafeOutputCodecs.request op c)
                                 |> Eff.map (Remote.decodeOutput remote value)) (
                                    env :> IExtensionEnv
                                )

                            {
                                Description = description
                                Kinds = kinds
                                Targets = targets
                                Validate =
                                    fun c env ->
                                        task {
                                            match! invoke "validate" c env with
                                            | Ok(Json.Array items) ->
                                                return
                                                    Ok(
                                                        items
                                                        |> List.map (fun i ->
                                                            match i with
                                                            | Json.String s -> s
                                                            | other -> Json.serialize other)
                                                    )
                                            | Ok other ->
                                                return Error $"validate gave {Json.describe other}, not a list"
                                            | Error e -> return Error e
                                        }
                                Preview =
                                    fun c env ->
                                        task {
                                            match! invoke "preview" c env with
                                            | Ok(Json.String markdown) -> return Ok markdown
                                            | Ok other -> return Error $"preview gave {Json.describe other}, not text"
                                            | Error e -> return Error e
                                        }
                                Apply = fun c env -> invoke "apply" c env
                            })
            Serve =
                Some(fun applier json ->
                    let input = Json.tryField "input" json |> Option.defaultValue Json.Null

                    // The host serves its output environment to in-process appliers; a process extension
                    // that serves one runs its commands itself.
                    let run
                        (f: SafeOutputCall -> Eff<IOutputEnv, Result<Json, string>>)
                        : Eff<IExtensionEnv, Result<Json, Issue list>> =
                        fun env ->
                            match SafeOutputCodecs.call.Decode input, box env with
                            | Error issues, _ -> Task.FromResult(Error issues)
                            | Ok c, (:? IOutputEnv as outputEnv) -> (f c |> Eff.map (value.Encode >> Ok)) outputEnv
                            | Ok _, _ ->
                                Task.FromResult(
                                    Error [ Issue.create "a safe-output applier runs in an output environment" ]
                                )

                    match Json.tryField "op" json with
                    | Some(Json.String "validate") ->
                        run (applier.Validate >> Eff.map (Result.map (List.map Json.String >> Json.Array)))
                    | Some(Json.String "preview") -> run (applier.Preview >> Eff.map (Result.map Json.String))
                    | Some(Json.String "apply") -> run applier.Apply
                    | _ -> Eff.ret (Error [ Issue.create "op: one of validate, preview, apply" ]))
        }
