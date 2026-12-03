/// `lem.outputs.github` (spec §8.5, T405): the safe-output applier for GitHub (`github.com/**`), through the
/// `gh` command line (its authentication, the user's) and git plumbing: the workspace's changes are
/// committed through an index of their own (the user's index and branch stay as they are) and pushed to
/// a branch. Every apply is idempotent by the intent's key: a pull request by its head branch (named from
/// the key unless the intent names one), an issue or a comment by a marker in its body
/// (`<!-- lem-output: <key> -->`). A native extension built only on the public SDK. See README.md.
module Lem.Ext.OutputsGitHub.OutputsGitHub

open System
open Lem
open Lem.Contracts
open Lem.Effects
open Lem.Sdk

/// The extension's id: `lem.outputs.github`.
let id = Product.extensionId "outputs.github"

[<Literal>]
let Name = "github"

/// How `gh` is run: the program, arguments before the command's, and variables (tests run a fake).
type Gh =
    {
        Program: string
        Args: string list
        Env: (string * string option) list
    }

/// The real `gh`.
let gh: Gh = { Program = "gh"; Args = []; Env = [] }

let private copy (e: Eff<ICopyEnv, 'T>) : Eff<IOutputEnv, 'T> = fun env -> e (env :> ICopyEnv)

let private text (name: string) (json: Json) : string option =
    match Json.tryField name json with
    | Some(Json.String s) -> Some s
    | _ -> None

/// The marker that makes an issue or a comment found again (idempotency by key).
let marker (key: string) = $"<!-- lem-output: {key} -->"

/// `host`, `owner/repo` of a target (`github.com/acme/app`).
let private repoOf (target: string) : Result<string * string, string> =
    match target.Split('/', StringSplitOptions.RemoveEmptyEntries) with
    | [| host; owner; repo |] -> Ok(host, owner + "/" + repo)
    | _ -> Error $"{target} is not host/owner/repo"

/// The branch a pull request or a push uses: the intent's, or one named from the key.
let branchOf (call: SafeOutputCall) : string =
    match text "branch" call.Intent with
    | Some branch when branch.Trim() <> "" -> branch.Trim()
    | _ ->
        let hash =
            Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes call.Key)
            |> Convert.ToHexString

        "lem/output-" + hash.Substring(0, 12).ToLowerInvariant()

let private validBranch (branch: string) =
    branch <> ""
    && not (branch.StartsWith "-")
    && not (branch.Contains "..")
    && not (branch.EndsWith "/")
    && not (branch.EndsWith ".lock")
    && branch
       |> Seq.forall (fun c -> not (Char.IsWhiteSpace c) && not ("~^:?*[\\".Contains c))

/// The provider's rules, without side effects.
let validate (call: SafeOutputCall) : string list =
    let title () =
        match text "title" call.Intent with
        | Some t when t.Trim() = "" -> [ "title: empty" ]
        | Some t when t.Length > 256 -> [ $"title: {t.Length} characters; GitHub takes at most 256" ]
        | _ -> []

    let body (required: bool) =
        match text "body" call.Intent with
        | Some b when b.Length > 60000 ->
            [ $"body: {b.Length} characters; GitHub takes at most 65536 with lem's marker" ]
        | Some b when required && b.Trim() = "" -> [ "body: empty" ]
        | _ -> []

    let target =
        match repoOf call.Target with
        | Ok _ -> []
        | Error e -> [ e ]

    target
    @ match call.Kind with
      | "create-pull-request" ->
          title ()
          @ body false
          @ (if validBranch (branchOf call) then
                 []
             else
                 [ $"branch: {branchOf call} is not a valid branch name" ])
      | "create-issue" -> title () @ body false
      | "add-comment" ->
          body true
          @ (match Json.tryField "number" call.Intent with
             | Some(Json.Number n) when (JsonNumber.tryToInt n |> Option.exists (fun v -> v >= 1)) -> []
             | _ -> [ "number: an issue's or a pull request's number" ])
      | "push-branch" ->
          if validBranch (branchOf call) then
              []
          else
              [ $"branch: {branchOf call} is not a valid branch name" ]
      | other -> [ $"{other}: not a kind this applier handles" ]

