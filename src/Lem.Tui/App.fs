namespace Lem.Tui

open System
open Lem.Contracts
open Lem.Machines
open Lem.Machines.Host
open Lem.Prompt
open Lem.Sessions
open Lem.Store
open Lem.Grants

/// What the TUI knows before it connects: where it runs and what it may show.
type Setup =
    {
        /// The product's name (`Lem.Product.Name`), for the header.
        Product: string
        /// The binary's name, for hints such as `lem trust`.
        Binary: string
        Workspace: string
        /// The main model, when the client knows it (embedded mode reads the host's resolution).
        Model: string option
        /// Whether the project is trusted: if not, its config is not read (spec §18).
        Trusted: bool
        /// What a person should know about the host's setup (an extension that failed to load, …).
        Warnings: string list
        /// The prefix of this run's idempotency keys: unique per run, so a key is one intent.
        Keys: string
        /// What the terminal draws (its colour depth, its background).
        Terminal: Terminal
        /// The theme asked for (`tui.theme`).
        Theme: ThemeChoice
        /// Whether the person signed in owns the host: only owners settle and discard decisions
        /// (`ledger/settle`, `ledger/discard`), so only their TUI shows decision cards (T301g).
        Owner: bool
    }

    override this.ToString() = $"setup {this.Workspace}"

/// The session the TUI shows.
type SessionInfo =
    {
        Id: string
        Title: string option
        Environment: string
        /// Where it works.
        Workspace: string
    }

    override this.ToString() = this.Id

/// The session's environment, as `env/get` reports it.
type EnvInfo =
    {
        Id: string
        Name: string
        Provider: string
        Phase: string
        /// What a person must be told while it exists: that it runs unsandboxed although the host
        /// asked for a sandbox, …
        Warnings: string list
        /// The sandbox driver of its processes, once it is ready (`none`: off, the default).
        Sandbox: string option
        /// The branch its workspace has checked out.
        Branch: string option
        /// The names of the variables its commands got (never their values).
        Variables: string list
    }

    override this.ToString() = $"{this.Name} ({this.Provider})"

/// How the grants guard decides the session's commands (`session/approvals`; docs/modules/codeact.md,
/// "Approval modes").
type ApprovalsInfo =
    {
        /// `ask`, `auto` (auto approvals run commands written plainly in the workspace), `deny` or
        /// `yolo` (everything runs without asking).
        Mode: string
        /// The host's `codeact.grants.mode` for the session.
        Configured: string
        /// The sandbox driver that confines the session's commands; `None`: they run with the user's
        /// rights (the default).
        Sandbox: string option
        /// Why yolo approvals are on, or auto approvals on or off.
        Reason: string
    }

    override this.ToString() = "approvals " + this.Mode

[<RequireQualifiedAccess>]
type Phase =
    /// Connecting, creating or resuming the session (creating its environment can ask for grants).
    | Starting of what: string
    | Ready
    /// The session could not be started, or the connection ended.
    | Stopped of reason: string

    override this.ToString() =
        match this with
        | Starting what -> "starting: " + what
        | Ready -> "ready"
        | Stopped reason -> "stopped: " + reason

/// A transient line under the transcript.
type Notice =
    {
        Text: string
        IsError: bool
        /// When it goes away (microseconds since the epoch).
        Until: int64
    }

    override this.ToString() = this.Text

/// What the person is asked: a permission, a decision, a question. The first open one has the
/// keyboard (a question shares it with the editor, whose text is the answer).
[<RequireQualifiedAccess>]
type Card =
    | Grant of GrantRequest
    /// What happened to a call that was running when the host stopped (`decision.outcomeUnknown`).
    | Decision of
        PendingRequest *
        question: string *
        action: string *
        output: string *
        options: (string * string * string) list
    | Confirm of PendingRequest * message: string
    | Choice of PendingRequest * question: string * options: string list
    /// The agent's question (`agent.question`), answered with text.
    | Question of PendingRequest * question: string
    /// A decision of the ledger the session waits for (`ledger.decision`: `lem.ledger.ask`, or the agent's
    /// question, T301g), for owners: settled with `ledger/settle` (text from the editor, yes or no, or option
    /// keys), or discarded.
    | Ledger of PendingRequest * Lem.Ledger.DecisionAsk

    member this.Id: string =
        match this with
        | Grant request -> "grant/" + request.Id.Value
        | Decision(request, _, _, _, _)
        | Confirm(request, _)
        | Choice(request, _, _)
        | Question(request, _)
        | Ledger(request, _) -> request.Request.Id

    override this.ToString() = this.Id

/// An agent the session may invoke (`agent/list`): what `@` completes in the prompt.
type AgentChoice =
    {
        Name: string
        Description: string
        Input: string
        Output: string
    }

    override this.ToString() = "@" + this.Name

/// An input of a workflow of the catalog (`workflow/list`).
type WorkflowInput =
    {
        Name: string
        /// `string`, `number`, `integer`, `boolean`, `object`, `array` or `any`.
        Type: string
        Description: string
        /// Its value when none is given; an input without one is required.
        Default: Json option
    }

    member this.Required = this.Default.IsNone

    override this.ToString() = $"input {this.Name} ({this.Type})"

/// A workflow of the catalog (`workflow/list`): what `/workflow` offers.
type WorkflowChoice =
    {
        Name: string
        Description: string
        Inputs: WorkflowInput list
        /// Offered as a command of its own (`/<name>`).
        Command: bool
    }

    override this.ToString() = "workflow " + this.Name

/// A field of a workflow's inputs form: the input and what is written in it.
type FormField =
    {
        Input: WorkflowInput
        Editor: Editor
    }

    override this.ToString() = "field " + this.Input.Name

/// The form for a workflow's inputs (T305c), open while it has the keyboard: one field per input, its
/// default filled in.
type WorkflowForm =
    {
        Workflow: WorkflowChoice
        Fields: FormField list
        /// The field being written.
        Selected: int
    }

    override this.ToString() = "form " + this.Workflow.Name

[<RequireQualifiedAccess>]
module WorkflowForm =
    /// How a value is written in a field: a string as it is, anything else as JSON.
    let text (value: Json) : string =
        match value with
        | Json.String text -> text
        | other -> string other

    let create (workflow: WorkflowChoice) : WorkflowForm =
        {
            Workflow = workflow
            Fields =
                workflow.Inputs
                |> List.map (fun input ->
                    {
                        Input = input
                        Editor = Editor.ofText (input.Default |> Option.map text |> Option.defaultValue "")
                    })
            Selected = 0
        }

    /// What a field takes, in a word.
    let kind (input: WorkflowInput) : string =
        match input.Type with
        | "string" -> "text"
        | "number" -> "number"
        | "integer" -> "integer"
        | "boolean" -> "boolean"
        | "object" -> "object"
        | "array" -> "array"
        | _ -> "JSON"

    let private isInteger (text: string) =
        let digits = if text.StartsWith '-' then text.Substring 1 else text
        digits <> "" && digits |> Seq.forall (fun c -> c >= '0' && c <= '9')

    /// What a field gives, checked against its input's type: `Ok None` leaves the input to its default
    /// (the default as filled in, or an optional field left empty); `Error` says what is wrong.
    let value (field: FormField) : Result<Json option, string> =
        let input = field.Input
        let written = field.Editor.Text
        let trimmed = written.Trim()

        let empty = trimmed = ""

        let json (check: Json -> bool) (problem: string) =
            match Json.parse trimmed with
            | Ok value when check value -> Ok(Some value)
            | Ok _ -> Error problem
            | Error _ -> Error "not JSON"

        if input.Default |> Option.exists (fun d -> text d = written) then
            Ok None
        elif empty then
            if input.Required then Error "required" else Ok None
        else
            match input.Type with
            | "string" -> Ok(Some(Json.String written))
            | "number" ->
                match Json.parse trimmed with
                | Ok(Json.Number _ as number) -> Ok(Some number)
                | _ -> Error "not a number"
            | "integer" ->
                match Json.parse trimmed with
                | Ok(Json.Number _ as number) when isInteger trimmed -> Ok(Some number)
                | _ -> Error "not a whole number"
            | "boolean" ->
                match trimmed with
                | "true" -> Ok(Some(Json.Bool true))
                | "false" -> Ok(Some(Json.Bool false))
                | _ -> Error "true or false"
            | "object" ->
                json
                    (function
                    | Json.Object _ -> true
                    | _ -> false)
                    "not a JSON object"
            | "array" ->
                json
                    (function
                    | Json.Array _ -> true
                    | _ -> false)
                    "not a JSON array"
            // `any` (and a type this TUI does not know): JSON, else text.
            | _ ->
                match Json.parse trimmed with
                | Ok value -> Ok(Some value)
                | Error _ -> Ok(Some(Json.String written))

    /// The inputs to start the workflow with, or the fields that are wrong (their index and problem).
    let inputs (form: WorkflowForm) : Result<Json, (int * string) list> =
        let results = form.Fields |> List.map value

        match
            results
            |> List.indexed
            |> List.choose (fun (i, result) ->
                match result with
                | Error problem -> Some(i, problem)
                | Ok _ -> None)
        with
        | [] ->
            List.zip form.Fields results
            |> List.choose (fun (field, result) ->
                match result with
                | Ok(Some value) -> Some(field.Input.Name, value)
                | _ -> None)
            |> Json.Object
            |> Ok
        | problems -> Error problems

/// A run the TUI follows (T215): workflows started here, runs opened in the runs panel and the
/// workspace's active runs. Its state as folded from its log; the runs panel and the sidebar show it
/// (its steps make no notices, T305c).
type FollowedRun =
    {
        Name: string
        State: Lem.Runs.RunState option
    }

    override this.ToString() = "followed " + this.Name

[<RequireQualifiedAccess>]
module FollowedRun =
    let create (name: string) : FollowedRun = { Name = name; State = None }

    /// Folds an item of the run's log: the run as it is now.
    let fold (item: Feed<Lem.Runs.RunState, Lem.Runs.Event>) (run: FollowedRun) : FollowedRun =
        let state =
            match item, run.State with
            | Feed.Reset snapshot, _ -> snapshot.State
            | Feed.Next recorded, Some state -> Lem.Runs.Run.evolve state recorded.Event
            | Feed.Next recorded, None -> Lem.Runs.Run.evolve Lem.Runs.Run.initial recorded.Event

        { run with State = Some state }

/// A run of the host, as `run/list` gives it (T215).
type RunListItem =
    {
        Run: string
        Kind: string
        Title: string
        /// Where it was started, and by which session (T215c).
        Workspace: string option
        Session: string option
        /// Its status in a word, what it spent, when it started and ended, what it waits on.
        Status: string
        Usd: decimal
        CreatedAt: int64
        EndedAt: int64 option
        Waiting: string option
        /// Its latest progress note (T304j), on its first line.
        Note: string option
    }

    override this.ToString() =
        $"{this.Kind} {this.Title} ({this.Run})"

/// The runs panel (`/runs`, spec §19.3, T215): the host's runs, newest first, or one run's timeline.
type RunsPanel =
    {
        Entries: RunListItem list
        Loading: bool
        /// The run whose timeline is shown; `None`: the list.
        Open: string option
        /// The row selected: a run of the list, or a step of the timeline.
        Selected: int
        /// Steps whose child runs are shown under them (`<run>/<step>`).
        Expanded: Set<string>
        /// The raise being written (`b`, T215b): dollars, then optionally steps.
        Raise: Editor option
    }

    override this.ToString() =
        match this.Open with
        | Some run -> "runs panel: " + run
        | None -> $"runs panel ({this.Entries.Length})"

[<RequireQualifiedAccess>]
module RunListItem =
    /// A run known by its id, kind and title only.
    let create (run: string) (kind: string) (title: string) : RunListItem =
        {
            Run = run
            Kind = kind
            Title = title
            Workspace = None
            Session = None
            Status = ""
            Usd = 0m
            CreatedAt = 0L
            EndedAt = None
            Waiting = None
            Note = None
        }

[<RequireQualifiedAccess>]
module RunsPanel =
    let empty: RunsPanel =
        {
            Entries = []
            Loading = true
            Open = None
            Selected = 0
            Expanded = Set.empty
            Raise = None
        }

/// Which statuses the decisions panel lists (T303a): what needs a person (open and conflicted, the default),
/// one status, or every decision.
[<RequireQualifiedAccess>]
type StatusFilter =
    | Pending
    | Open
    | Settled
    | Conflicted
    | All

    override this.ToString() =
        match this with
        | Pending -> "open + conflicted"
        | Open -> "open"
        | Settled -> "settled"
        | Conflicted -> "conflicted"
        | All -> "all"

/// Which scopes the decisions panel lists (T303a): every decision, this session's, or the repository's.
[<RequireQualifiedAccess>]
type ScopeFilter =
    | All
    | Session
    | Repo

    override this.ToString() =
        match this with
        | All -> "all"
        | Session -> "this session"
        | Repo -> "this repo"

/// Which decisions the decisions panel lists by where their history in git is (T303a, P3 a: by
/// `GitStatus`): all of them, those of this branch (present, or never in git), those only on another
/// branch (`Elsewhere`), or those whose history is missing (`Missing`).
[<RequireQualifiedAccess>]
type BranchFilter =
    | All
    | Here
    | Elsewhere
    | Missing

    override this.ToString() =
        match this with
        | All -> "all"
        | Here -> "this branch"
        | Elsewhere -> "other branches"
        | Missing -> "history missing"

/// What the decisions panel offers on the decision it shows (T303a): the status decides it
/// (`App.decisionControls`), and only the host's owner gets any.
[<RequireQualifiedAccess>]
type DecisionControl =
    /// Settle an open decision (the decision card's choices, a note, a drafted why adopted).
    | Settle
    /// Write why (open or settled).
    | Why
    /// Reopen a settled decision.
    | Reopen
    /// Discard an open or settled decision.
    | Discard
    /// Promote a session decision (open or settled) to the host's repository.
    | Promote
    /// Put one candidate of a conflicted decision in force.
    | Resolve

    override this.ToString() =
        match this with
        | Settle -> "settle"
        | Why -> "why"
        | Reopen -> "reopen"
        | Discard -> "discard"
        | Promote -> "promote"
        | Resolve -> "resolve"

/// What a line being written in the decisions panel's detail is for.
[<RequireQualifiedAccess>]
type DecisionEdit =
    /// The answer to a decision that takes text.
    | Answer
    /// The note sent with the settlement.
    | Note
    /// Why it was settled (`ledger/setWhy`).
    | Why
    /// The path prefix of a promotion (empty: the whole repository).
    | Promote

    override this.ToString() =
        match this with
        | Answer -> "answer"
        | Note -> "note"
        | Why -> "why"
        | Promote -> "promote"

/// A command of the decisions panel (T303a): what a person does to a decision.
[<RequireQualifiedAccess>]
type DecisionCommand =
    | Settle of Lem.Ledger.SettleParams
    | SetWhy of Lem.Ledger.SetWhyParams
    | Reopen of Lem.Ledger.ReopenParams
    | Discard of Lem.Ledger.DiscardParams
    | Promote of Lem.Ledger.PromoteParams
    | Resolve of Lem.Ledger.ResolveConflictParams

    /// The decision it acts on.
    member this.Decision: Lem.Ledger.DecisionId =
        match this with
        | Settle p -> p.Decision
        | SetWhy p -> p.Decision
        | Reopen p -> p.Decision
        | Discard p -> p.Decision
        | Promote p -> p.Decision
        | Resolve p -> p.Decision

    /// What it does, in a word (`settled`, …), for the panel's notice.
    member this.Done: string =
        match this with
        | Settle _ -> "settled"
        | SetWhy _ -> "why written"
        | Reopen _ -> "reopened"
        | Discard _ -> "discarded"
        | Promote _ -> "promoted"
        | Resolve _ -> "conflict resolved"

    /// Its idempotency key.
    member this.Key: string option =
        match this with
        | Settle p -> p.Key
        | SetWhy p -> p.Key
        | Reopen p -> p.Key
        | Discard p -> p.Key
        | Promote p -> p.Key
        | Resolve p -> p.Key

    override this.ToString() =
        match this with
        | Settle p -> string p
        | SetWhy p -> string p
        | Reopen p -> string p
        | Discard p -> string p
        | Promote p -> string p
        | Resolve p -> string p

/// The decision the decisions panel shows (T303a): its state as `ledger/get` gave it, then as its events
/// (`ledger/subscribe`, replayed from the first and then live) fold it, and its history.
type DecisionDetail =
    {
        Decision: Lem.Ledger.DecisionId
        /// `ledger/get`'s answer, once it came.
        View: Lem.Ledger.DecisionView option
        /// The fold of the events the subscription sent (`Decision.evolve`).
        Folded: Lem.Ledger.DecisionState
        /// Its events, in order: the history.
        Events: Lem.Ledger.StoredEvent list
        /// Where its history in git is now: `ledger/get`'s, then `ledger/gitStatus`'s.
        Git: Lem.Ledger.GitStatus option
        /// `Git` came from `ledger/gitStatus`: a `ledger/get` answered later does not replace it.
        GitFed: bool
        /// Rows scrolled from the top.
        Scroll: int
        /// A line being written, and what for.
        Edit: (DecisionEdit * Editor) option
        /// The options marked on a decision that takes many.
        Marked: Set<string>
        /// Whether the latest drafted why is adopted when settling.
        Adopt: bool
        /// The note sent with the settlement.
        Note: string option
        /// The discard waits for `x` a second time.
        Discarding: bool
    }

    override this.ToString() = "decision " + this.Decision.Value

[<RequireQualifiedAccess>]
module DecisionDetail =
    let create (decision: Lem.Ledger.DecisionId) : DecisionDetail =
        {
            Decision = decision
            View = None
            Folded = Lem.Ledger.Decision.initial
            Events = []
            Git = None
            GitFed = false
            Scroll = 0
            Edit = None
            Marked = Set.empty
            Adopt = false
            Note = None
            Discarding = false
        }

    /// The decision's state now: the subscription's fold once it caught up with `ledger/get`'s.
    let state (detail: DecisionDetail) : Lem.Ledger.DecisionState option =
        match detail.View with
        | Some view when view.State.Seq > detail.Folded.Seq -> Some view.State
        | _ when detail.Folded.Decision.IsSome -> Some detail.Folded
        | Some view -> Some view.State
        | None -> None

    /// The decision's record now.
    let record (detail: DecisionDetail) : Lem.Ledger.DecisionRecord option = state detail |> Option.bind _.Decision

/// The decisions panel (`/decisions`, spec §19.4, T303a): the ledger's decisions as `ledger/list` gave them,
/// filtered here, or one decision in detail.
type DecisionsPanel =
    {
        Loading: bool
        Status: StatusFilter
        Scope: ScopeFilter
        Branch: BranchFilter
        /// The row selected among the decisions the filters leave.
        Selected: int
        /// The decision shown; `None`: the list.
        Detail: DecisionDetail option
        /// A line about the last command: what it did, or why the host refused it (`true`).
        Line: (string * bool) option
    }

    override this.ToString() =
        match this.Detail with
        | Some detail -> "decisions panel: " + detail.Decision.Value
        | None -> "decisions panel"

