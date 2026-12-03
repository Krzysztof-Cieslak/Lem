namespace Lem.CodeAct

open System
open Lem.Contracts
open Lem.Effects
open Lem.Envd
open Lem.Interpreters
open Lem.Kernel
open Lem.Sdk

/// The sandbox at the type level (spec §7.1: attenuation is enforced twice, by types and by the
/// sandbox): the core bindings' file operations run in envd, outside the sandbox, so before each
/// host call this refuses what the sandbox would refuse a process, by the same policy. A read needs
/// read access to its path, a write write access (`SandboxPolicy.access`).
///
/// Where no driver confines (the default, and Windows), a command writes anywhere the user can, so
/// the bindings' writes outside every root of the policy are the grants guard's to decide, as a
/// command's are (T151); denied paths (credentials, the data directory) and the policy's read-only
/// roots (protected paths, a reviewer's workspace) stay refused, and a refusal names the session's
/// policy, never a sandbox.
///
/// A sandboxed process can make symbolic links where it may write, and the check here reads paths as
/// written: so the session's file operations resolve paths beneath the policy's writable roots
/// (`roots`, `EnvClient.beneath`), where envd follows no link (T113b). A path through a link there
/// fails in envd (read it with the shell, which runs in the sandbox), however late the link appears.
[<RequireQualifiedAccess>]
module SandboxGuard =
    let private text (value: Value) : string option =
        match value with
        | Value.Inline(Json.String text) -> Some text
        | _ -> None

    /// The paths a host call of a core binding reads or writes, absolute and normalized, with the
    /// access it needs. Arguments that do not decode name no path (the binding refuses them).
    let paths (workspace: string) (os: Os) (call: HostCall) : (string * PathAccess) list =
        let settings = CoreSettings.defaults workspace os

        let resolve (path: string) =
            SandboxPath.normalize (CoreBindings.resolve settings path)

        let first (access: PathAccess) =
            match call.Args with
            | arg :: _ ->
                match text arg with
                | Some path -> [ resolve path, access ]
                | None -> []
            | [] -> []

        match call.Binding with
        | "fs.read"
        | "fs.stat" -> first PathAccess.ReadOnly
        | "fs.list" ->
            match call.Args with
            | [] -> [ resolve ".", PathAccess.ReadOnly ]
            | _ -> first PathAccess.ReadOnly
        | "repo.grep"
        | "repo.files" ->
            // The directory searched: options.path (grep's second argument, files' first), else the workspace.
            let options =
                match call.Binding, call.Args with
                | "repo.grep", _ :: options :: _
                | "repo.files", options :: _ -> Some options
                | _ -> None

            let path =
                match options with
                | Some(Value.Inline(Json.Object members)) ->
                    members
                    |> List.tryPick (fun (name, value) ->
                        match name, value with
                        | "path", Json.String path -> Some path
                        | _ -> None)
                | _ -> None

            [ resolve (path |> Option.defaultValue "."), PathAccess.ReadOnly ]
        | "fs.write"
        | "fs.edit" -> first PathAccess.ReadWrite
        | "fs.editRange" ->
            match call.Args with
            | Value.Inline json :: _ ->
                match Codec.decode CoreBindings.Codecs.fileRange json with
                | Ok range -> [ resolve range.Path, PathAccess.ReadWrite ]
                | Error _ -> []
            | _ -> []
        | "fs.patch" ->
            match call.Args with
            | Value.Inline json :: _ ->
                match Codec.decode (Codec.list CoreBindings.Codecs.filePatch) json with
                | Ok patches ->
                    patches
                    |> List.map (fun patch ->
                        match patch with
                        | Create(path, _)
                        | Edit(path, _, _)
                        | Delete(path, _) -> resolve path, PathAccess.ReadWrite)
                | Error _ -> []
            | _ -> []
        | _ -> []

    /// The roots a session's file operations resolve beneath: the policy's writable ones, where a
    /// sandboxed process can make links.
    let roots (policy: SandboxPolicy) : string list =
        SandboxPolicy.rules policy
        |> List.filter (fun rule -> rule.Access = PathAccess.ReadWrite)
        |> List.map (fun rule -> rule.Root)

    let private rank (access: PathAccess) =
        match access with
        | PathAccess.NoAccess -> 0
        | PathAccess.ReadOnly -> 1
        | PathAccess.ReadWrite -> 2

    /// Whether a path is outside every root of the policy (read-only only by default). Where names
    /// differ only in case on the OS (Windows, macOS), a root holds them all, so a credential location
    /// written in another case is never taken for a path outside every root.
    let private unruled (policy: SandboxPolicy) (os: Os) (path: string) : bool =
        let fold (text: string) =
            match os with
            | Os.Linux -> text
            | _ -> text.ToLowerInvariant()

        not (
            SandboxPolicy.rules policy
            |> List.exists (fun rule -> SandboxPath.isUnder (fold rule.Root) (fold path))
        )

    /// Why the policy refuses a host call, if it does; `confines`: whether a driver confines the
    /// session's processes to the policy. With one, a path needs the access the policy gives it. Without
    /// one, a write outside every root of the policy is the grants guard's to decide, as a command's
    /// write is (T151).
    let refusal (policy: SandboxPolicy) (confines: bool) (os: Os) (call: HostCall) : string option =
        paths policy.Workspace os call
        |> List.tryPick (fun (path, needed) ->
            let has = SandboxPolicy.access policy path

            let grantsDecide =
                not confines && needed = PathAccess.ReadWrite && unruled policy os path

            if rank has < rank needed && not grantsDecide then
                let what =
                    match needed with
                    | PathAccess.ReadWrite -> "change"
                    | _ -> "read"

                if confines then
                    Some $"the sandbox does not let this session {what} {path} ({has})"
                else
                    Some $"this session's policy does not let it {what} {path} ({has})"
            else
                None)

    /// Refuses a host call that touches a path the policy does not give it (`refusal`).
    let check<'R when 'R :> IFsOps and 'R :> IScope>
        (policy: SandboxPolicy)
        (confines: bool)
        (os: Os)
        (call: HostCall)
        : Eff<'R, Result<unit, HostCallError>> =
        eff {
            match refusal policy confines os call with
            | Some reason -> return Error(HostCallError.Denied reason)
            | None -> return Ok()
        }

    /// A session's guard: the policy's check (`check`) before `next` (the grants guard's place).
    let guard<'R, 'T when 'R :> IFsOps and 'R :> IScope>
        (policy: SandboxPolicy)
        (confines: bool)
        (os: Os)
        (next: HostCall -> Eff<'R, Result<'T, HostCallError>>)
        : HostCall -> Eff<'R, Result<'T, HostCallError>> =
        fun call ->
            eff {
                match! check policy confines os call with
                | Error e -> return Error e
                | Ok() -> return! next call
            }
