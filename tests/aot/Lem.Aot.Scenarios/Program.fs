/// Lists and runs scenarios. Lem.Aot.Diff runs this on the JIT and as a native binary and compares
/// stdout, stderr and the exit code.
module Lem.Aot.Scenarios.Program

let private usage =
    "Usage: Lem.Aot.Scenarios <command>\n\n"
    + "  list               names of the scenarios that run on this platform\n"
    + "  list --canaries    names of the scenarios that must differ (the diff self-test)\n"
    + "  run <name>         run one scenario and print its output\n"
    + "  platform           print the detected platform\n"
    + "  rpc-peer           serve the JSON-RPC test service on stdin and stdout\n"
    + "  ext-peer           serve the sample extension on stdin and stdout (extension protocol)\n"
    + "  workflow-peer      serve an F# extension with a workflow node kind on stdin and stdout\n"
    + "  fake-gh <args>     a fake gh (pull requests, issues, comments) over LEM_FAKE_GH's JSON file\n"
    + "  kernel-peer        serve the script kernel on stdin and stdout (kernel protocol)\n"
    + "  envd-peer <workspace> <state>   serve envd on stdin and stdout (environment protocol)\n"
    + "  envd --stdio --workspace <dir> --state <dir> [--shell <name>]   the binary's envd mode, as hosts start it\n"

let private writeLines (lines: string seq) =
    for line in lines do
        stdout.Write(line + "\n")

let private run (scenario: Scenario) : int =
    try
        scenario.Run().GetAwaiter().GetResult() |> writeLines
        0
    with e ->
        // Identical on both sides, but the diff still fails: a scenario must succeed on the JIT.
        writeLines [ $"unhandled {e.GetType().FullName}: {Show.escape e.Message}" ]
        1

[<EntryPoint>]
let main argv =
    let platform = Platform.current ()

    let names (scenarios: Scenario list) =
        scenarios
        |> List.filter (fun s -> s.RunsOn platform)
        |> List.map (fun s -> s.Name)
        |> writeLines

        0

    match List.ofArray argv with
    | [ "list" ] -> names Registry.all
    | [ "list"; "--canaries" ] -> names Registry.canaries
    | [ "run"; name ] ->
        match Registry.tryFind name with
        | None ->
            stderr.Write $"unknown scenario: {name}\n"
            2
        | Some scenario when not (scenario.RunsOn platform) ->
            stderr.Write $"scenario {name} does not run on {platform}\n"
            2
        | Some scenario -> run scenario
    | [ "platform" ] ->
        writeLines [ string platform ]
        0
    | [ "rpc-peer" ] -> Rpc.Peer.serve ()
    | [ "ext-peer" ] -> Extensions.SampleHost.servePeer ()
    | [ "workflow-peer" ] -> Extensions.WorkflowPeer.serve ()
    | "fake-gh" :: args -> Extensions.FakeGh.run args
    | [ "kernel-peer" ] -> Kernel.ScriptKernel.serve ()
    | [ "envd-peer"; workspace; state ] -> Envd.servePeer workspace state
    | "envd" :: "--stdio" :: options -> Environments.serveEnvd options
    | _ ->
        stderr.Write usage
        2
