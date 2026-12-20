/// Builders and generators shared by the ledger tests.
module Lem.Ledger.Tests.Support

open System
open FsCheck
open FsCheck.FSharp
open Expecto
open Lem.Ledger

/// 300 tests per property; set PROPERTY_TESTS to run more.
let config =
    { FsCheckConfig.defaultConfig with
        maxTest =
            match Environment.GetEnvironmentVariable "PROPERTY_TESTS" with
            | null -> 300
            | count -> int count
    }

/// Microseconds: one second.
let second = 1_000_000L

let t0 = 1_800_000_000L * second

let at (n: int) = t0 + int64 n * second

let alice = UserId "user:alice"
let bob = UserId "user:bob"

/// An agent working for alice.
let agent = Actor.Agent "build"

let person (user: UserId) = Actor.Person user

/// The principal an actor's commands come from: a person's own, an agent's person's.
let principalOf (actor: Actor) =
    match actor with
    | Actor.Person user -> user.Value
    | Actor.Agent _ -> alice.Value

let optionA: Opt =
    {
        Key = Key "a"
        Title = "Retry with backoff"
        Body = Some "Exponential, capped at 30 s."
        Preview = Some "```diff\n+ retry 5\n```"
    }

let optionB: Opt =
    {
        Key = Key "b"
        Title = "Fail fast"
        Body = None
        Preview = None
    }

let latency: Criterion =
    {
        Key = Key "latency"
        Title = "Latency"
        Body = Some "p99 under 200 ms."
    }

/// A session decision with two options and a criterion, asked from a turn.
let request: OpenRequest =
    {
        Key = Key "retry-policy"
        Question = "How should billing retry failed charges?"
        Context = "Charges fail transiently about 1% of the time."
        Response = Response.OneOf
        Scope = Scope.Session "s1"
        Anchors = [ Anchor.PathGlob "src/billing/**"; Anchor.Topic "billing" ]
        Origin = Origin.Session("s1", Some "turn-3")
        Options = [ optionA; optionB ]
        Criteria = [ latency ]
    }

let idOf (request: OpenRequest) =
    Hash.decisionId request.Scope request.Key

let command (actor: Actor) (decision: DecisionId) (time: int64) (op: LedgerOp) : LedgerCommand =
    {
        Decision = decision
        Op = op
        Actor = actor
        By = principalOf actor
        At = time
    }

/// Runs commands from a state: refused ones change nothing. The state, every stored event, every outcome.
let run (state: DecisionState) (commands: LedgerCommand list) =
    commands
    |> List.fold
        (fun (state, events, outcomes) command ->
            match Decision.handle state command with
            | Ok stored ->
                List.fold Decision.evolve state stored, events @ stored, outcomes @ [ Ok(stored |> List.map _.Event) ]
            | Error e -> state, events, outcomes @ [ Error e ])
        (state, [], [])

let decideOk (state: DecisionState) (command: LedgerCommand) : DecisionEvent list * DecisionState =
    match Decision.handle state command with
    | Ok stored -> stored |> List.map _.Event, List.fold Decision.evolve state stored
    | Error e -> failtest ("refused: " + string e)

let decideError (state: DecisionState) (command: LedgerCommand) : LedgerError =
    match Decision.handle state command with
    | Ok stored -> failtest ("accepted: " + String.concat ", " (stored |> List.map (fun s -> string s.Event)))
    | Error e -> e

/// The state after commands that must all be accepted.
let through (state: DecisionState) (commands: LedgerCommand list) : DecisionState =
    commands |> List.fold (fun state command -> snd (decideOk state command)) state

/// Random scripts of commands to one decision, by agents and people, a second apart.
module Scripts =
    let private actor: Gen<Actor> =
        Gen.frequency
            [
                3, Gen.constant agent
                1, Gen.constant (Actor.Agent "review")
                3, Gen.constant (person alice)
                1, Gen.constant (person bob)
                // Tagged as people, but not `user:` principals: never people to the ledger.
                1, Gen.constant (person (UserId "agent:x"))
                1, Gen.constant (person (UserId "system"))
            ]

    let private key: Gen<Key> = Gen.elements [ Key "a"; Key "b"; Key "c" ]

    let private answer: Gen<Answer> =
        Gen.oneof
            [
                key |> Gen.map Answer.Choose
                Gen.constant (Answer.ChooseMany [ Key "a" ])
                Gen.constant (Answer.Text "later")
                Gen.constant (Answer.Confirm true)
            ]

    let private findingId: Gen<FindingId> =
        Gen.elements [ FindingId "f0"; FindingId "f1"; FindingId "f2" ]

    let private op (by: Actor) : Gen<LedgerOp> =
        Gen.frequency
            [
                2,
                findingId
                |> Gen.map (fun id ->
                    LedgerOp.AddFinding
                        {
                            Id = id
                            Text = "Found " + id.Value
                            Evidence = []
                            Option = None
                            Criterion = None
                            By = by
                        })
                3,
                Gen.map2
                    (fun id status -> LedgerOp.SettleFinding(id, status))
                    findingId
                    (Gen.elements [ FindingStatus.Confirmed; FindingStatus.Refuted; FindingStatus.Withdrawn ])
                1, Gen.constant (LedgerOp.Open request)
                2,
                key
                |> Gen.map (fun k ->
                    LedgerOp.AppendOption
                        {
                            Key = k
                            Title = "Option " + k.Value
                            Body = None
                            Preview = None
                        })
                2, answer |> Gen.map (fun a -> LedgerOp.Suggest(a, "seems best"))
                4, answer |> Gen.map (fun a -> LedgerOp.Settle(a, None, 0))
                2, Gen.constant (LedgerOp.SetWhy "Because.")
                2, Gen.constant (LedgerOp.Promote { Repo = "r1"; Path = Some "src" })
                3, Gen.constant (LedgerOp.Reopen(Some "new data"))
                1, Gen.constant (LedgerOp.Supersede(DecisionId "d-0000000000000001"))
                1, Gen.constant LedgerOp.Discard
                2,
                Gen.map2
                    (fun generation text -> LedgerOp.DraftWhy(generation, text))
                    (Gen.choose (0, 3))
                    (Gen.elements [ "draft"; "another draft" ])
                2,
                Gen.choose (0, 3)
                |> Gen.map (fun revision -> LedgerOp.Settle(Answer.Choose(Key "a"), None, revision))
            ]

    /// Commands by anyone to the decision of `request`, a second apart after `from`.
    let steps (from: int) (most: int) : Gen<LedgerCommand list> =
        gen {
            let! count = Gen.choose (0, most)

            return!
                [ 1..count ]
                |> List.map (fun i ->
                    gen {
                        let! a = actor
                        let! o = op a
                        return command a (idOf request) (at (from + i)) o
                    })
                |> Gen.sequenceToList
        }

    /// A script that opens the decision first, then does anything.
    let script: Gen<LedgerCommand list> =
        gen {
            let! count = Gen.choose (0, 30)

            let! steps =
                [ 1..count ]
                |> List.map (fun i ->
                    gen {
                        let! a = actor
                        let! o = op a
                        return command a (idOf request) (at i) o
                    })
                |> Gen.sequenceToList

            return command agent (idOf request) (at 0) (LedgerOp.Open request) :: steps
        }

