namespace Lem.Runs.Host

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Runs

/// Where a program driven over a run's log asked for something the run did not record.
type Divergence =
    {
        /// The step it happened at; `None` for the run's end.
        Step: string option
        Reason: string
    }

    override this.ToString() =
        match this.Step with
        | Some step -> step + ": " + this.Reason
        | None -> this.Reason

exception internal Diverged of Divergence

/// Replaying a run from its log (spec §8.1, §15): the program is driven once over the run's final
/// state, every step answered from what was recorded and no work run, and what it asks and how it ends
/// are checked against the log. A program that replays is one whose path depends only on its steps'
/// outputs, which is what resuming by replay needs.
module RunReplay =
    let private diverge (step: string option) (reason: string) : Eff<'R, 'T> =
        fun _ -> raise (Diverged { Step = step; Reason = reason })

    let private recordedStep (state: RunState) (start: StepStart) : Eff<'R, Step> =
        match Run.tryStep start.Id state with
        | None -> diverge (Some start.Id) "the run never ran this step"
        | Some step when step.Input <> start.Input ->
            diverge (Some start.Id) ("its input was " + step.Input + ", the program asks with " + start.Input)
        | Some step when step.Kind <> start.Kind ->
            diverge
                (Some start.Id)
                ("it was a "
                 + step.Kind
                 + " step, the program asks for a "
                 + start.Kind
                 + " step")
        | Some step -> Eff.ret step

    let private context (state: RunState) : RunContext<'R> =
        {
            Run = state
            Recovering = []
            Step =
                fun start _ ->
                    eff {
                        let! step = recordedStep state start

                        match RunProgram.recorded step, step.Status with
                        | Some answer, _ -> return answer
                        | None, StepStatus.Ended(StepOutcome.Failed reason) -> return Error reason
                        | None, status -> return! diverge (Some start.Id) ("it never finished (" + string status + ")")
                    }
            Child =
                fun start _ ->
                    eff {
                        let! step = recordedStep state start

                        match step.Child |> Option.bind _.End with
                        | Some ended -> return ended
                        | None -> return! diverge (Some start.Id) "its child run never reported an end"
                    }
            Send = fun _ _ -> Eff.ret (Accepted { After = state.Seq; Count = 0 })
        }

    /// How the end the program gives compares with how the run ended.
    let private compare (state: RunState) (ended: ProgramEnd) : Result<ProgramEnd, Divergence> =
        let cut (json: Json) =
            let text = Json.serializeCanonical json

            if text.Length > 400 then
                text.Substring(0, 400) + "…"
            else
                text

        let differ () =
            let detail =
                match ended, state.Status with
                | ProgramEnd.Complete(output, _), RunStatus.Ended(RunEnd.Complete(recorded, _)) when output <> recorded ->
                    $": its output {cut output}, the run's {cut recorded}"
                | ProgramEnd.Complete(_, evidence), RunStatus.Ended(RunEnd.Complete(_, kept)) ->
                    $": its evidence {evidence}, the run's {kept}"
                | _ -> ""

            Error
                {
                    Step = None
                    Reason =
                        "the program ends "
                        + string ended
                        + "; the run is "
                        + string state.Status
                        + detail
                }

        match ended, state.Status with
        | ProgramEnd.Complete(output, evidence), RunStatus.Ended(RunEnd.Complete(recorded, kept)) when
            output = recorded && evidence = kept
            ->
            Ok ended
        | ProgramEnd.Fail reason, RunStatus.Ended(RunEnd.Failed recorded) when reason = recorded -> Ok ended
        | ProgramEnd.Impossible evidence, RunStatus.Ended(RunEnd.Impossible kept) when evidence = kept -> Ok ended
        // Ended from outside (cancelled), or not ended: the program stopped where the run stood.
        | ProgramEnd.Suspend, _
        | _, RunStatus.Ended(RunEnd.Cancelled _) -> Ok ended
        | _ -> differ ()

    /// Drives the program once over the run's state, answering every step from the log.
    let check (program: RunProgram<'R>) (state: RunState) : Eff<'R, Result<ProgramEnd, Divergence>> =
        eff {
            let! outcome = Eff.catch (program.Drive(context state))

            match outcome with
            | Ok ended -> return compare state ended
            | Error(Diverged divergence) -> return Error divergence
            | Error(RunSuspended _) -> return compare state ProgramEnd.Suspend
            | Error e ->
                return
                    Error
                        {
                            Step = None
                            Reason = "the program threw " + e.GetType().Name
                        }
        }
