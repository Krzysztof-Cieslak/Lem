namespace Lem.Ledger

/// Identifies a decision: `d-` and 16 hex digits of the SHA-256 of its scope and key when it opened
/// (`Hash.decisionId`), so opening is idempotent per (scope, key). It is kept across promotion.
[<Struct>]
type DecisionId =
    | DecisionId of string

    member this.Value =
        let (DecisionId id) = this
        id

    override this.ToString() = this.Value

/// A key chosen by whoever opens a decision or appends an option or criterion: what makes opening and
/// appending idempotent (the same key again changes nothing).
[<Struct>]
type Key =
    | Key of string

    member this.Value =
        let (Key key) = this
        key

    override this.ToString() = this.Value

/// A person's principal id (`user:alice`): only people settle, reopen, discard, supersede and promote.
[<Struct>]
type UserId =
    | UserId of string

    member this.Value =
        let (UserId id) = this
        id

    override this.ToString() = this.Value

/// The hash of a stored event: `sha256:` and the 64 lowercase hex digits of the SHA-256 of its
/// canonical JSON (`Hash.ofEvent`). Git stores name event files after it (spec §12.5).
[<Struct>]
type EventHash =
    | EventHash of string

    member this.Value =
        let (EventHash hash) = this
        hash

    override this.ToString() = this.Value

/// Identifies a finding within its decision.
[<Struct>]
type FindingId =
    | FindingId of string

    member this.Value =
        let (FindingId id) = this
        id

    override this.ToString() = this.Value

/// A repository, or a path prefix in it (a monorepo subtree). Lem.Ledger's own type, so that the ledger
/// stays independent of the grants log. The repository id is portable (T302a, `LedgerRepo`): `r-<16 hex>`
/// from the repository's committed `.lem/repo.json`, never a path; decisions promoted before it carry the
/// workspace's absolute path, which matches through an alias (`LedgerRepo.Aliases`).
type RepoScope =
    {
        Repo: string
        /// A repo-relative, `/`-separated path prefix; `None` for the whole repository.
        Path: string option
    }

    override this.ToString() =
        match this.Path with
        | None -> this.Repo
        | Some path -> this.Repo + ":" + path

/// Where a decision applies (spec §12.3): one session (never committed) or a repository, or a path
/// prefix in it. There are no user or org scopes.
[<RequireQualifiedAccess>]
type Scope =
    | Session of session: string
    | Repo of RepoScope

    override this.ToString() =
        match this with
        | Session session -> "session:" + session
        | Repo repo -> "repo:" + string repo

/// The ids a host's repository goes by in the ledger (spec §12.3, T302a): its portable id (`r-<16 hex>`,
/// from the repository's committed `.lem/repo.json`; `None` until the first promotion or `lem ledger init`
/// writes it), which new events carry, and the ids older decisions carry (the workspace's absolute path,
/// before T302a), which match at read time and are never written or exported.
type LedgerRepo =
    {
        Id: string option
        Aliases: string list
    }

    override this.ToString() =
        (this.Id |> Option.defaultValue "no id")
        + " ("
        + string this.Aliases.Length
        + " aliases)"

[<RequireQualifiedAccess>]
module LedgerRepo =
    /// No repository: only session decisions match.
    let none: LedgerRepo = { Id = None; Aliases = [] }

    /// The prefix of a portable repository id.
    [<Literal>]
    let Prefix = "r-"

    /// Whether a repository id names this repository: its portable id or an alias.
    let matches (repo: LedgerRepo) (id: string) : bool =
        repo.Id = Some id || List.contains id repo.Aliases

    let private hex (c: char) =
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')

    /// Whether an id is a portable repository id: `r-` and 16 lowercase hex digits.
    let isPortable (id: string) : bool =
        let rec digits (at: int) =
            at >= id.Length || (hex id[at] && digits (at + 1))

        id.Length = Prefix.Length + 16
        && id.Substring(0, Prefix.Length) = Prefix
        && digits Prefix.Length

    /// Whether an id looks like a file path (what repository ids were before T302a): it has a `/` or
    /// `\`, a drive's `:`, or starts with `~`. New events never carry one (`Decision.handle` refuses it), and
    /// the git store (T302) refuses to export one.
    let isPathShaped (id: string) : bool =
        id.IndexOf '/' >= 0
        || id.IndexOf '\\' >= 0
        || id.IndexOf ':' >= 0
        || (id.Length > 0 && id[0] = '~')

