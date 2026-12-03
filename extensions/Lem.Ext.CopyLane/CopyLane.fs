/// `lem.copy.lane` (spec §8.3, T304g): the `lane` workspace-copy provider. An isolated workflow node's
/// copy is a lane (`lane new`), its work committed on the lane's branch. Settings: `prefix` (lanes'
/// names, `lem` by default) and `land`:
/// - `patch` (the default): the lane branches from a commit of the workspace's current state
///   (uncommitted and untracked work included, from the main checkout or from inside a lane), and its
///   changes come back as a patch applied with `git apply`, so the workspace may be dirty;
/// - `lane`: the lane branches from the workspace's branch, which must be clean, and comes back with
///   `lane merge` (rebased, the branch fast-forwarded: its commits stay); the workspace's checkout is
///   brought up to date when it is a lane (`lane merge` moves the branch of a linked worktree without
///   updating its files).
/// A copy whose changes do not come back (a conflict, `merge: none`) keeps its lane for review. lane is
/// not safe to run twice at once in a repository, so the provider runs one operation at a time. A native
/// extension built only on the public SDK. See README.md and docs/modules/workflows.md (Isolation).
module Lem.Ext.CopyLane.CopyLane

open System
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.copy.lane`.
let id = Product.extensionId "copy.lane"

/// What workflows name: `isolation: "lane"`.
[<Literal>]
let Name = "lane"

let private field = CopyCommands.field
let private git = CopyCommands.git
let private gitOk = CopyCommands.gitOk

let private lane dir args = CopyCommands.run dir [] "" "lane" args

let private laneOk dir (args: string list) : Eff<ICopyEnv, Result<string, string>> =
    lane dir args
    |> Eff.map (fun result ->
        match result with
        | Ok(0, out, err) -> Ok((out + "\n" + err).Trim())
        | Ok(code, out, err) ->
            let words = String.concat " " args
            Error $"lane {words} exited {code}: {(err + out).Trim()}"
        | Error e -> Error $"lane could not run (is it installed?): {e}")

/// One operation at a time: `lane new` writes the repository's config (`git config --local`), and `lane
/// ls` refreshes every lane's index (taking its lock), so they must not overlap each other or a commit
/// in a lane.
let private gate = new Threading.SemaphoreSlim(1, 1)

