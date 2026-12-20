/// Screens of the TUI from scripted streams: what the golden renders and the JIT-vs-native scenario
/// show.
module Lem.Tui.Tests.Screens

open Lem.Contracts
open Lem.Models
open Lem.Sessions
open Lem.Tui
open Lem.CodeAct
open Lem.Tui.Tests.Script

let private readyIn (environment: EnvInfo) (s: Session) (width: int) (height: int) (msgs: Msg list) : Model =
    let model = App.init setup width height start

    let info: SessionInfo =
        {
            Id = s.Id
            Title = Some "billing"
            Environment = "env-1"
            Workspace = setup.Workspace
        }

    fst (play model ([ Msg.Started info; Msg.Env environment ] @ msgs @ [ Msg.Tick s.Now ]))

let private ready = readyIn env

/// Before the session exists: creating it (and its environment).
let starting (width: int) (height: int) : Model =
    fst (play (App.init setup width height start) [ Msg.Starting "creating the session and its environment" ])

/// A finished turn with its activity lines and result card.
let finished (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    ready s width height msgs

/// A finished turn in an environment a sandbox confines: its driver in the header, no banner.
let sandboxed (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    readyIn confined s width height msgs

/// A finished turn in an environment whose requested sandbox cannot run: the warning's banner on
/// every screen.
let unconfined (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    readyIn Script.unconfined s width height msgs

/// A turn in progress: a cell running, a steer waiting for the next step, a prompt queued.
let running (width: int) (height: int) : Model =
    let s, earlier = finishedTurn ()

    let msgs =
        [
            yield! earlier
            yield! s.Prompt "now update the changelog"
            yield! s.Boundary 1
            s.Advance 1.5
            yield
                s.Reply(
                    1,
                    [
                        text "Updating CHANGELOG.md."
                        cell "toolu_5" "// intent: add the entry\nawait lem.fs.read(\"CHANGELOG.md\")"
                    ]
                )
            s.Advance 4.2
            yield! s.Prompt("mention the issue number", PromptMode.Steer)
            yield! s.Prompt("then bump the version", PromptMode.Queue)
            yield Msg.Streaming(s.Running, true, "", Some "cell")
        ]

    ready s width height msgs

/// The agent's question: a reply without a tool call (a draft the text-only nudge superseded), a
/// second one that became the question, and the turn ended needing input.
let private questionTurn () : Session * Msg list =
    let s = Session "01JD2W7Z9Q0000000000000001"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "deploy it"
            yield! s.Boundary 1
            s.Advance 1.5
            yield s.Reply(1, [ text "Sure, which environment should I deploy to?" ])
            yield! s.Boundary 2
            s.Advance 1.5
            yield s.Reply(2, [ text "I can deploy now. Deploy to staging or production?" ])
            yield! s.Open(Script.question s.Running 2 "I can deploy now. Deploy to staging or production?")
            yield! s.End(TurnResult.NeedInput [ "q-1-2" ])
        ]

    s, msgs

let question (width: int) (height: int) : Model =
    let s, msgs = questionTurn ()
    ready s width height msgs

/// A question the loop guard asked (not a reply): its text where it was asked, once.
let stuck (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000006"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "fix the flaky test"
            yield! s.Boundary 1
            s.Advance 2.0
            yield s.Reply(1, [ cell "toolu_1" "// intent: run the test\nawait lem.shell.run(\"make test\")" ])
            s.Advance 1.0
            yield s.Receipt(1, "toolu_1", "cell", "1 failed")
            yield!
                s.Open(
                    RequestKind.request
                        Questions.kind
                        "q-1-1"
                        "The agent repeats itself"
                        (RequestOrigin.Turn s.Running)
                        Reply.AsInput
                        Lifetime.Session
                        {
                            Question =
                                "The agent did the same thing (cell) 3 times with the same result and stopped. How should it go on?"
                            Reason = "loop"
                        }
                )
            yield! s.End(TurnResult.NeedInput [ "q-1-1" ])
        ]

    ready s width height msgs

/// A permission the running turn waits for (T127b asks before shell commands).
let grant (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000002"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "ship it"
            yield! s.Boundary 1
            s.Advance 2.0
            yield s.Reply(1, [ call "toolu_1" "bash" [ "command", Json.String "make deploy" ] ])
            yield grantRequest 7L "g-1" (Some s.Id) "Run make deploy"
            yield grantRequest 8L "g-2" None "Install Bun 1.4.5"
        ]

    ready s width height msgs

/// The agent's question as a decision of the ledger (T301g, `codeact.questions = decision`): the reply's
/// text once, and a decision card the editor answers.
let ledgerQuestion (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q000000000000000A"
    let question = "I can deploy now. Deploy to staging or production?"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "deploy it"
            yield! s.Boundary 1
            s.Advance 1.5
            yield s.Reply(1, [ text question ])
            yield!
                s.Open(
                    Script.decisionAsk
                        "d-00000000000000a1"
                        question
                        Lem.Ledger.Response.Text
                        []
                        (Some question)
                        (Some "reply")
                )
            yield! s.End(TurnResult.NeedInput [ "decision/d-00000000000000a1" ])
        ]

    ready s width height msgs

/// A decision a cell asked (`lem.ledger.ask`, one of its options): a card with option keys.
let ledgerChoice (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q000000000000000B"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "add a cache"
            yield! s.Boundary 1
            s.Advance 2.0
            yield
                s.Reply(
                    1,
                    [
                        cell "toolu_1" "await lem.ledger.ask({ key: \"cache\", question: \"Which cache?\" })"
                    ]
                )
            yield!
                s.Open(
                    Script.decisionAsk
                        "d-00000000000000b2"
                        "Which cache should the billing service use?"
                        Lem.Ledger.Response.OneOf
                        [ "redis", "Redis"; "memory", "In-process memory" ]
                        None
                        None
                )
            yield s.Receipt(1, "toolu_1", "cell", "asked d-00000000000000b2")
            yield! s.End(TurnResult.NeedInput [ "decision/d-00000000000000b2" ])
        ]

    ready s width height msgs

/// A decision about a call that was running when the host stopped.
let decision (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000003"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "migrate the database"
            yield! s.Boundary 1
            s.Advance 2.0
            yield! s.Open(Script.decision s.Running)
        ]

    ready s width height msgs

/// Wide characters in prompts and replies, and a failed turn.
let wide (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000004"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "翻訳を確認して 👍🏽 — vérifie les traductions"
            yield! s.Boundary 1
            s.Advance 1.0
            yield
                s.Reply(
                    1,
                    [
                        text "日本語のファイルを読みます。"
                        call "toolu_1" "read" [ "path", Json.String "docs/日本語.md" ]
                    ]
                )
            s.Advance 0.4
            yield s.Receipt(1, "toolu_1", "read", "no such file: docs/日本語.md", true)
            yield! s.Fail "the model call failed: overloaded"
        ]

    ready s width height msgs

/// A long turn whose oldest part was compacted: its activity line between the steps.
let compacted (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000005"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "port the parser"
            yield! s.Boundary 1
            s.Advance 2.0
            yield
                s.Reply(
                    1,
                    [
                        cell "toolu_1" "// intent: read the grammar\nawait lem.fs.read(\"grammar.y\")"
                    ]
                )
            s.Advance 0.3
            yield s.Receipt(1, "toolu_1", "cell", "1200 lines")
            yield! s.Boundary 2
            s.Advance 1.0
            yield s.Reply(2, [ cell "toolu_2" "// intent: port the rules\nawait port()" ])
            s.Advance 9.0
            yield s.Receipt(2, "toolu_2", "cell", "ported 84 rules")
            yield! s.Boundary 3
            s.Advance 4.0
            yield
                s.Collapse(s.Seq, "Porting the parser: read grammar.y (1200 lines), ported 84 rules.\nNext: the tests.")
            s.Advance 1.0
            yield
                s.Reply(
                    3,
                    [
                        cell "toolu_3" "// intent: run the tests\nawait lem.shell.run(\"make test\")"
                    ]
                )
            s.Advance 3.0
            yield s.Receipt(3, "toolu_3", "cell", "all passed")
            yield! s.End(TurnResult.Done("Ported the parser", [], None))
        ]

    ready s width height msgs

/// A turn whose kernel had died since the last cell: the cell ran in a new one, which lost the names
/// it used (T135), and says why on a line of its own.
let restarted (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q000000000000000A"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "rerun the check"
            yield! s.Boundary 1
            s.Advance 1.0
            yield s.Reply(1, [ cell "toolu_1" "// intent: rerun the check\nawait check(rules)" ])
            s.Advance 0.4
            yield
                s.Receipt(
                    1,
                    "toolu_1",
                    "cell",
                    "ReferenceError: check is not defined",
                    true,
                    {
                        Launch = 2
                        Reason = "the previous kernel was killed by signal 9 (SIGKILL)"
                    }
                )
            yield! s.Boundary 2
            s.Advance 1.0
            yield s.Reply(2, [ text "The kernel restarted, so I will define `check` again." ])
        ]

    ready s width height msgs

/// Auto approvals on (T134): commands written plainly in the workspace ran unasked, a download was
/// asked about; the footer says so, and whether a sandbox confines them.
let private approvalsIn (environment: EnvInfo) (sandbox: string option) (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q000000000000000B"

    let auto (resource: string) : Lem.Prompt.Approval =
        {
            Action = "shell.exec"
            Resource = resource
            By = Lem.Prompt.ApprovedBy.Auto
        }

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "build it and fetch the schema"
            yield! s.Boundary 1
            s.Advance 1.0
            yield
                s.Reply(
                    1,
                    [
                        call "toolu_1" "bash" [ "command", Json.String "mkdir out && dotnet build" ]
                        call "toolu_2" "bash" [ "command", Json.String "curl -O https://example.com/schema.json" ]
                    ]
                )
            s.Advance 21.0
            yield s.Receipt(1, "toolu_1", "bash", "exit 0", approvals = [ auto "mkdir out"; auto "dotnet build" ])
            s.Advance 4.0
            yield
                s.Receipt(
                    1,
                    "toolu_2",
                    "bash",
                    "exit 0",
                    approvals =
                        [
                            {
                                Action = "shell.exec"
                                Resource = "curl -O https://example.com/schema.json"
                                By = Lem.Prompt.ApprovedBy.Person "session/s#3/toolu_2/shell.exec/0123456789abcdef"
                            }
                        ]
                )
            yield! s.Boundary 2
            s.Advance 1.0
            yield s.Reply(2, [ text "Built, and the schema is in the workspace." ])
            yield
                Msg.Approvals(
                    {
                        Mode = "auto"
                        Configured = "ask"
                        Sandbox = sandbox
                        Reason = "a person turned them on (grant g1)"
                    },
                    false
                )
        ]

    readyIn environment s width height msgs

/// Auto approvals without a sandbox (the default): `approvals: auto · unsandboxed`.
let approvals (width: int) (height: int) : Model = approvalsIn env None width height

/// Auto approvals where bubblewrap confines the commands.
let approvalsSandboxed (width: int) (height: int) : Model =
    approvalsIn confined (Some "bubblewrap") width height

/// A reply in Markdown, and a result card whose summary and check are Markdown too.
let private markdownTurn () : Session * Msg list =
    let s = Session "01JD2W7Z9Q0000000000000007"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "how do I use opus by default?"
            yield! s.Boundary 1
            s.Advance 2.0
            yield
                s.Reply(
                    1,
                    [
                        text
                            "Set **model.role.main** in `~/.lem/config.json`:\n\n```json\n{ \"variants\": { \"model.role.main\": \"anthropic/claude-opus-5-5\" } }\n```\n\n- `--model` overrides it for **one run**\n- a trusted project's config for *one project*"
                        cell "toolu_1" "// intent: check the config\nawait lem.shell.run(\"lem variants explain\")"
                    ]
                )
            s.Advance 1.0
            yield s.Receipt(1, "toolu_1", "cell", "model.role.main = anthropic/claude-opus-5-5")
            yield!
                s.End(
                    TurnResult.Done(
                        "Created `~/.lem/config.json`: lem uses **Opus 5.5** by default",
                        [],
                        Some "`lem variants explain model.role.main`"
                    )
                )
        ]

    s, msgs

let markdown (width: int) (height: int) : Model =
    let s, msgs = markdownTurn ()
    ready s width height msgs

/// A session whose replies recorded what they used: the turn's footer has the model and its speed,
/// the footer (or the sidebar, on a wide terminal) the context used and the cost.
let usage (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000008"

    let msgs =
        [
            yield! s.Start(Some "Fast mode for Opus")
            yield! s.Prompt "can lem use opus fast mode?"
            yield! s.Boundary 1
            s.Advance 4.0
            yield
                s.Reply(
                    1,
                    [
                        cell
                            "toolu_1"
                            "// intent: look for a speed option\nawait lem.fs.read(\"src/Lem.Models/Chat.fs\")"
                    ],
                    used 60_000 400 0.95m
                )
            s.Advance 0.5
            yield s.Receipt(1, "toolu_1", "cell", "no speed option")
            yield! s.Boundary 2
            s.Advance 6.0
            yield s.Reply(2, [ text "Not yet: the request format has **no speed option**." ], used 73_016 600 1.16m)
            yield! s.End(TurnResult.Done("Fast mode needs a speed option in `ChatRequest`", [], None))
        ]

    ready s width height msgs

/// The command palette over a finished turn, with a query typed.
let palette (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    ready s width height (msgs @ [ ctrl 'p'; yield! typing "se" ])

/// The form for a workflow's inputs (T305c) over a finished turn: a required text typed, a number that
/// is not one, a boolean and JSON as their defaults left them.
let workflowForm (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()

    let input (name: string) (kind: string) (description: string) (dflt: Json option) : WorkflowInput =
        {
            Name = name
            Type = kind
            Description = description
            Default = dflt
        }

    let deploy: WorkflowChoice =
        {
            Name = "deploy"
            Description = "Ships the build to an environment"
            Inputs =
                [
                    input "target" "string" "Where it goes" None
                    input "replicas" "integer" "How many to run" (Some(Json.int 2))
                    input "dry-run" "boolean" "" (Some(Json.Bool true))
                    input "labels" "object" "" (Some(Json.Object [ "team", Json.String "web" ]))
                ]
            Command = true
        }

    ready
        s
        width
        height
        (msgs
         @ [ Msg.Workflows [ deploy ] ]
         @ typing "/workflow deploy"
         @ [ key KeyCode.Enter ]
         @ typing "staging"
         @ [ key KeyCode.Tab ]
         @ typing "x")

/// A workflow's run and its goal's child run, as the runs panel shows them (T215).
let runStates (now: int64) : Lem.Runs.RunState * Lem.Runs.RunState =
    let second = 1_000_000L

    let spend (usd: decimal) : Lem.Runs.Spend = { Usd = usd; Tokens = 0L; Steps = 0 }

    let step id parent kind label status usd (started: int64) (ended: int64 option) child : Lem.Runs.Step =
        {
            Id = id
            Parent = parent
            Kind = kind
            Label = label
            Input = ""
            Attempt = 1
            Status = status
            Spent = spend usd
            Reserved = Lem.Runs.Spend.zero
            Child = child
            StartedAt = started
            EndedAt = ended
            Seq = 1L
            Note = None
        }

    let budget (limit: decimal option) (spent: decimal) : Lem.Runs.BudgetState =
        {
            Limits =
                {
                    Usd = limit
                    Tokens = None
                    Steps = None
                    WallSeconds = None
                }
            Spent = spend spent
            Reserved = Lem.Runs.Spend.zero
            Deadline = None
        }

    let run id kind title steps spent limit (created: int64) : Lem.Runs.RunState =
        {
            Id = id
            Seq = 9L
            Kind = kind
            Title = title
            Input = Json.Null
            Status = Lem.Runs.RunStatus.Active
            Budget = budget limit spent
            Parent = None
            Depth = 0
            MaxDepth = 4
            Steps = steps
            CreatedAt = created
            EndedAt = None
            Origin = None
            Note = None
        }

    let start = now - 62L * 60L * second
    let done' = Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Done Json.Null)

    let child: Lem.Runs.ChildRun =
        {
            Spec =
                {
                    Run = "goal-7"
                    Kind = "goal"
                    Title = "CI failure fixed"
                    Input = Json.Null
                    Budget = (budget None 0m).Limits
                }
            Allotment = (budget (Some 5m) 0m).Limits
            End = None
        }

    let root =
        run
            "wf-42"
            "workflow"
            "fix-ci"
            [
                step "logs" None "run" "logs" done' 0m start (Some(start + 4L * second)) None
                step
                    "rerun"
                    None
                    "run"
                    "rerun"
                    (Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Skipped "when: classify.kind == 'flaky'"))
                    0m
                    (start + 5L * second)
                    (Some(start + 5L * second))
                    None
                step "fix" None "goal" "fix" Lem.Runs.StepStatus.Running 2.9m (start + 6L * second) None (Some child)
                step
                    "approve"
                    None
                    "wait"
                    "approve"
                    (Lem.Runs.StepStatus.Waiting "approval: Open PR with this fix?")
                    0m
                    (start + 6L * second)
                    None
                    None
            ]
            3.1m
            (Some 15m)
            start

    let goal =
        run
            "goal-7"
            "goal"
            "CI failure fixed"
            [
                step
                    "iter-1"
                    None
                    "iteration"
                    "iter 1"
                    (Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Failed "3 failing: dotnet test"))
                    0.7m
                    (start + 7L * second)
                    (Some(start + 300L * second))
                    None
                step
                    "iter-2"
                    None
                    "iteration"
                    "iter 2"
                    Lem.Runs.StepStatus.Running
                    1.1m
                    (start + 301L * second)
                    None
                    None
            ]
            1.8m
            None
            (start + 6L * second)

    root, goal

let private runsOpened (width: int) (height: int) (opened: bool) (more: Msg list) : Model =
    let s, msgs = finishedTurn ()
    let root, goal = runStates s.Now

    let reset (state: Lem.Runs.RunState) =
        Msg.Run(state.Id, Lem.Store.Feed.Reset { Seq = state.Seq; State = state })

    let list =
        Msg.RunList
            [
                RunListItem.create "goal-3" "goal" "docs build again"
                RunListItem.create "wf-42" "workflow" "fix-ci"
            ]

    let opening =
        if opened then
            // Open fix-ci (newest first: it is the first row), then show the goal under `fix`.
            [
                key KeyCode.Enter
                reset root
                key KeyCode.Down
                key KeyCode.Down
                key KeyCode.Enter
                reset goal
            ]
        else
            [ reset root ]

    ready s width height (msgs @ typing "/runs" @ [ key KeyCode.Enter; list ] @ opening @ more)

/// The workspace's runs (T215c) as `run/list` gives them: a waiting workflow and a running goal of this
/// workspace, one that ended, and runs the sidebar leaves out (another workspace's, an agent's).
let hostRuns (now: int64) : RunListItem list =
    let minute = 60L * 1_000_000L

    let item run kind title workspace status usd created ended waiting : RunListItem =
        {
            Run = run
            Kind = kind
            Title = title
            Workspace = Some workspace
            Session = None
            Status = status
            Usd = usd
            CreatedAt = created
            EndedAt = ended
            Waiting = waiting
            // A running run's latest progress note (T304j) shows under it.
            Note =
                if status = "running" then
                    Some "halfway: 3 of 5 checks pass"
                else
                    None
        }

    [
        item
            "wf-42"
            "workflow"
            "fix-ci"
            setup.Workspace
            "waiting"
            3.1m
            (now - 62L * minute)
            None
            (Some "approval: Open PR?")
        item "goal-3" "goal" "docs build again" setup.Workspace "running" 0.4m (now - 12L * minute) None None
        item
            "wf-40"
            "workflow"
            "lint-fix"
            setup.Workspace
            "complete"
            0.2m
            (now - 30L * minute)
            (Some(now - 4L * minute))
            None
        item "wf-9" "workflow" "elsewhere" "/other/project" "running" 0m (now - minute) None None
        item "agent-1" "agent" "reviewer for s" setup.Workspace "running" 0m (now - minute) None None
    ]

/// The sidebar's runs (T215c) on a wide terminal, or the footer's summary on a narrow one.
let runsSidebar (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    ready s width height (msgs @ [ Msg.RunList(hostRuns s.Now) ])

/// The runs panel (T215): the host's runs, newest first.
let runs (width: int) (height: int) : Model = runsOpened width height false []

/// A run's timeline in the runs panel (T215): steps, a skipped one, a goal's run shown under its step, a
/// gate waiting for approval.
let run (width: int) (height: int) : Model = runsOpened width height true []

/// Raising a run's budget in the runs panel (T215b): `b`, then the raise written on the panel's last line.
let runRaise (width: int) (height: int) : Model =
    runsOpened width height true ([ key (KeyCode.Char "b") ] @ typing "5 20")

/// A `/` prompt being typed: the commands it may name.
let slash (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    ready s width height (msgs @ typing "/")

/// Scrolled up a page (`PgUp`, after a frame was drawn) while the running turn's reply streams in:
/// the view stays where it was, and the footer says it is scrolled.
let scrolled (width: int) (height: int) : Model =
    let s, earlier = finishedTurn ()

    let writing (fresh: bool) (text: string) =
        Msg.Streaming(s.Running, fresh, text, None)

    let model =
        ready
            s
            width
            height
            (earlier
             @ s.Prompt "now update the changelog"
             @ [ writing true "Updating CHANGELOG.md: the entry goes under *Unreleased*." ])

    let model, _ = play (View.settle model) [ key KeyCode.PageUp ]

    fst (
        play
            (View.settle model)
            [
                writing false "\n\nThen the version in `Directory.Build.props`, and the tests again."
            ]
    )

let private shiftUp: Msg =
    Msg.Key
        { Keys.key KeyCode.Up with
            Shift = true
        }

/// Selecting items (`Shift+↑`, then `↑`): the cell above the result card selected, with the keys
/// that apply in the footer.
let selected (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    ready s width height (msgs @ [ shiftUp; key KeyCode.Up ])

/// Two items expanded on their own at the normal detail: the cell (its code and what it returned)
/// and the failed command (all it printed), which is selected.
let expanded (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()

    ready
        s
        width
        height
        (msgs
         @ [
             shiftUp
             key KeyCode.Up
             key KeyCode.Enter
             key KeyCode.Up
             key KeyCode.Enter
         ])

/// A reply and a result card collapsed on their own (their first rows), selecting done.
let collapsed (width: int) (height: int) : Model =
    let s, msgs = markdownTurn ()

    ready
        s
        width
        height
        (msgs
         @ [
             shiftUp
             key KeyCode.Enter
             key KeyCode.Up
             key KeyCode.Up
             key KeyCode.Enter
             key KeyCode.Escape
         ])

/// What a cell did, in words (T205c): its receipt's activity lines, one row each under its line.
let activity (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q000000000000000K"

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "replace Http.retry with RetryPolicy in billing"
            yield! s.Boundary 1
            s.Advance 1.0

            yield
                s.Reply(
                    1,
                    [
                        cell
                            "toolu_1"
                            "// intent: migrate the call sites and run the tests\nconst refs = await lem.repo.grep(\"Http.retry\")"
                    ]
                )
            s.Advance 4.0

            yield
                s.Receipt(
                    1,
                    "toolu_1",
                    "cell",
                    "214 passed",
                    activity =
                        [
                            {
                                Kind = "refs"
                                Title = "Http.retry → 37 matches in 14 files"
                            }
                            {
                                Kind = "read"
                                Title = "src/Billing/Client.fs:1-80"
                            }
                            {
                                Kind = "edit"
                                Title = "src/Billing/Client.fs"
                            }
                            {
                                Kind = "test"
                                Title = "dotnet test tests/Billing  ✓ exit 0"
                            }
                            {
                                Kind = "review"
                                Title = "the migration"
                            }
                        ]
                )
            yield! s.End(TurnResult.Done("Migrated 37 call sites to RetryPolicy.", [], None))
        ]

    ready s width height msgs

/// Background jobs (T143): a cell starts one and its turn ends waiting for it; the job's end starts
/// the next turn, which reads its notice.
let jobs (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q000000000000000J"

    let ci: Lem.Prompt.StartedJob =
        {
            Id = "j1"
            Name = "CI"
            Command = "gh pr checks --watch --fail-fast"
        }

    let msgs =
        [
            yield! s.Start None
            yield! s.Prompt "push the fix and watch CI"
            yield! s.Boundary 1
            s.Advance 1.0

            yield
                s.Reply(
                    1,
                    [
                        cell
                            "toolu_1"
                            "// intent: watch CI outside the turn\nconst ci = await lem.jobs.start(\"gh pr checks --watch --fail-fast\", { name: \"CI\" })\nawait lem.finish({ kind: \"waiting\", jobs: [ci.id], note: \"the pull request's checks\" })"
                    ]
                )
            s.Advance 0.4
            yield s.Receipt(1, "toolu_1", "cell", "The turn's result was accepted.", jobs = [ ci ])
            yield! s.End(TurnResult.Waiting([ "j1" ], [], "the pull request's checks"))
            s.Advance 300.0

            yield!
                s.Send(
                    Command.NotifyJob(
                        "j1",
                        "`gh pr checks --watch --fail-fast` exited with code 1 after printing 812 bytes.\nIts last lines:\nX test (ubuntu-latest) failed"
                    ),
                    Lem.Machines.Attribution.system "jobs"
                )

            yield! s.Boundary 1
            s.Advance 2.0
            yield s.Reply(1, [ text "CI failed on ubuntu-latest; I will read the test's log." ])
        ]

    ready s width height msgs

/// A new session with no turns yet: the start screen.
let fresh (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000009"
    ready s width height (s.Start None)

/// The start screen with the palette open.
let freshPalette (width: int) (height: int) : Model =
    let s = Session "01JD2W7Z9Q0000000000000009"
    ready s width height (s.Start None @ [ ctrl 'p' ])

/// The decisions panel (T303a): `/decisions`, `ledger/list` and `ledger/workspace` answering, then each step's
/// messages, made from the model the steps before left.
let private decisionsAfter (width: int) (height: int) (steps: (Model -> Msg list) list) : Model =
    let s, msgs = finishedTurn ()

    let model =
        ready
            s
            width
            height
            (msgs
             @ typing "/decisions"
             @ [
                 key KeyCode.Enter
                 Msg.Decisions(Ledger.summaries ())
                 Msg.LedgerWorkspace Ledger.workspace
             ])

    steps |> List.fold (fun model step -> fst (play model (step model))) model

/// Keys a step presses.
let private press (keys: string list) (_: Model) : Msg list =
    keys |> List.map (fun k -> key (KeyCode.Char k))

/// Selects a decision of the list and opens it; the host answers with its state and events.
let private openDecision (git: Lem.Ledger.GitStatus option) (id: Lem.Ledger.DecisionId, events) (model: Model) =
    let index = App.shownDecisions model |> List.findIndex (fun d -> d.Id = id)

    List.replicate index (key KeyCode.Down)
    @ [ key KeyCode.Enter ]
    @ Ledger.opened git (id, events)

/// Every decision, whatever its status (`s` four times): open, conflicted, settled, discarded, with their
/// marks (stale, history missing, other branch, uncommitted), the branch and the uncommitted count above.
let decisions (width: int) (height: int) : Model =
    decisionsAfter width height [ press [ "s"; "s"; "s"; "s" ] ]

/// Filtered: what needs a person, in this repository, on this branch.
let decisionsFiltered (width: int) (height: int) : Model =
    decisionsAfter width height [ press [ "c"; "c"; "b" ] ]

/// A settled decision of the repository in detail: its criteria, a confirmed finding, the settlement and its
/// note, a person's why, a lost anchor (stale), uncommitted, and its history.
let decisionSettled (width: int) (height: int) : Model =
    decisionsAfter
        width
        height
        [
            press [ "s"; "s"; "s"; "s" ]
            openDecision (Some Lem.Ledger.GitStatus.Present) Ledger.cache
        ]

/// A conflicted decision: its two candidates, picked by number.
let decisionConflicted (width: int) (height: int) : Model =
    decisionsAfter width height [ openDecision (Some Lem.Ledger.GitStatus.Present) Ledger.queue ]

/// A decision whose history is missing from git: restoring it is a person's act outside lem.
let decisionMissing (width: int) (height: int) : Model =
    decisionsAfter
        width
        height
        [
            press [ "s"; "s"; "s"; "s" ]
            openDecision (Some Ledger.missing) Ledger.timeouts
        ]

/// Promoting this session's open decision (`P`): the path prefix written on the panel's last line.
let decisionPromote (width: int) (height: int) : Model =
    decisionsAfter
        width
        height
        [
            openDecision None Ledger.retry
            press [ "P" ]
            (fun _ -> typing "src/billing")
        ]

/// The grants view (T303b): `/grants` typed, two requests arriving (one suggesting broader patterns, one of the
/// host) and `grants/list` answering, then each step's messages, made from the model the steps before left.
let private grantsAfter (width: int) (height: int) (steps: (Model -> Msg list) list) : Model =
    let s, msgs = finishedTurn ()

    let model =
        ready
            s
            width
            height
            (msgs
             @ typing "/grants"
             @ [
                 key KeyCode.Enter
                 Grants.suggesting 7L "g-7"
                 grantRequest 8L "g-8" None "Install Bun 1.4.5"
                 Msg.GrantList(false, Grants.listed false)
             ])

    steps |> List.fold (fun model step -> fst (play model (step model))) model

/// Keys a step presses, by code.
let private pressing (codes: KeyCode list) (_: Model) : Msg list = codes |> List.map key

/// The pending requests (the second selected) and the grants in force: a session's, a host-wide deny with an
/// expiry, auto approvals.
let grants (width: int) (height: int) : Model =
    grantsAfter width height [ pressing [ KeyCode.Down ] ]

/// Every grant (`a`): also a revoked one and a spent once answer, with their status.
let grantsAll (width: int) (height: int) : Model =
    grantsAfter width height [ press [ "a" ]; (fun _ -> [ Msg.GrantList(true, Grants.listed true) ]) ]

/// A pending request opened in the view, `Tab` having picked its first suggestion for a persistent answer.
let grantsRequest (width: int) (height: int) : Model =
    grantsAfter width height [ pressing [ KeyCode.Enter; KeyCode.Tab ] ]

/// A grant in detail: the host-wide deny, its reason and expiry, `R` to revoke it.
let grantDetail (width: int) (height: int) : Model =
    grantsAfter width height [ pressing [ KeyCode.Down; KeyCode.Down; KeyCode.Down; KeyCode.Enter ] ]

/// Revoking it: the optional reason written on the view's last line.
let grantRevoke (width: int) (height: int) : Model =
    grantsAfter
        width
        height
        [
            pressing [ KeyCode.Down; KeyCode.Down; KeyCode.Down; KeyCode.Enter ]
            press [ "R" ]
            (fun _ -> typing "too strict")
        ]

/// A permission card whose request suggests broader patterns, `Tab` having picked the first: the card says what a
/// persistent answer grants.
let grantBroader (width: int) (height: int) : Model =
    let s, msgs = finishedTurn ()
    ready s width height (msgs @ [ Grants.suggesting 7L "g-7"; key KeyCode.Tab ])

/// Every screen, by name.
let all: (string * (int -> int -> Model)) list =
    [
        "starting", starting
        "finished", finished
        "sandboxed", sandboxed
        "unconfined", unconfined
        "running", running
        "question", question
        "stuck", stuck
        "grant", grant
        "decision", decision
        "ledger-question", ledgerQuestion
        "ledger-choice", ledgerChoice
        "wide", wide
        "compacted", compacted
        "restarted", restarted
        "approvals", approvals
        "approvals-sandboxed", approvalsSandboxed
        "jobs", jobs
        "activity", activity
        "markdown", markdown
        "usage", usage
        "palette", palette
        "workflow-form", workflowForm
        "slash", slash
        "scrolled", scrolled
        "selected", selected
        "expanded", expanded
        "collapsed", collapsed
        "fresh", fresh
        "fresh-palette", freshPalette
        "runs", runs
        "run", run
        "run-raise", runRaise
        "decisions", decisions
        "decisions-filtered", decisionsFiltered
        "decision-settled", decisionSettled
        "decision-conflicted", decisionConflicted
        "decision-missing", decisionMissing
        "decision-promote", decisionPromote
        "grants", grants
        "grants-all", grantsAll
        "grants-request", grantsRequest
        "grant-detail", grantDetail
        "grant-revoke", grantRevoke
        "grant-broader", grantBroader
    ]

/// A frame as text, with the cursor's place.
let render (model: Model) : string =
    let frame = View.view model

    let cursor =
        match frame.Cursor with
        | Some(row, column) -> $"cursor {row},{column}"
        | None -> "cursor hidden"

    let border = String.replicate frame.Width "─"
    border + "\n" + Frame.text frame + "\n" + border + "\n" + cursor + "\n"