/// Lines of a file, 1-based and inclusive.
type Span =
    {
        Start: int
        End: int
    }

    override this.ToString() =
        string this.Start + "-" + string this.End

/// How a decision relates to another.
[<RequireQualifiedAccess>]
type Relation =
    /// It builds on the other.
    | DependsOn
    /// It narrows or details the other.
    | Refines
    /// It contradicts the other.
    | Conflicts
    /// It is about the same thing.
    | Relates

    override this.ToString() =
        match this with
        | DependsOn -> "depends on"
        | Refines -> "refines"
        | Conflicts -> "conflicts with"
        | Relates -> "relates to"

/// What a decision is about (spec §12.4): what retrieval (`relevant`) and staleness look at.
[<RequireQualifiedAccess>]
type Anchor =
    /// Lines of a file, and the digest of their text when anchored (`sha256:<hex>`).
    | CodeSpan of path: string * span: Span * digest: string
    | Symbol of lang: string * name: string
    /// Repo-relative paths a glob matches (`src/billing/**`).
    | PathGlob of glob: string
    | Commit of sha: string
    /// An event of a session's log.
    | SessionAt of session: string * seq: int64
    | RunStep of run: string * step: string
    | Related of decision: DecisionId * relation: Relation
    | Topic of topic: string

    override this.ToString() =
        match this with
        | CodeSpan(path, span, _) -> path + ":" + string span
        | Symbol(lang, name) -> lang + " " + name
        | PathGlob glob -> glob
        | Commit sha -> "commit " + sha
        | SessionAt(session, seq) -> session + "#" + string seq
        | RunStep(run, step) -> run + "/" + step
        | Related(decision, relation) -> string relation + " " + decision.Value
        | Topic topic -> "#" + topic

/// The kind of answer a decision asks for.
[<RequireQualifiedAccess>]
type Response =
    /// One of the options.
    | OneOf
    /// One or more of the options.
    | ManyOf
    /// Free text.
    | Text
    /// Yes or no.
    | YesNo

    override this.ToString() =
        match this with
        | OneOf -> "one of"
        | ManyOf -> "many of"
        | Text -> "text"
        | YesNo -> "yes or no"

/// An answer to a decision, suggested or settled; it must fit the decision's `Response`.
[<RequireQualifiedAccess>]
type Answer =
    | Choose of option: Key
    | ChooseMany of options: Key list
    | Text of text: string
    | Confirm of yes: bool

    override this.ToString() =
        match this with
        | Choose key -> key.Value
        | ChooseMany keys -> keys |> List.map _.Value |> String.concat ", "
        | Text text -> text
        | Confirm true -> "yes"
        | Confirm false -> "no"

/// An option of a decision: append-only, identified by its key.
type Opt =
    {
        Key: Key
        Title: string
        /// Markdown.
        Body: string option
        /// What choosing it would look like (a diff, a sketch): Markdown.
        Preview: string option
    }

    override this.ToString() = this.Key.Value + ": " + this.Title

/// A criterion options are weighed by (the criteria matrix): append-only, identified by its key.
type Criterion =
    {
        Key: Key
        Title: string
        /// Markdown.
        Body: string option
    }

    override this.ToString() = this.Key.Value + ": " + this.Title

/// Something the person deciding sees with a finding.
type Evidence =
    {
        Label: string
        Text: string
    }

    override this.ToString() = this.Label

/// Who does something to a decision: an agent, or a person. Only people settle, reopen, discard,
/// supersede and promote (spec §12.2); agents open, suggest and add findings.
[<RequireQualifiedAccess>]
type Actor =
    /// An agent, by its id.
    | Agent of agent: string
    | Person of user: UserId

    override this.ToString() =
        match this with
        | Agent agent -> "agent " + agent
        | Person user -> user.Value

/// A fact about a decision's options or criteria, with evidence; optionally about one option and one
/// criterion (a cell of the criteria matrix).
type Finding =
    {
        Id: FindingId
        Text: string
        Evidence: Evidence list
        Option: Key option
        Criterion: Key option
        By: Actor
    }

    override this.ToString() = this.Id.Value + ": " + this.Text

