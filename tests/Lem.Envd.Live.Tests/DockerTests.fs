/// envd uploaded into Docker containers (T010, spec §9.2's bootstrap: `Upload` then `Exec`): the
/// native binary is copied in as `docker cp` copies a file, started with `docker exec -i` or as the
/// container's main process, and reached over its standard input and output. The capability suites
/// also run against it (LiveTests, `Reach.Docker`). `DOCKER_TESTS=1` requires Docker and a native
/// binary (Harness's `Docker`); otherwise these are skipped.
module Lem.Envd.Live.Tests.DockerTests

open System
open System.Diagnostics
open System.Text
open Expecto
open Lem.Effects
open Lem.Envd
open Lem.Envd.Live.Tests.Harness
open Lem.Rpc

/// Skips, or fails where Docker is required, when the tests cannot run here.
let private requireDocker () =
    if not Docker.required then
        skiptest "set DOCKER_TESTS=1 (Docker and a native linux-x64 binary)"

    match Docker.unavailable.Force() with
    | None -> ()
    | Some why -> failtest $"DOCKER_TESTS=1, but {why}"

/// `docker <args>` whose standard input and output are envd's protocol, and the client over them.
let private connectThrough (args: string list) : Process * EnvClient =
    let info =
        ProcessStartInfo(
            "docker",
            args,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        )

    match Process.Start info with
    | null -> failtest "docker did not start"
    | child ->
        let transport =
            StreamTransport.create
                (ConnectionLimits.frames ConnectionLimits.defaults)
                child.StandardOutput.BaseStream
                child.StandardInput.BaseStream

        child, connect transport

/// Closes the connection; envd exits at the end of its input, and so does the docker client.
let private close (child: Process) (client: EnvClient) =
    wait (EnvClient.close client) |> ignore

    if not (child.WaitForExit(TimeSpan.FromSeconds 15.0)) then
        child.Kill true
        failtest "the docker client did not exit after the connection closed"

/// The commands running in a container (`docker top`).
let private processes (container: string) : string =
    Docker.ok [ "top"; container; "-o"; "pid,args" ]

[<Tests>]
let tests =
    testSequenced
    <| testList
        "envd in Docker"
        [
            test "Docker and a native binary are there when DOCKER_TESTS=1" { requireDocker () }

            test "an uploaded envd serves a container that shares no files with the host" {
                requireDocker ()
                // Root, as images run by default; nothing mounted.
                let container = Docker.start []

                try
                    Docker.ok [ "exec"; container; "mkdir"; "-p"; "/work"; "/state" ] |> ignore

                    let child, client =
                        connectThrough
                            [
                                "exec"
                                "-i"
                                container
                                Docker.uploaded
                                "envd"
                                "--stdio"
                                "--workspace"
                                "/work"
                                "--state"
                                "/state"
                            ]

                    let platform = client.Platform
                    Expect.equal platform.Os "linux" "envd reports the container's OS"
                    Expect.isSome platform.Libc "and its C library"
                    Expect.equal platform.Workspace "/work" "and the workspace in the container's syntax"
                    Expect.contains platform.Features "pty" "terminals are served"

                    // A file written through envd is in the container, not on the host.
                    let text = "written through envd\n"
                    ok (wait (client.Fs.WriteFile "/work/hello.txt" (Encoding.UTF8.GetBytes text) none))

                    Expect.equal
                        (Docker.ok [ "exec"; container; "cat"; "/work/hello.txt" ] + "\n")
                        text
                        "the container has the file"

                    Expect.isFalse (IO.File.Exists "/work/hello.txt") "the host does not"

                    // Processes run in the container, in the workspace.
                    let output =
                        ok (
                            wait (
                                client.Shell.Run
                                    (Command.script "pwd; cat hello.txt; test -x /opt/lem/* && echo uploaded")
                                    none
                            )
                        )

                    Expect.equal
                        (Output.stdoutText output)
                        $"/work\n{text}uploaded\n"
                        "a command runs in the workspace and sees the uploaded binary"

                    // Hashing (blobs, digests) works with what the image has.
                    let blob = wait (client.Blobs.Put (Encoding.UTF8.GetBytes "abc") none)

                    Expect.equal
                        blob.Hash.Hex
                        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
                        "a blob is named by its SHA-256"

                    Expect.stringContains (processes container) "envd --stdio" "envd runs in the container"
                    close child client
                    Expect.isFalse ((processes container).Contains "envd --stdio") "envd exited with its connection"
                finally
                    Docker.remove container
            }

            test "envd exits when its docker client is killed" {
                requireDocker ()
                let container = Docker.start []

                try
                    let child, client =
                        connectThrough
                            [
                                "exec"
                                "-i"
                                container
                                Docker.uploaded
                                "envd"
                                "--stdio"
                                "--workspace"
                                "/tmp"
                            ]

                    Expect.equal client.Platform.Workspace "/tmp" "connected"
                    Expect.stringContains (processes container) "envd --stdio" "envd runs in the container"
                    // A host that dies takes the client with it: `docker exec` does not forward the
                    // kill, but the end of envd's input stops it.
                    child.Kill()
                    child.WaitForExit()

                    let rec gone attempts =
                        if not ((processes container).Contains "envd --stdio") then
                            true
                        elif attempts = 0 then
                            false
                        else
                            (Threading.Thread.Sleep 100
                             gone (attempts - 1))

                    Expect.isTrue (gone 100) "envd exited at the end of its input"
                finally
                    Docker.remove container
            }

            test "envd can be the main process of a container without a shell" {
                requireDocker ()
                // An image may have no shell and no `sleep` (distroless): the binary is uploaded
                // into the created container, which then runs it, attached.
                let container =
                    Docker.ok
                        [
                            "create"
                            "--interactive"
                            "--entrypoint"
                            Docker.uploaded
                            Docker.image
                            "envd"
                            "--stdio"
                            "--workspace"
                            "/tmp"
                        ]

                try
                    Docker.upload container

                    let child, client =
                        connectThrough [ "start"; "--attach"; "--interactive"; container ]

                    Expect.equal client.Platform.Workspace "/tmp" "connected"

                    let output =
                        ok (wait (client.Shell.Run (Command.exec Docker.uploaded [ "--version" ]) none))

                    Expect.isNonEmpty (Output.stdoutText output) "the uploaded binary runs as a command too"
                    close child client

                    Expect.equal
                        (Docker.ok [ "inspect"; "--format"; "{{.State.Running}} {{.State.ExitCode}}"; container ])
                        "false 0"
                        "the container stopped with envd, cleanly"
                finally
                    Docker.remove container
            }
        ]
