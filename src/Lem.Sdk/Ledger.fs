namespace Lem.Sdk

open System.Threading
open System.Threading.Tasks
open Lem.Ledger

/// Which decisions of a ledger store to read or watch (spec §12.5 `ScopeQuery`): those within a scope
/// (every decision when `None`), or one decision.
type ScopeQuery =
    {
        /// A session's decisions; a repository's (with a path prefix: the decisions scoped at it or
        /// below it). A decision's scope is its current one (where it was promoted to).
        Scope: Scope option
        /// Only this decision.
        Decision: DecisionId option
    }

    override this.ToString() =
        let scope = this.Scope |> Option.map string |> Option.defaultValue "every scope"

        match this.Decision with
        | Some decision -> decision.Value + " in " + scope
        | None -> scope

/// Where a reader of a ledger store is: how many events of each decision it has seen. Decisions it
/// has not seen start at 0.
type LedgerCursor =
    {
        Seen: Map<DecisionId, int64>
    }

    override this.ToString() =
        "cursor (" + string this.Seen.Count + " decisions)"

/// Events read from a ledger store, in order within each decision (decisions in id order), and the
/// cursor past them.
type LedgerPage =
    {
        /// Each stored event with its position in its decision's chain (1 for the first).
        Events: LedgerNotice list
        Cursor: LedgerCursor
    }

    override this.ToString() = string this.Events.Length + " events"

/// Why a ledger store did not append events.
[<RequireQualifiedAccess>]
type LedgerAppendError =
    /// The events are malformed: not one decision's, a hash that is not their members' hash, a schema
    /// version the store cannot read, an event twice, or an event before one of its parents.
    | Invalid of reason: string
    /// A new event's parent is not in the store (nor among the events before it), or a new event has no
    /// parents while the decision has events (another history of it): the events it follows must come
    /// first. `head` is the decision's last event in the store. A fork whose parents the store has is no
    /// conflict (T302c): the store keeps it, and the decision may become `Conflicted`.
    | Conflict of decision: DecisionId * head: EventHash option
    /// The store does not keep these events (a git store keeps only repositories' settled history).
    | Refused of reason: string

    override this.ToString() =
        match this with
        | Invalid reason -> "invalid: " + reason
        | Conflict(decision, head) ->
            "conflict: "
            + decision.Value
            + " has head "
            + (head |> Option.map _.Value |> Option.defaultValue "none")
        | Refused reason -> "refused: " + reason

/// A durable store of the decision ledger's stored events (spec §12.5 `LedgerStore`, §16.2 persistence):
/// the host's working store (`LedgerService.ledgerStore` in Lem.Ledger.Host) and the git store
/// (`lem.ledger.git`, T302) implement it. Events are content-addressed (`StoredEvent.Hash`) and keep
/// their causal parents, so a store copies them byte for byte. A store passes `LedgerStoreConformance`
/// (tests/Lem.Ledger.Host.Tests). A record of functions, data in and out, the cancellation token last.
type LedgerStore =
    {
        /// Names the store, e.g. `host`.
        Id: string
        /// Appends stored events of one decision, each after its parents (`History.topological`): events
        /// whose hash the store holds change nothing, and each of the rest must follow events the store
        /// holds or that come before it (forks too: the decision's history is a DAG, T302c). Returns the
        /// hashes of all the events given, now in the store.
        Append: StoredEvent list -> CancellationToken -> Task<Result<EventHash list, LedgerAppendError>>
        /// At most `max` events of the decisions the query selects, after the cursor: what the store has
        /// now (none at the head).
        Read: ScopeQuery -> LedgerCursor -> int -> CancellationToken -> Task<LedgerPage>
        /// As `Read`, but waits until there is at least one event after the cursor (in a decision the
        /// query selects now or comes to select: opened or promoted into its scope).
        Watch: ScopeQuery -> LedgerCursor -> int -> CancellationToken -> Task<LedgerPage>
    }

    override this.ToString() = "LedgerStore(" + this.Id + ")"

[<RequireQualifiedAccess>]
module ScopeQuery =
    /// Every decision.
    let all: ScopeQuery = { Scope = None; Decision = None }

    /// The decisions within a scope.
    let within (scope: Scope) : ScopeQuery = { Scope = Some scope; Decision = None }

    /// One decision.
    let decision (decision: DecisionId) : ScopeQuery =
        {
            Scope = None
            Decision = Some decision
        }

    /// Whether a path prefix (`None`: the whole repository) is `prefix` or below it.
    let private under (prefix: string option) (path: string option) : bool =
        match prefix, path with
        | None, _ -> true
        | Some _, None -> false
        | Some prefix, Some path -> path = prefix || path.StartsWith(prefix + "/", System.StringComparison.Ordinal)

    /// Whether the query selects a decision with this id and current scope. Repository ids compare exactly:
    /// a decision promoted before T302a (its repository the workspace's path, an alias the host's queries
    /// match through) is never selected by its repository's portable id, so a store never exports it.
    let selects (query: ScopeQuery) (decision: DecisionId) (scope: Scope) : bool =
        let byId =
            match query.Decision with
            | Some wanted -> wanted = decision
            | None -> true

        let byScope =
            match query.Scope, scope with
            | None, _ -> true
            | Some(Scope.Session wanted), Scope.Session session -> wanted = session
            | Some(Scope.Repo wanted), Scope.Repo repo -> wanted.Repo = repo.Repo && under wanted.Path repo.Path
            | Some _, _ -> false

        byId && byScope

[<RequireQualifiedAccess>]
module LedgerCursor =
    /// Before every event.
    let start: LedgerCursor = { Seen = Map.empty }

    /// How many events of a decision the cursor has seen.
    let position (decision: DecisionId) (cursor: LedgerCursor) : int64 =
        cursor.Seen |> Map.tryFind decision |> Option.defaultValue 0L

    /// The cursor past an event of a decision.
    let advance (decision: DecisionId) (seq: int64) (cursor: LedgerCursor) : LedgerCursor =
        if seq > position decision cursor then
            {
                Seen = cursor.Seen |> Map.add decision seq
            }
        else
            cursor

/// The contribution types of the ledger (spec §12.5, §16.2), for the host's catalog.
[<RequireQualifiedAccess>]
module LedgerStores =
    /// Where the ledger's events are kept besides the host's working store (the git store, T302).
    /// Privileged (spec §16.5: only extensions from host config or policy). Code, so in process only
    /// (native extensions).
    let contributionType: ContributionType<LedgerStore> =
        ContributionType.inProcess
            "ledger-store"
            "Keeps the decision ledger's stored events (spec §12.5 LedgerStore)."
            ContributionKind.Code
        |> ContributionType.privileged

    /// The ledger's contribution types, for the host's catalog (`Catalog.create`).
    let contributionTypes: ContributionTypeInfo list =
        [ ContributionType.info contributionType ]