[<RequireQualifiedAccess>]
module DecisionsPanel =
    let empty: DecisionsPanel =
        {
            Loading = true
            Status = StatusFilter.Pending
            Scope = ScopeFilter.All
            Branch = BranchFilter.All
            Selected = 0
            Detail = None
            Line = None
        }

/// The grants view (`/grants`, spec §19.4, T303b): the pending requests (the model's), the grants `grants/list`
/// gave and the grants log's events keep live, a request answered from it, or a grant in detail.
type GrantsPanel =
    {
        /// Waiting for `grants/list`.
        Loading: bool
        /// Every grant ever made (`a`), or only those in force.
        All: bool
        /// The grants log's sequence number the grants are as of: later events fold into them.
        Seq: int64
        /// The grants listed, then those made since; a status changes in place (only active ones show unless
        /// `All`).
        Entries: GrantEntry list
        /// The row selected: the pending requests first, then the grants.
        Selected: int
        /// The pending request being answered with its card's keys.
        Request: RequestId option
        /// The grant shown in detail.
        Detail: GrantId option
        /// The reason of a revoke being written (owners only): `Enter` revokes, `Esc` cancels.
        Revoking: Editor option
        /// A line about the last revoke: done, or why the host refused it (`true`).
        Line: (string * bool) option
    }

    override this.ToString() =
        match this.Request, this.Detail with
        | Some request, _ -> "grants view: " + request.Value
        | None, Some grant -> "grants view: " + grant.Value
        | None, None -> "grants view"

[<RequireQualifiedAccess>]
module GrantsPanel =
    let create (all: bool) : GrantsPanel =
        {
            Loading = true
            All = all
            Seq = 0L
            Entries = []
            Selected = 0
            Request = None
            Detail = None
            Revoking = None
            Line = None
        }

    /// Folds an event of the grants log into the grants (`seq` its number): a grant made is added, a revoked or
    /// expired one changes its status; events the list already had change nothing.
    let fold (seq: int64) (event: GrantEvent) (panel: GrantsPanel) : GrantsPanel =
        if panel.Loading || seq <= panel.Seq then
            panel
        else
            let set (id: GrantId) (status: GrantStatus) =
                panel.Entries
                |> List.map (fun entry ->
                    if entry.Grant.Id = id then
                        { entry with Status = status }
                    else
                        entry)

            let entries =
                match event with
                | GrantEvent.Granted grant when not (panel.Entries |> List.exists (fun e -> e.Grant.Id = grant.Id)) ->
                    let status =
                        match grant.Scope with
                        | GrantScope.Once _ -> GrantStatus.Spent
                        | _ -> GrantStatus.Active

                    panel.Entries @ [ { Grant = grant; Status = status } ]
                | GrantEvent.Revoked revocation -> set revocation.Grant (GrantStatus.Revoked revocation)
                | GrantEvent.Expired expiry -> set expiry.Grant (GrantStatus.Expired expiry.At)
                | _ -> panel.Entries

            { panel with
                Seq = seq
                Entries = entries
            }

/// A file a turn changed, or that undoing it puts back: how it changed (`added`, `modified`,
/// `deleted`) and its path in the workspace.
type ChangedFile =
    {
        Kind: string
        Path: string
    }

    override this.ToString() = this.Kind + " " + this.Path

/// What the agent changed in a turn (`session/changes`, T205b): its files, the lines its patch adds
/// and removes, and the patch (`Truncated`: cut by the host).
type ChangesInfo =
    {
        Turn: int
        Files: ChangedFile list
        Added: int
        Removed: int
        Patch: string
        Truncated: bool
    }

    override this.ToString() =
        $"turn {this.Turn}: {this.Files.Length} files +{this.Added} -{this.Removed}"

/// What undoing a turn would do (`session/undo`'s preview): the workspace's tree it applies to, the
/// files it puts back and those it keeps (changed again since).
type UndoInfo =
    {
        Turn: int
        Tree: string
        Revert: ChangedFile list
        Kept: ChangedFile list
    }

    override this.ToString() =
        $"undo turn {this.Turn}: {this.Revert.Length} files back, {this.Kept.Length} kept"

/// What arrives in the TUI's loop.
[<RequireQualifiedAccess>]
type Msg =
    | Key of Key
    | Resized of width: int * height: int
    /// The time now (microseconds since the epoch): durations and the spinner move on.
    | Tick of now: int64
    | Starting of what: string
    | Started of SessionInfo
    | StartFailed of reason: string
    | Env of EnvInfo
    | Session of Feed<SessionState, Event>
    | Context of Recorded<ContextEvent>
    /// What the model is writing in a running turn (not recorded yet): text its reply adds, or a
    /// tool call it started; `fresh` starts a new model call.
    | Streaming of turn: int * fresh: bool * text: string * tool: string option
    | GrantsPending of PendingList
    | Grant of GrantNotice
    /// A command finished: what it was, and why it failed if it did.
    | Sent of what: string * Result<unit, string>
    /// An answer was refused or could not be sent: the card can be answered again.
    | AnswerFailed of card: string * reason: string
    | Disconnected of reason: string
    /// The host's sessions (`session/list`), for the session picker.
    | Sessions of SessionInfo list
    /// The agents the session may invoke (`agent/list`).
    | Agents of AgentChoice list
    /// The workflows of the catalog (`workflow/list`).
    | Workflows of WorkflowChoice list
    /// A workflow started from the TUI: its run and name (its events follow as `Run`).
    | WorkflowStarted of run: string * name: string
    /// An item of a followed run's log (`run/event`).
    | Run of run: string * Feed<Lem.Runs.RunState, Lem.Runs.Event>
    /// How the session's commands are decided now (`session/approvals`), after a switch if `switched`.
    | Approvals of ApprovalsInfo * switched: bool
    /// The host's runs (`run/list`), for the runs panel (T215).
    | RunList of RunListItem list
    /// A run relaunched or forked from the runs panel (T215b): its id and title (its events follow as `Run`).
    | RunStarted of run: string * title: string
    /// What the agent changed in a turn (`session/changes`, T205b).
    | Changes of ChangesInfo
    /// What undoing a turn would do (`session/undo` without `expect`): the person confirms it.
    | UndoPreview of UndoInfo
    /// A turn's changes were undone: the files put back.
    | Undone of turn: int * files: int
    /// Undoing a turn was refused or failed: the host's code (`moved`, `nothing`, …) and why.
    | UndoFailed of turn: int * code: string * reason: string
    /// The latest drafted why of a decision card's decision (`ledger/get`), by the card's draft key
    /// (`App.draftKey`); `None` when it has none.
    | Drafted of card: string * draft: Lem.Ledger.DraftedWhy option
    /// The ledger's decisions (`ledger/list`), for the decisions panel (T303a).
    | Decisions of Lem.Ledger.DecisionSummary list
    /// The workspace as the decisions panel's header shows it (`ledger/workspace`, T303a).
    | LedgerWorkspace of Lem.Ledger.LedgerWorkspace
    /// A decision's state (`ledger/get`), for the decisions panel's detail.
    | DecisionView of Lem.Ledger.DecisionId * Lem.Ledger.DecisionView
    /// An event of a decision the panel follows (`ledger/event`).
    | DecisionEvent of Lem.Ledger.LedgerNotice
    /// Where the followed decisions' histories in git are now (`ledger/gitStatus`).
    | DecisionsGit of Map<Lem.Ledger.DecisionId, Lem.Ledger.GitStatus>
    /// A command of the decisions panel was taken (`Ok`), or refused or failed, with why.
    | Decided of DecisionCommand * Result<unit, string>
    /// A decision card's settle or discard was taken (`ledger/settle`, `ledger/discard`), by its card.
    | CardDecided of card: string
    /// The grants (`grants/list`), every one or those in force (`all`), for the grants view (T303b).
    | GrantList of all: bool * GrantList
    /// `grants/list` failed (`all` as asked), with why.
    | GrantListFailed of all: bool * reason: string
    /// A revoke from the grants view was taken (`Ok`), or refused or failed, with why.
    | GrantRevoked of GrantId * Result<unit, string>

    override this.ToString() =
        match this with
        | Key key -> "key " + string key
        | Resized(w, h) -> $"resized {w}x{h}"
        | Tick now -> "tick " + string now
        | Starting what -> "starting " + what
        | Started info -> "started " + string info
        | StartFailed reason -> "start failed: " + reason
        | Env env -> "env " + string env
        | Session item -> "session " + string item
        | Context recorded -> "context " + string recorded.Seq
        | Streaming(turn, _, text, _) -> $"streaming turn {turn} ({text.Length} chars)"
        | GrantsPending list -> string list
        | Grant notice -> "grant " + string notice
        | Sent(what, Ok()) -> what + " sent"
        | Sent(what, Error e) -> what + " failed: " + e
        | AnswerFailed(card, reason) -> card + " not answered: " + reason
        | Disconnected reason -> "disconnected: " + reason
        | Sessions sessions -> $"sessions ({sessions.Length})"
        | Agents agents -> $"agents ({agents.Length})"
        | Workflows workflows -> $"workflows ({workflows.Length})"
        | WorkflowStarted(run, name) -> $"workflow {name} started ({run})"
        | Run(run, _) -> "run " + run
        | Approvals(info, _) -> string info
        | RunList runs -> $"runs ({runs.Length})"
        | RunStarted(run, title) -> $"run {title} started ({run})"
        | Changes changes -> string changes
        | UndoPreview undo -> string undo
        | Undone(turn, files) -> $"turn {turn} undone ({files} files)"
        | UndoFailed(turn, code, reason) -> $"undo of turn {turn} failed: {code}: {reason}"
        | Drafted(card, draft) -> $"drafted why of {card}: {draft}"
        | Decisions decisions -> $"decisions ({decisions.Length})"
        | LedgerWorkspace workspace -> string workspace
        | DecisionView(decision, view) -> $"decision {decision.Value}: {view}"
        | DecisionEvent notice -> "decision event " + string notice
        | DecisionsGit statuses -> $"git status of {statuses.Count} decisions"
        | Decided(command, Ok()) -> string command + " taken"
        | Decided(command, Error e) -> string command + " refused: " + e
        | CardDecided card -> card + " decided"
        | GrantList(_, list) -> string list
        | GrantListFailed(_, reason) -> "grants/list failed: " + reason
        | GrantRevoked(grant, Ok()) -> grant.Value + " revoked"
        | GrantRevoked(grant, Error e) -> grant.Value + " not revoked: " + e

/// What the TUI asks of the host, as data: the shell sends it over the client protocol.
[<RequireQualifiedAccess>]
type Cmd =
    | Prompt of session: string * key: string * text: string * mode: PromptMode
    | Interrupt of session: string * key: string
    | Answer of session: string * key: string * request: string * answer: Json
    | AnswerGrant of RequestId * GrantAnswer
    /// Ask for the grants (`grants/list`), every one or those in force: they arrive as `Msg.GrantList` (T303b).
    | ListGrants of all: bool
    /// A person revokes a grant from the grants view (`grants/revoke`): what came of it arrives as
    /// `Msg.GrantRevoked`.
    | RevokeGrant of RevokeParams
    /// Settle a decision (`ledger/settle`): the card it answers, and the params.
    | Settle of card: string * Lem.Ledger.SettleParams
    /// Discard a decision (`ledger/discard`): the card, and the params.
    | Discard of card: string * Lem.Ledger.DiscardParams
    /// Ask for a decision card's latest drafted why (`ledger/get`): it arrives as `Msg.Drafted`.
    | GetDraft of card: string * decision: Lem.Ledger.DecisionId
    /// Ask for the ledger's decisions (`ledger/list`, every status): they arrive as `Msg.Decisions` (T303a).
    | ListDecisions
    /// Ask for the workspace's branch and uncommitted decisions (`ledger/workspace`): `Msg.LedgerWorkspace`.
    | LedgerWorkspace
    /// Ask for a decision's state (`ledger/get`): it arrives as `Msg.DecisionView`.
    | GetDecision of Lem.Ledger.DecisionId
    /// Follow a decision's events (`ledger/subscribe`, replayed and then live): they arrive as
    /// `Msg.DecisionEvent` until `UnfollowDecision`.
    | FollowDecision of Lem.Ledger.DecisionId
    /// Stop following a decision's events (the subscription is cancelled).
    | UnfollowDecision of Lem.Ledger.DecisionId
    /// A person acts on a decision from the decisions panel: what came of it arrives as `Msg.Decided`.
    | Decide of DecisionCommand
    /// Variant overrides of the session (`session/overrides`): slots and their values.
    | Override of session: string * key: string * set: (string * Json) list
    /// Leave the session shown for a new one in this workspace.
    | NewSession
    /// Leave the session shown for this one.
    | OpenSession of id: string
    /// Ask for the host's sessions (they arrive as `Msg.Sessions`).
    | ListSessions
    /// Start a goal (`goal/start`): its objective and the command that verifies it.
    | StartGoal of session: string option * key: string * objective: string * verify: string
    /// Ask for the agents the session may invoke (they arrive as `Msg.Agents`).
    | ListAgents of session: string
    /// Ask for the workflows of the catalog (they arrive as `Msg.Workflows`).
    | ListWorkflows
    /// Start a workflow of the catalog with its inputs (`workflow/start`), then follow its run.
    | StartWorkflow of session: string option * key: string * name: string * inputs: Json
    /// Ask how the session's commands are decided (it arrives as `Msg.Approvals`).
    | Approvals of session: string
    /// A person switches the session to `ask`, `auto` or `yolo` (`session/setApprovals`).
    | SetApprovals of session: string * mode: string
    /// Ask for the host's runs (they arrive as `Msg.RunList`, T215).
    | ListRuns
    /// Follow a run's log (`run/subscribe`): its events arrive as `Msg.Run`.
    | FollowRun of run: string
    /// Pause, resume or cancel a run (`run/pause`, `run/resume`, `run/cancel`).
    | ControlRun of run: string * action: string * key: string
    /// Answer a run's approval gate (`run/answer`).
    | AnswerRun of run: string * gate: string option * approve: bool
    /// Raise a run's budget by dollars and steps (`run/extendBudget`, a `budget.raise` grant; T215b).
    | ExtendRun of run: string * key: string * usd: decimal option * steps: int option
    /// Run a root run again as a new run (`run/relaunch`), then follow it (T215b).
    | RelaunchRun of run: string * key: string
    /// Fork a root run at a step (`run/fork`), then follow the fork (T215b).
    | ForkRun of run: string * step: string * key: string
    /// Ask what the agent changed in a turn (`session/changes`): it arrives as `Msg.Changes` (T205b).
    | Changes of session: string * turn: int
    /// Ask what undoing a turn would do (`session/undo` without `expect`): it arrives as `Msg.UndoPreview`.
    | PreviewUndo of session: string * turn: int
    /// Undo a turn's changes on the workspace's tree its preview showed (`session/undo` with `expect`).
    | Undo of session: string * turn: int * tree: string
    /// Draw everything again (the screen may have been changed by someone else).
    | Redraw
    | Quit

    override this.ToString() =
        match this with
        | Prompt(_, key, _, mode) -> $"{mode} ({key})"
        | Override(_, key, set) -> $"override {set.Length} ({key})"
        | NewSession -> "new session"
        | OpenSession id -> "open " + id
        | ListSessions -> "list sessions"
        | ListAgents session -> "list agents of " + session
        | ListWorkflows -> "list workflows"
        | StartWorkflow(_, key, name, _) -> $"start workflow {name} ({key})"
        | Approvals session -> "approvals of " + session
        | SetApprovals(session, mode) -> $"approvals {mode} for {session}"
        | Interrupt(_, key) -> $"interrupt ({key})"
        | Answer(_, key, request, _) -> $"answer {request} ({key})"
        | AnswerGrant(request, answer) -> $"grant {request.Value}: {answer}"
        | ListGrants all -> if all then "list all grants" else "list grants"
        | RevokeGrant revoke -> string revoke
        | Settle(_, settle) -> $"{settle} ({settle.Key})"
        | Discard(_, discard) -> $"{discard} ({discard.Key})"
        | GetDraft(card, _) -> $"get the drafted why of {card}"
        | ListDecisions -> "list decisions"
        | LedgerWorkspace -> "ledger workspace"
        | GetDecision decision -> "get " + decision.Value
        | FollowDecision decision -> "follow " + decision.Value
        | UnfollowDecision decision -> "unfollow " + decision.Value
        | Decide command -> $"{command} ({command.Key})"
        | StartGoal(_, key, _, _) -> $"start a goal ({key})"
        | ListRuns -> "list runs"
        | FollowRun run -> "follow " + run
        | ControlRun(run, action, key) -> $"{action} {run} ({key})"
        | AnswerRun(run, gate, approve) -> $"answer {run} {gate} {approve}"
        | ExtendRun(run, key, usd, steps) -> $"raise {run} by {usd} {steps} ({key})"
        | RelaunchRun(run, key) -> $"relaunch {run} ({key})"
        | ForkRun(run, step, key) -> $"fork {run} at {step} ({key})"
        | Changes(_, turn) -> $"changes of turn {turn}"
        | PreviewUndo(_, turn) -> $"preview undo of turn {turn}"
        | Undo(_, turn, tree) -> $"undo turn {turn} on {tree}"
        | Redraw -> "redraw"
        | Quit -> "quit"

/// An answer the person chose on a card.
[<RequireQualifiedAccess>]
type CardAnswer =
    | Allow of ScopeChoice
    | Deny
    | Option of id: string
    | Yes
    | No
    | Pick of option: string
    | Text of string
    /// Marks or unmarks an option of a decision that takes many (`ManyOf`).
    | Toggle of option: string
    /// Settles a decision that takes many with the options marked.
    | Send
    /// Discards a decision.
    | Discard
    /// Adopts the decision's drafted why when settling it, or no longer.
    | Adopt

    override this.ToString() =
        match this with
        | Allow scope -> "allow " + string scope
        | Deny -> "deny"
        | Option id -> "option " + id
        | Yes -> "yes"
        | No -> "no"
        | Pick option -> "pick " + option
        | Text text -> $"text ({text.Length} chars)"
        | Toggle option -> "toggle " + option
        | Send -> "send"
        | Discard -> "discard"
        | Adopt -> "adopt"

/// What the palette offers.
[<RequireQualifiedAccess>]
type PaletteItem =
    | Command of TuiCommand
    | Session of SessionInfo
    /// A value for a command that takes one (`/theme dark`).
    | Value of command: TuiCommand * value: string

    member this.Label: string =
        match this with
        | Command command -> "/" + command.Name
        | Session session -> session.Title |> Option.defaultValue session.Id
        | Value(_, value) -> value

    member this.Detail: string =
        match this with
        | Command command -> command.Title
        | Session session -> session.Id
        | Value(command, _) -> "/" + command.Name

    override this.ToString() = this.Label

