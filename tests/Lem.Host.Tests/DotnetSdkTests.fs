/// The pinned .NET SDK of F# workflows (T407b): the component plans the system's SDK first and .NET's
/// archive for every target from its release index (checked on a copy of the real index, trimmed to the
/// pinned SDK), and a host whose system has no such SDK says how to allow its install instead of
/// asking anyone.
module Lem.Host.Tests.DotnetSdkTests

open System
open System.IO
open Expecto
open Lem
open Lem.Contracts
open Lem.Components
open Lem.Host
open Lem.Host.Tests.Support
open Lem.Sdk
open Lem.Ext.WorkflowFSharp

/// .NET's release index for 11.0 (release-metadata/11.0/releases.json), only the pinned SDK's files.
/// Found from the repository's root: CI's deterministic builds map source paths (`/_/`).
let private index () =
    File.ReadAllText(Lem.Kernel.Tests.Repo.path [ "tests"; "Lem.Host.Tests"; "fixtures"; "dotnet-11.0-releases.json" ])

[<Tests>]
let tests =
    testList
        "The .NET SDK of F# workflows"
        [
            test "every target plans the system's SDK first, then .NET's archive for it from the release index" {
                let lockfile =
                    match
                        Planner.plan
                            PlanSettings.defaults
                            [ WorkflowFSharp.sdkComponent ]
                            [
                                {
                                    Ref = WorkflowFSharp.sdkRef
                                    By = "test"
                                }
                            ]
                            TargetTriple.all
                    with
                    | Ok lockfile -> lockfile
                    | Error e -> failtest $"{e}"

                let locked = List.exactlyOne lockfile.Components
                Expect.equal (string locked.Version) WorkflowFSharp.SdkVersion "the pinned version"

                for target, method in locked.Install do
                    match method with
                    | System system -> Expect.equal system.Constraint WorkflowFSharp.SdkRange $"{target}: the system's"
                    | other -> failtest $"{target}: {other}"

                let fallbacks = locked.Fallback |> Option.defaultValue []
                Expect.equal (fallbacks |> List.map fst) TargetTriple.all "a fallback for every target"

                for target, method in fallbacks do
                    match method with
                    | ReleaseIndex spec ->
                        Expect.equal
                            spec.Index
                            "https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json"
                            "the channel's index"

                        match ReleaseIndex.select spec (index ()) with
                        | Ok archive ->
                            let rid = TargetTriple.toRid target

                            let suffix = if target.Os = Os.Windows then ".zip" else ".tar.gz"

                            Expect.equal
                                archive.Url
                                $"https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-{rid}{suffix}"
                                $"{target}: its archive"

                            Expect.equal (Digest.algorithm archive.Digest) DigestAlgorithm.Sha512 "the index's SHA-512"
                        | Error e -> failtest $"{target}: {e}"
                    | other -> failtest $"{target}: {other}"
            }
        ]
