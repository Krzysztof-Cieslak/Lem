namespace Lem.Host

open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Runs
open Lem.Runs.Host

/// Runs on a host, as the client protocol (`run/*`), goals and workflows use them.
[<RequireQualifiedAccess>]
module HostRuns =
    /// The runs the host created, by id.
    let entries (host: Host) : RunEntry list =
        host.RunEntries.Values |> Seq.sortBy (fun e -> e.Run) |> List.ofSeq

    /// The runs the host created, with where each is now (`run/list`, T215c).
    let listed (host: Host) : Eff<HostEnv, RunListed list> =
        entries host
        |> List.map (fun entry ->
            RunHost.state host.Runs entry.Run
            |> Eff.map (fun snapshot ->
                let state = snapshot.State

                let waiting =
                    state.Steps
                    |> List.tryPick (fun s ->
                        match s.Status with
                        | StepStatus.Waiting reason when reason.StartsWith "approval: " -> Some reason
                        | StepStatus.Waiting reason -> Some(s.Label + ": " + reason)
                        | _ -> None)

                {
                    Entry = entry
                    Status = RunTimeline.status state
                    Usd = state.Budget.Spent.Usd
                    CreatedAt = state.CreatedAt
                    EndedAt = state.EndedAt
                    Waiting = waiting
                    Note = RunTimeline.note state
                }))
        |> Eff.all

    /// Whether a run exists: the host indexed it, or its log has events (a child run).
    let exists (host: Host) (run: string) : Eff<HostEnv, bool> =
        match host.RunEntries.TryGetValue run with
        | true, _ -> Eff.ret true
        | _ ->
            Lem.Machines.Host.EventLog.head host.Runs.Log (Run.stream run)
            |> Eff.map (fun head -> head > 0L)

    /// Creates a root run: its entry in the index, then the run (its program, by kind, starts at once).
    /// Creating it again with the same key changes nothing.
    let createFor
        (host: Host)
        (session: string option)
        (key: IdempotencyKey)
        (by: Attribution)
        (spec: RunSpec)
        : Eff<HostEnv, Outcome> =
        eff {
            let entry =
                {
                    Run = spec.Id
                    Kind = spec.Kind
                    Title = spec.Title
                    Workspace = Some host.Options.Workspace
                    Session = session
                }

            do! RunIndex.add host.RunIndex by entry
            host.RunEntries[spec.Id] <- entry
            return! RunHost.createRun host.Runs key by spec
        }

    /// The steps a fork at `step` keeps (T215b): those that started before it, are over (done or skipped)
    /// and are not steps it is part of; `None` if the run has no such step.
    let forkedSteps (state: RunState) (step: string) : Step list option =
        match state.Steps |> List.tryFindIndex (fun s -> s.Id = step) with
        | None -> None
        | Some index ->
            let rec ancestors (id: string) (found: Set<string>) =
                match Run.tryStep id state |> Option.bind _.Parent with
                | Some parent when not (found.Contains parent) -> ancestors parent (found.Add parent)
                | _ -> found

            let enclosing = ancestors step Set.empty

            state.Steps
            |> List.take index
            |> List.filter (fun s ->
                not (enclosing.Contains s.Id)
                && (s.Child |> Option.forall _.End.IsSome)
                && (match s.Status with
                    | StepStatus.Ended(StepOutcome.Done _)
                    | StepStatus.Ended(StepOutcome.Skipped _) -> true
                    | _ -> false))
            |> Some

    /// Creates a root run made from another (T215b: relaunched or forked), indexed as the original is (its
    /// session's), and its program starts at once. Creating it again with the same key changes nothing.
    let createFrom
        (host: Host)
        (original: RunEntry option)
        (key: IdempotencyKey)
        (by: Attribution)
        (spec: RunSpec)
        (origin: RunOrigin)
        (recorded: Step list)
        : Eff<HostEnv, Outcome> =
        eff {
            let entry =
                {
                    Run = spec.Id
                    Kind = spec.Kind
                    Title = spec.Title
                    Workspace = Some host.Options.Workspace
                    Session = original |> Option.bind _.Session
                }

            do! RunIndex.add host.RunIndex by entry
            host.RunEntries[spec.Id] <- entry
            return! RunHost.send host.Runs spec.Id key by (Command.CreateFrom(spec, origin, recorded))
        }

    /// Creates a root run no session started.
    let create (host: Host) (key: IdempotencyKey) (by: Attribution) (spec: RunSpec) : Eff<HostEnv, Outcome> =
        createFor host None key by spec

    /// `create` as a task, with a caller's cancellation.
    let createTask
        (host: Host)
        (key: IdempotencyKey)
        (by: Attribution)
        (spec: RunSpec)
        (cancellation: CancellationToken)
        : Task<Outcome> =
        Eff.run (Host.within host cancellation) (create host key by spec)
