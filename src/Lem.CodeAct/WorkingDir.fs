namespace Lem.CodeAct

open System
open Lem.Contracts
open Lem.Kernel
open Lem.Sdk

/// A session kernel's working directory (T147): the directory, inside the workspace, that relative
/// paths of host calls resolve against, and that results show paths relative to. It is the
/// workspace (`.`) until a cell calls `cd`, and again with each new kernel.
///
/// The host keeps workspace-relative paths: `rewrite` turns a call's paths into the workspace's
/// before the guards (grants, sandbox) and the binding see it, so they check the real path;
/// `present` turns the paths of its result into the working directory's for the kernel, so a path
/// or a range a binding gave can be passed back as it is. Pure.
[<RequireQualifiedAccess>]
module WorkingDir =
    /// The workspace itself.
    [<Literal>]
    let Workspace = "."

    let private segments (path: string) : string list =
        path.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries)
        |> List.ofArray
        |> List.filter (fun segment -> segment <> ".")

    let private comparison (os: Os) =
        if os = Os.Linux then
            StringComparison.Ordinal
        else
            StringComparison.OrdinalIgnoreCase

    /// A path relative to `dir` (workspace-relative) as a workspace-relative path, `/`-separated, `.`
    /// and `..` resolved (`..` kept where it climbs out of the workspace); absolute paths as they are.
    let join (os: Os) (dir: string) (path: string) : string =
        if RuntimeSpec.isAbsoluteOn os path then
            path
        else
            let kept =
                segments dir @ segments path
                |> List.fold
                    (fun (kept: string list) segment ->
                        match segment, kept with
                        | "..", last :: rest when last <> ".." -> rest
                        | _ -> segment :: kept)
                    []
                |> List.rev

            match kept with
            | [] -> Workspace
            | _ -> String.Join("/", kept)

    /// A path as bindings show it (workspace-relative, or absolute outside the workspace) relative to
    /// `dir`: `../` for each directory up, as a shell prints it; absolute paths as they are.
    let relative (os: Os) (dir: string) (path: string) : string =
        let up = segments dir
        let parts = segments path

        if up.IsEmpty || RuntimeSpec.isAbsoluteOn os path || List.contains ".." parts then
            path
        else
            let common =
                Seq.zip up parts
                |> Seq.takeWhile (fun (a, b) -> String.Equals(a, b, comparison os))
                |> Seq.length

            match List.replicate (up.Length - common) ".." @ List.skip common parts with
            | [] -> Workspace
            | rest -> String.Join("/", rest)

    /// Whether a workspace-relative path (as `join` gives it) stays inside the workspace.
    let inside (os: Os) (path: string) : bool =
        not (RuntimeSpec.isAbsoluteOn os path)
        && not (List.contains ".." (segments path))

    // ---- Calls ----------------------------------------------------------------------------------

    /// The bindings whose first argument is a path.
    let private firstIsPath =
        set [ "fs.read"; "fs.write"; "fs.list"; "fs.stat"; "fs.edit"; "cd" ]

    /// The bindings whose results (and errors' data) carry paths: `present` rewrites them.
    let private showsPaths =
        set
            [
                "fs.read"
                "fs.write"
                "fs.list"
                "fs.stat"
                "fs.edit"
                "fs.editRange"
                "fs.patch"
                "repo.grep"
                "repo.files"
                "shell.run"
            ]

    let private mapMember (name: string) (f: Json -> Json) (json: Json) : Json =
        match json with
        | Json.Object members ->
            Json.Object(
                members
                |> List.map (fun (key, value) -> if key = name then key, f value else key, value)
            )
        | other -> other

    let private joinString (os: Os) (dir: string) (json: Json) : Json =
        match json with
        | Json.String path -> Json.String(join os dir path)
        | other -> other

    /// An options argument's directory member (`path`, `cwd`): rewritten when given, the working
    /// directory when absent (no options, `null` or no member). Arguments of other types stay as they
    /// are: the binding refuses them.
    let private optionDir (os: Os) (dir: string) (name: string) (options: Value option) : Value option =
        match options with
        | None
        | Some(Value.Inline Json.Null) -> Some(Value.Inline(Json.Object [ name, Json.String dir ]))
        | Some(Value.Inline(Json.Object members)) ->
            match members |> List.tryFind (fun (key, _) -> key = name) with
            | Some(_, Json.String _) -> Some(Value.Inline(mapMember name (joinString os dir) (Json.Object members)))
            | Some(_, Json.Null)
            | None ->
                Some(
                    Value.Inline(
                        Json.Object(
                            (members |> List.filter (fun (key, _) -> key <> name))
                            @ [ name, Json.String dir ]
                        )
                    )
                )
            | Some _ -> options
        | other -> other

    /// The call with its paths relative to the workspace: the guards and the binding see it so. With
    /// the workspace as the working directory, the call as it is.
    let rewrite (os: Os) (dir: string) (call: HostCall) : HostCall =
        if segments dir |> List.isEmpty then
            call
        else
            let path (value: Value) =
                match value with
                | Value.Inline json -> Value.Inline(joinString os dir json)
                | other -> other

            let inline' (f: Json -> Json) (value: Value) =
                match value with
                | Value.Inline json -> Value.Inline(f json)
                | other -> other

            // Arguments by position, the one at `index` replaced by `f` of it (absent: `None`); arguments
            // after an absent one are not made up.
            let at (index: int) (f: Value option -> Value option) (args: Value list) =
                if index < args.Length then
                    match f (Some args[index]) with
                    | Some value -> List.updateAt index value args
                    | None -> args
                elif index = args.Length then
                    match f None with
                    | Some value -> args @ [ value ]
                    | None -> args
                else
                    args

            let args =
                match call.Binding with
                | "fs.list" ->
                    call.Args
                    |> at 0 (fun arg ->
                        Some(arg |> Option.map path |> Option.defaultValue (Value.Inline(Json.String dir))))
                | binding when firstIsPath.Contains binding -> call.Args |> at 0 (Option.map path)
                | "fs.editRange" -> call.Args |> at 0 (Option.map (inline' (mapMember "path" (joinString os dir))))
                | "fs.patch" ->
                    call.Args
                    |> at
                        0
                        (Option.map (
                            inline' (fun json ->
                                match json with
                                | Json.Array patches ->
                                    Json.Array(patches |> List.map (mapMember "path" (joinString os dir)))
                                | other -> other)
                        ))
                | "repo.grep" -> call.Args |> at 1 (optionDir os dir "path")
                | "repo.files" -> call.Args |> at 0 (optionDir os dir "path")
                | "shell.run"
                | "jobs.start" -> call.Args |> at 1 (optionDir os dir "cwd")
                | "context.pinFile" -> call.Args |> at 1 (Option.map path)
                | _ -> call.Args

            { call with Args = args }

    /// A result's JSON with every `path` member (at any depth) relative to `dir`, and `repo.files`'s
    /// `files`.
    let private presentJson (os: Os) (dir: string) (binding: string) (json: Json) : Json =
        let rec walk (json: Json) =
            match json with
            | Json.Object members ->
                Json.Object(
                    members
                    |> List.map (fun (key, value) ->
                        match key, value with
                        | "path", Json.String path -> key, Json.String(relative os dir path)
                        | "files", Json.Array files when binding = "repo.files" ->
                            key,
                            Json.Array(
                                files
                                |> List.map (fun file ->
                                    match file with
                                    | Json.String path -> Json.String(relative os dir path)
                                    | other -> other)
                            )
                        | _ -> key, walk value)
                )
            | Json.Array items -> Json.Array(items |> List.map walk)
            | other -> other

        walk json

    /// A call's result as the kernel gets it: the paths it shows relative to the working directory
    /// (and those of a failure's data: a stale range's lines there now). With the workspace as the
    /// working directory, the result as it is.
    let present (os: Os) (dir: string) (binding: string) (result: Result<Value, HostCallError>) =
        if segments dir |> List.isEmpty || not (showsPaths.Contains binding) then
            result
        else
            match result with
            | Ok(Value.Inline json) -> Ok(Value.Inline(presentJson os dir binding json))
            | Error(HostCallError.Failed(code, message, Some data)) ->
                Error(HostCallError.Failed(code, message, Some(presentJson os dir binding data)))
            | other -> other

    /// The paths a result's JSON shows (as `present` finds them): `path` members at any depth, and
    /// string items of a `files` member (`repo.files`).
    let paths (json: Json) : string list =
        let found = ResizeArray<string>()

        let rec walk (json: Json) =
            match json with
            | Json.Object members ->
                for key, value in members do
                    match key, value with
                    | "path", Json.String path -> found.Add path
                    | "files", Json.Array files ->
                        for file in files do
                            match file with
                            | Json.String path -> found.Add path
                            | other -> walk other
                    | _ -> walk value
            | Json.Array items -> List.iter walk items
            | _ -> ()

        walk json
        List.ofSeq found

    /// A path a result showed (relative to the working directory it was shown in) as the workspace's.
    let restore (os: Os) (dir: string) (path: string) : string = join os dir path
