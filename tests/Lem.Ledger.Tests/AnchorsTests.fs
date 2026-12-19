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
