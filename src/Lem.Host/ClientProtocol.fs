namespace Lem.Host

open Lem.Contracts
open Lem.Rpc
open Lem.Sdk
open Lem.Identity
open Lem.Sessions
open Lem.Sessions.Host
open Lem.Store

/// A session as clients list it: the index's entry.
type SessionRef =
    {
        Session: string
    }

    override this.ToString() = this.Session

/// `session/create`: a session in the host's workspace. With an id the client chose, creating again is
/// harmless (the same session).
type CreateSession =
    {
        Session: string option
        Title: string option
    }

    override this.ToString() =
        "create " + (this.Session |> Option.defaultValue "<new>")

/// A session's state and the sequence number of its last event.
type SessionView =
    {
        Seq: int64
        State: SessionState
    }

    override this.ToString() = $"#{this.Seq} {this.State}"

/// `session/prompt`: a prompt, steered into the running turn or queued.
type PromptSession =
    {
        Session: string
        /// The client's idempotency key: sending again with the same key changes nothing.
        Key: string
        Text: string
        Mode: PromptMode
    }

    override this.ToString() = $"{this.Mode} into {this.Session}"

/// A command that needs only the session and a key (`interrupt`, `close`, `reopen`).
type KeyedSession =
    {
        Session: string
        Key: string
    }

    override this.ToString() = $"{this.Session} ({this.Key})"

/// `session/answer`: an answer to an open request the client can answer.
type AnswerSession =
    {
        Session: string
        Key: string
        Request: string
        Answer: Json
    }

    override this.ToString() =
        $"answer {this.Request} in {this.Session}"

/// `session/fork`: a new session continuing this one's history up to a sequence number (the head by
/// default).
type ForkSession =
    {
        Session: string
        Key: string
        Child: string option
        UpTo: int64 option
    }

    override this.ToString() = $"fork {this.Session}"

/// `session/overrides`: slots to set and slots whose override to remove (the session layer).
type OverrideSession =
    {
        Session: string
        Key: string
        Set: (string * Json) list
        Unset: string list
    }

    override this.ToString() =
        $"overrides of {this.Session} ({this.Set.Length} set, {this.Unset.Length} unset)"

/// `session/subscribe`: the events after a sequence number, then live, as `session/event`
/// notifications, until the request is cancelled.
type SubscribeSession =
    {
        Session: string
        After: int64
    }

    override this.ToString() = $"{this.Session} after #{this.After}"

/// What an accepted command appended to the session's log.
type Committed =
    {
        /// The head before the command.
        After: int64
        Count: int
    }

    override this.ToString() = $"+{this.Count} after #{this.After}"

/// `session/event`: one item of a subscription.
type SessionNotice =
    {
        Session: string
        Item: Feed<SessionState, Event>
    }

    override this.ToString() = $"{this.Session}: {this.Item}"

/// `session/contextEvent`: one event a session's turns recorded in its context log (spec §5: frames,
/// the model's replies, receipts of actions, pins), with its envelope (its cause places it after a
/// session event).
type ContextNotice =
    {
        Session: string
        Item: Lem.Machines.Host.Recorded<Lem.Prompt.ContextEvent>
    }

    override this.ToString() =
        $"{this.Session}: context #{this.Item.Seq}"

/// An environment as clients see it.
type EnvSummary =
    {
        Id: string
        Name: string
        Provider: string
        Phase: string
        Transport: string option
        Workspace: string option
        Reason: string option
        /// What a person must be told while it exists (no sandbox, …).
        Warnings: string list
        /// The sandbox driver that confines its processes (`bubblewrap`, `seatbelt`, `none`), once it
        /// is ready.
        Sandbox: string option
        /// The branch its workspace has checked out (`env/get`, once it is ready and a git
        /// checkout).
        Branch: string option
        /// The names of the variables its commands got (T138), never their values.
        Variables: string list
    }

    override this.ToString() =
        $"{this.Id} ({this.Provider}, {this.Phase})"

/// `session/setApprovals`: a person switches a session to asking, auto approvals or yolo approvals.
type SetApprovals =
    {
        Session: string
        Mode: ApprovalSwitch
    }

    override this.ToString() =
        $"approvals {this.Mode} for {this.Session}"

/// An id, e.g. of an environment or a session token.
type IdRef =
    {
        Id: string
    }

    override this.ToString() = this.Id

/// Why the host refused a client's request: the expected failures of every method of the client
/// protocol besides `grants/*` (which has its own).
/// An agent a session may invoke, as clients list it (`@` completion in a prompt).
type AgentEntry =
    {
        Name: string
        Description: string
        Input: string
        Output: string
    }

    override this.ToString() =
        $"{this.Name}({this.Input}) -> {this.Output}"

/// `run/get` params.
type RunRef =
    {
        Run: string
    }

    override this.ToString() = this.Run

/// A run's state and the sequence number of its last event.
type RunView =
    {
        Seq: int64
        State: Lem.Runs.RunState
    }

    override this.ToString() = $"{this.State} at {this.Seq}"

/// `goal/start` params: the client's key (starting again with it starts nothing new) and the goal.
type StartGoal =
    {
        Key: string
        Goal: Lem.Goals.GoalSpec
        /// The session that starts it (a TUI's), if one does.
        Session: string option
    }

    override this.ToString() = $"{this.Goal} [{this.Key}]"

/// `workflow/start` params: the client's key (starting again with it starts nothing new), the
/// workflow's IR and its inputs.
type StartWorkflow =
    {
        Key: string
        Workflow: Json
        Inputs: Json
        /// The session that starts it (a TUI's), if one does.
        Session: string option
    }

    override this.ToString() = $"workflow [{this.Key}]"

/// An input of a workflow of the catalog.
type WorkflowInputInfo =
    {
        Name: string
        /// `string`, `number`, `integer`, `boolean`, `object`, `array` or `any`.
        Type: string
        Description: string option
        /// Its value when none is given; an input without one is required.
        Default: Json option
    }

/// A workflow of the catalog (T305a).
type WorkflowEntry =
    {
        Name: string
        Description: string option
        Inputs: WorkflowInputInfo list
        /// Offered as a command of its own (`/<name>`).
        Command: bool
        /// `host`, `project`, or `extension <id>` (a template, T406).
        Origin: string
        Path: string
    }

/// A workflow file that did not read.
type WorkflowIssue = { Path: string; Message: string }

/// `workflow/list`: the catalog.
type WorkflowCatalogView =
    {
        Workflows: WorkflowEntry list
        Issues: WorkflowIssue list
    }

/// `workflow/validate` params and result.
type ValidateWorkflow = { Workflow: Json; Inputs: Json option }

/// What `workflow/validate` found: nothing when the workflow (and its inputs) hold.
type WorkflowProblems = { Problems: string list }

