/// Reading kept stored events through `Codecs.readStored` (T302b): verified on the members they were
/// written with, then brought to this schema version. Version 1 is the only one, so every kept
/// version 1 event must read, verify and stay the same.
module Lem.Ledger.Tests.UpcasterConformance

open System.IO
open Expecto
open Lem.Contracts
open Lem.Ledger

[<Tests>]
let tests =
    testList
        "Upcaster conformance"
        [
            test "the version 1 golden events read and verify through readStored" {
                let lines =
                    File
                        .ReadAllText(Golden.path "events-v1.jsonl")
                        .Split('\n', System.StringSplitOptions.RemoveEmptyEntries)

                Expect.isNonEmpty lines "kept events"

                for line in lines do
                    match Json.parse line with
                    | Error e -> failtest (string e)
                    | Ok json ->
                        match Codecs.readStored json, Codec.decode Codecs.storedEvent json with
                        | Ok stored, Ok decoded ->
                            Expect.equal stored decoded "as the codec reads it"
                            Expect.equal stored.SchemaVersion 1 "version 1"
                            Expect.isTrue (Hash.verify stored) "its hash holds"

                            Expect.equal
                                (Json.serializeCanonical (Codecs.storedEvent.Encode stored))
                                line
                                "written the same"
                        | Error reason, _ -> failtest reason
                        | _, Error issues -> failtest (Issue.render issues)
            }

            test "this host reads up to its own schema version" { Expect.equal Codecs.SchemaVersion 1 "version 1" }
        ]
