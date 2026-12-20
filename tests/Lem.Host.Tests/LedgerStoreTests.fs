/// Ledger store providers opened by the host (`LedgerStoreProviders`, T302d): the bundled git store in
/// opted-in and other workspaces, a provider's files confined to `.lem/ledger`, and failures named.
module Lem.Host.Tests.LedgerStoreTests

open System
open System.IO
open Expecto
open Lem.Effects
open Lem.Effects.Live
open Lem.Sdk
open Lem.Host

let private repo = "r-0123456789abcdef"

/// A host environment with the local files and shell; what these tests do not use is left unset.
let private hostEnv (workspace: string) : HostEnv =
    {
        Clock = SystemClock.clock
        Ids = Unchecked.defaultof<_>
        Trace = Trace.none
        Variants = Unchecked.defaultof<_>
        FsRead = LocalFs.read
        Fs = LocalFs.write
        Shell = LocalShell.create (LocalShell.defaultShell ()) workspace
        Http = Unchecked.defaultof<_>
        Fetch = Unchecked.defaultof<_>
        InstallFiles = Unchecked.defaultof<_>
        Blobs = Unchecked.defaultof<_>
        Llm = Unchecked.defaultof<_>
        Envs = Unchecked.defaultof<_>
        Scope = Scope.root
    }

let private contributed (id: string) (provider: LedgerStoreProvider) : Contributed<LedgerStoreProvider> =
    {
        Extension = id
        Type = LedgerStores.contributionType.Name
        Id = provider.Id
        Value = provider
        Env = BasicExtensionEnv.ofId SystemClock.clock id
    }

let private git =
    contributed Lem.Ext.LedgerGit.LedgerGit.id Lem.Ext.LedgerGit.LedgerGit.provider

let private workspace () : string =
    let dir =
        Path.Combine(Path.GetTempPath(), "ledger-stores-" + Guid.NewGuid().ToString "N")

    Directory.CreateDirectory dir |> ignore
    dir

let private openAll (dir: string) (providers: Contributed<LedgerStoreProvider> list) =
    let site: LedgerStoreSite = { Workspace = dir; Repo = repo }

    (Eff.run (hostEnv dir) (LedgerStoreProviders.openAll site providers)).GetAwaiter().GetResult()

/// Runs git in a directory and gives what it printed, trimmed.
let private gitAt (directory: string) (args: string list) : string =
    let start = Diagnostics.ProcessStartInfo("git", args)
    start.WorkingDirectory <- directory
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for name, value in
        [
            "GIT_AUTHOR_NAME", "test"
            "GIT_AUTHOR_EMAIL", "test@localhost"
            "GIT_COMMITTER_NAME", "test"
            "GIT_COMMITTER_EMAIL", "test@localhost"
        ] do
        start.Environment[name] <- value

    use proc = Diagnostics.Process.Start start |> nonNull
    let out = proc.StandardOutput.ReadToEnd()
    let err = proc.StandardError.ReadToEnd()
    proc.WaitForExit()

    if proc.ExitCode <> 0 then
        failtest $"""git {String.concat " " args}: {err}"""

    out.Trim()

/// The HEAD the fingerprint reads (\`LedgerGitFiles.head\`); with \`noShell\`, in an environment whose shell
/// throws, so the value can only come from git's files.
let private headOf (noShell: bool) (dir: string) : string =
    let env = hostEnv dir

    let env =
        if noShell then
            { env with
                Shell = Unchecked.defaultof<_>
            }
        else
            env

    (Eff.run env (LedgerGitFiles.head dir)).GetAwaiter().GetResult()

