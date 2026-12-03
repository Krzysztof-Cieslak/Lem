namespace Lem.Host

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Lem.Contracts
open Lem.Grants
open Lem.Effects

/// What a workflow test expects of its run (`lem test`, T408).
type TestExpectation =
    {
        /// The run's status in a word (`complete`, `failed`, …: `RunTimeline.status`).
        Status: string option
        /// Text the failure's reason holds.
        Failure: string option
        /// The result holds these members (recursively; lists and other values exactly).
        Result: Json option
        /// Nodes that ran (their step, or a step ending in `/<name>`, ended done).
        Ran: string list
        /// Nodes that were skipped.
        Skipped: string list
        /// Nodes that did not run at all.
        NotRan: string list
        /// How many approvals were asked.
        Approvals: int option
        /// An agent test's output holds these members (T408b).
        Output: Json option
        /// Files of the workspace after the run: their text, or `null` for none (T408b).
        Files: (string * Json) list
        /// Safe-output intents by kind: how many, or a list of what each holds (T408b).
        Outputs: (string * Json) list
    }

/// A workflow test (`lem test`, T408): a workflow (by name, or its IR), its inputs, the files its
/// workspace starts with, the fakes that stand for its work, and what it expects.
type WorkflowTest =
    {
        Name: string
        Workflow: Json
        Inputs: Json
        Files: (string * string) list
        /// Command lines' fakes: a glob (`*` any text) and the node's value (`{stdout, exitCode, ...}`; an
        /// exit code other than 0 fails the node, as a command does).
        Commands: (string * Json) list
        /// Agents' answers by agent: one (every call) or a list (in order).
        Agents: (string * Json) list
        /// Every goal's value (`{iterations, diff}`), unless a node's own is given.
        Goals: Json option
        /// Values by node path (`fix`, `rounds/2/review`) or id: any kind; `{"error": "..."}` fails it.
        Nodes: (string * Json) list
        /// Commands without a fake run for real (otherwise they fail the test).
        RealCommands: bool
        /// Whether approval gates are approved.
        Approve: bool
        /// An agent test's agent (T408b): it runs, its model answers with `Model`.
        Agent: string option
        /// The scripted model's replies: cells (or `{text}`), in order.
        Model: ScriptedModel.Reply list
        Expect: TestExpectation
    }

    override this.ToString() = "workflow test " + this.Name

/// A test's outcome: its problems (none when it passed), and how long it took.
type TestOutcome =
    {
        Test: string
        File: string
        Problems: string list
        Millis: int64
        Run: string option
    }

    member this.Passed = this.Problems.IsEmpty

