/// The process entry point (the imperative shell): reads the process's variables and directory once,
/// writes to the console, handles Ctrl+C, and runs what `Cli.parse` asks for.
module Lem.Cli.Program

open System
open System.Collections
open System.IO
open System.Threading
open System.Threading.Tasks
open Lem
open Lem.Auth
open Lem.Contracts
open Lem.Envd.Live
open Lem.Grants
open Lem.Host
open Lem.Tui.Live

let private console = obj ()

/// A line on standard error, whole, whoever writes it.
let private show (line: string) =
    lock console (fun () -> stderr.WriteLine line)

/// What the entry point reads from the process, once.
let private facts () : ProcessFacts =
    let variables =
        [
            for entry in Environment.GetEnvironmentVariables() |> Seq.cast<DictionaryEntry> do
                match entry.Key, entry.Value with
                | (:? string as name), (:? string as value) -> name, value
                | _ -> ()
        ]
        |> List.sortBy fst

    let processPath =
        Environment.ProcessPath
        |> Option.ofObj
        |> Option.defaultValue Product.binaryName

    // On the JIT the process is `dotnet` running this assembly: envd starts the same way.
    let jit =
        String.Equals(Path.GetFileNameWithoutExtension processPath, "dotnet", StringComparison.OrdinalIgnoreCase)

    {
        Variables = variables
        CurrentDirectory = Directory.GetCurrentDirectory()
        Binary = processPath
        BinaryArgs =
            if jit then
                [ Path.Combine(AppContext.BaseDirectory, Product.binaryName + ".dll") ]
            else
                []
    }

/// Asks the person at the terminal to answer a grant request (what it asks, its evidence; once, for the
/// session, or no); nobody can when input is redirected, and the run withdraws it, saying so.
let private answer (request: GrantRequest) : Task<GrantAnswer option> =
    if Console.IsInputRedirected then
        Task.FromResult None
    else
        Task.Run(fun () ->
            lock console (fun () ->
                for line in GrantPrompts.lines request do
                    stderr.WriteLine line

                stderr.Write(GrantPrompts.question request)
                stderr.Flush()

                let reply = stdin.ReadLine() |> Option.ofObj |> Option.defaultValue ""
                Some(GrantPrompts.parse request reply)))

/// Asks the person at the terminal what happened to a call that was running when the host stopped;
/// nobody can when input is redirected.
let private decide (card: Lem.CodeAct.OutcomeUnknown) : Task<Lem.CodeAct.OutcomeAnswer option> =
    if Console.IsInputRedirected then
        show $"  ! {card.Question} (needs a person's decision)"
        Task.FromResult None
    else
        Task.Run(fun () ->
            lock console (fun () ->
                stderr.WriteLine $"? {card.Question}"

                let action = card.Call.Action.Split('\n') |> Array.truncate 8

                for line in action do
                    stderr.WriteLine $"    {line}"

                if card.Evidence.Output <> "" then
                    stderr.WriteLine "  It printed:"

                    for line in card.Evidence.Output.Split('\n') |> Array.rev |> Array.truncate 8 |> Array.rev do
                        stderr.WriteLine $"    {line}"

                // The commands it was running, with what they printed before the host stopped (T205d).
                for call in card.Evidence.HostCalls do
                    if call.Ended.IsNone && (call.Pid.IsSome || call.Output <> "") then
                        let pid =
                            call.Pid
                            |> Option.map (fun pid -> $" (process {pid})")
                            |> Option.defaultValue ""

                        stderr.WriteLine $"  Running: {call.Binding} {call.Args}{pid}"

                        for line in call.Output.TrimEnd().Split('\n') |> Array.rev |> Array.truncate 8 |> Array.rev do
                            if line <> "" then
                                stderr.WriteLine $"    {line}"

                for option in card.Options do
                    stderr.WriteLine $"  [{option.Id}] {option.Label}: {option.Detail}"

                let mutable chosen = None
                let mutable asking = true

                while asking do
                    stderr.Write "  Choose one (empty to leave it open): "
                    stderr.Flush()
                    let reply = (stdin.ReadLine() |> Option.ofObj |> Option.defaultValue "").Trim()

                    if reply = "" then
                        asking <- false
                    else
                        match card.Options |> List.tryFind (fun o -> o.Id = reply) with
                        | Some option ->
                            let answer: Lem.CodeAct.OutcomeAnswer = { Option = option.Id; Note = None }
                            chosen <- Some answer
                            asking <- false
                        | None -> ()

                chosen))

