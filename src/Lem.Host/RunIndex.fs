namespace Lem.Host

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store

/// A run the host created (a root run): what clients list. Runs' own logs say everything else, and a
/// root's children are in its state.
type RunEntry =
    {
        Run: string
        Kind: string
        Title: string
        /// The workspace it was started in (absent in entries before T215c).
        Workspace: string option
        /// The session that started it, if one did (a TUI's `/workflow`, `/goal`; a cell's `lem.workflow.run`,
        /// an agent a session invoked, T304j): the session its progress notes go to.
        Session: string option
    }

    override this.ToString() = $"run {this.Run} ({this.Kind})"

/// A run of the host as `run/list` gives it (T215c): its entry, and where it is now.
type RunListed =
    {
        Entry: RunEntry
        /// In a word (`running`, `waiting`, `complete`, …): `RunTimeline.status`.
        Status: string
        /// Dollars it spent.
        Usd: decimal
        CreatedAt: int64
        EndedAt: int64 option
        /// What it waits on, if a step waits: the step's label and why.
        Waiting: string option
        /// Its latest progress note (T304j: `lem.notify`), on its first line.
        Note: string option
    }

    override this.ToString() = $"{this.Entry} {this.Status}"

/// What the run index records. Kept forever: add cases, never change an old one's JSON without a new
/// schema version and an upcaster.
[<RequireQualifiedAccess>]
type RunIndexEvent =
    | Created of RunEntry

    override this.ToString() =
        match this with
        | Created entry -> "created " + string entry

/// The host's index of the runs it created (stream `host/runs`): which runs exist, so a host that
/// starts wakes the runs with work in flight, and clients can list them. The host is its only writer;
/// a run is indexed once, keyed by its id.
[<RequireQualifiedAccess>]
module RunIndex =
    let stream: StreamId = StreamId.create "host" "runs"

    let entry: Codec<RunEntry> =
        Codec.record {
            let! run = Codec.field "run" (fun (e: RunEntry) -> e.Run) Codec.string
            and! kind = Codec.field "kind" (fun (e: RunEntry) -> e.Kind) Codec.string
            and! title = Codec.field "title" (fun (e: RunEntry) -> e.Title) Codec.string
            // Added with the runs sidebar (T215c): absent in earlier entries.
            and! workspace =
                Codec.optionalField "workspace" (fun (e: RunEntry) -> e.Workspace) Codec.string

            and! session =
                Codec.optionalField "session" (fun (e: RunEntry) -> e.Session) Codec.string

            return
                {
                    Run = run
                    Kind = kind
                    Title = title
                    Workspace = workspace
                    Session = session
                }
        }
        |> Codec.describe "A run the host created."
        |> Codec.named "RunEntry"

    /// `{"kind": "created", "run", "kind", "title"}` would clash: the entry is under `entry`.
    let event: Codec<RunIndexEvent> =
        Codec.union "kind" {
            let! created =
                Codec.case1 "created" RunIndexEvent.Created (Field.required "entry" entry)

            return
                fun value ->
                    match value with
                    | RunIndexEvent.Created e -> created e
        }

    /// Version 1.
    let schema: EventSchema<RunIndexEvent> = EventSchema.create event

    let typed (log: EventLog<Payload>) : EventLog<RunIndexEvent> = EventLog.typed schema log

    /// Indexes a run once: adding it again changes nothing.
    let add<'R when 'R :> IClock and 'R :> IScope>
        (log: EventLog<RunIndexEvent>)
        (by: Attribution)
        (run: RunEntry)
        : Eff<'R, unit> =
        eff {
            let! now = Clock.now
            let mutable added = false

            while not added do
                let! head = EventLog.head log stream

                let meta =
                    {
                        At = now
                        By = by
                        Key = IdempotencyKey("run/" + run.Run)
                        Cause = None
                    }

                match! EventLog.append log stream head meta [ RunIndexEvent.Created run ] with
                | Ok _
                | Error(Duplicate _) -> added <- true
                | Error(Conflict _) -> ()
        }

    /// The indexed runs, oldest first.
    let entries<'R when 'R :> IScope> (log: EventLog<RunIndexEvent>) : Eff<'R, RunEntry list> =
        EventLog.readAll log stream 0L
        |> Eff.map (
            List.map (fun recorded ->
                match recorded.Event with
                | RunIndexEvent.Created entry -> entry)
        )

/// Waking runs when the host starts: their actors recover (the steps that were running are in doubt and
/// their programs are driven again), and so do their children still going.
[<RequireQualifiedAccess>]
module HostRunsWake =
    let rec wake<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (runs: Lem.Runs.Host.RunHost<'R>)
        (run: string)
        : Eff<'R, unit> =
        eff {
            let! snapshot = Lem.Runs.Host.RunHost.state runs run

            for step in snapshot.State.Steps do
                match step.Child with
                | Some child when child.End.IsNone && Lem.Runs.Run.isLive step -> do! wake runs child.Run
                | _ -> ()
        }
