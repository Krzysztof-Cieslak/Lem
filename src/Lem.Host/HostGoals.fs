namespace Lem.Host

open System
open System.Text
open Lem.Contracts
open Lem.Effects
open Lem.Machines
open Lem.Envd
open Lem.Environments
open Lem.Runs
open Lem.Runs.Host
open Lem.Agents
open Lem.Goals

/// What the goal program needs from the host.
[<NoEquality; NoComparison>]
type GoalServices =
    {
        /// The host's workspace environment: its shell runs the checks, its snapshots are the checkpoints.
        Workspace: Eff<HostEnv, Result<EnvHandle, string>>
        /// An environment by id (an isolated workflow node's worktree, T304d); `None`: `Workspace`.
        Open: string option -> Eff<HostEnv, Result<EnvHandle, string>>
        /// The environment this goal works in (set per run from its input).
        Environment: string option
        /// The agents' catalog (the worker and evaluators are agent runs, T213).
        Agents: Catalog
        /// Creates a root run (indexed).
        CreateRoot: Attribution -> RunSpec -> Eff<HostEnv, Outcome>
        /// An extension's check (`goal-check`), by name: settings in, whether it passed and what it says
        /// out.
        ExtCheck: string -> (string -> Json -> Eff<HostEnv, Result<bool * string, string>>) option
    }

    override _.ToString() = "goal services"

