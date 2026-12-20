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
