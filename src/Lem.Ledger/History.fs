namespace Lem.Ledger

/// A decision's causal history (spec §12.5, T302c): stored events name their parents, so a decision's
/// events form a DAG. The working store keeps a chain until a fork is imported (a git merge of clones
/// that changed the decision apart); local events then follow every head, which merges the branches.
/// The fold keeps its own `DecisionHistory` (`DecisionHistory.Latest`); the functions over a whole list of
/// events (`heads`, `topological`, `concurrentSettlements`) are for readers of a stream, such as the git
/// import of T302f, and the tests.
[<RequireQualifiedAccess>]
module History =
    /// The history of no events.
    let empty: DecisionHistory = DecisionHistory.Empty

    /// Each event's parents, by its hash.
    let graph (events: StoredEvent list) : Map<EventHash, EventHash list> =
        events |> List.fold (fun graph e -> Map.add e.Hash e.Parents graph) Map.empty

    /// The ancestors of an event in a graph of parents (`graph`): the events it follows, itself left out.
    /// Parents the graph does not hold are ancestors, but their own parents are unknown.
    let ancestorsIn (parents: Map<EventHash, EventHash list>) (hash: EventHash) : Set<EventHash> =
        let mutable seen = Set.empty
        let mutable pending = parents.TryFind hash |> Option.defaultValue []

        while not pending.IsEmpty do
            let next = pending.Head
            pending <- pending.Tail

            if not (seen.Contains next) then
                seen <- seen.Add next
                pending <- (parents.TryFind next |> Option.defaultValue []) @ pending

        seen

    /// The ancestors of an event among `events`.
    let ancestors (events: StoredEvent list) (hash: EventHash) : Set<EventHash> = ancestorsIn (graph events) hash

    /// The events no other of `events` names as a parent, by hash: what the next local event follows.
    let heads (events: StoredEvent list) : EventHash list =
        let named = events |> List.collect _.Parents |> Set.ofList

        events
        |> List.map _.Hash
        |> List.distinct
        |> List.filter (fun hash -> not (named.Contains hash))
        |> List.sortBy _.Value

    /// `events` in a deterministic topological order: each after its parents (parents not among them
    /// count as there already), and among those ready, the earliest (`At`, then hash) first. The same
    /// events in any order give the same list; each hash once. Events whose parents never come (a cycle,
    /// which sound hashes cannot make) end the list, in the same order.
    let topological (events: StoredEvent list) : StoredEvent list =
        let byHash =
            events
            |> List.fold
                (fun known (e: StoredEvent) ->
                    if Map.containsKey e.Hash known then
                        known
                    else
                        Map.add e.Hash e known)
                Map.empty

        let mutable pending =
            byHash
            |> Map.toList
            |> List.map snd
            |> List.sortBy (fun e -> e.At, e.Hash.Value)

        let mutable placed = Set.empty
        let mutable ordered = []
        let mutable going = true

        while going do
            let ready (e: StoredEvent) =
                e.Parents
                |> List.forall (fun p -> placed.Contains p || not (byHash.ContainsKey p))

            match pending |> List.tryFind ready with
            | Some next ->
                ordered <- next :: ordered
                placed <- placed.Add next.Hash
                pending <- pending |> List.filter (fun e -> e.Hash <> next.Hash)
            | None -> going <- false

        List.rev ordered @ pending

    /// Whether stored events can be one decision's: not empty, of one decision, of a schema version this
    /// host reads, each hash its event's, each event once, and each event after those of its parents that
    /// are among them (a topological order, `topological`). The decision.
    let check (events: StoredEvent list) : Result<DecisionId, string> =
        match events with
        | [] -> Error "no events"
        | first :: _ ->
            let ordered =
                events
                |> List.fold
                    (fun (ok, seen: Set<EventHash>) e ->
                        let later =
                            e.Parents
                            |> List.exists (fun p ->
                                not (seen.Contains p) && events |> List.exists (fun x -> x.Hash = p))

                        ok && not later, seen.Add e.Hash)
                    (true, Set.empty)
                |> fst

            match events |> List.tryFind (fun e -> e.Decision <> first.Decision) with
            | Some other -> Error("events of " + first.Decision.Value + " and " + other.Decision.Value)
            | None ->
                match events |> List.tryFind (fun e -> e.SchemaVersion > Codecs.SchemaVersion) with
                | Some e -> Error("schema version " + string e.SchemaVersion + " of " + e.Hash.Value)
                | None ->
                    match events |> List.tryFind (Hash.verify >> not) with
                    | Some e -> Error(e.Hash.Value + " is not the hash of its event")
                    | None when (events |> List.distinctBy _.Hash).Length <> events.Length ->
                        Error "an event comes twice"
                    | None when not ordered -> Error "an event comes before one of its parents"
                    | None -> Ok first.Decision

    /// Why the events a decision lacks cannot follow the events it has (`known`), if they cannot: each
    /// event's parents are known or among the events before it, and only a new decision's opening has
    /// none. An unknown parent (another writer's events must come first) or a second history of the
    /// decision is a conflict (T302c: a fork whose parents are known is accepted).
    let unknownParent (known: Set<EventHash>) (fresh: StoredEvent list) : string option =
        fresh
        |> List.fold
            (fun (found: string option, seen: Set<EventHash>) e ->
                match found with
                | Some _ -> found, seen
                | None ->
                    match e.Parents |> List.tryFind (fun p -> not (seen.Contains p)) with
                    | Some p -> Some("the parent " + p.Value + " of " + e.Hash.Value + " is unknown"), seen
                    | None when e.Parents.IsEmpty && not seen.IsEmpty ->
                        Some(e.Hash.Value + " has no parents: another history of the decision"), seen
                    | None -> None, seen.Add e.Hash)
            (None, known)
        |> fst

    /// Whether an event changes which settlement is in force: `Settled`, `Reopened` or `ConflictResolved`.
    let changesSettlement (event: DecisionEvent) : bool =
        match event with
        | DecisionEvent.Settled _
        | DecisionEvent.Reopened _
        | DecisionEvent.ConflictResolved _ -> true
        | _ -> false

    /// The `Settled` events of a decision's events that no other settlement, reopening or resolution
    /// follows, in the order given: two or more of them with different answers make it `Conflicted`.
    let concurrentSettlements (events: StoredEvent list) : StoredEvent list =
        let parents = graph events
        let changing = events |> List.filter (fun e -> changesSettlement e.Event)

        let followed =
            changing |> List.map (fun e -> ancestorsIn parents e.Hash) |> Set.unionMany

        changing
        |> List.filter (fun e ->
            not (followed.Contains e.Hash)
            && (match e.Event with
                | DecisionEvent.Settled _ -> true
                | _ -> false))
