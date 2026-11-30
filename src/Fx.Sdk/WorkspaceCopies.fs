namespace Fx.Sdk

open Fx.Contracts
open Fx.Effects

/// What a workspace-copy provider is asked to copy (T304d): the enclosing workspace and the settings the
/// workflow gave (`isolation: { provider, settings }`).
type CopySource =
    {
        /// Unique in the run: names the copy (a step id such as `impl/2`).
        Key: string
        /// For people: what the copy is for.
        Label: string
        /// The run's id.
        Run: string
        /// The enclosing workspace's directory (absolute, on the host's machine).
        Workspace: string
        Settings: Json
    }

    override this.ToString() = $"copy {this.Key} of {this.Workspace}"

/// A copy a provider made: where it is, and what it wants back later (`State`, opaque to the host).
type CopyMade =
    {
        /// A local directory holding the copy: the host makes an environment of the workspace's spec on it.
        Directory: string option
        /// Members of an environment spec (JSON, as config writes them) laid over the workspace's spec: a
        /// sandbox driver, a network policy, another provider and its workspace (a remote machine).
        Environment: Json option
        State: Json
    }

    override this.ToString() = "copy made"

/// A copy whose work ended: what the provider keeps of it, and the copy's directory if it has one.
type CopyHeld =
    {
        Key: string
        Run: string
        State: Json
        Settings: Json
        /// The copy's workspace directory, when it is local.
        Directory: string option
    }

    override this.ToString() = "copy " + this.Key

/// What the work in a copy changed, in the provider's own terms (a patch, a branch, a list of files).
type CopyChanges =
    {
        Changes: Json
        /// The files changed, for people and conflicts.
        Files: string list
        /// One line for people.
        Summary: string
    }

    override this.ToString() = this.Summary

/// Bringing a copy's changes back into a workspace.
type CopyMerge =
    {
        Copy: CopyHeld
        Changes: Json
        /// The workspace to bring them into (absolute).
        Workspace: string
    }

    override this.ToString() =
        $"merge {this.Copy.Key} into {this.Workspace}"

/// How a merge went.
[<RequireQualifiedAccess>]
type CopyMerged =
    | Applied
    /// They do not go in cleanly: what to tell people and the resolver agent, and the files.
    | Conflict of message: string * files: string list * forResolver: string

    override this.ToString() =
        match this with
        | Applied -> "applied"
        | Conflict(message, _, _) -> "conflict: " + message

/// A provider of workspace copies (`workspace-copy`, T304d): how an isolated workflow node (or each
/// item of an isolated fan-out) gets its own copy of the workspace, and how its changes come back. The
/// host orders merges, calls the resolver on a conflict, and records every call as a durable step.
type WorkspaceCopy =
    {
        Description: string
        Prepare: CopySource -> Eff<IExtensionEnv, CopyMade>
        Collect: CopyHeld -> Eff<IExtensionEnv, CopyChanges>
        Merge: CopyMerge -> Eff<IExtensionEnv, CopyMerged>
        /// Removes the copy; `kept`: its changes were not merged (a conflict, or `merge: none`), so a
        /// provider may keep it for people to look at.
        Discard: CopyHeld -> bool -> Eff<IExtensionEnv, unit>
    }

    override this.ToString() = "workspace copy: " + this.Description