/// The command palette (`Ctrl+P`), or a picker one of its commands opened (sessions, themes).
type Palette =
    {
        Title: string
        Query: string
        /// The item selected among those the query shows.
        Selected: int
        Items: PaletteItem list
        /// Still waiting for its items (the host's sessions).
        Loading: bool
    }

    override this.ToString() =
        $"palette {this.Title} ({this.Items.Length})"

[<RequireQualifiedAccess>]
module Palette =
    let create (title: string) (items: PaletteItem list) : Palette =
        {
            Title = title
            Query = ""
            Selected = 0
            Items = items
            Loading = false
        }

    /// The items the query shows, best first.
    let shown (palette: Palette) : PaletteItem list =
        palette.Items
        |> List.choose (fun item ->
            match Commands.score palette.Query item.Label, Commands.score palette.Query item.Detail with
            | Some label, Some detail -> Some(item, max (label * 2) detail)
            | Some label, None -> Some(item, label * 2)
            | None, Some detail -> Some(item, detail)
            | None, None -> None)
        |> List.sortByDescending snd
        |> List.map fst

/// A reply being written: its text so far, and the last tool call it started.
type Writing =
    {
        Turn: int
        Text: string
        Tool: string option
    }

    override this.ToString() =
        $"writing turn {this.Turn} ({this.Text.Length} chars)"

type Model =
    {
        Setup: Setup
        Width: int
        Height: int
        Now: int64
        Phase: Phase
        Session: SessionInfo option
        Env: EnvInfo option
        Timeline: Timeline
        /// Pending grant requests, oldest first (cards show this session's and the host's).
        Grants: GrantRequest list
        GrantsSeq: int64
        /// The agents the session may invoke, for `@` mentions in prompts (T213).
        Agents: AgentChoice list
        /// The workflows of the catalog: `/workflow` and their own commands.
        Workflows: WorkflowChoice list
        /// The runs followed: workflows started here, runs the runs panel opened, the workspace's active
        /// runs.
        Runs: Map<string, FollowedRun>
        Streaming: Writing option
        Editor: Editor
        /// While going through earlier prompts: which one (from the newest) and the text being typed.
        History: (int * string) option
        Verbosity: Verbosity
        /// How the person chose to show single items, over the detail (kept until the session shown
        /// changes).
        Folds: Map<ItemId, Fold>
        /// The item selected while the person selects items (`Shift+↑`).
        Selection: ItemId option
        /// The item to bring into view when the model is next settled (`View.settle`): the selection
        /// moved, or an item was expanded or collapsed.
        Reveal: ItemId option
        /// The item each row of the screen showed when the model was last settled (rows from the
        /// screen's top; the transcript's alone), for clicks.
        ItemsAt: Map<int, ItemId>
        /// The columns those rows had (the main column's: right of it is the sidebar).
        ItemsWidth: int
        /// Rows the transcript is scrolled up from its end (0: at the end, following new output).
        Scroll: int
        /// The transcript's rows when the model was last settled (`View.settle`): a scrolled view
        /// stays on its rows as the transcript grows.
        TranscriptRows: int
        /// The rows the transcript had on the screen when the model was last settled: a page.
        TranscriptRoom: int
        Notice: Notice option
        /// When Ctrl+C was pressed with nothing to clear or interrupt: a second press soon exits.
        ExitArmed: int64 option
        /// How many commands this run has sent: the next key.
        Count: int
        /// Cards whose answers are being sent.
        Answering: Set<string>
        /// The command palette or a picker, while it is open.
        Palette: Palette option
        /// The form for a workflow's inputs (T305c), while it is open: it has the keyboard.
        Form: WorkflowForm option
        /// The option selected in the first card.
        Selected: int
        /// The options marked on a decision that takes many, by its card: marks of a card that went away are
        /// never another card's.
        Marked: string * Set<string>
        /// The decision card whose discard waits for a second `x` (`Ctrl+X` on a text card).
        Discarding: string option
        /// The latest drafted why of each decision card's decision, by its draft key (`draftKey`): asked for
        /// once, when the card shows (`None` until it arrives, or when there is none).
        Drafts: Map<string, Lem.Ledger.DraftedWhy option>
        /// The decision cards, by draft key, whose drafted why the person adopts when settling (`a`).
        Adopting: Set<string>
        /// How the session's commands are decided, once the host said.
        Approvals: ApprovalsInfo option
        /// The runs panel (`/runs`, T215), while it is open: it has the keyboard.
        RunsPanel: RunsPanel option
        /// The host's runs as `run/list` last gave them (the sidebar's and the footer's, T215c).
        HostRuns: RunListItem list
        /// When they were last asked for.
        RunsListedAt: int64
        /// The decisions panel (`/decisions`, T303a), while it is open: it has the keyboard.
        DecisionsPanel: DecisionsPanel option
        /// The ledger's decisions as `ledger/list` last gave them (`None` until the panel first opened).
        Decisions: Lem.Ledger.DecisionSummary list option
        /// The workspace as `ledger/workspace` last gave it (its branch, its uncommitted decisions).
        LedgerWorkspace: Lem.Ledger.LedgerWorkspace option
        /// When the decisions were last asked for.
        DecisionsListedAt: int64
        /// The grants view (`/grants`, T303b), while it is open: it has the keyboard.
        GrantsPanel: GrantsPanel option
        /// The pattern a persistent answer to a permission grants, by request: 0 the requested resource, `n` the
        /// request's `n`th suggestion (`Tab`, T303b). One per pending request: a request's goes when it closes.
        Broader: Map<RequestId, int>
        /// What the agent changed in each turn that ended, as `session/changes` last gave it (T205b).
        Changes: Map<int, ChangesInfo>
        /// The turns whose result cards show their patch (`d`).
        Diffs: Set<int>
        /// What undoing a turn would do, while the person is asked to confirm it (`y`).
        Undo: UndoInfo option
        Quitting: bool
    }

    override this.ToString() =
        $"model ({this.Phase}, {this.Timeline})"

