/// Command-line parsing and dispatch. Pure: `Program` performs the output and runs commands.
module Lem.Cli.Cli

open System
open Lem
open Lem.Auth
open Lem.Contracts
open Lem.Envd.Live
open Lem.Host
open Lem.Sqlite
open Lem.Tui.Live
open Lem.Variants

type Outcome =
    {
        ExitCode: int
        Stdout: string
        Stderr: string
    }

/// What `run` asks for.
type RunArgs =
    {
        Prompt: string
        /// `--json`: print the outcome as JSON on standard output.
        Json: bool
        /// `--session <id>`: prompt a session that exists.
        Session: string option
        Title: string option
        /// `--model`, `--surface` and `--variant`, in order: the explicit layer.
        Selections: (string * Json) list
    }

    override this.ToString() =
        let json = if this.Json then " --json" else ""
        $"run{json} ({this.Selections.Length} selections)"

/// What `goal` asks for: a goal to start, or a goal's run to resume.
type GoalArgs =
    {
        Goal: Lem.Goals.GoalSpec option
        Resume: string option
        /// `--json`: print the run's end as JSON on standard output.
        Json: bool
        /// `--model` and `--variant`, in order: the explicit layer.
        Selections: (string * Json) list
    }

    override this.ToString() =
        match this.Resume with
        | Some run -> "goal --resume " + run
        | None -> "goal"

/// What `workflow` asks for: a workflow file to run or to check, and its inputs.
type WorkflowArgs =
    {
        File: string
        /// `validate`: check it and its inputs, run nothing.
        Validate: bool
        /// `list`: print the catalog.
        List: bool
        Inputs: (string * Json) list
        Json: bool
        Selections: (string * Json) list
    }

    override this.ToString() =
        (if this.Validate then
             "workflow validate "
         else
             "workflow run ")
        + this.File

/// What `trust` asks for.
[<RequireQualifiedAccess>]
type TrustArgs =
    /// Trust a directory (`None`: the current one).
    | Add of dir: string option
    | Remove of dir: string option
    | List

    override this.ToString() =
        match this with
        | Add dir -> "trust " + (dir |> Option.defaultValue ".")
        | Remove dir -> "untrust " + (dir |> Option.defaultValue ".")
        | List -> "trust --list"

/// What the command line asks for.
type Command =
    /// Print and exit.
    | Print of Outcome
    /// Serve the environment protocol on standard input and output (`envd --stdio`; hidden: hosts
    /// start it, users do not).
    | Envd of EnvdOptions
    /// Run one prompt headless in the current directory (embedded host).
    | Run of RunArgs
    /// Start a goal and follow it headless, or resume one (`goal …`).
    | Goal of GoalArgs
    /// Run a workflow headless, or check one (`workflow run|validate <file>`).
    | Workflow of WorkflowArgs
    /// Run workflow tests (`test [<file or directory>...] [--json]`, T408).
    | Test of paths: string list * json: bool
    | Trust of TrustArgs
    | Variants of VariantsView
    /// Log in to model providers, or show the credentials the host uses (`auth …`).
    | Auth of AuthCommand
    /// Run the host and serve the client protocol on its local listener; `Some port`: loopback TCP.
    | Serve of tcp: int option
    /// Replay a recorded session exactly and report the first difference (`replay <session>`).
    | Replay of Lem.Replay.ReplayArgs
    /// List, make or revoke grants as the person running the command (`grants …`).
    | Grants of GrantsCommand
    /// List, show, settle, reopen or discard decisions as the person running the command (`ledger …`).
    | Ledger of LedgerCommand
    /// The TUI on a host in this process (`lem` with no command), with the command line's selections.
    | Tui of TuiArgs * selections: (string * Json) list
    /// The TUI of the host `lem serve` runs for this data directory.
    | Attach of TuiArgs

    override this.ToString() =
        match this with
        | Print outcome -> $"print (exit {outcome.ExitCode})"
        | Envd options -> string options
        | Run args -> string args
        | Goal args -> string args
        | Workflow args -> string args
        | Test(paths, _) -> "test " + String.concat " " paths
        | Trust args -> string args
        | Variants view -> "variants " + string view
        | Auth command -> "auth " + string command
        | Serve None -> "serve"
        | Serve(Some port) -> $"serve --tcp {port}"
        | Replay args -> string args
        | Grants command -> "grants " + string command
        | Ledger command -> "ledger " + string command
        | Tui(args, selections) -> $"{args} ({selections.Length} selections)"
        | Attach args -> "attach " + string args