/// A line typed at the terminal without echo (a pasted key), or a line of standard input when it is
/// redirected (`… | lem auth login <provider>`).
let private readSecret () : string =
    if Console.IsInputRedirected then
        stdin.ReadLine() |> Option.ofObj |> Option.defaultValue ""
    else
        let text = Text.StringBuilder()
        let mutable reading = true

        while reading do
            let key = Console.ReadKey(true)

            match key.Key with
            | ConsoleKey.Enter -> reading <- false
            | ConsoleKey.Backspace ->
                if text.Length > 0 then
                    text.Length <- text.Length - 1
            | _ ->
                if not (Char.IsControl key.KeyChar) then
                    text.Append key.KeyChar |> ignore

        stderr.WriteLine()
        text.ToString()

/// Runs a login's flow at the terminal (`auth login`): a paste prompt that does not echo, or a device
/// code to enter elsewhere. Browser logins need a loopback listener the command line does not have.
let private runFlow (flow: Lem.Sdk.AuthFlow) (_: CancellationToken) : Task<Result<Lem.Sdk.FlowResult, string>> =
    match flow with
    | Lem.Sdk.AuthFlow.Paste instructions ->
        lock console (fun () ->
            stderr.WriteLine instructions
            stderr.Write "Paste it here (it is not shown): "
            stderr.Flush()

            match (readSecret ()).Trim() with
            | "" -> Task.FromResult(Error "nothing was pasted")
            | text -> Task.FromResult(Ok(Lem.Sdk.FlowResult.Pasted(Lem.Effects.SecretText text))))
    | Lem.Sdk.AuthFlow.DeviceCode(code, uri, _) ->
        show $"Open {uri} and enter the code {code}; waiting for the provider…"
        Task.FromResult(Ok Lem.Sdk.FlowResult.Device)
    | Lem.Sdk.AuthFlow.Browser _ -> Task.FromResult(Error "browser logins are not supported on the command line yet")

/// Ctrl+C: the first press interrupts (the token), the second exits.
let private interrupts () : CancellationTokenSource =
    let source = new CancellationTokenSource()

    Console.CancelKeyPress.Add(fun args ->
        if source.IsCancellationRequested then
            show "interrupted twice: exiting"
            exit 130
        else
            args.Cancel <- true
            show "interrupting… (Ctrl+C again to exit)"
            source.Cancel())

    source

let private fail (lines: string list) : int =
    for line in lines do
        show $"{Product.Name}: {line}"

    1

let private hostOptions (facts: ProcessFacts) (selections: (string * Json) list) : Result<HostOptions, string> =
    Live.options facts facts.CurrentDirectory selections

