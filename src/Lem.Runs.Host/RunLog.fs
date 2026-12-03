namespace Lem.Runs.Host

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Runs

/// How runs are stored and served: the event schema of run streams, the snapshot schema of their state,
/// the projection clients and subscribers fold, and the JSON of what a subscriber receives.
module RunLog =
    /// The event schema of run streams. Version 1; a change to the JSON of an event is a new version
    /// with an upcaster (`EventSchema.evolve`), and a test that reads what version 1 wrote.
    let schema: EventSchema<Event> = EventSchema.create Codecs.event

    /// The snapshot schema of a run's state. Bump the version whenever `RunState`'s JSON or
    /// `Run.evolve` changes meaning: old snapshots are then ignored and rebuilt from the log.
    let snapshot: SnapshotSchema<RunState> =
        SnapshotSchema.create Run.StreamKind 1 Codecs.state

    /// A run's state as a projection: what actors start from and subscribers catch up with.
    let projection: Projection<RunState, Event> =
        Projection.create Run.initial Run.evolve snapshot

    /// The run events of a store's log.
    let typed (log: EventLog<Payload>) : EventLog<Event> = EventLog.typed schema log

    /// An event with its position and envelope, as clients receive it.
    let recorded: Codec<Recorded<Event>> =
        Lem.Store.Codecs.recorded Codecs.event
        |> Codec.describe "A run event with its position, time, sender, key and cause."
        |> Codec.named "RecordedRunEvent"

    /// What a subscriber receives: `{"kind": "reset", "seq", "state"}` or `{"kind": "event", …}`.
    let feed: Codec<Feed<RunState, Event>> =
        Codec.union "kind" {
            let! reset =
                Codec.case2
                    "reset"
                    (fun seq state -> Feed.Reset { Seq = seq; State = state })
                    (Field.required "seq" (Codec.int64 |> Codec.atLeast 1L))
                    (Field.required "state" Codecs.state)

            and! next = Codec.caseOf "event" Feed.Next recorded

            return
                fun value ->
                    match value with
                    | Feed.Reset snapshot -> reset snapshot.Seq snapshot.State
                    | Feed.Next event -> next event
        }
        |> Codec.describe
            "What a run subscriber receives: the state at a sequence number, replacing what it had, or the next event."
        |> Codec.named "RunFeed"

    /// Waits until the log records the first event after a sequence number that `found` picks, and
    /// returns what it picked.
    let awaitEvent<'R, 'T when 'R :> IScope>
        (log: EventLog<Event>)
        (stream: StreamId)
        (after: int64)
        (found: Event -> 'T option)
        : Eff<'R, 'T> =
        eff {
            let result = ref None

            let! _ =
                EventLog.subscribe log stream after (fun recorded ->
                    eff {
                        match found recorded.Event with
                        | Some value ->
                            result.Value <- Some value
                            return false
                        | None -> return true
                    })

            return
                match result.Value with
                | Some value -> value
                | None -> invalidOp ("The subscription to " + string stream + " ended early.")
        }

    /// Waits until the run ends, and returns how.
    let awaitEnd<'R when 'R :> IScope> (log: EventLog<Event>) (run: string) : Eff<'R, RunEnd> =
        awaitEvent log (Run.stream run) 0L (fun event ->
            match event with
            | Event.Ended(ended, _, _) -> Some ended
            | _ -> None)
