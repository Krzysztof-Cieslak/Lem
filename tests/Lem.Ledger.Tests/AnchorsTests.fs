/// Code-span anchors across edits (T301i): `Anchors.follow` and the span digest.
module Lem.Ledger.Tests.AnchorsTests

open Expecto
open FsCheck
open FsCheck.FSharp
open Lem.Contracts
open Lem.Ledger
open Lem.Ledger.Tests.Support

let private file (lines: string list) =
    lines |> List.map (fun l -> l + "\n") |> String.concat ""

let private numbered (n: int) = [ for i in 1..n -> "line " + string i ]

let private spanOf (lines: string list) (start: int) (finish: int) =
    let text = lines.[start - 1 .. finish - 1] |> file
    Anchor.CodeSpan("a.fs", { Start = start; End = finish }, Anchors.spanDigest text)

let private follow (anchor: Anchor) (before: string list) (after: string list option) =
    Anchors.follow anchor (Some(file before)) (after |> Option.map file)

/// A file of distinct lines, a span in it and an insertion point above the span.
let private insertAbove =
    gen {
        let! n = Gen.choose (3, 60)
        let! start = Gen.choose (2, n)
        let! finish = Gen.choose (start, n)
        let! at = Gen.choose (0, start - 1)
        let! count = Gen.choose (1, 5)
        return n, start, finish, at, count
    }