let private run (args: Cli.RunArgs) : int =
    let facts = facts ()

    match hostOptions facts args.Selections with
    | Error e -> fail [ e ]
    | Ok options ->
        use interrupt = interrupts ()

        match (Host.start options).GetAwaiter().GetResult() with
        | Error errors -> fail errors
        | Ok host ->
            try
                for warning in host.Warnings do
                    show $"warning: {warning}"

                let io: RunIo =
                    {
                        Show = show
                        Answer = answer
                        Decide = decide
                        Interrupt = interrupt.Token
                    }

                let request: RunRequest =
                    {
                        Prompt = args.Prompt
                        Session = args.Session
                        Title = args.Title
                    }

                match (Headless.run host request io CancellationToken.None).GetAwaiter().GetResult() with
                | Error e -> fail [ e ]
                | Ok outcome ->
                    if args.Json then
                        stdout.WriteLine(Json.serialize (Codec.encode Headless.outcomeCodec outcome))
                    else
                        for line in Activity.ending outcome.Questions outcome.Ending do
                            stdout.WriteLine line

                        // A decision is answered by settling it (T301g), not by the next prompt.
                        match outcome.Ending with
                        | Lem.Sessions.TurnEnd.Completed(Lem.Sessions.TurnResult.NeedInput ids) ->
                            for id in ids do
                                if id.StartsWith("decision/", StringComparison.Ordinal) then
                                    show
                                        $"answer it with `{Product.binaryName} ledger settle {id.Substring 9} <answer>` (or from the TUI)"
                        | _ -> ()

                        show
                            $"session {outcome.Session}: continue with `{Product.binaryName} run --session {outcome.Session} -p …`"

                    Headless.exitCode outcome
            finally
                (Host.stop host).Wait(TimeSpan.FromSeconds 60.0) |> ignore

let private goal (args: Cli.GoalArgs) : int =
    let facts = facts ()

    match hostOptions facts args.Selections with
    | Error e -> fail [ e ]
    | Ok options ->
        use interrupt = interrupts ()

        match (Host.start options).GetAwaiter().GetResult() with
        | Error errors -> fail errors
        | Ok host ->
            try
                for warning in host.Warnings do
                    show $"warning: {warning}"

                let io: RunIo =
                    {
                        Show = show
                        Answer = answer
                        Decide = decide
                        Interrupt = interrupt.Token
                    }

                match (Headless.goal host args.Goal args.Resume io CancellationToken.None).GetAwaiter().GetResult() with
                | Error e -> fail [ e ]
                | Ok outcome ->
                    if args.Json then
                        stdout.WriteLine(
                            Json.serialize (
                                Json.Object
                                    [
                                        "run", Json.String outcome.Run
                                        "status", Lem.Runs.Codecs.status.Encode outcome.Status
                                    ]
                            )
                        )
                    else
                        stdout.WriteLine(
                            match outcome.Status with
                            | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(_, evidence)) ->
                                "Goal complete: " + (evidence |> List.map _.Summary |> String.concat "; ")
                            | Lem.Runs.RunStatus.Ended other -> $"Goal ended: {other}"
                            | Lem.Runs.RunStatus.Stuck signal -> $"Goal stuck: {signal}"
                            | Lem.Runs.RunStatus.Blocked questions -> "Goal blocked: " + String.concat "; " questions
                            | other -> $"Goal stopped: {other}"
                        )

                        if Headless.goalExitCode outcome = 3 then
                            show $"resume it with `{Product.binaryName} goal --resume {outcome.Run}`"

                    Headless.goalExitCode outcome
            finally
                (Host.stop host).Wait(TimeSpan.FromSeconds 60.0) |> ignore

