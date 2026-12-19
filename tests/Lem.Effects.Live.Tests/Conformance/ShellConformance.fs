/// The shell conformance suite: what every `Shell` interpreter must do on a real machine (Linux and
/// macOS with `/bin/sh`, Windows with PowerShell 7). `LocalShell` passes it here; envd's proxy (in
/// process and over a child's stdio) passes it in Lem.Envd.Live.Tests, which compiles the same file.
module Lem.Effects.Live.Tests.Conformance.ShellConformance

open System
open System.IO
open System.Text
open Expecto
open Lem.Effects
open Lem.Effects.Live

/// What the tests run in: the shell under test and the real clock.
type Env =
    {
        Clock: Clock
        Shell: Shell
        Scope: Scope
    }

    interface IClock with
        member env.Clock = env.Clock

    interface IShell with
        member env.Shell = env.Shell

    interface IScopeWith<Env> with
        member env.Scope = env.Scope
        member env.WithScope scope = { env with Scope = scope }

    override env.ToString() = $"Env({env.Scope})"

let private windows = OperatingSystem.IsWindows()

/// A script for the default shell: POSIX sh, or PowerShell 7 on Windows.
let private script (posix: string) (pwsh: string) =
    Command.script (if windows then pwsh else posix)

/// Text with Windows line endings normalized, for comparing shell output.
let private lines (text: string) = text.Replace("\r\n", "\n")

