namespace Lem.CodeAct

open Lem.Envd
open Lem.Models
open Lem.Prompt

/// The files an action changed (T205a): what the workspace's snapshots before and after it differ in,
/// as its receipt keeps them (`Receipt.Changed`) and the model reads them (a line at the receipt's end).
[<RequireQualifiedAccess>]
module ChangedFiles =
    /// The most changed files the receipt's line names; the rest are counted.
    [<Literal>]
    let MaxNamed = 20

    let private kind (kind: ChangeKind) : ChangedKind =
        match kind with
        | ChangeKind.Added -> ChangedKind.Added
        | ChangeKind.Modified -> ChangedKind.Modified
        | ChangeKind.Deleted -> ChangedKind.Deleted

    /// What a snapshot diff changed, in path order, without the files content exclusions cover (they
    /// are neither named nor counted: egress.md); `None` when nothing is left.
    let summarize (exclusions: Exclusions) (changes: FileChange list) : Changed option =
        let files =
            changes
            |> List.filter (fun change -> not (Exclusions.excludes exclusions change.Path))
            |> List.distinctBy (fun change -> change.Path)
            |> List.sortWith (fun a b -> System.String.CompareOrdinal(a.Path, b.Path))
            |> List.map (fun change ->
                {
                    Path = change.Path
                    Kind = kind change.Kind
                })

        match files with
        | [] -> None
        | files ->
            Some
                {
                    Files = List.truncate Changed.MaxFiles files
                    Total = files.Length
                }

    /// The receipt's line: `Changed files: src/a.fs (modified), b.txt (added), and 3 more.`
    let line (changed: Changed) : string =
        let named =
            changed.Files
            |> List.truncate MaxNamed
            |> List.map (fun file -> $"{file.Path} ({file.Kind})")
            |> String.concat ", "

        let shown = min changed.Total (min MaxNamed changed.Files.Length)

        if changed.Total > shown then
            $"Changed files: {named}, and {changed.Total - shown} more."
        else
            $"Changed files: {named}."

    /// An action's receipt with the files it changed: kept, and its line after its pieces.
    let attach (changed: Changed option) (executed: Executed) : Executed =
        match changed with
        | None -> executed
        | Some changed ->
            { executed with
                Changed = Some changed
                Pieces = executed.Pieces @ [ Piece.Text(line changed) ]
            }
