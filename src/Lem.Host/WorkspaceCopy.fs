namespace Lem.Host

open Lem.Contracts
open Lem.Effects
open Lem.Environments
open Lem.Sdk

/// A workspace-copy provider as the workflow executor calls it (T304d): an extension's `workspace-copy`
/// contribution (the bundled `lem.copy.worktree` and `lem.copy.lane`, or another), run in its extension's
/// environment with the workspace's shell. Every call's failure is a value.
[<NoEquality; NoComparison>]
type CopyProvider =
    {
        Prepare: CopySource -> Eff<HostEnv, Result<CopyMade, string>>
        Collect: CopyHeld -> Eff<HostEnv, Result<CopyChanges, string>>
        Merge: CopyMerge -> Eff<HostEnv, Result<CopyMerged, string>>
        Discard: CopyHeld -> bool -> Eff<HostEnv, Result<unit, string>>
    }

    override _.ToString() = "copy provider"

/// Workspace-copy providers from extensions' contributions.
[<RequireQualifiedAccess>]
module WorkspaceCopy =
    /// Runs a provider's call in its copy environment: its extension's environment and the shell of the
    /// workspace's environment. What it throws is a failure naming the provider.
    let private call
        (workspace: Eff<HostEnv, Result<EnvHandle, string>>)
        (contributed: Contributed<WorkspaceCopy>)
        (what: string)
        (run: WorkspaceCopy -> Eff<ICopyEnv, Result<'T, string>>)
        : Eff<HostEnv, Result<'T, string>> =
        eff {
            match! workspace with
            | Error e -> return Error e
            | Ok handle ->
                let copyEnv: CopyEnv =
                    {
                        Extension = contributed.Env
                        Shell = handle.Client.Shell
                    }

                match! Eff.catch (Eff.delay (fun () -> CopyEnv.within copyEnv (run contributed.Value))) with
                | Ok result -> return result
                | Error e ->
                    return Error $"{contributed.Extension}/{contributed.Id} failed to {what}: {e.GetType().Name}"
        }

    /// An extension's provider; its commands run in the workspace's environment (`workspace`).
    let ofContribution
        (workspace: Eff<HostEnv, Result<EnvHandle, string>>)
        (contributed: Contributed<WorkspaceCopy>)
        : CopyProvider =
        {
            Prepare = fun source -> call workspace contributed "prepare a copy" (fun c -> c.Prepare source)
            Collect = fun held -> call workspace contributed "collect the changes" (fun c -> c.Collect held)
            Merge = fun merge -> call workspace contributed "merge the changes" (fun c -> c.Merge merge)
            Discard = fun held kept -> call workspace contributed "discard the copy" (fun c -> c.Discard held kept)
        }