let versionText = $"{Product.Name} {Product.Version}\n"

/// The version and the components built into the binary, for bug reports.
let buildInfo () =
    versionText + $"sqlite {Library.version ()} ({Library.sourceId ()})\n"

let private bin = Product.binaryName

let usage =
    $"{Product.Name} {Product.Version}: exploration stage.\n\n"
    + "Usage:\n"
    + $"  {bin} [--session <id> | --continue] [--title <text>] [--model <provider/model>]\n"
    + "      [--surface cells-only|hybrid] [--variant <slot>=<value>]...\n"
    + "      The interactive interface (TUI) on a host for the current directory, in this process.\n"
    + $"  {bin} attach [--session <id> | --continue]\n"
    + $"      The TUI of the host `{bin} serve` runs.\n"
    + $"  {bin} run -p <prompt> [--json] [--model <provider/model>] [--surface cells-only|hybrid]\n"
    + $"      [--variant <slot>=<value>]... [--time-limit <duration>] [--session <id>] [--title <text>]\n"
    + "      Runs one prompt in the current directory, headless, and prints how its turn ended.\n"
    + $"  {bin} goal <objective> --verify <command>... [--hidden <command>]... [--review <rubric>]\n"
    + "      [--protect <glob>]... [--note <text>]... [--usd <amount>] [--max-iterations <n>] [--continue]\n"
    + "      [--commit [--branch <name>]]\n"
    + "      [--agent <name>] [--model <provider/model>] [--variant <slot>=<value>]... | goal --resume <run>\n"
    + "      Works toward an objective until the checks pass, headless, and prints how the goal ended.\n"
    + $"  {bin} workflow run <file.json | name> [--input <name>=<value>]... [--json] [--model <provider/model>] [--variant <slot>=<value>]...\n"
    + "      Runs a workflow (a file, or one of the catalog by name) headless and prints how it ended.\n"
    + $"  {bin} test [<file.test.json | directory>...] [--json]\n"
    + "      Runs workflow tests (default: .lem/tests): each in a fresh workspace, its agents, goals and commands faked.\n"
    + $"  {bin} workflow list | validate <file.json | name> [--input <name>=<value>]...\n"
    + "      Checks a workflow: its graph, its expressions and the types of what they read.\n"
    + $"  {bin} trust [<dir>] | --remove [<dir>] | --list\n"
    + "      Trusts a project: its config, extensions and setup may run.\n"
    + $"  {bin} variants [list|explain|schema]\n"
    + "      Lists the variant slots, explains their values here, or prints the config schema.\n"
    + $"  {bin} auth login <provider> [--method <kind>] | logout <provider> | list | status\n"
    + "      Stores a model provider's credential, removes it, lists them, or shows how each resolves.\n"
    + $"  {bin} serve [--tcp [<port>]]\n"
    + "      Runs the host for the current directory and serves clients on its local listener.\n"
    + $"  {bin} replay <session> [--json] [--stall <seconds>]\n"
    + "      Replays a recorded session exactly and reports the first difference from the recording.\n"
    + $"  {bin} grants list [--all] | allow|deny <action> <pattern> [--scope host|session:<id>] | revoke <id>\n"
    + "      Lists the grants, or grants or revokes one beforehand (e.g. allow component.install bun@1.4.5).\n"
    + $"  {bin} ledger list [--all] | show <decision> | settle <decision> <answer> [--note <text>] | reopen <decision> [--reason <text>] | discard <decision>\n"
    + "      Lists the decisions agents asked, or settles, reopens or discards one as the host's owner.\n"
    + $"  {bin} --help | --version | --build-info\n"

let private envdUsage =
    $"Usage: {bin} envd --stdio [--workspace <dir>] [--state <dir>] [--shell pwsh|powershell|sh] [--retain <bytes>]\n"

let private runUsage =
    $"Usage: {bin} run -p <prompt> [--json] [--model <provider/model>] [--surface cells-only|hybrid] [--variant <slot>=<value>]... [--time-limit <duration>] [--session <id>] [--title <text>]\n"
    + $"  --time-limit: how long the turn may take ({Lem.CodeAct.CodeActSlots.timeBudget.Id.Value}), e.g. 20m, 1h30m, 90s or 1200 (seconds)\n"

