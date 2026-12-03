namespace Lem.Host

open System
open System.Collections.Concurrent
open System.Threading
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Fakes

/// A scripted model for agent tests (`lem test`, T408b): the Claude Messages API's documented stream
/// format, each request answered with the next reply (a cell, as the `cell` tool call, or text), over
/// the host's own HTTP for everything else. No key leaves: requests to the API never go out.
[<RequireQualifiedAccess>]
module ScriptedModel =
    /// The model agent tests choose: one of the Claude API's catalog, answered by the script.
    [<Literal>]
    let ModelId = "anthropic/claude-sonnet-5-5"

    /// What a request is answered with.
    [<RequireQualifiedAccess>]
    type Reply =
        | Cell of code: string
        | Text of string

    let private sse (events: (string * string) list) : string =
        events
        |> List.map (fun (name, data) -> $"event: {name}\ndata: {data}\n\n")
        |> String.concat ""

    let private messageStart (n: int) =
        $"{{\"type\":\"message_start\",\"message\":{{\"id\":\"msg_{n}\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[],\"model\":\"claude-sonnet-5-5\",\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{{\"input_tokens\":400,\"output_tokens\":1}}}}}}"

    let private ending (reason: string) =
        [
            "content_block_stop", "{\"type\":\"content_block_stop\",\"index\":0}"
            "message_delta",
            $"{{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{reason}\",\"stop_sequence\":null}},\"usage\":{{\"output_tokens\":30}}}}"
            "message_stop", "{\"type\":\"message_stop\"}"
        ]

    /// A stream of one reply.
    let stream (n: int) (reply: Reply) : string =
        match reply with
        | Reply.Text text ->
            sse (
                [
                    "message_start", messageStart n
                    "content_block_start",
                    "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}"
                    "content_block_delta",
                    $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":{Json.quote text}}}}}"
                ]
                @ ending "end_turn"
            )
        | Reply.Cell code ->
            let arguments = Json.serialize (Json.Object [ "code", Json.String code ])

            sse (
                [
                    "message_start", messageStart n
                    "content_block_start",
                    $"{{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{{\"type\":\"tool_use\",\"id\":\"toolu_{n}\",\"name\":\"cell\",\"input\":{{}}}}}}"
                    "content_block_delta",
                    $"{{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":{Json.quote arguments}}}}}"
                ]
                @ ending "tool_use"
            )

    /// HTTP where the Claude API's Messages requests get the replies in order (after the last, an
    /// error that says the script ended), and anything else goes to `fallback`. `asked` counts them.
    let http (clock: Clock) (replies: Reply list) (fallback: Http) : Http * (unit -> int) =
        let queue = ConcurrentQueue<Reply>(replies)
        let mutable count = 0

        let send (request: HttpRequest) (cancellation: CancellationToken) =
            if request.Url.Contains("/v1/messages", StringComparison.Ordinal) then
                let n = Interlocked.Increment &count

                let reply =
                    match queue.TryDequeue() with
                    | true, reply ->
                        HttpReply.text 200 (stream n reply)
                        |> HttpReply.withHeader "content-type" "text/event-stream"
                    | _ ->
                        HttpReply.text
                            400
                            "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"the test's model script has no more replies\"}}"
                        |> HttpReply.withHeader "content-type" "application/json"

                (InMemoryHttp(clock, (fun _ -> Some(Ok reply)))).Http.Send request cancellation
            else
                fallback.Send request cancellation

        { Send = send }, (fun () -> count)
