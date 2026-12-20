namespace Lem.Ledger.Host

open System
open Lem.Contracts
open Lem.Machines
open Lem.Store
open Lem.Ledger

/// What changed a decision's place in its store's index.
[<RequireQualifiedAccess>]
type IndexChange =
    | Opened
    | Settled
    | Reopened
    | Discarded
    | Superseded
    | Promoted
    /// A conflict was resolved (T302c).
    | Resolved
    /// The event is in the workspace's git store (T302e): exported there, or read from it. Never a change of
    /// the decision's place: the projection does not read it; the git exporter does, so that an event once in
    /// git is never exported again (T302 D5: a file that disappeared is a loss to flag, not to restore).
    | InGit

    override this.ToString() =
        match this with
        | Opened -> "opened"
        | Settled -> "settled"
        | Reopened -> "reopened"
        | Discarded -> "discarded"
        | Superseded -> "superseded"
        | Promoted -> "promoted"
        | Resolved -> "resolved"
        | InGit -> "in-git"

/// One entry of a store's index stream (`ledger/<store>/index`): a decision opened, changed status or
/// was promoted, at an event of its stream (the entry's idempotency key is that event's `EventRef`), or
/// the event is in the git store (`InGit`, T302e: keyed `<stream>#<seq>/git`, with the event's hash).
/// Kept forever: add fields as optional, never change an old entry's JSON without a new schema version
/// and an upcaster (golden: tests/Lem.Ledger.Host.Tests/golden/index-events-v1.jsonl).
type IndexEntry =
    {
        Decision: DecisionId
        /// The sequence number of the event in the decision's stream.
        Seq: int64
        Change: IndexChange
        /// The decision's scope after the event.
        Scope: Scope
        /// The decision's status after the event.
        Status: DecisionStatus
        /// The event's hash, for `InGit` entries (written only when set).
        Hash: EventHash option
    }

    override this.ToString() =
        this.Decision.Value
        + "#"
        + string this.Seq
        + " "
        + string this.Change
        + " ("
        + string this.Status
        + ", "
        + string this.Scope
        + ")"

/// A decision as the projection holds it: its record, the sequence number it was folded to, and what
/// the indexes look it up by.
type DecisionEntry =
    {
        Record: DecisionRecord
        Seq: int64
        /// Lowercase words of its question, options and why.
        Words: Set<string>
        /// Lowercase topics (`Anchor.Topic`).
        Topics: Set<string>
        /// Paths of its current code spans (`Anchor.CodeSpan`), lost ones included.
        Paths: Set<string>
        /// Its path globs (`Anchor.PathGlob`).
        Globs: string list
    }

    override this.ToString() = string this.Record

/// The in-memory projection of a store's decisions (spec §12.6): every decision, and indexes by scope,
/// repository path prefix, code-span path, topic and word. Rebuilt from the index stream and the
/// decisions' streams when the store starts; never persisted.
type Projection =
    {
        Decisions: Map<DecisionId, DecisionEntry>
        ByScope: Map<Scope, Set<DecisionId>>
        /// Repository decisions by their path prefix.
        ByPrefix: Map<string, Set<DecisionId>>
        ByPath: Map<string, Set<DecisionId>>
        ByTopic: Map<string, Set<DecisionId>>
        ByWord: Map<string, Set<DecisionId>>
        /// The decisions with path globs.
        Globbed: Set<DecisionId>
        /// Older ids of a repository by its portable id (T302a: the workspace's absolute path, which
        /// decisions promoted before `.lem/repo.json` carry): repository scopes compare through them. Set by
        /// the host (`LedgerService.alias`), never written to an event.
        Aliases: Map<string, string>
        /// Where each decision's history in the workspace's git store is now (T302g: `GitSync.compare`, at each
        /// sync), for the decisions with events once in git. Never persisted: a start compares again.
        Git: Map<DecisionId, GitStatus>
    }

    override this.ToString() =
        "Projection(" + string this.Decisions.Count + " decisions)"

/// How a decision is checked for reuse (spec §12.6 `check`, before judgments): an exact key in a scope,
/// or the digest of a code span it is anchored to.
[<RequireQualifiedAccess>]
type CheckQuery =
    | Key of scope: Scope * key: Key
    | Digest of digest: string

    override this.ToString() =
        match this with
        | Key(scope, key) -> key.Value + " in " + string scope
        | Digest digest -> digest