/// `test [paths] [--json]` (T408): runs workflow tests, each in a host of its own; exit 1 when one fails.
let private test (paths: string list) (json: bool) : int =
    let facts = facts ()

    let paths =
        match paths with
        | [] -> [ IO.Path.Combine(facts.CurrentDirectory, ".lem", "tests") ]
        | given -> given |> List.map (fun p -> IO.Path.GetFullPath(p, facts.CurrentDirectory))

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        use interrupt = interrupts ()
        // The test files under a directory (`*.test.json`), or the files given.
        let files =
            paths
            |> List.collect (fun path ->
                if IO.Directory.Exists path then
                    IO.Directory.GetFiles(path, "*.test.json", IO.SearchOption.AllDirectories)
                    |> Array.sort
                    |> List.ofArray
                else
                    [ path ])

        if files.IsEmpty then
            fail
                [
                    "no tests: put *.test.json files in .lem/tests, or name files or directories"
                ]
        else
            let outcomes =
                [
                    for file in files do
                        let relative = IO.Path.GetRelativePath(facts.CurrentDirectory, file)

                        match WorkflowTesting.parse file (IO.File.ReadAllText file) with
                        | Error problems ->
                            {
                                Test = relative
                                File = relative
                                Problems = problems
                                Millis = 0L
                                Run = None
                            }
                        | Ok tests ->
                            for t in tests do
                                let outcome =
                                    (WorkflowTesting.run options relative t interrupt.Token).GetAwaiter().GetResult()

                                if not json then
                                    if outcome.Passed then
                                        stdout.WriteLine $"✓ {outcome.Test} ({outcome.Millis} ms)"
                                    else
                                        stdout.WriteLine $"✗ {outcome.Test} ({relative})"

                                        for problem in outcome.Problems do
                                            stdout.WriteLine $"    {problem}"

                                outcome
                ]

            let failed = outcomes |> List.filter (fun o -> not o.Passed)

            if json then
                stdout.WriteLine(
                    Json.serialize (
                        Json.Array(
                            outcomes
                            |> List.map (fun o ->
                                Json.Object
                                    [
                                        "test", Json.String o.Test
                                        "file", Json.String o.File
                                        "passed", Json.Bool o.Passed
                                        "problems", Json.Array(o.Problems |> List.map Json.String)
                                        "ms", Json.Number(JsonNumber.ofInt64 o.Millis)
                                    ])
                        )
                    )
                )
            else
                stdout.WriteLine $"{outcomes.Length - failed.Length} passed, {failed.Length} failed"

            if failed.IsEmpty then 0 else 1

let private workflow (args: Cli.WorkflowArgs) : int =
    let facts = facts ()

    // A file (by its path), or a workflow of the catalog (by its name).
    let path = IO.Path.GetFullPath(args.File, facts.CurrentDirectory)

    // A file is read by its format once the host runs (an extension's format needs its extension).
    let target =
        if args.List then
            Ok None
        elif IO.File.Exists path then
            try
                Ok(Some(path, IO.File.ReadAllText path))
            with e ->
                Error $"cannot read {args.File}: {e.Message}"
        elif args.File.Contains '.' || args.File.Contains '/' then
            Error $"no file {args.File}"
        else
            Ok None

    match target with
    | Error e -> fail [ e ]
    | Ok file ->
        match hostOptions facts args.Selections with
        | Error e -> fail [ e ]
        | Ok options ->
            use interrupt = interrupts ()

            match (Host.start options).GetAwaiter().GetResult() with
            | Error errors -> fail errors
            | Ok host ->
                try
                    let inputs = Json.Object args.Inputs

                    let workflows: Lem.Workflows.WorkflowCatalog =
                        (Lem.Effects.Eff.run
                            (Host.within host CancellationToken.None)
                            (HostWorkflows.load
                                ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                                  |> HostWorkflows.withWorker host.WorkflowWorker
                                  |> HostWorkflows.withRequire host.RequireComponents))
                                host.Options.Paths.Data
                                host.Options.Workspace
                                host.Config.ProjectTrusted))
                            .GetAwaiter()
                            .GetResult()

                    let read: Result<Json, string list> =
                        match file with
                        | Some(path, text) ->
                            (Lem.Effects.Eff.run
                                (Host.within host CancellationToken.None)
                                (HostWorkflows.readFile
                                    ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                                      |> HostWorkflows.withWorker host.WorkflowWorker
                                      |> HostWorkflows.withRequire host.RequireComponents))
                                    path
                                    text))
                                .GetAwaiter()
                                .GetResult()
                        | None -> Ok(Json.String args.File)

                    match read with
                    | Error problems -> fail problems
                    | Ok json ->

                        if args.List then
                            for entry: Lem.Workflows.CatalogEntry in workflows.Entries do
                                let inputs =
                                    entry.Inputs
                                    |> List.map (fun (i: Lem.Workflows.InputSpec) ->
                                        if i.Default.IsSome then $"[{i.Name}]" else i.Name)
                                    |> String.concat " "

                                let description =
                                    entry.Description |> Option.map (fun d -> "  " + d) |> Option.defaultValue ""

                                stdout.WriteLine $"{entry.Name} {inputs}{description}"

                            for path, message in workflows.Issues do
                                show $"warning: {path}: {message}"

                            0
                        elif args.Validate then
                            match
                                HostWorkflows.check
                                    ((HostWorkflows.tools host.Agents.Catalog host.Extensions
                                      |> HostWorkflows.withWorker host.WorkflowWorker
                                      |> HostWorkflows.withRequire host.RequireComponents))
                                    workflows
                                    json
                                    inputs
                            with
                            | Ok(plan, _, _) ->
                                stdout.WriteLine(
                                    $"{plan.Workflow.Name}: {plan.Workflow.Nodes.Length} nodes in {plan.Waves.Length} waves"
                                )

                                0
                            | Error problems -> fail problems
                        else
                            for warning in host.Warnings do
                                show $"warning: {warning}"

                            let io: RunIo =
                                {
                                    Show = show
                                    Answer = answer
                                    Decide = decide
                                    Interrupt = interrupt.Token
                                }

                            match
                                (Headless.workflow host json inputs io CancellationToken.None).GetAwaiter().GetResult()
                            with
                            | Error e -> fail [ e ]
                            | Ok outcome ->
                                if args.Json then
                                    stdout.WriteLine(
                                        Json.serialize (
                                            Json.Object
                                                [
                                                    "run", Json.String outcome.Run
                                                    "status", Lem.Runs.Codecs.status.Encode outcome.Status
                                                ]
                                        )
                                    )
                                else
                                    match outcome.Status with
                                    | Lem.Runs.RunStatus.Ended(Lem.Runs.RunEnd.Complete(output, _)) ->
                                        stdout.WriteLine(Json.serializeIndented output)
                                    | Lem.Runs.RunStatus.Ended other -> stdout.WriteLine $"Workflow ended: {other}"
                                    | other -> stdout.WriteLine $"Workflow stopped: {other}"

                                Headless.goalExitCode outcome
                finally
                    (Host.stop host).Wait(TimeSpan.FromSeconds 60.0) |> ignore

