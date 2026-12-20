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

    /// Writes `.lem/ledger/README.md` (and the directory: the opt-in) unless it exists. Whether it wrote it.
    let ensureReadme<'R when 'R :> IFs and 'R :> IScope> (workspace: string) : Eff<'R, Result<bool, string>> =
        let dir = LedgerStoreProviders.directory workspace
        let path = readmePath workspace

        eff {
            match! Fs.createDirectory dir with
            | Error e -> return Error $"{dir}: {e}"
            | Ok() ->
                match! Fs.readText path with
                | Ok _ -> return Ok false
                | Error(FsError.NotFound _) ->
                    match! Fs.writeText path readme with
                    | Ok() -> return Ok true
                    | Error e -> return Error $"{path}: {e}"
                | Error e -> return Error $"{path}: {e}"
        }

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

    /// The workspace's fingerprint for imports from the git store (T302f, D6): its `git rev-parse HEAD` and a
    /// digest of the store's listing (each entry of `.lem/ledger` and of its decisions' directories: name,
    /// size and time written). A commit, a checkout, a pull or a merge changes it, and so do files that come
    /// or go in the store; an import is needed only then.
    let fingerprint<'R when 'R :> IShell and 'R :> IFsRead and 'R :> IScope> (workspace: string) : Eff<'R, string> =
        eff {
            let! head =
                Shell.run (Command.exec "git" [ "rev-parse"; "HEAD" ] |> Command.inDir workspace)

            let head =
                match head with
                | Ok output when output.ExitCode = 0 -> (Output.stdoutText output).Trim()
                | _ -> "no head"

            let listing = ResizeArray<string>()

            let add (entry: Entry) =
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

            return head + " " + Sha256.ofText (String.concat "\n" listing)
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
