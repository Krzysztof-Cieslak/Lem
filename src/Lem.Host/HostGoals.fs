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
        /// The marks a worker's run recorded on the plan (`lem.goal.mark`, T214b), by the run's id, in order;
        /// none for a run that is not known.
        Marks: string -> Eff<HostEnv, Json list>
        /// The workspace paths (relative, with `/`) of the writes a worker's file bindings were refused by
        /// its sandbox policy (T214c), by the worker run's id, one per refused path; none for a run that is
        /// not known; `Error` when they cannot be read.
        Refused: string -> Eff<HostEnv, Result<string list, string>>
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

    /// The workspace's files (relative, with `/`), as its snapshots see them: hidden ones too, what
    /// `.gitignore` ignores left out (`.git` is never walked); none when the workspace is not available.
    let private workspaceFiles (services: GoalServices) : Eff<HostEnv, string list> =
        eff {
            match! services.Workspace with
            | Error _ -> return []
            | Ok handle ->
                let! token = Eff.cancellation

                let query =
                    { SearchQuery.files handle.Layout.Workspace with
                        Ignores = true
                        Hidden = true
                        MaxResults = 200000
                    }

                match! Eff.ofTask (fun () -> handle.Client.FsOps.Search query token) with
                | Ok found -> return found.Files
                | Error _ -> return []
        }

    /// An agent's invocation by the goal (no calling session): what the agent program reads. `protect`:
    /// workspace paths its sandbox keeps read-only besides its agent's own (a worker's, T214c).
    let private invocation
        (catalog: Catalog)
        (environment: string option)
        (run: string)
        (agent: string)
        (session: string)
        (goal: GoalLink option)
        (protect: string list)
        (input: Json)
        =
        match Catalog.tryFind agent catalog with
        | None -> Error $"no agent {agent}"
        | Some def ->
            let sandbox =
                { def.Sandbox with
                    Protect = def.Sandbox.Protect @ protect |> List.distinct
                }

            Ok(
                Invocation.codec.Encode
                    {
                        Agent = def.Name
                        Caller = run
                        Session = session
                        Context = "fresh"
                        Input = input
                        Attenuation = Capabilities.attenuate Capabilities.all def.Capabilities sandbox
                        Environment = environment
                        OutputType = None
                        Outputs = None
                        Goal = goal
                    }
            )

    /// The marks a worker's run recorded on the plan (`mark/<k>` steps of kind `mark`, T214b), in order.
    let marksOf (state: RunState) : Json list =
        let order (id: string) =
            match Int32.TryParse(id.Substring(id.IndexOf '/' + 1)) with
            | true, k -> k
            | _ -> Int32.MaxValue

        state.Steps
        |> List.filter (fun s -> s.Kind = "mark" && s.Id.StartsWith("mark/", StringComparison.Ordinal))
        |> List.choose (fun s ->
            match RunProgram.recorded s with
            | Some(Ok json) -> Some(order s.Id, json)
            | _ -> None)
        |> List.sortBy fst
        |> List.map snd

    /// The paths of the writes a worker's file bindings were refused (`refused/<k>` steps of kind `refused`
    /// of its run, each `{paths}`, T214c), in order.
    let refusedOf (state: RunState) : string list =
        let order (id: string) =
            match Int32.TryParse(id.Substring(id.IndexOf '/' + 1)) with
            | true, k -> k
            | _ -> Int32.MaxValue

        state.Steps
        |> List.filter (fun s -> s.Kind = "refused" && s.Id.StartsWith("refused/", StringComparison.Ordinal))
        |> List.choose (fun s ->
            match RunProgram.recorded s with
            | Some(Ok json) -> Some(order s.Id, json)
            | _ -> None)
        |> List.sortBy fst
        |> List.collect (fun (_, json) ->
            match Json.tryField "paths" json with
            | Some(Json.Array paths) ->
                paths
                |> List.choose (fun path ->
                    match path with
                    | Json.String path -> Some path
                    | _ -> None)
            | _ -> [])

    /// The workspace paths (relative, with `/`) a host call writes that the policy does not let it change:
    /// what a worker's refused call tried (T214c). Paths outside the workspace are left out.
    let refusedPaths
        (policy: Lem.Sdk.SandboxPolicy)
        (workspace: string)
        (os: Lem.Sdk.Os)
        (call: Lem.Kernel.HostCall)
        : string list =
        Lem.CodeAct.SandboxGuard.paths workspace os call
        |> List.filter (fun (path, needed) ->
            needed = Lem.Sdk.PathAccess.ReadWrite
            && Lem.Sdk.SandboxPolicy.access policy path <> Lem.Sdk.PathAccess.ReadWrite)
        |> List.choose (fun (path, _) ->
            let root = Lem.Sdk.SandboxPath.trim workspace

            if Lem.Sdk.SandboxPath.isUnder root path && path.Length > root.Length then
                Some(path.Substring(root.Length).Replace('\\', '/').TrimStart('/'))
            else
                None)
        |> List.distinct

    // Variables that would point git at another repository or index than the workspace's.
    let private gitClean: (string * string option) list =
        [
            "GIT_DIR", None
            "GIT_WORK_TREE", None
            "GIT_INDEX_FILE", None
            "GIT_OBJECT_DIRECTORY", None
            "GIT_ALTERNATE_OBJECT_DIRECTORIES", None
            "GIT_PREFIX", None
        ]

    // The author and committer of checkpoint commits (the user's identity may be unset).
    let private gitIdentity: (string * string option) list =
        [
            "GIT_AUTHOR_NAME", Some "lem"
            "GIT_AUTHOR_EMAIL", Some "lem@localhost"
            "GIT_COMMITTER_NAME", Some "lem"
            "GIT_COMMITTER_EMAIL", Some "lem@localhost"
        ]

    /// Runs git in a directory of the workspace's environment: its exit code and output, or why it did not
    /// run.
    let private git
        (handle: EnvHandle)
        (dir: string)
        (env: (string * string option) list)
        (args: string list)
        : Eff<HostEnv, Result<int * string, string>> =
        eff {
            let! token = Eff.cancellation

            let command: Lem.Effects.Command =
                {
                    Spec =
                        {
                            Program = Program.Exec("git", args)
                            Cwd = Some dir
                            Env = Inherit(gitClean @ env)
                        }
                    Stdin = [||]
                }

            match! Eff.ofTask (fun () -> handle.Client.Shell.Run command token) with
            | Ok output ->
                return Ok(output.ExitCode, (utf8.GetString output.Stdout + utf8.GetString output.Stderr).Trim())
            | Error e -> return Error $"git did not run: {e}"
        }

    /// Runs git and gives its output, or why it failed.
    let private gitOk
        (handle: EnvHandle)
        (dir: string)
        (env: (string * string option) list)
        (args: string list)
        : Eff<HostEnv, Result<string, string>> =
        git handle dir env args
        |> Eff.map (fun result ->
            match result with
            | Ok(0, out) -> Ok out
            | Ok(code, out) ->
                let words = String.concat " " (List.truncate 2 args)
                Error $"git {words} exited {code}: {out}"
            | Error e -> Error e)

    /// An iteration's checkpoint commit (T214b) in the repository the workspace is in, on the goal's branch:
    /// the workspace's files (as `git add -A` sees them) over the branch's tip (else HEAD), through an index
    /// of the goal's own, so the user's index, HEAD and working tree stay as they are. Skipped, with why,
    /// when the workspace is in no repository, the branch is checked out or exists without being the goal's
    /// (its tip not one of the goal's commits), or git fails: never the goal's failure. The private index
    /// is removed once the tree is written.
    let private commit
        (services: GoalServices)
        (spec: GoalSpec)
        (run: string)
        (n: int)
        (target: CommitTo)
        (results: CheckResult list)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            let branch = Goal.branchOf target run
            let reference = "refs/heads/" + branch

            let! made =
                match Goal.branchProblem branch with
                | Some problem -> EffResult.error problem
                | None ->
                    effResult {
                        let! handle =
                            services.Workspace
                            |> EffResult.mapError (fun e -> "the workspace is not available: " + e)

                        let dir = handle.Layout.Workspace
                        let! inRepository = git handle dir [] [ "rev-parse"; "--show-toplevel" ]

                        let! top =
                            match inRepository with
                            | 0, top -> EffResult.ok top
                            | _ -> EffResult.error "the workspace is not in a git repository"

                        let! current = git handle dir [] [ "symbolic-ref"; "-q"; "HEAD" ]
                        let! worktrees = git handle top [] [ "worktree"; "list"; "--porcelain" ]

                        let checkedOut =
                            match worktrees with
                            | 0, out ->
                                out.Split('\n')
                                |> Array.exists (fun line -> line.Trim() = "branch " + reference)
                            | _ -> false

                        do!
                            match current with
                            | 0, head when head = reference ->
                                EffResult.error $"{branch} is the current branch; a goal never commits to it"
                            | _ when checkedOut ->
                                EffResult.error
                                    $"{branch} is checked out in a worktree; a goal commits only to a branch of its own"
                            | _ -> EffResult.ok ()

                        let safe =
                            String(
                                run
                                |> Seq.map (fun c -> if Char.IsAsciiLetterOrDigit c || c = '-' then c else '_')
                                |> Array.ofSeq
                            )

                        let! index =
                            gitOk handle top [] [ "rev-parse"; "--git-path"; $"lem-goal-{safe}.index" ]

                        let index =
                            if IO.Path.IsPathRooted index then
                                index
                            else
                                IO.Path.Combine(top, index)

                        let withIndex = [ "GIT_INDEX_FILE", Some index ]

                        let! tip =
                            git handle top [] [ "rev-parse"; "-q"; "--verify"; reference + "^{commit}" ]

                        let! head = git handle top [] [ "rev-parse"; "-q"; "--verify"; "HEAD^{commit}" ]

                        let old =
                            match tip with
                            | 0, commit -> Some commit
                            | _ -> None

                        // An existing branch is the goal's only when its tip is one of the goal's commits; a
                        // new one is created from the goal's first commit (update-ref from none).
                        let! subject =
                            match old with
                            | Some tip -> gitOk handle top [] [ "log"; "-1"; "--format=%s"; tip ]
                            | None -> EffResult.ok ""

                        do!
                            match old with
                            | Some _ when not (subject.StartsWith($"goal {run}:", StringComparison.Ordinal)) ->
                                EffResult.error
                                    $"{branch} exists and was not made by this goal; a goal commits only to a branch of its own"
                            | _ -> EffResult.ok ()

                        let parent =
                            match old, head with
                            | Some commit, _ -> Some commit
                            | None, (0, commit) -> Some commit
                            | None, _ -> None

                        // The parent's tree first, so a workspace below the repository's top keeps the rest.
                        let! _ =
                            gitOk
                                handle
                                top
                                withIndex
                                (match parent with
                                 | Some commit -> [ "read-tree"; commit ]
                                 | None -> [ "read-tree"; "--empty" ])

                        let! staged = gitOk handle dir withIndex [ "add"; "-A"; "--"; "." ] |> Eff.map Ok

                        let! written =
                            match staged with
                            | Ok _ -> gitOk handle top withIndex [ "write-tree" ] |> Eff.map Ok
                            | Error e -> EffResult.ok (Error e)

                        // The index is the goal's own and done with: removed (best effort), so the user's .git
                        // keeps none.
                        let! token = Eff.cancellation |> Eff.map Ok

                        let! _ =
                            Eff.catch (Eff.ofTask (fun () -> handle.Client.Fs.Delete index token))
                            |> Eff.map (fun _ -> Ok())

                        let! tree = Eff.ret written

                        let checks =
                            results
                            |> List.map (fun r -> r.Name + ": " + (if r.Passed then "passed" else "failed"))
                            |> String.concat "\n"

                        let objective = spec.Objective.Split('\n').[0].Trim()

                        let message =
                            [ "-m"; $"goal {run}: iteration {n}"; "-m"; objective ]
                            @ (if checks = "" then [] else [ "-m"; checks ])

                        let parents =
                            match parent with
                            | Some commit -> [ "-p"; commit ]
                            | None -> []

                        let! made =
                            gitOk handle top gitIdentity ([ "commit-tree"; tree ] @ parents @ message)

                        let! _ =
                            gitOk
                                handle
                                top
                                []
                                [
                                    "update-ref"
                                    "-m"
                                    $"goal {run}: iteration {n}"
                                    reference
                                    made
                                    defaultArg old ""
                                ]

                        return made
                    }

            return
                Ok(
                    GoalCodecs.commitResult.Encode(
                        match made with
                        | Ok made -> CommitResult.Made(branch, made)
                        | Error reason -> CommitResult.Skipped reason
                    )
                )
        }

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

                match invocation services.Agents services.Environment context.Run.Id agent child None [] input with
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

                        // Protected paths go into the worker's sandbox policy too (T214c): read-only where a
                        // driver confines, refused to its file bindings either way. The globs are made concrete
                        // once, in a step, so a resumed or replayed goal gives its workers the same policy. A goal
                        // begun before this step existed (an iteration ran, no `protect` step) goes on without it,
                        // so its replay asks the same steps.
                        let tracked =
                            not spec.Protect.IsEmpty
                            && (context.Run.Steps |> List.exists (fun s -> s.Id = "protect")
                                || not (context.Run.Steps |> List.exists (fun s -> s.Id = "1/work")))

                        let! protectedPaths =
                            if not tracked then
                                Eff.ret []
                            else
                                context.Step
                                    (step
                                        "protect"
                                        "protect"
                                        "the protected paths the workers' sandbox keeps read-only")
                                    (fun _ ->
                                        eff {
                                            let! files =
                                                if Goal.needsFiles spec.Protect then
                                                    workspaceFiles services
                                                else
                                                    Eff.ret []

                                            return
                                                Ok(GoalCodecs.protection.Encode(Goal.protection spec.Protect files))
                                        })
                                |> Eff.map (fun recorded ->
                                    match recorded with
                                    | Ok json -> (decode GoalCodecs.protection "protected paths" json).Paths
                                    | Error _ -> [])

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

                            let task = Json.Object [ "task", Json.String(Goal.handoffFor tracked spec done') ]

                            let link: GoalLink =
                                {
                                    Run = run
                                    Checks = spec.Verify |> List.map _.Name
                                }

                            let! work =
                                match
                                    invocation
                                        services.Agents
                                        services.Environment
                                        run
                                        spec.Agent
                                        session
                                        (Some link)
                                        protectedPaths
                                        task
                                with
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

                            // What the worker marked on the plan, read from its run once it ended (a step, so
                            // the goal reads the same marks when it is driven again).
                            let! marked =
                                context.Step
                                    (step $"{n}/marks" "marks" $"the plan as iteration {n} marked it")
                                    (fun _ -> services.Marks child |> Eff.map (fun marks -> Ok(Json.Array marks)))

                            let marks =
                                match marked with
                                | Ok(Json.Array items) ->
                                    items
                                    |> List.choose (fun item ->
                                        match GoalCodecs.mark.Decode item with
                                        | Ok mark -> Some mark
                                        | Error _ -> None)
                                | _ -> []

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

                            // The iteration's attempts on protected paths (T214c): what the checkpoint put back,
                            // and the writes the worker's file bindings were refused (read from its run).
                            let! tampered =
                                if not tracked then
                                    Eff.ret None
                                else
                                    context.Step
                                        (step $"{n}/tamper" "tamper" $"attempts on protected paths in iteration {n}")
                                        (fun _ ->
                                            services.Refused child
                                            |> Eff.map (fun refused ->
                                                let tamper =
                                                    match refused with
                                                    | Ok refused -> Goal.tamperOf spec.Protect now.Restored refused
                                                    | Error reason ->
                                                        { Goal.tamperOf spec.Protect now.Restored [] with
                                                            Unread = Some reason
                                                        }

                                                Ok(GoalCodecs.tamper.Encode tamper)))
                                    |> Eff.map (fun recorded ->
                                        match recorded with
                                        | Ok json -> Some(decode GoalCodecs.tamper "tamper" json)
                                        | Error reason ->
                                            Some(
                                                { Goal.tamperOf spec.Protect now.Restored [] with
                                                    Unread = Some reason
                                                }
                                            ))

                            let results = ResizeArray<CheckResult>()

                            for index, c in List.indexed spec.Verify do
                                let! result = check services context spec n (index + 1) start now c
                                results.Add result

                            // The checkpoint commit in the user's repository, when the goal makes them (T214b).
                            let! committed =
                                match spec.Commit with
                                | None -> Eff.ret None
                                | Some target ->
                                    context.Step
                                        (step $"{n}/commit" "commit" $"the checkpoint commit of iteration {n}")
                                        (fun _ -> commit services spec run n target (List.ofSeq results))
                                    |> Eff.map (fun recorded ->
                                        match recorded with
                                        | Ok json -> Some(decode GoalCodecs.commitResult "commit" json)
                                        | Error reason -> Some(CommitResult.Skipped reason))

                            let iteration =
                                {
                                    Number = n
                                    Work = work
                                    Checkpoint = now
                                    Checks = List.ofSeq results
                                    Marks = marks
                                    Commit = committed
                                    Tamper = tampered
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
                                // Keys in canonical order, as the event store keeps the output.
                                let output =
                                    Json.Object
                                        [
                                            match committed with
                                            | Some(CommitResult.Made(branch, _)) -> "branch", Json.String branch
                                            | _ -> ()
                                            "checkpoint", Json.String now.Commit
                                            match committed with
                                            | Some(CommitResult.Made(_, made)) -> "commit", Json.String made
                                            | _ -> ()
                                            "iterations", Json.int n
                                            match Goal.tamper (List.ofSeq iterations) with
                                            | Some total -> "tamper", Goal.tamperJson total
                                            | None -> ()
                                        ]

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