let private printed (result: Result<string, string>) : int =
    match result with
    | Ok text ->
        stdout.Write(
            if text.EndsWith '\n' || text = "" then
                text
            else
                text + "\n"
        )

        0
    | Error e -> fail [ e ]

let private trust (args: Cli.TrustArgs) : int =
    let facts = facts ()

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        let dir (given: string option) =
            Path.GetFullPath(given |> Option.defaultValue ".", facts.CurrentDirectory)

        let result =
            match args with
            | Cli.TrustArgs.Add given -> Commands.trust options (dir given)
            | Cli.TrustArgs.Remove given -> Commands.untrust options (dir given)
            | Cli.TrustArgs.List -> Commands.trusted options

        printed (result.GetAwaiter().GetResult())

let private variants (view: VariantsView) : int =
    let facts = facts ()

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        match (Commands.variants options view).GetAwaiter().GetResult() with
        | Ok text ->
            stdout.Write text
            0
        | Error errors -> fail errors

let private auth (command: AuthCommand) : int =
    let facts = facts ()

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        match (Commands.auth options runFlow command).GetAwaiter().GetResult() with
        | Error errors -> fail errors
        | Ok(code, lines) ->
            let out = if code = 0 then stdout else stderr

            for line in lines do
                out.WriteLine line

            code

/// `replay`: a recorded session of the data directory, replayed exactly; exits 1 with the first
/// difference from the recording.
let private replay (args: Lem.Replay.ReplayArgs) : int =
    let facts = facts ()

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        match (Commands.replay options args).GetAwaiter().GetResult() with
        | Error errors -> fail errors
        | Ok output ->
            stdout.Write output.Stdout
            stderr.Write output.Stderr
            output.ExitCode

