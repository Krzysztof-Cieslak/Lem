/// The core bindings over fakes: paths, bounded output, files, patches and their failures.
module Lem.Interpreters.Tests.CoreBindingsTests

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Fakes
open Lem.Effects.Live
open Lem.Interpreters
open Lem.Interpreters.Tests.Support
open Lem.Kernel
open Lem.Sdk
open Lem.Store

let private settings = CoreSettings.defaults workspace os

/// The settings with command lines split as a shell would, roughly: CodeAct's `ShellSyntax.words`
/// is tested with it; here a line with any of the shell's operators is not one simple command.
let private searchSettings =
    { settings with
        Words =
            fun line ->
                if line.IndexOfAny([| '|'; '&'; ';'; '<'; '>'; '$'; '`'; '('; ')' |]) >= 0 then
                    None
                else
                    Some(line.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray)
    }

let private inline' (text: string) = Value.Inline(parse text)
let private str (text: string) = Value.Inline(Json.String text)

let private callWith (settings: CoreSettings) (f: Fakes) (binding: string) (args: Value list) =
    run
        f.Env
        (HostBinding.dispatch
            (CoreBindings.all settings)
            {
                CellId = Some "c1"
                Binding = binding
                Args = args
            })

let private call (f: Fakes) (binding: string) (args: Value list) = callWith settings f binding args

/// A result that keeps no more than is shown: the bound past which output is cut and stored (T148
/// keeps a million characters by default).
let private keepingShown =
    { settings with
        KeepChars = settings.OutputChars
    }

let private json (result: Result<Value, HostCallError>) : Json =
    match result with
    | Ok(Value.Inline json) -> json
    | other -> failtest $"{other}"

let private field (name: string) (json: Json) : Json =
    match json with
    | Json.Object members ->
        members
        |> List.tryPick (fun (n, v) -> if n = name then Some v else None)
        |> Option.defaultWith (fun () -> failtest $"no {name} in {Json.serialize json}")
    | _ -> failtest $"not an object: {Json.serialize json}"

let private text (json: Json) =
    match json with
    | Json.String s -> s
    | other -> failtest $"not a string: {Json.serialize other}"

let private failedCode (result: Result<Value, HostCallError>) =
    match result with
    | Error(HostCallError.Failed(code, _, _)) -> code
    | other -> failtest $"expected a failure: {other}"

let private inWorkspace (relative: string) = CoreBindings.resolve settings relative

let private readText (f: Fakes) (relative: string) : string =
    match (f.Env.FsRead.ReadFile (inWorkspace relative) CancellationToken.None).Result with
    | Ok bytes -> Encoding.UTF8.GetString bytes
    | Error e -> failtest (string e)

