namespace Lem.Host

open System
open System.IO
open Lem.Effects
open Lem.Ledger
open Lem.Sdk

/// Ledger store providers (`ledger-store`, T302d): an extension's provider (the bundled `lem.ledger.git`,
/// or another privileged one) opened for the host's workspace, with the host's files (confined to the
/// store's directory, `.lem/ledger`) and shell, as `WorkspaceCopy` runs copy providers. The host exports
/// its settled decisions to the first store that opens (`GitSync`, T302e).
[<RequireQualifiedAccess>]
module LedgerStoreProviders =
    /// The directory a store of a workspace keeps its files in: `<workspace>/.lem/ledger`.
    let directory (workspace: string) : string =
        Path.Combine(Array.append [| workspace |] (GitLayout.Directory.Split '/'))

    /// A provider's environment for a site: its extension's environment, the host's files confined to the
    /// store's directory, and the host's shell.
    let env (host: HostEnv) (site: LedgerStoreSite) (contributed: Contributed<LedgerStoreProvider>) : LedgerStoreEnv =
        let root = directory site.Workspace

        {
            Extension = contributed.Env
            FsRead = Fs.confineRead root host.FsRead
            Fs = Fs.confine root host.Fs
            Shell = host.Shell
        }

    /// Opens an extension's provider at a site: `Ok None` when the workspace has not opted in. What it
    /// throws is a failure naming the provider.
    let openAt
        (site: LedgerStoreSite)
        (contributed: Contributed<LedgerStoreProvider>)
        : Eff<HostEnv, Result<LedgerStore option, string>> =
        fun host ->
            let storeEnv = env host site contributed

            task {
                match!
                    Eff.catch (Eff.delay (fun () -> LedgerStoreEnv.within storeEnv (contributed.Value.Open site))) host
                with
                | Ok result -> return result |> Result.mapError (fun e -> contributed.By + ": " + e)
                | Error e ->
                    return
                        Error(
                            contributed.By
                            + " failed to open a store: "
                            + e.GetType().Name
                            + ": "
                            + e.Message
                        )
            }

    /// Opens every contributed provider at a site, in contribution order: the stores the workspace opted
    /// into, and the providers that failed, by `<extension>/<id>`.
    let openAll
        (site: LedgerStoreSite)
        (providers: Contributed<LedgerStoreProvider> list)
        : Eff<HostEnv, (string * Result<LedgerStore, string>) list> =
        eff {
            let mutable opened = []

            for contributed in providers do
                match! openAt site contributed with
                | Ok(Some store) -> opened <- (contributed.By, Ok store) :: opened
                | Ok None -> ()
                | Error e -> opened <- (contributed.By, Error e) :: opened

            return List.rev opened
        }

