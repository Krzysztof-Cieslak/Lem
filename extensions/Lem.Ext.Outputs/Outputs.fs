/// `lem.outputs` (spec §8.5, T405): the bundled safe-output kinds. Provider-neutral: a workflow that asks for
/// `create-pull-request` runs unchanged against GitHub or another forge, whichever applier serves its
/// target (`lem.outputs.github` for `github.com/**`). Each kind is data: an intent schema (what agents send,
/// checked before it is recorded) and a result schema (what appliers answer). A native extension built
/// only on the public SDK. See README.md and docs/modules/workflows.md (Safe outputs).
module Lem.Ext.Outputs.Outputs

open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.outputs`.
let id = Product.extensionId "outputs"

let private schema (text: string) : Json =
    match Json.parse text with
    | Ok json -> json
    | Error e -> invalidOp $"a bundled schema does not parse: {e}"

/// `create-pull-request`: the workspace's changes on a branch, proposed for merging.
let createPullRequest: SafeOutputKind =
    {
        Description =
            "Propose the workspace's changes as a pull request: they are committed on a branch (named by the intent, or one of lem's), pushed, and the pull request opened."
        Intent =
            schema
                """{"type":"object","properties":{
  "title":{"type":"string"},
  "body":{"type":"string"},
  "branch":{"type":"string"},
  "base":{"type":"string"},
  "draft":{"type":"boolean"}},
  "required":["title"],"additionalProperties":false}"""
        Result =
            schema
                """{"type":"object","properties":{"url":{"type":"string"},"number":{"type":"integer"},"branch":{"type":"string"}},"required":["url","number"]}"""
    }

/// `create-issue`: an issue (a bug found, follow-up work).
let createIssue: SafeOutputKind =
    {
        Description = "Open an issue."
        Intent =
            schema
                """{"type":"object","properties":{
  "title":{"type":"string"},
  "body":{"type":"string"},
  "labels":{"type":"array","items":{"type":"string"}}},
  "required":["title"],"additionalProperties":false}"""
        Result =
            schema
                """{"type":"object","properties":{"url":{"type":"string"},"number":{"type":"integer"}},"required":["url","number"]}"""
    }

/// `add-comment`: a comment on an issue or a pull request, by its number.
let addComment: SafeOutputKind =
    {
        Description = "Comment on an issue or a pull request, by its number."
        Intent =
            schema
                """{"type":"object","properties":{"number":{"type":"integer"},"body":{"type":"string"}},"required":["number","body"],"additionalProperties":false}"""
        Result = schema """{"type":"object","properties":{"url":{"type":"string"}},"required":["url"]}"""
    }

/// `push-branch`: the workspace's changes committed and pushed to a branch (no pull request).
let pushBranch: SafeOutputKind =
    {
        Description = "Commit the workspace's changes on a branch and push it (no pull request)."
        Intent =
            schema
                """{"type":"object","properties":{"branch":{"type":"string"},"message":{"type":"string"}},"required":["branch"],"additionalProperties":false}"""
        Result =
            schema
                """{"type":"object","properties":{"branch":{"type":"string"},"commit":{"type":"string"}},"required":["branch","commit"]}"""
    }

/// The kinds by name.
let kinds: (string * SafeOutputKind) list =
    [
        "create-pull-request", createPullRequest
        "create-issue", createIssue
        "add-comment", addComment
        "push-branch", pushBranch
    ]

let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "Safe-output kinds: create-pull-request, create-issue, add-comment, push-branch."
        Contributions =
            kinds
            |> List.map (fun (name, _) -> Declare.contribution SafeOutputKinds.contributionType name)
    }

let extension: Extension =
    {
        Manifest = manifest
        Activate =
            Eff.ret (
                Activation.create
                    (kinds
                     |> List.map (fun (name, kind) -> Contribution.create SafeOutputKinds.contributionType name kind))
                    []
            )
    }
