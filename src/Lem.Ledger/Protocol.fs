namespace Lem.Ledger

open Lem.Contracts

/// `ledger/list` params: decisions in a scope or with a status (all of them when empty).
type ListParams =
    {
        Scope: Scope option
        Statuses: DecisionStatus list
        /// Only stale decisions (`Some true`), only others (`Some false`), or both.
        Stale: bool option
    }

    override this.ToString() =
        "list " + (this.Scope |> Option.map string |> Option.defaultValue "all scopes")

/// What a lazy check of a code span against the workspace now found (T301i): nothing is written.
[<RequireQualifiedAccess>]
type Freshness =
    /// Its lines are where the anchor says.
    | Fresh
    /// Its lines are now at another span.
    | Moved of span: Span
    /// Its lines changed, or its file is gone.
    | Stale

    override this.ToString() =
        match this with
        | Fresh -> "fresh"
        | Moved span -> "moved to " + string span
        | Stale -> "stale"

/// A code span of a decision and what a lazy check of the workspace found for it.
type AnchorCheck =
    {
        Anchor: Anchor
        Freshness: Freshness
    }

    override this.ToString() =
        string this.Anchor + ": " + string this.Freshness

/// Where a decision's history in the workspace's git store is now (T302g, spec §12.5): the host compares
/// the events it once had in git (its `InGit` entries) with the working tree, HEAD and the other refs at each
/// sync. Kept in memory only (recomputed after a restart), never written to an event.
[<RequireQualifiedAccess>]
type GitStatus =
    /// Every event it had in git is in the working tree or at HEAD.
    | Present
    /// Some of its events are only in commits of another ref (a branch switch): what it settled is not
    /// binding here.
    | Elsewhere
    /// These events are no longer on this branch or any other: history was rewritten (a reset, a force-pull that
    /// dropped a commit; the reflog does not count), or their files were deleted or reverted on this branch (they
    /// are only in HEAD's earlier commits). The host never writes them back; a person decides.
    | Missing of hashes: EventHash list

    override this.ToString() =
        match this with
        | Present -> "present"
        | Elsewhere -> "elsewhere"
        | Missing hashes -> "missing " + string hashes.Length + " events"

/// A decision in a list.
type DecisionSummary =
    {
        Id: DecisionId
        Key: Key
        Question: string
        Scope: Scope
        Status: DecisionStatus
        /// The sequence number of its last event.
        Seq: int64
        /// Its effective why (`Decision.why`), with its source; `None` before any.
        Why: EffectiveWhy option
        /// Settled with a code span lost (T301i): persisted, or found by a lazy check of the workspace.
        Stale: bool
        /// Its lost code spans.
        Lost: Anchor list
        /// Its current code spans as a lazy check of the workspace found them (`relevant` and `check` in a
        /// session's hands); empty when not checked.
        Checks: AnchorCheck list
        /// While conflicted: the concurrent settlements a person chooses from (T302c).
        Conflict: Candidate list
        /// Where its history in the workspace's git store is now (T302g); `None` when none of it was ever there.
        Git: GitStatus option
    }

    override this.ToString() =
        this.Id.Value + " (" + string this.Status + "): " + this.Question

/// `ledger/list` result.
type DecisionList =
    {
        Decisions: DecisionSummary list
    }

    override this.ToString() =
        string this.Decisions.Length + " decisions"

/// `ledger/get` params; the result is the decision's state (`Codecs.state`).
type GetParams =
    {
        Decision: DecisionId
    }

    override this.ToString() = this.Decision.Value

/// `ledger/get`'s result: a decision's state, and where its history in git is now (T302g).
type DecisionView =
    {
        State: DecisionState
        /// `None` when none of its history was ever in the git store.
        Git: GitStatus option
    }

    override this.ToString() =
        string this.State.Seq
        + " events"
        + (this.Git
           |> Option.map (fun git -> ", git " + string git)
           |> Option.defaultValue "")

/// `ledger/query` params (`relevant` before judgments, spec §12.6): decisions whose anchors, path
/// prefix, topics or words match, in a scope, with a status.
type LedgerQuery =
    {
        Scope: Scope option
        /// Repo-relative paths: decisions anchored to them, or whose path prefix covers them.
        Paths: string list
        Topics: string list
        /// Words matched against questions, options and why.
        Text: string option
        Statuses: DecisionStatus list
        Limit: int option
        /// Only stale decisions (`Some true`), only others (`Some false`), or both.
        Stale: bool option
    }

    override this.ToString() = "query"

