/// Agents from cells (T213): `lem.agents.<name>` invokes the hands' agents with the input as data and
/// returns data with an `AgentRun` handle inside; an agent's session declares only the bindings it may use;
/// references cannot be an agent's input.
module Lem.CodeAct.Tests.AgentTests

open System
open System.Collections.Concurrent
open System.Threading.Tasks
open Expecto
open Lem.Contracts
open Lem.Effects
open Lem.CodeAct
open Lem.CodeAct.Tests.Support

let private reviewer: AgentInfo =
    {
        Name = "reviewer"
        Binding = "reviewer"
        Description = "Reviews a change."
        InputType = "ReviewRequest"
        Input = Codec.json.Schema
        OutputType = "Review"
        Output = Codec.json.Schema
    }

let private fake (calls: ConcurrentQueue<AgentCall>) (allowed: string list option) : Agents<'K> =
    {
        List = [ reviewer ]
        Allowed = allowed
        Outputs = []
        Emit = fun kind _ -> EffResult.error $"no safe output {kind} here"
        RunWorkflow = fun _ -> EffResult.error "no workflows here"
        Workflows = false
        Goal = None
        Mark = fun _ -> EffResult.error "no goal here"
        Notifies = false
        Notify = fun _ -> EffResult.error "no run here"
        Abandon = Eff.ret []
        Begin = Eff.unit
        Invoke =
            fun call ->
                calls.Enqueue call

                EffResult.ok
                    {
                        Agent = call.Agent
                        Run = "run-1"
                        Summary = "looks right"
                        Output = Json.Object [ "verdict", Json.String "approve"; "summary", Json.String "fine" ]
                    }
    }

let private fixture (name: string) (calls: ConcurrentQueue<AgentCall>) (allowed: string list option) =
    createOn
        name
        []
        (fun root workspace cleanup ->
            { localHands (fun _ -> scriptKernel kernelOptions) root workspace cleanup with
                Agents = fake calls allowed
            })
        None
        (fun _ -> None)

let private withFixture name calls allowed (body: Fixture -> Task<unit>) : Task =
    task {
        use f = fixture name calls allowed
        do! body(f).WaitAsync(TimeSpan.FromSeconds 120.0)
    }

[<Tests>]
let tests =
    testList
        "Agents"
        [
            testTask "a cell invokes an agent with data and gets data with its run inside; references are no input" {
                let calls = ConcurrentQueue<AgentCall>()

                do!
                    withFixture "agents-invoke" calls None (fun f ->
                        task {

                            f.Model.AddAll
                                [
                                    Say.cell
                                        "// intent: review\ncall r = agents.reviewer [{\"diff\": \"d\", \"intent\": \"i\"}]\nr"
                                    Say.cell "// intent: pass the result on\ncall bad = agents.reviewer [\"$r\"]\nbad"
                                    Say.finish "Reviewed"
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Review it"
                            let! ending = ended f "s1" 1
                            Expect.equal (completed ending) (Lem.Sessions.TurnResult.Done("Reviewed", [], None)) "done"

                            match List.ofSeq calls with
                            | [ call ] ->
                                Expect.equal call.Session "s1" "from the session"
                                Expect.equal call.Agent "reviewer" "the agent"

                                Expect.equal
                                    call.Input
                                    (Json.Object [ "diff", Json.String "d"; "intent", Json.String "i" ])
                                    "its input"

                                Expect.equal call.Context AgentContext.Default "the agent's own context policy"
                            | other -> failtest $"calls: {other}"

                            match receipts f "s1" with
                            | first :: second :: _ ->
                                Expect.isFalse first.IsError (text first)

                                Expect.stringContains
                                    (text first)
                                    "AgentRun(reviewer run run-1: looks right)"
                                    "the run, by reference"

                                Expect.stringContains (text first) "approve" "the output"
                                Expect.isTrue second.IsError (text second)
                                Expect.stringContains (text second) "cannot use this session's references" "refused"
                            | other -> failtest $"receipts: {other}"
                        })
            }

            testTask "@reviewer in a prompt: the model is told, and cannot finish until it invoked the reviewer" {
                let calls = ConcurrentQueue<AgentCall>()

                do!
                    withFixture "agents-mention" calls None (fun f ->
                        task {
                            f.Model.AddAll
                                [
                                    Say.finish "Done without it"
                                    Say.cell
                                        "// intent: review\ncall r = agents.reviewer [{\"diff\": \"d\", \"intent\": \"i\"}]\nr"
                                    Say.finish "Reviewed"
                                ]

                            do! start f "s1"
                            do! prompt f "s1" "p1" "Please ask @reviewer (and @nobody) to look at it"
                            let! ending = ended f "s1" 1

                            Expect.equal
                                (completed ending)
                                (Lem.Sessions.TurnResult.Done("Reviewed", [], None))
                                "done, after the review"

                            Expect.equal calls.Count 1 "invoked once"

                            let first = (replies f "s1").Head

                            let shown =
                                first.Shown
                                |> List.filter (fun block -> block.Id = "note:agents")
                                |> List.collect (fun block -> block.Pieces |> List.map Lem.Prompt.Piece.render)
                                |> String.concat "\n"

                            Expect.stringContains
                                shown
                                "`reviewer` (ReviewRequest -> Review)"
                                "the note names the agent"

                            Expect.isFalse (shown.Contains "nobody") "only agents the session has"

                            match receipts f "s1" with
                            | refused :: _ ->
                                Expect.isTrue refused.IsError "the early finish was refused"
                                Expect.stringContains (text refused) "the person asked for the reviewer agent" "why"
                            | [] -> failtest "no receipts"
                        })
            }

            testTask "an agent's session declares only the bindings it may use" {
                let calls = ConcurrentQueue<AgentCall>()

                do!
                    withFixture
                        "agents-attenuated"
                        calls
                        (Some [ "fs.read"; "blobs.*"; "cd"; "cwd"; "recall" ])
                        (fun f ->
                            task {

                                f.Model.AddAll
                                    [
                                        Say.cell "// intent: try to write\ncall w = fs.write [\"a.txt\", \"x\"]\nw"
                                        Say.cell
                                            "// intent: invoke an agent\ncall r = agents.reviewer [{\"diff\": \"d\", \"intent\": \"i\"}]\nr"
                                        Say.finish "Tried"
                                    ]

                                do! start f "s1"
                                do! prompt f "s1" "p1" "Try"
                                let! _ = ended f "s1" 1

                                match receipts f "s1" with
                                | first :: second :: _ ->
                                    Expect.isTrue first.IsError "no fs.write"
                                    Expect.isTrue second.IsError "no agents"
                                | other -> failtest $"receipts: {other}"

                                Expect.isEmpty calls "nothing invoked"
                            })
            }
        ]
