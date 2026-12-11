/// Hashes: the plain F# SHA-256 against .NET's, stable event hashes and linear parent chains, and
/// decision ids from scope and key.
module Lem.Ledger.Tests.HashTests

open System
open System.Security.Cryptography
open System.Text
open Expecto
open FsCheck
open FsCheck.FSharp
open Lem.Ledger
open Lem.Ledger.Tests.Support

let private dotnet (text: string) =
    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes text))

let private opened =
    DecisionEvent.Opened
        {
            Key = request.Key
            Question = request.Question
            Context = request.Context
            Response = request.Response
            Scope = request.Scope
            Anchors = request.Anchors
            By = agent
            Origin = request.Origin
        }

[<Tests>]
let tests =
    testList
        "Hashes"
        [
            test "SHA-256 of the standard vectors" {
                Expect.equal
                    (Sha256.ofText "")
                    "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
                    "empty"

                Expect.equal
                    (Sha256.ofText "abc")
                    "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
                    "abc"

                Expect.equal
                    (Sha256.ofText "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq")
                    "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"
                    "two blocks"
            }

            test "SHA-256 matches .NET's at every padding length and for any UTF-8" {
                for n in 0..200 do
                    let text = String('x', n)
                    Expect.equal (Sha256.ofText text) (dotnet text) (string n)

                for text in [ "é"; "€"; "😀"; "a\ud800b"; "\udc00"; "\u0000\u007f\u0080\u07ff\u0800\uffff" ] do
                    Expect.equal (Sha256.ofText text) (dotnet text) text
            }

            testPropertyWithConfig config "SHA-256 matches .NET's on any text"
            <| Prop.forAll (Arb.fromGen (ArbMap.defaults |> ArbMap.generate<string>)) (fun (text: string) ->
                let text =
                    match box text with
                    | null -> ""
                    | _ -> text

                Sha256.ofText text = dotnet text)

            test "a stored event's hash is the SHA-256 of its canonical JSON without the hash" {
                let id = idOf request
                let stored = Hash.store [] id opened alice.Value (at 1)

                let json =
                    "{\"at\":"
                    + string (at 1)
                    + ",\"by\":\"user:alice\",\"decision\":\""
                    + id.Value
                    + "\",\"event\":"
                    + Lem.Contracts.Json.serializeCanonical (Codecs.event.Encode opened)
                    + ",\"parents\":[],\"schemaVersion\":1}"

                Expect.equal stored.Hash.Value ("sha256:" + dotnet json) "the canonical members"
                Expect.isTrue (Hash.verify stored) "verifies"
                Expect.isFalse (Hash.verify { stored with At = at 2 }) "a changed member does not"

                Expect.isFalse
                    (Hash.verify
                        { stored with
                            Parents = [ stored.Hash ]
                        })
                    "nor changed parents"
            }

            test "the working store chains events linearly after the head" {
                let id = idOf request

                let events =
                    [
                        opened
                        DecisionEvent.OptionAppended optionA
                        DecisionEvent.OptionAppended optionB
                    ]

                let first = Hash.chain None id alice.Value (at 1) events
                Expect.equal (first |> List.map _.Parents |> List.head) [] "the first has no parents"

                for before, after in List.pairwise first do
                    Expect.equal after.Parents [ before.Hash ] "the previous head"

                let head = (List.last first).Hash

                let next =
                    Hash.chain (Some head) id alice.Value (at 2) [ DecisionEvent.CriterionAppended latency ]

                Expect.equal (List.head next).Parents [ (List.last first).Hash ] "continues the chain"
                Expect.equal (Hash.chain None id alice.Value (at 1) events) first "stable"

                Expect.equal (first |> List.map _.Hash |> List.distinct |> List.length) 3 "distinct hashes"
            }

            test "decision ids come from scope and key" {
                let id = Hash.decisionId (Scope.Session "s1") (Key "retry-policy")
                Expect.isTrue (Text.RegularExpressions.Regex.IsMatch(id.Value, "^d-[0-9a-f]{16}$")) id.Value

                let canonical =
                    "{\"key\":\"retry-policy\",\"scope\":{\"kind\":\"session\",\"session\":\"s1\"}}"

                Expect.equal id.Value ("d-" + (dotnet canonical).Substring(0, 16)) "of the canonical {scope, key}"
                Expect.equal (Hash.decisionId (Scope.Session "s1") (Key "retry-policy")) id "stable"

                Expect.notEqual
                    (Hash.decisionId (Scope.Repo { Repo = "s1"; Path = None }) (Key "retry-policy"))
                    id
                    "another scope"

                Expect.notEqual (Hash.decisionId (Scope.Session "s1") (Key "retry")) id "another key"
            }
        ]
