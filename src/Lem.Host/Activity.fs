namespace Lem.Host

open System
open Lem.Contracts
open Lem.Models
open Lem.Prompt
open Lem.Sessions

/// What a turn did, as short lines for a terminal (spec §19.2: activity lines): pure renders of the
/// context events a turn records and of how it ended. The TUI (T130) draws richer ones from the same
/// events.
[<RequireQualifiedAccess>]
module Activity =
    /// The first non-blank line of a text, at most `max` characters.
    let firstLine (max: int) (text: string) : string =
        let line =
            text.Split('\n')
            |> Array.map (fun l -> l.Trim())
            |> Array.tryFind (fun l -> l <> "")
            |> Option.defaultValue ""

        if line.Length > max then
            line.Substring(0, max - 1) + "…"
        else
            line

    let private argument (name: string) (arguments: string) : string option =
        match Json.parse arguments with
        | Ok json ->
            match Json.tryField name json with
            | Some(Json.String value) -> Some value
            | _ -> None
        | Error _ -> None

    /// A cell's `// intent:` line, or its first line.
    let intent (code: string) : string =
        let lines = code.Split('\n') |> Array.map (fun l -> l.Trim())

        match
            lines
            |> Array.tryFind (fun l -> l.StartsWith("// intent:", StringComparison.Ordinal))
        with
        | Some line -> line.Substring("// intent:".Length).Trim()
        | None -> firstLine 80 code

    /// One line per tool call of a reply (`◇` reads and runs, `◆` changes), and the reply's text.
    let ofReply (reply: ModelReply) : string list =
        reply.Parts
        |> List.choose (fun part ->
            match part with
            | Part.ToolCall call ->
                let detail (name: string) =
                    argument name call.Arguments |> Option.defaultValue "" |> firstLine 100

                match call.Name with
                | "cell" -> Some("◇ cell  " + intent (argument "code" call.Arguments |> Option.defaultValue ""))
                | "read" -> Some("◇ read  " + detail "path")
                | "edit" -> Some("◆ edit  " + detail "path")
                | "bash" -> Some("◇ bash  " + detail "command")
                | other -> Some("◇ " + other)
            | Part.Text text when not (String.IsNullOrWhiteSpace text.Text) -> Some("  " + firstLine 120 text.Text)
            | _ -> None)

    /// A kind of activity as a label: its first letter capitalized (`read` → `Read`).
    let kindLabel (kind: string) : string =
        if kind = "" then
            kind
        else
            kind.Substring(0, 1).ToUpperInvariant() + kind.Substring 1

    /// One activity line of an action (T205c), as in spec §19.2: `◆` for edits, `◇` otherwise, the kind
    /// as a label and its title.
    let activityLine (activity: ActivityLine) : string =
        let marker = if activity.Kind = "edit" then "◆" else "◇"

        "  "
        + marker
        + " "
        + (kindLabel activity.Kind).PadRight 8
        + " "
        + firstLine 160 activity.Title

    /// A new kernel, the approvals and jobs of an action, what it did (its activity lines), and a
    /// failed action's first line (after the note of a new kernel, which the receipt starts with:
    /// `Receipt.Restarted`).
    let ofReceipt (receipt: Receipt) : string list =
        let pieces =
            match receipt.Restarted, receipt.Pieces with
            | Some _, _ :: rest -> rest
            | _, pieces -> pieces

        let by (who: ApprovedBy) =
            receipt.Approvals
            |> List.filter (fun approval -> approval.By = who)
            |> List.map _.Resource

        let auto = by ApprovedBy.Auto
        let yolo = by ApprovedBy.Yolo


        [
            match receipt.Restarted with
            | Some restart -> $"  ↻ new kernel  {firstLine 160 restart.Reason}; names from earlier cells are gone"
            | None -> ()
            // What ran without asking anyone: commands written plainly in the workspace (auto approvals).
            if not auto.IsEmpty then
                "  ✓ auto-approved  " + firstLine 160 (String.concat ", " auto)
            // What ran on yolo approvals: whatever it reached.
            if not yolo.IsEmpty then
                "  ✓ yolo-approved  " + firstLine 160 (String.concat ", " yolo)
            // Background jobs it started (T143): they run on after it.
            for job in receipt.Jobs do
                "  ▸ job " + job.Id + " started  " + firstLine 160 job.Command
            // What it did, in words (T205c): its activity lines.
            for activity in receipt.Activity do
                activityLine activity
            if receipt.IsError then
                let text = Piece.join pieces
                "  ✗ " + firstLine 120 text
        ]

    /// An input a turn did not get from a person: a background job's end (T143), its notice's first
    /// line; a run's progress note (T304j), its first line; a watched run's end (T304k).
    let ofInput (input: Input) : string list =
        match input.Content with
        | InputContent.JobFinished(job, note) -> [ "▸ job " + job + " ended  " + firstLine 160 note ]
        | InputContent.RunNoted(run, text) -> [ "◇ run " + run + "  " + firstLine 160 text ]
        | InputContent.RunEnded(run, how, summary) ->
            [ ("▸ run " + run + " ended " + how + "  " + firstLine 160 summary).TrimEnd() ]
        | _ -> []

    /// A compaction: the summary that now stands for the conversation's oldest part.
    let ofCollapse (collapse: Collapse) : string list =
        let text = collapse.Summary |> List.map Piece.render |> String.concat "\n"

        [
            $"◇ compacted  the earlier conversation into a summary ({text.Length} characters)"
        ]

    /// The lines of a context event.
    let ofContext (event: ContextEvent) : string list =
        match event with
        | ContextEvent.Replied reply -> ofReply reply
        | ContextEvent.Returned receipt -> ofReceipt receipt
        | ContextEvent.Collapsed collapse -> ofCollapse collapse
        | _ -> []

    /// How a turn ended, for a person: the result card of spec §19.2 in plain lines.
    let ending (questions: string list) (ended: TurnEnd) : string list =
        match ended with
        | TurnEnd.Completed(TurnResult.Done(summary, evidence, verify)) ->
            [
                "✓ Done  " + summary
                for e in evidence do
                    "  Evidence  " + e.Summary
                match verify with
                | Some verify -> "  Verify    " + verify
                | None -> ()
            ]
        | TurnEnd.Completed(TurnResult.NeedInput _) ->
            [
                "? Needs input"
                for question in questions do
                    "  " + question
            ]
        | TurnEnd.Completed(TurnResult.Waiting(_, _, note)) -> [ "… Waiting  " + note ]
        | TurnEnd.Interrupted -> [ "✗ Interrupted" ]
        | TurnEnd.Failed reason -> [ "✗ Failed  " + reason ]
        | TurnEnd.Abandoned reason -> [ "✗ Abandoned  " + reason ]