module LedgerQuery =
    /// Every decision.
    let all: LedgerQuery =
        {
            Scope = None
            Paths = []
            Topics = []
            Text = None
            Statuses = []
            Limit = None
            Stale = None
        }

/// `ledger/settle` params (owner only).
type SettleParams =
    {
        Decision: DecisionId
        Answer: Answer
        Note: string option
        /// The drafted why the person saw (0 for none).
        DraftRevision: int
        /// The client's idempotency key: the same key again (a retry, also on another connection) gets
        /// the first outcome. Without one, the command is keyed by the decision's state.
        Key: string option
    }

    override this.ToString() =
        "settle " + this.Decision.Value + ": " + string this.Answer

/// `ledger/setWhy` params (owner only): a person writes why; it wins over every draft.
type SetWhyParams =
    {
        Decision: DecisionId
        /// Markdown.
        Text: string
        /// The client's idempotency key: the same key again (a retry, also on another connection) gets
        /// the first outcome. Without one, the command is keyed by the decision's state.
        Key: string option
    }

    override this.ToString() = "set why " + this.Decision.Value

/// `ledger/reopen` params (owner only).
type ReopenParams =
    {
        Decision: DecisionId
        Reason: string option
        /// The client's idempotency key: the same key again (a retry, also on another connection) gets
        /// the first outcome. Without one, the command is keyed by the decision's state.
        Key: string option
    }

    override this.ToString() = "reopen " + this.Decision.Value

/// `ledger/discard` params (owner only).
type DiscardParams =
    {
        Decision: DecisionId
        /// The client's idempotency key: the same key again (a retry, also on another connection) gets
        /// the first outcome. Without one, the command is keyed by the decision's state.
        Key: string option
    }

    override this.ToString() = "discard " + this.Decision.Value

/// `ledger/supersede` params (owner only).
type SupersedeParams =
    {
        Decision: DecisionId
        By: DecisionId
        /// The client's idempotency key: the same key again (a retry, also on another connection) gets
        /// the first outcome. Without one, the command is keyed by the decision's state.
        Key: string option
    }

    override this.ToString() =
        "supersede " + this.Decision.Value + " by " + this.By.Value

/// `ledger/promote` params (owner only): a session decision becomes a repository's.
type PromoteParams =
    {
        Decision: DecisionId
        /// The repository: the host's when absent, named by its portable id or an older id that aliases it;
        /// another is refused (`NotPromotable`), since the host's agents see only its own repository's
        /// decisions. The decision goes to the portable id (`.lem/repo.json`, T302a), written first if none is.
        Repo: string option
        /// A repo-relative, `/`-separated path prefix; the whole repository when absent.
        Path: string option
        /// The client's idempotency key: the same key again (a retry, also on another connection) gets
        /// the first outcome. Without one, the command is keyed by the decision's state.
        Key: string option
    }

    override this.ToString() =
        "promote "
        + this.Decision.Value
        + " to "
        + (this.Repo |> Option.defaultValue "the host's repository")
        + (this.Path |> Option.map (fun p -> ":" + p) |> Option.defaultValue "")

/// `ledger/resolveConflict` params (owner only, T302c): a person puts one candidate of a conflicted
/// decision in force, and names every other one as rejected (a candidate that arrived since the person
/// looked makes the resolution invalid).
type ResolveConflictParams =
    {
        Decision: DecisionId
        /// The `Settled` event put in force.
        Chosen: EventHash
        /// Every other candidate.
        Rejected: EventHash list
        /// The client's idempotency key: the same key again (a retry, also on another connection) gets
        /// the first outcome. Without one, the command is keyed by the decision's state.
        Key: string option
    }

    override this.ToString() =
        "resolve " + this.Decision.Value + ": " + this.Chosen.Value

/// What a command appended: the decision's new stored events (none when it changed nothing).
type Appended =
    {
        Decision: DecisionId
        Events: StoredEvent list
    }

    override this.ToString() =
        this.Decision.Value + ": " + string this.Events.Length + " events"

