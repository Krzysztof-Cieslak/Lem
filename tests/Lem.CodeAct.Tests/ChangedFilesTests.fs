/// The files an action changed (T205a): snapshots before and after every action but `read`, the
/// receipt's `Changed` and its line, end to end on the session host with git snapshots, and replayed.
module Lem.CodeAct.Tests.ChangedFilesTests

open Expecto
open Lem.Contracts
open Lem.Envd
open Lem.Models
open Lem.Prompt
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

let private exclusionsOf (patterns: string list) : Exclusions =
    match Exclusions.create [ { Origin = "host"; Patterns = patterns } ] with
    | Ok e -> e
    | Error issues -> failtest $"{issues}"

let private change (path: string) (kind: ChangeKind) : FileChange = { Path = path; Kind = kind }

let private file (path: string) (kind: ChangedKind) : ChangedFile = { Path = path; Kind = kind }

let private units =
    testList
        "summaries"
        [
            test "in path order, without excluded files, none when nothing is left" {
                let exclusions = exclusionsOf [ "*.env" ]

                let changed =
                    ChangedFiles.summarize
                        exclusions
                        [
                            change "src/b.fs" ChangeKind.Modified
                            change ".env" ChangeKind.Added
                            change "a.txt" ChangeKind.Deleted
                        ]

                Expect.equal
                    changed
                    (Some
                        {
                            Files = [ file "a.txt" ChangedKind.Deleted; file "src/b.fs" ChangedKind.Modified ]
                            Total = 2
                        })
                    "sorted, the excluded one left out"

                Expect.isNone
                    (ChangedFiles.summarize exclusions [ change "prod.env" ChangeKind.Modified ])
                    "only excluded files"
            }

            test "the receipt keeps at most MaxFiles and the line names at most MaxNamed" {
                let many = [ for i in 1..100 -> change $"f{i:D3}.txt" ChangeKind.Added ]

                let changed = (ChangedFiles.summarize (exclusionsOf []) many).Value
                Expect.equal changed.Total 100 "all counted"
                Expect.equal changed.Files.Length Changed.MaxFiles "kept"
                let line = ChangedFiles.line changed
                Expect.stringStarts line "Changed files: f001.txt (added), f002.txt (added)" "named"
                Expect.stringEnds line $", and {100 - ChangedFiles.MaxNamed} more." "counted"

                Expect.equal
                    (ChangedFiles.line
                        {
                            Files = [ file "a.txt" ChangedKind.Added ]
                            Total = 1
                        })
                    "Changed files: a.txt (added)."
                    "one"
            }

            test "receipts keep Changed in their JSON, and earlier receipts read the same" {
                let receipt: Receipt =
                    {
                        Turn = 1
                        Step = 1
                        Call = Some "c1"
                        Name = "cell"
                        Pieces = [ Piece.Text "ok" ]
                        IsError = false
                        Restarted = None
                        Approvals = []
                        Jobs = []
                        JobsEnded = []
                        Changed =
                            Some
                                {
                                    Files = [ file "a.txt" ChangedKind.Modified ]
                                    Total = 1
                                }
                        Activity = [ { Kind = "edit"; Title = "a.txt" } ]
                    }

                let json = ContextCodecs.receipt.Encode receipt
                Expect.equal (ContextCodecs.receipt.Decode json) (Ok receipt) "round trip"

                let without = { receipt with Changed = None }
                let encoded = Json.serialize (ContextCodecs.receipt.Encode without)
                Expect.isFalse (encoded.Contains "changed") "absent when none"
            }
        ]

[<Tests>]
let tests =
    testList
        "changed files"
        [
            units

            testTask "each receipt says which files its action changed, and the session replays" {
                do!
                    within
                        "changed-files"
                        [ "codeact.journal.snapshots", Json.Bool true ]
                        (fun f ->
                            task {
                                f.Model.AddAll
                                    [
                                        Say.cell "// intent: write a\ncall w = fs.write [\"a.txt\", \"one\"]\nw"
                                        Say.cell "// intent: change nothing\nprint hello"
                                        Say.cell (
                                            "// intent: change a, add b\n"
                                            + "call w = fs.write [\"a.txt\", \"two\"]\n"
                                            + "call v = fs.write [\"b.txt\", \"three\"]\nv"
                                        )
                                        Say.finish "Written"
                                    ]

                                do! start f "s1"
                                do! prompt f "s1" "p1" "Write the files"
                                let! ending = ended f "s1" 1
                                completed ending |> ignore

                                match receipts f "s1" with
                                | first :: second :: third :: _ ->
                                    Expect.equal
                                        first.Changed
                                        (Some
                                            {
                                                Files = [ file "a.txt" ChangedKind.Added ]
                                                Total = 1
                                            })
                                        "the first cell added a"

                                    Expect.stringContains
                                        (text first)
                                        "Changed files: a.txt (added)."
                                        "the model reads it"

                                    Expect.isNone second.Changed "the second changed nothing"
                                    Expect.isFalse ((text second).Contains "Changed files") "and says nothing"

                                    Expect.equal
                                        third.Changed
                                        (Some
                                            {
                                                Files =
                                                    [
                                                        file "a.txt" ChangedKind.Modified
                                                        file "b.txt" ChangedKind.Added
                                                    ]
                                                Total = 2
                                            })
                                        "only the third cell's own changes"
                                | other -> failtest $"receipts: {other}"

                                // The workspace after each call that changed it (T205b).
                                let changed =
                                    journal f "s1"
                                    |> List.choose (fun r ->
                                        match r.Event with
                                        | StepEvent.CallChanged c -> Some(c.Call.Step, c.Call.Index)
                                        | _ -> None)

                                Expect.equal changed [ 1, 1; 3, 1 ] "the first and third cells changed the workspace"

                                do! expectReplays f "s1"
                            })
                        ()
            }
        ]