[<Tests>]
let tests =
    testList
        "core bindings"
        [
            testList
                "paths"
                [
                    testCase "relative paths resolve under the workspace, absolute ones stay"
                    <| fun () ->
                        let sep = if os = Os.Windows then "\\" else "/"
                        Expect.equal (inWorkspace "src/a.ts") (workspace + sep + "src" + sep + "a.ts") "relative"
                        Expect.equal (inWorkspace "./src/../b.ts") (workspace + sep + "b.ts") "dots"
                        Expect.equal (inWorkspace ".") workspace "the workspace"
                        Expect.equal (inWorkspace "") workspace "empty"
                        let absolute = path [ "elsewhere"; "x" ]
                        Expect.equal (inWorkspace absolute) absolute "absolute"

                    testCase "paths are shown relative to the workspace, with /"
                    <| fun () ->
                        Expect.equal (CoreBindings.display settings (inWorkspace "src/a.ts")) "src/a.ts" "inside"
                        Expect.equal (CoreBindings.display settings workspace) "." "the workspace"
                        let outside = path [ "workspace2"; "a" ]
                        Expect.equal (CoreBindings.display settings outside) outside "a sibling with the same prefix"

                    testCase "the same on every target"
                    <| fun () ->
                        let windows = CoreSettings.defaults @"C:\w" Os.Windows
                        Expect.equal (CoreBindings.resolve windows "src/a.ts") @"C:\w\src\a.ts" "Windows"
                        Expect.equal (CoreBindings.display windows @"c:\W\src\a.ts") "src/a.ts" "without case"
                        let linux = CoreSettings.defaults "/w" Os.Linux
                        Expect.equal (CoreBindings.resolve linux "src\\a.ts") "/w/src/a.ts" "backslashes"
                        Expect.equal (CoreBindings.display linux "/W/src/a.ts") "/W/src/a.ts" "with case"
                ]

            testList
                "bounded text"
                [
                    testCase "within the limit, text is whole"
                    <| fun () -> Expect.equal (CoreBindings.bound 10 "short") ("short", false) "whole"

                    testCase "beyond it, the head and the tail with a marker"
                    <| fun () ->
                        let text = String.replicate 30 "a" + String.replicate 30 "b"
                        let bounded, cut = CoreBindings.bound 20 text
                        Expect.isTrue cut "cut"
                        Expect.stringStarts bounded (String.replicate 10 "a") "head"
                        Expect.stringEnds bounded (String.replicate 10 "b") "tail"
                        Expect.stringContains bounded "[40 chars omitted]" "marker"

                    testCase "never half a surrogate pair"
                    <| fun () ->
                        let text = String.replicate 20 "😀"
                        let bounded, _ = CoreBindings.bound 11 text
                        Expect.isFalse (Char.IsHighSurrogate bounded[bounded.Length - 1]) "the end"

                        for i in 0 .. bounded.Length - 1 do
                            if Char.IsLowSurrogate bounded[i] then
                                Expect.isTrue (i > 0 && Char.IsHighSurrogate bounded[i - 1]) $"pair at {i}"
                ]

            testList
                "shell.run"
                [
                    testCase "runs a script in the workspace and reports its output"
                    <| fun () ->
                        let f =
                            fakes (fun command ->
                                Some(Ok(ScriptedShell.output 3 "out\n" (Encoding.UTF8.GetString command.Stdin))))

                        let result =
                            call f "shell.run" [ str "make test"; inline' """{"cwd": "src", "stdin": "input"}""" ]
                            |> json

                        Expect.equal (field "exitCode" result) (Json.int 3) "exit code"
                        Expect.equal (field "stdout" result |> text) "out\n" "stdout"
                        Expect.equal (field "stderr" result |> text) "input" "stdin"
                        Expect.equal (field "timedOut" result) (Json.Bool false) "not timed out"

                        match f.Shell.Calls with
                        | [ command ] ->
                            Expect.equal command.Spec.Program (Program.Script "make test") "the shell runs it"
                            Expect.equal command.Spec.Cwd (Some(inWorkspace "src")) "in the cwd given"
                            Expect.equal command.Spec.Env (Inherit []) "the environment's variables"
                        | calls -> failtest $"{calls}"

                    testCase "the result keeps far more output than is shown (T148)"
                    <| fun () ->
                        let printed = String.replicate 20000 "x" + "needle" + String.replicate 20000 "y"
                        let f = fakes (fun _ -> Some(Ok(ScriptedShell.output 0 printed "")))

                        let result = call f "shell.run" [ str "yes" ] |> json
                        Expect.equal (text (field "stdout" result)) printed "all of it, for the cell"
                        Expect.equal (field "truncated" result) (Json.Bool false) "not cut"

                        Expect.isFalse
                            (match result with
                             | Json.Object members -> members |> List.exists (fun (n, _) -> n = "stdoutOverflow")
                             | _ -> true)
                            "nothing stored"

                        // Past the kept bound, the head and the tail, the rest stored.
                        let small =
                            { settings with
                                OutputChars = 500
                                KeepChars = 1000
                            }

                        let cut = callWith small f "shell.run" [ str "yes" ] |> json
                        Expect.equal (field "truncated" cut) (Json.Bool true) "cut past the kept bound"
                        Expect.isLessThan (text (field "stdout" cut)).Length 1200 "the head and the tail"

                        // Never less than is shown.
                        let tiny = { settings with KeepChars = 10 }
                        let shown = callWith tiny f "shell.run" [ str "yes" ] |> json

                        Expect.isGreaterThan
                            (text (field "stdout" shown)).Length
                            settings.OutputChars
                            "what is shown, at least"

                    testCase "long output is bounded"
                    <| fun () ->
                        let f =
                            fakes (fun _ -> Some(Ok(ScriptedShell.output 0 (String.replicate 40000 "x") "")))

                        let result = callWith keepingShown f "shell.run" [ str "yes" ] |> json
                        Expect.equal (field "truncated" result) (Json.Bool true) "truncated"

                        Expect.isLessThan
                            (text (field "stdout" result)).Length
                            16200
                            "bounded (the marker names the blob)"

                    testCase "cut output is stored whole, and the marker and the result say where"
                    <| fun () ->
                        let printed = String.replicate 20000 "x" + "needle" + String.replicate 20000 "y"
                        let f = fakes (fun _ -> Some(Ok(ScriptedShell.output 0 printed "err")))
                        let root = path [ "home"; "envd"; "blobs" ]

                        let result =
                            run
                                f.Env
                                (HostBinding.dispatch
                                    (CoreBindings.all
                                        { keepingShown with
                                            BlobRoot = Some root
                                        })
                                    {
                                        CellId = Some "c1"
                                        Binding = "shell.run"
                                        Args = [ str "yes" ]
                                    })
                            |> json

                        let overflow = field "stdoutOverflow" result
                        let hash = text (field "hash" overflow)
                        let file = text (field "path" overflow)
                        let sep = if os = Os.Windows then "\\" else "/"
                        let hex = hash.Substring("sha256:".Length)

                        Expect.equal
                            file
                            (root + sep + "sha256" + sep + hex.Substring(0, 2) + sep + hex.Substring 2)
                            "the blob's file"

                        Expect.equal (field "bytes" overflow) (Json.int printed.Length) "its size"

                        Expect.stringContains
                            (text (field "stdout" result))
                            ("chars omitted; all of it: " + file)
                            "the marker names it"

                        Expect.isFalse
                            (match result with
                             | Json.Object members -> members |> List.exists (fun (n, _) -> n = "stderrOverflow")
                             | _ -> true)
                            "a stream that was not cut has none"

                        match BlobHash.tryParse hash with
                        | Some blobHash ->
                            match (Env.Stored.Blobs.Get blobHash CancellationToken.None).Result with
                            | Ok bytes -> Expect.equal (Encoding.UTF8.GetString bytes) printed "all of it is stored"
                            | Error e -> failtest (string e)
                        | None -> failtest $"not a hash: {hash}"

                    testCase "blobs.read gives a stored output's text from an offset, bounded, and reads on"
                    <| fun () ->
                        let printed = String.replicate 3000 "0123456789" + "😀end"
                        let f = fakes (fun _ -> Some(Ok(ScriptedShell.output 0 printed "")))
                        let ran = callWith keepingShown f "shell.run" [ str "yes" ] |> json
                        let hash = field "hash" (field "stdoutOverflow" ran)

                        let first =
                            call f "blobs.read" [ Value.Inline hash; inline' """{"maxChars": 25}""" ]
                            |> json

                        Expect.equal (text (field "text" first)) "0123456789012345678901234" "the head"
                        Expect.equal (field "next" first) (Json.int 25) "where to read on"
                        Expect.equal (field "totalChars" first) (Json.int printed.Length) "how much there is"

                        let last =
                            call
                                f
                                "blobs.read"
                                [
                                    Value.Inline hash
                                    inline' $"""{{"from": {printed.Length - 6}, "maxChars": 100}}"""
                                ]
                            |> json

                        Expect.equal (text (field "text" last)) "9😀end" "the end"
                        Expect.equal (field "next" last) (field "totalChars" last) "at the end"

                        let split =
                            call
                                f
                                "blobs.read"
                                [
                                    Value.Inline hash
                                    inline' $"""{{"from": {printed.Length - 5}, "maxChars": 1}}"""
                                ]
                            |> json

                        Expect.equal (text (field "text" split)) "" "never half a surrogate pair"

                        let missing = call f "blobs.read" [ str ("sha256:" + String.replicate 64 "0") ]

                        Expect.equal (failedCode missing) "notFound" "a blob the store does not have"


                    testCase "without files, the marker names the blob"
                    <| fun () ->
                        let f =
                            fakes (fun _ -> Some(Ok(ScriptedShell.output 0 (String.replicate 40000 "x") "")))

                        let result = callWith keepingShown f "shell.run" [ str "yes" ] |> json
                        let overflow = field "stdoutOverflow" result

                        Expect.stringContains
                            (text (field "stdout" result))
                            ("all of it: blob " + text (field "hash" overflow))
                            "the blob"

                    testCase "a command that does not start is the failure notStarted"
                    <| fun () ->
                        let f = fakes (fun _ -> None)

                        let missing: Shell =
                            { f.Env.Shell with
                                Spawn = fun _ _ -> Task.FromResult(Error(NotStarted("sh", "missing")))
                            }

                        let result =
                            run
                                { f.Env with Shell = missing }
                                (HostBinding.dispatch
                                    (CoreBindings.all settings)
                                    {
                                        CellId = None
                                        Binding = "shell.run"
                                        Args = [ str "x" ]
                                    })

                        Expect.equal (failedCode result) "notStarted" "code"

                    testCase "a command past its timeout is killed and keeps what it printed"
                    <| fun () ->
                        let f = fakes (fun _ -> None)

                        let killed =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let mutable kills = 0
                        let mutable reads = 0

                        // Prints a line on each stream, then nothing until it is killed; what it printed
                        // before it died ("last") is still read.
                        let hanging: Proc =
                            {
                                Pid = 42
                                Write = fun _ _ -> Task.FromResult()
                                CloseStdin = fun () -> Task.FromResult()
                                Read =
                                    fun cancellation ->
                                        task {
                                            reads <- reads + 1

                                            match reads with
                                            | 1 -> return Some(Stdout(Encoding.UTF8.GetBytes "partial\n"))
                                            | 2 -> return Some(Stderr(Encoding.UTF8.GetBytes "warning\n"))
                                            | 3 ->
                                                do! killed.Task.WaitAsync cancellation
                                                return Some(Stdout(Encoding.UTF8.GetBytes "last\n"))
                                            | 4 -> return Some(Stdout(Encoding.UTF8.GetBytes "last\n"))
                                            | _ -> return None
                                        }
                                Wait =
                                    fun cancellation ->
                                        task {
                                            do! killed.Task.WaitAsync cancellation
                                            return 137
                                        }
                                Kill =
                                    fun () ->
                                        kills <- kills + 1
                                        killed.TrySetResult() |> ignore
                                        Task.FromResult()
                            }

                        let env =
                            { f.Env with
                                Shell =
                                    { f.Env.Shell with
                                        Spawn = fun _ _ -> Task.FromResult(Ok hanging)
                                    }
                                Clock = SystemClock.clock
                            }

                        let result =
                            run
                                env
                                (HostBinding.dispatch
                                    (CoreBindings.all settings)
                                    {
                                        CellId = None
                                        Binding = "shell.run"
                                        Args = [ str "make watch"; inline' """{"timeoutMs": 20}""" ]
                                    })
                            |> json

                        Expect.equal (field "timedOut" result) (Json.Bool true) "timed out"
                        Expect.equal (field "stdout" result |> text) "partial\nlast\n" "what it printed, to its end"
                        Expect.equal (field "stderr" result |> text) "warning\n" "its errors"
                        Expect.equal kills 1 "killed once (with its children: Proc.Kill)"

                        Expect.isFalse
                            (match result with
                             | Json.Object m -> m |> List.exists (fun (n, _) -> n = "exitCode" || n = "matches")
                             | _ -> true)
                            "no exit code, no matches"

                    testCase "a command stopped before its end is killed"
                    <| fun () ->
                        let f = fakes (fun _ -> None)

                        let killed =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let hanging: Proc =
                            {
                                Pid = 42
                                Write = fun _ _ -> Task.FromResult()
                                CloseStdin = fun () -> Task.FromResult()
                                Read =
                                    fun cancellation ->
                                        task {
                                            do! killed.Task.WaitAsync cancellation
                                            return None
                                        }
                                Wait = fun _ -> Task.FromResult 137
                                Kill =
                                    fun () ->
                                        killed.TrySetResult() |> ignore
                                        Task.FromResult()
                            }

                        use cancel = new CancellationTokenSource()

                        let env =
                            { f.Env with
                                Shell =
                                    { f.Env.Shell with
                                        Spawn = fun _ _ -> Task.FromResult(Ok hanging)
                                    }
                                Scope = Scope.ofCancellation cancel.Token
                            }

                        let running =
                            runTask
                                env
                                (HostBinding.dispatch
                                    (CoreBindings.all settings)
                                    {
                                        CellId = None
                                        Binding = "shell.run"
                                        Args = [ str "sleep 100" ]
                                    })

                        cancel.Cancel()

                        try
                            running.GetAwaiter().GetResult() |> ignore
                            failtest "not cancelled"
                        with :? OperationCanceledException ->
                            ()

                        Expect.isTrue killed.Task.IsCompleted "killed"

                    testCase "arguments of the wrong type are refused"
                    <| fun () ->
                        let f = fakes (fun _ -> None)

                        match call f "shell.run" [ inline' "42" ] with
                        | Error(HostCallError.InvalidArguments _) -> ()
                        | other -> failtest $"{other}"
                ]

            testList
                "files"
                [
                    testCase "write, read, stat and list"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        let written = call f "fs.write" [ str "src/app.ts"; str "one\ntwo\n" ] |> json
                        Expect.equal (field "path" written |> text) "src/app.ts" "relative"
                        Expect.equal (field "lines" written) (Json.int 2) "lines"
                        let digest = field "digest" written

                        Expect.equal
                            (text digest)
                            (string (BlobHash.ofBytes (Encoding.UTF8.GetBytes "one\ntwo\n")))
                            "digest"

                        let read = call f "fs.read" [ str "src/app.ts" ] |> json
                        Expect.equal (field "text" read |> text) "one\ntwo\n" "text"
                        Expect.equal (field "digest" read) digest "same digest"
                        Expect.equal (field "size" read) (Json.int 8) "size"

                        let stat = call f "fs.stat" [ str "src" ] |> json
                        Expect.equal (field "kind" stat |> text) "directory" "a directory"

                        let listed = call f "fs.list" [] |> json

                        match listed with
                        | Json.Array [ entry ] ->
                            Expect.equal (field "path" entry |> text) "src" "the workspace's entries"
                            Expect.equal (field "name" entry |> text) "src" "name"
                        | other -> failtest $"{Json.serialize other}"

                        match call f "fs.list" [ str "src" ] |> json with
                        | Json.Array [ entry ] -> Expect.equal (field "path" entry |> text) "src/app.ts" "nested"
                        | other -> failtest $"{Json.serialize other}"

                    testCase "a byte order mark is not text"
                    <| fun () ->
                        let f = fakes (fun _ -> None)

                        f.Fs.AddFile(
                            inWorkspace "bom.txt",
                            Array.append [| 0xEFuy; 0xBBuy; 0xBFuy |] (Encoding.UTF8.GetBytes "x")
                        )

                        Expect.equal (call f "fs.read" [ str "bom.txt" ] |> json |> field "text" |> text) "x" "text"

                    testCase "failures carry their kind as the code"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        Expect.equal (failedCode (call f "fs.read" [ str "missing.ts" ])) "notFound" "not found"
                        Expect.equal (failedCode (call f "fs.stat" [ str "missing.ts" ])) "notFound" "stat"
                        f.Fs.AddFile(inWorkspace "bin.dat", [| 0xFFuy; 0xFEuy; 0x00uy |])
                        Expect.equal (failedCode (call f "fs.read" [ str "bin.dat" ])) "notText" "binary"
                        f.Fs.AddText(inWorkspace "big.txt", String.replicate (settings.ReadBytes + 1) "x")
                        Expect.equal (failedCode (call f "fs.read" [ str "big.txt" ])) "tooLarge" "too large"

                    testCase "fs.read refuses files content exclusions keep from models, with why"
                    <| fun () ->
                        let exclusions =
                            match
                                Lem.Models.Exclusions.create
                                    [
                                        {
                                            Origin = "host"
                                            Patterns = [ "*.env"; "secrets/" ]
                                        }
                                    ]
                            with
                            | Ok e -> e
                            | Error issues -> failtest (string issues)

                        let excluding =
                            { settings with
                                Exclusions = exclusions
                            }

                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace ".env", "TOKEN=SECRET")
                        f.Fs.AddDirectory(inWorkspace "secrets")
                        f.Fs.AddText(inWorkspace "secrets/k.txt", "SECRET")
                        f.Fs.AddText(inWorkspace "readme.md", "hello")

                        let read (path: string) =
                            run
                                f.Env
                                (HostBinding.dispatch
                                    (CoreBindings.all excluding)
                                    {
                                        CellId = Some "c1"
                                        Binding = "fs.read"
                                        Args = [ str path ]
                                    })

                        let workspaceName = System.IO.Path.GetFileName(workspace.TrimEnd([| '/'; '\\' |]))

                        for path in
                            [
                                ".env"
                                "./secrets/k.txt"
                                @"secrets\k.txt"
                                inWorkspace "secrets/k.txt"
                                "../" + workspaceName + "/secrets/k.txt"
                            ] do
                            match read path with
                            | Error(HostCallError.Failed("excluded", message, Some data)) ->
                                Expect.isFalse (message.Contains "SECRET") $"{path}: no content"
                                Expect.equal (field "origin" data |> text) "host" $"{path}: the origin"
                            | other -> failtest $"{path}: {other}"

                        Expect.equal (read "readme.md" |> json |> field "text" |> text) "hello" "other files"

                        Expect.equal
                            (CoreBindings.exclusionPath excluding (inWorkspace "a/../b/c.txt"))
                            "b/c.txt"
                            "relative"

                        Expect.equal (CoreBindings.exclusionPath excluding workspace) "" "the workspace"

                        Expect.equal
                            (call f "fs.read" [ str ".env" ] |> json |> field "text" |> text)
                            "TOKEN=SECRET"
                            "no exclusions"

                    testCase "patches apply together, and a stale digest fails them all"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddDirectory(inWorkspace "src")
                        f.Fs.AddText(inWorkspace "src/a.ts", "a1\na2\n")
                        let read = call f "fs.read" [ str "src/a.ts" ] |> json
                        let digest = field "digest" read |> text

                        let patches =
                            $$"""[{"op": "edit", "path": "src/a.ts", "digest": "{{digest}}", "edits": [{"line": 2, "count": 1, "lines": ["b2"]}]},
                                  {"op": "create", "path": "src/b.ts", "text": "new\n"}]"""

                        match call f "fs.patch" [ inline' patches ] |> json with
                        | Json.Array [ a; b ] ->
                            Expect.equal (field "path" a |> text) "src/a.ts" "edited"
                            Expect.equal (field "path" b |> text) "src/b.ts" "created"
                        | other -> failtest $"{Json.serialize other}"

                        Expect.equal
                            (call f "fs.read" [ str "src/a.ts" ] |> json |> field "text" |> text)
                            "a1\nb2\n"
                            "edited"

                        let stale =
                            $$"""[{"op": "edit", "path": "src/a.ts", "digest": "{{digest}}", "edits": [{"line": 1, "count": 1, "lines": ["x"]}]}]"""

                        Expect.equal (failedCode (call f "fs.patch" [ inline' stale ])) "stale" "stale"
                ]

            testList
                "ranged reads and anchored edits"
                [
                    let lines (count: int) =
                        String.Join("", [ for i in 1..count -> $"line {i}\n" ])

                    let decodeRange (json: Json) =
                        match CoreBindings.Codecs.fileRange.Decode json with
                        | Ok range -> range
                        | Error issues -> failtest (string issues)

                    let editedOf (result: Result<Value, HostCallError>) : Edited =
                        match CoreBindings.Codecs.edited.Decode(json result) with
                        | Ok edited -> edited
                        | Error issues -> failtest (string issues)

                    let change (old: string) (replacement: string) =
                        Json.Object [ "old", Json.String old; "new", Json.String replacement ]

                    testCase "a ranged read gives those lines, the whole file's digest and line count"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", lines 10)
                        let whole = call f "fs.read" [ str "a.txt" ] |> json
                        Expect.equal (field "start" whole) (Json.int 1) "a whole file starts at 1"
                        Expect.equal (field "end" whole) (Json.int 10) "and ends at its last line"
                        let part = call f "fs.read" [ str "a.txt"; inline' """{"lines": [3, 4]}""" ] |> json
                        Expect.equal (field "text" part |> text) "line 3\nline 4\n" "those lines"
                        Expect.equal (field "start" part, field "end" part) (Json.int 3, Json.int 4) "where"
                        Expect.equal (field "digest" part) (field "digest" whole) "the file's digest"
                        Expect.equal (field "lines" part) (Json.int 10) "the file's lines"
                        Expect.equal (field "size" part) (field "size" whole) "the file's size"

                        let tail =
                            call f "fs.read" [ str "a.txt"; inline' """{"lines": [9, 20]}""" ] |> json

                        Expect.equal (field "end" tail) (Json.int 10) "lines past the end are left out"

                        let after =
                            call f "fs.read" [ str "a.txt"; inline' """{"lines": [11, 12]}""" ] |> json

                        Expect.equal
                            (field "text" after |> text, field "end" after)
                            ("", Json.int 10)
                            "an empty range at the end"

                        Expect.equal
                            (failedCode (call f "fs.read" [ str "a.txt"; inline' """{"lines": [12, 13]}""" ]))
                            "outOfRange"
                            "beyond it"

                        match call f "fs.read" [ str "a.txt"; inline' """{"lines": [4, 3]}""" ] with
                        | Error(HostCallError.InvalidArguments _) -> ()
                        | other -> failtest $"backwards: {other}"

                    testCase "fs.edit replaces text that occurs once, and gives the lines it left as a fresh range"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", "one\ntwo\nthree\n")

                        let edited =
                            call f "fs.edit" [ str "a.txt"; Value.Inline(change "two" "2\n2b") ] |> editedOf

                        Expect.equal (readText f "a.txt") "one\n2\n2b\nthree\n" "edited"
                        Expect.equal edited.Path "a.txt" "the path"
                        Expect.equal edited.Lines 4 "its lines"
                        Expect.equal edited.Replacements 1 "one"

                        Expect.equal
                            edited.Digest
                            (BlobHash.ofBytes (Encoding.UTF8.GetBytes "one\n2\n2b\nthree\n"))
                            "the new digest"

                        match edited.Ranges with
                        | [ range ] ->
                            Expect.equal (range.Start, range.End, range.Text) (2, 3, "2\n2b\n") "the new lines"
                            Expect.equal range.Digest edited.Digest "of the new version"

                            let again =
                                call
                                    f
                                    "fs.editRange"
                                    [ Value.Inline(CoreBindings.Codecs.fileRange.Encode range); str "two" ]
                                |> editedOf

                            Expect.equal (readText f "a.txt") "one\ntwo\nthree\n" "the same lines edited again"
                            Expect.equal (again.Ranges |> List.map (fun r -> r.Start, r.End)) [ 2, 2 ] "fresh again"
                        | other -> failtest $"{other}"

                    testCase "missing, ambiguous and unchanged text fail as hybrid's edit says them; nothing is written"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", "x x\n")

                        let failure (changes: Json) =
                            match call f "fs.edit" [ str "a.txt"; Value.Inline changes ] with
                            | Error(HostCallError.Failed(code, message, _)) -> code, message
                            | other -> failtest $"{other}"

                        let code, message = failure (change "y" "z")
                        Expect.equal code "missing" "missing"

                        Expect.stringContains
                            message
                            "`old` does not occur in a.txt: copy it from the file as read"
                            "worded"

                        let code, message = failure (change "x" "z")
                        Expect.equal code "ambiguous" "ambiguous"
                        Expect.stringContains message "`old` occurs 2 times in a.txt" "worded"
                        Expect.stringContains message "set `all`" "how"
                        let code, message = failure (change "x x" "x x")

                        Expect.equal
                            (code, message)
                            ("unchanged", "`old` and `new` are the same: nothing to change.")
                            "the same"

                        let code, message = failure (Json.Array [ change "x x" "a"; change "x" "b" ])
                        Expect.equal code "missing" "after the change before it"

                        Expect.stringStarts
                            message
                            "Change 2 of 2: `old` does not occur in a.txt (as the changes before it left it)"
                            "which"

                        Expect.equal (readText f "a.txt") "x x\n" "nothing written"

                        match call f "fs.edit" [ str "a.txt"; Value.Inline(change "" "z") ] with
                        | Error(HostCallError.InvalidArguments _) -> ()
                        | other -> failtest $"empty old: {other}"

                    testCase "all replaces every occurrence; several changes apply in order, written together"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", "x = 1\ny\nx = 2\nz\n")

                        let edited =
                            call
                                f
                                "fs.edit"
                                [
                                    str "a.txt"
                                    Value.Inline(
                                        Json.Array
                                            [
                                                Json.Object
                                                    [
                                                        "old", Json.String "x"
                                                        "new", Json.String "w"
                                                        "all", Json.Bool true
                                                    ]
                                                change "w = 2" "w = 20"
                                                change "z\n" ""
                                            ]
                                    )
                                ]
                            |> editedOf

                        Expect.equal (readText f "a.txt") "w = 1\ny\nw = 20\n" "edited"
                        Expect.equal edited.Replacements 4 "replacements"

                        Expect.equal
                            (edited.Ranges |> List.map (fun r -> r.Start, r.End, r.Text))
                            [ 1, 1, "w = 1\n"; 3, 3, "w = 20\n"; 4, 3, "" ]
                            "a fresh range for each region, in file order"

                    testCase "CRLF files keep their line endings; text matches with either ending"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "w.txt", "a\r\nb\r\nc\r\n")

                        let edited =
                            call f "fs.edit" [ str "w.txt"; Value.Inline(change "a\nb" "A\r\nB\nB2") ]
                            |> editedOf

                        Expect.equal (readText f "w.txt") "A\r\nB\r\nB2\r\nc\r\n" "CRLF kept"

                        Expect.equal
                            (edited.Ranges |> List.map (fun r -> r.Text))
                            [ "A\r\nB\r\nB2\r\n" ]
                            "as in the file"

                        let range =
                            call f "fs.read" [ str "w.txt"; inline' """{"lines": [4, 4]}""" ] |> json

                        Expect.equal (field "text" range |> text) "c\r\n" "a range as it is"
                        call f "fs.editRange" [ Value.Inline range; str "C\n" ] |> editedOf |> ignore
                        Expect.equal (readText f "w.txt") "A\r\nB\r\nB2\r\nC\r\n" "replaced, CRLF"

                    testCase "the edit guard: fs.edit checks the lines it matched were seen, every edit is reported"
                    <| fun () ->
                        let made = ResizeArray<EditMade>()
                        let warned = ResizeArray<string>()
                        let asked = ResizeArray<string * (int * int) list>()
                        // Lines 1-3 of any version were seen.
                        let guard (require: bool) : EditGuard =
                            {
                                Require = require
                                Unseen =
                                    fun path _ touched ->
                                        asked.Add((path, touched))

                                        touched
                                        |> List.choose (fun (first, last) ->
                                            let first = max first 4
                                            if first <= last then Some(first, last) else None)
                                Warn = warned.Add
                                Changed = made.Add
                            }

                        let callWith (s: CoreSettings) (f: Fakes) (binding: string) (args: Value list) =
                            run
                                f.Env
                                (HostBinding.dispatch
                                    (CoreBindings.all s)
                                    {
                                        CellId = Some "c1"
                                        Binding = binding
                                        Args = args
                                    })

                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", lines 6)

                        let warn =
                            { settings with
                                EditGuard = Some(guard false)
                            }

                        let require =
                            { settings with
                                EditGuard = Some(guard true)
                            }

                        // Seen: edited quietly, and reported with its hunks. (Each old text here starts
                        // mid-line: lines an old text covers whole count as seen, below.)
                        callWith require f "fs.edit" [ str "a.txt"; Value.Inline(change " 2\n" " two\n2b\n") ]
                        |> editedOf
                        |> ignore

                        Expect.equal (List.ofSeq asked) [ "a.txt", [ 2, 2 ] ] "the lines old matched"
                        Expect.isEmpty warned "no warning"

                        match List.ofSeq made with
                        | [ m ] ->
                            Expect.equal m.Path "a.txt" "the path"
                            Expect.equal m.Hunks [ 2, 1, 2 ] "line 2 became two lines"
                            Expect.notEqual m.From m.To "a new version"
                        | other -> failtest $"{other}"

                        // Never seen, require: refused, nothing written.
                        let before = readText f "a.txt"

                        match callWith require f "fs.edit" [ str "a.txt"; Value.Inline(change " 5" " five") ] with
                        | Error(HostCallError.Failed("unseen", message, _)) ->
                            Expect.stringContains message "Line 6 of a.txt not shown in this version" "names the lines"
                            Expect.stringContains message "fs.read(\"a.txt\", { lines: [6, 6] })" "and how to read them"
                        | other -> failtest $"{other}"

                        Expect.equal (readText f "a.txt") before "nothing written"
                        Expect.equal made.Count 1 "nothing reported"

                        // Never seen, warn: edited, with a warning.
                        callWith warn f "fs.edit" [ str "a.txt"; Value.Inline(change " 5" " five") ]
                        |> editedOf
                        |> ignore

                        Expect.stringContains (readText f "a.txt") "five" "edited"

                        match List.ofSeq warned with
                        | [ w ] ->
                            Expect.stringContains w "Edit guard: Line 6 of a.txt had not been shown" "the warning"
                        | other -> failtest $"{other}"

                        // An anchor's lines count as seen: editRange is never checked, and is reported.
                        asked.Clear()

                        let range =
                            callWith require f "fs.read" [ str "a.txt"; inline' """{"lines": [7, 7]}""" ]
                            |> json

                        callWith require f "fs.editRange" [ Value.Inline range; str "seven" ]
                        |> editedOf
                        |> ignore

                        Expect.isEmpty asked "not checked"
                        Expect.equal (made |> Seq.last |> _.Hunks) [ 7, 1, 1 ] "reported"

                    testCase "the edit guard: lines a change's old text covers whole count as seen (T152)"
                    <| fun () ->
                        let asked = ResizeArray<(int * int) list>()
                        let made = ResizeArray<EditMade>()

                        // No line was ever shown.
                        let require =
                            { settings with
                                EditGuard =
                                    Some
                                        {
                                            Require = true
                                            Unseen =
                                                fun _ _ touched ->
                                                    asked.Add touched
                                                    touched
                                            Warn = ignore
                                            Changed = made.Add
                                        }
                            }

                        let f = fakes (fun _ -> None)
                        // Harbor's runs: the model typed lines it had as a string or a search's match.
                        f.Fs.AddText(inWorkspace "m.py", "def f(x):\n    return x\n\n\ndef g(x):\n    return -x\n")

                        f.Fs.AddText(inWorkspace "n.txt", "a\nb\na\n")

                        let callEditOf (path: string) (changes: Json) =
                            run
                                f.Env
                                (HostBinding.dispatch
                                    (CoreBindings.all require)
                                    {
                                        CellId = Some "c1"
                                        Binding = "fs.edit"
                                        Args = [ str path; Value.Inline changes ]
                                    })

                        let callEdit = callEditOf "m.py"

                        // Whole lines, typed exactly: nothing to check, edited.
                        callEdit (change "def f(x):\n    return x\n" "def f(x):\n    return 2 * x\n")
                        |> editedOf
                        |> ignore

                        Expect.isEmpty asked "nothing asked"
                        Expect.equal made.Count 1 "edited"

                        // Matched in part: the line without its indentation is checked.
                        match callEdit (change "return -x" "return x") with
                        | Error(HostCallError.Failed("unseen", message, _)) ->
                            Expect.stringContains message "Line 6 of m.py not shown" "the line matched in part"
                        | other -> failtest $"{other}"

                        // Whole lines, but a first line matched from its middle: that one is checked.
                        asked.Clear()

                        match callEdit (change "(x):\n    return -x\n" "(y):\n    return -y\n") with
                        | Error(HostCallError.Failed("unseen", message, _)) ->
                            Expect.equal (List.ofSeq asked) [ [ 5, 5 ] ] "only the line typed in part"
                            Expect.stringContains message "Line 5 of m.py not shown" "names it"
                        | other -> failtest $"{other}"

                        // Every occurrence: checked as before, whole lines or not.
                        asked.Clear()

                        match
                            callEditOf
                                "n.txt"
                                (Json.Object
                                    [ "old", Json.String "a\n"; "new", Json.String "A\n"; "all", Json.Bool true ])
                        with
                        | Error(HostCallError.Failed("unseen", _, _)) ->
                            Expect.equal (List.ofSeq asked) [ [ 1, 1; 3, 3 ] ] "all: checked"
                        | other -> failtest $"{other}"

                        Expect.equal made.Count 1 "nothing else written"


                    testCase "a range whose lines changed is stale, with the lines there now; nothing is written"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", lines 5)

                        let range =
                            call f "fs.read" [ str "a.txt"; inline' """{"lines": [2, 3]}""" ] |> json

                        let unrelated =
                            call f "fs.read" [ str "a.txt"; inline' """{"lines": [5, 5]}""" ] |> json

                        call f "fs.editRange" [ Value.Inline unrelated; str "five" ]
                        |> editedOf
                        |> ignore

                        Expect.equal (readText f "a.txt") "line 1\nline 2\nline 3\nline 4\nfive\n" "edited"

                        call f "fs.editRange" [ Value.Inline range; str "two\nthree" ]
                        |> editedOf
                        |> ignore

                        Expect.equal
                            (readText f "a.txt")
                            "line 1\ntwo\nthree\nline 4\nfive\n"
                            "a range whose lines did not change still applies after another edit"

                        match call f "fs.editRange" [ Value.Inline range; str "x" ] with
                        | Error(HostCallError.Failed("stale", message, Some data)) ->
                            Expect.stringContains message "Lines 2–3 of a.txt are not what the range holds" "why"
                            let now = decodeRange data
                            Expect.equal (now.Start, now.End, now.Text) (2, 3, "two\nthree\n") "the lines there now"
                        | other -> failtest $"{other}"

                        f.Fs.AddText(inWorkspace "short.txt", "a\n")

                        let beyond =
                            Json.Object
                                [
                                    "path", Json.String "short.txt"
                                    "start", Json.int 2
                                    "end", Json.int 3
                                    "text", Json.String "b\nc\n"
                                    "digest", field "digest" range
                                    "lines", Json.int 3
                                ]

                        match call f "fs.editRange" [ Value.Inline beyond; str "x" ] with
                        | Error(HostCallError.Failed("stale", _, Some data)) ->
                            let now = decodeRange data
                            Expect.equal (now.Start, now.End, now.Text) (2, 1, "") "past the end: none"
                        | other -> failtest $"{other}"

                        Expect.equal (readText f "short.txt") "a\n" "nothing written"

                        match call f "fs.editRange" [ Value.Inline range; str "two\nthree\n" ] with
                        | Error(HostCallError.Failed("stale", _, _)) -> ()
                        | other -> failtest $"{other}"

                        let current =
                            call f "fs.read" [ str "a.txt"; inline' """{"lines": [2, 3]}""" ] |> json

                        Expect.equal
                            (failedCode (call f "fs.editRange" [ Value.Inline current; str "two\r\nthree\n" ]))
                            "unchanged"
                            "the same lines"

                    testCase "an empty range inserts; empty text removes the lines"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", "a\nb")

                        let atEnd =
                            call f "fs.read" [ str "a.txt"; inline' """{"lines": [3, 3]}""" ] |> json

                        let edited = call f "fs.editRange" [ Value.Inline atEnd; str "c\nd\n" ] |> editedOf
                        Expect.equal (readText f "a.txt") "a\nb\nc\nd" "appended, without a final line ending as before"
                        Expect.equal (edited.Ranges |> List.map (fun r -> r.Start, r.End)) [ 3, 4 ] "the new lines"

                        let first =
                            call f "fs.read" [ str "a.txt"; inline' """{"lines": [1, 2]}""" ] |> json

                        let removed = call f "fs.editRange" [ Value.Inline first; str "" ] |> editedOf
                        Expect.equal (readText f "a.txt") "c\nd" "removed"

                        Expect.equal
                            (removed.Ranges |> List.map (fun r -> r.Start, r.End))
                            [ 1, 0 ]
                            "an empty range where they were"

                    testCase "edits of files content exclusions keep from models are refused before anything is read"
                    <| fun () ->
                        let exclusions =
                            match
                                Lem.Models.Exclusions.create
                                    [
                                        {
                                            Origin = "host"
                                            Patterns = [ "*.env" ]
                                        }
                                    ]
                            with
                            | Ok e -> e
                            | Error issues -> failtest (string issues)

                        let excluding =
                            { settings with
                                Exclusions = exclusions
                            }

                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace ".env", "TOKEN=SECRET\n")

                        let callWith (binding: string) (args: Value list) =
                            run
                                f.Env
                                (HostBinding.dispatch
                                    (CoreBindings.all excluding)
                                    {
                                        CellId = Some "c1"
                                        Binding = binding
                                        Args = args
                                    })

                        let range =
                            Json.Object
                                [
                                    "path", Json.String ".env"
                                    "start", Json.int 1
                                    "end", Json.int 1
                                    "text", Json.String "x\n"
                                    "digest", Json.String(string (BlobHash.ofBytes [| 1uy |]))
                                    "lines", Json.int 1
                                ]

                        for binding, args in
                            [
                                "fs.read", [ str ".env"; inline' """{"lines": [1, 1]}""" ]
                                "fs.edit", [ str ".env"; Value.Inline(change "SECRET" "x") ]
                                "fs.editRange", [ Value.Inline range; str "x" ]
                            ] do
                            match callWith binding args with
                            | Error(HostCallError.Failed("excluded", message, _)) ->
                                Expect.isFalse (message.Contains "SECRET") $"{binding}: no content"
                            | other -> failtest $"{binding}: {other}"

                        Expect.equal (readText f ".env") "TOKEN=SECRET\n" "unchanged"

                    testCase "a file that changed between the read and the write is not overwritten"
                    <| fun () ->
                        let f = fakes (fun _ -> None)
                        f.Fs.AddText(inWorkspace "a.txt", "a\n")
                        let ops = f.Env.FsOps

                        let racing: Lem.Envd.FsOps =
                            { ops with
                                ApplyPatch =
                                    fun patches cancellation ->
                                        f.Fs.AddText(inWorkspace "a.txt", "changed\n")
                                        ops.ApplyPatch patches cancellation
                            }

                        let result =
                            run
                                { f.Env with FsOps = racing }
                                (HostBinding.dispatch
                                    (CoreBindings.all settings)
                                    {
                                        CellId = None
                                        Binding = "fs.edit"
                                        Args = [ str "a.txt"; Value.Inline(change "a" "b") ]
                                    })

                        Expect.equal (failedCode result) "stale" "stale"
                        Expect.equal (readText f "a.txt") "changed\n" "kept"
                ]

            testList
                "searches"
                [
                    // The files a search finds in, and a shell that prints what grep would.
                    let searching (printed: string) =
                        let f =
                            fakes (fun command ->
                                match command.Spec.Program with
                                | Program.Script "false" -> Some(Ok(ScriptedShell.output 1 printed ""))
                                | _ -> Some(ScriptedShell.ok printed))

                        f.Fs.AddText(inWorkspace "src/retry.ts", "let a = 1\nretry(3)\nlet b = 2\n")
                        f.Fs.AddText(inWorkspace "src/loop.ts", "retry(1)\r\nwhile (true) {}\r\n")
                        f.Fs.AddText(inWorkspace ".env", "retry=SECRET\n")
                        f

                    let searchWith (settings: CoreSettings) (f: Fakes) (command: string) =
                        run
                            f.Env
                            (HostBinding.dispatch
                                (CoreBindings.all settings)
                                {
                                    CellId = None
                                    Binding = "shell.run"
                                    Args = [ str command ]
                                })
                        |> json

                    let search = searchWith searchSettings

                    let matches (result: Json) : FileRange list =
                        match result with
                        | Json.Object members ->
                            match members |> List.tryFind (fun (n, _) -> n = "matches") with
                            | Some(_, value) ->
                                match Codec.decode (Codec.list CoreBindings.Codecs.fileRange) value with
                                | Ok ranges -> ranges
                                | Error issues -> failtest (string issues)
                            | None -> []
                        | _ -> failtest $"not an object: {Json.serialize result}"

                    let found = "src/retry.ts:2:retry(3)\nsrc/loop.ts:1:retry(1)\r\n"

                    testCase "a plain search's lines come back as ranges of their files"
                    <| fun () ->
                        let f = searching found
                        let result = search f "grep -rn retry src"
                        let ranges = matches result
                        Expect.equal (field "stdout" result |> text) found "its output, as it printed it"

                        Expect.equal
                            (ranges |> List.map (fun r -> r.Path, r.Start, r.End, r.Text, r.Lines))
                            [
                                "src/retry.ts", 2, 2, "retry(3)\n", 3
                                "src/loop.ts", 1, 1, "retry(1)\r\n", 2
                            ]
                            "one-line ranges, with the files' own line endings"

                        Expect.equal
                            ranges.Head.Digest
                            (BlobHash.ofBytes (Encoding.UTF8.GetBytes "let a = 1\nretry(3)\nlet b = 2\n"))
                            "the file's digest"

                    testCase "one file searched: its lines without the file's name"
                    <| fun () ->
                        let f = searching "2:retry(3)\n"

                        for command in [ "grep -n retry src/retry.ts"; "rg -n -e retry src/retry.ts" ] do
                            Expect.equal
                                (matches (search f command) |> List.map (fun r -> r.Path, r.Start))
                                [ "src/retry.ts", 2 ]
                                command

                    testCase "paths relative to the command's working directory"
                    <| fun () ->
                        let f = searching "retry.ts:2:retry(3)\n../src/loop.ts:1:retry(1)\n"

                        let result =
                            run
                                f.Env
                                (HostBinding.dispatch
                                    (CoreBindings.all searchSettings)
                                    {
                                        CellId = None
                                        Binding = "shell.run"
                                        Args = [ str "git grep -n retry -- . ../src"; inline' """{"cwd": "src"}""" ]
                                    })
                            |> json

                        Expect.equal
                            (matches result |> List.map (fun r -> r.Path, r.Start))
                            [ "src/retry.ts", 2; "src/loop.ts", 1 ]
                            "relative to the workspace"

                    testCase "a match is a range fs.editRange takes"
                    <| fun () ->
                        let f = searching found
                        let first = matches (search f "rg -n retry") |> List.head

                        let edited =
                            call
                                f
                                "fs.editRange"
                                [ Value.Inline(CoreBindings.Codecs.fileRange.Encode first); str "retry(5)" ]
                            |> json

                        Expect.equal (field "replacements" edited) (Json.int 1) "replaced"
                        Expect.equal (readText f "src/retry.ts") "let a = 1\nretry(5)\nlet b = 2\n" "the line"

                    testCase "no matches unless every line is its file's line"
                    <| fun () ->
                        let none (why: string) (f: Fakes) (command: string) =
                            Expect.isEmpty (matches (search f command)) why

                        // What the command line says.
                        none "not a search" (searching found) "cat src/retry.ts"
                        none "without -n" (searching found) "grep -r retry src"
                        none "a pipe" (searching found) "grep -rn retry src | head"
                        none "a count" (searching found) "grep -rnc retry src"
                        none "file names only" (searching found) "grep -rnl retry src"
                        none "files without" (searching found) "rg -n --files-without-match retry"
                        none "only the matching parts" (searching found) "rg -no retry"
                        none "context" (searching found) "grep -rn -C 2 retry src"
                        none "context, long" (searching found) "rg -n --context=2 retry"
                        none "inverted" (searching found) "git grep -nv retry"
                        none "standard input" (searching "2:retry(3)\n") "grep -n retry"
                        none "a failed command" (searching found) "false"
                        none "a list of commands" (searching found) "grep -rn retry src || false"

                        // What it printed.
                        none
                            "a line that is not its file's (it changed since)"
                            (searching "src/retry.ts:2:retry(4)\n")
                            "grep -rn retry src"

                        none "a line past the end" (searching "src/retry.ts:9:retry(3)\n") "grep -rn retry src"
                        none "a file that is not there" (searching "src/gone.ts:1:retry(3)\n") "grep -rn retry src"
                        none "a path with a colon" (searching "src/a:b.ts:2:retry(3)\n") "grep -rn retry src"

                        none
                            "a line that is not a file line"
                            (searching (found + "Binary file x matches\n"))
                            "grep -rn retry src"

                        let outside = searching (path [ "etc"; "hosts" ] + ":1:retry\n")
                        outside.Fs.AddText(path [ "etc"; "hosts" ], "retry\n")
                        none "outside the workspace" outside "grep -rn retry /etc"

                        let many = String.replicate (Searches.MaxMatches + 1) "src/retry.ts:2:retry(3)\n"
                        none "more lines than the bound" (searching many) "grep -rn retry src"

                        let cut = { searchSettings with OutputChars = 30 }

                        Expect.isEmpty
                            (matches (searchWith cut (searching found) "grep -rn retry src"))
                            "output longer than what is shown (the result keeps it whole: T148)"

                    testCase "excluded files and files the sandbox denies give none"
                    <| fun () ->
                        let exclusions =
                            match
                                Lem.Models.Exclusions.create
                                    [
                                        {
                                            Origin = "host"
                                            Patterns = [ "*.env" ]
                                        }
                                    ]
                            with
                            | Ok e -> e
                            | Error issues -> failtest (string issues)

                        let printed = ".env:1:retry=SECRET\n"

                        let f = searching printed

                        Expect.isEmpty
                            (matches (
                                searchWith
                                    { searchSettings with
                                        Exclusions = exclusions
                                    }
                                    f
                                    "grep -rn retry ."
                            ))
                            "excluded"

                        let policy: SandboxPolicy =
                            {
                                Workspace = workspace
                                WorkspaceAccess = WorkspaceAccess.ReadWrite
                                Writable = []
                                Readable = []
                                Protected = []
                                Denied = [ inWorkspace ".env" ]
                                Temp = None
                                Network = NetworkAccess.Allowed
                            }

                        Expect.isEmpty
                            (matches (
                                searchWith
                                    { searchSettings with
                                        Sandbox = Some policy
                                    }
                                    f
                                    "grep -rn retry ."
                            ))
                            "denied"

                        Expect.equal
                            (matches (
                                searchWith
                                    { searchSettings with
                                        Sandbox = Some policy
                                    }
                                    (searching found)
                                    "grep -rn retry src"
                             )
                             |> List.length)
                            2
                            "the rest of the workspace is readable"
                ]

            testList
                "repo.grep and repo.files"
                [
                    let repo () =
                        let f = fakes (fun _ -> None)

                        for dir in [ "src"; "src/gen"; "node_modules"; ".github"; "secrets" ] do
                            f.Fs.AddDirectory(inWorkspace dir)

                        f.Fs.AddText(inWorkspace ".gitignore", "node_modules/\ngen/\n")
                        f.Fs.AddText(inWorkspace "src/retry.ts", "let a = 1\nretry(3)\nlet b = 2\nretry(4)\n")
                        f.Fs.AddText(inWorkspace "src/loop.ts", "\uFEFFretry(1)\r\nwhile (true) {}\r\n")
                        f.Fs.AddText(inWorkspace "src/gen/out.ts", "retry(9)\n")
                        f.Fs.AddText(inWorkspace "node_modules/m.ts", "retry(9)\n")
                        f.Fs.AddText(inWorkspace ".github/ci.yml", "retry: 2\n")
                        f.Fs.AddText(inWorkspace ".env", "retry=SECRET\n")
                        f.Fs.AddText(inWorkspace "secrets/k.txt", "retry SECRET\n")
                        f.Fs.AddText(inWorkspace "notes.md", "a.b(c) and retry\n")
                        f

                    let callWith (s: CoreSettings) (f: Fakes) (binding: string) (args: Value list) =
                        run
                            f.Env
                            (HostBinding.dispatch
                                (CoreBindings.all s)
                                {
                                    CellId = Some "c1"
                                    Binding = binding
                                    Args = args
                                })

                    let grepWith (s: CoreSettings) (f: Fakes) (args: Value list) =
                        match callWith s f "repo.grep" args with
                        | Ok value ->
                            match Value.decode CoreBindings.Codecs.grepResult value with
                            | Ok result -> result
                            | Error issues -> failtest (string issues)
                        | Error e -> failtest (string e)

                    let grep = grepWith settings

                    let places (result: GrepResult) =
                        result.Matches |> List.map (fun m -> m.Range.Path, m.Range.Start, m.Column)

                    let counts (result: GrepResult) =
                        result.Files |> List.map (fun f -> f.Path, f.Matches)

                    let files (s: CoreSettings) (f: Fakes) (args: Value list) =
                        match callWith s f "repo.files" args with
                        | Ok value ->
                            match Value.decode CoreBindings.Codecs.repoFiles value with
                            | Ok result -> result
                            | Error issues -> failtest (string issues)
                        | Error e -> failtest (string e)

                    let exclusions =
                        match
                            Lem.Models.Exclusions.create
                                [
                                    {
                                        Origin = "host"
                                        Patterns = [ "secrets/"; "*.md" ]
                                    }
                                ]
                        with
                        | Ok e -> e
                        | Error issues -> failtest (string issues)

                    testCase "matches are ranges of the files, skipping ignored, hidden and binary files"
                    <| fun () ->
                        let f = repo ()
                        f.Fs.AddFile(inWorkspace "src/bin.dat", Array.append (Encoding.UTF8.GetBytes "retry") [| 0uy |])
                        let result = grep f [ str "retry\\(" ]

                        Expect.equal
                            (places result)
                            [ "src/loop.ts", 1, 2; "src/retry.ts", 2, 1; "src/retry.ts", 4, 1 ]
                            "in walk order; the byte order mark counts as a column"

                        Expect.equal (counts result) [ "src/loop.ts", 1; "src/retry.ts", 2 ] "lines per file"

                        Expect.isFalse result.Truncated "all of them"
                        let first = result.Matches.Head.Range

                        Expect.equal
                            first.Text
                            "retry(1)\r\n"
                            "the line as the file has it, without the byte order mark"

                        Expect.equal first.Lines 2 "the file's lines"

                        let read = call f "fs.read" [ str "src/loop.ts" ] |> json

                        Expect.equal
                            (field "digest" read)
                            (CoreBindings.Codecs.digest.Encode first.Digest)
                            "the digest fs.read gives"

                    testCase "a match is an anchor fs.editRange takes"
                    <| fun () ->
                        let f = repo ()
                        let result = grep f [ str "retry\\(4\\)" ]
                        let matchJson = field "matches" (CoreBindings.Codecs.grepResult.Encode result)

                        let whole =
                            match matchJson with
                            | Json.Array [ m ] -> m
                            | other -> failtest (Json.serialize other)

                        Expect.equal (Codec.decode Codec.int (field "column" whole)) (Ok 1) "with its column"
                        call f "fs.editRange" [ Value.Inline whole; str "retry(5)\n" ] |> json |> ignore
                        Expect.equal (readText f "src/retry.ts") "let a = 1\nretry(3)\nlet b = 2\nretry(5)\n" "edited"

                    testCase "options: path, globs, case, literal text, context, max and hidden files"
                    <| fun () ->
                        let f = repo ()
                        let options (text: string) = inline' text

                        Expect.equal
                            (places (grep f [ str "retry"; options """{"path":"src","glob":["retry.*"]}""" ]))
                            [ "src/retry.ts", 2, 1; "src/retry.ts", 4, 1 ]
                            "a directory and a glob"

                        Expect.equal
                            (places (grep f [ str "retry"; options """{"glob":["!loop.ts","*.ts"]}""" ]))
                            [ "src/retry.ts", 2, 1; "src/retry.ts", 4, 1 ]
                            "a glob that excludes"

                        Expect.equal
                            (places (grep f [ str "RETRY\\(3"; options """{"ignoreCase":true}""" ]))
                            [ "src/retry.ts", 2, 1 ]
                            "ignoring case"

                        Expect.equal
                            (places (grep f [ str "a.b(c)"; options """{"literal":true}""" ]))
                            [ "notes.md", 1, 1 ]
                            "literal text"

                        let around = grep f [ str "retry\\(3"; options """{"context":1}""" ]

                        Expect.equal
                            (around.Matches.Head.Context |> Option.map (fun r -> r.Start, r.End, r.Text))
                            (Some(1, 3, "let a = 1\nretry(3)\nlet b = 2\n"))
                            "context as a range"

                        let capped = grep f [ str "retry"; options """{"max":1}""" ]
                        Expect.equal (places capped) [ "notes.md", 1, 12 ] "the first"
                        Expect.isTrue capped.Truncated "more there"

                        Expect.equal
                            (counts capped)
                            [ "notes.md", 1; "secrets/k.txt", 1; "src/loop.ts", 1; "src/retry.ts", 2 ]
                            "every file counted"

                        Expect.equal
                            (places (grep f [ str "retry:"; options """{"hidden":true}""" ]))
                            [ ".github/ci.yml", 1, 1 ]
                            "hidden files when asked"

                    testCase "excluded files and files the sandbox denies are never shown"
                    <| fun () ->
                        let f = repo ()

                        let excluding =
                            { settings with
                                Exclusions = exclusions
                            }

                        let result = grepWith excluding f [ str "retry"; inline' """{"hidden":true}""" ]
                        let shownPaths = counts result |> List.map fst
                        Expect.isFalse (List.contains "secrets/k.txt" shownPaths) "an excluded directory"
                        Expect.isFalse (List.contains "notes.md" shownPaths) "an excluded file"
                        Expect.isTrue (List.contains ".env" shownPaths) "the rest"

                        Expect.equal
                            (failedCode (callWith excluding f "repo.grep" [ str "x"; inline' """{"path":"secrets"}""" ]))
                            "excluded"
                            "searching an excluded directory"

                        let policy: SandboxPolicy =
                            {
                                Workspace = workspace
                                WorkspaceAccess = WorkspaceAccess.ReadWrite
                                Writable = []
                                Readable = []
                                Protected = []
                                Denied = [ inWorkspace ".env" ]
                                Temp = None
                                Network = NetworkAccess.Allowed
                            }

                        let confined =
                            grepWith
                                { settings with Sandbox = Some policy }
                                f
                                [ str "SECRET"; inline' """{"hidden":true}""" ]

                        Expect.equal (counts confined) [ "secrets/k.txt", 1 ] "denied by the sandbox"

                    testCase "searches stay in the workspace, and bad patterns say why"
                    <| fun () ->
                        let f = repo ()

                        Expect.equal
                            (failedCode (call f "repo.grep" [ str "x"; inline' """{"path":".."}""" ]))
                            "outside"
                            "above the workspace"

                        Expect.equal
                            (failedCode (call f "repo.grep" [ str "(unclosed" ]))
                            "invalidQuery"
                            "a bad pattern"

                        Expect.equal (failedCode (call f "repo.grep" [ str "(a)\\1" ])) "invalidQuery" "a backreference"

                    testCase "a path naming a file searches that file, as a directory search finds it"
                    <| fun () ->
                        let f = repo ()
                        // As a SWE-bench run asked (it failed notADirectory in 360 cells, T149).
                        f.Fs.AddDirectory(inWorkspace "requests")

                        f.Fs.AddText(
                            inWorkspace "requests/models.py",
                            "class Request(object):\n    def __init__(self, data=None):\n        data = [] if data is None else data\n        self.data = data\n"
                        )

                        let options (text: string) = inline' text

                        let named =
                            grep
                                f
                                [
                                    str "data = \\[\\] if|data=None|self.data"
                                    options """{"path":"requests/models.py"}"""
                                ]

                        Expect.equal
                            (places named)
                            [
                                "requests/models.py", 2, 24
                                "requests/models.py", 3, 9
                                "requests/models.py", 4, 9
                            ]
                            "its lines, as ranges of the file"

                        Expect.equal (counts named) [ "requests/models.py", 3 ] "counted"

                        for pattern, extra in
                            [
                                "retry", ""
                                "retry\\(", ""
                                "retry", """, "context": 1"""
                                "retry", """, "max": 1"""
                                "RETRY", """, "ignoreCase": true"""
                                "while (", """, "literal": true"""
                            ] do
                            for file in [ "retry.ts"; "loop.ts" ] do
                                Expect.equal
                                    (grep f [ str pattern; options $$"""{"path":"src/{{file}}"{{extra}}}""" ])
                                    (grep f [ str pattern; options $$"""{"path":"src","glob":["{{file}}"]{{extra}}}""" ])
                                    $"{pattern}{extra} in {file}: as in a search of its directory"

                        let absolute =
                            grep
                                f
                                [
                                    str "retry"
                                    Value.Inline(Json.Object [ "path", Json.String(inWorkspace "src/retry.ts") ])
                                ]

                        Expect.equal (places absolute) [ "src/retry.ts", 2, 1; "src/retry.ts", 4, 1 ] "an absolute path"

                    testCase "a named file is searched even if ignored, hidden or outside the globs"
                    <| fun () ->
                        let f = repo ()
                        let options (text: string) = inline' text

                        Expect.equal
                            (places (grep f [ str "retry"; options """{"path":"src/gen/out.ts"}""" ]))
                            [ "src/gen/out.ts", 1, 1 ]
                            "ignored by .gitignore"

                        Expect.equal
                            (places (grep f [ str "retry"; options """{"path":".github/ci.yml"}""" ]))
                            [ ".github/ci.yml", 1, 1 ]
                            "hidden"

                        Expect.equal
                            (places (grep f [ str "retry"; options """{"path":"src/retry.ts","glob":["*.py"]}""" ]))
                            [ "src/retry.ts", 2, 1; "src/retry.ts", 4, 1 ]
                            "outside the globs"

                        f.Fs.AddFile(
                            inWorkspace "src/bin.dat",
                            Array.append (Encoding.UTF8.GetBytes "retry\n") [| 0uy |]
                        )

                        Expect.equal
                            (places (grep f [ str "retry"; options """{"path":"src/bin.dat"}""" ]))
                            [ "src/bin.dat", 1, 1 ]
                            "a zero byte: fs.read reads it"

                        let none = grep f [ str "nowhere"; options """{"path":"src/retry.ts"}""" ]
                        Expect.isEmpty none.Matches "no matches"
                        Expect.isEmpty none.Files "nothing counted"
                        Expect.isFalse none.Truncated "nothing left out"

                    testCase "a named file is refused as fs.read refuses it"
                    <| fun () ->
                        let f = repo ()
                        let options (text: string) = inline' text

                        let excluding =
                            { settings with
                                Exclusions = exclusions
                            }

                        let refused (s: CoreSettings) (path: string) =
                            callWith s f "repo.grep" [ str "retry"; options $$"""{"path":"{{path}}"}""" ]

                        Expect.equal (failedCode (refused excluding "notes.md")) "excluded" "an excluded file"

                        Expect.equal
                            (failedCode (refused excluding "secrets/k.txt"))
                            "excluded"
                            "in an excluded directory"

                        Expect.equal (failedCode (refused settings "src/missing.ts")) "notFound" "missing"
                        Expect.equal (failedCode (refused settings "src/retry.ts/x")) "notFound" "through a file"

                        let workspaceName = IO.Path.GetFileName(workspace.TrimEnd([| '/'; '\\' |]))

                        Expect.equal
                            (failedCode (refused settings ("../" + workspaceName + "2/a.ts")))
                            "outside"
                            "outside the workspace"

                        f.Fs.AddFile(inWorkspace "src/latin1.txt", [| 0x72uy; 0xE9uy; 0x0Auy |])
                        Expect.equal (failedCode (refused settings "src/latin1.txt")) "notText" "not UTF-8"

                        let policy: SandboxPolicy =
                            {
                                Workspace = workspace
                                WorkspaceAccess = WorkspaceAccess.ReadWrite
                                Writable = []
                                Readable = []
                                Protected = []
                                Denied = [ inWorkspace ".env" ]
                                Temp = None
                                Network = NetworkAccess.Allowed
                            }

                        match refused { settings with Sandbox = Some policy } ".env" with
                        | Error(HostCallError.Denied _) -> ()
                        | other -> failtest $"denied by the sandbox: {other}"

                    testCase "context up to 50 lines"
                    <| fun () ->
                        let f = repo ()
                        let lines = String.Join("", [ for i in 1..120 -> $"line {i}\n" ])
                        f.Fs.AddText(inWorkspace "src/long.txt", lines)

                        let around =
                            grep f [ str "^line 60$"; inline' """{"path":"src/long.txt","context":50}""" ]

                        Expect.equal
                            (around.Matches
                             |> List.map (fun m -> m.Context |> Option.map (fun r -> r.Start, r.End)))
                            [ Some(10, 110) ]
                            "50 lines on each side"

                        match callWith settings f "repo.grep" [ str "x"; inline' """{"context":51}""" ] with
                        | Error(HostCallError.InvalidArguments _) -> ()
                        | other -> failtest $"51: {other}"

                    testCase "files up to ReadBytes are read whole and searched; larger ones are not"
                    <| fun () ->
                        let f = repo ()
                        // A data file as large as the one a Terminal-Bench task gave (1.6 MB of G-code).
                        let line (i: int) =
                            $"G1 X{i % 200}.{i % 10} Y{i % 150}.5 E{i}.25\n"

                        let builder = StringBuilder()
                        let mutable count = 0

                        while builder.Length < 2_000_000 do
                            count <- count + 1
                            builder.Append(line count) |> ignore

                        builder.Append "M486 S1 ; the end\n" |> ignore
                        let data = builder.ToString()
                        f.Fs.AddDirectory(inWorkspace "data")
                        f.Fs.AddText(inWorkspace "data/print.gcode", data)

                        let read = call f "fs.read" [ str "data/print.gcode" ] |> json
                        Expect.equal (field "text" read |> text) data "whole"
                        Expect.equal (field "size" read) (Json.int data.Length) "its size"

                        let ranged =
                            call f "fs.read" [ str "data/print.gcode"; inline' """{"lines":[2,3]}""" ]
                            |> json

                        Expect.equal (field "text" ranged |> text) (line 2 + line 3) "a ranged read"

                        let last = "data/print.gcode", count + 1, 1
                        Expect.equal (places (grep f [ str "^M486" ])) [ last ] "found in a search of the workspace"

                        Expect.equal
                            (places (grep f [ str "^M486"; inline' """{"path":"data/print.gcode"}""" ]))
                            [ last ]
                            "and when named"

                        let tooLarge = data + String.replicate (settings.ReadBytes - data.Length + 1) "x"
                        f.Fs.AddText(inWorkspace "data/print.gcode", tooLarge)

                        match call f "fs.read" [ str "data/print.gcode" ] with
                        | Error(HostCallError.Failed("tooLarge", message, _)) ->
                            Expect.stringContains message "read parts of it with a command" "what to do instead"
                        | other -> failtest $"{other}"

                        Expect.equal
                            (failedCode (call f "fs.read" [ str "data/print.gcode"; inline' """{"lines":[1,2]}""" ]))
                            "tooLarge"
                            "a ranged read of it too"

                        Expect.isEmpty (grep f [ str "^M486" ]).Files "skipped by a search of the workspace"

                        match
                            callWith settings f "repo.grep" [ str "^M486"; inline' """{"path":"data/print.gcode"}""" ]
                        with
                        | Error(HostCallError.Failed("tooLarge", message, _)) ->
                            Expect.stringContains message "search it with a command" "what to do instead"
                        | other -> failtest $"named: {other}"

                    testCase "matches stop when their lines and context fill ReadBytes"
                    <| fun () ->
                        let f = repo ()
                        // The first match and its context hold 21 characters, the second 28: 49 fit in 50.
                        let small = { settings with ReadBytes = 50 }
                        f.Fs.AddText(inWorkspace "src/m.txt", "match1\nmatch2\nmatch3\nmatch4\n")

                        for options in
                            [
                                """{"path":"src","glob":["m.txt"],"context":1}"""
                                """{"path":"src/m.txt","context":1}"""
                            ] do
                            let result = grepWith small f [ str "match"; inline' options ]

                            Expect.equal
                                (places result)
                                [ "src/m.txt", 1, 1; "src/m.txt", 2, 1 ]
                                $"{options}: what fits"

                            Expect.isTrue result.Truncated $"{options}: more matched"
                            Expect.equal (counts result) [ "src/m.txt", 4 ] $"{options}: all counted"

                    testCase "repo.files lists the workspace's files ripgrep's way"
                    <| fun () ->
                        let f = repo ()

                        Expect.equal
                            (files settings f []).Files
                            [ "notes.md"; "secrets/k.txt"; "src/loop.ts"; "src/retry.ts" ]
                            "ignored and hidden files skipped"

                        Expect.equal
                            (files
                                { settings with
                                    Exclusions = exclusions
                                }
                                f
                                [])
                                .Files
                            [ "src/loop.ts"; "src/retry.ts" ]
                            "excluded files skipped"

                        Expect.equal
                            (files settings f [ inline' """{"path":"src","glob":["loop.*"]}""" ]).Files
                            [ "src/loop.ts" ]
                            "a directory and a glob"

                        let capped = files settings f [ inline' """{"max":2,"hidden":true}""" ]
                        Expect.equal capped.Files [ ".env"; ".gitignore" ] "the first two, hidden ones too"
                        Expect.isTrue capped.Truncated "more there"
                ]

            testList
                "shell.run on this machine"
                [
                    let withWorkspace (body: Env -> CoreSettings -> unit) =
                        let dir =
                            IO.Path.Combine(IO.Path.GetTempPath(), "core-bindings-" + Guid.NewGuid().ToString("N"))

                        IO.Directory.CreateDirectory dir |> ignore

                        let env: Env =
                            {
                                Clock = SystemClock.clock
                                FsRead = LocalFs.read
                                Fs = LocalFs.write
                                FsOps = Lem.Envd.FsOpsOver.create LocalFs.read LocalFs.write
                                Shell = LocalShell.create (LocalShell.defaultShell ()) dir
                                Scope = Scope.root
                            }

                        try
                            body env { searchSettings with Workspace = dir }
                        finally
                            try
                                IO.Directory.Delete(dir, true)
                            with _ ->
                                ()

                    let shellRun (env: Env) (settings: CoreSettings) (command: string) (options: string) =
                        run
                            env
                            (HostBinding.dispatch
                                (CoreBindings.all settings)
                                {
                                    CellId = None
                                    Binding = "shell.run"
                                    Args = [ str command; inline' options ]
                                })
                        |> json

                    let alive (pid: int) =
                        try
                            if OperatingSystem.IsLinux() then
                                let stat = IO.File.ReadAllText $"/proc/{pid}/stat"
                                let close = stat.LastIndexOf ')'
                                close > 0 && close + 2 < stat.Length && not ("ZX".Contains stat[close + 2])
                            else
                                use proc = Diagnostics.Process.GetProcessById pid
                                not proc.HasExited
                        with _ ->
                            false

                    testCase "a command that times out keeps what it printed, and its children are killed"
                    <| fun () ->
                        withWorkspace (fun env settings ->
                            let command =
                                if OperatingSystem.IsWindows() then
                                    "Write-Output started; $p = Start-Process -FilePath pwsh -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 60' -NoNewWindow -PassThru; Write-Output \"child $($p.Id)\"; $p.WaitForExit()"
                                else
                                    "echo started; sleep 60 & echo \"child $!\"; wait"

                            let started = DateTime.UtcNow
                            let result = shellRun env settings command """{"timeoutMs": 3000}"""
                            Expect.equal (field "timedOut" result) (Json.Bool true) "timed out"

                            Expect.isLessThan
                                (DateTime.UtcNow - started)
                                (TimeSpan.FromSeconds 30.0)
                                "it did not wait for the children"

                            let stdout = (field "stdout" result |> text).Replace("\r\n", "\n")
                            Expect.stringStarts stdout "started\nchild " "what it printed"
                            let child = int (stdout.Substring("started\nchild ".Length).Trim())
                            let mutable waited = 0

                            while alive child && waited < 100 do
                                Threading.Thread.Sleep 100
                                waited <- waited + 1

                            Expect.isFalse (alive child) "its child was killed")

                    testCase "a plain search's matches, checked against the files"
                    <| fun () ->
                        if OperatingSystem.IsWindows() then
                            skiptest "grep: Windows has no grep (git grep needs a repository)"

                        withWorkspace (fun env settings ->
                            IO.Directory.CreateDirectory(IO.Path.Combine(settings.Workspace, "src"))
                            |> ignore

                            IO.File.WriteAllText(IO.Path.Combine(settings.Workspace, "src", "a.ts"), "x\nretry(3)\n")
                            IO.File.WriteAllText(IO.Path.Combine(settings.Workspace, "b.ts"), "retry(1)\r\ny\r\n")

                            let result = shellRun env settings "grep -rn retry ." "{}"

                            let ranges =
                                match result with
                                | Json.Object members ->
                                    match members |> List.tryFind (fun (n, _) -> n = "matches") with
                                    | Some(_, value) ->
                                        match Codec.decode (Codec.list CoreBindings.Codecs.fileRange) value with
                                        | Ok ranges -> ranges
                                        | Error issues -> failtest (string issues)
                                    | None -> failtest $"no matches: {Json.serialize result}"
                                | _ -> failtest "not an object"

                            Expect.equal
                                (ranges |> List.map (fun r -> r.Path, r.Start, r.Text) |> List.sort)
                                [ "b.ts", 1, "retry(1)\r\n"; "src/a.ts", 2, "retry(3)\n" ]
                                "both lines"

                            let piped = shellRun env settings "grep -rn retry . | sort" "{}"

                            Expect.isFalse
                                (match piped with
                                 | Json.Object m -> m |> List.exists (fun (n, _) -> n = "matches")
                                 | _ -> true)
                                "a pipe: none")
                ]

            testCase "the declarations name every binding with its schemas"
            <| fun () ->
                let paths = CoreBindings.all<Env> settings |> List.map (fun b -> b.Decl.Path)

                Expect.equal
                    paths
                    [
                        "shell.run"
                        "fs.read"
                        "fs.write"
                        "fs.list"
                        "fs.stat"
                        "fs.patch"
                        "fs.edit"
                        "fs.editRange"
                        "blobs.read"
                        "repo.grep"
                        "repo.files"
                    ]
                    "paths"
        ]
