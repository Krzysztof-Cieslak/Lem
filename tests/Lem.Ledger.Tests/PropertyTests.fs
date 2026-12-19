/// The role property (spec §12.2): whatever commands arrive, an agent never settles, reopens,
/// discards, supersedes or promotes a decision, nor writes why (it may draft why); and every decided state folds the same way again.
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
            testPropertyWithConfig
                config
                "an agent, or anyone tagged a person without a user: id, never produces Settled, Reopened, Discarded, Superseded, Promoted or WhySet"
            <| Prop.forAll (Arb.fromGen Scripts.script) (fun commands ->
                let _, _, outcomes = run Decision.initial commands

                List.zip commands outcomes
                |> List.forall (fun (command, outcome) ->
                    match outcome with
                    | Ok events when not (Decision.isPerson command.Actor) -> not (List.exists personOnly events)
                    | _ -> true))

            testPropertyWithConfig config "only people confirm or refute findings; others withdraw only their own"
            <| Prop.forAll (Arb.fromGen Scripts.script) (fun commands ->
                commands
                |> List.fold
                    (fun (state, ok) command ->
                        match Decision.handle state command with
                        | Error _ -> state, ok
                        | Ok stored ->
                            let fine =
                                Decision.isPerson command.Actor
                                || stored
                                   |> List.forall (fun e ->
                                       match e.Event, state.Decision with
                                       | DecisionEvent.FindingSettled(id, FindingStatus.Withdrawn), Some d ->
                                           d.Findings
                                           |> List.exists (fun f ->
                                               f.Finding.Id = id && f.Finding.By = command.Actor)
                                       | DecisionEvent.FindingSettled _, _ -> false
                                       | _ -> true)

                            List.fold Decision.evolve state stored, ok && fine)
                    (Decision.initial, true)
                |> snd)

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
