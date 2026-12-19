namespace Lem.Agents

open Lem.Sdk

/// What an agent may use (spec §7.1: attenuation, enforced twice). A capability names bindings a cell
/// may call (types: the child's kernel declares no others) and what the sandbox leaves it (no `fs.write`: a
/// read-only workspace; no `net`: no network).
type Attenuation =
    {
        /// The capabilities in effect, sorted.
        Capabilities: string list
        /// The bindings the child's kernel declares: exact paths, or `group.*`.
        Bindings: string list
        Sandbox: SandboxOverrides
    }

    override this.ToString() =
        "attenuation (" + String.concat ", " this.Capabilities + ")"

[<RequireQualifiedAccess>]
module Capabilities =
    /// The capabilities and the bindings each lets cells call.
    let vocabulary: (string * string list * string) list =
        [
            "fs.read", [ "fs.read"; "fs.list"; "fs.stat"; "diff" ], "Read files."
            "fs.write", [ "fs.write"; "fs.patch"; "fs.edit"; "fs.editRange" ], "Write and edit files."
            "repo", [ "repo.*" ], "Search the repository."
            "shell", [ "shell.*" ], "Run commands."
            "shell.test", [ "shell.*" ], "Run commands to test (in a read-only workspace unless fs.write)."
            "jobs", [ "jobs.*" ], "Background jobs."
            "net", [], "The network (commands and fetches)."
            "history", [ "history.*"; "context.*" ], "The session's history and context pins."
            "agents", [ "agents.*" ], "Invoke other agents."
            "llm", [], "Model calls (every agent's session makes them)."
            "ledger.read", [ "ledger.relevant"; "ledger.check"; "ledger.spanDigest" ], "Read the decision ledger."
            "ledger.write",
            [
                "ledger.open"
                "ledger.ask"
                "ledger.suggest"
                "ledger.addFinding"
                "ledger.draftWhy"
            ],
            "Open and ask decisions in the ledger, suggest answers, add findings and draft why (never settle)."
        ]

    /// Every capability: what a session that is no agent may use.
    let all: string list = vocabulary |> List.map (fun (name, _, _) -> name)

    /// Bindings every agent keeps: reading output that was cut, the working directory, recall.
    let always: string list = [ "blobs.*"; "cd"; "cwd"; "recall" ]

    let isKnown (name: string) =
        vocabulary |> List.exists (fun (known, _, _) -> known = name)

    /// Whether a binding's path is among `allowed` (exact paths, or `group.*`).
    let allows (allowed: string list) (path: string) : bool =
        allowed
        |> List.exists (fun pattern ->
            if pattern.EndsWith ".*" then
                path.StartsWith(pattern.Substring(0, pattern.Length - 1))
            else
                pattern = path)

    /// What an agent with `declared` capabilities (all of its caller's when `None`) may use when invoked
    /// by a caller who may use `caller`: never more than the caller (spec §7.1), with the agent's sandbox
    /// overrides tightened by what it lacks.
    let attenuate (caller: string list) (declared: string list option) (sandbox: SandboxOverrides) : Attenuation =
        let capabilities =
            match declared with
            | Some declared -> declared |> List.filter (fun c -> List.contains c caller)
            | None -> caller
            |> List.distinct
            |> List.sort

        let bindings =
            always
            @ (vocabulary
               |> List.filter (fun (name, _, _) -> List.contains name capabilities)
               |> List.collect (fun (_, bindings, _) -> bindings))
            |> List.distinct

        let has name = List.contains name capabilities

        {
            Capabilities = capabilities
            Bindings = bindings
            Sandbox =
                { sandbox with
                    Workspace =
                        if has "fs.write" then
                            sandbox.Workspace
                        else
                            Some WorkspaceAccess.ReadOnly
                    Network =
                        if has "net" then
                            sandbox.Network
                        else
                            Some NetworkAccess.Denied
                }
        }
