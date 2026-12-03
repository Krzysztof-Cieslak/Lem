namespace Lem.Runs.Host

open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Runs

/// A program stops because its run cannot go on now: paused, stuck, blocked, budget-limited or ended.
/// The host catches it and reports nothing; the run's program is driven again when it is resumed.
exception RunSuspended of reason: string

/// A step's work as the program gives it: what it may do while the step runs.
type StepHandle<'R> =
    {
        Step: string
        /// 1 the first time the step runs.
        Attempt: int
        /// Records what the step spent (dollars, tokens).
        Charge: Spend -> Eff<'R, unit>
    }

    override this.ToString() =
        "step " + this.Step + " #" + string this.Attempt

/// How a run's program ends a drive.
[<RequireQualifiedAccess>]
type ProgramEnd =
    | Complete of output: Json * evidence: Evidence list
    | Fail of reason: string
    | Impossible of evidence: Evidence list
    /// The program waits to be driven again (by a resume, a raise, or someone else's command).
    | Suspend

    override this.ToString() =
        match this with
        | Complete _ -> "complete"
        | Fail reason -> "fail: " + reason
        | Impossible _ -> "impossible"
        | Suspend -> "suspend"

/// What a run's program can do (spec §8.1). Steps are durable: a step that is done answers with its
/// recorded output and never runs again, so a program that is driven again after a restart, a pause
/// or a raise resumes by replay, running only the steps that are not done.
type RunContext<'R> =
    {
        /// The run's state when the program was driven.
        Run: RunState
        /// The steps that were running when the host stopped (in doubt): `Step` runs them again as a new
        /// attempt unless the program decides otherwise first.
        Recovering: string list
        /// Runs a step once: its recorded output if it is done (`Ok`), `Error` if it was skipped;
        /// otherwise starts it (a new attempt of a failed, cancelled or in-doubt one), runs the work and
        /// ends it with what the work returned. A waiting step is waited for. Raises `RunSuspended` when
        /// the run cannot start it now.
        Step: StepStart -> (StepHandle<'R> -> Eff<'R, Result<Json, string>>) -> Eff<'R, Result<Json, string>>
        /// Runs a step whose work is a child run with a carved budget, and returns how the child
        /// ended; a step whose child ended answers with that end, whatever it was.
        Child: StepStart -> ChildSpec -> Eff<'R, RunEnd>
        /// Sends any other command to the run, keyed by the run and `what` (e.g. `stuck/3`).
        Send: string -> Command -> Eff<'R, Outcome>
    }

    override this.ToString() = "RunContext(" + this.Run.Id + ")"

/// The program of a kind of run: goals (T214), workflows (T304), or an extension's.
type RunProgram<'R> =
    {
        Kind: string
        Drive: RunContext<'R> -> Eff<'R, ProgramEnd>
    }

    override this.ToString() = "RunProgram(" + this.Kind + ")"

module RunProgram =
    let create (kind: string) (drive: RunContext<'R> -> Eff<'R, ProgramEnd>) : RunProgram<'R> =
        { Kind = kind; Drive = drive }

    /// A step with no parent and nothing reserved but itself.
    let step (id: string) (kind: string) (label: string) (input: string) : StepStart =
        {
            Id = id
            Parent = None
            Kind = kind
            Label = label
            Input = input
            Reserve = Spend.zero
        }

    /// What a recorded step answers when the program asks for it again, if it is over: its output, or
    /// why it was skipped.
    let recorded (step: Step) : Result<Json, string> option =
        match step.Status with
        | StepStatus.Ended(StepOutcome.Done output) -> Some(Ok output)
        | StepStatus.Ended(StepOutcome.Skipped reason) -> Some(Error("skipped: " + reason))
        | _ -> None

    /// How the end of a drive ends the run, if it does.
    let command (ended: ProgramEnd) : Command option =
        match ended with
        | ProgramEnd.Complete(output, evidence) -> Some(Command.Complete(output, evidence))
        | ProgramEnd.Fail reason -> Some(Command.Fail reason)
        | ProgramEnd.Impossible evidence -> Some(Command.Impossible evidence)
        | ProgramEnd.Suspend -> None

    /// Whether a rejection means the run cannot go on now, rather than a defect of the program.
    let suspends (rejection: Rejection) =
        List.contains rejection.Code [ Rejections.Paused; Rejections.Budget; Rejections.NotActive; Rejections.Ended ]