/// The `workspace-copy` contribution type: code, served by extension processes as JSON (`{op, …}`), so
/// F# and TypeScript extensions provide copies the same way: a lane, a sandbox, a remote machine.
[<RequireQualifiedAccess>]
module WorkspaceCopies =
    let private strings: Codec<string list> = Codec.list Codec.string

    let source: Codec<CopySource> =
        Codec.record {
            let! key = Codec.field "key" (fun (s: CopySource) -> s.Key) Codec.string
            and! label = Codec.defaultField "label" (fun s -> s.Label) "" Codec.string
            and! run = Codec.field "run" (fun s -> s.Run) Codec.string
            and! workspace = Codec.field "workspace" (fun s -> s.Workspace) Codec.string

            and! settings =
                Codec.defaultField "settings" (fun s -> s.Settings) Json.Null Codec.json

            return
                {
                    Key = key
                    Label = label
                    Run = run
                    Workspace = workspace
                    Settings = settings
                }
        }
        |> Codec.named "CopySource"

    let made: Codec<CopyMade> =
        Codec.record {
            let! directory =
                Codec.optionalField "directory" (fun (m: CopyMade) -> m.Directory) Codec.string

            and! environment =
                Codec.optionalField "environment" (fun m -> m.Environment) Codec.json

            and! state = Codec.defaultField "state" (fun m -> m.State) Json.Null Codec.json

            return
                {
                    Directory = directory
                    Environment = environment
                    State = state
                }
        }
        |> Codec.named "CopyMade"

    let held: Codec<CopyHeld> =
        Codec.record {
            let! key = Codec.field "key" (fun (h: CopyHeld) -> h.Key) Codec.string
            and! run = Codec.field "run" (fun h -> h.Run) Codec.string
            and! state = Codec.defaultField "state" (fun h -> h.State) Json.Null Codec.json

            and! settings =
                Codec.defaultField "settings" (fun h -> h.Settings) Json.Null Codec.json

            and! directory = Codec.optionalField "directory" (fun h -> h.Directory) Codec.string

            return
                {
                    Key = key
                    Run = run
                    State = state
                    Settings = settings
                    Directory = directory
                }
        }
        |> Codec.named "CopyHeld"

    let changes: Codec<CopyChanges> =
        Codec.record {
            let! changes =
                Codec.defaultField "changes" (fun (c: CopyChanges) -> c.Changes) Json.Null Codec.json

            and! files = Codec.defaultField "files" (fun c -> c.Files) [] strings
            and! summary = Codec.defaultField "summary" (fun c -> c.Summary) "" Codec.string

            return
                {
                    Changes = changes
                    Files = files
                    Summary = summary
                }
        }
        |> Codec.named "CopyChanges"

    let merge: Codec<CopyMerge> =
        Codec.record {
            let! copy = Codec.field "copy" (fun (m: CopyMerge) -> m.Copy) held
            and! changes = Codec.defaultField "changes" (fun m -> m.Changes) Json.Null Codec.json
            and! workspace = Codec.field "workspace" (fun m -> m.Workspace) Codec.string

            return
                {
                    Copy = copy
                    Changes = changes
                    Workspace = workspace
                }
        }
        |> Codec.named "CopyMerge"

    let merged: Codec<CopyMerged> =
        Codec.union "result" {
            let! applied = Codec.case0 "applied" CopyMerged.Applied

            and! conflict =
                Codec.case3
                    "conflict"
                    (fun message files forResolver -> CopyMerged.Conflict(message, files, forResolver))
                    (Field.required "message" Codec.string)
                    (Field.withDefault "files" [] strings)
                    (Field.withDefault "forResolver" "" Codec.string)

            return
                fun value ->
                    match value with
                    | CopyMerged.Applied -> applied
                    | CopyMerged.Conflict(message, files, forResolver) -> conflict message files forResolver
        }
        |> Codec.named "CopyMerged"

    let private discard: Codec<CopyHeld * bool> =
        Codec.record {
            let! copy = Codec.field "copy" (fun (c: CopyHeld, _: bool) -> c) held
            and! kept = Codec.defaultField "kept" snd false Codec.bool
            return copy, kept
        }

    let private settings: Codec<string> =
        Codec.record {
            let! description = Codec.defaultField "description" id "" Codec.string
            return description
        }

    /// What a remote provider is sent: `{op: "prepare" | "collect" | "merge" | "discard", input}`.
    let private call (op: string) (input: Json) : Json =
        Json.Object [ "op", Json.String op; "input", input ]

    let contributionType: ContributionType<WorkspaceCopy> =
        let name = "workspace-copy"

        {
            Name = name
            Description =
                "How an isolated workflow node gets its own copy of the workspace (a worktree, a lane, a sandbox, a remote machine) and how its changes come back."
            Kind = ContributionKind.Code
            Privileged = false
            Schema = Some settings.Schema
            ToJson = fun copy -> Some(settings.Encode copy.Description)
            OfJson =
                fun json remote ->
                    match remote with
                    | None -> ContributionType.needsCode name
                    | Some remote ->
                        settings.Decode(json |> Option.defaultValue (Json.Object []))
                        |> Result.map (fun description ->
                            let invoke (op: string) (input: Json) (codec: Codec<'T>) =
                                Remote.invoke remote (call op input)
                                |> Eff.map (Remote.decodeOutput remote codec)

                            {
                                Description = description
                                Prepare = fun s -> invoke "prepare" (source.Encode s) made
                                Collect = fun h -> invoke "collect" (held.Encode h) changes
                                Merge = fun m -> invoke "merge" (merge.Encode m) merged
                                Discard =
                                    fun h kept ->
                                        Remote.invoke remote (call "discard" (discard.Encode(h, kept))) |> Eff.ignore
                            })
            Serve =
                Some(fun copy json ->
                    let input = Json.tryField "input" json |> Option.defaultValue Json.Null

                    let run (codec: Codec<'I>) (f: 'I -> Eff<IExtensionEnv, Json>) =
                        match codec.Decode input with
                        | Error issues -> Eff.ret (Error issues)
                        | Ok value -> f value |> Eff.map Ok

                    match Json.tryField "op" json with
                    | Some(Json.String "prepare") -> run source (copy.Prepare >> Eff.map made.Encode)
                    | Some(Json.String "collect") -> run held (copy.Collect >> Eff.map changes.Encode)
                    | Some(Json.String "merge") -> run merge (copy.Merge >> Eff.map merged.Encode)
                    | Some(Json.String "discard") ->
                        run discard (fun (h, kept) -> copy.Discard h kept |> Eff.map (fun () -> Json.Null))
                    | _ -> Eff.ret (Error [ Issue.create "op: one of prepare, collect, merge, discard" ]))
        }
