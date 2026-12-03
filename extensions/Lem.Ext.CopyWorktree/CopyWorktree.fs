/// `lem.copy.worktree` (spec §8.3, T304d): the `worktree` workspace-copy provider. An isolated workflow
/// node's copy is a git worktree detached at a commit of the workspace's current state (uncommitted and
/// untracked work included, made through an index of its own: the user's index and branch stay as they
/// are) under the host's data directory; its changes come back as a binary patch applied with `git
/// apply`. Settings: `sandbox` (a driver) and `network` (a policy) for the copy's environment, `root`
/// (where worktrees go; the host's `worktrees` directory by default). A native extension built only on
/// the public SDK. See README.md and docs/modules/workflows.md (Isolation).
module Lem.Ext.CopyWorktree.CopyWorktree

open System
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.copy.worktree`.
let id = Product.extensionId "copy.worktree"

/// What workflows name: `isolation: "worktree"`.
[<Literal>]
let Name = "worktree"

/// The most characters of a patch it keeps.
[<Literal>]
let PatchChars = 4000000

let private field = CopyCommands.field
let private git = CopyCommands.git
let private gitOk = CopyCommands.gitOk

/// One worktree command sequence at a time per repository (by its top directory), across the host's
/// workflows: git's worktree bookkeeping (`.git/worktrees`) is not safe against a `prune` beside an `add`.
let private gates =
    System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.SemaphoreSlim>(
        StringComparer.OrdinalIgnoreCase
    )

let private oneAtATime (top: string) (effect: Eff<ICopyEnv, 'T>) : Eff<ICopyEnv, 'T> =
    fun env ->
        task {
            let gate = gates.GetOrAdd(top, (fun _ -> new System.Threading.SemaphoreSlim(1, 1)))
            do! gate.WaitAsync(env.Scope.Cancellation)

            try
                return! effect env
            finally
                gate.Release() |> ignore
        }

/// The provider; `root` is where worktrees go unless a workflow's settings say otherwise.
let provider (root: string) : WorkspaceCopy =
    let fail (message: string) : Eff<ICopyEnv, 'T> =
        fun _ -> raise (InvalidOperationException message)

    let orFail (result: Eff<ICopyEnv, Result<'T, string>>) : Eff<ICopyEnv, 'T> =
        eff {
            match! result with
            | Ok value -> return value
            | Error message -> return! fail message
        }

    {
        Description = "A git worktree per copy, from the workspace's current state; changes back as a patch."
        Prepare =
            fun source ->
                CopyCommands.caught
                <| eff {
                    let dir = source.Workspace

                    let! top =
                        gitOk dir [] "" [ "rev-parse"; "--show-toplevel" ]
                        |> Eff.map (Result.mapError (fun e -> "the worktree provider needs a git repository: " + e))
                        |> orFail

                    let name =
                        Security.Cryptography.SHA256.HashData(
                            Text.Encoding.UTF8.GetBytes(source.Run + "/" + source.Key)
                        )
                        |> Convert.ToHexString
                        |> fun h -> "wt-" + h.Substring(0, 16).ToLowerInvariant()

                    let! baseCommit = CopyCommands.snapshot top name source.Label |> orFail

                    let root =
                        match Json.tryField "root" source.Settings with
                        | Some(Json.String r) when r <> "" -> r
                        | _ -> root

                    let path = IO.Path.Combine(root, source.Run, name)
                    // A half-made worktree of an attempt cut short is replaced. One at a time per
                    // repository: a prune beside another item's add removes its half-made admin directory.
                    let! _ =
                        oneAtATime
                            top
                            (eff {
                                let! _ = git top [] "" [ "worktree"; "remove"; "--force"; path ]
                                let! _ = git top [] "" [ "worktree"; "prune" ]
                                return! gitOk top [] "" [ "worktree"; "add"; "--detach"; path; baseCommit ]
                            })
                        |> orFail

                    let! relative = CopyCommands.subdirectory dir |> orFail

                    let overrides =
                        [
                            match Json.tryField "sandbox" source.Settings with
                            | Some(Json.String driver) -> "sandbox", Json.String driver
                            | _ -> ()
                            match Json.tryField "network" source.Settings with
                            | Some network -> "network", network
                            | None -> ()
                        ]

                    return
                        {
                            Directory =
                                Some(
                                    if relative = "" then
                                        path
                                    else
                                        IO.Path.Combine(path, relative)
                                )
                            Environment =
                                if overrides.IsEmpty then
                                    None
                                else
                                    Some(Json.Object overrides)
                            State =
                                Json.Object
                                    [
                                        "base", Json.String baseCommit
                                        "path", Json.String path
                                        "repository", Json.String top
                                    ]
                        }
                }
        Collect =
            fun copy ->
                CopyCommands.caught
                <| eff {
                    let path = field "path" copy.State
                    let baseCommit = field "base" copy.State
                    let! _ = gitOk path [] "" [ "add"; "-A"; "--"; "." ] |> orFail

                    let! patch =
                        git path [] "" [ "diff"; "--cached"; "--binary"; "--full-index"; baseCommit ]
                        |> Eff.map (fun r ->
                            match r with
                            | Ok(0, out, _) -> Ok out
                            | Ok(code, _, err) -> Error $"git diff exited {code}: {err.Trim()}"
                            | Error e -> Error e)
                        |> orFail

                    if patch.Length > PatchChars then
                        return! fail $"the changes of {copy.Key} are larger than {PatchChars} characters"
                    else
                        let! names =
                            gitOk path [] "" [ "diff"; "--cached"; "--name-only"; baseCommit ] |> orFail

                        let files =
                            names.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                            |> Array.map (fun f -> f.Trim())
                            |> List.ofArray

                        return
                            {
                                Changes = (if patch = "" then Json.Null else Json.String patch)
                                Files = files
                                Summary = $"{files.Length} files changed"
                            }
                }
        Merge =
            fun merge ->
                CopyCommands.caught
                <| eff {
                    let patch =
                        match merge.Changes with
                        | Json.String p -> p
                        | _ -> ""

                    if patch = "" then
                        return CopyMerged.Applied
                    else
                        let! top = gitOk merge.Workspace [] "" [ "rev-parse"; "--show-toplevel" ] |> orFail

                        match! git top [] patch [ "apply"; "--check"; "--binary"; "-" ] with
                        | Ok(0, _, _) ->
                            let! _ = gitOk top [] patch [ "apply"; "--binary"; "-" ] |> orFail
                            return CopyMerged.Applied
                        | Ok(_, out, err) ->
                            let path = field "path" merge.Copy.State

                            return
                                CopyMerged.Conflict(
                                    $"{(err + out).Trim()}; the worktree is kept at {path}",
                                    [],
                                    $"The changes, as a patch:\n```diff\n{patch}\n```"
                                )
                        | Error e -> return! fail e
                }
        Discard =
            fun copy kept ->
                CopyCommands.caught
                <| eff {
                    // A copy whose changes did not come back stays for people to look at.
                    if not kept then
                        let repository = field "repository" copy.State

                        let! _ =
                            oneAtATime
                                repository
                                (git repository [] "" [ "worktree"; "remove"; "--force"; field "path" copy.State ])

                        ()
                }
    }

/// The manifest: one `workspace-copy` contribution, `worktree`.
let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "Workspace copies as git worktrees, for isolated workflow nodes."
        Contributions = [ Declare.contribution WorkspaceCopies.contributionType Name ]
    }

/// The extension, its worktrees under `root` (the host's `worktrees` directory).
let extensionAt (root: string) : Extension =
    {
        Manifest = manifest
        Activate =
            Eff.ret (Activation.create [ Contribution.create WorkspaceCopies.contributionType Name (provider root) ] [])
    }