/// What applying it would do, in Markdown.
let preview (call: SafeOutputCall) : string =
    let body =
        match text "body" call.Intent with
        | Some b when b.Trim() <> "" -> "\n\n" + b.Trim()
        | _ -> ""

    let title = text "title" call.Intent |> Option.defaultValue ""

    match call.Kind with
    | "create-pull-request" ->
        let into =
            match text "base" call.Intent with
            | Some b -> $" into `{b}`"
            | None -> " into the default branch"

        let draft =
            if Json.tryField "draft" call.Intent = Some(Json.Bool true) then
                " (draft)"
            else
                ""

        $"### Pull request to {call.Target}{draft}\n\n**{title}**: the workspace's changes on `{branchOf call}`{into}.{body}"
    | "create-issue" ->
        let labels =
            match Json.tryField "labels" call.Intent with
            | Some(Json.Array(_ :: _ as items)) ->
                "\n\nLabels: "
                + (items
                   |> List.choose (fun l ->
                       match l with
                       | Json.String s -> Some $"`{s}`"
                       | _ -> None)
                   |> String.concat ", ")
            | _ -> ""

        $"### Issue in {call.Target}\n\n**{title}**{labels}{body}"
    | "add-comment" ->
        let number =
            match Json.tryField "number" call.Intent with
            | Some n -> Json.serialize n
            | None -> "?"

        $"### Comment on #{number} in {call.Target}{body}"
    | "push-branch" -> $"### Push to `{branchOf call}` in {call.Target}\n\nThe workspace's changes, committed."
    | other -> $"### {other} in {call.Target}"

/// Runs `gh` in the workspace: its output, or why it failed.
let private runGh (g: Gh) (call: SafeOutputCall) (args: string list) : Eff<IOutputEnv, Result<string, string>> =
    copy (
        CopyCommands.run call.Workspace g.Env "" g.Program (g.Args @ args)
        |> Eff.map (fun result ->
            match result with
            | Ok(0, out, _) -> Ok(out.Trim())
            | Ok(code, out, err) ->
                let words = String.concat " " (List.truncate 3 args)
                Error $"gh {words} exited {code}: {(err + out).Trim()}"
            | Error e -> Error $"gh could not run: {e}")
    )

let private json (out: string) : Result<Json, string> =
    // `gh api --paginate` prints pages one after another: `[...][...]`.
    let out = out.Trim()

    if out.StartsWith "[" && out.Contains "][" then
        Json.parse (
            "["
            + out.Substring(1, out.Length - 2).Replace("][", ",").Replace("]\n[", ",")
            + "]"
        )
        |> Result.mapError string
    else
        Json.parse out |> Result.mapError string

/// The number at the end of a GitHub URL (`.../pull/12`, `.../issues/7`).
let private numberOf (url: string) : int option =
    match Int32.TryParse(url.TrimEnd('/').Split('/') |> Array.last) with
    | true, n -> Some n
    | _ -> None

/// Commits the workspace's changes (through an index of its own) and pushes them to `branch` of the target:
/// the commit.
let private pushChanges
    (call: SafeOutputCall)
    (repo: string)
    (host: string)
    (branch: string)
    : Eff<IOutputEnv, Result<string, string>> =
    copy (
        eff {
            match! CopyCommands.gitOk call.Workspace [] "" [ "rev-parse"; "--show-toplevel" ] with
            | Error e -> return Error $"the workspace is not a git repository: {e}"
            | Ok top ->
                let name =
                    "output-"
                    + (Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes call.Key)
                       |> Convert.ToHexString
                       |> fun h -> h.Substring(0, 12).ToLowerInvariant())

                let label =
                    text "message" call.Intent
                    |> Option.orElse (text "title" call.Intent)
                    |> Option.defaultValue call.Kind

                match! CopyCommands.snapshot top name label with
                | Error e -> return Error e
                | Ok commit ->
                    // The remote whose URL is the target, else the target's HTTPS URL.
                    let! remotes = CopyCommands.gitOk top [] "" [ "remote"; "-v" ]

                    let remote =
                        match remotes with
                        | Ok lines ->
                            lines.Split('\n')
                            |> Array.tryPick (fun line ->
                                match line.Split([| '\t'; ' ' |], StringSplitOptions.RemoveEmptyEntries) with
                                | [| remoteName; url; _ |] when OutputTargets.ofRemote url = Some(host + "/" + repo) ->
                                    Some remoteName
                                | _ -> None)
                        | Error _ -> None
                        |> Option.defaultValue $"https://{host}/{repo}.git"

                    match! CopyCommands.gitOk top [] "" [ "push"; remote; $"{commit}:refs/heads/{branch}" ] with
                    | Error e -> return Error e
                    | Ok _ -> return Ok commit
        }
    )