/// Where a finding stands.
[<RequireQualifiedAccess>]
type FindingStatus =
    /// Added and not settled yet.
    | Open
    | Confirmed
    | Refuted
    | Withdrawn

    override this.ToString() =
        match this with
        | Open -> "open"
        | Confirmed -> "confirmed"
        | Refuted -> "refuted"
        | Withdrawn -> "withdrawn"

/// A person's answer to a decision.
type Settlement =
    {
        Answer: Answer
        By: UserId
        /// Markdown.
        Note: string option
    }

    override this.ToString() =
        string this.Answer + " (by " + this.By.Value + ")"

/// Why a decision was settled, as a person wrote it (it wins over any agent's draft).
type Why =
    {
        /// Markdown.
        Text: string
        By: UserId
    }

    override this.ToString() = this.Text

/// A drafted why (an agent's or a person's): a generation of the decision's drafts, its text and the
/// principal who sent it. A person adopts one when settling (`draftRevision`), or writes their own.
type DraftedWhy =
    {
        /// 1 for the first draft, then each next one + 1.
        Generation: int
        /// Markdown.
        Text: string
        /// The principal who sent it.
        By: string
    }

    override this.ToString() =
        "draft " + string this.Generation + ": " + this.Text

/// Where a decision's effective why comes from (`Decision.why`).
[<RequireQualifiedAccess>]
type WhySource =
    /// A person wrote it (`WhySet`).
    | Person
    /// A draft the settlement in force adopted.
    | Adopted
    /// The latest draft, which no person reviewed.
    | Draft

    override this.ToString() =
        match this with
        | Person -> "person"
        | Adopted -> "adopted"
        | Draft -> "draft"

/// A decision's effective why (`Decision.why`): a person's, else the adopted draft, else the latest
/// draft; marked with where it comes from, so agents can tell a person's why from a guess.
type EffectiveWhy =
    {
        /// Markdown.
        Text: string
        Source: WhySource
        /// The draft's generation; 0 for a person's why.
        Generation: int
    }

    override this.ToString() =
        this.Text + " (" + string this.Source + ")"

/// An answer an agent or a person suggests, and why.
type Suggestion =
    {
        Answer: Answer
        Rationale: string
        By: Actor
    }

    override this.ToString() =
        string this.Answer + " (" + string this.By + ")"

/// Where a settled answer is delivered (exactly once, T301d): the session that asked (and its turn),
/// the run step that waits, or nowhere (opened directly).
[<RequireQualifiedAccess>]
type Origin =
    | Session of session: string * turn: string option
    | RunStep of run: string * step: string
    | Direct

    override this.ToString() =
        match this with
        | Session(session, None) -> "session " + session
        | Session(session, Some turn) -> "session " + session + " turn " + turn
        | RunStep(run, step) -> "run " + run + " step " + step
        | Direct -> "direct"

/// What `Opened` records: the question, frozen once opened.
type Opening =
    {
        Key: Key
        Question: string
        /// Markdown.
        Context: string
        Response: Response
        Scope: Scope
        Anchors: Anchor list
        By: Actor
        Origin: Origin
    }

    override this.ToString() =
        this.Key.Value + ": " + this.Question + " (" + string this.Scope + ")"

/// What happens to a decision (spec §12.4): version 1 of the ledger's event schema has every case
/// (`ConflictResolved` was decided from T302c on, with no upcaster). `Reanchored` moves current code spans (the same path and digest at new
/// lines); `AnchorLost` marks a current code span lost (T301i).
[<RequireQualifiedAccess>]
type DecisionEvent =
    | Opened of Opening
    | OptionAppended of Opt
    | CriterionAppended of Criterion
    | Suggested of Suggestion
    | FindingAdded of Finding
    | FindingSettled of finding: FindingId * status: FindingStatus
    /// `draftRevision`: the generation of the drafted why the person adopted (0 for none).
    | Settled of settlement: Settlement * draftRevision: int
    | WhyDrafted of generation: int * text: string
    | WhySet of Why
    | Promoted of scope: Scope
    | Reanchored of anchors: Anchor list
    | AnchorLost of anchor: Anchor
    | Reopened of by: UserId * reason: string option
    | Superseded of by: DecisionId
    | Discarded of by: UserId
    | ConflictResolved of chosen: EventHash * rejected: EventHash list * by: UserId

    override this.ToString() =
        match this with
        | Opened opening -> "opened " + string opening
        | OptionAppended opt -> "option " + string opt
        | CriterionAppended criterion -> "criterion " + string criterion
        | Suggested suggestion -> "suggested " + string suggestion
        | FindingAdded finding -> "finding " + string finding
        | FindingSettled(finding, status) -> "finding " + finding.Value + " " + string status
        | Settled(settlement, _) -> "settled " + string settlement
        | WhyDrafted(generation, _) -> "why drafted (" + string generation + ")"
        | WhySet why -> "why set by " + why.By.Value
        | Promoted scope -> "promoted to " + string scope
        | Reanchored anchors -> "reanchored (" + string anchors.Length + " anchors)"
        | AnchorLost anchor -> "anchor lost: " + string anchor
        | Reopened(by, _) -> "reopened by " + by.Value
        | Superseded by -> "superseded by " + by.Value
        | Discarded by -> "discarded by " + by.Value
        | ConflictResolved(chosen, _, by) -> "conflict resolved by " + by.Value + ": " + chosen.Value

