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

    /// The rejection of an import whose first event does not follow the decision's head.
    [<Literal>]
    let ImportConflict = "ledger.import-conflict"

    /// The rejection of malformed imported events.
    [<Literal>]
    let ImportInvalid = "ledger.import-invalid"

    /// Whether stored events are one decision's chain: not empty, of one decision, of a schema version
    /// this host reads, each hash its event's, and each event the parent of the next. The decision.
    let check (events: StoredEvent list) : Result<DecisionId, string> =
        match events with
        | [] -> Error "no events"
        | first :: _ ->
            let linked =
                events
                |> List.pairwise
                |> List.forall (fun (before, after) -> after.Parents = [ before.Hash ])

            match events |> List.tryFind (fun e -> e.Decision <> first.Decision) with
            | Some other -> Error("events of " + first.Decision.Value + " and " + other.Decision.Value)
            | None ->
                match events |> List.tryFind (fun e -> e.SchemaVersion > Codecs.SchemaVersion) with
                | Some e -> Error("schema version " + string e.SchemaVersion + " of " + e.Hash.Value)
                | None ->
                    match events |> List.tryFind (Hash.verify >> not) with
                    | Some e -> Error(e.Hash.Value + " is not the hash of its event")
                    | None when not linked -> Error "each event's parents are the event before it"
                    | None -> Ok first.Decision

    /// Whether stored events can be imported after a decision's state: a chain (`check`) of the
    /// decision of the stream (in the store `store`), its first event after the head, and a new
    /// decision's first event its opening.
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
            match state.Decision, events with
            | _, first :: _ when first.Parents <> Option.toList state.Head ->
                Error(Rejection.create ImportConflict "The first event does not follow the decision's head.")
            | None, { Event = DecisionEvent.Opened _ } :: _
            | Some _, _ -> Ok events
            | None, _ -> invalid "a decision's first event is its opening"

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
