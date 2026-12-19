module Lem.Ledger.Host.Tests.QueryTests

open Expecto
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private span: Span = { Start = 10; End = 24 }
let private digest = "sha256:" + String.replicate 64 "a"

/// Decisions over a repository and a session, by key.
let private populated () =
    let h = harness ()
    let session = (h.Open request).Id

    let whole =
        (h.Open(repoRequest "style" "Which code style?" None [ Anchor.Topic "Style" ])).Id

    let billing =
        (h.Open(
            repoRequest
                "billing-retries"
                "How many retries for charges?"
                (Some "src/billing")
                [ Anchor.Topic "billing" ]
        ))
            .Id

    let spanned =
        (h.Open(
            repoRequest
                "retry-span"
                "Keep the retry loop bounded?"
                None
                [ Anchor.CodeSpan("src/billing/retry.fs", span, digest) ]
        ))
            .Id

    let docs =
        (h.Open(repoRequest "docs-format" "Markdown or AsciiDoc for docs?" (Some "docs") [ Anchor.Topic "docs" ])).Id

    h, session, whole, billing, spanned, docs

let private ids (list: DecisionList) = list.Decisions |> List.map _.Id

let private sorted (ids: DecisionId list) = List.sort ids

[<Tests>]
let tests =
    testList
        "Ledger queries"
        [
            test "by scope: a session's, or a repository's at related path prefixes" {
                let h, session, whole, billing, spanned, docs = populated ()
                let query q = ids (LedgerService.query h.Service q)
                Expect.equal (query LedgerQuery.all) (sorted [ session; whole; billing; spanned; docs ]) "all"

                Expect.equal
                    (query
                        { LedgerQuery.all with
                            Scope = Some(Scope.Session "s1")
                        })
                    [ session ]
                    "the session's"

                Expect.equal
                    (query
                        { LedgerQuery.all with
                            Scope = Some(Scope.Repo { Repo = "r1"; Path = Some "src" })
                        })
                    (sorted [ whole; billing; spanned ])
                    "the whole repository's and those below the prefix"

                Expect.isEmpty
                    (query
                        { LedgerQuery.all with
                            Scope = Some(Scope.Repo { Repo = "r2"; Path = None })
                        })
                    "another repository"
            }

            test "by path: path prefixes, globs and code spans" {
                let h, session, _, billing, spanned, _ = populated ()

                let byPaths paths =
                    ids (LedgerService.query h.Service { LedgerQuery.all with Paths = paths })

                Expect.equal
                    (byPaths [ "src/billing/retry.fs" ])
                    (sorted [ session; billing; spanned ])
                    "the glob, the prefix and the span"

                Expect.equal
                    (byPaths [ "src/billing/charge.fs" ])
                    (sorted [ session; billing ])
                    "the glob and the prefix"

                Expect.isEmpty (byPaths [ "src/api/a.fs" ]) "nothing there"
            }

            test "by topic and by words" {
                let h, session, whole, billing, _, _ = populated ()

                Expect.equal
                    (ids (
                        LedgerService.query
                            h.Service
                            { LedgerQuery.all with
                                Topics = [ "BILLING"; "style" ]
                            }
                    ))
                    (sorted [ session; whole; billing ])
                    "any of the topics, in any case"

                Expect.equal
                    (ids (
                        LedgerService.query
                            h.Service
                            { LedgerQuery.all with
                                Text = Some "retries charges"
                            }
                    ))
                    [ billing ]
                    "all of the words"

                Expect.equal
                    (ids (
                        LedgerService.query
                            h.Service
                            { LedgerQuery.all with
                                Text = Some "failed"
                            }
                    ))
                    [ session ]
                    "a word of the question"
            }

            test "by status, with a limit" {
                let h, session, whole, billing, spanned, docs = populated ()
                h.Settle(billing, Answer.Choose(Key "a")) |> ignore

                let settled =
                    { LedgerQuery.all with
                        Statuses = [ DecisionStatus.Settled ]
                    }

                Expect.equal (ids (LedgerService.query h.Service settled)) [ billing ] "settled"

                Expect.equal
                    (ids (LedgerService.query h.Service { LedgerQuery.all with Limit = Some 2 }))
                    (List.truncate 2 (sorted [ session; whole; billing; spanned; docs ]))
                    "the first two"
            }

            test "relevant ranks paths over topics over words" {
                let h, session, whole, billing, spanned, _ = populated ()

                let relevant =
                    LedgerService.relevant
                        h.Service
                        { LedgerQuery.all with
                            Scope =
                                Some(
                                    Scope.Repo
                                        {
                                            Repo = "r1"
                                            Path = Some "src/billing"
                                        }
                                )
                            Paths = [ "src/billing/retry.fs" ]
                            Topics = [ "billing" ]
                            Text = Some "retry loop"
                        }

                // billing: its prefix (3), its topic (2) and "retry" (1); spanned: its span (3), "retry" and
                // "loop" (2); whole: "retry" (1). The session and docs are out of scope.
                Expect.equal (ids relevant) [ billing; spanned; whole ] "best first"

                let words =
                    LedgerService.relevant
                        h.Service
                        { LedgerQuery.all with
                            Text = Some "retries charges"
                        }

                Expect.equal (ids words) [ billing; session ] "two words over one"
                ignore spanned
            }

            test "check finds settled decisions by key and by digest" {
                let h, _, whole, _, spanned, _ = populated ()
                let style = CheckQuery.Key(Scope.Repo { Repo = "r1"; Path = None }, Key "style")
                Expect.isEmpty (ids (LedgerService.check h.Service style)) "open, not settled"
                h.Settle(whole, Answer.Choose(Key "a")) |> ignore
                h.Settle(spanned, Answer.Choose(Key "b")) |> ignore
                Expect.equal (ids (LedgerService.check h.Service style)) [ whole ] "by key"
                Expect.equal (ids (LedgerService.check h.Service (CheckQuery.Digest digest))) [ spanned ] "by digest"

                Expect.isEmpty
                    (ids (LedgerService.check h.Service (CheckQuery.Key(Scope.Session "s1", Key "style"))))
                    "another scope"
            }

            test "a repository's old id (a path, before T302a) matches its portable id through an alias, never written" {
                let h, _, whole, billing, spanned, docs = populated ()
                let path = "/work/project"

                // A session decision promoted before T302a: its repository is the workspace's path (imported
                // as an old host wrote it; a new promotion to a path is refused).
                let old = (h.Open { request with Key = Key "old" }).Id
                let state = ok (h.Run(LedgerService.get h.Service old))

                let promoted =
                    Hash.chain
                        state.Head
                        old
                        "user:alice"
                        h.Fakes.Clock.Now.UnixMicroseconds
                        [ DecisionEvent.Promoted(Scope.Repo { Repo = path; Path = None }) ]

                match wait ((LedgerService.ledgerStore h.Service).Append promoted none) with
                | Ok _ -> ()
                | Error e -> failtest (string e)

                h.Settle(old, Answer.Choose(Key "a")) |> ignore

                let inRepo repo =
                    ids (
                        LedgerService.query
                            h.Service
                            { LedgerQuery.all with
                                Scope = Some(Scope.Repo { Repo = repo; Path = None })
                            }
                    )

                let checkIn repo =
                    ids (
                        LedgerService.check
                            h.Service
                            (CheckQuery.Key(Scope.Repo { Repo = repo; Path = None }, Key "old"))
                    )

                Expect.equal (inRepo "r1") (sorted [ whole; billing; spanned; docs ]) "no alias yet"
                Expect.equal (inRepo path) [ old ] "the old id alone"

                LedgerService.alias h.Service { Id = Some "r1"; Aliases = [ path ] }
                LedgerService.alias h.Service { Id = Some "r1"; Aliases = [ path ] }

                Expect.equal (inRepo "r1") (sorted [ old; whole; billing; spanned; docs ]) "by the portable id"
                Expect.equal (inRepo path) (sorted [ old; whole; billing; spanned; docs ]) "by the alias"
                Expect.isEmpty (inRepo "r2") "another repository"
                Expect.equal (checkIn "r1") [ old ] "check by key, through the alias"

                let record = ok (h.Run(LedgerService.get h.Service old))

                Expect.equal
                    record.Decision.Value.Scope
                    (Scope.Repo { Repo = path; Path = None })
                    "its event is as it was written"

                // New events never carry a path.
                let fresh = (h.Open { request with Key = Key "fresh" }).Id

                match h.Run(LedgerService.promote h.Service alice fresh { Repo = path; Path = None }) with
                | Error(LedgerError.Invalid reason) -> Expect.stringContains reason "never a path" "refused"
                | other -> failtest (string other)
            }
        ]