let private gated (work: Eff<ICopyEnv, 'T>) : Eff<ICopyEnv, 'T> =
    eff {
        let! token = Eff.cancellation
        do! Eff.ofTask (fun () -> task { do! gate.WaitAsync token })

        try
            return! work
        finally
            gate.Release() |> ignore
    }

let private fail (message: string) : Eff<ICopyEnv, 'T> =
    fun _ -> raise (InvalidOperationException message)

let private orFail (result: Eff<ICopyEnv, Result<'T, string>>) : Eff<ICopyEnv, 'T> =
    eff {
        match! result with
        | Ok value -> return value
        | Error message -> return! fail message
    }

/// A lane's name for a copy: lowercase, `-`-separated, unique in the run.
let laneName (prefix: string) (run: string) (key: string) : string =
    let hash =
        Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(run + "/" + key))
        |> Convert.ToHexString

    let readable =
        key.ToLowerInvariant()
        |> String.map (fun c -> if Char.IsAsciiLetterOrDigit c then c else '-')

    $"{prefix}-{readable}-{hash.Substring(0, 6).ToLowerInvariant()}"

let provider: WorkspaceCopy =
    {
        Description = "A lane per copy (lane new); changes back as a patch or with lane merge."
        Prepare =
            fun source ->
                (CopyCommands.caught << gated)
                <| eff {
                    let dir = source.Workspace

                    let! top =
                        gitOk dir [] "" [ "rev-parse"; "--show-toplevel" ]
                        |> Eff.map (Result.mapError (fun e -> "the lane provider needs a git repository: " + e))
                        |> orFail

                    let! _ =
                        laneOk top [ "ls"; "--json" ]
                        |> Eff.map (Result.mapError (fun e -> "lane is not set up here (run `lane init`): " + e))
                        |> orFail

                    let prefix =
                        match Json.tryField "prefix" source.Settings with
                        | Some(Json.String p) when p.Trim() <> "" -> p.Trim()
                        | _ -> "lem"

                    let land =
                        match Json.tryField "land" source.Settings with
                        | Some(Json.String "lane") -> "lane"
                        | _ -> "patch"

                    let name = laneName prefix source.Run source.Key

                    let! baseRef, baseCommit =
                        if land = "lane" then
                            eff {
                                let! status = gitOk top [] "" [ "status"; "--porcelain" ] |> orFail

                                if status <> "" then
                                    return!
                                        fail
                                            "land: lane needs a clean workspace (its uncommitted changes would not be in the lanes); commit them, or use land: patch"
                                else
                                    let! branch =
                                        gitOk top [] "" [ "symbolic-ref"; "--short"; "HEAD" ]
                                        |> Eff.map (
                                            Result.mapError (fun _ -> "land: lane needs the workspace on a branch")
                                        )
                                        |> orFail

                                    let! commit = gitOk top [] "" [ "rev-parse"; "HEAD" ] |> orFail
                                    return branch, commit
                            }
                        else
                            CopyCommands.snapshot top name source.Label |> orFail |> Eff.map (fun c -> c, c)

                    // A lane of an attempt cut short is replaced.
                    let! _ = lane top [ "rm"; name; "--force" ]
                    let! _ = laneOk top [ "new"; name; "--base"; baseRef ] |> orFail
                    let! listed = laneOk top [ "ls"; "--json" ] |> orFail

                    let lanes =
                        match Json.parse (listed.Substring(max 0 (listed.IndexOf '['))) with
                        | Ok(Json.Array lanes) -> lanes
                        | _ -> []

                    match lanes |> List.tryFind (fun l -> Json.tryField "name" l = Some(Json.String name)) with
                    | None -> return! fail $"lane new {name} made no lane"
                    | Some made ->
                        let path = field "path" made
                        let! relative = CopyCommands.subdirectory dir |> orFail

                        return
                            {
                                Directory =
                                    Some(
                                        if relative = "" then
                                            path
                                        else
                                            IO.Path.Combine(path, relative)
                                    )
                                Environment = None
                                State =
                                    Json.Object
                                        [
                                            "base", Json.String baseCommit
                                            "branch", Json.String(field "branch" made)
                                            "land", Json.String land
                                            "lane", Json.String name
                                            "path", Json.String path
                                            "repository", Json.String top
                                        ]
                            }
                }
        Collect =
            fun copy ->
                (CopyCommands.caught << gated)
                <| eff {
                    let path = field "path" copy.State
                    let baseCommit = field "base" copy.State
                    let branch = field "branch" copy.State
                    let! _ = gitOk path [] "" [ "add"; "-A"; "--"; "." ] |> orFail
                    let! staged = git path [] "" [ "diff"; "--cached"; "--quiet" ]

                    match staged with
                    | Ok(1, _, _) ->
                        let! _ =
                            gitOk
                                path
                                CopyCommands.identity
                                ""
                                [ "commit"; "-q"; "--no-verify"; "-m"; $"lem: {copy.Key}" ]
                            |> orFail

                        ()
                    | _ -> ()

                    let! head = gitOk path [] "" [ "rev-parse"; "HEAD" ] |> orFail
                    let! names = gitOk path [] "" [ "diff"; "--name-only"; baseCommit; head ] |> orFail

                    let files =
                        names.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        |> Array.map (fun f -> f.Trim())
                        |> List.ofArray

                    return
                        {
                            Changes =
                                if files.IsEmpty then
                                    Json.Null
                                else
                                    Json.Object
                                        [
                                            "base", Json.String baseCommit
                                            "branch", Json.String branch
                                            "head", Json.String head
                                        ]
                            Files = files
                            Summary = $"{files.Length} files changed on {branch}"
                        }
                }
        Merge =
            fun merge ->
                (CopyCommands.caught << gated)
                <| eff {
                    let name = field "lane" merge.Copy.State
                    let path = field "path" merge.Copy.State
                    let branch = field "branch" merge.Copy.State
                    let baseCommit = field "base" merge.Changes
                    let head = field "head" merge.Changes

                    if head = "" then
                        return CopyMerged.Applied
                    elif field "land" merge.Copy.State = "lane" then
                        let! top = gitOk merge.Workspace [] "" [ "rev-parse"; "--show-toplevel" ] |> orFail
                        let! before = gitOk top [] "" [ "rev-parse"; "HEAD" ] |> orFail
                        let! landed = lane top [ "merge"; name; "--keep" ]
                        let! after = gitOk top [] "" [ "rev-parse"; "HEAD" ] |> orFail

                        if after = before then
                            // It did not land (a conflict while rebasing): the lane goes back as it was.
                            let! _ = git path [] "" [ "rebase"; "--abort" ]

                            let said =
                                match landed with
                                | Ok(_, out, err) -> (err + out).Trim()
                                | Error e -> e

                            return
                                CopyMerged.Conflict(
                                    $"lane merge {name}: {said}; the lane {name} is kept (branch {branch})",
                                    [],
                                    $"The changes are on the branch {branch} (from {baseCommit} to {head})."
                                )
                        else
                            // The branch moved; a lane's checkout may not have followed: bring its index and
                            // files from the old commit to the new one (local changes stay).
                            match! git top [] "" [ "diff"; "--cached"; "--quiet"; after ] with
                            | Ok(1, _, _) ->
                                let! _ = gitOk top [] "" [ "read-tree"; "-m"; "-u"; before; after ] |> orFail
                                return CopyMerged.Applied
                            | _ -> return CopyMerged.Applied
                    else
                        let! repository = gitOk path [] "" [ "rev-parse"; "--show-toplevel" ] |> orFail

                        let! patch =
                            git repository [] "" [ "diff"; "--binary"; "--full-index"; baseCommit; head ]
                            |> Eff.map (fun r ->
                                match r with
                                | Ok(0, out, _) -> Ok out
                                | Ok(code, _, err) -> Error $"git diff exited {code}: {err.Trim()}"
                                | Error e -> Error e)
                            |> orFail

                        let! top = gitOk merge.Workspace [] "" [ "rev-parse"; "--show-toplevel" ] |> orFail

                        match! git top [] patch [ "apply"; "--check"; "--binary"; "-" ] with
                        | Ok(0, _, _) ->
                            let! _ = gitOk top [] patch [ "apply"; "--binary"; "-" ] |> orFail
                            return CopyMerged.Applied
                        | Ok(_, out, err) ->
                            return
                                CopyMerged.Conflict(
                                    $"{(err + out).Trim()}; the lane {name} is kept (branch {branch})",
                                    [],
                                    $"The changes, as a patch:\n```diff\n{patch}\n```"
                                )
                        | Error e -> return! fail e
                }
        Discard =
            fun copy kept ->
                (CopyCommands.caught << gated)
                <| eff {
                    if not kept then
                        let! _ =
                            laneOk (field "repository" copy.State) [ "rm"; field "lane" copy.State; "--force" ]
                            |> orFail

                        ()
                }
    }

/// The manifest: one `workspace-copy` contribution, `lane`.
let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "Workspace copies as lanes (lane new), for isolated workflow nodes."
        Contributions = [ Declare.contribution WorkspaceCopies.contributionType Name ]
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate = Eff.ret (Activation.create [ Contribution.create WorkspaceCopies.contributionType Name provider ] [])
    }
