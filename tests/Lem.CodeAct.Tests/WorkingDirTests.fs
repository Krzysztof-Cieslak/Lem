/// A kernel's working directory (T147, `WorkingDir`): paths joined to it and shown relative to it,
/// calls rewritten so the guards see workspace paths, and results shown relative to it.
module Lem.CodeAct.Tests.WorkingDirTests

open Expecto
open Lem.Contracts
open Lem.Kernel
open Lem.Sdk
open Lem.Grants
open Lem.CodeAct

let private lane = ".lane/trees/t1"

let private call (binding: string) (args: Json list) : HostCall =
    {
        CellId = Some "t1-s1-1"
        Binding = binding
        Args = args |> List.map Value.Inline
    }

let private argsOf (call: HostCall) : Json list =
    call.Args
    |> List.map (fun value ->
        match value with
        | Value.Inline json -> json
        | other -> failtest $"not inline: {other}")

let private rewritten (binding: string) (args: Json list) : Json list =
    argsOf (WorkingDir.rewrite Os.Linux lane (call binding args))

[<Tests>]
let tests =
    testList
        "WorkingDir"
        [
            test "join resolves against the directory; absolute paths stay" {
                Expect.equal (WorkingDir.join Os.Linux lane "src/a.fs") ".lane/trees/t1/src/a.fs" "below"
                Expect.equal (WorkingDir.join Os.Linux lane "./src//a.fs") ".lane/trees/t1/src/a.fs" "dots"
                Expect.equal (WorkingDir.join Os.Linux lane "..") ".lane/trees" "up"
                Expect.equal (WorkingDir.join Os.Linux lane "../../..") "." "the workspace"
                Expect.equal (WorkingDir.join Os.Linux lane "../../../../x") "../x" "outside: .. kept"
                Expect.equal (WorkingDir.join Os.Linux lane "/etc/hosts") "/etc/hosts" "absolute"
                Expect.equal (WorkingDir.join Os.Windows "a\\b" "c\\d") "a/b/c/d" "Windows separators"
                Expect.equal (WorkingDir.join Os.Windows "a" "C:\\x") "C:\\x" "Windows absolute"
                Expect.equal (WorkingDir.join Os.Linux "." "src") "src" "from the workspace"
            }

            test "relative is join's inverse for workspace paths" {
                Expect.equal (WorkingDir.relative Os.Linux lane ".lane/trees/t1/src/a.fs") "src/a.fs" "inside"
                Expect.equal (WorkingDir.relative Os.Linux lane ".lane/trees/t1") "." "the directory"
                Expect.equal (WorkingDir.relative Os.Linux lane "src/a.fs") "../../../src/a.fs" "beside"
                Expect.equal (WorkingDir.relative Os.Linux lane ".") "../../.." "the workspace"
                Expect.equal (WorkingDir.relative Os.Linux lane "/tmp/x") "/tmp/x" "absolute"
                Expect.equal (WorkingDir.relative Os.Linux "." "src/a.fs") "src/a.fs" "no directory"
                Expect.equal (WorkingDir.relative Os.Windows "A/B" "a/b/c") "c" "Windows ignores case"
                Expect.equal (WorkingDir.relative Os.Linux "A/B" "a/b/c") "../../a/b/c" "Linux does not"

                for path in [ "src/a.fs"; "."; ".lane/x"; ".lane/trees/t1/a/b" ] do
                    Expect.equal
                        (WorkingDir.restore Os.Linux lane (WorkingDir.relative Os.Linux lane path))
                        path
                        $"round trip of {path}"
            }

            test "inside: only paths that stay in the workspace" {
                Expect.isTrue (WorkingDir.inside Os.Linux "a/b") "relative"
                Expect.isTrue (WorkingDir.inside Os.Linux ".") "the workspace"
                Expect.isFalse (WorkingDir.inside Os.Linux "../x") "climbs out"
                Expect.isFalse (WorkingDir.inside Os.Linux "/x") "absolute"
            }

            test "rewrite: every path argument of the core bindings" {
                let path = Json.String

                Expect.equal
                    (rewritten "fs.read" [ path "a.fs"; Json.Object [] ])
                    [ path ".lane/trees/t1/a.fs"; Json.Object [] ]
                    "fs.read"

                Expect.equal
                    (rewritten "fs.write" [ path "a.fs"; path "text" ])
                    [ path ".lane/trees/t1/a.fs"; path "text" ]
                    "only the path"

                Expect.equal (rewritten "fs.edit" [ path "a.fs" ]) [ path ".lane/trees/t1/a.fs" ] "fs.edit"
                Expect.equal (rewritten "fs.stat" [ path "/etc" ]) [ path "/etc" ] "absolute"
                Expect.equal (rewritten "fs.list" []) [ path lane ] "fs.list defaults to the directory"
                Expect.equal (rewritten "cd" [ path ".." ]) [ path ".lane/trees" ] "cd"

                Expect.equal
                    (rewritten "fs.editRange" [ Json.Object [ "path", path "a.fs"; "start", Json.int 1 ]; path "x" ])
                    [
                        Json.Object [ "path", path ".lane/trees/t1/a.fs"; "start", Json.int 1 ]
                        path "x"
                    ]
                    "a range's path"

                Expect.equal
                    (rewritten "fs.patch" [ Json.Array [ Json.Object [ "op", path "delete"; "path", path "a.fs" ] ] ])
                    [
                        Json.Array [ Json.Object [ "op", path "delete"; "path", path ".lane/trees/t1/a.fs" ] ]
                    ]
                    "each patch's path"

                Expect.equal
                    (rewritten "repo.grep" [ path "x" ])
                    [ path "x"; Json.Object [ "path", path lane ] ]
                    "grep searches the directory by default"

                Expect.equal
                    (rewritten "repo.grep" [ path "x"; Json.Object [ "path", path "src"; "max", Json.int 3 ] ])
                    [
                        path "x"
                        Json.Object [ "path", path ".lane/trees/t1/src"; "max", Json.int 3 ]
                    ]
                    "grep's path"

                Expect.equal
                    (rewritten "repo.files" [ Json.Object [ "glob", Json.Array [] ] ])
                    [ Json.Object [ "glob", Json.Array []; "path", path lane ] ]
                    "files searches the directory by default"

                Expect.equal
                    (rewritten "shell.run" [ path "ls" ])
                    [ path "ls"; Json.Object [ "cwd", path lane ] ]
                    "commands run in the directory"

                Expect.equal
                    (rewritten "jobs.start" [ path "ls"; Json.Object [ "cwd", path "src" ] ])
                    [ path "ls"; Json.Object [ "cwd", path ".lane/trees/t1/src" ] ]
                    "a job's cwd"

                Expect.equal
                    (rewritten "shell.run" [ path "ls"; Json.Object [ "cwd", Json.Null ] ])
                    [ path "ls"; Json.Object [ "cwd", path lane ] ]
                    "a null cwd"

                Expect.equal
                    (rewritten "context.pinFile" [ path "n"; path "a.fs" ])
                    [ path "n"; path ".lane/trees/t1/a.fs" ]
                    "a pinned file"

                Expect.equal (rewritten "jobs.status" [ path "j1" ]) [ path "j1" ] "others as they are"

                let same = call "shell.run" [ path "ls" ]
                Expect.equal (WorkingDir.rewrite Os.Linux "." same) same "the workspace: as it is"
            }

            test "the grants guard sees the real path" {
                let place = Workplace.create "/home/me/ws" Os.Linux

                let needs (call: HostCall) =
                    match Permissions.needs Permissions.core GrantSettings.defaults place call with
                    | CallNeeds.Needs needs -> needs |> List.map (fun n -> n.Action.Value + " " + n.Resource)
                    | CallNeeds.Refused reason -> [ "refused: " + reason ]

                Expect.equal
                    (needs (
                        WorkingDir.rewrite
                            Os.Linux
                            lane
                            (call "fs.write" [ Json.String "../../../.git/hooks/x"; Json.String "" ])
                    ))
                    [ "fs.write .git/hooks/x" ]
                    "a protected path reached from a lane still asks"

                Expect.equal
                    (needs (
                        WorkingDir.rewrite Os.Linux lane (call "fs.write" [ Json.String "src/a.fs"; Json.String "" ])
                    ))
                    []
                    "a lane's file is in the workspace"
            }

            test "present: paths in results relative to the directory" {
                let result =
                    Json.Object
                        [
                            "matches",
                            Json.Array
                                [
                                    Json.Object
                                        [ "path", Json.String ".lane/trees/t1/src/a.fs"; "text", Json.String "path" ]
                                ]
                            "files", Json.Array [ Json.Object [ "path", Json.String "README.md" ] ]
                            "stdoutOverflow", Json.Object [ "path", Json.String "/state/blobs/ab" ]
                        ]

                Expect.equal
                    (WorkingDir.present Os.Linux lane "repo.grep" (Ok(Value.Inline result)))
                    (Ok(
                        Value.Inline(
                            Json.Object
                                [
                                    "matches",
                                    Json.Array
                                        [ Json.Object [ "path", Json.String "src/a.fs"; "text", Json.String "path" ] ]
                                    "files", Json.Array [ Json.Object [ "path", Json.String "../../../README.md" ] ]
                                    "stdoutOverflow", Json.Object [ "path", Json.String "/state/blobs/ab" ]
                                ]
                        )
                    ))
                    "nested paths; absolute ones stay"

                Expect.equal
                    (WorkingDir.present
                        Os.Linux
                        lane
                        "repo.files"
                        (Ok(Value.Inline(Json.Object [ "files", Json.Array [ Json.String ".lane/trees/t1/a" ] ]))))
                    (Ok(Value.Inline(Json.Object [ "files", Json.Array [ Json.String "a" ] ])))
                    "repo.files's paths"

                let stale =
                    Error(
                        HostCallError.Failed(
                            "stale",
                            "changed",
                            Some(Json.Object [ "path", Json.String ".lane/trees/t1/a" ])
                        )
                    )

                Expect.equal
                    (WorkingDir.present Os.Linux lane "fs.editRange" stale)
                    (Error(HostCallError.Failed("stale", "changed", Some(Json.Object [ "path", Json.String "a" ]))))
                    "a stale range's lines"

                let other = Ok(Value.Inline(Json.Object [ "path", Json.String "x" ]))
                Expect.equal (WorkingDir.present Os.Linux lane "jobs.status" other) other "other bindings as they are"
            }
        ]
