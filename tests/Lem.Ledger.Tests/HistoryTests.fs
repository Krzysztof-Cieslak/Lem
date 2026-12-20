/// A decision's causal history (T302c): heads, a deterministic topological order, ancestors and
/// concurrent settlements; forks whose settlements differ are `Conflicted` until a person resolves them,
/// the same answer merges, and every order the history is folded in gives the same status, answer,
/// candidates and heads.
module Lem.Ledger.Tests.HistoryTests

open Expecto
open FsCheck
open FsCheck.FSharp
open Lem.Contracts
open Lem.Ledger
open Lem.Ledger.Tests.Support

let private id = idOf request

let private stream = Decision.streamName "local" id

let private settle (user: UserId) (time: int) (key: string) =
    command (person user) id (at time) (LedgerOp.Settle(Answer.Choose(Key key), None, 0))

/// The opening's events and state, then a branch's events from there.
let private opened () =
    let state, events, _ =
        run Decision.initial [ command agent id (at 0) (LedgerOp.Open request) ]

    state, events

let private branch (state: DecisionState) (commands: LedgerCommand list) =
    let _, events, _ = run state commands
    events

let private decision (state: DecisionState) =
    match state.Decision with
    | Some decision -> decision
    | None -> failtest "not opened"

/// Alice settles a and Bob settles b apart, after the opening: the events of each, and the merge.
let private fork () =
    let start, opening = opened ()
    let left = branch start [ settle alice 1 "a" ]
    let right = branch start [ settle bob 2 "b" ]
    opening, left, right, Decision.replay (opening @ left @ right)

/// The settlement-related parts of a state: what any order of the same history must agree on (its
/// status, answer, candidates and heads). Which of two settlements with the same answer stays in force,
/// with its `By` and `Note`, and the sequence numbers (`SettledSeq`, a candidate's `Seq`) follow the order.
let private outcome (state: DecisionState) =
    let d = decision state

    let candidates =
        d.Conflict
        |> List.map (fun c -> c.Event, c.Settlement.Answer, c.Settlement.By)
        |> Set.ofList

    d.Status, d.Settlement |> Option.map _.Answer, candidates, Set.ofList state.Heads

/// The events in a random topological order: each step takes a ready event chosen by the next seed.
let private shuffled (seeds: int list) (events: StoredEvent list) : StoredEvent list =
    let known = events |> List.map _.Hash |> Set.ofList
    let mutable pending = events
    let mutable placed = Set.empty
    let mutable order = []
    let mutable seeds = seeds

    while not pending.IsEmpty do
        let ready =
            pending
            |> List.filter (fun e -> e.Parents |> List.forall (fun p -> placed.Contains p || not (known.Contains p)))

        let seed =
            match seeds with
            | s :: rest ->
                seeds <- rest
                abs s
            | [] -> 0

        let next = ready[seed % ready.Length]
        order <- next :: order
        placed <- placed.Add next.Hash
        pending <- pending |> List.filter (fun e -> e.Hash <> next.Hash)

    List.rev order

let private personOnly (event: DecisionEvent) =
    match event with
    | DecisionEvent.Settled _
    | DecisionEvent.Reopened _
    | DecisionEvent.Discarded _
    | DecisionEvent.Superseded _
    | DecisionEvent.Promoted _
    | DecisionEvent.WhySet _
    | DecisionEvent.ConflictResolved _ -> true
    | _ -> false

let private isConflicted (state: DecisionState) =
    (decision state).Status = DecisionStatus.Conflicted

let private resolutions (forked: Forked) =
    forked.Events
    |> List.filter (fun e ->
        match e.Event with
        | DecisionEvent.ConflictResolved _ -> true
        | _ -> false)
    |> List.length

/// A fork that conflicts is resolved once, and settled, if a person is among its resolvers, and stays
/// conflicted otherwise; a fork that does not conflict is never resolved.
let private resolvesWhenItCan (fork: Fork) (forked: Forked) =
    if isConflicted forked.Merged then
        if fork.Resolvers |> List.exists (fst >> Decision.isPerson) then
            let d = decision forked.State

            resolutions forked = 1
            && d.Status = DecisionStatus.Settled
            && d.Conflict.IsEmpty
        else
            resolutions forked = 0 && isConflicted forked.State
    else
        resolutions forked = 0