[<Tests>]
let tests =
    testList
        "Anchors"
        [
            test "CRLF and LF lines have the same digest, with or without a final line ending" {
                Expect.equal (Anchors.spanDigest "a\r\nb\r\n") (Anchors.spanDigest "a\nb\n") "CRLF = LF"
                Expect.equal (Anchors.spanDigest "a\nb") (Anchors.spanDigest "a\nb\n") "final line ending"
                Expect.notEqual (Anchors.spanDigest "a\nb\n") (Anchors.spanDigest "a\nc\n") "other lines"

                Expect.equal
                    (Anchors.spanDigest "x\n")
                    ("sha256:" + Sha256.ofText "x\n")
                    "SHA-256 of the lines, each followed by LF"

                Expect.equal (Anchors.lines "a\r\nb\r\n") [| "a"; "b" |] "lines"
            }

            testPropertyWithConfig config "an insert above moves the span by as many lines"
            <| Prop.forAll (Arb.fromGen insertAbove) (fun (n, start, finish, at, count) ->
                let before = numbered n
                let inserted = [ for i in 1..count -> "new " + string i ]
                let after = before.[0 .. at - 1] @ inserted @ before.[at..]

                follow (spanOf before start finish) before (Some after) =
                    Followed.Moved
                        {
                            Start = start + count
                            End = finish + count
                        })

            testPropertyWithConfig config "an edit inside the span loses it"
            <| Prop.forAll (Arb.fromGen insertAbove) (fun (n, start, finish, _, _) ->
                let before = numbered n

                let after =
                    before |> List.mapi (fun i l -> if i = finish - 1 then l + " edited" else l)

                follow (spanOf before start finish) before (Some after) = Followed.Lost)

            testPropertyWithConfig config "following is deterministic, and the same file leaves the span unchanged"
            <| Prop.forAll (Arb.fromGen insertAbove) (fun (n, start, finish, at, count) ->
                let before = numbered n
                let after = before.[0 .. at - 1] @ List.replicate count "x" @ before.[at..]
                let anchor = spanOf before start finish

                follow anchor before (Some after) = follow anchor before (Some after)
                && follow anchor before (Some before) = Followed.Unchanged)

            testPropertyWithConfig config "CRLF files follow as LF files do"
            <| Prop.forAll (Arb.fromGen insertAbove) (fun (n, start, finish, at, count) ->
                let before = numbered n
                let after = before.[0 .. at - 1] @ List.replicate count "x" @ before.[at..]

                let crlf (lines: string list) =
                    lines |> List.map (fun l -> l + "\r\n") |> String.concat ""

                let anchor = spanOf before start finish

                Anchors.follow anchor (Some(crlf before)) (Some(crlf after)) = follow anchor before (Some after))

            test "a moved block is found by its digest" {
                let before = numbered 20
                let block = before.[4..6]
                // Lines 5-7 moved to the end, and the lines around changed too.
                let after = (before.[0..3] @ [ "changed" ] @ before.[7..]) @ block
                let anchor = spanOf before 5 7

                Expect.equal
                    (follow anchor before (Some after))
                    (Followed.Moved { Start = 19; End = 21 })
                    "found at the end"

                // Without the file before (a lazy check of the workspace now), found by its digest alone.
                Expect.equal
                    (Anchors.follow anchor None (Some(file after)))
                    (Followed.Moved { Start = 19; End = 21 })
                    "lazy"
            }

            test "a large changed region neither overflows nor throws (MaxDiffCells as int64)" {
                let before = Array.init 50000 (fun i -> "before " + string i)
                let after = Array.init 50000 (fun i -> "after " + string i)
                let map = Anchors.lineMap before after
                Expect.isTrue (map |> Array.forall (fun m -> m = -1)) "nothing maps, nothing throws"

                let digest = Anchors.digestOfLines before.[9..11]

                Expect.equal
                    (Anchors.followLines { Start = 10; End = 12 } digest (Some before) after)
                    Followed.Lost
                    "lost"
            }

            test "the line table is built up to MaxDiffCells cells and not above" {
                let middle (n: int) = [ for i in 1..n -> "m" + string i ]
                // A changed region of 1000 x 1000 lines (first and last lines differ): mapped.
                let at = Array.ofList ([ "x" ] @ middle 998 @ [ "y" ])
                let at' = Array.ofList ([ "X" ] @ middle 998 @ [ "Y" ])
                Expect.equal (Anchors.lineMap at at').[1] 1 "at the limit: the common lines map"
                // 1001 x 1001: above it, the region maps nothing.
                let over = Array.ofList ([ "x" ] @ middle 999 @ [ "y" ])
                let over' = Array.ofList ([ "X" ] @ middle 999 @ [ "Y" ])
                Expect.equal (Anchors.lineMap over over').[1] -1 "above it: nothing maps"
                // A span there is still found by its lines among what the change added: unchanged.
                let digest = Anchors.digestOfLines over.[1..3]

                Expect.equal
                    (Anchors.followLines { Start = 2; End = 4 } digest (Some over) over')
                    Followed.Unchanged
                    "found where it was"
            }

            test "two copies of a block both move with an insert above" {
                let before = [ "a"; "b"; "c"; "a"; "b"; "c"; "z" ]
                let after = [ "n1"; "n2"; "n3" ] @ before

                Expect.equal
                    (follow (spanOf before 1 3) before (Some after))
                    (Followed.Moved { Start = 4; End = 6 })
                    "the first"

                Expect.equal
                    (follow (spanOf before 4 6) before (Some after))
                    (Followed.Moved { Start = 7; End = 9 })
                    "the second"
            }

            test "an edited span is lost even when an identical block exists elsewhere; the lazy check moves it there" {
                let before = [ "x"; "a"; "b"; "c"; "y"; "a"; "b"; "c"; "z" ]
                let after = [ "x"; "a"; "B"; "c"; "y"; "a"; "b"; "c"; "z" ]
                let anchor = spanOf before 2 4
                Expect.equal (follow anchor before (Some after)) Followed.Lost "lost: its own lines changed"

                // Without the file before, an identical block is all it can see (a documented limitation).
                Expect.equal
                    (Anchors.follow anchor None (Some(file after)))
                    (Followed.Moved { Start = 6; End = 8 })
                    "lazy"
            }

            test "a block cut and pasted moves, also when an identical copy stays elsewhere" {
                let before = [ "a"; "b"; "x"; "y"; "a"; "b"; "z" ]
                // The block at 1-2 is cut and pasted after z; the copy at 5-6 stays.
                let after = [ "x"; "y"; "a"; "b"; "z"; "a"; "b" ]
                let moved = follow (spanOf before 1 2) before (Some after)
                Expect.equal moved (Followed.Moved { Start = 6; End = 7 }) "to where it was pasted"
            }

            test "deletions, adjacent hunks, a last line without a line ending, an empty file" {
                let before = numbered 10
                let anchor = spanOf before 4 6

                let without (i: int) =
                    before |> List.indexed |> List.filter (fst >> (<>) (i - 1)) |> List.map snd

                Expect.equal (follow anchor before (Some(without 5))) Followed.Lost "a line deleted inside"

                Expect.equal
                    (follow anchor before (Some(without 2)))
                    (Followed.Moved { Start = 3; End = 5 })
                    "a line deleted above"

                Expect.equal (follow anchor before (Some(without 7))) Followed.Unchanged "the line just after deleted"

                let replaced = before |> List.mapi (fun i l -> if i = 2 then "changed" else l)
                Expect.equal (follow anchor before (Some replaced)) Followed.Unchanged "the line just before replaced"

                let inserted = before.[0..5] @ [ "new" ] @ before.[6..]
                Expect.equal (follow anchor before (Some inserted)) Followed.Unchanged "a line inserted just after"

                let noEol =
                    Anchor.CodeSpan("a.fs", { Start = 2; End = 3 }, Anchors.spanDigest "b\nc")

                Expect.equal
                    (Anchors.follow noEol (Some "a\nb\nc") (Some "x\na\nb\nc"))
                    (Followed.Moved { Start = 3; End = 4 })
                    "no final line ending"

                Expect.equal (Anchors.follow anchor (Some(file before)) (Some "")) Followed.Lost "an empty file"
            }

            test "files over MaxSearchLines are not searched" {
                let big = [ for i in 1 .. Anchors.MaxSearchLines + 1 -> "line " + string i ]
                let anchor = spanOf big 5 6
                Expect.equal (Anchors.follow anchor None (Some(file big))) Followed.Unchanged "at its lines"

                Expect.equal
                    (Anchors.follow anchor None (Some(file ("new" :: big))))
                    Followed.Lost
                    "moved, but not searched lazily"

                Expect.equal
                    (Anchors.follow anchor (Some(file big)) (Some(file ("new" :: big))))
                    (Followed.Moved { Start = 6; End = 7 })
                    "the line map still follows it"
            }

            test "a deleted file loses the span; other anchors do not move" {
                let before = numbered 5
                Expect.equal (follow (spanOf before 2 3) before None) Followed.Lost "deleted"
                Expect.equal (follow (Anchor.Topic "t") before None) Followed.Unchanged "not a code span"
            }

            test "a state with moved and lost spans: its JSON is kept, and reads back" {
                let span =
                    Anchor.CodeSpan("src/a.fs", { Start = 3; End = 4 }, Anchors.spanDigest "x\ny\n")

                let other =
                    Anchor.CodeSpan("src/b.fs", { Start = 1; End = 1 }, Anchors.spanDigest "z\n")

                let anchored =
                    { request with
                        Key = Key "anchors"
                        Anchors = [ span; other ]
                    }

                let id = idOf anchored
                let reactor = Actor.Agent Decision.Anchorer

                let state =
                    through
                        Decision.initial
                        [
                            command agent id (at 70) (LedgerOp.Open anchored)
                            command (person alice) id (at 71) (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                            command
                                reactor
                                id
                                (at 72)
                                (LedgerOp.Reanchor [ Anchors.moveTo { Start = 5; End = 6 } span ])
                            command reactor id (at 73) (LedgerOp.LoseAnchor other)
                        ]

                let written = Json.serializeIndented (Codecs.state.Encode state) + "\n"
                let kept = Golden.kept "state-v1-anchors.json" written
                Expect.equal kept written "written as kept"
                Expect.equal (Codec.decodeText Codecs.state kept) (Ok state) "read back"
            }
        ]
