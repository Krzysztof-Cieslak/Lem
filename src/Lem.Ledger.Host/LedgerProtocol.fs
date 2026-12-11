namespace Lem.Ledger.Host

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Rpc
open Lem.Sdk
open Lem.Ledger

/// The decision ledger's client protocol (spec §17 `ledger/*`, §12): each method defined once with its
/// codecs, for the host server (T301c) to serve and clients to call. Any client with the method's least
/// role lists, gets, queries and follows decisions; settling, reopening, discarding, superseding and
/// promoting are a person's (an owner's, spec §12.2): the server says who is on the other end of a
/// connection (`Caller`) and what a person's request is keyed by (`RequestKey`).
[<RequireQualifiedAccess>]
module LedgerProtocol =
    /// Decisions in a scope or with a status (all of them when the params are empty), in id order.
    let list: Method<ListParams, DecisionList, LedgerError> =
        Method.define "ledger/list" ProtocolCodecs.listParams ProtocolCodecs.decisionList
        |> Method.withErrors Codecs.error

    /// A decision's state as of its last event (`Codecs.state`); `UnknownDecision` if it has not opened.
    let get: Method<GetParams, DecisionState, LedgerError> =
        Method.define "ledger/get" ProtocolCodecs.getParams Codecs.state
        |> Method.withErrors Codecs.error

    /// The decisions relevant to a query, best first (spec §12.6, before judgments): anchors, path
    /// prefixes, topics and words.
    let query: Method<LedgerQuery, DecisionList, LedgerError> =
        Method.define "ledger/query" ProtocolCodecs.query ProtocolCodecs.decisionList
        |> Method.withErrors Codecs.error

    /// A person settles an open decision; a second settle is refused (`WrongStatus`) until it reopens.
    let settle: Method<SettleParams, Appended, LedgerError> =
        Method.define "ledger/settle" ProtocolCodecs.settleParams ProtocolCodecs.appended
        |> Method.withErrors Codecs.error

    /// A person reopens a settled decision.
    let reopen: Method<ReopenParams, Appended, LedgerError> =
        Method.define "ledger/reopen" ProtocolCodecs.reopenParams ProtocolCodecs.appended
        |> Method.withErrors Codecs.error

    /// A person discards an open or settled decision.
    let discard: Method<DiscardParams, Appended, LedgerError> =
        Method.define "ledger/discard" ProtocolCodecs.discardParams ProtocolCodecs.appended
        |> Method.withErrors Codecs.error

    /// A person records that another decision supersedes this one.
    let supersede: Method<SupersedeParams, Appended, LedgerError> =
        Method.define "ledger/supersede" ProtocolCodecs.supersedeParams ProtocolCodecs.appended
        |> Method.withErrors Codecs.error

    /// A person promotes a session decision to a repository (it keeps its id).
    let promote: Method<PromoteParams, Appended, LedgerError> =
        Method.define "ledger/promote" ProtocolCodecs.promoteParams ProtocolCodecs.appended
        |> Method.withErrors Codecs.error

    /// Follows one decision's events, or every decision's: `ledger/event` notices, each decision's in
    /// order, replayed from its first event and then live (decisions that open later included), until
    /// the request is cancelled or the connection ends. Clients fold each decision's events with
    /// `Decision.evolve`.
    let subscribe: Method<SubscribeParams, unit, LedgerError> =
        Method.define "ledger/subscribe" ProtocolCodecs.subscribeParams Codec.unit
        |> Method.withErrors Codecs.error

    /// One stored event of a decision, sent while a `ledger/subscribe` request runs.
    let event = Notification.define "ledger/event" ProtocolCodecs.notice

    /// The methods that read (a viewer's), for the host's registry of least roles.
    let reads: string list = [ list.Name; get.Name; query.Name; subscribe.Name ]

    /// The methods only a person (the host's owner) may call.
    let people: string list =
        [ settle.Name; reopen.Name; discard.Name; supersede.Name; promote.Name ]

    /// Who is on the other end of a connection, as the host server knows it: the attribution of a
    /// client that may call the request's method (`RequestContext.Method`, with its least role), or why
    /// not (`NotAPerson`).
    type Caller = RequestContext -> Result<Attribution, LedgerError>

    /// The idempotency key of a person's request (`Person.Key`): what makes a client's retry of the same
    /// request get the first outcome. The host server keys it by the client, its connection and the
    /// request's id; `None` keys the command by the decision's head.
    type RequestKey = RequestContext -> Attribution -> string option

    /// The handlers of every method, over a ledger service. Effects run in the service's environment
    /// with the request's cancellation.
    let handlers<'R, 'S when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R> and 'S :> IScope>
        (service: LedgerService<'R>)
        (caller: Caller)
        (requestKey: RequestKey)
        : Handler<'S> list =
        let reading (context: RequestContext) (read: unit -> Eff<'R, Result<'T, LedgerError>>) =
            match caller context with
            | Error e -> Eff.ret (Error e)
            | Ok _ -> LedgerService.within service (read ())

        let person
            (context: RequestContext)
            (act: Person -> Eff<'R, Result<'T, LedgerError>>)
            : Eff<'S, Result<'T, LedgerError>> =
            match caller context with
            | Error e -> Eff.ret (Error e)
            | Ok by ->
                let who: Person =
                    {
                        User = UserId by.Principal
                        Via = by.Via
                        Key = requestKey context by
                    }

                LedgerService.within service (act who)

        [
            Handler.request list (fun context p ->
                reading context (fun () ->
                    Eff.ret (
                        Ok(
                            LedgerService.query
                                service
                                { LedgerQuery.all with
                                    Scope = p.Scope
                                    Statuses = p.Statuses
                                }
                        )
                    )))
            Handler.request get (fun context p -> reading context (fun () -> LedgerService.get service p.Decision))
            Handler.request query (fun context q ->
                reading context (fun () -> Eff.ret (Ok(LedgerService.relevant service q))))
            Handler.request settle (fun context p ->
                person context (fun who -> LedgerService.settle service who p.Decision p.Answer p.Note p.DraftRevision))
            Handler.request reopen (fun context p ->
                person context (fun who -> LedgerService.reopen service who p.Decision p.Reason))
            Handler.request discard (fun context p ->
                person context (fun who -> LedgerService.discard service who p.Decision))
            Handler.request supersede (fun context p ->
                person context (fun who -> LedgerService.supersede service who p.Decision p.By))
            Handler.request promote (fun context p ->
                person context (fun who -> LedgerService.promote service who p.Decision p.Repo))
            Handler.request subscribe (fun context p ->
                reading context (fun () ->
                    let scope =
                        match p.Decision with
                        | Some decision -> ScopeQuery.decision decision
                        | None -> ScopeQuery.all

                    LedgerService.watch service scope LedgerCursor.start (fun notice ->
                        Rpc.notify context.Peer event notice |> Eff.map Result.isOk)
                    |> Eff.map (fun _ -> Ok())))
        ]
