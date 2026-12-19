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