[<RequireQualifiedAccess>]
module App =
    /// The request kinds the TUI answers (`initialize`'s `answers`).
    let answers: string list =
        [ "confirm"; "choice"; "agent.question"; "decision.outcomeUnknown" ]

    let private second = 1_000_000L

    let init (setup: Setup) (width: int) (height: int) (now: int64) : Model =
        {
            Setup = setup
            Width = max 1 width
            Height = max 1 height
            Now = now
            Phase = Phase.Starting "connecting"
            Session = None
            Env = None
            Timeline = Timeline.empty
            Grants = []
            GrantsSeq = 0L
            Agents = []
            Workflows = []
            Runs = Map.empty
            Streaming = None
            Editor = Editor.empty
            History = None
            Verbosity = Verbosity.Normal
            Folds = Map.empty
            Selection = None
            Reveal = None
            ItemsAt = Map.empty
            ItemsWidth = 0
            Scroll = 0
            TranscriptRows = 0
            TranscriptRoom = 0
            Notice = None
            ExitArmed = None
            Count = 0
            Answering = Set.empty
            Selected = 0
            Marked = "", Set.empty
            Discarding = None
            Drafts = Map.empty
            Adopting = Set.empty
            Approvals = None
            RunsPanel = None
            HostRuns = []
            RunsListedAt = 0L
            DecisionsPanel = None
            Decisions = None
            LedgerWorkspace = None
            DecisionsListedAt = 0L
            GrantsPanel = None
            Broader = Map.empty
            Changes = Map.empty
            Diffs = Set.empty
            Undo = None
            Quitting = false
            Palette = None
            Form = None
        }

    let private notice (text: string) (model: Model) =
        { model with
            Notice =
                Some
                    {
                        Text = text
                        IsError = false
                        Until = model.Now + 4L * second
                    }
        }

    let private error (text: string) (model: Model) =
        { model with
            Notice =
                Some
                    {
                        Text = text
                        IsError = true
                        Until = model.Now + 8L * second
                    }
        }

    // ---- cards ----------------------------------------------------------------------------------

    let private field (name: string) (json: Json) : string =
        match Json.tryField name json with
        | Some(Json.String text) -> text
        | _ -> ""

    /// The card of an open request the TUI can answer.
    let private requestCard (request: PendingRequest) : Card option =
        let payload = request.Request.Payload

        match request.Request.Kind with
        | "agent.question" ->
            let question = field "question" payload
            Some(Card.Question(request, (if question = "" then request.Request.Title else question)))
        | "decision.outcomeUnknown" ->
            let options =
                match Json.tryField "options" payload with
                | Some(Json.Array items) ->
                    items
                    |> List.map (fun item -> field "id" item, field "label" item, field "detail" item)
                    |> List.filter (fun (id, _, _) -> id <> "")
                | _ -> []

            let action =
                match Json.tryField "call" payload with
                | Some call ->
                    let action = field "action" call
                    if action = "" then field "intent" call else action
                | None -> ""

            let output =
                match Json.tryField "evidence" payload with
                | Some evidence ->
                    // The commands it was running, with what they printed before the host stopped (T205d).
                    let running =
                        match Json.tryField "hostCalls" evidence with
                        | Some(Json.Array calls) ->
                            calls
                            |> List.filter (fun call -> (Json.tryField "ended" call).IsNone)
                            |> List.choose (fun call ->
                                let printed = field "output" call

                                let pid =
                                    match Json.tryField "pid" call with
                                    | Some(Json.Number n) -> " (process " + n.Text + ")"
                                    | _ -> ""

                                if printed = "" && pid = "" then
                                    None
                                else
                                    Some(
                                        "running "
                                        + field "binding" call
                                        + " "
                                        + field "args" call
                                        + pid
                                        + (if printed = "" then "" else "\n" + printed.TrimEnd())
                                    ))
                        | _ -> []

                    [ field "output" evidence ] @ running
                    |> List.filter (fun s -> s <> "")
                    |> String.concat "\n"
                | None -> ""

            Some(Card.Decision(request, field "question" payload, action, output, options))
        | Lem.Ledger.DecisionRequest.KindId ->
            match Codec.decode Lem.Ledger.DecisionRequest.payload payload with
            | Ok ask -> Some(Card.Ledger(request, ask))
            | Error _ -> None
        | "confirm" ->
            match Codec.decode RequestKinds.confirm.Payload payload with
            | Ok confirmation -> Some(Card.Confirm(request, confirmation.Message))
            | Error _ -> None
        | "choice" ->
            match Codec.decode RequestKinds.choice.Payload payload with
            | Ok choice -> Some(Card.Choice(request, choice.Question, choice.Options))
            | Error _ -> None
        | _ -> None

    /// Whether a pending grant request is this TUI's to show: the session's, or the host's (a
    /// session's environment asks to install before the session exists).
    let relevant (model: Model) (request: GrantRequest) : bool =
        match request.Context.Session, model.Session with
        | None, _ -> true
        | Some session, Some current -> session = current.Id
        | Some _, None -> false

    /// Whether the TUI answers an open request: one of the kinds it answers, or a decision of the ledger
    /// when the person owns the host (only owners settle, T301g).
    let private answerable (model: Model) (request: PendingRequest) : bool =
        request.Capabilities |> List.exists (fun c -> List.contains c answers)
        || (model.Setup.Owner && request.Request.Kind = Lem.Ledger.DecisionRequest.KindId)

    /// What the person is asked now, in order: permissions first (a tool call waits on them), then
    /// the session's open requests the TUI can answer.
    let cards (model: Model) : Card list =
        (model.Grants |> List.filter (relevant model) |> List.map Card.Grant)
        @ (model.Timeline.State.Requests
           |> List.filter (answerable model)
           |> List.choose requestCard)

    /// The open requests nobody here can answer (another client's kinds, or decisions for a person who
    /// does not own the host).
    let others (model: Model) : PendingRequest list =
        model.Timeline.State.Requests |> List.filter (answerable model >> not)

    /// The keys that answer a card with choices, and what each answers.
    /// The options marked on a card.
    let marks (model: Model) (card: string) : Set<string> =
        match model.Marked with
        | id, marked when id = card -> marked
        | _ -> Set.empty

    /// Whether a card's discard waits for the key a second time.
    let discarding (model: Model) (card: string) : bool = model.Discarding = Some card

    /// The key of a decision card's drafted why: its request and the event that opened it (a reopened
    /// decision's card is another).
    let draftKey (request: PendingRequest) : string = $"{request.Request.Id}/{request.Seq}"

    /// The latest drafted why a decision card shows, once the host gave it.
    let draftOf (model: Model) (request: PendingRequest) : Lem.Ledger.DraftedWhy option =
        model.Drafts.TryFind(draftKey request) |> Option.flatten

    /// Whether the person adopts a decision card's drafted why when settling it.
    let adopting (model: Model) (request: PendingRequest) : bool =
        model.Adopting.Contains(draftKey request) && (draftOf model request).IsSome

    /// The choices that settle a decision of the ledger (a card's, the decisions panel's): `y`/`n` for yes or
    /// no, the options' numbers for one of, and for many of the numbers mark and `s` sends; none for text (the
    /// editor answers it).
    let decisionChoices
        (response: Lem.Ledger.Response)
        (options: Lem.Ledger.Opt list)
        (marked: Set<string>)
        : (string * string * CardAnswer) list =
        match response with
        | Lem.Ledger.Response.YesNo -> [ "y", "yes", CardAnswer.Yes; "n", "no", CardAnswer.No ]
        | Lem.Ledger.Response.OneOf ->
            options
            |> List.mapi (fun i o -> string (i + 1), o.Title, CardAnswer.Option o.Key.Value)
        | Lem.Ledger.Response.ManyOf ->
            (options
             |> List.mapi (fun i o ->
                 let mark = if marked.Contains o.Key.Value then "[x] " else "[ ] "
                 string (i + 1), mark + o.Title, CardAnswer.Toggle o.Key.Value))
            @ [ "s", "send", CardAnswer.Send ]
        | Lem.Ledger.Response.Text -> []

    /// The answer a choice settles a decision with (`Send`: the options marked, in the decision's order);
    /// `None` for a choice that settles nothing (marking, or sending with none marked).
    let decisionAnswer
        (options: Lem.Ledger.Opt list)
        (marked: Set<string>)
        (choice: CardAnswer)
        : Lem.Ledger.Answer option =
        match choice with
        | CardAnswer.Yes -> Some(Lem.Ledger.Answer.Confirm true)
        | CardAnswer.No -> Some(Lem.Ledger.Answer.Confirm false)
        | CardAnswer.Option option -> Some(Lem.Ledger.Answer.Choose(Lem.Ledger.Key option))
        | CardAnswer.Text text -> Some(Lem.Ledger.Answer.Text text)
        | CardAnswer.Send ->
            match options |> List.map _.Key |> List.filter (fun k -> marked.Contains k.Value) with
            | [] -> None
            | keys -> Some(Lem.Ledger.Answer.ChooseMany keys)
        | _ -> None

    /// An answer's digest in an idempotency key (16 hex digits of its canonical JSON's SHA-256): the same
    /// answer again is the same command, another answer a command of its own.
    let answerDigest (answer: Lem.Ledger.Answer) : string =
        (Lem.Ledger.Sha256.ofText (Json.serializeCanonical (Lem.Ledger.Codecs.answer.Encode answer))).Substring(0, 16)

    let choices (model: Model) (card: Card) : (string * string * CardAnswer) list =
        ignore model

        match card with
        | Card.Grant request ->
            // What the request offers (always once; the grants log narrowed the rest to its action
            // and context), with the keys `lem run` uses at the terminal (`GrantPrompts`).
            let offered (kind: ScopeKind) = List.contains kind request.Offer

            [
                "y", "once", CardAnswer.Allow ScopeChoice.Once
                if offered ScopeKind.Session then
                    "s", "this session", CardAnswer.Allow ScopeChoice.Session
                if offered ScopeKind.Repo then
                    "r", "this repo", CardAnswer.Allow(ScopeChoice.Repo None)
                if offered ScopeKind.Host then
                    "a", "always on this host", CardAnswer.Allow ScopeChoice.Host
                "n", "deny", CardAnswer.Deny
            ]
        | Card.Decision(_, _, _, _, options) ->
            let firsts =
                options
                |> List.map (fun (id, _, _) ->
                    if id = "" then
                        ""
                    else
                        id.Substring(0, 1).ToLowerInvariant())

            options
            |> List.mapi (fun i (id, label, _) ->
                let first = firsts[i]

                let key =
                    if first <> "" && (firsts |> List.filter ((=) first) |> List.length) = 1 then
                        first
                    else
                        string (i + 1)

                key, (if label = "" then id else label), CardAnswer.Option id)
        | Card.Confirm _ -> [ "y", "yes", CardAnswer.Yes; "n", "no", CardAnswer.No ]
        | Card.Choice(_, _, options) ->
            options
            |> List.mapi (fun i option -> string (i + 1), option, CardAnswer.Pick option)
        | Card.Question _ -> []
        | Card.Ledger(request, ask) ->
            // Its drafted why, adopted with the settlement or not (`a`).
            let adopt =
                match draftOf model request with
                | Some draft ->
                    let mark = if adopting model request then "[x] " else "[ ] "
                    [ "a", $"{mark}adopt drafted why {draft.Generation}", CardAnswer.Adopt ]
                | None -> []

            let options = decisionChoices ask.Response ask.Options (marks model card.Id)

            if options.IsEmpty then
                []
            else
                options
                @ adopt
                @ [
                    "x",
                    (if discarding model card.Id then
                         "press x again to discard"
                     else
                         "discard"),
                    CardAnswer.Discard
                ]

    /// Whether a card is answered with the editor's text (a question, a decision that takes text).
    let typed (card: Card) : bool =
        match card with
        | Card.Question _
        | Card.Ledger(_, { Response = Lem.Ledger.Response.Text }) -> true
        | _ -> false

    /// Whether a permission's persistent answer may grant one of its suggestions (broader patterns) instead of the
    /// resource asked for: it has suggestions, and offers a scope beyond once.
    let broadens (request: GrantRequest) : bool =
        not request.Suggestions.IsEmpty
        && request.Offer |> List.exists (fun kind -> kind <> ScopeKind.Once)

    /// Which pattern a persistent answer to a permission grants: 0 the resource asked for, `n` its `n`th suggestion.
    let broaderOf (model: Model) (request: GrantRequest) : int =
        match model.Broader.TryFind request.Id with
        | Some index when broadens request -> min index request.Suggestions.Length
        | _ -> 0

    /// The pattern a persistent answer to a permission grants (`GrantAnswer.Resource`): `None` for exactly the
    /// resource asked for.
    let grantPattern (model: Model) (request: GrantRequest) : string option =
        match broaderOf model request with
        | 0 -> None
        | index -> Some request.Suggestions[index - 1]

    /// `Tab` on a permission (`back`: `Shift+Tab`): the resource asked for, then each suggestion, then back.
    let private cycleBroader (back: bool) (request: GrantRequest) (model: Model) : Model =
        let count = request.Suggestions.Length + 1
        let index = broaderOf model request

        let next =
            if back then
                (index + count - 1) % count
            else
                (index + 1) % count

        { model with
            Broader = model.Broader.Add(request.Id, next)
        }

    // ---- sending --------------------------------------------------------------------------------

    let private nextKey (what: string) (model: Model) : string * Model =
        let key = $"{model.Setup.Keys}/{what}/{model.Count + 1}"
        key, { model with Count = model.Count + 1 }

    let private sendAnswer (card: Card) (choice: CardAnswer) (model: Model) : Model * Cmd list =
        if model.Answering.Contains card.Id then
            model, []
        else
            let model =
                { model with
                    Answering = model.Answering.Add card.Id
                    Selected = 0
                }

            match card, choice, model.Session with
            | Card.Grant request, _, _ ->
                let grant: GrantAnswer =
                    match choice with
                    | CardAnswer.Allow scope ->
                        {
                            Effect = GrantEffect.Allow
                            Scope = scope
                            // A persistent answer may grant a suggestion (`Tab`); once is always the resource asked for.
                            Resource =
                                match scope with
                                | ScopeChoice.Once -> None
                                | _ -> grantPattern model request
                            Expires = None
                            Reason = None
                        }
                    | _ ->
                        {
                            Effect = GrantEffect.Deny
                            Scope = ScopeChoice.Once
                            Resource = None
                            Expires = None
                            Reason = Some "denied in the TUI"
                        }

                model, [ Cmd.AnswerGrant(request.Id, grant) ]
            | Card.Decision(request, _, _, _, _), CardAnswer.Option id, Some session ->
                let json = Json.Object [ "option", Json.String id ]

                model,
                [
                    Cmd.Answer(session.Id, $"{model.Setup.Keys}/answer/{request.Request.Id}", request.Request.Id, json)
                ]
            | Card.Confirm(request, _), (CardAnswer.Yes | CardAnswer.No), Some session ->
                let json = Json.Bool(choice = CardAnswer.Yes)

                model,
                [
                    Cmd.Answer(session.Id, $"{model.Setup.Keys}/answer/{request.Request.Id}", request.Request.Id, json)
                ]
            | Card.Choice(request, _, _), CardAnswer.Pick option, Some session ->
                model,
                [
                    Cmd.Answer(
                        session.Id,
                        $"{model.Setup.Keys}/answer/{request.Request.Id}",
                        request.Request.Id,
                        Json.String option
                    )
                ]
            | Card.Question(request, _), CardAnswer.Text text, Some session ->
                model,
                [
                    Cmd.Answer(
                        session.Id,
                        $"{model.Setup.Keys}/answer/{request.Request.Id}",
                        request.Request.Id,
                        Json.String text
                    )
                ]
            | Card.Ledger(request, ask), _, _ ->
                // Keyed by the request, the event that opened it (the decision's generation) and the answer: the
                // same answer sent again, also from another run of the TUI, settles once; another answer (one
                // the host refused, corrected) is a command of its own.
                let key = $"{request.Request.Id}/{request.Seq}"

                let settle (answer: Lem.Ledger.Answer) =
                    let digest = answerDigest answer

                    [
                        Cmd.Settle(
                            card.Id,
                            {
                                Decision = ask.Decision
                                Answer = answer
                                Note = None
                                DraftRevision =
                                    match draftOf model request with
                                    | Some draft when adopting model request -> draft.Generation
                                    | _ -> 0
                                Key = Some $"{key}/{digest}"
                            }
                        )
                    ]

                match choice, decisionAnswer ask.Options (marks model card.Id) choice with
                | CardAnswer.Send, Some answer -> { model with Marked = "", Set.empty }, settle answer
                | _, Some answer -> model, settle answer
                | CardAnswer.Discard, _ ->
                    { model with Marked = "", Set.empty },
                    [
                        Cmd.Discard(
                            card.Id,
                            {
                                Decision = ask.Decision
                                Key = Some(key + "/discard")
                            }
                        )
                    ]
                | _ ->
                    { model with
                        Answering = model.Answering.Remove card.Id
                    },
                    []
            | _ ->
                { model with
                    Answering = model.Answering.Remove card.Id
                },
                []

    /// Answers a card; marking an option of a decision that takes many only marks it, and a discard is sent
    /// only when asked for twice in a row (it ends the decision and the agent's wait).
    let private answer (card: Card) (choice: CardAnswer) (model: Model) : Model * Cmd list =
        match card, choice with
        | Card.Ledger _, CardAnswer.Toggle option ->
            let marked = marks model card.Id

            { model with
                Marked =
                    card.Id,
                    (if marked.Contains option then
                         marked.Remove option
                     else
                         marked.Add option)
                Discarding = None
            },
            []
        | Card.Ledger _, CardAnswer.Discard when not (discarding model card.Id) ->
            { model with Discarding = Some card.Id }, []
        | Card.Ledger(request, _), CardAnswer.Adopt ->
            let key = draftKey request

            { model with
                Adopting =
                    if model.Adopting.Contains key then
                        model.Adopting.Remove key
                    else
                        model.Adopting.Add key
                Discarding = None
            },
            []
        | _ -> sendAnswer card choice { model with Discarding = None }

    let private running (model: Model) = model.Timeline.State.Running.IsSome

    let private interrupt (model: Model) : Model * Cmd list =
        match model.Session, model.Timeline.State.Running with
        | Some session, Some turn ->
            notice "interrupting…" model, [ Cmd.Interrupt(session.Id, $"{model.Setup.Keys}/interrupt/{turn.Turn}") ]
        | _ -> model, []

    let private send (mode: PromptMode) (model: Model) : Model * Cmd list =
        let text = model.Editor.Text.Trim()

        match model.Session with
        | _ when text = "" -> model, []
        | None -> error "the session has not started yet" model, []
        | Some session ->
            let key, model = nextKey "prompt" model

            { model with
                Editor = Editor.empty
                History = None
                Scroll = 0
            },
            [ Cmd.Prompt(session.Id, key, text, mode) ]

    // ---- commands -------------------------------------------------------------------------------

    /// The model without the session it showed: what the next one needs (grants stay; they are the
    /// host's).
    let private leave (what: string) (model: Model) : Model =
        { model with
            Session = None
            Env = None
            Timeline = Timeline.empty
            Streaming = None
            Phase = Phase.Starting what
            Scroll = 0
            TranscriptRows = 0
            History = None
            Editor = Editor.empty
            Answering = model.Answering |> Set.filter (fun id -> id.StartsWith "grant/")
            Selected = 0
            Palette = None
            Folds = Map.empty
            Selection = None
            Reveal = None
            ItemsAt = Map.empty
            Approvals = None
            Changes = Map.empty
            Diffs = Set.empty
            Undo = None
        }

    let private cycleDetail (model: Model) : Model =
        let verbosity =
            match model.Verbosity with
            | Verbosity.Quiet -> Verbosity.Normal
            | Verbosity.Normal -> Verbosity.Verbose
            | Verbosity.Verbose -> Verbosity.Quiet

        notice $"detail: {verbosity}" { model with Verbosity = verbosity }

    let private themes: (ThemeChoice * string) list =
        [
            ThemeChoice.Auto, "auto"
            ThemeChoice.Dark, "dark"
            ThemeChoice.Light, "light"
            ThemeChoice.Ansi16, "ansi16"
        ]

    /// Asks the host to switch the session to `ask`, `auto` or `yolo`: a person's grant.
    let private setApprovals (mode: string) (model: Model) : Model * Cmd list =
        match model.Session with
        | Some session -> notice $"approvals: switching to {mode}…" model, [ Cmd.SetApprovals(session.Id, mode) ]
        | None -> error "the session has not started yet" model, []

    /// Switches between asking and auto approvals (`Shift+Tab`, `/approvals`); from yolo, back to
    /// asking. Yolo is only ever chosen by name (`/yolo`, `/approvals yolo`).
    let private switchApprovals (model: Model) : Model * Cmd list =
        let mode =
            match model.Approvals with
            | Some info -> info.Mode
            | None -> "ask"

        setApprovals (if mode = "auto" || mode = "yolo" then "ask" else "auto") model

    /// Runs a command with what was typed after its name.
    /// The TUI's commands and the workflows' own (`command: true`).
    let private commandsOf (model: Model) : TuiCommand list =
        Commands.all
        @ Commands.forWorkflows (
            model.Workflows
            |> List.filter _.Command
            |> List.map (fun w -> w.Name, w.Description)
        )

    /// Starts a workflow of the catalog with its inputs; its run opens in the runs panel once it started.
    let private launch (name: string) (inputs: Json) (model: Model) : Model * Cmd list =
        let key = $"{model.Setup.Keys}/workflow/{model.Count + 1}"

        notice
            $"workflow {name}: starting"
            { model with
                Count = model.Count + 1
                Form = None
            },
        [ Cmd.StartWorkflow(model.Session |> Option.map _.Id, key, name, inputs) ]

    let private findWorkflow (name: string) (model: Model) : Result<WorkflowChoice, Model * Cmd list> =
        match model.Workflows |> List.tryFind (fun w -> w.Name = name) with
        | Some workflow -> Ok workflow
        | None ->
            let known = model.Workflows |> List.map _.Name |> String.concat ", "
            Error(error $"no workflow {name} (known: {known})" model, [ Cmd.ListWorkflows ])

    /// A workflow picked without inputs written: the form for its inputs (T305c), or started at once
    /// when it has none.
    let private pickWorkflow (name: string) (model: Model) : Model * Cmd list =
        match findWorkflow name model with
        | Error result -> result
        | Ok workflow when workflow.Inputs.IsEmpty -> launch name (Json.Object []) model
        | Ok workflow ->
            { model with
                Form = Some(WorkflowForm.create workflow)
            },
            []

    /// Starts a workflow of the catalog with inputs written `key=value` (a value is JSON, else text);
    /// says which inputs it needs when one is missing.
    let private startWorkflow (name: string) (written: string) (model: Model) : Model * Cmd list =
        match findWorkflow name model with
        | Error result -> result
        | Ok workflow ->
            let pairs =
                written.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                |> Array.toList
                |> List.map (fun pair ->
                    match pair.IndexOf '=' with
                    | i when i > 0 ->
                        let value = pair.Substring(i + 1)

                        Ok(
                            pair.Substring(0, i),
                            match Json.parse value with
                            | Ok json -> json
                            | Error _ -> Json.String value
                        )
                    | _ -> Error pair)

            let bad =
                pairs
                |> List.choose (fun p ->
                    match p with
                    | Error b -> Some b
                    | Ok _ -> None)

            let given =
                pairs
                |> List.choose (fun p ->
                    match p with
                    | Ok kv -> Some kv
                    | Error _ -> None)

            let missing =
                workflow.Inputs
                |> List.filter (fun input ->
                    input.Required && not (given |> List.exists (fun (k, _) -> k = input.Name)))

            let usage =
                workflow.Inputs
                |> List.map (fun input ->
                    if input.Required then
                        $"{input.Name}=<{input.Type}>"
                    else
                        $"[{input.Name}=<{input.Type}>]")
                |> String.concat " "

            if not bad.IsEmpty then
                error $"""inputs are key=value: {String.concat " " bad}; /workflow {name} {usage}""" model, []
            elif not missing.IsEmpty then
                let names =
                    missing
                    |> List.map (fun input -> $"{input.Name} ({input.Type})")
                    |> String.concat ", "

                error $"workflow {name} needs {names}: /workflow {name} {usage}" model, []
            else
                launch name (Json.Object given) model

    // ---- the decisions panel (T303a) ---------------------------------------------------------------

    /// How often the decisions are asked for again while the decisions panel is open (microseconds; P4 a:
    /// only while it is open).
    let private decisionsEvery = 20L * 1_000_000L

    /// What needs a person first: conflicted, open, settled, then the rest.
    let private statusRank (status: Lem.Ledger.DecisionStatus) : int =
        match status with
        | Lem.Ledger.DecisionStatus.Conflicted -> 0
        | Lem.Ledger.DecisionStatus.Open -> 1
        | Lem.Ledger.DecisionStatus.Settled -> 2
        | Lem.Ledger.DecisionStatus.Superseded -> 3
        | Lem.Ledger.DecisionStatus.Discarded -> 4

    /// Whether a decision passes the decisions panel's filters (status, scope, branch).
    let decisionShown (model: Model) (panel: DecisionsPanel) (decision: Lem.Ledger.DecisionSummary) : bool =
        let status =
            match panel.Status with
            | StatusFilter.Pending ->
                decision.Status = Lem.Ledger.DecisionStatus.Open
                || decision.Status = Lem.Ledger.DecisionStatus.Conflicted
            | StatusFilter.Open -> decision.Status = Lem.Ledger.DecisionStatus.Open
            | StatusFilter.Settled -> decision.Status = Lem.Ledger.DecisionStatus.Settled
            | StatusFilter.Conflicted -> decision.Status = Lem.Ledger.DecisionStatus.Conflicted
            | StatusFilter.All -> true

        let scope =
            match panel.Scope, decision.Scope with
            | ScopeFilter.All, _ -> true
            | ScopeFilter.Session, Lem.Ledger.Scope.Session session ->
                model.Session |> Option.exists (fun s -> s.Id = session)
            | ScopeFilter.Repo, Lem.Ledger.Scope.Repo _ -> true
            | _ -> false

        let branch =
            match panel.Branch, decision.Git with
            | BranchFilter.All, _ -> true
            | BranchFilter.Here, (None | Some Lem.Ledger.GitStatus.Present) -> true
            | BranchFilter.Elsewhere, Some Lem.Ledger.GitStatus.Elsewhere -> true
            | BranchFilter.Missing, Some(Lem.Ledger.GitStatus.Missing _) -> true
            | _ -> false

        status && scope && branch

    /// The decisions the panel lists: those its filters leave, what needs a person first, each status's in
    /// the order `ledger/list` gave them (by id).
    let shownDecisions (model: Model) : Lem.Ledger.DecisionSummary list =
        match model.DecisionsPanel, model.Decisions with
        | Some panel, Some decisions ->
            decisions
            |> List.filter (decisionShown model panel)
            |> List.sortBy (fun d -> statusRank d.Status)
        | _ -> []

    /// The open and the conflicted decisions as they were last listed (`None` before the panel first
    /// opened): the sidebar's and the footer's.
    let decisionCounts (model: Model) : (int * int) option =
        model.Decisions
        |> Option.map (fun decisions ->
            let count status =
                decisions |> List.filter (fun d -> d.Status = status) |> List.length

            count Lem.Ledger.DecisionStatus.Open, count Lem.Ledger.DecisionStatus.Conflicted)

    /// Whether a decision's files in the git store are not committed (`ledger/workspace`).
    let uncommitted (model: Model) (decision: Lem.Ledger.DecisionId) : bool =
        model.LedgerWorkspace
        |> Option.exists (fun workspace -> List.contains decision workspace.Uncommitted)

    /// What a decision's status lets a person do to it (spec §19.4; P6 b: no supersede): settle, write why,
    /// discard an open one; write why, reopen, discard a settled one; promote a session's open or settled one;
    /// resolve a conflicted one. Pure, as `RunTimeline.controls` is.
    let decisionControlsOf (record: Lem.Ledger.DecisionRecord) : DecisionControl list =
        let promote =
            match record.Scope with
            | Lem.Ledger.Scope.Session _ -> [ DecisionControl.Promote ]
            | Lem.Ledger.Scope.Repo _ -> []

        match record.Status with
        | Lem.Ledger.DecisionStatus.Open ->
            [ DecisionControl.Settle; DecisionControl.Why; DecisionControl.Discard ]
            @ promote
        | Lem.Ledger.DecisionStatus.Settled ->
            [ DecisionControl.Why; DecisionControl.Reopen; DecisionControl.Discard ]
            @ promote
        | Lem.Ledger.DecisionStatus.Conflicted -> [ DecisionControl.Resolve ]
        | Lem.Ledger.DecisionStatus.Discarded
        | Lem.Ledger.DecisionStatus.Superseded -> []

    /// What the decisions panel offers on the decision it shows: its status's controls, for the host's owner
    /// only (only people who own the host settle, T301g); nothing until its state arrives.
    let decisionControls (model: Model) : DecisionControl list =
        match
            model.DecisionsPanel
            |> Option.bind _.Detail
            |> Option.bind DecisionDetail.record
        with
        | Some record when model.Setup.Owner -> decisionControlsOf record
        | _ -> []

    /// The choices that settle the decision shown (the decision card's, `decisionChoices`), when it may be settled.
    let detailChoices (model: Model) : (string * string * CardAnswer) list =
        match model.DecisionsPanel |> Option.bind _.Detail with
        | Some detail when List.contains DecisionControl.Settle (decisionControls model) ->
            match DecisionDetail.record detail with
            | Some record -> decisionChoices record.Opening.Response record.Options detail.Marked
            | None -> []
        | _ -> []

    let private cycleStatus (filter: StatusFilter) : StatusFilter =
        match filter with
        | StatusFilter.Pending -> StatusFilter.Open
        | StatusFilter.Open -> StatusFilter.Settled
        | StatusFilter.Settled -> StatusFilter.Conflicted
        | StatusFilter.Conflicted -> StatusFilter.All
        | StatusFilter.All -> StatusFilter.Pending

    let private cycleScope (filter: ScopeFilter) : ScopeFilter =
        match filter with
        | ScopeFilter.All -> ScopeFilter.Session
        | ScopeFilter.Session -> ScopeFilter.Repo
        | ScopeFilter.Repo -> ScopeFilter.All

    let private cycleBranch (filter: BranchFilter) : BranchFilter =
        match filter with
        | BranchFilter.All -> BranchFilter.Here
        | BranchFilter.Here -> BranchFilter.Elsewhere
        | BranchFilter.Elsewhere -> BranchFilter.Missing
        | BranchFilter.Missing -> BranchFilter.All

    /// Asks for the decisions and the workspace again.
    let private listDecisions (model: Model) : Model * Cmd list =
        { model with
            DecisionsListedAt = model.Now
        },
        [ Cmd.ListDecisions; Cmd.LedgerWorkspace ]

    /// Closes the decisions panel, ending the subscription of the decision it showed.
    let private closeDecisions (model: Model) : Model * Cmd list =
        match model.DecisionsPanel with
        | Some { Detail = Some detail } ->
            { model with DecisionsPanel = None }, [ Cmd.UnfollowDecision detail.Decision ]
        | _ -> { model with DecisionsPanel = None }, []

    /// Opens the decisions panel (`/decisions`): the decisions and the workspace are asked for.
    let private openDecisions (model: Model) : Model * Cmd list =
        let model, closing = closeDecisions model

        let model, listing =
            listDecisions
                { model with
                    RunsPanel = None
                    GrantsPanel = None
                    DecisionsPanel =
                        Some
                            { DecisionsPanel.empty with
                                Loading = model.Decisions.IsNone
                            }
                }

        model, closing @ listing

    /// A short digest of a text, for idempotency keys.
    let private digestOf (text: string) : string =
        (Lem.Ledger.Sha256.ofText text).Substring(0, 16)

    /// The keys of the decisions panel's detail while a line is written in it: `Enter` sends it (a text answer,
    /// why, a promotion's path prefix) or keeps it (a note), `Esc` cancels.
    let private decisionEditKey
        (panel: DecisionsPanel)
        (detail: DecisionDetail)
        (edit: DecisionEdit)
        (editor: Editor)
        (key: Key)
        (settle: Lem.Ledger.Answer -> DecisionDetail -> Model * Cmd list)
        (decide: DecisionCommand -> DecisionDetail -> Model * Cmd list)
        (keyOf: string -> string)
        (model: Model)
        : Model * Cmd list =
        let set (detail: DecisionDetail) =
            { model with
                DecisionsPanel = Some { panel with Detail = Some detail }
            },
            []

        let write (editor: Editor) =
            set
                { detail with
                    Edit = Some(edit, editor)
                }

        let text = editor.Text.Trim()

        match key.Code, key.Ctrl, key.Alt with
        | KeyCode.Escape, _, _ -> set { detail with Edit = None }
        | KeyCode.Enter, false, false ->
            match edit with
            | DecisionEdit.Note ->
                set
                    { detail with
                        Edit = None
                        Note = if text = "" then None else Some text
                    }
            | DecisionEdit.Answer when text <> "" -> settle (Lem.Ledger.Answer.Text text) { detail with Edit = None }
            | DecisionEdit.Why when text <> "" ->
                decide
                    (DecisionCommand.SetWhy
                        {
                            Decision = detail.Decision
                            Text = text
                            Key = Some(keyOf ("why/" + digestOf text))
                        })
                    { detail with Edit = None }
            | DecisionEdit.Promote ->
                let path = text.Trim('/')

                decide
                    (DecisionCommand.Promote
                        {
                            Decision = detail.Decision
                            Repo = None
                            Path = if path = "" then None else Some path
                            Key = Some(keyOf (if path = "" then "promote" else "promote/" + digestOf path))
                        })
                    { detail with Edit = None }
            | DecisionEdit.Answer
            | DecisionEdit.Why -> model, []
        | KeyCode.Paste pasted, _, _ ->
            let pasted =
                match edit with
                // A promotion's path is one line; text answers and why keep their lines.
                | DecisionEdit.Promote -> pasted.Replace('\n', ' ').Replace('\r', ' ')
                | _ -> pasted

            write (Editor.insert pasted editor)
        | KeyCode.Backspace, false, false -> write (Editor.backspace editor)
        | KeyCode.Delete, false, false -> write (Editor.delete editor)
        | KeyCode.Left, false, false -> write (Editor.left editor)
        | KeyCode.Right, false, false -> write (Editor.right editor)
        | KeyCode.Char typed, false, false -> write (Editor.insert typed editor)
        | _ -> model, []

    /// The decisions panel's keys (T303a). In the list: `↑` `↓` select, `Enter` opens a decision (`ledger/get`
    /// and `ledger/subscribe`), `s` `c` `b` cycle the status, scope and branch filters, `r` lists again, `Esc`
    /// closes. In a decision: `↑` `↓` `PgUp` `PgDn` scroll, `r` gets it again, `Esc` goes back to the list (ending
    /// its subscription); and, for the host's owner, as `decisionControls` offers: the card's keys settle (`y`/`n`,
    /// the options' numbers, `s` sending those marked, `t` writing a text answer), `N` writes a note, `a` adopts
    /// the latest drafted why, `w` writes why, `o` reopens, `x` twice discards, `P` promotes (a path prefix
    /// written first), and a candidate's number resolves a conflict.
    let private decisionsKey (panel: DecisionsPanel) (key: Key) (model: Model) : Model * Cmd list =
        let set (panel: DecisionsPanel) =
            { model with
                DecisionsPanel = Some panel
            }

        match panel.Detail with
        | None ->
            let shown = shownDecisions model

            match key.Code with
            | _ when key.Ctrl || key.Alt -> model, []
            | KeyCode.Escape -> closeDecisions model
            | KeyCode.Up ->
                set
                    { panel with
                        Selected = max 0 (panel.Selected - 1)
                    },
                []
            | KeyCode.Down ->
                set
                    { panel with
                        Selected = min (max 0 (shown.Length - 1)) (panel.Selected + 1)
                    },
                []
            | KeyCode.Enter ->
                match List.tryItem panel.Selected shown with
                | Some decision ->
                    set
                        { panel with
                            Detail = Some(DecisionDetail.create decision.Id)
                            Line = None
                        },
                    [ Cmd.GetDecision decision.Id; Cmd.FollowDecision decision.Id ]
                | None -> model, []
            | KeyCode.Char "s" ->
                set
                    { panel with
                        Status = cycleStatus panel.Status
                        Selected = 0
                    },
                []
            | KeyCode.Char "c" ->
                set
                    { panel with
                        Scope = cycleScope panel.Scope
                        Selected = 0
                    },
                []
            | KeyCode.Char "b" ->
                set
                    { panel with
                        Branch = cycleBranch panel.Branch
                        Selected = 0
                    },
                []
            | KeyCode.Char "r" -> listDecisions (set { panel with Line = None })
            | _ -> model, []
        | Some detail ->
            let state = DecisionDetail.state detail
            let record = state |> Option.bind _.Decision
            let controls = decisionControls model
            let allows (control: DecisionControl) = List.contains control controls
            // Keyed by the decision, the state the person saw (its last event's number) and the action: the same
            // action on the same state, sent again (also from another run of the TUI), is taken once.
            let seq = state |> Option.map _.Seq |> Option.defaultValue 0L

            let keyOf (action: string) =
                $"{detail.Decision.Value}/{seq}/{action}"

            // The discard's prompt goes with the next key; what the host said stays until the next command.
            let withDetail (detail: DecisionDetail) =
                set
                    { panel with
                        Detail = Some detail
                        Line =
                            if panel.Detail |> Option.exists _.Discarding then
                                None
                            else
                                panel.Line
                    }

            let decide (command: DecisionCommand) (detail: DecisionDetail) =
                { model with
                    DecisionsPanel =
                        Some
                            { panel with
                                Detail = Some { detail with Discarding = false }
                                Line = Some(string command + "…", false)
                            }
                },
                [ Cmd.Decide command ]

            let settle (answer: Lem.Ledger.Answer) (detail: DecisionDetail) =
                let draft =
                    match record with
                    | Some record when detail.Adopt -> Lem.Ledger.Decision.generation record
                    | _ -> 0

                decide
                    (DecisionCommand.Settle
                        {
                            Decision = detail.Decision
                            Answer = answer
                            Note = detail.Note
                            DraftRevision = draft
                            // What the person did: the answer, the note and the drafted why adopted (a refused
                            // settle corrected is a command of its own).
                            Key =
                                Some(
                                    keyOf (
                                        "settle/"
                                        + answerDigest answer
                                        + "/"
                                        + digestOf (detail.Note |> Option.defaultValue "")
                                        + "/"
                                        + string draft
                                    )
                                )
                        })
                    detail

            match detail.Edit with
            | Some(edit, editor) -> decisionEditKey panel detail edit editor key settle decide keyOf model
            | None ->
                // Any key but `x` again takes an armed discard back.
                let armed = detail.Discarding

                let detail = { detail with Discarding = false }

                let page = max 1 (model.Height / 2)

                let scroll (by: int) =
                    withDetail
                        { detail with
                            Scroll = max 0 (detail.Scroll + by)
                        },
                    []

                match key.Code with
                | _ when key.Ctrl || key.Alt -> model, []
                | KeyCode.Escape ->
                    set
                        { panel with
                            Detail = None
                            Line = None
                        },
                    [ Cmd.UnfollowDecision detail.Decision ]
                | KeyCode.Up -> scroll -1
                | KeyCode.Down -> scroll 1
                | KeyCode.PageUp -> scroll -page
                | KeyCode.PageDown -> scroll page
                | KeyCode.Home -> withDetail { detail with Scroll = 0 }, []
                | KeyCode.Char "r" ->
                    let model, cmds = listDecisions (withDetail detail)
                    model, Cmd.GetDecision detail.Decision :: cmds
                | KeyCode.Char "x" when allows DecisionControl.Discard ->
                    if armed then
                        decide
                            (DecisionCommand.Discard
                                {
                                    Decision = detail.Decision
                                    Key = Some(keyOf "discard")
                                })
                            detail
                    else
                        set
                            { panel with
                                Detail = Some { detail with Discarding = true }
                                Line = Some("press x again to discard", false)
                            },
                        []
                | KeyCode.Char "w" when allows DecisionControl.Why ->
                    withDetail
                        { detail with
                            Edit = Some(DecisionEdit.Why, Editor.empty)
                        },
                    []
                | KeyCode.Char "o" when allows DecisionControl.Reopen ->
                    decide
                        (DecisionCommand.Reopen
                            {
                                Decision = detail.Decision
                                Reason = None
                                Key = Some(keyOf "reopen")
                            })
                        detail
                | KeyCode.Char "P" when allows DecisionControl.Promote ->
                    withDetail
                        { detail with
                            Edit = Some(DecisionEdit.Promote, Editor.empty)
                        },
                    []
                | KeyCode.Char "N" when allows DecisionControl.Settle ->
                    withDetail
                        { detail with
                            Edit = Some(DecisionEdit.Note, Editor.ofText (detail.Note |> Option.defaultValue ""))
                        },
                    []
                | KeyCode.Char "a" when
                    allows DecisionControl.Settle
                    && record |> Option.exists (fun r -> not r.Drafts.IsEmpty)
                    ->
                    withDetail { detail with Adopt = not detail.Adopt }, []
                | KeyCode.Char "t" when
                    allows DecisionControl.Settle
                    && record |> Option.exists (fun r -> r.Opening.Response = Lem.Ledger.Response.Text)
                    ->
                    withDetail
                        { detail with
                            Edit = Some(DecisionEdit.Answer, Editor.empty)
                        },
                    []
                | KeyCode.Char typed when allows DecisionControl.Resolve ->
                    let candidates = record |> Option.map _.Conflict |> Option.defaultValue []

                    match Int32.TryParse typed with
                    | true, n when n >= 1 && n <= candidates.Length ->
                        let chosen = candidates[n - 1]

                        decide
                            (DecisionCommand.Resolve
                                {
                                    Decision = detail.Decision
                                    Chosen = chosen.Event
                                    Rejected =
                                        candidates |> List.filter (fun c -> c.Event <> chosen.Event) |> List.map _.Event
                                    Key = Some(keyOf ("resolve/" + chosen.Event.Value))
                                })
                            detail
                    | _ -> withDetail detail, []
                | KeyCode.Char typed when allows DecisionControl.Settle ->
                    match detailChoices model |> List.tryFind (fun (k, _, _) -> k = typed) with
                    | Some(_, _, CardAnswer.Toggle option) ->
                        withDetail
                            { detail with
                                Marked =
                                    if detail.Marked.Contains option then
                                        detail.Marked.Remove option
                                    else
                                        detail.Marked.Add option
                            },
                        []
                    | Some(_, _, choice) ->
                        let options = record |> Option.map _.Options |> Option.defaultValue []

                        match decisionAnswer options detail.Marked choice with
                        | Some answer -> settle answer detail
                        | None -> withDetail detail, []
                    | None -> withDetail detail, []
                | _ -> withDetail detail, []

    // ---- the grants view (T303b) -------------------------------------------------------------------

    /// The pending requests the grants view lists: every one this TUI shows as a card, oldest first.
    let pendingGrants (model: Model) : GrantRequest list =
        model.Grants |> List.filter (relevant model)

    /// The grants the grants view lists: those in force, or every one with `All`; oldest first.
    let shownGrants (model: Model) : GrantEntry list =
        match model.GrantsPanel with
        | Some panel ->
            panel.Entries
            |> List.filter (fun entry -> panel.All || entry.Status = GrantStatus.Active)
            |> List.sortBy (fun entry -> entry.Grant.At, entry.Grant.Id.Value)
        | None -> []

    /// The request the grants view answers, while it is still pending.
    let panelRequest (model: Model) : GrantRequest option =
        model.GrantsPanel
        |> Option.bind _.Request
        |> Option.bind (fun id -> pendingGrants model |> List.tryFind (fun request -> request.Id = id))

    /// The grant the grants view shows in detail.
    let panelGrant (model: Model) : GrantEntry option =
        model.GrantsPanel
        |> Option.bind (fun panel ->
            panel.Detail
            |> Option.bind (fun id -> panel.Entries |> List.tryFind (fun entry -> entry.Grant.Id = id)))

    /// Whether a grant may be revoked from the grants view: by the host's owner (identity.md: viewers see the
    /// view, owners revoke), while it is in force.
    let revocable (model: Model) (entry: GrantEntry) : bool =
        model.Setup.Owner && entry.Status = GrantStatus.Active

    let private listGrants (panel: GrantsPanel) (model: Model) : Model * Cmd list =
        { model with
            GrantsPanel = Some { panel with Loading = true }
        },
        [ Cmd.ListGrants panel.All ]

    /// Opens the grants view (`/grants`): the grants in force are asked for; the grants log's events keep them
    /// live from then on (no polling).
    let private openGrants (model: Model) : Model * Cmd list =
        let model, closing = closeDecisions model

        let model, listing =
            listGrants (GrantsPanel.create false) { model with RunsPanel = None }

        model, closing @ listing

    /// The grants view's keys (T303b). In the list: `↑` `↓` select across the pending requests and the grants,
    /// `Enter` opens one, `a` lists every grant or only those in force, `Esc` closes. On a request: its card's keys
    /// answer it (only the scopes it offers), `Tab` picks a suggestion for a persistent answer, `Esc` goes back. On a
    /// grant: `R` writes the revoke's optional reason (a grant in force), `Enter` revokes, `Esc` cancels or goes back.
    /// Viewers neither answer nor revoke.
    let private grantsKey (panel: GrantsPanel) (key: Key) (model: Model) : Model * Cmd list =
        let set (panel: GrantsPanel) = { model with GrantsPanel = Some panel }

        let back () =
            set
                { panel with
                    Request = None
                    Detail = None
                    Revoking = None
                },
            []

        match panel.Revoking, panelRequest model, panelGrant model with
        | Some editor, _, Some entry ->
            let write (editor: Editor) =
                set { panel with Revoking = Some editor }, []

            match key.Code, key.Ctrl, key.Alt with
            | KeyCode.Escape, _, _ -> set { panel with Revoking = None }, []
            | KeyCode.Enter, false, false when revocable model entry ->
                let reason = editor.Text.Trim()

                set
                    { panel with
                        Revoking = None
                        Line = Some($"revoking {entry.Grant.Id.Value}…", false)
                    },
                [
                    Cmd.RevokeGrant
                        {
                            Grant = entry.Grant.Id
                            Reason = if reason = "" then None else Some reason
                        }
                ]
            | KeyCode.Paste pasted, _, _ -> write (Editor.insert (pasted.Replace('\n', ' ').Replace('\r', ' ')) editor)
            | KeyCode.Backspace, false, false -> write (Editor.backspace editor)
            | KeyCode.Delete, false, false -> write (Editor.delete editor)
            | KeyCode.Left, false, false -> write (Editor.left editor)
            | KeyCode.Right, false, false -> write (Editor.right editor)
            | KeyCode.Char typed, false, false -> write (Editor.insert typed editor)
            | _ -> model, []
        | _, Some request, _ ->
            let card = Card.Grant request

            match key.Code, key.Ctrl, key.Alt with
            | KeyCode.Escape, _, _ -> back ()
            | _ when not model.Setup.Owner -> model, []
            | KeyCode.Tab, false, false when broadens request -> cycleBroader key.Shift request model, []
            | KeyCode.Char c, false, false ->
                match choices model card |> List.tryFind (fun (k, _, _) -> k = c.ToLowerInvariant()) with
                | Some(_, _, choice) ->
                    // Answered: back to the list, where the request stays until the grants log settles it.
                    let model, cmds = answer card choice (set { panel with Request = None })
                    model, cmds
                | None -> model, []
            | _ -> model, []
        | _, _, Some entry ->
            match key.Code, key.Ctrl, key.Alt with
            | KeyCode.Escape, _, _ -> back ()
            | KeyCode.Char "R", false, false when revocable model entry ->
                set
                    { panel with
                        Revoking = Some Editor.empty
                        Line = None
                    },
                []
            | _ -> model, []
        | _ ->
            // The list (also once the request or grant shown went away).
            let pending = pendingGrants model
            let grants = shownGrants model
            let count = pending.Length + grants.Length
            let selected = min panel.Selected (max 0 (count - 1))

            let panel =
                { panel with
                    Request = None
                    Detail = None
                    Revoking = None
                }

            match key.Code with
            | _ when key.Ctrl || key.Alt -> model, []
            | KeyCode.Escape -> { model with GrantsPanel = None }, []
            | KeyCode.Up ->
                set
                    { panel with
                        Selected = max 0 (selected - 1)
                    },
                []
            | KeyCode.Down ->
                set
                    { panel with
                        Selected = min (max 0 (count - 1)) (selected + 1)
                    },
                []
            | KeyCode.Enter when selected < pending.Length ->
                set
                    { panel with
                        Selected = selected
                        Request = Some pending[selected].Id
                        Line = None
                    },
                []
            | KeyCode.Enter when selected < count ->
                set
                    { panel with
                        Selected = selected
                        Detail = Some grants[selected - pending.Length].Grant.Id
                        Line = None
                    },
                []
            | KeyCode.Char "a" ->
                listGrants
                    { panel with
                        All = not panel.All
                        Entries = []
                        Selected = 0
                        Line = None
                    }
                    model
            | _ -> model, []

    let private run (command: TuiCommand) (argument: string) (model: Model) : Model * Cmd list =
        let model = { model with Palette = None }

        match command.Action with
        | CommandAction.NewSession -> leave "creating a new session" model, [ Cmd.NewSession ]
        | CommandAction.Sessions ->
            { model with
                Palette =
                    Some
                        { Palette.create "Sessions" [] with
                            Loading = true
                        }
            },
            [ Cmd.ListSessions ]
        | CommandAction.Model when argument = "" ->
            notice "type the model after the command: /model provider/model" model, []
        | CommandAction.Model ->
            match model.Session with
            | Some session ->
                let key = $"{model.Setup.Keys}/model/{model.Count + 1}"

                notice
                    $"model: {argument} from the next turn"
                    { model with
                        Count = model.Count + 1
                        Setup =
                            { model.Setup with
                                Model = Some argument
                            }
                    },
                [ Cmd.Override(session.Id, key, [ "model.role.main", Json.String argument ]) ]
            | None -> error "the session has not started yet" model, []
        | CommandAction.Detail -> cycleDetail model, []
        | CommandAction.Runs ->
            let model, closing = closeDecisions model

            { model with
                RunsPanel = Some RunsPanel.empty
                GrantsPanel = None
            },
            closing @ [ Cmd.ListRuns ]
        | CommandAction.Decisions -> openDecisions model
        | CommandAction.Grants -> openGrants model
        | CommandAction.Theme ->
            match themes |> List.tryFind (fun (_, name) -> name = argument.ToLowerInvariant()) with
            | Some(choice, name) ->
                notice
                    $"theme: {name}"
                    { model with
                        Setup = { model.Setup with Theme = choice }
                    },
                []
            | None when argument = "" ->
                { model with
                    Palette =
                        Some(
                            Palette.create
                                "Theme"
                                (themes |> List.map (fun (_, name) -> PaletteItem.Value(command, name)))
                        )
                },
                []
            | None -> error $"no theme {argument}: auto, dark, light or ansi16" model, []
        | CommandAction.Approvals ->
            match argument.ToLowerInvariant() with
            | "" -> switchApprovals model
            | "ask"
            | "auto"
            | "yolo" as mode -> setApprovals mode model
            | other -> error $"no approval mode {other}: ask, auto or yolo" model, []
        | CommandAction.Yolo -> setApprovals "yolo" model
        | CommandAction.Context -> notice (Timeline.contextLine model.Timeline) model, []
        | CommandAction.Goal ->
            match argument.Split(" -- ", 2) with
            | [| objective; verify |] when objective.Trim() <> "" && verify.Trim() <> "" ->
                let key = $"{model.Setup.Keys}/goal/{model.Count + 1}"

                notice $"goal: {objective.Trim()} (checked by `{verify.Trim()}`)" { model with Count = model.Count + 1 },
                [
                    Cmd.StartGoal(model.Session |> Option.map _.Id, key, objective.Trim(), verify.Trim())
                ]
            | _ -> error "type the objective and its check: /goal <objective> -- <check command>" model, []
        | CommandAction.Workflow when argument.Trim() = "" ->
            if model.Workflows.IsEmpty then
                notice
                    "no workflows yet: put them in .lem/workflows (a trusted project) or the host's workflows directory"
                    model,
                [ Cmd.ListWorkflows ]
            else
                { model with
                    Palette =
                        Some(
                            Palette.create
                                "Workflows"
                                (model.Workflows |> List.map (fun w -> PaletteItem.Value(command, w.Name)))
                        )
                },
                [ Cmd.ListWorkflows ]
        | CommandAction.Workflow ->
            let trimmed = argument.Trim()
            let space = trimmed.IndexOf ' '

            if space < 0 then
                pickWorkflow trimmed model
            else
                startWorkflow (trimmed.Substring(0, space)) (trimmed.Substring(space + 1)) model
        | CommandAction.RunWorkflow name when argument.Trim() = "" -> pickWorkflow name model
        | CommandAction.RunWorkflow name -> startWorkflow name argument model
        | CommandAction.Exit -> { model with Quitting = true }, [ Cmd.Quit ]

    /// The `@word` being typed at the end of the prompt, if any (an agent's name is being written).
    let private mentionAtEnd (text: string) : string option =
        let start = text.LastIndexOfAny [| ' '; '\n'; '\t'; '(' |] + 1
        let word = text.Substring start

        if
            word.StartsWith '@'
            && (word.Length = 1
                || word.Substring 1
                   |> Seq.forall (fun c -> Char.IsAsciiLetterLower c || Char.IsAsciiDigit c || c = '-'))
        then
            Some(word.Substring 1)
        else
            None

    /// The agents an `@` being typed may name, best first: names that start with what was typed, then
    /// names that contain it.
    let mentioning (model: Model) : AgentChoice list =
        match mentionAtEnd model.Editor.Text with
        | None -> []
        | Some typed ->
            let starts = model.Agents |> List.filter (fun a -> a.Name.StartsWith typed)

            let contains =
                model.Agents
                |> List.filter (fun a -> not (a.Name.StartsWith typed) && a.Name.Contains typed)

            starts @ contains

    /// Completes the `@` being typed with the best agent's name.
    let completeMention (model: Model) : Model =
        match mentioning model, mentionAtEnd model.Editor.Text with
        | agent :: _, Some typed ->
            let text = model.Editor.Text
            let kept = text.Substring(0, text.Length - typed.Length)

            { model with
                Editor = Editor.ofText (kept + agent.Name + " ")
            }
        | _ -> model

    /// The `@name`s of the prompt that name no agent of the session (shown as a warning before sending).
    let unknownMentions (model: Model) : string list =
        if model.Agents.IsEmpty then
            []
        else
            let text = model.Editor.Text
            let typing = mentionAtEnd text

            [
                let mutable i = 0

                while i < text.Length do
                    if text[i] = '@' && (i = 0 || Char.IsWhiteSpace text[i - 1] || text[i - 1] = '(') then
                        let mutable j = i + 1

                        while j < text.Length
                              && (Char.IsAsciiLetterLower text[j] || Char.IsAsciiDigit text[j] || text[j] = '-') do
                            j <- j + 1

                        let name = text.Substring(i + 1, j - i - 1).TrimEnd('-')

                        if
                            name <> ""
                            && not (model.Agents |> List.exists (fun a -> a.Name = name))
                            && not (j = text.Length && typing.IsSome)
                        then
                            yield name

                        i <- j
                    else
                        i <- i + 1
            ]
            |> List.distinct

    /// The commands a `/` prompt being typed may name, best first.
    let slashes (model: Model) : TuiCommand list =
        let text = model.Editor.Text

        if text.StartsWith('/') && not (text.Contains '\n') && not (text.Contains ' ') then
            Commands.search (text.Substring 1) (commandsOf model)
        else
            []

    /// A `/` prompt sent: its command (or the best one for what was typed), never the agent.
    let private slash (model: Model) : (Model * Cmd list) option =
        match Commands.parse (commandsOf model) model.Editor.Text with
        | None -> None
        | Some(Ok(command, argument)) -> Some(run command argument { model with Editor = Editor.empty })
        | Some(Error name) ->
            match slashes model with
            | command :: _ -> Some(run command "" { model with Editor = Editor.empty })
            | [] -> Some(error $"no command {name}: Ctrl+P lists them" model, [])

    let private paletteKey (palette: Palette) (key: Key) (model: Model) : Model * Cmd list =
        let shown = Palette.shown palette

        let set (palette: Palette) =
            { model with Palette = Some palette }, []

        match key.Code, key.Ctrl, key.Alt with
        | KeyCode.Escape, false, false
        | KeyCode.Char "p", true, false -> { model with Palette = None }, []
        | KeyCode.Up, false, false ->
            set
                { palette with
                    Selected = max 0 (palette.Selected - 1)
                }
        | KeyCode.Down, false, false
        | KeyCode.Tab, false, false ->
            set
                { palette with
                    Selected = min (max 0 (shown.Length - 1)) (palette.Selected + 1)
                }
        | KeyCode.Enter, false, false ->
            match List.tryItem palette.Selected shown with
            | Some(PaletteItem.Command command) -> run command "" model
            | Some(PaletteItem.Value(command, value)) -> run command value model
            | Some(PaletteItem.Session session) ->
                match model.Session with
                | Some current when current.Id = session.Id -> { model with Palette = None }, []
                | _ -> leave ("opening " + session.Id) model, [ Cmd.OpenSession session.Id ]
            | None -> model, []
        | KeyCode.Backspace, false, false when palette.Query <> "" ->
            let clusters = Text.clusters palette.Query

            set
                { palette with
                    Query = clusters |> List.truncate (clusters.Length - 1) |> String.concat ""
                    Selected = 0
                }
        | KeyCode.Char c, false, false ->
            set
                { palette with
                    Query = palette.Query + c
                    Selected = 0
                }
        | KeyCode.Paste text, _, _ ->
            set
                { palette with
                    Query = palette.Query + Text.firstLine text
                    Selected = 0
                }
        | _ -> model, []

    /// The keys of a workflow's inputs form (T305c): `Tab`/`↓` and `Shift+Tab`/`↑` move between fields,
    /// `Enter` starts the workflow when every field holds a value of its type (else it goes to the first
    /// wrong one), `Esc` closes the form. A boolean is switched with `Space`, `←` `→` (or `t`/`f`); other
    /// fields are edited as the prompt is, on one line.
    let private formKey (form: WorkflowForm) (key: Key) (model: Model) : Model * Cmd list =
        let set (form: WorkflowForm) = { model with Form = Some form }, []
        let count = form.Fields.Length

        let move (delta: int) =
            set
                { form with
                    Selected = (form.Selected + delta + count) % (max 1 count)
                }

        let field = List.tryItem form.Selected form.Fields

        let write (editor: Editor) =
            set
                { form with
                    Fields =
                        form.Fields
                        |> List.mapi (fun i f -> if i = form.Selected then { f with Editor = editor } else f)
                }

        let boolean = field |> Option.exists (fun f -> f.Input.Type = "boolean")

        let editor = field |> Option.map _.Editor |> Option.defaultValue Editor.empty

        match key.Code, key.Ctrl, key.Alt with
        | KeyCode.Escape, false, false -> { model with Form = None }, []
        | KeyCode.Enter, false, false ->
            match WorkflowForm.inputs form with
            | Ok inputs -> launch form.Workflow.Name inputs model
            | Error((i, problem) :: _) ->
                let name =
                    List.tryItem i form.Fields |> Option.map _.Input.Name |> Option.defaultValue ""

                error
                    $"{name}: {problem}"
                    { model with
                        Form = Some { form with Selected = i }
                    },
                []
            | Error [] -> model, []
        | KeyCode.Tab, false, false when key.Shift -> move -1
        | KeyCode.Up, false, false -> move -1
        | KeyCode.Tab, false, false
        | KeyCode.Down, false, false -> move 1
        | (KeyCode.Char " " | KeyCode.Left | KeyCode.Right), false, false when boolean ->
            write (Editor.ofText (if editor.Text.Trim() = "true" then "false" else "true"))
        | KeyCode.Char("t" | "y"), false, false when boolean -> write (Editor.ofText "true")
        | KeyCode.Char("f" | "n"), false, false when boolean -> write (Editor.ofText "false")
        | (KeyCode.Backspace | KeyCode.Delete), false, false when boolean -> write Editor.empty
        | _, _, _ when boolean -> model, []
        | KeyCode.Paste text, _, _ ->
            write (Editor.insert (text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ')) editor)
        | KeyCode.Backspace, false, false
        | KeyCode.Char "h", true, false -> write (Editor.backspace editor)
        | KeyCode.Backspace, _, true
        | KeyCode.Char "w", true, false -> write (Editor.deleteWord editor)
        | KeyCode.Delete, false, false -> write (Editor.delete editor)
        | KeyCode.Left, false, false
        | KeyCode.Char "b", true, false -> write (Editor.left editor)
        | KeyCode.Right, false, false
        | KeyCode.Char "f", true, false -> write (Editor.right editor)
        | KeyCode.Left, true, _
        | KeyCode.Left, _, true -> write (Editor.wordLeft editor)
        | KeyCode.Right, true, _
        | KeyCode.Right, _, true -> write (Editor.wordRight editor)
        | KeyCode.Home, _, _
        | KeyCode.Char "a", true, false -> write (Editor.home editor)
        | KeyCode.End, _, _
        | KeyCode.Char "e", true, false -> write (Editor.``end`` editor)
        | KeyCode.Char "u", true, false -> write (Editor.killToStart editor)
        | KeyCode.Char "k", true, false -> write (Editor.killToEnd editor)
        | KeyCode.Char c, false, false -> write (Editor.insert c editor)
        | _ -> model, []

    /// The command palette over everything.
    let openPalette (model: Model) : Model =
        { model with
            Palette = Some(Palette.create "Commands" (commandsOf model |> List.map PaletteItem.Command))
        }

    // ---- keys -----------------------------------------------------------------------------------

    let private history (delta: int) (model: Model) : Model =
        let prompts = Timeline.prompts model.Timeline |> List.rev

        match model.History, delta with
        | None, d when d < 0 && not prompts.IsEmpty ->
            { model with
                History = Some(0, model.Editor.Text)
                Editor = Editor.ofText prompts[0]
            }
        | Some(index, draft), d ->
            let next = index - d

            if next < 0 then
                { model with
                    History = None
                    Editor = Editor.ofText draft
                }
            elif next < prompts.Length then
                { model with
                    History = Some(next, draft)
                    Editor = Editor.ofText prompts[next]
                }
            else
                model
        | _ -> model

    /// Rows `PgUp` and `PgDn` scroll: the transcript's rows on the screen, but two kept for context
    /// (half the screen before a frame was drawn).
    let private transcriptPage (model: Model) =
        if model.TranscriptRoom > 0 then
            max 1 (model.TranscriptRoom - 2)
        else
            max 1 (model.Height / 2)

    /// Rows one notch of the mouse wheel scrolls.
    let private wheelRows = 3

    /// Scrolls the transcript up (`rows` > 0) or down, never past its end; the view keeps it within
    /// its first row (`View.settle`).
    let private scroll (rows: int) (model: Model) : (Model * Cmd list) option =
        Some(
            { model with
                Scroll = max 0 (model.Scroll + rows)
            },
            []
        )

    // ---- items ----------------------------------------------------------------------------------

    /// The transcript's items at the model's detail, in order.
    let items (model: Model) : Item list =
        Items.all model.Verbosity (Timeline.blocks model.Timeline)

    /// The item selected, while the person selects items.
    let selected (model: Model) : Item option =
        match model.Selection with
        | Some id -> items model |> List.tryFind (fun item -> item.Id = id)
        | None -> None

    let private selectItem (item: Item) (model: Model) : Model =
        { model with
            Selection = Some item.Id
            Reveal = Some item.Id
        }

    /// Selects the item above the one selected (the newest when none is, or it is gone), or below
    /// it: past the newest, selecting ends. At the oldest it stays.
    let private moveSelection (up: bool) (model: Model) : Model =
        let all = items model
        let shown = Items.shown model.Folds

        let before, after =
            match model.Selection with
            | Some id ->
                match List.tryFindIndex (fun (item: Item) -> item.Id = id) all with
                | Some i -> List.take i all, List.skip (i + 1) all
                | None -> all, []
            | None -> all, []

        let next =
            if up then
                before |> List.filter shown |> List.tryLast
            else
                after |> List.filter shown |> List.tryHead

        match next, up with
        | Some item, _ -> selectItem item model
        | None, true when model.Selection.IsSome -> { model with Reveal = model.Selection }
        | None, true -> notice "nothing to select yet" model
        | None, false ->
            { model with
                Selection = None
                Reveal = None
            }

    /// Selects the oldest item, or the newest.
    let private selectEnd (oldest: bool) (model: Model) : Model =
        let shown = items model |> List.filter (Items.shown model.Folds)

        match (if oldest then List.tryHead shown else List.tryLast shown) with
        | Some item -> selectItem item model
        | None -> model

    /// The item selected shown as the person chose.
    let private foldSelected (fold: Fold) (model: Model) : Model =
        match selected model with
        | Some item ->
            { model with
                Folds = Map.add item.Id fold model.Folds
                Reveal = Some item.Id
            }
        | None -> model

    /// The item selected expanded, or collapsed if it shows more than its line.
    let private toggleSelected (model: Model) : Model =
        match selected model with
        | Some item ->
            { model with
                Folds = Items.toggle model.Folds item
                Reveal = Some item.Id
            }
        | None -> model

    /// A click on the transcript: the item under it expanded, or collapsed if it shows more than its
    /// line (and selected, while selecting).
    let private click (column: int) (row: int) (model: Model) : Model =
        match Map.tryFind row model.ItemsAt with
        | Some id when column < model.ItemsWidth ->
            match items model |> List.tryFind (fun item -> item.Id = id) with
            | Some item ->
                { model with
                    Folds = Items.toggle model.Folds item
                    Selection = model.Selection |> Option.map (fun _ -> id)
                    Reveal = Some id
                }
            | None -> model
        | _ -> model

    let private edit (key: Key) (model: Model) : Model * Cmd list =
        let editor = model.Editor
        let set (editor: Editor) = { model with Editor = editor }, []

        match key.Code, key.Ctrl, key.Alt with
        | KeyCode.Enter, false, true
        | KeyCode.Enter, true, false -> set (Editor.newline editor)
        | KeyCode.Enter, false, false when key.Shift -> set (Editor.newline editor)
        | KeyCode.Char "j", true, false -> set (Editor.newline editor)
        | KeyCode.Paste text, _, _ -> set (Editor.insert text editor)
        | KeyCode.Backspace, false, false
        | KeyCode.Char "h", true, false -> set (Editor.backspace editor)
        | KeyCode.Backspace, _, true
        | KeyCode.Char "w", true, false -> set (Editor.deleteWord editor)
        | KeyCode.Delete, false, false -> set (Editor.delete editor)
        | KeyCode.Left, false, false
        | KeyCode.Char "b", true, false -> set (Editor.left editor)
        | KeyCode.Right, false, false
        | KeyCode.Char "f", true, false -> set (Editor.right editor)
        | KeyCode.Left, true, _
        | KeyCode.Left, _, true
        | KeyCode.Char "b", false, true -> set (Editor.wordLeft editor)
        | KeyCode.Right, true, _
        | KeyCode.Right, _, true
        | KeyCode.Char "f", false, true -> set (Editor.wordRight editor)
        | KeyCode.Home, _, _
        | KeyCode.Char "a", true, false -> set (Editor.home editor)
        | KeyCode.End, _, _
        | KeyCode.Char "e", true, false -> set (Editor.``end`` editor)
        | KeyCode.Char "u", true, false -> set (Editor.killToStart editor)
        | KeyCode.Char "k", true, false -> set (Editor.killToEnd editor)
        | KeyCode.Up, false, false ->
            match Editor.line editor with
            | 0, _ -> history -1 model, []
            | _ -> set (Editor.up editor)
        | KeyCode.Down, false, false ->
            match Editor.line editor with
            | line, count when line = count - 1 -> history 1 model, []
            | _ -> set (Editor.down editor)
        | KeyCode.Char c, false, false -> set (Editor.insert c editor)
        | _ -> model, []

    /// Keys every screen has: exit, interrupt, scrolling, detail, redraw.
    let private common (key: Key) (model: Model) : (Model * Cmd list) option =
        match key.Code, key.Ctrl, key.Alt with
        | KeyCode.Char "c", true, false ->
            match model.ExitArmed with
            | Some at when model.Now - at <= 3L * second -> Some({ model with Quitting = true }, [ Cmd.Quit ])
            | _ ->
                let armed =
                    { model with
                        ExitArmed = Some model.Now
                    }

                if not (Editor.isEmpty model.Editor) then
                    Some(
                        notice
                            "cleared · Ctrl+C again to exit"
                            { armed with
                                Editor = Editor.empty
                                History = None
                            },
                        []
                    )
                elif running model then
                    let model, cmds = interrupt armed
                    Some(notice "interrupting… · Ctrl+C again to exit" model, cmds)
                else
                    Some(notice "Ctrl+C again to exit" armed, [])
        | KeyCode.Char "d", true, false when Editor.isEmpty model.Editor ->
            Some({ model with Quitting = true }, [ Cmd.Quit ])
        | KeyCode.Escape, false, false ->
            if running model then
                Some(interrupt model)
            else
                Some({ model with Notice = None; Scroll = 0 }, [])
        | KeyCode.PageUp, _, _ -> scroll (transcriptPage model) model
        | KeyCode.PageDown, _, _ -> scroll (-(transcriptPage model)) model
        | KeyCode.WheelUp, _, _ -> scroll wheelRows model
        | KeyCode.WheelDown, _, _ -> scroll (-wheelRows) model
        // The transcript's top (no further than all its rows; the view stops at its first) and end.
        | KeyCode.Home, true, false ->
            Some(
                { model with
                    Scroll = max model.Scroll model.TranscriptRows
                },
                []
            )
        | KeyCode.End, true, false -> Some({ model with Scroll = 0 }, [])
        | KeyCode.Char "o", true, false -> Some(cycleDetail model, [])
        | KeyCode.Char "l", true, false -> Some(model, [ Cmd.Redraw ])
        | _ -> None

    /// What the agent changed in the turn whose result card is selected, if it changed files.
    let selectedChanges (model: Model) : ChangesInfo option =
        match model.Selection with
        | Some(ItemId.Ending turn) -> model.Changes.TryFind turn |> Option.filter (fun c -> not c.Files.IsEmpty)
        | _ -> None

    /// Keys while the person selects items: `↑` `↓` move (with any modifier), `Enter` or `Space`
    /// expands or collapses, `→` expands and `←` collapses, `Home` `End` go to the oldest and the
    /// newest, `Esc` ends it; scrolling, the detail and redrawing keep it. Any other key ends it
    /// (`None`) and does what it does.
    let private selecting (key: Key) (model: Model) : (Model * Cmd list) option =
        match key.Code, key.Ctrl, key.Alt with
        | KeyCode.Up, _, _ -> Some(moveSelection true model, [])
        | KeyCode.Down, _, _ -> Some(moveSelection false model, [])
        | KeyCode.Enter, false, false
        | KeyCode.Char " ", false, false -> Some(toggleSelected model, [])
        | KeyCode.Right, false, false -> Some(foldSelected Fold.Expanded model, [])
        | KeyCode.Left, false, false -> Some(foldSelected Fold.Collapsed model, [])
        | KeyCode.Click(column, row), _, _ -> Some(click column row model, [])
        | KeyCode.Home, false, false -> Some(selectEnd true model, [])
        | KeyCode.End, false, false -> Some(selectEnd false model, [])
        // On a result card that shows what its turn changed (T205b): its patch, and undoing it.
        | KeyCode.Char "d", false, false when (selectedChanges model).IsSome ->
            let turn = (selectedChanges model).Value.Turn

            Some(
                { model with
                    Diffs =
                        if model.Diffs.Contains turn then
                            model.Diffs.Remove turn
                        else
                            model.Diffs.Add turn
                    Reveal = model.Selection
                },
                []
            )
        | KeyCode.Char "u", false, false when (selectedChanges model).IsSome && model.Session.IsSome ->
            let turn = (selectedChanges model).Value.Turn

            Some(
                notice $"turn {turn}: what undoing it would do…" model,
                [ Cmd.PreviewUndo(model.Session.Value.Id, turn) ]
            )
        | KeyCode.Escape, false, false ->
            Some(
                { model with
                    Selection = None
                    Reveal = None
                },
                []
            )
        | KeyCode.PageUp, _, _
        | KeyCode.PageDown, _, _
        | KeyCode.WheelUp, _, _
        | KeyCode.WheelDown, _, _
        | KeyCode.Home, true, false
        | KeyCode.End, true, false
        | KeyCode.Char "o", true, false
        | KeyCode.Char "l", true, false -> common key model
        | _ -> None

    /// A key, when nothing is selected.
    /// How often the host's runs are asked for again (microseconds).
    let private runsEvery = 20L * 1_000_000L

    /// How often the host's runs are asked for while this session runs a turn (T304j): runs its cells
    /// start show up within seconds.
    let private runsEveryInTurn = 2L * 1_000_000L

    /// The runs this session started that have not ended (T304j: a cell's `lem.workflow.run`, the agents it
    /// invokes, the TUI's `/workflow` and `/goal`): followed, whatever their kind or workspace.
    let sessionRuns (model: Model) : RunListItem list =
        match model.Session with
        | Some session ->
            model.HostRuns
            |> List.filter (fun r -> r.Session = Some session.Id && r.EndedAt.IsNone)
        | None -> []

    /// The host's workflows and goals started in this session's workspace (T215c): what the sidebar
    /// and the footer show.
    let workspaceRuns (model: Model) : RunListItem list =
        let workspace =
            model.Session
            |> Option.map _.Workspace
            |> Option.defaultValue model.Setup.Workspace

        model.HostRuns
        |> List.filter (fun r -> (r.Kind = "workflow" || r.Kind = "goal") && r.Workspace = Some workspace)

    /// A run as the sidebar shows it, live when it is followed: status, dollars, end, what it waits on.
    let runNow (model: Model) (item: RunListItem) : RunListItem =
        match model.Runs.TryFind item.Run |> Option.bind _.State with
        | Some state ->
            { item with
                Status = Lem.Runs.RunTimeline.status state
                Usd = state.Budget.Spent.Usd
                CreatedAt = state.CreatedAt
                EndedAt = state.EndedAt
                Waiting =
                    state.Steps
                    |> List.tryPick (fun s ->
                        match s.Status with
                        | Lem.Runs.StepStatus.Waiting reason when reason.StartsWith "approval: " -> Some reason
                        | Lem.Runs.StepStatus.Waiting reason -> Some(s.Label + ": " + reason)
                        | _ -> None)
                Note = Lem.Runs.RunTimeline.note state |> Option.orElse item.Note
            }
        | None -> item

    /// The workspace's runs for the sidebar (T215c): the active ones (this session's first, newest
    /// first), then the last three that ended.
    let sidebarRuns (model: Model) : RunListItem list * RunListItem list =
        let session = model.Session |> Option.map _.Id
        let runs = workspaceRuns model |> List.map (runNow model)

        let active =
            runs
            |> List.filter (fun r -> r.EndedAt.IsNone)
            |> List.sortBy (fun r -> (if r.Session = session && session.IsSome then 0 else 1), -r.CreatedAt)

        let ended =
            runs
            |> List.filter (fun r -> r.EndedAt.IsSome)
            |> List.sortByDescending (fun r -> r.EndedAt)
            |> List.truncate 3

        active, ended

    /// The rows of the run the panel shows (T215), from the runs followed.
    let runRows (model: Model) : Lem.Runs.TimelineRow list =
        match model.RunsPanel |> Option.bind _.Open with
        | None -> []
        | Some run ->
            let lookup (id: string) =
                model.Runs.TryFind id |> Option.bind _.State

            match lookup run with
            | Some state -> Lem.Runs.RunTimeline.rows lookup model.RunsPanel.Value.Expanded state
            | None -> []

    /// What the runs panel offers on the run it shows, for the row selected (T215b): the run's
    /// `RunTimeline.controls`, the same as every client's; nothing until its state arrives.
    let runControls (model: Model) : Lem.Runs.RunControl list =
        match model.RunsPanel with
        | Some({ Open = Some run } as panel) ->
            match model.Runs.TryFind run |> Option.bind _.State with
            | Some state -> Lem.Runs.RunTimeline.controls state (List.tryItem panel.Selected (runRows model))
            | None -> []
        | _ -> []

    /// A raise as written in the runs panel (T215b): dollars, then optionally steps (`5`, `$2.50`, `5 20`).
    let raiseOf (text: string) : Result<decimal option * int option, string> =
        let words =
            text.Replace("$", " ").Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun word -> word <> "+" && word <> "steps" && word <> "usd")
            |> List.ofArray

        let usd (word: string) =
            match
                Decimal.TryParse(
                    word.TrimStart '+',
                    Globalization.NumberStyles.Number,
                    Globalization.CultureInfo.InvariantCulture
                )
            with
            | true, usd when usd >= 0m -> Ok usd
            | _ -> Error $"{word} is not an amount of dollars"

        let steps (word: string) =
            match
                Int32.TryParse(
                    word.TrimStart '+',
                    Globalization.NumberStyles.None,
                    Globalization.CultureInfo.InvariantCulture
                )
            with
            | true, steps -> Ok steps
            | _ -> Error $"{word} is not a number of steps"

        match words with
        | [] -> Error "write the dollars to add, then the steps if any"
        | [ dollars ] -> usd dollars |> Result.map (fun usd -> Some usd, None)
        | [ dollars; more ] ->
            match usd dollars, steps more with
            | Ok usd, Ok steps -> Ok(Some usd, Some steps)
            | Error e, _
            | _, Error e -> Error e
        | _ -> Error "write the dollars to add, then the steps if any"

    /// The keys of the raise the runs panel asks for (`b`, T215b): it is written on one line; `Enter`
    /// raises the run's budget (`run/extendBudget`: the host asks for a `budget.raise` grant), `Esc` closes.
    let private raiseKey
        (panel: RunsPanel)
        (editor: Editor)
        (run: string)
        (key: Key)
        (model: Model)
        : Model * Cmd list =
        let write (editor: Editor) =
            { model with
                RunsPanel = Some { panel with Raise = Some editor }
            },
            []

        match key.Code, key.Ctrl, key.Alt with
        | KeyCode.Escape, _, _ ->
            { model with
                RunsPanel = Some { panel with Raise = None }
            },
            []
        | KeyCode.Enter, false, false ->
            match raiseOf editor.Text with
            | Ok(usd, steps) ->
                let count = model.Count + 1

                notice
                    $"run {run}: raising its budget"
                    { model with
                        Count = count
                        RunsPanel = Some { panel with Raise = None }
                    },
                [ Cmd.ExtendRun(run, $"{model.Setup.Keys}/run-raise/{count}", usd, steps) ]
            | Error problem -> error problem model, []
        | KeyCode.Paste text, _, _ -> write (Editor.insert (text.Replace('\n', ' ').Replace('\r', ' ')) editor)
        | KeyCode.Backspace, false, false -> write (Editor.backspace editor)
        | KeyCode.Delete, false, false -> write (Editor.delete editor)
        | KeyCode.Left, false, false -> write (Editor.left editor)
        | KeyCode.Right, false, false -> write (Editor.right editor)
        | KeyCode.Char text, false, false -> write (Editor.insert text editor)
        | _ -> model, []

    /// The runs panel's keys (T215): in the list, `↑` `↓`, `Enter` opens a run, `Esc` closes; in a run's
    /// timeline, `↑` `↓`, `Enter`/`→` shows a step's child run, `←` hides it, `p` pauses, `r` resumes, `c`
    /// cancels the run, `y`/`n` answer the selected approval gate, `Esc` goes back to the list; and (T215b)
    /// `b` raises its budget, `f` forks it at the selected step, `R` relaunches it, `a` attaches to the
    /// session the selected step works in. A control acts only when `RunTimeline.controls` offers it.
    let private runsKey (panel: RunsPanel) (key: Key) (model: Model) : Model * Cmd list =
        let set (panel: RunsPanel) = { model with RunsPanel = Some panel }

        let follow (run: string) (title: string) (model: Model) =
            if model.Runs.ContainsKey run then
                model, []
            else
                { model with
                    Runs = model.Runs.Add(run, FollowedRun.create title)
                },
                [ Cmd.FollowRun run ]

        let nextKey (what: string) =
            $"{model.Setup.Keys}/{what}/{model.Count + 1}"

        match panel.Open, key.Code with
        | None, KeyCode.Escape -> { model with RunsPanel = None }, []
        | None, KeyCode.Up ->
            set
                { panel with
                    Selected = max 0 (panel.Selected - 1)
                },
            []
        | None, KeyCode.Down ->
            set
                { panel with
                    Selected = min (max 0 (panel.Entries.Length - 1)) (panel.Selected + 1)
                },
            []
        | None, KeyCode.Enter ->
            match List.tryItem panel.Selected panel.Entries with
            | Some entry ->
                follow
                    entry.Run
                    entry.Title
                    (set
                        { panel with
                            Open = Some entry.Run
                            Selected = 0
                        })
            | None -> model, []
        | None, _ -> model, []
        | Some run, _ when panel.Raise.IsSome -> raiseKey panel panel.Raise.Value run key model
        | Some _, KeyCode.Escape -> set { panel with Open = None; Selected = 0 }, []
        | Some run, _ ->
            let rows = runRows model
            let selected = List.tryItem panel.Selected rows
            let controls = runControls model
            let allows (control: Lem.Runs.RunControl) = List.contains control controls

            match key.Code with
            | KeyCode.Up ->
                set
                    { panel with
                        Selected = max 0 (panel.Selected - 1)
                    },
                []
            | KeyCode.Down ->
                set
                    { panel with
                        Selected = min (max 0 (rows.Length - 1)) (panel.Selected + 1)
                    },
                []
            | KeyCode.Enter
            | KeyCode.Right ->
                match selected with
                | Some({ Child = Some child } as row) when not row.Expanded ->
                    follow
                        child
                        row.Label
                        (set
                            { panel with
                                Expanded = panel.Expanded.Add row.Key
                            })
                | Some({ Child = Some _ } as row) ->
                    set
                        { panel with
                            Expanded = panel.Expanded.Remove row.Key
                        },
                    []
                | _ -> model, []
            | KeyCode.Left ->
                match selected with
                | Some row when row.Expanded ->
                    set
                        { panel with
                            Expanded = panel.Expanded.Remove row.Key
                        },
                    []
                | _ -> model, []
            | _ when key.Ctrl || key.Alt -> model, []
            | KeyCode.Char("p" | "r" | "c" as letter) ->
                let action, control =
                    match letter with
                    | "p" -> "pause", Lem.Runs.RunControl.Pause
                    | "r" -> "resume", Lem.Runs.RunControl.Resume
                    | _ -> "cancel", Lem.Runs.RunControl.Cancel

                if allows control then
                    notice $"run {run}: {action}" { model with Count = model.Count + 1 },
                    [ Cmd.ControlRun(run, action, nextKey ("run-" + action)) ]
                else
                    model, []
            | KeyCode.Char("y" | "n" as letter) ->
                let gate =
                    controls
                    |> List.tryPick (fun control ->
                        match control with
                        | Lem.Runs.RunControl.Answer(run, gate) -> Some(run, gate)
                        | _ -> None)

                match gate, selected with
                | Some(gateRun, gate), Some row ->
                    let approve = letter = "y"
                    let word = if approve then "approved" else "refused"

                    notice $"{row.Label}: {word}" model, [ Cmd.AnswerRun(gateRun, Some gate, approve) ]
                | _ -> notice "select a step waiting for approval to answer it" model, []
            | KeyCode.Char "a" ->
                let session =
                    controls
                    |> List.tryPick (fun control ->
                        match control with
                        | Lem.Runs.RunControl.Attach session -> Some session
                        | _ -> None)

                match session with
                | Some session when model.Session |> Option.exists (fun s -> s.Id = session) ->
                    { model with RunsPanel = None }, []
                | Some session ->
                    { leave ("opening " + session) model with
                        RunsPanel = None
                    },
                    [ Cmd.OpenSession session ]
                | None -> model, []
            | KeyCode.Char "f" ->
                let step =
                    controls
                    |> List.tryPick (fun control ->
                        match control with
                        | Lem.Runs.RunControl.Fork step -> Some step
                        | _ -> None)

                match step with
                | Some step ->
                    notice $"run {run}: forking at {step}" { model with Count = model.Count + 1 },
                    [ Cmd.ForkRun(run, step, nextKey "run-fork") ]
                | None -> model, []
            | KeyCode.Char "R" when allows Lem.Runs.RunControl.Relaunch ->
                notice $"run {run}: relaunching" { model with Count = model.Count + 1 },
                [ Cmd.RelaunchRun(run, nextKey "run-relaunch") ]
            | KeyCode.Char "b" when allows Lem.Runs.RunControl.ExtendBudget ->
                set { panel with Raise = Some Editor.empty }, []
            | _ -> model, []

    let private keyed (key: Key) (model: Model) : Model * Cmd list =
        match model.Palette, key.Code, key.Ctrl with
        | Some palette, _, _ when not (key.Code = KeyCode.Char "c" && key.Ctrl) -> paletteKey palette key model
        | None, _, _ when model.Form.IsSome && not (key.Code = KeyCode.Char "c" && key.Ctrl) ->
            formKey model.Form.Value key model
        | None, _, _ when model.RunsPanel.IsSome && not (key.Code = KeyCode.Char "c" && key.Ctrl) ->
            runsKey model.RunsPanel.Value key model
        | None, _, _ when model.DecisionsPanel.IsSome && not (key.Code = KeyCode.Char "c" && key.Ctrl) ->
            decisionsKey model.DecisionsPanel.Value key model
        | None, _, _ when model.GrantsPanel.IsSome && not (key.Code = KeyCode.Char "c" && key.Ctrl) ->
            grantsKey model.GrantsPanel.Value key model
        | None, KeyCode.Char "p", true -> openPalette { model with ExitArmed = None }, []
        // `Shift+↑` (or `Ctrl+↑`, `Alt+↑`, where the terminal passes them on) selects the newest item.
        | None, KeyCode.Up, _ when key.Shift || key.Ctrl || key.Alt ->
            moveSelection true { model with ExitArmed = None }, []
        | None, KeyCode.Click(column, row), _ -> click column row model, []
        | _ ->

            match common key model with
            | Some result -> result
            | None ->
                // Any key but the discard key again takes an armed discard back.
                let model =
                    { model with
                        ExitArmed = None
                        Discarding =
                            if key.Code = KeyCode.Char "x" then
                                model.Discarding
                            else
                                None
                    }

                match cards model with
                | card :: _ when typed card ->
                    match key.Code, key.Ctrl, key.Alt, key.Shift with
                    // A decision that takes text is discarded with Ctrl+X (the editor has the other keys).
                    | KeyCode.Char "x", true, false, false when
                        (match card with
                         | Card.Ledger _ -> true
                         | _ -> false)
                        ->
                        answer card CardAnswer.Discard model
                    // Alt+A adopts its drafted why, or no longer.
                    | KeyCode.Char "a", false, true, false when
                        (match card with
                         | Card.Ledger(request, _) -> (draftOf model request).IsSome
                         | _ -> false)
                        ->
                        answer card CardAnswer.Adopt model
                    | KeyCode.Enter, false, false, false ->
                        let text = model.Editor.Text.Trim()

                        if text = "" then
                            model, []
                        else
                            let model, cmds = answer card (CardAnswer.Text text) model
                            { model with Editor = Editor.empty }, cmds
                    | _ -> edit key model
                | card :: _ ->
                    let options = choices model card
                    let count = options.Length

                    let previous () =
                        { model with
                            Selected = (model.Selected + count - 1) % max 1 count
                        },
                        []

                    match key.Code, key.Ctrl, key.Alt with
                    // On a permission with suggestions, `Tab` picks the pattern a persistent answer grants.
                    | KeyCode.Tab, false, false when
                        (match card with
                         | Card.Grant request -> broadens request
                         | _ -> false)
                        ->
                        match card with
                        | Card.Grant request -> cycleBroader key.Shift request model, []
                        | _ -> model, []
                    | KeyCode.Tab, false, false when key.Shift -> previous ()
                    | KeyCode.Left, false, false
                    | KeyCode.Up, false, false -> previous ()
                    | KeyCode.Right, false, false
                    | KeyCode.Down, false, false
                    | KeyCode.Tab, false, false ->
                        { model with
                            Selected = (model.Selected + 1) % max 1 count
                        },
                        []
                    | KeyCode.Enter, false, false when count > 0 ->
                        let _, _, choice = options[min model.Selected (count - 1)]
                        answer card choice model
                    | KeyCode.Char c, false, false ->
                        match options |> List.tryFind (fun (k, _, _) -> k = c.ToLowerInvariant()) with
                        | Some(_, _, choice) -> answer card choice model
                        | None -> model, []
                    | _ -> model, []
                | [] ->
                    match key.Code, key.Ctrl, key.Alt, key.Shift with
                    | KeyCode.Enter, false, false, false ->
                        match slash model with
                        | Some result -> result
                        | None -> send PromptMode.Steer model
                    | KeyCode.Tab, false, false, true -> switchApprovals model
                    | KeyCode.Tab, false, false, false when not (mentioning model).IsEmpty ->
                        // After `@`, Tab completes the agent's name.
                        completeMention model, []
                    | KeyCode.Tab, false, false, false ->
                        // On a `/` prompt, Tab completes the command's name.
                        match slashes model with
                        | command :: _ ->
                            { model with
                                Editor = Editor.ofText ("/" + command.Name + " ")
                            },
                            []
                        | [] -> send PromptMode.Queue model
                    | _ -> edit key model

    let private onKey (key: Key) (model: Model) : Model * Cmd list =
        match model.Undo, model.Session with
        // An undo's preview asks to confirm it: `y` undoes, any other key cancels.
        | Some undo, Some session when model.Palette.IsNone ->
            match key.Code, key.Ctrl, key.Alt with
            | KeyCode.Char "y", false, false ->
                notice $"undoing turn {undo.Turn}…" { model with Undo = None },
                [ Cmd.Undo(session.Id, undo.Turn, undo.Tree) ]
            | _ -> notice "undo cancelled" { model with Undo = None }, []
        | _ ->
            let selection =
                match model.Palette, model.Selection with
                | None, Some _ -> selecting key model
                | _ -> None

            match selection with
            | Some result -> result
            | None when model.Selection.IsSome ->
                // Any other key ends the selection, then does what it does.
                keyed
                    key
                    { model with
                        Selection = None
                        Reveal = None
                    }
            | None -> keyed key model

    // ---- update ---------------------------------------------------------------------------------

    let private grant (notice: GrantNotice) (model: Model) : Model =
        if notice.Seq <= model.GrantsSeq then
            model
        else
            let without (id: RequestId) =
                model.Grants |> List.filter (fun r -> r.Id <> id)

            let grants, settled =
                match notice.Event with
                | GrantEvent.Requested request -> model.Grants @ [ request ], None
                | GrantEvent.Granted granted ->
                    match granted.Origin with
                    | GrantOrigin.Answer id -> without id, Some id
                    | GrantOrigin.Direct _ -> model.Grants, None
                | GrantEvent.Denied denial -> without denial.Request, Some denial.Request
                | GrantEvent.Closed closure -> without closure.Request, Some closure.Request
                | _ -> model.Grants, None

            { model with
                Grants = grants
                GrantsSeq = notice.Seq
                Broader =
                    match settled with
                    | Some id -> model.Broader.Remove id
                    | None -> model.Broader
                Answering =
                    match settled with
                    | Some id -> model.Answering.Remove("grant/" + id.Value)
                    | None -> model.Answering
            }

    let update (msg: Msg) (model: Model) : Model * Cmd list =
        match msg with
        | Msg.Key key -> onKey key model
        | Msg.Resized(width, height) ->
            { model with
                Width = max 1 width
                Height = max 1 height
            },
            []
        | Msg.Tick now ->
            let model = { model with Now = max model.Now now }

            let model =
                match model.Notice with
                | Some n when n.Until <= model.Now -> { model with Notice = None }
                | _ -> model

            let model =
                match model.ExitArmed with
                | Some at when model.Now - at > 3L * second -> { model with ExitArmed = None }
                | _ -> model

            // The host's runs, asked for again now and then: runs other clients start show up (T215c).
            let every =
                if model.Timeline.State.Running.IsSome then
                    runsEveryInTurn
                else
                    runsEvery

            let model, runs =
                if model.Session.IsSome && model.Now - model.RunsListedAt > every then
                    { model with RunsListedAt = model.Now }, [ Cmd.ListRuns ]
                else
                    model, []

            // The decisions, while the decisions panel is open (P4 a): pulls and other clients show up.
            if
                model.DecisionsPanel.IsSome
                && model.Now - model.DecisionsListedAt > decisionsEvery
            then
                let model, decisions = listDecisions model
                model, runs @ decisions
            else
                model, runs
        | Msg.Starting what ->
            { model with
                Phase = Phase.Starting what
            },
            []
        | Msg.Started info ->
            // The runs are asked for now, so the next time is a while away (`runsEvery`).
            { model with
                Session = Some info
                Phase = Phase.Ready
                RunsListedAt = model.Now
            },
            [ Cmd.ListAgents info.Id; Cmd.ListWorkflows; Cmd.ListRuns ]
        | Msg.Agents agents -> { model with Agents = agents }, []
        | Msg.Workflows workflows -> { model with Workflows = workflows }, []
        | Msg.WorkflowStarted(run, name)
        | Msg.RunStarted(run, name) ->
            // Its run opens in the runs panel (T305c): its steps show there, not as notices.
            let panel = model.RunsPanel |> Option.defaultValue RunsPanel.empty
            let model, closing = closeDecisions model

            { model with
                Runs =
                    if model.Runs.ContainsKey run then
                        model.Runs
                    else
                        model.Runs.Add(run, FollowedRun.create name)
                GrantsPanel = None
                RunsPanel =
                    Some
                        { panel with
                            Open = Some run
                            Selected = 0
                        }
            },
            closing @ [ Cmd.ListRuns ]
        | Msg.Run(run, item) ->
            match model.Runs.TryFind run with
            | None -> model, []
            | Some followed ->
                { model with
                    Runs = model.Runs.Add(run, FollowedRun.fold item followed)
                },
                []
        | Msg.RunList runs ->
            let model =
                { model with
                    HostRuns = runs
                    RunsListedAt = model.Now
                    RunsPanel =
                        model.RunsPanel
                        |> Option.map (fun panel ->
                            { panel with
                                Entries = runs |> List.rev
                                Loading = false
                            })
                }

            // The active runs of this workspace, and those this session started (T304j), are followed
            // (quietly): the sidebar shows them live.
            let follow =
                workspaceRuns model @ sessionRuns model
                |> List.distinctBy _.Run
                |> List.filter (fun r -> r.EndedAt.IsNone && not (model.Runs.ContainsKey r.Run))

            { model with
                Runs =
                    follow
                    |> List.fold (fun runs r -> Map.add r.Run (FollowedRun.create r.Title) runs) model.Runs
            },
            follow |> List.map (fun r -> Cmd.FollowRun r.Run)
        | Msg.StartFailed reason ->
            { model with
                Phase = Phase.Stopped reason
            },
            []
        | Msg.Env env ->
            // Its sandbox decides whether auto approvals can hold.
            { model with Env = Some env },
            (match model.Session with
             | Some session -> [ Cmd.Approvals session.Id ]
             | None -> [])
        | Msg.Session item ->
            let timeline = Timeline.session item model.Timeline

            // A turn that ends shows what its agent changed (T205b): ask for it.
            let changes =
                match item, model.Session with
                | Feed.Next recorded, Some session when recorded.Seq > model.Timeline.Seq ->
                    match recorded.Event with
                    | Event.TurnEnded(turn, _, _) -> [ Cmd.Changes(session.Id, turn) ]
                    | _ -> []
                | _ -> []

            let streaming =
                match model.Streaming, timeline.State.Running with
                | Some writing, Some running when running.Turn = writing.Turn -> model.Streaming
                | _ -> None

            let open' = timeline.State.Requests |> List.map _.Request.Id |> Set.ofList

            let model =
                { model with
                    Timeline = timeline
                    Streaming = streaming
                    Answering =
                        model.Answering
                        |> Set.filter (fun id -> id.StartsWith "grant/" || open'.Contains id)
                }

            // A decision card that shows asks once for its decision's latest drafted why.
            let unasked =
                cards model
                |> List.choose (fun card ->
                    match card with
                    | Card.Ledger(request, ask) when not (model.Drafts.ContainsKey(draftKey request)) ->
                        Some(draftKey request, ask.Decision)
                    | _ -> None)

            { model with
                Drafts =
                    unasked
                    |> List.fold (fun drafts (key, _) -> Map.add key None drafts) model.Drafts
            },
            changes @ (unasked |> List.map Cmd.GetDraft)
        | Msg.Context recorded ->
            let streaming =
                match recorded.Event with
                // What streamed was the reply, or the summary a compaction recorded.
                | ContextEvent.Replied _
                | ContextEvent.Collapsed _ -> None
                | _ -> model.Streaming

            { model with
                Timeline = Timeline.context recorded model.Timeline
                Streaming = streaming
            },
            []
        | Msg.Streaming(turn, fresh, text, tool) ->
            let writing =
                match model.Streaming with
                | Some writing when writing.Turn = turn && not fresh ->
                    { writing with
                        Text = writing.Text + text
                        Tool = tool |> Option.orElse writing.Tool
                    }
                | _ ->
                    {
                        Turn = turn
                        Text = text
                        Tool = tool
                    }

            { model with Streaming = Some writing }, []
        | Msg.GrantsPending pending ->
            let open' = pending.Requests |> List.map _.Id |> Set.ofList

            { model with
                Grants = pending.Requests
                GrantsSeq = pending.Seq
                Broader = model.Broader |> Map.filter (fun id _ -> open'.Contains id)
            },
            []
        | Msg.Grant n ->
            // A grant of auto or yolo approvals made, revoked or expired (here, by `lem grants` or
            // another client): ask how the session's commands are decided now.
            let refresh =
                match n.Event, model.Session with
                | GrantEvent.Granted granted, Some session when
                    (granted.Action.Value = "approvals.auto"
                     || granted.Action.Value = "approvals.yolo")
                    && n.Seq > model.GrantsSeq
                    ->
                    [ Cmd.Approvals session.Id ]
                | (GrantEvent.Revoked _ | GrantEvent.Expired _), Some session when n.Seq > model.GrantsSeq ->
                    [ Cmd.Approvals session.Id ]
                | _ -> []

            let model = grant n model

            let model =
                { model with
                    GrantsPanel = model.GrantsPanel |> Option.map (GrantsPanel.fold n.Seq n.Event)
                }

            // The grant whose revoke's reason is being written stopped being in force: the editor closes.
            match model.GrantsPanel, panelGrant model with
            | Some({ Revoking = Some _ } as panel), Some entry when entry.Status <> GrantStatus.Active ->
                { model with
                    GrantsPanel =
                        Some
                            { panel with
                                Revoking = None
                                Line = Some($"{entry.Grant.Id.Value} is no longer in force", true)
                            }
                },
                refresh
            | _ -> model, refresh
        | Msg.GrantListFailed(all, reason) ->
            match model.GrantsPanel with
            // Not loading any more: events fold from here on, and `a` lists again.
            | Some panel when panel.All = all ->
                { model with
                    GrantsPanel =
                        Some
                            { panel with
                                Loading = false
                                Seq = max panel.Seq model.GrantsSeq
                                Line = Some($"grants/list: {reason}", true)
                            }
                },
                []
            | _ -> model, []
        | Msg.GrantList(all, listed) ->
            match model.GrantsPanel with
            // Events folded here since the list was made are not in it: it is asked for again.
            | Some panel when panel.All = all && listed.Seq < model.GrantsSeq -> model, [ Cmd.ListGrants all ]
            | Some panel when panel.All = all ->
                { model with
                    GrantsPanel =
                        Some
                            { panel with
                                Loading = false
                                Seq = listed.Seq
                                Entries = listed.Grants
                            }
                },
                []
            // An answer to a list the panel no longer shows (`a` pressed meanwhile, or closed).
            | _ -> model, []
        | Msg.GrantRevoked(grant, result) ->
            match model.GrantsPanel, result with
            | Some panel, Ok() ->
                { model with
                    GrantsPanel =
                        Some
                            { panel with
                                Line = Some($"revoked {grant.Value}", false)
                            }
                },
                []
            | Some panel, Error reason ->
                { model with
                    GrantsPanel = Some { panel with Line = Some(reason, true) }
                },
                []
            | None, Ok() -> model, []
            | None, Error reason -> error $"{grant.Value} not revoked: {reason}" model, []
        | Msg.Approvals(info, switched) ->
            let model = { model with Approvals = Some info }

            match switched, info.Mode, info.Sandbox with
            // What auto approvals mean without a sandbox, in one line.
            | true, "auto", None ->
                notice "approvals: auto · unsandboxed: commands run unasked with your rights" model, []
            | true, "auto", Some driver ->
                notice $"approvals: auto · commands run unasked, confined by {driver}" model, []
            // Yolo: everything runs unasked; say what that means.
            | true, "yolo", None ->
                notice "approvals: yolo · unsandboxed: everything runs unasked with your rights" model, []
            | true, "yolo", Some driver ->
                notice $"approvals: yolo · everything runs unasked, confined by {driver}" model, []
            | true, mode, _ -> notice $"approvals: {mode}" model, []
            | false, _, _ -> model, []
        | Msg.Changes changes ->
            { model with
                Changes = model.Changes.Add(changes.Turn, changes)
            },
            []
        | Msg.UndoPreview undo when undo.Revert.IsEmpty ->
            notice $"turn {undo.Turn}: nothing to undo" { model with Undo = None }, []
        | Msg.UndoPreview undo -> { model with Undo = Some undo }, []
        | Msg.Undone(turn, files) ->
            let noun = if files = 1 then "file" else "files"

            notice $"Undone: {files} {noun}" { model with Undo = None },
            (match model.Session with
             | Some session -> [ Cmd.Changes(session.Id, turn) ]
             | None -> [])
        | Msg.UndoFailed(_, "moved", _) ->
            error "the workspace changed since the preview: press u again" { model with Undo = None }, []
        | Msg.UndoFailed(turn, "nothing", _) ->
            notice $"turn {turn}: nothing left to undo" { model with Undo = None }, []
        | Msg.UndoFailed(turn, code, reason) ->
            error $"undo of turn {turn}: {code}: {reason}" { model with Undo = None }, []
        | Msg.Sent(_, Ok()) -> model, []
        // A decision card's settle or discard was taken: counts known from a listing are listed again.
        | Msg.CardDecided _ when model.Decisions.IsSome -> listDecisions model
        | Msg.CardDecided _ -> model, []
        | Msg.Sent(what, Error reason) -> error $"{what}: {reason}" model, []
        | Msg.AnswerFailed(card, reason) ->
            error
                $"the answer was not taken: {reason}"
                { model with
                    Answering = model.Answering.Remove card
                },
            []
        | Msg.Sessions sessions ->
            match model.Palette with
            | Some palette when palette.Loading ->
                { model with
                    Palette =
                        Some
                            { palette with
                                Loading = false
                                Items = sessions |> List.rev |> List.map PaletteItem.Session
                            }
                },
                []
            | _ -> model, []
        | Msg.Drafted(card, draft) ->
            { model with
                Drafts = model.Drafts.Add(card, draft)
            },
            []
        | Msg.Decisions decisions ->
            let model =
                { model with
                    Decisions = Some decisions
                    DecisionsListedAt = model.Now
                }

            let shown = shownDecisions model

            { model with
                DecisionsPanel =
                    model.DecisionsPanel
                    |> Option.map (fun panel ->
                        { panel with
                            Loading = false
                            Selected = min panel.Selected (max 0 (shown.Length - 1))
                        })
            },
            []
        | Msg.LedgerWorkspace workspace ->
            { model with
                LedgerWorkspace = Some workspace
            },
            []
        | Msg.DecisionView(decision, view) ->
            match model.DecisionsPanel with
            | Some({ Detail = Some detail } as panel) when detail.Decision = decision ->
                { model with
                    DecisionsPanel =
                        Some
                            { panel with
                                Detail =
                                    Some
                                        { detail with
                                            View = Some view
                                            // The subscription's status, once one arrived, is newer than an answer.
                                            Git = if detail.GitFed then detail.Git else view.Git
                                        }
                            }
                },
                []
            | _ -> model, []
        | Msg.DecisionEvent notice ->
            // Each event once, in order: a replay sent again (a subscription started anew) changes nothing.
            match model.DecisionsPanel with
            | Some({ Detail = Some detail } as panel) when
                detail.Decision = notice.Event.Decision && notice.Seq = detail.Folded.Seq + 1L
                ->
                { model with
                    DecisionsPanel =
                        Some
                            { panel with
                                Detail =
                                    Some
                                        { detail with
                                            Folded = Lem.Ledger.Decision.evolve detail.Folded notice.Event
                                            Events = detail.Events @ [ notice.Event ]
                                        }
                            }
                },
                []
            | _ -> model, []
        | Msg.DecisionsGit statuses ->
            match model.DecisionsPanel with
            | Some({ Detail = Some detail } as panel) when statuses.ContainsKey detail.Decision ->
                { model with
                    DecisionsPanel =
                        Some
                            { panel with
                                Detail =
                                    Some
                                        { detail with
                                            Git = Some statuses[detail.Decision]
                                            GitFed = true
                                        }
                            }
                },
                []
            | _ -> model, []
        | Msg.Decided(command, result) ->
            match model.DecisionsPanel with
            // The panel closed meanwhile: the counts it left are listed again.
            | None when result.IsOk && model.Decisions.IsSome -> listDecisions model
            | None -> model, []
            | Some panel ->
                match result with
                | Error reason ->
                    { model with
                        DecisionsPanel = Some { panel with Line = Some(reason, true) }
                    },
                    []
                | Ok() ->
                    // Taken: the decision and the list are asked for again (its events also arrive live).
                    let detail, get =
                        match panel.Detail with
                        | Some detail when detail.Decision = command.Decision ->
                            let detail =
                                match command with
                                | DecisionCommand.Settle _ ->
                                    { detail with
                                        Marked = Set.empty
                                        Note = None
                                        Adopt = false
                                    }
                                | _ -> detail

                            Some detail, [ Cmd.GetDecision command.Decision ]
                        | other -> other, []

                    let model, listing =
                        listDecisions
                            { model with
                                DecisionsPanel =
                                    Some
                                        { panel with
                                            Detail = detail
                                            Line = Some(command.Done, false)
                                        }
                            }

                    model, get @ listing
        | Msg.Disconnected reason ->
            error
                $"disconnected: {reason}"
                { model with
                    Phase = Phase.Stopped reason
                },
            []
