namespace Lem.Ledger

open Lem.Contracts

/// `ledger/list` params: decisions in a scope or with a status (all of them when empty).
type ListParams =
    {
        Scope: Scope option
        Statuses: DecisionStatus list
    }

    override this.ToString() =
        "list " + (this.Scope |> Option.map string |> Option.defaultValue "all scopes")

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
        /// The repository: the host's (its project, `HostRepo.id`) when absent; another is refused
        /// (`NotPromotable`), since the host's agents see only its own repository's decisions.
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

/// The JSON of the `ledger/*` client protocol (spec §17).
[<RequireQualifiedAccess>]
module ProtocolCodecs =
    let private seq: Codec<int64> =
        Codec.int64
        |> Codec.atLeast 0L
        |> Codec.describe "A sequence number of a decision (0 before its first event)."

    let private statuses: Codec<DecisionStatus list> = Codec.list Codecs.status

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
            return { Scope = scope; Statuses = s }
        }
        |> Codec.describe "Which decisions to list: in a scope, with a status (all when left out)."
        |> Codec.named "LedgerListParams"

    let summary: Codec<DecisionSummary> =
        Codec.record {
            let! id = Codec.field "id" (fun (s: DecisionSummary) -> s.Id) Codecs.decisionId
            and! key = Codec.field "key" (fun s -> s.Key) Codecs.key
            and! question = Codec.field "question" (fun s -> s.Question) Codec.string
            and! scope = Codec.field "scope" (fun s -> s.Scope) Codecs.scope
            and! status = Codec.field "status" (fun s -> s.Status) Codecs.status
            and! sq = Codec.field "seq" (fun s -> s.Seq) seq
            and! why = Codec.optionalField "why" (fun s -> s.Why) Codecs.effectiveWhy

            return
                {
                    Id = id
                    Key = key
                    Question = question
                    Scope = scope
                    Status = status
                    Seq = sq
                    Why = why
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

            and! _ =
                Codec.optionalField "why" (fun s -> s.Decision |> Option.bind Decision.why) Codecs.effectiveWhy

            return
                {
                    Decision = decision
                    Seq = sq
                    Head = head
                }
        }
        |> Codec.describe "A decision's state, and its effective why with its source."
        |> Codec.named "DecisionView"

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

            return
                {
                    Scope = scope
                    Paths = paths
                    Topics = topics
                    Text = text
                    Statuses = s
                    Limit = limit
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

    let notice: Codec<LedgerNotice> =
        Codec.record {
            let! sq =
                Codec.field "seq" (fun (n: LedgerNotice) -> n.Seq) (Codec.int64 |> Codec.atLeast 1L)

            and! event = Codec.field "event" (fun n -> n.Event) Codecs.storedEvent
            return { Seq = sq; Event = event }
        }
        |> Codec.describe "A decision's stored event and its sequence number."
        |> Codec.named "LedgerNotice"
