namespace Lem.Host

open System
open Lem.Effects
open Lem.Ledger
open Lem.Ledger.Host

/// What `lem ledger` asks for: a person (the OS user, signed in through `local-os-user`, the host's
/// owner) lists and shows decisions, and settles, reopens or discards them on this host's ledger (spec
/// §12.2: only people settle).
[<RequireQualifiedAccess>]
type LedgerCommand =
    /// The open decisions; `all`: every decision, with its status.
    | List of all: bool
    /// A decision: its question, options, suggestions, findings and settlement.
    | Show of decision: string
    /// Settles an open decision with an answer as a person types it, read against the decision's
    /// response: an option's key, keys separated by commas, text, or yes or no.
    | Settle of decision: string * answer: string * note: string option
    | Reopen of decision: string * reason: string option
    | Discard of decision: string

    override this.ToString() =
        match this with
        | List true -> "list --all"
        | List false -> "list"
        | Show decision -> "show " + decision
        | Settle(decision, answer, _) -> "settle " + decision + " " + answer
        | Reopen(decision, _) -> "reopen " + decision
        | Discard decision -> "discard " + decision

[<RequireQualifiedAccess>]
module LedgerCommand =
    /// The command's lines in the usage, without the binary's name.
    let usage: string list =
        [
            "ledger list [--all]"
            "ledger show <decision>"
            "ledger settle <decision> <answer> [--note <text>]"
            "ledger reopen <decision> [--reason <text>]"
            "ledger discard <decision>"
        ]

    /// The arguments after `ledger`.
    let parse (args: string list) : Result<LedgerCommand, string> =
        let flag (name: string) (rest: string list) : Result<string option, string> =
            match rest with
            | [] -> Ok None
            | [ given; text ] when given = name && text.Trim() <> "" -> Ok(Some text)
            | other -> Error $"""unknown ledger arguments: {String.concat " " other}"""

        let plain (text: string) = not (text.StartsWith '-')

        match args with
        | []
        | [ "list" ] -> Ok(LedgerCommand.List false)
        | [ "list"; "--all" ] -> Ok(LedgerCommand.List true)
        | [ "show"; decision ] when plain decision -> Ok(LedgerCommand.Show decision)
        | "settle" :: decision :: answer :: rest when plain decision && answer.Trim() <> "" ->
            flag "--note" rest
            |> Result.map (fun note -> LedgerCommand.Settle(decision, answer, note))
        | "reopen" :: decision :: rest when plain decision ->
            flag "--reason" rest
            |> Result.map (fun reason -> LedgerCommand.Reopen(decision, reason))
        | [ "discard"; decision ] when plain decision -> Ok(LedgerCommand.Discard decision)
        | _ ->
            let given = String.concat " " args
            Error $"ledger takes list, show, settle, reopen or discard; got: {given}"

    /// An answer as a person types it, read against the decision's response: an option's key (one
    /// of), keys separated by commas (many of), text, or yes or no.
    let answer (record: DecisionRecord) (text: string) : Result<Answer, string> =
        let keys = record.Options |> List.map (fun o -> o.Key.Value)

        let known (key: string) =
            if List.contains key keys then
                Ok(Key key)
            else
                let offered = String.concat ", " keys
                Error $"{record.Id.Value} has no option {key} (its options: {offered})"

        match record.Opening.Response with
        | Response.OneOf -> known (text.Trim()) |> Result.map Answer.Choose
        | Response.ManyOf ->
            let chosen =
                text.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                |> List.ofArray

            match
                chosen
                |> List.tryPick (fun key ->
                    match known key with
                    | Ok _ -> None
                    | Error e -> Some e)
            with
            | _ when chosen.IsEmpty -> Error "choose one or more options, separated by commas"
            | Some e -> Error e
            | None -> Ok(Answer.ChooseMany(chosen |> List.map Key))
        | Response.Text -> Ok(Answer.Text text)
        | Response.YesNo ->
            match text.Trim().ToLowerInvariant() with
            | "yes"
            | "y" -> Ok(Answer.Confirm true)
            | "no"
            | "n" -> Ok(Answer.Confirm false)
            | other -> Error $"{record.Id.Value} asks yes or no, not {other}"

    /// What `lem ledger list` prints: one decision a line, in id order.
    let render (all: bool) (decisions: DecisionList) : string list =
        match decisions.Decisions with
        | [] when all -> [ "no decisions" ]
        | [] -> [ "no open decisions" ]
        | summaries -> summaries |> List.map string

    /// What `lem ledger show` prints.
    let show (record: DecisionRecord) : string list =
        let opening = record.Opening

        [
            string record
            $"  scope: {record.Scope} · key: {opening.Key.Value} · answer: {opening.Response} · opened by {opening.By}"
            if opening.Context.Trim() <> "" then
                "  context: " + opening.Context
            for o in record.Options do
                $"  option {o}"
            for c in record.Criteria do
                $"  criterion {c}"
            for s in record.Suggestions do
                $"  suggested {s}: {s.Rationale}"
            for f in record.Findings do
                $"  finding {f}"
            match record.Settlement with
            | Some settlement ->
                $"  settled: {settlement}"

                match settlement.Note with
                | Some note -> "  note: " + note
                | None -> ()
            | None -> ()
            match record.Why with
            | Some why -> "  why: " + why.Text
            | None -> ()
            match record.SupersededBy with
            | Some by -> "  superseded by " + by.Value
            | None -> ()
        ]

    let private message (e: LedgerError) : string list = [ e.Message ]

    let private recordOf
        (service: LedgerService<'R>)
        (decision: string)
        : Eff<'R, Result<DecisionRecord, string list>> =
        LedgerService.get service (DecisionId decision)
        |> Eff.map (fun result ->
            match result with
            | Ok { Decision = Some record } -> Ok record
            | Ok _ -> Error(message (LedgerError.UnknownDecision(DecisionId decision)))
            | Error e -> Error(message e))

    /// Runs a command as a person on a ledger: the lines to print.
    let run<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (command: LedgerCommand)
        : Eff<'R, Result<string list, string list>> =
        effResult {
            match command with
            | LedgerCommand.List all ->
                let statuses = if all then [] else [ DecisionStatus.Open ]

                return
                    render
                        all
                        (LedgerService.query
                            service
                            { LedgerQuery.all with
                                Statuses = statuses
                            })
            | LedgerCommand.Show decision ->
                let! record = recordOf service decision
                return show record
            | LedgerCommand.Settle(decision, typed, note) ->
                let! record = recordOf service decision
                let! chosen = answer record typed |> Result.mapError List.singleton

                let! _ =
                    LedgerService.settle service person record.Id chosen note 0
                    |> EffResult.mapError message

                return [ $"settled {record.Id.Value}: {chosen}" ]
            | LedgerCommand.Reopen(decision, reason) ->
                let! _ =
                    LedgerService.reopen service person (DecisionId decision) reason
                    |> EffResult.mapError message

                return [ $"reopened {decision}" ]
            | LedgerCommand.Discard decision ->
                let! _ =
                    LedgerService.discard service person (DecisionId decision)
                    |> EffResult.mapError message

                return [ $"discarded {decision}" ]
        }
