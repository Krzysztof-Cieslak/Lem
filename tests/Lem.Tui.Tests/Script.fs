/// Scripted streams of what a TUI receives: session events made by the session machine itself (so
/// they are what a host records), context events after them, grant notices, on a clock the script
/// moves. Shared with the JIT-vs-native scenarios.
module Lem.Tui.Tests.Script

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Models
open Lem.Prompt
open Lem.Sessions
open Lem.Store
open Lem.Grants
open Lem.CodeAct
open Lem.Tui

/// 2026-11-25T10:00:00Z.
let start = 1_795_600_800_000_000L

let person = Attribution.create "user:local-os-user:alice" "tui"
let host = Attribution.system "host"

/// The kinds a host's sessions have: CodeAct's, and the ledger's decisions.
let kinds = Lem.Ledger.Host.Delivery.register Questions.kinds

/// A session as a host would record it: commands handled by the session machine, events numbered
/// and stamped; the turn runner's context events placed after the last session event.
[<Sealed>]
type Session(id: string) =
    let stream = Session.stream id
    let mutable state = Session.initial
    let mutable seq = 0L
    let mutable contextSeq = 0L
    let mutable now = start
    let mutable keys = 0

    member _.Id = id
    member _.State = state
    member _.Seq = seq
    member _.Now = now

    /// Moves the clock on.
    member _.Advance(seconds: float) =
        now <- now + int64 (seconds * 1_000_000.0)

    /// Handles a command as the session machine does; the messages a subscriber receives.
    member _.Send(command: Command, ?by: Attribution) : Msg list =
        let by = defaultArg by person

        match Session.handle kinds state { Command = command; By = by; At = now } with
        | Error rejection -> failwith $"rejected: {rejection}"
        | Ok events ->
            keys <- keys + 1

            events
            |> List.map (fun event ->
                seq <- seq + 1L
                state <- Session.evolve state event

                Msg.Session(
                    Feed.Next
                        {
                            Stream = stream
                            Seq = seq
                            Event = event
                            Meta =
                                {
                                    At = Instant now
                                    By = by
                                    Key = IdempotencyKey $"k{keys}"
                                    Cause = None
                                }
                        }
                ))

    /// A context event the turn records now.
    member _.Context(event: ContextEvent) : Msg =
        contextSeq <- contextSeq + 1L

        Msg.Context
            {
                Stream = ContextLog.stream id
                Seq = contextSeq
                Event = event
                Meta =
                    {
                        At = Instant now
                        By = host
                        Key = IdempotencyKey $"c{contextSeq}"
                        Cause = Some(EventRef.create stream seq)
                    }
            }

    member this.Start(title: string option) =
        this.Send(
            Command.Start
                {
                    Id = id
                    Profile = "p1"
                    Overrides = []
                    Parent = None
                    Title = title
                },
            person
        )

    member this.Prompt(text: string, ?mode: PromptMode) =
        this.Send(Command.Prompt(text, defaultArg mode PromptMode.Steer))

    member this.Running: int =
        match state.Running with
        | Some turn -> turn.Turn
        | None -> failwith "no turn runs"

    member this.Boundary(step: int) =
        this.Send(Command.TakeInputs(this.Running, step), host)

    member this.Reply(step: int, parts: Part list, ?used: ReplyUsage) =
        this.Context(
            ContextEvent.Replied
                {
                    Turn = this.Running
                    Step = step
                    Shown = []
                    Parts = parts
                    Used = used
                }
        )

    member this.Receipt
        (
            step: int,
            call: string,
            name: string,
            text: string,
            ?error: bool,
            ?restarted: KernelRestart,
            ?approvals: Approval list,
            ?jobs: StartedJob list,
            ?activity: ActivityLine list
        ) =
        this.Context(
            ContextEvent.Returned
                {
                    Turn = this.Running
                    Step = step
                    Call = Some call
                    Name = name
                    Pieces =
                        [
                            // A cell in a new kernel: its receipt starts with the note for the model.
                            match restarted with
                            | Some restart -> Piece.Text $"[A new kernel started for this cell ({restart.Reason}).]"
                            | None -> ()
                            Piece.Text text
                        ]
                    IsError = defaultArg error false
                    Restarted = restarted
                    Approvals = defaultArg approvals []
                    Jobs = defaultArg jobs []
                    JobsEnded = []
                    Changed = None
                    Activity = defaultArg activity []
                }
        )

    /// A compaction: the session's history from its first event to `upTo` shown as a summary.
    member this.Collapse(upTo: int64, summary: string) =
        this.Context(
            ContextEvent.Collapsed
                {
                    From = EventRef.create stream 1L
                    To = EventRef.create stream upTo
                    Summary = [ Piece.Quote { Text = summary; Sources = [] } ]
                }
        )

    /// A pin the model made (T201c).
    member this.Pin(name: string, pin: Pin) =
        this.Context(ContextEvent.Pinned { Name = name; Pin = pin })

    member this.Unpin(name: string) =
        this.Context(ContextEvent.Unpinned name)

    member this.End(result: TurnResult) =
        this.Send(Command.EndTurn(this.Running, result), host)

    member this.Fail(reason: string) =
        this.Send(Command.FailTurn(this.Running, reason), host)

    member this.Open(request: RequestSpec) =
        this.Send(Command.OpenRequest request, host)

    override _.ToString() = $"Session({id})"