let private authUsage =
    "Usage:\n"
    + (AuthCommand.usage
       |> List.map (fun line -> "  " + line + "\n")
       |> String.concat "")

let private grantsUsage =
    "Usage:\n"
    + (GrantsCommand.usage
       |> List.map (fun line -> $"  {bin} {line}\n")
       |> String.concat "")

let private ledgerUsage =
    "Usage:\n"
    + (LedgerCommand.usage
       |> List.map (fun line -> $"  {bin} {line}\n")
       |> String.concat "")

let private goalUsage =
    $"Usage: {bin} goal <objective> --verify <command>... [--hidden <command>]... [--review <rubric>] [--protect <glob>]... [--note <text>]... [--usd <amount>] [--max-iterations <n>] [--continue] [--commit [--branch <name>]] [--agent <name>] [--model <provider/model>] [--variant <slot>=<value>]... [--json]\n"
    + $"       {bin} goal --resume <run> [--json]\n"
    + "  --commit: a checkpoint commit per iteration on a branch the goal owns (lem/goals/<run>, or --branch), never the current one\n"

let private workflowUsage =
    $"Usage: {bin} workflow run <file.json> [--input <name>=<value>]... [--json] [--model <provider/model>] [--variant <slot>=<value>]...\n"
    + $"       {bin} workflow validate <file.json> [--input <name>=<value>]...\n"
    + "  --input: a value as JSON (42, true, [1]) or else as text\n"

let private failure (message: string) (help: string) =
    Print
        {
            ExitCode = 2
            Stdout = ""
            Stderr = $"{Product.Name}: {message}\n\n{help}"
        }

/// `envd` arguments: `--stdio` (the only transport so far) and options.
let private parseEnvd (args: string list) : Command =
    let rec loop (options: EnvdOptions) (stdio: bool) (args: string list) =
        match args with
        | [] when stdio -> Envd options
        | [] -> failure "envd needs --stdio" envdUsage
        | "--stdio" :: rest -> loop options true rest
        | "--workspace" :: dir :: rest -> loop { options with Workspace = Some dir } stdio rest
        | "--state" :: dir :: rest -> loop { options with State = Some dir } stdio rest
        | "--shell" :: shell :: rest -> loop { options with Shell = Some shell } stdio rest
        | "--retain" :: bytes :: rest ->
            match
                Int32.TryParse(bytes, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture)
            with
            | true, n when n > 0 -> loop { options with Retain = n } stdio rest
            | _ -> failure $"invalid --retain: {bytes}" envdUsage
        | other :: _ -> failure $"unknown envd argument: {other}" envdUsage

    loop EnvdOptions.defaults false args

let private tuiUsage =
    $"Usage: {bin} [--session <id> | --continue] [--title <text>] [--model <provider/model>] [--surface cells-only|hybrid] [--variant <slot>=<value>]...\n       {bin} attach [--session <id> | --continue]\n"

/// A selection of the explicit layer from the command line (`--model`, `--surface`, `--variant`).
let private selection (flag: string) (value: string) : Result<string * Json, string> =
    match flag with
    | "--model" ->
        if value.Contains '/' && not (value.StartsWith '/') && not (value.EndsWith '/') then
            Ok((Slots.modelRole "main").Id.Value, Json.String value)
        else
            Error $"--model takes <provider>/<model>, e.g. anthropic/claude-sonnet-5-5; got {value}"
    | "--surface" ->
        match value with
        | "cells-only"
        | "hybrid" -> Ok(Slots.actionSurface.Id.Value, Json.String value)
        | other -> Error $"--surface is cells-only or hybrid, not {other}"
    | _ -> Selections.parseArgument value |> Result.mapError (fun e -> $"--variant: {e}")

