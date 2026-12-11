/// `Peer.Ended` and `Peer.Ending`: they resolve as soon as a connection ends, once, on every path
/// (a local close, the peer closing, the transport failing, a protocol violation), before
/// `Completion` when a handler the peer's close lets finish is still running.
module Lem.Rpc.Tests.EndedTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.Effects.Live
open Lem.Rpc

type private Env =
    {
        Clock: Clock
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface IScopeWith<Env> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override _.ToString() = "Env"

let private env =
    {
        Clock = SystemClock.clock
        Scope = Scope.root
    }

let private within (t: Task<'T>) : 'T =
    t.WaitAsync(TimeSpan.FromSeconds 30.0).GetAwaiter().GetResult()

/// `test/hold`: runs until `release` completes, whatever happens to the connection.
let private hold = Method.define "test/hold" Codec.unit Codec.unit

type private Server =
    {
        Peer: Peer
        Client: Peer
        ClientEnd: Transport
        /// The hold handler started.
        Holding: TaskCompletionSource<unit>
        /// Lets the hold handler finish.
        Release: TaskCompletionSource<unit>
    }

let private limits =
    { ConnectionLimits.defaults with
        MaxMessageSize = 4096
    }

/// A server with `test/hold` and a client, connected in process.
let private connect () : Server =
    let clientEnd, serverEnd =
        InProcess.pair (1 <<< 20) (ConnectionLimits.frames ConnectionLimits.defaults) (ConnectionLimits.frames limits)

    let holding =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let server =
        Service.create
            { Name = "server"; Version = "0" }
            [
                Handler.request hold (fun _ () ->
                    fun (_: Env) ->
                        task {
                            holding.TrySetResult() |> ignore
                            do! release.Task
                            return Ok()
                        })
            ]
        |> Service.withLimits limits

    let accepting = Eff.run env (Rpc.accept server serverEnd)

    let client =
        within (Eff.run env (Rpc.connect (Service.create { Name = "client"; Version = "0" } []) [] clientEnd))

    match within accepting, client with
    | Ok peer, Ok client ->
        {
            Peer = peer
            Client = client
            ClientEnd = clientEnd
            Holding = holding
            Release = release
        }
    | other -> failtest (string other)

/// Ended resolved with the reason Completion gives, once, and Ending is cancelled.
let private expectEnded (peer: Peer) : CloseReason =
    let reason = within peer.Ended
    Expect.isTrue peer.Ending.IsCancellationRequested "Ending is cancelled"
    Expect.equal (within peer.Completion) reason "the same reason as Completion"
    Expect.equal (within peer.Ended) reason "once: the same reason after"
    reason

[<Tests>]
let tests =
    testList
        "Peer.Ended"
        [
            test "not before the connection ends" {
                let s = connect ()
                Expect.isFalse s.Peer.Ended.IsCompleted "open"
                Expect.isFalse s.Peer.Ending.IsCancellationRequested "open"
                within (s.Client.CloseAsync()) |> ignore
                expectEnded s.Peer |> ignore
            }

            test "a local close: Local, and again Local" {
                let s = connect ()
                Expect.equal (within (s.Client.CloseAsync())) CloseReason.Local "closed"
                Expect.equal (expectEnded s.Client) CloseReason.Local "local"
                within (s.Client.CloseAsync()) |> ignore
                Expect.equal (within s.Client.Ended) CloseReason.Local "once"
            }

            test "the peer closes: before Completion, while a handler the close lets finish still runs" {
                let s = connect ()
                let calling = Eff.run env (Rpc.call s.Client hold ())
                within s.Holding.Task
                let closing = s.Client.CloseAsync()
                let reason = within s.Peer.Ended
                Expect.equal reason CloseReason.Peer "the peer closed"
                Expect.isTrue s.Peer.Ending.IsCancellationRequested "Ending is cancelled"
                Thread.Sleep 100
                Expect.isFalse s.Peer.Completion.IsCompleted "Completion waits for the handler"
                s.Release.TrySetResult() |> ignore
                Expect.equal (within s.Peer.Completion) reason "then Completion, with the same reason"
                within closing |> ignore

                try
                    within calling |> ignore
                with _ ->
                    ()
            }

            test "the transport fails" {
                let s = connect ()
                s.ClientEnd.Abort()

                match expectEnded s.Peer with
                | CloseReason.Peer
                | CloseReason.TransportFailed _ -> ()
                | other -> failtest (string other)
            }

            test "a protocol violation: a message over the server's limit" {
                let s = connect ()
                let text = String('x', 2 * limits.MaxMessageSize)

                // Sent raw, past the client's own check of what the server announced.
                let frame =
                    "{\"jsonrpc\":\"2.0\",\"method\":\"test/big\",\"params\":[\"" + text + "\"]}"

                within (s.ClientEnd.Send (Frame.Text frame) CancellationToken.None) |> ignore

                match expectEnded s.Peer with
                | CloseReason.Local -> failtest "the server did not close for a violation"
                | _ -> ()
            }
        ]
