namespace Lem.Host

open System
open System.Security.Cryptography
open System.Text
open Lem.Contracts
open Lem.Effects
open Lem.Ledger
open Lem.Ledger.Host

/// The portable id of the host's repository in the decision ledger (spec §12.3, T302a): `.lem/repo.json`
/// (`{"id": "r-<16 hex>"}`) in the workspace, committed with the repository, so that every clone's
/// decisions name the same repository and no local path goes into an event. The first promotion (or
/// `lem ledger init`) writes it, deriving the id from the repository's root commit and the workspace's path
/// from its top level when there is one (so clones that write it apart agree, and workspaces nested in one
/// repository differ), else from random bytes; from then on the file wins, also in shallow
/// clones. Decisions promoted before it carry the workspace's absolute path (`HostRepo.id`), an alias that
/// matches at read time. Grants and environment consent keep `HostRepo.id`: they never leave the host.
/// Files and git go through the host's capabilities (`IFs`, `IShell`, `IIds`).
[<RequireQualifiedAccess>]
module LedgerRepoFile =
    /// The file's JSON: its one member, the id.
    let private codec: Codec<string> =
        Codec.record {
            let! id = Codec.field "id" id Codec.string
            return id
        }

    /// The id a file's text holds, or why it does not read.
    let parse (path: string) (text: string) : Result<string, string> =
        let decoded =
            match Json.parse text with
            | Error e -> Error(string e)
            | Ok json -> codec.Decode json |> Result.mapError Issue.render

        match decoded with
        | Error e -> Error $"{path}: {e}"
        | Ok id when LedgerRepo.isPortable id -> Ok id
        | Ok id -> Error $"{path}: the id is {id}, not r- and 16 lowercase hex digits"

    /// The file's text for an id.
    let render (id: string) : string =
        Json.serializeIndented (codec.Encode id) + "\n"

    /// The id derived from a root commit's id and where the workspace is in the repository (`prefix`: its
    /// path from the top level, `/`-separated, without a final `/`; empty at the top level): `r-` and the
    /// first 16 hex digits of the SHA-256 of the commit (at the top level) or of `<commit>:<prefix>`. Every
    /// clone derives the same; workspaces in one repository (or nested in another's tree) derive different ones.
    let ofRoot (commit: string) (prefix: string) : string =
        let commit = commit.Trim().ToLowerInvariant()
        let prefix = prefix.Trim().Trim('/')
        let text = if prefix = "" then commit else commit + ":" + prefix
        let digest = SHA256.HashData(Encoding.UTF8.GetBytes text)
        LedgerRepo.Prefix + Convert.ToHexStringLower(digest).Substring(0, 16)

    /// The id of a repository's top level derived from its root commit (`ofRoot` with no prefix).
    let ofRootCommit (commit: string) : string = ofRoot commit ""

    /// An id from random bytes, for a workspace with no root commit to derive from.
    let ofRandom (bytes: byte array) : string =
        LedgerRepo.Prefix + Convert.ToHexStringLower(bytes).Substring(0, 16)

    /// The id `.lem/repo.json` holds: `None` when there is no file.
    let read<'R when 'R :> IFsRead and 'R :> IScope> (workspace: string) : Eff<'R, Result<string option, string>> =
        let path = HostPaths.projectRepo workspace

        eff {
            match! Fs.readText path with
            | Error(FsError.NotFound _) -> return Ok None
            | Error e -> return Error $"{path}: {e}"
            | Ok text -> return parse path text |> Result.map Some
        }

    /// The ids the workspace's repository goes by: the file's id (none without the file) and the
    /// workspace's absolute path, which decisions promoted before T302a carry.
    let known<'R when 'R :> IFsRead and 'R :> IScope> (workspace: string) : Eff<'R, Result<LedgerRepo, string>> =
        read workspace
        |> EffResult.map (fun id ->
            {
                Id = id
                Aliases = [ HostRepo.id workspace ]
            })

    /// The repository's root commit and the workspace's path from its top level (`git rev-parse
    /// --show-prefix`, empty at the top level), when the workspace is in a full (not shallow) git repository
    /// with commits. The roots are those HEAD reaches, never other refs (notes, orphan branches, remotes and local
    /// branches differ between clones); of several (unrelated histories merged), the least id (ordinal). A known
    /// limit: a clone that writes the file on a branch before such a merge derives another id than one after it,
    /// until the file is committed.
    /// `None` otherwise: no git, no repository, no commit, or a shallow clone (its oldest commits are not
    /// its roots).
    let rootCommit<'R when 'R :> IShell and 'R :> IScope> (workspace: string) : Eff<'R, (string * string) option> =
        let git (args: string list) =
            Shell.run (Command.exec "git" args |> Command.inDir workspace)
            |> Eff.map (fun result ->
                match result with
                | Ok output when output.ExitCode = 0 -> Some((Output.stdoutText output).Trim())
                | _ -> None)

        eff {
            match! git [ "rev-parse"; "--is-shallow-repository" ] with
            | Some "false" ->
                let! prefix = git [ "rev-parse"; "--show-prefix" ]
                let! roots = git [ "rev-list"; "--max-parents=0"; "HEAD" ]

                let root =
                    roots
                    |> Option.bind (fun text ->
                        text.Split('\n', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
                        |> Array.tryHead)

                return
                    match root, prefix with
                    | Some root, Some prefix -> Some(root, prefix)
                    | _ -> None
            | _ -> return None
        }

    /// The repository's portable id, writing `.lem/repo.json` first when there is none: derived from the
    /// root commit and the workspace's place in the repository (`ofRoot`), else random (no git, no commit, a
    /// shallow clone). The file is written under a temporary name and moved into
    /// place, so a file another writer made first wins. Gives the id and whether this call wrote it.
    let ensure<'R when 'R :> IFs and 'R :> IShell and 'R :> IIds and 'R :> IScope>
        (workspace: string)
        : Eff<'R, Result<string * bool, string>> =
        let path = HostPaths.projectRepo workspace

        let dir =
            IO.Path.GetDirectoryName path |> Option.ofObj |> Option.defaultValue workspace

        eff {
            match! read workspace with
            | Error e -> return Error e
            | Ok(Some id) -> return Ok(id, false)
            | Ok None ->
                let! root = rootCommit workspace
                let! random = Ids.randomBytes 8

                let id =
                    root
                    |> Option.map (fun (commit, prefix) -> ofRoot commit prefix)
                    |> Option.defaultValue (ofRandom random)

                let temporary = path + "." + Convert.ToHexStringLower random + ".tmp"

                match! Fs.createDirectory dir with
                | Error e -> return Error $"{dir}: {e}"
                | Ok() ->
                    match! Fs.writeText temporary (render id) with
                    | Error e -> return Error $"{temporary}: {e}"
                    | Ok() ->
                        match! Fs.move temporary path with
                        | Ok() -> return Ok(id, true)
                        | Error moved ->
                            let! _ = Fs.delete temporary

                            match! read workspace with
                            | Ok(Some first) -> return Ok(first, false)
                            | Ok None -> return Error $"{path}: {moved}"
                            | Error e -> return Error e
        }

    /// The host's repository for `ledger/promote` (`LedgerRepoSource`): its ids as the file says now, and
    /// its id, written on the first promotion. The ledger learns the aliases of the id whenever either
    /// reads it (`LedgerService.alias`); a file that does not read leaves only the aliases, traced.
    let source<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (ledger: LedgerService<'R>)
        (workspace: string)
        : LedgerRepoSource<HostEnv> =
        {
            Known =
                eff {
                    match! known workspace with
                    | Ok repo ->
                        LedgerService.alias ledger repo
                        return repo
                    | Error reason ->
                        do! Trace.warning "ledger.repo.unreadable" [ Attr.text "reason" reason ]

                        return
                            {
                                Id = None
                                Aliases = [ HostRepo.id workspace ]
                            }
                }
            Ensure =
                ensure workspace
                |> EffResult.map (fun (id, _) ->
                    LedgerService.alias
                        ledger
                        {
                            Id = Some id
                            Aliases = [ HostRepo.id workspace ]
                        }

                    id)
        }