/// `ledger/subscribe` params: one decision's events, or every decision's, after a position; replayed,
/// then live.
type SubscribeParams =
    {
        Decision: DecisionId option
        /// How many events of each decision the client has seen (a `ledger/event`'s decision and seq):
        /// the subscription sends only those after. Decisions left out start at their first event.
        After: Map<DecisionId, int64>
    }

    override this.ToString() =
        match this.Decision with
        | Some decision -> "subscribe " + decision.Value
        | None -> "subscribe all"

/// `ledger/event`: a stored event and its sequence number in its decision.
type LedgerNotice =
    {
        Seq: int64
        Event: StoredEvent
    }

    override this.ToString() =
        string this.Seq + ": " + string this.Event

/// `ledger/workspace`'s result (T303a): the workspace as a decisions panel's header shows it, from the host's
/// workspace and its git checkout. Never an error: a workspace without git or without a git store answers
/// `Git = false`, its branch and HEAD if it has them, and no uncommitted decisions.
type LedgerWorkspace =
    {
        /// The host has a git store for the workspace (opted in with `.lem/ledger`, `lem ledger init`, and a
        /// portable repository id): settled decisions are exported there and imported from it.
        Git: bool
        /// The checked-out branch; `None` when HEAD is detached or the workspace is not in a git repository.
        Branch: string option
        /// The commit HEAD names; `None` outside a repository or before its first commit.
        Head: string option
        /// The decisions whose files in the store are not committed (untracked, staged or changed), as
        /// `lem ledger list` marks them `[uncommitted]`; in id order.
        Uncommitted: DecisionId list
    }

    override this.ToString() =
        (if this.Git then "git store" else "no git store")
        + (this.Branch |> Option.map (fun b -> ", on " + b) |> Option.defaultValue "")
        + ", "
        + string this.Uncommitted.Length
        + " uncommitted"

/// A workspace without a git store, branch or HEAD.
[<RequireQualifiedAccess>]
module LedgerWorkspace =
    let none: LedgerWorkspace =
        {
            Git = false
            Branch = None
            Head = None
            Uncommitted = []
        }