/// `--time-limit`'s duration in whole seconds: `1200`, `90s`, `20m`, `1h30m`, `1h5m30s` (units in that
/// order, each at most once); `None` for anything else, or nothing.
let private durationSeconds (text: string) : int option =
    let number (digits: string) =
        if
            digits.Length >= 1
            && digits.Length <= 9
            && digits |> Seq.forall Char.IsAsciiDigit
        then
            Some(
                int64 (Int32.Parse(digits, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture))
            )
        else
            None

    let rec units (rest: string) (allowed: (char * int64) list) (total: int64) : int64 option =
        if rest = "" then
            Some total
        else
            let n = rest |> Seq.takeWhile Char.IsAsciiDigit |> Seq.length

            if n = 0 || n = rest.Length then
                None
            else
                match allowed |> List.skipWhile (fun (unit, _) -> unit <> rest[n]), number (rest.Substring(0, n)) with
                | (_, factor) :: later, Some value -> units (rest.Substring(n + 1)) later (total + value * factor)
                | _ -> None

    let total =
        match number text with
        | Some seconds -> Some seconds
        | None -> units text [ 'h', 3600L; 'm', 60L; 's', 1L ] 0L

    match total with
    | Some seconds when seconds > 0L && seconds <= int64 Int32.MaxValue -> Some(int seconds)
    | _ -> None

/// The TUI's arguments (`lem [options]`), and with `attach` those of `lem attach`.
let private parseTui (attach: bool) (args: string list) : Command =
    let rec loop (tui: TuiArgs) (selections: (string * Json) list) (args: string list) =
        match args with
        | [] when tui.Session.IsSome && tui.Continue -> failure "--session and --continue are one or the other" tuiUsage
        | [] when attach -> Attach tui
        | [] -> Tui(tui, selections)
        | "--session" :: id :: rest when id <> "" && not (id.StartsWith '-') ->
            loop { tui with Session = Some id } selections rest
        | ("-c" | "--continue") :: rest -> loop { tui with Continue = true } selections rest
        | "--title" :: title :: rest when not attach -> loop { tui with Title = Some title } selections rest
        | ("--model" | "--surface" | "--variant" as flag) :: value :: rest when not attach ->
            match selection flag value with
            | Ok chosen -> loop tui (selections @ [ chosen ]) rest
            | Error e -> failure e tuiUsage
        | _ ->
            let given = String.concat " " args
            failure $"unknown arguments: {given}" usage

    loop TuiArgs.defaults [] args

/// `run` arguments.
let private parseRun (args: string list) : Command =
    let rec loop (run: RunArgs) (prompt: string option) (args: string list) =
        match args with
        | [] ->
            match prompt with
            | Some prompt when prompt.Trim() <> "" -> Run { run with Prompt = prompt }
            | _ -> failure "run needs a prompt (-p <prompt>)" runUsage
        | ("-p" | "--prompt") :: text :: rest -> loop run (Some text) rest
        | "--json" :: rest -> loop { run with Json = true } prompt rest
        | "--session" :: id :: rest -> loop { run with Session = Some id } prompt rest
        | "--title" :: title :: rest -> loop { run with Title = Some title } prompt rest
        | "--model" :: model :: rest ->
            if model.Contains '/' && not (model.StartsWith '/') && not (model.EndsWith '/') then
                loop
                    { run with
                        Selections = run.Selections @ [ (Slots.modelRole "main").Id.Value, Json.String model ]
                    }
                    prompt
                    rest
            else
                failure $"--model takes <provider>/<model>, e.g. anthropic/claude-sonnet-5-5; got {model}" runUsage
        | "--surface" :: surface :: rest ->
            match surface with
            | "cells-only"
            | "hybrid" ->
                loop
                    { run with
                        Selections = run.Selections @ [ Slots.actionSurface.Id.Value, Json.String surface ]
                    }
                    prompt
                    rest
            | other -> failure $"--surface is cells-only or hybrid, not {other}" runUsage
        | "--variant" :: selection :: rest ->
            match Selections.parseArgument selection with
            | Ok selection ->
                loop
                    { run with
                        Selections = run.Selections @ [ selection ]
                    }
                    prompt
                    rest
            | Error e -> failure $"--variant: {e}" runUsage
        | "--time-limit" :: limit :: rest ->
            match durationSeconds limit with
            | Some seconds ->
                loop
                    { run with
                        Selections =
                            run.Selections
                            @ [ Lem.CodeAct.CodeActSlots.timeBudget.Id.Value, Json.int seconds ]
                    }
                    prompt
                    rest
            | None ->
                failure $"--time-limit takes a duration such as 20m, 1h30m, 90s or 1200 (seconds); got {limit}" runUsage
        | other :: _ -> failure $"unknown run argument: {other}" runUsage

    loop
        {
            Prompt = ""
            Json = false
            Session = None
            Title = None
            Selections = []
        }
        None
        args

