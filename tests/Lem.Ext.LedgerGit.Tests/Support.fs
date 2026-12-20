/// Git stores in temporary workspaces, on the local filesystem and shell.
module Lem.Ext.LedgerGit.Tests.Support

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Effects
open Lem.Effects.Live
open Lem.Sdk
open Lem.Ext.LedgerGit

/// A portable repository id.
let repoId = "r-0123456789abcdef"

/// Every temporary workspace of this run, removed when the process exits.
let private scratch =
    let dir =
        Path.Combine(Path.GetTempPath(), "ledger-git-tests-" + string Environment.ProcessId)

    AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
        try
            Directory.Delete(dir, true)
        with _ ->
            ())

    dir

/// A new empty workspace directory.
let workspace () : string =
    let dir = Path.Combine(scratch, Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    dir

/// A workspace that opted in: its `.lem/ledger` directory exists.
let optedIn () : string =
    let dir = workspace ()
    Directory.CreateDirectory(LedgerGit.directoryIn dir) |> ignore
    dir

/// The provider's environment over a workspace, as the host builds it.
let env (dir: string) : LedgerStoreEnv =
    {
        Extension = BasicExtensionEnv.forManifest SystemClock.clock LedgerGit.manifest
        FsRead = LocalFs.read
        Fs = LocalFs.write
        Shell = LocalShell.create (LocalShell.defaultShell ()) dir
    }

let wait (task: Task<'T>) : 'T =
    if not (task.Wait(TimeSpan.FromSeconds 30.0)) then
        failtest "no answer in 30 s"

    task.GetAwaiter().GetResult()

/// Opens the provider at a workspace.
let openAt (dir: string) (repo: string) : Result<LedgerStore option, string> =
    let site: LedgerStoreSite = { Workspace = dir; Repo = repo }
    wait (Eff.run (env dir) (LedgerStoreEnv.within (env dir) (LedgerGit.provider.Open site)))

/// The store of a workspace that opted in.
let storeAt (dir: string) : LedgerStore =
    match openAt dir repoId with
    | Ok(Some store) -> store
    | other -> failtest ("expected a store, got " + string other)

/// A new store in a new workspace.
let make () : LedgerStore = storeAt (optedIn ())

let none = CancellationToken.None
