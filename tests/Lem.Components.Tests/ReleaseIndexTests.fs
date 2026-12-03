/// Release indexes (spec §6.1 `ReleaseIndex`): selectors, picking an entry, and what the planner
/// writes for release-index and system methods.
module Lem.Components.Tests.ReleaseIndexTests

open Expecto
open Lem.Components
open Lem.Components.Tests.Support
open Lem.Sdk

/// A trimmed .NET release index (release-metadata/<channel>/releases.json): an SDK appears in its
/// release's `sdks` and as the release's `sdk`, with files per runtime identifier.
let private dotnetIndex =
    """
{
  "channel-version": "11.0",
  "releases": [
    {
      "release-version": "11.0.1",
      "sdk": { "version": "11.0.101", "files": [] },
      "sdks": [
        {
          "version": "11.0.101",
          "files": [
            { "name": "dotnet-sdk-linux-x64.tar.gz", "rid": "linux-x64", "url": "https://example.test/11.0.101/dotnet-sdk-linux-x64.tar.gz", "hash": "AA11" },
            { "name": "dotnet-sdk-linux-x64.zip", "rid": "linux-x64", "url": "https://example.test/11.0.101/dotnet-sdk-linux-x64.zip", "hash": "AA12" },
            { "name": "dotnet-sdk-win-x64.zip", "rid": "win-x64", "url": "https://example.test/11.0.101/dotnet-sdk-win-x64.zip", "hash": "AA13" }
          ]
        }
      ]
    },
    {
      "release-version": "11.0.0",
      "sdks": [
        {
          "version": "11.0.100",
          "files": [
            { "name": "dotnet-sdk-linux-x64.tar.gz", "rid": "linux-x64", "url": "https://example.test/11.0.100/dotnet-sdk-linux-x64.tar.gz", "hash": "BB11" }
          ]
        }
      ]
    }
  ]
}
"""

/// A SHA-512 hex digest made of one hex pair repeated, written as .NET writes it (capitals).
let private hex (pair: string) = String.replicate 64 pair

let private index (hashes: (string * string) list) =
    hashes
    |> List.fold (fun (text: string) (short, full) -> text.Replace($"\"{short}\"", $"\"{full}\"")) dotnetIndex

let private spec (select: string) : ReleaseIndexSpec =
    {
        Index = "https://example.test/release-metadata/11.0/releases.json"
        Select = select
        UrlField = "url"
        DigestField = "hash"
        Algorithm = DigestAlgorithm.Sha512
        Format = ArchiveFormat.TarGz
        Strip = 0
        Trust = IndexTrust.VendorIndex
        Digest = None
    }

let private filled =
    index [ "AA11", hex "A1"; "AA12", hex "A2"; "AA13", hex "A3"; "BB11", hex "B1" ]

