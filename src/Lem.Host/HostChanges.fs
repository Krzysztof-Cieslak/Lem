namespace Lem.Host

open System
open Lem.Effects
open Lem.Envd
open Lem.Environments
open Lem.CodeAct
open Lem.Machines.Host

/// What the agent changed in a session's workspace, and two-phase undo of it (T205b): from the snapshots
/// the session's step journal recorded around each call that changed the workspace (`AgentChanges`,
/// `Undo`), on the session's environment.
[<RequireQualifiedAccess>]
module HostChanges =
    let private rejected (code: string) (message: string) = ClientError.Rejected(code, message)

    /// The workspace snapshots of a session's environment.
    let snapshotsOf (host: Host) (session: string) : Eff<HostEnv, Result<Snapshots, ClientError>> =
        effResult {
            let! environment =
                match host.Entries.TryGetValue session with
                | true, entry -> EffResult.ok entry.Environment
                | _ -> host.EnsureEnvironment |> EffResult.mapError (rejected "unavailable")

            let! handle =
                Envs.openEnv environment
                |> EffResult.mapError (fun e -> rejected "unavailable" (string e))

            return handle.Client.Snapshots
        }

    /// A session's step journal, in order.
    let journalOf (host: Host) (session: string) : Eff<HostEnv, StepEvent list> =
        StepJournal.load (StepJournal.typed host.Stores.Log) session
        |> Eff.map (List.map (fun recorded -> recorded.Event))

    /// A patch cut at `ClientProtocol.MaxPatchChars`, and whether it was.
    let private bounded (patch: string) : string * bool =
        if patch.Length > ClientProtocol.MaxPatchChars then
            patch.Substring(0, ClientProtocol.MaxPatchChars), true
        else
            patch, false

    /// The lines a unified diff adds and removes.
    let count (patch: string) : int * int =
        let mutable added = 0
        let mutable removed = 0

        for line in patch.Split('\n') do
            if
                line.StartsWith("+", StringComparison.Ordinal)
                && not (line.StartsWith("+++", StringComparison.Ordinal))
            then
                added <- added + 1
            elif
                line.StartsWith("-", StringComparison.Ordinal)
                && not (line.StartsWith("---", StringComparison.Ordinal))
            then
                removed <- removed + 1

        added, removed

    let private fileChanges (files: AgentFile list) : FileChange list =
        files |> List.map (fun f -> { Path = f.Path; Kind = f.Kind })

    let private snapshotError (e: SnapshotError) = rejected "snapshots" (string e)

    /// `session/changes`: what the agent changed in a turn (every turn's with `None`).
    let changes (host: Host) (session: string) (turn: int option) : Eff<HostEnv, Result<TurnChanges, ClientError>> =
        effResult {
            let! snapshots = snapshotsOf host session
            let! journal = journalOf host session |> Eff.map Ok

            let! files =
                AgentChanges.files snapshots (AgentChanges.spans turn journal)
                |> EffResult.mapError snapshotError

            let patches = ResizeArray<string>()

            for (before, after), group in files |> List.groupBy (fun f -> f.Before, f.After) do
                let! patch =
                    AgentChanges.patch snapshots before after (group |> List.map (fun f -> f.Path))
                    |> EffResult.mapError snapshotError

                patches.Add patch

            let whole = String.concat "" patches
            let added, removed = count whole
            let patch, truncated = bounded whole

            return
                {
                    Turn = turn
                    Files = fileChanges files
                    Added = added
                    Removed = removed
                    Patch = patch
                    Truncated = truncated
                }
        }

    /// `session/undo`: a preview without `expect`; with the tree a preview showed, the undo.
    let undo
        (host: Host)
        (session: string)
        (turn: int option)
        (expect: string option)
        : Eff<HostEnv, Result<UndoResult, ClientError>> =
        effResult {
            let! snapshots = snapshotsOf host session
            let! journal = journalOf host session |> Eff.map Ok

            let! preview =
                match expect with
                | None -> Undo.preview snapshots turn journal
                | Some tree -> Undo.apply snapshots turn tree journal
                |> EffResult.mapError (fun e ->
                    match e with
                    | UndoError.Nothing -> rejected "nothing" (string e)
                    | UndoError.Moved _ -> rejected "moved" (string e)
                    | UndoError.Snapshots inner -> snapshotError inner)

            let patch, truncated = bounded preview.Patch

            return
                {
                    Turn = turn
                    Tree = preview.Now.Tree
                    Revert = fileChanges preview.Revert
                    Kept = fileChanges preview.Kept
                    Patch = patch
                    Truncated = truncated
                    Applied = expect.IsSome
                }
        }