/// The JSON of the `ledger/*` client protocol (spec §17).
[<RequireQualifiedAccess>]
module ProtocolCodecs =
    let private seq: Codec<int64> =
        Codec.int64
        |> Codec.atLeast 0L
        |> Codec.describe "A sequence number of a decision (0 before its first event)."

    let private statuses: Codec<DecisionStatus list> = Codec.list Codecs.status

    let private staleFilter: Codec<bool> =
        Codec.bool
        |> Codec.describe "Only stale decisions (true: settled with a code span lost), or only others (false)."

    let private clientKey: Codec<string> =
        Codec.string
        |> Codec.nonEmpty
        |> Codec.describe
            "The client's idempotency key: the same key again, also on another connection, gets the first outcome; without one, the command is keyed by the decision's state."

    let listParams: Codec<ListParams> =
        Codec.record {
            let! scope =
                Codec.optionalField "scope" (fun (p: ListParams) -> p.Scope) Codecs.scope

            and! s = Codec.defaultField "statuses" (fun p -> p.Statuses) [] statuses
            and! stale = Codec.optionalField "stale" (fun p -> p.Stale) staleFilter

            return
                {
                    Scope = scope
                    Statuses = s
                    Stale = stale
                }
        }
        |> Codec.describe "Which decisions to list: in a scope, with a status (all when left out)."
        |> Codec.named "LedgerListParams"

    let freshness: Codec<Freshness> =
        Codec.union "kind" {
            let! fresh = Codec.case0 "fresh" Freshness.Fresh
            and! moved = Codec.case1 "moved" Freshness.Moved (Field.required "span" Codecs.span)
            and! stale = Codec.case0 "stale" Freshness.Stale

            return
                fun value ->
                    match value with
                    | Freshness.Fresh -> fresh
                    | Freshness.Moved span -> moved span
                    | Freshness.Stale -> stale
        }
        |> Codec.describe "What a check of a code span against the workspace now found."
        |> Codec.named "AnchorFreshness"

    let anchorCheck: Codec<AnchorCheck> =
        Codec.record {
            let! anchor = Codec.field "anchor" (fun (c: AnchorCheck) -> c.Anchor) Codecs.anchor
            and! freshness = Codec.field "freshness" (fun c -> c.Freshness) freshness

            return
                {
                    Anchor = anchor
                    Freshness = freshness
                }
        }
        |> Codec.describe "A code span and what a check of the workspace now found for it."
        |> Codec.named "AnchorCheck"

    let gitStatus: Codec<GitStatus> =
        Codec.union "status" {
            let! present = Codec.case0 "present" GitStatus.Present
            and! elsewhere = Codec.case0 "elsewhere" GitStatus.Elsewhere

            and! missing =
                Codec.case1
                    "missing"
                    GitStatus.Missing
                    (Field.required
                        "missing"
                        (Codec.list Codecs.eventHash
                         |> Codec.describe "The events no longer on this branch or any other."))

            return
                fun value ->
                    match value with
                    | GitStatus.Present -> present
                    | GitStatus.Elsewhere -> elsewhere
                    | GitStatus.Missing hashes -> missing hashes
        }
        |> Codec.describe
            "Where a decision's history in the repository's git store is now: present (in the working tree or at HEAD); elsewhere (only on another branch: its settlement does not bind here, do not reuse it); missing (these events are no longer on this branch or any other: history was rewritten, or their files were deleted or reverted here)."
        |> Codec.named "LedgerGitStatus"

    let summary: Codec<DecisionSummary> =
        Codec.record {
            let! id = Codec.field "id" (fun (s: DecisionSummary) -> s.Id) Codecs.decisionId
            and! key = Codec.field "key" (fun s -> s.Key) Codecs.key
            and! question = Codec.field "question" (fun s -> s.Question) Codec.string
            and! scope = Codec.field "scope" (fun s -> s.Scope) Codecs.scope
            and! status = Codec.field "status" (fun s -> s.Status) Codecs.status
            and! sq = Codec.field "seq" (fun s -> s.Seq) seq
            and! why = Codec.optionalField "why" (fun s -> s.Why) Codecs.effectiveWhy

            and! stale =
                Codec.optionalField
                    "stale"
                    (fun s -> if s.Stale then Some true else None)
                    (Codec.bool
                     |> Codec.describe "Settled with a code span lost: what it was anchored to changed.")

            and! lost =
                Codec.optionalField
                    "lost"
                    (fun s -> if s.Lost.IsEmpty then None else Some s.Lost)
                    (Codec.list Codecs.anchor |> Codec.describe "Its lost code spans.")

            and! checks =
                Codec.optionalField
                    "checks"
                    (fun s -> if s.Checks.IsEmpty then None else Some s.Checks)
                    (Codec.list anchorCheck
                     |> Codec.describe "Its code spans as the workspace has them now, when checked.")

            and! conflict =
                Codec.optionalField
                    "conflict"
                    (fun s -> if s.Conflict.IsEmpty then None else Some s.Conflict)
                    (Codec.list Codecs.candidate
                     |> Codec.describe "While conflicted: the concurrent settlements a person chooses from.")

            and! git = Codec.optionalField "git" (fun s -> s.Git) gitStatus

            return
                {
                    Id = id
                    Key = key
                    Question = question
                    Scope = scope
                    Status = status
                    Seq = sq
                    Why = why
                    Stale = Option.defaultValue false stale
                    Lost = Option.defaultValue [] lost
                    Checks = Option.defaultValue [] checks
                    Conflict = Option.defaultValue [] conflict
                    Git = git
                }
        }
        |> Codec.describe "A decision in a list."
        |> Codec.named "DecisionSummary"

    let decisionList: Codec<DecisionList> =
        Codec.record {
            let! decisions =
                Codec.field "decisions" (fun (l: DecisionList) -> l.Decisions) (Codec.list summary)

            return { Decisions = decisions }
        }
        |> Codec.describe "Decisions."
        |> Codec.named "DecisionList"

    let getParams: Codec<GetParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: GetParams) -> p.Decision) Codecs.decisionId

            return { Decision = decision }
        }
        |> Codec.describe "A decision to get."
        |> Codec.named "LedgerGetParams"

    /// `ledger/get`'s result: the decision's state (`Codecs.state`) and, beside it, its effective why
    /// (`Decision.why`, with its source), which readers of the state alone ignore.
    let view: Codec<DecisionState> =
        Codec.record {
            let! decision =
                Codec.optionalField "decision" (fun (s: DecisionState) -> s.Decision) Codecs.record

            and! sq = Codec.field "seq" (fun s -> s.Seq) seq
            and! head = Codec.optionalField "head" (fun s -> s.Head) Codecs.eventHash

            and! heads =
                Codec.optionalField
                    "heads"
                    (fun s ->
                        if s.Heads = Option.toList s.Head then
                            None
                        else
                            Some s.Heads)
                    (Codec.list Codecs.eventHash
                     |> Codec.describe "The events no other names as a parent, when not the head alone.")

            and! _ =
                Codec.optionalField "why" (fun s -> s.Decision |> Option.bind Decision.why) Codecs.effectiveWhy

            and! _ =
                Codec.optionalField
                    "stale"
                    (fun s ->
                        match s.Decision with
                        | Some decision when decision.Stale -> Some true
                        | _ -> None)
                    (Codec.bool
                     |> Codec.describe "Settled with a code span lost: what it was anchored to changed.")

            return
                {
                    Decision = decision
                    Seq = sq
                    Head = head
                    Heads = heads |> Option.defaultWith (fun () -> Option.toList head)
                    History = DecisionHistory.Empty
                }
        }
        |> Codec.describe "A decision's state, and its effective why with its source."
        |> Codec.named "DecisionView"

    /// `ledger/get`'s result (T302g): the decision's state as `view` writes it, and where its history in git
    /// is now (`git`, when any of it was ever there).
    let decisionView: Codec<DecisionView> =
        Codec.record {
            let! decision =
                Codec.optionalField "decision" (fun (v: DecisionView) -> v.State.Decision) Codecs.record

            and! sq = Codec.field "seq" (fun v -> v.State.Seq) seq
            and! head = Codec.optionalField "head" (fun v -> v.State.Head) Codecs.eventHash

            and! heads =
                Codec.optionalField
                    "heads"
                    (fun v ->
                        if v.State.Heads = Option.toList v.State.Head then
                            None
                        else
                            Some v.State.Heads)
                    (Codec.list Codecs.eventHash
                     |> Codec.describe "The events no other names as a parent, when not the head alone.")

            and! _ =
                Codec.optionalField "why" (fun v -> v.State.Decision |> Option.bind Decision.why) Codecs.effectiveWhy

            and! _ =
                Codec.optionalField
                    "stale"
                    (fun v ->
                        match v.State.Decision with
                        | Some decision when decision.Stale -> Some true
                        | _ -> None)
                    (Codec.bool
                     |> Codec.describe "Settled with a code span lost: what it was anchored to changed.")

            and! git = Codec.optionalField "git" (fun v -> v.Git) gitStatus

            return
                {
                    State =
                        {
                            Decision = decision
                            Seq = sq
                            Head = head
                            Heads = heads |> Option.defaultWith (fun () -> Option.toList head)
                            History = DecisionHistory.Empty
                        }
                    Git = git
                }
        }
        |> Codec.describe "A decision's state, its effective why with its source, and where its history in git is now."
        |> Codec.named "LedgerDecisionView"

    let query: Codec<LedgerQuery> =
        Codec.record {
            let! scope =
                Codec.optionalField "scope" (fun (q: LedgerQuery) -> q.Scope) Codecs.scope

            and! paths =
                Codec.defaultField "paths" (fun q -> q.Paths) [] (Codec.list Codec.string)

            and! topics =
                Codec.defaultField "topics" (fun q -> q.Topics) [] (Codec.list Codec.string)

            and! text = Codec.optionalField "text" (fun q -> q.Text) Codec.string
            and! s = Codec.defaultField "statuses" (fun q -> q.Statuses) [] statuses

            and! limit =
                Codec.optionalField "limit" (fun q -> q.Limit) (Codec.int |> Codec.atLeast 1)

            and! stale = Codec.optionalField "stale" (fun q -> q.Stale) staleFilter

            return
                {
                    Scope = scope
                    Paths = paths
                    Topics = topics
                    Text = text
                    Statuses = s
                    Limit = limit
                    Stale = stale
                }
        }
        |> Codec.describe "Decisions whose anchors, path prefix, topics or words match."
        |> Codec.named "LedgerQuery"

    let settleParams: Codec<SettleParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: SettleParams) -> p.Decision) Codecs.decisionId

            and! answer = Codec.field "answer" (fun p -> p.Answer) Codecs.answer
            and! note = Codec.optionalField "note" (fun p -> p.Note) Codec.string

            and! revision =
                Codec.defaultField "draftRevision" (fun p -> p.DraftRevision) 0 (Codec.int |> Codec.atLeast 0)

            and! key = Codec.optionalField "key" (fun (p: SettleParams) -> p.Key) clientKey

            return
                {
                    Decision = decision
                    Answer = answer
                    Note = note
                    DraftRevision = revision
                    Key = key
                }
        }
        |> Codec.describe "A person settles an open decision."
        |> Codec.named "LedgerSettleParams"

    let setWhyParams: Codec<SetWhyParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: SetWhyParams) -> p.Decision) Codecs.decisionId

            and! text =
                Codec.field "text" (fun p -> p.Text) (Codec.string |> Codec.describe "Markdown.")

            and! key = Codec.optionalField "key" (fun (p: SetWhyParams) -> p.Key) clientKey

            return
                {
                    Decision = decision
                    Text = text
                    Key = key
                }
        }
        |> Codec.describe "A person writes why a decision was settled; it wins over every draft."
        |> Codec.named "LedgerSetWhyParams"

    let reopenParams: Codec<ReopenParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: ReopenParams) -> p.Decision) Codecs.decisionId

            and! reason = Codec.optionalField "reason" (fun p -> p.Reason) Codec.string
            and! key = Codec.optionalField "key" (fun (p: ReopenParams) -> p.Key) clientKey

            return
                {
                    Decision = decision
                    Reason = reason
                    Key = key
                }
        }
        |> Codec.describe "A person reopens a settled decision."
        |> Codec.named "LedgerReopenParams"

    let discardParams: Codec<DiscardParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: DiscardParams) -> p.Decision) Codecs.decisionId

            and! key = Codec.optionalField "key" (fun (p: DiscardParams) -> p.Key) clientKey

            return { Decision = decision; Key = key }
        }
        |> Codec.describe "A person discards a decision."
        |> Codec.named "LedgerDiscardParams"

    let supersedeParams: Codec<SupersedeParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: SupersedeParams) -> p.Decision) Codecs.decisionId

            and! by = Codec.field "by" (fun p -> p.By) Codecs.decisionId
            and! key = Codec.optionalField "key" (fun (p: SupersedeParams) -> p.Key) clientKey

            return
                {
                    Decision = decision
                    By = by
                    Key = key
                }
        }
        |> Codec.describe "A person records that another decision supersedes this one."
        |> Codec.named "LedgerSupersedeParams"

    let promoteParams: Codec<PromoteParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: PromoteParams) -> p.Decision) Codecs.decisionId

            and! repo =
                Codec.optionalField
                    "repo"
                    (fun p -> p.Repo)
                    (Codec.string
                     |> Codec.describe "The repository; the host's when absent (another is refused).")

            and! path =
                Codec.optionalField
                    "path"
                    (fun p -> p.Path)
                    (Codec.string
                     |> Codec.describe "A repo-relative path prefix; the whole repository when absent.")

            and! key = Codec.optionalField "key" (fun (p: PromoteParams) -> p.Key) clientKey

            return
                {
                    Decision = decision
                    Repo = repo
                    Path = path
                    Key = key
                }
        }
        |> Codec.describe "A person promotes a session decision to a repository."
        |> Codec.named "LedgerPromoteParams"

    let resolveConflictParams: Codec<ResolveConflictParams> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (p: ResolveConflictParams) -> p.Decision) Codecs.decisionId

            and! chosen =
                Codec.field
                    "chosen"
                    (fun p -> p.Chosen)
                    (Codecs.eventHash
                     |> Codec.describe "The candidate's settled event to put in force.")

            and! rejected =
                Codec.field
                    "rejected"
                    (fun p -> p.Rejected)
                    (Codec.list Codecs.eventHash
                     |> Codec.describe "Every other candidate's settled event.")

            and! key =
                Codec.optionalField "key" (fun (p: ResolveConflictParams) -> p.Key) clientKey

            return
                {
                    Decision = decision
                    Chosen = chosen
                    Rejected = rejected
                    Key = key
                }
        }
        |> Codec.describe "A person resolves a conflicted decision: one candidate in force, every other rejected."
        |> Codec.named "LedgerResolveConflictParams"

    let appended: Codec<Appended> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (a: Appended) -> a.Decision) Codecs.decisionId

            and! events =
                Codec.field "events" (fun a -> a.Events) (Codec.list Codecs.storedEvent)

            return { Decision = decision; Events = events }
        }
        |> Codec.describe "What a command appended to a decision."
        |> Codec.named "LedgerAppended"

    /// Events seen per decision: a decision's id and the sequence number of the last of its events seen
    /// (`ledger/subscribe`'s `after` and result).
    let position: Codec<Map<DecisionId, int64>> =
        Codec.stringMap (Codec.int64 |> Codec.atLeast 0L)
        |> Codec.map
            (fun seen -> seen |> Map.toSeq |> Seq.map (fun (id, sq) -> DecisionId id, sq) |> Map.ofSeq)
            (fun seen ->
                seen
                |> Map.toSeq
                |> Seq.map (fun (id: DecisionId, sq) -> id.Value, sq)
                |> Map.ofSeq)
        |> Codec.describe
            "Events seen per decision: each decision's id and the sequence number of the last of its events seen."
        |> Codec.named "LedgerPosition"

    let subscribeParams: Codec<SubscribeParams> =
        Codec.record {
            let! decision =
                Codec.optionalField "decision" (fun (p: SubscribeParams) -> p.Decision) Codecs.decisionId

            and! after = Codec.defaultField "after" (fun p -> p.After) Map.empty position
            return { Decision = decision; After = after }
        }
        |> Codec.describe "One decision's events, or every decision's, after a position: replayed, then live."
        |> Codec.named "LedgerSubscribeParams"

    /// `ledger/gitStatus` (T302g): where the history in git of each decision a subscription selects is now,
    /// by decision id (decisions none of whose history was ever in git are left out).
    let gitStatuses: Codec<Map<DecisionId, GitStatus>> =
        Codec.stringMap gitStatus
        |> Codec.map
            (fun statuses -> statuses |> Map.toSeq |> Seq.map (fun (id, s) -> DecisionId id, s) |> Map.ofSeq)
            (fun statuses ->
                statuses
                |> Map.toSeq
                |> Seq.map (fun (id: DecisionId, s) -> id.Value, s)
                |> Map.ofSeq)
        |> Codec.describe
            "Where each decision's history in the repository's git store is now, by decision id: sent when a subscription starts and whenever it changes."
        |> Codec.named "LedgerGitStatuses"

    let notice: Codec<LedgerNotice> =
        Codec.record {
            let! sq =
                Codec.field "seq" (fun (n: LedgerNotice) -> n.Seq) (Codec.int64 |> Codec.atLeast 1L)

            and! event = Codec.field "event" (fun n -> n.Event) Codecs.storedEvent
            return { Seq = sq; Event = event }
        }
        |> Codec.describe "A decision's stored event and its sequence number."
        |> Codec.named "LedgerNotice"

    /// `ledger/workspace`'s result (T303a).
    let workspace: Codec<LedgerWorkspace> =
        Codec.record {
            let! git = Codec.field "git" (fun (w: LedgerWorkspace) -> w.Git) Codec.bool
            and! branch = Codec.optionalField "branch" (fun w -> w.Branch) Codec.string
            and! head = Codec.optionalField "head" (fun w -> w.Head) Codec.string

            and! uncommitted =
                Codec.defaultField "uncommitted" (fun w -> w.Uncommitted) [] (Codec.list Codecs.decisionId)

            return
                {
                    Git = git
                    Branch = branch
                    Head = head
                    Uncommitted = uncommitted
                }
        }
        |> Codec.describe
            "The workspace as a decisions panel shows it: whether the host has a git store for it, the checked-out branch, HEAD, and the decisions whose files are not committed."
        |> Codec.named "LedgerWorkspace"