[<Tests>]
let tests =
    testList
        "Release indexes"
        [
            test "selectors parse into members and filters, and bad ones say why" {
                match
                    ReleaseIndex.parseSelector "releases[*].sdks[version=11.0.101].files[rid=linux-x64][name$=.tar.gz]"
                with
                | Ok [ releases; sdks; files ] ->
                    Expect.equal releases.Filters [ SelectorFilter.All ] "every release"
                    Expect.equal sdks.Filters [ SelectorFilter.Equals("version", "11.0.101") ] "one SDK"

                    Expect.equal
                        files.Filters
                        [
                            SelectorFilter.Equals("rid", "linux-x64")
                            SelectorFilter.EndsWith("name", ".tar.gz")
                        ]
                        "two filters"
                | other -> failtest $"{other}"

                Expect.equal
                    (ReleaseIndex.parseSelector "a[name^=dotnet].b" |> Result.map (List.map string))
                    (Ok [ "a[name^=dotnet]"; "b" ])
                    "starts with"

                for bad, why in
                    [
                        "", "missing"
                        "a..b", "missing"
                        "a[rid=x", "not closed"
                        "a[rid]", "not a filter"
                        "a[=x]", "names no member"
                        "a[*]b", "unexpected"
                    ] do
                    match ReleaseIndex.parseSelector bad with
                    | Error e -> Expect.stringContains e why bad
                    | Ok segments -> failtest $"{bad} parsed: {segments}"
            }

            test "the .NET SDK for a version and runtime is picked from the index, its digest lowercased" {
                match
                    ReleaseIndex.select
                        (spec "releases[*].sdks[version=11.0.101].files[rid=linux-x64][name$=.tar.gz]")
                        filled
                with
                | Ok archive ->
                    Expect.equal archive.Url "https://example.test/11.0.101/dotnet-sdk-linux-x64.tar.gz" "the URL"
                    Expect.equal archive.Digest (Digest.Sha512(hex "a1")) "the index's digest"
                    Expect.equal archive.Format ArchiveFormat.TarGz "the method's format"
                | Error e -> failtest e
            }

            test "no entry, several, a missing member, a bad digest, a pin that differs: each says why" {
                let fails (expected: string) (spec: ReleaseIndexSpec) (text: string) =
                    match ReleaseIndex.select spec text with
                    | Error e -> Expect.stringContains e expected spec.Select
                    | Ok archive -> failtest $"{spec.Select} gave {archive}"

                fails "nothing in the index" (spec "releases[*].sdks[version=9.0.100].files[rid=linux-x64]") filled
                fails "2 entries" (spec "releases[*].sdks[version=11.0.101].files[rid=linux-x64]") filled

                fails
                    "no \"link\" string"
                    { spec "releases[*].sdks[version=11.0.100].files[*]" with
                        UrlField = "link"
                    }
                    filled

                fails "128 lowercase hex digits" (spec "releases[*].sdks[version=11.0.100].files[*]") dotnetIndex
                fails "not JSON" (spec "releases") "{"

                fails
                    "is pinned"
                    { spec "releases[*].sdks[version=11.0.100].files[*]" with
                        Trust = IndexTrust.Pinned
                        Digest = Some(Digest.Sha512(hex "c1"))
                    }
                    filled
            }

            test "a pinned digest the index agrees with is accepted" {
                match
                    ReleaseIndex.select
                        { spec "releases[*].sdks[version=11.0.100].files[*]" with
                            Trust = IndexTrust.Pinned
                            Digest = Some(Digest.Sha512(hex "b1"))
                        }
                        filled
                with
                | Ok archive -> Expect.equal archive.Digest (Digest.Sha512(hex "b1")) "the pin"
                | Error e -> failtest e
            }

            test "the planner expands a release index for each target, and locks a system method's fallback" {
                let linux = target
                let windows = TargetTriple.create Os.Windows Arch.X64 None

                let method select : MethodChoice =
                    {
                        Platforms = []
                        Method =
                            ReleaseIndex
                                { spec select with
                                    Index = "https://example.test/release-metadata/${major}.${minor}/releases.json"
                                }
                    }

                let sdk =
                    Component.create
                        "dotnet-sdk"
                        (semver "11.0.101")
                        [
                            {
                                Platforms = []
                                Method =
                                    System
                                        {
                                            Probe = [ "dotnet"; "--version" ]
                                            Constraint = "11.0.101"
                                        }
                            }
                            method "releases[*].sdks[version=${version}].files[rid=${rid}][name$=.tar.gz]"
                        ]

                let lockfile =
                    match
                        Planner.plan
                            PlanSettings.defaults
                            [ sdk ]
                            [
                                {
                                    Ref =
                                        {
                                            Id = "dotnet-sdk"
                                            Version = "11.0.101"
                                        }
                                    By = "test"
                                }
                            ]
                            [ linux; windows ]
                    with
                    | Ok lockfile -> lockfile
                    | Error e -> failtest $"{e}"

                let locked = List.exactlyOne lockfile.Components

                Expect.isTrue
                    (locked.Install
                     |> List.forall (function
                         | _, System _ -> true
                         | _ -> false))
                    "the system first"

                match locked.Fallback with
                | Some [ (l, ReleaseIndex onLinux); (w, ReleaseIndex onWindows) ] ->
                    Expect.equal (l, w) (linux, windows) "per target, sorted"
                    Expect.equal onLinux.Index "https://example.test/release-metadata/11.0/releases.json" "expanded"

                    Expect.equal
                        onLinux.Select
                        "releases[*].sdks[version=11.0.101].files[rid=linux-x64][name$=.tar.gz]"
                        "for Linux"

                    Expect.stringContains onWindows.Select "[rid=win-x64]" "for Windows"
                | other -> failtest $"{other}"

                match Lockfile.parse (Lockfile.render lockfile) with
                | Ok parsed -> Expect.equal parsed lockfile "the fallbacks round-trip"
                | Error e -> failtest e

                match Lockfile.installs linux [ "dotnet-sdk" ] lockfile with
                | Ok [ spec ] ->
                    Expect.isSome spec.Fallback "the install knows what to do without the system"
                    Expect.notEqual spec.Fallback.Value.Key spec.Key "its own key"
                | other -> failtest $"{other}"

                match
                    Planner.plan
                        PlanSettings.defaults
                        [ Component.create "bad" (semver "1.0.0") [ method "releases[rid=${rid}" ] ]
                        [
                            {
                                Ref = { Id = "bad"; Version = "1" }
                                By = "test"
                            }
                        ]
                        [ linux ]
                with
                | Error [ NoMethod(_, _, _, reason) ] ->
                    Expect.stringContains reason "not closed" "checked when planned"
                | other -> failtest $"{other}"
            }
        ]
