/// A fake `gh` (T405): the commands `lem.outputs.github` runs, over a JSON file named by `LEM_FAKE_GH`
/// (pull requests, issues and comments, numbered as GitHub numbers them). The `fake-gh` command of this
/// binary; the safe-output tests run the applier with it.
module Lem.Aot.Scenarios.Extensions.FakeGh

open System
open System.IO
open Lem.Contracts

let private load (path: string) : Json =
    if File.Exists path then
        match Json.parse (File.ReadAllText path) with
        | Ok json -> json
        | Error _ -> Json.Object []
    else
        Json.Object []

let private field (name: string) (json: Json) = Json.tryField name json

let private items (name: string) (json: Json) : Json list =
    match field name json with
    | Some(Json.Array items) -> items
    | _ -> []

let private set (name: string) (value: Json) (json: Json) : Json =
    match json with
    | Json.Object fields -> Json.Object((fields |> List.filter (fun (k, _) -> k <> name)) @ [ name, value ])
    | _ -> Json.Object [ name, value ]

let private str (name: string) (json: Json) =
    match field name json with
    | Some(Json.String s) -> s
    | _ -> ""

/// The value after a flag (`--repo R`), and every value of a flag given several times.
let private flag (name: string) (args: string list) : string option =
    args
    |> List.pairwise
    |> List.tryPick (fun (a, b) -> if a = name then Some b else None)

let private flags (name: string) (args: string list) : string list =
    args
    |> List.pairwise
    |> List.choose (fun (a, b) -> if a = name then Some b else None)

let private only (keys: string list) (json: Json) : Json =
    match json with
    | Json.Object fields -> Json.Object(fields |> List.filter (fun (k, _) -> List.contains k keys))
    | other -> other

let private fieldsOf (args: string list) =
    flag "--json" args
    |> Option.map (fun s -> s.Split(',') |> List.ofArray)
    |> Option.defaultValue []

/// Runs one command; its output, or an error and exit code 1.
let run (args: string list) : int =
    let path =
        match Environment.GetEnvironmentVariable "LEM_FAKE_GH" with
        | null -> ""
        | p -> p

    if path = "" then
        stderr.WriteLine "fake gh: LEM_FAKE_GH is not set"
        2
    else
        let state = load path

        let next () =
            match field "next" state with
            | Some(Json.Number n) -> JsonNumber.tryToInt n |> Option.defaultValue 1
            | _ -> 1

        let save (json: Json) =
            File.WriteAllText(path, Json.serialize json)

        let print (json: Json) = stdout.WriteLine(Json.serialize json)
        let repo = flag "--repo" args |> Option.defaultValue ""

        match args with
        | "pr" :: "list" :: _ ->
            let head = flag "--head" args |> Option.defaultValue ""

            items "pulls" state
            |> List.filter (fun p -> str "repo" p = repo && str "head" p = head)
            |> List.map (only (fieldsOf args))
            |> Json.Array
            |> print

            0
        | "pr" :: "create" :: _ ->
            let n = next ()
            let url = $"https://github.com/{repo}/pull/{n}"

            let pull =
                Json.Object
                    [
                        "number", Json.int n
                        "url", Json.String url
                        "repo", Json.String repo
                        "head", Json.String(flag "--head" args |> Option.defaultValue "")
                        "base", Json.String(flag "--base" args |> Option.defaultValue "main")
                        "title", Json.String(flag "--title" args |> Option.defaultValue "")
                        "body", Json.String(flag "--body" args |> Option.defaultValue "")
                        "draft", Json.Bool(List.contains "--draft" args)
                    ]

            state
            |> set "pulls" (Json.Array(items "pulls" state @ [ pull ]))
            |> set "next" (Json.int (n + 1))
            |> save

            stdout.WriteLine url
            0
        | "issue" :: "list" :: _ ->
            items "issues" state
            |> List.filter (fun i -> str "repo" i = repo)
            |> List.map (only (fieldsOf args))
            |> Json.Array
            |> print

            0
        | "issue" :: "create" :: _ ->
            let n = next ()
            let url = $"https://github.com/{repo}/issues/{n}"

            let issue =
                Json.Object
                    [
                        "number", Json.int n
                        "url", Json.String url
                        "repo", Json.String repo
                        "title", Json.String(flag "--title" args |> Option.defaultValue "")
                        "body", Json.String(flag "--body" args |> Option.defaultValue "")
                        "labels", Json.Array(flags "--label" args |> List.map Json.String)
                    ]

            state
            |> set "issues" (Json.Array(items "issues" state @ [ issue ]))
            |> set "next" (Json.int (n + 1))
            |> save

            stdout.WriteLine url
            0
        | "api" :: rest ->
            let post = List.contains "POST" rest

            match rest |> List.tryFind (fun a -> a.StartsWith "repos/") with
            | Some apiPath ->
                let parts = apiPath.Split('/')
                // repos/<owner>/<repo>/issues/<n>/comments
                let number = if parts.Length >= 6 then parts[4] else ""
                let comments = items ("comments-" + number) state

                if post then
                    let body =
                        flags "-f" rest
                        |> List.tryPick (fun f -> if f.StartsWith "body=" then Some(f.Substring 5) else None)
                        |> Option.defaultValue ""

                    let n = next ()

                    let url =
                        $"https://github.com/{parts[1]}/{parts[2]}/issues/{number}#issuecomment-{n}"

                    let comment = Json.Object [ "html_url", Json.String url; "body", Json.String body ]

                    state
                    |> set ("comments-" + number) (Json.Array(comments @ [ comment ]))
                    |> set "next" (Json.int (n + 1))
                    |> save

                    print comment
                else
                    print (Json.Array comments)

                0
            | None ->
                stderr.WriteLine "fake gh: api needs a repos/... path"
                1
        | _ ->
            let words = String.concat " " args
            stderr.WriteLine $"fake gh: unknown command {words}"
            1
