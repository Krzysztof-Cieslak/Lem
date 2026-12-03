/// Workflow extension points (`workflow-node`, `workflow-format`, T304c) from a TypeScript extension on
/// the `bun` runtime, called through the F# SDK's contribution types as the host's workflows call them:
/// the node kind's schemas and its run, the format's file extensions and its compile. Without the pinned
/// Bun (offline) the test is skipped locally and fails in CI.
module Lem.Extensions.Tests.WorkflowExtensions

open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Extensions
open Lem.Sdk
open Lem.Kernel.Tests
open Lem.Aot.Scenarios.Extensions.SampleHost

let private manifest: Manifest =
    { Manifest.create "tests.workflows" "1.0.0" "bun" with
        Contributions =
            [
                Declare.contribution WorkflowNodes.contributionType "shout"
                Declare.contribution WorkflowFormats.contributionType "lines"
            ]
    }

[<Tests>]
let tests =
    testList
        "workflow extensions"
        [
            testTask "a TypeScript extension's node kind and format, through the F# contribution types" {
                let! loaded =
                    BunRuntime.loadPackage
                        manifest
                        (Repo.path [ "packages"; "sdk"; "test"; "fixtures"; "workflow-extension.ts" ])

                try
                    let run (effect: Eff<IExtensionEnv, 'T>) (c: Contributed<'U>) =
                        within (Eff.run loaded.Env (ExtensionEnv.within c.Env effect))

                    // Formats compile with the host's files and shell.
                    let compile (effect: Eff<IFormatEnv, 'T>) (c: Contributed<'U>) =
                        let formatEnv: FormatEnv =
                            {
                                Extension = c.Env
                                FsRead = Lem.Effects.Live.LocalFs.read
                                Fs = Lem.Effects.Live.LocalFs.write
                                Shell = (loaded.Env :> IShell).Shell
                                Require =
                                    fun _ _ ->
                                        System.Threading.Tasks.Task.FromResult(Error "no components in this test")
                            }

                        within (Eff.run loaded.Env (FormatEnv.within formatEnv effect))

                    match ExtensionHost.contributions WorkflowNodes.contributionType loaded.Host with
                    | [ shout ] ->
                        Expect.equal shout.Id "shout" "the node kind"
                        Expect.equal shout.Value.Description "Upper-cases a text" "its description"

                        Expect.equal
                            (shout.Value.Settings |> Option.bind (Json.tryField "required"))
                            (Some(Json.Array [ Json.String "text" ]))
                            "its settings' schema"

                        Expect.isSome shout.Value.Output "its output's schema"

                        let call settings : WorkflowNodeCall =
                            {
                                Run = "r1"
                                Node = "loud"
                                Workspace = "/w"
                                Settings = settings
                            }

                        let! value =
                            run (shout.Value.Run(call (Json.Object [ "text", Json.String "hi" ]))) shout

                        Expect.equal value (Ok(Json.Object [ "loud", Json.String "HI" ])) "its value"
                        let! failed = run (shout.Value.Run(call (Json.Object []))) shout
                        Expect.equal failed (Error "text: a string") "its failure"
                    | other -> failtest $"node kinds: {other}"

                    match ExtensionHost.contributions WorkflowFormats.contributionType loaded.Host with
                    | [ lines ] ->
                        Expect.equal lines.Value.Extensions [ ".lines" ] "the file extension"

                        let! compiled =
                            compile
                                (lines.Value.Compile
                                    {
                                        Path = "/w/build.lines"
                                        Text = "make\nmake test\n"
                                    })
                                lines

                        match compiled with
                        | Ok ir ->
                            Expect.equal (Json.tryField "name" ir) (Some(Json.String "build")) "the workflow's name"

                            Expect.equal
                                (Json.tryField "nodes" ir |> Option.bind (Json.tryField "step1"))
                                (Some(Json.Object [ "run", Json.String "make test"; "needs", Json.String "step0" ]))
                                "its nodes"
                        | Error problems -> failtest $"{problems}"

                        let! empty = compile (lines.Value.Compile { Path = "/w/x.lines"; Text = "" }) lines
                        Expect.equal empty (Error [ "/w/x.lines: no commands" ]) "its problems"
                    | other -> failtest $"formats: {other}"
                finally
                    loaded.Dispose().Wait()
            }
        ]
