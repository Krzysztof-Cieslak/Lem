/// The git store's files (T302b): paths, rendering and reading, with the hash checked on what was written.
module Lem.Ledger.Tests.GitLayoutTests

open System.IO
open Expecto
open Lem.Contracts
open Lem.Ledger

/// The kept version 1 events, one JSON line each.
let private goldenLines () =
    File.ReadAllText(Golden.path "events-v1.jsonl").Split('\n', System.StringSplitOptions.RemoveEmptyEntries)
    |> List.ofArray

let private goldenEvents () =
    goldenLines ()
    |> List.map (fun line ->
        match Codec.decodeText Codecs.storedEvent line with
        | Ok stored -> stored
        | Error issues -> failtest (Issue.render issues))

let private members (text: string) =
    match Json.parse text with
    | Ok(Json.Object members) -> members
    | other -> failtest $"not an object: {other}"

/// A stored event's JSON with its members changed and its hash computed again over them.
let private rehashed (change: (string * Json) list -> (string * Json) list) (text: string) =
    let changed = change (members text) |> List.filter (fst >> (<>) "hash")

    let hash = "sha256:" + Sha256.ofText (Json.serializeCanonical (Json.Object changed))

    Json.serializeIndented (Json.Object(("hash", Json.String hash) :: changed))
    + "\n"

let private set (name: string) (value: Json) (members: (string * Json) list) =
    members |> List.map (fun (n, v) -> if n = name then n, value else n, v)

let private refused (what: string) (result: Result<StoredEvent, string>) =
    match result with
    | Ok stored -> failtest $"{what}: read {stored}"
    | Error reason -> reason

[<Tests>]
let tests =
    testList
        "Git layout"
        [
            test "an event's file is .lem/ledger/<decision>/<hex>.json, and its path names it back" {
                for stored in goldenEvents () do
                    let path = GitLayout.path stored.Decision stored.Hash
                    let hex = stored.Hash.Value.Substring "sha256:".Length
                    Expect.equal path $".lem/ledger/{stored.Decision.Value}/{hex}.json" "the layout"
                    Expect.equal (GitLayout.parsePath path) (Ok(stored.Decision, stored.Hash)) "parsed back"
            }

            test "render then parse is the identity on the version 1 golden events" {
                let events = goldenEvents ()
                Expect.equal events.Length (goldenLines ()).Length "every line"

                for stored in events do
                    let text = GitLayout.render stored
                    Expect.isTrue (text.EndsWith "}\n") "a final line break"
                    Expect.isTrue (text.Contains "\n  \"") "indented"
                    Expect.equal (GitLayout.parse text) (Ok stored) "parsed back"

                    Expect.equal
                        (GitLayout.parseAt (GitLayout.path stored.Decision stored.Hash) text)
                        (Ok stored)
                        "at its path"

                    match GitLayout.parse text with
                    | Ok read -> Expect.equal (GitLayout.render read) text "rendered the same"
                    | Error reason -> failtest reason
            }

            test "files with CRLF line breaks and a byte order mark read the same" {
                let stored = goldenEvents () |> List.head
                let text = GitLayout.render stored
                Expect.equal (GitLayout.parse ("\uFEFF" + text.Replace("\n", "\r\n"))) (Ok stored) "read"
            }

            test "a file whose hash is not its members' is refused" {
                let stored = goldenEvents () |> List.head
                let text = GitLayout.render stored

                // Another time, the hash kept.
                let tampered =
                    Json.serializeIndented (Json.Object(members text |> set "at" (Json.int64 (stored.At + 1L))))

                Expect.stringContains (GitLayout.parse tampered |> refused "tampered") "is not its members'" "hash"

                // Another hash.
                let other = Json.String("sha256:" + String.replicate 64 "0")

                let rehashed0 =
                    Json.serializeIndented (Json.Object(members text |> set "hash" other))

                Expect.stringContains (GitLayout.parse rehashed0 |> refused "wrong hash") "is not its members'" "hash"

                // An unknown member, hashed with it: it would be dropped when read.
                let extra = rehashed (fun m -> m @ [ "extra", Json.Bool true ]) text
                Expect.stringContains (GitLayout.parse extra |> refused "extra") "does not read back" "extra member"

                // A member twice (a value built in memory: JSON text with one does not parse): no canonical form.
                let twice = members text @ [ "at", Json.int64 stored.At ]

                Expect.stringContains (Codecs.readStored (Json.Object twice) |> refused "twice") "twice" "top level"

                let nested =
                    members text
                    |> List.map (fun (name, value) ->
                        match name, value with
                        | "event", Json.Object eventMembers ->
                            name, Json.Object(eventMembers @ [ List.head eventMembers ])
                        | _ -> name, value)

                Expect.stringContains
                    (Codecs.readStored (Json.Object nested) |> refused "nested")
                    "twice"
                    "in the event"

                Expect.isError (GitLayout.parse (Json.serialize (Json.Object twice))) "JSON text with a member twice"

                // Not JSON, not an object, no hash.
                GitLayout.parse "{" |> refused "not JSON" |> ignore
                GitLayout.parse "[]" |> refused "an array" |> ignore

                GitLayout.parse (Json.serialize (Json.Object(members text |> List.filter (fst >> (<>) "hash"))))
                |> refused "no hash"
                |> ignore

                // A file at another event's path.
                let second = goldenEvents () |> List.item 1

                GitLayout.parseAt (GitLayout.path second.Decision second.Hash) text
                |> refused "elsewhere"
                |> ignore
            }

            test "a later schema version is refused, even with a good hash" {
                let text = GitLayout.render (goldenEvents () |> List.head)
                let v2 = rehashed (set "schemaVersion" (Json.int 2)) text
                Expect.stringContains (GitLayout.parse v2 |> refused "v2") "newer" "version 2"
                let v0 = rehashed (set "schemaVersion" (Json.int 0)) text
                GitLayout.parse v0 |> refused "v0" |> ignore
            }

            test "foreign names are not events' files" {
                let d = "d-0123456789abcdef"
                let hex = String.replicate 64 "a"
                Expect.isOk (GitLayout.parsePath $".lem/ledger/{d}/{hex}.json") "an event's file"

                for path in
                    [
                        ".lem/ledger/README.md"
                        ".lem/repo.json"
                        $".lem/ledger/{d}/README.md"
                        $".lem/ledger/{d}/{hex}.json.tmp"
                        $".lem/ledger/{d}/.{hex}.json"
                        $".lem/ledger/{d}/{hex.ToUpperInvariant()}.json"
                        $".lem/ledger/{d}/{hex.Substring 1}.json"
                        $".lem/ledger/{d}/sha256:{hex}.json"
                        $".lem/ledger/{d}/x/{hex}.json"
                        $".lem/ledger/{hex}.json"
                        $".lem/ledger/d-0123456789ABCDEF/{hex}.json"
                        $".lem/ledger/s-0123456789abcdef/{hex}.json"
                        $".lem\\ledger\\{d}\\{hex}.json"
                        $"other/.lem/ledger/{d}/{hex}.json"
                        $"../.lem/ledger/{d}/{hex}.json"
                    ] do
                    Expect.isError (GitLayout.parsePath path) path
            }
        ]