/// `run/pause`, `run/resume`, `run/cancel` params: the client's key, and a reason for people.
type ControlRun =
    {
        Run: string
        Key: string
        Reason: string option
    }

    override this.ToString() = $"{this.Run} [{this.Key}]"

/// `run/answer` params (T306a): a person's answer at a run's approval gate (a workflow's `wait`).
type AnswerGate =
    {
        Run: string
        /// The gate's node (its step id, e.g. `approve` or `each/0/approve`); `None`: the run's only open gate.
        Gate: string option
        Approve: bool
        Reason: string option
    }

    override this.ToString() =
        let gate = this.Gate |> Option.defaultValue "its gate"
        $"{this.Run} {gate}: {this.Approve}"

/// `run/extendBudget` params: the amounts to add to the run's limits.
type ExtendRun =
    {
        Run: string
        Key: string
        Increase: Lem.Runs.Budget
        Reason: string option
    }

    override this.ToString() =
        $"{this.Run} +{this.Increase} [{this.Key}]"

/// `run/relaunch` params (T215b): the client's key (relaunching the run again with it starts nothing new), and a
/// budget for the new run (the run's limits as they stand, if none).
type RelaunchRun =
    {
        Run: string
        Key: string
        Budget: Lem.Runs.Budget option
    }

    override this.ToString() = $"relaunch {this.Run} [{this.Key}]"

/// `session/changes` and `session/undo` params (T205b): a session's turn (every turn's when absent); for
/// `session/undo`, the tree its preview showed (`expect`) to undo, none to preview.
type SessionChanges =
    {
        Session: string
        Turn: int option
        Expect: string option
    }

    override this.ToString() =
        let turn = this.Turn |> Option.map string |> Option.defaultValue "every turn"

        $"changes of {this.Session} ({turn})"

/// What the agent changed in a session's turn (or every turn): the files, the lines its patch adds and
/// removes, and the patch (cut at `ClientProtocol.MaxPatchChars`).
type TurnChanges =
    {
        Turn: int option
        Files: Lem.Envd.FileChange list
        Added: int
        Removed: int
        Patch: string
        Truncated: bool
    }

    override this.ToString() =
        $"{this.Files.Length} files +{this.Added} -{this.Removed}"

/// What `session/undo` previewed (`Applied` false) or did: the workspace's tree it applies to, the
/// files it puts back, the files it leaves (changed again since) and its patch.
type UndoResult =
    {
        Turn: int option
        Tree: string
        Revert: Lem.Envd.FileChange list
        Kept: Lem.Envd.FileChange list
        Patch: string
        Truncated: bool
        Applied: bool
    }

    override this.ToString() =
        let what = if this.Applied then "undid" else "would undo"
        $"{what} {this.Revert.Length} files, kept {this.Kept.Length}"

/// `run/fork` params (T215b): the step to fork at; the steps done before it are kept as recorded, it and
/// what follows run again.
type ForkRun =
    {
        Run: string
        Key: string
        Step: string
    }

    override this.ToString() =
        $"fork {this.Run} at {this.Step} [{this.Key}]"

/// What `run/extendBudget` did: the grant that allowed the raise, and what the run appended.
type BudgetRaised =
    {
        Grant: string
        After: int64
        Count: int
    }

    override this.ToString() = $"raised by grant {this.Grant}"

/// `run/subscribe` params.
type SubscribeRun =
    {
        Run: string
        After: int64
    }

    override this.ToString() = $"{this.Run} after {this.After}"

/// One item of a `run/subscribe` subscription.
type RunNotice =
    {
        Run: string
        Item: Lem.Store.Feed<Lem.Runs.RunState, Lem.Runs.Event>
    }

    override this.ToString() = $"{this.Run}: {this.Item}"

[<RequireQualifiedAccess>]
type ClientError =
    /// Not signed in, a revoked token, or not the role the method needs.
    | Forbidden of IdentityFailure
    | UnknownSession of session: string
    | UnknownEnvironment of id: string
    | UnknownRun of run: string
    /// The session refused the command (`Rejection.Code`: `session.busy`, `session.closed`, …).
    | Rejected of code: string * message: string
    /// The request is open but this client did not offer a capability that answers it.
    | CannotAnswer of request: string
    /// The params are well-formed but cannot be done (overrides that do not resolve, …).
    | Invalid of reasons: string list
    /// The host cannot do it now (it is stopping, an environment failed, …).
    | Unavailable of reason: string

    override this.ToString() =
        match this with
        | Forbidden failure -> "forbidden: " + string failure
        | UnknownSession session -> "no session " + session
        | UnknownEnvironment id -> "no environment " + id
        | UnknownRun run -> "no run " + run
        | Rejected(code, message) -> code + ": " + message
        | CannotAnswer request -> $"this client cannot answer {request}"
        | Invalid reasons -> "invalid: " + String.concat "; " reasons
        | Unavailable reason -> "unavailable: " + reason

/// Why an extension's method failed, as `ext/<id>/<name>` reports it.
[<RequireQualifiedAccess>]
type ExtCallError =
    | Forbidden of IdentityFailure
    | Failed of MethodFailure

    override this.ToString() =
        match this with
        | Forbidden failure -> "forbidden: " + string failure
        | Failed failure -> string failure

