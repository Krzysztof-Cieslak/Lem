/// The role property (spec §12.2): whatever commands arrive, an agent never settles, reopens,
/// discards, supersedes or promotes a decision; and every decided state folds the same way again.
module Lem.Ledger.Tests.PropertyTests

open Expecto
open FsCheck
open FsCheck.FSharp
open Lem.Ledger
open Lem.Ledger.Tests.Support

let private personOnly (event: DecisionEvent) =
    match event with
    | DecisionEvent.Settled _
    | DecisionEvent.Reopened _
    | DecisionEvent.Discarded _
    | DecisionEvent.Superseded _
    | DecisionEvent.Promoted _
    | DecisionEvent.WhySet _ -> true
    | _ -> false

[<Tests>]
let tests =
    testList
        "Decision properties"
        [
            testPropertyWithConfig config "an agent never produces Settled, Reopened, Discarded, Superseded or Promoted"
            <| Prop.forAll (Arb.fromGen Scripts.script) (fun commands ->
                let _, _, outcomes = run Decision.initial commands

                List.zip commands outcomes
                |> List.forall (fun (command, outcome) ->
                    match command.Actor, outcome with
                    | Actor.Agent _, Ok events -> not (List.exists personOnly events)
                    | _ -> true))

            testPropertyWithConfig config "people's commands do produce them (the scripts reach them)"
            <| Prop.forAll (Arb.fromGen (Gen.listOfLength 20 Scripts.script)) (fun scripts ->
                scripts
                |> List.exists (fun commands ->
                    let _, events, _ = run Decision.initial commands
                    events |> List.exists (fun e -> personOnly e.Event)))

            testPropertyWithConfig config "replaying the stored events gives the same state, in a verified chain"
            <| Prop.forAll (Arb.fromGen Scripts.script) (fun commands ->
                let state, events, _ = run Decision.initial commands

                let linked =
                    events
                    |> List.pairwise
                    |> List.forall (fun (before, after) -> after.Parents = [ before.Hash ])

                Decision.replay events = state
                && events |> List.forall Hash.verify
                && linked
                && (events |> List.tryHead |> Option.forall (fun e -> e.Parents = [])))
        ]