/// Forks of a decision's code spans (T302h, G2): two clones follow the same code apart.
module private AnchorForks =
    let private digest (c: string) = "sha256:" + String.replicate 64 c
    let spanA = Anchor.CodeSpan("src/a.fs", { Start = 10; End = 12 }, digest "a")
    let spanB = Anchor.CodeSpan("src/b.fs", { Start = 1; End = 2 }, digest "b")

    let anchored =
        { request with
            Key = Key "anchored"
            Anchors = [ spanA; Anchor.Topic "billing"; spanB ]
        }

    let decision = idOf anchored

    /// A command as the host's anchoring reactor sends it.
    let reactor (time: int) (op: LedgerOp) =
        { command (Actor.Agent Decision.Anchorer) decision (at time) op with
            By = "system"
        }

    let byPerson (user: UserId) (time: int) (op: LedgerOp) =
        command (person user) decision (at time) op

    /// A span moved by `offset` lines.
    let shifted (offset: int) (anchor: Anchor) =
        match anchor with
        | Anchor.CodeSpan(path, span, d) ->
            Anchor.CodeSpan(
                path,
                {
                    Start = span.Start + offset
                    End = span.End + offset
                },
                d
            )
        | other -> other

    /// What a step does, to the span of `slot` (0: a.fs, 1: b.fs) as the branch's state has it now.
    let commandOf (state: DecisionState) (time: int) (kind: int, slot: int, offset: int) : LedgerCommand option =
        match state.Decision with
        | None -> None
        | Some d ->
            let path = if slot = 0 then "src/a.fs" else "src/b.fs"

            let current =
                d.Anchors
                |> List.tryFind (fun a ->
                    match a with
                    | Anchor.CodeSpan(p, _, _) -> p = path
                    | _ -> false)

            let offset = if offset = 0 then 1 else offset

            match kind, current with
            | 0, Some a -> Some(reactor time (LedgerOp.Reanchor [ shifted offset a ]))
            | 1, Some a -> Some(reactor time (LedgerOp.LoseAnchor a))
            | 2, Some a -> Some(byPerson alice time (LedgerOp.Reanchor [ shifted offset a ]))
            | 3, _ -> Some(byPerson bob time (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0)))
            | 4, _ -> Some(byPerson alice time (LedgerOp.Reopen None))
            | _ -> None

    /// Runs steps from a state, a second apart from `from`: refused ones change nothing.
    let steps (state: DecisionState) (from: int) (intents: (int * int * int) list) =
        intents
        |> List.indexed
        |> List.fold
            (fun (state, events) (i, intent) ->
                match commandOf state (from + i) intent with
                | None -> state, events
                | Some c ->
                    match Decision.handle state c with
                    | Ok stored -> List.fold Decision.evolve state stored, events @ stored
                    | Error _ -> state, events)
            (state, [])

    let private intent =
        Gen.zip3
            (Gen.frequency
                [
                    4, Gen.constant 0
                    3, Gen.constant 1
                    2, Gen.constant 2
                    1, Gen.constant 3
                    1, Gen.constant 4
                ])
            (Gen.choose (0, 1))
            (Gen.choose (-3, 5))

    /// A prefix, two branches and steps after their merge.
    let fork =
        gen {
            let! prefix = Gen.listOfLength 3 intent |> Gen.map (List.truncate 3)
            let! left = Gen.choose (0, 6) |> Gen.bind (fun n -> Gen.listOfLength n intent)
            let! right = Gen.choose (0, 6) |> Gen.bind (fun n -> Gen.listOfLength n intent)
            let! after = Gen.choose (0, 3) |> Gen.bind (fun n -> Gen.listOfLength n intent)
            return prefix, left, right, after
        }

    /// The opening and a person's settlement, then the prefix; the branches apart from there, the right's
    /// folded after the left's; then the steps after the merge. Every stored event, and the merged state.
    let run (prefix, left, right, after) : StoredEvent list * DecisionState =
        let opened, openedEvents, _ =
            Lem.Ledger.Tests.Support.run
                Decision.initial
                [
                    command agent decision (at 0) (LedgerOp.Open anchored)
                    byPerson alice 1 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                ]

        let start, prefixEvents = steps opened 10 prefix
        let leftState, leftEvents = steps start 100 left
        let _, rightEvents = steps start 1000 right
        let merged = List.fold Decision.evolve leftState rightEvents
        let final, afterEvents = steps merged 2000 after
        openedEvents @ prefixEvents @ leftEvents @ rightEvents @ afterEvents, final

/// What any order of a history must agree on about code spans: the anchors, the lost ones, staleness.
let private anchorsOf (state: DecisionState) =
    let d = decision state
    d.Anchors, d.Lost, d.Stale

