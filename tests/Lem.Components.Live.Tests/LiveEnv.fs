/// Installer environments of real interpreters, as a composition root builds them.
module Lem.Components.Live.Tests.LiveEnv

open System
open System.IO
open Lem.Components.Fakes
open Lem.Components.Live
open Lem.Components.Tests.Support
open Lem.Effects
open Lem.Effects.Live

/// A new, empty temporary directory.
let tempDirectory () =
    let dir =
        Path.Combine(Path.GetTempPath(), "components-tests-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory dir |> ignore
    dir

/// Deletes a temporary directory, ignoring failures (e.g. a file still open on Windows).
let removeDirectory (dir: string) =
    try
        for file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories) do
            File.SetAttributes(file, FileAttributes.Normal)

        Directory.Delete(dir, true)
    with _ ->
        ()

/// Real filesystem, install files and clock; a fake fetch and a shell that runs probes by printing
/// the program's file (unless `shell` is given).
let create (fetch: FakeFetch) (shell: Shell option) : InstallerEnv =
    {
        Clock = SystemClock.clock
        Trace = Trace.none
        FsRead = LocalFs.read
        Fs = LocalFs.write
        Shell =
            shell
            |> Option.defaultWith (fun () -> (installShell LocalFs.read LocalFs.write).Shell)
        Fetch = fetch.Fetch
        InstallFiles = LocalInstallFiles.files
        Scope = Scope.root
    }
