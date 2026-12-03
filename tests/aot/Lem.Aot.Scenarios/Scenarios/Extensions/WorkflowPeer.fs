/// An F# extension that runs as its own process and gives workflows a node kind (T115c): what a
/// third-party F# package does, served with the SDK's `ExtensionProcess.run`. The `workflow-peer` command
/// of this binary; tests/Lem.Host.Tests names it in host config as a package (`runtime: process`).
module Lem.Aot.Scenarios.Extensions.WorkflowPeer

open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk
open Lem.Sdk.Process

/// The extension's id.
[<Literal>]
let Id = "tests.fsharp-nodes"

let private schema (text: string) : Json option = Json.parse text |> Result.toOption

/// `reverse`: reverses a text; its value is `{reversed, length}`.
let reverse: WorkflowNodeKind =
    {
        Description = "Reverses a text (an F# process extension)"
        Settings =
            schema
                """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"],"additionalProperties":false}"""
        Output =
            schema
                """{"type":"object","properties":{"reversed":{"type":"string"},"length":{"type":"integer"}},"required":["reversed","length"]}"""
        Run =
            fun call ->
                match Json.tryField "text" call.Settings with
                | Some(Json.String text) ->
                    let reversed = System.String(Array.rev (text.ToCharArray()))

                    Eff.ret (Ok(Json.Object [ "reversed", Json.String reversed; "length", Json.int text.Length ]))
                | _ -> Eff.ret (Error "text: a string")
    }

let manifest: Manifest =
    { Manifest.create Id "1.0.0" Runtimes.Process with
        Description = Some "A workflow node kind from an F# process extension (tests)."
        Contributions = [ Declare.contribution WorkflowNodes.contributionType "reverse" ]
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate =
            Eff.ret (Activation.create [ Contribution.create WorkflowNodes.contributionType "reverse" reverse ] [])
    }

/// The `workflow-peer` command: serves the extension on standard input and output until the host
/// closes it.
let serve () : int =
    ExtensionProcess.run "Lem.Aot.Scenarios" manifest.Version [ extension ]
