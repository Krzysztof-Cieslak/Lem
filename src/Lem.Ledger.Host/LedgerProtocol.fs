namespace Lem.Ledger.Host

open System
open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Rpc
open Lem.Sdk
open Lem.Ledger

/// The host's repository as `ledger/promote` needs it (T302a): the ids it goes by now (`Known`: its portable
/// id once `.lem/repo.json` has one, and the old ids that alias it), and its portable id, written to
/// `.lem/repo.json` first when it has none yet (`Ensure`: the first promotion). The host reads and writes the
/// file through its capabilities (`Lem.Host.LedgerRepoFile`).
[<NoEquality; NoComparison>]
type LedgerRepoSource<'S> =
    {
        Known: Eff<'S, LedgerRepo>
        Ensure: Eff<'S, Result<string, string>>
    }

    override _.ToString() = "LedgerRepoSource"

[<RequireQualifiedAccess>]
module LedgerRepoSource =
    /// A repository whose portable id is `id` already, with no aliases.
    let ofId (id: string) : LedgerRepoSource<'S> =
        {
            Known = Eff.ret { Id = Some id; Aliases = [] }
            Ensure = Eff.ret (Ok id)
        }

/// The decision ledger's client protocol (spec §17 `ledger/*`, §12): each method defined once with its
/// codecs, for the host server (T301c) to serve and clients to call. Any client with the method's least
/// role lists, gets, queries and follows decisions; settling, reopening, discarding, superseding,
/// promoting and resolving conflicts are a person's (an owner's, spec §12.2): the server says who is on the other end of a
/// connection (`Caller`) and what a person's request is keyed by (`RequestKey`).
[<RequireQualifiedAccess>]
module LedgerProtocol =
    /// Decisions in a scope or with a status (all of them when the params are empty), in id order.
    let list: Method<ListParams, DecisionList, LedgerError> =
        Method.define "ledger/list" ProtocolCodecs.listParams ProtocolCodecs.decisionList
        |> Method.withErrors Codecs.error

    /// A decision's state as of its last event (`Codecs.state`), with its effective why beside it and where its
    /// history in the git store is now (`ProtocolCodecs.decisionView`, T302g); `UnknownDecision` if it has
    /// not opened.
    let get: Method<GetParams, DecisionView, LedgerError> =
        Method.define "ledger/get" ProtocolCodecs.getParams ProtocolCodecs.decisionView
        |> Method.withErrors Codecs.error

    /// The decisions relevant to a query, best first (spec §12.6, before judgments): anchors, path
    /// prefixes, topics and words.
    let query: Method<LedgerQuery, DecisionList, LedgerError> =
        Method.define "ledger/query" ProtocolCodecs.query ProtocolCodecs.decisionList
        |> Method.withErrors Codecs.error

    /// The workspace as a decisions panel's header shows it (T303a): whether the host has a git store for it,
    /// the checked-out branch, HEAD and the decisions whose files are not committed. Never an error.
    let workspace: Method<unit, LedgerWorkspace, LedgerError> =
        Method.define "ledger/workspace" Codec.unit ProtocolCodecs.workspace
        |> Method.withErrors Codecs.error

    /// A person settles an open decision; a second settle is refused (`WrongStatus`) until it reopens.
    let settle: Method<SettleParams, Appended, LedgerError> =
        Method.define "ledger/settle" ProtocolCodecs.settleParams ProtocolCodecs.appended
        |> Method.withErrors Codecs.error

    /// A person writes why an open or settled decision was settled: it wins over every drafted why.
    let setWhy: Method<SetWhyParams, Appended, LedgerError> =
        Method.define "ledger/setWhy" ProtocolCodecs.setWhyParams ProtocolCodecs.appended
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

    /// A person resolves a conflicted decision (T302c): one candidate in force, every other one rejected.
    let resolveConflict: Method<ResolveConflictParams, Appended, LedgerError> =
        Method.define "ledger/resolveConflict" ProtocolCodecs.resolveConflictParams ProtocolCodecs.appended
        |> Method.withErrors Codecs.error

    /// Follows one decision's events, or every decision's: `ledger/event` notices, each decision's in
    /// order, replayed after `after` (from its first event for a decision left out) and then live
    /// (decisions that open later included). Clients fold each decision's events with
    /// `Decision.evolve` and resume from the last `(decision, seq)` of each they received: nothing is
    /// sent twice or skipped. Cancelling the request (or the connection ending) ends it with the
    /// JSON-RPC cancelled error; the ledger stopping ends it with the position past the last event sent.
    let subscribe: Method<SubscribeParams, Map<DecisionId, int64>, LedgerError> =
        Method.define "ledger/subscribe" ProtocolCodecs.subscribeParams ProtocolCodecs.position
        |> Method.withErrors Codecs.error

    /// One stored event of a decision, sent while a `ledger/subscribe` request runs.
    let event = Notification.define "ledger/event" ProtocolCodecs.notice

    /// Where the history in git of the decisions a `ledger/subscribe` request selects is now (T302g:
    /// `GitStatus`, by decision): sent when the request starts and again whenever it changes (a sync after a
    /// checkout, a pull, a reset), for clients that flag rewritten history (T303).
    let gitStatus = Notification.define "ledger/gitStatus" ProtocolCodecs.gitStatuses

    /// The methods that read (a viewer's), for the host's registry of least roles.
    let reads: string list =
        [ list.Name; get.Name; query.Name; workspace.Name; subscribe.Name ]

    /// The methods only a person (the host's owner) may call.
    let people: string list =
        [
            settle.Name
            setWhy.Name
            reopen.Name
            discard.Name
            supersede.Name
            promote.Name
            resolveConflict.Name
        ]

    /// Who is on the other end of a connection, as the host server knows it: the attribution of a
    /// client that may call the request's method (`RequestContext.Method`), or why not (`NotAPerson`).
    /// The people's methods (`people`) need a person who owns the host (spec §12.2): the host server
    /// asks for the owner role for them, whatever else its table of least roles says.
    type Caller = RequestContext -> Result<Attribution, LedgerError>

    /// A client's idempotency key (a people's method's `key`) as the ledger keys the command
    /// (`Person.Key`), apart from other clients' and the host's own keys: the host server's is
    /// `client/<client id>/<key>`. A command without a key is keyed by the decision's state.
    type ClientKey = Attribution -> string -> string

    /// Whether `ledger/promote` may put a decision in the repository its params name: the host's
    /// repository (`repo`, by its portable id or an alias) when they name one; another is refused
    /// (`NotPromotable`): the host's agents see only its own repository's decisions
    /// (`LedgerHands.visible`), so a decision promoted elsewhere would vanish. Whatever the params name,
    /// the decision goes to the portable id (T302a): new events never carry an alias.
    let promotion (repo: LedgerRepo) (p: PromoteParams) : Result<unit, LedgerError> =
        match p.Repo with
        | None -> Ok()
        | Some named when LedgerRepo.matches repo named -> Ok()
        | Some named ->
            let ours =
                match repo.Id, repo.Aliases with
                | Some id, _ -> id
                | None, alias :: _ -> alias
                | None, [] -> "unnamed"

            Error(
                LedgerError.NotPromotable(
                    "this host's repository is "
                    + ours
                    + ", not "
                    + named
                    + ": promote from a host of that repository"
                )
            )

    /// Whether a decision's state lets a person promote it now, checked before the repository's id is
    /// written (`Decision.handle` checks again when it appends): a session decision, open or settled, and a valid path prefix
    /// (`Decision.checkPathPrefix`).
    let promotable (decision: DecisionId) (path: string option) (state: DecisionState) : Result<unit, LedgerError> =
        match state.Decision with
        | Some _ when Result.isError (Decision.checkPathPrefix path) -> Decision.checkPathPrefix path
        | Some { Scope = Scope.Repo _ } -> Error(LedgerError.NotPromotable "it is a repository decision already")
        | Some record when record.Status = DecisionStatus.Open || record.Status = DecisionStatus.Settled -> Ok()
        | Some record -> Error(LedgerError.WrongStatus(record.Id, record.Status))
        | None -> Error(LedgerError.UnknownDecision decision)

    /// The handlers of every method, over a ledger service, for a host whose repository is `repo` (its
    /// portable id, written on the first promotion, T302a); `sync` runs before `ledger/list`, `ledger/get`
    /// and `ledger/query` (T302f: the host's import from its git store), and before `ledger/workspace`, which
    /// `workspace` answers (the host reads the workspace's git checkout: this project runs no git). Effects run in
    /// the service's environment with the request's cancellation.
    let handlersWith<'R, 'S when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R> and 'S :> IScope>
        (sync: Eff<'S, unit>)
        (workspace': Eff<'S, LedgerWorkspace>)
        (service: LedgerService<'R>)
        (repo: LedgerRepoSource<'S>)
        (caller: Caller)
        (clientKey: ClientKey)
        : Handler<'S> list =
        let reading (context: RequestContext) (read: unit -> Eff<'R, Result<'T, LedgerError>>) =
            match caller context with
            | Error e -> Eff.ret (Error e)
            | Ok _ ->
                eff {
                    do! sync
                    return! LedgerService.within service (read ())
                }

        let person
            (context: RequestContext)
            (key: string option)
            (act: Person -> Eff<'R, Result<'T, LedgerError>>)
            : Eff<'S, Result<'T, LedgerError>> =
            match caller context with
            | Error e -> Eff.ret (Error e)
            | Ok by ->
                let who: Person =
                    {
                        User = UserId by.Principal
                        Via = by.Via
                        Key = key |> Option.map (clientKey by)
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
                                    Stale = p.Stale
                                }
                        )
                    )))
            Handler.request get (fun context p -> reading context (fun () -> LedgerService.view service p.Decision))
            Handler.request query (fun context q ->
                reading context (fun () -> Eff.ret (Ok(LedgerService.relevant service q))))
            Handler.request workspace (fun context () ->
                match caller context with
                | Error e -> Eff.ret (Error e)
                | Ok _ ->
                    eff {
                        do! sync
                        let! now = workspace'
                        return Ok now
                    })
            Handler.request settle (fun context p ->
                person context p.Key (fun who ->
                    LedgerService.settle service who p.Decision p.Answer p.Note p.DraftRevision))
            Handler.request setWhy (fun context p ->
                person context p.Key (fun who -> LedgerService.setWhy service who p.Decision p.Text))
            Handler.request reopen (fun context p ->
                person context p.Key (fun who -> LedgerService.reopen service who p.Decision p.Reason))
            Handler.request discard (fun context p ->
                person context p.Key (fun who -> LedgerService.discard service who p.Decision))
            Handler.request supersede (fun context p ->
                person context p.Key (fun who -> LedgerService.supersede service who p.Decision p.By))
            Handler.request resolveConflict (fun context p ->
                person context p.Key (fun who ->
                    LedgerService.resolveConflict service who p.Decision p.Chosen p.Rejected))
            Handler.request promote (fun context p ->
                match caller context with
                | Error e -> Eff.ret (Error e)
                | Ok _ ->
                    eff {
                        let! known = repo.Known
                        // Only a promotion that can succeed (by a person, of a live session decision, to this
                        // repository) writes the repository's id.
                        let! state = LedgerService.within service (LedgerService.get service p.Decision)

                        match
                            promotion known p
                            |> Result.bind (fun () -> Result.bind (promotable p.Decision p.Path) state)
                        with
                        | Error e -> return Error e
                        | Ok() ->
                            match! repo.Ensure with
                            | Error e -> return Error(LedgerError.Unavailable("the repository's id: " + e))
                            | Ok id ->
                                return!
                                    person context p.Key (fun who ->
                                        LedgerService.promote service who p.Decision { Repo = id; Path = p.Path })
                    })
            Handler.request subscribe (fun context p ->
                let scope =
                    match p.Decision with
                    | Some decision -> ScopeQuery.decision decision
                    | None -> ScopeQuery.all

                let watching =
                    LedgerService.watch service scope { Seen = p.After } (fun notice ->
                        Rpc.notify context.Peer event notice |> Eff.map Result.isOk)
                    |> Eff.map (fun cursor -> Ok cursor.Seen)

                // The git statuses of the decisions selected, now and at each change, until the watch ends
                // (it ends the race) or the request is cancelled.
                let statuses: Eff<'R, Result<Map<DecisionId, int64>, LedgerError>> =
                    fun env ->
                        task {
                            let store = service.Store
                            let cancellation = env.Scope.Cancellation
                            let mutable sent = None

                            while not cancellation.IsCancellationRequested do
                                let changed = store.Changed

                                let now =
                                    store.Projection.Git
                                    |> Map.filter (fun decision _ ->
                                        match p.Decision with
                                        | Some wanted -> decision = wanted
                                        | None -> true)

                                if sent <> Some now then
                                    let! _ = Rpc.notify context.Peer gitStatus now env
                                    sent <- Some now

                                try
                                    do! changed.WaitAsync cancellation
                                with :? OperationCanceledException ->
                                    ()

                            return raise (OperationCanceledException cancellation)
                        }

                let follow = Eff.race [ watching; statuses ]

                match caller context with
                | Error e -> Eff.ret (Error e)
                | Ok _ ->
                    // Ends when the request is cancelled or the connection ends (a peer that closes
                    // its side lets handlers finish: the watch would wait for the next event).
                    fun (env: 'S) ->
                        task {
                            // Linked to the connection's end: disposing it when the watch ends drops both links.
                            use following =
                                CancellationTokenSource.CreateLinkedTokenSource(
                                    env.Scope.Cancellation,
                                    context.Peer.Ending
                                )

                            let service' = service.Env

                            return!
                                follow (
                                    service'.WithScope
                                        { service'.Scope with
                                            Cancellation = following.Token
                                        }
                                )
                        })
        ]

    /// The handlers of every method (`handlersWith`), with nothing to bring up to date before reads and a
    /// workspace without git.
    let handlers<'R, 'S when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R> and 'S :> IScope>
        (service: LedgerService<'R>)
        (repo: LedgerRepoSource<'S>)
        (caller: Caller)
        (clientKey: ClientKey)
        : Handler<'S> list =
        handlersWith (Eff.ret ()) (Eff.ret LedgerWorkspace.none) service repo caller clientKey
