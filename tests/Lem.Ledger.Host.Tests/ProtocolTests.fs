/// The `ledger/*` client protocol over a JSON-RPC connection (in process): who may call what, and a
/// person's request keyed by the request, so that a client's retry gets the first outcome.
module Lem.Ledger.Host.Tests.ProtocolTests

open Expecto
open Lem.Effects
open Lem.Machines
open Lem.Rpc
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

/// A host serving the ledger protocol to one client, with the caller and request keys given.
let private connect (h: Harness) (caller: LedgerProtocol.Caller) (requestKey: LedgerProtocol.RequestKey) : Peer =
    let limits = ConnectionLimits.frames ConnectionLimits.defaults
    let clientSide, serverSide = InProcess.pair 65536 limits limits

    let server =
        Service.create { Name = "host"; Version = "0" } (LedgerProtocol.handlers h.Service caller requestKey)

    let accepting = Eff.run h.Env (Rpc.accept server serverSide)

    let peer =
        wait (Eff.run h.Env (Rpc.connect (Service.create { Name = "tui"; Version = "0" } []) [] clientSide))

    wait accepting |> ignore

    match peer with
    | Ok peer -> peer
    | Error e -> failtest (string e)

let private call (h: Harness) (peer: Peer) (m: Method<'P, 'R, 'E>) (p: 'P) : Result<'R, CallError<'E>> =
    wait (Eff.run h.Env (Rpc.call peer m p))

/// Alice, through the client `tui`: a person, for every method.
let private aliceCalls: LedgerProtocol.Caller =
    fun _ -> Ok(Attribution.create alice.User.Value "tui")

let private settleA (decision: DecisionId) : SettleParams =
    {
        Decision = decision
        Answer = Answer.Choose(Key "a")
        Note = None
        DraftRevision = 0
    }

[<Tests>]
let tests =
    testList
        "Ledger protocol"
        [
            test "a person's request is keyed by the request: the same request again gets the first outcome" {
                let h = harness ()
                let decision = (h.Open request).Id
                let peer = connect h aliceCalls (fun _ by -> Some("client/" + by.Via + "/c1/7"))

                let first =
                    match call h peer LedgerProtocol.settle (settleA decision) with
                    | Ok appended -> appended
                    | other -> failtest (string other)

                Expect.equal first.Events.Length 1 "settled"

                match call h peer LedgerProtocol.settle (settleA decision) with
                | Ok again -> Expect.equal again first "the first outcome"
                | other -> failtest (string other)

                let state = ok (h.Run(LedgerService.get h.Service decision))
                Expect.equal (state.Decision |> Option.map _.Status) (Some DecisionStatus.Settled) "settled once"
                Expect.equal state.Seq (int64 (1 + request.Options.Length + 1)) "one settlement"
            }

            test "without a request key, a second settle is a new command, refused" {
                let h = harness ()
                let decision = (h.Open request).Id
                let peer = connect h aliceCalls (fun _ _ -> None)

                match call h peer LedgerProtocol.settle (settleA decision) with
                | Ok _ -> ()
                | other -> failtest (string other)

                match call h peer LedgerProtocol.settle (settleA decision) with
                | Error(CallError.Failed(LedgerError.WrongStatus _)) -> ()
                | other -> failtest (string other)
            }

            test "a caller the host refuses a method gets the typed error, and nothing changes" {
                let h = harness ()
                let decision = (h.Open request).Id

                // A viewer: reads, but is not a person who may settle.
                let viewer: LedgerProtocol.Caller =
                    fun context ->
                        if List.contains context.Method LedgerProtocol.people then
                            Error(LedgerError.NotAPerson "user:viewer has no role owner")
                        else
                            Ok(Attribution.create "user:viewer" "web")

                let peer = connect h viewer (fun _ _ -> None)

                match call h peer LedgerProtocol.list { Scope = None; Statuses = [] } with
                | Ok listed -> Expect.equal (listed.Decisions |> List.map _.Id) [ decision ] "reads"
                | other -> failtest (string other)

                for refused in
                    [
                        call h peer LedgerProtocol.settle (settleA decision)
                        call h peer LedgerProtocol.discard { Decision = decision }
                        call h peer LedgerProtocol.reopen { Decision = decision; Reason = None }
                    ] do
                    match refused with
                    | Error(CallError.Failed(LedgerError.NotAPerson _)) -> ()
                    | other -> failtest (string other)

                let state = ok (h.Run(LedgerService.get h.Service decision))
                Expect.equal (state.Decision |> Option.map _.Status) (Some DecisionStatus.Open) "still open"
            }
        ]
