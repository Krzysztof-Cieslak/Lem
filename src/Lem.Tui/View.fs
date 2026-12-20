namespace Lem.Tui

open System
open System.Globalization
open Lem.Contracts
open Lem.Sessions
open Lem.Grants

/// The TUI's screen as a pure function of its model (spec §19.2): a header, the environment's
/// warnings, the transcript (prompts, activity lines, result cards), what is asked of the person,
/// a status line and the prompt being typed.
[<RequireQualifiedAccess>]
module View =
    let private second = 1_000_000L

    let private spinnerFrames = [| "⠋"; "⠙"; "⠹"; "⠸"; "⠼"; "⠴"; "⠦"; "⠧"; "⠇"; "⠏" |]

    let spinner (now: int64) : string =
        spinnerFrames[int ((now / 100_000L) % int64 spinnerFrames.Length)]

    /// A duration for people: `0.4s`, `12s`, `3m05s`, `1h02m`.
    let duration (micros: int64) : string =
        let micros = max 0L micros
        let seconds = micros / second

        if micros < 10L * second then
            let tenths = micros / 100_000L
            $"{tenths / 10L}.{tenths % 10L}s"
        elif seconds < 60L then
            $"{seconds}s"
        elif seconds < 3600L then
            let s = seconds % 60L
            let pad = if s < 10L then "0" else ""
            $"{seconds / 60L}m{pad}{s}s"
        else
            let m = (seconds / 60L) % 60L
            let pad = if m < 10L then "0" else ""
            $"{seconds / 3600L}h{pad}{m}m"

    /// Tokens for people: `73,416`.
    let tokens (count: int) : string =
        count.ToString("N0", CultureInfo.InvariantCulture)

    /// Tokens in a few characters: `950`, `73.4K`, `1.2M`.
    let shortTokens (count: int) : string =
        if count < 1000 then
            string count
        elif count < 1_000_000 then
            (float count / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K"
        else
            (float count / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M"

    /// US dollars: `$2.11`.
    let dollars (amount: decimal) : string =
        "$" + amount.ToString("0.00", CultureInfo.InvariantCulture)

    /// How much of the context window the last call used, in whole percent.
    let percent (usage: SessionUsage) : int option =
        match usage.Tokens, usage.Window with
        | Some used, Some window when window > 0 -> Some(int (int64 used * 100L / int64 window))
        | _ -> None

    /// The session's title: the one it was given, else its first prompt's first line.
    let title (model: Model) : string option =
        match model.Session |> Option.bind _.Title with
        | Some title when not (String.IsNullOrWhiteSpace title) -> Some title
        | _ ->
            Timeline.prompts model.Timeline
            |> List.tryHead
            |> Option.map Text.firstLine
            |> Option.filter (fun line -> line <> "")

    /// The terminal is wide enough for the sidebar.
    let sidebarWidth = 34

    let hasSidebar (model: Model) = model.Width >= 120

    let private s (style: Style) (text: string) = Span.create style text
    let private p (text: string) = Span.plain text

    /// The theme the model draws with.
    let theme (model: Model) : Theme =
        Theme.choose model.Setup.Theme model.Setup.Terminal

    let private bold (t: Theme) = Style.withBold t.Text

    // ---- the header -----------------------------------------------------------------------------

    /// The last two segments of a path, for the header.
    let private shortPath (path: string) : string =
        let parts =
            path.Split([| '/'; '\\' |], StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray

        match List.rev parts with
        | last :: parent :: _ :: _ -> "…/" + parent + "/" + last
        | _ -> path

    let private state (model: Model) : Span list =
        let t = theme model
        let st = model.Timeline.State

        match model.Phase with
        | Phase.Starting _ -> [ s t.Warning "● starting" ]
        | Phase.Stopped _ -> [ s t.Error "● stopped" ]
        | Phase.Ready ->
            match st.Running with
            | Some turn -> [ s t.Success $"● turn {turn.Turn}" ]
            | None when st.Status = Status.Closed -> [ s t.Muted "● closed" ]
            | None when st.Held -> [ s t.Warning "● held" ]
            | None when not st.AwaitingRequests.IsEmpty -> [ s t.Warning "● needs input" ]
            | None -> [ s t.Muted "● idle" ]

    /// The bottom row: the product, the workspace and the session on the left (the product alone
    /// while selecting items); the session's state, its approval mode, whether the transcript is
    /// scrolled, and the keys that apply on the right (cut first).
    let footer (model: Model) (sidebar: bool) : Row =
        let t = theme model
        let width = model.Width

        let session =
            match model.Session with
            | Some session ->
                let id =
                    if session.Id.Length > 10 then
                        "…" + session.Id.Substring(session.Id.Length - 8)
                    else
                        session.Id

                [ s t.Muted (" · session " + id) ]
            | None -> []

        let branch =
            match model.Env |> Option.bind _.Branch with
            | Some branch -> ":" + branch
            | None -> ""

        let left =
            [
                s (Style.withBold t.Text) model.Setup.Product
                s
                    t.Muted
                    (" · "
                     + shortPath (
                         model.Session
                         |> Option.map _.Workspace
                         |> Option.defaultValue model.Setup.Workspace
                     )
                     + branch)
            ]
            @ session

        // While selecting items, the keys that do it matter more than where the session is.
        let left =
            if model.Selection.IsSome then
                [ s (Style.withBold t.Text) model.Setup.Product ]
            else
                left

        let tl = model.Timeline

        let hints =
            match App.cards model with
            | _ when model.Palette.IsSome -> [ "↑↓ select"; "Enter run"; "Esc close" ]
            | _ when model.Form.IsSome -> [ "Tab next"; "Enter start"; "Esc cancel" ]
            | _ when model.Undo.IsSome -> [ "y undo"; "any other key cancels" ]
            | _ when model.Selection.IsSome && (App.selectedChanges model).IsSome ->
                [ "↑↓ move"; "d diff"; "u undo"; "Esc done" ]
            | _ when model.Selection.IsSome ->
                match App.selected model with
                | Some item when Items.isOpen model.Folds item -> [ "↑↓ move"; "Enter collapse"; "Esc done" ]
                | _ -> [ "↑↓ move"; "Enter expand"; "Esc done" ]
            | Card.Ledger _ as card :: _ when App.typed card -> [ "Enter answer"; "Ctrl+X discard"; "Esc interrupt" ]
            | Card.Question _ :: _ -> [ "Enter answer"; "Esc interrupt" ]
            | _ :: _ -> [ "keys in [ ] answer"; "←→ Enter" ]
            | [] ->
                if tl.State.Running.IsSome then
                    [
                        "Enter steer"
                        "Tab queue"
                        "Esc interrupt"
                        "Shift+↑ select"
                        "Shift+Tab approvals"
                    ]
                else
                    [
                        "Enter send"
                        "Ctrl+P commands"
                        "Alt+Enter newline"
                        "Ctrl+O detail"
                        "Shift+↑ select"
                        "Shift+Tab approvals"
                        "Ctrl+C×2 exit"
                    ]

        // What the session used, unless the sidebar shows it.
        let used =
            let usage = Timeline.usage tl

            let parts =
                [
                    match usage.Tokens with
                    | Some count ->
                        match percent usage with
                        | Some p -> shortTokens count + " (" + string p + "%)"
                        | None -> shortTokens count
                    | None -> ()
                    match usage.Cost with
                    | Some cost -> dollars cost
                    | None -> ()
                ]

            if parts.IsEmpty || sidebar then
                []
            else
                [ s t.Muted (String.concat " · " parts + "  ") ]

        // How the session's commands are decided (`Shift+Tab` switches ask and auto, `/yolo` asks
        // nobody): auto approvals stand out, and yolo most.
        let approvals =
            match model.Approvals with
            | Some info ->
                // Without a sandbox, auto and yolo approvals run commands with the user's rights: say so.
                let unsandboxed = (info.Mode = "auto" || info.Mode = "yolo") && info.Sandbox.IsNone

                let style =
                    match info.Mode with
                    | "yolo" -> t.Error
                    | "auto" when unsandboxed -> t.Warning
                    | "auto" -> t.Accent
                    | "ask" -> t.Muted
                    | _ -> t.Warning

                let full =
                    [ s style ("approvals: " + info.Mode) ]
                    @ (if unsandboxed then [ s t.Warning " · unsandboxed" ] else [])
                    @ [ s t.Muted "  " ]

                // The mode alone where the words would not leave the product and the state room.
                if
                    Row.width full + Row.width (state model) + Text.width model.Setup.Product + 2
                    <= width
                then
                    full
                else
                    [ s style info.Mode; s t.Muted "  " ]
            | None -> []

        let state = used @ approvals @ state model

        // Scrolled up: new output does not move the view (an arrow alone where the words would not
        // leave the product and the state room).
        let scrolled =
            let full = [ s t.Warning "↑ scrolled · PgDn  " ]

            if model.Scroll <= 0 then
                []
            elif Row.width full + Row.width state + Text.width model.Setup.Product + 2 <= width then
                full
            else
                [ s t.Warning "↑ " ]

        // As many hints as fit beside the state and the left side.
        let room = width - Row.width state - Row.width scrolled - Row.width left - 2

        let shown =
            hints
            |> List.fold
                (fun (shown: string list) hint ->
                    let next = shown @ [ hint ]

                    if Text.width (String.concat " · " next) + 2 <= room then
                        next
                    else
                        shown)
                []

        // Without the sidebar, the workspace's active runs in a few words (T215c).
        let runs =
            if sidebar then
                []
            else
                match App.sidebarRuns model |> fst with
                | [] -> []
                | active ->
                    let waiting = active |> List.filter (fun r -> r.Waiting.IsSome) |> List.length

                    let count =
                        if active.Length = 1 then
                            "1 run"
                        else
                            $"{active.Length} runs"

                    let style = if waiting > 0 then t.Warning else t.Accent

                    [
                        s style ("● " + count + (if waiting > 0 then $" · {waiting} waiting" else "") + "  ")
                    ]

        // Without the sidebar, the decisions that need a person, once the decisions panel listed them (T303a).
        let decisions =
            match App.decisionCounts model with
            | Some(opened, conflicted) when not sidebar && opened + conflicted > 0 ->
                let count = opened + conflicted
                let noun = if count = 1 then "decision" else "decisions"
                [ s (if conflicted > 0 then t.Error else t.Warning) $"◆ {count} {noun}  " ]
            | _ -> []

        let right =
            scrolled
            @ runs
            @ decisions
            @ (if shown.IsEmpty then
                   []
               else
                   [ s t.Muted (String.concat " · " shown + "  ") ])
            @ state

        Row.spread width left right

    /// The environment's warnings (spec §18: running unsandboxed when the host asked for a sandbox is
    /// a persistent warning).
    let banner (model: Model) : Row list =
        let t = theme model
        let warn = t.Banner

        match model.Env with
        | Some env ->
            env.Warnings
            |> List.map (fun warning -> Row.fill model.Width warn [ s warn (" ! " + warning) ])
        | None -> []

    // ---- the transcript -------------------------------------------------------------------------

    let private indent (n: int) = p (String(' ', n))

    /// Rows on the theme's panel background, to the screen's edge (a theme that paints none leaves
    /// them as they are).
    let private raise (t: Theme) (width: int) (rows: Row list) : Row list =
        if t.Panel = Color.Default then
            rows |> List.map (Row.fit width)
        else
            rows
            |> List.map (fun row ->
                row
                |> List.map (fun span ->
                    if span.Style.Bg = Color.Default && not span.Style.Reverse then
                        { span with
                            Style = { span.Style with Bg = t.Panel }
                        }
                    else
                        span)
                |> Row.fill width { t.Text with Bg = t.Panel })

    /// A raised block (a prompt sent, the prompt being typed): a bar at its left and, where the theme
    /// paints panels, a row of padding above and below.
    let private panel (t: Theme) (width: int) (bar: Style) (rows: Row list) : Row list =
        let barred = rows |> List.map (fun row -> s bar "┃ " :: row)

        let padded =
            if t.Panel = Color.Default then
                barred
            else
                [ s bar "┃" ] :: barred @ [ [ s bar "┃" ] ]

        raise t width padded

    let private paragraph (width: int) (lead: Span list) (style: Style) (text: string) : Row list =
        Paragraph.wrap width lead style text

    /// Markdown drawn after `lead` on its first row, every other row indented as far.
    let private markdown (t: Theme) (width: int) (lead: Span list) (text: string) : Row list =
        let w = Row.width lead

        Markdown.render t (width - w) text
        |> List.mapi (fun i row -> (if i = 0 then lead else [ indent w ]) @ row)
        |> List.map (Row.fit width)

    /// The same with every colour muted (what is less important: drafts).
    let private muted (t: Theme) (rows: Row list) : Row list =
        rows
        |> List.map (
            List.map (fun span ->
                { span with
                    Style =
                        { span.Style with
                            Fg = t.Muted.Fg
                            Dim = t.Muted.Dim
                        }
                })
        )

    let private lines (width: int) (lead: int) (style: Style) (text: string) : Row list =
        Text.wrap (max 1 (width - lead)) text
        |> List.map (fun line -> Row.fit width [ indent lead; s style line ])

    let private input (t: Theme) (width: int) (input: Input) : Row list =
        match input.Content with
        | InputContent.Text text ->
            Text.wrap (max 1 (width - 3)) text
            |> List.map (fun line -> [ s t.Text line ])
            |> panel t width t.Bar
        | InputContent.Resolved(request, resolution) ->
            paragraph width [ s t.Muted "↩ " ] t.Muted $"{request} {resolution}"
        | InputContent.JobFinished(job, note) ->
            // A background job's end (T143): its notice's first line says how; the model reads its
            // last lines too.
            Row.fit
                width
                [
                    indent 2
                    s t.Accent "▸ "
                    s t.Muted (Text.truncate (max 1 (width - 4)) $"job {job} ended: {Text.firstLine note}")
                ]
            |> List.singleton
        | InputContent.RunNoted(run, text) ->
            // A run's progress note (T304j): its first line; the model reads all of it.
            Row.fit
                width
                [
                    indent 2
                    s t.Accent "◇ "
                    s t.Muted (Text.truncate (max 1 (width - 4)) $"run {run}: {Text.firstLine text}")
                ]
            |> List.singleton
        | InputContent.RunEnded(run, how, summary) ->
            // A watched run's end (T304k): how it ended and its summary's first line.
            let text =
                if summary.Trim() = "" then
                    $"run {run} ended: {how}"
                else
                    $"run {run} ended: {how}: {Text.firstLine summary}"

            Row.fit
                width
                [
                    indent 2
                    s t.Accent "▸ "
                    s t.Muted (Text.truncate (max 1 (width - 4)) text)
                ]
            |> List.singleton

    /// The most lines of what an action returned (and of a compaction's summary) the verbose detail
    /// shows; an item expanded on its own shows them all.
    let private verboseLines = 12

    /// How much of an item shows, and how many lines of what it returned: by the detail, or as the
    /// person chose (collapsed: as quiet shows it; expanded: as verbose, every line).
    let private levelOf (verbosity: Verbosity) (fold: Fold option) : Verbosity * int =
        match fold with
        | Some Fold.Collapsed -> Verbosity.Quiet, verboseLines
        | Some Fold.Expanded -> Verbosity.Verbose, Int32.MaxValue
        | None -> verbosity, verboseLines

    /// An item's rows shown as its first row alone (` …` says there is more).
    let private firstRow (t: Theme) (width: int) (rows: Row list) : Row list =
        match rows with
        | first :: _ :: _ -> [ Row.fit width (first @ [ s t.Muted " …" ]) ]
        | rows -> rows

    let private callRows
        (t: Theme)
        (width: int)
        (verbosity: Verbosity)
        (bound: int)
        (now: int64)
        (live: bool)
        (first: bool)
        (call: CallView)
        : Row list =
        let marker = if call.Changes then s t.Warning "◆" else s t.Accent "◇"

        // Whether it ran on a person's answer, yolo or auto approvals (what no grant allowed already).
        let approved =
            let by (f: Lem.Prompt.ApprovedBy -> bool) =
                call.Approvals |> List.exists (fun a -> f a.By)

            if by (fun b -> b.IsPerson) then [ s t.Warning "asked " ]
            elif by (fun b -> b.IsYolo) then [ s t.Warning "yolo " ]
            elif by (fun b -> b.IsAuto) then [ s t.Muted "auto " ]
            else []

        let status =
            approved
            @ match call.Ended with
              | Some ended when call.IsError -> [ s t.Error "✗ "; s t.Muted (duration (ended - call.Started)) ]
              | Some ended -> [ s t.Success "✓ "; s t.Muted (duration (ended - call.Started)) ]
              | None when live && first -> [ s t.Accent (spinner now + " "); s t.Muted (duration (now - call.Started)) ]
              | None when live -> [ s t.Muted "…" ]
              | None -> [ s t.Warning "not run" ]

        let left =
            [
                indent 2
                marker
                p " "
                s (bold t) (Text.pad 8 call.Label)
                p " "
                p (Text.firstLine call.Detail)
            ]

        let line = Row.spread width left status

        // A new kernel lost the names earlier cells declared: always said, in full when verbose.
        let restart =
            match call.Restarted with
            | Some restart ->
                let text = $"↻ new kernel: {restart.Reason}; names from earlier cells are gone"

                if verbosity = Verbosity.Verbose then
                    lines width 6 t.Warning text
                else
                    lines width 6 t.Warning (Text.truncate (max 1 (width - 6)) (Text.firstLine text))
            | None -> []

        // The background jobs it started (T143), one line each: they run on after it.
        let jobs =
            call.Jobs
            |> List.collect (fun job ->
                let what =
                    if job.Name = job.Command then
                        job.Command
                    else
                        $"{job.Name}: {job.Command}"

                lines
                    width
                    6
                    t.Muted
                    (Text.truncate (max 1 (width - 6)) (Text.firstLine $"▸ job {job.Id} started  {what}")))

        // What it did, in words (T205c): one row per activity line, at every detail.
        let activity =
            call.Activity
            |> List.map (fun activity ->
                let marker =
                    if activity.Kind = "edit" then
                        s t.Warning "◆"
                    else
                        s t.Accent "◇"

                let kind =
                    if activity.Kind = "" then
                        activity.Kind
                    else
                        activity.Kind.Substring(0, 1).ToUpperInvariant() + activity.Kind.Substring 1

                Row.fit
                    width
                    [
                        indent 4
                        marker
                        p " "
                        s (bold t) (Text.pad 8 kind)
                        p " "
                        p (Text.firstLine activity.Title)
                    ])

        let error =
            if call.IsError && verbosity <> Verbosity.Quiet then
                lines width 6 t.Error (Text.truncate (max 1 (width - 6)) (Text.firstLine call.Output))
            else
                []

        let detail =
            if verbosity = Verbosity.Verbose then
                [
                    match call.Code with
                    | Some code -> yield! lines width 6 t.Muted code
                    | None -> ()
                    // What ran without a grant in force, and who let it.
                    for approval in call.Approvals do
                        let who =
                            match approval.By with
                            | Lem.Prompt.ApprovedBy.Auto -> "auto approvals"
                            | Lem.Prompt.ApprovedBy.Person _ -> "a person"
                            | Lem.Prompt.ApprovedBy.Yolo -> "yolo approvals"

                        yield!
                            lines
                                width
                                6
                                t.Muted
                                (Text.truncate (max 1 (width - 6)) $"{approval.Action} `{approval.Resource}` by {who}")
                    if call.Output <> "" && not call.IsError then
                        yield! (Text.firstLines bound call.Output |> List.collect (lines width 6 t.Muted))
                    elif call.IsError then
                        yield!
                            (Text.firstLines bound call.Output
                             |> List.skip 1
                             |> List.collect (lines width 6 t.Muted))
                ]
            else
                []

        line :: restart @ activity @ jobs @ error @ detail

    /// The requests a turn ended needing that it did not ask in its items (their ids: nothing else is
    /// known of them).
    let private unasked (turn: TurnView) (ids: string list) : string list =
        ids
        |> List.filter (fun id ->
            turn.Items
            |> List.exists (fun item ->
                match item with
                | TurnItem.Asked request -> request.Request.Id = id
                | _ -> false)
            |> not)

    /// The result card of spec §19.2: how the turn ended, its evidence and how to verify it; `details`
    /// adds the evidence's details for tools, with their kind.
    let ending (t: Theme) (width: int) (turn: TurnView) (ended: TurnEnd) (details: bool) : Row list =
        match ended with
        | TurnEnd.Completed(TurnResult.Done(summary, evidence, verify)) ->
            [
                yield! markdown t width [ indent 2; s (Style.withBold t.Success) "✓ Done  " ] summary
                for e in evidence do
                    yield! markdown t width [ indent 4; s (bold t) "Evidence  " ] e.Summary

                    match e.Detail with
                    | Json.Null -> ()
                    | detail when details -> yield! lines width 14 t.Muted (e.Kind + ": " + Json.serialize detail)
                    | _ -> ()
                match verify with
                | Some verify -> yield! markdown t width [ indent 4; s (bold t) "Verify    " ] verify
                | None -> ()
            ]
        | TurnEnd.Completed(TurnResult.NeedInput ids) ->
            // The questions were shown where the turn asked them; only those it did not are here.
            [
                Row.fit width [ indent 2; s (Style.withBold t.Warning) "? Needs input" ]
                for question in unasked turn ids do
                    yield! markdown t width [ indent 4 ] question
            ]
        | TurnEnd.Completed(TurnResult.Waiting(jobs, runs, note)) ->
            [
                yield! paragraph width [ indent 2; s (Style.withBold t.Warning) "… Waiting  " ] Style.plain note
                if not (jobs.IsEmpty && runs.IsEmpty) then
                    yield Row.fit width [ indent 4; s t.Muted ("on " + String.concat ", " (jobs @ runs)) ]
            ]
        | TurnEnd.Interrupted -> [ Row.fit width [ indent 2; s (Style.withBold t.Warning) "⏹ Interrupted" ] ]
        | TurnEnd.Failed reason ->
            paragraph width [ indent 2; s (Style.withBold t.Error) "✗ Failed  " ] Style.plain reason
        | TurnEnd.Abandoned reason ->
            paragraph width [ indent 2; s (Style.withBold t.Error) "✗ Abandoned  " ] Style.plain reason

    /// The rows under a result card that say what its turn changed (spec §19.2, T205b): the `Changes`
    /// row with its keys, the patch once `d` showed it, and what undoing it would do while that is asked.
    let private changes (t: Theme) (width: int) (model: Model) (turn: int) : Row list =
        match model.Changes.TryFind turn with
        | Some c when not c.Files.IsEmpty ->
            let noun = if c.Files.Length = 1 then "file" else "files"

            let row =
                Row.spread
                    width
                    [
                        indent 4
                        s (bold t) "Changes   "
                        s t.Text $"{c.Files.Length} {noun} "
                        s t.Success $"+{c.Added}"
                        s t.Text " "
                        s t.Error $"−{c.Removed}"
                    ]
                    [ s t.Muted "[d]iff  [u]ndo" ]

            let patch =
                if model.Diffs.Contains turn then
                    [
                        for line in (Text.clean c.Patch).TrimEnd().Split('\n') do
                            let style =
                                if line.StartsWith "+++" || line.StartsWith "---" then
                                    bold t
                                elif line.StartsWith "+" then
                                    t.Success
                                elif line.StartsWith "-" then
                                    t.Error
                                elif line.StartsWith "@@" then
                                    t.Accent
                                else
                                    t.Muted

                            yield! lines width 6 style (if line = "" then " " else line)
                        if c.Truncated then
                            yield Row.fit width [ indent 6; s t.Muted "… the patch is longer than the host sends" ]
                    ]
                else
                    []

            let undo =
                match model.Undo with
                | Some u when u.Turn = turn ->
                    let noun = if u.Revert.Length = 1 then "file" else "files"

                    [
                        Row.fit
                            width
                            [
                                indent 4
                                s (Style.withBold t.Warning) $"Undo      puts back {u.Revert.Length} {noun}"
                            ]
                        for f in u.Revert do
                            Row.fit width [ indent 6; s t.Muted (f.Kind + " "); s t.Text f.Path ]
                        if not u.Kept.IsEmpty then
                            Row.fit width [ indent 4; s t.Muted "keeps (changed since)" ]

                            for f in u.Kept do
                                Row.fit width [ indent 6; s t.Muted (f.Kind + " " + f.Path) ]
                        Row.fit width [ indent 4; s t.Warning "[y] undo · any other key cancels" ]
                    ]
                | _ -> []

            row :: patch @ undo
        | _ -> []

    /// Rows of the transcript, and the item they show if they show one.
    type private Piece =
        {
            Item: ItemId option
            Rows: Row list
        }

        override this.ToString() =
            match this.Item with
            | Some id -> $"{id} ({this.Rows.Length} rows)"
            | None -> $"{this.Rows.Length} rows"

    /// The rows of the item selected: a marker at the left of its first row and a bar at the left of
    /// the others, in the place of their indent's first column.
    let private mark (t: Theme) (rows: Row list) : Row list =
        let at (marker: Span) (row: Row) : Row =
            match row with
            | first :: rest when first.Text.StartsWith ' ' ->
                marker
                :: { first with
                       Text = first.Text.Substring 1
                   }
                :: rest
            | row -> marker :: row

        rows
        |> List.mapi (fun i row ->
            at
                (if i = 0 then
                     s (Style.withBold t.Accent) "›"
                 else
                     s t.Accent "│")
                row)

    let private turnPieces (model: Model) (turn: TurnView) : Piece list =
        let t = theme model
        let width = model.Width
        let verbosity = model.Verbosity
        let fold (id: ItemId) = Map.tryFind id model.Folds
        let plain (rows: Row list) = { Item = None; Rows = rows }

        let item (id: ItemId) (rows: Row list) =
            {
                Item = Some id
                Rows = if model.Selection = Some id then mark t rows else rows
            }

        let live =
            turn.Ended.IsNone
            && (model.Timeline.State.Running |> Option.exists (fun r -> r.Turn = turn.Turn))

        let firstOpen =
            turn.Items
            |> List.tryPick (fun item ->
                match item with
                | TurnItem.Call call when call.Ended.IsNone -> Some call.Id
                | _ -> None)

        // The cells whose code does not show (an item expanded on its own shows its code).
        let cells =
            turn.Items
            |> List.choose (fun item ->
                match item with
                | TurnItem.Call call when
                    fst (levelOf verbosity (fold (ItemId.Call(turn.Turn, call.Id))))
                    <> Verbosity.Verbose
                    ->
                    call.Code
                | _ -> None)

        let echoes = Timeline.echoes turn.Items

        // What the model wrote: hidden when quiet (a draft unless verbose), unless the person chose
        // how to show it; collapsed, its first row.
        let reply (id: ItemId) (shown: bool) (rows: unit -> Row list) : Piece list =
            match fold id with
            | None when not shown -> []
            | Some Fold.Collapsed -> [ item id (firstRow t width (rows ())) ]
            | _ -> [ item id (rows ()) ]

        [
            for i in turn.Inputs do
                yield plain (input t width i)

            // A painted panel has its own padding.
            if not turn.Inputs.IsEmpty && t.Panel = Color.Default then
                yield plain [ Row.empty ]

            for id, entry in List.zip (Items.ids turn) turn.Items do
                match id, entry with
                | Some id, TurnItem.Said text ->
                    yield! reply id (verbosity <> Verbosity.Quiet) (fun () -> markdown t width [ indent 2 ] text)
                | Some id, TurnItem.Superseded text ->
                    yield!
                        reply id (verbosity = Verbosity.Verbose) (fun () ->
                            muted t (markdown t width [ indent 2 ] text))
                | Some id, TurnItem.Call call ->
                    let level, bound = levelOf verbosity (fold id)
                    yield item id (callRows t width level bound model.Now live (Some call.Id = firstOpen) call)
                | Some id, TurnItem.Compacted summary ->
                    let level, bound = levelOf verbosity (fold id)

                    yield
                        item
                            id
                            [
                                Row.fit
                                    width
                                    [
                                        indent 2
                                        s t.Accent "◇"
                                        p " "
                                        s (bold t) (Text.pad 8 "Compact")
                                        p " "
                                        p "the earlier conversation is summarized"
                                    ]

                                if level = Verbosity.Verbose then
                                    yield! (Text.firstLines bound summary |> List.collect (lines width 6 t.Muted))
                            ]
                | _, TurnItem.Pinned what ->
                    yield
                        plain
                            [
                                Row.fit
                                    width
                                    [
                                        indent 2
                                        s t.Accent "◇"
                                        p " "
                                        s (bold t) (Text.pad 8 "Pin")
                                        p " "
                                        p what
                                    ]
                            ]
                | _, TurnItem.Unpinned name ->
                    yield
                        plain
                            [
                                Row.fit
                                    width
                                    [
                                        indent 2
                                        s t.Muted "◇"
                                        p " "
                                        s (bold t) (Text.pad 8 "Unpin")
                                        p " "
                                        p name
                                    ]
                            ]
                | _, TurnItem.Steered inputs ->
                    for i in inputs do
                        match i.Content with
                        | InputContent.Text text ->
                            yield plain (paragraph width [ indent 2; s t.Accent "↳ " ] t.Accent text)
                        | _ -> yield plain (input t width i)
                | _, TurnItem.Asked request ->
                    // The agent's question is often the reply just shown: it is not shown again.
                    if not (verbosity <> Verbosity.Quiet && Set.contains request.Request.Id echoes) then
                        yield plain (markdown t width [ indent 2; s t.Warning "? " ] (Timeline.asks request))
                | _, TurnItem.Settled resolved ->
                    let text =
                        match resolved.Resolution with
                        | Lem.Sessions.Resolution.Answered response ->
                            match response with
                            | Json.String text -> "answered: " + Text.firstLine text
                            | other -> "answered: " + Json.serialize other
                        | Lem.Sessions.Resolution.Cancelled reason -> "withdrawn: " + reason
                        | Lem.Sessions.Resolution.Expired _ -> "expired"

                    yield plain [ Row.fit width [ indent 4; s t.Muted ("· " + text) ] ]
                | _, TurnItem.Interrupted by ->
                    yield plain [ Row.fit width [ indent 2; s t.Warning ("⏹ interrupted by " + by) ] ]
                // Every other item has an id (`Items.ids`).
                | None, _ -> ()

            if not cells.IsEmpty && verbosity <> Verbosity.Verbose then
                let count = cells |> List.sumBy (fun code -> (Text.clean code).Split('\n').Length)
                let noun = if cells.Length = 1 then "cell" else "cells"
                let label = [ indent 2; s t.Muted $"▸ {cells.Length} {noun} ({count} lines)" ]
                // Both ways to see the code, where they fit.
                let both = [ s t.Muted "[Ctrl+O expand · Shift+↑ select]" ]

                let hint =
                    if Row.width label + 1 + Row.width both <= width then
                        both
                    else
                        [ s t.Muted "[Ctrl+O expand]" ]

                yield plain [ Row.spread width label hint ]

            match model.Streaming with
            | Some writing when live && writing.Turn = turn.Turn && writing.Text.Trim() <> "" ->
                let rows = lines width 2 t.Muted (writing.Text.Trim())

                let rows =
                    if rows.Length > 8 then
                        List.skip (rows.Length - 8) rows
                    else
                        rows

                yield plain rows
            | _ -> ()

            match turn.Ended with
            | Some(ended, at) ->
                let id = ItemId.Ending turn.Turn
                yield plain [ Row.empty ]

                let rows =
                    match fold id with
                    | Some Fold.Collapsed -> firstRow t width (ending t width turn ended false)
                    | Some Fold.Expanded -> ending t width turn ended true
                    | None -> ending t width turn ended (verbosity = Verbosity.Verbose)

                let rows =
                    match fold id with
                    | Some Fold.Collapsed -> rows
                    | _ -> rows @ changes t width model turn.Turn

                yield item id rows
                // Who answered, how long the turn took and how fast the model wrote.
                let modelName =
                    match turn.Calls with
                    | (used, _) :: _ -> Some(string used.Model)
                    | [] -> model.Setup.Model

                let speed =
                    let output = turn.Calls |> List.sumBy (fun (used, _) -> used.Tokens.Output)
                    let micros = turn.Calls |> List.sumBy snd

                    if output > 0 && micros > 0L then
                        let perSecond = float output * 1_000_000.0 / float micros
                        [ perSecond.ToString("0.0", CultureInfo.InvariantCulture) + " tok/s" ]
                    else
                        []

                let who =
                    [ model.Setup.Product ]
                    @ (modelName |> Option.toList)
                    @ [ duration (at - turn.Started) ]
                    @ speed

                yield
                    plain
                        [
                            Row.fit width [ indent 2; s t.Accent "▣ "; s t.Muted (String.concat " · " who) ]
                        ]
            | None -> ()

            yield plain [ Row.empty ]
        ]

    /// The transcript in pieces: the rows each item shows, and those between them.
    let private pieces (model: Model) : Piece list =
        let t = theme model
        let width = model.Width

        let notes =
            [
                if not model.Setup.Trusted then
                    yield!
                        paragraph
                            width
                            [ s t.Warning "! " ]
                            t.Muted
                            $"This project is not trusted: its config is not read. Run `{model.Setup.Binary} trust` here and start again to use it."
                for warning in model.Setup.Warnings do
                    yield! paragraph width [ s t.Warning "! " ] t.Muted warning
                match model.Phase with
                | Phase.Stopped reason -> yield! paragraph width [ s t.Error "✗ " ] Style.plain reason
                | _ -> ()
            ]

        let body =
            Timeline.blocks model.Timeline
            |> List.collect (fun block ->
                match block with
                | Block.Earlier seq ->
                    [
                        {
                            Item = None
                            Rows =
                                [
                                    Row.fit width [ s t.Muted $"⋯ earlier events (to #{seq}) are not shown" ]
                                    Row.empty
                                ]
                        }
                    ]
                | Block.Note text ->
                    [
                        {
                            Item = None
                            Rows = paragraph width [ s t.Muted "· " ] t.Muted text
                        }
                    ]
                | Block.Turn turn -> turnPieces model turn)

        if notes.IsEmpty then
            body
        else
            {
                Item = None
                Rows = notes @ [ Row.empty ]
            }
            :: body

    /// The transcript's rows.
    let transcript (model: Model) : Row list = pieces model |> List.collect _.Rows

    // ---- what is asked --------------------------------------------------------------------------

    /// The most pieces of a permission's evidence shown.
    let private maxEvidence = 6

    /// The most lines of a decision's context a card shows.
    let private maxContextLines = 6

    /// The most lines of an option's body a card shows.
    let private maxBodyLines = 4

    /// The row that says what a persistent answer to a permission grants, after `lead`: the keys of its persistent
    /// scopes, the pattern (the resource asked for, or the suggestion `Tab` picked) and where `Tab` is.
    let private broaderRow (model: Model) (lead: Span list) (request: GrantRequest) : Row =
        let t = theme model
        let index = App.broaderOf model request

        let keys =
            App.choices model (Card.Grant request)
            |> List.choose (fun (key, _, choice) ->
                match choice with
                | CardAnswer.Allow ScopeChoice.Once -> None
                | CardAnswer.Allow _ -> Some key
                | _ -> None)
            |> String.concat "/"

        let pattern =
            App.grantPattern model request
            |> Option.defaultValue (Text.firstLine request.Resource)

        Row.fit
            model.Width
            (lead
             @ [
                 s t.Muted (keys + " grant ")
                 s (if index > 0 then t.Accent else t.Text) pattern
                 s
                     t.Muted
                     (if index > 0 then
                          $"  · tab {index}/{request.Suggestions.Length}"
                      else
                          "  · tab broader")
             ])

    let private cardRows (model: Model) (card: Card) (total: int) : Row list =
        let t = theme model
        let width = model.Width
        let bar (color: Style) = s color "┃ "

        let of' = if total > 1 then s t.Muted $"  (1 of {total})" else p ""

        // The options, as many on a row as fit.
        let options (color: Style) : Row list =
            let choices = App.choices model card
            let selected = min model.Selected (max 0 (choices.Length - 1))

            let chunks =
                (choices
                 |> List.mapi (fun i (key, label, _) ->
                     let style = if i = selected then t.Selected else t.Text
                     s style $"[{key}] {label}"))
                @ (if model.Answering.Contains card.Id then
                       [ s t.Muted "sending…" ]
                   else
                       [])

            let rows = ResizeArray<Row>()
            let mutable current: Row = [ bar color ]

            for chunk in chunks do
                let used = Row.width current
                let gap = if current.Length > 1 then 2 else 0

                if current.Length > 1 && used + gap + Text.width chunk.Text > width then
                    rows.Add current
                    current <- [ bar color; chunk ]
                else
                    current <- current @ (if gap > 0 then [ p "  " ] else []) @ [ chunk ]

            rows.Add current
            rows |> Seq.map (Row.fit width) |> List.ofSeq

        let text (color: Style) (style: Style) (value: string) =
            Text.wrap (max 1 (width - 2)) value
            |> List.map (fun line -> Row.fit width [ bar color; s style line ])

        match card with
        | Card.Grant request ->
            let c = t.Permission

            [
                Row.fit width [ bar c; s (Style.withBold c) "Permission"; of' ]
                yield! text c (bold t) request.Summary
                Row.fit
                    width
                    [
                        bar c
                        s t.Muted (request.Action.Value + "  ")
                        p (Text.firstLine request.Resource)
                    ]
                // What a persistent answer grants, when the request suggests broader patterns (`Tab`).
                if App.broadens request then
                    broaderRow model [ bar c ] request
                // As much evidence as `lem run` shows at the terminal (`GrantPrompts`).
                for evidence in List.truncate maxEvidence request.Evidence do
                    Row.fit width [ bar c; s t.Muted (evidence.Label + ": "); p (Text.firstLine evidence.Text) ]
                if request.Evidence.Length > maxEvidence then
                    Row.fit width [ bar c; s t.Muted $"(and {request.Evidence.Length - maxEvidence} more)" ]
                yield! options c
            ]
        | Card.Decision(_, question, action, output, choices) ->
            let c = t.Warning

            [
                Row.fit width [ bar c; s (Style.withBold c) "Decision"; of' ]
                yield! text c (bold t) question
                for line in Text.firstLines 6 action do
                    Row.fit width [ bar c; s t.Muted ("  " + line) ]
                if output.Trim() <> "" then
                    Row.fit width [ bar c; s t.Muted "It printed:" ]
                    let printed = (Text.clean output).TrimEnd().Split('\n')

                    for line in printed |> Array.skip (max 0 (printed.Length - 4)) do
                        Row.fit width [ bar c; s t.Muted ("  " + line) ]
                yield! options c
                let selected = min model.Selected (max 0 (choices.Length - 1))

                match List.tryItem selected choices with
                | Some(_, _, detail) when detail <> "" -> yield! text c t.Muted detail
                | _ -> ()
            ]
        | Card.Confirm(_, message) ->
            let c = t.Warning

            [
                Row.fit width [ bar c; s (Style.withBold c) "Confirm"; of' ]
                yield! text c (bold t) message
                yield! options c
            ]
        | Card.Choice(_, question, _) ->
            let c = t.Warning

            [
                Row.fit width [ bar c; s (Style.withBold c) "Choose"; of' ]
                yield! text c (bold t) question
                yield! options c
            ]
        | Card.Question(request, question) ->
            let c = t.Accent

            [
                Row.fit width [ bar c; s (Style.withBold c) "Question"; of' ]
                // The transcript shows the question where the agent asked it: not again here.
                if not (Timeline.shows request.Request.Id model.Timeline) then
                    yield! text c (bold t) question
                Row.fit width [ bar c; s t.Muted "Type the answer below; Enter sends it." ]
            ]
        | Card.Ledger(request, ask) ->
            let c = t.Accent
            let question = Timeline.asks request

            [
                Row.fit width [ bar c; s (Style.withBold c) "Decision"; of' ]
                // The transcript shows the agent's question where it asked: not again here.
                if ask.Reason.IsNone || not (Timeline.shows request.Request.Id model.Timeline) then
                    yield! text c (bold t) question
                // What the person deciding should know (a cell's decision: an agent's question has its text
                // as the question), its first lines.
                match ask.Context with
                | Some context when ask.Reason.IsNone && context.Trim() <> "" ->
                    for line in Text.firstLines maxContextLines (Text.clean context) do
                        yield! text c t.Muted line
                | _ -> ()
                // Its latest drafted why (an agent's guess until a person adopts it), its first lines.
                match App.draftOf model request with
                | Some draft ->
                    let adopted = if App.adopting model request then " (adopted)" else ""
                    Row.fit width [ bar c; s (Style.withBold c) $"Drafted why {draft.Generation}{adopted}" ]

                    for line in Text.firstLines maxContextLines (Text.clean draft.Text) do
                        yield! text c t.Muted ("  " + line)
                | None -> ()
                if App.typed card then
                    Row.fit
                        width
                        [
                            bar c
                            s
                                t.Muted
                                (if App.discarding model card.Id then
                                     "Ctrl+X again discards the decision; any other key keeps it."
                                 elif (App.draftOf model request).IsSome then
                                     "Type the answer below; Enter sends it, Alt+A adopts the drafted why, Ctrl+X discards it."
                                 else
                                     "Type the answer below; Enter sends it, Ctrl+X discards it.")
                        ]
                else
                    yield! options c
                    // The selected option's body, its first lines.
                    let selected = min model.Selected (max 0 ((App.choices model card).Length - 1))

                    match List.tryItem selected ask.Options with
                    | Some { Body = Some body } when body.Trim() <> "" ->
                        for line in Text.firstLines maxBodyLines (Text.clean body) do
                            yield! text c t.Muted ("  " + line)
                    | _ -> ()
            ]

    let asked (model: Model) : Row list =
        let t = theme model

        // The grants view lists the permissions and answers them itself: their cards, whose keys mean other things
        // there, wait until it closes.
        let cards =
            App.cards model
            |> List.filter (fun card ->
                match card with
                | Card.Grant _ -> model.GrantsPanel.IsNone
                | _ -> true)

        match cards with
        | card :: _ as all -> cardRows model card all.Length |> raise t model.Width
        | [] ->
            App.others model
            |> List.map (fun request ->
                Row.fit
                    model.Width
                    [
                        s t.Muted "┃ "
                        s t.Muted ("waiting for another client: " + request.Request.Title)
                    ])

    /// The most items the palette and the `/` suggestions show.
    let private maxItems = 8

    /// The command palette (or a picker it opened): its title, the query, and the items it shows.
    let palette (model: Model) : Row list =
        let t = theme model
        let width = model.Width

        match model.Palette with
        | None -> []
        | Some palette ->
            let shown = Palette.shown palette
            let selected = min palette.Selected (max 0 (shown.Length - 1))
            // Keep the selected item in view.
            let first = max 0 (selected - maxItems + 1)

            let labelWidth =
                shown
                |> List.map (fun item -> Text.width item.Label)
                |> List.fold max 8
                |> min 36

            let items =
                shown
                |> List.skip (min first shown.Length)
                |> List.truncate maxItems
                |> List.mapi (fun i item ->
                    let style = if first + i = selected then t.Selected else t.Text

                    Row.fit
                        (width - 2)
                        [
                            s style (" " + Text.pad labelWidth item.Label + "  ")
                            s (if first + i = selected then t.Selected else t.Muted) item.Detail
                        ])

            let body =
                if palette.Loading then [ [ s t.Muted " loading…" ] ]
                elif items.IsEmpty then [ [ s t.Muted " nothing matches" ] ]
                else items

            [
                Row.spread (width - 2) [ s (Style.withBold t.Text) palette.Title ] [ s t.Muted "esc  " ]
                [ s (Style.withBold t.Accent) "› "; s t.Text palette.Query ]
                yield! body
            ]
            |> panel t width t.Accent

    /// The form for a workflow's inputs (T305c): one row per field (its name, its type, what is written,
    /// and what is wrong with it), the selected field's description, the keys.
    let workflowForm (model: Model) : Row list =
        let t = theme model
        let width = model.Width

        match model.Form with
        | None -> []
        | Some form ->
            let nameWidth =
                form.Fields
                |> List.map (fun f -> Text.width f.Input.Name)
                |> List.fold max 4
                |> min 24

            let fields =
                form.Fields
                |> List.indexed
                |> List.collect (fun (i, field) ->
                    let chosen = i = form.Selected
                    let style = if chosen then t.Selected else t.Text
                    let text = field.Editor.Text

                    let value =
                        if chosen && field.Input.Type <> "boolean" then
                            let cursor = min text.Length field.Editor.Cursor

                            [
                                s t.Text (text.Substring(0, cursor))
                                s t.Accent "▏"
                                s t.Text (text.Substring cursor)
                            ]
                        elif text = "" && not field.Input.Required then
                            [ s t.Muted "(its default)" ]
                        else
                            [ s t.Text text ]

                    let problem =
                        match WorkflowForm.value field with
                        | Ok _ -> []
                        | Error "required" -> [ s t.Warning "required " ]
                        | Error problem -> [ s t.Error ("✗ " + problem + " ") ]

                    let head =
                        [
                            s style ((if chosen then "› " else "  ") + Text.pad nameWidth field.Input.Name)
                            s t.Muted ("  " + Text.pad 8 (WorkflowForm.kind field.Input) + " ")
                        ]

                    // The selected field's value under its name where it does not fit beside it, so what
                    // is typed and the cursor stay in sight.
                    let rows =
                        if chosen && Row.width (head @ value) > width - 2 then
                            [ head; indent 4 :: value ]
                        else
                            [ head @ value ]

                    let last = List.last rows

                    // The problem beside the field's last row where both fit, else under it.
                    if Row.width last + 1 + Row.width problem <= width - 2 then
                        List.take (rows.Length - 1) rows @ [ Row.spread (width - 2) last problem ]
                    elif problem.IsEmpty then
                        rows
                    else
                        rows @ [ indent 4 :: problem ])

            let about =
                match List.tryItem form.Selected form.Fields with
                | Some field when field.Input.Description <> "" -> [ [ s t.Muted ("  " + field.Input.Description) ] ]
                | _ -> []

            let keys =
                match List.tryItem form.Selected form.Fields with
                | Some field when field.Input.Type = "boolean" -> "tab next · space switches · enter start · esc cancel"
                | _ -> "tab next · enter start · esc cancel"

            [
                Row.spread
                    (width - 2)
                    [ s (Style.withBold t.Text) ("Workflow " + form.Workflow.Name) ]
                    [ s t.Muted "esc  " ]
                if form.Workflow.Description <> "" then
                    [ s t.Muted form.Workflow.Description ]
                Row.empty
                yield! fields
                yield! about
                Row.empty
                [ s t.Muted keys ]
            ]
            |> List.map (Row.fit (width - 2))
            |> panel t width t.Accent

    /// What takes the place of what is asked while it is open: the palette, or a workflow's form.
    let private overlay (model: Model) : Row list =
        match palette model with
        | [] -> workflowForm model
        | rows -> rows

    /// What a `/` prompt or an `@` being typed may name, and mentions of agents the session does not have.
    let suggestions (model: Model) : Row list =
        let t = theme model

        let agents =
            App.mentioning model
            |> List.truncate 6
            |> List.mapi (fun i agent ->
                let style = if i = 0 then t.Selected else t.Text

                Row.fit
                    model.Width
                    [
                        indent 2
                        s style (" " + Text.pad 14 ("@" + agent.Name) + " ")
                        s t.Muted ($"  {agent.Input} -> {agent.Output}  " + agent.Description)
                    ])

        let unknown =
            App.unknownMentions model
            |> List.map (fun name ->
                Row.fit model.Width [ indent 2; s t.Warning ($"@{name}: this session has no such agent") ])

        match model.Palette with
        | Some _ -> []
        | None when not agents.IsEmpty || not unknown.IsEmpty -> agents @ unknown
        | None ->
            App.slashes model
            |> List.truncate 6
            |> List.mapi (fun i command ->
                let style = if i = 0 then t.Selected else t.Text

                Row.fit
                    model.Width
                    [
                        indent 2
                        s style (" " + Text.pad 10 ("/" + command.Name) + " ")
                        s t.Muted ("  " + command.Title)
                        match command.Argument with
                        | Some argument -> s t.Muted ("  " + argument)
                        | None -> ()
                    ])

    /// Prompts sent but not delivered yet: steered ones wait for the next step, queued ones for the
    /// turn after.
    let pending (model: Model) : Row list =
        let t = theme model
        let st = model.Timeline.State

        let text (input: Input) =
            match input.Content with
            | InputContent.Text text -> Some(Text.firstLine text)
            | _ -> None

        [
            for i in st.Inbox do
                match text i with
                | Some text when st.Running.IsSome ->
                    Row.fit model.Width [ indent 2; s t.Accent "↳ "; s t.Muted ("steering (next step): " + text) ]
                | _ -> ()
            for i in st.Queue do
                match text i with
                | Some queued -> Row.fit model.Width [ indent 2; s t.Muted "⋯ "; s t.Muted ("queued: " + queued) ]
                | None -> ()
        ]

    /// What happens (starting, the running action, a notice): nothing when nothing does.
    let status (model: Model) : Row list =
        let t = theme model
        let tl = model.Timeline

        let left =
            match model.Notice with
            | Some n -> [ s (if n.IsError then t.Error else t.Warning) n.Text ]
            | None ->
                match model.Phase with
                | Phase.Starting what -> [ s t.Accent (spinner model.Now + " "); s t.Muted ("starting: " + what) ]
                | Phase.Stopped _ -> [ s t.Error "stopped · Ctrl+C twice exits" ]
                | Phase.Ready ->
                    match tl.State.Running with
                    | Some turn when not (App.cards model).IsEmpty ->
                        [ s t.Warning "● "; s t.Muted $"turn {turn.Turn} · waiting for an answer" ]
                    | Some turn ->
                        let what =
                            match Timeline.running tl with
                            | Some call -> $"{call.Label} {Text.firstLine call.Detail}"
                            | None ->
                                let since = Timeline.lastProgress tl |> Option.defaultValue turn.At

                                let doing =
                                    match model.Streaming |> Option.map (fun w -> w.Tool, w.Text) with
                                    | Some(Some "cell", _) -> "writing a cell "
                                    | Some(Some tool, _) -> $"writing {tool} "
                                    | Some(None, text) when text <> "" -> "writing "
                                    | _ -> "thinking "

                                doing + duration (model.Now - since)

                        [ s t.Accent (spinner model.Now + " "); s t.Muted $"turn {turn.Turn} · {what}" ]
                    | None when tl.State.Held -> [ s t.Warning "held: the last turn did not finish; a prompt goes on" ]
                    | None -> []

        if left.IsEmpty then
            []
        else
            [ Row.fit model.Width (indent 2 :: left) ]

    /// The line under the prompt: the model, the environment and what confines it (`off` for the
    /// driver `none`, which confines nothing: the sandbox is opt-in, T137).
    let private info (model: Model) : Row =
        let t = theme model

        let parts =
            (model.Setup.Model |> Option.toList)
            @ (match model.Env with
               | Some env ->
                   [
                       $"env: {env.Name} ({env.Provider})"
                       match env.Sandbox with
                       | Some "none" -> "sandbox: off"
                       | Some driver -> "sandbox: " + driver
                       | None -> ()
                       if not env.Variables.IsEmpty then
                           "vars: " + String.concat ", " env.Variables
                   ]
               | None -> [])

        [ s t.Muted (String.concat " · " parts) ]

    /// A prompt line with its `@mentions` marked: an agent of the session in the accent, an unknown one as
    /// a warning (T213).
    let private mentionSpans (model: Model) (line: string) : Span list =
        let t = theme model

        if model.Agents.IsEmpty || not (line.Contains '@') then
            [ p line ]
        else
            let spans = ResizeArray<Span>()
            let plain = Text.StringBuilder()
            let mutable i = 0

            let flush () =
                if plain.Length > 0 then
                    spans.Add(p (plain.ToString()))
                    plain.Clear() |> ignore

            while i < line.Length do
                if line[i] = '@' && (i = 0 || Char.IsWhiteSpace line[i - 1] || line[i - 1] = '(') then
                    let mutable j = i + 1

                    while j < line.Length
                          && (Char.IsAsciiLetterLower line[j] || Char.IsAsciiDigit line[j] || line[j] = '-') do
                        j <- j + 1

                    let name = line.Substring(i + 1, j - i - 1)

                    if name = "" then
                        plain.Append '@' |> ignore
                    else
                        flush ()

                        let style =
                            if model.Agents |> List.exists (fun a -> a.Name = name) then
                                Style.withBold t.Accent
                            else
                                t.Warning

                        spans.Add(s style ("@" + name))

                    i <- max j (i + 1)
                else
                    plain.Append line[i] |> ignore
                    i <- i + 1

            flush ()
            List.ofSeq spans

    /// The prompt being typed in its box (at most `rows` of it, scrolled to the cursor) with the info
    /// line under it, and the cursor's place in them.
    let editor (model: Model) (rows: int) : Row list * (int * int) =
        let t = theme model
        let width = model.Width
        // The bar and the marker.
        let prefix = 4
        let lines, (row, column) = Editor.layout (max 1 (width - prefix)) model.Editor
        let rows = max 1 rows
        let first = max 0 (min (row - rows + 1) (lines.Length - rows)) |> max 0
        let first = if row < first then row else first
        let shown = lines |> List.skip first |> List.truncate rows

        let lead (i: int) =
            if first + i = 0 then
                s (Style.withBold t.Accent) "› "
            else
                p "  "

        let typed = shown |> List.mapi (fun i line -> lead i :: mentionSpans model line)
        let box = panel t width t.Bar (typed @ [ info model ])
        // The padding row a painted panel has above.
        let top = if t.Panel = Color.Default then 0 else 1
        box, (row - first + top, min (width - 1) (column + prefix))

    /// A row on the theme's background: text in the terminal's default colours takes the theme's,
    /// and a theme that paints its background fills the row to the screen's width.
    let paint (t: Theme) (width: int) (row: Row) : Row =
        let row =
            row
            |> List.map (fun span ->
                let style = span.Style

                let style =
                    if style.Fg = Color.Default && not style.Reverse then
                        { style with Fg = t.Text.Fg }
                    else
                        style

                let style =
                    if style.Bg = Color.Default && not style.Reverse then
                        { style with Bg = t.Background }
                    else
                        style

                { span with Style = style })

        if t.Background = Color.Default then
            row
        else
            Row.fill width { t.Text with Bg = t.Background } row |> Row.normalize

    /// The main column's parts cut to fit its height (`layout`), but the footer: a row, drawn from
    /// the settled model. Nothing in them depends on the scroll.
    type private Column =
        {
            BannerRows: Row list
            AskedRows: Row list
            PendingRows: Row list
            StatusRows: Row list
            EditorRows: Row list
            /// The cursor's row and column in the prompt's box.
            CursorAt: int * int
            /// The rows left for the transcript.
            Room: int
            /// The transcript's rows, with a row of margin above them.
            Transcript: Row list
            /// Where each item's rows are in them: its first row and how many.
            Items: (ItemId * int * int) list
        }

        override this.ToString() =
            $"column ({this.Transcript.Length} transcript rows, {this.Room} shown)"

    /// The main column's parts: what does not fit goes, least important first (the banner stays,
    /// the transcript shrinks).
    /// The runs panel (`/runs`, spec §19.3, T215), in `room` rows: the host's runs, or a run's timeline
    /// with its budget and controls. The selected row stays in view.
    let runsPanel (model: Model) (room: int) : Row list =
        let t = theme model
        let width = model.Width

        let window (selected: int) (size: int) (rows: Row list) =
            let size = max 1 size
            let first = max 0 (selected - size + 1)
            rows |> List.skip (min first rows.Length) |> List.truncate size

        match model.RunsPanel with
        | None -> []
        | Some panel ->
            match panel.Open with
            | None ->
                let header =
                    Row.spread
                        width
                        [ s (Style.withBold t.Text) " Runs" ]
                        [ s t.Muted "↑↓ select · enter open · esc close " ]

                let body =
                    if panel.Loading then
                        [ [ s t.Muted " loading…" ] ]
                    elif panel.Entries.IsEmpty then
                        [ [ s t.Muted " no runs yet: start one with /workflow or /goal" ] ]
                    else
                        let titleWidth =
                            panel.Entries
                            |> List.map (fun e -> Text.width e.Title)
                            |> List.fold max 8
                            |> min 40

                        panel.Entries
                        |> List.mapi (fun i entry ->
                            let chosen = i = panel.Selected
                            let style = if chosen then t.Selected else t.Text

                            let status =
                                match model.Runs.TryFind entry.Run |> Option.bind _.State with
                                | Some state -> Lem.Runs.RunTimeline.status state
                                | None -> ""

                            Row.fit
                                width
                                [
                                    s
                                        style
                                        ((if chosen then " ▸ " else "   ") + Text.pad titleWidth entry.Title + "  ")
                                    s t.Muted (Text.pad 9 entry.Kind + " ")
                                    s t.Accent (Text.pad 10 status + " ")
                                    s t.Muted entry.Run
                                ])

                header :: Row.empty :: window panel.Selected (room - 2) body
            | Some run ->
                let state = model.Runs.TryFind run |> Option.bind _.State

                let title =
                    panel.Entries
                    |> List.tryFind (fun e -> e.Run = run)
                    |> Option.map (fun e -> e.Title, e.Kind)
                    |> Option.orElse (state |> Option.map (fun st -> st.Title, st.Kind))
                    |> Option.defaultValue (run, "run")

                let summary =
                    match state with
                    | None -> [ s t.Muted "loading… " ]
                    | Some st ->
                        let spent = dollars st.Budget.Spent.Usd

                        let limit =
                            match st.Budget.Limits.Usd with
                            | Some usd -> " / " + dollars usd
                            | None -> ""

                        let elapsed = (st.EndedAt |> Option.defaultValue model.Now) - st.CreatedAt

                        [
                            s t.Accent (Lem.Runs.RunTimeline.status st + "   ")
                            s t.Muted (spent + limit + "   " + duration (max 0L elapsed) + " ")
                        ]

                let header =
                    Row.spread
                        width
                        [
                            s (Style.withBold t.Text) (" ▸ " + fst title)
                            s t.Muted (" (" + snd title + ")")
                            match state |> Option.bind _.Origin with
                            | Some origin -> s t.Muted (" " + string origin)
                            | None -> ()
                        ]
                        summary

                let rule = [ s t.Muted (String('─', max 0 width)) ]

                let rows = App.runRows model

                let body =
                    if rows.IsEmpty then
                        [ [ s t.Muted (if state.IsNone then " loading…" else " no steps yet") ] ]
                    else
                        rows
                        |> List.mapi (fun i row ->
                            let chosen = i = panel.Selected

                            let glyph, glyphStyle =
                                match row.Mark with
                                | Lem.Runs.TimelineMark.Done -> "✓", t.Success
                                | Lem.Runs.TimelineMark.Failed -> "✗", t.Error
                                | Lem.Runs.TimelineMark.Skipped -> "⊘", t.Muted
                                | Lem.Runs.TimelineMark.Running -> spinner model.Now, t.Accent
                                | Lem.Runs.TimelineMark.Waiting -> "◻", t.Warning
                                | Lem.Runs.TimelineMark.Cancelled -> "✗", t.Muted
                                | Lem.Runs.TimelineMark.InDoubt -> "?", t.Warning

                            let fold =
                                match row.Child with
                                | Some _ when row.Expanded -> "▾ "
                                | Some _ -> "▸ "
                                | None -> "  "

                            let took =
                                let ended = row.EndedAt |> Option.defaultValue model.Now
                                duration (max 0L (ended - row.StartedAt))

                            let cost = if row.Usd > 0m then dollars row.Usd + "  " else ""
                            let lead = String(' ', 1 + 2 * row.Depth)
                            let style = if chosen then t.Selected else t.Text
                            // A running step's latest progress note (T304j) says more than its kind.
                            let detail =
                                if row.Detail <> "" then
                                    row.Detail
                                else
                                    row.Note |> Option.defaultValue row.Kind

                            Row.spread
                                width
                                [
                                    s style ((if chosen then "›" else " ") + lead)
                                    s glyphStyle (glyph + " ")
                                    s style (fold + Text.pad 14 row.Label + "  ")
                                    s t.Muted detail
                                ]
                                [ s t.Muted (cost + took + " ") ])

                // What the run offers for the selected row (`RunTimeline.controls`, T215b), or the raise being written.
                let hint =
                    match panel.Raise with
                    | Some editor ->
                        [
                            s t.Text " raise the budget by $"
                            s t.Selected (editor.Text + " ")
                            s t.Muted "  dollars [steps] · enter raise · esc cancel"
                        ]
                    | None ->
                        let controls = App.runControls model
                        let has (control: Lem.Runs.RunControl) = List.contains control controls

                        let any (pick: Lem.Runs.RunControl -> bool) = List.exists pick controls

                        let expandable =
                            List.tryItem panel.Selected rows |> Option.exists (fun row -> row.Child.IsSome)

                        // The selected row's controls first, then the run's: a narrow footer cuts the end.
                        let parts =
                            [
                                if
                                    any (function
                                        | Lem.Runs.RunControl.Attach _ -> true
                                        | _ -> false)
                                then
                                    "a attach"
                                if
                                    any (function
                                        | Lem.Runs.RunControl.Answer _ -> true
                                        | _ -> false)
                                then
                                    "y/n answer"
                                if expandable then
                                    "enter expand"
                                if
                                    any (function
                                        | Lem.Runs.RunControl.Fork _ -> true
                                        | _ -> false)
                                then
                                    "f fork"
                                if has Lem.Runs.RunControl.Pause then
                                    "p pause"
                                if has Lem.Runs.RunControl.Resume then
                                    "r resume"
                                if has Lem.Runs.RunControl.Cancel then
                                    "c cancel"
                                if has Lem.Runs.RunControl.ExtendBudget then
                                    "b budget"
                                if has Lem.Runs.RunControl.Relaunch then
                                    "R relaunch"
                                "↑↓"
                                "esc"
                            ]

                        [ s t.Muted (" " + String.concat " · " parts) ]

                header :: rule :: window panel.Selected (room - 3) body @ [ hint ]

    // ---- the decisions panel (T303a) -----------------------------------------------------------

    /// A time for people, in UTC: `2026-12-03 14:05`.
    let private stamp (micros: int64) : string =
        DateTimeOffset
            .FromUnixTimeMilliseconds(micros / 1000L)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)

    /// A decision's status as a mark and a word, with its style.
    let private decisionMark (t: Theme) (status: Lem.Ledger.DecisionStatus) : string * Style =
        match status with
        | Lem.Ledger.DecisionStatus.Open -> "●", t.Warning
        | Lem.Ledger.DecisionStatus.Conflicted -> "◆", t.Error
        | Lem.Ledger.DecisionStatus.Settled -> "✓", t.Success
        | Lem.Ledger.DecisionStatus.Discarded -> "✗", t.Muted
        | Lem.Ledger.DecisionStatus.Superseded -> "→", t.Muted

    /// A decision's scope in a few words: this session, another session, the repository (and its path prefix).
    let private scopeText (model: Model) (scope: Lem.Ledger.Scope) : string =
        match scope with
        | Lem.Ledger.Scope.Session session when model.Session |> Option.exists (fun s -> s.Id = session) ->
            "this session"
        | Lem.Ledger.Scope.Session _ -> "session"
        | Lem.Ledger.Scope.Repo { Path = Some path } -> "repo:" + path
        | Lem.Ledger.Scope.Repo _ -> "repo"

    /// The marks of a decision in the list: stale, history missing, on another branch, uncommitted.
    let private decisionMarks (model: Model) (decision: Lem.Ledger.DecisionSummary) : (string * Style) list =
        let t = theme model

        [
            if decision.Stale then
                "stale", t.Warning
            match decision.Git with
            | Some(Lem.Ledger.GitStatus.Missing _) -> "history missing", t.Error
            | Some Lem.Ledger.GitStatus.Elsewhere -> "other branch", t.Warning
            | _ -> ()
            if App.uncommitted model decision.Id then
                "uncommitted", t.Accent
        ]

    /// The decisions panel's header: what it is, the counts, and the workspace's branch and uncommitted
    /// decisions (`ledger/workspace`).
    let private decisionsHeader (model: Model) (title: Row) : Row =
        let t = theme model
        let width = model.Width

        let counts =
            match App.decisionCounts model with
            | Some(opened, conflicted) ->
                [
                    s t.Muted $"  {opened} open"
                    if conflicted > 0 then
                        s t.Error $" · {conflicted} conflicted"
                ]
            | None -> []

        let workspace =
            match model.LedgerWorkspace with
            | Some workspace ->
                let branch =
                    match workspace.Branch, workspace.Head with
                    | Some branch, _ -> [ s t.Muted ("on " + branch) ]
                    | None, Some _ -> [ s t.Muted "detached" ]
                    | None, None -> []

                let uncommitted =
                    if workspace.Git then
                        let count = workspace.Uncommitted.Length

                        [
                            if not branch.IsEmpty then
                                s t.Muted " · "
                            s (if count > 0 then t.Warning else t.Muted) $"{count} uncommitted"
                        ]
                    else
                        []

                branch @ uncommitted @ [ s t.Muted " " ]
            | None -> []

        Row.spread width (title @ counts) workspace

    /// The rows of the decision the panel shows, in `width` columns: what it asks and how it stands, its
    /// context, options, criteria, findings, suggestions, settlement, why, anchors, where its history in git is,
    /// the candidates of a conflict and its history.
    let private decisionRows (model: Model) (detail: DecisionDetail) (width: int) : Row list =
        let t = theme model

        match DecisionDetail.record detail with
        | None -> [ [ s t.Muted " loading…" ] ]
        | Some record ->
            let section (title: string) =
                [ Row.empty; [ s (Style.withBold t.Text) (" " + title) ] ]

            let text (style: Style) (lead: string) (body: string) =
                Paragraph.wrap width [ p ("   " + lead) ] style body

            let field (name: string) (value: string) =
                Paragraph.wrap width [ s t.Muted (" " + Text.pad 11 name + " ") ] t.Text value

            let optionTitle (key: Lem.Ledger.Key) =
                record.Options
                |> List.tryFind (fun o -> o.Key = key)
                |> Option.map (fun o -> key.Value + " (" + o.Title + ")")
                |> Option.defaultValue key.Value

            let answerText (answer: Lem.Ledger.Answer) =
                match answer with
                | Lem.Ledger.Answer.Choose key -> optionTitle key
                | Lem.Ledger.Answer.ChooseMany keys -> keys |> List.map optionTitle |> String.concat ", "
                | other -> string other

            let chosen =
                match record.Settlement |> Option.map _.Answer with
                | Some(Lem.Ledger.Answer.Choose key) -> [ key ]
                | Some(Lem.Ledger.Answer.ChooseMany keys) -> keys
                | _ -> []

            let opened = detail.Events |> List.tryHead |> Option.map _.At

            let meta =
                [
                    yield! field "scope" (string record.Scope)
                    yield! field "key" record.Opening.Key.Value
                    yield! field "answer" (string record.Opening.Response)
                    yield!
                        field
                            "opened by"
                            (string record.Opening.By
                             + (opened |> Option.map (fun at -> " · " + stamp at) |> Option.defaultValue ""))
                    match record.SupersededBy with
                    | Some by -> yield! field "superseded" ("by " + by.Value)
                    | None -> ()
                    if record.Stale then
                        yield!
                            Paragraph.wrap
                                width
                                [ s t.Warning (" " + Text.pad 11 "stale" + " ") ]
                                t.Warning
                                "settled with a code span it is anchored to changed"
                    match detail.Git with
                    | Some Lem.Ledger.GitStatus.Present -> yield! field "git" "its history is on this branch"
                    | Some Lem.Ledger.GitStatus.Elsewhere ->
                        yield!
                            Paragraph.wrap
                                width
                                [ s t.Warning (" " + Text.pad 11 "git" + " ") ]
                                t.Warning
                                "only on another branch: what it settled does not bind here"
                    | Some(Lem.Ledger.GitStatus.Missing hashes) ->
                        let count = hashes.Length
                        let noun = if count = 1 then "event is" else "events are"

                        yield!
                            Paragraph.wrap
                                width
                                [ s t.Error (" " + Text.pad 11 "git" + " ") ]
                                t.Error
                                $"history missing: {count} {noun} in no ref (a reset, a rebase, a force-pull) or deleted on this branch. Restoring the .lem/ledger files from git is a person's act, outside {model.Setup.Product}."
                    | None -> ()
                    if App.uncommitted model record.Id then
                        yield!
                            Paragraph.wrap
                                width
                                [ s t.Accent (" " + Text.pad 11 "uncommitted" + " ") ]
                                t.Text
                                "its files in .lem/ledger are not committed"
                ]

            let context =
                if record.Opening.Context.Trim() = "" then
                    []
                else
                    section "Context"
                    @ (record.Opening.Context.TrimEnd().Split('\n')
                       |> List.ofArray
                       |> List.collect (fun line -> text t.Text "" (line.TrimEnd '\r')))

            // The options with the keys that settle (the decision card's), when the person may settle it.
            let choices = App.detailChoices model

            let options =
                if record.Options.IsEmpty then
                    []
                else
                    section "Options"
                    @ (record.Options
                       |> List.collect (fun option ->
                           let label =
                               match
                                   choices
                                   |> List.tryFind (fun (_, _, answer) ->
                                       match answer with
                                       | CardAnswer.Option key
                                       | CardAnswer.Toggle key -> key = option.Key.Value
                                       | _ -> false)
                               with
                               | Some(key, label, _) -> "[" + key + "] " + label
                               | None -> option.Key.Value + "  " + option.Title

                           let mark, style =
                               if List.contains option.Key chosen then
                                   "✓ ", t.Success
                               else
                                   "  ", t.Text

                           Paragraph.wrap width [ p "   "; s t.Success mark ] style label
                           @ (option.Body
                              |> Option.map (fun body -> text t.Muted "    " (Text.firstLine body))
                              |> Option.defaultValue [])))

            let criteria =
                if record.Criteria.IsEmpty then
                    []
                else
                    section "Criteria"
                    @ (record.Criteria
                       |> List.collect (fun criterion ->
                           text t.Text "· " (criterion.Key.Value + "  " + criterion.Title)
                           @ (criterion.Body
                              |> Option.map (fun body -> text t.Muted "    " (Text.firstLine body))
                              |> Option.defaultValue [])))

            let findings =
                if record.Findings.IsEmpty then
                    []
                else
                    section "Findings"
                    @ (record.Findings
                       |> List.collect (fun entry ->
                           let finding = entry.Finding

                           let status, style =
                               match entry.Status with
                               | Lem.Ledger.FindingStatus.Open -> "open", t.Warning
                               | Lem.Ledger.FindingStatus.Confirmed -> "confirmed", t.Success
                               | Lem.Ledger.FindingStatus.Refuted -> "refuted", t.Error
                               | Lem.Ledger.FindingStatus.Withdrawn -> "withdrawn", t.Muted

                           let about =
                               [
                                   match finding.Option with
                                   | Some key -> "option " + key.Value
                                   | None -> ()
                                   match finding.Criterion with
                                   | Some key -> "criterion " + key.Value
                                   | None -> ()
                                   "by " + string finding.By
                               ]
                               |> String.concat " · "

                           Paragraph.wrap width [ p "   · "; s style ("[" + status + "] ") ] t.Text finding.Text
                           @ text t.Muted "    " about))

            let suggestions =
                if record.Suggestions.IsEmpty then
                    []
                else
                    section "Suggestions"
                    @ (record.Suggestions
                       |> List.collect (fun suggestion ->
                           text t.Text "· " (answerText suggestion.Answer + " (" + string suggestion.By + ")")
                           @ text t.Muted "    " suggestion.Rationale))

            let settlement =
                match record.Settlement with
                | Some settlement ->
                    section "Settlement"
                    @ text t.Text "" (answerText settlement.Answer + " · by " + settlement.By.Value)
                    @ (settlement.Note
                       |> Option.map (fun note -> text t.Muted "note: " note)
                       |> Option.defaultValue [])
                | None -> []

            // What settling will send beside the answer: a note, a drafted why adopted.
            let settling =
                [
                    match detail.Note with
                    | Some note -> yield! text t.Accent "note to send: " note
                    | None -> ()
                    if detail.Adopt then
                        yield!
                            text
                                t.Accent
                                ""
                                $"adopting drafted why {Lem.Ledger.Decision.generation record} when settling"
                ]

            let why =
                let effective =
                    match Lem.Ledger.Decision.why record with
                    | Some why ->
                        let source =
                            match why.Source with
                            | Lem.Ledger.WhySource.Person -> "a person's"
                            | Lem.Ledger.WhySource.Adopted -> $"drafted ({why.Generation}), adopted"
                            | Lem.Ledger.WhySource.Draft -> $"drafted ({why.Generation}), not reviewed"

                        [ [ s t.Muted ("   " + source) ] ]
                        @ (why.Text.TrimEnd().Split('\n')
                           |> List.ofArray
                           |> List.collect (fun line -> text t.Text "" (line.TrimEnd '\r')))
                    | None -> []

                let drafts =
                    record.Drafts
                    |> List.collect (fun draft ->
                        text t.Muted "· " $"draft {draft.Generation} by {draft.By}: {Text.firstLine draft.Text}")

                if effective.IsEmpty && drafts.IsEmpty then
                    []
                else
                    section "Why" @ effective @ drafts

            let anchors =
                if record.Anchors.IsEmpty && record.Lost.IsEmpty then
                    []
                else
                    let lost =
                        record.Lost |> List.filter (fun a -> not (List.contains a record.Anchors))

                    section "Anchors"
                    @ ((record.Anchors @ lost)
                       |> List.collect (fun anchor ->
                           if List.contains anchor record.Lost then
                               Paragraph.wrap width [ p "   · " ] t.Error (string anchor + "  (lost)")
                           else
                               text t.Text "· " (string anchor)))

            let conflict =
                if record.Conflict.IsEmpty then
                    []
                else
                    let resolving = List.contains DecisionControl.Resolve (App.decisionControls model)

                    section $"Conflict: {record.Conflict.Length} settlements met"
                    @ (record.Conflict
                       |> List.mapi (fun i candidate ->
                           let lead = if resolving then $"[{i + 1}] " else $"{i + 1}. "
                           let hash = Text.take 12 candidate.Event.Value

                           text
                               t.Text
                               lead
                               $"{answerText candidate.Settlement.Answer} · by {candidate.Settlement.By.Value} · {stamp candidate.At} · {hash}"
                           @ (candidate.Settlement.Note
                              |> Option.map (fun note -> text t.Muted "    note: " note)
                              |> Option.defaultValue []))
                       |> List.concat)

            let history =
                if detail.Events.IsEmpty then
                    []
                else
                    section "History"
                    @ (detail.Events
                       |> List.map (fun stored ->
                           let what =
                               match stored.Event with
                               | Lem.Ledger.DecisionEvent.Opened _ -> "opened"
                               | Lem.Ledger.DecisionEvent.OptionAppended option -> "option " + option.Key.Value
                               | Lem.Ledger.DecisionEvent.CriterionAppended criterion ->
                                   "criterion " + criterion.Key.Value
                               | Lem.Ledger.DecisionEvent.Suggested _ -> "suggested"
                               | Lem.Ledger.DecisionEvent.FindingAdded finding -> "finding " + finding.Id.Value
                               | Lem.Ledger.DecisionEvent.FindingSettled(finding, status) ->
                                   $"finding {finding.Value} {status}"
                               | Lem.Ledger.DecisionEvent.Settled(settlement, _) ->
                                   "settled: " + string settlement.Answer
                               | Lem.Ledger.DecisionEvent.WhyDrafted(generation, _) -> $"why drafted ({generation})"
                               | Lem.Ledger.DecisionEvent.WhySet _ -> "why written"
                               | Lem.Ledger.DecisionEvent.Promoted scope -> "promoted to " + string scope
                               | Lem.Ledger.DecisionEvent.Reanchored _ -> "reanchored"
                               | Lem.Ledger.DecisionEvent.AnchorLost anchor -> "anchor lost: " + string anchor
                               | Lem.Ledger.DecisionEvent.Reopened _ -> "reopened"
                               | Lem.Ledger.DecisionEvent.Superseded by -> "superseded by " + by.Value
                               | Lem.Ledger.DecisionEvent.Discarded _ -> "discarded"
                               | Lem.Ledger.DecisionEvent.ConflictResolved _ -> "conflict resolved"

                           Row.fit
                               width
                               [
                                   s t.Muted ("   " + stamp stored.At + "  ")
                                   s t.Text (what + "  ")
                                   s t.Muted stored.By
                               ]))

            meta
            @ context
            @ options
            @ settling
            @ criteria
            @ findings
            @ suggestions
            @ settlement
            @ why
            @ anchors
            @ conflict
            @ history
            |> List.map (Row.fit width)

    /// The rows of the decision's detail under its header and rule, over its last lines (the panel's line, the
    /// keys or the line being written).
    let private detailRoom (panel: DecisionsPanel) (room: int) : int =
        room - 3 - (if panel.Line.IsSome then 1 else 0)

    /// How far the decision shown can be scrolled: until its last row is at the bottom.
    let private detailMaxScroll (model: Model) (panel: DecisionsPanel) (detail: DecisionDetail) (room: int) : int =
        max 0 ((decisionRows model detail model.Width).Length - max 1 (detailRoom panel room))

    /// The model with the decision shown scrolled no further than its rows go (`model` at its column's width):
    /// keys scroll from what the screen shows.
    let private settleDecisions (width: int) (room: int) (model: Model) : Model =
        match model.DecisionsPanel with
        | Some({ Detail = Some detail } as panel) ->
            let most = detailMaxScroll { model with Width = width } panel detail room

            if detail.Scroll <= most then
                model
            else
                { model with
                    DecisionsPanel =
                        Some
                            { panel with
                                Detail = Some { detail with Scroll = most }
                            }
                }
        | _ -> model

    /// The decisions panel (`/decisions`, spec §19.4, T303a), in `room` rows: the ledger's decisions the filters
    /// leave, or one decision in detail with what the person may do to it. The selected row stays in view.
    let decisionsPanel (model: Model) (room: int) : Row list =
        let t = theme model
        let width = model.Width

        let window (selected: int) (size: int) (rows: Row list) =
            let size = max 1 size
            let first = max 0 (selected - size + 1)
            rows |> List.skip (min first rows.Length) |> List.truncate size

        let keys (parts: string list) =
            [ s t.Muted (" " + String.concat " · " parts) ]

        match model.DecisionsPanel with
        | None -> []
        | Some panel ->
            let line =
                match panel.Line with
                | Some(text, true) -> [ Row.fit width [ s t.Error (" ! " + text) ] ]
                | Some(text, false) -> [ Row.fit width [ s t.Accent (" " + text) ] ]
                | None -> []

            match panel.Detail with
            | None ->
                let header = decisionsHeader model [ s (Style.withBold t.Text) " Decisions" ]

                let filters =
                    Row.fit
                        width
                        [
                            s t.Muted " status "
                            s t.Text (string panel.Status)
                            s t.Muted " · scope "
                            s t.Text (string panel.Scope)
                            s t.Muted " · branch "
                            s t.Text (string panel.Branch)
                        ]

                let shown = App.shownDecisions model

                let body =
                    if panel.Loading && model.Decisions.IsNone then
                        [ [ s t.Muted " loading…" ] ]
                    elif model.Decisions |> Option.forall List.isEmpty then
                        [ [ s t.Muted " no decisions yet" ] ]
                    elif shown.IsEmpty then
                        [ [ s t.Muted " none match the filters: s, c and b change them" ] ]
                    else
                        let scopeWidth =
                            shown
                            |> List.map (fun d -> Text.width (scopeText model d.Scope))
                            |> List.fold max 4
                            |> min 20

                        shown
                        |> List.mapi (fun i decision ->
                            let chosen = i = panel.Selected
                            let style = if chosen then t.Selected else t.Text
                            let mark, markStyle = decisionMark t decision.Status

                            let marks =
                                decisionMarks model decision
                                |> List.collect (fun (text, style) -> [ s style text; s t.Muted " " ])

                            Row.spread
                                width
                                [
                                    s style (if chosen then " ▸ " else "   ")
                                    s markStyle (mark + " " + Text.pad 11 (string decision.Status))
                                    s t.Muted (Text.pad scopeWidth (scopeText model decision.Scope) + "  ")
                                    s style decision.Question
                                ]
                                (if marks.IsEmpty then [] else s t.Muted "  " :: marks))

                let hint =
                    keys
                        [
                            "s status"
                            "c scope"
                            "b branch"
                            "r refresh"
                            "↑↓"
                            "enter open"
                            "esc close"
                        ]

                let size = max 1 (room - 4 - line.Length)
                let visible = window panel.Selected size body

                header :: filters :: Row.empty :: visible
                @ List.replicate (max 0 (size - visible.Length)) Row.empty
                @ line
                @ [ hint ]
            | Some detail ->
                let record = DecisionDetail.record detail

                let title =
                    match record with
                    | Some record ->
                        let mark, style = decisionMark t record.Status

                        Row.spread
                            width
                            [ s (Style.withBold t.Text) (" ▸ " + record.Opening.Question) ]
                            [ s style (" " + mark + " " + string record.Status + " ") ]
                    | None -> [ s (Style.withBold t.Text) (" ▸ " + detail.Decision.Value) ]

                let rule = [ s t.Muted (String('─', max 0 width)) ]
                let rows = decisionRows model detail width
                let size = max 1 (detailRoom panel room)
                let scroll = min detail.Scroll (max 0 (rows.Length - size))
                let visible = rows |> List.skip (min scroll rows.Length) |> List.truncate size

                let hint =
                    match detail.Edit with
                    | Some(edit, editor) ->
                        let label, keys =
                            match edit with
                            | DecisionEdit.Answer -> " answer: ", "enter settle · esc cancel"
                            | DecisionEdit.Note -> " note: ", "enter keep · esc cancel"
                            | DecisionEdit.Why -> " why: ", "enter send · esc cancel"
                            | DecisionEdit.Promote ->
                                " promote to this repo, path prefix (empty: all of it): ", "enter promote · esc cancel"

                        [ s t.Text label; s t.Selected (editor.Text + " "); s t.Muted ("  " + keys) ]
                    | None ->
                        let controls = App.decisionControls model
                        let has (control: DecisionControl) = List.contains control controls
                        let candidates = record |> Option.map _.Conflict.Length |> Option.defaultValue 0

                        let settle =
                            match record with
                            | Some record when has DecisionControl.Settle ->
                                let count = record.Options.Length

                                [
                                    match record.Opening.Response with
                                    | Lem.Ledger.Response.YesNo -> "y/n settle"
                                    | Lem.Ledger.Response.OneOf when count > 0 -> $"1-{count} settle"
                                    | Lem.Ledger.Response.ManyOf when count > 0 -> $"1-{count} mark · s settle"
                                    | Lem.Ledger.Response.Text -> "t answer"
                                    | _ -> ()
                                    "N note"
                                    if not record.Drafts.IsEmpty then
                                        (if detail.Adopt then "a keep draft" else "a adopt draft")
                                ]
                            | _ -> []

                        keys (
                            [
                                if has DecisionControl.Resolve && candidates > 0 then
                                    $"1-{candidates} resolve"
                                yield! settle
                                if has DecisionControl.Why then
                                    "w why"
                                if has DecisionControl.Reopen then
                                    "o reopen"
                                if has DecisionControl.Discard then
                                    "x discard"
                                if has DecisionControl.Promote then
                                    "P promote"
                                "↑↓ scroll"
                                "r refresh"
                                "esc back"
                            ]
                        )

                title :: rule :: visible
                @ List.replicate (max 0 (size - visible.Length)) Row.empty
                @ line
                @ [ Row.fit width hint ]

    // ---- the grants view (T303b) -------------------------------------------------------------------

    /// A principal in a word: the part after its last `:` (`user:local-os-user:alice` is `alice`).
    let private shortPrincipal (principal: string) : string =
        match principal.LastIndexOf ':' with
        | at when at >= 0 && at < principal.Length - 1 -> principal.Substring(at + 1)
        | _ -> principal

    /// Who asks: the agent or extension, else the principal.
    let private requesterText (requester: Lem.Grants.Requester) : string =
        match requester.Agent, requester.Extension with
        | Some agent, _ -> agent
        | None, Some extension -> extension
        | None, None -> shortPrincipal requester.Principal

    /// The scopes a request offers: `once/session/host`.
    let private offerText (offer: ScopeKind list) : string =
        offer
        |> List.map (fun kind ->
            match kind with
            | ScopeKind.Once -> "once"
            | ScopeKind.Session -> "session"
            | ScopeKind.Repo -> "repo"
            | ScopeKind.Host -> "host")
        |> String.concat "/"

    /// Where a grant applies, in a few words.
    let private grantScopeText (model: Model) (scope: GrantScope) : string =
        match scope with
        | GrantScope.Once _ -> "once"
        | GrantScope.Session session when model.Session |> Option.exists (fun s -> s.Id = session) -> "this session"
        | GrantScope.Session _ -> "session"
        | GrantScope.Repo repo -> "repo " + string repo
        | GrantScope.Host -> "host"

    let private statusWord (status: GrantStatus) : string =
        match status with
        | GrantStatus.Active -> "active"
        | GrantStatus.Spent -> "spent"
        | GrantStatus.Revoked _ -> "revoked"
        | GrantStatus.Expired _ -> "expired"

    let private effectOf (t: Theme) (effect: GrantEffect) : string * Style =
        match effect with
        | GrantEffect.Allow -> "allow", t.Success
        | GrantEffect.Deny -> "deny", t.Error

    /// Spans in rows of `width` columns, each row after `lead`, as many on a row as fit.
    let private flow (width: int) (lead: Span list) (chunks: Span list) : Row list =
        let rows = ResizeArray<Row>()
        let mutable current: Row = lead

        for chunk in chunks do
            let used = Row.width current
            let gap = if current.Length > lead.Length then 2 else 0

            if current.Length > lead.Length && used + gap + Text.width chunk.Text > width then
                rows.Add current
                current <- lead @ [ chunk ]
            else
                current <- current @ (if gap > 0 then [ p "  " ] else []) @ [ chunk ]

        rows.Add current
        rows |> Seq.map (Row.fit width) |> List.ofSeq

    /// The grants view (`/grants`, spec §19.4, T303b), in `room` rows: the pending requests and the grants (in
    /// force, or all), a request answered with its card's keys, or a grant in detail with its revoke. The selected
    /// row stays in view.
    let grantsPanel (model: Model) (room: int) : Row list =
        let t = theme model
        let width = model.Width

        let keys (parts: string list) =
            Row.fit width [ s t.Muted (" " + String.concat " · " parts) ]

        let field (label: string) (value: string) =
            Row.fit width [ s t.Muted ("   " + Text.pad 11 label); p (Text.firstLine value) ]

        let rule = [ s t.Muted (String('─', max 0 width)) ]

        /// Rows in `size` rows, with the selected one (`at`) in view, and the rows left filled.
        let fill (size: int) (at: int) (rows: Row list) =
            let size = max 1 size
            let first = max 0 (at - size + 1)
            let visible = rows |> List.skip (min first rows.Length) |> List.truncate size
            visible @ List.replicate (max 0 (size - visible.Length)) Row.empty

        match model.GrantsPanel with
        | None -> []
        | Some panel ->
            let line =
                match panel.Line with
                | Some(text, true) -> [ Row.fit width [ s t.Error (" ! " + text) ] ]
                | Some(text, false) -> [ Row.fit width [ s t.Accent (" " + text) ] ]
                | None -> []

            match App.panelRequest model, App.panelGrant model with
            | Some request, _ ->
                let card = Card.Grant request
                let c = t.Permission

                let rows =
                    [
                        field "action" request.Action.Value
                        field "resource" request.Resource
                        field "asked by" (string request.Requester)
                        field "asked" $"{stamp request.At} ({duration (model.Now - request.At)} ago)"
                        field "offers" (offerText request.Offer)
                        match request.Expires with
                        | Some expires -> field "times out" (stamp expires)
                        | None -> ()
                        for evidence in request.Evidence do
                            field evidence.Label evidence.Text
                        Row.empty
                        if model.Setup.Owner then
                            if App.broadens request then
                                broaderRow model [ s t.Muted "   " ] request

                            yield!
                                flow
                                    width
                                    [ s t.Muted "   " ]
                                    ((App.choices model card
                                      |> List.map (fun (key, label, _) -> s t.Text $"[{key}] {label}"))
                                     @ (if model.Answering.Contains card.Id then
                                            [ s t.Muted "sending…" ]
                                        else
                                            []))
                        else
                            Row.fit width [ s t.Muted "   only the host's owner answers" ]
                    ]

                let hint =
                    keys
                        [
                            if model.Setup.Owner then
                                "keys in [ ] answer"

                                if App.broadens request then
                                    "tab broader"
                            "esc back"
                        ]

                let size = room - 3 - line.Length

                Row.fit width [ s c " ▸ "; s (Style.withBold c) "Permission  "; s (bold t) request.Summary ]
                :: rule
                :: fill size 0 rows
                @ line
                @ [ hint ]
            | None, Some entry ->
                let grant = entry.Grant
                let effect, effectStyle = effectOf t grant.Effect

                let title =
                    Row.spread
                        width
                        [
                            s (Style.withBold t.Text) " ▸ "
                            s (Style.withBold effectStyle) (effect + " ")
                            s (Style.withBold t.Text) (grant.Action.Value + " " + Text.firstLine grant.Resource)
                        ]
                        [ s t.Muted (" " + statusWord entry.Status + " ") ]

                let rows =
                    [
                        field "grant" grant.Id.Value
                        field "effect" effect
                        field "action" grant.Action.Value
                        field "resource" grant.Resource
                        field "scope" (string grant.Scope)
                        field "made by" grant.By
                        field "made" (stamp grant.At)
                        field "expires" (grant.Expires |> Option.map stamp |> Option.defaultValue "never")
                        field "reason" (grant.Reason |> Option.defaultValue "—")
                        field "origin" (string grant.Origin)
                        field "status" (statusWord entry.Status)
                        match entry.Status with
                        | GrantStatus.Revoked revocation ->
                            field "revoked by" revocation.By
                            field "revoked" (stamp revocation.At)
                            field "why" (revocation.Reason |> Option.defaultValue "—")
                        | GrantStatus.Expired at -> field "expired" (stamp at)
                        | _ -> ()
                    ]

                let hint =
                    match panel.Revoking with
                    | Some editor ->
                        Row.fit
                            width
                            [
                                s t.Text " reason: "
                                s t.Selected (editor.Text + " ")
                                s t.Muted "  optional · enter revoke · esc cancel"
                            ]
                    | None ->
                        keys
                            [
                                if App.revocable model entry then
                                    "R revoke"
                                "esc back"
                            ]

                let size = room - 3 - line.Length
                title :: rule :: fill size 0 rows @ line @ [ hint ]
            | None, None ->
                let pending = App.pendingGrants model
                let grants = App.shownGrants model
                let count = pending.Length + grants.Length
                let selected = min panel.Selected (max 0 (count - 1))

                let header =
                    Row.spread
                        width
                        [
                            s (Style.withBold t.Text) " Grants"
                            s t.Muted $"  {pending.Length} pending · {grants.Length} grants"
                        ]
                        [ s t.Muted (if panel.All then "all grants " else "in force ") ]

                let marker (i: int) =
                    if i = selected then s t.Selected " ▸ " else p "   "

                let requestRows =
                    pending
                    |> List.mapi (fun i request ->
                        let style = if i = selected then t.Selected else t.Text

                        let sending =
                            if model.Answering.Contains (Card.Grant request).Id then
                                " · sending…"
                            else
                                ""

                        Row.spread
                            width
                            [ marker i; s t.Permission "? "; s style request.Summary ]
                            (Row.fit
                                (width / 2)
                                [
                                    s
                                        t.Muted
                                        $"  {requesterText request.Requester} · {offerText request.Offer} · {duration (model.Now - request.At)} ago{sending} "
                                ]))

                let actionWidth =
                    grants
                    |> List.map (fun e -> Text.width e.Grant.Action.Value)
                    |> List.fold max 6
                    |> min 18

                let grantRows =
                    grants
                    |> List.mapi (fun i entry ->
                        let at = pending.Length + i
                        let style = if at = selected then t.Selected else t.Text
                        let grant = entry.Grant
                        let effect, effectStyle = effectOf t grant.Effect

                        let expires =
                            match grant.Expires with
                            | Some expires -> " · until " + stamp expires
                            | None -> ""

                        let status = if panel.All then " · " + statusWord entry.Status else ""

                        Row.spread
                            width
                            [
                                marker at
                                s effectStyle (Text.pad 6 effect)
                                s t.Muted (Text.pad actionWidth grant.Action.Value + " ")
                                s style (Text.firstLine grant.Resource)
                            ]
                            (Row.fit
                                (width / 2)
                                [
                                    s
                                        t.Muted
                                        $"  {grantScopeText model grant.Scope} · {shortPrincipal grant.By}{expires}{status} "
                                ]))

                let section (title: string) =
                    [ s (Style.withBold t.Muted) (" " + title) ]

                let body =
                    [
                        section "Pending requests"
                        if requestRows.IsEmpty then
                            [ s t.Muted "   none" ]
                        yield! requestRows
                        Row.empty
                        section (if panel.All then "Grants" else "Grants in force")
                        if panel.Loading then
                            [ s t.Muted "   loading…" ]
                        elif grantRows.IsEmpty then
                            [ s t.Muted "   none" ]
                        yield! grantRows
                    ]

                // The selected row's place in the body: after the section's title (and the gap before the grants).
                let at =
                    if selected < pending.Length then
                        1 + selected
                    else
                        1 + max 1 pending.Length + 2 + (selected - pending.Length)

                let hint =
                    keys
                        [
                            "↑↓"
                            if model.Setup.Owner then
                                "enter answer/open"
                            else
                                "enter open"
                            if panel.All then "a in force" else "a all"
                            "esc close"
                        ]

                let size = room - 3 - line.Length
                header :: Row.empty :: fill size at body @ line @ [ hint ]

    let private layout (model: Model) : Column =
        let width = model.Width
        let height = model.Height
        let banner = banner model
        // The palette or a workflow's form, while it is open, takes the place of what is asked.
        let asked =
            match overlay model with
            | [] -> asked model
            | rows -> rows

        let pending = pending model @ suggestions model
        let status = status model

        let editorRows =
            let lines, _ = Editor.layout (max 1 (width - 4)) model.Editor
            min lines.Length (max 1 (min 8 (height / 3)))

        let editor, (cursorRow, cursorColumn) = editor model editorRows
        // What does not fit goes, least important first: the banner stays, the transcript shrinks.
        let fixedRows = 1 + status.Length + editor.Length
        let room = max 0 (height - fixedRows)

        let banner =
            List.truncate (min banner.Length (max 0 (room / 3))) banner
            |> fun b -> if room >= 2 then b else []

        let room = room - banner.Length
        let asked = List.truncate (max 0 (room - 1)) asked
        let room = room - asked.Length
        let pending = List.truncate (max 0 (room / 3)) pending
        let room = room - pending.Length
        // The runs panel or the decisions panel, while it is open, takes the transcript's place (T215, T303a).
        let pieces =
            if
                model.RunsPanel.IsSome
                || model.DecisionsPanel.IsSome
                || model.GrantsPanel.IsSome
            then
                []
            else
                pieces model

        // A row of margin under the warnings.
        let all, items =
            match pieces |> List.collect _.Rows with
            | [] -> [], []
            | rows ->
                let placed =
                    pieces
                    |> List.fold
                        (fun (at: int, placed: (ItemId * int * int) list) piece ->
                            let count = piece.Rows.Length

                            match piece.Item with
                            | Some id when count > 0 -> at + count, (id, at, count) :: placed
                            | _ -> at + count, placed)
                        (1, [])
                    |> snd
                    |> List.rev

                Row.empty :: rows, placed

        let all, items =
            match model.RunsPanel, model.DecisionsPanel, model.GrantsPanel with
            | Some _, _, _ -> runsPanel model room, []
            | None, Some _, _ -> decisionsPanel model room, []
            | None, None, Some _ -> grantsPanel model room, []
            | None, None, None -> all, items

        {
            BannerRows = banner
            AskedRows = asked
            PendingRows = pending
            StatusRows = status
            EditorRows = editor
            CursorAt = (cursorRow, cursorColumn)
            Room = room
            Transcript = all
            Items = items
        }

    /// How far the transcript can be scrolled up: until its first row is at the top.
    let private maxScroll (column: Column) =
        max 0 (column.Transcript.Length - column.Room)

    /// The main column (`model` the settled model, with the column's width): the warnings, the
    /// transcript from the top, what is asked, the prompts waiting, what happens, the prompt's box
    /// and the footer (painted, not lowered yet).
    let private main (model: Model) (sidebar: bool) (column: Column) : Frame =
        let t = theme model
        let width = model.Width
        let height = model.Height
        let banner, asked, pending = column.BannerRows, column.AskedRows, column.PendingRows
        let status, editor = column.StatusRows, column.EditorRows
        let footer = [ footer model sidebar ]
        let cursorRow, cursorColumn = column.CursorAt
        let room, all = column.Room, column.Transcript
        let scroll = min model.Scroll (maxScroll column)

        let visible =
            all |> List.skip (max 0 (all.Length - room - scroll)) |> List.truncate room

        let filler = List.replicate (room - visible.Length) Row.empty

        let rows =
            banner @ visible @ filler @ asked @ pending @ status @ editor @ footer
            |> List.truncate height
            |> List.map (Row.fit width >> Row.normalize)

        let rows =
            rows @ List.replicate (height - rows.Length) Row.empty
            |> List.map (paint t width)

        let editorTop = height - footer.Length - editor.Length

        let cursor =
            match App.cards model with
            // The palette and the selection have the keyboard.
            | _ when
                model.Palette.IsSome
                || model.Form.IsSome
                || model.Selection.IsSome
                || model.RunsPanel.IsSome
                || model.DecisionsPanel.IsSome
                || model.GrantsPanel.IsSome
                ->
                None
            | card :: _ when
                (match card with
                 | Card.Question _ -> false
                 | other -> not (App.typed other))
                ->
                None
            | _ when editorTop >= 0 && editorTop + cursorRow < height -> Some(editorTop + cursorRow, cursorColumn)
            | _ -> None

        {
            Width = width
            Height = height
            Rows = rows
            Cursor = cursor
        }

    /// The sidebar of a wide terminal: the session's title, how full the context is and what the
    /// session cost; the workspace and its branch at the bottom.
    /// The sidebar's runs (T215c): the workspace's active workflows and goals (a mark, the title, what
    /// it spent and for how long; what it waits on under it), then the last that ended, in `room` rows.
    let private sidebarRunRows (model: Model) (inner: int) (room: int) : Row list =
        let t = theme model
        let active, ended = App.sidebarRuns model

        if (active.IsEmpty && ended.IsEmpty) || room < 4 then
            []
        else
            let entry (r: RunListItem) : Row list =
                let mark, style =
                    match r.Status with
                    | "complete" -> "✓", t.Success
                    | "failed"
                    | "impossible" -> "✗", t.Error
                    | "cancelled" -> "✗", t.Muted
                    | "paused" -> "⏸", t.Muted
                    | "waiting"
                    | "blocked"
                    | "stuck"
                    | "budget limited" -> "◻", t.Warning
                    | _ -> spinner model.Now, t.Accent

                let right =
                    match r.EndedAt with
                    | Some ended -> duration (max 0L (model.Now - ended)) + " ago"
                    | None ->
                        let spent = if r.Usd > 0m then dollars r.Usd + "  " else ""
                        spent + duration (max 0L (model.Now - r.CreatedAt))

                let titleStyle = if r.EndedAt.IsSome then t.Muted else t.Text

                [
                    Row.spread inner [ s style (mark + " "); s titleStyle r.Title ] [ s t.Muted right ]
                    match r.Waiting with
                    | Some what when r.EndedAt.IsNone -> Row.fit inner [ s t.Warning ("  ◻ " + what) ]
                    | _ ->
                        // Its latest progress note (T304j), while it runs.
                        match r.Note with
                        | Some note when r.EndedAt.IsNone -> Row.fit inner [ s t.Muted ("  ◇ " + note) ]
                        | _ -> ()
                ]

            let header =
                Row.spread inner [ s (Style.withBold t.Text) "Runs" ] [ s t.Muted "/runs" ]

            let body = (active @ ended) |> List.collect entry
            let fits = max 0 (room - 2)

            let body =
                if body.Length <= fits then
                    body
                else
                    let shown = List.truncate (max 0 (fits - 1)) body
                    shown @ [ Row.fit inner [ s t.Muted $"+ more · /runs" ] ]

            Row.empty :: header :: body

    /// The sidebar's decisions (T303a): how many are open and conflicted, once the decisions panel listed them
    /// (the panel asks only while it is open, P4 a).
    let private sidebarDecisionRows (model: Model) (inner: int) (room: int) : Row list =
        let t = theme model

        match App.decisionCounts model with
        | Some(opened, conflicted) when opened + conflicted > 0 && room >= 3 ->
            [
                Row.empty
                Row.spread inner [ s (Style.withBold t.Text) "Decisions" ] [ s t.Muted "/decisions" ]
                Row.fit
                    inner
                    [
                        s t.Warning $"● {opened} open"
                        if conflicted > 0 then
                            s t.Error $" · ◆ {conflicted} conflicted"
                    ]
            ]
        | _ -> []

    let sidebar (model: Model) (width: int) (height: int) : Row list =
        let t = theme model
        let usage = Timeline.usage model.Timeline
        let inner = width - 4
        let line (style: Style) (text: string) = Row.fit inner [ s style text ]

        let top =
            [
                Row.empty
                match title model with
                | Some title ->
                    yield!
                        Text.wrap inner title
                        |> List.truncate 3
                        |> List.map (line (Style.withBold t.Text))
                | None -> line (Style.withBold t.Text) model.Setup.Product
                Row.empty
                line (Style.withBold t.Text) "Context"
                match usage.Tokens with
                | Some count ->
                    line t.Muted (tokens count + " tokens")

                    match percent usage with
                    | Some p -> line t.Muted (string p + "% used")
                    | None -> ()
                | None -> line t.Muted "nothing yet"
                match usage.Cost with
                | Some cost -> line t.Muted (dollars cost + " spent")
                | None -> ()
                match usage.Model with
                | Some m -> line t.Muted m
                | None -> ()
            ]

        let workspace =
            let path =
                model.Session
                |> Option.map _.Workspace
                |> Option.defaultValue model.Setup.Workspace

            match model.Env |> Option.bind _.Branch with
            | Some branch -> shortPath path + ":" + branch
            | None -> shortPath path

        let bottom = [ line t.Muted workspace; Row.empty ]
        let top = top @ sidebarRunRows model inner (height - top.Length - bottom.Length)

        let top =
            top @ sidebarDecisionRows model inner (height - top.Length - bottom.Length)

        let top = List.truncate (max 0 (height - bottom.Length)) top
        let filler = List.replicate (max 0 (height - top.Length - bottom.Length)) Row.empty

        top @ filler @ bottom
        |> List.truncate height
        // A painted panel sets the sidebar apart; on the terminal's own colours a rule does.
        |> List.map (fun row -> (if t.Panel = Color.Default then s t.Muted "│ " else indent 2) :: row)
        |> raise t width

    /// Whether the session shows the start screen: it has no turns yet, nothing waits for the
    /// person and nothing failed.
    let isStart (model: Model) : bool =
        let st = model.Timeline.State

        (match model.Phase with
         | Phase.Stopped _ -> false
         | _ -> true)
        && model.RunsPanel.IsNone
        && model.DecisionsPanel.IsNone
        && model.GrantsPanel.IsNone
        && st.Running.IsNone
        && st.Queue.IsEmpty
        && st.Inbox.IsEmpty
        && (App.cards model).IsEmpty
        && (App.others model).IsEmpty
        && model.Timeline.ResetAt.IsNone
        && Timeline.blocks model.Timeline
           |> List.forall (fun block ->
               match block with
               | Block.Turn _
               | Block.Earlier _ -> false
               | Block.Note _ -> true)

    /// The start screen: the product's name in blocks over a prompt box in the middle, the workspace
    /// and its branch and the keys under it; the warnings at the top and the footer at the bottom.
    let private start (model: Model) : Frame =
        let t = theme model
        let width = model.Width
        let height = model.Height
        let box = min 76 (max 20 (width - 4))
        let left = max 0 ((width - box) / 2)
        let at (row: Row) = indent left :: row
        let inner = { model with Width = box }
        let banner = banner model
        let footer = [ footer model false ]

        let editorRows =
            let lines, _ = Editor.layout (max 1 (box - 4)) model.Editor
            min lines.Length (max 1 (min 6 (height / 4)))

        let editor, (cursorRow, cursorColumn) = editor inner editorRows

        let workspace =
            let path =
                model.Session
                |> Option.map _.Workspace
                |> Option.defaultValue model.Setup.Workspace

            match model.Env |> Option.bind _.Branch with
            | Some branch -> shortPath path + ":" + branch
            | None -> shortPath path

        let keys =
            Row.spread box [ s t.Muted workspace ] [ s (Style.withBold t.Text) "Ctrl+P "; s t.Muted "commands" ]

        // What the person should know before they start (an untrusted project, the host's warnings).
        let notes =
            [
                if not model.Setup.Trusted then
                    yield!
                        paragraph
                            box
                            [ s t.Warning "! " ]
                            t.Muted
                            $"This project is not trusted: its config is not read. Run `{model.Setup.Binary} trust` here and start again to use it."
                for warning in model.Setup.Warnings do
                    yield! paragraph box [ s t.Warning "! " ] t.Muted warning
            ]

        let status = status inner
        let room = height - banner.Length - footer.Length
        let below = [ Row.empty; keys ] @ (if notes.IsEmpty then [] else Row.empty :: notes)

        // The palette or a workflow's form, while it is open, takes the place of the name.
        let top =
            match overlay inner with
            | [] ->
                let name = model.Setup.Product

                let drawn =
                    if
                        Wordmark.width name <= box
                        && room >= Wordmark.Height + editor.Length + below.Length + 4
                    then
                        Wordmark.draw t.Muted (Style.withBold t.Text) name
                        |> List.map (fun row ->
                            let pad = max 0 ((box - Row.width row) / 2)
                            indent pad :: row)
                    else
                        let pad = max 0 ((box - Text.width name) / 2)
                        [ [ indent pad; s (Style.withBold t.Text) name ] ]

                drawn @ [ Row.empty ]
            | rows -> rows

        let block = top @ status @ editor @ below
        let block = List.truncate (max 0 room) block
        let above = max 0 ((room - block.Length) / 2)
        let afterBlock = max 0 (room - above - block.Length)

        let rows =
            banner
            @ List.replicate above Row.empty
            @ (block |> List.map (Row.fit box >> at))
            @ List.replicate afterBlock Row.empty
            @ footer
            |> List.truncate height
            |> List.map (Row.fit width >> Row.normalize)

        let rows =
            rows @ List.replicate (height - rows.Length) Row.empty
            |> List.map (paint t width)

        let editorTop = banner.Length + above + top.Length + status.Length

        let cursor =
            if
                model.Palette.IsSome
                || model.Form.IsSome
                || editorTop + cursorRow >= height - footer.Length
            then
                None
            else
                Some(editorTop + cursorRow, min (width - 1) (left + cursorColumn))

        {
            Width = width
            Height = height
            Rows = rows
            Cursor = cursor
        }

    /// The main column's width (the sidebar's columns taken off on a wide terminal).
    let private columnWidth (model: Model) =
        if hasSidebar model then
            model.Width - sidebarWidth
        else
            model.Width

    /// The model settled on its column's layout: the scroll within the transcript, and, while
    /// scrolled up, moved by as many rows as the transcript gained or lost since the last frame, so the
    /// view stays on what it showed (output comes at the end); at the end (0) it follows the end.
    let private settleOn (width: int) (column: Column) (model: Model) : Model =
        let total = column.Transcript.Length
        let room = column.Room

        let scroll =
            if model.Scroll <= 0 then
                0
            else
                let moved =
                    if model.TranscriptRows > 0 then
                        int64 model.Scroll + int64 (total - model.TranscriptRows)
                    else
                        int64 model.Scroll

                int (min (int64 (maxScroll column)) (max 1L moved))

        // An item brought into view (the selection moved, or an item changed its rows): all of it, or
        // its first rows when it is taller than the room.
        let scroll =
            match model.Reveal with
            | Some revealed ->
                match column.Items |> List.tryFind (fun (id, _, _) -> id = revealed) with
                | Some(_, first, count) ->
                    let top = total - room - scroll

                    let wanted =
                        if count >= room || first < top then total - room - first
                        elif first + count > top + room then total - first - count
                        else scroll

                    max 0 (min (maxScroll column) wanted)
                | None -> scroll
            | None -> scroll

        // The item on each row the frame shows (as `main` draws the transcript: under the banner,
        // from the row `top` of the transcript), for clicks.
        let itemsAt =
            let top = max 0 (total - room - min scroll (maxScroll column))
            let bottom = top + min room total

            column.Items
            |> List.collect (fun (id, first, count) ->
                [ max first top .. min (first + count) bottom - 1 ]
                |> List.map (fun index -> column.BannerRows.Length + index - top, id))
            |> Map.ofList

        if
            scroll = model.Scroll
            && total = model.TranscriptRows
            && room = model.TranscriptRoom
            && model.Reveal.IsNone
            && itemsAt = model.ItemsAt
            && width = model.ItemsWidth
        then
            model
        else
            { model with
                Scroll = scroll
                TranscriptRows = total
                TranscriptRoom = room
                Reveal = None
                ItemsAt = itemsAt
                ItemsWidth = width
            }

    /// The model as the next frame shows it (`render` settles it before drawing): the scroll kept
    /// within the transcript, so scrolling back down starts at once, and on the rows it showed while
    /// the transcript grows. The start screen has nothing to scroll.
    let settle (model: Model) : Model =
        if isStart model then
            if
                model.Scroll = 0
                && model.TranscriptRows = 0
                && model.Reveal.IsNone
                && model.ItemsAt.IsEmpty
            then
                model
            else
                { model with
                    Scroll = 0
                    TranscriptRows = 0
                    Reveal = None
                    ItemsAt = Map.empty
                }
        else
            let width = columnWidth model
            let column = layout { model with Width = width }
            settleOn width column model |> settleDecisions width column.Room

    /// The model settled (`settle`) and the whole screen it shows: the main column, with the sidebar
    /// at its right on a wide terminal. The runtime draws with it and keeps the settled model.
    let render (model: Model) : Model * Frame =
        let t = theme model

        let model, frame =
            if isStart model then
                let model = settle model
                model, start model
            else
                let mainWidth = columnWidth model
                let column = layout { model with Width = mainWidth }
                let model = settleOn mainWidth column model |> settleDecisions mainWidth column.Room

                let wide = hasSidebar model
                let left = main { model with Width = mainWidth } wide column

                if wide then
                    let right = sidebar model sidebarWidth model.Height

                    model,
                    { left with
                        Width = model.Width
                        Rows =
                            List.zip left.Rows right
                            |> List.map (fun (row, side) ->
                                let row =
                                    Row.fill mainWidth { t.Text with Bg = t.Background } (Row.fit mainWidth row)

                                Row.normalize (row @ side))
                    }
                else
                    model, left

        model, frame |> Frame.lower model.Setup.Terminal.Depth

    /// The whole screen of the model, settled (`render`).
    let view (model: Model) : Frame = snd (render model)