/// The client protocol (spec §17): JSON-RPC 2.0 over WebSocket, or in process in embedded mode. Every
/// method is a value with codecs, for the host's handlers (`ClientServer`) and clients alike. Method
/// groups: `session/*`, `grants/*` (`GrantsProtocol`), `identity/*`, `env/*` and `ext/<id>/<name>`.
[<RequireQualifiedAccess>]
module ClientProtocol =
    /// The protocol's version, announced in `initialize` (`clientProtocol`).
    [<Literal>]
    let Version = "1"

    /// The `initialize` member with the request kinds' capabilities a client can answer (spec §5:
    /// requests are offered to capable clients): `{"answers": ["confirm", "agent.question", …]}`.
    [<Literal>]
    let AnswersMember = "answers"

    let private key = Codec.string |> Codec.nonEmpty |> Codec.maxLength 256
    let private sessionId = Codec.string |> Codec.nonEmpty |> Codec.maxLength 128

    let sessionRef: Codec<SessionRef> =
        Codec.record {
            let! session = Codec.field "session" (fun (p: SessionRef) -> p.Session) sessionId
            return { Session = session }
        }
        |> Codec.named "SessionRef"

    let createSession: Codec<CreateSession> =
        Codec.record {
            let! session =
                Codec.optionalField "session" (fun (p: CreateSession) -> p.Session) sessionId

            and! title =
                Codec.optionalField "title" (fun (p: CreateSession) -> p.Title) Codec.string

            return { Session = session; Title = title }
        }
        |> Codec.describe "A session in the host's workspace; with an id the client chose, creating again is harmless."
        |> Codec.named "CreateSession"

    let sessionEntry: Codec<SessionEntry> =
        Codec.record {
            let! session =
                Codec.field "session" (fun (e: SessionEntry) -> e.Session) Codec.string

            and! workspace =
                Codec.field "workspace" (fun (e: SessionEntry) -> e.Workspace) Codec.string

            and! environment =
                Codec.field "environment" (fun (e: SessionEntry) -> e.Environment) Codec.string

            and! title =
                Codec.optionalField "title" (fun (e: SessionEntry) -> e.Title) Codec.string

            return
                {
                    Session = session
                    Workspace = workspace
                    Environment = environment
                    Title = title
                }
        }
        |> Codec.describe "A session the host created, and where it works."
        |> Codec.named "SessionEntry"

    let sessionView: Codec<SessionView> =
        Codec.record {
            let! seq = Codec.field "seq" (fun (v: SessionView) -> v.Seq) Codec.int64

            and! state =
                Codec.field "state" (fun (v: SessionView) -> v.State) Lem.Sessions.Codecs.state

            return { Seq = seq; State = state }
        }
        |> Codec.named "SessionView"

    let promptSession: Codec<PromptSession> =
        Codec.record {
            let! session = Codec.field "session" (fun (p: PromptSession) -> p.Session) sessionId
            and! key = Codec.field "key" (fun (p: PromptSession) -> p.Key) key
            and! text = Codec.field "text" (fun (p: PromptSession) -> p.Text) Codec.string

            and! mode =
                Codec.field "mode" (fun (p: PromptSession) -> p.Mode) Lem.Sessions.Codecs.promptMode

            return
                {
                    Session = session
                    Key = key
                    Text = text
                    Mode = mode
                }
        }
        |> Codec.named "PromptSession"

    let keyedSession: Codec<KeyedSession> =
        Codec.record {
            let! session = Codec.field "session" (fun (p: KeyedSession) -> p.Session) sessionId
            and! key = Codec.field "key" (fun (p: KeyedSession) -> p.Key) key
            return { Session = session; Key = key }
        }
        |> Codec.named "KeyedSession"

    let answerSession: Codec<AnswerSession> =
        Codec.record {
            let! session = Codec.field "session" (fun (p: AnswerSession) -> p.Session) sessionId
            and! key = Codec.field "key" (fun (p: AnswerSession) -> p.Key) key

            and! request =
                Codec.field "request" (fun (p: AnswerSession) -> p.Request) Codec.string

            and! answer = Codec.field "answer" (fun (p: AnswerSession) -> p.Answer) Codec.json

            return
                {
                    Session = session
                    Key = key
                    Request = request
                    Answer = answer
                }
        }
        |> Codec.named "AnswerSession"

    let forkSession: Codec<ForkSession> =
        Codec.record {
            let! session = Codec.field "session" (fun (p: ForkSession) -> p.Session) sessionId
            and! key = Codec.field "key" (fun (p: ForkSession) -> p.Key) key
            and! child = Codec.optionalField "child" (fun (p: ForkSession) -> p.Child) sessionId
            and! upTo = Codec.optionalField "upTo" (fun (p: ForkSession) -> p.UpTo) Codec.int64

            return
                {
                    Session = session
                    Key = key
                    Child = child
                    UpTo = upTo
                }
        }
        |> Codec.named "ForkSession"

    let overrideSession: Codec<OverrideSession> =
        Codec.record {
            let! session =
                Codec.field "session" (fun (p: OverrideSession) -> p.Session) sessionId

            and! key = Codec.field "key" (fun (p: OverrideSession) -> p.Key) key

            and! set =
                Codec.defaultField "set" (fun (p: OverrideSession) -> p.Set) [] (Codec.keyValues Codec.json)

            and! unset =
                Codec.defaultField "unset" (fun (p: OverrideSession) -> p.Unset) [] (Codec.list Codec.string)

            return
                {
                    Session = session
                    Key = key
                    Set = set
                    Unset = unset
                }
        }
        |> Codec.describe "Variant overrides of a session: slots to set, and slots whose override to remove."
        |> Codec.named "OverrideSession"

    let subscribeSession: Codec<SubscribeSession> =
        Codec.record {
            let! session =
                Codec.field "session" (fun (p: SubscribeSession) -> p.Session) sessionId

            and! after =
                Codec.defaultField "after" (fun (p: SubscribeSession) -> p.After) 0L (Codec.int64 |> Codec.atLeast 0L)

            return { Session = session; After = after }
        }
        |> Codec.named "SubscribeSession"

    let committed: Codec<Committed> =
        Codec.record {
            let! after = Codec.field "after" (fun (a: Committed) -> a.After) Codec.int64
            and! count = Codec.field "count" (fun (a: Committed) -> a.Count) Codec.int
            return { After = after; Count = count }
        }
        |> Codec.describe "What an accepted command appended: the head before it and how many events."
        |> Codec.named "Committed"

    let sessionEvent: Codec<SessionNotice> =
        Codec.record {
            let! session =
                Codec.field "session" (fun (e: SessionNotice) -> e.Session) Codec.string

            and! item = Codec.field "item" (fun (e: SessionNotice) -> e.Item) SessionLog.feed
            return { Session = session; Item = item }
        }
        |> Codec.named "SessionNotice"

    let contextEvent: Codec<ContextNotice> =
        let recorded =
            Lem.Store.Codecs.recorded Lem.Prompt.ContextCodecs.event
            |> Codec.describe "A context event with its position, time, sender, key and cause."
            |> Codec.named "RecordedContextEvent"

        Codec.record {
            let! session =
                Codec.field "session" (fun (e: ContextNotice) -> e.Session) Codec.string

            and! item = Codec.field "item" (fun (e: ContextNotice) -> e.Item) recorded
            return { Session = session; Item = item }
        }
        |> Codec.named "ContextNotice"

    let streaming: Codec<StreamingNotice> =
        Codec.record {
            let! session =
                Codec.field "session" (fun (n: StreamingNotice) -> n.Session) Codec.string

            and! turn = Codec.field "turn" (fun (n: StreamingNotice) -> n.Turn) Codec.int

            and! fresh =
                Codec.defaultField "fresh" (fun (n: StreamingNotice) -> n.Fresh) false Codec.bool

            and! text =
                Codec.defaultField "text" (fun (n: StreamingNotice) -> n.Text) "" Codec.string

            and! tool =
                Codec.optionalField "tool" (fun (n: StreamingNotice) -> n.Tool) Codec.string

            return
                {
                    Session = session
                    Turn = turn
                    Fresh = fresh
                    Text = text
                    Tool = tool
                }
        }
        |> Codec.describe
            "What the model is writing in a running turn, as it writes it: text the reply adds, or a tool call it started. Not recorded: the complete reply arrives as a context event."
        |> Codec.named "StreamingNotice"

    let envSummary: Codec<EnvSummary> =
        Codec.record {
            let! id = Codec.field "id" (fun (e: EnvSummary) -> e.Id) Codec.string
            and! name = Codec.field "name" (fun (e: EnvSummary) -> e.Name) Codec.string

            and! provider =
                Codec.field "provider" (fun (e: EnvSummary) -> e.Provider) Codec.string

            and! phase = Codec.field "phase" (fun (e: EnvSummary) -> e.Phase) Codec.string

            and! transport =
                Codec.optionalField "transport" (fun (e: EnvSummary) -> e.Transport) Codec.string

            and! workspace =
                Codec.optionalField "workspace" (fun (e: EnvSummary) -> e.Workspace) Codec.string

            and! reason =
                Codec.optionalField "reason" (fun (e: EnvSummary) -> e.Reason) Codec.string

            and! warnings =
                Codec.field "warnings" (fun (e: EnvSummary) -> e.Warnings) (Codec.list Codec.string)

            and! sandbox =
                Codec.optionalField "sandbox" (fun (e: EnvSummary) -> e.Sandbox) Codec.string

            and! branch =
                Codec.optionalField "branch" (fun (e: EnvSummary) -> e.Branch) Codec.string

            and! variables =
                Codec.defaultField "variables" (fun (e: EnvSummary) -> e.Variables) [] (Codec.list Codec.string)

            return
                {
                    Id = id
                    Name = name
                    Provider = provider
                    Phase = phase
                    Transport = transport
                    Workspace = workspace
                    Reason = reason
                    Warnings = warnings
                    Sandbox = sandbox
                    Branch = branch
                    Variables = variables
                }
        }
        |> Codec.describe "An environment: where sessions' hands are."
        |> Codec.named "EnvSummary"

    let approvalSwitch: Codec<ApprovalSwitch> =
        Codec.enum
            [
                ApprovalSwitch.Ask, "ask"
                ApprovalSwitch.Auto, "auto"
                ApprovalSwitch.Yolo, "yolo"
            ]

    let approvalsView: Codec<ApprovalsView> =
        Codec.record {
            let! session =
                Codec.field "session" (fun (v: ApprovalsView) -> v.Session) Codec.string

            and! mode =
                Codec.field
                    "mode"
                    (fun (v: ApprovalsView) -> v.Mode)
                    (Codec.enum [ "ask", "ask"; "auto", "auto"; "deny", "deny"; "yolo", "yolo" ])

            and! configured =
                Codec.field "configured" (fun (v: ApprovalsView) -> v.Configured) Codec.string

            and! sandbox =
                Codec.optionalField "sandbox" (fun (v: ApprovalsView) -> v.Sandbox) Codec.string

            and! reason = Codec.field "reason" (fun (v: ApprovalsView) -> v.Reason) Codec.string

            return
                {
                    Session = session
                    Mode = mode
                    Configured = configured
                    Sandbox = sandbox
                    Reason = reason
                }
        }
        |> Codec.describe
            "How the grants guard decides a session's commands now: the mode (ask, auto: auto approvals run commands written plainly in the workspace, sandbox or not, deny, yolo: everything runs without asking, sandbox or not), the host's codeact.grants.mode, the sandbox driver that confines them (none: they run with the user's rights), and why yolo approvals are on, or auto approvals on or off."
        |> Codec.named "ApprovalsView"

    let setApprovalsParams: Codec<SetApprovals> =
        Codec.record {
            let! session = Codec.field "session" (fun (p: SetApprovals) -> p.Session) sessionId

            and! mode = Codec.field "mode" (fun (p: SetApprovals) -> p.Mode) approvalSwitch
            return { Session = session; Mode = mode }
        }
        |> Codec.describe
            "A person switches a session, sandbox or not: yolo (a session grant of approvals.yolo: everything runs without asking), auto (yolo off, a session grant of approvals.auto) or ask (both off). Off is a revocation, and a session deny grant where the host's mode would still turn them on."
        |> Codec.named "SetApprovals"

    let idRef: Codec<IdRef> =
        Codec.record {
            let! id = Codec.field "id" (fun (r: IdRef) -> r.Id) (Codec.string |> Codec.nonEmpty)
            return { Id = id }
        }
        |> Codec.named "IdRef"

    let clientError: Codec<ClientError> =
        Codec.union "kind" {
            let! forbidden =
                Codec.case1
                    "forbidden"
                    ClientError.Forbidden
                    (Field.required "failure" Lem.Identity.Codecs.identityFailure)

            and! unknownSession =
                Codec.case1 "unknownSession" ClientError.UnknownSession (Field.required "session" Codec.string)

            and! unknownEnvironment =
                Codec.case1 "unknownEnvironment" ClientError.UnknownEnvironment (Field.required "id" Codec.string)

            and! unknownRun =
                Codec.case1 "unknownRun" ClientError.UnknownRun (Field.required "run" Codec.string)

            and! rejected =
                Codec.case2
                    "rejected"
                    (fun code message -> ClientError.Rejected(code, message))
                    (Field.required "code" Codec.string)
                    (Field.required "message" Codec.string)

            and! cannotAnswer =
                Codec.case1 "cannotAnswer" ClientError.CannotAnswer (Field.required "request" Codec.string)

            and! invalid =
                Codec.case1 "invalid" ClientError.Invalid (Field.required "reasons" (Codec.list Codec.string))

            and! unavailable =
                Codec.case1 "unavailable" ClientError.Unavailable (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | ClientError.Forbidden failure -> forbidden failure
                    | ClientError.UnknownSession session -> unknownSession session
                    | ClientError.UnknownEnvironment id -> unknownEnvironment id
                    | ClientError.UnknownRun run -> unknownRun run
                    | ClientError.Rejected(code, message) -> rejected code message
                    | ClientError.CannotAnswer request -> cannotAnswer request
                    | ClientError.Invalid reasons -> invalid reasons
                    | ClientError.Unavailable reason -> unavailable reason
        }
        |> Codec.describe "Why the host refused a request of the client protocol."
        |> Codec.named "ClientError"

    let private methodFailure: Codec<MethodFailure> =
        Codec.union "kind" {
            let! unknownMethod =
                Codec.case1 "unknownMethod" MethodFailure.UnknownMethod (Field.required "name" Codec.string)

            and! invalidParams =
                Codec.case1
                    "invalidParams"
                    MethodFailure.InvalidParams
                    (Field.required "issues" (Codec.list Lem.Contracts.Codecs.issue))

            and! failed =
                Codec.case2
                    "failed"
                    (fun message data -> MethodFailure.Failed(message, data))
                    (Field.required "message" Codec.string)
                    (Field.required "data" Codec.json)

            and! crashed =
                Codec.case1 "crashed" MethodFailure.Crashed (Field.required "detail" Codec.string)

            and! unreachable =
                Codec.case1 "unreachable" MethodFailure.Unreachable (Field.required "reason" Codec.string)

            return
                fun value ->
                    match value with
                    | MethodFailure.UnknownMethod name -> unknownMethod name
                    | MethodFailure.InvalidParams issues -> invalidParams issues
                    | MethodFailure.Failed(message, data) -> failed message data
                    | MethodFailure.Crashed detail -> crashed detail
                    | MethodFailure.Unreachable reason -> unreachable reason
        }

    let extCallError: Codec<ExtCallError> =
        Codec.union "kind" {
            let! forbidden =
                Codec.case1
                    "forbidden"
                    ExtCallError.Forbidden
                    (Field.required "failure" Lem.Identity.Codecs.identityFailure)

            and! failed =
                Codec.case1 "failed" ExtCallError.Failed (Field.required "failure" methodFailure)

            return
                fun value ->
                    match value with
                    | ExtCallError.Forbidden failure -> forbidden failure
                    | ExtCallError.Failed failure -> failed failure
        }
        |> Codec.describe "Why an extension's method failed."
        |> Codec.named "ExtCallError"

    // ---- run/* codecs ------------------------------------------------------------------------------

    let private runId: Codec<string> =
        Codec.string |> Codec.nonEmpty |> Codec.describe "A run's id."

    let runRef: Codec<RunRef> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: RunRef) -> p.Run) runId
            return { Run = run }
        }
        |> Codec.named "RunRef"

    let runEntry: Codec<RunEntry> = RunIndex.entry

    let runListed: Codec<RunListed> =
        Codec.record {
            let! entry = Codec.field "entry" (fun (r: RunListed) -> r.Entry) runEntry
            and! status = Codec.field "status" (fun r -> r.Status) Codec.string
            and! usd = Codec.field "usd" (fun r -> r.Usd) Codec.decimal
            and! createdAt = Codec.field "createdAt" (fun r -> r.CreatedAt) Codec.int64
            and! endedAt = Codec.optionalField "endedAt" (fun r -> r.EndedAt) Codec.int64
            and! waiting = Codec.optionalField "waiting" (fun r -> r.Waiting) Codec.string
            and! note = Codec.optionalField "note" (fun r -> r.Note) Codec.string

            return
                {
                    Entry = entry
                    Status = status
                    Usd = usd
                    CreatedAt = createdAt
                    EndedAt = endedAt
                    Waiting = waiting
                    Note = note
                }
        }
        |> Codec.describe
            "A run of the host and where it is now: its status in a word, what it spent, what it waits on, its latest progress note."
        |> Codec.named "RunListed"

    let runView: Codec<RunView> =
        Codec.record {
            let! seq = Codec.field "seq" (fun (v: RunView) -> v.Seq) Codec.int64
            and! state = Codec.field "state" (fun (v: RunView) -> v.State) Lem.Runs.Codecs.state
            return { Seq = seq; State = state }
        }
        |> Codec.named "RunView"

    let startGoal: Codec<StartGoal> =
        Codec.record {
            let! key =
                Codec.field "key" (fun (p: StartGoal) -> p.Key) (Codec.string |> Codec.nonEmpty)

            and! goal =
                Codec.field "goal" (fun (p: StartGoal) -> p.Goal) Lem.Goals.GoalCodecs.spec

            and! session =
                Codec.optionalField "session" (fun (p: StartGoal) -> p.Session) Codec.string

            return
                {
                    Key = key
                    Goal = goal
                    Session = session
                }
        }
        |> Codec.named "StartGoal"

    let startWorkflow: Codec<StartWorkflow> =
        Codec.record {
            let! key =
                Codec.field "key" (fun (p: StartWorkflow) -> p.Key) (Codec.string |> Codec.nonEmpty)

            and! workflow =
                Codec.field "workflow" (fun (p: StartWorkflow) -> p.Workflow) Codec.json

            and! inputs =
                Codec.defaultField "inputs" (fun (p: StartWorkflow) -> p.Inputs) (Json.Object []) Codec.json

            and! session =
                Codec.optionalField "session" (fun (p: StartWorkflow) -> p.Session) Codec.string

            return
                {
                    Key = key
                    Workflow = workflow
                    Inputs = inputs
                    Session = session
                }
        }
        |> Codec.describe
            "A workflow to start: its IR (docs/modules/workflows.md), or the name of a workflow of the catalog, and its inputs by name."
        |> Codec.named "StartWorkflow"

    let workflowInput: Codec<WorkflowInputInfo> =
        Codec.record {
            let! name = Codec.field "name" (fun (i: WorkflowInputInfo) -> i.Name) Codec.string
            and! t = Codec.field "type" (fun i -> i.Type) Codec.string

            and! description =
                Codec.optionalField "description" (fun i -> i.Description) Codec.string

            and! dflt = Codec.optionalField "default" (fun i -> i.Default) Codec.json

            return
                {
                    Name = name
                    Type = t
                    Description = description
                    Default = dflt
                }
        }
        |> Codec.named "WorkflowInput"

    let workflowEntry: Codec<WorkflowEntry> =
        Codec.record {
            let! name = Codec.field "name" (fun (e: WorkflowEntry) -> e.Name) Codec.string

            and! description =
                Codec.optionalField "description" (fun e -> e.Description) Codec.string

            and! inputs = Codec.field "inputs" (fun e -> e.Inputs) (Codec.list workflowInput)
            and! command = Codec.defaultField "command" (fun e -> e.Command) false Codec.bool
            and! origin = Codec.field "origin" (fun e -> e.Origin) Codec.string
            and! path = Codec.field "path" (fun e -> e.Path) Codec.string

            return
                {
                    Name = name
                    Description = description
                    Inputs = inputs
                    Command = command
                    Origin = origin
                    Path = path
                }
        }
        |> Codec.describe "A workflow of the catalog: its name, description and inputs, and where it is."
        |> Codec.named "WorkflowEntry"

    let workflowCatalog: Codec<WorkflowCatalogView> =
        let issue: Codec<WorkflowIssue> =
            Codec.record {
                let! path = Codec.field "path" (fun (i: WorkflowIssue) -> i.Path) Codec.string
                and! message = Codec.field "message" (fun i -> i.Message) Codec.string
                return { Path = path; Message = message }
            }
            |> Codec.named "WorkflowIssue"

        Codec.record {
            let! workflows =
                Codec.field "workflows" (fun (c: WorkflowCatalogView) -> c.Workflows) (Codec.list workflowEntry)

            and! issues = Codec.defaultField "issues" (fun c -> c.Issues) [] (Codec.list issue)

            return
                {
                    Workflows = workflows
                    Issues = issues
                }
        }
        |> Codec.named "WorkflowCatalog"

    let validateWorkflow: Codec<ValidateWorkflow> =
        Codec.record {
            let! workflow =
                Codec.field "workflow" (fun (p: ValidateWorkflow) -> p.Workflow) Codec.json

            and! inputs =
                Codec.optionalField "inputs" (fun (p: ValidateWorkflow) -> p.Inputs) Codec.json

            return { Workflow = workflow; Inputs = inputs }
        }
        |> Codec.named "ValidateWorkflow"

    let workflowProblems: Codec<WorkflowProblems> =
        Codec.record {
            let! problems =
                Codec.field "problems" (fun (p: WorkflowProblems) -> p.Problems) (Codec.list Codec.string)

            return { Problems = problems }
        }
        |> Codec.named "WorkflowProblems"

    let controlRun: Codec<ControlRun> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: ControlRun) -> p.Run) runId

            and! key =
                Codec.field "key" (fun (p: ControlRun) -> p.Key) (Codec.string |> Codec.nonEmpty)

            and! reason =
                Codec.optionalField "reason" (fun (p: ControlRun) -> p.Reason) Codec.string

            return
                {
                    Run = run
                    Key = key
                    Reason = reason
                }
        }
        |> Codec.named "ControlRun"

    let answerGate: Codec<AnswerGate> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: AnswerGate) -> p.Run) runId
            and! gate = Codec.optionalField "gate" (fun p -> p.Gate) Codec.string
            and! approve = Codec.field "approve" (fun p -> p.Approve) Codec.bool
            and! reason = Codec.optionalField "reason" (fun p -> p.Reason) Codec.string

            return
                {
                    Run = run
                    Gate = gate
                    Approve = approve
                    Reason = reason
                }
        }
        |> Codec.describe "A person's answer at a run's approval gate: approve or not, with a reason."
        |> Codec.named "AnswerGate"

    let extendRun: Codec<ExtendRun> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: ExtendRun) -> p.Run) runId

            and! key =
                Codec.field "key" (fun (p: ExtendRun) -> p.Key) (Codec.string |> Codec.nonEmpty)

            and! increase =
                Codec.field "increase" (fun (p: ExtendRun) -> p.Increase) Lem.Runs.Codecs.budget

            and! reason =
                Codec.optionalField "reason" (fun (p: ExtendRun) -> p.Reason) Codec.string

            return
                {
                    Run = run
                    Key = key
                    Increase = increase
                    Reason = reason
                }
        }
        |> Codec.named "ExtendRun"

    let relaunchRun: Codec<RelaunchRun> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: RelaunchRun) -> p.Run) runId

            and! key =
                Codec.field "key" (fun (p: RelaunchRun) -> p.Key) (Codec.string |> Codec.nonEmpty)

            and! budget =
                Codec.optionalField "budget" (fun (p: RelaunchRun) -> p.Budget) Lem.Runs.Codecs.budget

            return
                {
                    Run = run
                    Key = key
                    Budget = budget
                }
        }
        |> Codec.describe "A root run to run again from the start, as a new run, with its budget or this one."
        |> Codec.named "RelaunchRun"

    let forkRun: Codec<ForkRun> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: ForkRun) -> p.Run) runId

            and! key =
                Codec.field "key" (fun (p: ForkRun) -> p.Key) (Codec.string |> Codec.nonEmpty)

            and! step =
                Codec.field "step" (fun (p: ForkRun) -> p.Step) (Codec.string |> Codec.nonEmpty)

            return { Run = run; Key = key; Step = step }
        }
        |> Codec.describe
            "A root run to fork at one of its steps: the steps done before it are kept as recorded, it and what follows run again."
        |> Codec.named "ForkRun"

    /// The most characters of a patch `session/changes` and `session/undo` answer with.
    [<Literal>]
    let MaxPatchChars = 400000

    let sessionChanges: Codec<SessionChanges> =
        Codec.record {
            let! session = Codec.field "session" (fun (p: SessionChanges) -> p.Session) sessionId

            and! turn =
                Codec.optionalField "turn" (fun (p: SessionChanges) -> p.Turn) (Codec.int |> Codec.atLeast 1)

            and! expect =
                Codec.optionalField "expect" (fun (p: SessionChanges) -> p.Expect) (Codec.string |> Codec.nonEmpty)

            return
                {
                    Session = session
                    Turn = turn
                    Expect = expect
                }
        }
        |> Codec.describe
            "A session's turn (every turn's when absent); for session/undo, the workspace's tree its preview showed, to undo (none previews)."
        |> Codec.named "SessionChanges"

    let turnChanges: Codec<TurnChanges> =
        Codec.record {
            let! turn = Codec.optionalField "turn" (fun (c: TurnChanges) -> c.Turn) Codec.int

            and! files =
                Codec.field "files" (fun c -> c.Files) (Codec.list Lem.Envd.EnvCodecs.fileChange)

            and! added = Codec.field "added" (fun c -> c.Added) Codec.int
            and! removed = Codec.field "removed" (fun c -> c.Removed) Codec.int
            and! patch = Codec.field "patch" (fun c -> c.Patch) Codec.string

            and! truncated =
                Codec.defaultField "truncated" (fun c -> c.Truncated) false Codec.bool

            return
                {
                    Turn = turn
                    Files = files
                    Added = added
                    Removed = removed
                    Patch = patch
                    Truncated = truncated
                }
        }
        |> Codec.describe
            "What the agent changed in a turn (or every turn): the files, the lines added and removed, and the patch."
        |> Codec.named "TurnChanges"

    let undoResult: Codec<UndoResult> =
        Codec.record {
            let! turn = Codec.optionalField "turn" (fun (u: UndoResult) -> u.Turn) Codec.int
            and! tree = Codec.field "tree" (fun u -> u.Tree) Codec.string

            and! revert =
                Codec.field "revert" (fun u -> u.Revert) (Codec.list Lem.Envd.EnvCodecs.fileChange)

            and! kept =
                Codec.field "kept" (fun u -> u.Kept) (Codec.list Lem.Envd.EnvCodecs.fileChange)

            and! patch = Codec.field "patch" (fun u -> u.Patch) Codec.string

            and! truncated =
                Codec.defaultField "truncated" (fun u -> u.Truncated) false Codec.bool

            and! applied = Codec.field "applied" (fun u -> u.Applied) Codec.bool

            return
                {
                    Turn = turn
                    Tree = tree
                    Revert = revert
                    Kept = kept
                    Patch = patch
                    Truncated = truncated
                    Applied = applied
                }
        }
        |> Codec.describe
            "What session/undo previewed or did: the workspace's tree it applies to, the files it puts back, the files it leaves (changed again since) and its patch."
        |> Codec.named "UndoResult"

    let budgetRaised: Codec<BudgetRaised> =
        Codec.record {
            let! grant = Codec.field "grant" (fun (r: BudgetRaised) -> r.Grant) Codec.string
            and! after = Codec.field "after" (fun (r: BudgetRaised) -> r.After) Codec.int64
            and! count = Codec.field "count" (fun (r: BudgetRaised) -> r.Count) Codec.int

            return
                {
                    Grant = grant
                    After = after
                    Count = count
                }
        }
        |> Codec.describe "The grant that allowed a raise, and what the run appended."
        |> Codec.named "BudgetRaised"

    let subscribeRun: Codec<SubscribeRun> =
        Codec.record {
            let! run = Codec.field "run" (fun (p: SubscribeRun) -> p.Run) runId

            and! after =
                Codec.defaultField "after" (fun (p: SubscribeRun) -> p.After) 0L (Codec.int64 |> Codec.atLeast 0L)

            return { Run = run; After = after }
        }
        |> Codec.named "SubscribeRun"

    let runEvent: Codec<RunNotice> =
        Codec.record {
            let! run = Codec.field "run" (fun (e: RunNotice) -> e.Run) Codec.string

            and! item =
                Codec.field "item" (fun (e: RunNotice) -> e.Item) Lem.Runs.Host.RunLog.feed

            return { Run = run; Item = item }
        }
        |> Codec.named "RunNotice"

    // ---- session/* ---------------------------------------------------------------------------------

    let create =
        Method.define "session/create" createSession sessionEntry
        |> Method.withErrors clientError

    let list =
        Method.define "session/list" Codec.unit (Codec.list sessionEntry)
        |> Method.withErrors clientError

    let get =
        Method.define "session/get" sessionRef sessionView
        |> Method.withErrors clientError

    let prompt =
        Method.define "session/prompt" promptSession committed
        |> Method.withErrors clientError

    let interrupt =
        Method.define "session/interrupt" keyedSession committed
        |> Method.withErrors clientError

    let answer =
        Method.define "session/answer" answerSession committed
        |> Method.withErrors clientError

    /// The child's id.
    let fork =
        Method.define "session/fork" forkSession sessionRef
        |> Method.withErrors clientError

    let overrides =
        Method.define "session/overrides" overrideSession committed
        |> Method.withErrors clientError

    let close =
        Method.define "session/close" keyedSession committed
        |> Method.withErrors clientError

    let reopen =
        Method.define "session/reopen" keyedSession committed
        |> Method.withErrors clientError

    /// The open requests this client can answer (spec §5: offered to capable clients).
    let offers =
        Method.define "session/offers" sessionRef (Codec.list Lem.Sessions.Codecs.pendingRequest)
        |> Method.withErrors clientError

    /// Runs until cancelled (`$/cancelRequest`); answers the last sequence number sent if it ends.
    let subscribe =
        Method.define "session/subscribe" subscribeSession Codec.int64
        |> Method.withErrors clientError

    /// How the grants guard decides the session's commands now (auto approvals on or off, and why).
    let approvals =
        Method.define "session/approvals" sessionRef approvalsView
        |> Method.withErrors clientError

    /// A person (owner) turns auto approvals on or off for the session; the view after it.
    let setApprovals =
        Method.define "session/setApprovals" setApprovalsParams approvalsView
        |> Method.withErrors clientError

    /// One item of a subscription.
    let event = Notification.define "session/event" sessionEvent

    /// Follows a session's context log (what its turns recorded: replies, receipts, frames) after a
    /// sequence number of that log, then live, as `session/contextEvent` notifications, with what the
    /// model writes meanwhile as `session/streaming`, until cancelled; answers the last sequence
    /// number sent if it ends.
    let context =
        Method.define "session/context" subscribeSession Codec.int64
        |> Method.withErrors clientError

    /// What the agent changed in a session's turn, or in every turn (T205b): from the snapshots its step
    /// journal recorded around each call that changed the workspace.
    let changes =
        Method.define "session/changes" sessionChanges turnChanges
        |> Method.withErrors clientError

    /// Two-phase undo of what the agent changed in a turn, or in every turn (T205b): without `expect`, a
    /// preview; with the tree a preview showed, puts back the files it named if the workspace is still
    /// that tree (`rejected` with code `moved` otherwise). Files changed again since are left alone.
    let undo =
        Method.define "session/undo" sessionChanges undoResult
        |> Method.withErrors clientError

    /// One event of a `session/context` subscription.
    let contextNotice = Notification.define "session/contextEvent" contextEvent

    /// What the model writes in the session's running turn, sent while a `session/context`
    /// subscription runs.
    let streamingNotice = Notification.define "session/streaming" streaming

    // ---- agent/* -----------------------------------------------------------------------------------

    let agentEntry: Codec<AgentEntry> =
        Codec.record {
            let! name = Codec.field "name" (fun (a: AgentEntry) -> a.Name) Codec.string
            and! description = Codec.field "description" (fun a -> a.Description) Codec.string
            and! input = Codec.field "input" (fun a -> a.Input) Codec.string
            and! output = Codec.field "output" (fun a -> a.Output) Codec.string

            return
                {
                    Name = name
                    Description = description
                    Input = input
                    Output = output
                }
        }
        |> Codec.describe "An agent a session may invoke: mention it as @name in a prompt."
        |> Codec.named "AgentEntry"

    /// The agents a session may invoke (spec §7.3), for `@` mentions in its prompts.
    let agentList =
        Method.define "agent/list" sessionRef (Codec.list agentEntry)
        |> Method.withErrors clientError

    // ---- run/* -------------------------------------------------------------------------------------

    /// The runs the host created (root runs; children are in their parent's state).
    let runList =
        Method.define "run/list" Codec.unit (Codec.list runListed)
        |> Method.withErrors clientError

    let runGet = Method.define "run/get" runRef runView |> Method.withErrors clientError

    /// Follows a run's log after a sequence number, then live, as `run/event` notifications, until
    /// cancelled; answers the last sequence number sent if it ends.
    let runSubscribe =
        Method.define "run/subscribe" subscribeRun Codec.int64
        |> Method.withErrors clientError

    /// One item of a `run/subscribe` subscription.
    let runEventNotice = Notification.define "run/event" runEvent

    /// Pauses a run: it starts no new steps until resumed.
    let runPause =
        Method.define "run/pause" controlRun committed |> Method.withErrors clientError

    /// Resumes a paused, stuck or blocked run: its program is driven again.
    let runResume =
        Method.define "run/resume" controlRun committed |> Method.withErrors clientError

    /// Cancels a run (the control path): its work, its live steps and its child runs.
    let runCancel =
        Method.define "run/cancel" controlRun committed |> Method.withErrors clientError

    /// A person (owner) raises a run's budget: the raise is a `budget.raise` grant (spec §8.2), recorded
    /// in the grants log and named by the run's event.
    let runExtendBudget =
        Method.define "run/extendBudget" extendRun budgetRaised
        |> Method.withErrors clientError

    /// Runs a root workflow or goal run again from the start as a new root run (T215b): the same kind,
    /// title and input, its limits as they stand or the budget given. Other kinds (an agent run, whose input
    /// names the session it works in) are refused. The new run's id follows from the client's key and the
    /// request, so the same request with the same key makes nothing new.
    let runRelaunch =
        Method.define "run/relaunch" relaunchRun runEntry
        |> Method.withErrors clientError

    /// Forks a root workflow or goal run at a step as a new root run (T215b; other kinds are refused): the steps done before it (in the order they
    /// started, but not the steps it is part of) are copied as recorded, so its program replays them and
    /// runs on from the step. Child runs are not copied: a copied step answers with its child's end.
    let runFork =
        Method.define "run/fork" forkRun runEntry |> Method.withErrors clientError

    /// A person answers a run's approval gate (T306a): the gate's grant request, answered once.
    let runAnswer =
        Method.define "run/answer" answerGate Codec.string
        |> Method.withErrors clientError

    /// Starts a goal (spec §8.2): a root run of kind `goal` whose worker iterates until the goal's
    /// checks pass, the stop rules make it stuck, or its budget runs out.
    let goalStart =
        Method.define "goal/start" startGoal runEntry |> Method.withErrors clientError

    /// Starts a workflow (spec §8.3): a root run of kind `workflow` that runs its nodes.
    let workflowStart =
        Method.define "workflow/start" startWorkflow runEntry
        |> Method.withErrors clientError

    /// The workflows of the catalog (T305a): the host's and, in a trusted project, the project's.
    let workflowList =
        Method.define "workflow/list" Codec.unit workflowCatalog
        |> Method.withErrors clientError

    /// Checks a workflow (and its inputs, if given) without starting it.
    let workflowValidate =
        Method.define "workflow/validate" validateWorkflow workflowProblems
        |> Method.withErrors clientError

    // ---- identity/* --------------------------------------------------------------------------------

    /// Who this connection is (no token).
    let whoami =
        Method.define "identity/whoami" Codec.unit Lem.Identity.Codecs.sessionInfo
        |> Method.withErrors clientError

    /// The host's live client sessions (owner).
    let sessions =
        Method.define "identity/sessions" Codec.unit (Codec.list Lem.Identity.Codecs.sessionInfo)
        |> Method.withErrors clientError

    /// Revokes a session token by id (owner, or the caller's own): its connections end.
    let revoke =
        Method.define "identity/revoke" idRef Codec.bool
        |> Method.withErrors clientError

    /// Revokes this connection's own token: this connection ends.
    let signOut =
        Method.define "identity/signOut" Codec.unit Codec.bool
        |> Method.withErrors clientError

    // ---- env/* -------------------------------------------------------------------------------------

    let envList =
        Method.define "env/list" Codec.unit (Codec.list envSummary)
        |> Method.withErrors clientError

    let envGet =
        Method.define "env/get" idRef envSummary |> Method.withErrors clientError

    /// Destroys an environment (owner): envd stops, the provider releases what it holds.
    let envDestroy =
        Method.define "env/destroy" idRef envSummary |> Method.withErrors clientError

    // ---- ext/<id>/<name> ---------------------------------------------------------------------------

    /// The method name of an extension's method on the client protocol.
    let extName (extension: string) (name: string) = "ext/" + extension + "/" + name

    /// An extension's method, untyped (its params and result are the method's JSON).
    let ext (extension: string) (name: string) : Method<Json, Json, ExtCallError> =
        Method.define (extName extension name) Codec.json Codec.json
        |> Method.withErrors extCallError

    /// The least role of each method of the protocol (identity.md#roles): viewers read, collaborators
    /// drive sessions and call extensions, owners manage the host and settle decisions (`ledger/*`).
    /// `grants/*` checks its own: people answer, grant and revoke (owner).
    let leastRole (method: string) : Role =
        match method with
        | "session/list"
        | "session/get"
        | "session/offers"
        | "session/approvals"
        | "session/subscribe"
        | "session/context"
        | "session/changes"
        | "identity/whoami"
        | "identity/signOut"
        | "env/list"
        | "env/get"
        | "agent/list"
        | "run/list"
        | "run/get"
        | "run/subscribe"
        | "workflow/list"
        | "workflow/validate"
        | "ledger/list"
        | "ledger/get"
        | "ledger/query"
        | "ledger/workspace"
        | "ledger/subscribe" -> Role.Viewer
        | "identity/sessions"
        | "identity/revoke"
        | "session/setApprovals"
        | "env/destroy"
        | "run/extendBudget"
        | "run/answer"
        | "ledger/settle"
        | "ledger/setWhy"
        | "ledger/reopen"
        | "ledger/discard"
        | "ledger/supersede"
        | "ledger/promote"
        | "ledger/resolveConflict" -> Role.Owner
        | _ -> Role.Collaborator

    /// The protocol's types, for clients' declarations (`client.d.ts`).
    let schemas: Schema list =
        [
            sessionRef.Schema
            createSession.Schema
            sessionEntry.Schema
            sessionView.Schema
            promptSession.Schema
            keyedSession.Schema
            answerSession.Schema
            forkSession.Schema
            overrideSession.Schema
            subscribeSession.Schema
            committed.Schema
            sessionEvent.Schema
            contextEvent.Schema
            streaming.Schema
            envSummary.Schema
            approvalsView.Schema
            setApprovalsParams.Schema
            idRef.Schema
            agentEntry.Schema
            runRef.Schema
            runEntry.Schema
            runListed.Schema
            runView.Schema
            controlRun.Schema
            startGoal.Schema
            startWorkflow.Schema
            validateWorkflow.Schema
            workflowProblems.Schema
            workflowCatalog.Schema
            extendRun.Schema
            relaunchRun.Schema
            forkRun.Schema
            sessionChanges.Schema
            turnChanges.Schema
            undoResult.Schema
            answerGate.Schema
            budgetRaised.Schema
            subscribeRun.Schema
            runEvent.Schema
            clientError.Schema
            extCallError.Schema
        ]