let text (value: string) : Part =
    Part.Text
        {
            Text = value
            State = None
            Sources = []
        }

let call (id: string) (name: string) (arguments: (string * Json) list) : Part =
    Part.ToolCall
        {
            Id = id
            Name = name
            Arguments = Json.serialize (Json.Object arguments)
            State = None
        }

let cell (id: string) (code: string) : Part =
    call id "cell" [ "code", Json.String code ]

/// A decision of the ledger the session asked for (`ledger.decision`, as `Delivery.ask` opens it): with
/// `reason`, the agent's own question (T301g).
let decisionAsk
    (decision: string)
    (question: string)
    (response: Lem.Ledger.Response)
    (options: (string * string) list)
    (context: string option)
    (reason: string option)
    : RequestSpec =
    let ask: Lem.Ledger.DecisionAsk =
        {
            Decision = Lem.Ledger.DecisionId decision
            Question = question
            Response = response
            Context = context
            Options =
                options
                |> List.map (fun (key, title) ->
                    {
                        Key = Lem.Ledger.Key key
                        Title = title
                        Body = None
                        Preview = None
                    })
            Reason = reason
        }

    RequestKind.request
        Lem.Ledger.Host.Delivery.kind
        (Lem.Ledger.DecisionRequest.id ask.Decision)
        (Lem.Ledger.Host.Delivery.title question)
        (RequestOrigin.Stream(EventRef.create (StreamId "ledger/decision/x") 1L))
        Reply.AsInput
        Lifetime.Session
        ask

/// The agent's question, as CodeAct opens it.
let question (turn: int) (step: int) (text: string) : RequestSpec =
    RequestKind.request
        Questions.kind
        $"q-{turn}-{step}"
        "The agent asks"
        (RequestOrigin.Turn turn)
        Reply.AsInput
        Lifetime.Session
        { Question = text; Reason = "reply" }

/// A decision about a call in doubt, as crash recovery opens it.
let decision (turn: int) : RequestSpec =
    let card: OutcomeUnknown =
        {
            Question = "The host stopped while this cell ran. What happened?"
            Scope = "session"
            Call =
                {
                    Id = "toolu_9"
                    Tool = "cell"
                    Turn = turn
                    Step = 2
                    Index = 1
                    Attempt = 1
                    Cell = Some "t1-s2-1"
                    Intent = Some "run the migration"
                    Action = "// intent: run the migration\nawait lem.shell.run(\"make migrate\")"
                }
            Evidence =
                {
                    Output = "applying 0001\napplying 0002\n"
                    HostCalls = []
                    Changes = None
                    ChangesNote = Some "no snapshots"
                }
            Options = Recovery.options
        }

    RequestKind.request
        Recovery.kind
        "unknown-t1-s2-1"
        "The host stopped during a cell"
        (RequestOrigin.Turn turn)
        Reply.ToOpener
        Lifetime.Turn
        card

/// A grant request of the session, as the grants log announces it.
let grantRequest (seq: int64) (id: string) (session: string option) (summary: string) : Msg =
    Msg.Grant
        {
            Seq = seq
            Event =
                GrantEvent.Requested
                    {
                        Id = RequestId id
                        Key = "k/" + id
                        Action = ActionName.create "shell.exec"
                        Resource = "make deploy"
                        Context =
                            {
                                Session = session
                                Run = None
                                Repo = None
                            }
                        Requester =
                            {
                                Principal = "system"
                                Agent = None
                                Extension = None
                            }
                        Summary = summary
                        // As T127b's guard asks: which turn and call, and the command line.
                        Evidence =
                            [
                                {
                                    Label = "asked by"
                                    Text = "turn 1, call toolu_1 (bash)"
                                }
                                {
                                    Label = "command"
                                    Text = "make deploy"
                                }
                            ]
                        Suggestions = []
                        // The grants log offers the session's scope only for a session's request.
                        Offer =
                            match session with
                            | Some _ -> [ ScopeKind.Once; ScopeKind.Session; ScopeKind.Host ]
                            | None -> [ ScopeKind.Once; ScopeKind.Host ]
                        At = start
                        Expires = None
                    }
        }

