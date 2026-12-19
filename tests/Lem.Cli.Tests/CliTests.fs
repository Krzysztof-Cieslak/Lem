module Lem.Cli.Tests.CliTests

open Expecto
open Lem
open Lem.Cli
open Lem.Envd.Live
open Lem.Sqlite
open Lem.Contracts

/// What a printing command prints.
let private printed (args: string list) : Cli.Outcome =
    match Cli.parse args with
    | Cli.Print outcome -> outcome
    | other -> failtest $"expected output, got {other}"

[<Tests>]
let tests =
    testList
        "Cli"
        [
            test "goal: an objective with its checks, protected paths, notes and limits; or a run to resume" {
                match
                    Cli.parse
                        [
                            "goal"
                            "make"
                            "the tests pass"
                            "--verify"
                            "dotnet test"
                            "--hidden"
                            "./check.sh"
                            "--review"
                            "no hacks"
                            "--protect"
                            "tests/**"
                            "--note"
                            "keep it small"
                            "--usd"
                            "5"
                            "--max-iterations"
                            "4"
                            "--continue"
                            "--model"
                            "anthropic/claude-sonnet-5-5"
                        ]
                with
                | Cli.Goal args ->
                    let spec = args.Goal.Value
                    Expect.equal spec.Objective "make the tests pass" "the objective"

                    Expect.equal
                        spec.Verify
                        [
                            Lem.Goals.Check.Command("verify", "dotnet test", 0)
                            Lem.Goals.Check.Hidden("hidden-2", "./check.sh", 0)
                            Lem.Goals.Check.Evaluator("review-3", "reviewer", "no hacks")
                        ]
                        "checks"

                    Expect.equal spec.Protect [ "tests/**" ] "protected"
                    Expect.equal spec.Notes [ "keep it small" ] "notes"
                    Expect.equal spec.Budget.Usd (Some 5m) "budget"
                    Expect.equal spec.Stop.MaxIterations 4 "iterations"
                    Expect.equal spec.Context Lem.Goals.GoalContext.Continue "context"
                    Expect.equal args.Selections.Length 1 "the model"
                | other -> failtest $"{other}"

                match Cli.parse [ "goal"; "--resume"; "goal-1" ] with
                | Cli.Goal args -> Expect.equal args.Resume (Some "goal-1") "resume"
                | other -> failtest $"{other}"

                Expect.equal (printed [ "goal"; "no checks" ]).ExitCode 2 "a goal needs a check"
                Expect.stringContains Cli.usage "goal <objective> --verify <command>" "the usage"

                let commitOf (args: string list) =
                    match Cli.parse ([ "goal"; "x"; "--verify"; "true" ] @ args) with
                    | Cli.Goal { Goal = Some spec } -> spec.Commit
                    | other -> failtest $"{other}"

                Expect.equal (commitOf []) None "no commits by default"
                Expect.equal (commitOf [ "--commit" ]) (Some Lem.Goals.CommitTo.Default) "--commit"

                Expect.equal (commitOf [ "--branch"; "wip/x" ]) (Some(Lem.Goals.CommitTo.Branch "wip/x")) "--branch"

                Expect.equal
                    (commitOf [ "--branch"; "wip/x"; "--commit" ])
                    (Some(Lem.Goals.CommitTo.Branch "wip/x"))
                    "--commit keeps the branch"

                Expect.equal (printed [ "goal"; "x"; "--verify"; "true"; "--branch"; "a..b" ]).ExitCode 2 "a bad branch"
            }

            test "workflow run|validate: a file, inputs as JSON or text, selections" {
                match
                    Cli.parse
                        [
                            "workflow"
                            "run"
                            "fix.json"
                            "--input"
                            "run_id=42"
                            "--input"
                            "who=world"
                            "--json"
                            "--model"
                            "anthropic/claude-sonnet-5-5"
                        ]
                with
                | Cli.Workflow args ->
                    Expect.equal args.File "fix.json" "file"
                    Expect.isFalse args.Validate "run"
                    Expect.equal args.Inputs [ "run_id", Json.int 42; "who", Json.String "world" ] "inputs"
                    Expect.isTrue args.Json "json"
                    Expect.equal args.Selections.Length 1 "model"
                | other -> failtest $"{other}"

                match Cli.parse [ "workflow"; "validate"; "w.json" ] with
                | Cli.Workflow args -> Expect.isTrue args.Validate "validate"
                | other -> failtest $"{other}"

                match Cli.parse [ "workflow"; "run"; "fix-ci"; "--input"; "run_id=1" ] with
                | Cli.Workflow args -> Expect.equal args.File "fix-ci" "a workflow of the catalog, by name"
                | other -> failtest $"{other}"

                match Cli.parse [ "workflow"; "list" ] with
                | Cli.Workflow args -> Expect.isTrue args.List "list"
                | other -> failtest $"{other}"

                Expect.equal (printed [ "workflow"; "run" ]).ExitCode 2 "a file or a name is needed"
                Expect.equal (printed [ "workflow"; "go"; "w.json" ]).ExitCode 2 "run or validate"
                Expect.stringContains Cli.usage "workflow run <file.json | name>" "the usage"
            }

            test "no arguments is the TUI; the usage names it and attach" {
                match Cli.parse [] with
                | Cli.Tui(args, []) -> Expect.equal args Lem.Tui.Live.TuiArgs.defaults "defaults"
                | other -> failtest $"{other}"

                Expect.stringContains Cli.usage "attach [--session <id> | --continue]" "attach"
                Expect.isFalse (Cli.usage.Contains "not there yet") "the TUI is there"
            }

            test "the TUI's options: a session, the newest, a title, selections; attach" {
                match Cli.parse [ "--session"; "01ABC" ] with
                | Cli.Tui(args, []) -> Expect.equal args.Session (Some "01ABC") "session"
                | other -> failtest $"{other}"

                match Cli.parse [ "-c"; "--model"; "anthropic/claude-sonnet-5-5"; "--surface"; "hybrid" ] with
                | Cli.Tui(args, selections) ->
                    Expect.isTrue args.Continue "continue"

                    Expect.equal
                        selections
                        [
                            "model.role.main", Json.String "anthropic/claude-sonnet-5-5"
                            "agent.actionSurface", Json.String "hybrid"
                        ]
                        "selections"
                | other -> failtest $"{other}"

                match Cli.parse [ "--title"; "first"; "--variant"; "codeact.budget.steps=5" ] with
                | Cli.Tui(args, [ slot, _ ]) ->
                    Expect.equal args.Title (Some "first") "title"
                    Expect.equal slot "codeact.budget.steps" "a variant"
                | other -> failtest $"{other}"

                match Cli.parse [ "attach"; "--session"; "01ABC" ] with
                | Cli.Attach args -> Expect.equal args.Session (Some "01ABC") "attach"
                | other -> failtest $"{other}"

                for wrong in
                    [
                        [ "--session"; "a"; "--continue" ]
                        [ "--model"; "nope" ]
                        [ "attach"; "--model"; "anthropic/x" ]
                        [ "--session" ]
                    ] do
                    let o = printed wrong
                    Expect.equal o.ExitCode 2 (String.concat " " wrong)
            }

            test "--help prints usage" {
                let o = printed [ "--help" ]
                Expect.equal o.ExitCode 0 "exit code"
                Expect.equal o.Stdout Cli.usage "usage"
            }

            test "--version prints name and version" {
                let o = printed [ "--version" ]
                Expect.equal o.ExitCode 0 "exit code"
                Expect.equal o.Stdout $"{Product.Name} {Product.Version}\n" "version"
            }

            test "--build-info names the embedded SQLite" {
                let o = printed [ "--build-info" ]
                Expect.equal o.ExitCode 0 "exit code"

                Expect.equal
                    o.Stdout
                    $"{Product.Name} {Product.Version}\nsqlite {Library.PinnedVersion} ({Library.PinnedSourceId})\n"
                    "build info"
            }

            test "unknown arguments fail with usage on stderr" {
                let o = printed [ "--bogus"; "x" ]
                Expect.equal o.ExitCode 2 "exit code"
                Expect.equal o.Stdout "" "stdout"
                Expect.stringContains o.Stderr "--bogus x" "names the arguments"
                Expect.stringContains o.Stderr "Usage:" "usage"
            }

            test "envd --stdio serves the environment protocol, with options" {
                match Cli.parse [ "envd"; "--stdio" ] with
                | Cli.Envd options -> Expect.equal options EnvdOptions.defaults "defaults"
                | other -> failtest $"{other}"

                match
                    Cli.parse
                        [
                            "envd"
                            "--workspace"
                            "w"
                            "--stdio"
                            "--state"
                            "s"
                            "--shell"
                            "sh"
                            "--retain"
                            "4096"
                        ]
                with
                | Cli.Envd options ->
                    Expect.equal
                        options
                        { EnvdOptions.defaults with
                            Workspace = Some "w"
                            State = Some "s"
                            Shell = Some "sh"
                            Retain = 4096
                        }
                        "options"
                | other -> failtest $"{other}"
            }

            test "envd needs --stdio and known options" {
                for args in
                    [
                        [ "envd" ]
                        [ "envd"; "--stdio"; "--bogus" ]
                        [ "envd"; "--stdio"; "--state" ]
                    ] do
                    let o = printed args
                    Expect.equal o.ExitCode 2 "exit code"
                    Expect.stringContains o.Stderr "envd --stdio" "envd usage"
            }

            test "envd is not in the usage" { Expect.isFalse (Cli.usage.Contains "envd") "hidden" }

            test "run takes a prompt, output, a model, a surface, variants and a session" {
                match
                    Cli.parse
                        [
                            "run"
                            "-p"
                            "fix the build"
                            "--json"
                            "--model"
                            "anthropic/claude-sonnet-5-5"
                            "--surface"
                            "hybrid"
                            "--variant"
                            "codeact.budget.steps=20"
                            "--session"
                            "s1"
                        ]
                with
                | Cli.Run args ->
                    Expect.equal args.Prompt "fix the build" "prompt"
                    Expect.isTrue args.Json "json"
                    Expect.equal args.Session (Some "s1") "session"

                    Expect.equal
                        args.Selections
                        [
                            "model.role.main", Json.String "anthropic/claude-sonnet-5-5"
                            "agent.actionSurface", Json.String "hybrid"
                            "codeact.budget.steps", Json.int 20
                        ]
                        "the explicit layer, in order"
                | other -> failtest $"{other}"
            }

            test "run takes a time limit: the turn's time budget in seconds" {
                for given, seconds in
                    [
                        "1200", 1200
                        "90s", 90
                        "20m", 1200
                        "2h", 7200
                        "1h30m", 5400
                        "1h5m30s", 3930
                        "0m45s", 45
                    ] do
                    match Cli.parse [ "run"; "-p"; "x"; "--time-limit"; given ] with
                    | Cli.Run args -> Expect.equal args.Selections [ "codeact.budget.seconds", Json.int seconds ] given
                    | other -> failtest $"{given}: {other}"

                for given in
                    [
                        "0"
                        "0s"
                        "-5"
                        "20min"
                        "m"
                        "20x"
                        "5s1m"
                        "1m1m"
                        "1.5h"
                        "20 m"
                        "9999999999"
                    ] do
                    let o = printed [ "run"; "-p"; "x"; "--time-limit"; given ]
                    Expect.equal o.ExitCode 2 given
                    Expect.stringContains o.Stderr "--time-limit takes a duration" given
            }

            test "run refuses what it cannot use" {
                for args in
                    [
                        [ "run" ]
                        [ "run"; "-p"; "  " ]
                        [ "run"; "-p"; "x"; "--model"; "claude" ]
                        [ "run"; "-p"; "x"; "--surface"; "both" ]
                        [ "run"; "-p"; "x"; "--variant"; "nothing" ]
                        [ "run"; "-p"; "x"; "--bogus" ]
                    ] do
                    let o = printed args
                    Expect.equal o.ExitCode 2 "exit code"
                    Expect.stringContains o.Stderr "run -p <prompt>" "run usage"
            }

            test "trust and variants" {
                Expect.equal (string (Cli.parse [ "trust" ])) "trust ." "the current directory"
                Expect.equal (string (Cli.parse [ "trust"; "../app" ])) "trust ../app" "a directory"
                Expect.equal (string (Cli.parse [ "trust"; "--remove" ])) "untrust ." "remove"
                Expect.equal (string (Cli.parse [ "trust"; "--list" ])) "trust --list" "list"
                Expect.equal (printed [ "trust"; "--bogus" ]).ExitCode 2 "unknown"
                Expect.equal (string (Cli.parse [ "variants" ])) "variants list" "list"
                Expect.equal (string (Cli.parse [ "variants"; "explain" ])) "variants explain" "explain"
                Expect.equal (string (Cli.parse [ "variants"; "schema" ])) "variants schema" "schema"
                Expect.equal (printed [ "variants"; "x" ]).ExitCode 2 "unknown"
            }

            test "auth logs in, out, lists and shows status" {
                Expect.equal (string (Cli.parse [ "auth"; "login"; "anthropic" ])) "auth login anthropic" "login"

                Expect.equal
                    (string (Cli.parse [ "auth"; "login"; "openai"; "--method"; "api_key" ]))
                    "auth login openai --method api_key"
                    "a method"

                Expect.equal (string (Cli.parse [ "auth"; "logout"; "openai" ])) "auth logout openai" "logout"
                Expect.equal (string (Cli.parse [ "auth"; "list" ])) "auth list" "list"
                Expect.equal (string (Cli.parse [ "auth"; "status" ])) "auth status" "status"

                let o = printed [ "auth"; "login" ]
                Expect.equal o.ExitCode 2 "exit code"
                Expect.stringContains o.Stderr "auth login <provider>" "the usage"
                Expect.stringContains o.Stderr "auth status" "every command"
                Expect.equal (printed [ "auth" ]).ExitCode 2 "no command"
                Expect.stringContains (printed [ "--help" ]).Stdout "auth login <provider>" "in the usage"
            }

            test "serve, on the local listener or loopback TCP" {
                Expect.equal (string (Cli.parse [ "serve" ])) "serve" "the preferred listener"
                Expect.equal (string (Cli.parse [ "serve"; "--tcp" ])) "serve --tcp 0" "any free port"
                Expect.equal (string (Cli.parse [ "serve"; "--tcp"; "7357" ])) "serve --tcp 7357" "a port"
                Expect.equal (printed [ "serve"; "--tcp"; "70000" ]).ExitCode 2 "not a port"
                Expect.equal (printed [ "serve"; "--x" ]).ExitCode 2 "unknown"
                Expect.stringContains Cli.usage "serve" "in the usage"
            }

            test "grants lists, allows, denies and revokes, host-wide or for a session" {
                let parsed (args: string list) =
                    match Cli.parse ("grants" :: args) with
                    | Cli.Grants command -> command
                    | other -> failtest $"{other}"

                Expect.equal (parsed []) (Lem.Host.GrantsCommand.List false) "list by default"
                Expect.equal (parsed [ "list" ]) (Lem.Host.GrantsCommand.List false) "list"
                Expect.equal (parsed [ "list"; "--all" ]) (Lem.Host.GrantsCommand.List true) "everything"

                Expect.equal
                    (parsed [ "allow"; "component.install"; "bun@1.4.5" ])
                    (Lem.Host.GrantsCommand.Grant(
                        Lem.Grants.GrantEffect.Allow,
                        "component.install",
                        "bun@1.4.5",
                        Lem.Host.GrantsScope.Host,
                        None
                    ))
                    "host-wide by default"

                Expect.equal
                    (parsed
                        [
                            "deny"
                            "shell.exec"
                            "git push **"
                            "--scope"
                            "session:01ABC"
                            "--reason"
                            "not here"
                        ])
                    (Lem.Host.GrantsCommand.Grant(
                        Lem.Grants.GrantEffect.Deny,
                        "shell.exec",
                        "git push **",
                        Lem.Host.GrantsScope.Session "01ABC",
                        Some "not here"
                    ))
                    "a session, a reason"

                Expect.equal
                    (parsed [ "allow"; "shell.exec"; "ls"; "--scope"; "host" ])
                    (Lem.Host.GrantsCommand.Grant(
                        Lem.Grants.GrantEffect.Allow,
                        "shell.exec",
                        "ls",
                        Lem.Host.GrantsScope.Host,
                        None
                    ))
                    "host, said"

                Expect.equal
                    (parsed [ "allow"; "env.credential"; "GH_TOKEN"; "--scope"; "repo" ])
                    (Lem.Host.GrantsCommand.Grant(
                        Lem.Grants.GrantEffect.Allow,
                        "env.credential",
                        "GH_TOKEN",
                        Lem.Host.GrantsScope.Repo,
                        None
                    ))
                    "the project in the current directory"

                Expect.equal (parsed [ "revoke"; "01G" ]) (Lem.Host.GrantsCommand.Revoke("01G", None)) "revoke"

                Expect.equal
                    (parsed [ "revoke"; "01G"; "--reason"; "done" ])
                    (Lem.Host.GrantsCommand.Revoke("01G", Some "done"))
                    "with a reason"

                for bad in
                    [
                        [ "grants"; "allow"; "component.install" ]
                        [ "grants"; "allow"; "component.install"; "bun@*"; "--scope"; "repos" ]

                        [ "grants"; "allow"; "component.install"; "bun@*"; "--scope"; "session:" ]
                        [ "grants"; "allow"; "component.install"; "bun@*"; "--bogus" ]
                        [ "grants"; "revoke" ]
                        [ "grants"; "bogus" ]
                    ] do
                    let o = printed bad
                    Expect.equal o.ExitCode 2 (String.concat " " bad)
                    Expect.stringContains o.Stderr "grants allow <action> <pattern>" "the usage"

                Expect.equal (printed [ "grants"; "--help" ]).ExitCode 0 "help"
                Expect.stringContains Cli.usage "grants list" "in the usage"
            }

            test "ledger lists, shows, settles, reopens and discards" {
                let parsed (args: string list) =
                    match Cli.parse ("ledger" :: args) with
                    | Cli.Ledger command -> command
                    | other -> failtest $"{other}"

                Expect.equal (parsed []) (Lem.Host.LedgerCommand.List(false, false)) "the open ones by default"
                Expect.equal (parsed [ "list"; "--all" ]) (Lem.Host.LedgerCommand.List(true, false)) "every one"
                Expect.equal (parsed [ "list"; "--stale" ]) (Lem.Host.LedgerCommand.List(false, true)) "the stale ones"
                Expect.equal (parsed [ "show"; "d-1" ]) (Lem.Host.LedgerCommand.Show "d-1") "show"

                Expect.equal
                    (parsed [ "settle"; "d-1"; "a" ])
                    (Lem.Host.LedgerCommand.Settle("d-1", "a", None, Lem.Host.DraftChoice.NoDraft))
                    "settle"

                Expect.equal
                    (parsed [ "settle"; "d-1"; "a,b"; "--note"; "both" ])
                    (Lem.Host.LedgerCommand.Settle("d-1", "a,b", Some "both", Lem.Host.DraftChoice.NoDraft))
                    "with a note"

                Expect.equal
                    (parsed [ "settle"; "d-1"; "a"; "--adopt-draft"; "--note"; "ok" ])
                    (Lem.Host.LedgerCommand.Settle("d-1", "a", Some "ok", Lem.Host.DraftChoice.Latest))
                    "adopting the latest draft"

                Expect.equal
                    (parsed [ "settle"; "d-1"; "a"; "--adopt-draft=2" ])
                    (Lem.Host.LedgerCommand.Settle("d-1", "a", None, Lem.Host.DraftChoice.Generation 2))
                    "adopting draft 2"

                Expect.isError (Lem.Host.LedgerCommand.parse [ "settle"; "d-1"; "a"; "--adopt-draft=0" ]) "draft 0"

                Expect.equal (parsed [ "why"; "d-1"; "Cheaper." ]) (Lem.Host.LedgerCommand.Why("d-1", "Cheaper.")) "why"

                Expect.equal
                    (parsed [ "reopen"; "d-1"; "--reason"; "new data" ])
                    (Lem.Host.LedgerCommand.Reopen("d-1", Some "new data"))
                    "reopen"

                Expect.equal (parsed [ "discard"; "d-1" ]) (Lem.Host.LedgerCommand.Discard "d-1") "discard"

                for bad in
                    [
                        [ "ledger"; "settle"; "d-1" ]
                        [ "ledger"; "settle"; "d-1"; "a"; "--bogus"; "x" ]
                        [ "ledger"; "show" ]
                        [ "ledger"; "bogus" ]
                    ] do
                    let o = printed bad
                    Expect.equal o.ExitCode 2 (String.concat " " bad)
                    Expect.stringContains o.Stderr "ledger settle <decision> <answer>" "the usage"

                Expect.equal (printed [ "ledger"; "--help" ]).ExitCode 0 "help"
                Expect.stringContains Cli.usage "ledger list" "in the usage"
            }
        ]
