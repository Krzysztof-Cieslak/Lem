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