/// An event as stores keep it (spec §12.4): its schema version, its hash, its causal parents (the heads
/// it followed: one while the history is a chain, several for a merge, T302c), its decision, who sent it and when. Git stores
/// copy it byte for byte (T302).
type StoredEvent =
    {
        SchemaVersion: int
        Hash: EventHash
        Parents: EventHash list
        Decision: DecisionId
        Event: DecisionEvent
        /// The principal who sent the command.
        By: string
        /// Microseconds since the Unix epoch, UTC.
        At: int64
    }

    override this.ToString() =
        this.Decision.Value + " " + this.Hash.Value + ": " + string this.Event

/// Where a decision stands.
[<RequireQualifiedAccess>]
type DecisionStatus =
    | Open
    | Settled
    | Discarded
    | Superseded
    /// Concurrent settlements with different answers (T302c, D9): two clones settled it apart and their
    /// histories met. Nothing is in force, agents are not bound, and only a person resolving it
    /// (`ConflictResolved`) settles it again.
    | Conflicted

    override this.ToString() =
        match this with
        | Open -> "open"
        | Settled -> "settled"
        | Discarded -> "discarded"
        | Superseded -> "superseded"
        | Conflicted -> "conflicted"

/// A finding and where it stands.
type FindingEntry =
    {
        Finding: Finding
        Status: FindingStatus
    }

    override this.ToString() =
        string this.Finding + " (" + string this.Status + ")"

/// A settlement a conflicted decision could take (T302c): a `Settled` event no later settlement,
/// reopening or resolution follows in its history.
type Candidate =
    {
        /// The `Settled` event.
        Event: EventHash
        /// Its sequence number in the decision's stream.
        Seq: int64
        Settlement: Settlement
        /// The drafted why it adopted (0 for none).
        DraftRevision: int
        /// When it was settled (microseconds since the Unix epoch).
        At: int64
    }

    override this.ToString() =
        this.Event.Value + ": " + string this.Settlement

/// An opened decision: the fold of its events.
type DecisionRecord =
    {
        Id: DecisionId
        Opening: Opening
        /// The current scope: the opening's, or where it was promoted to.
        Scope: Scope
        /// In the order they were appended.
        Options: Opt list
        Criteria: Criterion list
        Suggestions: Suggestion list
        Findings: FindingEntry list
        Status: DecisionStatus
        /// The settlement in force (`None` once reopened).
        Settlement: Settlement option
        /// The sequence number of the `Settled` event in force, for its delivery.
        SettledSeq: int64 option
        /// Why, as a person wrote it: it wins over every draft (`Decision.why`).
        Why: Why option
        /// The drafted whys, by generation (1, 2, …): kept across a reopening.
        Drafts: DraftedWhy list
        /// The generation of the draft the settlement in force adopted (its `draftRevision`, when not 0;
        /// `None` once reopened).
        AdoptedDraft: int option
        /// The decision that superseded this one.
        SupersededBy: DecisionId option
        /// The current anchors: the opening's, with code spans where `Reanchored` moved them (T301i).
        Anchors: Anchor list
        /// The code spans among `Anchors` that were lost (`AnchorLost`): their lines changed, or their
        /// file is gone. Kept across promotion and reopening.
        Lost: Anchor list
        /// While `Conflicted`: the concurrent settlements, in the order they were folded (T302c). Empty otherwise.
        Conflict: Candidate list
    }

    /// Settled with at least one code span lost (D10): flagged and ranked lower, never reopened by itself.
    /// A moved span is not stale.
    member this.Stale = this.Status = DecisionStatus.Settled && not this.Lost.IsEmpty

    override this.ToString() =
        this.Id.Value + " (" + string this.Status + "): " + this.Opening.Question

