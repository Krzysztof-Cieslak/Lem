namespace Lem.Host

open System.IO
open Lem.Effects
open Lem.Ledger
open Lem.Sdk

/// Ledger store providers (`ledger-store`, T302d): an extension's provider (the bundled `lem.ledger.git`,
/// or another privileged one) opened for the host's workspace, with the host's files (confined to the
/// store's directory, `.lem/ledger`) and shell, as `WorkspaceCopy` runs copy providers. The ledger does
/// not use them yet (T302e exports to them).
[<RequireQualifiedAccess>]
module LedgerStoreProviders =
    /// The directory a store of a workspace keeps its files in: `<workspace>/.lem/ledger`.
    let directory (workspace: string) : string =
        Path.Combine(Array.append [| workspace |] (GitLayout.Directory.Split '/'))

    /// A provider's environment for a site: its extension's environment, the host's files confined to the
    /// store's directory, and the host's shell.
    let env (host: HostEnv) (site: LedgerStoreSite) (contributed: Contributed<LedgerStoreProvider>) : LedgerStoreEnv =
        let root = directory site.Workspace

        {
            Extension = contributed.Env
            FsRead = Fs.confineRead root host.FsRead
            Fs = Fs.confine root host.Fs
            Shell = host.Shell
        }

    /// Opens an extension's provider at a site: `Ok None` when the workspace has not opted in. What it
    /// throws is a failure naming the provider.
    let openAt
        (site: LedgerStoreSite)
        (contributed: Contributed<LedgerStoreProvider>)
        : Eff<HostEnv, Result<LedgerStore option, string>> =
        fun host ->
            let storeEnv = env host site contributed

            task {
                match!
                    Eff.catch (Eff.delay (fun () -> LedgerStoreEnv.within storeEnv (contributed.Value.Open site))) host
                with
                | Ok result -> return result |> Result.mapError (fun e -> contributed.By + ": " + e)
                | Error e ->
                    return
                        Error(
                            contributed.By
                            + " failed to open a store: "
                            + e.GetType().Name
                            + ": "
                            + e.Message
                        )
            }

    /// Opens every contributed provider at a site, in contribution order: the stores the workspace opted
    /// into, and the providers that failed, by `<extension>/<id>`.
    let openAll
        (site: LedgerStoreSite)
        (providers: Contributed<LedgerStoreProvider> list)
        : Eff<HostEnv, (string * Result<LedgerStore, string>) list> =
        eff {
            let mutable opened = []

            for contributed in providers do
                match! openAt site contributed with
                | Ok(Some store) -> opened <- (contributed.By, Ok store) :: opened
                | Ok None -> ()
                | Error e -> opened <- (contributed.By, Error e) :: opened

            return List.rev opened
        }
