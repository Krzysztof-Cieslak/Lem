/// Activity (T205c): what an action did in words for people, derived from its host calls and what the
/// kernel reported, kept in its receipt in the order the calls began; a kernel's `read` names sources.
module Lem.CodeAct.Tests.ActivityTests

open Expecto
open Lem.Contracts
open Lem.Kernel
open Lem.Prompt
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

let private call (binding: string) (args: Json list) : HostCall =
    {
        CellId = Some "c1"
        Binding = binding
        Args = args |> List.map Value.Inline
    }

let private ok (json: Json) : Result<Value, HostCallError> = Ok(Value.Inline json)

let private act (binding: string) (args: Json list) (result: Result<Value, HostCallError>) =
    Activities.ofHostCall (call binding args) result
    |> Option.map (fun l -> l.Kind, l.Title)

let private run (exitCode: int) =
    ok (Json.Object [ "exitCode", Json.int exitCode; "timedOut", Json.Bool false ])

let private units =
    testList
        "lines"
        [
            test "reads, searches and edits" {
                Expect.equal
                    (act
                        "fs.read"
                        [
                            Json.String "src/a.fs"
                            Json.Object [ "lines", Json.Array [ Json.int 1; Json.int 80 ] ]
                        ]
                        (ok Json.Null))
                    (Some("read", "src/a.fs:1-80"))
                    "a read with its lines"

                let grep =
                    Json.Object
                        [
                            "matches", Json.Array []
                            "files",
                            Json.Array
                                [
                                    Json.Object [ "path", Json.String "a"; "matches", Json.int 3 ]
                                    Json.Object [ "path", Json.String "b"; "matches", Json.int 1 ]
                                ]
                        ]

                Expect.equal
                    (act "repo.grep" [ Json.String "Http.retry" ] (ok grep))
                    (Some("refs", "Http.retry → 4 matches in 2 files"))
                    "a search: matches and files"

                Expect.equal
                    (act
                        "fs.editRange"
                        [
                            Json.Object [ "path", Json.String "b.fs"; "start", Json.int 3 ]
                            Json.String "x"
                        ]
                        (ok Json.Null))
                    (Some("edit", "b.fs"))
                    "an edit of a range names its file"

                Expect.isNone
                    (act "fs.write" [ Json.String "a" ] (Error(HostCallError.Failed("denied", "no", None))))
                    "a failed write did nothing"

                Expect.isNone (act "fs.list" [] (ok (Json.Array []))) "listing is not worth a line"
            }

            test "commands, tests, background jobs and agents" {
                Expect.equal
                    (act "shell.run" [ Json.String "dotnet test tests/Billing" ] (run 1))
                    (Some("test", "dotnet test tests/Billing  ✗ exit 1"))
                    "a test run"

                Expect.equal
                    (act "shell.run" [ Json.String "git status" ] (run 0))
                    (Some("run", "git status  ✓ exit 0"))
                    "a command"

                Expect.equal
                    (act "jobs.start" [ Json.String "bun test" ] (ok (Json.Object [ "id", Json.String "j1" ])))
                    (Some("test", "j1: bun test  (background)"))
                    "tests in the background"

                Expect.equal
                    (act
                        "agents.reviewer"
                        [ Json.Object [] ]
                        (ok (Json.Object [ "summary", Json.String "approve\nmore" ])))
                    (Some("agent", "reviewer  → approve"))
                    "an agent and its summary's first line"

                Expect.isTrue (Activities.isTest "cd src && npm run test") "after cd"
                Expect.isFalse (Activities.isTest "cat test.txt") "not a test"
            }

            test "a kernel's read activity names files as sources" {
                let read detail : Activity =
                    {
                        Kind = "Read"
                        Title = "config"
                        Detail = Some detail
                    }

                Expect.equal
                    (Activities.readPaths (read (Json.Object [ "path", Json.String "a.env" ])))
                    [ "a.env" ]
                    "one path"

                Expect.equal
                    (Activities.readPaths (
                        read (Json.Object [ "paths", Json.Array [ Json.String "b"; Json.String "c" ] ])
                    ))
                    [ "b"; "c" ]
                    "several"

                Expect.isEmpty
                    (Activities.readPaths
                        {
                            Kind = "edit"
                            Title = "x"
                            Detail = Some(Json.Object [ "path", Json.String "a" ])
                        })
                    "only reads"
            }
        ]

[<Tests>]
let tests =
    testList
        "activity"
        [
            units

            testTask "a cell's receipt keeps what it did, in order, and the session replays" {
                do!
                    within
                        "activity"
                        []
                        (fun f ->
                            task {
                                f.Model.AddAll
                                    [
                                        Say.cell (
                                            "// intent: work\n"
                                            + "call w = fs.write [\"a.txt\", \"one\\n\"]\n"
                                            + "call r = fs.read [\"a.txt\"]\n"
                                            + "call g = repo.grep [\"one\"]\n"
                                            + "activity review looked at it\n"
                                            + "r"
                                        )
                                        Say.finish "Done"
                                    ]

                                do! start f "s1"
                                do! prompt f "s1" "p1" "Work"
                                let! ending = ended f "s1" 1
                                completed ending |> ignore

                                match receipts f "s1" with
                                | first :: _ ->
                                    Expect.equal
                                        (first.Activity |> List.map (fun l -> l.Kind, l.Title))
                                        [
                                            "edit", "a.txt"
                                            "read", "a.txt"
                                            "refs", "one → 1 match in 1 file"
                                            "review", "looked at it"
                                        ]
                                        "in order"

                                    Expect.isFalse ((text first).Contains "looked at it") "the model does not read it"
                                | other -> failtest $"receipts: {other}"

                                do! expectReplays f "s1"
                            })
                        ()
            }
        ]
