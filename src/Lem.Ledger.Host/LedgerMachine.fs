namespace Lem.Ledger.Host

open Lem.Machines
open Lem.Store
open Lem.Ledger

/// The decision ledger as `Machine`s (spec §4.4, §12.2): one per decision, on its own stream of a
/// store, and their event schema.
[<RequireQualifiedAccess>]
module LedgerMachine =
    /// The stream of a decision in a store: `ledger/<store>/<decision-id>`.
    let stream (store: string) (decision: DecisionId) : StreamId = Decision.stream store decision

    /// The decision machine on its stream (`Decision.machine`): `Handle` refuses with the error's stable
    /// code (`ledger.*`) and message, `React` delivers settlements (T301d).
    let machine (stream: StreamId) : Machine<LedgerCommand, StoredEvent, DecisionState, LedgerIntent> =
        Decision.machine stream

    /// Version 1 of the ledger's event schema: stored events (`Codecs.storedEvent`), which refuse a
    /// schema version above `Codecs.SchemaVersion`. Committed events are never rewritten: a new version
    /// needs an upcaster (docs/modules/store.md).
    let schema: EventSchema<StoredEvent> = EventSchema.create Codecs.storedEvent