/// One of a decision's opening anchors as a branch of its history leaves it (T302h, G2: the convergent anchor
/// fold), with the event that last changed it (`None`: the opening, or a state read from JSON).
[<RequireQualifiedAccess>]
type AnchorSlot =
    /// Current, where it is now (moved, or as opened).
    | Current of anchor: Anchor * at: EventHash option
    /// Lost (`AnchorLost`).
    | Lost of anchor: Anchor * at: EventHash option
    /// No longer an anchor: a person settled while it was lost.
    | Dropped of at: EventHash option

    /// The event that last changed it.
    member this.At =
        match this with
        | Current(_, at)
        | Lost(_, at)
        | Dropped at -> at

    override this.ToString() =
        match this with
        | Current(anchor, _) -> string anchor
        | Lost(anchor, _) -> "lost " + string anchor
        | Dropped _ -> "dropped"

/// What the fold keeps of a decision's causal history (T302c): every folded event's parents, and what
/// settlements need of it. Derived from the events and never written (`Codecs.state` leaves it out), so
/// it takes no part in equality: states are equal when what they record is. A state read from JSON folds
/// further events of its chain alike, but only `Decision.replay` of the events knows a fork's ancestry.
[<CustomEquality; NoComparison>]
type DecisionHistory =
    {
        /// Each folded event's parents.
        Parents: Map<EventHash, EventHash list>
        /// The `Settled` events, as candidates.
        Settlements: Map<EventHash, Candidate>
        /// The `Settled` event each `ConflictResolved` chose.
        Resolutions: Map<EventHash, EventHash>
        /// The settlements put in force, and the sequence number they were delivered at (`SettledSeq`).
        InForce: Map<EventHash, int64>
        /// The settled, reopened and resolved events no other of them follows.
        Latest: EventHash list
        /// The event that discarded or superseded the decision.
        Ended: EventHash option
        /// The opening's anchors after each folded event, as its branch leaves them (T302h, G2).
        Slots: Map<EventHash, AnchorSlot list>
        /// Whether an event was folded that did not follow every head: from then on the anchors are the
        /// convergent merge of the heads' slots, not the fold's order (T302h, G2).
        Forked: bool
    }

    /// The history of no events.
    static member Empty: DecisionHistory =
        {
            Parents = Map.empty
            Settlements = Map.empty
            Resolutions = Map.empty
            InForce = Map.empty
            Latest = []
            Ended = None
            Slots = Map.empty
            Forked = false
        }

    override this.Equals(other: obj) = other :? DecisionHistory

    override this.GetHashCode() = 0

    override this.ToString() =
        "DecisionHistory(" + string this.Parents.Count + " events)"

/// One decision's state: the fold of its stored events.
type DecisionState =
    {
        /// `None` until it opens.
        Decision: DecisionRecord option
        /// How many events were folded: the sequence number of the last one.
        Seq: int64
        /// The hash of the last stored event folded.
        Head: EventHash option
        /// The events no other event names as a parent, by hash (T302c): the parents of the next local
        /// event. One (`Head`) while the history is a chain; several after a fork is imported.
        Heads: EventHash list
        /// The causal history the fold needs (not written).
        History: DecisionHistory
    }

    override this.ToString() =
        match this.Decision with
        | None -> "DecisionState(not opened)"
        | Some decision -> "DecisionState(" + string decision + ", seq " + string this.Seq + ")"

/// What opening a decision asks: the opening, and options and criteria to append with it.
type OpenRequest =
    {
        Key: Key
        Question: string
        Context: string
        Response: Response
        Scope: Scope
        Anchors: Anchor list
        Origin: Origin
        Options: Opt list
        Criteria: Criterion list
    }

    override this.ToString() = this.Key.Value + ": " + this.Question