/// The index stream's entries and the projection's pure functions.
[<RequireQualifiedAccess>]
module LedgerIndex =
    /// The index stream of a store: `ledger/<store>/index`.
    let stream (store: string) : StreamId = StreamId("ledger/" + store + "/index")

    /// The index entry's key: the event it records, `stream#seq`.
    let key (event: EventRef) : IdempotencyKey = IdempotencyKey(string event)

    /// An `InGit` entry's key (T302e): `<stream>#<seq>/git`.
    let gitKey (event: EventRef) : IdempotencyKey = IdempotencyKey(string event + "/git")

    /// What an event changes in the index, if anything.
    let change (event: DecisionEvent) : IndexChange option =
        match event with
        | DecisionEvent.Opened _ -> Some IndexChange.Opened
        | DecisionEvent.Settled _ -> Some IndexChange.Settled
        | DecisionEvent.Reopened _ -> Some IndexChange.Reopened
        | DecisionEvent.Discarded _ -> Some IndexChange.Discarded
        | DecisionEvent.Superseded _ -> Some IndexChange.Superseded
        | DecisionEvent.Promoted _ -> Some IndexChange.Promoted
        | DecisionEvent.ConflictResolved _ -> Some IndexChange.Resolved
        | DecisionEvent.OptionAppended _
        | DecisionEvent.CriterionAppended _
        | DecisionEvent.Suggested _
        | DecisionEvent.FindingAdded _
        | DecisionEvent.FindingSettled _
        | DecisionEvent.WhyDrafted _
        | DecisionEvent.WhySet _
        | DecisionEvent.Reanchored _
        | DecisionEvent.AnchorLost _ -> None

    let private changeCodec: Codec<IndexChange> =
        Codec.enum
            [
                IndexChange.Opened, "opened"
                IndexChange.Settled, "settled"
                IndexChange.Reopened, "reopened"
                IndexChange.Discarded, "discarded"
                IndexChange.Superseded, "superseded"
                IndexChange.Promoted, "promoted"
                IndexChange.Resolved, "resolved"
                IndexChange.InGit, "in-git"
            ]

    /// `{"decision", "seq", "change", "scope", "status"}`, and `"hash"` when set (`InGit`).
    let entry: Codec<IndexEntry> =
        Codec.record {
            let! decision =
                Codec.field "decision" (fun (e: IndexEntry) -> e.Decision) Codecs.decisionId

            and! sq = Codec.field "seq" (fun e -> e.Seq) (Codec.int64 |> Codec.atLeast 1L)
            and! change = Codec.field "change" (fun e -> e.Change) changeCodec
            and! scope = Codec.field "scope" (fun e -> e.Scope) Codecs.scope
            and! status = Codec.field "status" (fun e -> e.Status) Codecs.status
            and! hash = Codec.optionalField "hash" (fun e -> e.Hash) Codecs.eventHash

            return
                {
                    Decision = decision
                    Seq = sq
                    Change = change
                    Scope = scope
                    Status = status
                    Hash = hash
                }
        }

    /// Version 1 of the index stream's schema.
    let schema: EventSchema<IndexEntry> = EventSchema.create entry

    // ---- The projection ---------------------------------------------------------------------------

    let empty: Projection =
        {
            Decisions = Map.empty
            ByScope = Map.empty
            ByPrefix = Map.empty
            ByPath = Map.empty
            ByTopic = Map.empty
            ByWord = Map.empty
            Globbed = Set.empty
            Aliases = Map.empty
            Git = Map.empty
        }

    /// The projection with `old` an alias of the repository id `id` (T302a): scopes in either match a
    /// query in either. An id is never an alias of another.
    let alias (old: string) (id: string) (projection: Projection) : Projection =
        if old = id then
            projection
        else
            { projection with
                Aliases = projection.Aliases |> Map.add old id
            }

    /// A repository id as scopes compare: the portable id an alias stands for, else itself.
    let private canonical (projection: Projection) (repo: string) : string =
        projection.Aliases |> Map.tryFind repo |> Option.defaultValue repo

    /// Whether two scopes are the same, repository ids compared through their aliases.
    let sameScope (projection: Projection) (a: Scope) (b: Scope) : bool =
        match a, b with
        | Scope.Repo a, Scope.Repo b -> canonical projection a.Repo = canonical projection b.Repo && a.Path = b.Path
        | _ -> a = b

    /// Words too common to retrieve by.
    let private stopWords =
        set
            [
                "the"
                "and"
                "for"
                "how"
                "should"
                "what"
                "which"
                "with"
                "this"
                "that"
                "are"
                "from"
                "not"
                "but"
                "use"
                "can"
                "our"
                "its"
            ]

    /// The lowercase words of a text, of three letters or digits or more, without stop words.
    let words (text: string) : Set<string> =
        let parts = ResizeArray<string>()
        let current = Text.StringBuilder()

        let flush () =
            if current.Length >= 3 then
                let word = current.ToString()

                if not (stopWords.Contains word) then
                    parts.Add word

            current.Clear() |> ignore

        for c in text do
            if Char.IsLetterOrDigit c then
                current.Append(Char.ToLowerInvariant c) |> ignore
            else
                flush ()

        flush ()
        Set.ofSeq parts

    let private topicOf (topic: string) = topic.Trim().ToLowerInvariant()

    /// Whether a repo-relative path matches a glob: `**` matches any number of segments, `*` any
    /// characters of one segment, `?` one character.
    let globMatches (glob: string) (path: string) : bool =
        let rec segment (pattern: string) (p: int) (text: string) (t: int) : bool =
            if p = pattern.Length then
                t = text.Length
            else
                match pattern[p] with
                | '*' ->
                    segment pattern (p + 1) text t
                    || (t < text.Length && segment pattern p text (t + 1))
                | '?' -> t < text.Length && segment pattern (p + 1) text (t + 1)
                | c -> t < text.Length && text[t] = c && segment pattern (p + 1) text (t + 1)

        let rec segments (pattern: string list) (text: string list) : bool =
            match pattern, text with
            | [], [] -> true
            | [ "**" ], _ -> true
            | "**" :: rest, _ ->
                segments rest text
                || (match text with
                    | _ :: more -> segments pattern more
                    | [] -> false)
            | p :: ps, t :: ts -> segment p 0 t 0 && segments ps ts
            | _ -> false

        let split (value: string) =
            value.Split('/', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

        segments (split glob) (split path)

    /// The path prefixes a path is under, itself included: `src`, `src/billing`, `src/billing/a.fs`.
    let private prefixes (path: string) : string list =
        let segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries)

        [ for i in 1 .. segments.Length -> String.Join("/", segments, 0, i) ]

    /// A decision's entry: its record at a sequence number, and what it is looked up by.
    let entryOf (record: DecisionRecord) (seq: int64) : DecisionEntry =
        let anchors = record.Anchors

        let text =
            [
                yield record.Opening.Question
                for opt in record.Options -> opt.Title
                match Decision.why record with
                | Some why -> yield why.Text
                | None -> ()
            ]

        {
            Record = record
            Seq = seq
            Words = text |> List.map words |> Set.unionMany
            Topics =
                anchors
                |> List.choose (fun anchor ->
                    match anchor with
                    | Anchor.Topic topic -> Some(topicOf topic)
                    | _ -> None)
                |> Set.ofList
            Paths =
                anchors
                |> List.choose (fun anchor ->
                    match anchor with
                    | Anchor.CodeSpan(path, _, _) -> Some path
                    | _ -> None)
                |> Set.ofList
            Globs =
                anchors
                |> List.choose (fun anchor ->
                    match anchor with
                    | Anchor.PathGlob glob -> Some glob
                    | _ -> None)
        }

    let private addTo (key: 'K) (id: DecisionId) (index: Map<'K, Set<DecisionId>>) =
        index
        |> Map.change key (fun ids -> Some(Set.add id (Option.defaultValue Set.empty ids)))

    let private removeFrom (key: 'K) (id: DecisionId) (index: Map<'K, Set<DecisionId>>) =
        index
        |> Map.change key (fun ids ->
            match ids with
            | Some ids ->
                let rest = Set.remove id ids
                if rest.IsEmpty then None else Some rest
            | None -> None)

    let private prefixOf (entry: DecisionEntry) : string option =
        match entry.Record.Scope with
        | Scope.Repo { Path = Some path } -> Some path
        | _ -> None

    /// Adds a decision's keys to the indexes, or removes them.
    let private index (adding: bool) (entry: DecisionEntry) (projection: Projection) : Projection =
        let id = entry.Record.Id

        let fold (keys: 'K seq) (map: Map<'K, Set<DecisionId>>) =
            keys
            |> Seq.fold (fun m k -> if adding then addTo k id m else removeFrom k id m) map

        { projection with
            ByScope = projection.ByScope |> fold [ entry.Record.Scope ]
            ByPrefix = projection.ByPrefix |> fold (Option.toList (prefixOf entry))
            ByPath = projection.ByPath |> fold entry.Paths
            ByTopic = projection.ByTopic |> fold entry.Topics
            ByWord = projection.ByWord |> fold entry.Words
        }

    /// The projection with a decision's entry, unless it holds a later one.
    let upsert (entry: DecisionEntry) (projection: Projection) : Projection =
        let id = entry.Record.Id

        match projection.Decisions.TryFind id with
        | Some existing when existing.Seq >= entry.Seq -> projection
        | existing ->
            let cleared =
                match existing with
                | Some old -> index false old projection
                | None -> projection

            { index true entry cleared with
                Decisions = cleared.Decisions |> Map.add id entry
                Globbed =
                    if entry.Globs.IsEmpty then
                        Set.remove id cleared.Globbed
                    else
                        Set.add id cleared.Globbed
            }

    /// A decision's summary for lists, with where its history in git is now (`Projection.Git`).
    let summary (projection: Projection) (entry: DecisionEntry) : DecisionSummary =
        let record = entry.Record

        {
            Id = record.Id
            Key = record.Opening.Key
            Question = record.Opening.Question
            Scope = record.Scope
            Status = record.Status
            Seq = entry.Seq
            Why = Decision.why record
            Stale = record.Stale
            Lost = record.Lost
            Checks = []
            Conflict = record.Conflict
            Git = projection.Git.TryFind record.Id
        }

    let private lookup (index: Map<'K, Set<DecisionId>>) (key: 'K) : Set<DecisionId> =
        index.TryFind key |> Option.defaultValue Set.empty

    /// Whether one path prefix (`None`: the whole repository) is the other or above it: a decision
    /// scoped at `src` applies to `src/billing`, and one at `src/billing` is within `src`.
    let private related (a: string option) (b: string option) : bool =
        let under (prefix: string) (path: string) =
            path = prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal)

        match a, b with
        | None, _
        | _, None -> true
        | Some a, Some b -> under a b || under b a

    /// The decisions a scope concerns: the session's, or the repository's whose path prefix is related
    /// to the scope's (every decision for `None`); a repository's
    /// ids compare through their aliases (`alias`).
    let private inScope (projection: Projection) (scope: Scope option) : Set<DecisionId> =
        match scope with
        | None -> projection.Decisions |> Map.keys |> Set.ofSeq
        | Some(Scope.Session _ as session) -> lookup projection.ByScope session
        | Some(Scope.Repo wanted) ->
            projection.ByScope
            |> Seq.choose (fun pair ->
                match pair.Key with
                | Scope.Repo repo when
                    canonical projection repo.Repo = canonical projection wanted.Repo
                    && related repo.Path wanted.Path
                    ->
                    Some pair.Value
                | _ -> None)
            |> Set.unionMany

    /// The decisions anchored to a repo-relative path (by code span or glob), or whose path prefix
    /// covers it.
    let private byPath (projection: Projection) (path: string) : Set<DecisionId> =
        let globbed =
            projection.Globbed
            |> Set.filter (fun id -> projection.Decisions[id].Globs |> List.exists (fun g -> globMatches g path))

        Set.unionMany
            [
                lookup projection.ByPath path
                globbed
                prefixes path |> List.map (lookup projection.ByPrefix) |> Set.unionMany
            ]

    let private withStatus (statuses: DecisionStatus list) (entry: DecisionEntry) : bool =
        statuses.IsEmpty || List.contains entry.Record.Status statuses

    /// Whether a decision passes a stale filter (`None`: every decision).
    let private withStale (stale: bool option) (entry: DecisionEntry) : bool =
        match stale with
        | Some wanted -> entry.Record.Stale = wanted
        | None -> true

    let private limited
        (projection: Projection)
        (limit: int option)
        (entries: DecisionEntry list)
        : DecisionSummary list =
        let entries =
            match limit with
            | Some limit -> List.truncate limit entries
            | None -> entries

        entries |> List.map (summary projection)

    /// The decisions a query selects, in id order: in its scope and with its statuses, anchored to or
    /// covering one of its paths (if any), with one of its topics (if any), and with all its words.
    let query (projection: Projection) (q: LedgerQuery) : DecisionList =
        let candidates = inScope projection q.Scope

        let pathed =
            if q.Paths.IsEmpty then
                candidates
            else
                q.Paths
                |> List.map (byPath projection)
                |> Set.unionMany
                |> Set.intersect candidates

        let topical =
            if q.Topics.IsEmpty then
                pathed
            else
                q.Topics
                |> List.map (topicOf >> lookup projection.ByTopic)
                |> Set.unionMany
                |> Set.intersect pathed

        let worded =
            match q.Text |> Option.map words with
            | Some ws when not ws.IsEmpty -> ws |> Seq.map (lookup projection.ByWord) |> Seq.fold Set.intersect topical
            | _ -> topical

        {
            Decisions =
                worded
                |> Seq.map (fun id -> projection.Decisions[id])
                |> Seq.filter (fun entry -> withStatus q.Statuses entry && withStale q.Stale entry)
                |> List.ofSeq
                |> limited projection q.Limit
        }

    /// How many results `relevant` gives when the query sets no limit.
    let DefaultRelevant = 20

    /// The decisions relevant to a query (spec §12.6, before judgments), best first: in its scope and
    /// with its statuses (and stale or not, when it asks), scored by the paths they are anchored to or
    /// cover (3 each), the topics they share (2 each) and the words they share (1 each); stale ones after
    /// the others (T301i). With no paths, topics or words, every decision in scope, in id order, stale ones
    /// last.
    let relevant (projection: Projection) (q: LedgerQuery) : DecisionList =
        let candidates =
            inScope projection q.Scope
            |> Seq.map (fun id -> projection.Decisions[id])
            |> Seq.filter (fun entry -> withStatus q.Statuses entry && withStale q.Stale entry)
            |> List.ofSeq

        let wanted = q.Text |> Option.map words |> Option.defaultValue Set.empty
        let topics = q.Topics |> List.map topicOf |> Set.ofList
        let paths = q.Paths |> List.map (byPath projection)

        let score (entry: DecisionEntry) =
            let id = entry.Record.Id

            3 * (paths |> List.filter (Set.contains id) |> List.length)
            + 2 * (Set.intersect topics entry.Topics).Count
            + (Set.intersect wanted entry.Words).Count

        let ranked =
            if wanted.IsEmpty && topics.IsEmpty && paths.IsEmpty then
                candidates |> List.sortBy (fun entry -> entry.Record.Stale, entry.Record.Id)
            else
                candidates
                |> List.map (fun entry -> entry, score entry)
                |> List.filter (fun (_, s) -> s > 0)
                |> List.sortBy (fun (entry, s) -> entry.Record.Stale, -s, entry.Record.Id)
                |> List.map fst

        {
            Decisions = ranked |> limited projection (Some(Option.defaultValue DefaultRelevant q.Limit))
        }

    /// The settled decisions that answer a check (spec §12.6, before judgments), in id order: those
    /// opened with the key whose scope is the check's now, or with a current code span (not lost) with the
    /// digest. Stale ones are flagged (`DecisionSummary.Stale`), not left out. A conflicted decision (T302f)
    /// is one too, with its candidates (`DecisionSummary.Conflict`) and no answer: nothing binds until a person
    /// resolves it. A decision whose history is only on another branch (`GitStatus.Elsewhere`, T302g) answers
    /// nothing here: it is left out.
    let check (projection: Projection) (q: CheckQuery) : DecisionList =
        let matches (entry: DecisionEntry) =
            let record = entry.Record

            (record.Status = DecisionStatus.Settled
             || record.Status = DecisionStatus.Conflicted)
            && projection.Git.TryFind record.Id <> Some GitStatus.Elsewhere
            && (match q with
                | CheckQuery.Key(scope, key) -> record.Opening.Key = key && sameScope projection record.Scope scope
                | CheckQuery.Digest digest ->
                    record.Anchors
                    |> List.exists (fun anchor ->
                        match anchor with
                        | Anchor.CodeSpan(_, _, d) -> d = digest && not (List.contains anchor record.Lost)
                        | _ -> false))

        {
            Decisions =
                projection.Decisions
                |> Map.values
                |> Seq.filter matches
                |> Seq.map (summary projection)
                |> List.ofSeq
        }

    /// The decisions with a current code span (lost or not) in a repo-relative path, in id order.
    let anchoredAt (projection: Projection) (path: string) : DecisionRecord list =
        lookup projection.ByPath path
        |> Seq.map (fun id -> projection.Decisions[id].Record)
        |> List.ofSeq

    /// The decisions with a code span (lost or not), in id order.
    let anchored (projection: Projection) : DecisionRecord list =
        projection.ByPath
        |> Map.values
        |> Set.unionMany
        |> Seq.map (fun id -> projection.Decisions[id].Record)
        |> List.ofSeq
