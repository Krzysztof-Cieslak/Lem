namespace Fx.Host

open System
open System.Text
open Fx.Contracts
open Fx.Effects
open Fx.Environments
open Fx.Sdk

/// A workspace-copy provider as the workflow executor calls it (T304d): the built-in `worktree`, or an
/// extension's `workspace-copy` contribution run in its extension's environment. Every call's failure is
/// a value.
[<NoEquality; NoComparison>]
type CopyProvider =
    {
        Prepare: CopySource -> Eff<HostEnv, Result<CopyMade, string>>
        Collect: CopyHeld -> Eff<HostEnv, Result<CopyChanges, string>>
        Merge: CopyMerge -> Eff<HostEnv, Result<CopyMerged, string>>
        Discard: CopyHeld -> bool -> Eff<HostEnv, Result<unit, string>>
    }

    override _.ToString() = "copy provider"

/// Workspace copies: the built-in `worktree` provider and the adapter for extensions' providers.
[<RequireQualifiedAccess>]
module WorkspaceCopy =
    let private utf8 = UTF8Encoding(false)

    let private gitIdentity =
        [
            "GIT_AUTHOR_NAME", Some "fx"
            "GIT_AUTHOR_EMAIL", Some "fx@localhost"
            "GIT_COMMITTER_NAME", Some "fx"
            "GIT_COMMITTER_EMAIL", Some "fx@localhost"
        ]

    /// Runs git in a directory through an environment's shell: its exit code, output and errors.
    let git
        (handle: EnvHandle)
        (dir: string)
        (env: (string * string option) list)
        (stdin: string)
        (args: string list)
        : Eff<HostEnv, Result<int * string * string, string>> =
        eff {
            let! token = Eff.cancellation

            let command: Fx.Effects.Command =
                {
                    Spec =
                        {
                            Program = Program.Exec("git", args)
                            Cwd = Some dir
                            Env = Inherit env
                        }
                    Stdin = utf8.GetBytes stdin
                }

            match! Eff.ofTask (fun () -> handle.Client.Shell.Run command token) with
            | Error e -> return Error(string e)
            | Ok output -> return Ok(output.ExitCode, utf8.GetString output.Stdout, utf8.GetString output.Stderr)
        }

    /// Runs git and gives its output, or why it failed.
    let gitOk handle dir env stdin args : Eff<HostEnv, Result<string, string>> =
        git handle dir env stdin args
        |> Eff.map (fun result ->
            match result with
            | Ok(0, out, _) -> Ok(out.Trim())
            | Ok(code, out, err) ->
                let words = String.concat " " args
                Error $"git {words} exited {code}: {(err + out).Trim()}"
            | Error e -> Error e)

    let private field (name: string) (json: Json) : string =
        match Json.tryField name json with
        | Some(Json.String s) -> s
        | _ -> ""

    /// The most characters of a patch a step keeps.
    [<Literal>]
    let PatchChars = 4000000

    /// The built-in `worktree` provider: a git worktree detached at a commit of the workspace's current
    /// state (made through an index of its own: the user's index and branch stay as they are), under
    /// `root`; changes come back as a binary patch applied with `git apply`. Settings: `sandbox` (a
    /// driver) and `network` (a policy) for the copy's environment.
    let worktree (workspace: Eff<HostEnv, Result<EnvHandle, string>>) (root: string) : CopyProvider =
        {
            Prepare =
                fun source ->
                    effResult {
                        let! handle = workspace
                        let dir = source.Workspace

                        let! top =
                            gitOk handle dir [] "" [ "rev-parse"; "--show-toplevel" ]
                            |> EffResult.mapError (fun e -> "the worktree provider needs a git repository: " + e)

                        let name =
                            System.Security.Cryptography.SHA256.HashData(utf8.GetBytes(source.Run + "/" + source.Key))
                            |> Convert.ToHexString
                            |> fun h -> "wt-" + h.Substring(0, 16).ToLowerInvariant()

                        let! index = gitOk handle top [] "" [ "rev-parse"; "--git-path"; $"fx-{name}.index" ]

                        let index =
                            if IO.Path.IsPathRooted index then
                                index
                            else
                                IO.Path.Combine(top, index)

                        let withIndex = ("GIT_INDEX_FILE", Some index) :: gitIdentity
                        let! _ = gitOk handle top withIndex "" [ "add"; "-A"; "--"; "." ]
                        let! tree = gitOk handle top withIndex "" [ "write-tree" ]

                        let! head =
                            git handle top [] "" [ "rev-parse"; "-q"; "--verify"; "HEAD" ] |> Eff.map Ok

                        let parent =
                            match head with
                            | Ok(0, out, _) -> [ "-p"; out.Trim() ]
                            | _ -> []

                        let! baseCommit =
                            gitOk
                                handle
                                top
                                gitIdentity
                                ""
                                ([ "commit-tree"; tree ] @ parent @ [ "-m"; $"fx: base of {source.Label}" ])

                        let path = IO.Path.Combine(root, source.Run, name)
                        // A half-made worktree of an attempt cut short is replaced.
                        let! _ = git handle top [] "" [ "worktree"; "remove"; "--force"; path ] |> Eff.map Ok
                        let! _ = git handle top [] "" [ "worktree"; "prune" ] |> Eff.map Ok
                        let! _ = gitOk handle top [] "" [ "worktree"; "add"; "--detach"; path; baseCommit ]

                        let relative = IO.Path.GetRelativePath(top, dir)

                        let directory =
                            if relative = "." then
                                path
                            else
                                IO.Path.Combine(path, relative)

                        // The copy's environment: the workspace's, with a sandbox or network if asked.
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
                                Directory = Some directory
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
                    effResult {
                        let! handle = workspace
                        let path = field "path" copy.State
                        let baseCommit = field "base" copy.State
                        let! _ = gitOk handle path [] "" [ "add"; "-A"; "--"; "." ]

                        let! patch =
                            git handle path [] "" [ "diff"; "--cached"; "--binary"; "--full-index"; baseCommit ]
                            |> Eff.map (fun r ->
                                match r with
                                | Ok(0, out, _) -> Ok out
                                | Ok(code, _, err) -> Error $"git diff exited {code}: {err.Trim()}"
                                | Error e -> Error e)

                        if patch.Length > PatchChars then
                            return! EffResult.error $"the changes of {copy.Key} are larger than {PatchChars} characters"
                        else
                            let! names =
                                gitOk handle path [] "" [ "diff"; "--cached"; "--name-only"; baseCommit ]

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
                    effResult {
                        let! handle = workspace

                        let patch =
                            match merge.Changes with
                            | Json.String p -> p
                            | _ -> ""

                        if patch = "" then
                            return CopyMerged.Applied
                        else
                            let! top = gitOk handle merge.Workspace [] "" [ "rev-parse"; "--show-toplevel" ]

                            match! git handle top [] patch [ "apply"; "--check"; "--binary"; "-" ] |> Eff.map Ok with
                            | Ok(0, _, _) ->
                                let! _ = gitOk handle top [] patch [ "apply"; "--binary"; "-" ]
                                return CopyMerged.Applied
                            | Ok(_, out, err) ->
                                let path = field "path" merge.Copy.State

                                return
                                    CopyMerged.Conflict(
                                        $"{(err + out).Trim()}; the worktree is kept at {path}",
                                        [],
                                        $"The changes, as a patch:\n```diff\n{patch}\n```"
                                    )
                            | Error e -> return! EffResult.error e
                    }
            Discard =
                fun copy kept ->
                    effResult {
                        // A copy whose changes did not come back stays for people to look at.
                        if not kept then
                            let! handle = workspace
                            let repository = field "repository" copy.State
                            let path = field "path" copy.State

                            let! _ =
                                git handle repository [] "" [ "worktree"; "remove"; "--force"; path ]
                                |> Eff.map Ok

                            ()
                    }
        }

    /// Runs a program in a directory through an environment's shell: its exit code, output and errors.
    let private exec
        (handle: EnvHandle)
        (dir: string)
        (env: (string * string option) list)
        (program: string)
        (args: string list)
        : Eff<HostEnv, Result<int * string * string, string>> =
        eff {
            let! token = Eff.cancellation

            let command: Fx.Effects.Command =
                {
                    Spec =
                        {
                            Program = Program.Exec(program, args)
                            Cwd = Some dir
                            Env = Inherit env
                        }
                    Stdin = [||]
                }

            match! Eff.ofTask (fun () -> handle.Client.Shell.Run command token) with
            | Error e -> return Error(string e)
            | Ok output -> return Ok(output.ExitCode, utf8.GetString output.Stdout, utf8.GetString output.Stderr)
        }

    /// lane writes the repository's config (`git config --local lane.<name>.base`): two at once fail on
    /// its lock.
    let private laneGate = new System.Threading.SemaphoreSlim(1, 1)

    let private laneRun handle dir args : Eff<HostEnv, Result<int * string * string, string>> =
        exec handle dir [] "lane" args

    /// One lane-provider operation at a time: `lane ls` refreshes every lane's index (taking its lock),
    /// and `lane new` writes the repository's config, so they must not overlap a commit in a lane.
    let private gated (work: Eff<HostEnv, Result<'T, string>>) : Eff<HostEnv, Result<'T, string>> =
        eff {
            let! token = Eff.cancellation
            do! Eff.ofTask (fun () -> task { do! laneGate.WaitAsync token })

            try
                return! work
            finally
                laneGate.Release() |> ignore
        }

    let private laneOk handle dir args : Eff<HostEnv, Result<string, string>> =
        laneRun handle dir args
        |> Eff.map (fun result ->
            match result with
            | Ok(0, out, err) -> Ok((out + "\n" + err).Trim())
            | Ok(code, out, err) ->
                let words = String.concat " " args
                Error $"lane {words} exited {code}: {(err + out).Trim()}"
            | Error e -> Error $"lane could not run (is it installed?): {e}")

    /// A commit of a workspace's current state (tracked changes and untracked files that are not
    /// ignored), made through an index of its own: the user's index and branch stay as they are.
    let private snapshotCommit
        (handle: EnvHandle)
        (top: string)
        (name: string)
        (label: string)
        : Eff<HostEnv, Result<string, string>> =
        effResult {
            let! index = gitOk handle top [] "" [ "rev-parse"; "--git-path"; $"fx-{name}.index" ]

            let index =
                if IO.Path.IsPathRooted index then
                    index
                else
                    IO.Path.Combine(top, index)

            let withIndex = ("GIT_INDEX_FILE", Some index) :: gitIdentity
            let! _ = gitOk handle top withIndex "" [ "add"; "-A"; "--"; "." ]
            let! tree = gitOk handle top withIndex "" [ "write-tree" ]

            let! head =
                git handle top [] "" [ "rev-parse"; "-q"; "--verify"; "HEAD" ] |> Eff.map Ok

            let parent =
                match head with
                | Ok(0, out, _) -> [ "-p"; out.Trim() ]
                | _ -> []

            return!
                gitOk handle top gitIdentity "" ([ "commit-tree"; tree ] @ parent @ [ "-m"; $"fx: base of {label}" ])
        }

    /// A lane's name for a copy: lowercase, `-`-separated, unique in the run.
    let private laneName (prefix: string) (run: string) (key: string) : string =
        let hash =
            System.Security.Cryptography.SHA256.HashData(utf8.GetBytes(run + "/" + key))
            |> Convert.ToHexString

        let readable =
            key.ToLowerInvariant()
            |> String.map (fun c -> if Char.IsAsciiLetterOrDigit c then c else '-')

        $"{prefix}-{readable}-{hash.Substring(0, 6).ToLowerInvariant()}"

    /// The built-in `lane` provider (T304g): each copy is a lane (`lane new`), its work committed on the
    /// lane's branch. Settings: `prefix` (lanes' names, `fx` by default) and `land`:
    /// - `patch` (the default): the lane branches from a commit of the workspace's current state
    ///   (uncommitted and untracked work included, from the main checkout or from inside a lane), and its
    ///   changes come back as a patch applied with `git apply`, so the workspace may be dirty;
    /// - `lane`: the lane branches from the workspace's branch, which must be clean, and comes back with
    ///   `lane merge` (rebased, the branch fast-forwarded: its commits stay); the workspace's checkout is
    ///   brought up to date when it is a lane (`lane merge` moves the branch of a linked worktree without
    ///   updating its files).
    /// A copy whose changes do not come back (a conflict, `merge: none`) keeps its lane for review.
    let lane (workspace: Eff<HostEnv, Result<EnvHandle, string>>) : CopyProvider =
        {
            Prepare =
                fun source ->
                    gated
                    <| effResult {
                        let! handle = workspace
                        let dir = source.Workspace

                        let! top =
                            gitOk handle dir [] "" [ "rev-parse"; "--show-toplevel" ]
                            |> EffResult.mapError (fun e -> "the lane provider needs a git repository: " + e)

                        let! _ =
                            laneOk handle top [ "ls"; "--json" ]
                            |> EffResult.mapError (fun e -> "lane is not set up here (run `lane init`): " + e)

                        let prefix =
                            match Json.tryField "prefix" source.Settings with
                            | Some(Json.String p) when p.Trim() <> "" -> p.Trim()
                            | _ -> "fx"

                        let land =
                            match Json.tryField "land" source.Settings with
                            | Some(Json.String "lane") -> "lane"
                            | _ -> "patch"

                        let name = laneName prefix source.Run source.Key

                        let! baseRef, baseCommit =
                            if land = "lane" then
                                effResult {
                                    let! status = gitOk handle top [] "" [ "status"; "--porcelain" ]

                                    if status <> "" then
                                        return!
                                            EffResult.error
                                                "land: lane needs a clean workspace (its uncommitted changes would not be in the lanes); commit them, or use land: patch"
                                    else
                                        let! branch =
                                            gitOk handle top [] "" [ "symbolic-ref"; "--short"; "HEAD" ]
                                            |> EffResult.mapError (fun _ ->
                                                "land: lane needs the workspace on a branch")

                                        let! commit = gitOk handle top [] "" [ "rev-parse"; "HEAD" ]
                                        return branch, commit
                                }
                            else
                                snapshotCommit handle top name source.Label
                                |> EffResult.map (fun commit -> commit, commit)

                        // A lane of an attempt cut short is replaced.
                        let! _ = laneRun handle top [ "rm"; name; "--force" ] |> Eff.map Ok
                        let! _ = laneOk handle top [ "new"; name; "--base"; baseRef ]
                        let! listed = laneOk handle top [ "ls"; "--json" ]

                        let lanes =
                            match Json.parse (listed.Substring(max 0 (listed.IndexOf '['))) with
                            | Ok(Json.Array lanes) -> lanes
                            | _ -> []

                        match lanes |> List.tryFind (fun l -> Json.tryField "name" l = Some(Json.String name)) with
                        | None -> return! EffResult.error $"lane new {name} made no lane"
                        | Some made ->
                            let path = field "path" made
                            let relative = IO.Path.GetRelativePath(top, dir)

                            return
                                {
                                    Directory =
                                        Some(
                                            if relative = "." then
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
                    gated
                    <| effResult {
                        let! handle = workspace
                        let path = field "path" copy.State
                        let baseCommit = field "base" copy.State
                        let! _ = gitOk handle path [] "" [ "add"; "-A"; "--"; "." ]
                        let! staged = git handle path [] "" [ "diff"; "--cached"; "--quiet" ] |> Eff.map Ok

                        match staged with
                        | Ok(1, _, _) ->
                            let! _ =
                                gitOk
                                    handle
                                    path
                                    gitIdentity
                                    ""
                                    [ "commit"; "-q"; "--no-verify"; "-m"; $"fx: {copy.Key}" ]

                            ()
                        | _ -> ()

                        let! head = gitOk handle path [] "" [ "rev-parse"; "HEAD" ]
                        let! names = gitOk handle path [] "" [ "diff"; "--name-only"; baseCommit; head ]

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
                                                "branch", Json.String(field "branch" copy.State)
                                                "head", Json.String head
                                            ]
                                Files = files
                                Summary =
                                    let branch = field "branch" copy.State
                                    $"{files.Length} files changed on {branch}"
                            }
                    }
            Merge =
                fun merge ->
                    gated
                    <| effResult {
                        let! handle = workspace
                        let name = field "lane" merge.Copy.State
                        let path = field "path" merge.Copy.State
                        let branch = field "branch" merge.Copy.State
                        let baseCommit = field "base" merge.Changes
                        let head = field "head" merge.Changes

                        if head = "" then
                            return CopyMerged.Applied
                        elif field "land" merge.Copy.State = "lane" then
                            let! top = gitOk handle merge.Workspace [] "" [ "rev-parse"; "--show-toplevel" ]
                            let! before = gitOk handle top [] "" [ "rev-parse"; "HEAD" ]
                            let! landed = laneRun handle top [ "merge"; name; "--keep" ] |> Eff.map Ok
                            let! after = gitOk handle top [] "" [ "rev-parse"; "HEAD" ]

                            if after = before then
                                // It did not land (a conflict while rebasing): the lane goes back as it was.
                                let! _ = git handle path [] "" [ "rebase"; "--abort" ] |> Eff.map Ok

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
                                let! stale =
                                    git handle top [] "" [ "diff"; "--cached"; "--quiet"; after ] |> Eff.map Ok

                                match stale with
                                | Ok(1, _, _) ->
                                    let! _ = gitOk handle top [] "" [ "read-tree"; "-m"; "-u"; before; after ]
                                    return CopyMerged.Applied
                                | _ -> return CopyMerged.Applied
                        else
                            let! repository = gitOk handle path [] "" [ "rev-parse"; "--show-toplevel" ]

                            let! patch =
                                git handle repository [] "" [ "diff"; "--binary"; "--full-index"; baseCommit; head ]
                                |> Eff.map (fun r ->
                                    match r with
                                    | Ok(0, out, _) -> Ok out
                                    | Ok(code, _, err) -> Error $"git diff exited {code}: {err.Trim()}"
                                    | Error e -> Error e)

                            let! top = gitOk handle merge.Workspace [] "" [ "rev-parse"; "--show-toplevel" ]

                            match! git handle top [] patch [ "apply"; "--check"; "--binary"; "-" ] |> Eff.map Ok with
                            | Ok(0, _, _) ->
                                let! _ = gitOk handle top [] patch [ "apply"; "--binary"; "-" ]
                                return CopyMerged.Applied
                            | Ok(_, out, err) ->
                                return
                                    CopyMerged.Conflict(
                                        $"{(err + out).Trim()}; the lane {name} is kept (branch {branch})",
                                        [],
                                        $"The changes, as a patch:\n```diff\n{patch}\n```"
                                    )
                            | Error e -> return! EffResult.error e
                    }
            Discard =
                fun copy kept ->
                    gated
                    <| effResult {
                        if not kept then
                            let! handle = workspace

                            let! _ =
                                laneOk
                                    handle
                                    (field "repository" copy.State)
                                    [ "rm"; field "lane" copy.State; "--force" ]

                            ()
                    }
        }

    let private guarded
        (contributed: Contributed<WorkspaceCopy>)
        (what: string)
        (run: WorkspaceCopy -> Eff<IExtensionEnv, 'T>)
        : Eff<HostEnv, Result<'T, string>> =
        Eff.catch (Eff.delay (fun () -> ExtensionEnv.within contributed.Env (run contributed.Value)))
        |> Eff.map (
            Result.mapError (fun e -> $"{contributed.Extension}/{contributed.Id} failed to {what}: {e.GetType().Name}")
        )

    /// An extension's provider, run in its extension's environment; what it throws is a failure.
    let ofContribution (contributed: Contributed<WorkspaceCopy>) : CopyProvider =
        {
            Prepare = fun source -> guarded contributed "prepare a copy" (fun c -> c.Prepare source)
            Collect = fun held -> guarded contributed "collect the changes" (fun c -> c.Collect held)
            Merge = fun merge -> guarded contributed "merge the changes" (fun c -> c.Merge merge)
            Discard = fun held kept -> guarded contributed "discard the copy" (fun c -> c.Discard held kept)
        }
