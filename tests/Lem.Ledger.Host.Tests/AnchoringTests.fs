/// The anchoring reactor (T301i): code spans followed through a turn's edits, once per turn across a
/// restart, and what stale decisions look like to queries.
module Lem.Ledger.Host.Tests.AnchoringTests

open Expecto
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private text (lines: string list) =
    lines |> List.map (fun l -> l + "\n") |> String.concat ""

let private before = [ for i in 1..10 -> "let line" + string i + " = " + string i ]

let private span: Span = { Start = 4; End = 6 }

let private digest = Anchors.spanDigest (text before.[3..5])

let private anchor = Anchor.CodeSpan("src/retry.fs", span, digest)

let private everyone (_: Scope) = true

/// A settled repository decision anchored to lines 4-6 of src/retry.fs, and an unanchored one.
let private setup () =
    let h = harness ()

    let id =
        (h.Open(repoRequest "retry-span" "Keep the retry loop bounded?" None [ anchor ])).Id

    h.Settle(id, Answer.Choose(Key "a")) |> ignore

    let plain =
        (h.Open(repoRequest "retry-plain" "Bounded retry loop everywhere?" None [ Anchor.Topic "retry" ])).Id

    h.Settle(plain, Answer.Choose(Key "a")) |> ignore
    h, id, plain

let private events (h: Harness) (id: DecisionId) =
    h.Run(Lem.Machines.Host.EventLog.readAll h.Service.Store.Log (LedgerMachine.stream h.Service.Store.Id id) 0L)
    |> List.map (fun r -> r.Event.Event)

let private record (h: Harness) (id: DecisionId) =
    match h.Run(LedgerService.get h.Service id) with
    | Ok { Decision = Some record } -> record
    | other -> failtest (string other)

let private changed (after: string list option) : ChangedFile list =
    [
        {
            Path = "src/retry.fs"
            Before = Some(text before)
            After = after |> Option.map text
        }
    ]

let private cause = "session/s1#7"

[<Tests>]
let tests =
    testList
        "Ledger anchoring"
        [
            test
                "a turn's insert above moves the span: one Reanchored, also when the turn is followed again after a restart" {
                let h, id, _ = setup ()
                let after = [ "// a"; "// b" ] @ before

                Expect.equal
                    (Anchoring.anchored h.Service everyone [ "src/retry.fs"; "src/other.fs" ])
                    [ "src/retry.fs" ]
                    "anchored paths"

                let followed =
                    h.Run(Anchoring.follow h.Service everyone cause (changed (Some after)))

                let moved = Anchors.moveTo { Start = 6; End = 8 } anchor
                Expect.equal (followed |> List.map (fun f -> f.Decision, f.Moved, f.Lost)) [ id, [ moved ], [] ] "moved"

                // The host crashed and the recovered turn follows its files again.
                let h = restart h
                let again = h.Run(Anchoring.follow h.Service everyone cause (changed (Some after)))
                Expect.isEmpty again "nothing left to follow"

                let reanchored =
                    events h id
                    |> List.filter (fun e ->
                        match e with
                        | DecisionEvent.Reanchored _ -> true
                        | _ -> false)

                Expect.equal reanchored [ DecisionEvent.Reanchored [ moved ] ] "one Reanchored"
                let r = record h id
                Expect.equal r.Anchors [ moved ] "the current anchor"
                Expect.isFalse r.Stale "moved is not stale"

                // Check by digest finds it at its new lines, not stale.
                match (LedgerService.check h.Service (CheckQuery.Digest digest)).Decisions with
                | [ found ] ->
                    Expect.equal found.Id id "found"
                    Expect.isFalse found.Stale "fresh"
                | other -> failtest (string other)

                // The same command keyed the same, sent twice (a crash between send and record): one event.
                let key = Anchoring.key cause id "src/retry.fs"

                let resent =
                    h.Run(LedgerService.reanchor h.Service (Anchoring.caller key) id [ moved ])

                Expect.isOk resent "deduplicated"

                Expect.equal
                    (events h id |> List.filter (fun e -> e = DecisionEvent.Reanchored [ moved ])).Length
                    1
                    "still one"
            }

            test "an edit inside the span loses it: stale, ranked lower, filtered, and flagged by check" {
                let h, id, plain = setup ()
                let after = before |> List.mapi (fun i l -> if i = 4 then l + " // edited" else l)

                let followed =
                    h.Run(Anchoring.follow h.Service everyone cause (changed (Some after)))

                Expect.equal (followed |> List.map (fun f -> f.Lost)) [ [ anchor ] ] "lost"

                let r = record h id
                Expect.equal r.Lost [ anchor ] "recorded"
                Expect.isTrue r.Stale "settled and lost: stale"

                // Followed again: a lost span is not followed, so nothing is sent.
                Expect.isEmpty (h.Run(Anchoring.follow h.Service everyone (cause + "x") (changed (Some after)))) "once"

                // Both match "retry loop bounded"; the stale one comes last.
                let relevant =
                    LedgerService.relevant
                        h.Service
                        { LedgerQuery.all with
                            Text = Some "bounded retry loop"
                        }

                Expect.equal (relevant.Decisions |> List.map _.Id) [ plain; id ] "stale ranked lower"
                Expect.equal (relevant.Decisions |> List.map _.Stale) [ false; true ] "flagged"
                Expect.equal (relevant.Decisions |> List.last).Lost [ anchor ] "its lost spans"

                let onlyStale =
                    LedgerService.query
                        h.Service
                        { LedgerQuery.all with
                            Stale = Some true
                        }

                Expect.equal (onlyStale.Decisions |> List.map _.Id) [ id ] "the stale filter"

                let fresh =
                    LedgerService.relevant
                        h.Service
                        { LedgerQuery.all with
                            Stale = Some false
                        }

                Expect.isFalse (fresh.Decisions |> List.exists (fun d -> d.Id = id)) "not stale"

                // The lost span is no current span: check by its digest finds nothing.
                Expect.isEmpty (LedgerService.check h.Service (CheckQuery.Digest digest)).Decisions "no fresh span"
            }

            test "a deleted file loses the span; a decision another session owns is not followed" {
                let h, id, _ = setup ()
                let mine (scope: Scope) = scope = Scope.Session "s1"
                Expect.isEmpty (h.Run(Anchoring.follow h.Service mine cause (changed None))) "not visible"
                Expect.isEmpty (record h id).Lost "untouched"
                let followed = h.Run(Anchoring.follow h.Service everyone cause (changed None))
                Expect.equal (followed |> List.map (fun f -> f.Lost)) [ [ anchor ] ] "lost"
            }
        ]