/// Goals on a host (spec §8.2, T214): runs of kind `goal`. Each iteration is a child run of the goal's
/// agent (`implementer`), told the objective and the progress (a fresh session each time by default);
/// then the harness checkpoints the workspace (a snapshot; protected paths put back) and runs the checks
/// itself. The stop rules decide what comes next (`Goal.decide`): complete, stuck, blocked, or another
/// iteration. Every part is a durable step, so a goal resumes by replay.
[<RequireQualifiedAccess>]
module HostGoals =
    [<Literal>]
    let Kind = "goal"

    /// The most characters of a diff an evaluator reads.
    [<Literal>]
    let DiffChars = 60000

    let private by = Attribution.system "goals"

    let private utf8 = UTF8Encoding(false)

    let private step (id: string) (kind: string) (label: string) : StepStart = RunProgram.step id kind label ""

    let private decode (codec: Codec<'T>) (what: string) (json: Json) : 'T =
        match codec.Decode json with
        | Ok value -> value
        | Error issues -> invalidOp $"the goal's {what} does not read: {Issue.render issues}"

    let private emptyCheckpoint: Checkpoint =
        {
            Commit = ""
            Tree = ""
            Changed = []
            Restored = []
        }

    let private snapshotOf (snapshot: SnapshotRef) (changed: string list) (restored: string list) : Checkpoint =
        {
            Commit = snapshot.Commit
            Tree = snapshot.Tree
            Changed = changed
            Restored = restored
        }

    let private refOf (checkpoint: Checkpoint) : SnapshotRef option =
        if checkpoint.Commit = "" then
            None
        else
            Some
                {
                    Commit = checkpoint.Commit
                    Tree = checkpoint.Tree
                }

    /// The workspace now, the files changed since `previous`, and the protected paths changed since
    /// `start`, put back first.
    let private checkpoint
        (services: GoalServices)
        (spec: GoalSpec)
        (message: string)
        (start: Checkpoint option)
        (previous: Checkpoint option)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            match! services.Workspace with
            | Error _ -> return Ok(GoalCodecs.checkpoint.Encode emptyCheckpoint)
            | Ok handle ->
                let snapshots = handle.Client.Snapshots
                let! token = Eff.cancellation

                match! Eff.ofTask (fun () -> snapshots.Take message token) with
                | Error _ -> return Ok(GoalCodecs.checkpoint.Encode emptyCheckpoint)
                | Ok taken ->
                    let diff (from: SnapshotRef) (until: SnapshotRef) =
                        Eff.ofTask (fun () -> snapshots.Diff from until token)

                    // Protected paths the iteration changed are put back as they were when the goal
                    // began (spec §8.2), and the snapshot is taken again.
                    let! restored, now =
                        match start |> Option.bind refOf, spec.Protect with
                        | Some first, (_ :: _ as protect) ->
                            eff {
                                match! diff first taken with
                                | Ok changes ->
                                    match changes |> List.map _.Path |> List.filter (Goal.protects protect) with
                                    | [] -> return [], taken
                                    | paths ->
                                        match! Eff.ofTask (fun () -> snapshots.Restore first (Some paths) token) with
                                        | Error _ -> return paths, taken
                                        | Ok() ->
                                            match!
                                                Eff.ofTask (fun () ->
                                                    snapshots.Take (message + ", protected paths put back") token)
                                            with
                                            | Ok again -> return paths, again
                                            | Error _ -> return paths, taken
                                | Error _ -> return [], taken
                            }
                        | _ -> Eff.ret ([], taken)

                    let! changed =
                        match previous |> Option.bind refOf with
                        | Some before when before.Tree = now.Tree -> Eff.ret []
                        | Some before ->
                            diff before now
                            |> Eff.map (fun result ->
                                match result with
                                | Ok changes -> changes |> List.map _.Path |> List.sort
                                | Error _ -> [])
                        | None -> Eff.ret []

                    return Ok(GoalCodecs.checkpoint.Encode(snapshotOf now changed restored))
        }

    /// Runs a command check in the workspace: whether it exited as expected, and its output's tail.
    let private command
        (services: GoalServices)
        (name: string)
        (run: string)
        (expect: int)
        (hidden: bool)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            let failed (summary: string) =
                {
                    Name = name
                    Passed = false
                    Exit = None
                    Summary = summary
                    Hidden = hidden
                }

            match! services.Workspace with
            | Error reason ->
                return Ok(GoalCodecs.checkResult.Encode(failed ("the workspace is not available: " + reason)))
            | Ok handle ->
                let! token = Eff.cancellation

                let command: Lem.Effects.Command =
                    {
                        Spec =
                            {
                                Program = Program.Script run
                                Cwd = Some handle.Layout.Workspace
                                Env = Inherit []
                            }
                        Stdin = [||]
                    }

                match! Eff.ofTask (fun () -> handle.Client.Shell.Run command token) with
                | Error e -> return Ok(GoalCodecs.checkResult.Encode(failed (string e)))
                | Ok output ->
                    let text = utf8.GetString output.Stdout + utf8.GetString output.Stderr

                    let result =
                        {
                            Name = name
                            Passed = output.ExitCode = expect
                            Exit = Some output.ExitCode
                            Summary = $"exit code {output.ExitCode}\n" + Goal.tail Goal.SummaryChars text
                            Hidden = hidden
                        }

                    return Ok(GoalCodecs.checkResult.Encode result)
        }

    /// An agent's invocation by the goal (no calling session): what the agent program reads.
    let private invocation
        (catalog: Catalog)
        (environment: string option)
        (run: string)
        (agent: string)
        (session: string)
        (input: Json)
        =
        match Catalog.tryFind agent catalog with
        | None -> Error $"no agent {agent}"
        | Some def ->
            Ok(
                Invocation.codec.Encode
                    {
                        Agent = def.Name
                        Caller = run
                        Session = session
                        Context = "fresh"
                        Input = input
                        Attenuation = Capabilities.attenuate Capabilities.all def.Capabilities def.Sandbox
                        Environment = environment
                        OutputType = None
                        Outputs = None
                    }
            )

    let private noLimits: Budget =
        {
            Usd = None
            Tokens = None
            Steps = None
            WallSeconds = None
        }

    /// One check of an iteration, as its own step (an evaluator's is a child run).
    let private check
        (services: GoalServices)
        (context: RunContext<HostEnv>)
        (spec: GoalSpec)
        (n: int)
        (index: int)
        (start: Checkpoint)
        (now: Checkpoint)
        (check: Check)
        : Eff<HostEnv, CheckResult> =
        eff {
            let id = $"{n}/check/{index}"

            let result (passed: bool) (summary: string) =
                {
                    Name = check.Name
                    Passed = passed
                    Exit = None
                    Summary = summary
                    Hidden = false
                }

            match check with
            | Check.Command(name, run, expect) ->
                let! recorded =
                    context.Step (step id "check" name) (fun _ -> command services name run expect false)

                return
                    match recorded with
                    | Ok json -> decode GoalCodecs.checkResult "check" json
                    | Error reason -> result false reason
            | Check.Hidden(name, run, expect) ->
                let! recorded =
                    context.Step (step id "check" name) (fun _ -> command services name run expect true)

                return
                    match recorded with
                    | Ok json -> decode GoalCodecs.checkResult "check" json
                    | Error reason ->
                        { result false reason with
                            Hidden = true
                        }
            | Check.Ext(name, ext, settings) ->
                let! recorded =
                    context.Step (step id "check" name) (fun _ ->
                        eff {
                            match services.ExtCheck ext with
                            | None ->
                                return Ok(GoalCodecs.checkResult.Encode(result false $"no check {ext} is installed"))
                            | Some run ->
                                let! workspace = services.Workspace

                                let path =
                                    match workspace with
                                    | Ok handle -> handle.Layout.Workspace
                                    | Error _ -> ""

                                match! run path settings with
                                | Ok(passed, summary) ->
                                    return Ok(GoalCodecs.checkResult.Encode(result passed summary))
                                | Error reason -> return Ok(GoalCodecs.checkResult.Encode(result false reason))
                        })

                return
                    match recorded with
                    | Ok json -> decode GoalCodecs.checkResult "check" json
                    | Error reason -> result false reason
            | Check.Evaluator(name, agent, rubric) ->
                // What the goal changed so far, for the evaluator to read (its own step, so the evaluator's
                // input is the same when the goal resumes).
                let! diff =
                    context.Step (step (id + "/diff") "diff" name) (fun _ ->
                        eff {
                            match refOf start, refOf now with
                            | Some first, Some last ->
                                match! services.Workspace with
                                | Error reason ->
                                    return Ok(Json.String("(the change is not available: " + reason + ")"))
                                | Ok handle ->
                                    let! token = Eff.cancellation

                                    match!
                                        Eff.ofTask (fun () -> handle.Client.Snapshots.Patch first last None token)
                                    with
                                    | Ok patch ->
                                        let patch =
                                            if patch.Length > DiffChars then
                                                patch.Substring(0, DiffChars) + "\n… (cut)"
                                            else
                                                patch

                                        return Ok(Json.String(if patch = "" then "(no changes)" else patch))
                                    | Error e ->
                                        return Ok(Json.String("(the change is not available: " + string e + ")"))
                            | _ -> return Ok(Json.String "(the change is not available: no snapshots)")
                        })

                let diff =
                    match diff with
                    | Ok(Json.String text) -> text
                    | _ -> "(the change is not available)"

                let child = $"agent-{context.Run.Id}-{n}-check-{index}"

                let input =
                    Json.Object
                        [
                            "diff", Json.String diff
                            "intent", Json.String(spec.Objective + "\n\nJudge it against: " + rubric)
                        ]

                match invocation services.Agents services.Environment context.Run.Id agent child input with
                | Error reason -> return result false reason
                | Ok input ->
                    let! ended =
                        context.Child
                            (step id "evaluator" name)
                            {
                                Run = child
                                Kind = "agent"
                                Title = $"{agent} checks {name}"
                                Input = input
                                Budget = noLimits
                            }

                    match ended with
                    | RunEnd.Complete(output, _) ->
                        let review = Json.tryField "output" output |> Option.defaultValue Json.Null

                        let field (name: string) =
                            match Json.tryField name review with
                            | Some(Json.String s) -> s
                            | _ -> ""

                        let findings =
                            match Json.tryField "findings" review with
                            | Some(Json.Array items) ->
                                items
                                |> List.choose (fun f ->
                                    match Json.tryField "message" f with
                                    | Some(Json.String m) -> Some("- " + m)
                                    | _ -> None)
                            | _ -> []

                        let summary = String.concat "\n" (field "summary" :: findings)
                        return result (field "verdict" = "approve") summary
                    | other -> return result false $"the evaluator did not finish: {other}"
        }

    /// The program of runs of kind `goal`.
    let program (services: GoalServices) : RunProgram<HostEnv> =
        RunProgram.create Kind (fun context ->
            eff {
                // A goal of an isolated workflow node works in the node's worktree (T304d).
                let environment =
                    match Json.tryField "environment" context.Run.Input with
                    | Some(Json.String id) -> Some id
                    | _ -> None

                let services =
                    { services with
                        Workspace = services.Open environment
                        Environment = environment
                    }

                match GoalCodecs.spec.Decode context.Run.Input with
                | Error issues -> return ProgramEnd.Fail("not a goal: " + Issue.render issues)
                | Ok spec ->
                    match Goal.validate spec with
                    | _ :: _ as problems -> return ProgramEnd.Fail(String.concat "; " problems)
                    | [] ->
                        let run = context.Run.Id

                        let! started =
                            context.Step (step "start" "checkpoint" "the workspace when the goal began") (fun _ ->
                                checkpoint services spec $"goal {run} start" None None)

                        let start =
                            match started with
                            | Ok json -> decode GoalCodecs.checkpoint "checkpoint" json
                            | Error _ -> emptyCheckpoint

                        let iterations = ResizeArray<Iteration>()
                        let mutable ended = None
                        let mutable n = 0

                        while ended.IsNone do
                            n <- n + 1
                            let done' = List.ofSeq iterations
                            let child = $"agent-{run}-{n}"

                            let session =
                                match spec.Context with
                                | GoalContext.FreshHandoff -> child
                                | GoalContext.Continue -> $"agent-{run}-session"

                            let task = Json.Object [ "task", Json.String(Goal.handoff spec done') ]

                            let! work =
                                match invocation services.Agents services.Environment run spec.Agent session task with
                                | Error reason -> Eff.ret (WorkEnd.Failed reason)
                                | Ok input ->
                                    context.Child
                                        (step $"{n}/work" "work" $"iteration {n}")
                                        {
                                            Run = child
                                            Kind = "agent"
                                            Title = $"{spec.Agent}: iteration {n} of {run}"
                                            Input = input
                                            Budget = spec.Iteration
                                        }
                                    |> Eff.map Goal.workOf

                            let previous =
                                if iterations.Count = 0 then
                                    start
                                else
                                    iterations[iterations.Count - 1].Checkpoint

                            let! saved =
                                context.Step
                                    (step $"{n}/checkpoint" "checkpoint" $"the workspace after iteration {n}")
                                    (fun _ ->
                                        checkpoint
                                            services
                                            spec
                                            $"goal {run} iteration {n}"
                                            (Some start)
                                            (Some previous))

                            let now =
                                match saved with
                                | Ok json -> decode GoalCodecs.checkpoint "checkpoint" json
                                | Error _ -> emptyCheckpoint

                            let results = ResizeArray<CheckResult>()

                            for index, c in List.indexed spec.Verify do
                                let! result = check services context spec n (index + 1) start now c
                                results.Add result

                            let iteration =
                                {
                                    Number = n
                                    Work = work
                                    Checkpoint = now
                                    Checks = List.ofSeq results
                                }

                            iterations.Add iteration

                            // The verdict is a step too. A goal that was stuck or blocked after this iteration
                            // and is driven again was resumed (a stuck or blocked run is driven only then): it
                            // goes on with another iteration instead of deciding the same again.
                            let verdictStep = $"{n}/verdict"

                            let decidedBefore =
                                context.Run.Steps
                                |> List.exists (fun s -> s.Id = verdictStep && (RunProgram.recorded s).IsSome)

                            let verdict = Goal.decide spec (List.ofSeq iterations)

                            let! _ =
                                context.Step (step verdictStep "verdict" (string verdict)) (fun _ ->
                                    Eff.ret (Ok(Json.String(string verdict))))

                            match verdict with
                            | Verdict.Next -> ()
                            | Verdict.Complete evidence ->
                                let output =
                                    Json.Object [ "checkpoint", Json.String now.Commit; "iterations", Json.int n ]

                                ended <- Some(ProgramEnd.Complete(output, evidence))
                            | Verdict.Stuck _
                            | Verdict.Blocked _ when decidedBefore -> ()
                            | Verdict.Stuck signal ->
                                match! context.Send $"stuck/{n}" (Command.Stick signal) with
                                | Accepted _ -> ended <- Some ProgramEnd.Suspend
                                | _ -> ()
                            | Verdict.Blocked questions ->
                                match! context.Send $"blocked/{n}" (Command.Block questions) with
                                | Accepted _ -> ended <- Some ProgramEnd.Suspend
                                | _ -> ()

                        return ended.Value
            })

    /// Starts a goal: checks its definition and creates its run (a root run of kind `goal`).
    let start
        (create: Attribution -> RunSpec -> Eff<HostEnv, Outcome>)
        (by: Attribution)
        (id: string)
        (spec: GoalSpec)
        : Eff<HostEnv, Result<string, string>> =
        eff {
            match Goal.validate spec with
            | _ :: _ as problems -> return Error(String.concat "; " problems)
            | [] ->
                let title =
                    let line = spec.Objective.Split('\n').[0].Trim()

                    if line.Length > 80 then
                        line.Substring(0, 79) + "…"
                    else
                        line

                let run: RunSpec =
                    {
                        Id = id
                        Kind = Kind
                        Title = title
                        Input = GoalCodecs.spec.Encode spec
                        Budget = spec.Budget
                        Parent = None
                        Depth = 0
                        MaxDepth = RunDefaults.MaxDepth
                    }

                match! create by run with
                | Accepted _ -> return Ok id
                | Rejected rejection -> return Error(string rejection)
                | Stopped -> return Error "the run host stopped"
        }