/// The git store's files in the workspace as a person sees them (T302e): the opt-in marker `lem ledger init`
/// writes, and which decisions have files that are not committed yet (the host writes files, never commits).
[<RequireQualifiedAccess>]
module LedgerGitFiles =
    /// `.lem/ledger/README.md`: what the directory is, for the people who read the repository.
    let readme: string =
        String.concat
            "\n"
            [
                "# The decision ledger"
                ""
                "This directory holds the settled decisions of this repository's decision ledger (lem, spec §12.5):"
                "one directory per decision, one JSON file per event, named after the event's hash. lem writes the"
                "files when a person settles, reopens, discards or supersedes a decision, or writes its why; it"
                "never stages or commits them. Commit them with the code they are about, so that every clone"
                "knows the decisions."
                ""
                "Never edit a file: each holds its own hash, and a changed file is not read. The directory's"
                "existence is what turns the export on (`lem ledger init`)."
                ""
            ]

    /// The README's path in a workspace.
    let readmePath (workspace: string) : string =
        Path.Combine(LedgerStoreProviders.directory workspace, "README.md")

    /// The store's `.gitignore`'s path in a workspace (`GitLayout.IgnoreFile`).
    let ignorePath (workspace: string) : string =
        Path.Combine(LedgerStoreProviders.directory workspace, GitLayout.IgnoreFile)

    /// Writes a file of `.lem/ledger` (and the directory) unless it exists. Whether it wrote it.
    let private ensureFile<'R when 'R :> IFs and 'R :> IScope>
        (workspace: string)
        (path: string)
        (text: string)
        : Eff<'R, Result<bool, string>> =
        let dir = LedgerStoreProviders.directory workspace

        eff {
            match! Fs.createDirectory dir with
            | Error e -> return Error $"{dir}: {e}"
            | Ok() ->
                match! Fs.readText path with
                | Ok _ -> return Ok false
                | Error(FsError.NotFound _) ->
                    match! Fs.writeText path text with
                    | Ok() -> return Ok true
                    | Error e -> return Error $"{path}: {e}"
                | Error e -> return Error $"{path}: {e}"
        }

    /// Writes `.lem/ledger/README.md` (and the directory: the opt-in) unless it exists. Whether it wrote it.
    let ensureReadme<'R when 'R :> IFs and 'R :> IScope> (workspace: string) : Eff<'R, Result<bool, string>> =
        ensureFile workspace (readmePath workspace) readme

    /// Writes `.lem/ledger/.gitignore` (`GitLayout.ignoreText`: the store's temporary files are never staged)
    /// unless it exists. Whether it wrote it. The git store writes it too, before an append, when it is missing.
    let ensureIgnore<'R when 'R :> IFs and 'R :> IScope> (workspace: string) : Eff<'R, Result<bool, string>> =
        ensureFile workspace (ignorePath workspace) GitLayout.ignoreText

    /// The decisions named by the paths of `git status --porcelain -z` (v1) output: its entries' paths that
    /// are event files of the layout (`GitLayout.parsePath`), wherever the workspace is in the repository.
    let decisionsOf (status: string) : Set<DecisionId> =
        let entries = status.Split('\000', StringSplitOptions.RemoveEmptyEntries)
        let marker = GitLayout.Directory + "/"
        let mutable decisions = Set.empty
        let mutable i = 0

        while i < entries.Length do
            let entry = entries[i]
            // A rename or copy (in the index or the worktree: X or Y) is followed by its source path, its own entry.
            let renamed (c: char) = c = 'R' || c = 'C'

            if entry.Length > 3 && (renamed entry[0] || renamed entry[1]) then
                i <- i + 1

            if entry.Length > 3 then
                let path = entry.Substring 3
                let at = path.IndexOf(marker, StringComparison.Ordinal)

                if at >= 0 && (at = 0 || path[at - 1] = '/') then
                    match GitLayout.parsePath (path.Substring at) with
                    | Ok(decision, _) -> decisions <- decisions.Add decision
                    | Error _ -> ()

            i <- i + 1

        decisions

    /// The decisions with event files in the workspace that are not committed: untracked, staged or
    /// changed. Empty when the workspace is not in a git repository (or git does not run).
    let uncommitted<'R when 'R :> IShell and 'R :> IScope> (workspace: string) : Eff<'R, Set<DecisionId>> =
        Shell.run (
            Command.exec
                "git"
                [
                    "status"
                    "--porcelain=v1"
                    "-z"
                    "--untracked-files=all"
                    "--"
                    GitLayout.Directory
                ]
            |> Command.inDir workspace
        )
        |> Eff.map (fun result ->
            match result with
            | Ok output when output.ExitCode = 0 -> decisionsOf (Output.stdoutText output)
            | _ -> Set.empty)

    /// A path against a directory, normalised without the filesystem (`.` and `..` segments folded): the
    /// path itself when it is fully qualified, else under `directory`. A `directory` that is not fully
    /// qualified is joined as it is.
    let private resolve (directory: string) (path: string) : string =
        if Path.IsPathFullyQualified path then
            Path.GetFullPath(path, path)
        elif Path.IsPathFullyQualified directory then
            Path.GetFullPath(path, directory)
        else
            Path.Combine(directory, path)

    /// Where a workspace's git directory is: the `.git` of the workspace or its nearest ancestor that has
    /// one (a directory, or a worktree's file naming it with `gitdir: `), and its common directory (a
    /// worktree's `commondir`, where branches and packed refs are kept); `None` outside a repository or
    /// when it cannot be read.
    let private gitDirs<'R when 'R :> IFsRead and 'R :> IScope>
        (workspace: string)
        : Eff<'R, (string * string) option> =
        eff {
            let mutable at = resolve workspace "."
            let mutable found: (string * string) option = None
            let mutable looking = true

            while looking do
                let dotGit = Path.Combine(at, ".git")

                match! Fs.stat dotGit with
                | Ok entry when entry.Kind = EntryKind.Directory ->
                    found <- Some(dotGit, dotGit)
                    looking <- false
                | Ok _ ->
                    looking <- false

                    match! Fs.readText dotGit with
                    | Ok text when text.StartsWith("gitdir: ", StringComparison.Ordinal) ->
                        let gitDir = resolve at (text.Substring(8).Trim())

                        match! Fs.readText (Path.Combine(gitDir, "commondir")) with
                        | Ok common -> found <- Some(gitDir, resolve gitDir (common.Trim()))
                        | Error _ -> found <- Some(gitDir, gitDir)
                    | _ -> ()
                | Error _ ->
                    match Path.GetDirectoryName at with
                    | null
                    | "" -> looking <- false
                    | parent when parent = at -> looking <- false
                    | parent -> at <- parent

            return found
        }

    /// Whether a text is a commit id: 40 (SHA-1) or 64 (SHA-256) hex digits.
    let private isObjectId (text: string) : bool =
        (text.Length = 40 || text.Length = 64) && text |> Seq.forall Uri.IsHexDigit

    /// The commit the workspace's HEAD names, read from the git directory's files (`HEAD`, then its ref,
    /// loose or packed) without starting git, so the fingerprint stays cheap on the hot path; `git rev-parse
    /// HEAD` when the files say otherwise (a reftable store, a symbolic ref to a symbolic ref), and `no head`
    /// outside a repository or before its first commit.
    let head<'R when 'R :> IShell and 'R :> IFsRead and 'R :> IScope> (workspace: string) : Eff<'R, string> =
        let revParse: Eff<'R, string> =
            Shell.run (Command.exec "git" [ "rev-parse"; "HEAD" ] |> Command.inDir workspace)
            |> Eff.map (fun result ->
                match result with
                | Ok output when output.ExitCode = 0 -> (Output.stdoutText output).Trim()
                | _ -> "no head")

        eff {
            match! gitDirs workspace with
            | None -> return! revParse
            | Some(gitDir, common) ->
                match! Fs.readText (Path.Combine(gitDir, "HEAD")) with
                | Error _ -> return! revParse
                | Ok text ->
                    let text = text.Trim()

                    if isObjectId text then
                        return text
                    elif text.StartsWith("ref: refs/", StringComparison.Ordinal) then
                        let name = text.Substring(5).Trim()

                        let file (dir: string) =
                            Path.Combine(Array.append [| dir |] (name.Split '/'))

                        // HEAD and the worktree's own refs are in its git directory; branches are shared.
                        let! loose =
                            eff {
                                match! Fs.readText (file gitDir) with
                                | Ok ref -> return Some(ref.Trim())
                                | Error _ ->
                                    match! Fs.readText (file common) with
                                    | Ok ref -> return Some(ref.Trim())
                                    | Error _ -> return None
                            }

                        match loose with
                        | Some id when isObjectId id -> return id
                        | Some _ -> return! revParse
                        | None ->
                            match! Fs.readText (Path.Combine(common, "packed-refs")) with
                            | Ok packed ->
                                let packedId =
                                    packed.Split '\n'
                                    |> Array.tryPick (fun line ->
                                        match line.Trim().Split ' ' with
                                        | [| id; ref |] when ref = name && isObjectId id -> Some id
                                        | _ -> None)

                                match packedId with
                                | Some id -> return id
                                | None -> return! revParse
                            | Error _ -> return! revParse
                    else
                        return! revParse
        }

    /// The branch the workspace has checked out, from its git directory's `HEAD` (`GitHead.branch`; the
    /// workspace may be below the repository's top level, or a worktree); `None` when HEAD is detached, outside a
    /// repository or when it cannot be read.
    let branch<'R when 'R :> IFsRead and 'R :> IScope> (root: string) : Eff<'R, string option> =
        eff {
            match! gitDirs root with
            | None -> return None
            | Some(gitDir, _) ->
                match! Fs.readText (Path.Combine(gitDir, "HEAD")) with
                | Ok text -> return GitHead.branch text
                | Error _ -> return None
        }

    /// The workspace as `ledger/workspace` answers it (T303a): whether the host has a git store for it
    /// (`store`), its branch (`branch`), its HEAD commit (`head`) and, with a store, the decisions whose files
    /// are not committed (`uncommitted`, as `lem ledger list` marks them). Never an error: what cannot be read is
    /// left out.
    let workspace<'R when 'R :> IShell and 'R :> IFsRead and 'R :> IScope>
        (store: bool)
        (root: string)
        : Eff<'R, LedgerWorkspace> =
        eff {
            let! branch = branch root
            let! head = head root
            let! uncommitted = if store then uncommitted root else Eff.ret Set.empty

            return
                {
                    Git = store
                    Branch = branch
                    Head = if isObjectId head then Some head else None
                    Uncommitted = Set.toList uncommitted
                }
        }

    /// The workspace's fingerprint for imports from the git store (T302f, D6): its HEAD commit (`head`) and a
    /// digest of the store's listing (each entry of `.lem/ledger` and of its decisions' directories: a file's
    /// name, size and time written; a directory's name only) and of the repository's refs (`refs` and
    /// `reftable` of its common directory, recursively, and `packed-refs`: a file's name, size and time
    /// written; a directory's name only). A commit, a checkout, a pull or a merge changes it, and so do files
    /// that come or go in the store and refs created, moved or deleted (a branch that held `elsewhere` events
    /// deleted, a lost commit kept by a new branch: T302g); an import and a compare are needed only then. It is
    /// taken at every turn start and every client read of the ledger: one read of HEAD and its ref (no
    /// process), one listing per decision and one per directory of refs. A directory's own time is left out:
    /// its files are listed already, and on Windows the time a parent's listing gives for it is NTFS's copy in
    /// the parent, brought up to date only once the directory itself is opened (by this very listing), so it
    /// would differ between two fingerprints of an unchanged store.
    let fingerprint<'R when 'R :> IShell and 'R :> IFsRead and 'R :> IScope> (workspace: string) : Eff<'R, string> =
        eff {
            let! head = head workspace

            let listing = ResizeArray<string>()

            let add (entry: Entry) =
                if entry.Kind = EntryKind.Directory then
                    listing.Add(entry.Name + " " + string entry.Kind)
                else
                    listing.Add(
                        entry.Name
                        + " "
                        + string entry.Kind
                        + " "
                        + string entry.Size
                        + " "
                        + string entry.Modified.UnixMicroseconds
                    )

            match! Fs.list (LedgerStoreProviders.directory workspace) with
            | Error e -> listing.Add(string e)
            | Ok entries ->
                for entry in entries |> List.sortBy _.Name do
                    add entry

                    if entry.Kind = EntryKind.Directory then
                        match! Fs.list entry.Path with
                        | Error e -> listing.Add(string e)
                        | Ok files ->
                            for file in files |> List.sortBy _.Name do
                                add file

            let refs = ResizeArray<string>()

            let addRef (entry: Entry) =
                if entry.Kind = EntryKind.Directory then
                    refs.Add(entry.Path + " " + string entry.Kind)
                else
                    refs.Add(
                        entry.Path
                        + " "
                        + string entry.Kind
                        + " "
                        + string entry.Size
                        + " "
                        + string entry.Modified.UnixMicroseconds
                    )

            match! gitDirs workspace with
            | None -> ()
            | Some(_, common) ->
                match! Fs.stat (Path.Combine(common, "packed-refs")) with
                | Ok entry -> addRef entry
                | Error _ -> ()

                let mutable dirs =
                    [ Path.Combine(common, "refs"); Path.Combine(common, "reftable") ]

                while not dirs.IsEmpty do
                    let dir = dirs.Head
                    dirs <- dirs.Tail

                    match! Fs.list dir with
                    | Error _ -> ()
                    | Ok entries ->
                        for entry in entries |> List.sortBy _.Name do
                            addRef entry

                            if entry.Kind = EntryKind.Directory then
                                dirs <- entry.Path :: dirs

            return
                head
                + " "
                + Sha256.ofText (String.concat "\n" listing)
                + " "
                + Sha256.ofText (String.concat "\n" refs)
        }

    /// The commit that added an event's file (`git log --diff-filter=A`, abbreviated), in the history of the
    /// workspace's HEAD; `None` when no commit there added it (not committed yet, or git does not run).
    let addedIn<'R when 'R :> IShell and 'R :> IScope>
        (workspace: string)
        (decision: DecisionId)
        (hash: EventHash)
        : Eff<'R, string option> =
        Shell.run (
            Command.exec
                "git"
                [
                    "log"
                    "--diff-filter=A"
                    "--format=%h"
                    "-1"
                    "--"
                    GitLayout.path decision hash
                ]
            |> Command.inDir workspace
        )
        |> Eff.map (fun result ->
            match result with
            | Ok output when output.ExitCode = 0 ->
                match (Output.stdoutText output).Trim() with
                | "" -> None
                | commit -> Some commit
            | _ -> None)

    /// The lines git printed, when it ran and exited with 0; `None` otherwise (not a repository, no HEAD yet).
    let private gitLines<'R when 'R :> IShell and 'R :> IScope>
        (workspace: string)
        (args: string list)
        : Eff<'R, string list option> =
        Shell.run (Command.exec "git" args |> Command.inDir workspace)
        |> Eff.map (fun result ->
            match result with
            | Ok output when output.ExitCode = 0 ->
                (Output.stdoutText output).Split('\n')
                |> Array.map _.Trim()
                |> Array.filter (fun line -> line <> "")
                |> List.ofArray
                |> Some
            | _ -> None)

    /// How many paths one `git log` is given at most (command lines are bounded).
    let private LogBatch = 100

    /// Where the git store's files are now (T302g, `GitSync.GitLocate`), for event files' paths relative to the
    /// workspace (`GitLayout.path`): `Here` when the file is in the working tree or at HEAD (`git ls-tree`),
    /// `Elsewhere` when a commit reachable from another ref but not from HEAD touched it (`git log --all --not
    /// HEAD -- <path>`: another branch, a remote's branch, a tag, the stash; not the reflog), `Missing`
    /// otherwise: also a file deleted or reverted in HEAD's own history, which no other ref keeps. Outside a
    /// repository a file not in the working tree is `Missing`.
    let locate<'R when 'R :> IShell and 'R :> IFsRead and 'R :> IScope>
        (workspace: string)
        (paths: string list)
        : Eff<'R, Map<string, Lem.Ledger.Host.GitFile>> =
        eff {
            let mutable found: Map<string, Lem.Ledger.Host.GitFile> = Map.empty
            let mutable left = []

            for path in paths |> List.distinct do
                match! Fs.stat (Path.Combine(Array.append [| workspace |] (path.Split '/'))) with
                | Ok entry when entry.Kind = EntryKind.File -> found <- found.Add(path, Lem.Ledger.Host.GitFile.Here)
                | _ -> left <- path :: left

            if not left.IsEmpty then
                // Paths relative to the workspace, as given (ls-tree prints them relative to where it runs).
                let! atHead =
                    gitLines workspace [ "ls-tree"; "-r"; "--name-only"; "HEAD"; "--"; GitLayout.Directory ]

                // Before the first commit HEAD names nothing (ls-tree fails): every ref is another one.
                let notHead = if atHead.IsSome then [ "--not"; "HEAD" ] else []
                let atHead = atHead |> Option.defaultValue [] |> Set.ofList
                let inTree, notInTree = List.rev left |> List.partition atHead.Contains

                for path in inTree do
                    found <- found.Add(path, Lem.Ledger.Host.GitFile.Here)

                for batch in List.chunkBySize LogBatch notInTree do
                    let! touched =
                        gitLines
                            workspace
                            ([ "log"; "--all" ]
                             @ notHead
                             @ [ "--no-renames"; "--relative"; "--format="; "--name-only"; "--" ]
                             @ batch)

                    let touched = touched |> Option.defaultValue [] |> Set.ofList

                    for path in batch do
                        found <-
                            found.Add(
                                path,
                                if touched.Contains path then
                                    Lem.Ledger.Host.GitFile.Elsewhere
                                else
                                    Lem.Ledger.Host.GitFile.Missing
                            )

            return found
        }

    // ---- Anchors over git diffs (T302h) ------------------------------------------------------------

    /// The workspace's key in the git-anchors stream (`GitAnchored.Workspace`): `sha256:` and the SHA-256 of its
    /// absolute path.
    let workspaceKey (workspace: string) : string =
        "sha256:" + Sha256.ofText (resolve workspace ".")

    /// Whether `ancestor` is `commit` or one of its ancestors (`git merge-base --is-ancestor`); false when git
    /// cannot tell (an unknown commit).
    let isAncestor<'R when 'R :> IShell and 'R :> IScope>
        (workspace: string)
        (ancestor: string)
        (commit: string)
        : Eff<'R, bool> =
        Shell.run (
            Command.exec "git" [ "merge-base"; "--is-ancestor"; ancestor; commit ]
            |> Command.inDir workspace
        )
        |> Eff.map (fun result ->
            match result with
            | Ok output -> output.ExitCode = 0
            | Error _ -> false)

    /// Which of `paths` (relative to the workspace) differ between two commits (`git diff --name-only
    /// --no-renames --relative`, in batches): a renamed file is a deletion and an addition (G3). `None` when git
    /// cannot compare them (a commit no longer in the repository).
    let changed<'R when 'R :> IShell and 'R :> IScope>
        (workspace: string)
        (from: string)
        (head: string)
        (paths: string list)
        : Eff<'R, string list option> =
        eff {
            let mutable found = Some []

            for batch in List.chunkBySize LogBatch paths do
                match found with
                | None -> ()
                | Some known ->
                    let! lines =
                        gitLines
                            workspace
                            ([ "diff"; "--name-only"; "--no-renames"; "--relative"; from; head; "--" ]
                             @ batch)

                    found <- lines |> Option.map (fun lines -> known @ lines)

            return found |> Option.map List.distinct
        }

    /// A file's text at a commit (`git show <commit>:./<path>`, the blob as committed); `None` when it is absent
    /// there or git cannot read it.
    let show<'R when 'R :> IShell and 'R :> IScope>
        (workspace: string)
        (commit: string)
        (path: string)
        : Eff<'R, string option> =
        Shell.run (Command.exec "git" [ "show"; commit + ":./" + path ] |> Command.inDir workspace)
        |> Eff.map (fun result ->
            match result with
            | Ok output when output.ExitCode = 0 -> Some(Output.stdoutText output)
            | _ -> None)

    /// A file's text in the workspace's working tree; `None` when it is absent (not found, or a directory or
    /// under a file now). Any other failure (access denied, a file locked) is a defect, raised: a deleted file
    /// loses its spans, an unreadable one must not.
    let readWorking<'R when 'R :> IFsRead and 'R :> IScope>
        (workspace: string)
        (path: string)
        : Eff<'R, string option> =
        Fs.readText (Path.Combine(Array.append [| workspace |] (path.Split '/')))
        |> Eff.map (fun result ->
            match result with
            | Ok text -> Some text
            | Error(FsError.NotFound _)
            | Error(FsError.NotADirectory _)
            | Error(FsError.IsADirectory _) -> None
            | Error e -> raise (IO.IOException("cannot read " + path + ": " + string e)))

    /// The workspace's git for following code spans over commit transitions (`GitAnchors`, T302h), each call
    /// run in `env` with the caller's cancellation: HEAD (`head`), `isAncestor`, `changed`, `show`, the working
    /// tree (`readWorking`) and `addedIn`.
    let gitTree<'R when 'R :> IShell and 'R :> IFsRead and 'R :> IScopeWith<'R>>
        (env: 'R)
        (workspace: string)
        : Lem.Ledger.Host.GitTree =
        let run (effect: Eff<'R, 'T>) (cancellation: Threading.CancellationToken) =
            Eff.run
                (env.WithScope
                    { env.Scope with
                        Cancellation = cancellation
                    })
                effect

        {
            Head =
                run (
                    head workspace
                    |> Eff.map (fun commit -> if isObjectId commit then Some commit else None)
                )
            IsAncestor = fun ancestor commit -> run (isAncestor workspace ancestor commit)
            Changed = fun from head paths -> run (changed workspace from head paths)
            Show = fun commit path -> run (show workspace commit path)
            Read = fun path -> run (readWorking workspace path)
            AddedIn = fun decision hash -> run (addedIn workspace decision hash)
        }
