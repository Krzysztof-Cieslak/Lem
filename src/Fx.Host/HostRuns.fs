namespace Fx.Host

open System.Threading
open System.Threading.Tasks
open Fx.Contracts
open Fx.Effects
open Fx.Machines
open Fx.Runs
open Fx.Runs.Host

/// Runs on a host, as the client protocol (`run/*`), goals and workflows use them.
[<RequireQualifiedAccess>]
module HostRuns =
    /// The runs the host created, by id.
    let entries (host: Host) : RunEntry list =
        host.RunEntries.Values |> Seq.sortBy (fun e -> e.Run) |> List.ofSeq

    /// Whether a run exists: the host indexed it, or its log has events (a child run).
    let exists (host: Host) (run: string) : Eff<HostEnv, bool> =
        match host.RunEntries.TryGetValue run with
        | true, _ -> Eff.ret true
        | _ ->
            Fx.Machines.Host.EventLog.head host.Runs.Log (Run.stream run)
            |> Eff.map (fun head -> head > 0L)

    /// Creates a root run: its entry in the index, then the run (its program, by kind, starts at once).
    /// Creating it again with the same key changes nothing.
    let create (host: Host) (key: IdempotencyKey) (by: Attribution) (spec: RunSpec) : Eff<HostEnv, Outcome> =
        eff {
            let entry =
                {
                    Run = spec.Id
                    Kind = spec.Kind
                    Title = spec.Title
                }

            do! RunIndex.add host.RunIndex by entry
            host.RunEntries[spec.Id] <- entry
            return! RunHost.createRun host.Runs key by spec
        }

    /// `create` as a task, with a caller's cancellation.
    let createTask
        (host: Host)
        (key: IdempotencyKey)
        (by: Attribution)
        (spec: RunSpec)
        (cancellation: CancellationToken)
        : Task<Outcome> =
        Eff.run (Host.within host cancellation) (create host key by spec)