/// Applies an intent, idempotent by its key.
let apply (g: Gh) (call: SafeOutputCall) : Eff<IOutputEnv, Result<Json, string>> =
    eff {
        match repoOf call.Target with
        | Error e -> return Error e
        | Ok(host, repo) ->
            let g =
                if host = "github.com" then
                    g
                else
                    { g with
                        Env = ("GH_HOST", Some host) :: g.Env
                    }

            let mark = marker call.Key

            let withMarker (body: string) =
                if body.Trim() = "" then
                    mark
                else
                    body.TrimEnd() + "\n\n" + mark

            let body = text "body" call.Intent |> Option.defaultValue ""
            let title = text "title" call.Intent |> Option.defaultValue ""

            match call.Kind with
            | "create-pull-request" ->
                let branch = branchOf call

                let existing () =
                    eff {
                        match!
                            runGh
                                g
                                call
                                [
                                    "pr"
                                    "list"
                                    "--repo"
                                    repo
                                    "--head"
                                    branch
                                    "--state"
                                    "all"
                                    "--json"
                                    "number,url"
                                ]
                        with
                        | Error e -> return Error e
                        | Ok out ->
                            match json out with
                            | Ok(Json.Array(first :: _)) -> return Ok(Some first)
                            | Ok _ -> return Ok None
                            | Error e -> return Error $"gh pr list: {e}"
                    }

                let result (pr: Json) =
                    match Json.tryField "url" pr, Json.tryField "number" pr with
                    | Some url, Some number ->
                        Ok(Json.Object [ "branch", Json.String branch; "number", number; "url", url ])
                    | _ -> Error "gh gave no number and url for the pull request"

                match! existing () with
                | Error e -> return Error e
                | Ok(Some pr) -> return result pr
                | Ok None ->
                    match! pushChanges call repo host branch with
                    | Error e -> return Error e
                    | Ok _ ->
                        let args =
                            [
                                "pr"
                                "create"
                                "--repo"
                                repo
                                "--head"
                                branch
                                "--title"
                                title
                                "--body"
                                withMarker body
                            ]
                            @ (match text "base" call.Intent with
                               | Some b -> [ "--base"; b ]
                               | None -> [])
                            @ (if Json.tryField "draft" call.Intent = Some(Json.Bool true) then
                                   [ "--draft" ]
                               else
                                   [])

                        match! runGh g call args with
                        | Error e -> return Error e
                        | Ok out ->
                            let url = out.Split('\n') |> Array.last |> fun s -> s.Trim()

                            match numberOf url with
                            | Some n ->
                                return
                                    Ok(
                                        Json.Object
                                            [
                                                "branch", Json.String branch
                                                "number", Json.int n
                                                "url", Json.String url
                                            ]
                                    )
                            | None -> return Error $"gh pr create gave no pull request URL: {out}"
            | "create-issue" ->
                match!
                    runGh
                        g
                        call
                        [
                            "issue"
                            "list"
                            "--repo"
                            repo
                            "--state"
                            "all"
                            "--limit"
                            "200"
                            "--json"
                            "number,url,body"
                        ]
                with
                | Error e -> return Error e
                | Ok out ->
                    let found =
                        match json out with
                        | Ok(Json.Array issues) ->
                            issues
                            |> List.tryFind (fun i -> (text "body" i |> Option.defaultValue "").Contains mark)
                        | _ -> None

                    match found with
                    | Some issue ->
                        return
                            Ok(
                                Json.Object
                                    [
                                        "number", Json.tryField "number" issue |> Option.defaultValue Json.Null
                                        "url", Json.tryField "url" issue |> Option.defaultValue Json.Null
                                    ]
                            )
                    | None ->
                        let labels =
                            match Json.tryField "labels" call.Intent with
                            | Some(Json.Array items) ->
                                items
                                |> List.collect (fun l ->
                                    match l with
                                    | Json.String s -> [ "--label"; s ]
                                    | _ -> [])
                            | _ -> []

                        match!
                            runGh
                                g
                                call
                                ([
                                    "issue"
                                    "create"
                                    "--repo"
                                    repo
                                    "--title"
                                    title
                                    "--body"
                                    withMarker body
                                 ]
                                 @ labels)
                        with
                        | Error e -> return Error e
                        | Ok out ->
                            let url = out.Split('\n') |> Array.last |> fun s -> s.Trim()

                            match numberOf url with
                            | Some n -> return Ok(Json.Object [ "number", Json.int n; "url", Json.String url ])
                            | None -> return Error $"gh issue create gave no issue URL: {out}"
            | "add-comment" ->
                let number =
                    match Json.tryField "number" call.Intent with
                    | Some(Json.Number n) -> JsonNumber.tryToInt n |> Option.defaultValue 0
                    | _ -> 0

                let path = $"repos/{repo}/issues/{number}/comments"

                match! runGh g call [ "api"; path; "--paginate" ] with
                | Error e -> return Error e
                | Ok out ->
                    let found =
                        match json out with
                        | Ok(Json.Array comments) ->
                            comments
                            |> List.tryFind (fun c -> (text "body" c |> Option.defaultValue "").Contains mark)
                        | _ -> None

                    match found |> Option.bind (text "html_url") with
                    | Some url -> return Ok(Json.Object [ "url", Json.String url ])
                    | None ->
                        match! runGh g call [ "api"; "-X"; "POST"; path; "-f"; "body=" + withMarker body ] with
                        | Error e -> return Error e
                        | Ok out ->
                            match json out |> Result.map (text "html_url") with
                            | Ok(Some url) -> return Ok(Json.Object [ "url", Json.String url ])
                            | _ -> return Error $"gh api gave no comment URL: {out}"
            | "push-branch" ->
                let branch = branchOf call

                match! pushChanges call repo host branch with
                | Error e -> return Error e
                | Ok commit -> return Ok(Json.Object [ "branch", Json.String branch; "commit", Json.String commit ])
            | other -> return Error $"{other}: not a kind this applier handles"
    }

/// The applier, running `gh` as `g` says.
let applierWith (g: Gh) : SafeOutputApplier =
    {
        Description = "GitHub, through the gh command line and git."
        Kinds = [ "create-pull-request"; "create-issue"; "add-comment"; "push-branch" ]
        Targets = [ "github.com/**" ]
        Validate = fun call -> Eff.ret (Ok(validate call))
        Preview = fun call -> Eff.ret (Ok(preview call))
        Apply = apply g
    }

let manifest: Manifest =
    { Manifest.create id "1.0.0" Runtimes.Native with
        Description = Some "Safe outputs on GitHub (pull requests, issues, comments, branches), through gh."
        Contributions = [ Declare.contribution SafeOutputAppliers.contributionType Name ]
    }

/// The extension, running `gh` as `g` says (tests run a fake).
let extensionWith (g: Gh) : Extension =
    {
        Manifest = manifest
        Activate =
            Eff.ret (
                Activation.create [ Contribution.create SafeOutputAppliers.contributionType Name (applierWith g) ] []
            )
    }

/// The bundled extension, with the real `gh`.
let extension: Extension = extensionWith gh
