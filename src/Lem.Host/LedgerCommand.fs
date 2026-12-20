namespace Lem.Host

open System
open Lem.Effects
open Lem.Ledger
open Lem.Ledger.Host

/// Which drafted why a settlement adopts (`lem ledger settle --adopt-draft[=<generation>]`).
[<RequireQualifiedAccess>]
type DraftChoice =
    | NoDraft
    /// The latest draft.
    | Latest
    | Generation of int

    override this.ToString() =
        match this with
        | NoDraft -> "no draft"
        | Latest -> "the latest draft"
        | Generation generation -> "draft " + string generation

/// What `lem ledger` asks for: a person (the OS user, signed in through `local-os-user`, the host's
/// owner) lists and shows decisions, and settles, reopens or discards them on this host's ledger (spec
/// §12.2: only people settle).
[<RequireQualifiedAccess>]
type LedgerCommand =
    /// The open decisions; `all`: every decision, with its status; `stale`: only stale ones (settled, with a
    /// code span lost), whatever their status filter.
    | List of all: bool * stale: bool
    /// A decision: its question, options, suggestions, findings and settlement.
    | Show of decision: string
    /// Settles an open decision with an answer as a person types it, read against the decision's
    /// response: an option's key, keys separated by commas, text, or yes or no.
    /// `adopt`: the drafted why the settlement adopts.
    | Settle of decision: string * answer: string * note: string option * adopt: DraftChoice
    /// Writes why (a person's why wins over every draft).
    | Why of decision: string * text: string
    | Reopen of decision: string * reason: string option
    | Discard of decision: string
    /// Writes the repository's portable id (`.lem/repo.json`, T302a) if it has none, for the person to
    /// commit: what the first promotion does otherwise. Needs no ledger.
    | Init

    override this.ToString() =
        match this with
        | List(all, stale) -> "list" + (if all then " --all" else "") + (if stale then " --stale" else "")
        | Show decision -> "show " + decision
        | Settle(decision, answer, _, _) -> "settle " + decision + " " + answer
        | Why(decision, _) -> "why " + decision
        | Reopen(decision, _) -> "reopen " + decision
        | Discard decision -> "discard " + decision
        | Init -> "init"

/// What `lem ledger` works through: a ledger in this process (`LedgerOps.local`), or a serving host's
/// over the client protocol (`LedgerOps.remote`). A record of functions, one argument each.
[<NoEquality; NoComparison>]
type LedgerOps<'R> =
    {
        List: ListParams -> Eff<'R, Result<DecisionList, LedgerError>>
        Get: DecisionId -> Eff<'R, Result<DecisionState, LedgerError>>
        Settle: SettleParams -> Eff<'R, Result<Appended, LedgerError>>
        SetWhy: SetWhyParams -> Eff<'R, Result<Appended, LedgerError>>
        Reopen: ReopenParams -> Eff<'R, Result<Appended, LedgerError>>
        Discard: DiscardParams -> Eff<'R, Result<Appended, LedgerError>>
        /// The decisions whose git store files (T302e) are not committed in the workspace the command runs
        /// in (`LedgerGitFiles.uncommitted`).
        Uncommitted: unit -> Eff<'R, Set<DecisionId>>
    }

    override _.ToString() = "LedgerOps"

