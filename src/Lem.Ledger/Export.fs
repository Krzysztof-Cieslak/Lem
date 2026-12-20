namespace Lem.Ledger

/// What a git store gets of a decision (spec §12.5, T302 D1): the longest prefix of its working chain
/// that ends at a trigger, byte for byte (the suggestions, drafts and findings inside it too), so the
/// events keep their hashes and parents. Triggers: `Settled`, `Reopened`, `Superseded`, `Discarded`,
/// `ConflictResolved`, a person's `WhySet`, and `Promoted` (a decision settled in its session and then
/// promoted has a settled history in the repository now). Only decisions whose current scope is a
/// repository with a portable id (`LedgerRepo.isPortable`) export, and only once their prefix holds a
/// settlement: a decision that was never settled exports nothing.
[<RequireQualifiedAccess>]
module Export =
    /// Whether an event ends a prefix that may be exported.
    let isTrigger (stored: StoredEvent) : bool =
        match stored.Event with
        | DecisionEvent.Settled _
        | DecisionEvent.Reopened _
        | DecisionEvent.Superseded _
        | DecisionEvent.Discarded _
        | DecisionEvent.ConflictResolved _
        | DecisionEvent.Promoted _ -> true
        | DecisionEvent.WhySet why -> Decision.isPersonId why.By.Value && Decision.isPersonId stored.By
        | _ -> false

    /// The repository scopes a chain names: where it opened and where it was promoted to.
    let private repoScopes (chain: StoredEvent list) : RepoScope list =
        chain
        |> List.choose (fun stored ->
            match stored.Event with
            | DecisionEvent.Opened { Scope = Scope.Repo repo }
            | DecisionEvent.Promoted(Scope.Repo repo) -> Some repo
            | _ -> None)

    /// The events of one decision's chain (the working store's, in order) a git store gets: the longest
    /// prefix that ends at a trigger, unchanged; none for a decision that is not in a portable repository
    /// scope now or was never settled. Refused (`Error`) when the chain names a path-shaped repository
    /// (an id from before T302a: copying it would leak a local path), or holds events of several decisions.
    let exportable (chain: StoredEvent list) : Result<StoredEvent list, string> =
        match chain |> List.map _.Decision |> List.distinct with
        | [] -> Ok []
        | _ :: _ :: _ -> Error "the events are of several decisions, not one decision's chain"
        | [ decision ] ->
            match (Decision.replay chain).Decision with
            | None
            | Some { Scope = Scope.Session _ } -> Ok []
            | Some { Scope = Scope.Repo current } ->
                match repoScopes chain |> List.tryFind (fun repo -> LedgerRepo.isPathShaped repo.Repo) with
                | Some repo ->
                    Error(
                        decision.Value
                        + " names the repository "
                        + repo.Repo
                        + ", a path: it is never exported (spec §12.3)"
                    )
                | None when not (LedgerRepo.isPortable current.Repo) -> Ok []
                | None ->
                    let prefix =
                        match chain |> List.tryFindIndexBack isTrigger with
                        | Some last -> List.take (last + 1) chain
                        | None -> []

                    let settled =
                        prefix
                        |> List.exists (fun stored ->
                            match stored.Event with
                            | DecisionEvent.Settled _ -> true
                            | _ -> false)

                    // The prefix ends in the repository scope: a trigger before a promotion is followed
                    // by the promotion, itself a trigger.
                    match (Decision.replay prefix).Decision with
                    | Some { Scope = Scope.Repo _ } when settled -> Ok prefix
                    | _ -> Ok []
