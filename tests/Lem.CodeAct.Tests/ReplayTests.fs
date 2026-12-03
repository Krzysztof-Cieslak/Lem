/// Replay (AGENTS.md: strategies need replay tests): the logs a turn recorded (the session's events and
/// its context events) render, through the pure render alone, to exactly the requests the strategy sent;
/// and the same inputs give the same context log and the same requests on every run.
module Lem.CodeAct.Tests.ReplayTests

open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Models
open Lem.Prompt
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

let private canonical (request: ChatRequest) =
    Json.serializeCanonical (ChatRequest.codec.Encode request)

/// A turn with each kind of step: a steer, a nudge, an error, a hybrid read, and a finish.
let private script (f: Fixture) : Task<unit> =
    task {
        f.Write("notes.md", "# Notes\nfirst\n")
        let hold = f.Model.Hold 2

        f.Model.AddAll
            [
                Say.tool "read" [ "path", Json.String "notes.md" ]
                Say.text "Should I add a line?"
                Say.cell
                    "// intent: add\ncall n = fs.read [\"notes.md\"]\ncall w = fs.write [\"notes.md\", \"# Notes\\nfirst\\nsecond\\n\"]\nw"
                Say.cell "// intent: oops\nthrow nope"
                Say.finish "Added a line"
            ]

        do! start f "s1"
        do! prompt f "s1" "p1" "Add a line to the notes"
        do! f.Model.Asked(2).WaitAsync(System.TimeSpan.FromSeconds 30.0)
        do! prompt f "s1" "p2" "Make it say second"
        hold.SetResult()
        let! ending = ended f "s1" 1
        completed ending |> ignore
    }

let private hybrid = [ "agent.actionSurface", Json.String "hybrid" ]

/// Turns that end on replies refused every time they were asked for (T150): one without output, one
/// with a call cut by the refusal; then a turn whose refused reply is answered when asked for again.
let private refusals (f: Fixture) : Task<unit> =
    task {
        let cut =
            Reply.Parts(
                [
                    Say.call "cell" (Json.Object [ "code", Json.String "// intent: look\nprint" ])
                ],
                StopReason.Refusal
            )

        f.Model.AddAll
            [
                yield! List.replicate 3 (Reply.Parts([], StopReason.Refusal))
                yield! List.replicate 3 cut
                Reply.Parts([ Part.text "No." ], StopReason.Refusal)
                Say.finish "Hello"
            ]

        do! start f "s1"

        for n, text in [ 1, "Crack the hash"; 2, "List the files"; 3, "Say hello" ] do
            do! prompt f "s1" $"p{n}" text
            let! _ = ended f "s1" n
            ()
    }

let private parts (request: ChatRequest) : (Role * Part) list =
    request.Messages
    |> List.collect (fun m -> m.Parts |> List.map (fun p -> m.Role, p))
    |> List.filter (fun (_, p) ->
        match p with
        | Part.CacheBreakpoint _ -> false
        | _ -> true)

[<Tests>]
let tests =
    testList
        "CodeAct replay"
        [
            testTask "the recorded logs render to the requests that were sent" {
                do!
                    within
                        "replay"
                        hybrid
                        (fun f ->
                            task {
                                do! script f
                                let requests = f.Model.Requests

                                let! history =
                                    run
                                        f
                                        (ContextLog.load
                                            (Lem.Sessions.Host.SessionLog.typed f.Store.Log)
                                            (ContextLog.typed f.Store.Log)
                                            "s1")

                                let! settings = run f (CodeActSettings.ofVariants f.Variants)

                                let replies =
                                    history.Items
                                    |> List.indexed
                                    |> List.choose (fun (i, item) ->
                                        match item with
                                        | LogItem.Context(_, ContextEvent.Replied reply) -> Some(i, reply)
                                        | _ -> None)

                                Expect.equal replies.Length requests.Length "a reply per request"

                                for (index, reply), sent in List.zip replies requests do
                                    let transcript = Transcript.ofItems (history.Items |> List.take index)

                                    let cfg =
                                        PromptSettings.config
                                            settings.Prompt
                                            []
                                            Exclusions.none
                                            ModelCaps.minimal.Caching

                                    let rendered = Render.render cfg transcript Live.none

                                    let rendered =
                                        { rendered with
                                            Prompt =
                                                { rendered.Prompt with
                                                    Suffix = reply.Shown
                                                }
                                        }

                                    let template =
                                        { sent with
                                            System = []
                                            Messages = []
                                            Cache = { sent.Cache with Key = None }
                                        }

                                    Expect.equal
                                        (canonical (Render.request cfg template rendered))
                                        (canonical sent)
                                        $"request {reply.Step} replays"
                            })
                        ()
            }

            testTask "turns that ended on refused replies render to the requests that were sent" {
                do!
                    within
                        "replay-refusals"
                        []
                        (fun f ->
                            task {
                                do! refusals f
                                Expect.equal f.Model.Requests.Length 8 "each refused reply asked for again"
                                let! requests, _ = expectRenders f "s1"

                                match requests with
                                | [ first; second; third ] ->
                                    // The refused reply had nothing to show: the next turn's prompt goes on
                                    // in the same message, the earlier request's parts first.
                                    Expect.equal
                                        (parts second |> List.truncate (parts first).Length)
                                        (parts first)
                                        "the parts carry on"

                                    Expect.equal
                                        (third.Messages |> List.truncate second.Messages.Length)
                                        second.Messages
                                        "append-only"

                                    let shown = requestText third
                                    Expect.stringContains shown "[Turn 1 failed: the model refused to answer]" "turn 1"

                                    Expect.stringContains
                                        shown
                                        "Not run: the reply was refused"
                                        "the cut call answered"
                                | other -> failtest $"{other.Length} requests"
                            })
                        ()
            }

            testTask "the same inputs give the same context log and the same requests" {
                let once () =
                    task {
                        use f = create "determinism" hybrid
                        do! script f

                        let context =
                            f.Store.Events(ContextLog.stream "s1")
                            |> List.map (fun r -> Json.serializeCanonical r.Event.Data)

                        let sessionEvents = events f "s1" |> List.map (fun r -> string r.Event)
                        return context, f.Model.Requests |> List.map canonical, sessionEvents
                    }

                let! first = once ()
                let! second = once ()
                let context1, requests1, events1 = first
                let context2, requests2, events2 = second
                Expect.equal context2 context1 "the context log"
                Expect.equal requests2 requests1 "the requests"
                Expect.equal events2 events1 "the session's events"
            }
        ]
