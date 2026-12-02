namespace Fx.Host

open System
open System.Text.RegularExpressions
open Fx.Contracts
open Fx.Effects
open Fx.Environments
open Fx.Kernel
open Fx.Interpreters
open Fx.CodeAct
open Fx.Sdk

/// The deterministic workflow worker (spec §8.4, T403): a plain-code workflow's TypeScript runs as one
/// cell of a bun-ts kernel in its deterministic mode (no clock, randomness, timers, imports or network),
/// in the workspace's environment with the workspace read-only and no network. Its `fx.*` calls are one
/// host binding (`step`): each is a node of the run, durable, so a run driven again runs the code again
/// and its finished steps answer from the log. The workflow's value comes back through `done`.
[<RequireQualifiedAccess>]
module WorkflowWorker =
    /// The bridge's global in the worker: the code's `fx` is the prelude's API, not the bridge.
    [<Literal>]
    let Global = "__fxhost"

    /// The `fx` API the code gets (`docs/modules/workflows.md`, "TypeScript workflows"), over `step`.
    let prelude (inputs: Json) : string =
        """// The workflow worker's prelude (T403).
const __inputs: any = """
        + Json.serialize inputs
        + """;
const __fx = (() => {
  const host: any = (globalThis as any).__fxhost;
  let count = 0;
  let ended: string[] = [];
  const used = new Set<string>();
  const call = async (kind: string, spec: unknown, options: any = {}): Promise<any> => {
    const { id: named, ...rest } = options ?? {};
    const id = named ?? `s${++count}`;
    if (used.has(id)) throw new Error(`step ${id}: two steps have this id`);
    used.add(id);
    // The steps that ended since the last call: what this one may depend on (the graph of what ran).
    // A set: the order steps side by side end in is not the code's, so it is sorted.
    const after = [...ended].sort();
    ended = [];
    const value = await host.step(kind, spec ?? null, { ...rest, id, after });
    ended.push(id);
    return value;
  };
  return {
    /** Runs a command line in the workspace: `{ stdout, stderr, output, exitCode }`. */
    run: (command: string, options?: object) => call("run", command, options),
    /** Invokes an agent with its input: its typed output (`{ output: "Type" }` for a declared one). */
    agent: (agent: string, input: unknown, options?: object) => call("agent", { agent, input }, options),
    /** Works toward a goal until its checks pass (`{ objective, verify, ... }`). */
    goal: (goal: object, options?: object) => call("goal", goal, options),
    /** Runs a workflow (of the catalog by name, or its IR) with its inputs: its result. */
    workflow: (workflow: unknown, inputs?: object, options?: object) => call("sub", { workflow, inputs: inputs ?? {} }, options),
    /** Asks people (a grant request): `{ approved, timedOut, reason? }`. */
    approval: (question: string, options: { timeout?: number; id?: string } = {}) =>
      call("wait", { approval: question, ...(options.timeout ? { timeout: options.timeout } : {}) }, options),
    /** Waits this many seconds (durable: a restart waits for what is left). */
    timer: (seconds: number, options?: object) => call("wait", { seconds }, options),
    /** Waits until an instant (RFC 3339). */
    until: (instant: string, options?: object) => call("wait", { until: instant }, options),
    /** An extension's node kind with its settings. */
    node: (kind: string, settings?: object, options?: object) => call("node", { node: kind, settings: settings ?? {} }, options),
    /** Steps side by side: every value, or the first failure. */
    all: (steps: Promise<any>[]) => Promise.all(steps),
    /** The first step to end. */
    race: (steps: Promise<any>[]) => Promise.race(steps),
  };
})();
const __fxrun = async (main: any) => {
  if (typeof main !== "function") throw new Error("export default a function: async (fx, inputs) => { ... }");
  const value = await main(__fx, __inputs);
  await (globalThis as any).__fxhost.done(value === undefined ? null : value);
};
"""

    let private exports = Regex(@"^export\s+(?!default\b)", RegexOptions.Multiline)

    /// The cell the worker runs: the prelude, the code (a file's `export`s removed, its default export the
    /// workflow; code without one is the body of `async (fx, inputs) => { ... }`), then the run.
    let cell (code: string) (inputs: Json) : string =
        let body =
            if code.Contains "export default" then
                exports.Replace(code, "").Replace("export default", "const __main =")
            else
                "const __main = async (fx: any, inputs: any) => {\n" + code + "\n};"

        prelude inputs + "\n" + body + "\nawait __fxrun(__main);\n"

    /// What the worker's sandbox takes away: writes to the workspace and the network.
    let overrides: SandboxOverrides =
        {
            Workspace = Some WorkspaceAccess.ReadOnly
            Network = Some NetworkAccess.Denied
            Protect = []
            Deny = []
        }

    /// Runs a call's code in a fresh worker: its kernel started in the workspace's environment (`handle`)
    /// with the plan's interpreter, under `overrides`, closed when the code ends.
    let run
        (plan: KernelPlan)
        (handle: EnvHandle)
        (clock: Clock)
        (ids: Ids)
        (call: WorkerCall)
        : Eff<HostEnv, Result<Json, string>> =
        eff {
            let! host = Eff.ask<HostEnv>
            let! cancellation = Eff.cancellation
            let scope = Scope.ofCancellation cancellation

            let plan = { plan with Sandbox = overrides }

            let hands = EnvHands.ofHandle clock ids scope plan ("workflow-" + call.Run) handle
            let result: Json option ref = ref None
            // What a step threw (a replay's divergence, a run that cannot go on now): raised again once the
            // cell ends, so it is not an error the code can catch.
            let thrown: exn option ref = ref None

            let step =
                HostBinding.create3
                    "step"
                    "Runs one step of the workflow (the prelude's fx.* calls)."
                    (Arg.required "kind" "" Codec.string,
                     Arg.required "spec" "" Codec.json,
                     Arg.required "options" "" Codec.json)
                    Codec.json
                    (fun (kind, spec, options) ->
                        fun (_: EnvHands) ->
                            task {
                                try
                                    match! Eff.run host (call.Step kind spec options) with
                                    | Ok value -> return Ok value
                                    | Error reason -> return Error(HostCallError.Failed("stepFailed", reason, None))
                                with e ->
                                    lock thrown (fun () ->
                                        if thrown.Value.IsNone then
                                            thrown.Value <- Some e)

                                    return Error(HostCallError.Failed("stopped", "the workflow stopped", None))
                            })

            let finished =
                HostBinding.create1
                    "done"
                    "The workflow's value."
                    (Arg.required "value" "" Codec.json)
                    Codec.json
                    (fun value ->
                        result.Value <- Some value
                        EffResult.ok Json.Null)

            let finishing: Finishing<EnvHands> =
                {
                    Schema = Codec.json.Schema
                    Validate = fun _ -> EffResult.ok ()
                }

            let bridge =
                { Bridge.create finishing with
                    Global = Global
                    Description = Some "The workflow worker's host."
                    Deterministic = true
                }
                |> Bridge.add [] [ step; finished ]

            match hands.Interpreter.Launches with
            | None -> return Error "the interpreter cannot start kernels here"
            | Some launches ->
                let start =
                    Interpreter.startBridge
                        plan.Options
                        bridge
                        (fun _ -> Eff.ret ())
                        (fun _ -> Eff.ret ())
                        KernelProtocol.defaultLimits
                        (launches 1)

                match! Eff.ofTask (fun () -> Eff.run hands.Env start) with
                | Error e -> return Error $"the workflow worker did not start: {e}"
                | Ok kernel ->
                    try
                        let cellRun: CellRun =
                            {
                                CellId = "workflow"
                                Code = cell call.Code call.Inputs
                                Intent = Some "run the workflow"
                                TimeoutMs = None
                                Check = false
                            }

                        let! ran = Eff.ofTask (fun () -> Eff.run hands.Env (Kernel.run kernel cellRun))

                        match thrown.Value with
                        | Some e -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw()
                        | None -> ()

                        match ran with
                        | Error e -> return Error $"the workflow worker failed: {e}"
                        | Ok ran ->
                            match ran.Outcome with
                            | CellOutcome.Completed _ -> return Ok(result.Value |> Option.defaultValue Json.Null)
                            | other -> return Error(string other)
                    finally
                        Eff.run hands.Env (Kernel.close kernel) |> ignore
        }