let setup: Setup =
    {
        Product = "lem"
        Binary = "lem"
        Workspace = "/home/alice/src/billing"
        Model = Some "anthropic/claude-sonnet-5-5"
        Trusted = true
        Warnings = []
        Keys = "tui/run1"
        Terminal = Terminal.basic
        Theme = ThemeChoice.Auto
        Owner = true
    }

/// An environment the host left unsandboxed (the default, T137): `sandbox: off`, no banner.
let env: EnvInfo =
    {
        Id = "env-1"
        Name = "default"
        Provider = "local"
        Phase = "ready"
        Warnings = []
        Sandbox = Some "none"
        Branch = Some "main"
        Variables = []
    }

/// An environment bubblewrap confines: no banner.
let confined: EnvInfo = { env with Sandbox = Some "bubblewrap" }

/// An environment the host asked to sandbox (`auto`) where no driver can run: its warning is the
/// banner.
let unconfined: EnvInfo =
    { env with
        Warnings =
            [
                "runs unsandboxed: the sandbox the host asked for cannot run here (Windows has no sandbox driver yet (AppContainer: T511)); commands can read and change everything the user can"
            ]
    }

/// Folds messages into a model, keeping the commands it asked for.
let play (model: Model) (msgs: Msg list) : Model * Cmd list =
    msgs
    |> List.fold
        (fun (model, cmds) msg ->
            let next, more = App.update msg model
            next, cmds @ more)
        (model, [])

let key (code: KeyCode) : Msg = Msg.Key(Keys.key code)
let ctrl (c: char) : Msg = Msg.Key(Keys.ctrl c)

/// Typing text, a key per character.
let typing (text: string) : Msg list =
    Text.clusters text |> List.map (fun c -> Msg.Key(Keys.char c))

/// A session with one finished turn: a prompt, a read, an edit, a failing and a passing command, a
/// cell, and a result with evidence.
let finishedTurn () : Session * Msg list =
    let s = Session "01JD2W7Z9Q0000000000000000"

    let msgs =
        [
            yield! s.Start(Some "billing")
            yield! s.Prompt "replace deprecated Http.retry with RetryPolicy in billing"
            yield! s.Boundary 1
            s.Advance 2.0

            yield
                s.Reply(
                    1,
                    [
                        text "I'll look at the call sites first."
                        call "toolu_1" "read" [ "path", Json.String "src/Billing/Client.fs" ]
                        call
                            "toolu_2"
                            "edit"
                            [
                                "path", Json.String "src/Billing/Client.fs"
                                "old", Json.String "a"
                                "new", Json.String "b"
                            ]
                        call "toolu_3" "bash" [ "command", Json.String "dotnet test tests/Billing" ]
                    ]
                )
            s.Advance 0.2
            yield s.Receipt(1, "toolu_1", "read", "1 open Billing")
            s.Advance 0.3
            yield s.Receipt(1, "toolu_2", "edit", "changed 3 lines")
            s.Advance 48.0
            yield s.Receipt(1, "toolu_3", "bash", "exit 1\nFailed: 2, Passed: 212", true)
            yield! s.Boundary 2
            s.Advance 3.0
            yield
                s.Reply(
                    2,
                    [
                        cell
                            "toolu_4"
                            "// intent: rerun the tests\nconst r = await lem.shell.run(\"dotnet test tests/Billing\")\nr.exitCode"
                    ]
                )
            s.Advance 46.0
            yield s.Receipt(2, "toolu_4", "cell", "0")

            yield!
                s.End(
                    TurnResult.Done(
                        "Migrated 37 call sites to RetryPolicy.",
                        [
                            {
                                Kind = "command"
                                Summary = "dotnet test tests/Billing → 214 passed"
                                Detail = Json.Null
                            }
                        ],
                        Some "dotnet test tests/Billing"
                    )
                )
        ]

    s, msgs