let private runWithin (limit: TimeSpan) (env: Env) (effect: Eff<Env, 'T>) : 'T =
    (Eff.run env effect).WaitAsync(limit).GetAwaiter().GetResult()

let private runIn (env: Env) (effect: Eff<Env, 'T>) : 'T =
    runWithin (TimeSpan.FromSeconds 120.0) env effect

let private tempDirectory () =
    let dir =
        Path.Combine(Path.GetTempPath(), "shell-tests-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory dir |> ignore
    dir

let private removeDirectory (dir: string) =
    try
        Directory.Delete(dir, true)
    with _ ->
        ()

/// `setpriv` (util-linux) on Linux: it starts a program that dies with its parent (`--pdeathsig`).
let private pdeathsig () : string option =
    if OperatingSystem.IsLinux() then
        [ "/usr/bin/setpriv"; "/bin/setpriv" ] |> List.tryFind File.Exists
    else
        None

/// What a process's state shows: its `/proc/<pid>/stat` (Linux; the state follows the command's
/// name, which ends with the last `)`), else the state `ps` prints (`R` from PowerShell), else
/// nothing. A zombie (killed, not reaped yet) or no state at all is not alive.
let private aliveIn (probed: string) : bool =
    let text = probed.Trim()
    let close = text.LastIndexOf ')'

    let state =
        if close > 0 then
            if close + 2 < text.Length then
                Some text[close + 2]
            else
                None
        elif text.Length > 0 then
            Some text[0]
        else
            None

    match state with
    | Some state -> not ("ZX".Contains state)
    | None -> false

/// Whether a process still runs, asked through the shell under test, so `pid` is one of its PID
/// namespace: envd in a container started without `--pid=host` has its own (T156a). The container's
/// PID 1 is `sleep`, which never reaps, so a killed child stays a zombie there.
let private alive (pid: int) : Eff<Env, bool> =
    let probe =
        script
            $"cat /proc/{pid}/stat 2>/dev/null || ps -o stat= -p {pid} 2>/dev/null; exit 0"
            $"$p = Get-Process -Id {pid} -ErrorAction SilentlyContinue; if ($p -and -not $p.HasExited) {{ 'R' }}"

    eff {
        match! Shell.run probe with
        | Ok output -> return aliveIn (Output.stdoutText output)
        | Error e -> return failtest $"the probe of {pid} failed: {e}"
    }

/// Tests that the shells made by `create` conform. `create` gets an existing directory with one file,
/// `marker.txt`, which must be the shell's default working directory; it is called once per test.
/// `release` cleans up after a shell.
let tests (name: string) (create: string -> Shell) (release: Shell -> unit) : Test =
    let withEnv (body: Env -> unit) =
        let dir = tempDirectory ()
        File.WriteAllText(Path.Combine(dir, "marker.txt"), "")
        let shell = create dir

        try
            body
                {
                    Clock = SystemClock.clock
                    Shell = shell
                    Scope = Scope.root
                }
        finally
            release shell
            removeDirectory dir

    let run (command: Command) =
        let mutable result = None

        withEnv (fun env ->
            match runIn env (Shell.run command) with
            | Ok output -> result <- Some output
            | Error e -> failtest (string e))

        result.Value

    testList
        $"Shell conformance ({name})"
        [
            test "runs a script and captures its output and exit code" {
                let output =
                    run (
                        script
                            "echo hello; echo oops 1>&2; exit 3"
                            "Write-Output hello; [Console]::Error.WriteLine('oops'); exit 3"
                    )

                Expect.equal (lines (Output.stdoutText output)) "hello\n" "stdout"
                Expect.equal (lines (Output.stderrText output)) "oops\n" "stderr"
                Expect.equal output.ExitCode 3 "exit code"
            }

            test "passes standard input and closes it" {
                let output =
                    run (
                        script "cat" "[Console]::Out.Write([Console]::In.ReadToEnd())"
                        |> Command.withStdinText "line 1\nline 2\n"
                    )

                Expect.equal (lines (Output.stdoutText output)) "line 1\nline 2\n" "echoed"

                let empty = run (script "cat" "[Console]::Out.Write([Console]::In.ReadToEnd())")
                Expect.equal (Output.stdoutText empty) "" "no input: stdin is closed, so nothing hangs"
            }

            test "runs in the working directory with the environment variables given" {
                let listing = run (script "ls" "Get-ChildItem -Name")
                Expect.equal (lines (Output.stdoutText listing)) "marker.txt\n" "default working directory"

                let printVar =
                    script "printf %s \"$EFFECTS_TEST_VAR\"" "[Console]::Out.Write($env:EFFECTS_TEST_VAR)"

                let set =
                    run (printVar |> Command.withEnv (Inherit [ "EFFECTS_TEST_VAR", Some "value 1" ]))

                Expect.equal (Output.stdoutText set) "value 1" "inherited and set"

                let path =
                    Environment.GetEnvironmentVariable "PATH"
                    |> Option.ofObj
                    |> Option.defaultValue ""

                let exact =
                    run (
                        printVar
                        |> Command.withEnv (
                            Exactly
                                [
                                    "PATH", path
                                    if windows then
                                        "SystemRoot", Environment.GetEnvironmentVariable "SystemRoot" |> string
                                ]
                        )
                    )

                Expect.equal (Output.stdoutText exact) "" "exactly: the variable is not inherited"
            }

            test "passes arguments without a shell, verbatim" {
                if not windows then
                    let output =
                        run (Command.exec "/bin/sh" [ "-c"; "printf '%s|' \"$@\""; "sh"; "a b"; "\"q\""; "$HOME"; "" ])

                    Expect.equal (Output.stdoutText output) "a b|\"q\"|$HOME||" "arguments"
            }

            test "a program that does not exist is an expected failure" {
                withEnv (fun env ->
                    match runIn env (Shell.exec "no-such-program-for-effects-tests" []) with
                    | Error(NotStarted("no-such-program-for-effects-tests", _)) -> ()
                    | other -> failtest $"{other}")
            }

            test "cancelling kills the process" {
                withEnv (fun env ->
                    let started = env.Clock.Monotonic()

                    let result =
                        runIn
                            env
                            (Eff.timeout
                                (TimeSpan.FromMilliseconds 500.0)
                                (Shell.run (script "sleep 60" "Start-Sleep -Seconds 60")))

                    Expect.isNone result "timed out"

                    Expect.isLessThan
                        (env.Clock.Monotonic() - started)
                        (TimeSpan.FromSeconds 30.0)
                        "did not wait for the process")
            }

            test "spawned processes stream output and take input while running" {
                withEnv (fun env ->
                    let spec =
                        {
                            Program =
                                Script(
                                    if windows then
                                        "Write-Output ready; $line = [Console]::In.ReadLine(); Write-Output \"got $line\""
                                    else
                                        "echo ready; read line; echo \"got $line\""
                                )
                            Cwd = None
                            Env = Inherit []
                        }

                    let program =
                        Shell.withProcess spec (fun proc ->
                            eff {
                                let output = StringBuilder()
                                let mutable ready = false

                                while not ready do
                                    match! Shell.read proc with
                                    | Some(Stdout bytes) ->
                                        output.Append(Encoding.UTF8.GetString bytes) |> ignore
                                        ready <- output.ToString().Contains "ready"
                                    | Some(Stderr _) -> ()
                                    | None -> ready <- true

                                do! Shell.write proc (Encoding.UTF8.GetBytes "x\n")
                                do! Shell.closeStdin proc
                                let mutable reading = true

                                while reading do
                                    match! Shell.read proc with
                                    | Some(Stdout bytes) -> output.Append(Encoding.UTF8.GetString bytes) |> ignore
                                    | Some(Stderr _) -> ()
                                    | None -> reading <- false

                                let! code = Shell.wait proc
                                return lines (output.ToString()), code
                            })

                    match runIn env program with
                    | Ok(output, code) ->
                        Expect.equal output "ready\ngot x\n" "output"
                        Expect.equal code 0 "exit code"
                    | Error e -> failtest (string e))
            }

            // T142: `shell.run` kills a command that ran out of time with `Kill`, and a command line
            // that started more processes must not leave them running (or holding its output open).
            test "killing a spawned process kills its children" {
                withEnv (fun env ->
                    let spec =
                        {
                            Program =
                                Script(
                                    if windows then
                                        "$p = Start-Process -FilePath pwsh -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 300' -NoNewWindow -PassThru; Write-Output \"child $($p.Id)\"; $p.WaitForExit()"
                                    else
                                        "sleep 300 & echo \"child $!\"; wait"
                                )
                            Cwd = None
                            Env = Inherit []
                        }

                    // The child's id once it is known, to end it if the test fails before its kill.
                    let seen = ref None

                    let program =
                        eff {
                            match! Shell.spawn spec with
                            | Error e -> return Error e
                            | Ok proc ->
                                let output = StringBuilder()
                                let mutable child = None

                                while child.IsNone do
                                    match! Shell.read proc with
                                    | Some(Stdout bytes) ->
                                        output.Append(Encoding.UTF8.GetString bytes) |> ignore
                                        let text = lines (output.ToString())
                                        let at = text.IndexOf "child "

                                        if at >= 0 && text.IndexOf('\n', at) > at then
                                            child <-
                                                Some(
                                                    int (
                                                        text.Substring(at + 6, text.IndexOf('\n', at) - at - 6).Trim()
                                                    )
                                                )
                                    | Some(Stderr _) -> ()
                                    | None -> failtest $"it ended first: {output}"

                                seen.Value <- child

                                // The probe sees the child run, in the shell's PID namespace.
                                let! running = alive child.Value

                                if not running then
                                    do! Shell.kill proc
                                    failtest $"the probe does not see the child ({child.Value}) run"

                                do! Shell.kill proc
                                let mutable reading = true

                                // Its output ends: nothing it started holds it open.
                                while reading do
                                    match! Shell.read proc with
                                    | Some _ -> ()
                                    | None -> reading <- false

                                let! _ = Shell.wait proc
                                return Ok child.Value
                        }

                    // A child the kill missed holds the output open until it ends, long after this.
                    let ran =
                        try
                            runWithin (TimeSpan.FromSeconds 60.0) env program
                        with :? TimeoutException ->
                            // The kill missed the child: end it, so it does not outlive the test.
                            match seen.Value with
                            | Some pid ->
                                runIn env (Shell.run (script $"kill -9 {pid}" $"Stop-Process -Id {pid} -Force"))
                                |> ignore
                            | None -> ()

                            failtest "the output did not end after the kill: a process it started holds it open"

                    match ran with
                    | Ok child ->
                        // Asked through the shell under test: its process ids are those of its PID
                        // namespace (a container's, for envd in Docker), not this machine's (T156a).
                        let mutable waited = 0

                        while runIn env (alive child) && waited < 100 do
                            Threading.Thread.Sleep 100
                            waited <- waited + 1

                        Expect.isFalse (runIn env (alive child)) $"the child ({child}) was killed too"
                    | Error e -> failtest (string e))
            }

            // T135: on Linux a child that asks to die with its parent (PR_SET_PDEATHSIG, as bubblewrap's
            // --die-with-parent does) dies when the *thread* that started it ends, and thread-pool
            // threads end after 20 s idle. A process must live until it ends, whoever asked for it.
            test "a process outlives the thread that asked for it" {
                match pdeathsig () with
                | None -> skiptest "needs Linux and setpriv (util-linux)"
                | Some setpriv ->
                    withEnv (fun env ->
                        let spec =
                            {
                                Program =
                                    Exec(
                                        setpriv,
                                        [
                                            "--pdeathsig"
                                            "KILL"
                                            "--"
                                            "/bin/sh"
                                            "-c"
                                            "echo ready; read line; echo \"got $line\""
                                        ]
                                    )
                                Cwd = None
                                Env = Inherit []
                            }

                        // The thread that asks waits until the process runs (and so has asked to die
                        // with it), then ends.
                        let spawnReady: Eff<Env, Result<Proc * string, ShellError>> =
                            eff {
                                match! Shell.spawn spec with
                                | Error e -> return Error e
                                | Ok proc ->
                                    let output = StringBuilder()
                                    let mutable reading = true

                                    while reading do
                                        match! Shell.read proc with
                                        | Some(Stdout bytes) ->
                                            output.Append(Encoding.UTF8.GetString bytes) |> ignore
                                            reading <- not (output.ToString().Contains "ready")
                                        | Some(Stderr _) -> ()
                                        | None -> reading <- false

                                    return Ok(proc, output.ToString())
                            }

                        let mutable spawned = None
                        let asker = Threading.Thread(fun () -> spawned <- Some(runIn env spawnReady))
                        asker.Start()
                        asker.Join()
                        // A child that dies with the thread that started it is gone by now.
                        Threading.Thread.Sleep 500

                        match spawned with
                        | Some(Ok(proc, ready)) ->
                            let talk =
                                eff {
                                    do! Shell.write proc (Encoding.UTF8.GetBytes "x\n")
                                    do! Shell.closeStdin proc
                                    let output = StringBuilder(ready)
                                    let mutable reading = true

                                    while reading do
                                        match! Shell.read proc with
                                        | Some(Stdout bytes) -> output.Append(Encoding.UTF8.GetString bytes) |> ignore
                                        | Some(Stderr _) -> ()
                                        | None -> reading <- false

                                    let! code = Shell.wait proc
                                    return lines (output.ToString()), code
                                }

                            let output, code = runIn env talk
                            Expect.equal (output, code) ("ready\ngot x\n", 0) "the process lived on"
                        | Some(Error e) -> failtest (string e)
                        | None -> failtest "nothing was spawned")
            }

            // A long session: envd's proxies stream each process's output over a channel of their
            // connection, and a connection has at most 256 open at a time. A program that starts
            // quickly (PowerShell takes a while), so the test stays short everywhere.
            test "runs more commands in a row than a connection has channels" {
                withEnv (fun env ->
                    let command =
                        if windows then
                            Command.exec "cmd.exe" [ "/d"; "/c"; "echo ok" ]
                        else
                            Command.exec "/bin/sh" [ "-c"; "echo ok" ]

                    for i in 1..300 do
                        match runIn env (Shell.run command) with
                        | Ok output ->
                            Expect.equal (lines (Output.stdoutText output), output.ExitCode) ("ok\n", 0) $"run {i}"
                        | Error e -> failtest $"run {i}: {e}")
            }
        ]