/// `goal` arguments: an objective and its checks, or `--resume <run>`.
let private parseGoal (args: string list) : Command =
    let blank: Lem.Goals.GoalSpec =
        {
            Objective = ""
            Verify = []
            Protect = []
            Notes = []
            Agent = "implementer"
            Context = Lem.Goals.GoalContext.FreshHandoff
            Stop = Lem.Goals.StopRules.Defaults
            Budget =
                {
                    Usd = None
                    Tokens = None
                    Steps = None
                    WallSeconds = None
                }
            Iteration =
                {
                    Usd = None
                    Tokens = None
                    Steps = None
                    WallSeconds = None
                }
            Commit = None
        }

    let named (prefix: string) (spec: Lem.Goals.GoalSpec) =
        let n = spec.Verify.Length + 1
        if n = 1 then prefix else $"{prefix}-{n}"

    let rec loop (goal: GoalArgs) (spec: Lem.Goals.GoalSpec) (objective: string list) (args: string list) =
        match args with
        | [] ->
            match goal.Resume with
            | Some _ when objective.IsEmpty -> Goal goal
            | Some _ -> failure "--resume takes no objective" goalUsage
            | None ->
                let spec =
                    { spec with
                        Objective = String.concat " " objective
                    }

                match Lem.Goals.Goal.validate spec with
                | [] -> Goal { goal with Goal = Some spec }
                | problems -> failure (String.concat "; " problems) goalUsage
        | "--resume" :: run :: rest -> loop { goal with Resume = Some run } spec objective rest
        | "--json" :: rest -> loop { goal with Json = true } spec objective rest
        | "--verify" :: command :: rest ->
            loop
                goal
                { spec with
                    Verify = spec.Verify @ [ Lem.Goals.Check.Command(named "verify" spec, command, 0) ]
                }
                objective
                rest
        | "--hidden" :: command :: rest ->
            loop
                goal
                { spec with
                    Verify = spec.Verify @ [ Lem.Goals.Check.Hidden(named "hidden" spec, command, 0) ]
                }
                objective
                rest
        | "--review" :: rubric :: rest ->
            loop
                goal
                { spec with
                    Verify =
                        spec.Verify
                        @ [ Lem.Goals.Check.Evaluator(named "review" spec, "reviewer", rubric) ]
                }
                objective
                rest
        | "--protect" :: glob :: rest ->
            loop
                goal
                { spec with
                    Protect = spec.Protect @ [ glob ]
                }
                objective
                rest
        | "--note" :: note :: rest ->
            loop
                goal
                { spec with
                    Notes = spec.Notes @ [ note ]
                }
                objective
                rest
        | "--agent" :: agent :: rest -> loop goal { spec with Agent = agent } objective rest
        | "--commit" :: rest ->
            let commit =
                match spec.Commit with
                | Some(Lem.Goals.CommitTo.Branch _) -> spec.Commit
                | _ -> Some Lem.Goals.CommitTo.Default

            loop goal { spec with Commit = commit } objective rest
        | "--branch" :: branch :: rest ->
            loop
                goal
                { spec with
                    Commit = Some(Lem.Goals.CommitTo.Branch branch)
                }
                objective
                rest
        | "--continue" :: rest ->
            loop
                goal
                { spec with
                    Context = Lem.Goals.GoalContext.Continue
                }
                objective
                rest
        | "--usd" :: amount :: rest ->
            match
                Decimal.TryParse(amount, Globalization.NumberStyles.Number, Globalization.CultureInfo.InvariantCulture)
            with
            | true, usd when usd > 0m ->
                loop
                    goal
                    { spec with
                        Budget = { spec.Budget with Usd = Some usd }
                    }
                    objective
                    rest
            | _ -> failure $"--usd takes an amount of dollars; got {amount}" goalUsage
        | "--max-iterations" :: count :: rest ->
            match Int32.TryParse count with
            | true, n when n > 0 ->
                loop
                    goal
                    { spec with
                        Stop = { spec.Stop with MaxIterations = n }
                    }
                    objective
                    rest
            | _ -> failure $"--max-iterations takes a number; got {count}" goalUsage
        | "--model" :: model :: rest when model.Contains '/' ->
            loop
                { goal with
                    Selections = goal.Selections @ [ (Slots.modelRole "main").Id.Value, Json.String model ]
                }
                spec
                objective
                rest
        | "--variant" :: selection :: rest ->
            match Selections.parseArgument selection with
            | Ok selection ->
                loop
                    { goal with
                        Selections = goal.Selections @ [ selection ]
                    }
                    spec
                    objective
                    rest
            | Error e -> failure $"--variant: {e}" goalUsage
        | other :: _ when other.StartsWith "--" -> failure $"unknown goal argument: {other}" goalUsage
        | word :: rest -> loop goal spec (objective @ [ word ]) rest

    loop
        {
            Goal = None
            Resume = None
            Json = false
            Selections = []
        }
        blank
        []
        args