[<Tests>]
let tests =
    testList
        "Ledger store providers"
        [
            test "the git store opens in an opted-in workspace; one that did not opt in is left out" {
                let optedIn = workspace ()
                let other = workspace ()

                try
                    Directory.CreateDirectory(LedgerStoreProviders.directory optedIn) |> ignore

                    match openAll optedIn [ git ] with
                    | [ by, Ok store ] ->
                        Expect.equal by git.By "named by its contribution"
                        Expect.equal store.Id "git" "the git store"
                    | other -> failtest (string (List.map fst other))

                    Expect.isEmpty (openAll other [ git ]) "not opted in"
                finally
                    Directory.Delete(optedIn, true)
                    Directory.Delete(other, true)
            }

            test "a provider's files are confined to .lem/ledger, and what it throws is a named failure" {
                let dir = workspace ()

                try
                    Directory.CreateDirectory(LedgerStoreProviders.directory dir) |> ignore

                    let escaping =
                        contributed
                            "acme.escape"
                            {
                                Id = "escape"
                                Description = "Writes beside the ledger."
                                Open =
                                    fun site ->
                                        eff {
                                            let outside = Path.Combine(site.Workspace, "outside.txt")

                                            let inside =
                                                Path.Combine(
                                                    LedgerStoreProviders.directory site.Workspace,
                                                    "inside.txt"
                                                )

                                            let! outsideWrite = Fs.writeText outside "x"
                                            let! insideWrite = Fs.writeText inside "x"

                                            match outsideWrite, insideWrite with
                                            | Error(AccessDenied _), Ok() -> return Ok None
                                            | o, i -> return Error("outside: " + string o + ", inside: " + string i)
                                        }
                            }

                    let throwing =
                        contributed
                            "acme.throws"
                            {
                                Id = "boom"
                                Description = "Throws."
                                Open = fun _ -> fun _ -> raise (InvalidOperationException "the disk is gone")
                            }

                    match openAll dir [ escaping; throwing; git ] with
                    | [ thrownBy, Error thrown; gitBy, Ok _ ] ->
                        Expect.equal thrownBy "acme.throws/boom" "the provider that threw"
                        Expect.stringContains thrown "acme.throws/boom failed to open a store" "named"
                        Expect.stringContains thrown "the disk is gone" "with its message"
                        Expect.equal gitBy git.By "the git store still opens"
                    | other -> failtest (string (other |> List.map (fun (by, r) -> by, Result.isOk r)))

                    Expect.isFalse (File.Exists(Path.Combine(dir, "outside.txt"))) "nothing written outside"
                finally
                    Directory.Delete(dir, true)
            }

            test "the fingerprint's HEAD is read from git's files, as git rev-parse HEAD gives it" {
                let dir = workspace ()
                let worktree = dir + "-worktree"

                try
                    gitAt dir [ "init"; "-q"; "-b"; "main" ] |> ignore
                    Expect.equal (headOf false dir) "no head" "before the first commit"

                    File.WriteAllText(Path.Combine(dir, "a.txt"), "a\n")
                    gitAt dir [ "add"; "-A" ] |> ignore
                    gitAt dir [ "commit"; "-q"; "-m"; "a" ] |> ignore
                    let first = gitAt dir [ "rev-parse"; "HEAD" ]
                    Expect.equal (headOf true dir) first "a loose branch ref"

                    let sub = Path.Combine(dir, "src", "billing")
                    Directory.CreateDirectory sub |> ignore
                    Expect.equal (headOf true sub) first "a workspace below the repository's root"

                    File.WriteAllText(Path.Combine(dir, "b.txt"), "b\n")
                    gitAt dir [ "add"; "-A" ] |> ignore
                    gitAt dir [ "commit"; "-q"; "-m"; "b" ] |> ignore
                    gitAt dir [ "pack-refs"; "--all" ] |> ignore
                    let second = gitAt dir [ "rev-parse"; "HEAD" ]
                    Expect.isFalse (File.Exists(Path.Combine(dir, ".git", "refs", "heads", "main"))) "packed"
                    Expect.equal (headOf true dir) second "a packed branch ref"

                    gitAt dir [ "checkout"; "-q"; "--detach"; first ] |> ignore
                    Expect.equal (headOf true dir) first "a detached HEAD"
                    gitAt dir [ "checkout"; "-q"; "main" ] |> ignore

                    gitAt dir [ "worktree"; "add"; "-q"; "-b"; "side"; worktree ] |> ignore
                    Expect.equal (headOf true worktree) second "a worktree's branch"
                    File.WriteAllText(Path.Combine(worktree, "c.txt"), "c\n")
                    gitAt worktree [ "add"; "-A" ] |> ignore
                    gitAt worktree [ "commit"; "-q"; "-m"; "c" ] |> ignore
                    let third = gitAt worktree [ "rev-parse"; "HEAD" ]
                    Expect.equal (headOf true worktree) third "a worktree's new commit"
                    Expect.equal (headOf true dir) second "the main checkout's HEAD is its own"

                    let outside = workspace ()

                    try
                        Expect.equal (headOf false outside) "no head" "outside a repository"
                    finally
                        Directory.Delete(outside, true)
                finally
                    if Directory.Exists worktree then
                        Directory.Delete(worktree, true)

                    Directory.Delete(dir, true)
            }
        ]