/// What happens to a decision.
[<RequireQualifiedAccess>]
type LedgerOp =
    /// Opens it, or (the same key and question again) appends the options and criteria it lacks.
    | Open of OpenRequest
    | AppendOption of Opt
    | AppendCriterion of Criterion
    | Suggest of answer: Answer * rationale: string
    | AddFinding of Finding
    | SettleFinding of finding: FindingId * status: FindingStatus
    /// A person settles an open decision; `draftRevision` is the generation of the drafted why they adopt
    /// (0 for none; above the latest draft's generation is refused).
    | Settle of answer: Answer * note: string option * draftRevision: int
    /// A person writes why.
    | SetWhy of text: string
    /// A person promotes a session decision to a repository.
    | Promote of RepoScope
    | Reopen of reason: string option
    | Supersede of by: DecisionId
    | Discard
    /// An agent or a person drafts why, while open or settled: `generation` is the latest draft's + 1
    /// (the same generation and text again changes nothing; another text is `DraftTaken`).
    | DraftWhy of generation: int * text: string
    /// The anchoring reactor or a person moves current code spans: each the same path and digest as a
    /// current, not lost, code span, at other lines (T301i). Spans already there change nothing.
    | Reanchor of anchors: Anchor list
    /// The anchoring reactor or a person marks a current code span lost; one lost already changes nothing.
    | LoseAnchor of anchor: Anchor
    /// A person resolves a conflicted decision (T302c): `chosen` is the candidate put in force, and
    /// `rejected` names every other candidate.
    | ResolveConflict of chosen: EventHash * rejected: EventHash list

    override this.ToString() =
        match this with
        | Open request -> "open " + string request
        | AppendOption opt -> "append option " + string opt
        | AppendCriterion criterion -> "append criterion " + string criterion
        | Suggest(answer, _) -> "suggest " + string answer
        | AddFinding finding -> "add finding " + string finding
        | SettleFinding(finding, status) -> "settle finding " + finding.Value + " " + string status
        | Settle(answer, _, _) -> "settle " + string answer
        | SetWhy _ -> "set why"
        | Promote repo -> "promote to " + string repo
        | Reopen _ -> "reopen"
        | Supersede by -> "supersede by " + by.Value
        | Discard -> "discard"
        | DraftWhy(generation, _) -> "draft why " + string generation
        | Reanchor _ -> "reanchor"
        | LoseAnchor anchor -> "lose anchor " + string anchor
        | ResolveConflict(chosen, _) -> "resolve conflict " + chosen.Value

/// A command to one decision. The host stamps it with its sender (the principal, and the actor: an
/// agent, or a person the host verified) and time, so events record them.
type LedgerCommand =
    {
        Decision: DecisionId
        Op: LedgerOp
        Actor: Actor
        /// The sender's principal (a person's is their user id).
        By: string
        /// When the host handled it (microseconds since the Unix epoch).
        At: int64
    }

    override this.ToString() =
        this.Decision.Value + ": " + string this.Op + " by " + string this.Actor

/// The position of a stored event in a store: its decision's stream (`ledger/<store>/<decision-id>`,
/// `Decision.streamName`) and its sequence number there (1 for the first). Lem.Ledger's own type, so the
/// ledger does not depend on the machine host; its JSON is the machine host's `EventRef`'s,
/// `{"stream", "seq"}`, and it prints as `stream#seq` as that does.
type LedgerRef =
    {
        Stream: string
        Seq: int64
    }

    override this.ToString() = this.Stream + "#" + string this.Seq

/// What a decision asks the host to do (T301d: `Lem.Ledger.Host.Delivery`). Each names the event that
/// caused it, so the host keys what it does by that event and does it once.
[<RequireQualifiedAccess>]
type LedgerIntent =
    /// Deliver the settlement at `settled` to where the decision came from, exactly once (T301d).
    | Deliver of origin: Origin * settled: LedgerRef
    /// Ask where the decision came from: it opened (or reopened) at `opened` (a session gets a
    /// `ledger.decision` request; a run step pulls, so nothing is pushed to it).
    | Ask of origin: Origin * opened: LedgerRef
    /// Withdraw what was asked: the decision was discarded or superseded at `ended`, for `reason`.
    | Withdraw of origin: Origin * ended: LedgerRef * reason: string

    override this.ToString() =
        match this with
        | Deliver(origin, settled) -> "deliver " + string settled + " to " + string origin
        | Ask(origin, opened) -> "ask " + string origin + " for " + string opened
        | Withdraw(origin, ended, reason) -> "withdraw from " + string origin + " at " + string ended + ": " + reason

