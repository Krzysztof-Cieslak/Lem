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
        ]
