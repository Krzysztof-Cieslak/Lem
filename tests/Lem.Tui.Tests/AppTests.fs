module Lem.Tui.Tests.AppTests

open Expecto
open Lem.Contracts
open Lem.Sessions
open Lem.Grants
open Lem.Tui
open Lem.Tui.Tests.Script

let private sizes = [ 80, 24; 40, 20; 24, 14 ]

let private ready () : Session * Model =
    let s, msgs = finishedTurn ()

    let info: SessionInfo =
        {
            Id = s.Id
            Title = None
            Environment = "env-1"
            Workspace = setup.Workspace
        }

    s, fst (play (App.init setup 80 24 start) ([ Msg.Started info; Msg.Env env ] @ msgs))

/// An input of a workflow: required when it has no default.
let private input (name: string) (kind: string) (dflt: Json option) : WorkflowInput =
    {
        Name = name
        Type = kind
        Description = ""
        Default = dflt
    }

let private screen (model: Model) = Frame.text (View.view model)

/// The rows the transcript shows (of a settled model whose banner fits): under the banner, as many
/// as its room.
let private transcriptRows (model: Model) : string list =
    (screen model).Split('\n')
    |> List.ofArray
    |> List.skip (View.banner model).Length
    |> List.truncate model.TranscriptRoom

/// Sizes the width checks draw every screen at: the golden sizes, odd widths, the sidebar's
/// threshold and wider.
let private widths = sizes @ [ 79, 24; 119, 24; 120, 24; 121, 30; 130, 24; 200, 40 ]

/// Expects every row of a frame to fit the terminal (`exact`: to take all its columns), and the
/// frame drawn on a terminal (wrap off, as Vt.enter leaves it) to show every character of every row.
let private expectFits (exact: bool) (frame: Frame) =
    Expect.equal frame.Rows.Length frame.Height "one row per terminal row"

    frame.Rows
    |> List.iteri (fun i row ->
        let w = Row.width row
        Expect.isLessThanOrEqual w frame.Width $"row {i} is {w} columns wide: {Row.text row}"

        if exact then
            Expect.equal w frame.Width $"row {i} takes all {frame.Width} columns: {Row.text row}")

    let screen = VtScreen(frame.Width, frame.Height)
    screen.Write Vt.enter
    screen.Write(Vt.diff None frame)
    Expect.equal screen.Lines (Frame.lines frame) "the terminal shows every column of every row"

/// A model drawn with a painted theme in 24-bit colour.
let private painted (choice: ThemeChoice) (model: Model) : Model =
    { model with
        Setup =
            { model.Setup with
                Terminal =
                    {
                        Depth = ColorDepth.TrueColor
                        LightBackground = None
                    }
                Theme = choice
            }
    }