/// The expected failures of the ledger: a command a decision refuses. `Code` is stable (`ledger.*`);
/// clients match on it.
[<RequireQualifiedAccess>]
type LedgerError =
    | Invalid of reason: string
    /// The decision has not opened.
    | UnknownDecision of decision: DecisionId
    /// Opened again with the same key but another question, context or response: they are frozen.
    | QuestionFrozen of decision: DecisionId
    /// An option or criterion with this key exists with other content: they are append-only.
    | KeyTaken of key: Key
    | UnknownOption of key: Key
    | UnknownFinding of finding: FindingId
    | FindingTaken of finding: FindingId
    | FindingNotOpen of finding: FindingId
    /// A drafted why of this generation exists with another text: draft the next generation.
    | DraftTaken of generation: int
    /// Only people settle, reopen, discard, supersede, promote and write why (spec §12.2).
    | NotAPerson of actor: string
    /// The decision's status does not allow the command.
    | WrongStatus of decision: DecisionId * status: DecisionStatus
    | InvalidAnswer of reason: string
    /// Promotion goes only from a session to a repository.
    | NotPromotable of reason: string
    /// Not decided yet (a later task).
    | Deferred of what: string
    /// The ledger refused a command after the state changed under it; try again.
    | Conflict of code: string * message: string
    /// The ledger is not running.
    | Unavailable of reason: string
    /// The decision opened for the asking session, but its `ledger.decision` request could not open now
    /// (T301j): the host opens it later (the decision's `Ask` intent, or `Delivery.recover` at its next
    /// start), so the asker waits for `decision/<id>` and asks no other way.
    | AskPending of decision: DecisionId * reason: string

    member this.Code =
        match this with
        | Invalid _ -> "ledger.invalid"
        | UnknownDecision _ -> "ledger.unknown-decision"
        | QuestionFrozen _ -> "ledger.question-frozen"
        | KeyTaken _ -> "ledger.key-taken"
        | UnknownOption _ -> "ledger.unknown-option"
        | UnknownFinding _ -> "ledger.unknown-finding"
        | FindingTaken _ -> "ledger.finding-taken"
        | FindingNotOpen _ -> "ledger.finding-not-open"
        | DraftTaken _ -> "ledger.draft-taken"
        | NotAPerson _ -> "ledger.not-a-person"
        | WrongStatus _ -> "ledger.wrong-status"
        | InvalidAnswer _ -> "ledger.invalid-answer"
        | NotPromotable _ -> "ledger.not-promotable"
        | Deferred _ -> "ledger.deferred"
        | Conflict _ -> "ledger.conflict"
        | Unavailable _ -> "ledger.unavailable"
        | AskPending _ -> "ledger.ask-pending"

    member this.Message =
        match this with
        | Invalid reason -> "Invalid: " + reason + "."
        | UnknownDecision decision -> "No decision has the id " + decision.Value + "."
        | QuestionFrozen decision ->
            "Decision "
            + decision.Value
            + " is open with another question; questions are frozen."
        | KeyTaken key ->
            "The key "
            + key.Value
            + " is taken by other content; options and criteria are append-only."
        | UnknownOption key -> "No option has the key " + key.Value + "."
        | UnknownFinding finding -> "No finding has the id " + finding.Value + "."
        | FindingTaken finding -> "The finding id " + finding.Value + " is taken."
        | FindingNotOpen finding -> "Finding " + finding.Value + " is settled already."
        | DraftTaken generation ->
            "Draft "
            + string generation
            + " of why has another text; draft generation "
            + string (generation + 1)
            + " or later instead."
        | NotAPerson actor ->
            "Only people settle, reopen, discard, supersede, promote and write why; "
            + actor
            + " is not a person."
        | WrongStatus(decision, status) -> "Decision " + decision.Value + " is " + string status + "."
        | InvalidAnswer reason -> "Invalid answer: " + reason + "."
        | NotPromotable reason -> "Cannot promote: " + reason + "."
        | Deferred what -> what + " is not supported yet."
        | Conflict(code, message) -> code + ": " + message
        | Unavailable reason -> "The ledger is unavailable: " + reason + "."
        | AskPending(decision, reason) ->
            "Decision "
            + decision.Value
            + " is open, but its request could not open yet ("
            + reason
            + "); the host opens it later: wait for its answer, and do not ask again."

    override this.ToString() = this.Code + ": " + this.Message
