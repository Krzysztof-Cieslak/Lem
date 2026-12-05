namespace Lem.CodeAct

open System
open System.Text.RegularExpressions
open Lem.Contracts
open Lem.Kernel
open Lem.Prompt

/// What an action did, in words for people (T205c, spec §6.5 Activity): derived from its host calls
/// (the host sees every one, so the bindings need no kernel-side wrappers), and what kernels report with
/// `cell/activity`. Pure.
[<RequireQualifiedAccess>]
module Activities =
    /// The most characters of an activity line's title.
    [<Literal>]
    let MaxTitle = 160

    /// Commands that run tests: their activity is `test`.
    let private tests =
        Regex(
            @"(^|[\s;&|(])(dotnet\s+test|bun\s+test|deno\s+test|(npm|pnpm|yarn)\s+(run\s+)?test|npx\s+(jest|vitest)|jest|vitest|pytest|python3?\s+-m\s+(pytest|unittest)|cargo\s+(test|nextest)|go\s+test|mix\s+test|rspec|mvn\s+(\S+\s+)*test|gradlew?\s+(\S+\s+)*test|ctest|make\s+(check|test))(\s|$|;|&|\|)",
            RegexOptions.CultureInvariant
        )

    /// Whether a command line runs tests.
    let isTest (command: string) : bool = tests.IsMatch command

    let private oneLine (text: string) : string =
        let line =
            text.Replace("\r", "").Split('\n')
            |> Array.tryFind (fun l -> l.Trim() <> "")
            |> Option.defaultValue ""

        let line = line.Trim()

        if line.Length > MaxTitle then
            line.Substring(0, MaxTitle - 1) + "…"
        else
            line

    let private line (kind: string) (title: string) : ActivityLine = { Kind = kind; Title = oneLine title }

    let private json (value: Value) : Json option =
        match value with
        | Value.Inline json -> Some json
        | _ -> None

    let private arg (index: int) (call: HostCall) : Json option =
        call.Args |> List.tryItem index |> Option.bind json

    let private str (json: Json option) : string option =
        match json with
        | Some(Json.String s) -> Some s
        | _ -> None

    let private field (name: string) (json: Json option) : Json option =
        json |> Option.bind (Json.tryField name)

    let private int (json: Json option) : int64 option =
        match json with
        | Some(Json.Number n) -> JsonNumber.tryToInt64 n
        | _ -> None

    let private count (json: Json option) : int =
        match json with
        | Some(Json.Array items) -> items.Length
        | _ -> 0

    let private plural (n: int64) (one: string) (many: string) =
        if n = 1L then $"1 {one}" else $"{n} {many}"

    /// A path argument: a string, or an object's `path` (a range a read or search gave).
    let private pathOf (json: Json option) : string option =
        match json with
        | Some(Json.String s) -> Some s
        | Some(Json.Object _) -> field "path" json |> str
        | _ -> None

    /// What a command did: its exit code, or that it timed out.
    let private ran (result: Json option) : string =
        match field "timedOut" result, int (field "exitCode" result) with
        | Some(Json.Bool true), _ -> "timed out"
        | _, Some 0L -> "✓ exit 0"
        | _, Some code -> $"✗ exit {code}"
        | _ -> ""

    let private join (title: string) (outcome: string) =
        if outcome = "" then title else title + "  " + outcome

    /// What a host call did, if it is worth a line: reads, searches, edits, commands, background jobs,
    /// agents and diffs. Calls that failed show only as commands and agents that could not run.
    let ofHostCall (call: HostCall) (result: Result<Value, HostCallError>) : ActivityLine option =
        let value =
            match result with
            | Ok value -> json value
            | Error _ -> None

        let failed = Result.isError result

        match call.Binding with
        | "fs.read" when not failed ->
            pathOf (arg 0 call)
            |> Option.map (fun path ->
                let lines =
                    match field "lines" (arg 1 call) with
                    | Some(Json.Array [ a; b ]) ->
                        match int (Some a), int (Some b) with
                        | Some a, Some b -> $":{a}-{b}"
                        | _ -> ""
                    | _ -> ""

                line "read" (path + lines))
        | "diff" when not failed ->
            let since = field "since" value |> str |> Option.defaultValue "turn"
            let files = count (field "files" value)
            Some(line "read" ("diff since the " + since + ": " + plural (int64 files) "file" "files"))
        | "repo.grep" when not failed ->
            let pattern = arg 0 call |> str |> Option.defaultValue ""

            let total =
                match field "files" value with
                | Some(Json.Array files) ->
                    files
                    |> List.sumBy (fun f -> int (Some f |> field "matches") |> Option.defaultValue 0L)
                | _ -> 0L

            let files = count (field "files" value)

            Some(
                line
                    "refs"
                    (pattern
                     + " → "
                     + plural total "match" "matches"
                     + " in "
                     + plural (int64 files) "file" "files")
            )
        | "fs.write"
        | "fs.edit"
        | "fs.editRange" when not failed -> pathOf (arg 0 call) |> Option.map (line "edit")
        | "fs.patch" when not failed ->
            let paths =
                match arg 0 call with
                | Some(Json.Array patches) -> patches |> List.choose (fun p -> pathOf (Some p)) |> List.distinct
                | _ -> []

            match paths with
            | [] -> None
            | [ path ] -> Some(line "edit" path)
            | paths -> Some(line "edit" (string paths.Length + " files: " + String.concat ", " paths))
        | "shell.run" ->
            arg 0 call
            |> str
            |> Option.map (fun command ->
                let outcome =
                    match result with
                    | Error e -> "✗ " + oneLine (string e)
                    | Ok _ -> ran value

                line (if isTest command then "test" else "run") (join (oneLine command) outcome))
        | "jobs.start" ->
            arg 0 call
            |> str
            |> Option.map (fun command ->
                let job =
                    field "id" value
                    |> str
                    |> Option.map (fun id -> id + ": ")
                    |> Option.defaultValue ""

                let outcome = if failed then "  ✗ not started" else "  (background)"
                line (if isTest command then "test" else "run") (job + oneLine command + outcome))
        | binding when
            binding.StartsWith("agents.", StringComparison.Ordinal)
            && binding <> "agents.list"
            ->
            let agent = binding.Substring "agents.".Length

            let outcome =
                match result with
                | Error e -> "✗ " + string e
                | Ok _ -> field "summary" value |> str |> Option.defaultValue ""

            Some(line "agent" (join agent (if outcome = "" then "" else "→ " + outcome)))
        | _ -> None

    /// What a kernel reported (`cell/activity`), as a line.
    let ofKernel (activity: Activity) : ActivityLine =
        line (activity.Kind.Trim().ToLowerInvariant()) activity.Title

    /// The workspace paths a kernel's `read` activity names in its detail (`path`, or `paths`): files
    /// the cell read without the bridge, which become its receipt's sources (content exclusions).
    let readPaths (activity: Activity) : string list =
        if activity.Kind.Trim().ToLowerInvariant() <> "read" then
            []
        else
            let detail = activity.Detail

            let one = field "path" detail |> str |> Option.toList

            let many =
                match field "paths" detail with
                | Some(Json.Array paths) ->
                    paths
                    |> List.choose (fun p ->
                        match p with
                        | Json.String s -> Some s
                        | _ -> None)
                | _ -> []

            one @ many |> List.filter (fun p -> p.Trim() <> "")