[<Tests>]
let tests =
    testList
        "TUI app"
        [
            testList
                "golden renders"
                [
                    for name, make in Screens.all do
                        for width, height in sizes @ [ 120, 24 ] do
                            test $"{name} at {width}x{height}" {
                                let model = make width height
                                expectFits false (View.view model)
                                Golden.expect $"{name}-{width}x{height}.txt" (Screens.render model)
                            }


                    test "verbose shows every cell's code and what each action returned" {
                        let model =
                            { Screens.finished 80 40 with
                                Verbosity = Verbosity.Verbose
                            }

                        Golden.expect "finished-verbose-80x40.txt" (Screens.render model)
                    }

                    test "verbose shows the summary a compaction recorded" {
                        let model =
                            { Screens.compacted 80 30 with
                                Verbosity = Verbosity.Verbose
                            }

                        Golden.expect "compacted-verbose-80x30.txt" (Screens.render model)
                    }

                    for name, terminal, choice in
                        [
                            "truecolor-dark", ColorDepth.TrueColor, ThemeChoice.Dark
                            "truecolor-light", ColorDepth.TrueColor, ThemeChoice.Light
                            "indexed-dark", ColorDepth.Indexed, ThemeChoice.Auto
                            "basic", ColorDepth.Basic, ThemeChoice.Auto
                            "nocolor", ColorDepth.NoColor, ThemeChoice.Dark
                        ] do
                        test $"styles at {name}" {
                            // With the banner, so its style is drawn too.
                            let model = Screens.unconfined 60 16

                            let model =
                                { model with
                                    Setup =
                                        { model.Setup with
                                            Terminal =
                                                {
                                                    Depth = terminal
                                                    LightBackground = None
                                                }
                                            Theme = choice
                                        }
                                }

                            let drawn =
                                (View.view model).Rows
                                |> List.mapi (fun i row ->
                                    $"{i, 2} "
                                    + (row
                                       |> List.map (fun span -> "{" + string span.Style + "}" + span.Text)
                                       |> String.concat ""))
                                |> String.concat "\n"

                            Golden.expect $"styles-{name}.txt" (drawn + "\n")
                        }

                    test "a wide terminal has the sidebar" {
                        Golden.expect "usage-130x24.txt" (Screens.render (Screens.usage 130 24))
                    }

                    test "verbose shows what ran on auto approvals and what a person allowed" {
                        let model =
                            { Screens.approvals 80 24 with
                                Verbosity = Verbosity.Verbose
                            }

                        Golden.expect "approvals-verbose-80x24.txt" (Screens.render model)
                    }

                    test "verbose shows a reply the text-only nudge superseded" {
                        let model =
                            { Screens.question 80 24 with
                                Verbosity = Verbosity.Verbose
                            }

                        Golden.expect "question-verbose-80x24.txt" (Screens.render model)
                    }
                ]

            testList
                "full width"
                [
                    for name, make in Screens.all do
                        for width, height in widths do
                            test $"{name} at {width}x{height} fits the terminal" {
                                expectFits false (View.view (make width height))
                            }

                            for choice in [ ThemeChoice.Dark; ThemeChoice.Light ] do
                                test $"{name} at {width}x{height} painted {choice} takes every column" {
                                    expectFits true (View.view (painted choice (make width height)))
                                }
                ]

            testList
                "keys"
                [
                    test "@ completes the session's agents, marks mentions, and warns of agents it does not have" {
                        let _, model = ready ()

                        let agents: AgentChoice list =
                            [
                                {
                                    Name = "reviewer"
                                    Description = "Reviews a change."
                                    Input = "ReviewRequest"
                                    Output = "Review"
                                }
                                {
                                    Name = "explorer"
                                    Description = "Answers questions."
                                    Input = "ExploreRequest"
                                    Output = "Exploration"
                                }
                            ]

                        let model, _ = play model [ Msg.Agents agents ]
                        let typed, _ = play model (typing "ask @rev")
                        Expect.equal (App.mentioning typed |> List.map _.Name) [ "reviewer" ] "what @rev may name"
                        Expect.stringContains (screen typed) "@reviewer" "suggested under the prompt"
                        Expect.stringContains (screen typed) "ReviewRequest -> Review" "with its types"
                        let completed, _ = play typed [ key KeyCode.Tab ]
                        Expect.equal completed.Editor.Text "ask @reviewer " "Tab completes the name"
                        Expect.isEmpty (App.mentioning completed) "nothing more to complete"

                        let mistyped, _ = play completed (typing "and @nope too")
                        Expect.equal (App.unknownMentions mistyped) [ "nope" ] "an agent it does not have"

                        Expect.stringContains
                            (screen mistyped)
                            "@nope: this session has no such agent"
                            "warned before sending"

                        let _, cmds = play completed [ key KeyCode.Enter ]

                        match cmds with
                        | [ Cmd.Prompt(_, _, text, _) ] -> Expect.equal text "ask @reviewer" "the mention goes as typed"
                        | other -> failtest $"{other}"
                    }

                    test "a session's agents are asked for when it starts" {
                        let info: SessionInfo =
                            {
                                Id = "s9"
                                Title = None
                                Environment = "env-1"
                                Workspace = setup.Workspace
                            }

                        let _, cmds = App.update (Msg.Started info) (App.init setup 80 24 start)
                        Expect.equal cmds [ Cmd.ListAgents "s9"; Cmd.ListWorkflows; Cmd.ListRuns ] "agent/list"
                    }

                    test "Enter steers what was typed; Tab queues it" {
                        let s, model = ready ()
                        let model, cmds = play model (typing "fix it" @ [ key KeyCode.Enter ])

                        Expect.equal
                            cmds
                            [ Cmd.Prompt(s.Id, "tui/run1/prompt/1", "fix it", PromptMode.Steer) ]
                            "steered, with this run's key"

                        Expect.isTrue (Editor.isEmpty model.Editor) "cleared"
                        let _, cmds = play model (typing "later" @ [ key KeyCode.Tab ])

                        Expect.equal
                            cmds
                            [ Cmd.Prompt(s.Id, "tui/run1/prompt/2", "later", PromptMode.Queue) ]
                            "queued, with the next key"
                    }

                    test "Alt+Enter and Ctrl+J add lines; an empty prompt is not sent" {
                        let _, model = ready ()

                        let model, cmds =
                            play
                                model
                                (typing "a"
                                 @ [ Msg.Key(Keys.alt (Keys.key KeyCode.Enter)) ]
                                 @ typing "b"
                                 @ [ ctrl 'j' ]
                                 @ typing "c")

                        Expect.isEmpty cmds "nothing sent"
                        Expect.equal model.Editor.Text "a\nb\nc" "three lines"

                        let _, cmds =
                            play
                                { model with
                                    Editor = Editor.ofText "   "
                                }
                                [ key KeyCode.Enter ]

                        Expect.isEmpty cmds "blank"
                    }

                    test "Esc interrupts the running turn; idle, it does nothing" {
                        let s, model = ready ()
                        let _, cmds = play model [ key KeyCode.Escape ]
                        Expect.isEmpty cmds "idle"
                        let model, _ = play model (s.Prompt "go on")
                        let _, cmds = play model [ key KeyCode.Escape ]

                        Expect.equal
                            cmds
                            [ Cmd.Interrupt(s.Id, "tui/run1/interrupt/2") ]
                            "interrupted, keyed by the turn"
                    }

                    test "Ctrl+C clears, then interrupts, and twice exits; Ctrl+D exits on an empty prompt" {
                        let s, model = ready ()
                        let model, _ = play model (s.Prompt "go on" @ typing "draft")
                        let model, cmds = play model [ ctrl 'c' ]
                        Expect.isTrue (Editor.isEmpty model.Editor) "cleared"
                        Expect.isEmpty cmds "nothing sent"
                        let model, cmds = play model [ ctrl 'c' ]
                        Expect.equal cmds [ Cmd.Quit ] "the second press exits"
                        Expect.isTrue model.Quitting "quitting"
                        let s, model = ready ()
                        let model, cmds = play model (s.Prompt "again" @ [ ctrl 'c' ])
                        Expect.equal cmds [ Cmd.Interrupt(s.Id, "tui/run1/interrupt/2") ] "interrupts first"

                        let model, _ =
                            play model [ Msg.Tick(model.Now + 5_000_000L); key (KeyCode.Char "x") ]

                        let _, cmds = play model [ ctrl 'c' ]
                        Expect.isEmpty cmds "too late: armed again, not exiting"
                        let _, model = ready ()
                        let _, cmds = play model [ ctrl 'd' ]
                        Expect.equal cmds [ Cmd.Quit ] "Ctrl+D"
                    }

                    test "Up and Down go through the prompts sent" {
                        let s, model = ready ()
                        let model, _ = play model (s.Prompt("second prompt", PromptMode.Queue))
                        let model, _ = play model (typing "new")
                        let model, _ = play model [ key KeyCode.Up ]
                        Expect.equal model.Editor.Text "second prompt" "the newest"
                        let model, _ = play model [ key KeyCode.Up ]

                        Expect.equal
                            model.Editor.Text
                            "replace deprecated Http.retry with RetryPolicy in billing"
                            "older"

                        let model, _ = play model [ key KeyCode.Down; key KeyCode.Down ]
                        Expect.equal model.Editor.Text "new" "back to what was typed"
                    }

                    test "the wheel scrolls three rows a notch, never below the end" {
                        let _, model = ready ()
                        let model, _ = play model [ key KeyCode.WheelUp; key KeyCode.WheelUp ]
                        Expect.equal model.Scroll 6 "three rows a notch"

                        let model, _ =
                            play model [ key KeyCode.WheelDown; key KeyCode.WheelDown; key KeyCode.WheelDown ]

                        Expect.equal model.Scroll 0 "never below the end"
                    }

                    test "PgUp and PgDn scroll a page: the transcript's rows on the screen but two" {
                        let _, model = ready ()
                        let model, _ = play model [ key KeyCode.PageUp ]
                        Expect.equal model.Scroll 12 "half the screen before a frame was drawn"
                        let _, model = ready ()
                        let model = View.settle { model with Width = 30; Height = 12 }
                        Expect.isGreaterThan model.TranscriptRoom 4 "the room the frame had"
                        Expect.isGreaterThan model.TranscriptRows (2 * model.TranscriptRoom) "longer than two pages"
                        let up, _ = play model [ key KeyCode.PageUp ]
                        Expect.equal up.Scroll (model.TranscriptRoom - 2) "a page"
                        let shown = transcriptRows model
                        let above = transcriptRows (View.settle up)
                        // The page's top rows are kept at its bottom, for context.
                        Expect.equal (List.skip (shown.Length - 2) above) (List.take 2 shown) "two rows kept"
                        let back, _ = play (View.settle up) [ key KeyCode.PageDown; key KeyCode.PageDown ]
                        Expect.equal back.Scroll 0 "never below the end"
                    }

                    test "Ctrl+Home goes to the transcript's top; Ctrl+End, and Esc with no turn running, to its end" {
                        let s, model = ready ()
                        let model = View.settle { model with Width = 40; Height = 14 }

                        let top, _ =
                            play
                                model
                                [
                                    Msg.Key
                                        { Keys.key KeyCode.Home with
                                            Ctrl = true
                                        }
                                ]

                        let top = View.settle top
                        Expect.equal top.Scroll (top.TranscriptRows - top.TranscriptRoom) "the first row at the top"

                        Expect.equal
                            (screen (View.settle { top with Scroll = top.Scroll + 5 }))
                            (screen top)
                            "no further"

                        let down, _ = play top [ key KeyCode.WheelDown ]
                        Expect.equal (View.settle down).Scroll (top.Scroll - 3) "scrolling down starts at once"

                        let ended, _ =
                            play
                                top
                                [
                                    Msg.Key
                                        { Keys.key KeyCode.End with
                                            Ctrl = true
                                        }
                                ]

                        Expect.equal ended.Scroll 0 "Ctrl+End"
                        let ended, cmds = play top [ key KeyCode.Escape ]
                        Expect.equal (ended.Scroll, cmds) (0, []) "Esc, idle"
                        let running, _ = play top (s.Prompt "go on")
                        let running, _ = play { running with Scroll = 3 } [ key KeyCode.Escape ]
                        Expect.equal running.Scroll 3 "Esc interrupts a running turn, and only that"
                        let typed, _ = play model (typing "ab" @ [ key KeyCode.Home; key KeyCode.Delete ])
                        Expect.equal (typed.Editor.Text, typed.Scroll) ("b", 0) "Home is the prompt's"
                    }

                    test "while scrolled up, new output leaves the view where it is; at the end, it follows" {
                        let s, model = ready ()
                        let model, _ = play model (s.Prompt "now update the changelog")
                        let model = View.settle { model with Width = 40; Height = 14 }

                        let lines (n: int) =
                            List.init n (fun i -> $"line {i}") |> String.concat "\n\n"

                        let write (fresh: bool) (text: string) =
                            Msg.Streaming(s.Running, fresh, text, None)

                        let model = View.settle (fst (play model [ write true (lines 2) ]))
                        let up = View.settle (fst (play model [ key KeyCode.WheelUp; key KeyCode.WheelUp ]))
                        Expect.equal up.Scroll 6 "scrolled up"
                        let grown = View.settle (fst (play up [ write false ("\n\n" + lines 5) ]))
                        Expect.isGreaterThan grown.TranscriptRows up.TranscriptRows "the transcript grew"
                        Expect.equal (transcriptRows grown) (transcriptRows up) "the same rows"
                        Expect.stringContains (screen grown) "↑ scrolled" "and says so"
                        let replaced = View.settle (fst (play grown [ write true "short" ]))
                        Expect.isLessThan replaced.TranscriptRows grown.TranscriptRows "the transcript shrank"
                        Expect.equal (transcriptRows replaced) (transcriptRows up) "still the same rows"
                        let pinned = View.settle (fst (play model [ write false "\n\nthe newest line" ]))
                        Expect.equal pinned.Scroll 0 "at the end"

                        let last =
                            transcriptRows pinned |> List.filter (fun row -> row.Trim() <> "") |> List.last

                        Expect.equal (last.Trim()) "the newest line" "following the end"
                        Expect.isFalse ((screen pinned).Contains "↑ scrolled") "not scrolled"
                    }

                    test "the view keeps the scroll within the transcript" {
                        let _, model = ready ()
                        Expect.equal (View.settle { model with Scroll = 7 }).Scroll 0 "it fits: nothing to scroll"
                        Expect.isFalse ((screen { model with Scroll = 7 }).Contains "↑ scrolled") "no indicator"
                        let small = { model with Width = 24; Height = 14 }
                        let top = View.settle { small with Scroll = 10_000 }

                        Expect.equal
                            top.Scroll
                            (top.TranscriptRows - top.TranscriptRoom)
                            "no further than its first row"

                        let started = View.settle { Screens.fresh 80 24 with Scroll = 4 }
                        Expect.equal started.Scroll 0 "the start screen has nothing to scroll"
                    }

                    test "Ctrl+O changes the detail; Ctrl+L draws everything again" {
                        let _, model = ready ()
                        let model, _ = play model [ ctrl 'o' ]
                        Expect.equal model.Verbosity Verbosity.Verbose "more"
                        let model, _ = play model [ ctrl 'o' ]
                        Expect.equal model.Verbosity Verbosity.Quiet "around"
                        let _, cmds = play model [ ctrl 'l' ]
                        Expect.equal cmds [ Cmd.Redraw ] "redraw"
                    }
                ]

            testList
                "items"
                [
                    let shiftUp =
                        Msg.Key
                            { Keys.key KeyCode.Up with
                                Shift = true
                            }

                    let rerun = ItemId.Call(1, "toolu_4")

                    test
                        "Shift+↑ selects the newest item; ↑ ↓ move, Home End go to the ends; past the newest, selecting ends" {
                        let _, model = ready ()
                        let model, cmds = play model [ shiftUp ]
                        Expect.isEmpty cmds "nothing sent"
                        Expect.equal model.Selection (Some(ItemId.Ending 1)) "the result card"
                        let model, _ = play model [ key KeyCode.Up ]
                        Expect.equal model.Selection (Some rerun) "the cell above it"

                        let model, _ =
                            play model [ key KeyCode.Up; key KeyCode.Up; key KeyCode.Up; key KeyCode.Up ]

                        Expect.equal model.Selection (Some(ItemId.Reply(1, 0))) "what the model wrote first"
                        let top, _ = play model [ key KeyCode.Up ]
                        Expect.equal top.Selection model.Selection "the oldest stays"
                        let model, _ = play model [ key KeyCode.Down ]
                        Expect.equal model.Selection (Some(ItemId.Call(1, "toolu_1"))) "down"
                        let model, _ = play model [ key KeyCode.End ]
                        Expect.equal model.Selection (Some(ItemId.Ending 1)) "End: the newest"
                        let home, _ = play model [ key KeyCode.Home ]
                        Expect.equal home.Selection (Some(ItemId.Reply(1, 0))) "Home: the oldest"
                        let model, _ = play model [ key KeyCode.Down ]
                        Expect.isNone model.Selection "past the newest"

                        for modifier in [ (fun (k: Key) -> { k with Ctrl = true }); (fun k -> { k with Alt = true }) ] do
                            let _, model = ready ()
                            let model, _ = play model [ Msg.Key(modifier (Keys.key KeyCode.Up)) ]
                            Expect.equal model.Selection (Some(ItemId.Ending 1)) "Ctrl+↑ and Alt+↑ too"

                        let model, _ = play (Screens.fresh 80 24) [ shiftUp ]
                        Expect.isNone model.Selection "nothing to select on the start screen"
                    }

                    test "Enter or Space expands the item selected on its own, and collapses it; the detail stays" {
                        let _, model = ready ()
                        let code = "const r = await lem.shell.run"
                        Expect.isFalse ((screen model).Contains code) "the cell's code is folded"
                        let model, cmds = play model [ shiftUp; key KeyCode.Up; key KeyCode.Enter ]
                        Expect.isEmpty cmds "Enter sends nothing while selecting"
                        Expect.equal model.Folds (Map.ofList [ rerun, Fold.Expanded ]) "expanded"
                        Expect.equal model.Verbosity Verbosity.Normal "the detail stays"
                        let shown = screen model
                        Expect.stringContains shown code "its code"
                        Expect.stringContains shown "› ◇ Cell" "marked as selected"
                        Expect.isFalse (shown.Contains "1 open Billing") "not what the read returned"
                        Expect.isFalse (shown.Contains "▸ 1 cell") "no folded cells left"

                        Expect.stringContains
                            (List.last ((screen model).Split('\n') |> List.ofArray))
                            "Enter collapse"
                            "the footer"

                        let model, _ = play model [ Msg.Key(Keys.char " ") ]
                        Expect.equal model.Folds (Map.ofList [ rerun, Fold.Collapsed ]) "Space collapses it"
                        Expect.isFalse ((screen model).Contains code) "folded again"
                        let model, _ = play model [ key KeyCode.Escape ]
                        Expect.isNone model.Selection "Esc ends selecting"
                        Expect.isFalse ((screen model).Contains "› ◇ Cell") "nothing marked"
                    }

                    test "a cell's activity lines show under it at every detail, quiet too (T205c)" {
                        let model = Screens.activity 80 24

                        let rows (model: Model) =
                            (screen model).Split('\n')
                            |> Array.map (fun line -> line.TrimEnd())
                            |> Array.filter (fun line -> line.Contains "Http.retry →" || line.Contains "◆ Edit")
                            |> List.ofArray

                        let shown = rows model
                        Expect.equal shown.Length 2 "the refs and the edit rows"
                        Expect.stringContains shown[0] "◇ Refs     Http.retry → 37 matches in 14 files" "refs"
                        Expect.stringContains shown[1] "◆ Edit     src/Billing/Client.fs" "edit"
                        Expect.stringContains (screen model) "◇ Review   the migration" "a kernel's word, capitalized"

                        let quiet, _ = play model [ ctrl 'o'; ctrl 'o' ]
                        Expect.equal quiet.Verbosity Verbosity.Quiet "quiet"
                        Expect.equal (rows quiet) shown "quiet shows them too"

                        let verbose, _ = play model [ ctrl 'o' ]
                        Expect.equal verbose.Verbosity Verbosity.Verbose "verbose"
                        Expect.equal (rows verbose) shown "and verbose"
                    }

                    test "a reply collapses to its first row; quiet hides replies unless one was chosen" {
                        let model = Screens.markdown 80 24
                        let reply = ItemId.Reply(1, 0)
                        let model, _ = play model [ shiftUp; key KeyCode.Up; key KeyCode.Up ]
                        Expect.equal model.Selection (Some reply) "the reply"
                        let model, _ = play model [ key KeyCode.Enter; key KeyCode.Escape ]
                        Expect.equal model.Folds (Map.ofList [ reply, Fold.Collapsed ]) "collapsed"
                        let shown = screen model
                        Expect.stringContains shown "Set model.role.main in ~/.lem/config.json: …" "its first row"
                        Expect.isFalse (shown.Contains "overrides it") "not the rest"

                        let quiet, _ = play (Screens.markdown 80 24) [ ctrl 'o'; ctrl 'o' ]
                        Expect.equal quiet.Verbosity Verbosity.Quiet "quiet"

                        Expect.equal
                            (App.items quiet |> List.filter (Items.shown quiet.Folds) |> List.map _.Id)
                            [ ItemId.Call(1, "toolu_1"); ItemId.Ending 1 ]
                            "no reply to select"

                        let chosen, _ = play model [ ctrl 'o'; ctrl 'o' ]
                        Expect.stringContains (screen chosen) "Set model.role.main" "the reply chosen still shows"
                    }

                    test "a result card collapses to its first row, and expanded shows its evidence's details" {
                        let s = Session "01JD2W7Z9Q000000000000000B"

                        let msgs =
                            [
                                yield! s.Start None
                                yield! s.Prompt "run the tests"
                                yield! s.Boundary 1
                                yield!
                                    s.End(
                                        TurnResult.Done(
                                            "All green.",
                                            [
                                                {
                                                    Kind = "command"
                                                    Summary = "make test → 214 passed"
                                                    Detail = Json.Object [ "green", Json.Bool true ]
                                                }
                                            ],
                                            None
                                        )
                                    )
                            ]

                        let model, _ = play (App.init setup 80 24 start) msgs
                        Expect.isFalse ((screen model).Contains "command:") "no details at the normal detail"
                        let model, _ = play model [ shiftUp; key KeyCode.Enter ]
                        let shown = screen model
                        Expect.stringContains shown "› ✓ Done  All green. …" "collapsed, marked"
                        Expect.isFalse (shown.Contains "214 passed") "its evidence folded"
                        let model, _ = play model [ key KeyCode.Enter ]
                        Expect.stringContains (screen model) """command: {"green":true}""" "the details"

                        let verbose, _ = play (App.init setup 80 24 start) (msgs @ [ ctrl 'o' ])
                        Expect.stringContains (screen verbose) """command: {"green":true}""" "verbose shows them too"
                    }

                    test "what was chosen stays as new output arrives and streams; the detail changes the rest" {
                        let s, model = ready ()
                        let model, _ = play model [ shiftUp; key KeyCode.Up; key KeyCode.Enter ]
                        let code = "const r = await lem.shell.run"

                        let model, _ =
                            play
                                model
                                (s.Prompt "now update the changelog"
                                 @ s.Boundary 1
                                 @ [
                                     Msg.Streaming(s.Running, true, "Updating the changelog.", None)
                                     s.Reply(1, [ cell "toolu_5" "// intent: add the entry\nawait add()" ])
                                     s.Receipt(1, "toolu_5", "cell", "added")
                                 ])

                        Expect.equal model.Selection (Some rerun) "still selected"
                        Expect.equal model.Folds (Map.ofList [ rerun, Fold.Expanded ]) "still expanded"
                        let shown = screen { model with Height = 60 }
                        Expect.stringContains shown code "its code"
                        Expect.isFalse (shown.Contains "await add()") "the new cell's code is folded"
                        let model, _ = play model [ ctrl 'o'; ctrl 'o' ]
                        Expect.equal model.Verbosity Verbosity.Quiet "quiet"
                        Expect.equal model.Selection (Some rerun) "Ctrl+O keeps the selection"
                        let shown = screen { model with Height = 60 }
                        Expect.stringContains shown code "the cell chosen still expanded"
                        Expect.isFalse (shown.Contains "exit 1") "the rest quiet"
                    }

                    test "the selection is brought into view when it moves, not when the view scrolls away" {
                        let _, model = ready ()
                        let model = View.settle { model with Width = 40; Height = 14 }
                        let model = View.settle (fst (play model [ shiftUp ]))

                        let moved =
                            View.settle (fst (play model [ key KeyCode.Up; key KeyCode.Up; key KeyCode.Up ]))

                        Expect.isGreaterThan moved.Scroll 0 "scrolled up to it"

                        Expect.exists
                            (transcriptRows moved)
                            (fun row -> row.StartsWith "› ◆ Edit")
                            "the selection shows"

                        let away =
                            View.settle (fst (play moved [ key KeyCode.WheelDown; key KeyCode.WheelDown ]))

                        Expect.equal away.Selection moved.Selection "still selected"
                        Expect.isLessThan away.Scroll moved.Scroll "the wheel moved the view"
                        Expect.isNone away.Reveal "not brought back"

                        let back = View.settle (fst (play away [ key KeyCode.Up ]))

                        Expect.exists
                            (transcriptRows back)
                            (fun row -> row.StartsWith "› ◇ Read")
                            "moving brings it back"

                        let expanded =
                            View.settle (
                                fst (
                                    play
                                        back
                                        [ key KeyCode.Down; key KeyCode.Down; key KeyCode.Down; key KeyCode.Enter ]
                                )
                            )

                        let rows = transcriptRows expanded
                        let first = rows |> List.findIndex (fun row -> row.StartsWith "› ◇ Cell")

                        Expect.isTrue
                            (rows |> List.skip first |> List.exists (fun row -> row.Contains "r.exitCode"))
                            "expanded, its rows in view"
                    }

                    test "any other key ends selecting and does what it does; Esc never interrupts while selecting" {
                        let s, model = ready ()
                        let model, _ = play model [ shiftUp ]
                        let typed, cmds = play model (typing "x")
                        Expect.isNone typed.Selection "ended"
                        Expect.equal (typed.Editor.Text, cmds) ("x", []) "typed into the prompt"
                        let paged, _ = play model [ key KeyCode.PageUp; ctrl 'o' ]
                        Expect.isSome paged.Selection "scrolling and the detail keep it"
                        let running, _ = play model (s.Prompt "go on")
                        let ended, cmds = play running [ key KeyCode.Escape ]
                        Expect.equal (ended.Selection, cmds) (None, []) "Esc ends selecting, nothing interrupted"
                        let _, cmds = play ended [ key KeyCode.Escape ]
                        Expect.equal cmds [ Cmd.Interrupt(s.Id, "tui/run1/interrupt/2") ] "then it interrupts"
                    }

                    test "with a card open, selecting takes the arrows and Enter; the card's letters still answer it" {
                        let model = Screens.grant 80 24
                        let model, _ = play model [ shiftUp ]
                        Expect.equal model.Selection (Some(ItemId.Call(1, "toolu_1"))) "the command waiting"
                        let model, _ = play model [ key KeyCode.Right ]
                        Expect.equal model.Selected 0 "the card's option did not move"

                        Expect.equal
                            model.Folds
                            (Map.ofList [ ItemId.Call(1, "toolu_1"), Fold.Expanded ])
                            "→ expanded it"

                        let model, cmds = play model [ key KeyCode.Enter ]
                        Expect.isEmpty cmds "Enter answered nothing"

                        Expect.equal
                            model.Folds
                            (Map.ofList [ ItemId.Call(1, "toolu_1"), Fold.Collapsed ])
                            "Enter collapsed it"

                        let model, _ = play model [ key KeyCode.Left; key KeyCode.Right ]

                        Expect.equal
                            model.Folds
                            (Map.ofList [ ItemId.Call(1, "toolu_1"), Fold.Expanded ])
                            "← and → set it"

                        let model, cmds = play model [ key (KeyCode.Char "y") ]
                        Expect.isNone model.Selection "ended"

                        match cmds with
                        | [ Cmd.AnswerGrant(RequestId "g-1", _) ] -> ()
                        | other -> failtest $"{other}"
                    }

                    test "a click on an item expands it, or collapses it; anywhere else it does nothing" {
                        let _, model = ready ()
                        let model = View.settle model
                        let lines = (screen model).Split('\n')

                        let row (text: string) =
                            lines |> Array.findIndex (fun line -> line.Contains text)

                        Expect.equal (Map.tryFind (row "◇ Cell") model.ItemsAt) (Some rerun) "the cell's row"

                        Expect.equal
                            (Map.tryFind (row "exit 1") model.ItemsAt)
                            (Some(ItemId.Call(1, "toolu_3")))
                            "a row under an activity line is its item's"

                        let clicked, cmds = play model [ key (KeyCode.Click(30, row "◇ Cell")) ]
                        Expect.isEmpty cmds "nothing sent"
                        Expect.equal clicked.Folds (Map.ofList [ rerun, Fold.Expanded ]) "expanded"
                        Expect.isNone clicked.Selection "not selecting"
                        Expect.stringContains (screen clicked) "r.exitCode" "its code"
                        let clicked = View.settle clicked

                        let row =
                            (screen clicked).Split('\n')
                            |> Array.findIndex (fun line -> line.Contains "◇ Cell")

                        let again, _ = play clicked [ key (KeyCode.Click(3, row)) ]
                        Expect.equal again.Folds (Map.ofList [ rerun, Fold.Collapsed ]) "collapsed"

                        let prompt = lines |> Array.findIndex (fun line -> line.StartsWith "┃ ›")
                        let blank = lines |> Array.findIndex (fun line -> line = "")

                        let nothing, _ =
                            play
                                model
                                [
                                    key (KeyCode.Click(5, prompt))
                                    key (KeyCode.Click(5, 0))
                                    key (KeyCode.Click(5, blank))
                                ]

                        Expect.isTrue nothing.Folds.IsEmpty "the prompt, the banner, a blank row"
                        let cellRow = lines |> Array.findIndex (fun line -> line.Contains "◇ Cell")
                        let selecting, _ = play model [ shiftUp; key (KeyCode.Click(5, cellRow)) ]
                        Expect.equal selecting.Selection (Some rerun) "while selecting, it selects too"

                        let wide = View.settle { model with Width = 130 }

                        let wideRow =
                            (screen wide).Split('\n')
                            |> Array.findIndex (fun line -> line.Contains "◇ Cell")

                        let side, _ = play wide [ key (KeyCode.Click(125, wideRow)) ]
                        Expect.isTrue side.Folds.IsEmpty "not the sidebar's columns"
                        let main, _ = play wide [ key (KeyCode.Click(10, wideRow)) ]
                        Expect.equal main.Folds (Map.ofList [ rerun, Fold.Expanded ]) "the main column's"
                    }

                    test "the items a turn shows, with ids that stay as it grows" {
                        let s, msgs = finishedTurn ()
                        let before, _ = play (App.init setup 80 24 start) msgs

                        let after, _ =
                            play
                                before
                                (s.Prompt "again"
                                 @ s.Boundary 1
                                 @ [ s.Reply(1, [ text "Once more."; cell "toolu_1" "await again()" ]) ])

                        let ids (model: Model) = App.items model |> List.map _.Id

                        Expect.equal
                            (ids before)
                            [
                                ItemId.Reply(1, 0)
                                ItemId.Call(1, "toolu_1")
                                ItemId.Call(1, "toolu_2")
                                ItemId.Call(1, "toolu_3")
                                ItemId.Call(1, "toolu_4")
                                ItemId.Ending 1
                            ]
                            "the first turn"

                        Expect.equal
                            (ids after)
                            (ids before @ [ ItemId.Reply(2, 0); ItemId.Call(2, "toolu_1") ])
                            "the next turn's added, the first's the same"
                    }
                ]

            testList
                "cards"
                [
                    test "a permission: once, this session, always, or deny; batched, oldest first" {
                        let model = Screens.grant 80 24
                        let session = model.Session.Value.Id

                        match App.cards model with
                        | [ Card.Grant first; Card.Grant second ] ->
                            Expect.equal first.Id (RequestId "g-1") "oldest first"
                            Expect.equal second.Id (RequestId "g-2") "then the host's"
                        | other -> failtest $"{other}"

                        let answered, cmds = play model [ key (KeyCode.Char "s") ]

                        match cmds with
                        | [ Cmd.AnswerGrant(RequestId "g-1", answer) ] ->
                            Expect.equal answer.Effect GrantEffect.Allow "allowed"
                            Expect.equal answer.Scope ScopeChoice.Session "for the session"
                        | other -> failtest $"{other}"

                        let _, again = play answered [ key (KeyCode.Char "s") ]
                        Expect.isEmpty again "an answer being sent is not sent twice"
                        Expect.stringContains (screen answered) "sending…" "shown as sending"

                        let granted: GrantNotice =
                            {
                                Seq = 9L
                                Event =
                                    GrantEvent.Granted
                                        {
                                            Id = GrantId "gr-1"
                                            Action = ActionName.create "shell.exec"
                                            Resource = "make deploy"
                                            Effect = GrantEffect.Allow
                                            Scope = GrantScope.Session session
                                            By = "user:local-os-user:alice"
                                            At = start
                                            Expires = None
                                            Reason = None
                                            Origin = GrantOrigin.Answer(RequestId "g-1")
                                        }
                            }

                        let model, _ = play answered [ Msg.Grant granted ]

                        match App.cards model with
                        | [ Card.Grant next ] ->
                            Expect.equal next.Id (RequestId "g-2") "the next one"
                            let choices = App.choices model (Card.Grant next) |> List.map (fun (k, _, _) -> k)
                            Expect.equal choices [ "y"; "a"; "n" ] "no session scope for a host-level request"
                        | other -> failtest $"{other}"

                        let _, cmds = play model [ key (KeyCode.Char "n") ]

                        match cmds with
                        | [ Cmd.AnswerGrant(RequestId "g-2", answer) ] ->
                            Expect.equal answer.Effect GrantEffect.Deny "denied"
                            Expect.equal answer.Scope ScopeChoice.Once "once"
                        | other -> failtest $"{other}"
                    }

                    test "a permission of another session is not shown" {
                        let model = Screens.finished 80 24
                        let model, _ = play model [ grantRequest 3L "g-9" (Some "other") "Run rm -rf" ]
                        Expect.isEmpty (App.cards model) "not this session's"
                    }

                    test "a permission of the session pending before the TUI knew the session shows once it does" {
                        let early, _ =
                            play (App.init setup 80 24 start) [ grantRequest 4L "g-5" (Some "s9") "Run make" ]

                        Expect.isEmpty (App.cards early) "not yet"

                        let info: SessionInfo =
                            {
                                Id = "s9"
                                Title = None
                                Environment = "env-1"
                                Workspace = setup.Workspace
                            }

                        let started, _ = play early [ Msg.Started info ]
                        Expect.equal (App.cards started |> List.map _.Id) [ "grant/g-5" ] "now"
                    }

                    test "a refused answer can be given again" {
                        let model = Screens.grant 80 24
                        let model, _ = play model [ key (KeyCode.Char "y") ]
                        let model, _ = play model [ Msg.AnswerFailed("grant/g-1", "unavailable") ]
                        let _, cmds = play model [ key (KeyCode.Char "y") ]
                        Expect.equal cmds.Length 1 "sent again"
                    }

                    test "a decision about a call in doubt: a letter or the selection answers it" {
                        let model = Screens.decision 80 30
                        let session = model.Session.Value.Id
                        let _, cmds = play model [ key (KeyCode.Char "r") ]

                        Expect.equal
                            cmds
                            [
                                Cmd.Answer(
                                    session,
                                    "tui/run1/answer/unknown-t1-s2-1",
                                    "unknown-t1-s2-1",
                                    Json.Object [ "option", Json.String "rerun" ]
                                )
                            ]
                            "rerun"

                        let _, cmds = play model [ key KeyCode.Right; key KeyCode.Enter ]

                        match cmds with
                        | [ Cmd.Answer(_, _, _, answer) ] ->
                            Expect.equal answer (Json.Object [ "option", Json.String "failed" ]) "the second option"
                        | other -> failtest $"{other}"
                    }

                    test "the agent's question is answered with the text typed" {
                        let model = Screens.question 80 24
                        let session = model.Session.Value.Id
                        let model, cmds = play model (typing "staging" @ [ key KeyCode.Enter ])

                        Expect.equal
                            cmds
                            [ Cmd.Answer(session, "tui/run1/answer/q-1-2", "q-1-2", Json.String "staging") ]
                            "answered"

                        Expect.isTrue (Editor.isEmpty model.Editor) "cleared"
                    }

                    testList
                        "decisions of the ledger (T301g)"
                        [
                            let opened (response: Lem.Ledger.Response) =
                                let s, model = ready ()

                                let model, _ =
                                    play
                                        model
                                        (s.Open(
                                            Script.decisionAsk
                                                "d-00000000000000c3"
                                                "Which ones?"
                                                response
                                                [ "a", "Alpha"; "b", "Beta" ]
                                                None
                                                None
                                        ))

                                model

                            let generation (model: Model) =
                                (model.Timeline.State.Requests |> List.exactlyOne).Seq

                            let digest (answer: Lem.Ledger.Answer) =
                                (Lem.Ledger.Sha256.ofText (
                                    Json.serializeCanonical (Lem.Ledger.Codecs.answer.Encode answer)
                                ))
                                    .Substring(0, 16)

                            let settled (model: Model) (answer: Lem.Ledger.Answer) =
                                Cmd.Settle(
                                    "decision/d-00000000000000c3",
                                    {
                                        Decision = Lem.Ledger.DecisionId "d-00000000000000c3"
                                        Answer = answer
                                        Note = None
                                        DraftRevision = 0
                                        Key = Some $"decision/d-00000000000000c3/{generation model}/{digest answer}"
                                    }
                                )

                            test "a card per response, with its keys" {
                                let keys response =
                                    let model = opened response

                                    match App.cards model with
                                    | [ Card.Ledger _ as card ] ->
                                        App.choices model card |> List.map (fun (k, _, _) -> k)
                                    | other -> failtest $"{other}"

                                Expect.equal (keys Lem.Ledger.Response.YesNo) [ "y"; "n"; "x" ] "yes or no"
                                Expect.equal (keys Lem.Ledger.Response.OneOf) [ "1"; "2"; "x" ] "one of"
                                Expect.equal (keys Lem.Ledger.Response.ManyOf) [ "1"; "2"; "s"; "x" ] "many of"
                                Expect.equal (keys Lem.Ledger.Response.Text) [] "text: the editor answers"
                                Expect.isTrue (App.typed (App.cards (opened Lem.Ledger.Response.Text)).Head) "typed"
                            }

                            test "keys send one ledger/settle with the answer, keyed by the request and its generation" {
                                let model = opened Lem.Ledger.Response.YesNo
                                let next, cmds = play model [ key (KeyCode.Char "n") ]
                                Expect.equal cmds [ settled model (Lem.Ledger.Answer.Confirm false) ] "no"
                                let _, again = play next [ key (KeyCode.Char "y") ]
                                Expect.isEmpty again "sent once"

                                let model = opened Lem.Ledger.Response.OneOf
                                let _, cmds = play model [ key (KeyCode.Char "2") ]

                                Expect.equal
                                    cmds
                                    [ settled model (Lem.Ledger.Answer.Choose(Lem.Ledger.Key "b")) ]
                                    "the second option"

                                let model = opened Lem.Ledger.Response.ManyOf
                                let marked, cmds = play model [ key (KeyCode.Char "2"); key (KeyCode.Char "1") ]
                                Expect.isEmpty cmds "marking sends nothing"

                                Expect.equal
                                    (App.marks marked "decision/d-00000000000000c3")
                                    (set [ "a"; "b" ])
                                    "both marked"

                                Expect.isEmpty (App.marks marked "decision/d-00000000000000c4") "only on their card"
                                let _, cmds = play marked [ key (KeyCode.Char "s") ]

                                Expect.equal
                                    cmds
                                    [
                                        settled
                                            model
                                            (Lem.Ledger.Answer.ChooseMany [ Lem.Ledger.Key "a"; Lem.Ledger.Key "b" ])
                                    ]
                                    "in the options' order"

                                let model = opened Lem.Ledger.Response.Text
                                let next, cmds = play model (typing "staging" @ [ key KeyCode.Enter ])
                                Expect.equal cmds [ settled model (Lem.Ledger.Answer.Text "staging") ] "the text typed"
                                Expect.isTrue (Editor.isEmpty next.Editor) "cleared"
                            }

                            test
                                "the card asks for its decision's drafted why once, shows it, and adopts it with the settlement" {
                                let s, model = ready ()

                                let model, cmds =
                                    play
                                        model
                                        (s.Open(
                                            Script.decisionAsk
                                                "d-00000000000000c3"
                                                "Which ones?"
                                                Lem.Ledger.Response.YesNo
                                                []
                                                None
                                                None
                                        ))

                                let card = $"decision/d-00000000000000c3/{generation model}"

                                Expect.contains
                                    cmds
                                    (Cmd.GetDraft(card, Lem.Ledger.DecisionId "d-00000000000000c3"))
                                    "asks for the draft"

                                let keys (model: Model) =
                                    App.choices model (App.cards model).Head |> List.map (fun (k, _, _) -> k)

                                Expect.equal (keys model) [ "y"; "n"; "x" ] "no draft yet: nothing to adopt"

                                let draft: Lem.Ledger.DraftedWhy =
                                    {
                                        Generation = 2
                                        Text = "Beta is cheaper."
                                        By = "user:alice"
                                    }

                                let drafted, again = play model [ Msg.Drafted(card, Some draft) ]
                                Expect.isEmpty again "asked once"
                                Expect.equal (keys drafted) [ "y"; "n"; "a"; "x" ] "adopt"
                                let screen = Frame.text (View.view drafted)
                                Expect.stringContains screen "Drafted why 2" "the draft's generation"
                                Expect.stringContains screen "Beta is cheaper." "its text"

                                let _, cmds = play drafted [ key (KeyCode.Char "y") ]

                                match cmds with
                                | [ Cmd.Settle(_, settle) ] -> Expect.equal settle.DraftRevision 0 "not adopted"
                                | other -> failtest $"{other}"

                                let adopting, cmds = play drafted [ key (KeyCode.Char "a") ]
                                Expect.isEmpty cmds "adopting sends nothing"
                                Expect.stringContains (Frame.text (View.view adopting)) "(adopted)" "marked"
                                let _, cmds = play adopting [ key (KeyCode.Char "y") ]

                                match cmds with
                                | [ Cmd.Settle(_, settle) ] -> Expect.equal settle.DraftRevision 2 "adopted"
                                | other -> failtest $"{other}"
                            }

                            test "a discard key pressed twice in a row sends ledger/discard" {
                                let model = opened Lem.Ledger.Response.OneOf
                                let armed, cmds = play model [ key (KeyCode.Char "x") ]
                                Expect.isEmpty cmds "once: nothing sent"

                                Expect.stringContains
                                    (Frame.text (View.view armed))
                                    "press x again to discard"
                                    "the card says how to confirm"

                                let _, cmds = play armed [ key KeyCode.Right; key (KeyCode.Char "x") ]
                                Expect.isEmpty cmds "another key in between takes it back"
                                let _, cmds = play armed [ key (KeyCode.Char "x") ]

                                let discarded =
                                    Cmd.Discard(
                                        "decision/d-00000000000000c3",
                                        {
                                            Decision = Lem.Ledger.DecisionId "d-00000000000000c3"
                                            Key = Some $"decision/d-00000000000000c3/{generation model}/discard"
                                        }
                                    )

                                Expect.equal cmds [ discarded ] "x"
                                let model = opened Lem.Ledger.Response.Text
                                let _, cmds = play model [ ctrl 'x' ]
                                Expect.isEmpty cmds "Ctrl+X once: nothing sent"
                                let _, cmds = play model [ ctrl 'x'; ctrl 'x' ]
                                Expect.equal cmds [ discarded ] "Ctrl+X twice on a decision that takes text"
                            }

                            test "the agent's question as a decision is answered from its card, the question shown once" {
                                let model = Screens.ledgerQuestion 120 30
                                let screen = Frame.text (View.view model)

                                Expect.equal
                                    (screen.Split("Deploy to staging or production?").Length - 1)
                                    1
                                    "the reply's text, once"

                                let _, cmds = play model (typing "staging" @ [ key KeyCode.Enter ])

                                match cmds with
                                | [ Cmd.Settle("decision/d-00000000000000a1", settle) ] ->
                                    Expect.equal settle.Answer (Lem.Ledger.Answer.Text "staging") "the text"
                                    Expect.equal settle.DraftRevision 0 "no draft"
                                | other -> failtest $"{other}"
                            }

                            test
                                "an answer the host refused can be corrected: another answer, another key; the same one, the same key" {
                                let model = opened Lem.Ledger.Response.YesNo
                                let sent, first = play model [ key (KeyCode.Char "n") ]
                                Expect.equal first [ settled model (Lem.Ledger.Answer.Confirm false) ] "no"

                                let refused, _ =
                                    play sent [ Msg.AnswerFailed("decision/d-00000000000000c3", "invalid answer") ]

                                let _, corrected = play refused [ key (KeyCode.Char "y") ]
                                Expect.equal corrected [ settled model (Lem.Ledger.Answer.Confirm true) ] "yes, sent"
                                Expect.notEqual corrected first "under its own key"
                                let _, again = play refused [ key (KeyCode.Char "n") ]
                                Expect.equal again first "the same answer again: the same key, settled once"
                            }

                            test "marks belong to their card: a card that went away leaves none on the next" {
                                let s, model = ready ()

                                let ask (id: string) =
                                    Script.decisionAsk
                                        id
                                        "Which ones?"
                                        Lem.Ledger.Response.ManyOf
                                        [ "a", "Alpha"; "b", "Beta" ]
                                        None
                                        None

                                let model, _ = play model (s.Open(ask "d-00000000000000d1"))
                                let model, _ = play model [ key (KeyCode.Char "1") ]
                                // Settled elsewhere: the request goes away without this TUI sending anything.
                                let model, _ =
                                    play
                                        model
                                        (s.Send(
                                            Command.CancelRequest("decision/d-00000000000000d1", "settled elsewhere")
                                        ))

                                let model, _ = play model (s.Open(ask "d-00000000000000d2"))

                                match App.cards model with
                                | [ card ] ->
                                    Expect.equal card.Id "decision/d-00000000000000d2" "the next card"

                                    Expect.isFalse
                                        (App.choices model card
                                         |> List.exists (fun (_, label, _) -> label.StartsWith "[x]"))
                                        "nothing marked"
                                | other -> failtest $"{other}"
                            }

                            test "a cell's decision shows its context and the selected option's body" {
                                let s, model = ready ()

                                let spec =
                                    Script.decisionAsk
                                        "d-00000000000000e1"
                                        "Which cache?"
                                        Lem.Ledger.Response.OneOf
                                        [ "redis", "Redis"; "memory", "Memory" ]
                                        (Some "The billing service retries **every** call.")
                                        None

                                let ask =
                                    match Lem.Ledger.DecisionRequest.payload.Decode spec.Payload with
                                    | Ok ask -> ask
                                    | Error e -> failtest $"{e}"

                                let withBody =
                                    { spec with
                                        Payload =
                                            Lem.Ledger.DecisionRequest.payload.Encode
                                                { ask with
                                                    Options =
                                                        ask.Options
                                                        |> List.map (fun o ->
                                                            { o with
                                                                Body = Some("Body of " + o.Title)
                                                            })
                                                }
                                    }

                                let model, _ = play model (s.Open withBody)
                                let screen = Frame.text (View.view model)
                                Expect.stringContains screen "retries" "the context"
                                Expect.stringContains screen "Body of Redis" "the selected option's body"
                                let model, _ = play model [ key KeyCode.Right ]

                                Expect.stringContains
                                    (Frame.text (View.view model))
                                    "Body of Memory"
                                    "follows the selection"
                            }

                            test "a viewer sees the decision under the others" {
                                let model = opened Lem.Ledger.Response.OneOf

                                let viewer =
                                    { model with
                                        Setup = { model.Setup with Owner = false }
                                    }

                                Expect.isEmpty (App.cards viewer) "no card"

                                Expect.equal
                                    (App.others viewer |> List.map _.Request.Id)
                                    [ "decision/d-00000000000000c3" ]
                                    "waiting for another client"

                                let _, cmds = play viewer [ key (KeyCode.Char "1") ]

                                Expect.isFalse
                                    (cmds |> List.exists (fun c -> c.ToString().StartsWith "settle"))
                                    "no settle"

                                Expect.stringContains (Frame.text (View.view viewer)) "Which ones?" "shown"
                            }
                        ]

                    test "a key that answers nothing on a card does nothing" {
                        let model = Screens.grant 80 24
                        let next, cmds = play model (typing "zq")
                        Expect.isEmpty cmds "nothing"
                        Expect.isTrue (Editor.isEmpty next.Editor) "not typed into the prompt"
                    }
                ]

            testList
                "streams"
                [
                    test "what the model writes shows until its reply is recorded" {
                        let s, model = ready ()
                        let model, _ = play model (s.Prompt "summarize")
                        let turn = s.Running

                        let model, _ =
                            play
                                model
                                [
                                    Msg.Streaming(turn, true, "The change ", None)
                                    Msg.Streaming(turn, false, "touches 14 files.", None)
                                ]

                        Expect.stringContains (screen model) "The change touches 14 files." "streamed"

                        let model, _ =
                            play model [ s.Reply(1, [ text "The change touches 14 files, all in billing." ]) ]

                        Expect.isNone model.Streaming "replaced by the reply"
                        Expect.stringContains (screen model) "all in billing." "the recorded reply"
                    }

                    test "a compaction's streamed summary gives way to its activity line" {
                        let s, model = ready ()
                        let model, _ = play model (s.Prompt "summarize")
                        let turn = s.Running

                        let model, _ =
                            play model [ Msg.Streaming(turn, true, "Summary: the change ", None) ]

                        Expect.isSome model.Streaming "streamed"
                        let model, _ = play model [ s.Collapse(s.Seq, "Summary: the change is small.") ]
                        Expect.isNone model.Streaming "replaced by the collapse"
                        Expect.stringContains (screen model) "Compact" "the activity line"
                    }

                    test "a snapshot replaces earlier events" {
                        let s, model = ready ()

                        let model, _ =
                            play model [ Msg.Session(Lem.Store.Feed.Reset { Seq = s.Seq; State = s.State }) ]

                        Expect.equal model.Timeline.ResetAt (Some s.Seq) "reset"
                        Expect.stringContains (screen model) "earlier events" "said so"
                    }

                    test "events arrive once: a replay after a reconnect changes nothing" {
                        let s, msgs = finishedTurn ()
                        let once, _ = play (App.init setup 80 24 start) msgs
                        let twice, _ = play once msgs
                        Expect.equal twice.Timeline once.Timeline "the same"
                        ignore s
                    }

                    test "the screen follows the terminal's size" {
                        let _, model = ready ()
                        let model, _ = play model [ Msg.Resized(50, 10) ]
                        let frame = View.view model
                        Expect.equal (frame.Width, frame.Height) (50, 10) "resized"
                        Expect.equal frame.Rows.Length 10 "every row"

                        Expect.isTrue
                            (frame.Rows |> List.forall (fun row -> Row.width row <= 50))
                            "no row wider than the screen"
                    }
                ]

            testList
                "start screen"
                [
                    test "a session without turns shows the name in blocks; the first prompt the transcript" {
                        let model = Screens.fresh 80 24
                        Expect.isTrue (View.isStart model) "the start screen"
                        Expect.stringContains (screen model) "█" "the wordmark"
                        let s = Session "01JD2W7Z9Q0000000000000009"
                        let model, _ = play model (s.Start None @ s.Prompt "hello")
                        Expect.isFalse (View.isStart model) "a turn"
                        Expect.stringContains (screen model) "┃ hello" "the transcript"
                    }

                    test "a workflow started on the start screen shows the runs panel" {
                        let model = Screens.fresh 80 24
                        let model, _ = play model [ Msg.WorkflowStarted("run-1", "greet") ]
                        Expect.isFalse (View.isStart model) "the runs panel, not the start screen"
                        Expect.stringContains (screen model) "▸ run-1" "the run's timeline"
                    }

                    test "a permission waiting shows the usual screen" {
                        Expect.isFalse (View.isStart (Screens.grant 80 24)) "the card"
                    }

                    test "the wordmark: five rows as wide as it says" {
                        let rows = Wordmark.draw Style.plain Style.bold "lem"
                        Expect.equal rows.Length Wordmark.Height "rows"
                        Expect.equal (rows |> List.map Row.width |> List.max) (Wordmark.width "lem") "width"
                        Expect.equal (Wordmark.width "ab") 9 "two glyphs and a gap"
                    }
                ]

            testList
                "commands"
                [
                    test "a `/` prompt names a command, with what follows it" {
                        match Commands.parse Commands.all "/model anthropic/claude-opus-5-5" with
                        | Some(Ok(command, argument)) ->
                            Expect.equal command.Action CommandAction.Model "the command"
                            Expect.equal argument "anthropic/claude-opus-5-5" "its argument"
                        | other -> failtest $"{other}"

                        Expect.equal (Commands.parse Commands.all "hello") None "not a command"
                        Expect.equal (Commands.parse Commands.all "//path") None "an escaped slash"
                        Expect.equal (Commands.parse Commands.all "/nope") (Some(Error "/nope")) "unknown"
                    }

                    test "the palette's search: letters in order, names first" {
                        Expect.equal
                            (Commands.search "ses" Commands.all |> List.map _.Name |> List.head)
                            "sessions"
                            "sessions"

                        Expect.equal (Commands.search "xyz" Commands.all) [] "nothing"
                        Expect.equal (Commands.score "nw" "new") (Some 2) "apart"
                    }

                    test "Ctrl+P opens the palette; typing filters; Enter runs; Esc closes" {
                        let _, model = ready ()
                        let model, _ = play model [ ctrl 'p' ]
                        Expect.isSome model.Palette "open"
                        let model, _ = play model (typing "det")

                        Expect.equal
                            (Palette.shown model.Palette.Value |> List.map _.Label |> List.head)
                            "/detail"
                            "filtered"

                        let model, cmds = play model [ key KeyCode.Enter ]
                        Expect.isNone model.Palette "closed"
                        Expect.equal model.Verbosity Verbosity.Verbose "ran /detail"
                        Expect.equal cmds [] "nothing sent"
                        let model, _ = play model [ ctrl 'p'; key KeyCode.Escape ]
                        Expect.isNone model.Palette "Esc closes"
                    }

                    test "/model sends an override and shows the model" {
                        let s, model = ready ()
                        let model, cmds = play model (typing "/model openai/gpt-6" @ [ key KeyCode.Enter ])

                        Expect.equal
                            cmds
                            [
                                Cmd.Override(
                                    s.Id,
                                    "tui/run1/model/1",
                                    [ "model.role.main", Lem.Contracts.Json.String "openai/gpt-6" ]
                                )
                            ]
                            "the override"

                        Expect.equal model.Setup.Model (Some "openai/gpt-6") "shown"
                        Expect.isTrue (Editor.isEmpty model.Editor) "the prompt is cleared"
                    }

                    test "/workflow lists the catalog, starts one by name with its inputs, and says what is missing" {
                        let _, model = ready ()

                        let greet: WorkflowChoice =
                            {
                                Name = "greet"
                                Description = "Says hello"
                                Inputs =
                                    [
                                        input "who" "string" None
                                        input "times" "integer" (Some(Lem.Contracts.Json.int 1))
                                    ]
                                Command = true
                            }

                        let model, _ = App.update (Msg.Workflows [ greet ]) model
                        let picked, _ = play model (typing "/workflow" @ [ key KeyCode.Enter ])
                        Expect.isSome picked.Palette "a picker of workflows"

                        let model, cmds =
                            play model (typing "/workflow greet who=world times=2" @ [ key KeyCode.Enter ])

                        Expect.equal
                            cmds
                            [
                                Cmd.StartWorkflow(
                                    (model.Session |> Option.map _.Id),
                                    "tui/run1/workflow/1",
                                    "greet",
                                    Lem.Contracts.Json.Object
                                        [ "who", Lem.Contracts.Json.String "world"; "times", Lem.Contracts.Json.int 2 ]
                                )
                            ]
                            "started by name, inputs as JSON or text"

                        let _, cmds = play model (typing "/workflow greet times=2" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [] "nothing started without its required input"

                        // Its own command (`command: true`).
                        let _, cmds = play model (typing "/greet who=you" @ [ key KeyCode.Enter ])

                        Expect.equal
                            cmds
                            [
                                Cmd.StartWorkflow(
                                    (model.Session |> Option.map _.Id),
                                    "tui/run1/workflow/2",
                                    "greet",
                                    Lem.Contracts.Json.Object [ "who", Lem.Contracts.Json.String "you" ]
                                )
                            ]
                            "/greet"
                    }

                    test "picking a workflow opens a form for its inputs: defaults filled in, checked as typed" {
                        let _, model = ready ()

                        let deploy: WorkflowChoice =
                            {
                                Name = "deploy"
                                Description = "Ships it"
                                Inputs =
                                    [
                                        input "target" "string" None
                                        input "replicas" "integer" (Some(Lem.Contracts.Json.int 2))
                                        input "dry" "boolean" (Some(Lem.Contracts.Json.Bool true))
                                        input "labels" "object" (Some(Lem.Contracts.Json.Object []))
                                    ]
                                Command = true
                            }

                        let model, _ = App.update (Msg.Workflows [ deploy ]) model
                        let model, _ = play model (typing "/workflow" @ [ key KeyCode.Enter ])
                        let model, cmds = play model [ key KeyCode.Enter ]
                        Expect.equal cmds [] "nothing started yet"

                        let form =
                            match model.Form with
                            | Some form -> form
                            | None -> failtest "no form"

                        Expect.equal
                            (form.Fields |> List.map _.Editor.Text)
                            [ ""; "2"; "true"; "{}" ]
                            "one field per input, defaults filled in"

                        // Enter with the required field empty goes to it and says so.
                        let model, cmds = play model [ key KeyCode.Enter ]
                        Expect.equal cmds [] "not started"

                        Expect.equal
                            (model.Notice |> Option.map _.Text)
                            (Some "target: required")
                            "says what is missing"

                        // Spaces alone are not a value for a required input.
                        let spaces, _ = play model (typing "  ")

                        Expect.equal
                            (spaces.Form.Value.Fields |> List.map WorkflowForm.value |> List.head)
                            (Error "required")
                            "spaces are empty"

                        // A number field takes only numbers.
                        let model, _ =
                            play model (typing "prod" @ [ key KeyCode.Tab; key KeyCode.Backspace ] @ typing "x")

                        Expect.equal
                            (model.Form.Value.Fields |> List.map WorkflowForm.value |> List.item 1)
                            (Error "not a whole number")
                            "checked as typed"

                        let model, cmds = play model [ key KeyCode.Enter ]
                        Expect.equal cmds [] "not started with a wrong value"
                        Expect.equal model.Form.Value.Selected 1 "the wrong field selected"

                        // A boolean switches with Space; JSON is checked as its type.
                        let model, _ =
                            play
                                model
                                ([ key KeyCode.Backspace ]
                                 @ typing "3"
                                 @ [
                                     key KeyCode.Tab
                                     key (KeyCode.Char " ")
                                     key KeyCode.Tab
                                     key KeyCode.Backspace
                                 ]
                                 @ typing "\"team\":")

                        Expect.equal
                            (model.Form.Value.Fields |> List.map WorkflowForm.value |> List.item 3)
                            (Error "not JSON")
                            "not an object yet"

                        let model, _ = play model (typing "\"web\"}")

                        let model, cmds = play model [ key KeyCode.Enter ]
                        Expect.isNone model.Form "closed"

                        Expect.equal
                            cmds
                            [
                                Cmd.StartWorkflow(
                                    (model.Session |> Option.map _.Id),
                                    "tui/run1/workflow/1",
                                    "deploy",
                                    Lem.Contracts.Json.Object
                                        [
                                            "target", Lem.Contracts.Json.String "prod"
                                            "replicas", Lem.Contracts.Json.int 3
                                            "dry", Lem.Contracts.Json.Bool false
                                            "labels",
                                            Lem.Contracts.Json.Object [ "team", Lem.Contracts.Json.String "web" ]
                                        ]
                                )
                            ]
                            "started with the values typed (defaults left to the host)"

                        // Its own command without inputs opens the form too; Esc closes it.
                        let model, _ = play model (typing "/deploy" @ [ key KeyCode.Enter ])
                        Expect.isSome model.Form "/deploy opens the form"
                        let model, _ = play model [ key KeyCode.Escape ]
                        Expect.isNone model.Form "Esc closes it"

                        // Defaults left as they are stay the host's to fill.
                        let model, _ = play model (typing "/deploy" @ [ key KeyCode.Enter ] @ typing "dev")
                        let _, cmds = play model [ key KeyCode.Enter ]

                        Expect.equal
                            cmds
                            [
                                Cmd.StartWorkflow(
                                    (model.Session |> Option.map _.Id),
                                    "tui/run1/workflow/2",
                                    "deploy",
                                    Lem.Contracts.Json.Object [ "target", Lem.Contracts.Json.String "dev" ]
                                )
                            ]
                            "only what was changed"
                    }

                    test "a workflow started here opens in the runs panel; its steps make no notices" {
                        let _, model = ready ()
                        let model, cmds = App.update (Msg.WorkflowStarted("run-1", "greet")) model
                        Expect.equal (model.RunsPanel |> Option.bind _.Open) (Some "run-1") "its timeline"
                        Expect.equal cmds [ Cmd.ListRuns ] "the runs asked for again"

                        let spec: Lem.Runs.RunSpec =
                            {
                                Id = "run-1"
                                Kind = "workflow"
                                Title = "greet"
                                Input = Lem.Contracts.Json.Null
                                Budget =
                                    {
                                        Usd = None
                                        Tokens = None
                                        Steps = None
                                        WallSeconds = None
                                    }
                                Parent = None
                                Depth = 0
                                MaxDepth = 4
                            }

                        let at = Lem.Machines.Attribution.system "tests"

                        let events =
                            [
                                Lem.Runs.Event.Created(spec, at, 1L)
                                Lem.Runs.Event.StepStarted(
                                    {
                                        Id = "say"
                                        Parent = None
                                        Kind = "run"
                                        Label = "say"
                                        Input = ""
                                        Reserve = Lem.Runs.Spend.zero
                                    },
                                    1,
                                    2L
                                )
                                Lem.Runs.Event.StepEnded("say", Lem.Runs.StepOutcome.Done Lem.Contracts.Json.Null, 3L)
                            ]

                        let folded =
                            events
                            |> List.scan Lem.Runs.Run.evolve Lem.Runs.Run.initial
                            |> List.tail
                            |> List.mapi (fun i state -> Lem.Store.Feed.Reset { Seq = int64 (i + 1); State = state })
                            |> List.fold (fun (m: Model) item -> fst (App.update (Msg.Run("run-1", item)) m)) model

                        Expect.isNone folded.Notice "no notices"
                        Expect.equal (App.runRows folded |> List.map _.Step) [ "say" ] "its step in the panel"
                    }

                    test "/goal starts a goal with its check; without one it says how" {
                        let _, model = ready ()

                        let model, cmds =
                            play model (typing "/goal make the tests pass -- dotnet test" @ [ key KeyCode.Enter ])

                        Expect.equal
                            cmds
                            [
                                Cmd.StartGoal(
                                    model.Session |> Option.map _.Id,
                                    "tui/run1/goal/1",
                                    "make the tests pass",
                                    "dotnet test"
                                )
                            ]
                            "the goal"

                        Expect.isTrue (Editor.isEmpty model.Editor) "the prompt is cleared"
                        let _, cmds = play model (typing "/goal no check" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [] "nothing sent"
                    }

                    test "pins show as activity lines, and /context lists them with their cost (T201c)" {
                        let s, model = ready ()

                        let model, _ =
                            play
                                model
                                [
                                    yield! s.Prompt "keep the plan in view"
                                    yield! s.Boundary 1
                                    s.Pin(
                                        "goal",
                                        Lem.Prompt.Pin.Value [ Lem.Prompt.Piece.Text(String.replicate 40 "ship ") ]
                                    )
                                    s.Pin("plan", Lem.Prompt.Pin.File("plan.md", [ Lem.Models.LineRange.create 1 20 ]))
                                    s.Pin("old", Lem.Prompt.Pin.Value [ Lem.Prompt.Piece.Text "x" ])
                                    s.Unpin "old"
                                ]

                        let goalTokens = Lem.Prompt.Tokens.ofChars 200
                        let shown = screen model
                        Expect.stringContains shown "Pin" "the activity line"
                        Expect.stringContains shown "plan: plan.md:1-20 (live)" "a file pin"
                        Expect.stringContains shown "Unpin" "an unpin"

                        Expect.equal
                            (Timeline.pins model.Timeline)
                            [ $"goal (≈{goalTokens} tokens)"; "plan: plan.md:1-20 (live)" ]
                            "what is pinned now"

                        let model, _ = play model (typing "/context" @ [ key KeyCode.Enter ])

                        match model.Notice with
                        | Some notice ->
                            Expect.stringContains
                                notice.Text
                                $"pinned: goal (≈{goalTokens} tokens), plan: plan.md:1-20 (live)"
                                "the pins"
                        | None -> failtest "no notice"
                    }

                    test "/theme with and without a name" {
                        let _, model = ready ()
                        let model, _ = play model (typing "/theme light" @ [ key KeyCode.Enter ])
                        Expect.equal model.Setup.Theme ThemeChoice.Light "set"
                        let model, _ = play model (typing "/theme" @ [ key KeyCode.Enter ])
                        Expect.equal (model.Palette |> Option.map _.Title) (Some "Theme") "a picker"
                        let model, _ = play model (typing "ansi" @ [ key KeyCode.Enter ])
                        Expect.equal model.Setup.Theme ThemeChoice.Ansi16 "picked"
                    }

                    test "/new leaves the session; /sessions picks another" {
                        let _, model = ready ()
                        let model, cmds = play model (typing "/new" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [ Cmd.NewSession ] "a new session"
                        Expect.isNone model.Session "left"
                        Expect.equal model.Timeline Timeline.empty "nothing of the old one"

                        let model, cmds = play model (typing "/sessions" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [ Cmd.ListSessions ] "asked for the list"

                        let sessions: SessionInfo list =
                            [
                                {
                                    Id = "s-old"
                                    Title = Some "billing"
                                    Environment = "env-1"
                                    Workspace = setup.Workspace
                                }
                                {
                                    Id = "s-new"
                                    Title = None
                                    Environment = "env-2"
                                    Workspace = setup.Workspace
                                }
                            ]

                        let model, _ = play model [ Msg.Sessions sessions ]

                        Expect.equal
                            (Palette.shown model.Palette.Value |> List.map _.Label)
                            [ "s-new"; "billing" ]
                            "newest first"

                        let _, cmds = play model (typing "bill" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [ Cmd.OpenSession "s-old" ] "opened"
                    }

                    test "Shift+Tab and /approvals switch auto approvals; the host's answer shows" {
                        let s, model = ready ()

                        let _, cmds =
                            play
                                model
                                [
                                    Msg.Key
                                        { Keys.key KeyCode.Tab with
                                            Shift = true
                                        }
                                ]

                        Expect.equal cmds [ Cmd.SetApprovals(s.Id, "auto") ] "on: nothing said yet, so it asks"

                        let auto: ApprovalsInfo =
                            {
                                Mode = "auto"
                                Configured = "ask"
                                Sandbox = None
                                Reason = "a person turned them on"
                            }

                        let model, _ = play model [ Msg.Approvals(auto, true) ]
                        Expect.equal model.Approvals (Some auto) "kept"
                        Expect.stringContains (screen model) "approvals: auto · unsandboxed" "the footer"

                        Expect.stringContains
                            (screen model)
                            "commands run unasked with your rights"
                            "what it means without a sandbox, once"

                        let confinedAuto =
                            { auto with
                                Sandbox = Some "bubblewrap"
                            }

                        let sandboxed, _ = play model [ Msg.Approvals(confinedAuto, true) ]
                        Expect.isFalse ((screen sandboxed).Contains "unsandboxed") "a sandbox confines them"
                        Expect.stringContains (screen sandboxed) "confined by bubblewrap" "the note says so"

                        let _, cmds =
                            play
                                model
                                [
                                    Msg.Key
                                        { Keys.key KeyCode.Tab with
                                            Shift = true
                                        }
                                ]

                        Expect.equal cmds [ Cmd.SetApprovals(s.Id, "ask") ] "off"

                        let _, cmds = play model (typing "/approvals ask" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [ Cmd.SetApprovals(s.Id, "ask") ] "/approvals ask"
                        let _, cmds = play model (typing "/approvals" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [ Cmd.SetApprovals(s.Id, "ask") ] "/approvals switches"
                        let model, cmds = play model (typing "/approvals sure" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [] "nothing sent"
                        Expect.stringContains (screen model) "no approval mode sure" "said so"

                        // Refused (no sandbox, policy): the host's reason shows.
                        let model, _ =
                            play model [ Msg.Sent("approvals", Error "invalid: auto approvals need a sandbox driver") ]

                        Expect.stringContains (screen model) "auto approvals need a sandbox" "why"
                    }

                    test "/yolo and /approvals yolo switch to yolo approvals; Shift+Tab goes back to asking" {
                        let s, model = ready ()

                        let _, cmds = play model (typing "/yolo" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [ Cmd.SetApprovals(s.Id, "yolo") ] "/yolo"
                        let _, cmds = play model (typing "/approvals yolo" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [ Cmd.SetApprovals(s.Id, "yolo") ] "/approvals yolo"

                        let yolo: ApprovalsInfo =
                            {
                                Mode = "yolo"
                                Configured = "ask"
                                Sandbox = None
                                Reason = "a person turned yolo on"
                            }

                        let model, _ = play model [ Msg.Approvals(yolo, true) ]
                        Expect.stringContains (screen model) "approvals: yolo · unsandboxed" "the footer"

                        Expect.stringContains
                            (screen model)
                            "everything runs unasked with your rights"
                            "what it means without a sandbox, once"

                        let _, cmds =
                            play
                                model
                                [
                                    Msg.Key
                                        { Keys.key KeyCode.Tab with
                                            Shift = true
                                        }
                                ]

                        Expect.equal
                            cmds
                            [ Cmd.SetApprovals(s.Id, "ask") ]
                            "Shift+Tab never lands on yolo, and leaves it"
                    }


                    test "the mode is asked for with the environment, and again when a grant of auto approvals changes" {
                        let s, _ = ready ()

                        let info: SessionInfo =
                            {
                                Id = s.Id
                                Title = None
                                Environment = "env-1"
                                Workspace = setup.Workspace
                            }

                        let model, cmds =
                            play (App.init setup 80 24 start) [ Msg.Started info; Msg.Env confined ]

                        Expect.equal
                            cmds
                            [ Cmd.ListAgents s.Id; Cmd.ListWorkflows; Cmd.ListRuns; Cmd.Approvals s.Id ]
                            "the session's agents and the workflows, and the mode with the environment"

                        let granted: Grant =
                            {
                                Id = GrantId "g1"
                                Action = ActionName.create "approvals.auto"
                                Resource = "*"
                                Effect = GrantEffect.Allow
                                Scope = GrantScope.Session s.Id
                                By = "user:local-os-user:alice"
                                At = start
                                Expires = None
                                Reason = None
                                Origin = GrantOrigin.Direct "tui"
                            }

                        let notice (seq: int64) (event: GrantEvent) : Msg = Msg.Grant { Seq = seq; Event = event }
                        let model, cmds = play model [ notice 1L (GrantEvent.Granted granted) ]
                        Expect.equal cmds [ Cmd.Approvals s.Id ] "a grant of auto approvals"

                        let model, cmds =
                            play
                                model
                                [
                                    notice
                                        2L
                                        (GrantEvent.Revoked
                                            {
                                                Grant = GrantId "g1"
                                                By = "user:local-os-user:alice"
                                                At = start
                                                Reason = None
                                            })
                                ]

                        Expect.equal cmds [ Cmd.Approvals s.Id ] "a revocation"

                        let _, cmds =
                            play
                                model
                                [
                                    notice
                                        3L
                                        (GrantEvent.Granted
                                            { granted with
                                                Id = GrantId "g2"
                                                Action = ActionName.create "shell.exec"
                                            })
                                ]

                        Expect.equal cmds [] "other grants"
                    }

                    test "Tab completes a command; an unknown one says so" {
                        let _, model = ready ()
                        let model, _ = play model (typing "/se" @ [ key KeyCode.Tab ])
                        Expect.equal model.Editor.Text "/sessions " "completed"
                        let _, model = ready ()
                        let model, cmds = play model (typing "/zzz" @ [ key KeyCode.Enter ])
                        Expect.equal cmds [] "nothing sent to the agent"
                        Expect.stringContains (screen model) "no command /zzz" "said so"
                    }
                ]

            testList
                "questions"
                [
                    let items (model: Model) =
                        Timeline.blocks model.Timeline
                        |> List.rev
                        |> List.pick (fun block ->
                            match block with
                            | Block.Turn turn -> Some turn.Items
                            | _ -> None)

                    let count (needle: string) (haystack: string) = haystack.Split(needle).Length - 1

                    test "a question that repeats the reply shows once" {
                        let model = Screens.question 120 30
                        let screen = Frame.text (View.view model)
                        Expect.equal (count "Deploy to staging or production?" screen) 1 "once"
                        Expect.isFalse (screen.Contains "The agent asks") "no generic title"
                    }

                    test "a reply without an action that another reply followed is superseded" {
                        let model = Screens.question 80 24

                        Expect.equal
                            (items model
                             |> List.choose (fun item ->
                                 match item with
                                 | TurnItem.Said text -> Some("said " + text)
                                 | TurnItem.Superseded text -> Some("superseded " + text)
                                 | _ -> None))
                            [
                                "superseded Sure, which environment should I deploy to?"
                                "said I can deploy now. Deploy to staging or production?"
                            ]
                            "the draft, then the reply"
                    }

                    test "a reply whose action returned is never superseded" {
                        let s, model = ready ()
                        let model, _ = play model (s.Prompt "check it")
                        let model, _ = play model (s.Boundary 1)

                        let model, _ =
                            play
                                model
                                [
                                    s.Reply(1, [ text "Looking."; cell "toolu_1" "await check()" ])
                                    s.Receipt(1, "toolu_1", "cell", "ok")
                                    s.Reply(2, [ text "It works." ])
                                ]

                        let model, _ = play model (s.Boundary 3)
                        let model, _ = play model [ s.Reply(3, [ text "Anything else?" ]) ]

                        Expect.equal
                            (items model
                             |> List.choose (fun item ->
                                 match item with
                                 | TurnItem.Said text -> Some("said " + text)
                                 | TurnItem.Superseded text -> Some("superseded " + text)
                                 | _ -> None))
                            [ "said Looking."; "superseded It works."; "said Anything else?" ]
                            "only the reply without an action"
                    }

                    test "quiet still shows the question where it was asked" {
                        let model =
                            { Screens.question 120 30 with
                                Verbosity = Verbosity.Quiet
                            }

                        let screen = Frame.text (View.view model)
                        Expect.equal (count "Deploy to staging or production?" screen) 1 "once"
                    }
                ]

            test "the runs panel: /runs lists runs, Enter follows one, its steps' controls send run commands" {
                let _, model = ready ()
                let model, cmds = play model (typing "/runs" @ [ key KeyCode.Enter ])
                Expect.isSome model.RunsPanel "open"
                Expect.contains cmds Cmd.ListRuns "asks for the runs"

                let model, _ =
                    play model [ Msg.RunList [ RunListItem.create "wf-1" "workflow" "fix-ci" ] ]

                let model, cmds = play model [ key KeyCode.Enter ]
                Expect.equal (model.RunsPanel |> Option.bind _.Open) (Some "wf-1") "its timeline"
                Expect.contains cmds (Cmd.FollowRun "wf-1") "follows it"
                Expect.isTrue (model.Runs.ContainsKey "wf-1") "followed"

                let root, _ = Screens.runStates model.Now
                let root = { root with Id = "wf-1" }

                let model, _ =
                    play model [ Msg.Run("wf-1", Lem.Store.Feed.Reset { Seq = 1L; State = root }) ]

                Expect.equal (App.runRows model |> List.map _.Step) [ "logs"; "rerun"; "fix"; "approve" ] "its rows"

                let _, cmds = play model [ key (KeyCode.Char "p") ]

                Expect.exists
                    cmds
                    (fun c ->
                        match c with
                        | Cmd.ControlRun("wf-1", "pause", _) -> true
                        | _ -> false)
                    "p pauses"

                // The gate: three rows down; y approves it.
                let model, _ = play model [ key KeyCode.Down; key KeyCode.Down; key KeyCode.Down ]
                let _, cmds = play model [ key (KeyCode.Char "y") ]
                Expect.contains cmds (Cmd.AnswerRun("wf-1", Some "approve", true)) "y approves the gate"

                // `fix` has a child run: Enter follows it and shows it.
                let model, _ = play model [ key KeyCode.Up ]
                let model, cmds = play model [ key KeyCode.Enter ]
                Expect.contains cmds (Cmd.FollowRun "goal-7") "follows the goal's run"
                Expect.isTrue (model.RunsPanel.Value.Expanded.Contains "wf-1/fix") "expanded"

                let model, _ = play model [ key KeyCode.Escape ]
                Expect.isNone (model.RunsPanel |> Option.bind _.Open) "Esc: back to the list"
                let model, _ = play model [ key KeyCode.Escape ]
                Expect.isNone model.RunsPanel "Esc again: closed"
            }

            test "the runs panel's more controls (T215b): fork, relaunch, raise, attach, only when the run offers them" {
                let _, model = ready ()
                let model, _ = play model (typing "/runs" @ [ key KeyCode.Enter ])

                let model, _ =
                    play model [ Msg.RunList [ RunListItem.create "wf-1" "workflow" "fix-ci" ] ]

                let model, _ = play model [ key KeyCode.Enter ]
                let root, _ = Screens.runStates model.Now

                // The goal under `fix` works in a session.
                let root =
                    { root with
                        Id = "wf-1"
                        Steps =
                            root.Steps
                            |> List.map (fun s ->
                                if s.Id = "fix" then
                                    { s with
                                        Child =
                                            s.Child
                                            |> Option.map (fun c ->
                                                { c with
                                                    Spec =
                                                        { c.Spec with
                                                            Input = Json.Object [ "session", Json.String "agent-s9" ]
                                                        }
                                                })
                                    }
                                else
                                    s)
                    }

                let reset (state: Lem.Runs.RunState) =
                    Msg.Run("wf-1", Lem.Store.Feed.Reset { Seq = 1L; State = state })

                let model, _ = play model [ reset root ]
                let screen = Frame.text (View.view model)

                for hint in [ "p pause"; "c cancel"; "b budget"; "f fork"; "R relaunch" ] do
                    Expect.stringContains screen hint "the footer lists what the run offers"

                Expect.isFalse (screen.Contains "r resume") "not what it does not"
                Expect.isFalse (screen.Contains "a attach") "logs has no session"

                let _, cmds = play model [ key (KeyCode.Char "f") ]

                Expect.exists
                    cmds
                    (fun c ->
                        match c with
                        | Cmd.ForkRun("wf-1", "logs", _) -> true
                        | _ -> false)
                    "f forks at the selected step"

                let _, cmds = play model [ key (KeyCode.Char "R") ]

                Expect.exists
                    cmds
                    (fun c ->
                        match c with
                        | Cmd.RelaunchRun("wf-1", _) -> true
                        | _ -> false)
                    "R relaunches"

                Expect.isEmpty (snd (play model [ key (KeyCode.Char "r") ])) "an active run does not resume"
                Expect.isEmpty (snd (play model [ key (KeyCode.Char "a") ])) "no session to attach to"

                let raising, _ = play model [ key (KeyCode.Char "b") ]
                Expect.isSome raising.RunsPanel.Value.Raise "b asks for the raise"
                Expect.stringContains (Frame.text (View.view raising)) "raise the budget by $" "on the panel"
                let raised, cmds = play raising (typing "2.5 10" @ [ key KeyCode.Enter ])

                Expect.exists
                    cmds
                    (fun c ->
                        match c with
                        | Cmd.ExtendRun("wf-1", key, Some 2.5m, Some 10) -> key.Contains "/run-raise/"
                        | _ -> false)
                    "Enter raises it by dollars and steps"

                Expect.isNone raised.RunsPanel.Value.Raise "and closes the raise"

                let wrong, cmds = play raising (typing "lots" @ [ key KeyCode.Enter ])
                Expect.isEmpty cmds "not an amount"
                Expect.isSome wrong.RunsPanel.Value.Raise "still open"
                let closed, _ = play wrong [ key KeyCode.Escape ]
                Expect.isNone closed.RunsPanel.Value.Raise "Esc closes it"
                Expect.equal (closed.RunsPanel |> Option.bind _.Open) (Some "wf-1") "the run stays open"

                // `fix` (two rows down) works in a session: a attaches to it.
                let onFix, _ = play model [ key KeyCode.Down; key KeyCode.Down ]
                Expect.stringContains (Frame.text (View.view onFix)) "a attach" "offered"
                let attached, cmds = play onFix [ key (KeyCode.Char "a") ]
                Expect.contains cmds (Cmd.OpenSession "agent-s9") "opens the step's session"
                Expect.isNone attached.RunsPanel "the panel closes"

                // A relaunched or forked run opens in the panel.
                let started, _ = play model [ Msg.RunStarted("wf-2", "fix-ci") ]
                Expect.equal (started.RunsPanel |> Option.bind _.Open) (Some "wf-2") "the new run is shown"
                Expect.isTrue (started.Runs.ContainsKey "wf-2") "and followed"

                // An ended run is only forked or relaunched.
                let ended, _ =
                    play
                        model
                        [
                            reset
                                { root with
                                    Status = Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Cancelled "no")
                                }
                        ]

                for letter in [ "p"; "r"; "c"; "b" ] do
                    let after, cmds = play ended [ key (KeyCode.Char letter) ]
                    Expect.isEmpty cmds $"{letter} does nothing"
                    Expect.isNone after.RunsPanel.Value.Raise $"{letter} asks nothing"

                Expect.isNonEmpty (snd (play ended [ key (KeyCode.Char "R") ])) "R still relaunches"
                Expect.isFalse ((Frame.text (View.view ended)).Contains "p pause") "the footer says so"
            }


            test
                "sidebar runs: the workspace's workflows and goals, active ones followed quietly, a summary when narrow" {
                let _, model = ready ()
                let model, cmds = App.update (Msg.RunList(Screens.hostRuns model.Now)) model

                Expect.equal
                    (cmds |> List.map string |> List.sort)
                    [ "follow goal-3"; "follow wf-42" ]
                    "follows the workspace's active runs only"

                let active, ended = App.sidebarRuns model
                Expect.equal (active |> List.map _.Run) [ "goal-3"; "wf-42" ] "active, newest first"
                Expect.equal (ended |> List.map _.Run) [ "wf-40" ] "the last that ended"

                let ticked, cmds = App.update (Msg.Tick(model.Now + 21_000_000L)) model
                Expect.contains cmds Cmd.ListRuns "asked for again now and then"
                let _, cmds = App.update (Msg.Tick(ticked.Now + 1_000_000L)) ticked
                Expect.isFalse (List.contains Cmd.ListRuns cmds) "not at every tick"
            }

            test "runs this session started are followed, and asked for every 2 s while a turn runs (T304j)" {
                let _, model = ready ()
                let session = model.Session |> Option.map _.Id

                let mine =
                    { RunListItem.create "agent-7" "agent" "reviewer for me" with
                        Session = session
                        Workspace = Some "/elsewhere"
                    }

                let ended =
                    { RunListItem.create "workflow-1" "workflow" "done already" with
                        Session = session
                        EndedAt = Some 1L
                    }

                let _, cmds = App.update (Msg.RunList [ mine; ended ]) model
                Expect.equal (cmds |> List.map string) [ "follow agent-7" ] "its active runs, whatever their kind"

                let idle, _ = App.update (Msg.Tick(model.Now + 3_000_000L)) model
                let _, cmds = App.update (Msg.Tick(idle.Now + 3_000_000L)) idle
                Expect.isFalse (List.contains Cmd.ListRuns cmds) "every 20 s when idle"

                let turning =
                    { model with
                        Timeline =
                            { model.Timeline with
                                State =
                                    { model.Timeline.State with
                                        Running =
                                            Some
                                                {
                                                    Turn = 1
                                                    Profile = "p"
                                                    Inputs = []
                                                    Step = 0
                                                    At = model.Now
                                                    Seq = 1L
                                                }
                                    }
                            }
                    }

                let _, cmds = App.update (Msg.Tick(model.Now + 3_000_000L)) turning
                Expect.contains cmds Cmd.ListRuns "every 2 s while a turn runs"
            }

            test
                "a result card shows what its turn changed (T205b): d shows the patch, u previews an undo, y applies it" {
                let s, msgs = finishedTurn ()

                let info: SessionInfo =
                    {
                        Id = s.Id
                        Title = None
                        Environment = "env-1"
                        Workspace = setup.Workspace
                    }

                let model, cmds =
                    play (App.init setup 80 40 start) ([ Msg.Started info; Msg.Env env ] @ msgs)

                Expect.contains cmds (Cmd.Changes(s.Id, 1)) "the turn that ended asks what it changed"
                Expect.isFalse ((screen model).Contains "Changes   ") "nothing shows before the host says"

                let file (kind: string) (path: string) : ChangedFile = { Kind = kind; Path = path }

                let changes: ChangesInfo =
                    {
                        Turn = 1
                        Files = [ file "modified" "src/billing.ts"; file "added" "src/retry.ts" ]
                        Added = 41
                        Removed = 37
                        Patch =
                            "--- a/src/billing.ts\n+++ b/src/billing.ts\n@@ -1 +1 @@\n-Http.retry(3)\n+RetryPolicy.default\n"
                        Truncated = false
                    }

                let none, _ = play model [ Msg.Changes { changes with Files = [] } ]
                Expect.isFalse ((screen none).Contains "Changes   ") "a turn that changed no files shows nothing"

                let model, _ = play model [ Msg.Changes changes ]
                let shown = screen model
                Expect.stringContains shown "Changes   2 files +41 −37" "the Changes row"
                Expect.stringContains shown "[d]iff  [u]ndo" "and its keys"

                // Shift+↑ selects the newest item: the result card.
                let model, _ =
                    play
                        model
                        [
                            Msg.Key
                                { Keys.key KeyCode.Up with
                                    Shift = true
                                }
                        ]

                Expect.equal model.Selection (Some(ItemId.Ending 1)) "the result card is selected"
                Expect.stringContains (screen model) "d diff" "the footer says d and u"

                let diffed, cmds = play model [ key (KeyCode.Char "d") ]
                Expect.isEmpty cmds "d asks nothing of the host"
                Expect.stringContains (screen diffed) "+RetryPolicy.default" "d shows the patch"
                Expect.stringContains (screen diffed) "-Http.retry(3)" "both sides"
                let hidden, _ = play diffed [ key (KeyCode.Char "d") ]
                Expect.isFalse ((screen hidden).Contains "+RetryPolicy.default") "d again hides it"

                let model, cmds = play model [ key (KeyCode.Char "u") ]
                Expect.equal cmds [ Cmd.PreviewUndo(s.Id, 1) ] "u asks what undoing the turn would do"

                let preview: UndoInfo =
                    {
                        Turn = 1
                        Tree = "tree-9"
                        Revert = [ file "modified" "src/billing.ts" ]
                        Kept = [ file "added" "src/retry.ts" ]
                    }

                let model, _ = play model [ Msg.UndoPreview preview ]
                let shown = screen model
                Expect.stringContains shown "puts back 1 file" "the preview: the files that go back"
                Expect.stringContains shown "keeps (changed since)" "and those kept"
                Expect.stringContains shown "[y] undo" "it asks to confirm"

                let cancelled, cmds = play model [ key KeyCode.Escape ]
                Expect.isEmpty cmds "Esc cancels"
                Expect.isNone cancelled.Undo "the preview is gone"
                let cancelled, cmds = play model [ key (KeyCode.Char "n") ]
                Expect.isEmpty cmds "any other key cancels"
                Expect.isNone cancelled.Undo "the preview is gone"

                let undoing, cmds = play model [ key (KeyCode.Char "y") ]
                Expect.equal cmds [ Cmd.Undo(s.Id, 1, "tree-9") ] "y undoes on the preview's tree"

                let moved, _ = play undoing [ Msg.UndoFailed(1, "moved", "the workspace changed") ]
                Expect.stringContains (string moved.Notice.Value) "press u again" "moved: preview again"
                Expect.isTrue moved.Notice.Value.IsError "as an error"

                let other, _ = play undoing [ Msg.UndoFailed(1, "snapshots", "no snapshots here") ]
                Expect.stringContains (string other.Notice.Value) "no snapshots here" "other errors are shown"

                let undone, cmds = play undoing [ Msg.Undone(1, 1) ]
                Expect.equal (string undone.Notice.Value) "Undone: 1 file" "what was undone"
                Expect.equal cmds [ Cmd.Changes(s.Id, 1) ] "and the turn's changes are asked again"
            }

            test "sidebar runs: goldens (wide sidebar, narrow footer)" {
                Golden.expect "runs-sidebar-130x24.txt" (Screens.render (Screens.runsSidebar 130 24))
                Golden.expect "runs-footer-80x24.txt" (Screens.render (Screens.runsSidebar 80 24))
            }
        ]