[<RequireQualifiedAccess>]
module WorkflowTesting =
    let private intOf (json: Json) : int option =
        match Codec.int.Decode json with
        | Ok i -> Some i
        | Error _ -> None

    let private text (name: string) (json: Json) =
        match Json.tryField name json with
        | Some(Json.String s) -> Some s
        | _ -> None

    let private strings (name: string) (json: Json) =
        match Json.tryField name json with
        | Some(Json.Array items) ->
            items
            |> List.choose (fun i ->
                match i with
                | Json.String s -> Some s
                | _ -> None)
        | Some(Json.String s) -> [ s ]
        | _ -> []

    let private members (name: string) (json: Json) =
        match Json.tryField name json with
        | Some(Json.Object fields) -> fields
        | _ -> []

    let private known =
        [
            "name"
            "workflow"
            "inputs"
            "files"
            "fakes"
            "approve"
            "expect"
            "agent"
            "input"
            "model"
            "outputs"
        ]

    /// One test of a file's JSON (`fallback` names it when it has no `name`).
    let parseOne (fallback: string) (json: Json) : Result<WorkflowTest, string list> =
        match json with
        | Json.Object fields ->
            let problems = ResizeArray<string>()

            for k, _ in fields do
                if not (List.contains k known) then
                    let names = String.concat ", " known
                    problems.Add $"unknown member {k} (known: {names})"

            let fakes = Json.tryField "fakes" json |> Option.defaultValue (Json.Object [])
            let expect = Json.tryField "expect" json |> Option.defaultValue (Json.Object [])

            let agent = text "agent" json

            // An agent test (T408b): the agent as the one node of a workflow; its output the result.
            let workflow =
                match Json.tryField "workflow" json, agent with
                | Some(Json.String name), None when name.Trim() <> "" -> Json.String name
                | Some(Json.Object _ as ir), None -> ir
                | None, Some agent ->
                    Json.Object
                        [
                            "name", Json.String("test-" + agent)
                            "nodes",
                            Json.Object
                                [
                                    "agent",
                                    Json.Object
                                        [
                                            "agent", Json.String agent
                                            "input", Json.tryField "input" json |> Option.defaultValue (Json.String "")
                                        ]
                                ]
                            "result", Json.String "${{ agent }}"
                            match Json.tryField "outputs" json with
                            | Some outputs -> "outputs", outputs
                            | None -> ()
                        ]
                | Some _, Some _ ->
                    problems.Add "a test is of a workflow or of an agent, not both"
                    Json.Null
                | _ ->
                    problems.Add "workflow: a workflow's name, or its IR (or agent: an agent's name)"
                    Json.Null

            let model =
                match Json.tryField "model" json with
                | Some(Json.Array items) ->
                    items
                    |> List.choose (fun item ->
                        match item with
                        | Json.String code -> Some(ScriptedModel.Reply.Cell code)
                        | Json.Object _ ->
                            match text "text" item with
                            | Some reply -> Some(ScriptedModel.Reply.Text reply)
                            | None ->
                                problems.Add "model: a cell's code, or {text}"
                                None
                        | _ ->
                            problems.Add "model: a cell's code, or {text}"
                            None)
                | Some _ ->
                    problems.Add "model: a list of replies"
                    []
                | None -> []

            if agent.IsSome && model.IsEmpty then
                problems.Add "model: an agent test scripts its model's replies"

            let approvals =
                match Json.tryField "approvals" expect with
                | Some n -> intOf n
                | None -> None

            if problems.Count > 0 then
                Error(List.ofSeq problems)
            else
                Ok
                    {
                        Name = text "name" json |> Option.defaultValue fallback
                        Workflow = workflow
                        Inputs = Json.tryField "inputs" json |> Option.defaultValue (Json.Object [])
                        Files =
                            members "files" json
                            |> List.choose (fun (k, v) ->
                                match v with
                                | Json.String s -> Some(k, s)
                                | _ -> None)
                        Commands = members "commands" fakes
                        Agents = members "agents" fakes
                        Goals = Json.tryField "goals" fakes
                        Nodes = members "nodes" fakes
                        RealCommands =
                            (match Json.tryField "realCommands" fakes with
                             | Some(Json.Bool b) -> b
                             | _ -> false)
                        Approve =
                            (match Json.tryField "approve" json with
                             | Some(Json.Bool b) -> b
                             | _ -> true)
                        Agent = agent
                        Model = model
                        Expect =
                            {
                                Status = text "status" expect
                                Failure = text "failure" expect
                                Result = Json.tryField "result" expect
                                Ran = strings "ran" expect
                                Skipped = strings "skipped" expect
                                NotRan = strings "notRan" expect
                                Approvals = approvals
                                Output = Json.tryField "output" expect
                                Files = members "files" expect
                                Outputs = members "outputs" expect
                            }
                    }
        | _ -> Error [ "a test: an object" ]

    /// A file's tests: one object, or a list of them.
    let parse (fileName: string) (textOf: string) : Result<WorkflowTest list, string list> =
        let stem =
            let name = Path.GetFileName fileName

            if name.EndsWith(".test.json", StringComparison.OrdinalIgnoreCase) then
                name.Substring(0, name.Length - ".test.json".Length)
            else
                Path.GetFileNameWithoutExtension name

        match Json.parse textOf with
        | Error e -> Error [ string e ]
        | Ok(Json.Array items) ->
            let parsed = items |> List.mapi (fun i item -> parseOne $"{stem} #{i + 1}" item)

            match
                parsed
                |> List.collect (fun r ->
                    match r with
                    | Error es -> es
                    | Ok _ -> [])
            with
            | [] -> Ok(parsed |> List.choose Result.toOption)
            | problems -> Error problems
        | Ok json -> parseOne stem json |> Result.map List.singleton

    /// Whether `glob` (`*` any text) matches the whole of `text`.
    let globMatches (glob: string) (text: string) : bool =
        let pattern =
            "^"
            + (Text.RegularExpressions.Regex.Escape glob).Replace(@"\*", "[\s\S]*")
            + "$"

        Text.RegularExpressions.Regex.IsMatch(text, pattern)

    let private failed (value: Json) =
        match Json.tryField "error" value with
        | Some(Json.String reason) -> Some reason
        | _ -> None

    /// A command fake's value as a command node's: `{exitCode, output, stderr, stdout}`; an exit code other
    /// than 0 fails it.
    let private commandValue (value: Json) : Result<Json, string> =
        let field name =
            text name value |> Option.defaultValue ""

        let exitCode =
            Json.tryField "exitCode" value |> Option.bind intOf |> Option.defaultValue 0

        let stdout = field "stdout"
        let stderr = field "stderr"

        if exitCode <> 0 then
            Error $"exit code {exitCode}: {stderr}"
        else
            Ok(
                Json.Object
                    [
                        "exitCode", Json.int exitCode
                        "output", Json.String(text "output" value |> Option.defaultValue (stdout + stderr))
                        "stderr", Json.String stderr
                        "stdout", Json.String stdout
                    ]
            )

    /// The fakes of a test, as the host takes them (`HostOptions.WorkflowFake`): nodes by path or id
    /// first, then commands by glob, agents by name and goals; what is not faked fails the node (but
    /// sub workflows and script nodes, which run, and commands with `realCommands`).
    let fakes (test: WorkflowTest) : FakeCall -> Result<Json, string> option =
        let calls = Collections.Concurrent.ConcurrentDictionary<string, int>()

        fun call ->
            let id = call.Path.Split('/') |> Array.last

            let byNode =
                test.Nodes
                |> List.tryFind (fun (path, _) -> path = call.Path)
                |> Option.orElse (test.Nodes |> List.tryFind (fun (path, _) -> path = id))

            match byNode with
            | Some(_, value) ->
                match failed value with
                | Some reason -> Some(Error reason)
                | None when call.Kind = "run" -> Some(commandValue value)
                | None -> Some(Ok value)
            | None ->
                match call.Kind with
                | "run" ->
                    match test.Commands |> List.tryFind (fun (glob, _) -> globMatches glob call.Key) with
                    | Some(_, value) -> Some(commandValue value)
                    | None when test.RealCommands -> None
                    | None -> Some(Error $"no fake for the command {call.Key} (fakes.commands)")
                | "agent" when test.Agent = Some call.Key && call.Path = "agent" -> None
                | "agent" ->
                    match test.Agents |> List.tryFind (fun (name, _) -> name = call.Key) with
                    | Some(_, Json.Array answers) ->
                        let n = calls.AddOrUpdate(call.Key, 1, (fun _ k -> k + 1))

                        match List.tryItem (n - 1) answers with
                        | Some value ->
                            match failed value with
                            | Some reason -> Some(Error reason)
                            | None -> Some(Ok value)
                        | None ->
                            Some(Error $"no answer {n} for the agent {call.Key} (fakes.agents gives {answers.Length})")
                    | Some(_, value) ->
                        match failed value with
                        | Some reason -> Some(Error reason)
                        | None -> Some(Ok value)
                    | None -> Some(Error $"no fake for the agent {call.Key} at {call.Path} (fakes.agents)")
                | "goal" ->
                    match test.Goals with
                    | Some value ->
                        match failed value with
                        | Some reason -> Some(Error reason)
                        | None -> Some(Ok value)
                    | None -> Some(Error $"no fake for the goal at {call.Path} (fakes.goals or fakes.nodes)")
                // Sub workflows run; so do script nodes (T407c): deterministic code, no workspace writes.
                | "sub"
                | "script" -> None
                | kind -> Some(Error $"no fake for the {kind} {call.Key} at {call.Path} (fakes.nodes)")

    /// Whether `actual` holds `expected`: objects member by member (recursively), anything else exactly.
    let rec holds (expected: Json) (actual: Json) : bool =
        match expected, actual with
        | Json.Object want, Json.Object have ->
            want
            |> List.forall (fun (k, v) ->
                match have |> List.tryFind (fun (name, _) -> name = k) with
                | Some(_, value) -> holds v value
                | None -> false)
        | _ -> Json.canonicalize expected = Json.canonicalize actual

    /// What is wrong with a run, by a test's expectations; none when it holds them.
    let check
        (expect: TestExpectation)
        (state: Lem.Runs.RunState)
        (approvals: int)
        (files: (string * string option) list)
        : string list =
        let names (outcome: Lem.Runs.Step -> bool) =
            state.Steps |> List.filter outcome |> List.map _.Id

        let named (ids: string list) (name: string) =
            ids |> List.exists (fun id -> id = name || id.EndsWith("/" + name))

        // A skipped node is a step of kind `skip` (its reason its value).
        let done' =
            names (fun s ->
                match s.Status with
                | Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Done _) -> s.Kind <> "skip"
                | _ -> false)

        let skipped =
            names (fun s ->
                match s.Status with
                | Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Skipped _) -> true
                | Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Done _) -> s.Kind = "skip"
                | _ -> false)

        let all = state.Steps |> List.map _.Id
        let status = Lem.Runs.RunTimeline.status state

        [
            // A failure the test did not expect: why, first.
            match state.Status, expect.Status, expect.Failure with
            | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason), (None | Some "complete"), None ->
                $"the run failed: {reason}"
            | _ -> ()

            match expect.Status with
            | Some want when want <> status ->
                let why =
                    match state.Status with
                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) -> $" ({reason})"
                    | _ -> ""

                $"status: expected {want}, the run is {status}{why}"
            | _ -> ()

            match expect.Failure, state.Status with
            | Some want, Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed reason) when not (reason.Contains want) ->
                $"failure: expected it to say {want}, it says {reason}"
            | Some _, Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Failed _) -> ()
            | Some want, _ -> $"failure: expected a failure saying {want}, the run is {status}"
            | None, _ -> ()

            match expect.Result, state.Status with
            | Some want, Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) when not (holds want output) ->
                $"result: expected it to hold {Json.serializeCanonical want}, it is {Json.serializeCanonical output}"
            | Some _, Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
            | Some _, _ -> $"result: the run did not complete ({status})"
            | None, _ -> ()

            for name in expect.Ran do
                if not (named done' name) then
                    $"ran: {name} did not run to its end"

            for name in expect.Skipped do
                if not (named skipped name) then
                    $"skipped: {name} was not skipped"

            for name in expect.NotRan do
                if named all name && not (named skipped name) then
                    $"notRan: {name} ran"

            match expect.Approvals with
            | Some want when want <> approvals -> $"approvals: expected {want} asked, {approvals} were"
            | _ -> ()

            // An agent test's output: the run's result, the agent's output.
            match expect.Output, state.Status with
            | Some want, Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) when not (holds want output) ->
                $"output: expected it to hold {Json.serializeCanonical want}, it is {Json.serializeCanonical output}"
            | Some _, Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete _) -> ()
            | Some _, _ -> $"output: the agent did not finish ({status})"
            | None, _ -> ()

            for name, want in expect.Files do
                match want, files |> List.tryFind (fun (n, _) -> n = name) |> Option.bind snd with
                | Json.Null, Some _ -> $"files: {name} exists"
                | Json.Null, None -> ()
                | Json.String text, Some actual when actual.Replace("\r\n", "\n") = text -> ()
                | Json.String text, Some actual ->
                    let found = Json.quote (actual.Replace("\r\n", "\n"))
                    let wanted = Json.quote text
                    $"files: {name} is {found}, not {wanted}"
                | Json.String _, None -> $"files: no {name}"
                | _, _ -> $"files: {name}: expected its text, or null"

            // Safe-output intents (recorded by agents, or by fakes' `$outputs`), by kind.
            let intents (kind: string) =
                state.Steps
                |> List.filter (fun s -> s.Kind = "intent" && s.Id.StartsWith("outputs/" + kind + "/"))
                |> List.sortBy _.Seq
                |> List.choose (fun s ->
                    match s.Status with
                    | Lem.Runs.StepStatus.Ended(Lem.Runs.StepOutcome.Done value) -> Some value
                    | _ -> None)

            for kind, want in expect.Outputs do
                let have = intents kind

                match want with
                | Json.Array items when items.Length <> have.Length ->
                    $"outputs: expected {items.Length} {kind}, {have.Length} were asked for"
                | Json.Array items ->
                    for i, (w, h) in List.indexed (List.zip items have) do
                        if not (holds w h) then
                            $"outputs: {kind} {i + 1} is {Json.serializeCanonical h}, not holding {Json.serializeCanonical w}"
                | count ->
                    match Codec.int.Decode count with
                    | Ok n when n <> have.Length -> $"outputs: expected {n} {kind}, {have.Length} were asked for"
                    | Ok _ -> ()
                    | Error _ -> $"outputs.{kind}: a count, or a list of what each holds"

            // The workflow's limits hold for fakes too: at most `max` of a kind.
            match Json.tryField "workflow" state.Input |> Option.bind (Json.tryField "outputs") with
            | Some(Json.Object declared) ->
                for kind, decl in declared do
                    let max =
                        match Json.tryField "max" decl |> Option.map Codec.int.Decode with
                        | Some(Ok n) -> n
                        | _ -> 1

                    let asked = (intents kind).Length

                    if asked > max then
                        $"outputs: the workflow allows at most {max} {kind}, {asked} were asked for"
            | _ -> ()
        ]

    let private git (dir: string) (args: string list) : Eff<HostEnv, Result<unit, string>> =
        eff {
            let! ran =
                Shell.run
                    {
                        Spec =
                            {
                                Program = Exec("git", args)
                                Cwd = Some dir
                                Env = Inherit Lem.Sdk.CopyCommands.identity
                            }
                        Stdin = [||]
                    }

            match ran with
            | Error e -> return Error(string e)
            | Ok output when output.ExitCode <> 0 ->
                let words = String.concat " " args
                return Error $"git {words}: {output.Stderr}"
            | Ok _ -> return Ok()
        }

    /// Copies a directory's files (text) below `into`; nothing when it does not exist.
    let rec private copyDir (from: string) (into: string) : Eff<HostEnv, Result<unit, string>> =
        eff {
            match! Fs.list from with
            | Error _ -> return Ok()
            | Ok entries ->
                match! Fs.createDirectory into with
                | Error e -> return Error(string e)
                | Ok() ->
                    let mutable result = Ok()

                    for entry in entries do
                        if result.IsOk then
                            let target = Path.Combine(into, entry.Name)

                            match entry.Kind with
                            | EntryKind.Directory ->
                                let! copied = copyDir entry.Path target
                                result <- copied
                            | EntryKind.File ->
                                match! Fs.readText entry.Path with
                                | Ok content ->
                                    let! written = Fs.writeText target content
                                    result <- written |> Result.mapError string
                                | Error e -> result <- Error(string e)
                            | _ -> ()

                    return result
        }

    /// Deletes a directory and what is in it (best effort).
    let rec private deleteTree (dir: string) : Eff<HostEnv, unit> =
        eff {
            match! Fs.list dir with
            | Error _ -> ()
            | Ok entries ->
                for entry in entries do
                    if entry.Kind = EntryKind.Directory then
                        do! deleteTree entry.Path

                for entry in entries do
                    if entry.Kind <> EntryKind.Directory then
                        let! _ = Fs.delete entry.Path
                        ()

                let! _ = Fs.delete dir
                ()
        }

    let private writeFile (path: string) (content: string) : Eff<HostEnv, Result<unit, string>> =
        eff {
            match! Fs.createDirectory (Path.GetDirectoryName path |> nonNull) with
            | Error e -> return Error(string e)
            | Ok() ->
                let! written = Fs.writeText path content
                return written |> Result.mapError string
        }

    /// The test's workspace (a git repository with the project's `.lem` and the test's files) and data
    /// directory (the host's workflows and agents), under `root`.
    let private prepare
        (options: HostOptions)
        (test: WorkflowTest)
        (root: string)
        : Eff<HostEnv, Result<string * string, string>> =
        effResult {
            let workspace = Path.Combine(root, "work")
            let data = Path.Combine(root, "data")
            do! Fs.createDirectory workspace |> EffResult.mapError string
            do! copyDir (Path.Combine(options.Workspace, ".lem")) (Path.Combine(workspace, ".lem"))

            for name, content in test.Files do
                do! writeFile (Path.Combine(workspace, name)) content

            do! writeFile (Path.Combine(workspace, ".lem-test")) (test.Name + "\n")
            do! git workspace [ "init"; "-q" ]
            do! git workspace [ "add"; "-A" ]
            do! git workspace [ "commit"; "-q"; "-m"; "the test's workspace" ]
            do! copyDir (Path.Combine(options.Paths.Data, "workflows")) (Path.Combine(data, "workflows"))
            do! copyDir (Path.Combine(options.Paths.Data, "agents")) (Path.Combine(data, "agents"))
            return workspace, data
        }

    /// Runs one test in a host of its own: a fresh workspace and data directory (under the host's data
    /// directory, `tests/<id>`, removed after), the installed components shared, the test's fakes.
    /// `options` is the host the tests are for.
    let run
        (options: HostOptions)
        (file: string)
        (test: WorkflowTest)
        (cancellation: CancellationToken)
        : Task<TestOutcome> =
        let env = Host.environment options (Scope.ofCancellation cancellation)

        Eff.run
            env
            (eff {
                let! started = Clock.now
                let! id = Ids.newId
                let root = Path.Combine(options.Paths.Data, "tests", string id)

                let outcome (problems: string list) (run: string option) =
                    eff {
                        let! ended = Clock.now

                        return
                            {
                                Test = test.Name
                                File = file
                                Problems = problems
                                Millis = (ended.UnixMicroseconds - started.UnixMicroseconds) / 1000L
                                Run = run
                            }
                    }

                let! result =
                    eff {
                        match! prepare options test root with
                        | Error e -> return! outcome [ $"preparing the test's workspace: {e}" ] None
                        | Ok(workspace, data) ->
                            let options =
                                { options with
                                    Workspace = workspace
                                    Paths =
                                        { HostPaths.under data with
                                            Runtimes = options.Paths.Runtimes
                                        }
                                    WorkflowFake = Some(fakes test)
                                }

                            // An agent test's model: the script, as one of the Claude API's catalog (no key leaves).
                            let options =
                                if test.Model.IsEmpty then
                                    options
                                else
                                    { options with
                                        Http = fst (ScriptedModel.http options.Clock test.Model options.Http)
                                        Explicit =
                                            (options.Explicit
                                             |> List.filter (fun (slot, _) -> slot <> "model.role.main"))
                                            @ [ "model.role.main", Json.String ScriptedModel.ModelId ]
                                        Keyring = Lem.Effects.Fakes.InMemoryKeyring(65536).Keyring
                                        HostVariables =
                                            Lem.Effects.Fakes.InMemoryVariables.create
                                                [ "ANTHROPIC_API_KEY", "lem-test" ]
                                    }

                            match! Eff.ofTask (fun () -> Commands.trust options workspace) with
                            | Error e -> return! outcome [ $"trusting the test's workspace: {e}" ] None
                            | Ok _ ->
                                match! Eff.ofTask (fun () -> Host.start options) with
                                | Error errors -> return! outcome (errors |> List.map (fun e -> "the host: " + e)) None
                                | Ok host ->
                                    let mutable approvals = 0

                                    let io: RunIo =
                                        {
                                            Show = ignore
                                            Answer =
                                                fun request ->
                                                    let approval = request.Action.Value = "workflow.approval"

                                                    if approval then
                                                        Interlocked.Increment &approvals |> ignore

                                                    let allow = not approval || test.Approve

                                                    Task.FromResult(
                                                        Some
                                                            {
                                                                Effect =
                                                                    if allow then
                                                                        GrantEffect.Allow
                                                                    else
                                                                        GrantEffect.Deny
                                                                Scope = ScopeChoice.Once
                                                                Resource = None
                                                                Expires = None
                                                                Reason =
                                                                    if allow then
                                                                        None
                                                                    else
                                                                        Some "the test refuses approvals"
                                                            }
                                                    )
                                            Decide = fun _ -> Task.FromResult None
                                            Interrupt = cancellation
                                        }

                                    let! ran =
                                        Eff.ofTask (fun () ->
                                            Headless.workflowWith false host test.Workflow test.Inputs io cancellation)

                                    let! checkedOutcome =
                                        match ran with
                                        | Error e -> outcome [ e ] None
                                        | Ok ended ->
                                            // The run's state as its actor has it, once it settled as the follower saw.
                                            let read () =
                                                Eff.ofTask (fun () ->
                                                    Eff.run
                                                        (Host.within host cancellation)
                                                        (Lem.Runs.Host.RunHost.state host.Runs ended.Run))

                                            let rec settle (tries: int) =
                                                eff {
                                                    let! snapshot = read ()

                                                    if snapshot.State.Status = ended.Status || tries = 0 then
                                                        return snapshot.State
                                                    else
                                                        do! Clock.sleep (TimeSpan.FromMilliseconds 20.0)
                                                        return! settle (tries - 1)
                                                }

                                            eff {
                                                let! state = settle 500

                                                // The files the test expects something of, as the run left them.
                                                let! files =
                                                    test.Expect.Files
                                                    |> Eff.traverse (fun (name, _) ->
                                                        Fs.readText (Path.Combine(workspace, name))
                                                        |> Eff.map (fun read -> name, Result.toOption read))

                                                return!
                                                    outcome (check test.Expect state approvals files) (Some ended.Run)
                                            }

                                    do! Eff.ofTask (fun () -> task { do! Host.stop host })
                                    return checkedOutcome
                    }

                do! deleteTree root
                return result
            })
