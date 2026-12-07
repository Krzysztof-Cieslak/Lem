namespace Lem.CodeAct

open System
open Lem.Effects
open Lem.Kernel
open Lem.Prompt
open Lem.Sessions

/// A turn's time budget (T155, `codeact.budget.seconds`): where its time counts from, how long a cell
/// may run, and how durations read to the model. Pure: the time left comes from the turn's clock,
/// which a recording journals.
[<RequireQualifiedAccess>]
module TimeBudget =
    /// The least a cell (or `bash`) may run, also once the time is up: a cell the model wrote to finish
    /// the turn still runs.
    [<Literal>]
    let MinCellMs = 5000

    /// Where a turn's time counts from, from the session's own events alone: its `TurnStarted` time;
    /// for a turn that only job or run-end notices (T304k) started, right after a turn that ended waiting, the
    /// time of the turn it resumes (the work goes on, as `lem run` goes on through such turns). `None`
    /// when the log has no such turn.
    let since (session: string) (turn: int) (items: LogItem list) : Instant option =
        let stream = Session.stream session
        let notices = Collections.Generic.HashSet<int64>()
        let starts = Collections.Generic.Dictionary<int, int64>()
        // The turn that ended waiting on jobs, if the last turn did.
        let mutable waited = None

        for item in items do
            match item with
            | LogItem.Session(ref, event) when ref.Stream = stream ->
                match event with
                | Event.JobNotified input
                | Event.RunEndNotified input -> notices.Add input.Id |> ignore
                | Event.TurnStarted(started, inputs, _, at) ->
                    let resumed =
                        match waited with
                        | Some previous when not inputs.IsEmpty && inputs |> List.forall notices.Contains ->
                            match starts.TryGetValue previous with
                            | true, from -> Some from
                            | _ -> None
                        | _ -> None

                    starts[started] <- resumed |> Option.defaultValue at
                    waited <- None
                | Event.TurnEnded(ended, TurnEnd.Completed(TurnResult.Waiting _), _) -> waited <- Some ended
                | Event.TurnEnded _ -> waited <- None
                | _ -> ()
            | _ -> ()

        match starts.TryGetValue turn with
        | true, from -> Some(Instant.ofUnixMicroseconds from)
        | _ -> None

    /// How long a cell may run: its `timeoutMs`, or what is left of the turn's time when that is less,
    /// but at least `MinCellMs` (unless `timeoutMs` is less). Without a budget (`None`), `timeoutMs`.
    let cellTimeoutMs (timeoutMs: int) (left: TimeSpan option) : int =
        match left with
        | None -> timeoutMs
        | Some left ->
            let leftMs = Math.Ceiling left.TotalMilliseconds

            if leftMs >= float timeoutMs then
                timeoutMs
            else
                min timeoutMs (max MinCellMs (int (max 0.0 leftMs)))

    /// A command's timeout (`bash`'s `timeoutMs`, `None`: none) within what is left of the turn's time.
    let commandTimeoutMs (own: int option) (left: TimeSpan option) : int option =
        match left with
        | None -> own
        | Some _ -> Some(cellTimeoutMs (own |> Option.defaultValue Int32.MaxValue) left)

    /// Whether little is left: a tenth of the budget, but at least a minute and at most five.
    let isShort (budget: TimeSpan) (left: TimeSpan) : bool =
        let short =
            TimeSpan.FromTicks(budget.Ticks / 10L)
            |> max (TimeSpan.FromMinutes 1.0)
            |> min (TimeSpan.FromMinutes 5.0)

        left <= short

    /// A duration as the model reads it, rounded to the unit shown: `45 s`, `4 min 30 s`, `12 min`,
    /// `1 h 5 min`.
    let describe (span: TimeSpan) : string =
        let seconds = int64 (Math.Round(max 0.0 span.TotalSeconds))

        if seconds < 60L then
            $"{seconds} s"
        elif seconds < 600L then
            let minutes = seconds / 60L
            let rest = seconds % 60L

            if rest = 0L then
                $"{minutes} min"
            else
                $"{minutes} min {rest} s"
        else
            let minutes = (seconds + 30L) / 60L

            if minutes < 60L then
                $"{minutes} min"
            else
                let hours = minutes / 60L
                let rest = minutes % 60L
                if rest = 0L then $"{hours} h" else $"{hours} h {rest} min"

    /// What a cell's receipt adds when it was stopped at a timeout the turn's time cut short.
    let stopped (cellTimeoutMs: int) (timeoutMs: int) (outcome: CellOutcome) : Piece list =
        match outcome with
        | CellOutcome.TimedOut _ when timeoutMs < cellTimeoutMs ->
            [
                Piece.Text
                    $"[The cell's timeout was {describe (TimeSpan.FromMilliseconds(float timeoutMs))}, cut to fit the turn's time budget.]"
            ]
        | _ -> []