[<RequireQualifiedAccess>]
module LedgerOps =
    /// A ledger in this process, as a person; `uncommitted` marks decisions with uncommitted files.
    let local<'R when 'R :> IClock and 'R :> ITrace and 'R :> IScopeWith<'R>>
        (service: LedgerService<'R>)
        (person: Person)
        (uncommitted: Eff<'R, Set<DecisionId>>)
        : LedgerOps<'R> =
        {
            Uncommitted = fun () -> uncommitted
            List =
                fun p ->
                    Eff.ret (
                        Ok(
                            LedgerService.query
                                service
                                { LedgerQuery.all with
                                    Scope = p.Scope
                                    Statuses = p.Statuses
                                    Stale = p.Stale
                                }
                        )
                    )
            Get = fun decision -> LedgerService.get service decision
            Settle = fun p -> LedgerService.settle service person p.Decision p.Answer p.Note p.DraftRevision
            SetWhy = fun p -> LedgerService.setWhy service person p.Decision p.Text
            Reopen = fun p -> LedgerService.reopen service person p.Decision p.Reason
            Discard = fun p -> LedgerService.discard service person p.Decision
        }

    let private outcome (result: Result<'T, Lem.Rpc.CallError<LedgerError>>) : Result<'T, LedgerError> =
        match result with
        | Ok value -> Ok value
        | Error(Lem.Rpc.CallError.Failed e) -> Error e
        | Error other -> Error(LedgerError.Unavailable(string other))

    /// A serving host's ledger, over a client connection (`ledger/*`); `uncommitted` marks decisions with
    /// uncommitted files.
    let remote<'R when 'R :> IScope> (peer: Lem.Rpc.Peer) (uncommitted: Eff<'R, Set<DecisionId>>) : LedgerOps<'R> =
        {
            Uncommitted = fun () -> uncommitted
            List = fun p -> Lem.Rpc.Rpc.call peer LedgerProtocol.list p |> Eff.map outcome
            Get =
                fun decision ->
                    Lem.Rpc.Rpc.call peer LedgerProtocol.get { Decision = decision }
                    |> Eff.map outcome
            Settle = fun p -> Lem.Rpc.Rpc.call peer LedgerProtocol.settle p |> Eff.map outcome
            SetWhy = fun p -> Lem.Rpc.Rpc.call peer LedgerProtocol.setWhy p |> Eff.map outcome
            Reopen = fun p -> Lem.Rpc.Rpc.call peer LedgerProtocol.reopen p |> Eff.map outcome
            Discard = fun p -> Lem.Rpc.Rpc.call peer LedgerProtocol.discard p |> Eff.map outcome
        }

[<RequireQualifiedAccess>]
module LedgerCommand =
    /// The command's lines in the usage, without the binary's name.
    let usage: string list =
        [
            "ledger list [--all] [--stale]"
            "ledger show <decision>"
            "ledger settle <decision> <answer> [--note <text>] [--adopt-draft[=<generation>]]"
            "ledger why <decision> <text>"
            "ledger reopen <decision> [--reason <text>]"
            "ledger discard <decision>"
            "ledger init"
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
        | [ "list" ] -> Ok(LedgerCommand.List(false, false))
        | [ "list"; "--all" ] -> Ok(LedgerCommand.List(true, false))
        | [ "list"; "--stale" ] -> Ok(LedgerCommand.List(false, true))
        | [ "list"; "--all"; "--stale" ]
        | [ "list"; "--stale"; "--all" ] -> Ok(LedgerCommand.List(true, true))
        | [ "show"; decision ] when plain decision -> Ok(LedgerCommand.Show decision)
        | "settle" :: decision :: answer :: rest when plain decision && answer.Trim() <> "" ->
            let rec flags (note: string option) (adopt: DraftChoice) (rest: string list) =
                match rest with
                | [] -> Ok(LedgerCommand.Settle(decision, answer, note, adopt))
                | "--note" :: text :: more when note.IsNone && text.Trim() <> "" -> flags (Some text) adopt more
                | "--adopt-draft" :: more when adopt = DraftChoice.NoDraft -> flags note DraftChoice.Latest more
                | given :: more when given.StartsWith "--adopt-draft=" && adopt = DraftChoice.NoDraft ->
                    match Int32.TryParse(given.Substring "--adopt-draft=".Length) with
                    | true, generation when generation >= 1 -> flags note (DraftChoice.Generation generation) more
                    | _ -> Error $"--adopt-draft takes a draft's generation, 1 or more; got: {given}"
                | other -> Error $"""unknown ledger arguments: {String.concat " " other}"""

            flags None DraftChoice.NoDraft rest
        | [ "why"; decision; text ] when plain decision && text.Trim() <> "" -> Ok(LedgerCommand.Why(decision, text))
        | "reopen" :: decision :: rest when plain decision ->
            flag "--reason" rest
            |> Result.map (fun reason -> LedgerCommand.Reopen(decision, reason))
        | [ "discard"; decision ] when plain decision -> Ok(LedgerCommand.Discard decision)
        | [ "init" ] -> Ok LedgerCommand.Init
        | _ ->
            let given = String.concat " " args
            Error $"ledger takes list, show, settle, why, reopen, discard or init; got: {given}"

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

    /// What `lem ledger list` prints: one decision a line, in id order, stale ones marked `[stale]`, those
    /// with git store files that are not committed `[uncommitted]` (T302e).
    let render (all: bool) (stale: bool) (uncommitted: Set<DecisionId>) (decisions: DecisionList) : string list =
        match decisions.Decisions with
        | [] when stale -> [ "no stale decisions" ]
        | [] when all -> [ "no decisions" ]
        | [] -> [ "no open decisions" ]
        | summaries ->
            summaries
            |> List.map (fun s ->
                string s
                + (if s.Stale then " [stale]" else "")
                + (if uncommitted.Contains s.Id then " [uncommitted]" else ""))

    /// What `lem ledger show` prints; `uncommitted`: the decision has git store files that are not committed.
    let show (uncommitted: bool) (record: DecisionRecord) : string list =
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
            for d in record.Drafts do
                $"  drafted why {d.Generation} by {d.By}: {d.Text}"
            match Decision.why record with
            | Some why when why.Source = WhySource.Person -> $"  why (person): {why.Text}"
            | Some why -> $"  why ({why.Source} {why.Generation}): {why.Text}"
            | None -> ()
            match record.SupersededBy with
            | Some by -> "  superseded by " + by.Value
            | None -> ()
            for a in record.Anchors do
                if List.contains a record.Lost then
                    $"  anchor {a} (lost)"
                else
                    $"  anchor {a}"
            if record.Stale then
                "  stale: what it is anchored to changed since it was settled"
            if uncommitted then
                "  uncommitted: its files in .lem/ledger are not committed"
        ]

    let private message (e: LedgerError) : string list = [ e.Message ]

    let private recordOf (ops: LedgerOps<'R>) (decision: string) : Eff<'R, Result<DecisionRecord, string list>> =
        ops.Get(DecisionId decision)
        |> Eff.map (fun result ->
            match result with
            | Ok { Decision = Some record } -> Ok record
            | Ok _ -> Error(message (LedgerError.UnknownDecision(DecisionId decision)))
            | Error e -> Error(message e))

    /// Runs a command as a person: the lines to print. A command line is not retried, so its commands
    /// carry no key (they are keyed by the decision's state: a second settle is refused).
    let run (ops: LedgerOps<'R>) (command: LedgerCommand) : Eff<'R, Result<string list, string list>> =
        effResult {
            match command with
            | LedgerCommand.List(all, stale) ->
                let statuses = if all || stale then [] else [ DecisionStatus.Open ]

                let! listed =
                    ops.List
                        {
                            Scope = None
                            Statuses = statuses
                            Stale = if stale then Some true else None
                        }
                    |> EffResult.mapError message

                let! uncommitted = ops.Uncommitted() |> Eff.map Ok
                return render all stale uncommitted listed
            | LedgerCommand.Show decision ->
                let! record = recordOf ops decision
                let! uncommitted = ops.Uncommitted() |> Eff.map Ok
                return show (uncommitted.Contains record.Id) record
            | LedgerCommand.Settle(decision, typed, note, adopt) ->
                let! record = recordOf ops decision
                let! chosen = answer record typed |> Result.mapError List.singleton

                let! revision =
                    match adopt with
                    | DraftChoice.NoDraft -> Ok 0
                    | DraftChoice.Latest when Decision.generation record = 0 ->
                        Error [ $"{record.Id.Value} has no drafted why to adopt" ]
                    | DraftChoice.Latest -> Ok(Decision.generation record)
                    | DraftChoice.Generation generation -> Ok generation

                let! _ =
                    ops.Settle
                        {
                            Decision = record.Id
                            Answer = chosen
                            Note = note
                            DraftRevision = revision
                            Key = None
                        }
                    |> EffResult.mapError message

                return
                    [
                        $"settled {record.Id.Value}: {chosen}"
                        if revision > 0 then
                            $"adopted drafted why {revision}"
                    ]
            | LedgerCommand.Why(decision, text) ->
                let! _ =
                    ops.SetWhy
                        {
                            Decision = DecisionId decision
                            Text = text
                            Key = None
                        }
                    |> EffResult.mapError message

                return [ $"why set for {decision}" ]
            | LedgerCommand.Reopen(decision, reason) ->
                let! _ =
                    ops.Reopen
                        {
                            Decision = DecisionId decision
                            Reason = reason
                            Key = None
                        }
                    |> EffResult.mapError message

                return [ $"reopened {decision}" ]
            | LedgerCommand.Discard decision ->
                let! _ =
                    ops.Discard
                        {
                            Decision = DecisionId decision
                            Key = None
                        }
                    |> EffResult.mapError message

                return [ $"discarded {decision}" ]
            | LedgerCommand.Init ->
                // `LedgerClient.run` writes the file itself: it needs no ledger.
                return! Error [ "ledger init writes .lem/repo.json, through no ledger" ]
        }
