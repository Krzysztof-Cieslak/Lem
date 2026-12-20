namespace Lem.Ledger.Host

open Lem.Machines
open Lem.Store
open Lem.Ledger

/// What a decision's actor handles: a command (`Decision.handle`), or stored events another store
/// made, imported byte for byte (`LedgerStore.Append`). Imports go through the actor so it stays the
/// single writer of the decision's stream.
[<RequireQualifiedAccess>]
type LedgerInput =
    | Command of LedgerCommand
    | Import of StoredEvent list

    override this.ToString() =
        match this with
        | Command command -> string command
        | Import events -> "import " + string events.Length + " events"

/// The decision ledger as `Machine`s (spec §4.4, §12.2): one per decision, on its own stream of a
/// store, and their event schema. Lem.Ledger has the machine's pure functions (`Decision`) without the
/// machine host's types; this is where they meet them, as `GrantMachine` does for the grants log.
[<RequireQualifiedAccess>]
module LedgerMachine =
    /// The stream of a decision in a store: `ledger/<store>/<decision-id>` (`Decision.streamName`).
    let stream (store: string) (decision: DecisionId) : StreamId =
        StreamId(Decision.streamName store decision)

    /// The rejection of an import with an event whose parent the decision does not have (T302c): another
    /// writer's events must come first, or the events are of another history of the decision.
    [<Literal>]
    let ImportConflict = "ledger.import-conflict"

    /// The rejection of malformed imported events.
    [<Literal>]
    let ImportInvalid = "ledger.import-invalid"

    /// Whether stored events can be one decision's: not empty, of one decision, of a schema version this
    /// host reads, each hash its event's, each event once, and each event after those of its parents that
    /// are among them (a topological order, `History.topological`). The decision.
    let check (events: StoredEvent list) : Result<DecisionId, string> =
        match events with
        | [] -> Error "no events"
        | first :: _ ->
            let ordered =
                events
                |> List.fold
                    (fun (ok, seen: Set<EventHash>) e ->
                        let later =
                            e.Parents
                            |> List.exists (fun p ->
                                not (seen.Contains p) && events |> List.exists (fun x -> x.Hash = p))

                        ok && not later, seen.Add e.Hash)
                    (true, Set.empty)
                |> fst

            match events |> List.tryFind (fun e -> e.Decision <> first.Decision) with
            | Some other -> Error("events of " + first.Decision.Value + " and " + other.Decision.Value)
            | None ->
                match events |> List.tryFind (fun e -> e.SchemaVersion > Codecs.SchemaVersion) with
                | Some e -> Error("schema version " + string e.SchemaVersion + " of " + e.Hash.Value)
                | None ->
                    match events |> List.tryFind (Hash.verify >> not) with
                    | Some e -> Error(e.Hash.Value + " is not the hash of its event")
                    | None when (events |> List.distinctBy _.Hash).Length <> events.Length ->
                        Error "an event comes twice"
                    | None when not ordered -> Error "an event comes before one of its parents"
                    | None -> Ok first.Decision

    /// Why the events a decision lacks cannot follow the events it has (`known`), if they cannot: each
    /// event's parents are known or among the events before it, and only a new decision's opening has
    /// none. An unknown parent (another writer's events must come first) or a second history of the
    /// decision is a conflict (T302c: a fork whose parents are known is accepted).
    let unknownParent (known: Set<EventHash>) (fresh: StoredEvent list) : string option =
        fresh
        |> List.fold
            (fun (found: string option, seen: Set<EventHash>) e ->
                match found with
                | Some _ -> found, seen
                | None ->
                    match e.Parents |> List.tryFind (fun p -> not (seen.Contains p)) with
                    | Some p -> Some("the parent " + p.Value + " of " + e.Hash.Value + " is unknown"), seen
                    | None when e.Parents.IsEmpty && not seen.IsEmpty ->
                        Some(e.Hash.Value + " has no parents: another history of the decision"), seen
                    | None -> None, seen.Add e.Hash)
            (None, known)
        |> fst

    /// Whether stored events can be imported after a decision's state: one decision's events (`check`)
    /// of the stream (in the store `store`); those it has already change nothing; the rest follow known
    /// events (`unknownParent`: else `ImportConflict`), and a new decision's first event is its opening.
    /// The known events are those of `state.History`, which is never written: a state folded from the
    /// stream (`LedgerService.start` rebuilds every actor so) knows them all, but one decoded from a
    /// snapshot (`Actor.startFrom`) knows none and would take every event as fresh.
    let import
        (store: string)
        (stream: StreamId)
        (state: DecisionState)
        (events: StoredEvent list)
        : Result<StoredEvent list, Rejection> =
        let invalid (reason: string) =
            Error(Rejection.create ImportInvalid ("Cannot import: " + reason + "."))

        match check events with
        | Error reason -> invalid reason
        | Ok decision when stream.Value <> Decision.streamName store decision ->
            invalid ("events of " + decision.Value + " on " + stream.Value)
        | Ok _ ->
            let known = state.History.Parents |> Map.keys |> Set.ofSeq
            let fresh = events |> List.filter (fun e -> not (known.Contains e.Hash))

            match state.Decision, fresh with
            | _, [] -> Ok []
            | None, first :: _ when not first.Parents.IsEmpty || not (first.Event.IsOpened) ->
                invalid "a decision's first event is its opening"
            | _ ->
                match unknownParent known fresh with
                | Some reason -> Error(Rejection.create ImportConflict ("Cannot import: " + reason + "."))
                | None -> Ok fresh

    /// The decision machine on its stream: commands through `Decision.handle` (refusals become
    /// rejections with the error's stable code, `ledger.*`), imports through `import`, and `React`
    /// delivering settlements (T301d). `store` is the id of the store the stream is in.
    let machine (store: string) (stream: StreamId) : Machine<LedgerInput, StoredEvent, DecisionState, LedgerIntent> =
        {
            Initial = Decision.initial
            Evolve = Decision.evolve
            Handle =
                fun state input ->
                    match input with
                    | LedgerInput.Command command ->
                        Decision.handle state command
                        |> Result.mapError (fun e -> Rejection.create e.Code e.Message)
                    | LedgerInput.Import events -> import store stream state events
            React = Decision.react stream.Value
        }

    /// The machine's `Recover`: the delivery of the settlement in force, again (`Decision.recover`).
    let recover (stream: StreamId) : DecisionState -> LedgerIntent list = Decision.recover stream.Value

    /// Version 1 of the ledger's event schema: stored events (`Codecs.storedEvent`), which refuse a
    /// schema version above `Codecs.SchemaVersion`. Committed events are never rewritten: a new version
    /// needs an upcaster (docs/modules/store.md).
    let schema: EventSchema<StoredEvent> = EventSchema.create Codecs.storedEvent
