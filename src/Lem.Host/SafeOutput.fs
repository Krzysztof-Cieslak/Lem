namespace Lem.Host

open Lem.Contracts
open Lem.Effects
open Lem.Environments
open Lem.Sdk

/// A safe-output applier as the workflow executor calls it (T405): an extension's `safe-output-applier`
/// contribution (the bundled `lem.outputs.github`, or another), run in its extension's environment with the
/// workspace's shell. Every call's failure is a value.
[<NoEquality; NoComparison>]
type OutputApplier =
    {
        /// `<extension>/<id>`.
        Name: string
        Kinds: string list
        Targets: string list
        Validate: SafeOutputCall -> Eff<HostEnv, Result<string list, string>>
        Preview: SafeOutputCall -> Eff<HostEnv, Result<string, string>>
        Apply: SafeOutputCall -> Eff<HostEnv, Result<Json, string>>
    }

    override this.ToString() = $"applier {this.Name}"

/// Safe-output appliers from extensions' contributions.
[<RequireQualifiedAccess>]
module SafeOutput =
    /// Runs an applier's call in its output environment: its extension's environment and the shell of the
    /// workspace's environment. What it throws is a failure naming the applier.
    let private call
        (workspace: Eff<HostEnv, Result<EnvHandle, string>>)
        (contributed: Contributed<SafeOutputApplier>)
        (what: string)
        (run: SafeOutputApplier -> Eff<IOutputEnv, Result<'T, string>>)
        : Eff<HostEnv, Result<'T, string>> =
        eff {
            match! workspace with
            | Error e -> return Error e
            | Ok handle ->
                let outputEnv: OutputEnv =
                    {
                        Extension = contributed.Env
                        Shell = handle.Client.Shell
                    }

                match! Eff.catch (Eff.delay (fun () -> OutputEnv.within outputEnv (run contributed.Value))) with
                | Ok result -> return result
                | Error e ->
                    return Error $"{contributed.Extension}/{contributed.Id} failed to {what}: {e.GetType().Name}"
        }

    /// An extension's applier; its commands run in the workspace's environment (`workspace`).
    let ofContribution
        (workspace: Eff<HostEnv, Result<EnvHandle, string>>)
        (contributed: Contributed<SafeOutputApplier>)
        : OutputApplier =
        {
            Name = contributed.Extension + "/" + contributed.Id
            Kinds = contributed.Value.Kinds
            Targets = contributed.Value.Targets
            Validate = fun c -> call workspace contributed "validate" (fun a -> a.Validate c)
            Preview = fun c -> call workspace contributed "preview" (fun a -> a.Preview c)
            Apply = fun c -> call workspace contributed "apply" (fun a -> a.Apply c)
        }

    /// The applier for a kind and a target: the first that handles the kind and serves the target.
    let find (appliers: OutputApplier list) (kind: string) (target: string) : OutputApplier option =
        appliers
        |> List.tryFind (fun a ->
            List.contains kind a.Kinds
            && a.Targets |> List.exists (fun pattern -> OutputTargets.matches pattern target))