/// `workflow run|validate` arguments.
let private parseWorkflow (validate: bool) (args: string list) : Command =
    let value (text: string) =
        match Json.parse text with
        | Ok json -> json
        | Error _ -> Json.String text

    let rec loop (w: WorkflowArgs) (args: string list) =
        match args with
        | [] when w.File = "" -> failure "workflow needs a file" workflowUsage
        | [] -> Workflow w
        | "--input" :: assignment :: rest ->
            match assignment.IndexOf '=' with
            | i when i > 0 ->
                loop
                    { w with
                        Inputs = w.Inputs @ [ assignment.Substring(0, i), value (assignment.Substring(i + 1)) ]
                    }
                    rest
            | _ -> failure $"--input takes <name>=<value>; got {assignment}" workflowUsage
        | "--json" :: rest -> loop { w with Json = true } rest
        | "--model" :: model :: rest when model.Contains '/' ->
            loop
                { w with
                    Selections = w.Selections @ [ (Slots.modelRole "main").Id.Value, Json.String model ]
                }
                rest
        | "--variant" :: selection :: rest ->
            match Selections.parseArgument selection with
            | Ok selection ->
                loop
                    { w with
                        Selections = w.Selections @ [ selection ]
                    }
                    rest
            | Error e -> failure $"--variant: {e}" workflowUsage
        | other :: _ when other.StartsWith "--" -> failure $"unknown workflow argument: {other}" workflowUsage
        | file :: rest when w.File = "" -> loop { w with File = file } rest
        | other :: _ -> failure $"one file at a time; also got {other}" workflowUsage

    loop
        {
            File = ""
            Validate = validate
            List = false
            Inputs = []
            Json = false
            Selections = []
        }
        args

/// `grants` arguments.
let private parseGrants (args: string list) : Command =
    let granting (effect: Lem.Grants.GrantEffect) (action: string) (pattern: string) (rest: string list) =
        let rec loop (scope: GrantsScope) (reason: string option) (args: string list) =
            match args with
            | [] -> Grants(GrantsCommand.Grant(effect, action, pattern, scope, reason))
            | "--scope" :: "host" :: rest -> loop GrantsScope.Host reason rest
            | "--scope" :: "repo" :: rest -> loop GrantsScope.Repo reason rest
            | "--scope" :: given :: rest when
                given.StartsWith("session:", StringComparison.Ordinal)
                && given.Length > "session:".Length
                ->
                loop (GrantsScope.Session(given.Substring "session:".Length)) reason rest
            | "--scope" :: given :: _ -> failure $"--scope is host, session:<id> or repo, not {given}" grantsUsage
            | "--reason" :: text :: rest when text.Trim() <> "" -> loop scope (Some text) rest
            | other :: _ -> failure $"unknown grants argument: {other}" grantsUsage

        if action.StartsWith '-' || pattern.StartsWith '-' then
            failure "grants allow and deny take an action and a pattern" grantsUsage
        else
            loop GrantsScope.Host None rest

    match args with
    | []
    | [ "list" ] -> Grants(GrantsCommand.List false)
    | [ "list"; "--all" ] -> Grants(GrantsCommand.List true)
    | "allow" :: action :: pattern :: rest -> granting Lem.Grants.GrantEffect.Allow action pattern rest
    | "deny" :: action :: pattern :: rest -> granting Lem.Grants.GrantEffect.Deny action pattern rest
    | [ "revoke"; id ] when not (id.StartsWith '-') -> Grants(GrantsCommand.Revoke(id, None))
    | [ "revoke"; id; "--reason"; reason ] when not (id.StartsWith '-') && reason.Trim() <> "" ->
        Grants(GrantsCommand.Revoke(id, Some reason))
    | [ "-h" ]
    | [ "--help" ] ->
        Print
            {
                ExitCode = 0
                Stdout = grantsUsage
                Stderr = ""
            }
    | _ ->
        let given = String.concat " " args
        failure $"grants takes list, allow, deny or revoke; got: {given}" grantsUsage

