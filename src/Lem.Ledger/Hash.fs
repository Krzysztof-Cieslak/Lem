namespace Lem.Ledger

open Lem.Contracts

/// Hashes and ids of the ledger: stored events are named by the SHA-256 of their canonical JSON
/// (`Json.serializeCanonical`), and decisions by their scope and key.
[<RequireQualifiedAccess>]
module Hash =
    /// The hash of a stored event's members (every member but the hash itself): `sha256:<hex>` of
    /// the canonical JSON of `{schemaVersion, parents, decision, event, by, at}`.
    let ofEvent
        (version: int)
        (parents: EventHash list)
        (decision: DecisionId)
        (event: DecisionEvent)
        (by: string)
        (at: int64)
        : EventHash =
        let json = Codecs.hashed version parents decision event by at
        EventHash("sha256:" + Sha256.ofText (Json.serializeCanonical json))

    /// A stored event of schema version 1, with its hash.
    let store
        (parents: EventHash list)
        (decision: DecisionId)
        (event: DecisionEvent)
        (by: string)
        (at: int64)
        : StoredEvent =
        {
            SchemaVersion = Codecs.SchemaVersion
            Hash = ofEvent Codecs.SchemaVersion parents decision event by at
            Parents = parents
            Decision = decision
            Event = event
            By = by
            At = at
        }

    /// Stored events in a chain after `parents` (a decision's heads, T302c): the first event's parents
    /// are `parents`, and each next event's the one before it.
    let follow
        (parents: EventHash list)
        (decision: DecisionId)
        (by: string)
        (at: int64)
        (events: DecisionEvent list)
        : StoredEvent list =
        events
        |> List.fold
            (fun (parents, stored) event ->
                let next = store parents decision event by at
                [ next.Hash ], next :: stored)
            (parents, [])
        |> snd
        |> List.rev

    /// Stored events in a linear chain after `head` (`follow` of the head alone).
    let chain
        (head: EventHash option)
        (decision: DecisionId)
        (by: string)
        (at: int64)
        (events: DecisionEvent list)
        : StoredEvent list =
        follow (Option.toList head) decision by at events

    /// Whether a stored event's hash is the hash of its members.
    let verify (stored: StoredEvent) : bool =
        ofEvent stored.SchemaVersion stored.Parents stored.Decision stored.Event stored.By stored.At = stored.Hash

    /// A decision's id: `d-` and the first 16 hex digits of the SHA-256 of the canonical JSON of
    /// `{scope, key}`. Opening is idempotent per (scope, key); promotion keeps the id.
    let decisionId (scope: Scope) (key: Key) : DecisionId =
        let json =
            Json.Object [ "scope", Codecs.scope.Encode scope; "key", Codecs.key.Encode key ]

        DecisionId("d-" + (Sha256.ofText (Json.serializeCanonical json)).Substring(0, 16))