/// `grants`: the person running it lists, makes or revokes grants on the data directory's grants log.
let private grants (command: GrantsCommand) : int =
    let facts = facts ()

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        match (Commands.grants options command).GetAwaiter().GetResult() with
        | Error errors -> fail errors
        | Ok lines ->
            for line in lines do
                stdout.WriteLine line

            0

/// `ledger`: the person running it lists, shows, settles, reopens or discards decisions on the data
/// directory's decision ledger.
let private ledger (command: LedgerCommand) : int =
    let facts = facts ()

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        match (LedgerClient.run options command).GetAwaiter().GetResult() with
        | Error errors -> fail errors
        | Ok lines ->
            for line in lines do
                stdout.WriteLine line

            0

/// `serve`: the host for the current directory, serving clients until Ctrl+C.
let private serve (tcp: int option) : int =
    let facts = facts ()

    match hostOptions facts [] with
    | Error e -> fail [ e ]
    | Ok options ->
        use interrupt = interrupts ()

        match (Host.start options).GetAwaiter().GetResult() with
        | Error errors -> fail errors
        | Ok host ->
            try
                for warning in host.Warnings do
                    show $"warning: {warning}"

                let listener =
                    match tcp with
                    | Some port -> Lem.Transport.Http.LocalServer.Loopback port
                    | None -> Listening.preferred options.Paths host.Authenticator.Host.Machine

                match (Serve.start host listener).GetAwaiter().GetResult() with
                | Error e -> fail [ e ]
                | Ok served ->
                    show $"serving {options.Workspace} on {served.Listener} (Ctrl+C stops)"

                    try
                        interrupt.Token.WaitHandle.WaitOne() |> ignore
                        0
                    finally
                        (Serve.stop served).Wait(TimeSpan.FromSeconds 30.0) |> ignore
            finally
                (Host.stop host).Wait(TimeSpan.FromSeconds 60.0) |> ignore

/// `lem`: the TUI on a host in this process. Without a terminal (input or output redirected), `lem`
/// alone prints the usage, as it did before the TUI.
let private tui (bare: bool) (args: TuiArgs) (selections: (string * Json) list) : int =
    if not (TuiMain.canRun ()) then
        if bare then
            stdout.Write Cli.usage
            0
        else
            fail
                [
                    "the interactive interface needs a terminal; `run -p <prompt>` runs one prompt without one"
                ]
            |> ignore

            2
    else
        let facts = facts ()

        match hostOptions facts selections with
        | Error e -> fail [ e ]
        | Ok options -> TuiMain.embedded options args show

/// `attach`: the TUI of the host `lem serve` runs.
let private attach (args: TuiArgs) : int =
    if not (TuiMain.canRun ()) then
        fail [ "the interactive interface needs a terminal" ] |> ignore
        2
    else
        let facts = facts ()

        match hostOptions facts [] with
        | Error e -> fail [ e ]
        | Ok options -> TuiMain.attach options.Paths options.Variables facts.CurrentDirectory args show

[<EntryPoint>]
let main argv =
    match Cli.parse (List.ofArray argv) with
    | Cli.Print outcome ->
        stdout.Write outcome.Stdout
        stderr.Write outcome.Stderr
        outcome.ExitCode
    | Cli.Envd options ->
        // Standard output carries the protocol: messages go to standard error only.
        EnvdMain.runStdio options (Console.OpenStandardInput()) (Console.OpenStandardOutput()) (fun line ->
            stderr.WriteLine line)
    | Cli.Run args -> run args
    | Cli.Goal args -> goal args
    | Cli.Workflow args -> workflow args
    | Cli.Test(paths, json) -> test paths json
    | Cli.Trust args -> trust args
    | Cli.Variants view -> variants view
    | Cli.Auth command -> auth command
    | Cli.Serve tcp -> serve tcp
    | Cli.Replay args -> replay args
    | Cli.Grants command -> grants command
    | Cli.Ledger command -> ledger command
    | Cli.Tui(args, selections) -> tui (argv.Length = 0) args selections
    | Cli.Attach args -> attach args