let parse (args: string list) : Command =
    match args with
    | [] -> Tui(TuiArgs.defaults, [])
    | [ "-h" ]
    | [ "--help" ] ->
        Print
            {
                ExitCode = 0
                Stdout = usage
                Stderr = ""
            }
    | [ "--version" ] ->
        Print
            {
                ExitCode = 0
                Stdout = versionText
                Stderr = ""
            }
    | [ "--build-info" ] ->
        Print
            {
                ExitCode = 0
                Stdout = buildInfo ()
                Stderr = ""
            }
    | "envd" :: rest -> parseEnvd rest
    | "run" :: rest -> parseRun rest
    | "goal" :: rest -> parseGoal rest
    | "workflow" :: "run" :: rest -> parseWorkflow false rest
    | "test" :: rest when List.contains "--help" rest || List.contains "-h" rest ->
        Print
            {
                ExitCode = 0
                Stdout =
                    $"Usage: {Product.binaryName} test [<file.test.json | directory>...] [--json]\nRuns workflow tests (default: .lem/tests): each in a fresh workspace, its agents, goals and commands faked.\n"
                Stderr = ""
            }
    | "test" :: rest -> Test(rest |> List.filter (fun a -> a <> "--json"), List.contains "--json" rest)
    | "workflow" :: "validate" :: rest -> parseWorkflow true rest
    | [ "workflow"; "list" ] ->
        Workflow
            {
                File = ""
                Validate = false
                List = true
                Inputs = []
                Json = false
                Selections = []
            }
    | "workflow" :: _ -> failure "workflow takes run, validate or list" workflowUsage
    | [ "trust" ] -> Trust(TrustArgs.Add None)
    | [ "trust"; "--list" ] -> Trust TrustArgs.List
    | [ "trust"; "--remove" ] -> Trust(TrustArgs.Remove None)
    | [ "trust"; "--remove"; dir ] -> Trust(TrustArgs.Remove(Some dir))
    | [ "trust"; dir ] when not (dir.StartsWith '-') -> Trust(TrustArgs.Add(Some dir))
    | "trust" :: _ -> failure "trust takes a directory, --remove [<dir>] or --list" usage
    | [ "variants" ]
    | [ "variants"; "list" ] -> Variants VariantsView.List
    | [ "variants"; "explain" ] -> Variants VariantsView.Explain
    | [ "variants"; "schema" ] -> Variants VariantsView.Schema
    | "variants" :: _ -> failure "variants takes list, explain or schema" usage
    | "auth" :: rest ->
        match AuthCommand.parse rest with
        | Ok command -> Auth command
        | Error e -> failure e authUsage
    | [ "serve" ] -> Serve None
    | [ "serve"; "--tcp" ] -> Serve(Some 0)
    | [ "serve"; "--tcp"; port ] ->
        match Int32.TryParse(port, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
        | true, n when n > 0 && n < 65536 -> Serve(Some n)
        | _ -> failure $"invalid port: {port}" usage
    | "serve" :: _ -> failure "serve takes --tcp [<port>]" usage
    | "replay" :: rest ->
        match Lem.Replay.ReplayCommand.parse rest with
        | Ok args -> Replay args
        | Error e -> failure e Lem.Replay.ReplayCommand.usage
    | "grants" :: rest -> parseGrants rest
    | [ "ledger"; "-h" ]
    | [ "ledger"; "--help" ] ->
        Print
            {
                ExitCode = 0
                Stdout = ledgerUsage
                Stderr = ""
            }
    | "ledger" :: rest ->
        match LedgerCommand.parse rest with
        | Ok command -> Ledger command
        | Error e -> failure e ledgerUsage
    | "attach" :: rest -> parseTui true rest
    | first :: _ when first.StartsWith '-' -> parseTui false args
    | other ->
        let given = String.concat " " other
        failure $"unknown arguments: {given}" usage