/// A fork of a decision's history (T302c): a script, then two branches run apart from where it left the
/// decision (each first settled by a person, mostly with different answers, then anything; the second branch a thousand seconds later,
/// so their events differ), merged, then people and agents trying to resolve the conflict.
type Fork =
    {
        Prefix: LedgerCommand list
        Left: LedgerCommand list
        Right: LedgerCommand list
        /// Who tries to resolve, and which candidate they choose (an index, modulo their count).
        Resolvers: (Actor * int) list
    }

/// What a fork came to: the state after the merge (before anyone tries to resolve), the final state,
/// every stored event (the prefix's, the left's, the right's, the resolutions'), and the commands after
/// the prefix with their outcomes.
type Forked =
    {
        Merged: DecisionState
        State: DecisionState
        Events: StoredEvent list
        Outcomes: (LedgerCommand * Result<DecisionEvent list, LedgerError>) list
    }

module Forks =
    let private branch (from: int) (answers: Answer list) : Gen<LedgerCommand list> =
        gen {
            let! actor = Gen.elements [ person alice; person bob ]
            let! answer = Gen.elements answers
            let! rest = Scripts.steps from 8

            return
                command actor (idOf request) (at from) (LedgerOp.Settle(answer, None, 0))
                :: rest
        }

    let fork: Gen<Fork> =
        gen {
            let! prefix = Scripts.steps 0 3
            let! left = branch 100 [ Answer.Choose(Key "a") ]
            // Mostly another answer (a conflict), sometimes the same one (a merge).
            let! right =
                branch 1000 [ Answer.Choose(Key "a"); Answer.Choose(Key "b"); Answer.Choose(Key "b") ]

            let! resolvers =
                Gen.listOfLength
                    4
                    (Gen.zip
                        (Gen.elements [ person alice; person bob; agent; person (UserId "agent:x") ])
                        (Gen.choose (0, 3)))

            return
                {
                    Prefix = command agent (idOf request) (at 0) (LedgerOp.Open request) :: prefix
                    Left = left
                    Right = right
                    Resolvers = resolvers
                }
        }

    /// The resolution a resolver tries: the candidate they pick and every other one, or a made-up one.
    let private resolution (state: DecisionState) (pick: int) : LedgerOp =
        match state.Decision with
        | Some { Conflict = candidates } when not candidates.IsEmpty ->
            let chosen = candidates[abs pick % candidates.Length].Event
            LedgerOp.ResolveConflict(chosen, candidates |> List.map _.Event |> List.filter (fun e -> e <> chosen))
        | _ -> LedgerOp.ResolveConflict(EventHash("sha256:" + String.replicate 64 "0"), [])

    /// Runs a fork: the right branch's events are folded after the left's (imported), then the resolvers try.
    let run (fork: Fork) : Forked =
        let start, prefix, _ = run Decision.initial fork.Prefix
        let left, leftEvents, leftOutcomes = run start fork.Left
        let _, rightEvents, rightOutcomes = run start fork.Right
        let merged = List.fold Decision.evolve left rightEvents

        let state, resolved, outcomes =
            fork.Resolvers
            |> List.indexed
            |> List.fold
                (fun (state, events, outcomes) (i, (actor, pick)) ->
                    let c = command actor (idOf request) (at (2000 + i)) (resolution state pick)

                    match Decision.handle state c with
                    | Ok stored ->
                        List.fold Decision.evolve state stored,
                        events @ stored,
                        outcomes @ [ c, Ok(stored |> List.map _.Event) ]
                    | Error e -> state, events, outcomes @ [ c, Error e ])
                (merged, [], [])

        {
            Merged = merged
            State = state
            Events = prefix @ leftEvents @ rightEvents @ resolved
            Outcomes = List.zip fork.Left leftOutcomes @ List.zip fork.Right rightOutcomes @ outcomes
        }
