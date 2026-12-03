/// Safe-output appliers (`safe-output-applier`, T405): one conformance suite (validate, preview, apply
/// idempotent by key, results that fit the kinds) run on a TypeScript in-memory forge on the `bun` runtime and
/// on the bundled `lem.outputs.github` over a fake `gh` (the scenarios binary's `fake-gh`) and a local bare
/// repository as the remote. Without the pinned Bun (offline) the forge's tests are skipped locally and fail
/// in CI.
module Lem.Extensions.Tests.SafeOutputs

open System
open System.IO
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Extensions
open Lem.Sdk
open Lem.Kernel.Tests
open Lem.Aot.Scenarios.Extensions.SampleHost
open Lem.Ext.Outputs
open Lem.Ext.OutputsGitHub

/// An applier under test: its operations as tasks, its target and its workspace.
type private Harness =
    {
        Validate: SafeOutputCall -> Task<Result<string list, string>>
        Preview: SafeOutputCall -> Task<Result<string, string>>
        Apply: SafeOutputCall -> Task<Result<Json, string>>
        Target: string
        Workspace: string
        Dispose: unit -> Task
    }

let private harnessOf
    (loaded: Loaded)
    (contributed: Contributed<SafeOutputApplier>)
    (target: string)
    (workspace: string)
    (dispose: unit -> Task)
    : Harness =
    let outputEnv: OutputEnv =
        {
            Extension = contributed.Env
            Shell = (loaded.Env :> IShell).Shell
        }

    let run (effect: Eff<IOutputEnv, 'T>) =
        within (Eff.run loaded.Env (OutputEnv.within outputEnv effect))

    {
        Validate = fun c -> run (contributed.Value.Validate c)
        Preview = fun c -> run (contributed.Value.Preview c)
        Apply = fun c -> run (contributed.Value.Apply c)
        Target = target
        Workspace = workspace
        Dispose = dispose
    }

let private call (h: Harness) (kind: string) (key: string) (intent: string) : SafeOutputCall =
    {
        Kind = kind
        Intent =
            match Json.parse intent with
            | Ok json -> json
            | Error e -> failtest $"{e}"
        Target = h.Target
        Key = key
        Workspace = h.Workspace
    }

let private ok (what: string) (result: Result<'T, string>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtest $"{what}: {e}"

let private fits (kind: SafeOutputKind) (what: string) (value: Json) =
    Expect.isEmpty (JsonSchemaLite.check "result" kind.Result value) $"{what} fits the kind's result: {value}"

/// What every applier does, whatever the system behind it.
let private conformance (name: string) (setup: unit -> Task<Harness option>) : Test =
    let using (f: Harness -> Task<unit>) =
        task {
            match! setup () with
            | None -> ()
            | Some h ->
                try
                    do! f h
                finally
                    h.Dispose().Wait()
        }

    testList
        name
        [
            testTask "validate: a good intent has no problems; a title too long has" {
                do!
                    using (fun h ->
                        task {
                            let! good =
                                h.Validate(call h "create-issue" "k1" """{"title":"A bug","body":"It breaks."}""")

                            Expect.equal (ok "validate" good) [] "no problems"
                            let long = String('x', 300)
                            let! bad = h.Validate(call h "create-issue" "k2" $"""{{"title":"{long}"}}""")
                            Expect.isNonEmpty (ok "validate" bad) "a problem"
                        })
            }

            testTask "preview: what it would do, with its title" {
                do!
                    using (fun h ->
                        task {
                            let! preview = h.Preview(call h "create-issue" "k3" """{"title":"Flaky test"}""")
                            Expect.stringContains (ok "preview" preview) "Flaky test" "its title"
                        })
            }

            testTask "apply: results fit the kinds, and the same key applies once" {
                do!
                    using (fun h ->
                        task {
                            let issue =
                                call
                                    h
                                    "create-issue"
                                    "run-1/outputs/create-issue/1"
                                    """{"title":"A bug","body":"It breaks."}"""

                            let! first = h.Apply issue
                            let first = ok "apply" first
                            fits Outputs.createIssue "an issue" first
                            let! again = h.Apply issue
                            Expect.equal (ok "apply again" again) first "the same key: the same issue"

                            let! other =
                                h.Apply
                                    { issue with
                                        Key = "run-2/outputs/create-issue/1"
                                    }

                            Expect.notEqual (ok "apply another" other) first "another key: another issue"

                            let number = Json.tryField "number" first |> Option.defaultValue Json.Null

                            let comment =
                                call
                                    h
                                    "add-comment"
                                    "run-1/outputs/add-comment/1"
                                    $"""{{"number":{Json.serialize number},"body":"Seen again."}}"""

                            let! commented = h.Apply comment
                            let commented = ok "comment" commented
                            fits Outputs.addComment "a comment" commented
                            let! commentedAgain = h.Apply comment
                            Expect.equal (ok "comment again" commentedAgain) commented "one comment"

                            let pr =
                                call
                                    h
                                    "create-pull-request"
                                    "run-1/outputs/create-pull-request/1"
                                    """{"title":"Fix it","body":"The fix."}"""

                            let! opened = h.Apply pr
                            let opened = ok "pull request" opened
                            fits Outputs.createPullRequest "a pull request" opened
                            let! openedAgain = h.Apply pr
                            Expect.equal (ok "pull request again" openedAgain) opened "one pull request"
                        })
            }
        ]

let private forgeManifest: Manifest =
    { Manifest.create "tests.forge" "1.0.0" "bun" with
        Contributions = [ Declare.contribution SafeOutputAppliers.contributionType "forge" ]
    }

/// The TypeScript in-memory forge on bun.
let private forge () : Task<Harness option> =
    task {
        let! loaded =
            BunRuntime.loadPackage
                forgeManifest
                (Repo.path [ "packages"; "sdk"; "test"; "fixtures"; "safe-output-forge.ts" ])

        match ExtensionHost.contributions SafeOutputAppliers.contributionType loaded.Host with
        | [ applier ] ->
            Expect.equal applier.Value.Targets [ "forge.test/**" ] "its targets"

            return
                Some(harnessOf loaded applier "forge.test/acme/app" (Path.GetTempPath()) (fun () -> loaded.Dispose()))
        | other ->
            let state =
                loaded.Host.State.Entries
                |> Map.toList
                |> List.map (fun (k, e) -> $"{k}: {e.Status}")
                |> String.concat "; "

            return failtest $"appliers: {other}; {state}"
    }

let private gitOut (dir: string) (args: string list) : string =
    let info = Diagnostics.ProcessStartInfo("git", args)
    info.WorkingDirectory <- dir
    info.RedirectStandardOutput <- true
    info.RedirectStandardError <- true

    for name, value in CopyCommands.identity do
        info.Environment[name] <- Option.toObj value

    use p = Diagnostics.Process.Start info |> nonNull
    let out = p.StandardOutput.ReadToEnd()
    let err = p.StandardError.ReadToEnd()
    p.WaitForExit()

    if p.ExitCode <> 0 then
        let words = String.concat " " args
        failtest $"git {words}: {err}"

    out.Trim()

let private git (dir: string) (args: string list) : unit = gitOut dir args |> ignore

/// The fake gh: the scenarios binary's `fake-gh`, with its state in `state`.
let fakeGh (state: string) : OutputsGitHub.Gh =
    let exe, args = peerCommand ()

    {
        Program = exe
        Args = (args |> List.filter (fun a -> a <> "ext-peer")) @ [ "fake-gh" ]
        Env = [ "LEM_FAKE_GH", Some state ]
    }

/// A workspace with a change, its origin `https://github.com/acme/app.git` rewritten to a local bare
/// repository (git's `insteadOf`), and the fake gh's state.
let gitHubPlace (name: string) : string * string * string =
    let root =
        Path.Combine(Path.GetTempPath(), $"lem-outputs-{name}-{Guid.NewGuid():N}")

    let bare = Path.Combine(root, "remote.git")
    let work = Path.Combine(root, "work")
    Directory.CreateDirectory work |> ignore
    git root [ "init"; "-q"; "--bare"; bare ]
    git work [ "init"; "-q" ]
    File.WriteAllText(Path.Combine(work, "README.md"), "app\n")
    git work [ "add"; "-A" ]
    git work [ "commit"; "-q"; "-m"; "first" ]
    git work [ "remote"; "add"; "origin"; "https://github.com/acme/app.git" ]
    let barePath = bare.Replace('\\', '/')
    git work [ "config"; $"url.{barePath}.insteadOf"; "https://github.com/acme/app.git" ]
    git work [ "push"; "-q"; "origin"; "HEAD:refs/heads/main" ]
    // The change a pull request carries, not committed.
    File.WriteAllText(Path.Combine(work, "fix.txt"), "fixed\n")
    root, work, Path.Combine(root, "gh.json")

/// lem.outputs.github over the fake gh.
let private gitHub () : Task<Harness option> =
    task {
        let root, work, state = gitHubPlace "conformance"

        let! loaded =
            bootstrap
                (hostEnv (Lem.Effects.Live.LocalShell.create (Lem.Effects.Live.LocalShell.defaultShell ()) work))
                (Candidate.create Source.Builtin (Package.Native(OutputsGitHub.extensionWith (fakeGh state))))

        match ExtensionHost.contributions SafeOutputAppliers.contributionType loaded.Host with
        | [ applier ] ->
            return
                Some(
                    harnessOf loaded applier "github.com/acme/app" work (fun () ->
                        task {
                            do! loaded.Dispose()

                            try
                                Directory.Delete(root, true)
                            with _ ->
                                ()
                        })
                )
        | other -> return failtest $"appliers: {other}"
    }

[<Tests>]
let tests =
    testList
        "safe outputs"
        [
            conformance "a TypeScript in-memory forge on bun" forge
            conformance "lem.outputs.github over a fake gh" gitHub

            testTask
                "lem.outputs.github: a pull request's branch is pushed with the workspace's changes; markers find issues again" {
                let root, work, state = gitHubPlace "github"

                let! loaded =
                    bootstrap
                        (hostEnv (Lem.Effects.Live.LocalShell.create (Lem.Effects.Live.LocalShell.defaultShell ()) work))
                        (Candidate.create Source.Builtin (Package.Native(OutputsGitHub.extensionWith (fakeGh state))))

                try
                    match ExtensionHost.contributions SafeOutputAppliers.contributionType loaded.Host with
                    | [ applier ] ->
                        let h =
                            harnessOf loaded applier "github.com/acme/app" work (fun () -> Task.CompletedTask)

                        let! opened =
                            h.Apply(
                                call
                                    h
                                    "create-pull-request"
                                    "run-9/outputs/create-pull-request/1"
                                    """{"title":"Fix it","draft":true}"""
                            )

                        let opened = ok "pull request" opened

                        let branch =
                            OutputsGitHub.branchOf (
                                call h "create-pull-request" "run-9/outputs/create-pull-request/1" "{}"
                            )

                        Expect.equal
                            (Json.tryField "branch" opened)
                            (Some(Json.String branch))
                            "the branch from the key"

                        let bare = Path.Combine(root, "remote.git")
                        let files = gitOut bare [ "ls-tree"; "-r"; "--name-only"; branch ]
                        Expect.stringContains files "fix.txt" "the workspace's change was pushed on the branch"

                        Expect.equal
                            (gitOut work [ "status"; "--porcelain" ])
                            "?? fix.txt"
                            "the user's index and branch are as they were"

                        let fake =
                            match Json.parse (File.ReadAllText state) with
                            | Ok json -> json
                            | Error e -> failtest $"{e}"

                        match Json.tryField "pulls" fake with
                        | Some(Json.Array [ pull ]) ->
                            Expect.equal (Json.tryField "draft" pull) (Some(Json.Bool true)) "a draft"

                            match Json.tryField "body" pull with
                            | Some(Json.String body) ->
                                Expect.stringContains
                                    body
                                    (OutputsGitHub.marker "run-9/outputs/create-pull-request/1")
                                    "its marker"
                            | other -> failtest $"body: {other}"
                        | other -> failtest $"pulls: {other}"

                        let! problems = h.Validate(call h "push-branch" "k" """{"branch":"bad..name"}""")
                        Expect.isNonEmpty (ok "validate" problems) "git's branch rules"
                    | other -> failtest $"appliers: {other}"
                finally
                    loaded.Dispose().Wait()

                    try
                        Directory.Delete(root, true)
                    with _ ->
                        ()
            }

            test "targets: globs over host/owner/repo, and git remotes as targets" {
                Expect.isTrue (OutputTargets.matches "github.com/**" "github.com/acme/app") "**"
                Expect.isTrue (OutputTargets.matches "github.com/acme/*" "github.com/acme/app") "*"
                Expect.isFalse (OutputTargets.matches "github.com/acme/*" "github.com/other/app") "another owner"
                Expect.isFalse (OutputTargets.matches "github.com/**" "gitlab.com/acme/app") "another host"

                for url, target in
                    [
                        "git@github.com:acme/app.git", Some "github.com/acme/app"
                        "https://github.com/acme/app", Some "github.com/acme/app"
                        "https://user@GitHub.com/acme/app.git/", Some "github.com/acme/app"
                        "ssh://git@git.example.com:2222/team/tool.git", Some "git.example.com/team/tool"
                        "/srv/git/app.git", None
                        "C:\\repos\\app", None
                        "file:///srv/git/app.git", None
                    ] do
                    Expect.equal (OutputTargets.ofRemote url) target url
            }
        ]