/// What a model call used, as CodeAct records it.
let used (input: int) (output: int) (cost: decimal) : ReplyUsage =
    {
        Model =
            {
                Provider = "anthropic"
                Model = "claude-opus-5-5"
            }
        Tokens =
            { Usage.zero with
                Input = input
                Output = output
            }
        Context = Some 1_000_000
        Cost = Some cost
    }

/// Decisions of the ledger for the decisions panel (T303a): their events made by the ledger's own machine
/// (`Decision.handle`), so they are what a host stores, and their summaries as `ledger/list` gives them.
module Ledger =
    open Lem.Ledger

    let private second = 1_000_000L

    /// The session `finishedTurn` scripts.
    let session = "01JD2W7Z9Q0000000000000000"

    /// The host's repository (its portable id).
    let repo = "r-0123456789abcdef"

    let agent = Actor.Agent "build"
    let alice = UserId "user:alice"
    let bob = UserId "user:bob"

    let private option (key: string) (title: string) (body: string option) : Opt =
        {
            Key = Key key
            Title = title
            Body = body
            Preview = None
        }

    /// A decision opened by the agent `build`.
    let request (key: string) (question: string) (scope: Scope) (response: Response) (options: Opt list) : OpenRequest =
        {
            Key = Key key
            Question = question
            Context = ""
            Response = response
            Scope = scope
            Anchors = []
            Origin = Origin.Direct
            Options = options
            Criteria = []
        }

    let private principal (actor: Actor) =
        match actor with
        | Actor.Person user -> user.Value
        | Actor.Agent _ -> alice.Value

    /// Handles commands from a state: the state they leave and their stored events (a refused one fails).
    let handle
        (decision: DecisionId)
        (state: DecisionState)
        (steps: (Actor * int * LedgerOp) list)
        : DecisionState * StoredEvent list =
        steps
        |> List.fold
            (fun (state, events) (actor, minute, op) ->
                let command: LedgerCommand =
                    {
                        Decision = decision
                        Op = op
                        Actor = actor
                        By = principal actor
                        At = start + int64 minute * 60L * second
                    }

                match Decision.handle state command with
                | Ok stored -> List.fold Decision.evolve state stored, events @ stored
                | Error e -> failwith ("refused: " + string e))
            (state, [])

    /// A decision opened, then what the steps did to it: its id and stored events.
    let decision (request: OpenRequest) (steps: (Actor * int * LedgerOp) list) : DecisionId * StoredEvent list =
        let id = Hash.decisionId request.Scope request.Key

        let _, events =
            handle id Decision.initial ((agent, 0, LedgerOp.Open request) :: steps)

        id, events

    /// A decision as `ledger/list` gives it.
    let summary (git: GitStatus option) (events: StoredEvent list) : DecisionSummary =
        let state = Decision.replay events
        let record = state.Decision.Value

        {
            Id = record.Id
            Key = record.Opening.Key
            Question = record.Opening.Question
            Scope = record.Scope
            Status = record.Status
            Seq = state.Seq
            Why = Decision.why record
            Stale = record.Stale
            Lost = record.Lost
            Checks = []
            Conflict = record.Conflict
            Git = git
        }

    let private repoAt (path: string option) = Scope.Repo { Repo = repo; Path = path }

    /// This session's open decision: two options, a criterion, a finding, a suggestion and a drafted why.
    let retry =
        decision
            { request
                  "retry"
                  "How should billing retry failed charges?"
                  (Scope.Session session)
                  Response.OneOf
                  [
                      option "a" "Retry with backoff" (Some "Exponential, capped at 30 s.")
                      option "b" "Fail fast" None
                  ] with
                Context = "Charges fail transiently about 1% of the time."
                Criteria =
                    [
                        {
                            Key = Key "latency"
                            Title = "Latency"
                            Body = Some "p99 under 200 ms."
                        }
                    ]
            }
            [
                agent,
                1,
                LedgerOp.AddFinding
                    {
                        Id = FindingId "f1"
                        Text = "The provider retries idempotent charges itself."
                        Evidence = []
                        Option = Some(Key "a")
                        Criterion = None
                        By = agent
                    }
                agent, 2, LedgerOp.Suggest(Answer.Choose(Key "a"), "transient failures dominate")
                agent, 3, LedgerOp.DraftWhy(1, "Most failures are transient.")
            ]

    /// The repository's settled decision under `src/billing`: a confirmed finding, a person's why, and a code
    /// span lost since (stale).
    let cache =
        let span: Span = { Start = 10; End = 24 }
        let lost = Anchor.CodeSpan("src/billing/Cache.cs", span, "sha256:00")

        decision
            { request
                  "cache"
                  "Cache exchange rates for how long?"
                  (repoAt (Some "src/billing"))
                  Response.OneOf
                  [ option "hour" "One hour" None; option "day" "One day" None ] with
                Anchors = [ lost; Anchor.Topic "rates" ]
                Criteria =
                    [
                        {
                            Key = Key "fresh"
                            Title = "Freshness"
                            Body = None
                        }
                    ]
            }
            [
                agent,
                1,
                LedgerOp.AddFinding
                    {
                        Id = FindingId "f1"
                        Text = "Rates move less than 0.1% an hour."
                        Evidence = []
                        Option = Some(Key "hour")
                        Criterion = Some(Key "fresh")
                        By = agent
                    }
                Actor.Person alice, 2, LedgerOp.SettleFinding(FindingId "f1", FindingStatus.Confirmed)
                Actor.Person alice, 3, LedgerOp.Settle(Answer.Choose(Key "hour"), Some "revisit after the audit", 0)
                Actor.Person alice, 4, LedgerOp.SetWhy "Rates barely move within an hour."
                Actor.Agent Decision.Anchorer, 5, LedgerOp.LoseAnchor lost
            ]

    /// The repository's conflicted decision: alice and bob settled it apart (two clones), and the histories met.
    let queue =
        let id, opened =
            decision
                (request
                    "queue"
                    "Which queue carries invoices?"
                    (repoAt None)
                    Response.OneOf
                    [ option "sqs" "SQS" None; option "kafka" "Kafka" None ])
                []

        let state = Decision.replay opened

        let _, settledA =
            handle id state [ Actor.Person alice, 5, LedgerOp.Settle(Answer.Choose(Key "sqs"), None, 0) ]

        let _, settledB =
            handle
                id
                state
                [
                    Actor.Person bob, 7, LedgerOp.Settle(Answer.Choose(Key "kafka"), Some "we run Kafka already", 0)
                ]

        id, opened @ settledA @ settledB

    /// The repository's settled decision whose history went missing (a reset dropped its commit).
    let timeouts =
        decision
            (request "timeouts" "Time out payment calls after?" (repoAt None) Response.Text [])
            [ Actor.Person alice, 2, LedgerOp.Settle(Answer.Text "5 s", None, 0) ]

    /// The repository's open decision, only on another branch.
    let naming =
        decision (request "naming" "Call them invoices or bills?" (repoAt None) Response.YesNo []) []

    /// Another session's discarded decision.
    let dropped =
        decision
            (request "dropped" "Log card numbers?" (Scope.Session "01OTHER") Response.YesNo [])
            [ Actor.Person alice, 1, LedgerOp.Discard ]

    /// Where each decision's history in git is.
    let missing = GitStatus.Missing [ EventHash "sha256:aa"; EventHash "sha256:bb" ]

    /// The decisions as `ledger/list` gives them (in id order, as the host does).
    let summaries () : DecisionSummary list =
        [
            summary None (snd retry)
            summary (Some GitStatus.Present) (snd cache)
            summary (Some GitStatus.Present) (snd queue)
            summary (Some missing) (snd timeouts)
            summary (Some GitStatus.Elsewhere) (snd naming)
            summary None (snd dropped)
        ]
        |> List.sortBy (fun d -> d.Id.Value)

    /// The workspace's git checkout (`ledger/workspace`): on `main`, the settled cache decision not committed.
    let workspace: LedgerWorkspace =
        {
            Git = true
            Branch = Some "main"
            Head = Some "4f2a9c1"
            Uncommitted = [ fst cache ]
        }

    /// What the TUI receives on opening a decision: `ledger/get`'s answer, then the subscription's events.
    let opened (git: GitStatus option) (id: DecisionId, events: StoredEvent list) : Msg list =
        Msg.DecisionView(
            id,
            {
                State = Decision.replay events
                Git = git
            }
        )
        :: (events
            |> List.mapi (fun i e -> Msg.DecisionEvent { Seq = int64 (i + 1); Event = e }))

