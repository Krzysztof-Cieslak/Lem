module Lem.Ledger.Host.Tests.ServiceTests

open System.Threading.Tasks
open Expecto
open Lem.Effects
open Lem.Machines
open Lem.Machines.Host
open Lem.Store
open Lem.Sdk
open Lem.Ledger
open Lem.Ledger.Host
open Lem.Ledger.Host.Tests.Support

let private choose (key: string) = Answer.Choose(Key key)

let private statusOf (awaited: Awaited) =
    awaited.State.Decision |> Option.map _.Status

[<Tests>]
let tests =
    testList
        "Ledger service"
        [
            test "opening is idempotent: the same scope and key return the existing decision" {
                let h = harness ()
                let first = h.Open request
                Expect.equal first.Id (idOf request) "the id of the scope and key"
                let again = h.Open request
                Expect.equal again first "the same decision"

                let other =
                    { agent with
                        Actor = Actor.Agent "review"
                    }

                Expect.equal
                    (ok (h.Run(LedgerService.openDecision h.Service other request)))
                    first
                    "from another agent too"

                Expect.equal
                    (h.Log.Events(LedgerMachine.stream storeId first.Id)).Length
                    3
                    "opened once, with its two options"

                let withC =
                    { request with
                        Options =
                            request.Options
                            @ [
                                { optionB with
                                    Key = Key "c"
                                    Title = "Queue"
                                }
                            ]
                    }

                Expect.equal ((h.Open withC).Options |> List.map _.Key.Value) [ "a"; "b"; "c" ] "the option it lacked"

                Expect.equal
                    (error (
                        h.Run(
                            LedgerService.openDecision
                                h.Service
                                agent
                                { request with
                                    Question = "Something else?"
                                }
                        )
                    ))
                    (LedgerError.QuestionFrozen first.Id)
                    "the question is frozen"
            }

            test "agents append, suggest and add findings; a caller's key deduplicates" {
                let h = harness ()
                let decision = (h.Open request).Id

                let keyed =
                    { agent with
                        Key = Some "session/s1#7/ledger/suggest/1"
                    }

                let criterion =
                    {
                        Key = Key "latency"
                        Title = "Latency"
                        Body = None
                    }

                let finding =
                    {
                        Id = FindingId "f1"
                        Text = "Backoff keeps p99 under 200 ms."
                        Evidence = []
                        Option = Some(Key "a")
                        Criterion = Some(Key "latency")
                        By = agent.Actor
                    }

                ok (h.Run(LedgerService.appendCriterion h.Service agent decision criterion))
                |> ignore

                let first =
                    ok (h.Run(LedgerService.suggest h.Service keyed decision (choose "a") "fast"))

                Expect.equal first.Events.Length 1 "suggested"

                let again =
                    ok (h.Run(LedgerService.suggest h.Service keyed decision (choose "a") "fast"))

                Expect.equal again.Events first.Events "the first outcome again"
                ok (h.Run(LedgerService.addFinding h.Service agent decision finding)) |> ignore

                ok (h.Run(LedgerService.settleFinding h.Service agent decision finding.Id FindingStatus.Withdrawn))
                |> ignore

                let state = ok (h.Run(LedgerService.get h.Service decision))
                let record = state.Decision.Value
                Expect.equal (record.Suggestions |> List.map _.Answer) [ choose "a" ] "one suggestion"
                Expect.equal (record.Criteria |> List.map _.Key) [ Key "latency" ] "the criterion"

                Expect.equal
                    (record.Findings |> List.map _.Status)
                    [ FindingStatus.Withdrawn ]
                    "withdrawn by its author"

                Expect.equal
                    (error (h.Run(LedgerService.appendOption h.Service agent (DecisionId "d-0000000000000000") optionA)))
                    (LedgerError.UnknownDecision(DecisionId "d-0000000000000000"))
                    "an unknown decision"
            }

            test "a second settle is refused, and only people settle" {
                let h = harness ()
                let decision = (h.Open request).Id
                let settled = h.Settle(decision, choose "a")
                Expect.equal settled.Events.Length 1 "settled"

                Expect.equal
                    (error (h.Run(LedgerService.settle h.Service bob decision (choose "b") None 0)))
                    (LedgerError.WrongStatus(decision, DecisionStatus.Settled))
                    "another answer"

                Expect.equal
                    (error (h.Run(LedgerService.settle h.Service alice decision (choose "a") None 0)))
                    (LedgerError.WrongStatus(decision, DecisionStatus.Settled))
                    "the same answer again"

                let other = (h.Open(repoRequest "schema" "Which schema?" None [])).Id

                let notPerson =
                    {
                        User = UserId "agent:build"
                        Via = "kernel"
                    }

                Expect.equal
                    (error (h.Run(LedgerService.settle h.Service notPerson other (choose "a") None 0)))
                    (LedgerError.NotAPerson "agent:build")
                    "not a person"

                ok (h.Run(LedgerService.reopen h.Service alice decision (Some "new data")))
                |> ignore

                Expect.equal (h.Settle(decision, choose "a")).Events.Length 1 "settled again after reopening"
            }

            test "await sees a settle made after it was called" {
                let h = harness ()
                let decision = (h.Open request).Id
                let awaiting = Eff.run h.Env (LedgerService.await h.Service decision)
                Expect.isFalse awaiting.IsCompleted "waiting"
                h.Settle(decision, choose "a") |> ignore
                let awaited = ok (wait awaiting)
                Expect.equal (statusOf awaited) (Some DecisionStatus.Settled) "settled"

                Expect.equal
                    awaited.Terminal
                    (EventRef.create (LedgerMachine.stream storeId decision) 4L)
                    "the settled event"
            }

            test "await sees a settle made before it was called" {
                let h = harness ()
                let decision = (h.Open request).Id
                h.Settle(decision, choose "b") |> ignore

                ok (h.Run(LedgerService.setWhy h.Service alice decision "Fail fast is simpler."))
                |> ignore

                let awaited = ok (h.Run(LedgerService.await h.Service decision))
                Expect.equal awaited.Terminal.Seq 4L "the settled event, not the last one"

                Expect.equal
                    (awaited.State.Decision |> Option.bind _.Settlement |> Option.map _.Answer)
                    (Some(choose "b"))
                    "the answer"
            }

            test "await waits again after a reopen, and ends on a discard" {
                let h = harness ()
                let decision = (h.Open request).Id
                h.Settle(decision, choose "a") |> ignore
                ok (h.Run(LedgerService.reopen h.Service alice decision None)) |> ignore
                let awaiting = Eff.run h.Env (LedgerService.await h.Service decision)
                Expect.isFalse awaiting.IsCompleted "open again"
                ok (h.Run(LedgerService.discard h.Service bob decision)) |> ignore
                let awaited = ok (wait awaiting)
                Expect.equal (statusOf awaited) (Some DecisionStatus.Discarded) "discarded"
                Expect.equal awaited.Terminal.Seq 6L "the discard"

                Expect.equal
                    (error (h.Run(LedgerService.await h.Service (DecisionId "d-0000000000000000"))))
                    (LedgerError.UnknownDecision(DecisionId "d-0000000000000000"))
                    "an unknown decision"
            }

            test "await survives a restart" {
                let h = harness ()
                let decision = (h.Open request).Id
                let other = (h.Open(repoRequest "schema" "Which schema?" None [])).Id
                let awaiting = Eff.run h.Env (LedgerService.await h.Service other)
                h.Settle(decision, choose "a") |> ignore
                let restarted = restart h

                let before = ok (restarted.Run(LedgerService.await restarted.Service decision))
                Expect.equal before.Terminal.Seq 4L "settled before the restart"

                ok (restarted.Run(LedgerService.supersede restarted.Service alice other decision))
                |> ignore

                let awaited = ok (wait awaiting)
                Expect.equal (statusOf awaited) (Some DecisionStatus.Superseded) "a wait from before the restart"
            }

            test "a settlement asks for its delivery, and again after a restart" {
                let fakes = fakes ()
                let log = InMemoryEventLog<Payload>()

                let delivered =
                    TaskCompletionSource<LedgerIntent>(TaskCreationOptions.RunContinuationsAsynchronously)

                let redelivered =
                    TaskCompletionSource<LedgerIntent>(TaskCreationOptions.RunContinuationsAsynchronously)

                let start (signal: TaskCompletionSource<LedgerIntent>) =
                    let store = runIn fakes.Env (WorkingStore.start storeId log.Log)

                    let settings =
                        { LedgerSettings.create store with
                            Deliver =
                                fun intent ->
                                    signal.TrySetResult intent |> ignore
                                    Eff.ret ()
                        }

                    runIn fakes.Env (LedgerService.start settings)

                let service = start delivered

                let decision =
                    (ok (runIn fakes.Env (LedgerService.openDecision service agent request))).Id

                ok (runIn fakes.Env (LedgerService.settle service alice decision (choose "a") None 0))
                |> ignore

                let settled = EventRef.create (LedgerMachine.stream storeId decision) 4L
                Expect.equal (wait delivered.Task) (LedgerIntent.Deliver(request.Origin, settled)) "delivered"
                runIn fakes.Env (LedgerService.stop service)

                let restarted = start redelivered
                // The decision's actor starts when it is addressed, and recovers the delivery.
                runIn fakes.Env (ActorRegistry.get restarted.Registry (LedgerMachine.stream storeId decision))
                |> ignore

                Expect.equal (wait redelivered.Task) (LedgerIntent.Deliver(request.Origin, settled)) "recovered"
            }

            test "watch replays, then goes live" {
                let h = harness ()
                let decision = (h.Open request).Id
                let seen = ResizeArray<LedgerNotice>()

                let watching =
                    Eff.run
                        h.Env
                        (LedgerService.watch
                            h.Service
                            (ScopeQuery.within (Scope.Session "s1"))
                            LedgerCursor.start
                            (fun notice ->
                                lock seen (fun () -> seen.Add notice)
                                Eff.ret (lock seen (fun () -> seen.Count) < 4)))

                Expect.equal (lock seen (fun () -> seen.Count)) 3 "replayed"
                Expect.isFalse watching.IsCompleted "live"
                h.Open(repoRequest "schema" "Which schema?" None []) |> ignore
                h.Settle(decision, choose "a") |> ignore
                let cursor = wait watching

                Expect.equal
                    (seen |> Seq.map (fun n -> n.Event.Decision, n.Seq) |> List.ofSeq)
                    [ for s in 1L .. 4L -> decision, s ]
                    "its decisions' events, in order"

                Expect.equal (LedgerCursor.position decision cursor) 4L "the cursor past them"

                // Promoted into the repository, it is watched there.
                let repo = ScopeQuery.within (Scope.Repo { Repo = "r1"; Path = None })
                let inRepo = ResizeArray<LedgerNotice>()

                let promoted =
                    Eff.run
                        h.Env
                        (LedgerService.watch h.Service repo LedgerCursor.start (fun notice ->
                            lock inRepo (fun () -> inRepo.Add notice)
                            Eff.ret (notice.Event.Decision <> decision || notice.Seq < 5L)))

                ok (h.Run(LedgerService.promote h.Service alice decision { Repo = "r1"; Path = Some "src" }))
                |> ignore

                wait promoted |> ignore

                Expect.equal
                    (inRepo |> Seq.filter (fun n -> n.Event.Decision = decision) |> Seq.length)
                    5
                    "the promoted decision, whole"
            }
        ]
