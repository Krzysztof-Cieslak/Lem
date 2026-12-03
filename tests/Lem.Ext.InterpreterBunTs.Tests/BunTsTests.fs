/// The bun-ts interpreter's data: the provider conformance suite, the package's manifest and
/// activation, and the declarations and prompt of the core bridge (golden files).
module Lem.Ext.InterpreterBunTs.Tests.BunTsTests

open System
open System.IO
open Expecto
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Ext.InterpreterBunTs
open Lem.Interpreters
open Lem.Interpreters.Tests
open Lem.Interpreters.Tests.Support
open Lem.Sdk

/// Golden files in `golden/` next to these tests; `UPDATE_GOLDEN=1` rewrites them.
module Golden =
    let expect (name: string) (actual: string) =
        Lem.Kernel.Tests.Repo.expectGenerated [ "tests"; "Lem.Ext.InterpreterBunTs.Tests"; "golden"; name ] actual

/// The core bridge a session gets (T127 adds the session's own bindings and its `TurnResult`).
let coreBridge (settings: CoreSettings) : Bridge<Env> =
    Bridge.create (Finishing.create turnCodec [ summaryEnsure ] (fun _ -> Eff.unit))
    |> Bridge.add CoreBindings.groups (CoreBindings.all settings)

let coreSurface = Bridge.surface (coreBridge (CoreSettings.defaults workspace os))

[<Tests>]
let tests =
    testList
        "bun-ts"
        [
            InterpreterConformance.tests "conformance" BunTs.provider

            testCase "the package's data is valid"
            <| fun () -> Expect.isEmpty (BunTs.check () |> List.map string) "issues"

            testCase "its id comes from the product name, and it runs on lem.runtime.bun's runtime"
            <| fun () ->
                Expect.equal BunTs.id (Product.extensionId "interpreter.bun-ts") "id"
                Expect.equal BunTs.provider.Launch.Runtime Lem.Ext.RuntimeBun.RuntimeBun.ComponentId "runtime"

                for required in BunTs.provider.Requires do
                    match VersionRange.parse required.Version with
                    | Ok range ->
                        Expect.isTrue
                            (VersionRange.satisfies range Lem.Ext.RuntimeBun.RuntimeBun.bunComponent.Version)
                            "the pinned Bun satisfies it"
                    | Error e -> failtest e

            testTask "activation provides exactly what the manifest declares" {
                let! (activation: Activation) =
                    Eff.run
                        (BasicExtensionEnv.forManifest Lem.Effects.Live.SystemClock.clock BunTs.manifest)
                        BunTs.extension.Activate

                let provided = activation.Contributions |> List.map (fun c -> c.Type, c.Id)

                let declared = BunTs.manifest.Contributions |> List.map (fun c -> c.Type, c.Id)

                Expect.equal provided declared "contributions"

                match
                    activation.Contributions
                    |> List.tryPick (Contribution.tryValue InterpreterProviders.contributionType)
                with
                | Some provider -> Expect.equal provider.Id BunTs.InterpreterId "the interpreter"
                | None -> failtest "no interpreter"
            }

            testCase "the core bridge's declarations"
            <| fun () -> Golden.expect $"{Product.kernelGlobal}.d.ts" (BunTs.declarations coreSurface)

            // prompt.md is the concise pack as it was before T146a: it must not change with this style.
            testCase "the prompt for the core bridge, in each style"
            <| fun () ->
                for style in PromptStyle.all do
                    let name =
                        match style with
                        | PromptStyle.Concise -> "prompt.md"
                        | PromptStyle.KernelFirst -> $"prompt-{style}.md"

                    Golden.expect name (PromptPack.render (BunTs.promptPack style) (BunTs.bindings coreSurface))

            testCase "the bridge's calls the prompt names are bindings of the core bridge or a session's jobs"
            <| fun () ->
                let paths =
                    "finish" :: (coreSurface.Bindings |> List.map (fun b -> b.Path)) |> Set.ofList

                let called =
                    System.Text.RegularExpressions.Regex(
                        System.Text.RegularExpressions.Regex.Escape(Product.kernelGlobal + ".")
                        + "([a-z][A-Za-z]*(?:\\.[a-z][A-Za-z]*)?)\\("
                    )

                for style in PromptStyle.all do
                    let pack = BunTs.promptPack style

                    let texts =
                        pack.Instructions :: (pack.Examples |> List.map (fun example -> example.Code))

                    for text in texts do
                        for m in called.Matches text do
                            let path = m.Groups[1].Value

                            Expect.isTrue
                                (paths.Contains path
                                 || path.StartsWith("jobs.", StringComparison.Ordinal)
                                 || path = "cd"
                                 || path = "cwd")
                                $"{style}: {path} is a binding"

            testCase "kernel-first reads, searches and edits through the bridge, never through the shell"
            <| fun () ->
                let pack = BunTs.promptPack PromptStyle.KernelFirst
                let g = Product.kernelGlobal

                let code =
                    pack.Examples |> List.map (fun example -> example.Code) |> String.concat "\n"

                for call in [ ".repo.grep("; ".fs.read("; ".fs.editRange(" ] do
                    Expect.stringContains code (g + call) $"an example calls {call}"

                for shell in [ "git grep"; "sed -n"; "cat "; "head "; "tail "; "| " ] do
                    Expect.isFalse (code.Contains shell) $"no example runs {shell}"

                Expect.notEqual
                    (BunTs.promptPack PromptStyle.KernelFirst)
                    (BunTs.promptPack PromptStyle.Concise)
                    "a pack of its own"

            testCase "the binding file is <global>.d.ts, the text the prompt shows"
            <| fun () ->
                let files = BunTs.bindings coreSurface
                Expect.equal (files.Files |> List.map (fun f -> f.Name)) [ Product.kernelGlobal + ".d.ts" ] "one file"
                Expect.stringEnds files.Files[0].Content files.Declarations "the same text"
                Expect.isFalse (files.Declarations.Contains "Do not edit") "without the header"

            testCase "nothing in the prompt names the product but the global"
            <| fun () ->
                for style in PromptStyle.all do
                    let pack = BunTs.promptPack style
                    let prompt = PromptPack.render pack (BunTs.bindings coreSurface)

                    for example in pack.Examples do
                        Expect.stringContains example.Code (Product.kernelGlobal + ".") example.Title

                    Expect.stringContains prompt "// intent:" "intent lines"
        ]