/// The grants view's fixtures (T303b): a request with suggestions, grants as `grants/list` gives them, and the
/// grants log's events.
module Grants =
    let private hour = 3_600_000_000L

    /// The session the screens show.
    let session = "01JD2W7Z9Q0000000000000000"

    /// `grantRequest`'s request, changed.
    let private requested (msg: Msg) (change: GrantRequest -> GrantRequest) : Msg =
        match msg with
        | Msg.Grant({ Event = GrantEvent.Requested request } as notice) ->
            Msg.Grant
                { notice with
                    Event = GrantEvent.Requested(change request)
                }
        | other -> other

    /// A request of the session that suggests broader patterns for a persistent answer, and offers every scope.
    let suggesting (seq: int64) (id: string) : Msg =
        requested (grantRequest seq id (Some session) "Run npm run build") (fun request ->
            { request with
                Resource = "npm run build"
                Evidence =
                    [
                        {
                            Label = "command"
                            Text = "npm run build"
                        }
                    ]
                Suggestions = [ "npm run *"; "npm *" ]
                Offer = [ ScopeKind.Once; ScopeKind.Session; ScopeKind.Repo; ScopeKind.Host ]
                Requester =
                    { request.Requester with
                        Principal = "user:local-os-user:alice"
                        Agent = Some "build"
                    }
            })

    let private grant
        (id: string)
        (action: string)
        (resource: string)
        (effect: GrantEffect)
        (scope: GrantScope)
        (at: int64)
        (reason: string option)
        : Grant =
        {
            Id = GrantId id
            Action = ActionName.create action
            Resource = resource
            Effect = effect
            Scope = scope
            By = "user:local-os-user:alice"
            At = at
            Expires = None
            Reason = reason
            Origin = GrantOrigin.Direct "cli"
        }

    /// Allow `npm run *` in the session, answered to a request.
    let npm =
        { grant "gr-1" "shell.exec" "npm run *" GrantEffect.Allow (GrantScope.Session session) (start - 2L * hour) None with
            Origin = GrantOrigin.Answer(RequestId "g-0")
        }

    /// Never write under /etc, host-wide, with a reason, until a time.
    let etc =
        { grant
              "gr-2"
              "fs.write"
              "/etc/**"
              GrantEffect.Deny
              GrantScope.Host
              (start - hour)
              (Some "system files stay untouched") with
            Expires = Some(start + 24L * hour)
        }

    /// Auto approvals for the session (Q5 a: shown and revoked like any other).
    let auto =
        grant
            "gr-3"
            "approvals.auto"
            "workspace"
            GrantEffect.Allow
            (GrantScope.Session session)
            (start - 30L * 60_000_000L)
            None

    /// A fetch allowed in the repository, revoked since.
    let fetch =
        grant
            "gr-4"
            "net.fetch"
            "https://registry.npmjs.org/*"
            GrantEffect.Allow
            (GrantScope.Repo { Repo = "billing"; Path = None })
            (start - 3L * hour)
            None

    /// A once answer, spent on its request.
    let once =
        { grant
              "gr-5"
              "shell.exec"
              "make test"
              GrantEffect.Allow
              (GrantScope.Once(RequestId "g-00"))
              (start - 4L * hour)
              None with
            Origin = GrantOrigin.Answer(RequestId "g-00")
        }

    let private revocation: Revocation =
        {
            Grant = fetch.Id
            By = "user:local-os-user:alice"
            At = start - hour
            Reason = Some "done with the upgrade"
        }

    let private active (grant: Grant) : GrantEntry =
        {
            Grant = grant
            Status = GrantStatus.Active
        }

    /// What `grants/list` gives, at sequence number 20: the grants in force, or all of them.
    let listed (all: bool) : GrantList =
        {
            Seq = 20L
            Grants =
                [
                    active npm
                    active etc
                    active auto
                    if all then
                        {
                            Grant = fetch
                            Status = GrantStatus.Revoked revocation
                        }

                        {
                            Grant = once
                            Status = GrantStatus.Spent
                        }
                ]
        }

    /// An event of the grants log, numbered.
    let event (seq: int64) (event: GrantEvent) : Msg = Msg.Grant { Seq = seq; Event = event }

    /// A grant made by the person (`grants/grant` or the CLI).
    let made (seq: int64) (id: string) (resource: string) : Msg =
        event seq (GrantEvent.Granted(grant id "shell.exec" resource GrantEffect.Allow GrantScope.Host start None))

    /// A grant revoked.
    let revoked (seq: int64) (grant: Grant) : Msg =
        event
            seq
            (GrantEvent.Revoked
                {
                    Grant = grant.Id
                    By = "user:local-os-user:bob"
                    At = start
                    Reason = None
                })

    /// A grant expired.
    let expired (seq: int64) (grant: Grant) : Msg =
        event seq (GrantEvent.Expired { Grant = grant.Id; At = start })