[<Tests>]
let tests =
    testList
        "History"
        [
            test "heads, ancestors and a deterministic topological order" {
                let opening, left, right, _ = fork ()
                let all = opening @ left @ right
                let l, r = List.head left, List.head right

                Expect.equal (History.heads all) (List.sortBy _.Value [ l.Hash; r.Hash ]) "both settlements"
                Expect.equal (History.heads opening) [ (List.last opening).Hash ] "a chain's last event"

                Expect.equal
                    (History.ancestors all r.Hash)
                    (opening |> List.map _.Hash |> Set.ofList)
                    "the opening's events"

                Expect.isFalse ((History.ancestors all r.Hash).Contains l.Hash) "concurrent"

                let order = History.topological all
                Expect.equal (History.topological (List.rev all)) order "the same from any order"
                Expect.equal (History.topological (all @ all)) order "each event once"
                Expect.equal order all "earliest first among those ready"

                Expect.equal
                    (History.concurrentSettlements all |> List.map _.Hash)
                    [ l.Hash; r.Hash ]
                    "both settlements are latest"
            }

            test "concurrent settlements with different answers conflict, in either order" {
                let opening, left, right, merged = fork ()
                let d = decision merged
                Expect.equal d.Status DecisionStatus.Conflicted "conflicted"
                Expect.isNone d.Settlement "nothing in force"
                Expect.isNone d.SettledSeq "nothing to deliver"

                Expect.equal
                    (d.Conflict |> List.map (fun c -> c.Event, c.Settlement.Answer, c.Settlement.By))
                    [
                        (List.head left).Hash, Answer.Choose(Key "a"), alice
                        (List.head right).Hash, Answer.Choose(Key "b"), bob
                    ]
                    "the candidates"

                Expect.equal (outcome (Decision.replay (opening @ right @ left))) (outcome merged) "the other order"

                let before = Decision.replay (opening @ left)
                let after = Decision.evolve before (List.head right)
                Expect.isEmpty (Decision.react stream after (List.head right)) "no intent while conflicted"
            }

            test "while conflicted, people's and agents' other commands are refused" {
                let _, _, _, merged = fork ()

                for c in
                    [
                        settle alice 5 "a"
                        command (person alice) id (at 5) (LedgerOp.Reopen None)
                        command (person alice) id (at 5) LedgerOp.Discard
                        command (person alice) id (at 5) (LedgerOp.SetWhy "Because.")
                        command agent id (at 5) (LedgerOp.Suggest(Answer.Choose(Key "a"), "fast"))
                    ] do
                    Expect.equal (decideError merged c).Code "ledger.wrong-status" (string c.Op)
            }

            test "a person resolves a conflict naming every candidate; the resolution merges the heads" {
                let _, left, right, merged = fork ()
                let l, r = (List.head left).Hash, (List.head right).Hash

                let resolve actor chosen rejected =
                    command actor id (at 9) (LedgerOp.ResolveConflict(chosen, rejected))

                Expect.equal (decideError merged (resolve agent r [ l ])).Code "ledger.not-a-person" "an agent"
                Expect.equal (decideError merged (resolve (person alice) r [])).Code "ledger.invalid" "one left out"
                Expect.equal (decideError merged (resolve (person alice) r [ l; l ])).Code "ledger.invalid" "twice"

                let unknown = EventHash("sha256:" + String.replicate 64 "0")

                Expect.equal
                    (decideError merged (resolve (person alice) unknown [ l; r ])).Code
                    "ledger.invalid"
                    "not a candidate"

                match Decision.handle merged (resolve (person alice) r [ l ]) with
                | Ok [ stored ] ->
                    Expect.equal stored.Parents merged.Heads "one event with both heads as parents"
                    Expect.equal stored.Parents.Length 2 "two parents"
                    Expect.equal stored.Event (DecisionEvent.ConflictResolved(r, [ l ], alice)) "the event"

                    let state = Decision.evolve merged stored
                    let d = decision state
                    Expect.equal d.Status DecisionStatus.Settled "settled again"
                    Expect.equal (d.Settlement |> Option.map _.By) (Some bob) "bob's settlement in force"
                    Expect.isEmpty d.Conflict "no conflict"
                    Expect.equal state.Heads [ stored.Hash ] "one head"
                    Expect.equal d.SettledSeq (Some state.Seq) "delivered at the resolution"

                    Expect.equal
                        (Decision.react stream state stored)
                        [ LedgerIntent.Deliver(request.Origin, { Stream = stream; Seq = state.Seq }) ]
                        "bob's settlement was never delivered: delivered now"

                    Expect.equal (Decision.recover stream state) (Decision.react stream state stored) "recovered alike"
                | other -> failtest (string other)

                // Alice's settlement was in force (and delivered) before Bob's arrived: choosing it delivers nothing.
                match Decision.handle merged (resolve (person bob) l [ r ]) with
                | Ok [ stored ] ->
                    let state = Decision.evolve merged stored
                    let d = decision state
                    Expect.equal stored.Event (DecisionEvent.ConflictResolved(l, [ r ], bob)) "the event"
                    Expect.equal (d.Settlement |> Option.map _.By) (Some alice) "alice's settlement in force"
                    Expect.equal d.SettledSeq (Some 5L) "where it was delivered"
                    Expect.isEmpty (Decision.react stream state stored) "no second delivery"
                | other -> failtest (string other)
            }

            test "the same answer merges: settled, the first settlement stays in force" {
                let start, opening = opened ()
                let left = branch start [ settle alice 1 "a" ]
                let right = branch start [ settle bob 2 "a" ]
                let before = Decision.replay (opening @ left)
                let state = Decision.evolve before (List.head right)
                let d = decision state
                Expect.equal d.Status DecisionStatus.Settled "settled"
                Expect.isEmpty d.Conflict "no conflict"
                Expect.equal (d.Settlement |> Option.map _.By) (Some alice) "alice's in force"
                Expect.equal d.SettledSeq (Some 5L) "delivered once"
                Expect.isEmpty (Decision.react stream state (List.head right)) "nothing new to deliver"
                Expect.equal state.Heads.Length 2 "two heads"

                // The next local event follows both heads.
                match Decision.handle state (command (person alice) id (at 9) (LedgerOp.SetWhy "Because.")) with
                | Ok [ stored ] ->
                    Expect.equal stored.Parents state.Heads "merges the heads"
                    Expect.equal (Decision.evolve state stored).Heads [ stored.Hash ] "one head again"
                | other -> failtest (string other)
            }

            test "a reopening on one branch leaves the other's settlement in force" {
                let start, opening = opened ()

                let left =
                    branch start [ settle alice 1 "a"; command (person alice) id (at 2) (LedgerOp.Reopen None) ]

                let right = branch start [ settle bob 3 "b" ]

                for events in [ opening @ left @ right; opening @ right @ left ] do
                    let d = decision (Decision.replay events)
                    Expect.equal d.Status DecisionStatus.Settled "settled"
                    Expect.equal (d.Settlement |> Option.map _.Answer) (Some(Answer.Choose(Key "b"))) "bob's"
            }

            test "a reopening that puts a concurrent settlement in force delivers it" {
                let start, opening = opened ()

                let left =
                    branch start [ settle alice 1 "a"; command (person alice) id (at 2) (LedgerOp.Reopen None) ]

                let right = branch start [ settle bob 3 "b" ]
                let settledA, reopened = List.head left, List.last left

                // Bob's settlement arrives while Alice's is in force: conflicted, nothing delivered.
                let conflicted = Decision.replay (opening @ [ settledA ] @ right)
                Expect.equal (decision conflicted).Status DecisionStatus.Conflicted "conflicted"
                Expect.isEmpty (Decision.react stream conflicted (List.head right)) "no intent while conflicted"

                // Alice's reopening follows: Bob's settlement is in force, and was never delivered.
                let state = Decision.evolve conflicted reopened
                let d = decision state
                Expect.equal d.Status DecisionStatus.Settled "settled"
                Expect.equal (d.Settlement |> Option.map _.By) (Some bob) "bob's in force"
                Expect.equal d.SettledSeq (Some state.Seq) "delivered at the reopening"

                Expect.equal
                    (Decision.react stream state reopened)
                    [ LedgerIntent.Deliver(request.Origin, { Stream = stream; Seq = state.Seq }) ]
                    "bob's settlement delivered"

                Expect.equal (Decision.recover stream state) (Decision.react stream state reopened) "recovered alike"
            }


            test "a conflicted state's JSON has its heads and candidates, and reads back" {
                let _, _, _, merged = fork ()

                match Codecs.state.Encode merged with
                | Json.Object members ->
                    Expect.isTrue (members |> List.exists (fun (name, _) -> name = "heads")) "heads"

                    match members |> List.tryFind (fun (name, _) -> name = "decision") with
                    | Some(_, Json.Object record) ->
                        Expect.isTrue (record |> List.exists (fun (name, _) -> name = "conflict")) "conflict"
                    | other -> failtest (string other)
                | other -> failtest (string other)

                Expect.equal (Codec.decode Codecs.state (Codecs.state.Encode merged)) (Ok merged) "round trip"

                Expect.equal
                    (Codec.decode ProtocolCodecs.view (ProtocolCodecs.view.Encode merged))
                    (Ok merged)
                    "the view"
            }

            testPropertyWithConfig
                config
                "every topological order folds to the same status, answer, candidates and heads"
            <| Prop.forAll (Arb.fromGen (Gen.zip Forks.fork (Gen.listOf (Gen.choose (0, 1000))))) (fun (f, seeds) ->
                let forked = Forks.run f
                let events = forked.Events
                let replayed = Decision.replay (History.topological events)

                Decision.replay events = forked.State
                && Decision.replay (History.topological (List.rev events)) = replayed
                && outcome (Decision.replay (shuffled seeds events)) = outcome forked.State)

            testPropertyWithConfig
                config
                "every topological order folds to the same anchors, lost spans and staleness (T302h, G2)"
            <| Prop.forAll
                (Arb.fromGen (Gen.zip AnchorForks.fork (Gen.listOf (Gen.choose (0, 1000)))))
                (fun (f, seeds) ->
                    let events, final = AnchorForks.run f
                    let expected = anchorsOf final

                    anchorsOf (Decision.replay events) = expected
                    && anchorsOf (Decision.replay (shuffled seeds events)) = expected
                    && anchorsOf (Decision.replay (History.topological (List.rev events))) = expected)

            test "the anchor forks reach concurrent anchor changes and losses" {
                let samples =
                    Gen.sampleWithSeed (Rnd 3028UL) 20 500 AnchorForks.fork
                    |> Array.map (fun f -> f, AnchorForks.run f)

                let anchorEvent (e: StoredEvent) =
                    match e.Event with
                    | DecisionEvent.Reanchored _
                    | DecisionEvent.AnchorLost _ -> true
                    | _ -> false

                let concurrent =
                    samples
                    |> Array.filter (fun ((_, left, right, _), (events, _)) ->
                        let after = events |> List.filter (fun e -> e.At >= at 100 && e.At < at 2000)

                        not left.IsEmpty
                        && not right.IsEmpty
                        && (after |> List.filter (fun e -> e.At < at 1000) |> List.exists anchorEvent)
                        && (after |> List.filter (fun e -> e.At >= at 1000) |> List.exists anchorEvent))
                    |> Array.length

                let stale =
                    samples
                    |> Array.filter (fun (_, (_, final)) -> (decision final).Stale)
                    |> Array.length

                Expect.isGreaterThan concurrent 100 "both branches change anchors in a fifth of the forks"
                Expect.isGreaterThan stale 100 "a fifth end stale"
            }

            test "a span lost on one branch and moved on another stays lost, in either order" {
                let opening, start = AnchorForks.run ([], [], [], [])
                let _, lost = AnchorForks.steps start 100 [ 1, 0, 0 ]
                let _, moved = AnchorForks.steps start 1000 [ 0, 0, 5 ]

                for order in [ opening @ lost @ moved; opening @ moved @ lost ] do
                    let d = decision (Decision.replay order)
                    Expect.equal d.Lost [ AnchorForks.spanA ] "lost where it was lost"
                    Expect.isTrue d.Stale "stale"
            }

            test "a person's reanchoring after a loss restores the span across a merge" {
                let opening, start = AnchorForks.run ([ 1, 0, 0 ], [], [], [])
                Expect.isTrue (decision start).Stale "lost in the prefix"
                let _, restored = AnchorForks.steps start 100 [ 2, 0, 10 ]
                let _, movedB = AnchorForks.steps start 1000 [ 0, 1, 3 ]

                for order in [ opening @ restored @ movedB; opening @ movedB @ restored ] do
                    let d = decision (Decision.replay order)
                    Expect.isEmpty d.Lost "restored"
                    Expect.isFalse d.Stale "not stale"

                    Expect.equal
                        (d.Anchors |> List.filter (fun a -> a <> Anchor.Topic "billing"))
                        [
                            AnchorForks.shifted 10 AnchorForks.spanA
                            AnchorForks.shifted 3 AnchorForks.spanB
                        ]
                        "both moves"
            }

            test "concurrent moves of a span: the one of the lower event hash" {
                let opening, start = AnchorForks.run ([], [], [], [])
                let _, left = AnchorForks.steps start 100 [ 0, 0, 5 ]
                let _, right = AnchorForks.steps start 1000 [ 0, 0, 8 ]
                let l, r = List.exactlyOne left, List.exactlyOne right

                let expected =
                    if l.Hash.Value < r.Hash.Value then
                        AnchorForks.shifted 5 AnchorForks.spanA
                    else
                        AnchorForks.shifted 8 AnchorForks.spanA

                for order in [ opening @ left @ right; opening @ right @ left ] do
                    let d = decision (Decision.replay order)
                    Expect.equal (List.head d.Anchors) expected "the lower hash's"
                    Expect.isEmpty d.Lost "not lost"
            }

            testPropertyWithConfig config "the role property covers ConflictResolved: only people resolve"
            <| Prop.forAll (Arb.fromGen Forks.fork) (fun f ->
                (Forks.run f).Outcomes
                |> List.forall (fun (command, outcome) ->
                    match outcome with
                    | Ok events when not (Decision.isPerson command.Actor) -> not (List.exists personOnly events)
                    | _ -> true))

            // A fork reaches a conflict only when both branches end with different settlements in force, and
            // is resolved only when a person is among its resolvers: about a third of the forks are. "One of
            // 20 forks is resolved" was not a property (it failed about once in 2,800 cases); this one holds
            // for every fork, and the coverage is checked on a fixed sample below.
            testPropertyWithConfig
                config
                "people do resolve forks: a conflicted fork ends resolved when a person is among its resolvers"
            <| Prop.forAll (Arb.fromGen Forks.fork) (fun f -> resolvesWhenItCan f (Forks.run f))

            test "the forks reach conflicts, and people resolve them" {
                let forks = Gen.sampleWithSeed (Rnd 302UL) 50 1000 Forks.fork |> Array.map Forks.run

                let conflicted =
                    forks |> Array.filter (fun f -> isConflicted f.Merged) |> Array.length

                let resolved = forks |> Array.filter (fun f -> resolutions f > 0) |> Array.length
                Expect.isGreaterThan conflicted 250 "at least a quarter of the forks conflict"
                Expect.isGreaterThan resolved 200 "at least a fifth of the forks are resolved"
            }

            // CI's counterexample (osx-arm64, Release), its first fork: the left branch's reopening leaves the
            // right's settlement in force, so there is no conflict and nothing for the people to resolve.
            test "a fork whose left branch reopens is settled by the right's settlement, with nothing to resolve" {
                let system = person (UserId "system")
                let c actor (time: int) op = command actor id (at time) op
                let src = LedgerOp.Promote { Repo = "r1"; Path = Some "src" }

                let f: Fork =
                    {
                        Prefix =
                            [
                                c agent 0 (LedgerOp.Open request)
                                c agent 1 (LedgerOp.Suggest(Answer.Text "later", "seems best"))
                                c (person alice) 2 src
                            ]
                        Left =
                            [
                                c (person bob) 100 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                                c agent 101 (LedgerOp.Settle(Answer.Confirm true, None, 0))
                                c
                                    system
                                    102
                                    (LedgerOp.AppendOption
                                        {
                                            Key = Key "c"
                                            Title = "Option c"
                                            Body = None
                                            Preview = None
                                        })
                                c (person bob) 103 src
                                c system 104 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 0))
                                c agent 105 (LedgerOp.Reopen(Some "new data"))
                                c (person alice) 106 (LedgerOp.Reopen(Some "new data"))
                                c (person bob) 107 (LedgerOp.Settle(Answer.Choose(Key "a"), None, 3))
                            ]
                        Right = [ settle alice 1000 "b" ]
                        Resolvers = [ person alice, 0; person bob, 1 ]
                    }

                let forked = Forks.run f
                let merged = decision forked.Merged
                Expect.equal merged.Status DecisionStatus.Settled "settled"
                Expect.equal (merged.Settlement |> Option.map _.Answer) (Some(Answer.Choose(Key "b"))) "the right's"
                Expect.equal (resolutions forked) 0 "nothing resolved"

                Expect.isTrue
                    (forked.Outcomes
                     |> List.skip (f.Left.Length + f.Right.Length)
                     |> List.forall (snd >> Result.isError))
                    "the people's resolutions are refused"

                Expect.isTrue (resolvesWhenItCan f forked) "the property holds"
            }
        ]
